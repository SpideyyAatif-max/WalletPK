using WalletPK.Messaging;
using WalletPK.Messaging.Events;

namespace WalletPK.Contracts.Simulation;

/// <summary>
/// The simulator's live figures, every second while traffic or a scenario runs (M13), for the Simulation Control
/// Center. Published straight to Kafka, not through an outbox: a lost second is replaced by the next one.
/// </summary>
/// <param name="RunId">The run (report) the figures belong to.</param>
/// <param name="Scenario">"S1" … "S8", or "traffic".</param>
/// <param name="State">Running, Paused or Idle.</param>
/// <param name="Stage">What the scenario is doing, if one runs.</param>
/// <param name="Progress">The scenario's progress, 0–100.</param>
/// <param name="TargetTps">The rate asked for now.</param>
/// <param name="AchievedTps">Actions answered per second (last 5 seconds).</param>
/// <param name="InFlight">Requests waiting for an answer.</param>
/// <param name="Users">Virtual users taking part.</param>
/// <param name="Succeeded">Actions accepted so far.</param>
/// <param name="Declined">Actions refused for a business reason so far.</param>
/// <param name="Failed">Platform failures and throttling so far.</param>
/// <param name="P95Ms">The 95th percentile latency of the last full second.</param>
/// <param name="At">When.</param>
/// <param name="Flows">Money that moved between cities in the last 10 seconds, the largest first (the live map).</param>
[IntegrationEvent("simulation.metrics", KafkaTopics.SimulationMetrics)]
public sealed record SimulationMetrics(
    Guid? RunId,
    string Scenario,
    string State,
    string? Stage,
    int Progress,
    double TargetTps,
    double AchievedTps,
    int InFlight,
    int Users,
    long Succeeded,
    long Declined,
    long Failed,
    double P95Ms,
    DateTimeOffset At,
    IReadOnlyList<SimulationFlow>? Flows = null) : IntegrationEvent
{
    public override string GetPartitionKey() => RunId?.ToString() ?? "simulation";
}

/// <summary>Money that moved from one city to another (simulated users' accepted payments).</summary>
/// <param name="From">The payer's city.</param>
/// <param name="To">The payee's city, or the biller's, bank's or network's.</param>
/// <param name="Count">Payments.</param>
/// <param name="AmountPaisa">Their total.</param>
public sealed record SimulationFlow(string From, string To, long Count, long AmountPaisa);
