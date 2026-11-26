using System.Text.Json.Serialization;

namespace WalletPK.MockProviders.Faults;

/// <summary>How an outage looks to the caller.</summary>
[JsonConverter(typeof(JsonStringEnumConverter<OutageMode>))]
public enum OutageMode
{
    /// <summary>Every call gets 503 straight away.</summary>
    Unavailable = 0,

    /// <summary>Every call has its connection dropped without a response (like a crashed server).</summary>
    ConnectionReset = 1,
}

/// <summary>
/// Faults for one provider, set at runtime through PUT /admin/faults/{provider} (M5.1). The rates are
/// chances per call from 0 to 1 and are checked in this order: error, timeout, accept-but-timeout.
/// </summary>
/// <param name="LatencyMs">Extra delay before every answer.</param>
/// <param name="JitterMs">Up to this much more, at random.</param>
/// <param name="ErrorRate">Chance of a 500 instead of an answer (nothing happens).</param>
/// <param name="TimeoutRate">Chance the call hangs for <paramref name="TimeoutMs"/> and then gets 504 (nothing happens).</param>
/// <param name="AcceptButTimeoutRate">
/// Chance the provider DOES the work (the payment goes through) but never answers: the connection hangs
/// for <paramref name="TimeoutMs"/> and is then dropped (M5.7). Only a status query tells what happened.
/// </param>
/// <param name="Outage">Fully down: nothing gets through.</param>
/// <param name="OutageMode">How the outage looks.</param>
/// <param name="TimeoutMs">How long a timed-out call hangs.</param>
/// <param name="DurationSeconds">Remove these faults automatically after this long (null: until cleared).</param>
/// <param name="Operations">
/// Which calls the faults hit: "lookup" (bill inquiry, account and alias lookups), "pay" (payments, transfers,
/// top-ups), "status" (status queries), "other". Every call when empty. For example, a biller whose payment
/// API times out while its status API still answers (scenario S2).
/// </param>
public sealed record FaultSettings(
    int LatencyMs = 0,
    int JitterMs = 0,
    double ErrorRate = 0,
    double TimeoutRate = 0,
    double AcceptButTimeoutRate = 0,
    bool Outage = false,
    OutageMode OutageMode = OutageMode.Unavailable,
    int TimeoutMs = 30_000,
    int? DurationSeconds = null,
    IReadOnlyList<string>? Operations = null)
{
    /// <summary>The kinds of call a fault can be limited to.</summary>
    public static IReadOnlyList<string> KnownOperations { get; } = [FaultOperations.Lookup, FaultOperations.Pay, FaultOperations.Status, FaultOperations.Other];

    /// <summary>Whether these faults apply to <paramref name="operation"/>.</summary>
    public bool Covers(string operation) => Operations is not { Count: > 0 } || Operations.Contains(operation, StringComparer.Ordinal);

    /// <summary>What is wrong with these settings, or null when they are usable.</summary>
    public string? Problem() =>
        LatencyMs is < 0 or > 120_000 ? "latencyMs must be 0-120000."
        : JitterMs is < 0 or > 120_000 ? "jitterMs must be 0-120000."
        : TimeoutMs is < 1 or > 600_000 ? "timeoutMs must be 1-600000."
        : ErrorRate is < 0 or > 1 || TimeoutRate is < 0 or > 1 || AcceptButTimeoutRate is < 0 or > 1 ? "Rates must be between 0 and 1."
        : ErrorRate + TimeoutRate + AcceptButTimeoutRate > 1 ? "errorRate + timeoutRate + acceptButTimeoutRate must not exceed 1."
        : DurationSeconds is <= 0 ? "durationSeconds must be positive."
        : Operations?.FirstOrDefault(operation => !KnownOperations.Contains(operation, StringComparer.Ordinal)) is { } unknown
            ? $"Unknown operation \"{unknown}\": operations are {string.Join(", ", KnownOperations)}."
        : null;
}

/// <summary>Faults in force for a provider, with when they end.</summary>
public sealed record ActiveFaults(string Provider, FaultSettings Settings, DateTimeOffset SetAt, DateTimeOffset? ExpiresAt);

/// <summary>The kinds of provider call (see <see cref="FaultSettings.Operations"/>).</summary>
public static class FaultOperations
{
    public const string Lookup = "lookup";
    public const string Pay = "pay";
    public const string Status = "status";
    public const string Other = "other";
}
