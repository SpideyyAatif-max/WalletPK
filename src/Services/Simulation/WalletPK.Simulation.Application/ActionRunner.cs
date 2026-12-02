using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using WalletPK.Simulation.Domain;

namespace WalletPK.Simulation.Application;

/// <summary>Counts every action for the dashboards (OpenTelemetry), next to the run's own statistics.</summary>
public interface ISimulationTelemetry
{
    void Action(string action, Outcome outcome, TimeSpan duration);
}

/// <summary>What one action needs from the run it belongs to.</summary>
/// <param name="Statistics">Where results go.</param>
/// <param name="Population">Everyone taking part (recipients, shops and customers are picked from them).</param>
/// <param name="TrackCompletionRate">The share of transfers followed to completion.</param>
public sealed record ActionContext(RunStatistics Statistics, IReadOnlyList<VirtualUser> Population, double TrackCompletionRate);

/// <summary>
/// Carries out one action for one virtual user, the way the app would (M13.2): an MPIN confirmation before a
/// transfer, a bill inquiry before paying it, a QR code from the shop before the scan. Each call's latency and
/// outcome is recorded; a wallet that runs dry is topped up again (as a salary would), and a user the fraud
/// engine froze is taken out of the traffic.
/// </summary>
public sealed class ActionRunner(Platform platform, UserPool pool, ISimulationTelemetry telemetry, TimeProvider timeProvider)
{
    private static readonly string[] Networks = ["JAZZ", "ZONG", "TELENOR", "UFONE"];
    private static readonly string[] Billers = ["KE", "LESCO", "SNGPL", "PTCL"];
    private static readonly string[] Notes = ["Ammi ke liye", "Rent", "Fees", "Dinner", "Groceries", "Eid", "Petrol", "Shukriya"];

    private readonly ConcurrentDictionary<Guid, byte> _refilling = new();

    /// <summary>Whether <paramref name="user"/> can do <paramref name="action"/> at all.</summary>
    public static bool CanDo(VirtualUser user, ActionKind action)
    {
        ArgumentNullException.ThrowIfNull(user);
        return action switch
        {
            ActionKind.CashIn => user.Profile == Profiles.Agent && user.AgentId is not null,
            _ => user.Profile != Profiles.Agent || action == ActionKind.CheckBalance,
        };
    }

    public async Task RunAsync(ActionKind action, VirtualUser user, ActionContext context, Random random, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(user);
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(random);
        try
        {
            var session = await platform.SessionAsync(user, cancellationToken);
            var profile = Profiles.Find(user.Profile) ?? Profiles.SalariedProfile;
            switch (action)
            {
                case ActionKind.P2PTransfer:
                    await TransferAsync(session, profile, context, random, cancellationToken);
                    break;
                case ActionKind.BankTransfer:
                    await BankTransferAsync(session, profile, context, random, cancellationToken);
                    break;
                case ActionKind.BillPayment:
                    await BillAsync(session, context, random, cancellationToken);
                    break;
                case ActionKind.TopUp:
                    await TopUpAsync(session, context, random, cancellationToken);
                    break;
                case ActionKind.QrPayment:
                    await QrAsync(session, profile, context, random, cancellationToken);
                    break;
                case ActionKind.CashIn:
                    await CashInAsync(session, profile, context, random, cancellationToken);
                    break;
                default:
                    await CheckBalanceAsync(session, context, cancellationToken);
                    break;
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception exception) when (exception is PlatformException or HttpRequestException or OperationCanceledException)
        {
            Record(context, action.ToString(), Outcome.Failed, TimeSpan.Zero);
        }
    }

    // ---- Actions ----

    private async Task TransferAsync(Session session, BehaviourProfile profile, ActionContext context, Random random, CancellationToken cancellationToken)
    {
        var recipient = Recipient(session.User, context.Population, random, profile.Name == Profiles.Fraudster);
        if (recipient is null)
        {
            await CheckBalanceAsync(session, context, cancellationToken);
            return;
        }

        var started = Stopwatch.GetTimestamp();
        var amount = TestData.Amount(random, profile.MinAmountPaisa, profile.MaxAmountPaisa);
        await LookAtBalanceAsync(session, context, amount, cancellationToken);
        var body = new { toWalletNumber = recipient.Phone, amountPaisa = amount, note = Notes[random.Next(Notes.Length)] };
        var (confirmation, payment) = await platform.ConfirmedAsync(session, HttpMethod.Post, "/api/payments/p2p-transfers", body, Platform.NewKey(), cancellationToken);
        if (await Settle(session, context, "MpinConfirm", confirmation, cancellationToken) || payment is null)
        {
            return;
        }

        if (!await Settle(session, context, nameof(ActionKind.P2PTransfer), payment, cancellationToken))
        {
            context.Statistics.Flow(session.User.City, recipient.City, amount);
        }

        if (payment.Ok && payment.String("id") is { } id && random.NextDouble() < context.TrackCompletionRate)
        {
            await FollowAsync(session, context, $"/api/payments/p2p-transfers/{id}", "P2PTransfer.completed", started, cancellationToken);
        }
    }

    private async Task BankTransferAsync(Session session, BehaviourProfile profile, ActionContext context, Random random, CancellationToken cancellationToken)
    {
        var bank = TestData.Banks.Keys.ElementAt(random.Next(TestData.Banks.Count));
        var amount = TestData.Amount(random, profile.MinAmountPaisa, Math.Min(profile.MaxAmountPaisa, 2_500_000));
        await LookAtBalanceAsync(session, context, amount, cancellationToken);
        var body = new
        {
            toIban = TestData.Iban(random, bank),
            amountPaisa = amount,
            beneficiaryTitle = TestData.Name(random),
            note = "Simulated",
        };
        var (confirmation, payment) = await platform.ConfirmedAsync(session, HttpMethod.Post, "/api/payments/bank-transfers", body, Platform.NewKey(), cancellationToken);
        if (!await Settle(session, context, "MpinConfirm", confirmation, cancellationToken) && payment is not null
            && !await Settle(session, context, nameof(ActionKind.BankTransfer), payment, cancellationToken))
        {
            context.Statistics.Flow(session.User.City, TestData.BankCities[bank], amount);
        }
    }

    private async Task BillAsync(Session session, ActionContext context, Random random, CancellationToken cancellationToken)
    {
        var biller = Billers[random.Next(Billers.Length)];
        var consumer = TestData.ConsumerNumber(random, biller);
        var inquiry = await platform.SendAsync(session, HttpMethod.Post, "/api/bills/inquiry", new { biller, consumerNumber = consumer }, cancellationToken: cancellationToken);
        if (await Settle(session, context, "BillInquiry", inquiry, cancellationToken) || inquiry.Long("payablePaisa") is not { } payable)
        {
            return;
        }

        var payment = await platform.SendAsync(session, HttpMethod.Post, "/api/bills/payments",
            new { biller, consumerNumber = consumer, amountPaisa = payable, customerName = inquiry.String("customerName") }, Platform.NewKey(), cancellationToken: cancellationToken);
        if (!await Settle(session, context, nameof(ActionKind.BillPayment), payment, cancellationToken))
        {
            context.Statistics.Flow(session.User.City, TestData.BillerCities[biller], payable);
        }
    }

    private async Task TopUpAsync(Session session, ActionContext context, Random random, CancellationToken cancellationToken)
    {
        var network = Networks[random.Next(Networks.Length)];
        var body = new { msisdn = TestData.Local(TestData.Mobile(random, network)), amountPaisa = (long)random.Next(1, 21) * 5_000 };
        var call = await platform.SendAsync(session, HttpMethod.Post, "/api/topups", body, Platform.NewKey(), cancellationToken: cancellationToken);
        if (!await Settle(session, context, nameof(ActionKind.TopUp), call, cancellationToken))
        {
            context.Statistics.Flow(session.User.City, TestData.NetworksCity, body.amountPaisa);
        }
    }

    private async Task QrAsync(Session session, BehaviourProfile profile, ActionContext context, Random random, CancellationToken cancellationToken)
    {
        var shops = context.Population.Where(user => user.MerchantId is not null && user.Id != session.User.Id).ToList();
        if (shops.Count == 0)
        {
            await TransferAsync(session, profile, context, random, cancellationToken);
            return;
        }

        var shop = await platform.SessionAsync(shops[random.Next(shops.Count)], cancellationToken);
        var amount = TestData.Amount(random, 5_000, Math.Min(profile.MaxAmountPaisa, 300_000));
        var qr = await platform.SendAsync(shop, HttpMethod.Post, "/api/merchants/me/qr",
            new { amountPaisa = amount, reference = $"SIM-{random.Next(100_000, 999_999).ToString(CultureInfo.InvariantCulture)}", expiresInSeconds = 300 }, cancellationToken: cancellationToken);
        if (await Settle(shop, context, "QrCreate", qr, cancellationToken) || qr.String("payload") is not { } payload)
        {
            return;
        }

        var payment = await platform.SendAsync(session, HttpMethod.Post, "/api/merchants/qr/pay", new { payload }, Platform.NewKey(), cancellationToken: cancellationToken);
        if (!await Settle(session, context, nameof(ActionKind.QrPayment), payment, cancellationToken))
        {
            context.Statistics.Flow(session.User.City, shop.User.City, amount);
        }
    }

    private async Task CashInAsync(Session session, BehaviourProfile profile, ActionContext context, Random random, CancellationToken cancellationToken)
    {
        var customers = context.Population.Where(user => user.Profile is Profiles.Student or Profiles.Salaried && !user.Frozen).ToList();
        if (customers.Count == 0)
        {
            await CheckBalanceAsync(session, context, cancellationToken);
            return;
        }

        // A cash-in is accepted first and paid from the float afterwards, so the agent watches its float (the
        // app shows it) and loads more from its wallet when it runs low.
        var amount = TestData.Amount(random, profile.MinAmountPaisa, profile.MaxAmountPaisa);
        var agentFloat = await platform.SendAsync(session, HttpMethod.Get, "/api/wallets/me/agent", cancellationToken: cancellationToken);
        Record(context, "AgentFloat", Classify(agentFloat), agentFloat.Duration);
        if (agentFloat.Ok && Platform.Paisa(agentFloat.Json, "available") < amount)
        {
            await ReactAsync(session, context, "agent.insufficient_float", cancellationToken);
        }

        var customer = customers[random.Next(customers.Count)];
        var body = new { customerNumber = customer.Phone, amountPaisa = amount };
        var call = await platform.SendAsync(session, HttpMethod.Post, "/api/agents/me/cash-ins", body, Platform.NewKey(), cancellationToken: cancellationToken);
        if (!await Settle(session, context, nameof(ActionKind.CashIn), call, cancellationToken))
        {
            context.Statistics.Flow(session.User.City, customer.City, amount);
        }
    }

    /// <summary>
    /// Transfers are accepted first and debited afterwards, so a declined debit never comes back on the request.
    /// Like a real user, the sender sees the balance on the home screen first and tops up when it is too low
    /// (a margin covers fees); this keeps a drained wallet from sending transfers that can only fail.
    /// </summary>
    private async Task LookAtBalanceAsync(Session session, ActionContext context, long amountPaisa, CancellationToken cancellationToken)
    {
        var wallet = await platform.SendAsync(session, HttpMethod.Get, "/api/wallets/me", cancellationToken: cancellationToken);
        Record(context, "BalanceGlance", Classify(wallet), wallet.Duration);
        if (wallet.Ok && Platform.Paisa(wallet.Json, "available") < amountPaisa + (amountPaisa / 50) + 10_000)
        {
            await ReactAsync(session, context, "wallet.insufficient_balance", cancellationToken);
        }
    }

    private async Task CheckBalanceAsync(Session session, ActionContext context, CancellationToken cancellationToken)
    {
        var wallet = await platform.SendAsync(session, HttpMethod.Get, "/api/wallets/me", cancellationToken: cancellationToken);
        if (!await Settle(session, context, nameof(ActionKind.CheckBalance), wallet, cancellationToken))
        {
            var history = await platform.SendAsync(session, HttpMethod.Get, "/api/wallets/me/transactions?limit=10", cancellationToken: cancellationToken);
            await Settle(session, context, "History", history, cancellationToken);
        }
    }

    // ---- Results ----

    /// <summary>Records the call; true when the action ends here (it was refused or failed).</summary>
    private async Task<bool> Settle(Session session, ActionContext context, string action, ApiCall call, CancellationToken cancellationToken)
    {
        var outcome = Classify(call);
        Record(context, action, outcome, call.Duration);
        if (outcome == Outcome.Declined)
        {
            await ReactAsync(session, context, call.Code, cancellationToken);
        }

        return outcome != Outcome.Succeeded;
    }

    private void Record(ActionContext context, string action, Outcome outcome, TimeSpan duration)
    {
        context.Statistics.Record(action, outcome, duration);
        telemetry.Action(action, outcome, duration);
    }

    public static Outcome Classify(ApiCall call)
    {
        ArgumentNullException.ThrowIfNull(call);
        return call.Status switch
        {
            >= 200 and < 300 => Outcome.Succeeded,
            429 => Outcome.Throttled,
            401 => Outcome.Failed,
            >= 400 and < 500 => Outcome.Declined,
            _ => Outcome.Failed,
        };
    }

    /// <summary>A wallet that ran dry gets its salary again; a frozen user leaves the traffic.</summary>
    private async Task ReactAsync(Session session, ActionContext context, string? code, CancellationToken cancellationToken)
    {
        switch (code)
        {
            case "ledger.insufficient_funds" or "wallet.insufficient_balance" or "agent.insufficient_float":
                if (_refilling.TryAdd(session.User.Id, 0))
                {
                    try
                    {
                        var profile = Profiles.Find(session.User.Profile) ?? Profiles.SalariedProfile;
                        var funded = await platform.FundAsync(session, profile.OpeningBalancePaisa, cancellationToken);
                        Record(context, "Refill", Classify(funded), funded.Duration);
                        if (funded.Ok && session.User.Profile == Profiles.Agent)
                        {
                            var loaded = await platform.SendAsync(session, HttpMethod.Post, "/api/agents/me/float",
                                new { direction = "ToFloat", amountPaisa = profile.OpeningBalancePaisa }, Platform.NewKey(), cancellationToken: cancellationToken);
                            Record(context, "Refill", Classify(loaded), loaded.Duration);
                        }
                    }
                    finally
                    {
                        _refilling.TryRemove(session.User.Id, out _);
                    }
                }

                break;

            case "ledger.account_frozen" or "identity.account_frozen":
                await pool.MarkFrozenAsync(session.User, cancellationToken);
                break;
        }
    }

    /// <summary>Follows a transfer until it is Completed or Failed (end-to-end latency from the first tap).</summary>
    private async Task FollowAsync(Session session, ActionContext context, string path, string action, long started, CancellationToken cancellationToken)
    {
        var deadline = timeProvider.GetUtcNow().AddSeconds(30);
        while (timeProvider.GetUtcNow() < deadline)
        {
            var status = await platform.SendAsync(session, HttpMethod.Get, path, cancellationToken: cancellationToken);
            switch (status.String("status"))
            {
                case "Completed":
                    Record(context, action, Outcome.Succeeded, Stopwatch.GetElapsedTime(started));
                    return;
                case "Failed":
                    Record(context, action, Outcome.Declined, Stopwatch.GetElapsedTime(started));
                    await ReactAsync(session, context, status.String("failureCode"), cancellationToken);
                    return;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), timeProvider, cancellationToken);
        }

        Record(context, action, Outcome.Failed, Stopwatch.GetElapsedTime(started));
    }

    /// <summary>
    /// Who gets the money: people pay the same few contacts (the next three users after them in the pool), as
    /// real people do; a fraudster pays anyone.
    /// </summary>
    internal static VirtualUser? Recipient(VirtualUser sender, IReadOnlyList<VirtualUser> population, Random random, bool anyone)
    {
        var others = population.Where(user => user.Id != sender.Id && user.Profile != Profiles.Agent).ToList();
        if (others.Count == 0)
        {
            return null;
        }

        if (anyone)
        {
            return others[random.Next(others.Count)];
        }

        var ordered = others.OrderBy(user => user.Id).ToList();
        var start = (int)((uint)sender.Id.GetHashCode() % (uint)ordered.Count);
        return ordered[(start + random.Next(Math.Min(3, ordered.Count))) % ordered.Count];
    }
}
