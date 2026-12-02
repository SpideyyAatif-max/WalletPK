using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using WalletPK.Ledger.Application.Invariants;
using WalletPK.Ledger.Infrastructure.Persistence;

namespace WalletPK.Ledger.Infrastructure.Invariants;

/// <summary>A stored invariant run (table "invariant_runs").</summary>
internal sealed class InvariantRunRecord
{
    public Guid Id { get; set; }

    public DateTimeOffset CheckedAt { get; set; }

    public bool Healthy { get; set; }

    public long DurationMilliseconds { get; set; }

    public string Trigger { get; set; } = "";

    public string? RequestedBy { get; set; }

    /// <summary>The names of the failed checks (text[]), so the list needs no JSON.</summary>
    public string[] Failed { get; set; } = [];

    public int CheckCount { get; set; }

    /// <summary>Every check as JSON (jsonb).</summary>
    public string Checks { get; set; } = "[]";
}

internal sealed class InvariantRunRecordConfiguration : IEntityTypeConfiguration<InvariantRunRecord>
{
    public void Configure(EntityTypeBuilder<InvariantRunRecord> builder)
    {
        builder.ToTable("invariant_runs");
        builder.HasKey(run => run.Id);
        builder.Property(run => run.Id).ValueGeneratedNever();
        builder.Property(run => run.Trigger).HasMaxLength(20).IsRequired();
        builder.Property(run => run.RequestedBy).HasMaxLength(64);
        builder.Property(run => run.Failed).IsRequired();
        builder.Property(run => run.Checks).HasColumnType("jsonb").IsRequired();
        builder.HasIndex(run => run.CheckedAt, "ix_invariant_runs_checked_at").IsDescending(true).HasDatabaseName("ix_invariant_runs_checked_at");
        builder.HasIndex(run => run.CheckedAt, "ix_invariant_runs_violations").IsDescending(true).HasFilter("NOT healthy").HasDatabaseName("ix_invariant_runs_violations");
    }
}

/// <summary>Keeps every invariant run in the Ledger's database (M14.C6).</summary>
internal sealed class InvariantHistoryStore(LedgerDbContext db) : IInvariantHistory
{
    public async Task<InvariantRun> AddAsync(InvariantReport report, string trigger, string? requestedBy, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(report);
        var record = new InvariantRunRecord
        {
            Id = Guid.CreateVersion7(),
            // PostgreSQL keeps microseconds: store and return the same instant, so the run handed back and
            // the history's ?before= cursor agree with what is in the table.
            CheckedAt = new DateTimeOffset(report.CheckedAt.UtcTicks - (report.CheckedAt.UtcTicks % 10), TimeSpan.Zero),
            Healthy = report.Healthy,
            DurationMilliseconds = report.DurationMilliseconds,
            Trigger = trigger,
            RequestedBy = requestedBy,
            Failed = [.. report.Failures.Select(check => check.Name)],
            CheckCount = report.Checks.Count,
            Checks = JsonSerializer.Serialize(report.Checks, JsonSerializerOptions.Web),
        };
        db.Set<InvariantRunRecord>().Add(record);
        await db.SaveChangesAsync(cancellationToken);
        db.Entry(record).State = EntityState.Detached;
        return ToRun(record);
    }

    public async Task<InvariantRun?> LatestAsync(CancellationToken cancellationToken)
    {
        var record = await db.Set<InvariantRunRecord>().AsNoTracking()
            .OrderByDescending(run => run.CheckedAt)
            .ThenByDescending(run => run.Id)
            .FirstOrDefaultAsync(cancellationToken);
        return record is null ? null : ToRun(record);
    }

    public async Task<InvariantRun?> FindAsync(Guid id, CancellationToken cancellationToken)
    {
        var record = await db.Set<InvariantRunRecord>().AsNoTracking().FirstOrDefaultAsync(run => run.Id == id, cancellationToken);
        return record is null ? null : ToRun(record);
    }

    public async Task<InvariantHistoryPage> PageAsync(DateTimeOffset? before, int limit, bool failuresOnly, DateTimeOffset now, CancellationToken cancellationToken)
    {
        var runs = db.Set<InvariantRunRecord>().AsNoTracking();
        var query = runs;
        if (before is { } cursor)
        {
            query = query.Where(run => run.CheckedAt < cursor);
        }

        if (failuresOnly)
        {
            query = query.Where(run => !run.Healthy);
        }

        var page = await query
            .OrderByDescending(run => run.CheckedAt)
            .ThenByDescending(run => run.Id)
            .Take(limit + 1)
            .Select(run => new InvariantRunSummary(run.Id, run.CheckedAt, run.Healthy, run.DurationMilliseconds, run.Trigger, run.RequestedBy, run.CheckCount, run.Failed))
            .ToListAsync(cancellationToken);

        var day = now.AddDays(-1);
        var week = now.AddDays(-7);
        var stats = await runs
            .GroupBy(_ => 1)
            .Select(all => new InvariantHistoryStats(
                all.Count(run => run.CheckedAt >= day),
                all.Count(run => run.CheckedAt >= day && !run.Healthy),
                all.Count(run => run.CheckedAt >= week),
                all.Count(run => run.CheckedAt >= week && !run.Healthy),
                all.Where(run => !run.Healthy).Max(run => (DateTimeOffset?)run.CheckedAt),
                all.Min(run => (DateTimeOffset?)run.CheckedAt)))
            .FirstOrDefaultAsync(cancellationToken) ?? new InvariantHistoryStats(0, 0, 0, 0, null, null);

        var more = page.Count > limit;
        var items = more ? page[..limit] : page;
        return new InvariantHistoryPage(items, more ? items[^1].CheckedAt : null, stats);
    }

    public Task<int> PruneAsync(DateTimeOffset onDemandBefore, DateTimeOffset allBefore, CancellationToken cancellationToken) =>
        db.Set<InvariantRunRecord>()
            .Where(run => run.CheckedAt < allBefore || (run.CheckedAt < onDemandBefore && run.Healthy && run.Trigger == InvariantTriggers.OnDemand))
            .ExecuteDeleteAsync(cancellationToken);

    private static InvariantRun ToRun(InvariantRunRecord record) => new(
        record.Id,
        record.CheckedAt,
        record.Healthy,
        record.DurationMilliseconds,
        record.Trigger,
        record.RequestedBy,
        JsonSerializer.Deserialize<List<InvariantCheck>>(record.Checks, JsonSerializerOptions.Web) ?? []);
}

/// <summary>
/// Runs the invariant checker and keeps the result (M14.C6). A plain read reuses a run younger than
/// <see cref="InvariantOptions.ReuseSeconds"/>, so dashboards polling from many tabs do not each scan the whole
/// ledger; "Check now", the schedule and simulations always run afresh.
/// </summary>
public sealed class InvariantService(ILedgerInvariantChecker checker, IInvariantHistory history, LedgerMetrics metrics, InvariantOptions options, TimeProvider timeProvider)
{
    public async Task<InvariantRun> RunAsync(string trigger, string? requestedBy, CancellationToken cancellationToken)
    {
        var report = await checker.CheckAsync(cancellationToken);
        metrics.Record(report);
        return await history.AddAsync(report, trigger, requestedBy, cancellationToken);
    }

    /// <summary>The latest run if it is recent enough, otherwise a new one.</summary>
    public async Task<InvariantRun> CurrentAsync(string? requestedBy, CancellationToken cancellationToken)
    {
        if (options.ReuseSeconds > 0
            && await history.LatestAsync(cancellationToken) is { } latest
            && timeProvider.GetUtcNow() - latest.CheckedAt < TimeSpan.FromSeconds(options.ReuseSeconds))
        {
            return latest;
        }

        return await RunAsync(InvariantTriggers.OnDemand, requestedBy, cancellationToken);
    }

    /// <summary>Applies the retention: <see cref="InvariantOptions.OnDemandHistoryDays"/> and <see cref="InvariantOptions.HistoryDays"/>.</summary>
    public Task<int> PruneAsync(CancellationToken cancellationToken)
    {
        var now = timeProvider.GetUtcNow();
        return history.PruneAsync(now.AddDays(-options.OnDemandHistoryDays), now.AddDays(-options.HistoryDays), cancellationToken);
    }
}
