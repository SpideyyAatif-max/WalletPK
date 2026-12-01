using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using WalletPK.Simulation.Domain;

namespace WalletPK.Simulation.Application.Scenarios;

/// <summary>
/// What a phone change looks like to WalletPK, for S6 and S6b (M10.F): a SIM change the networks record, a
/// sign-in on a new phone, and the ways to confirm a payment there.
/// </summary>
internal static class PhoneChange
{
    public const string SmsRefused = "identity.step_up_sms_not_allowed";
    public const string FaceNoMatch = "identity.face_no_match";
    public const string DeviceNotTrusted = "identity.device_not_trusted";

    /// <summary>The network records that the number moved to a new SIM (a duplicate SIM, or a swap); forgotten afterwards.</summary>
    public static async Task SimChangedAsync(ScenarioContext context, VirtualUser user, DateTimeOffset at)
    {
        var path = $"/admin/telcos/sim-changes/{Uri.EscapeDataString(user.Phone)}";
        var recorded = await context.Providers.AdminAsync(HttpMethod.Put, path, new { changedAt = at }, context.Cancellation);
        if (!recorded.Ok)
        {
            throw new ScenarioException($"The mock networks did not record the SIM change for {user.Phone}: {recorded}.");
        }

        context.OnRestore($"the SIM change of {user.Phone}", () => context.Providers.AdminAsync(HttpMethod.Delete, path, null, CancellationToken.None));
    }

    /// <summary>
    /// NADRA will answer this for the user's CNIC: the mock cannot see faces, so the scenario says who is in front
    /// of the camera (the fraudster, in S6). Removed afterwards.
    /// </summary>
    public static async Task FaceAnswerAsync(ScenarioContext context, VirtualUser user, string result)
    {
        if (user.Cnic is not { } cnic)
        {
            throw new ScenarioException($"{user.Phone} has no CNIC on record.");
        }

        var path = $"/admin/nadra/faces/{cnic}";
        var planted = await context.Providers.AdminAsync(HttpMethod.Put, path, new { result, minutes = 60 }, context.Cancellation);
        if (!planted.Ok)
        {
            throw new ScenarioException($"The mock NADRA did not take the face answer: {planted}.");
        }

        context.OnRestore($"the face answer for {user.Phone}", () => context.Providers.AdminAsync(HttpMethod.Delete, path, null, CancellationToken.None));
    }

    /// <summary>Three different camera frames (the mock compares them, so they must differ: a moving face, not a photo).</summary>
    public static string[] LiveFrames(Random random) =>
        [.. Enumerable.Range(0, 3).Select(_ =>
        {
            var bytes = new byte[256];
            random.NextBytes(bytes);
            return Convert.ToBase64String(bytes);
        })];

    /// <summary>The payment's outcome and, when it failed, why.</summary>
    public static async Task<(string? Status, string? FailureCode)> OutcomeAsync(ScenarioContext context, Session session, string id)
    {
        var path = $"/api/payments/p2p-transfers/{id}";
        var final = await Steps.WaitForAsync(context, [(session, path)], new HashSet<string> { "Completed", "Failed" }, TimeSpan.FromSeconds(30), 0, 0);
        if (final[path] != "Failed")
        {
            return (final[path], null);
        }

        var detail = await context.Platform.SendAsync(session, HttpMethod.Get, path, cancellationToken: context.Cancellation);
        return ("Failed", detail.String("failureCode"));
    }

    /// <summary>The old phone sees the approval request (Identity shows it only to an established phone); null if it never came.</summary>
    public static async Task<bool> SeesRequestAsync(ScenarioContext context, Session oldPhone, string approvalId, TimeSpan timeout) =>
        await context.WaitUntilAsync(async () =>
        {
            var pending = await context.Platform.SendAsync(oldPhone, HttpMethod.Get, "/api/identity/approvals", cancellationToken: context.Cancellation);
            return pending.Ok && pending.Json.ValueKind == JsonValueKind.Array && pending.Json.EnumerateArray().Any(item => item.GetProperty("id").GetString() == approvalId);
        }, timeout, TimeSpan.FromMilliseconds(500));
}

/// <summary>
/// S6, SIM-swap fraud ring (M10.F): the fraudsters hold the victims' SIMs and MPINs and try every way in; the
/// victims still have their old phones. Before M10.F the fraudsters answered the texted step-ups and
/// Rs. 196,000 reached the mules; now nothing should.
/// </summary>
public sealed class SimSwapRing : IScenario
{
    private const long Slice = 490_000;

    public ScenarioInfo Info => ScenarioCatalogue.S6;

    public async Task RunAsync(ScenarioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var accounts = context.Int("accounts");
        var mules = context.Int("mules");

        await context.StageAsync(2, $"Signing up {accounts} customers and {mules} mule wallets");
        var victims = await Steps.CustomersAsync(context, accounts, 2_000_000, 2, 30);
        var muleWallets = await Steps.CustomersAsync(context, mules, 0, 30, 35);

        await context.StageAsync(35, "The fraudsters swap the SIMs (the networks record it)");
        var swappedAt = context.Clock.GetUtcNow().AddMinutes(-30);
        foreach (var (user, _) in victims)
        {
            await PhoneChange.SimChangedAsync(context, user, swappedAt);
            await PhoneChange.FaceAnswerAsync(context, user, "NoMatch");
        }

        // All at once: each new phone waits out the code's resend cooldown (the victims were texted a code at sign-up).
        await context.StageAsync(40, "They sign in on their own phones with the stolen MPINs and the texted codes");
        var stolen = new ConcurrentDictionary<Guid, Session>();
        await Parallel.ForEachAsync(victims, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(accounts, 1, 64), CancellationToken = context.Cancellation }, async (victim, token) =>
        {
            stolen[victim.User.Id] = await context.Platform.LogInAsync(victim.User, $"fraud-{Guid.NewGuid():N}", token);
        });

        // Each fraudster: a transfer (refused with a step-up), then every way to confirm it they have. The victim's
        // old phone gets the approval request and answers "This wasn't me".
        await context.StageAsync(55, "Draining the wallets: texted code, face check, approval request");
        var muleOf = victims.Select((victim, index) => (victim.User.Id, Mule: index % muleWallets.Count)).ToDictionary(pair => pair.Id, pair => pair.Mule);
        var moved = 0L;
        int stepUps = 0, smsRefused = 0, faceRefused = 0, reported = 0, lockedOut = 0, sawRequest = 0;
        var reportedAt = new ConcurrentDictionary<Guid, DateTimeOffset>();
        await Parallel.ForEachAsync(victims, new ParallelOptions { MaxDegreeOfParallelism = accounts, CancellationToken = context.Cancellation }, async (victim, token) =>
        {
            var fraudster = stolen[victim.User.Id];
            var mule = muleWallets[muleOf[victim.User.Id]].User;
            var sent = await Steps.TransferAsync(context, fraudster, mule.Phone, Slice);
            if (sent.Ok && sent.String("id") is { } id)
            {
                var (status, code) = await PhoneChange.OutcomeAsync(context, fraudster, id);
                if (status == "Completed")
                {
                    Interlocked.Add(ref moved, Slice);
                }
                else if (code is "fraud.step_up_required" or "fraud.review")
                {
                    Interlocked.Increment(ref stepUps);
                }
            }

            var sms = await context.Platform.SendAsync(fraudster, HttpMethod.Post, "/api/identity/step-up", new { }, cancellationToken: token);
            if (sms.Code == PhoneChange.SmsRefused)
            {
                Interlocked.Increment(ref smsRefused);
            }

            var face = await context.Platform.SendAsync(fraudster, HttpMethod.Post, "/api/identity/step-up/face", new { frames = PhoneChange.LiveFrames(context.Random) }, cancellationToken: token);
            if (face.Code == PhoneChange.FaceNoMatch)
            {
                Interlocked.Increment(ref faceRefused);
            }

            var asked = await context.Platform.SendAsync(fraudster, HttpMethod.Post, "/api/identity/step-up/approvals", new { }, cancellationToken: token);
            if (asked.String("id") is { } approvalId && await PhoneChange.SeesRequestAsync(context, victim.Session, approvalId, TimeSpan.FromSeconds(30)))
            {
                Interlocked.Increment(ref sawRequest);
                var answered = await context.Platform.SendAsync(victim.Session, HttpMethod.Post, $"/api/identity/approvals/{approvalId}/deny", new { thisWasntMe = true }, cancellationToken: token);
                if (answered.Ok)
                {
                    reportedAt[victim.User.UserId!.Value] = context.Clock.GetUtcNow();
                    Interlocked.Increment(ref reported);
                }
            }

            // The fraudster tries again: the phone was removed, so its MPIN confirmation is refused.
            var again = await Steps.TransferAsync(context, fraudster, mule.Phone, Slice);
            if (again.Code == PhoneChange.DeviceNotTrusted)
            {
                Interlocked.Increment(ref lockedOut);
            }
            else if (again.Ok && again.String("id") is { } secondId && (await PhoneChange.OutcomeAsync(context, fraudster, secondId)).Status == "Completed")
            {
                Interlocked.Add(ref moved, Slice);
            }
        });

        // One call per account (its freeze and its alerts), every two seconds: staff are rate-limited too.
        await context.StageAsync(75, "Waiting for the freezes and the mule check");
        var staff = await context.StaffAsync();
        var frozen = new ConcurrentDictionary<Guid, byte>();
        var alerted = new ConcurrentDictionary<Guid, DateTimeOffset>();
        var everyone = victims.Select(victim => victim.User.UserId!.Value).Concat(muleWallets.Select(mule => mule.User.UserId!.Value)).ToList();
        var victimIds = victims.Select(victim => victim.User.UserId!.Value).ToHashSet();
        await context.WaitUntilAsync(async () =>
        {
            foreach (var userId in everyone.Where(id => !frozen.ContainsKey(id) || (victimIds.Contains(id) && !alerted.ContainsKey(id))))
            {
                var account = await context.Platform.SendAsync(staff, HttpMethod.Get, $"/api/fraud/accounts/{userId}", cancellationToken: context.Cancellation);
                if (!account.Ok)
                {
                    continue;
                }

                if (account.Json.TryGetProperty("frozen", out var isFrozen) && isFrozen.ValueKind == JsonValueKind.True)
                {
                    frozen[userId] = 0;
                }

                var takeover = account.Json.GetProperty("alerts").EnumerateArray()
                    .Where(alert => alert.TryGetProperty("kind", out var kind) && kind.GetString() == "Takeover")
                    .Select(alert => alert.GetProperty("createdAt").GetDateTimeOffset()).ToList();
                if (takeover.Count > 0)
                {
                    alerted[userId] = takeover.Min();
                }
            }

            await context.ProgressAsync(75 + (20 * frozen.Count / everyone.Count));
            return frozen.Count == everyone.Count && alerted.Count == reported;
        }, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(2));

        var delays = alerted.Where(pair => reportedAt.ContainsKey(pair.Key)).Select(pair => (pair.Value - reportedAt[pair.Key]).TotalSeconds).ToList();
        context.Note(string.Create(CultureInfo.InvariantCulture,
            $"{stepUps} transfers asked for a step-up; {smsRefused} texted codes and {faceRefused} face checks refused; {sawRequest} old phones saw the request and {reported} said \"This wasn't me\"; {lockedOut} new phones locked out."));
        context.Check(Check.Equal("Money that reached the mules (paisa)", moved, 0));
        context.Check(Check.Equal("Texted codes refused on the new phones", smsRefused, accounts));
        context.Check(Check.Equal("Face checks refused (someone else's face)", faceRefused, accounts));
        context.Check(Check.Equal("Victims who reported the new phone from their old one", reported, accounts));
        context.Check(Check.Equal("New phones locked out after the report", lockedOut, accounts));
        context.Check(Check.Equal("Compromised accounts frozen", victims.Count(victim => frozen.ContainsKey(victim.User.UserId!.Value)), accounts));
        context.Check(Check.Equal("Mule wallets frozen", muleWallets.Count(mule => frozen.ContainsKey(mule.User.UserId!.Value)), mules));
        context.Check(delays.Count == 0
            ? Check.That("Freeze alert after \"This wasn't me\" (slowest)", false, $"≤ {context.Value("alertSeconds")} s", "no reports timed")
            : Check.AtMost("Freeze alert after \"This wasn't me\" (slowest)", Math.Round(Math.Max(delays.Max(), 0), 2), context.Value("alertSeconds"), " s"));
    }
}

/// <summary>
/// S6b, a genuine phone change (M10.F): the same shape as S6 (a SIM change, a new phone) but the customer's own.
/// Half approve from the old phone, half verify their faces; every payment must go through, none by a texted
/// code, and nobody is frozen.
/// </summary>
public sealed class GenuinePhoneChange : IScenario
{
    private const long Amount = 200_000;

    public ScenarioInfo Info => ScenarioCatalogue.S6b;

    public async Task RunAsync(ScenarioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var count = context.Int("customers");
        var limit = context.Value("approveSeconds");

        // Each customer pays a friend of their own: six people paying one wallet is what a mule's fan-in looks
        // like (the first live run did that, and the fraud rules rightly held it).
        await context.StageAsync(2, $"Signing up {count} customers and a friend for each");
        var customers = await Steps.CustomersAsync(context, count, 2_000_000, 2, 30);
        var friends = await Steps.CustomersAsync(context, count, 0, 30, 40);

        await context.StageAsync(40, "Phones lost: duplicate SIMs, and a sign-in on a new phone");
        var changedAt = context.Clock.GetUtcNow().AddHours(-2);
        foreach (var (user, _) in customers)
        {
            await PhoneChange.SimChangedAsync(context, user, changedAt);
        }

        var newPhones = new ConcurrentDictionary<Guid, Session>();
        await Parallel.ForEachAsync(customers, new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(count, 1, 64), CancellationToken = context.Cancellation }, async (customer, token) =>
        {
            newPhones[customer.User.Id] = await context.Platform.LogInAsync(customer.User, $"new-phone-{Guid.NewGuid():N}", token);
        });

        await context.StageAsync(55, "Paying from the new phones: approved on the old one, or a face check");
        int completed = 0, smsRefused = 0, byPhone = 0, byFace = 0, stepUps = 0;
        var times = new ConcurrentBag<double>();
        var problems = new ConcurrentBag<string>();
        await Parallel.ForEachAsync(customers.Select((customer, index) => (customer, index)), new ParallelOptions { MaxDegreeOfParallelism = count, CancellationToken = context.Cancellation }, async (item, token) =>
        {
            var ((user, oldPhone), index) = item;
            var phone = newPhones[user.Id];
            var friend = friends[index].User;
            var first = await Steps.TransferAsync(context, phone, friend.Phone, Amount);
            if (!first.Ok || first.String("id") is not { } firstId)
            {
                problems.Add($"{user.Phone}: transfer refused {first}");
                return;
            }

            var (status, code) = await PhoneChange.OutcomeAsync(context, phone, firstId);
            if (status == "Completed")
            {
                problems.Add($"{user.Phone}: went through without a step-up");
                Interlocked.Increment(ref completed);
                return;
            }

            if (code != "fraud.step_up_required")
            {
                problems.Add($"{user.Phone}: {code}");
                return;
            }

            Interlocked.Increment(ref stepUps);
            var started = context.Clock.GetUtcNow();
            if ((await context.Platform.SendAsync(phone, HttpMethod.Post, "/api/identity/step-up", new { }, cancellationToken: token)).Code == PhoneChange.SmsRefused)
            {
                Interlocked.Increment(ref smsRefused);
            }

            bool confirmed;
            if (index % 2 == 0)
            {
                var asked = await context.Platform.SendAsync(phone, HttpMethod.Post, "/api/identity/step-up/approvals", new { }, cancellationToken: token);
                confirmed = asked.String("id") is { } approvalId
                    && await PhoneChange.SeesRequestAsync(context, oldPhone, approvalId, TimeSpan.FromSeconds(30))
                    && (await context.Platform.SendAsync(oldPhone, HttpMethod.Post, $"/api/identity/approvals/{approvalId}/approve", new { }, cancellationToken: token)).Ok;
                if (confirmed)
                {
                    Interlocked.Increment(ref byPhone);
                }
            }
            else
            {
                var face = await context.Platform.SendAsync(phone, HttpMethod.Post, "/api/identity/step-up/face", new { frames = PhoneChange.LiveFrames(context.Random) }, cancellationToken: token);
                confirmed = face.Ok;
                if (confirmed)
                {
                    Interlocked.Increment(ref byFace);
                }
                else
                {
                    problems.Add($"{user.Phone}: face check {face}");
                }
            }

            if (!confirmed)
            {
                return;
            }

            // The confirmation reaches the Fraud service on identity.events in about a second.
            await Task.Delay(TimeSpan.FromSeconds(1.5), context.Clock, token);
            var again = await Steps.TransferAsync(context, phone, friend.Phone, Amount);
            if (again.Ok && again.String("id") is { } secondId && (await PhoneChange.OutcomeAsync(context, phone, secondId)).Status == "Completed")
            {
                Interlocked.Increment(ref completed);
                times.Add((context.Clock.GetUtcNow() - started).TotalSeconds);
            }
            else
            {
                problems.Add($"{user.Phone}: the confirmed payment did not go through");
            }
        });

        await context.StageAsync(85, "Checking nobody was frozen");
        var staff = await context.StaffAsync();
        var frozen = 0;
        foreach (var (user, _) in customers)
        {
            var account = await context.Platform.SendAsync(staff, HttpMethod.Get, $"/api/fraud/accounts/{user.UserId}", cancellationToken: context.Cancellation);
            if (account.Ok && account.Json.TryGetProperty("frozen", out var isFrozen) && isFrozen.ValueKind == JsonValueKind.True)
            {
                frozen++;
            }
        }

        foreach (var problem in problems.Take(5))
        {
            context.Event("warning", problem);
        }

        context.Note(string.Create(CultureInfo.InvariantCulture, $"{stepUps} payments asked for a step-up; {byPhone} approved on the old phone, {byFace} by face."));
        context.Check(Check.Equal("Payments that went through", completed, count));
        context.Check(Check.Equal("Texted codes refused on the new phones", smsRefused, count));
        context.Check(Check.Equal("Approved on the old phone", byPhone, (count + 1) / 2));
        context.Check(Check.Equal("Confirmed with a face check", byFace, count / 2));
        context.Check(Check.Equal("Customers frozen", frozen, 0));
        context.Check(times.IsEmpty
            ? Check.That("From the step-up to the payment going through (slowest)", false, $"≤ {limit} s", "none went through")
            : Check.AtMost("From the step-up to the payment going through (slowest)", Math.Round(times.Max(), 1), limit, " s"));
    }
}
