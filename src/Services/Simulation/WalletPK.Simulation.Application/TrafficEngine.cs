using System.Collections.Concurrent;
using System.Diagnostics;
using WalletPK.Common.Results;
using WalletPK.Simulation.Domain;

namespace WalletPK.Simulation.Application;

public static class SimulationErrors
{
    public static readonly Error Busy = Error.Conflict("simulation.busy", "Traffic is already running; stop it first.");
    public static readonly Error ScenarioRunning = Error.Conflict("simulation.scenario_running", "A scenario is running; wait for it or cancel it.");
    public static readonly Error NotRunning = Error.Conflict("simulation.not_running", "No traffic is running.");
    public static readonly Error NoUsers = Error.BusinessRule("simulation.no_users", "There are not enough virtual users: add at least two first (POST /api/simulation/users).");
    public static readonly Error RunNotFound = Error.NotFound("simulation.run_not_found", "No such run.");
    public static readonly Error UnknownScenario = Error.NotFound("simulation.unknown_scenario", "No such scenario: DEMO, S1 to S8 and S6b.");
    public static readonly Error ContainerControlOff = Error.BusinessRule(
        "simulation.container_control_off", "Stopping containers is switched off (Chaos:Docker:Enabled with the Docker socket mounted).");

    public static Error Invalid(string detail) => Error.Validation("simulation.invalid", detail);

    public static Error NotAllowed(string name) => Error.Forbidden("simulation.container_not_allowed", $"'{name}' is not on the list of containers the simulator may stop.");
}

/// <summary>
/// The traffic controller (M13.3): drives the virtual users at the plan's rate (open model: arrivals keep coming
/// whether or not earlier ones were answered), with a ramp, pause and resume, and a cap on requests in flight.
/// One user does one thing at a time, as a person with one phone would.
/// </summary>
public sealed class TrafficEngine(UserPool pool, ActionRunner runner, ISimulationStore store, TimeProvider timeProvider) : IAsyncDisposable
{
    private const int TickMilliseconds = 50;

    private static readonly Dictionary<string, WeightedPicker<ActionKind>> ProfilePickers =
        Profiles.All.ToDictionary(profile => profile.Name, profile => new WeightedPicker<ActionKind>(profile.Actions), StringComparer.Ordinal);

    private readonly Lock _gate = new();
    private readonly ConcurrentDictionary<Guid, byte> _busy = new();
    private CancellationTokenSource? _stopping;
    private Task? _loop;
    private Pacer? _pacer;
    private RunStatistics? _statistics;
    private SimulationRun? _run;
    private volatile bool _paused;
    private int _inFlight;
    private int _users;

    public string State => _loop is null || _loop.IsCompleted ? EngineStates.Idle : _paused ? EngineStates.Paused : EngineStates.Running;

    public bool IsIdle => State == EngineStates.Idle;

    /// <summary>The statistics of the current (or last) session.</summary>
    public RunStatistics? Statistics => _statistics;

    /// <summary>
    /// Starts traffic. With <paramref name="run"/> the traffic belongs to a scenario, which writes the report;
    /// without, a "traffic" run is recorded and its report written when the traffic stops.
    /// </summary>
    public async Task<Result<EngineSnapshot>> StartAsync(TrafficPlan plan, string actor, SimulationRun? run, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Problem() is { } problem)
        {
            return SimulationErrors.Invalid(problem);
        }

        await pool.LoadAsync(cancellationToken);
        var population = pool.Active(plan.Profiles);
        if (population.Count < 2)
        {
            return SimulationErrors.NoUsers;
        }

        var now = timeProvider.GetUtcNow();
        var owns = run is null;
        run ??= new SimulationRun
        {
            Id = Guid.CreateVersion7(now),
            Scenario = "traffic",
            Title = "Traffic session",
            Parameters = new Dictionary<string, double>
            {
                ["tps"] = plan.TargetTps,
                ["rampSeconds"] = plan.RampSeconds,
                ["durationSeconds"] = plan.DurationSeconds,
                ["users"] = population.Count,
            },
            StartedBy = actor,
            StartedAt = now,
            Stage = "Running",
        };

        lock (_gate)
        {
            if (!IsIdle)
            {
                return SimulationErrors.Busy;
            }

            _stopping = new CancellationTokenSource();
            _pacer = new Pacer(plan);
            _statistics = new RunStatistics();
            _run = run;
            _paused = false;
            _users = population.Count;
            _loop = Task.Run(() => LoopAsync(_pacer, _statistics, run, owns, _stopping.Token), CancellationToken.None);
        }

        if (owns)
        {
            await store.AddRunAsync(run, cancellationToken);
        }

        return Snapshot();
    }

    public Result<EngineSnapshot> Pause()
    {
        if (IsIdle)
        {
            return SimulationErrors.NotRunning;
        }

        _paused = true;
        return Snapshot();
    }

    public Result<EngineSnapshot> Resume()
    {
        if (IsIdle)
        {
            return SimulationErrors.NotRunning;
        }

        _paused = false;
        return Snapshot();
    }

    /// <summary>A new rate, ramp or mix from now on, without stopping.</summary>
    public Result<EngineSnapshot> Change(TrafficPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        if (plan.Problem() is { } problem)
        {
            return SimulationErrors.Invalid(problem);
        }

        lock (_gate)
        {
            if (IsIdle || _pacer is null)
            {
                return SimulationErrors.NotRunning;
            }

            _pacer.Change(plan, _pacer.Elapsed);
        }

        return Snapshot();
    }

    /// <summary>Stops starting new actions, waits for the ones in flight, and (for a traffic session) writes the report.</summary>
    public async Task<Result<EngineSnapshot>> StopAsync()
    {
        Task? loop;
        lock (_gate)
        {
            if (IsIdle)
            {
                return SimulationErrors.NotRunning;
            }

            _stopping?.Cancel();
            loop = _loop;
        }

        if (loop is not null)
        {
            await loop;
        }

        return Snapshot();
    }

    /// <summary>Waits until the plan's duration is over (or the traffic is stopped).</summary>
    public async Task WaitAsync(CancellationToken cancellationToken)
    {
        if (_loop is { } loop)
        {
            await loop.WaitAsync(cancellationToken);
        }
    }

    public EngineSnapshot Snapshot()
    {
        var statistics = _statistics;
        var pacer = _pacer;
        var state = State;
        return new EngineSnapshot(
            state,
            _run?.Id,
            pacer?.Plan,
            Math.Round(pacer?.Elapsed.TotalSeconds ?? 0, 1),
            state == EngineStates.Idle ? 0 : Math.Round(pacer?.CurrentRate ?? 0, 1),
            Math.Round(statistics?.AchievedTps() ?? 0, 1),
            Volatile.Read(ref _inFlight),
            state == EngineStates.Idle ? 0 : _users,
            statistics?.Summary() ?? [],
            statistics?.Timeline(60) ?? [],
            statistics?.RecentFlows() ?? [],
            timeProvider.GetUtcNow());
    }

    private async Task LoopAsync(Pacer pacer, RunStatistics statistics, SimulationRun run, bool ownsRun, CancellationToken stopping)
    {
        var random = new Random();
        var population = pool.Active(pacer.Plan.Profiles);
        var refreshedAt = TimeSpan.Zero;
        var elapsed = TimeSpan.Zero;
        var last = timeProvider.GetTimestamp();
        var inFlight = new ConcurrentDictionary<Task, byte>();
        try
        {
            while (!stopping.IsCancellationRequested && !pacer.Finished)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(TickMilliseconds), timeProvider, stopping);
                var now = timeProvider.GetTimestamp();
                var step = timeProvider.GetElapsedTime(last, now);
                last = now;
                if (_paused)
                {
                    continue;
                }

                elapsed += step;
                int due;
                lock (_gate)
                {
                    due = pacer.Advance(elapsed);
                }

                statistics.Tick((int)elapsed.TotalSeconds, pacer.CurrentRate);
                if (elapsed - refreshedAt > TimeSpan.FromSeconds(5))
                {
                    population = pool.Active(pacer.Plan.Profiles);
                    _users = population.Count;
                    refreshedAt = elapsed;
                }

                statistics.Started(due);
                for (var index = 0; index < due; index++)
                {
                    Dispatch(pacer.Plan, population, statistics, random, inFlight, stopping);
                }
            }
        }
        catch (OperationCanceledException) when (stopping.IsCancellationRequested)
        {
        }
        finally
        {
            // Let the requests already sent finish (their answers belong to the run), but not forever.
            await Task.WhenAny(Task.WhenAll(inFlight.Keys), Task.Delay(TimeSpan.FromSeconds(30), timeProvider, CancellationToken.None));
            statistics.Tick(int.MaxValue, 0);
            if (ownsRun)
            {
                await FinishTrafficRunAsync(run, statistics);
            }
        }
    }

    private void Dispatch(TrafficPlan plan, IReadOnlyList<VirtualUser> population, RunStatistics statistics, Random random, ConcurrentDictionary<Task, byte> inFlight, CancellationToken stopping)
    {
        var (user, action) = Pick(plan, population, random);
        if (user is null || Volatile.Read(ref _inFlight) >= plan.MaxConcurrency)
        {
            statistics.Record(action, Outcome.Skipped, TimeSpan.Zero);
            return;
        }

        Interlocked.Increment(ref _inFlight);
        var context = new ActionContext(statistics, population, plan.TrackCompletionRate);
        var seed = random.Next();
        var task = Task.Run(async () =>
        {
            try
            {
                await runner.RunAsync(action, user, context, new Random(seed), stopping);
            }
            catch (OperationCanceledException) when (stopping.IsCancellationRequested)
            {
            }
            finally
            {
                _busy.TryRemove(user.Id, out _);
                Interlocked.Decrement(ref _inFlight);
            }
        }, CancellationToken.None);
        inFlight[task] = 0;
        _ = task.ContinueWith(done => inFlight.TryRemove(done, out _), TaskScheduler.Default);
    }

    /// <summary>A free user and what it does: by the plan's mix when it has one, else by the user's profile.</summary>
    private (VirtualUser? User, ActionKind Action) Pick(TrafficPlan plan, IReadOnlyList<VirtualUser> population, Random random)
    {
        var mix = plan.Mix is { Count: > 0 } ? new WeightedPicker<ActionKind>(plan.Mix) : null;
        for (var attempt = 0; attempt < 8; attempt++)
        {
            var user = population[random.Next(population.Count)];
            var action = mix is not null
                ? mix.Pick(random.NextDouble())
                : ProfilePickers[user.Profile is { } name && ProfilePickers.ContainsKey(name) ? name : Profiles.Salaried].Pick(random.NextDouble());
            if (!ActionRunner.CanDo(user, action) || user.Frozen)
            {
                continue;
            }

            if (_busy.TryAdd(user.Id, 0))
            {
                return (user, action);
            }
        }

        return (null, mix?.Pick(random.NextDouble()) ?? ActionKind.CheckBalance);
    }

    private async Task FinishTrafficRunAsync(SimulationRun run, RunStatistics statistics)
    {
        run.Actions = [.. statistics.Summary()];
        run.Timeline = [.. statistics.Timeline()];
        run.Flows = [.. statistics.Flows()];
        run.Status = RunStatuses.Completed;
        run.Stage = "Stopped";
        run.Progress = 100;
        run.FinishedAt = timeProvider.GetUtcNow();
        try
        {
            await store.UpdateRunAsync(run, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Trace.TraceWarning($"The traffic report {run.Id} could not be saved: {exception.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stopping?.Cancel();
        if (_loop is { } loop)
        {
            await loop.WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { }, TaskScheduler.Default);
        }

        _stopping?.Dispose();
    }
}
