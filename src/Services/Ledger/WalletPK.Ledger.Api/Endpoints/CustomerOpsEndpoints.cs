using WalletPK.Common.Identifiers;
using WalletPK.Ledger.Application.Wallets;
using WalletPK.Ledger.Domain.Accounts;
using WalletPK.Web.Authentication;
using WalletPK.Web.Errors;
using WalletPK.Web.Identity;

namespace WalletPK.Ledger.Api.Endpoints;

/// <summary>A customer's money as staff see it (Customer 360, M14.C5).</summary>
/// <param name="Wallets">Their customer wallet, and their merchant wallet and agent float if they have them.</param>
/// <param name="Transactions">The customer wallet's latest entries; page on with /transactions?before=.</param>
public sealed record CustomerMoney(IReadOnlyList<WalletView> Wallets, StatementPage? Transactions);

/// <summary>
/// Customer 360 for back-office staff (M14.C5; ops, compliance, finance and admin):
/// <list type="bullet">
/// <item>GET /api/ledger/ops/customers/{userId}                the customer's wallets and latest entries</item>
/// <item>GET /api/ledger/ops/customers/{userId}/transactions   their statement, as the customer sees it (?limit=&amp;before=&amp;type=&amp;direction=)</item>
/// </list>
/// Every customer opened is logged with the member of staff who did it.
/// </summary>
public static partial class CustomerOpsEndpoints
{
    private static readonly AccountType[] WalletTypes = [AccountType.CustomerWallet, AccountType.MerchantWallet, AccountType.AgentWallet];

    public static IEndpointRouteBuilder MapCustomerOpsEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/ledger/ops/customers").WithTags("Customer 360").RequireAuthorization(WalletPkPolicies.Operations);

        group.MapGet("/{userId:guid}", async (Guid userId, ICurrentUser staff, WalletService wallets, ILoggerFactory loggers, CancellationToken cancellationToken) =>
        {
            LogViewed(loggers.CreateLogger("WalletPK.Ledger.Customer360"), staff.GetRequiredId().Value, userId);
            var owner = new UserId(userId);
            var found = new List<WalletView>();
            foreach (var type in WalletTypes)
            {
                if (await wallets.GetAsync(owner, type, cancellationToken) is { IsSuccess: true } wallet)
                {
                    found.Add(wallet.Value);
                }
            }

            StatementPage? latest = null;
            if (found.Any(wallet => wallet.Type == AccountType.CustomerWallet)
                && await wallets.HistoryAsync(owner, new StatementQuery(10, null, null, null, null, null), cancellationToken) is { IsSuccess: true } page)
            {
                latest = page.Value;
            }

            return TypedResults.Ok(new CustomerMoney(found, latest));
        });

        group.MapGet("/{userId:guid}/transactions", async (
            Guid userId, int? limit, long? before, string? type, string? direction, WalletService wallets, CancellationToken cancellationToken) =>
            (await wallets.HistoryAsync(new UserId(userId), new StatementQuery(limit, before, type, direction, null, null), cancellationToken)).ToHttpResult());

        return endpoints;
    }

    [LoggerMessage(Level = LogLevel.Information, Message = "Customer 360: staff {StaffId} opened customer {CustomerId}'s wallets")]
    private static partial void LogViewed(ILogger logger, Guid staffId, Guid customerId);
}
