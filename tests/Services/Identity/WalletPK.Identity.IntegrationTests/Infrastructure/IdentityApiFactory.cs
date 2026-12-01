using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using StackExchange.Redis;
using Testcontainers.PostgreSql;
using Testcontainers.Redis;
using WalletPK.Identity.Application.Abstractions;

namespace WalletPK.Identity.IntegrationTests.Infrastructure;

/// <summary>
/// Runs the real Identity API against real PostgreSQL and Redis, each in a throwaway Docker
/// container started for the test run (Testcontainers). The database is migrated on startup,
/// exactly as in development. SMS messages are captured so tests can read the OTP, and tokens
/// are signed with a temporary in-memory key.
/// </summary>
public sealed class IdentityApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("walletpk_identity")
        .WithUsername("walletpk")
        .WithPassword("walletpk_test")
        .Build();

    private readonly RedisContainer _redis = new RedisBuilder("redis:7.4-alpine").Build();

    public CapturingSmsSender Sms { get; } = new();

    /// <summary>The networks' SIM-swap answers (M10.F4): record a SIM change for a number.</summary>
    public TestSimSwap SimSwap { get; } = new();

    public async ValueTask InitializeAsync() =>
        await Task.WhenAll(_postgres.StartAsync(), _redis.StartAsync());

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _postgres.DisposeAsync();
        await _redis.DisposeAsync();
    }

    /// <summary>Ends the 30-second resend cooldown early, so a test can request a second OTP for the same number.</summary>
    public Task ClearOtpCooldownAsync(OtpPurpose purpose, string e164PhoneNumber) =>
        Services.GetRequiredService<IConnectionMultiplexer>().GetDatabase()
            .KeyDeleteAsync($"identity:otp-cooldown:{purpose.ToString().ToUpperInvariant()}:{e164PhoneNumber}");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:IdentityDb"] = _postgres.GetConnectionString(),
            ["ConnectionStrings:Redis"] = _redis.GetConnectionString(),
            ["Database:MigrateOnStartup"] = "true",

            // No Kafka here: outbox rows are checked in the database; the relay is tested with real Kafka elsewhere.
            ["Outbox:Relay:Enabled"] = "false",
            ["Jwt:SigningKeyPath"] = string.Empty,
            ["Observability:WriteToConsole"] = "false",
            ["Observability:WriteToSeq"] = "false",
            ["Observability:ExportTraces"] = "false",
            ["Observability:ExportMetrics"] = "false",
        }));

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<ISmsSender>();
            services.AddSingleton<ISmsSender>(Sms);
            services.RemoveAll<ISimSwapClient>();
            services.AddSingleton<ISimSwapClient>(SimSwap);
        });
    }
}

/// <summary>All Identity integration tests share one API and one set of containers.</summary>
[CollectionDefinition(Name)]
public sealed class IdentityCollection : ICollectionFixture<IdentityApiFactory>
{
    public const string Name = "Identity API";
}

/// <summary>The networks as the tests want them: no SIM ever changed, unless recorded.</summary>
public sealed class TestSimSwap : ISimSwapClient
{
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTimeOffset> _changes = new(StringComparer.Ordinal);

    public void Record(string e164, DateTimeOffset changedAt) => _changes[e164] = changedAt;

    public Task<DateTimeOffset?> LatestSimChangeAsync(WalletPK.Identity.Domain.Users.PhoneNumber phoneNumber, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(phoneNumber);
        return Task.FromResult(_changes.TryGetValue(phoneNumber.Value, out var at) ? at : (DateTimeOffset?)null);
    }
}
