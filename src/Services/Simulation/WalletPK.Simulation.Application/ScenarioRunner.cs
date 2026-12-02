using System.Diagnostics;
using System.Text.Json;
using WalletPK.Common.Results;
using WalletPK.Simulation.Domain;

namespace WalletPK.Simulation.Application;

/// <summary>One scenario preset (S1–S8).</summary>
public interface IScenario
{
    ScenarioInfo Info { get; }

    Task RunAsync(ScenarioContext context);
}

/// <summary>A scenario could not be carried out (as opposed to a check that failed).</summary>
public sealed class ScenarioException(string message) : Exception(message);

/// <summary>Everything a scenario works with while it runs.</summary>
public sealed class ScenarioContext(
    SimulationRun run,
    IReadOnlyDictionary<string, double> values,
    Platform platform,
    UserPool pool,
    TrafficEngine engine,
    ChaosController chaos,
    IProviderControl providers,
    IContainerControl containers,
    TimeProvider timeProvider,
    Func<SimulationRun, Task> save,
    CancellationToken cancellationToken)
{
    private readonly List<string> _stoppedContainers = [];
    private readonly List<string> _faultedProviders = [];
    private readonly List<(string What, Func<Task> Restore)> _restores = [];
    private long _lastSave;

    public SimulationRun Run { get; } = run;

    public Platform Platform { get; } = platform;

    public UserPool Pool { get; } = pool;

    public TrafficEngine Engine { get; } = engine;

    public ChaosController Chaos { get; } = chaos;

    public IProviderControl Providers { get; } = providers;

    public IContainerControl Containers { get; } = containers;

    public TimeProvider Clock { get; } = timeProvider;

    public CancellationToken Cancellation { get; } = cancellationToken;

    public Random Random { get; } = new();

    public string Actor => $"scenario {Run.Scenario}";

    public double Value(string name) => values[name];

    public int Int(string name) => (int)Math.Round(values[name]);

    public long Long(string name) => (long)Math.Round(values[name]);

    public void Check(Check check) => Run.Checks.Add(check);

    public void Note(string text) => Event("note", text);

    public void Event(string kind, string text) => Add(new RunEvent(Clock.GetUtcNow(), kind, text));

    /// <summary>Adds to the run's log (chaos actions arrive from other threads; the store locks the same list to copy it).</summary>
    public void Add(RunEvent entry)
    {
        lock (Run.Events)
        {
            Run.Events.Add(entry);
        }
    }

    /// <summary>A new stage: shown in the run's progress and logged.</summary>
    public async Task StageAsync(int progress, string stage)
    {
        Run.Stage = stage;
        Run.Progress = Math.Clamp(progress, 0, 99);
        Event("stage", stage);
        await save(Run);
        _lastSave = Stopwatch.GetTimestamp();
    }

    /// <summary>Progress within a stage (saved at most every second).</summary>
    public async Task ProgressAsync(int progress)
    {
        Run.Progress = Math.Clamp(progress, Run.Progress, 99);
        if (Stopwatch.GetElapsedTime(_lastSave) > TimeSpan.FromSeconds(1))
        {
            _lastSave = Stopwatch.GetTimestamp();
            await save(Run);
        }
    }

    public async Task<Session> StaffAsync() => await Pool.StaffAsync(Cancellation);

    /// <summary>Faults on a provider; lifted again when the scenario ends, however it ends.</summary>
    public async Task FaultAsync(string provider, ProviderFault fault)
    {
        var result = await Chaos.SetFaultAsync(provider, fault, Actor, Cancellation);
        if (result.IsFailure)
        {
            throw new ScenarioException(result.Error.Message);
        }

        _faultedProviders.Add(provider);
    }

    public async Task ClearFaultAsync(string provider)
    {
        await Chaos.ClearFaultAsync(provider, Actor, CancellationToken.None);
        _faultedProviders.Remove(provider);
    }

    /// <summary>Stops a container; started again when the scenario ends, however it ends.</summary>
    public async Task StopContainerAsync(string name)
    {
        var result = await Chaos.StopAsync(name, Actor, Cancellation);
        if (result.IsFailure)
        {
            throw new ScenarioException(result.Error.Message);
        }

        _stoppedContainers.Add(name);
    }

    public async Task StartContainerAsync(string name)
    {
        var result = await Chaos.StartAsync(name, Actor, CancellationToken.None);
        if (result.IsFailure)
        {
            throw new ScenarioException(result.Error.Message);
        }

        _stoppedContainers.Remove(name);
    }

    /// <summary>Something else to put back when the scenario ends, however it ends (run in reverse order).</summary>
    public void OnRestore(string what, Func<Task> restore) => _restores.Add((what, restore));

    /// <summary>Puts back whatever the scenario broke.</summary>
    internal async Task RestoreAsync()
    {
        for (var i = _restores.Count - 1; i >= 0; i--)
        {
            try
            {
                await _restores[i].Restore();
            }
            catch (Exception exception) when (exception is not OperationCanceledException)
            {
                Event("error", $"Could not restore {_restores[i].What}: {exception.Message}");
            }
        }

        _restores.Clear();

        foreach (var name in _stoppedContainers.ToList())
        {
            await Chaos.StartAsync(name, Actor, CancellationToken.None);
        }

        foreach (var provider in _faultedProviders.ToList())
        {
            await Chaos.ClearFaultAsync(provider, Actor, CancellationToken.None);
        }
    }

    /// <summary>Polls <paramref name="done"/> until it holds or <paramref name="timeout"/> passes; true if it held.</summary>
    public async Task<bool> WaitUntilAsync(Func<Task<bool>> done, TimeSpan timeout, TimeSpan? every = null)
    {
        ArgumentNullException.ThrowIfNull(done);
        var deadline = Clock.GetUtcNow() + timeout;
        while (true)
        {
            if (await done())
            {
                return true;
            }

            if (Clock.GetUtcNow() >= deadline)
            {
                return false;
            }

            await Task.Delay(every ?? TimeSpan.FromMilliseconds(500), Clock, Cancellation);
        }
    }
}

/// <summary>
/// Runs scenario presets (M13.5, FR-7.3), one at a time, in the background: the run report is written as it goes
/// (stage and progress), and at the end gets the scenario's checks, the traffic figures, every chaos action and the
/// Ledger's invariant report. A scenario passes when every check holds.
/// </summary>
public sealed class ScenarioRunner(
    IEnumerable<IScenario> scenarios,
    Platform platform,
    UserPool pool,
    TrafficEngine engine,
    ChaosController chaos,
    IProviderControl providers,
    IContainerControl containers,
    ISimulationStore store,
    TimeProvider timeProvider) : IAsyncDisposable
{
    private readonly Dictionary<string, IScenario> _scenarios = scenarios.ToDictionary(scenario => scenario.Info.Id, StringComparer.OrdinalIgnoreCase);
    private readonly Lock _gate = new();
    private SimulationRun? _current;
    private CancellationTokenSource? _cancel;
    private Task? _task;

    public SimulationRun? Current => _task is { IsCompleted: false } ? _current : null;

    public bool IsRunning => Current is not null;

    public IReadOnlyList<ScenarioInfo> Catalogue => [.. ScenarioCatalogue.All.Where(info => _scenarios.ContainsKey(info.Id))];

    public async Task<Result<SimulationRun>> StartAsync(string id, IReadOnlyDictionary<string, double>? parameters, string actor, CancellationToken cancellationToken)
    {
        if (!_scenarios.TryGetValue(id, out var scenario))
        {
            return SimulationErrors.UnknownScenario;
        }

        var (values, problem) = scenario.Info.Resolve(parameters);
        if (values is null)
        {
            return SimulationErrors.Invalid(problem!);
        }

        if (scenario.Info.NeedsContainerControl && !containers.Enabled)
        {
            return SimulationErrors.ContainerControlOff;
        }

        var now = timeProvider.GetUtcNow();
        var run = new SimulationRun
        {
            Id = Guid.CreateVersion7(now),
            Scenario = scenario.Info.Id,
            Title = scenario.Info.Title,
            Parameters = values.ToDictionary(pair => pair.Key, pair => pair.Value),
            StartedBy = actor,
            StartedAt = now,
            Stage = "Starting",
        };

        lock (_gate)
        {
            if (IsRunning)
            {
                return SimulationErrors.ScenarioRunning;
            }

            if (!engine.IsIdle)
            {
                return SimulationErrors.Busy;
            }

            _current = run;
            _cancel = new CancellationTokenSource();
            _task = Task.Run(() => ExecuteAsync(scenario, run, values, _cancel.Token), CancellationToken.None);
        }

        await store.AddRunAsync(run, cancellationToken);
        return run;
    }

    public Result<SimulationRun> Cancel(Guid id)
    {
        lock (_gate)
        {
            if (Current is not { } run || run.Id != id)
            {
                return SimulationErrors.NotRunning;
            }

            _cancel?.Cancel();
            return run;
        }
    }

    private async Task ExecuteAsync(IScenario scenario, SimulationRun run, IReadOnlyDictionary<string, double> values, CancellationToken cancellationToken)
    {
        var context = new ScenarioContext(run, values, platform, pool, engine, chaos, providers, containers, timeProvider, SaveAsync, cancellationToken);
        chaos.Observer = context.Add;

        // The outcome is decided here but published only after the clean-up: a client that sees the run
        // finished must also see the platform put back (found on a slower machine: a cancelled run read
        // "Cancelled" while its provider fault was still set).
        string status;
        string stage;
        try
        {
            await scenario.RunAsync(context);
            await context.StageAsync(98, "Checking the ledger");
            await InvariantsAsync(context);
            status = run.Checks.Count > 0 && run.Checks.All(check => check.Passed) ? RunStatuses.Passed : RunStatuses.Failed;
            stage = status == RunStatuses.Passed ? "Passed" : $"Failed: {string.Join("; ", run.Checks.Where(check => !check.Passed).Select(check => check.Name))}";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            status = RunStatuses.Cancelled;
            stage = "Cancelled";
        }
        catch (Exception exception) when (exception is ScenarioException or PlatformException or HttpRequestException or TimeoutException or JsonException or InvalidOperationException)
        {
            status = RunStatuses.Error;
            run.Error = exception.Message;
            stage = "Could not finish";
        }

        run.Stage = "Putting things back";
        try
        {
            // The clean-up is part of the report too, so the observer stays until it is done.
            try
            {
                if (!engine.IsIdle)
                {
                    await engine.StopAsync();
                }

                await context.RestoreAsync();
            }
            catch (Exception exception) when (exception is HttpRequestException or TaskCanceledException)
            {
                context.Event("warning", $"Could not undo the scenario's faults: {exception.Message}");
            }
            finally
            {
                chaos.Observer = null;
            }

            if (engine.Statistics is { } statistics && run.Actions.Count == 0 && statistics.Summary().Count > 0 && run.Scenario is "S1" or "S7")
            {
                run.Actions = [.. statistics.Summary()];
                run.Timeline = [.. statistics.Timeline()];
                run.Flows = [.. statistics.Flows()];
            }

            run.Progress = 100;
            run.FinishedAt = timeProvider.GetUtcNow();
        }
        finally
        {
            run.Status = status;
            run.Stage = stage;
            await SaveAsync(run);
        }
    }

    /// <summary>FR-7.3: every report carries the Ledger's invariant checks.</summary>
    private static async Task InvariantsAsync(ScenarioContext context)
    {
        var staff = await context.StaffAsync();
        var report = await context.Platform.SendAsync(staff, HttpMethod.Get, "/api/ledger/invariants?trigger=simulation", cancellationToken: context.Cancellation);
        if (!report.Ok)
        {
            context.Check(Domain.Check.That("Ledger invariants checked", false, "the report", report.ToString()));
            return;
        }

        context.Run.Invariants = report.Json;
        var checks = report.Json.GetProperty("checks").EnumerateArray().ToList();
        var failed = checks.Where(check => !check.GetProperty("passed").GetBoolean()).Select(check => check.GetProperty("name").GetString()).ToList();
        context.Check(Domain.Check.That("Ledger balanced (debits = credits, every invariant)", failed.Count == 0,
            $"{checks.Count} checks pass", failed.Count == 0 ? $"{checks.Count} pass" : $"failing: {string.Join(", ", failed)}"));
        var negative = checks.FirstOrDefault(check => check.GetProperty("name").GetString() == "no_negative_balances");
        if (negative.ValueKind == JsonValueKind.Object)
        {
            context.Check(Domain.Check.That("No negative balances", negative.GetProperty("passed").GetBoolean(), "0", negative.GetProperty("passed").GetBoolean() ? "0" : negative.GetProperty("detail").GetString() ?? "some"));
        }
    }

    private async Task SaveAsync(SimulationRun run)
    {
        try
        {
            await store.UpdateRunAsync(run, CancellationToken.None);
        }
        catch (Exception exception) when (exception is not OutOfMemoryException)
        {
            Trace.TraceWarning($"Run {run.Id} could not be saved: {exception.Message}");
        }
    }

    public async ValueTask DisposeAsync()
    {
        _cancel?.Cancel();
        if (_task is { } task)
        {
            await task.WaitAsync(TimeSpan.FromSeconds(10)).ContinueWith(_ => { }, TaskScheduler.Default);
        }

        _cancel?.Dispose();
    }
}
