using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using WalletPK.Web.Security;

namespace WalletPK.Web.UnitTests.Security;

public class ProductionSecretGuardTests
{
    private const string DevelopmentJson = """
        {
          // comments are allowed in appsettings files
          "ConnectionStrings": { "LedgerDb": "Host=localhost;Database=walletpk_ledger;Username=walletpk;Password=walletpk_dev" },
          "Jwt": { "SigningKey": "a-development-signing-key-of-32-chars!!" },
          "Raast": { "WebhookSecret": "raast-dev-webhook-secret" },
          "Features": { "Name": "a-development-signing-key-of-32-chars!!" },
        }
        """;

    private static IConfiguration Config(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    [Fact]
    public void Real_secrets_pass()
    {
        var config = Config(
            ("Jwt:SigningKey", "a-real-key-from-the-vault-0123456789abcdef"),
            ("ConnectionStrings:LedgerDb", "Host=db;Database=walletpk_ledger;Username=walletpk_ledger_app;Password=Str0ng!prod"),
            ("Logging:LogLevel:Default", "Information"));

        ProductionSecretGuard.Find(config, DevelopmentJson).ShouldBeEmpty();
    }

    [Fact]
    public void A_value_marked_dev_only_is_caught_anywhere()
    {
        var config = Config(("Identity:Pepper", "dev-only-pepper-change-me"), ("Anything:Else", "DEV-ONLY"));

        ProductionSecretGuard.Find(config, null).ShouldBe(["Anything:Else", "Identity:Pepper"]);
    }

    [Fact]
    public void A_secret_copied_from_the_development_file_is_caught()
    {
        var config = Config(
            ("Jwt:SigningKey", "a-development-signing-key-of-32-chars!!"),
            ("Raast:WebhookSecret", "raast-dev-webhook-secret"));

        ProductionSecretGuard.Find(config, DevelopmentJson).ShouldBe(["Jwt:SigningKey", "Raast:WebhookSecret"]);
    }

    [Fact]
    public void A_connection_string_reusing_the_development_password_is_caught()
    {
        var config = Config(("ConnectionStrings:LedgerDb", "Host=prod-db;Database=walletpk_ledger;Username=walletpk;Password=walletpk_dev"));

        ProductionSecretGuard.Find(config, DevelopmentJson).ShouldBe(["ConnectionStrings:LedgerDb"]);
    }

    [Fact]
    public void Non_secret_settings_that_match_development_values_are_ignored()
    {
        var config = Config(("Features:Name", "a-development-signing-key-of-32-chars!!"));

        ProductionSecretGuard.Find(config, """{ "Features": { "Name": "a-development-signing-key-of-32-chars!!" } }""").ShouldBeEmpty();
    }

    [Fact]
    public void Startup_fails_in_production_and_names_settings_only()
    {
        var root = Directory.CreateTempSubdirectory("walletpk-guard-");
        try
        {
            File.WriteAllText(Path.Combine(root.FullName, "appsettings.Development.json"), DevelopmentJson);
            var config = Config(("Raast:WebhookSecret", "raast-dev-webhook-secret"));

            var error = Should.Throw<InvalidOperationException>(() => ProductionSecretGuard.Check(config, new Environment(Environments.Production, root.FullName)));

            error.Message.ShouldContain("Raast:WebhookSecret");
            error.Message.ShouldNotContain("raast-dev-webhook-secret");
            Should.NotThrow(() => ProductionSecretGuard.Check(config, new Environment(Environments.Development, root.FullName)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private sealed class Environment(string name, string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = name;

        public string ApplicationName { get; set; } = "test";

        public string ContentRootPath { get; set; } = root;

        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
