using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Microsoft.Extensions.Logging;
using WalletPK.Identity.Application.Abstractions;
using WalletPK.Identity.Domain.Users;

namespace WalletPK.Identity.Infrastructure.Telcos;

/// <summary>Where the SIM-swap question goes, from the "SimSwap" section (M10.F4).</summary>
public sealed class SimSwapOptions
{
    public const string SectionName = "SimSwap";

    /// <summary>"Simulated" (in-process: no number ever changed SIM, unless a test says so) or "Http" (the mock networks).</summary>
    public string Mode { get; set; } = "Simulated";

    /// <summary>The networks' API, e.g. http://mock-providers:8080/ (Http mode).</summary>
    public string BaseUrl { get; set; } = "";

    /// <summary>Sent as X-Api-Key (Http mode).</summary>
    public string ApiKey { get; set; } = "";

    /// <summary>A sign-in does not wait longer than this for the answer.</summary>
    public int TimeoutSeconds { get; set; } = 2;

    public bool UsesHttp => string.Equals(Mode, "Http", StringComparison.OrdinalIgnoreCase);

    public bool IsValid() =>
        (UsesHttp || string.Equals(Mode, "Simulated", StringComparison.OrdinalIgnoreCase))
        && (!UsesHttp || (Uri.TryCreate(BaseUrl, UriKind.Absolute, out _) && ApiKey.Length > 0))
        && TimeoutSeconds is >= 1 and <= 30;
}

/// <summary>
/// The in-process stand-in: the network knows of no SIM change unless one was recorded with
/// <see cref="Record"/> (tests). Used when no mock networks are running.
/// </summary>
internal sealed class SimulatedSimSwapClient : ISimSwapClient
{
    private readonly ConcurrentDictionary<string, DateTimeOffset> _changes = new(StringComparer.Ordinal);

    public void Record(string phoneNumber, DateTimeOffset changedAt) => _changes[phoneNumber] = changedAt;

    public Task<DateTimeOffset?> LatestSimChangeAsync(PhoneNumber phoneNumber, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(phoneNumber);
        return Task.FromResult(_changes.TryGetValue(phoneNumber.Value, out var at) ? at : (DateTimeOffset?)null);
    }
}

/// <summary>
/// Asks the networks over HTTP (POST /telcos/sim-swap/retrieve-date, CAMARA's shape). A signal, not a gate:
/// an error or a timeout is "not known", logged, and the sign-in goes on (the cooling-off still applies).
/// </summary>
internal sealed partial class HttpSimSwapClient(HttpClient http, ILogger<HttpSimSwapClient> logger) : ISimSwapClient
{
    public async Task<DateTimeOffset?> LatestSimChangeAsync(PhoneNumber phoneNumber, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(phoneNumber);
        try
        {
            using var response = await http.PostAsJsonAsync("telcos/sim-swap/retrieve-date", new { phoneNumber = phoneNumber.Value }, cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                LogUnavailable(logger, $"HTTP {(int)response.StatusCode}");
                return null;
            }

            return (await response.Content.ReadFromJsonAsync<Answer>(cancellationToken))?.LatestSimChange;
        }
        catch (HttpRequestException exception)
        {
            LogUnavailable(logger, exception.Message);
            return null;
        }
        catch (TaskCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            LogUnavailable(logger, "timed out");
            return null;
        }
    }

    [LoggerMessage(Level = LogLevel.Warning, Message = "The SIM-swap check did not answer ({Reason}); going on without it")]
    private static partial void LogUnavailable(ILogger logger, string reason);

    private sealed record Answer(DateTimeOffset? LatestSimChange);
}
