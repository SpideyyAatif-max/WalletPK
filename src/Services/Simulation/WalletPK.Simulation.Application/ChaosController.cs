using System.Text.Json;
using System.Text.RegularExpressions;
using WalletPK.Common.Results;

namespace WalletPK.Simulation.Application;

/// <summary>Faults for one provider (passed to the mock providers as they are; see their README).</summary>
/// <param name="LatencyMs">Extra delay on every answer.</param>
/// <param name="JitterMs">Up to this much more, at random.</param>
/// <param name="ErrorRate">Share of calls that fail with 500 (0–1).</param>
/// <param name="TimeoutRate">Share of calls that hang and time out (0–1).</param>
/// <param name="TimeoutMs">How long a timed-out call hangs.</param>
/// <param name="AcceptButTimeoutRate">Share of calls done but never answered (0–1).</param>
/// <param name="Outage">Fully down (the "Kill" switch).</param>
/// <param name="OutageMode">Unavailable (503) or ConnectionReset.</param>
/// <param name="DurationSeconds">Lifts by itself after this long.</param>
/// <param name="Operations">Only these kinds of call: lookup, pay, status, other.</param>
public sealed record ProviderFault(
    int? LatencyMs = null,
    int? JitterMs = null,
    double? ErrorRate = null,
    double? TimeoutRate = null,
    int? TimeoutMs = null,
    double? AcceptButTimeoutRate = null,
    bool? Outage = null,
    string? OutageMode = null,
    int? DurationSeconds = null,
    IReadOnlyList<string>? Operations = null);

/// <summary>Faults in force and the containers that may be stopped.</summary>
/// <param name="Providers">As the mock providers report them.</param>
/// <param name="Containers">Each allowed container's state; empty when container control is off.</param>
/// <param name="ContainerControl">Whether containers can be stopped.</param>
/// <param name="Events">The latest chaos actions, newest first.</param>
public sealed record ChaosState(JsonElement? Providers, IReadOnlyList<ContainerState> Containers, bool ContainerControl, IReadOnlyList<RunEvent> Events);

/// <summary>
/// The chaos controller (M13.4, FR-7.2): latency, errors, timeouts and outages for every external provider at
/// runtime, and stopping and starting the platform's own containers (Kafka, a database, a service) from an
/// allowed list. Every action is logged, and copied into the scenario run in progress.
/// </summary>
public sealed partial class ChaosController(IProviderControl providers, IContainerControl containers, TimeProvider timeProvider)
{
    private readonly Lock _gate = new();
    private readonly LinkedList<RunEvent> _events = new();

    /// <summary>Called with each chaos action (the scenario runner copies them into its report).</summary>
    public Action<RunEvent>? Observer { get; set; }

    public async Task<ChaosState> StateAsync(CancellationToken cancellationToken)
    {
        var faults = await providers.AdminAsync(HttpMethod.Get, "/admin/faults", null, cancellationToken);
        var list = containers.Enabled ? await containers.ListAsync(cancellationToken) : [];
        lock (_gate)
        {
            return new ChaosState(faults.Ok ? faults.Body : null, list, containers.Enabled, [.. _events]);
        }
    }

    public async Task<Result<JsonElement>> SetFaultAsync(string provider, ProviderFault fault, string actor, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(fault);
        if (!ValidProvider().IsMatch(provider ?? ""))
        {
            return SimulationErrors.Invalid("Providers are raast, nadra, sms, email, bank:CODE, biller:CODE or telco:CODE.");
        }

        var call = await providers.AdminAsync(HttpMethod.Put, $"/admin/faults/{provider}", fault, cancellationToken);
        if (!call.Ok)
        {
            return call.Status is >= 400 and < 500
                ? SimulationErrors.Invalid($"The providers refused the faults: {call.String("detail") ?? call.ToString()}")
                : Error.Unavailable("simulation.providers_unavailable", $"The mock providers did not answer ({call}).");
        }

        Log(actor, $"Faults on {provider}: {Describe(fault)}");
        return call.Json;
    }

    public async Task<Result<bool>> ClearFaultAsync(string? provider, string actor, CancellationToken cancellationToken)
    {
        var call = await providers.AdminAsync(HttpMethod.Delete, provider is null ? "/admin/faults" : $"/admin/faults/{provider}", null, cancellationToken);
        if (!call.Ok && call.Status != 404)
        {
            return Error.Unavailable("simulation.providers_unavailable", $"The mock providers did not answer ({call}).");
        }

        Log(actor, provider is null ? "Every provider back to normal" : $"{provider} back to normal");
        return true;
    }

    public Task<Result<ContainerState>> StopAsync(string name, string actor, CancellationToken cancellationToken) =>
        ContainerAsync(name, stop: true, actor, cancellationToken);

    public Task<Result<ContainerState>> StartAsync(string name, string actor, CancellationToken cancellationToken) =>
        ContainerAsync(name, stop: false, actor, cancellationToken);

    private async Task<Result<ContainerState>> ContainerAsync(string name, bool stop, string actor, CancellationToken cancellationToken)
    {
        if (!containers.Enabled)
        {
            return SimulationErrors.ContainerControlOff;
        }

        if (!containers.Allowed.Contains(name, StringComparer.Ordinal))
        {
            return SimulationErrors.NotAllowed(name);
        }

        var call = stop ? await containers.StopAsync(name, cancellationToken) : await containers.StartAsync(name, cancellationToken);
        if (!call.Ok && call.Status != 304)
        {
            return Error.Unavailable("simulation.docker_unavailable", $"Docker refused to {(stop ? "stop" : "start")} {name}: {call}.");
        }

        Log(actor, $"{(stop ? "Stopped" : "Started")} container {name}");
        var state = (await containers.ListAsync(cancellationToken)).FirstOrDefault(container => container.Name == name);
        return state ?? new ContainerState(name, stop ? "exited" : "running", null);
    }

    public void Log(string actor, string text)
    {
        var entry = new RunEvent(timeProvider.GetUtcNow(), "chaos", $"{text} ({actor})");
        lock (_gate)
        {
            _events.AddFirst(entry);
            while (_events.Count > 200)
            {
                _events.RemoveLast();
            }
        }

        Observer?.Invoke(entry);
    }

    private static string Describe(ProviderFault fault)
    {
        var parts = new List<string>();
        if (fault.Outage == true)
        {
            parts.Add($"down ({fault.OutageMode ?? "Unavailable"})");
        }

        if (fault.LatencyMs is > 0)
        {
            parts.Add($"+{fault.LatencyMs} ms{(fault.JitterMs is > 0 ? $" ±{fault.JitterMs}" : "")}");
        }

        if (fault.ErrorRate is > 0)
        {
            parts.Add($"{fault.ErrorRate:P0} errors");
        }

        if (fault.TimeoutRate is > 0)
        {
            parts.Add($"{fault.TimeoutRate:P0} timeouts");
        }

        if (fault.AcceptButTimeoutRate is > 0)
        {
            parts.Add($"{fault.AcceptButTimeoutRate:P0} done but unanswered");
        }

        if (fault.Operations is { Count: > 0 })
        {
            parts.Add($"on {string.Join("/", fault.Operations)} calls");
        }

        if (fault.DurationSeconds is > 0)
        {
            parts.Add($"for {fault.DurationSeconds} s");
        }

        return parts.Count == 0 ? "none" : string.Join(", ", parts);
    }

    [GeneratedRegex("^(raast|nadra|sms|email|(bank|biller|telco):[A-Z]{2,10})$")]
    private static partial Regex ValidProvider();
}
