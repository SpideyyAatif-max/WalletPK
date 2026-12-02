using System.Text.Json;
using WalletPK.Simulation.Domain;

namespace WalletPK.Simulation.Application;

/// <summary>A virtual user: a real WalletPK account the simulator signed up and keeps for later runs.</summary>
public sealed class VirtualUser
{
    public Guid Id { get; set; }

    /// <summary>student, salaried, shopkeeper, agent, fraudster, or "staff" for the simulator's own admin.</summary>
    public string Profile { get; set; } = "";

    /// <summary>E.164; also the wallet number.</summary>
    public string Phone { get; set; } = "";

    public string Mpin { get; set; } = "";

    public string Name { get; set; } = "";

    public string City { get; set; } = "";

    /// <summary>The CNIC verified at sign-up (scenarios S6 and S6b plant NADRA's face answer for it).</summary>
    public string? Cnic { get; set; }

    /// <summary>The phone's installation ID (its trusted device).</summary>
    public string InstallationId { get; set; } = "";

    /// <summary>The platform's user ID.</summary>
    public Guid? UserId { get; set; }

    /// <summary>Shopkeepers: the merchant ID.</summary>
    public Guid? MerchantId { get; set; }

    /// <summary>Agents: the agent ID.</summary>
    public Guid? AgentId { get; set; }

    /// <summary>Signed up, verified, funded and set up for its profile.</summary>
    public bool Ready { get; set; }

    /// <summary>Frozen by the fraud engine (left out of traffic until the pool is rebuilt).</summary>
    public bool Frozen { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}

public static class RunStatuses
{
    public const string Running = "Running";
    public const string Passed = "Passed";
    public const string Failed = "Failed";

    /// <summary>The run could not finish (the platform was unreachable, a step broke).</summary>
    public const string Error = "Error";

    public const string Cancelled = "Cancelled";

    /// <summary>A traffic session that was stopped (it has figures but no checks).</summary>
    public const string Completed = "Completed";
}

/// <summary>Something that happened during a run (a fault switched on, a container stopped, a stage reached).</summary>
/// <param name="At">When.</param>
/// <param name="Kind">stage, chaos, note, warning.</param>
/// <param name="Text">What.</param>
public sealed record RunEvent(DateTimeOffset At, string Kind, string Text);

/// <summary>A scenario run or a traffic session, and its report (M13.6).</summary>
public sealed class SimulationRun
{
    public Guid Id { get; set; }

    /// <summary>"S1" … "S8", or "traffic" for a session started by hand.</summary>
    public string Scenario { get; set; } = "";

    public string Title { get; set; } = "";

    public Dictionary<string, double> Parameters { get; set; } = [];

    public string Status { get; set; } = RunStatuses.Running;

    /// <summary>What it is doing now.</summary>
    public string Stage { get; set; } = "";

    /// <summary>0–100.</summary>
    public int Progress { get; set; }

    public string StartedBy { get; set; } = "";

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? FinishedAt { get; set; }

    public List<Check> Checks { get; set; } = [];

    public List<ActionSummary> Actions { get; set; } = [];

    public List<TimelinePoint> Timeline { get; set; } = [];

    public List<RunEvent> Events { get; set; } = [];

    /// <summary>The money that moved between cities during the run, the largest first.</summary>
    public List<CityFlow> Flows { get; set; } = [];

    /// <summary>The Ledger's invariant report at the end (FR-7.3), as it answered.</summary>
    public JsonElement? Invariants { get; set; }

    public string? Error { get; set; }

    public bool? Passed => Status switch
    {
        RunStatuses.Passed => true,
        RunStatuses.Failed => false,
        _ => null,
    };
}

/// <summary>What the traffic engine is doing.</summary>
public static class EngineStates
{
    public const string Idle = "Idle";
    public const string Running = "Running";
    public const string Paused = "Paused";
}

/// <summary>The engine at a glance, for the API, the dashboards and sim.metrics.</summary>
/// <param name="State">Idle, Running or Paused.</param>
/// <param name="RunId">The run (report) it is recording into.</param>
/// <param name="Plan">The plan in force.</param>
/// <param name="ElapsedSeconds">Running time, pauses excluded.</param>
/// <param name="TargetTps">The rate asked for now (on the ramp).</param>
/// <param name="AchievedTps">Actions answered per second, over the last 5 seconds.</param>
/// <param name="InFlight">Requests waiting for an answer.</param>
/// <param name="Users">Virtual users taking part.</param>
/// <param name="Actions">Per action.</param>
/// <param name="Timeline">The last 60 seconds.</param>
/// <param name="Flows">Money that moved between cities in the last 10 seconds (the live map).</param>
/// <param name="At">When the snapshot was taken.</param>
public sealed record EngineSnapshot(
    string State,
    Guid? RunId,
    TrafficPlan? Plan,
    double ElapsedSeconds,
    double TargetTps,
    double AchievedTps,
    int InFlight,
    int Users,
    IReadOnlyList<ActionSummary> Actions,
    IReadOnlyList<TimelinePoint> Timeline,
    IReadOnlyList<CityFlow> Flows,
    DateTimeOffset At);
