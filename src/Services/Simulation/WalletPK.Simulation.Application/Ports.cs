using System.Text.Json;

namespace WalletPK.Simulation.Application;

/// <summary>One HTTP call and what came back.</summary>
/// <param name="Status">The HTTP status (0 when no answer came: a timeout or a dropped connection).</param>
/// <param name="Body">The JSON body, if any.</param>
/// <param name="Duration">How long it took.</param>
/// <param name="Replayed">The answer was replayed for a repeated Idempotency-Key.</param>
/// <param name="Problem">Why there was no answer.</param>
public sealed record ApiCall(int Status, JsonElement? Body, TimeSpan Duration, bool Replayed = false, string? Problem = null)
{
    public bool Ok => Status is >= 200 and < 300;

    /// <summary>The problem's error code ("ledger.insufficient_funds"), if the body is a problem.</summary>
    public string? Code => Body is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString() : null;

    public JsonElement Json => Body ?? throw new InvalidOperationException($"No body (HTTP {Status}{(Problem is null ? "" : $": {Problem}")}).");

    public string? String(string property) =>
        Body is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    public long? Long(string property) =>
        Body is { ValueKind: JsonValueKind.Object } body && body.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.Number ? value.GetInt64() : null;

    public override string ToString() => $"HTTP {Status}{(Code is null ? "" : $" {Code}")}{(Problem is null ? "" : $" ({Problem})")}";
}

/// <summary>A request to the platform through the gateway, as a phone would make it.</summary>
/// <param name="Method">GET, POST, PUT, DELETE.</param>
/// <param name="Path">e.g. "/api/payments/p2p-transfers".</param>
/// <param name="Body">Sent as JSON.</param>
/// <param name="AccessToken">The caller's token, if signed in.</param>
/// <param name="Client">Which simulated phone this is (the gateway rate-limits each on its own).</param>
/// <param name="IdempotencyKey">For payments.</param>
/// <param name="Headers">Anything else (the MPIN confirmation).</param>
public sealed record GatewayRequest(
    HttpMethod Method,
    string Path,
    object? Body = null,
    string? AccessToken = null,
    string? Client = null,
    string? IdempotencyKey = null,
    IReadOnlyDictionary<string, string>? Headers = null);

/// <summary>The platform's front door: the API gateway (M13.1: virtual users go through it like real phones).</summary>
public interface IGateway
{
    Task<ApiCall> SendAsync(GatewayRequest request, CancellationToken cancellationToken);
}

/// <summary>The mock providers' control API (faults, settlement mismatches) and their settlement files.</summary>
public interface IProviderControl
{
    /// <summary>An admin call, e.g. PUT /admin/faults/biller:KE.</summary>
    Task<ApiCall> AdminAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken);

    /// <summary>A settlement file as CSV (GET /settlement/{kind}/{code}/{date}).</summary>
    Task<string?> SettlementFileAsync(string kind, string code, DateOnly date, CancellationToken cancellationToken);
}

/// <summary>A container the chaos controller may stop.</summary>
/// <param name="Name">e.g. "walletpk-kafka".</param>
/// <param name="State">running, exited, …, or "unknown".</param>
/// <param name="Status">Docker's words ("Up 3 minutes").</param>
public sealed record ContainerState(string Name, string State, string? Status);

/// <summary>The platform's own containers (M13.4). Only containers on the allowed list can be touched.</summary>
public interface IContainerControl
{
    /// <summary>Whether a Docker Engine is reachable and configured.</summary>
    bool Enabled { get; }

    IReadOnlyList<string> Allowed { get; }

    Task<IReadOnlyList<ContainerState>> ListAsync(CancellationToken cancellationToken);

    Task<ApiCall> StopAsync(string name, CancellationToken cancellationToken);

    Task<ApiCall> StartAsync(string name, CancellationToken cancellationToken);
}

/// <summary>Live figures for the Control Center (published on sim.metrics every second while something runs).</summary>
public interface IMetricsPublisher
{
    Task PublishAsync(EngineSnapshot snapshot, CancellationToken cancellationToken);
}

/// <summary>A run report as a PDF to keep or send (M14.D6).</summary>
public interface IRunReportRenderer
{
    byte[] Render(SimulationRun run, Domain.ScenarioInfo? scenario);
}

/// <summary>Where virtual users and run reports are kept.</summary>
public interface ISimulationStore
{
    Task<IReadOnlyList<VirtualUser>> UsersAsync(CancellationToken cancellationToken);

    Task<VirtualUser?> UserByProfileAsync(string profile, CancellationToken cancellationToken);

    Task AddUserAsync(VirtualUser user, CancellationToken cancellationToken);

    Task UpdateUserAsync(VirtualUser user, CancellationToken cancellationToken);

    Task AddRunAsync(SimulationRun run, CancellationToken cancellationToken);

    Task UpdateRunAsync(SimulationRun run, CancellationToken cancellationToken);

    Task<SimulationRun?> RunAsync(Guid id, CancellationToken cancellationToken);

    /// <summary>Newest first, without the timeline.</summary>
    Task<IReadOnlyList<SimulationRun>> RunsAsync(int limit, CancellationToken cancellationToken);
}
