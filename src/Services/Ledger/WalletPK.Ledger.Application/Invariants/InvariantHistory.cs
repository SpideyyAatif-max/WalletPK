namespace WalletPK.Ledger.Application.Invariants;

/// <summary>Why the invariants were checked.</summary>
public static class InvariantTriggers
{
    /// <summary>The 15-minute schedule (InvariantMonitorService).</summary>
    public const string Scheduled = "scheduled";

    /// <summary>Staff asked (a dashboard, "Check now").</summary>
    public const string OnDemand = "on-demand";

    /// <summary>The end of a simulation scenario.</summary>
    public const string Simulation = "simulation";

    /// <summary>The daily business report.</summary>
    public const string Report = "report";

    /// <summary>What a caller of GET /api/ledger/invariants may give as ?trigger=.</summary>
    public static bool IsRequestable(string? trigger) => trigger is OnDemand or Simulation;
}

/// <summary>One stored run of the invariant checker (M14.C6): the report and why it ran.</summary>
/// <param name="Id">The run.</param>
/// <param name="CheckedAt">When the snapshot was taken.</param>
/// <param name="Healthy">Every check passed.</param>
/// <param name="DurationMilliseconds">How long it took.</param>
/// <param name="Trigger">scheduled, on-demand, simulation or report.</param>
/// <param name="RequestedBy">"user:{id}" when someone asked; null for the schedule.</param>
/// <param name="Checks">Every check, passed or not.</param>
public sealed record InvariantRun(
    Guid Id, DateTimeOffset CheckedAt, bool Healthy, long DurationMilliseconds, string Trigger, string? RequestedBy, IReadOnlyList<InvariantCheck> Checks);

/// <summary>A run in the history list: which checks failed, not every check.</summary>
/// <param name="Id">The run.</param>
/// <param name="CheckedAt">When.</param>
/// <param name="Healthy">Every check passed.</param>
/// <param name="DurationMilliseconds">How long it took.</param>
/// <param name="Trigger">scheduled, on-demand, simulation or report.</param>
/// <param name="RequestedBy">Who asked, if anyone.</param>
/// <param name="Checks">How many checks ran.</param>
/// <param name="Failed">The names of those that failed.</param>
public sealed record InvariantRunSummary(
    Guid Id, DateTimeOffset CheckedAt, bool Healthy, long DurationMilliseconds, string Trigger, string? RequestedBy, int Checks, IReadOnlyList<string> Failed);

/// <summary>How the books have held up lately.</summary>
/// <param name="RunsLastDay">Runs in the last 24 hours.</param>
/// <param name="ViolationsLastDay">Of them, runs with a failed check.</param>
/// <param name="RunsLastWeek">Runs in the last 7 days.</param>
/// <param name="ViolationsLastWeek">Of them, runs with a failed check.</param>
/// <param name="LastViolationAt">The most recent run with a failed check, in the kept history.</param>
/// <param name="KeptSince">The oldest run still kept.</param>
public sealed record InvariantHistoryStats(int RunsLastDay, int ViolationsLastDay, int RunsLastWeek, int ViolationsLastWeek, DateTimeOffset? LastViolationAt, DateTimeOffset? KeptSince);

/// <summary>A page of the history, newest first; pass <paramref name="NextBefore"/> as ?before= for older runs.</summary>
public sealed record InvariantHistoryPage(IReadOnlyList<InvariantRunSummary> Items, DateTimeOffset? NextBefore, InvariantHistoryStats Stats);

/// <summary>Where invariant runs are kept (M14.C6).</summary>
public interface IInvariantHistory
{
    Task<InvariantRun> AddAsync(InvariantReport report, string trigger, string? requestedBy, CancellationToken cancellationToken);

    Task<InvariantRun?> LatestAsync(CancellationToken cancellationToken);

    Task<InvariantRun?> FindAsync(Guid id, CancellationToken cancellationToken);

    Task<InvariantHistoryPage> PageAsync(DateTimeOffset? before, int limit, bool failuresOnly, DateTimeOffset now, CancellationToken cancellationToken);

    /// <summary>
    /// Forgets healthy on-demand runs older than <paramref name="onDemandBefore"/> (dashboards ask often) and every
    /// other run older than <paramref name="allBefore"/>; runs that found a violation are kept as long as the rest.
    /// </summary>
    Task<int> PruneAsync(DateTimeOffset onDemandBefore, DateTimeOffset allBefore, CancellationToken cancellationToken);
}
