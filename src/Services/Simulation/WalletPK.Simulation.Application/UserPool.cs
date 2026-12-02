using System.Collections.Concurrent;
using System.Globalization;
using WalletPK.Simulation.Domain;

namespace WalletPK.Simulation.Application;

/// <summary>Simulation settings, from "Simulation".</summary>
public sealed class SimulationOptions
{
    public const string SectionName = "Simulation";

    /// <summary>The MPIN every virtual user picks.</summary>
    public string Mpin { get; set; } = "24680";

    /// <summary>How many users are signed up at once.</summary>
    public int SignUpParallelism { get; set; } = 8;

    /// <summary>The most virtual users the pool may hold (FR-7.1: 10,000).</summary>
    public int MaxUsers { get; set; } = 10_000;

    /// <summary>How often live figures are published on sim.metrics while something runs.</summary>
    public int MetricsIntervalSeconds { get; set; } = 1;

    public bool IsValid() =>
        Mpin is { Length: >= 4 and <= 6 } && Mpin.All(char.IsAsciiDigit)
        && SignUpParallelism is >= 1 and <= 64
        && MaxUsers is >= 10 and <= 100_000
        && MetricsIntervalSeconds is >= 1 and <= 60;
}

/// <summary>Where growing the pool has got to.</summary>
/// <param name="Running">Still signing users up.</param>
/// <param name="Wanted">How many it was asked for.</param>
/// <param name="Ready">How many are ready.</param>
/// <param name="Failed">Sign-ups that failed.</param>
/// <param name="LastProblem">Why the last one failed.</param>
public sealed record PoolProgress(bool Running, int Wanted, int Ready, int Failed, string? LastProblem);

/// <summary>The pool by profile.</summary>
/// <param name="Total">Ready users.</param>
/// <param name="ByProfile">Ready users per profile.</param>
/// <param name="Frozen">Users the fraud engine froze.</param>
/// <param name="Growing">Progress of a pool being grown, if one is.</param>
public sealed record PoolSummary(int Total, IReadOnlyDictionary<string, int> ByProfile, int Frozen, PoolProgress? Growing);

/// <summary>A city on the money-flow map and the virtual users who live there (frozen ones too).</summary>
/// <param name="Name">The city.</param>
/// <param name="Latitude">Degrees north.</param>
/// <param name="Longitude">Degrees east.</param>
/// <param name="Users">Virtual users living there.</param>
/// <param name="Frozen">Of them, frozen by the fraud engine.</param>
public sealed record CityActivity(string Name, double Latitude, double Longitude, int Users, int Frozen);

/// <summary>
/// The virtual users (M13.1): real WalletPK accounts, signed up through the gateway like anyone else (phone,
/// OTP, MPIN, new device, KYC), funded, and set up for their profile (shopkeepers register as merchants, agents
/// apply and are approved and load their float). They are kept between runs.
/// </summary>
public sealed class UserPool(Platform platform, ISimulationStore store, SimulationOptions options, TimeProvider timeProvider)
{
    public const string StaffProfile = "staff";

    private readonly ConcurrentDictionary<Guid, VirtualUser> _users = new();
    private readonly SemaphoreSlim _growing = new(1, 1);
    private readonly SemaphoreSlim _staffGate = new(1, 1);
    private volatile bool _loaded;
    private volatile PoolProgress? _progress;
    private VirtualUser? _staff;

    /// <summary>Ready users with a behaviour profile (not the staff user, nor users a scenario made for itself).</summary>
    public IReadOnlyList<VirtualUser> Users => [.. _users.Values.Where(user => user.Ready && Profiles.Find(user.Profile) is not null)];

    public async Task LoadAsync(CancellationToken cancellationToken)
    {
        if (_loaded)
        {
            return;
        }

        foreach (var user in await store.UsersAsync(cancellationToken))
        {
            _users[user.Id] = user;
        }

        _loaded = true;
    }

    public async Task<PoolSummary> SummaryAsync(CancellationToken cancellationToken)
    {
        await LoadAsync(cancellationToken);
        var ready = Users;
        return new PoolSummary(
            ready.Count(user => !user.Frozen),
            ready.Where(user => !user.Frozen).GroupBy(user => user.Profile).ToDictionary(group => group.Key, group => group.Count()),
            ready.Count(user => user.Frozen),
            _progress);
    }

    /// <summary>Every city on the map with its virtual users, the largest first.</summary>
    public async Task<IReadOnlyList<CityActivity>> CitiesAsync(CancellationToken cancellationToken)
    {
        await LoadAsync(cancellationToken);
        var byCity = Users.GroupBy(user => user.City, StringComparer.Ordinal).ToDictionary(group => group.Key, group => group.ToList(), StringComparer.Ordinal);
        return
        [
            .. TestData.Cities
                .Select(city => byCity.TryGetValue(city.Name, out var people)
                    ? new CityActivity(city.Name, city.Latitude, city.Longitude, people.Count, people.Count(user => user.Frozen))
                    : new CityActivity(city.Name, city.Latitude, city.Longitude, 0, 0))
                .OrderByDescending(city => city.Users)
                .ThenBy(city => city.Name, StringComparer.Ordinal),
        ];
    }

    /// <summary>Ready, unfrozen users with one of <paramref name="profiles"/> (any profile when empty).</summary>
    public IReadOnlyList<VirtualUser> Active(IReadOnlyCollection<string>? profiles = null) =>
        [.. Users.Where(user => !user.Frozen && (profiles is not { Count: > 0 } || profiles.Contains(user.Profile)))];

    public async Task MarkFrozenAsync(VirtualUser user, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        if (!user.Frozen)
        {
            user.Frozen = true;
            await store.UpdateUserAsync(user, cancellationToken);
        }
    }

    /// <summary>
    /// Makes sure the pool holds at least the given number of ready users of each profile, signing up the
    /// missing ones <see cref="SimulationOptions.SignUpParallelism"/> at a time. Returns how many were added.
    /// </summary>
    public async Task<int> EnsureAsync(IReadOnlyDictionary<string, int> wanted, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(wanted);
        await LoadAsync(cancellationToken);
        await _growing.WaitAsync(cancellationToken);
        try
        {
            var missing = wanted
                .SelectMany(pair => Enumerable.Repeat(pair.Key, Math.Max(pair.Value - Active([pair.Key]).Count, 0)))
                .ToList();
            if (Users.Count + missing.Count > options.MaxUsers)
            {
                throw new PlatformException($"The pool holds at most {options.MaxUsers:N0} users.");
            }

            var target = Active().Count + missing.Count;
            var added = 0;
            var failed = 0;
            string? problem = null;
            _progress = new PoolProgress(true, target, Active().Count, 0, null);

            await Parallel.ForEachAsync(missing, new ParallelOptions { MaxDegreeOfParallelism = options.SignUpParallelism, CancellationToken = cancellationToken }, async (profile, token) =>
            {
                try
                {
                    await CreateAsync(profile, token);
                    Interlocked.Increment(ref added);
                }
                catch (Exception exception) when (exception is PlatformException or HttpRequestException or TaskCanceledException && !token.IsCancellationRequested)
                {
                    Interlocked.Increment(ref failed);
                    problem = exception.Message;
                }

                _progress = new PoolProgress(true, target, Active().Count, failed, problem);
            });

            _progress = new PoolProgress(false, target, Active().Count, failed, problem);
            if (added == 0 && failed > 0)
            {
                throw new PlatformException($"No user could be signed up: {problem}");
            }

            return added;
        }
        finally
        {
            _growing.Release();
        }
    }

    /// <summary>Grows the pool to <paramref name="count"/> users in the background; false when it is already growing.</summary>
    public bool TryStartGrowing(int count, IReadOnlyDictionary<string, double>? mix)
    {
        if (_progress is { Running: true })
        {
            return false;
        }

        _progress = new PoolProgress(true, count, Users.Count, 0, null);
        _ = Task.Run(async () =>
        {
            try
            {
                await GrowAsync(count, mix, CancellationToken.None);
            }
            catch (Exception exception) when (exception is PlatformException or HttpRequestException or InvalidOperationException)
            {
                _progress = new PoolProgress(false, count, Users.Count, _progress?.Failed ?? 0, exception.Message);
            }
        });
        return true;
    }

    /// <summary>Picks <paramref name="count"/> users per the profile mix (the default population when none).</summary>
    public Task<int> GrowAsync(int count, IReadOnlyDictionary<string, double>? mix, CancellationToken cancellationToken)
    {
        var allocation = Profiles.Allocate(mix ?? Profiles.DefaultMix, count);
        return EnsureAsync(allocation, cancellationToken);
    }

    /// <summary>Signs up a brand-new user of <paramref name="profile"/> outside the pool's counts (S3, S4, S6 make their own).</summary>
    public async Task<VirtualUser> CreateAsync(string profile, CancellationToken cancellationToken, bool fund = true, bool kyc = true)
    {
        var random = new Random();
        var city = TestData.City(random);
        var user = new VirtualUser
        {
            Id = Guid.CreateVersion7(timeProvider.GetUtcNow()),
            Profile = profile,
            Phone = TestData.Mobile(random),
            Mpin = options.Mpin,
            Name = TestData.Name(random),
            City = city.Name,
            InstallationId = $"sim-{Guid.NewGuid():N}",
            CreatedAt = timeProvider.GetUtcNow(),
        };

        var session = await platform.SignUpAsync(user, random, cancellationToken, kyc);
        var definition = Profiles.Find(profile);
        if (fund && definition is { OpeningBalancePaisa: > 0 })
        {
            var funded = await platform.FundAsync(session, definition.OpeningBalancePaisa, cancellationToken);
            if (!funded.Ok)
            {
                throw new PlatformException($"Could not fund {user.Phone}: {funded}.");
            }
        }

        switch (profile)
        {
            case Profiles.Shopkeeper:
                var merchant = await platform.SendAsync(session, HttpMethod.Post, "/api/merchants",
                    new { name = $"{user.Name.Split(' ')[0]}'s {Shops[random.Next(Shops.Length)]}", category = "KIRYANA", city = user.City }, cancellationToken: cancellationToken);
                user.MerchantId = merchant.Ok && Guid.TryParse(merchant.String("id"), out var merchantId)
                    ? merchantId
                    : throw new PlatformException($"Could not register {user.Phone} as a merchant: {merchant}.");
                break;

            case Profiles.Agent:
                await SetUpAgentAsync(user, session, random, cancellationToken);
                break;
        }

        user.Ready = true;
        await store.AddUserAsync(user, cancellationToken);
        if (profile != StaffProfile)
        {
            _users[user.Id] = user;
        }

        return user;
    }

    private static readonly string[] Shops = ["General Store", "Kiryana", "Medical Store", "Mobile Shop", "Bakery", "Tea Stall"];

    private async Task SetUpAgentAsync(VirtualUser user, Session session, Random random, CancellationToken cancellationToken)
    {
        var applied = await platform.SendAsync(session, HttpMethod.Post, "/api/agents",
            new { shopName = $"{user.Name.Split(' ')[^1]} Easypaisa Point", city = user.City, area = $"Block {random.Next(1, 20).ToString(CultureInfo.InvariantCulture)}" },
            cancellationToken: cancellationToken);
        user.AgentId = applied.Ok && Guid.TryParse(applied.String("id"), out var agentId)
            ? agentId
            : throw new PlatformException($"Could not apply {user.Phone} as an agent: {applied}.");

        // Where agents need approval (AutoApprove off), the simulator's staff user approves.
        if (applied.String("status") == "PendingApproval")
        {
            var staff = await StaffAsync(cancellationToken);
            var approved = await platform.SendAsync(staff, HttpMethod.Post, $"/api/agents/ops/{agentId}/approve", new { }, cancellationToken: cancellationToken);
            if (!approved.Ok)
            {
                throw new PlatformException($"Could not approve agent {user.Phone}: {approved}.");
            }
        }

        // Opening the agent's float account takes a moment.
        for (var attempt = 0; ; attempt++)
        {
            var me = await platform.SendAsync(session, HttpMethod.Get, "/api/agents/me", cancellationToken: cancellationToken);
            if (me.String("status") == "Active")
            {
                break;
            }

            if (attempt >= 60)
            {
                throw new PlatformException($"Agent {user.Phone} did not become active: {me.String("status") ?? me.ToString()}.");
            }

            await Task.Delay(TimeSpan.FromMilliseconds(250), timeProvider, cancellationToken);
        }

        // Half the wallet goes to the float, ready for cash-ins.
        var floatPaisa = (Profiles.AgentProfile.OpeningBalancePaisa / 2 / 100) * 100;
        var loaded = await platform.SendAsync(session, HttpMethod.Post, "/api/agents/me/float", new { direction = "ToFloat", amountPaisa = floatPaisa }, Platform.NewKey(), cancellationToken: cancellationToken);
        if (!loaded.Ok)
        {
            throw new PlatformException($"Could not load agent {user.Phone}'s float: {loaded}.");
        }
    }

    /// <summary>The simulator's own staff session (an admin), signed up the first time it is needed.</summary>
    public async Task<Session> StaffAsync(CancellationToken cancellationToken)
    {
        await LoadAsync(cancellationToken);
        await _staffGate.WaitAsync(cancellationToken);
        try
        {
            _staff ??= await store.UserByProfileAsync(StaffProfile, cancellationToken);
            if (_staff is null)
            {
                var staff = await CreateAsync(StaffProfile, cancellationToken, fund: false);
                var session = await platform.SessionAsync(staff, cancellationToken);
                var role = await platform.SendAsync(session, HttpMethod.Put, "/api/identity/dev/role", new { role = "admin" }, cancellationToken: cancellationToken);
                if (!role.Ok)
                {
                    throw new PlatformException($"Could not make the simulator's staff user an admin (is the platform in Development?): {role}.");
                }

                // A fresh sign-in carries the new role.
                platform.Forget(staff);
                _staff = staff;
            }

            return await platform.SessionAsync(_staff, cancellationToken);
        }
        finally
        {
            _staffGate.Release();
        }
    }
}
