namespace WalletPK.Simulation.Domain;

/// <summary>What a virtual user does in one step.</summary>
public enum ActionKind
{
    /// <summary>Sends money to another wallet (MPIN-confirmed).</summary>
    P2PTransfer,

    /// <summary>Sends money to a bank account over Raast (MPIN-confirmed).</summary>
    BankTransfer,

    /// <summary>Looks up a utility bill and pays it.</summary>
    BillPayment,

    /// <summary>Buys airtime.</summary>
    TopUp,

    /// <summary>Pays a shopkeeper's QR code.</summary>
    QrPayment,

    /// <summary>An agent takes cash and credits a customer's wallet.</summary>
    CashIn,

    /// <summary>Opens the app: balance and recent history.</summary>
    CheckBalance,
}

/// <summary>Who a virtual user is (M13.2): what they do and how much they move.</summary>
/// <param name="Name">student, salaried, shopkeeper, agent or fraudster.</param>
/// <param name="Description">In words.</param>
/// <param name="Actions">How often they do each action (relative weights).</param>
/// <param name="MinAmountPaisa">The smallest payment they make.</param>
/// <param name="MaxAmountPaisa">The largest.</param>
/// <param name="OpeningBalancePaisa">What their wallet is funded with when they join.</param>
public sealed record BehaviourProfile(
    string Name,
    string Description,
    IReadOnlyDictionary<ActionKind, double> Actions,
    long MinAmountPaisa,
    long MaxAmountPaisa,
    long OpeningBalancePaisa);

/// <summary>The five profiles of the proposal (section 7.10).</summary>
public static class Profiles
{
    public const string Student = "student";
    public const string Salaried = "salaried";
    public const string Shopkeeper = "shopkeeper";
    public const string Agent = "agent";
    public const string Fraudster = "fraudster";

    public static BehaviourProfile StudentProfile { get; } = new(
        Student,
        "Small transfers to friends, lots of airtime, opens the app often.",
        new Dictionary<ActionKind, double>
        {
            [ActionKind.P2PTransfer] = 4,
            [ActionKind.TopUp] = 4,
            [ActionKind.QrPayment] = 2,
            [ActionKind.CheckBalance] = 3,
        },
        MinAmountPaisa: 5_000,
        MaxAmountPaisa: 150_000,
        OpeningBalancePaisa: 1_000_000);

    public static BehaviourProfile SalariedProfile { get; } = new(
        Salaried,
        "Sends money home, pays the utility bills, buys at shops, sometimes to a bank.",
        new Dictionary<ActionKind, double>
        {
            [ActionKind.P2PTransfer] = 4,
            [ActionKind.BillPayment] = 3,
            [ActionKind.TopUp] = 2,
            [ActionKind.QrPayment] = 2,
            [ActionKind.BankTransfer] = 1,
            [ActionKind.CheckBalance] = 2,
        },
        MinAmountPaisa: 20_000,
        MaxAmountPaisa: 500_000,
        OpeningBalancePaisa: 5_000_000);

    public static BehaviourProfile ShopkeeperProfile { get; } = new(
        Shopkeeper,
        "A merchant: is paid by QR all day, pays suppliers and checks the takings.",
        new Dictionary<ActionKind, double>
        {
            [ActionKind.P2PTransfer] = 2,
            [ActionKind.BankTransfer] = 1,
            [ActionKind.CheckBalance] = 3,
        },
        MinAmountPaisa: 50_000,
        MaxAmountPaisa: 800_000,
        OpeningBalancePaisa: 2_000_000);

    public static BehaviourProfile AgentProfile { get; } = new(
        Agent,
        "A cash agent: takes cash over the counter and credits customers' wallets.",
        new Dictionary<ActionKind, double>
        {
            [ActionKind.CashIn] = 5,
            [ActionKind.CheckBalance] = 1,
        },
        MinAmountPaisa: 50_000,
        MaxAmountPaisa: 500_000,
        OpeningBalancePaisa: 5_000_000);

    public static BehaviourProfile FraudsterProfile { get; } = new(
        Fraudster,
        "Moves as much as it can, as fast as it can, to wallets it has never paid.",
        new Dictionary<ActionKind, double>
        {
            [ActionKind.P2PTransfer] = 8,
            [ActionKind.BankTransfer] = 2,
        },
        MinAmountPaisa: 300_000,
        MaxAmountPaisa: 900_000,
        OpeningBalancePaisa: 3_000_000);

    public static IReadOnlyList<BehaviourProfile> All { get; } = [StudentProfile, SalariedProfile, ShopkeeperProfile, AgentProfile, FraudsterProfile];

    public static BehaviourProfile? Find(string? name) =>
        All.FirstOrDefault(profile => string.Equals(profile.Name, name, StringComparison.OrdinalIgnoreCase));

    /// <summary>A believable population: mostly students and salaried people, some shops and agents, no fraudsters.</summary>
    public static IReadOnlyDictionary<string, double> DefaultMix { get; } = new Dictionary<string, double>
    {
        [Student] = 35,
        [Salaried] = 45,
        [Shopkeeper] = 12,
        [Agent] = 8,
        [Fraudster] = 0,
    };

    /// <summary>The mix as whole numbers of users adding up to <paramref name="users"/> (largest remainder).</summary>
    public static IReadOnlyDictionary<string, int> Allocate(IReadOnlyDictionary<string, double> mix, int users)
    {
        ArgumentNullException.ThrowIfNull(mix);
        var weights = mix.Where(pair => pair.Value > 0 && Find(pair.Key) is not null).ToDictionary(pair => Find(pair.Key)!.Name, pair => pair.Value);
        var total = weights.Values.Sum();
        if (users <= 0 || total <= 0)
        {
            return new Dictionary<string, int>();
        }

        var exact = weights.ToDictionary(pair => pair.Key, pair => pair.Value / total * users);
        var counts = exact.ToDictionary(pair => pair.Key, pair => (int)Math.Floor(pair.Value));
        var left = users - counts.Values.Sum();
        foreach (var name in exact.OrderByDescending(pair => pair.Value - Math.Floor(pair.Value)).ThenBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Key).Take(left))
        {
            counts[name]++;
        }

        return counts;
    }
}

/// <summary>Picks from weighted choices; zero and negative weights are never picked.</summary>
public sealed class WeightedPicker<T>
{
    private readonly T[] _items;
    private readonly double[] _cumulative;

    public WeightedPicker(IEnumerable<KeyValuePair<T, double>> weights)
    {
        ArgumentNullException.ThrowIfNull(weights);
        var positive = weights.Where(pair => pair.Value > 0).ToArray();
        _items = [.. positive.Select(pair => pair.Key)];
        _cumulative = new double[positive.Length];
        var sum = 0d;
        for (var index = 0; index < positive.Length; index++)
        {
            sum += positive[index].Value;
            _cumulative[index] = sum;
        }
    }

    public bool IsEmpty => _items.Length == 0;

    /// <param name="roll">A number in [0, 1).</param>
    public T Pick(double roll)
    {
        if (_items.Length == 0)
        {
            throw new InvalidOperationException("Nothing to pick from.");
        }

        var target = roll * _cumulative[^1];
        var index = Array.BinarySearch(_cumulative, target);
        index = index < 0 ? ~index : index + 1;
        return _items[Math.Min(index, _items.Length - 1)];
    }
}
