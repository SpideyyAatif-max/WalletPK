using WalletPK.Common.Results;
using WalletPK.Simulation.Application;
using WalletPK.Simulation.Domain;
using WalletPK.Web.Authentication;
using WalletPK.Web.Errors;
using WalletPK.Web.Identity;

namespace WalletPK.Simulation.Api.Endpoints;

/// <param name="Count">How many users the pool should hold (FR-7.1: up to 10,000).</param>
/// <param name="Mix">Profile weights, e.g. {"student": 40, "salaried": 60}; the default population when left out.</param>
public sealed record GrowUsersRequest(int? Count, Dictionary<string, double>? Mix);

/// <param name="TargetTps">Actions per second to reach.</param>
/// <param name="RampSeconds">Seconds to climb from the current rate (0: at once).</param>
/// <param name="DurationSeconds">Seconds to run (0: until stopped).</param>
/// <param name="MaxConcurrency">Requests in flight at most.</param>
/// <param name="Mix">Overrides the profiles: weight per action (P2PTransfer, BillPayment, TopUp, QrPayment, BankTransfer, CashIn, CheckBalance).</param>
/// <param name="Profiles">Only users with these profiles take part.</param>
/// <param name="TrackCompletionRate">Share of transfers followed to completion (0–1).</param>
public sealed record TrafficRequest(
    double? TargetTps, int? RampSeconds, int? DurationSeconds, int? MaxConcurrency,
    Dictionary<ActionKind, double>? Mix, List<string>? Profiles, double? TrackCompletionRate)
{
    public TrafficPlan ToPlan(TrafficPlan? current = null) => new(
        TargetTps ?? current?.TargetTps ?? 10,
        RampSeconds ?? 0,
        DurationSeconds ?? current?.DurationSeconds ?? 0,
        MaxConcurrency ?? current?.MaxConcurrency ?? 200,
        Mix ?? current?.Mix,
        Profiles ?? current?.Profiles,
        TrackCompletionRate ?? current?.TrackCompletionRate ?? 0.1);
}

/// <param name="Parameters">Overrides the scenario's defaults, e.g. {"users": 500, "tps": 100}.</param>
public sealed record RunScenarioRequest(Dictionary<string, double>? Parameters);

/// <summary>
/// The Simulation and Chaos API (M13). Everyone on staff can watch; only admins drive:
/// <list type="bullet">
/// <item>GET  /api/simulation/profiles                    the behaviour profiles</item>
/// <item>GET  /api/simulation/users; POST {count, mix}    the virtual user pool; grow it (in the background)</item>
/// <item>GET  /api/simulation/traffic                     live figures; POST /traffic/start, PUT /traffic (change), POST /traffic/pause|resume|stop</item>
/// <item>GET  /api/simulation/chaos                       faults in force and containers; PUT|DELETE /chaos/providers/{provider}; POST /chaos/containers/{name}/stop|start; DELETE /chaos (all back to normal)</item>
/// <item>GET  /api/simulation/scenarios                   S1–S8 and their parameters; POST /scenarios/{id}/run {parameters}</item>
/// <item>GET  /api/simulation/cities                      the cities on the money-flow map and their virtual users</item>
/// <item>GET  /api/simulation/runs, /runs/{id}            run reports; GET /runs/{id}/report.pdf; POST /runs/{id}/cancel</item>
/// </list>
/// </summary>
public static class SimulationEndpoints
{
    public static IEndpointRouteBuilder MapSimulationEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/simulation").WithTags("Simulation").RequireAuthorization(WalletPkPolicies.Operations);
        var admin = endpoints.MapGroup("/api/simulation").WithTags("Simulation").RequireAuthorization(WalletPkPolicies.Admin);

        group.MapGet("/profiles", () => TypedResults.Ok(Profiles.All));

        // ---- Virtual users (M13.1, M13.2) ----
        group.MapGet("/users", async (UserPool pool, CancellationToken cancellationToken) => TypedResults.Ok(await pool.SummaryAsync(cancellationToken)));
        group.MapGet("/cities", async (UserPool pool, CancellationToken cancellationToken) => TypedResults.Ok(await pool.CitiesAsync(cancellationToken)));

        admin.MapPost("/users", async (GrowUsersRequest request, UserPool pool, SimulationOptions options, CancellationToken cancellationToken) =>
        {
            if (request.Count is not { } count || count < 2 || count > options.MaxUsers)
            {
                return SimulationErrors.Invalid($"Ask for 2 to {options.MaxUsers:N0} users.").ToProblem();
            }

            if (request.Mix?.Keys.FirstOrDefault(name => Profiles.Find(name) is null) is { } unknown)
            {
                return SimulationErrors.Invalid($"'{unknown}' is not a profile; profiles are {string.Join(", ", Profiles.All.Select(profile => profile.Name))}.").ToProblem();
            }

            await pool.LoadAsync(cancellationToken);
            return pool.TryStartGrowing(count, request.Mix)
                ? Results.Accepted("/api/simulation/users", await pool.SummaryAsync(cancellationToken))
                : Error.Conflict("simulation.pool_growing", "The pool is already growing.").ToProblem();
        });

        // ---- Traffic (M13.3) ----
        group.MapGet("/traffic", (TrafficEngine engine) => TypedResults.Ok(engine.Snapshot()));

        admin.MapPost("/traffic/start", async (TrafficRequest request, TrafficEngine engine, ScenarioRunner scenarios, ICurrentUser user, CancellationToken cancellationToken) =>
            scenarios.IsRunning
                ? SimulationErrors.ScenarioRunning.ToProblem()
                : (await engine.StartAsync(request.ToPlan(), Actor(user), null, cancellationToken)).ToHttpResult());

        admin.MapPut("/traffic", (TrafficRequest request, TrafficEngine engine) =>
            engine.Change(request.ToPlan(engine.Snapshot().Plan)).ToHttpResult());

        admin.MapPost("/traffic/pause", (TrafficEngine engine) => engine.Pause().ToHttpResult());
        admin.MapPost("/traffic/resume", (TrafficEngine engine) => engine.Resume().ToHttpResult());
        admin.MapPost("/traffic/stop", async (TrafficEngine engine, ScenarioRunner scenarios) =>
            scenarios.IsRunning ? SimulationErrors.ScenarioRunning.ToProblem() : (await engine.StopAsync()).ToHttpResult());

        // ---- Chaos (M13.4) ----
        group.MapGet("/chaos", async (ChaosController chaos, CancellationToken cancellationToken) => TypedResults.Ok(await chaos.StateAsync(cancellationToken)));

        admin.MapPut("/chaos/providers/{provider}", async (string provider, ProviderFault fault, ChaosController chaos, ICurrentUser user, CancellationToken cancellationToken) =>
            (await chaos.SetFaultAsync(provider, fault, Actor(user), cancellationToken)).ToHttpResult());

        admin.MapDelete("/chaos/providers/{provider}", async (string provider, ChaosController chaos, ICurrentUser user, CancellationToken cancellationToken) =>
            (await chaos.ClearFaultAsync(provider, Actor(user), cancellationToken)).ToHttpResult(_ => Results.NoContent()));

        admin.MapPost("/chaos/containers/{name}/stop", async (string name, ChaosController chaos, ICurrentUser user, CancellationToken cancellationToken) =>
            (await chaos.StopAsync(name, Actor(user), cancellationToken)).ToHttpResult());

        admin.MapPost("/chaos/containers/{name}/start", async (string name, ChaosController chaos, ICurrentUser user, CancellationToken cancellationToken) =>
            (await chaos.StartAsync(name, Actor(user), cancellationToken)).ToHttpResult());

        admin.MapDelete("/chaos", async (ChaosController chaos, IContainerControl containers, ICurrentUser user, CancellationToken cancellationToken) =>
        {
            var cleared = await chaos.ClearFaultAsync(null, Actor(user), cancellationToken);
            if (cleared.IsFailure)
            {
                return cleared.Error.ToProblem();
            }

            if (containers.Enabled)
            {
                foreach (var container in (await containers.ListAsync(cancellationToken)).Where(container => container.State == "exited"))
                {
                    await chaos.StartAsync(container.Name, Actor(user), cancellationToken);
                }
            }

            return Results.Ok(await chaos.StateAsync(cancellationToken));
        });

        // ---- Scenarios and reports (M13.5, M13.6) ----
        group.MapGet("/scenarios", (ScenarioRunner scenarios, IContainerControl containers) =>
            TypedResults.Ok(scenarios.Catalogue.Select(info => new ScenarioView(info, !info.NeedsContainerControl || containers.Enabled))));

        admin.MapPost("/scenarios/{id}/run", async (string id, RunScenarioRequest? request, ScenarioRunner scenarios, ICurrentUser user, CancellationToken cancellationToken) =>
            (await scenarios.StartAsync(id, request?.Parameters, Actor(user), cancellationToken))
                .ToHttpResult(run => TypedResults.Accepted($"/api/simulation/runs/{run.Id}", run)));

        group.MapGet("/runs", async (int? limit, ISimulationStore store, CancellationToken cancellationToken) =>
            TypedResults.Ok(await store.RunsAsync(Math.Clamp(limit ?? 50, 1, 500), cancellationToken)));

        group.MapGet("/runs/{id:guid}", async (Guid id, ISimulationStore store, ScenarioRunner scenarios, CancellationToken cancellationToken) =>
            scenarios.Current is { } current && current.Id == id
                ? Result.Success(current).ToHttpResult()
                : (await store.RunAsync(id, cancellationToken) is { } run ? Result.Success(run) : Result.Failure<SimulationRun>(SimulationErrors.RunNotFound)).ToHttpResult());

        // The report as a PDF to keep or send (M14.D6).
        group.MapGet("/runs/{id:guid}/report.pdf", async (Guid id, ISimulationStore store, ScenarioRunner scenarios, IRunReportRenderer renderer, CancellationToken cancellationToken) =>
            (scenarios.Current is { } current && current.Id == id ? current : await store.RunAsync(id, cancellationToken)) is { } run
                ? Results.File(renderer.Render(run, ScenarioCatalogue.Find(run.Scenario)), "application/pdf", RunReportFileName(run))
                : Result.Failure<SimulationRun>(SimulationErrors.RunNotFound).ToHttpResult());

        admin.MapPost("/runs/{id:guid}/cancel", (Guid id, ScenarioRunner scenarios) => scenarios.Cancel(id).ToHttpResult());

        return endpoints;
    }

    private static string RunReportFileName(SimulationRun run) =>
        $"walletpk-{run.Scenario.ToLowerInvariant()}-{run.StartedAt.ToOffset(TimeSpan.FromHours(5)):yyyyMMdd-HHmm}.pdf";

    private static string Actor(ICurrentUser user) => $"user:{user.GetRequiredId().Value}";
}

/// <summary>A scenario as the launcher shows it.</summary>
/// <param name="Info">What it is.</param>
/// <param name="Available">Whether it can run here (S7 needs container control).</param>
public sealed record ScenarioView(ScenarioInfo Info, bool Available);
