using System.Globalization;
using System.Numerics;

namespace WalletPK.Simulation.Domain;

/// <summary>A city on the money-flow map.</summary>
public sealed record City(string Name, double Latitude, double Longitude, double Weight);

/// <summary>
/// Believable Pakistani test data: names, cities, mobile numbers, CNICs, IBANs and consumer numbers. Values that
/// the mock providers treat specially (an IBAN ending 0000, a consumer number ending 1111…) are never produced.
/// </summary>
public static class TestData
{
    private static readonly string[] FirstNames =
    [
        "Muhammad", "Ahmed", "Ali", "Hassan", "Bilal", "Usman", "Hamza", "Zain", "Faisal", "Imran", "Asad", "Saad", "Omar", "Danish", "Kamran",
        "Ayesha", "Fatima", "Zainab", "Maryam", "Hira", "Sana", "Amna", "Mahnoor", "Iqra", "Rabia", "Nida", "Sadia", "Kiran", "Anum", "Mehwish",
    ];

    private static readonly string[] LastNames =
    [
        "Khan", "Ahmed", "Malik", "Butt", "Qureshi", "Sheikh", "Chaudhry", "Raza", "Siddiqui", "Hussain", "Javed", "Iqbal", "Mirza", "Abbasi", "Baloch",
    ];

    public static IReadOnlyList<City> Cities { get; } =
    [
        new("Karachi", 24.8607, 67.0011, 20),
        new("Lahore", 31.5204, 74.3587, 14),
        new("Faisalabad", 31.4504, 73.1350, 4),
        new("Rawalpindi", 33.5651, 73.0169, 3),
        new("Islamabad", 33.6844, 73.0479, 3),
        new("Gujranwala", 32.1877, 74.1945, 3),
        new("Multan", 30.1575, 71.5249, 3),
        new("Hyderabad", 25.3960, 68.3578, 2),
        new("Peshawar", 34.0151, 71.5249, 3),
        new("Quetta", 30.1798, 66.9750, 2),
        new("Sialkot", 32.4945, 74.5229, 1),
        new("Sukkur", 27.7052, 68.8574, 1),
    ];

    /// <summary>Bank codes as the mock directory knows them (HBL, Meezan, UBL, MCB) and their IBAN bank identifiers.</summary>
    public static IReadOnlyDictionary<string, string> Banks { get; } = new Dictionary<string, string>
    {
        ["HBL"] = "HABB",
        ["MEEZAN"] = "MEZN",
        ["UBL"] = "UNIL",
        ["MCB"] = "MUCB",
    };

    /// <summary>Where the money goes on the map when a bill is paid (the biller's head office).</summary>
    public static IReadOnlyDictionary<string, string> BillerCities { get; } = new Dictionary<string, string>
    {
        ["KE"] = "Karachi",
        ["LESCO"] = "Lahore",
        ["SNGPL"] = "Lahore",
        ["PTCL"] = "Islamabad",
    };

    /// <summary>Where the money goes on the map for a bank transfer (the bank's head office).</summary>
    public static IReadOnlyDictionary<string, string> BankCities { get; } = new Dictionary<string, string>
    {
        ["HBL"] = "Karachi",
        ["MEEZAN"] = "Karachi",
        ["UBL"] = "Karachi",
        ["MCB"] = "Lahore",
    };

    /// <summary>Where the money goes on the map for a top-up (the networks are run from Islamabad).</summary>
    public const string NetworksCity = "Islamabad";

    /// <summary>The billers and the length of their consumer numbers.</summary>
    public static IReadOnlyDictionary<string, int> Billers { get; } = new Dictionary<string, int>
    {
        ["KE"] = 13,
        ["LESCO"] = 14,
        ["SNGPL"] = 11,
        ["PTCL"] = 11,
    };

    /// <summary>A mobile prefix per network.</summary>
    public static IReadOnlyDictionary<string, string[]> NetworkPrefixes { get; } = new Dictionary<string, string[]>
    {
        ["JAZZ"] = ["0300", "0301", "0302", "0303", "0305", "0306", "0307", "0308", "0321", "0323"],
        ["ZONG"] = ["0310", "0311", "0312", "0313", "0314", "0315", "0316", "0317", "0318"],
        ["TELENOR"] = ["0340", "0341", "0342", "0343", "0344", "0345", "0346", "0347"],
        ["UFONE"] = ["0331", "0332", "0333", "0334", "0335", "0336"],
    };

    public static string Name(Random random)
    {
        ArgumentNullException.ThrowIfNull(random);
        return $"{FirstNames[random.Next(FirstNames.Length)]} {LastNames[random.Next(LastNames.Length)]}";
    }

    public static City City(Random random)
    {
        ArgumentNullException.ThrowIfNull(random);
        var picker = new WeightedPicker<City>(Cities.Select(city => new KeyValuePair<City, double>(city, city.Weight)));
        return picker.Pick(random.NextDouble());
    }

    /// <summary>A Pakistani mobile in E.164 on <paramref name="network"/> (any network when null); never ending 0000 or 000.</summary>
    public static string Mobile(Random random, string? network = null)
    {
        ArgumentNullException.ThrowIfNull(random);
        var prefixes = network is null ? NetworkPrefixes.Values.SelectMany(values => values).ToArray() : NetworkPrefixes[network];
        var prefix = prefixes[random.Next(prefixes.Length)];
        string subscriber;
        do
        {
            subscriber = random.Next(1_000_000, 10_000_000).ToString(CultureInfo.InvariantCulture);
        }
        while (subscriber.EndsWith("000", StringComparison.Ordinal));

        return $"+92{prefix[1..]}{subscriber}";
    }

    /// <summary>The local form ("03001234567") of an E.164 number.</summary>
    public static string Local(string e164) => e164.StartsWith("+92", StringComparison.Ordinal) ? "0" + e164[3..] : e164;

    /// <summary>A 13-digit CNIC that the mock NADRA verifies (not starting 70000, 71111 or 72222).</summary>
    public static string Cnic(Random random)
    {
        ArgumentNullException.ThrowIfNull(random);
        var province = random.Next(1, 7);
        return string.Create(CultureInfo.InvariantCulture, $"{province}{random.Next(1000, 10000)}{random.Next(1_000_000, 10_000_000)}{random.Next(1, 10)}");
    }

    public static DateOnly DateOfBirth(Random random)
    {
        ArgumentNullException.ThrowIfNull(random);
        return new DateOnly(1965, 1, 1).AddDays(random.Next(0, 365 * 38));
    }

    /// <summary>A Pakistani IBAN at <paramref name="bank"/> (HBL, MEEZAN, UBL or MCB) with correct check digits; never closed or blocked.</summary>
    public static string Iban(Random random, string bank)
    {
        ArgumentNullException.ThrowIfNull(random);
        var code = Banks[bank];
        string account;
        do
        {
            account = string.Create(CultureInfo.InvariantCulture, $"{random.NextInt64(1_000_000_000_000_000, 9_999_999_999_999_999):D16}");
        }
        while (account.EndsWith("0000", StringComparison.Ordinal) || account.EndsWith("9999", StringComparison.Ordinal));

        return IbanWithCheckDigits(code + account);
    }

    /// <summary>"PK" + the ISO 13616 check digits + <paramref name="bban"/>.</summary>
    public static string IbanWithCheckDigits(string bban)
    {
        ArgumentNullException.ThrowIfNull(bban);
        var digits = string.Concat((bban + "PK00").Select(character => char.IsAsciiDigit(character)
            ? character.ToString()
            : (character - 'A' + 10).ToString(CultureInfo.InvariantCulture)));
        var check = 98 - (int)(BigInteger.Parse(digits, CultureInfo.InvariantCulture) % 97);
        return string.Create(CultureInfo.InvariantCulture, $"PK{check:D2}{bban}");
    }

    /// <summary>A consumer number for <paramref name="biller"/> that has an unpaid bill (not ending 0000, 1111 or 2222).</summary>
    public static string ConsumerNumber(Random random, string biller)
    {
        ArgumentNullException.ThrowIfNull(random);
        var length = Billers[biller];
        string number;
        do
        {
            number = string.Concat(Enumerable.Range(0, length).Select(index => (index == 0 ? random.Next(1, 10) : random.Next(0, 10)).ToString(CultureInfo.InvariantCulture)));
        }
        while (number.EndsWith("0000", StringComparison.Ordinal) || number.EndsWith("1111", StringComparison.Ordinal)
            || number.EndsWith("2222", StringComparison.Ordinal) || number.EndsWith("3333", StringComparison.Ordinal));

        return number;
    }

    /// <summary>An amount in [min, max], rounded to whole rupees.</summary>
    public static long Amount(Random random, long minPaisa, long maxPaisa)
    {
        ArgumentNullException.ThrowIfNull(random);
        var rupees = random.NextInt64(Math.Max(minPaisa / 100, 1), Math.Max(maxPaisa / 100, minPaisa / 100 + 1) + 1);
        return rupees * 100;
    }
}
