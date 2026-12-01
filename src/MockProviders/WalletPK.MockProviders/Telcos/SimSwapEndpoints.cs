using Dapper;
using WalletPK.Common.Results;
using WalletPK.MockProviders.Common;
using WalletPK.MockProviders.Faults;
using WalletPK.MockProviders.Security;
using WalletPK.MockProviders.Storage;
using WalletPK.Web.Errors;

namespace WalletPK.MockProviders.Telcos;

/// <param name="PhoneNumber">The mobile number, E.164 (+923001234567) or local (03001234567).</param>
public sealed record SimSwapDateRequest(string? PhoneNumber);

/// <param name="PhoneNumber">The mobile number.</param>
/// <param name="MaxAge">Hours to look back, 1-2400 (default 240).</param>
public sealed record SimSwapCheckRequest(string? PhoneNumber, int? MaxAge);

/// <param name="LatestSimChange">When the number last moved to a new SIM; null when the network knows of none.</param>
public sealed record SimSwapDate(DateTimeOffset? LatestSimChange);

/// <param name="Swapped">The number moved to a new SIM within the hours asked about.</param>
public sealed record SimSwapCheck(bool Swapped);

/// <param name="ChangedAt">When the SIM changed; now when left out.</param>
public sealed record SimChange(DateTimeOffset? ChangedAt);

/// <summary>
/// The networks' SIM-swap API (M10.F4), shaped like the CAMARA standard that operators expose through the GSMA
/// Open Gateway: a bank asks whether a number moved to a new SIM recently before trusting a texted code.
/// One endpoint answers for every network (as an aggregator would), by the number's prefix.
/// <list type="bullet">
/// <item>POST   /telcos/sim-swap/retrieve-date          {phoneNumber} → {latestSimChange}</item>
/// <item>POST   /telcos/sim-swap/check                  {phoneNumber, maxAge} → {swapped}</item>
/// <item>PUT    /admin/telcos/sim-changes/{msisdn}      record a SIM change (a duplicate SIM, a SIM swap)</item>
/// <item>DELETE /admin/telcos/sim-changes/{msisdn}      forget it</item>
/// </list>
/// Numbers nobody changed have no date. Faults: "telco:{code}" of the number's network, operation "lookup".
/// </summary>
public static class SimSwapEndpoints
{
    public static IEndpointRouteBuilder MapSimSwapEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/telcos/sim-swap").WithTags("Telcos: SIM swap").RequireClientKey();

        group.MapPost("/retrieve-date", (SimSwapDateRequest request, HttpContext context, FaultInjector faults, MockDatabase database) =>
            Network(request.PhoneNumber) is not { } number
                ? Task.FromResult(InvalidNumber())
                : faults.RunAsync(context, [Providers.Telco(number.Telco.Code)], async () =>
                    Results.Ok(new SimSwapDate(await LatestAsync(database, number.Msisdn, context.RequestAborted))), FaultOperations.Lookup));

        group.MapPost("/check", (SimSwapCheckRequest request, HttpContext context, FaultInjector faults, MockDatabase database, TimeProvider clock) =>
        {
            if (Network(request.PhoneNumber) is not { } number)
            {
                return Task.FromResult(InvalidNumber());
            }

            var hours = request.MaxAge ?? 240;
            if (hours is < 1 or > 2400)
            {
                return Task.FromResult(Error.Validation("telco.invalid_max_age", "maxAge is 1 to 2400 hours.").ToProblem());
            }

            return faults.RunAsync(context, [Providers.Telco(number.Telco.Code)], async () =>
            {
                var latest = await LatestAsync(database, number.Msisdn, context.RequestAborted);
                return Results.Ok(new SimSwapCheck(latest is { } at && at > clock.GetUtcNow().AddHours(-hours)));
            }, FaultOperations.Lookup);
        });

        var admin = endpoints.MapGroup("/admin/telcos/sim-changes").WithTags("Control: SIM swaps").RequireAdminKey();

        admin.MapPut("/{msisdn}", async (string msisdn, SimChange change, MockDatabase database, TimeProvider clock, CancellationToken cancellationToken) =>
        {
            if (Mobile.ToE164(msisdn) is not { } number)
            {
                return InvalidNumber();
            }

            var at = change.ChangedAt ?? clock.GetUtcNow();
            if (at > clock.GetUtcNow().AddMinutes(1))
            {
                return Error.Validation("telco.invalid_changed_at", "A SIM change cannot be in the future.").ToProblem();
            }

            await using var connection = await database.OpenAsync(cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                """
                INSERT INTO mock.sim_changes (msisdn, changed_at) VALUES (@Msisdn, @At)
                ON CONFLICT (msisdn) DO UPDATE SET changed_at = EXCLUDED.changed_at
                """,
                new { Msisdn = number, At = at.UtcDateTime },
                cancellationToken: cancellationToken));
            return Results.Ok(new SimSwapDate(at));
        });

        admin.MapDelete("/{msisdn}", async (string msisdn, MockDatabase database, CancellationToken cancellationToken) =>
        {
            await using var connection = await database.OpenAsync(cancellationToken);
            await connection.ExecuteAsync(new CommandDefinition(
                "DELETE FROM mock.sim_changes WHERE msisdn = @Msisdn", new { Msisdn = Mobile.ToE164(msisdn) ?? "" }, cancellationToken: cancellationToken));
            return Results.NoContent();
        });

        return endpoints;
    }

    private static (string Msisdn, Telco Telco)? Network(string? phoneNumber) =>
        Mobile.ToE164(phoneNumber) is { } msisdn && TelcoCatalog.NetworkOf(msisdn) is { } telco ? (msisdn, telco) : null;

    private static async Task<DateTimeOffset?> LatestAsync(MockDatabase database, string msisdn, CancellationToken cancellationToken)
    {
        await using var connection = await database.OpenAsync(cancellationToken);
        var at = await connection.QuerySingleOrDefaultAsync<DateTime?>(new CommandDefinition(
            "SELECT changed_at FROM mock.sim_changes WHERE msisdn = @Msisdn", new { Msisdn = msisdn }, cancellationToken: cancellationToken));
        return at is { } value ? new DateTimeOffset(DateTime.SpecifyKind(value, DateTimeKind.Utc)) : null;
    }

    private static IResult InvalidNumber() =>
        Error.Validation("telco.invalid_number", "A Pakistani mobile number on a known network (+923xxxxxxxxx).").ToProblem();
}
