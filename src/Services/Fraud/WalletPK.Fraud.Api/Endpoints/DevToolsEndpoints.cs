using WalletPK.Common.Results;
using WalletPK.Fraud.Application;
using WalletPK.Web.Authentication;
using WalletPK.Web.Errors;

namespace WalletPK.Fraud.Api.Endpoints;

/// <summary>
/// Development-only helpers for the simulator (M13). Not mapped in any other environment, so they answer 404
/// there.
/// <list type="bullet">
/// <item>PUT /api/fraud/dev/accounts/{userId}/registered-at {"registeredAt": "2026-11-01T09:00:00Z"}: makes the
/// rules see the account as that old. Several rules only look at established accounts (a SIM swap takes over an
/// account that has existed for a while), and every simulated account is brand new: scenario S6 ages its
/// victims a few days with this.</item>
/// </list>
/// </summary>
public static class DevToolsEndpoints
{
    public static IEndpointRouteBuilder MapDevToolsEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);
        if (!app.Environment.IsDevelopment())
        {
            return app;
        }

        var group = app.MapGroup("/api/fraud/dev").WithTags("Development only").RequireAuthorization(WalletPkPolicies.Compliance);

        group.MapPut("/accounts/{userId:guid}/registered-at", async (Guid userId, DevRegisteredAtRequest request, IFeatureStore features, TimeProvider timeProvider) =>
        {
            if (request.RegisteredAt is not { } registeredAt || registeredAt > timeProvider.GetUtcNow())
            {
                return Error.Validation("fraud.dev_registered_at_invalid", "registeredAt is required and may not be in the future.").ToProblem();
            }

            await features.SetAccountAsync(userId, null, registeredAt);
            return Results.NoContent();
        });

        return app;
    }
}

/// <param name="RegisteredAt">When the account should look registered.</param>
public sealed record DevRegisteredAtRequest(DateTimeOffset? RegisteredAt);
