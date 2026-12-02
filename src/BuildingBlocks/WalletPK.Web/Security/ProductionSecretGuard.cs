using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;

namespace WalletPK.Web.Security;

/// <summary>
/// Refuses to start in Production with a development secret (M16.2): a value that says "dev-only", or a key,
/// secret, pepper, password or API key equal to the one in the service's own appsettings.Development.json (that
/// file ships in the image, so copying it into Production settings is an easy mistake). Only the setting names
/// are reported, never the values.
/// </summary>
public static partial class ProductionSecretGuard
{
    /// <summary>Setting names that hold secrets.</summary>
    [GeneratedRegex("(key|secret|pepper|password|token|connectionstrings)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretName();

    [GeneratedRegex("password=([^;]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ConnectionPassword();

    /// <summary>Throws when <paramref name="environment"/> is Production and a development secret is configured.</summary>
    public static void Check(IConfiguration configuration, IHostEnvironment environment)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        ArgumentNullException.ThrowIfNull(environment);
        if (!environment.IsProduction())
        {
            return;
        }

        var development = Path.Combine(environment.ContentRootPath, "appsettings.Development.json");
        var problems = Find(configuration, File.Exists(development) ? File.ReadAllText(development) : null);
        if (problems.Count > 0)
        {
            throw new InvalidOperationException(
                $"Development secrets are configured in Production: {string.Join(", ", problems)}. Set real values (see SECURITY.md).");
        }
    }

    /// <summary>The settings that hold a development secret, given the development settings file's text.</summary>
    public static IReadOnlyList<string> Find(IConfiguration configuration, string? developmentJson)
    {
        ArgumentNullException.ThrowIfNull(configuration);
        var known = DevelopmentSecrets(developmentJson);
        var problems = new List<string>();
        foreach (var (key, value) in configuration.AsEnumerable())
        {
            if (string.IsNullOrEmpty(value))
            {
                continue;
            }

            if (value.Contains("dev-only", StringComparison.OrdinalIgnoreCase)
                || (SecretName().IsMatch(key) && (known.Contains(value) || PasswordOf(value) is { } password && known.Contains(password))))
            {
                problems.Add(key);
            }
        }

        problems.Sort(StringComparer.Ordinal);
        return problems;
    }

    private static HashSet<string> DevelopmentSecrets(string? json)
    {
        var secrets = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(json))
        {
            return secrets;
        }

        using var document = JsonDocument.Parse(json, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true });
        Collect(document.RootElement, "", secrets);
        return secrets;
    }

    private static void Collect(JsonElement element, string path, HashSet<string> secrets)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in element.EnumerateObject())
                {
                    Collect(property.Value, path.Length == 0 ? property.Name : $"{path}:{property.Name}", secrets);
                }

                break;
            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in element.EnumerateArray())
                {
                    Collect(item, $"{path}:{index++}", secrets);
                }

                break;
            case JsonValueKind.String when SecretName().IsMatch(path) && element.GetString() is { Length: >= 8 } value:
                secrets.Add(value);
                if (PasswordOf(value) is { } password)
                {
                    secrets.Add(password);
                }

                break;
        }
    }

    private static string? PasswordOf(string value) =>
        ConnectionPassword().Match(value) is { Success: true } match && match.Groups[1].Value.Length >= 4 ? match.Groups[1].Value.Trim() : null;
}
