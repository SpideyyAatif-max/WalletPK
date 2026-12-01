using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using WalletPK.Simulation.Domain;

namespace WalletPK.Simulation.Application.Scenarios;

/// <summary>
/// S5, bank outage during Raast transfers: HBL goes down with transfers in flight; more arrive during the outage;
/// it comes back. Nothing may be lost or paid twice.
/// </summary>
public sealed class BankOutage : IScenario
{
    public ScenarioInfo Info => ScenarioCatalogue.S5;

    public async Task RunAsync(ScenarioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var count = context.Int("transfers");
        var outage = context.Int("outageSeconds");
        const long amount = 100_000;

        // A new device may send at most Rs. 5,000 at a time; a few transfers each stays well inside every limit.
        var senders = Math.Max(1, (count + 3) / 4);
        await context.StageAsync(2, $"Signing up {senders} senders");
        var people = await Steps.CustomersAsync(context, senders, 2_000_000, 2, 15);
        var debit = await Steps.TotalDebitAsync(context, people[0].Session, amount);
        var before = new Dictionary<Guid, long>();
        foreach (var (user, session) in people)
        {
            before[user.Id] = await Steps.AvailableAsync(context, session);
        }

        var transfers = new List<(Session Session, string Id)>();
        async Task SendAsync(int index)
        {
            var (_, session) = people[index % people.Count];
            var body = new { toIban = TestData.Iban(context.Random, "HBL"), amountPaisa = amount, beneficiaryTitle = TestData.Name(context.Random), note = "Scenario S5" };
            var (confirmation, payment) = await context.Platform.ConfirmedAsync(session, HttpMethod.Post, "/api/payments/bank-transfers", body, Platform.NewKey(), context.Cancellation);
            var answer = payment ?? confirmation;
            transfers.Add(answer.Ok && answer.String("id") is { } id ? (session, id) : throw new ScenarioException($"A transfer to HBL was refused: {answer}."));
        }

        var half = count / 2;
        await context.StageAsync(15, $"Sending {half} transfers to HBL");
        for (var index = 0; index < half; index++)
        {
            await SendAsync(index);
        }

        await context.StageAsync(25, $"HBL goes down for {outage} s");
        await context.FaultAsync("bank:HBL", new ProviderFault(Outage: true, DurationSeconds: outage));
        var outageEnds = context.Clock.GetUtcNow().AddSeconds(outage);

        await context.StageAsync(30, $"Sending {count - half} more during the outage");
        for (var index = half; index < count; index++)
        {
            await SendAsync(index);
        }

        await context.StageAsync(35, "Watching the transfers queue, and drain once HBL is back");
        var queued = new ConcurrentDictionary<string, byte>();
        var drain = TimeSpan.FromSeconds(outage + context.Value("drainSeconds"));
        var statuses = await Steps.WaitForAsync(context, [.. transfers.Select(transfer => (transfer.Session, $"/api/payments/bank-transfers/{transfer.Id}"))],
            new HashSet<string> { "Completed", "Failed" }, drain, 35, 85, (path, status) =>
            {
                if (status == "Queued")
                {
                    queued[path] = 0;
                }
            });
        context.Note(string.Create(CultureInfo.InvariantCulture, $"HBL was back at {outageEnds:HH:mm:ss} UTC; the last transfer finished at {context.Clock.GetUtcNow():HH:mm:ss} UTC."));

        await context.StageAsync(85, "Checking HBL's settlement file");
        var file = await context.Providers.SettlementFileAsync("banks", "HBL", DateOnly.FromDateTime(context.Clock.GetUtcNow().ToOffset(TimeSpan.FromHours(5)).DateTime), context.Cancellation) ?? "";
        var listed = file.Split('\n').Where(line => line.StartsWith("D,", StringComparison.Ordinal)).Select(line => line.Split(',')[2]).ToList();
        var ids = transfers.Select(transfer => transfer.Id).ToList();
        var settledOnce = ids.Count(id => listed.Count(client => string.Equals(client, id, StringComparison.OrdinalIgnoreCase)) == 1);
        var settledTwice = ids.Count(id => listed.Count(client => string.Equals(client, id, StringComparison.OrdinalIgnoreCase)) > 1);

        var debited = 0L;
        foreach (var (user, session) in people)
        {
            debited += before[user.Id] - await Steps.AvailableAsync(context, session);
        }

        context.Check(Check.Equal("Transfers completed (none lost)", statuses.Values.Count(status => status == "Completed"), count));
        context.Check(Check.AtLeast("Transfers that queued while HBL was down", queued.Count, 1));
        context.Check(Check.Equal("Settled exactly once at HBL", settledOnce, count));
        context.Check(Check.Equal("Settled twice at HBL", settledTwice, 0));
        context.Check(Check.Equal("Money taken from the senders (paisa)", debited, count * debit));
    }
}

/// <summary>S7, broker crash: Kafka is stopped while transfers keep coming, then started again.</summary>
public sealed class BrokerCrash(ContainerNames names) : IScenario
{
    public ScenarioInfo Info => ScenarioCatalogue.S7;

    public async Task RunAsync(ScenarioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var outage = context.Int("outageSeconds");
        var tps = context.Value("tps");

        // Ordinary customers, so the fraud rules let the money through and only Kafka is on trial (first live
        // run: five senders at 5 a second were reviewed by the velocity rule, and five senders to every
        // recipient asked for step-ups). Each sender sends fewer than nine a minute, to one regular contact,
        // and nobody is paid by more than four people.
        var senderCount = Math.Max(5, (int)Math.Ceiling(tps * 60 / 7));
        var recipientCount = (senderCount + 3) / 4;
        await context.StageAsync(2, $"Signing up {senderCount} senders and {recipientCount} recipients");
        var people = await Steps.CustomersAsync(context, senderCount + recipientCount, 3_000_000, 2, 15);
        var senders = people.Take(senderCount).ToList();
        var recipients = people.Skip(senderCount).ToList();
        var start = context.Clock.GetUtcNow();

        var sent = new ConcurrentBag<(Session Session, string Id, VirtualUser Recipient, bool DuringOutage)>();
        var refused = 0;
        var outageOn = false;
        var turn = -1L;
        using var stopping = CancellationTokenSource.CreateLinkedTokenSource(context.Cancellation);
        var traffic = Task.Run(async () =>
        {
            var interval = TimeSpan.FromSeconds(1 / tps);
            while (!stopping.IsCancellationRequested)
            {
                var index = (int)(Interlocked.Increment(ref turn) % senders.Count);
                var (_, session) = senders[index];
                var recipient = recipients[index / 4].User;
                var during = Volatile.Read(ref outageOn);
                _ = Task.Run(async () =>
                {
                    var answer = await Steps.TransferAsync(context, session, recipient.Phone, 10_000);
                    if (answer.Ok && answer.String("id") is { } id)
                    {
                        sent.Add((session, id, recipient, during));
                    }
                    else
                    {
                        Interlocked.Increment(ref refused);
                    }
                }, CancellationToken.None);
                await Task.Delay(interval, context.Clock, stopping.Token).ContinueWith(_ => { }, TaskScheduler.Default);
            }
        }, CancellationToken.None);

        try
        {
            await context.StageAsync(15, "Traffic flowing");
            await Task.Delay(TimeSpan.FromSeconds(10), context.Clock, context.Cancellation);

            await context.StageAsync(25, $"Kafka stopped for {outage} s; traffic continues");
            await context.StopContainerAsync(names.Kafka);
            Volatile.Write(ref outageOn, true);
            await Task.Delay(TimeSpan.FromSeconds(outage), context.Clock, context.Cancellation);

            await context.StageAsync(55, "Kafka started again");
            await context.StartContainerAsync(names.Kafka);
            Volatile.Write(ref outageOn, false);
            await Task.Delay(TimeSpan.FromSeconds(10), context.Clock, context.Cancellation);
        }
        finally
        {
            await stopping.CancelAsync();
            await traffic;
        }

        await context.StageAsync(65, "Waiting for every payment to complete and be announced");
        await Task.Delay(TimeSpan.FromSeconds(2), context.Clock, context.Cancellation);
        var transfers = sent.ToList();
        var catchUp = TimeSpan.FromSeconds(context.Value("catchUpSeconds"));
        var caughtUpFrom = context.Clock.GetUtcNow();
        var statuses = await Steps.WaitForAsync(context, [.. transfers.Select(transfer => (transfer.Session, $"/api/payments/p2p-transfers/{transfer.Id}"))],
            new HashSet<string> { "Completed", "Failed" }, catchUp, 65, 85);
        var completed = transfers.Where(transfer => statuses[$"/api/payments/p2p-transfers/{transfer.Id}"] == "Completed").ToList();

        // Each completed transfer is announced to its recipient: that notification comes over Kafka (ledger.events).
        var expected = completed.GroupBy(transfer => transfer.Recipient.Id).ToDictionary(group => group.Key, group => group.Count());
        var announced = 0;
        await context.WaitUntilAsync(async () =>
        {
            announced = 0;
            foreach (var (user, session) in recipients.Where(recipient => expected.ContainsKey(recipient.User.Id)))
            {
                var inbox = await context.Platform.SendAsync(session, HttpMethod.Get, "/api/notifications?limit=200", cancellationToken: context.Cancellation);
                var received = inbox.Ok
                    ? inbox.Json.GetProperty("items").EnumerateArray().Count(item => item.GetProperty("template").GetString() == "money_received" && item.GetProperty("createdAt").GetDateTimeOffset() >= start)
                    : 0;
                announced += Math.Min(received, expected[user.Id]);
            }

            await context.ProgressAsync(85 + (10 * announced / Math.Max(completed.Count, 1)));
            return announced >= completed.Count;
        }, catchUp - (context.Clock.GetUtcNow() - caughtUpFrom), TimeSpan.FromSeconds(2));

        context.Note($"{transfers.Count} transfers accepted ({transfers.Count(transfer => transfer.DuringOutage)} while Kafka was down), {refused} refused.");
        context.Check(Check.AtLeast("Transfers accepted while Kafka was down", transfers.Count(transfer => transfer.DuringOutage), 1));
        context.Check(Check.Equal("Accepted transfers completed (none lost)", completed.Count, transfers.Count));
        context.Check(Check.Equal("Recipients told (events delivered after recovery)", announced, completed.Count));
        context.Check(Check.AtMost("Time to catch up", Math.Round((context.Clock.GetUtcNow() - caughtUpFrom).TotalSeconds, 1), context.Value("catchUpSeconds"), " s"));
    }
}

/// <summary>The platform's container names (they differ only if docker compose was configured differently).</summary>
/// <param name="Kafka">The broker.</param>
public sealed record ContainerNames(string Kafka);

/// <summary>S8, end-of-day reconciliation: mismatches planted in Jazz's settlement file must all be found.</summary>
public sealed class EndOfDayRecon : IScenario
{
    public ScenarioInfo Info => ScenarioCatalogue.S8;

    public async Task RunAsync(ScenarioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var count = context.Int("topUps");

        await context.StageAsync(2, "Signing up customers");
        var people = await Steps.CustomersAsync(context, Math.Max(2, count / 4), 1_000_000, 2, 15);

        await context.StageAsync(15, $"{count} top-ups through Jazz");
        var topUps = new List<(Session Session, string Id)>();
        for (var index = 0; index < count; index++)
        {
            var (_, session) = people[index % people.Count];
            var answer = await context.Platform.SendAsync(session, HttpMethod.Post, "/api/topups",
                new { msisdn = TestData.Local(TestData.Mobile(context.Random, "JAZZ")), amountPaisa = (long)context.Random.Next(1, 21) * 5_000 }, Platform.NewKey(), cancellationToken: context.Cancellation);
            topUps.Add(answer.Ok && answer.String("id") is { } id ? (session, id) : throw new ScenarioException($"A top-up was refused: {answer}."));
        }

        var statuses = await Steps.WaitForAsync(context, [.. topUps.Select(topUp => (topUp.Session, $"/api/topups/{topUp.Id}"))], new HashSet<string> { "Completed", "Failed" }, TimeSpan.FromSeconds(60), 15, 35);
        if (statuses.Values.Any(status => status != "Completed"))
        {
            throw new ScenarioException("Not every top-up completed; reconciliation needs a clean day to plant mismatches in.");
        }

        // Reconciliation must have seen them (it follows topup.events).
        var staff = await context.StaffAsync();
        await context.StageAsync(35, "Waiting for reconciliation to see them");
        var seen = await context.WaitUntilAsync(async () =>
        {
            foreach (var (_, id) in topUps)
            {
                if (!(await context.Platform.SendAsync(staff, HttpMethod.Get, $"/api/reconciliation/payments/{id}", cancellationToken: context.Cancellation)).Ok)
                {
                    return false;
                }
            }

            return true;
        }, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(1));
        if (!seen)
        {
            throw new ScenarioException("Reconciliation did not see the top-ups within a minute (is it running?).");
        }

        var today = DateOnly.FromDateTime(context.Clock.GetUtcNow().ToOffset(TimeSpan.FromHours(5)).DateTime);
        var path = $"/admin/settlement/telcos/JAZZ/{Platform.Date(today)}";
        await context.StageAsync(45, "Planting mismatches in Jazz's settlement file");
        var plan = new { missing = context.Int("missing"), duplicate = context.Int("duplicate"), amountMismatch = context.Int("amountMismatch"), unknown = context.Int("unknown") };
        var planted = await context.Providers.AdminAsync(HttpMethod.Put, $"{path}/mismatches", plan, context.Cancellation);
        if (!planted.Ok)
        {
            throw new ScenarioException($"The mock providers refused the mismatches: {planted}.");
        }

        context.Event("chaos", $"Planted in Jazz's file: {plan.missing} missing, {plan.duplicate} duplicate, {plan.amountMismatch} wrong amount, {plan.unknown} unknown");
        try
        {
            var key = (await context.Providers.AdminAsync(HttpMethod.Get, $"{path}/injected", null, context.Cancellation)).Json;

            await context.StageAsync(60, "Reconciling Jazz for today");
            var started = await context.Platform.SendAsync(staff, HttpMethod.Post, "/api/reconciliation/runs", new { date = Platform.Date(today), parties = new[] { "telco:JAZZ" } }, cancellationToken: context.Cancellation);
            if (!started.Ok)
            {
                throw new ScenarioException($"Reconciliation refused the run: {started}.");
            }

            var runId = started.Json[0].GetProperty("id").GetString();
            var detail = (await context.Platform.SendAsync(staff, HttpMethod.Get, $"/api/reconciliation/runs/{runId}", cancellationToken: context.Cancellation)).Json;
            var breaks = detail.GetProperty("breaks").EnumerateArray()
                .Where(item => item.GetProperty("lastRunId").GetString() == runId && item.GetProperty("status").GetString() != "Cleared")
                .ToList();

            await context.StageAsync(90, "Comparing with the answer key");
            HashSet<string> Found(string kind) => [.. breaks.Where(item => item.GetProperty("kind").GetString() == kind).Select(item => item.GetProperty("providerReference").GetString() ?? "")];
            static IEnumerable<string> Strings(JsonElement array) => array.EnumerateArray().Select(item => item.ValueKind == JsonValueKind.String ? item.GetString()! : item.GetProperty("providerReference").GetString()!);

            void Compare(string name, string kind, IEnumerable<string> expected)
            {
                var wanted = expected.ToHashSet(StringComparer.Ordinal);
                var found = Found(kind);
                var hits = wanted.Count(found.Contains);
                context.Check(Check.That(name, hits == wanted.Count, $"all {wanted.Count} found as {kind}", $"{hits} of {wanted.Count}"));
            }

            Compare("Missing entries found", "MissingAtProvider", Strings(key.GetProperty("missing")));
            Compare("Duplicates found", "Duplicate", Strings(key.GetProperty("duplicate")));
            Compare("Wrong amounts found", "AmountMismatch", Strings(key.GetProperty("amountMismatch")));
            Compare("Unknown entries found", "UnknownToUs", Strings(key.GetProperty("unknown")));

            var amounts = key.GetProperty("amountMismatch").EnumerateArray().ToList();
            var right = amounts.Count(planted => breaks.Any(item => item.GetProperty("kind").GetString() == "AmountMismatch"
                && item.GetProperty("providerReference").GetString() == planted.GetProperty("providerReference").GetString()
                && item.GetProperty("providerAmountPaisa").GetInt64() == planted.GetProperty("reportedPaisa").GetInt64()
                && item.GetProperty("ourAmountPaisa").GetInt64() == planted.GetProperty("actualPaisa").GetInt64()));
            context.Check(Check.Equal("Wrong amounts with both amounts right", right, amounts.Count));

            var plantedCount = key.GetProperty("missing").GetArrayLength() + key.GetProperty("duplicate").GetArrayLength() + amounts.Count + key.GetProperty("unknown").GetArrayLength();
            if (breaks.Count > plantedCount)
            {
                context.Note($"Reconciliation also found {breaks.Count - plantedCount} break(s) that were not planted (other traffic today).");
            }
        }
        finally
        {
            await context.Providers.AdminAsync(HttpMethod.Delete, $"{path}/mismatches", null, CancellationToken.None);
        }
    }
}
