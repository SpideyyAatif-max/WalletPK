using System.Collections.Concurrent;
using System.Text.Json;
using WalletPK.Simulation.Application;

namespace WalletPK.Simulation.IntegrationTests.Infrastructure;

/// <summary>
/// WalletPK as the simulator sees it through the gateway, in memory: sign-up, sign-in, wallets that hold
/// money, MPIN confirmations and P2P transfers that honour the Idempotency-Key. Everything else answers
/// plausibly. <see cref="DoubleDebit"/> plants a bug: repeated keys pay again, which scenario S3 must catch.
/// </summary>
public sealed class FakePlatform : IGateway
{
    private readonly ConcurrentDictionary<string, Wallet> _wallets = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _transfersByKey = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, int> _calls = new(StringComparer.Ordinal);
    private readonly Lock _money = new();

    /// <summary>The bug: a repeated Idempotency-Key makes a second transfer (and a second debit).</summary>
    public bool DoubleDebit { get; set; }

    /// <summary>Calls by "METHOD /path" (query left out).</summary>
    public int Calls(string route) => _calls.TryGetValue(route, out var count) ? count : 0;

    /// <summary>Who the simulated phones were (the X-Simulated-Client of each call).</summary>
    public ConcurrentDictionary<string, byte> Clients { get; } = new(StringComparer.Ordinal);

    public void Reset()
    {
        DoubleDebit = false;
        _calls.Clear();
    }

    public Task<ApiCall> SendAsync(GatewayRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        var path = request.Path.Split('?')[0];
        var route = $"{request.Method.Method} {path}";
        _calls.AddOrUpdate(route, 1, (_, count) => count + 1);
        if (request.Client is { } client)
        {
            Clients.TryAdd(client, 0);
        }

        var body = request.Body is null ? default : JsonSerializer.SerializeToElement(request.Body, JsonSerializerOptions.Web);
        var phone = request.Client ?? "";
        return Task.FromResult(Answer(request, route, path, phone, body));
    }

    private ApiCall Answer(GatewayRequest request, string route, string path, string phone, JsonElement body)
    {
        switch (route)
        {
            case "POST /api/identity/auth/register":
            case "POST /api/identity/auth/register/set-mpin":
            case "POST /api/identity/kyc":
            case "PUT /api/identity/dev/role":
                return Reply(200, new { });
            case "GET /api/identity/dev/sms":
                return Reply(200, new[] { new { text = "Your WalletPK code is 482913. Never share it." } });
            case "POST /api/identity/auth/register/verify-otp":
                return Reply(200, new { registrationToken = Guid.NewGuid().ToString() });
            case "POST /api/identity/auth/login":
            case "POST /api/identity/auth/refresh":
                var wallet = _wallets.GetOrAdd(phone, _ => new Wallet(Guid.NewGuid()));
                return Reply(200, new { accessToken = $"token-{phone}", refreshToken = $"refresh-{phone}", expiresIn = 900, userId = wallet.UserId.ToString() });
            case "POST /api/identity/mpin/confirm":
                return Reply(200, new { confirmationToken = Guid.NewGuid().ToString("N") });
            case "GET /api/wallets/me":
                return Reply(200, new { available = Money(WalletOf(phone).Balance), balance = Money(WalletOf(phone).Balance) });
            case "POST /api/wallets/me/dev/top-up":
                lock (_money)
                {
                    WalletOf(phone).Balance += body.GetProperty("amountPaisa").GetInt64();
                }

                return Reply(200, new { });
            case "GET /api/wallets/transfers/quote":
                var quoted = long.Parse(request.Path.Split("amountPaisa=")[1], System.Globalization.CultureInfo.InvariantCulture);
                return Reply(200, new { totalDebit = Money(quoted) });
            case "GET /api/wallets/me/transactions":
                return Reply(200, new { items = WalletOf(phone).History.Select(direction => new { direction, type = "P2PTransfer" }).ToArray() });
            case "POST /api/payments/p2p-transfers":
                return Transfer(phone, request.IdempotencyKey ?? "", body);
            case "GET /api/ledger/invariants":
                var negative = _wallets.Values.Any(item => item.Balance < 0);
                return Reply(200, new { checks = new object[] { new { name = "trial_balance", passed = true }, new { name = "no_negative_balances", passed = !negative, detail = negative ? "some" : null } } });
            case "POST /api/bills/inquiry":
                return Reply(200, new { payablePaisa = 150_000, customerName = "SIMULATED CUSTOMER" });
            case "POST /api/merchants/me/qr":
                return Reply(200, new { payload = "000201-simulated" });
            case "GET /api/agents/me":
                return Reply(200, new { status = "Active" });
            case "GET /api/wallets/me/agent":
                return Reply(200, new { available = Money(1_000_000_000) });
        }

        if (path.StartsWith("/api/payments/p2p-transfers/", StringComparison.Ordinal))
        {
            return Reply(200, new { id = path[(path.LastIndexOf('/') + 1)..], status = "Completed" });
        }

        return request.Method == HttpMethod.Get
            ? Reply(200, new { items = Array.Empty<object>() })
            : Reply(202, new { id = Guid.NewGuid().ToString(), status = "Active" });
    }

    private ApiCall Transfer(string phone, string key, JsonElement body)
    {
        var amount = body.GetProperty("amountPaisa").GetInt64();
        var to = body.GetProperty("toWalletNumber").GetString()!;
        lock (_money)
        {
            if (!DoubleDebit && _transfersByKey.TryGetValue($"{phone}:{key}", out var existing))
            {
                return Reply(200, new { id = existing, status = "Completed" });
            }

            var sender = WalletOf(phone);
            if (sender.Balance < amount)
            {
                return Reply(422, new { code = "ledger.insufficient_funds", detail = "Insufficient balance." });
            }

            var id = Guid.NewGuid().ToString();
            _transfersByKey[$"{phone}:{key}"] = id;
            sender.Balance -= amount;
            sender.History.Add("Out");
            var recipient = WalletOf(to);
            recipient.Balance += amount;
            recipient.History.Add("In");
            return Reply(202, new { id, status = "Sending" });
        }
    }

    private Wallet WalletOf(string phone) => _wallets.GetOrAdd(phone, _ => new Wallet(Guid.NewGuid()));

    private static object Money(long paisa) => new { minorUnits = paisa, currency = "PKR" };

    private static ApiCall Reply(int status, object body) =>
        new(status, JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web), TimeSpan.FromMilliseconds(1));

    private sealed class Wallet(Guid userId)
    {
        public Guid UserId { get; } = userId;

        public long Balance { get; set; }

        public List<string> History { get; } = [];
    }
}

/// <summary>The mock providers' admin API: remembers the faults set on it.</summary>
public sealed class FakeProviders : IProviderControl
{
    private readonly ConcurrentDictionary<string, JsonElement> _faults = new(StringComparer.Ordinal);

    public IReadOnlyDictionary<string, JsonElement> Faults => _faults;

    public Task<ApiCall> AdminAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(path);
        var provider = path.StartsWith("/admin/faults/", StringComparison.Ordinal) ? path["/admin/faults/".Length..] : null;
        switch (method.Method)
        {
            case "GET":
                return Task.FromResult(Reply(200, _faults));
            case "PUT" when provider is not null:
                var fault = JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web);
                _faults[provider] = fault;
                return Task.FromResult(Reply(200, fault));
            case "DELETE" when provider is not null:
                return Task.FromResult(_faults.TryRemove(provider, out _) ? Reply(204, new { }) : Reply(404, new { }));
            case "DELETE":
                _faults.Clear();
                return Task.FromResult(Reply(204, new { }));
            default:
                return Task.FromResult(Reply(404, new { }));
        }
    }

    public Task<string?> SettlementFileAsync(string kind, string code, DateOnly date, CancellationToken cancellationToken) => Task.FromResult<string?>(null);

    private static ApiCall Reply(int status, object body) =>
        new(status, JsonSerializer.SerializeToElement(body, JsonSerializerOptions.Web), TimeSpan.Zero);
}

/// <summary>Docker with three containers the simulator may stop.</summary>
public sealed class FakeContainers : IContainerControl
{
    private readonly ConcurrentDictionary<string, string> _states = new(StringComparer.Ordinal)
    {
        ["walletpk-kafka"] = "running",
        ["walletpk-redis"] = "running",
        ["walletpk-mock-providers"] = "running",
    };

    public bool Enabled => true;

    public IReadOnlyList<string> Allowed => [.. _states.Keys.Order(StringComparer.Ordinal)];

    public string State(string name) => _states[name];

    public Task<IReadOnlyList<ContainerState>> ListAsync(CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyList<ContainerState>>([.. _states.Select(pair => new ContainerState(pair.Key, pair.Value, null))]);

    public Task<ApiCall> StopAsync(string name, CancellationToken cancellationToken)
    {
        _states[name] = "exited";
        return Task.FromResult(new ApiCall(204, null, TimeSpan.Zero));
    }

    public Task<ApiCall> StartAsync(string name, CancellationToken cancellationToken)
    {
        _states[name] = "running";
        return Task.FromResult(new ApiCall(204, null, TimeSpan.Zero));
    }
}
