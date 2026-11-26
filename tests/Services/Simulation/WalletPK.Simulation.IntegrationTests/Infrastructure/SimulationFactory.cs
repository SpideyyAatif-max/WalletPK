using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using Confluent.Kafka;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using Testcontainers.Kafka;
using Testcontainers.PostgreSql;
using WalletPK.Messaging;
using WalletPK.Messaging.Kafka;
using WalletPK.Simulation.Application;
using WalletPK.Simulation.Application.Scenarios;
using WalletPK.Simulation.Domain;

namespace WalletPK.Simulation.IntegrationTests.Infrastructure;

/// <summary>
/// The simulator under test with real PostgreSQL and Kafka; the platform, the providers and Docker are
/// <see cref="FakePlatform"/>, <see cref="FakeProviders"/> and <see cref="FakeContainers"/>. S7 is swapped
/// for <see cref="HoldingScenario"/>, which stops Kafka and waits to be cancelled.
/// </summary>
public sealed class SimulationFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer _postgres = new PostgreSqlBuilder("postgres:17-alpine")
        .WithDatabase("walletpk_simulation").WithUsername("walletpk").WithPassword("walletpk_test").Build();

    private readonly KafkaContainer _kafka = new KafkaBuilder("apache/kafka:4.3.1").Build();

    private readonly RSA _rsa = RSA.Create(2048);

    public SimulationFactory() => SigningKey = new RsaSecurityKey(_rsa) { KeyId = "test-signing-key" };

    public RsaSecurityKey SigningKey { get; }

    public FakePlatform Platform { get; } = new();

    public FakeProviders Providers { get; } = new();

    public FakeContainers Containers { get; } = new();

    public async ValueTask InitializeAsync()
    {
        await Task.WhenAll(_postgres.StartAsync(), _kafka.StartAsync());
        _ = Server;
    }

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        await _postgres.DisposeAsync();
        await _kafka.DisposeAsync();
        _rsa.Dispose();
    }

    public HttpClient ClientFor(string role)
    {
        var now = DateTime.UtcNow;
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "walletpk-identity",
            Audience = "walletpk-api",
            IssuedAt = now.AddMinutes(-1),
            NotBefore = now.AddMinutes(-1),
            Expires = now.AddMinutes(60),
            Claims = new Dictionary<string, object>
            {
                ["sub"] = Guid.NewGuid().ToString(),
                ["device_id"] = "0193f1c4-0000-7000-8000-000000000001",
                ["kyc_tier"] = "L3",
                ["role"] = role,
            },
            SigningCredentials = new SigningCredentials(SigningKey, SecurityAlgorithms.RsaSha256),
        });
        var client = CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client;
    }

    /// <summary>Grows the pool to at least <paramref name="count"/> ready users and waits for it.</summary>
    public async Task<JsonElement> GrowAsync(HttpClient admin, int count, object? mix = null)
    {
        ArgumentNullException.ThrowIfNull(admin);
        using var grown = await admin.PostAsJsonAsync(new Uri("/api/simulation/users", UriKind.Relative), new { count, mix }, Cancel);
        ((int)grown.StatusCode).ShouldBeOneOf(200, 202);
        return await PollAsync(admin, "/api/simulation/users", users => users.GetProperty("total").GetInt32() >= count && !Growing(users), TimeSpan.FromSeconds(60));
    }

    /// <summary>GETs <paramref name="path"/> until <paramref name="done"/> holds.</summary>
    public static async Task<JsonElement> PollAsync(HttpClient client, string path, Func<JsonElement, bool> done, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(client);
        ArgumentNullException.ThrowIfNull(done);
        var deadline = DateTime.UtcNow + timeout;
        JsonElement last = default;
        while (DateTime.UtcNow < deadline)
        {
            last = await client.GetFromJsonAsync<JsonElement>(new Uri(path, UriKind.Relative), Cancel);
            if (done(last))
            {
                return last;
            }

            await Task.Delay(200, Cancel);
        }

        throw new TimeoutException($"{path} never got there; last: {last}");
    }

    /// <summary>The newest sim.metrics messages, read from the start of the topic.</summary>
    public List<JsonElement> ReadMetrics(Func<IReadOnlyList<JsonElement>, bool> done, TimeSpan timeout)
    {
        ArgumentNullException.ThrowIfNull(done);
        using var consumer = new ConsumerBuilder<string, string>(new ConsumerConfig
        {
            BootstrapServers = _kafka.GetBootstrapAddress(),
            GroupId = $"test-reader-{Guid.NewGuid():N}",
            AutoOffsetReset = AutoOffsetReset.Earliest,
            EnableAutoCommit = false,
        }).Build();
        consumer.Subscribe(KafkaTopics.SimulationMetrics);
        var read = new List<JsonElement>();
        var deadline = DateTime.UtcNow + timeout;
        try
        {
            while (DateTime.UtcNow < deadline && !done(read))
            {
                var result = consumer.Consume(TimeSpan.FromMilliseconds(250));
                if (result?.Message is not null && KafkaMessages.TryFromMessage(result.Topic, result.Message, out var envelope, out _))
                {
                    read.Add(JsonDocument.Parse(envelope!.Payload).RootElement.Clone());
                }
            }
        }
        finally
        {
            consumer.Close();
        }

        return read;
    }

    private static bool Growing(JsonElement users) =>
        users.TryGetProperty("growing", out var growing) && growing.ValueKind == JsonValueKind.Object && growing.GetProperty("running").GetBoolean();

    private static CancellationToken Cancel => TestContext.Current.CancellationToken;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.UseEnvironment("Development");
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["ConnectionStrings:SimulationDb"] = _postgres.GetConnectionString(),
            ["Database:MigrateOnStartup"] = "true",
            ["Kafka:BootstrapServers"] = _kafka.GetBootstrapAddress(),
            ["Kafka:EnsureTopics"] = "true",
            ["Simulation:SignUpParallelism"] = "4",
            ["Simulation:Docker:Enabled"] = "false",
            ["Observability:WriteToConsole"] = "false",
            ["Observability:WriteToSeq"] = "false",
            ["Observability:ExportTraces"] = "false",
            ["Observability:ExportMetrics"] = "false",
        }));

        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IGateway>();
            services.AddSingleton<IGateway>(Platform);
            services.RemoveAll<IProviderControl>();
            services.AddSingleton<IProviderControl>(Providers);
            services.RemoveAll<IContainerControl>();
            services.AddSingleton<IContainerControl>(Containers);

            var brokerCrash = services.Single(descriptor => descriptor.ServiceType == typeof(IScenario) && descriptor.ImplementationType == typeof(BrokerCrash));
            services.Remove(brokerCrash);
            services.AddSingleton<IScenario, HoldingScenario>();

            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                var configuration = new OpenIdConnectConfiguration { Issuer = "walletpk-identity" };
                configuration.SigningKeys.Add(SigningKey);
                options.Configuration = configuration;
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(configuration);
                options.TokenValidationParameters.IssuerSigningKey = SigningKey;
            });
        });
    }
}

/// <summary>In S7's place: stops Kafka, faults a provider, and waits to be cancelled (to test the clean-up).</summary>
public sealed class HoldingScenario : IScenario
{
    public ScenarioInfo Info => ScenarioCatalogue.S7;

    public async Task RunAsync(ScenarioContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        await context.StageAsync(10, "Holding");
        await context.StopContainerAsync("walletpk-kafka");
        await context.FaultAsync("bank:HBL", new ProviderFault(Outage: true));
        await Task.Delay(Timeout.InfiniteTimeSpan, context.Clock, context.Cancellation);
    }
}

[CollectionDefinition(Name)]
public sealed class SimulationCollection : ICollectionFixture<SimulationFactory>
{
    public const string Name = "Simulation";
}
