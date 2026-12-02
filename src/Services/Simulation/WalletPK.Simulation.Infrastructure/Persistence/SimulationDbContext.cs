using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using WalletPK.Simulation.Application;

namespace WalletPK.Simulation.Infrastructure.Persistence;

/// <summary>The Simulation database (walletpk_simulation): virtual users and run reports.</summary>
public sealed class SimulationDbContext(DbContextOptions<SimulationDbContext> options) : DbContext(options)
{
    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        modelBuilder.ApplyConfiguration(new VirtualUserConfiguration());
        modelBuilder.ApplyConfiguration(new SimulationRunConfiguration());
    }
}

internal sealed class VirtualUserConfiguration : IEntityTypeConfiguration<VirtualUser>
{
    public void Configure(EntityTypeBuilder<VirtualUser> builder)
    {
        builder.ToTable("virtual_users");
        builder.HasKey(user => user.Id);
        builder.Property(user => user.Id).ValueGeneratedNever();
        builder.Property(user => user.Profile).HasMaxLength(20).IsRequired();
        builder.Property(user => user.Phone).HasMaxLength(20).IsRequired();
        builder.Property(user => user.Mpin).HasMaxLength(6).IsRequired();
        builder.Property(user => user.Name).HasMaxLength(100).IsRequired();
        builder.Property(user => user.City).HasMaxLength(50).IsRequired();
        builder.Property(user => user.InstallationId).HasMaxLength(64).IsRequired();
        builder.Property(user => user.Cnic).HasMaxLength(13);
        builder.HasIndex(user => user.Phone).IsUnique();
        builder.HasIndex(user => user.Profile);
    }
}

internal sealed class SimulationRunConfiguration : IEntityTypeConfiguration<SimulationRun>
{
    public void Configure(EntityTypeBuilder<SimulationRun> builder)
    {
        builder.ToTable("simulation_runs");
        builder.HasKey(run => run.Id);
        builder.Property(run => run.Id).ValueGeneratedNever();
        builder.Property(run => run.Scenario).HasMaxLength(10).IsRequired();
        builder.Property(run => run.Title).HasMaxLength(100).IsRequired();
        builder.Property(run => run.Status).HasMaxLength(12).IsRequired();
        builder.Property(run => run.Stage).HasMaxLength(500).IsRequired();
        builder.Property(run => run.StartedBy).HasMaxLength(100).IsRequired();
        builder.Property(run => run.Error).HasMaxLength(2_000);
        builder.Ignore(run => run.Passed);
        Json(builder.Property(run => run.Parameters));
        Json(builder.Property(run => run.Checks));
        Json(builder.Property(run => run.Actions));
        Json(builder.Property(run => run.Timeline));
        Json(builder.Property(run => run.Events));
        Json(builder.Property(run => run.Flows));
        builder.Property(run => run.Invariants)
            .HasColumnType("jsonb")
            .HasConversion(
                value => value.HasValue ? value.Value.GetRawText() : null,
                text => text == null ? null : JsonDocument.Parse(text, default).RootElement.Clone(),
                new ValueComparer<JsonElement?>((left, right) => Raw(left) == Raw(right), value => Raw(value).GetHashCode(StringComparison.Ordinal), value => value));
        builder.HasIndex(run => run.StartedAt);
    }

    /// <summary>A collection kept as one jsonb document (it is only ever read and written whole).</summary>
    private static void Json<T>(PropertyBuilder<T> property) where T : class =>
        property.HasColumnType("jsonb")
            .HasConversion(
                value => JsonSerializer.Serialize(value, JsonSerializerOptions.Web),
                text => JsonSerializer.Deserialize<T>(text, JsonSerializerOptions.Web)!,
                new ValueComparer<T>(
                    (left, right) => JsonSerializer.Serialize(left, JsonSerializerOptions.Web) == JsonSerializer.Serialize(right, JsonSerializerOptions.Web),
                    value => JsonSerializer.Serialize(value, JsonSerializerOptions.Web).GetHashCode(StringComparison.Ordinal),
                    value => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, JsonSerializerOptions.Web), JsonSerializerOptions.Web)!));

    private static string Raw(JsonElement? value) => value.HasValue ? value.Value.GetRawText() : "";
}

/// <summary>The store, safe to use from the engine's threads: each operation has its own context.</summary>
internal sealed class SimulationStore(IDbContextFactory<SimulationDbContext> contexts) : ISimulationStore
{
    private readonly SemaphoreSlim _runWrites = new(1, 1);

    public async Task<IReadOnlyList<VirtualUser>> UsersAsync(CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await db.Set<VirtualUser>().AsNoTracking().OrderBy(user => user.CreatedAt).ToListAsync(cancellationToken);
    }

    public async Task<VirtualUser?> UserByProfileAsync(string profile, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await db.Set<VirtualUser>().AsNoTracking().Where(user => user.Profile == profile && user.Ready).OrderBy(user => user.CreatedAt).FirstOrDefaultAsync(cancellationToken);
    }

    public async Task AddUserAsync(VirtualUser user, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        db.Add(user);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task UpdateUserAsync(VirtualUser user, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        db.Update(user);
        await db.SaveChangesAsync(cancellationToken);
    }

    public async Task AddRunAsync(SimulationRun run, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        db.Add(run);
        await db.SaveChangesAsync(cancellationToken);
    }

    /// <summary>A run is written by its scenario and read by the API at the same time: writes go one at a time.</summary>
    public async Task UpdateRunAsync(SimulationRun run, CancellationToken cancellationToken)
    {
        await _runWrites.WaitAsync(cancellationToken);
        try
        {
            await using var db = await contexts.CreateDbContextAsync(cancellationToken);
            SimulationRun copy;
            lock (run.Events)
            {
                copy = Snapshot(run);
            }

            db.Update(copy);
            await db.SaveChangesAsync(cancellationToken);
        }
        finally
        {
            _runWrites.Release();
        }
    }

    public async Task<SimulationRun?> RunAsync(Guid id, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        return await db.Set<SimulationRun>().AsNoTracking().SingleOrDefaultAsync(run => run.Id == id, cancellationToken);
    }

    public async Task<IReadOnlyList<SimulationRun>> RunsAsync(int limit, CancellationToken cancellationToken)
    {
        await using var db = await contexts.CreateDbContextAsync(cancellationToken);
        var runs = await db.Set<SimulationRun>().AsNoTracking().OrderByDescending(run => run.StartedAt).Take(limit).ToListAsync(cancellationToken);
        foreach (var run in runs)
        {
            run.Timeline = [];
            run.Flows = [];
            run.Invariants = null;
        }

        return runs;
    }

    /// <summary>A copy, so the scenario can keep adding to its lists while this one is saved.</summary>
    private static SimulationRun Snapshot(SimulationRun run) => new()
    {
        Id = run.Id,
        Scenario = run.Scenario,
        Title = run.Title,
        Parameters = new Dictionary<string, double>(run.Parameters),
        Status = run.Status,
        Stage = run.Stage.Length > 500 ? run.Stage[..500] : run.Stage,
        Progress = run.Progress,
        StartedBy = run.StartedBy,
        StartedAt = run.StartedAt,
        FinishedAt = run.FinishedAt,
        Checks = [.. run.Checks],
        Actions = [.. run.Actions],
        Timeline = [.. run.Timeline],
        Events = [.. run.Events],
        Flows = [.. run.Flows],
        Invariants = run.Invariants,
        Error = run.Error is { Length: > 2_000 } error ? error[..2_000] : run.Error,
    };
}
