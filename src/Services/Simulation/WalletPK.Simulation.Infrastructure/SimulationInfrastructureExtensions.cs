using System.Net;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using WalletPK.Contracts.Simulation;
using WalletPK.Messaging.Kafka;
using WalletPK.Messaging.Serialization;
using WalletPK.Simulation.Application;
using WalletPK.Simulation.Application.Scenarios;
using WalletPK.Simulation.Infrastructure.Persistence;
using WalletPK.Web.Health;

namespace WalletPK.Simulation.Infrastructure;

public static class SimulationInfrastructureExtensions
{
    public const string DatabaseConnectionName = "SimulationDb";

    /// <summary>Registers the simulator: users, traffic, chaos, scenarios and their adapters.</summary>
    public static IServiceCollection AddSimulationServices(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(TimeProvider.System);
        services.AddMetrics();

        Options<SimulationOptions>(services, SimulationOptions.SectionName, options => options.IsValid(),
            "Simulation: Mpin is 4–6 digits, SignUpParallelism 1–64, MaxUsers 10–100,000, MetricsIntervalSeconds 1–60.");
        Options<GatewayOptions>(services, GatewayOptions.SectionName, options => options.IsValid(), "Simulation:Gateway: BaseUrl (absolute) is required; TimeoutSeconds 1–600.");
        Options<ProviderControlOptions>(services, ProviderControlOptions.SectionName, options => options.IsValid(), "Simulation:Providers: BaseUrl, AdminKey and ClientKey are required.");
        Options<DockerOptions>(services, DockerOptions.SectionName, _ => true, "");

        // ---- The platform, through the gateway: many connections, as many phones would open ----
        services.AddHttpClient<IGateway, GatewayClient>((provider, client) =>
            {
                var options = provider.GetRequiredService<GatewayOptions>();
                client.BaseAddress = options.BaseUrl;
                client.Timeout = TimeSpan.FromSeconds(options.TimeoutSeconds);
            })
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                MaxConnectionsPerServer = 2_000,
                PooledConnectionLifetime = TimeSpan.FromMinutes(5),
                AutomaticDecompression = DecompressionMethods.None,
            });
        services.AddHttpClient<IProviderControl, ProviderControlClient>((provider, client) =>
        {
            client.BaseAddress = provider.GetRequiredService<ProviderControlOptions>().BaseUrl;
            client.Timeout = TimeSpan.FromSeconds(30);
        });
        services.AddHttpClient<IContainerControl, DockerContainerControl>(client =>
            {
                client.BaseAddress = new Uri("http://docker/v1.43/");
                client.Timeout = TimeSpan.FromSeconds(30);
            })
            .ConfigurePrimaryHttpMessageHandler(provider => DockerContainerControl.Handler(provider.GetRequiredService<DockerOptions>().SocketPath));

        // ---- Reports and users ----
        services.AddDbContextFactory<SimulationDbContext>((provider, options) => options
            .UseNpgsql(RequiredConnectionString(provider, DatabaseConnectionName), npgsql => npgsql.MigrationsHistoryTable("ef_migrations_history"))
            .UseSnakeCaseNamingConvention());
        services.AddSingleton<ISimulationStore, SimulationStore>();

        // ---- sim.metrics ----
        services.AddWalletPkKafka(clientId: "simulation");
        services.TryAddSingleton(new IntegrationEventRegistry().RegisterFromAssembly(typeof(SimulationMetrics).Assembly, typeof(SimulationMetrics).Namespace));
        services.TryAddSingleton<JsonEventSerializer>();
        services.AddSingleton<IMetricsPublisher, KafkaMetricsPublisher>();
        services.AddSingleton<IRunReportRenderer, Reports.RunReportPdf>();
        services.AddSingleton<SimulationTelemetry>();
        services.AddSingleton<ISimulationTelemetry>(provider => provider.GetRequiredService<SimulationTelemetry>());
        services.AddHostedService<MetricsLoop>();

        // ---- The engine and the scenarios (one of each for the whole service) ----
        services.AddSingleton<Platform>();
        services.AddSingleton<UserPool>();
        services.AddSingleton<ActionRunner>();
        services.AddSingleton<TrafficEngine>();
        services.AddSingleton<ChaosController>();
        services.AddSingleton<ScenarioRunner>();
        services.AddSingleton(provider => new ContainerNames(provider.GetRequiredService<DockerOptions>().KafkaContainer));
        services.AddSingleton<IScenario, DemoData>();
        services.AddSingleton<IScenario, SalaryDay>();
        services.AddSingleton<IScenario, BillerTimeout>();
        services.AddSingleton<IScenario, DoubleTap>();
        services.AddSingleton<IScenario, LastThousand>();
        services.AddSingleton<IScenario, BankOutage>();
        services.AddSingleton<IScenario, SimSwapRing>();
        services.AddSingleton<IScenario, GenuinePhoneChange>();
        services.AddSingleton<IScenario, BrokerCrash>();
        services.AddSingleton<IScenario, EndOfDayRecon>();

        services.AddHealthChecks()
            .AddDbContextCheck<SimulationDbContext>("postgres", tags: [HealthCheckTags.Ready]);

        return services;
    }

    private static void Options<T>(IServiceCollection services, string section, Func<T, bool> valid, string message)
        where T : class
    {
        services.AddOptions<T>().BindConfiguration(section).Validate(valid, message).ValidateOnStart();
        services.AddSingleton(provider => provider.GetRequiredService<IOptions<T>>().Value);
    }

    private static string RequiredConnectionString(IServiceProvider provider, string name)
    {
        var connectionString = provider.GetRequiredService<IConfiguration>().GetConnectionString(name);
        return string.IsNullOrWhiteSpace(connectionString)
            ? throw new InvalidOperationException($"Connection string '{name}' is not configured.")
            : connectionString;
    }
}
