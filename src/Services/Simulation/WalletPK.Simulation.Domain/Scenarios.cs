using System.Globalization;

namespace WalletPK.Simulation.Domain;

/// <summary>A number a scenario can be given.</summary>
/// <param name="Name">e.g. "users".</param>
/// <param name="Description">What it does.</param>
/// <param name="Default">Used when not given.</param>
/// <param name="Min">Smallest allowed.</param>
/// <param name="Max">Largest allowed.</param>
public sealed record ScenarioParameter(string Name, string Description, double Default, double Min, double Max);

/// <summary>One of the proposal's eight scenarios (section 4), as a one-click preset (M13.5).</summary>
/// <param name="Id">"S1" to "S8".</param>
/// <param name="Title">Its name.</param>
/// <param name="Description">What happens.</param>
/// <param name="Pass">What has to hold for it to pass.</param>
/// <param name="Parameters">What can be tuned.</param>
/// <param name="NeedsContainerControl">Stops the platform's own containers (needs the Docker socket).</param>
public sealed record ScenarioInfo(string Id, string Title, string Description, string Pass, IReadOnlyList<ScenarioParameter> Parameters, bool NeedsContainerControl = false)
{
    /// <summary>The parameters with defaults filled in, or why <paramref name="given"/> is refused.</summary>
    public (IReadOnlyDictionary<string, double>? Values, string? Problem) Resolve(IReadOnlyDictionary<string, double>? given)
    {
        var values = Parameters.ToDictionary(parameter => parameter.Name, parameter => parameter.Default, StringComparer.Ordinal);
        foreach (var (name, value) in given ?? new Dictionary<string, double>())
        {
            var parameter = Parameters.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
            if (parameter is null)
            {
                return (null, $"{Id} has no parameter \"{name}\"; it has {string.Join(", ", Parameters.Select(candidate => candidate.Name))}.");
            }

            if (double.IsNaN(value) || value < parameter.Min || value > parameter.Max)
            {
                return (null, string.Create(CultureInfo.InvariantCulture, $"\"{parameter.Name}\" is {parameter.Min:0.##} to {parameter.Max:0.##}."));
            }

            values[parameter.Name] = value;
        }

        return (values, null);
    }
}

/// <summary>A pass/fail check in a run report.</summary>
/// <param name="Name">What is checked.</param>
/// <param name="Expected">The target, in words.</param>
/// <param name="Actual">What was measured.</param>
/// <param name="Passed">Whether it held.</param>
public sealed record Check(string Name, string Expected, string Actual, bool Passed)
{
    public static Check AtMost(string name, double actual, double limit, string unit = "") =>
        new(name, string.Create(CultureInfo.InvariantCulture, $"≤ {limit:0.##}{unit}"), string.Create(CultureInfo.InvariantCulture, $"{actual:0.##}{unit}"), actual <= limit);

    public static Check AtLeast(string name, double actual, double limit, string unit = "") =>
        new(name, string.Create(CultureInfo.InvariantCulture, $"≥ {limit:0.##}{unit}"), string.Create(CultureInfo.InvariantCulture, $"{actual:0.##}{unit}"), actual >= limit);

    public static Check Equal(string name, long actual, long expected) =>
        new(name, expected.ToString(CultureInfo.InvariantCulture), actual.ToString(CultureInfo.InvariantCulture), actual == expected);

    public static Check That(string name, bool passed, string expected, string actual) => new(name, expected, actual, passed);
}

/// <summary>The catalogue of scenarios S1–S8.</summary>
public static class ScenarioCatalogue
{
    public static ScenarioInfo S1 { get; } = new(
        "S1",
        "Salary day rush",
        "Virtual users receive their salary and at once send money home, pay bills, top up and shop, while traffic climbs to the target rate.",
        "Transfers' p95 latency under the target, platform errors under 1%, the ledger balanced and no negative balance.",
        [
            new("users", "Virtual users", 200, 2, 10_000),
            new("tps", "Target actions per second", 50, 1, TrafficPlan.MaxTps),
            new("rampSeconds", "Seconds to climb to the target", 30, 0, 600),
            new("durationSeconds", "Seconds of traffic, ramp included", 90, 10, 3_600),
            new("p95TargetMs", "Transfers' p95 latency target (ms)", 150, 10, 10_000),
        ]);

    public static ScenarioInfo S2 { get; } = new(
        "S2",
        "Paisay kat gaye, bill pay nahi hua",
        "K-Electric's payment API times out on every call. Each payment asks K-Electric whether it arrived, pays again (up to five times, while the circuit breaker opens and closes), then gives the money back.",
        "Every payment fails cleanly within the time limit, every customer is refunded within the limit of the final failure and is told.",
        [
            new("payments", "Bill payments to K-Electric", 10, 1, 200),
            new("refundSeconds", "Most seconds from the final failure to the refund", 3, 1, 60),
            new("giveUpMinutes", "Most minutes until every payment is given up", 15, 2, 60),
        ]);

    public static ScenarioInfo S3 { get; } = new(
        "S3",
        "Double-tap on slow 3G",
        "The same transfer is sent several times with one Idempotency-Key, each copy delayed by up to the jitter.",
        "Exactly one debit; every other copy gets the first answer back, marked as a replay.",
        [
            new("copies", "Copies of the request", 5, 2, 20),
            new("jitterMs", "Network jitter (ms)", 800, 0, 5_000),
        ]);

    public static ScenarioInfo S4 { get; } = new(
        "S4",
        "Race on the last Rs. 1,000",
        "Many transfers out of one wallet at the same instant, more than it can pay for. The fraud velocity rule, which would stop the burst first, is paused for the run.",
        "Exactly as many succeed as the balance covers (fees included), the rest are refused, and the balance never goes below zero.",
        [
            new("attempts", "Transfers at once", 50, 2, 500),
            new("balancePaisa", "The wallet's balance (paisa)", 100_000, 1_000, 10_000_000),
            new("amountPaisa", "Each transfer (paisa)", 10_000, 100, 1_000_000),
        ]);

    public static ScenarioInfo S5 { get; } = new(
        "S5",
        "Bank outage during Raast transfers",
        "HBL goes down while transfers to it are in flight; more are sent during the outage; then it comes back.",
        "No transfer is lost or paid twice: all complete once HBL is back, each settled exactly once.",
        [
            new("transfers", "Bank transfers to HBL", 12, 2, 200),
            new("outageSeconds", "How long HBL is down", 45, 5, 600),
            new("drainSeconds", "Most seconds for the queue to drain after HBL is back", 120, 10, 1_800),
        ]);

    public static ScenarioInfo S6 { get; } = new(
        "S6",
        "SIM-swap fraud ring",
        "Fraudsters swap the victims' SIMs (the networks record it), sign in on their own phones with the stolen MPINs and the texted codes, and try to drain the wallets into a few mules. They answer every check they can: texted codes, the camera. The victims still have their old phones.",
        "No money reaches the mules: a texted code cannot confirm a payment on a new phone, the face check fails, and the victims answer the approval request with \"This wasn't me\", which removes the new phones and freezes the wallets within the limit. Three reported victims paying one wallet freeze it as a mule.",
        [
            new("accounts", "Compromised accounts", 20, 1, 200),
            new("mules", "Mule wallets", 3, 1, 20),
            new("alertSeconds", "Most seconds from \"This wasn't me\" to the freeze alert", 2, 0.5, 60),
        ]);

    public static ScenarioInfo S6b { get; } = new(
        "S6b",
        "Genuine phone change",
        "Customers lose their phones, get duplicate SIMs and sign in on new phones (the same shape as a SIM swap). Some still have the old phone at home and approve from it; the rest verify their faces.",
        "Every customer's payment goes through after the strong check, none by a texted code, and nobody is frozen.",
        [
            new("customers", "Customers changing phones", 6, 2, 100),
            new("approveSeconds", "Most seconds from asking to the payment going through", 30, 5, 300),
        ]);

    public static ScenarioInfo S7 { get; } = new(
        "S7",
        "Broker crash",
        "Kafka is stopped while traffic continues, then started again.",
        "Nothing is lost: every payment accepted during the outage completes and is announced once Kafka is back.",
        [
            new("outageSeconds", "How long Kafka is down", 60, 5, 600),
            new("tps", "Transfers per second during the run (senders are signed up for it: 9 per transfer a second)", 5, 1, 50),
            new("catchUpSeconds", "Most seconds to catch up after Kafka is back", 180, 10, 1_800),
        ],
        NeedsContainerControl: true);

    public static ScenarioInfo S8 { get; } = new(
        "S8",
        "End-of-day reconciliation",
        "Top-ups go through Jazz; its settlement file is planted with missing, duplicate, wrong-amount and unknown entries; then the day is reconciled.",
        "Reconciliation finds exactly the planted mismatches, each classified correctly.",
        [
            new("topUps", "Top-ups through Jazz", 12, 4, 500),
            new("missing", "Entries left out of the file", 2, 0, 50),
            new("duplicate", "Entries listed twice", 1, 0, 50),
            new("amountMismatch", "Entries with the wrong amount", 2, 0, 50),
            new("unknown", "Entries WalletPK never sent", 1, 0, 50),
        ]);

    /// <summary>Demo data (M16.3): a believable world on a fresh install, so every screen has something to show.</summary>
    public static ScenarioInfo Demo { get; } = new(
        "DEMO",
        "Demo data",
        "Fills a fresh install: customers, shopkeepers and agents through the real sign-up, a few customers who never verified their CNIC, minutes of everyday payments, and the stories the operations screens are for: an account frozen with a fraud case open, a customer who just changed phones, a bill the biller never confirms, and a reconciliation break. Run it again to add more.",
        "Every story is in place and the Ledger balances.",
        [
            new("customers", "Virtual users (the usual mix of students, salaried, shopkeepers and agents)", 50, 10, 1_000),
            new("unverified", "Customers who never verified their CNIC (L0)", 4, 0, 50),
            new("trafficSeconds", "Seconds of everyday payments", 90, 0, 1_800),
            new("tps", "Payments per second meanwhile", 6, 1, 100),
        ]);

    public static IReadOnlyList<ScenarioInfo> All { get; } = [Demo, S1, S2, S3, S4, S5, S6, S6b, S7, S8];

    public static ScenarioInfo? Find(string? id) => All.FirstOrDefault(scenario => string.Equals(scenario.Id, id, StringComparison.OrdinalIgnoreCase));
}
