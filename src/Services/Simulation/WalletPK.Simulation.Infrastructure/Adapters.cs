using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Globalization;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using WalletPK.Contracts.Simulation;
using WalletPK.Messaging.Kafka;
using WalletPK.Messaging.Serialization;
using WalletPK.Simulation.Application;
using WalletPK.Simulation.Domain;

namespace WalletPK.Simulation.Infrastructure;

/// <summary>Where the platform is, from "Simulation:Gateway".</summary>
public sealed class GatewayOptions
{
    public const string SectionName = "Simulation:Gateway";

    public Uri? BaseUrl { get; set; }

    /// <summary>
    /// Shared with the gateway (RateLimiting:SimulationKey): with it, each virtual user is rate-limited as the
    /// phone it is, not as one machine.
    /// </summary>
    public string SimulationKey { get; set; } = "";

    public int TimeoutSeconds { get; set; } = 60;

    public bool IsValid() => BaseUrl is { IsAbsoluteUri: true } && TimeoutSeconds is >= 1 and <= 600;
}

/// <summary>Where the mock providers are, from "Simulation:Providers".</summary>
public sealed class ProviderControlOptions
{
    public const string SectionName = "Simulation:Providers";

    public Uri? BaseUrl { get; set; }

    public string AdminKey { get; set; } = "";

    public string ClientKey { get; set; } = "";

    public bool IsValid() => BaseUrl is { IsAbsoluteUri: true } && AdminKey.Length > 0 && ClientKey.Length > 0;
}

/// <summary>Stopping containers (M13.4), from "Simulation:Docker". Off unless switched on with the socket mounted.</summary>
public sealed class DockerOptions
{
    public const string SectionName = "Simulation:Docker";

    public bool Enabled { get; set; }

    public string SocketPath { get; set; } = "/var/run/docker.sock";

    /// <summary>The only containers that may be stopped and started.</summary>
    public List<string> Allowed { get; set; } = [];

    /// <summary>The broker's container (scenario S7).</summary>
    public string KafkaContainer { get; set; } = "walletpk-kafka";

    public IReadOnlyList<string> AllowedOrDefault => Allowed is { Count: > 0 } ? Allowed : ["walletpk-kafka", "walletpk-redis", "walletpk-mock-providers"];
}

/// <summary>The gateway, as a phone sees it.</summary>
internal sealed class GatewayClient(HttpClient http, GatewayOptions options) : IGateway
{
    public const string SimulationKeyHeader = "X-Simulation-Key";
    public const string SimulatedClientHeader = "X-Simulated-Client";

    public async Task<ApiCall> SendAsync(GatewayRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var message = new HttpRequestMessage(request.Method, new Uri(request.Path.TrimStart('/'), UriKind.Relative));
        if (request.Body is not null)
        {
            message.Content = JsonContent.Create(request.Body, options: Http.Json);
        }

        if (request.AccessToken is { } token)
        {
            message.Headers.Authorization = new("Bearer", token);
        }

        if (request.IdempotencyKey is { } key)
        {
            message.Headers.Add("Idempotency-Key", key);
        }

        if (options.SimulationKey.Length > 0 && request.Client is { } client)
        {
            message.Headers.Add(SimulationKeyHeader, options.SimulationKey);
            message.Headers.Add(SimulatedClientHeader, client);
        }

        foreach (var (name, value) in request.Headers ?? new Dictionary<string, string>())
        {
            message.Headers.Add(name, value);
        }

        return await Http.SendAsync(http, message, cancellationToken);
    }
}

/// <summary>The mock providers' control API and settlement files.</summary>
internal sealed class ProviderControlClient(HttpClient http, ProviderControlOptions options) : IProviderControl
{
    public async Task<ApiCall> AdminAsync(HttpMethod method, string path, object? body, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(method, new Uri(path.TrimStart('/'), UriKind.Relative));
        message.Headers.Add("X-Admin-Key", options.AdminKey);
        if (body is not null)
        {
            message.Content = JsonContent.Create(body, options: Http.Json);
        }

        return await Http.SendAsync(http, message, cancellationToken);
    }

    public async Task<string?> SettlementFileAsync(string kind, string code, DateOnly date, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Get, new Uri($"settlement/{kind}/{code}/{date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}", UriKind.Relative));
        message.Headers.Add("X-Api-Key", options.ClientKey);
        using var response = await http.SendAsync(message, cancellationToken);
        return response.IsSuccessStatusCode ? await response.Content.ReadAsStringAsync(cancellationToken) : null;
    }
}

/// <summary>The Docker Engine API over its Unix socket: list, stop and start allowed containers.</summary>
internal sealed class DockerContainerControl(HttpClient http, DockerOptions options) : IContainerControl
{
    public bool Enabled => options.Enabled;

    public IReadOnlyList<string> Allowed => options.AllowedOrDefault;

    public async Task<IReadOnlyList<ContainerState>> ListAsync(CancellationToken cancellationToken)
    {
        var filter = Uri.EscapeDataString(JsonSerializer.Serialize(new Dictionary<string, string[]> { ["name"] = [.. Allowed] }));
        using var message = new HttpRequestMessage(HttpMethod.Get, new Uri($"containers/json?all=true&filters={filter}", UriKind.Relative));
        var call = await Http.SendAsync(http, message, cancellationToken);
        var found = new Dictionary<string, ContainerState>(StringComparer.Ordinal);
        if (call.Ok && call.Body is { ValueKind: JsonValueKind.Array } list)
        {
            foreach (var container in list.EnumerateArray())
            {
                var name = container.GetProperty("Names").EnumerateArray().Select(value => value.GetString()?.TrimStart('/')).FirstOrDefault(value => value is not null && Allowed.Contains(value));
                if (name is not null)
                {
                    found[name] = new ContainerState(name, container.GetProperty("State").GetString() ?? "unknown", container.GetProperty("Status").GetString());
                }
            }
        }

        return [.. Allowed.Select(name => found.GetValueOrDefault(name) ?? new ContainerState(name, call.Ok ? "missing" : "unknown", call.Ok ? null : call.ToString()))];
    }

    public Task<ApiCall> StopAsync(string name, CancellationToken cancellationToken) => ActAsync(name, "stop?t=5", cancellationToken);

    public Task<ApiCall> StartAsync(string name, CancellationToken cancellationToken) => ActAsync(name, "start", cancellationToken);

    private async Task<ApiCall> ActAsync(string name, string action, CancellationToken cancellationToken)
    {
        using var message = new HttpRequestMessage(HttpMethod.Post, new Uri($"containers/{Uri.EscapeDataString(name)}/{action}", UriKind.Relative));
        return await Http.SendAsync(http, message, cancellationToken);
    }

    /// <summary>An HTTP handler that talks to Docker through its Unix socket.</summary>
    public static SocketsHttpHandler Handler(string socketPath) => new()
    {
        ConnectCallback = async (_, cancellationToken) =>
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), cancellationToken);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    };
}

/// <summary>Sending and reading, shared by the clients: any failure becomes an <see cref="ApiCall"/> with status 0.</summary>
internal static class Http
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerOptions.Web)
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    public static async Task<ApiCall> SendAsync(HttpClient http, HttpRequestMessage message, CancellationToken cancellationToken)
    {
        var started = Stopwatch.GetTimestamp();
        try
        {
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseContentRead, cancellationToken);
            var duration = Stopwatch.GetElapsedTime(started);
            var text = await response.Content.ReadAsStringAsync(cancellationToken);
            JsonElement? body = null;
            if (text.Length > 0 && text[0] is '{' or '[')
            {
                try
                {
                    body = JsonDocument.Parse(text).RootElement.Clone();
                }
                catch (JsonException)
                {
                }
            }

            var replayed = response.Headers.TryGetValues("Idempotent-Replayed", out var values) && values.Contains("true", StringComparer.OrdinalIgnoreCase);
            return new ApiCall((int)response.StatusCode, body, duration, replayed);
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or SocketException || (exception is TaskCanceledException && !cancellationToken.IsCancellationRequested))
        {
            return new ApiCall(0, null, Stopwatch.GetElapsedTime(started), Problem: exception.GetType().Name + ": " + exception.Message);
        }
    }
}

/// <summary>Every action, counted for Prometheus (walletpk.sim.actions, walletpk.sim.action.duration).</summary>
internal sealed class SimulationTelemetry : ISimulationTelemetry
{
    private readonly Counter<long> _actions;
    private readonly Histogram<double> _duration;

    public SimulationTelemetry(IMeterFactory meterFactory)
    {
        ArgumentNullException.ThrowIfNull(meterFactory);
        Meter = meterFactory.Create("WalletPK.Simulation");
        _actions = Meter.CreateCounter<long>("walletpk.sim.actions", description: "Virtual users' actions, by action and outcome.");
        _duration = Meter.CreateHistogram<double>("walletpk.sim.action.duration", "ms", "How long the platform took to answer a virtual user.");
    }

    public Meter Meter { get; }

    public void Action(string action, Outcome outcome, TimeSpan duration)
    {
        var tags = new TagList { { "action", action }, { "outcome", outcome.ToString() } };
        _actions.Add(1, tags);
        if (outcome is Outcome.Succeeded or Outcome.Declined)
        {
            _duration.Record(duration.TotalMilliseconds, new TagList { { "action", action } });
        }
    }
}

/// <summary>Publishes the engine's figures on sim.metrics (fire and forget: a broker outage must not slow the traffic).</summary>
internal sealed class KafkaMetricsPublisher(KafkaEventPublisher publisher, JsonEventSerializer serializer, ScenarioRunner scenarios) : IMetricsPublisher
{
    public async Task PublishAsync(EngineSnapshot snapshot, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        var run = scenarios.Current;
        var metrics = new SimulationMetrics(
            run?.Id ?? snapshot.RunId,
            run?.Scenario ?? "traffic",
            snapshot.State,
            run?.Stage,
            run?.Progress ?? 0,
            snapshot.TargetTps,
            snapshot.AchievedTps,
            snapshot.InFlight,
            snapshot.Users,
            snapshot.Actions.Sum(action => action.Succeeded),
            snapshot.Actions.Sum(action => action.Declined),
            snapshot.Actions.Sum(action => action.Failed + action.Throttled),
            snapshot.Timeline.Count > 0 ? snapshot.Timeline[^1].P95Ms : 0,
            snapshot.At,
            [.. snapshot.Flows.Select(flow => new SimulationFlow(flow.From, flow.To, flow.Count, flow.AmountPaisa))]);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        await publisher.PublishAsync(serializer.Wrap(metrics), timeout.Token);
    }
}

/// <summary>Every second while traffic or a scenario runs: the gauges and sim.metrics.</summary>
internal sealed partial class MetricsLoop(
    TrafficEngine engine, ScenarioRunner scenarios, IMetricsPublisher publisher, SimulationTelemetry telemetry, SimulationOptions options, TimeProvider timeProvider, ILogger<MetricsLoop> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        telemetry.Meter.CreateObservableGauge("walletpk.sim.target_tps", () => engine.IsIdle ? 0 : engine.Snapshot().TargetTps, description: "The rate the simulator is asked to drive.");
        telemetry.Meter.CreateObservableGauge("walletpk.sim.in_flight", () => engine.Snapshot().InFlight, description: "Virtual users' requests waiting for an answer.");
        telemetry.Meter.CreateObservableGauge("walletpk.sim.users", () => engine.Snapshot().Users, description: "Virtual users taking part in the traffic.");

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.MetricsIntervalSeconds), timeProvider);
        var failures = 0;
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            if (engine.IsIdle && !scenarios.IsRunning)
            {
                continue;
            }

            try
            {
                await publisher.PublishAsync(engine.Snapshot(), stoppingToken);
                failures = 0;
            }
            catch (Exception exception) when (exception is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
            {
                if (failures++ % 30 == 0)
                {
                    LogPublishFailed(logger, exception.Message);
                }
            }
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "sim.metrics could not be published ({Reason}); the simulation carries on")]
    private static partial void LogPublishFailed(ILogger logger, string reason);
}
