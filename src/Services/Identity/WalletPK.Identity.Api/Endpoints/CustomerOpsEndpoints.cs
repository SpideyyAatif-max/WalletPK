using WalletPK.Common.Identifiers;
using WalletPK.Identity.Application.Account;
using WalletPK.Web.Authentication;
using WalletPK.Web.Errors;
using WalletPK.Web.Identity;

namespace WalletPK.Identity.Api.Endpoints;

/// <summary>
/// Customer 360 for back-office staff (M14.C5; the Operations policy: ops, compliance, finance, admin):
/// <list type="bullet">
/// <item>GET /api/identity/ops/customers?q=      find a customer by mobile number, CNIC, user id or name (up to 20)</item>
/// <item>GET /api/identity/ops/customers/{id}    profile, verified CNIC (masked), phones, limits and use</item>
/// </list>
/// Every search and every profile opened is logged with the member of staff who did it.
/// </summary>
public static partial class CustomerOpsEndpoints
{
    public static IEndpointRouteBuilder MapCustomerOpsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/identity/ops/customers").WithTags("Customer 360").RequireAuthorization(WalletPkPolicies.Operations);

        group.MapGet("", async (string? q, ICurrentUser staff, CustomerLookup lookup, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        {
            var result = await lookup.SearchAsync(q, cancellationToken);
            if (result.IsSuccess)
            {
                LogSearched(Logger(loggers), staff.GetRequiredId().Value, result.Value.Count, result.Value.FirstOrDefault()?.MatchedBy ?? "none");
            }

            return result.ToHttpResult();
        });

        group.MapGet("/{userId:guid}", async (Guid userId, ICurrentUser staff, CustomerLookup lookup, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        {
            LogViewed(Logger(loggers), staff.GetRequiredId().Value, userId);
            return (await lookup.ProfileAsync(new UserId(userId), cancellationToken)).ToHttpResult();
        });

        return endpoints;
    }

    private static ILogger Logger(ILoggerFactory loggers) => loggers.CreateLogger("WalletPK.Identity.Customer360");

    // The search text is not logged: it may be a CNIC or a name.
    [LoggerMessage(Level = LogLevel.Information, Message = "Customer 360: staff {StaffId} searched customers ({Matches} found, by {MatchedBy})")]
    private static partial void LogSearched(ILogger logger, Guid staffId, int matches, string matchedBy);

    [LoggerMessage(Level = LogLevel.Information, Message = "Customer 360: staff {StaffId} opened customer {CustomerId}")]
    private static partial void LogViewed(ILogger logger, Guid staffId, Guid customerId);
}
