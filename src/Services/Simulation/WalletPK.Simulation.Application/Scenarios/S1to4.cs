using System.Globalization;
using WalletPK.Simulation.Domain;

namespace WalletPK.Simulation.Application.Scenarios;

/// <summary>S1, salary day rush: salaries land, then everyone pays at once while traffic climbs to the target.</summary>
public sealed class SalaryDay : IScenario
{
    public ScenarioInfo Info => ScenarioCatalogue.S1;

    public async Task RunAsync(ScenarioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var users = context.Int("users");
        var tps = context.Value("tps");
        var ramp = context.Int("rampSeconds");
        var duration = context.Int("durationSeconds");

        await context.StageAsync(2, $"Preparing {users:N0} virtual users");
        await context.Pool.GrowAsync(users, null, context.Cancellation);
        var population = context.Pool.Active();
        context.Note($"{population.Count:N0} virtual users take part ({string.Join(", ", population.GroupBy(user => user.Profile).Select(group => $"{group.Count()} {group.Key}"))}).");

        await context.StageAsync(20, "Paying salaries");
        var paid = 0;
        var refused = 0;
        await Parallel.ForEachAsync(population, new ParallelOptions { MaxDegreeOfParallelism = 16, CancellationToken = context.Cancellation }, async (user, token) =>
        {
            var salary = (Profiles.Find(user.Profile) ?? Profiles.SalariedProfile).OpeningBalancePaisa;
            var session = await context.Platform.SessionAsync(user, token);
            var credited = await context.Platform.FundAsync(session, salary, token);
            Interlocked.Increment(ref credited.Ok ? ref paid : ref refused);
            await context.ProgressAsync(20 + (10 * (paid + refused) / Math.Max(population.Count, 1)));
        });
        context.Note($"Salaries credited to {paid:N0} wallets{(refused > 0 ? $"; {refused:N0} refused (a wallet at its maximum balance)" : "")}.");

        await context.StageAsync(30, string.Create(CultureInfo.InvariantCulture, $"Traffic: climbing to {tps:0.#} actions/s over {ramp} s"));
        var plan = new TrafficPlan(tps, ramp, duration, MaxConcurrency: (int)Math.Clamp(tps * 4, 200, 5_000), TrackCompletionRate: 0.2);
        var started = await context.Engine.StartAsync(plan, context.Actor, context.Run, context.Cancellation);
        if (started.IsFailure)
        {
            throw new ScenarioException(started.Error.Message);
        }

        while (!context.Engine.IsIdle)
        {
            await Task.Delay(TimeSpan.FromSeconds(1), context.Clock, context.Cancellation);
            await context.ProgressAsync(30 + (int)(65 * context.Engine.Snapshot().ElapsedSeconds / duration));
        }

        var statistics = context.Engine.Statistics!;
        var summary = statistics.Summary();
        context.Run.Actions = [.. summary];
        context.Run.Timeline = [.. statistics.Timeline()];

        var transfers = summary.FirstOrDefault(action => action.Action == nameof(ActionKind.P2PTransfer));
        context.Check(transfers is null
            ? Check.That("Transfer requests answered, p95 (end to end: see the note)", false, $"≤ {context.Value("p95TargetMs")} ms", "no transfers were made")
            : Check.AtMost("Transfer requests answered, p95 (end to end: see the note)", transfers.P95Ms, context.Value("p95TargetMs"), " ms"));
        if (summary.FirstOrDefault(action => action.Action == "P2PTransfer.completed") is { Total: > 0 } completed)
        {
            context.Note(string.Create(CultureInfo.InvariantCulture, $"Transfers from the first tap to Completed: p50 {completed.P50Ms} ms, p95 {completed.P95Ms} ms ({completed.Total} followed)."));
        }

        var attempted = summary.Where(action => !action.Action.EndsWith(".completed", StringComparison.Ordinal)).Sum(action => action.Total - action.Skipped);
        var failed = summary.Where(action => !action.Action.EndsWith(".completed", StringComparison.Ordinal)).Sum(action => action.Failed + action.Throttled);
        context.Check(Check.AtMost("Platform errors", attempted == 0 ? 100 : 100d * failed / attempted, 1, "%"));

        var steady = context.Run.Timeline.Where(point => point.Second >= ramp && point.Second < duration - 1).ToList();
        var achieved = steady.Count == 0 ? 0 : steady.Average(point => point.Started);
        context.Check(Check.AtLeast("Rate reached (actions started per second at full speed)", Math.Round(achieved, 1), Math.Round(tps * 0.9, 1), "/s"));

        var skipped = summary.Sum(action => action.Skipped);
        if (skipped > 0)
        {
            context.Note($"{skipped:N0} actions were not started: too many requests in flight (the platform could not keep up) or every user busy.");
        }
    }
}

/// <summary>
/// S2, "Paisay kat gaye, bill pay nahi hua": K-Electric's payment API times out on every call. Bill payments ask
/// whether the money arrived, retry, and finally give it back.
/// </summary>
public sealed class BillerTimeout : IScenario
{
    public ScenarioInfo Info => ScenarioCatalogue.S2;

    public async Task RunAsync(ScenarioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var count = context.Int("payments");

        await context.StageAsync(2, $"Signing up {count} customers");
        var customers = await Steps.CustomersAsync(context, count, 5_000_000, 2, 20);

        await context.StageAsync(20, "Looking up their K-Electric bills");
        var bills = new List<(VirtualUser User, Session Session, string Consumer, long Payable, long Before)>();
        foreach (var (user, session) in customers)
        {
            var consumer = TestData.ConsumerNumber(context.Random, "KE");
            var inquiry = await context.Platform.SendAsync(session, HttpMethod.Post, "/api/bills/inquiry", new { biller = "KE", consumerNumber = consumer }, cancellationToken: context.Cancellation);
            if (!inquiry.Ok || inquiry.Long("payablePaisa") is not { } payable)
            {
                throw new ScenarioException($"K-Electric bill inquiry failed: {inquiry}.");
            }

            bills.Add((user, session, consumer, payable, await Steps.AvailableAsync(context, session)));
        }

        await context.StageAsync(25, "K-Electric's payment API now times out on every call");
        await context.FaultAsync("biller:KE", new ProviderFault(TimeoutRate: 1, TimeoutMs: 20_000, Operations: ["pay"], DurationSeconds: 1_800));

        await context.StageAsync(28, $"Paying {count} bills");
        var payments = new List<(Session Session, string Id, long Before)>();
        foreach (var bill in bills)
        {
            var payment = await context.Platform.SendAsync(bill.Session, HttpMethod.Post, "/api/bills/payments",
                new { biller = "KE", consumerNumber = bill.Consumer, amountPaisa = bill.Payable }, Platform.NewKey(), cancellationToken: context.Cancellation);
            if (!payment.Ok || payment.String("id") is not { } id)
            {
                throw new ScenarioException($"A bill payment was refused: {payment}.");
            }

            payments.Add((bill.Session, id, bill.Before));
        }

        // Each pay timeout also opens K-Electric's circuit breaker, which holds back the status checks too, so
        // giving up takes minutes, not seconds (live run: 3 to 8 minutes for 10 payments).
        await context.StageAsync(30, "Waiting: each payment is retried, verified with K-Electric, then given up");
        var limit = context.Value("giveUpMinutes");
        var waitStarted = context.Clock.GetUtcNow();
        var statuses = await Steps.WaitForAsync(context, [.. payments.Select(payment => (payment.Session, $"/api/bills/payments/{payment.Id}"))],
            new HashSet<string> { "Completed", "Failed" }, TimeSpan.FromMinutes(limit), 30, 85);
        var waited = (context.Clock.GetUtcNow() - waitStarted).TotalMinutes;
        await context.ClearFaultAsync("biller:KE");

        await context.StageAsync(85, "Checking refunds and notifications");
        var failed = statuses.Values.Count(status => status == "Failed");
        context.Check(Check.Equal("Payments given up (none paid, none stuck)", failed, count));
        context.Check(failed == count
            ? Check.AtMost("Minutes until the last was given up", Math.Round(waited, 1), limit, " min")
            : Check.That("Minutes until the last was given up", false, $"≤ {limit} min", $"{statuses.Count - failed} not given up after {Math.Round(waited, 1)} min"));

        var refunded = 0;
        var attempts = new List<int>();
        var refundSeconds = new List<double>();
        var told = 0;
        foreach (var (session, id, before) in payments)
        {
            if (await Steps.AvailableAsync(context, session) == before)
            {
                refunded++;
            }

            if (await Steps.SagaAsync(context, "bills", id) is { } saga)
            {
                if (saga.GetProperty("data").TryGetProperty("payAttempts", out var tries))
                {
                    attempts.Add(tries.GetInt32());
                }

                var steps = saga.GetProperty("timeline").EnumerateArray().ToList();
                var returning = steps.LastOrDefault(step => step.GetProperty("state").GetString() == "Returning");
                var done = steps.LastOrDefault(step => step.GetProperty("state").GetString() == "Failed");
                if (returning.ValueKind != default && done.ValueKind != default)
                {
                    refundSeconds.Add((done.GetProperty("at").GetDateTimeOffset() - returning.GetProperty("at").GetDateTimeOffset()).TotalSeconds);
                }
            }

            var inbox = await context.Platform.SendAsync(session, HttpMethod.Get, "/api/notifications?limit=20", cancellationToken: context.Cancellation);
            if (inbox.Ok && inbox.Json.GetProperty("items").EnumerateArray().Any(item => item.GetProperty("template").GetString() == "payment_failed"))
            {
                told++;
            }
        }

        context.Check(Check.Equal("Customers whose money came back in full", refunded, count));
        context.Check(attempts.Count == count
            ? Check.AtLeast("Calls to K-Electric before giving up (fewest)", attempts.Min(), 3)
            : Check.That("Calls to K-Electric before giving up", false, "≥ 3", $"read for {attempts.Count} of {count}"));
        context.Check(refundSeconds.Count == count
            ? Check.AtMost("Refund after the final failure (slowest)", Math.Round(refundSeconds.Max(), 2), context.Value("refundSeconds"), " s")
            : Check.That("Refund after the final failure", false, $"≤ {context.Value("refundSeconds")} s", $"timed for {refundSeconds.Count} of {count}"));
        context.Check(Check.Equal("Customers told the payment failed", told, count));
    }
}

/// <summary>S3, double-tap on slow 3G: one transfer sent several times with one Idempotency-Key.</summary>
public sealed class DoubleTap : IScenario
{
    public ScenarioInfo Info => ScenarioCatalogue.S3;

    public async Task RunAsync(ScenarioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var copies = context.Int("copies");
        var jitter = context.Int("jitterMs");
        const long amount = 50_000;

        await context.StageAsync(5, "Signing up a sender and a recipient");
        var people = await Steps.CustomersAsync(context, 2, 1_000_000, 5, 30);
        var (sender, session) = people[0];
        var recipient = people[1].User;
        var debit = await Steps.TotalDebitAsync(context, session, amount);
        var before = await Steps.AvailableAsync(context, session);

        await context.StageAsync(35, $"Sending the same transfer {copies} times, each up to {jitter} ms late");
        var key = Platform.NewKey();
        var confirmation = await context.Platform.SendAsync(session, HttpMethod.Post, "/api/identity/mpin/confirm", new { mpin = sender.Mpin, idempotencyKey = key }, cancellationToken: context.Cancellation);
        var token = confirmation.String("confirmationToken") ?? throw new ScenarioException($"The MPIN was not confirmed: {confirmation}.");
        var body = new { toWalletNumber = recipient.Phone, amountPaisa = amount, note = "Scenario S3" };
        var headers = new Dictionary<string, string> { ["X-Mpin-Confirmation"] = token };
        var delays = Enumerable.Range(0, copies).Select(_ => context.Random.Next(0, jitter + 1)).ToList();
        var answers = await Task.WhenAll(delays.Select(async delay =>
        {
            await Task.Delay(TimeSpan.FromMilliseconds(delay), context.Clock, context.Cancellation);
            return await context.Platform.SendAsync(session, HttpMethod.Post, "/api/payments/p2p-transfers", body, key, headers, context.Cancellation);
        }));

        await context.StageAsync(60, "Waiting for the transfer to complete");
        var ids = answers.Where(answer => answer.Ok).Select(answer => answer.String("id")).OfType<string>().Distinct().ToList();
        if (ids.Count == 1)
        {
            await Steps.WaitForAsync(context, [(session, $"/api/payments/p2p-transfers/{ids[0]}")], new HashSet<string> { "Completed", "Failed" }, TimeSpan.FromSeconds(30), 60, 80);
        }

        await Task.Delay(TimeSpan.FromSeconds(1), context.Clock, context.Cancellation);
        var after = await Steps.AvailableAsync(context, session);
        var history = await context.Platform.SendAsync(session, HttpMethod.Get, "/api/wallets/me/transactions?limit=20", cancellationToken: context.Cancellation);
        var debits = history.Ok
            ? history.Json.GetProperty("items").EnumerateArray().Count(item => item.GetProperty("direction").GetString() == "Out" && item.GetProperty("type").GetString() == "P2PTransfer")
            : -1;

        // A repeat is answered either by the idempotency middleware (the first answer again, marked
        // Idempotent-Replayed) or by Payments itself (200 with the transfer the first copy created, not 202).
        context.Note($"Answers: {string.Join(", ", answers.Select(answer => $"{answer.Status}{(answer.Replayed ? " (replay)" : "")}"))}.");
        context.Check(Check.Equal("Copies answered", answers.Count(answer => answer.Ok), copies));
        context.Check(Check.Equal("Transfers created", ids.Count, 1));
        context.Check(Check.Equal("Copies that created a transfer (202, not replayed)", answers.Count(answer => answer.Status == 202 && !answer.Replayed), 1));
        context.Check(Check.Equal("Debits in the sender's history", debits, 1));
        context.Check(Check.Equal("Money taken from the sender (paisa)", before - after, debit));
    }
}

/// <summary>S4, race on the last Rs. 1,000: more transfers at once than the wallet can pay for.</summary>
public sealed class LastThousand : IScenario
{
    public ScenarioInfo Info => ScenarioCatalogue.S4;

    public async Task RunAsync(ScenarioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var attempts = context.Int("attempts");
        var balance = context.Long("balancePaisa");
        var amount = context.Long("amountPaisa");

        await context.StageAsync(5, "Signing up a wallet with the balance, and a recipient");
        var people = await Steps.CustomersAsync(context, 2, 0, 5, 20);
        var (_, session) = people[0];
        var recipient = people[1].User;
        var funded = await context.Platform.FundAsync(session, balance, context.Cancellation);
        if (!funded.Ok)
        {
            throw new ScenarioException($"Could not fund the wallet: {funded}.");
        }

        var debit = await Steps.TotalDebitAsync(context, session, amount);
        var affordable = balance / debit;
        context.Note(string.Create(CultureInfo.InvariantCulture, $"Each transfer takes {debit} paisa (fee and tax included): the wallet covers {affordable}."));

        // Fifty payments in a second is exactly what the velocity rule is for; it would refuse the burst before
        // the ledger saw it (found on the first live run: 40 fraud.blocked, 1 fraud.review). The race is the
        // ledger's to win here, so the rule is paused for this run and switched back on afterwards.
        await Steps.PauseFraudRuleAsync(context, "velocity-burst");

        await context.StageAsync(25, $"Confirming {attempts} transfers with the MPIN");
        var confirmed = new List<(string Key, string Token)>();
        foreach (var _ in Enumerable.Range(0, attempts))
        {
            var key = Platform.NewKey();
            var confirmation = await context.Platform.SendAsync(session, HttpMethod.Post, "/api/identity/mpin/confirm", new { mpin = session.User.Mpin, idempotencyKey = key }, cancellationToken: context.Cancellation);
            confirmed.Add((key, confirmation.String("confirmationToken") ?? throw new ScenarioException($"The MPIN was not confirmed: {confirmation}.")));
        }

        await context.StageAsync(45, $"{attempts} transfers at the same instant");
        var body = new { toWalletNumber = recipient.Phone, amountPaisa = amount, note = "Scenario S4" };
        using var gate = new SemaphoreSlim(0, attempts);
        var sends = confirmed.Select(async item =>
        {
            await gate.WaitAsync(context.Cancellation);
            return await context.Platform.SendAsync(session, HttpMethod.Post, "/api/payments/p2p-transfers", body, item.Key,
                new Dictionary<string, string> { ["X-Mpin-Confirmation"] = item.Token }, context.Cancellation);
        }).ToList();
        gate.Release(attempts);
        var answers = await Task.WhenAll(sends);

        await context.StageAsync(60, "Waiting for every transfer to finish");
        var accepted = answers.Where(answer => answer.Ok && answer.String("id") is not null).Select(answer => answer.String("id")!).ToList();
        var statuses = await Steps.WaitForAsync(context, [.. accepted.Select(id => (session, $"/api/payments/p2p-transfers/{id}"))],
            new HashSet<string> { "Completed", "Failed" }, TimeSpan.FromSeconds(60), 60, 90);
        var completed = statuses.Values.Count(status => status == "Completed");
        var after = await Steps.AvailableAsync(context, session);
        var errors = answers.Count(answer => answer.Status is 0 or >= 500);

        context.Note($"{accepted.Count} accepted, {answers.Length - accepted.Count} refused at once, {completed} completed.");
        context.Check(Check.Equal("Transfers that went through", completed, affordable));
        context.Check(Check.Equal("Balance left (paisa)", after, balance - (affordable * debit)));
        context.Check(Check.AtLeast("Balance never below zero (paisa)", after, 0));
        context.Check(Check.Equal("Platform errors", errors, 0));
    }
}
