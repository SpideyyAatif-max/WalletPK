using System.Data.Common;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;

namespace WalletPK.Persistence;

/// <summary>
/// Migrations run as the database's owner, the service as a role that may only read and write (M16.2). A service
/// finds the owner's login under "ConnectionStrings:{name}Migrations"; without it (tests, a single-role setup) the
/// service's own connection is used.
/// </summary>
public static class DatabaseMigrations
{
    /// <summary>The setting that holds the owner's connection string for <paramref name="connectionName"/>.</summary>
    public static string OwnerConnectionName(string connectionName) => $"{connectionName}Migrations";

    /// <summary>Applies pending migrations, as the owner when an owner connection is configured.</summary>
    public static async Task MigrateAsOwnerAsync(this DatabaseFacade database, IConfiguration configuration, string connectionName, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(database);
        ArgumentNullException.ThrowIfNull(configuration);
        if (configuration.GetConnectionString(OwnerConnectionName(connectionName)) is { Length: > 0 } owner)
        {
            // Not pooled: the owner's connection is used once at start-up and should not stay open afterwards.
            var builder = new DbConnectionStringBuilder { ConnectionString = owner };
            builder["Pooling"] = false;
            database.SetConnectionString(builder.ConnectionString);
        }

        await database.MigrateAsync(cancellationToken);
    }
}
