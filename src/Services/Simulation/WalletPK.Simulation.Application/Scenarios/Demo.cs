using System.Globalization;
using System.Text.Json;
using WalletPK.Simulation.Domain;

namespace WalletPK.Simulation.Application.Scenarios;

/// <summary>
/// Demo data (M16.3): fills a fresh install through the public API, as real phones would, so every screen has
/// something to show. The virtual user pool and a stretch of everyday payments, then one of each story the
/// operations screens exist for:
/// <list type="bullet">
/// <item>customers who never verified their CNIC (L0, low limits);</item>
/// <item>an account frozen by compliance with a fraud case open, after a burst of payments to strangers;</item>
/// <item>a customer who just changed phones (the network recorded a SIM change; the new phone is in its cooling-off);</item>
/// <item>a K-Electric bill the biller took but never confirmed (consumer number ending 3333): it waits for a person;</item>
/// <item>a reconciliation break in today's Jazz settlement file.</item>
/// </list>
/// Nothing is put back afterwards except the mock providers' test settings: the data is the point. Run it again to add more.
/// </summary>
public sealed class DemoData : IScenario
{
    public ScenarioInfo Info => ScenarioCatalogue.Demo;

    public async Task RunAsync(ScenarioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var customers = context.Int("customers");
        var unverified = context.Int("unverified");
        var seconds = context.Int("trafficSeconds");
        var tps = context.Value("tps");

        await context.StageAsync(2, $"Signing up {customers:N0} virtual users (students, salaried, shopkeepers and agents)");
        await context.Pool.GrowAsync(customers, null, context.Cancellation);
        var population = context.Pool.Active();
        var byProfile = population.GroupBy(user => user.Profile).ToDictionary(group => group.Key, group => group.Count());
        context.Check(Check.AtLeast("Virtual users ready", population.Count, customers));
        context.Note($"The pool: {string.Join(", ", byProfile.Select(pair => $"{pair.Value} {pair.Key}"))}.");
        var payees = population.Where(user => user.Profile is Profiles.Student or Profiles.Salaried).ToList();
        if (payees.Count < 3)
        {
            throw new ScenarioException("The pool needs at least three students or salaried users to pay.");
        }

        await context.StageAsync(25, $"{unverified} customers who never verified their CNIC");
        var lowTier = 0;
        for (var index = 0; index < unverified; index++)
        {
            var user = await context.Pool.CreateAsync(Steps.ScenarioProfile, context.Cancellation, fund: false, kyc: false);
            var session = await context.Platform.SessionAsync(user, context.Cancellation);
            var funded = await context.Platform.FundAsync(session, 300_000, context.Cancellation);
            if (funded.Ok && (await Steps.TransferAsync(context, session, payees[context.Random.Next(payees.Count)].Phone, 50_000)).Ok)
            {
                lowTier++;
            }
        }

        context.Check(Check.Equal("L0 customers with a payment", lowTier, unverified));

        if (seconds > 0)
        {
            await context.StageAsync(30, string.Create(CultureInfo.InvariantCulture, $"{seconds} s of everyday payments at {tps:0.#} a second"));
            var plan = new TrafficPlan(tps, Math.Min(10, seconds / 3), seconds, MaxConcurrency: (int)Math.Clamp(tps * 4, 50, 1_000), TrackCompletionRate: 0.1);
            var started = await context.Engine.StartAsync(plan, context.Actor, context.Run, context.Cancellation);
            if (started.IsFailure)
            {
                throw new ScenarioException(started.Error.Message);
            }

            while (!context.Engine.IsIdle)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), context.Clock, context.Cancellation);
                await context.ProgressAsync(30 + (int)(30 * Math.Min(context.Engine.Snapshot().ElapsedSeconds / seconds, 1)));
            }

            var statistics = context.Engine.Statistics!;
            context.Run.Actions = [.. statistics.Summary()];
            context.Run.Timeline = [.. statistics.Timeline()];
            context.Run.Flows = [.. statistics.Flows()];
            var accepted = context.Run.Actions.Where(action => !action.Action.Contains('.', StringComparison.Ordinal)).Sum(action => action.Succeeded);
            context.Check(Check.AtLeast("Everyday actions accepted", accepted, (long)Math.Floor(seconds * tps * 0.5)));
        }

        var staff = await context.StaffAsync();
        await context.StageAsync(62, "A burst of payments to strangers, then compliance freezes the account and opens a case");
        var frozen = await FraudStoryAsync(context, staff, payees);
        context.Check(Check.That("Account frozen with a fraud case open", frozen is not null, "frozen, case open", frozen ?? "not frozen"));

        await context.StageAsync(70, "A customer changes phones (the network records a SIM change)");
        context.Check(Check.That("A customer on a new phone after a SIM change", await PhoneChangeStoryAsync(context), "new phone trusted, SIM change on record", "as expected"));

        await context.StageAsync(76, "A K-Electric bill the biller takes but never confirms");
        var stuck = await StuckBillStoryAsync(context);
        context.Check(Check.That("A bill waiting for the biller to confirm", stuck is "Processing" or "PendingVerification", "Processing (Dead letters after 10 minutes)", stuck ?? "none"));

        await context.StageAsync(82, "Jazz top-ups, then a reconciliation break in today's settlement file");
        var breaks = await ReconciliationStoryAsync(context, staff);
        context.Check(Check.AtLeast("Reconciliation breaks to work", breaks, 2));
    }

    /// <summary>Six quick payments to strangers, a case with a note, and a freeze. Returns "case {id}" once frozen.</summary>
    private static async Task<string?> FraudStoryAsync(ScenarioContext context, Session staff, IReadOnlyList<VirtualUser> payees)
    {
        var (suspect, session) = (await Steps.CustomersAsync(context, 1, 4_000_000, 62, 63))[0];
        var refused = 0;
        foreach (var payee in payees.OrderBy(_ => context.Random.Next()).Take(6))
        {
            if (!(await Steps.TransferAsync(context, session, payee.Phone, context.Random.Next(30, 60) * 10_000L)).Ok)
            {
                refused++;
            }
        }

        context.Note($"{suspect.Name} ({suspect.Phone}) sent six payments to strangers in a minute; the fraud engine held or refused {refused}.");
        var opened = await context.Platform.SendAsync(staff, HttpMethod.Post, "/api/fraud/cases", new { userId = suspect.Id, title = "Possible account takeover: payments to strangers" }, cancellationToken: context.Cancellation);
        var caseId = opened.Ok ? opened.Json.GetProperty("case").GetProperty("id").GetString() : null;
        if (caseId is null)
        {
            context.Event("warning", $"The fraud case was refused: {opened}.");
            return null;
        }

        await context.Platform.SendAsync(staff, HttpMethod.Post, $"/api/fraud/cases/{caseId}/notes",
            new { text = "Customer says they did not make these payments. Called on the registered number; waiting for CNIC copy." }, cancellationToken: context.Cancellation);
        var freeze = await context.Platform.SendAsync(staff, HttpMethod.Post, $"/api/fraud/accounts/{suspect.Id}/freeze",
            new { reason = $"Payments to strangers the customer disputes (case {caseId[..8]})" }, cancellationToken: context.Cancellation);
        var account = await context.Platform.SendAsync(staff, HttpMethod.Get, $"/api/fraud/accounts/{suspect.Id}", cancellationToken: context.Cancellation);
        var isFrozen = freeze.Ok && account.Ok && account.Json.GetProperty("frozen").GetBoolean();
        if (isFrozen)
        {
            context.Note($"Compliance froze {suspect.Phone} and opened case {caseId[..8]}.");
        }

        return isFrozen ? $"case {caseId[..8]}" : null;
    }

    /// <summary>The network records a SIM change two hours ago, then the customer signs in on a new phone.</summary>
    private static async Task<bool> PhoneChangeStoryAsync(ScenarioContext context)
    {
        var (user, _) = (await Steps.CustomersAsync(context, 1, 1_500_000, 70, 72))[0];
        var path = $"/admin/telcos/sim-changes/{Uri.EscapeDataString(user.Phone)}";
        var recorded = await context.Providers.AdminAsync(HttpMethod.Put, path, new { changedAt = context.Clock.GetUtcNow().AddHours(-2) }, context.Cancellation);
        if (!recorded.Ok)
        {
            context.Event("warning", $"The mock networks did not record the SIM change: {recorded}.");
            return false;
        }

        // The network's record stays (the next check would still see the swap); Identity has it on the device anyway.
        var newPhone = await context.Platform.LogInAsync(user, $"sim-{Guid.NewGuid():N}", context.Cancellation);
        var devices = await context.Platform.SendAsync(newPhone, HttpMethod.Get, "/api/identity/devices", cancellationToken: context.Cancellation);
        var count = devices.Ok && devices.Json.ValueKind == JsonValueKind.Array ? devices.Json.GetArrayLength() : 0;
        context.Note($"{user.Name} ({user.Phone}) signed in on a new phone two hours after a SIM change; texted codes cannot confirm payments there.");
        return count >= 2;
    }

    /// <summary>Pays a K-Electric bill whose consumer number ends 3333: the biller takes it and never says so.</summary>
    private static async Task<string?> StuckBillStoryAsync(ScenarioContext context)
    {
        var (_, session) = (await Steps.CustomersAsync(context, 1, 6_000_000, 76, 78))[0];
        var consumer = TestData.ConsumerNumber(context.Random, "KE")[..^4] + "3333";
        var inquiry = await context.Platform.SendAsync(session, HttpMethod.Post, "/api/bills/inquiry", new { biller = "KE", consumerNumber = consumer }, cancellationToken: context.Cancellation);
        if (!inquiry.Ok || inquiry.Long("payablePaisa") is not { } payable)
        {
            context.Event("warning", $"The K-Electric bill inquiry failed: {inquiry}.");
            return null;
        }

        var payment = await context.Platform.SendAsync(session, HttpMethod.Post, "/api/bills/payments",
            new { biller = "KE", consumerNumber = consumer, amountPaisa = payable, customerName = inquiry.String("customerName") }, Platform.NewKey(), cancellationToken: context.Cancellation);
        if (!payment.Ok || payment.String("id") is not { } id)
        {
            context.Event("warning", $"The bill payment was refused: {payment}.");
            return null;
        }

        await Task.Delay(TimeSpan.FromSeconds(5), context.Clock, context.Cancellation);
        var status = await Steps.StatusAsync(context, session, $"/api/bills/payments/{id}");
        context.Note($"K-Electric bill {consumer} ({payable / 100m:N2} rupees): paid at the biller, never confirmed. It shows under Dead letters as \"pending verification\" after 10 minutes; confirm it there.");
        return status;
    }

    /// <summary>Jazz top-ups, a missing entry and a wrong amount planted in today's file, then Jazz reconciled.</summary>
    private static async Task<int> ReconciliationStoryAsync(ScenarioContext context, Session staff)
    {
        var (_, session) = (await Steps.CustomersAsync(context, 1, 2_000_000, 82, 84))[0];
        var topUps = new List<string>();
        for (var index = 0; index < 4; index++)
        {
            var answer = await context.Platform.SendAsync(session, HttpMethod.Post, "/api/topups",
                new { msisdn = TestData.Local(TestData.Mobile(context.Random, "JAZZ")), amountPaisa = (long)context.Random.Next(4, 21) * 5_000 }, Platform.NewKey(), cancellationToken: context.Cancellation);
            if (answer.Ok && answer.String("id") is { } id)
            {
                topUps.Add(id);
            }
        }

        await Steps.WaitForAsync(context, [.. topUps.Select(id => (session, $"/api/topups/{id}"))], new HashSet<string> { "Completed", "Failed" }, TimeSpan.FromSeconds(60), 84, 88);
        await context.WaitUntilAsync(async () =>
        {
            foreach (var id in topUps)
            {
                if (!(await context.Platform.SendAsync(staff, HttpMethod.Get, $"/api/reconciliation/payments/{id}", cancellationToken: context.Cancellation)).Ok)
                {
                    return false;
                }
            }

            return true;
        }, TimeSpan.FromSeconds(60), TimeSpan.FromSeconds(1));

        var today = DateOnly.FromDateTime(context.Clock.GetUtcNow().ToOffset(TimeSpan.FromHours(5)).DateTime);
        var path = $"/admin/settlement/telcos/JAZZ/{Platform.Date(today)}";
        var planted = await context.Providers.AdminAsync(HttpMethod.Put, $"{path}/mismatches", new { missing = 1, duplicate = 0, amountMismatch = 1, unknown = 0 }, context.Cancellation);
        if (!planted.Ok)
        {
            context.Event("warning", $"The mock providers refused the mismatches: {planted}.");
            return 0;
        }

        try
        {
            context.Event("chaos", "Planted in Jazz's file for today: one top-up left out, one with the wrong amount");
            var run = await context.Platform.SendAsync(staff, HttpMethod.Post, "/api/reconciliation/runs", new { date = Platform.Date(today), parties = new[] { "telco:JAZZ" } }, cancellationToken: context.Cancellation);
            if (!run.Ok)
            {
                context.Event("warning", $"Reconciliation refused the run: {run}.");
                return 0;
            }

            var runId = run.Json[0].GetProperty("id").GetString();
            var detail = await context.Platform.SendAsync(staff, HttpMethod.Get, $"/api/reconciliation/runs/{runId}", cancellationToken: context.Cancellation);
            var breaks = detail.Ok
                ? detail.Json.GetProperty("breaks").EnumerateArray().Count(item => item.GetProperty("status").GetString() != "Cleared")
                : 0;
            context.Note($"Reconciling Jazz for today found {breaks} break(s) to work under Reconciliation.");
            return breaks;
        }
        finally
        {
            // The file goes back to what Jazz really settled; the breaks found stay for someone to work.
            await context.Providers.AdminAsync(HttpMethod.Delete, $"{path}/mismatches", null, CancellationToken.None);
        }
    }
}
