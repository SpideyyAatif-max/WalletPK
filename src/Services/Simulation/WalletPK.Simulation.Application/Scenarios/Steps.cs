using System.Globalization;
using System.Text.Json;

namespace WalletPK.Simulation.Application.Scenarios;

/// <summary>Steps the scenarios share.</summary>
internal static class Steps
{
    /// <summary>Users made for one scenario: real accounts, but kept out of the traffic pool.</summary>
    public const string ScenarioProfile = "scenario";

    /// <summary>Signs up <paramref name="count"/> new customers and funds each with <paramref name="fundPaisa"/>.</summary>
    public static async Task<List<(VirtualUser User, Session Session)>> CustomersAsync(ScenarioContext context, int count, long fundPaisa, int fromProgress, int toProgress)
    {
        var made = new List<(VirtualUser, Session)>();
        var gate = new Lock();
        await Parallel.ForEachAsync(Enumerable.Range(0, count), new ParallelOptions { MaxDegreeOfParallelism = 8, CancellationToken = context.Cancellation }, async (_, token) =>
        {
            var user = await context.Pool.CreateAsync(ScenarioProfile, token, fund: false);
            var session = await context.Platform.SessionAsync(user, token);
            if (fundPaisa > 0)
            {
                var funded = await context.Platform.FundAsync(session, fundPaisa, token);
                if (!funded.Ok)
                {
                    throw new ScenarioException($"Could not fund {user.Phone}: {funded}.");
                }
            }

            lock (gate)
            {
                made.Add((user, session));
            }

            await context.ProgressAsync(fromProgress + ((toProgress - fromProgress) * made.Count / Math.Max(count, 1)));
        });

        return made;
    }

    /// <summary>A transfer to another wallet, confirmed with the MPIN. The payment's answer, or the refused confirmation.</summary>
    public static async Task<ApiCall> TransferAsync(ScenarioContext context, Session from, string toPhone, long amountPaisa, string? key = null)
    {
        var (confirmation, payment) = await context.Platform.ConfirmedAsync(
            from, HttpMethod.Post, "/api/payments/p2p-transfers", new { toWalletNumber = toPhone, amountPaisa, note = $"Scenario {context.Run.Scenario}" }, key ?? Platform.NewKey(), context.Cancellation);
        return payment ?? confirmation;
    }

    public static async Task<string?> StatusAsync(ScenarioContext context, Session session, string path) =>
        (await context.Platform.SendAsync(session, HttpMethod.Get, path, cancellationToken: context.Cancellation)).String("status");

    /// <summary>Polls each item until its status is one of <paramref name="final"/>; the last status of each.</summary>
    public static async Task<Dictionary<string, string?>> WaitForAsync(
        ScenarioContext context, IReadOnlyList<(Session Session, string Path)> items, IReadOnlySet<string> final, TimeSpan timeout, int fromProgress, int toProgress, Action<string, string?>? seen = null)
    {
        var statuses = items.ToDictionary(item => item.Path, _ => (string?)null);
        await context.WaitUntilAsync(async () =>
        {
            foreach (var (session, path) in items.Where(item => statuses[item.Path] is not { } status || !final.Contains(status)))
            {
                statuses[path] = await StatusAsync(context, session, path);
                seen?.Invoke(path, statuses[path]);
            }

            var done = statuses.Values.Count(status => status is not null && final.Contains(status));
            await context.ProgressAsync(fromProgress + ((toProgress - fromProgress) * done / Math.Max(items.Count, 1)));
            return done == items.Count;
        }, timeout, TimeSpan.FromSeconds(1));
        return statuses;
    }

    /// <summary>What a transfer of <paramref name="amountPaisa"/> takes from the wallet (fee and tax included).</summary>
    public static async Task<long> TotalDebitAsync(ScenarioContext context, Session session, long amountPaisa)
    {
        var quote = await context.Platform.SendAsync(session, HttpMethod.Get, $"/api/wallets/transfers/quote?amountPaisa={amountPaisa.ToString(CultureInfo.InvariantCulture)}", cancellationToken: context.Cancellation);
        return quote.Ok ? Platform.Paisa(quote.Json, "totalDebit") : throw new ScenarioException($"No fee quote: {quote}.");
    }

    public static async Task<long> AvailableAsync(ScenarioContext context, Session session) =>
        await context.Platform.AvailableAsync(session, context.Cancellation) ?? throw new ScenarioException($"Could not read {session.User.Phone}'s balance.");

    /// <summary>
    /// Switches a fraud rule off for the rest of the scenario (as compliance staff would, through the rules
    /// API) and switches it back on when the scenario ends, however it ends. For scenarios that test something
    /// a rule would otherwise stop first, such as S4's burst, which the velocity rule rightly refuses.
    /// </summary>
    public static async Task PauseFraudRuleAsync(ScenarioContext context, string ruleId)
    {
        var staff = await context.StaffAsync();
        var path = $"/api/fraud/rules/{Uri.EscapeDataString(ruleId)}";
        var rule = await context.Platform.SendAsync(staff, HttpMethod.Get, path, cancellationToken: context.Cancellation);
        if (!rule.Ok)
        {
            throw new ScenarioException($"Could not read the fraud rule {ruleId}: {rule}.");
        }

        if (rule.Json.TryGetProperty("enabled", out var enabled) && enabled.ValueKind == JsonValueKind.False)
        {
            return;
        }

        var paused = await context.Platform.SendAsync(staff, HttpMethod.Put, path, new { enabled = false }, cancellationToken: context.Cancellation);
        if (!paused.Ok)
        {
            throw new ScenarioException($"Could not pause the fraud rule {ruleId}: {paused}.");
        }

        context.Event("chaos", $"Fraud rule {ruleId} paused for this run.");
        context.OnRestore($"the fraud rule {ruleId}", async () =>
        {
            var resumed = await context.Platform.SendAsync(staff, HttpMethod.Put, path, new { enabled = true }, cancellationToken: CancellationToken.None);
            context.Event(resumed.Ok ? "chaos" : "error", resumed.Ok ? $"Fraud rule {ruleId} back on." : $"Could not switch the fraud rule {ruleId} back on: {resumed}.");
        });

        // Every fraud instance reloads its rules on a change notice; give it a moment.
        await Task.Delay(TimeSpan.FromSeconds(2), context.Clock, context.Cancellation);
    }

    /// <summary>A saga's detail as staff see it in the Saga explorer.</summary>
    public static async Task<JsonElement?> SagaAsync(ScenarioContext context, string service, string id)
    {
        var staff = await context.StaffAsync();
        var saga = await context.Platform.SendAsync(staff, HttpMethod.Get, $"/api/{service}/ops/sagas/{id}", cancellationToken: context.Cancellation);
        return saga.Ok ? saga.Json : null;
    }

    public static string Seconds(double seconds) => string.Create(CultureInfo.InvariantCulture, $"{seconds:0.##} s");
}
