using System.Net;
using WalletPK.Common.Identifiers;
using WalletPK.Ledger.IntegrationTests.Infrastructure;
using static WalletPK.Ledger.IntegrationTests.Infrastructure.LedgerTestKit;

namespace WalletPK.Ledger.IntegrationTests;

/// <summary>M14.C5: staff see a customer's wallets and statement; customers see only their own.</summary>
[Collection(LedgerCollection.Name)]
public class CustomerOpsTests(LedgerApiFactory factory)
{
    [Fact]
    public async Task Staff_see_a_customers_wallets_and_statement_and_customers_cannot_look()
    {
        var sender = await factory.CustomerAsync(rupees: 2_000);
        var recipient = await factory.CustomerAsync();
        using (var sent = await sender.SendAsync(recipient.Phone, 50_000, NewKey()))
        {
            sent.StatusCode.ShouldBe(HttpStatusCode.OK);
        }

        await sender.WaitForHistoryAsync(2);
        using var ops = factory.CreateClientFor(UserId.New(), phoneNumber: null, role: "ops");

        using var response = await ops.GetAsync(new Uri($"/api/ledger/ops/customers/{sender.Id.Value}", UriKind.Relative), Cancel);
        response.StatusCode.ShouldBe(HttpStatusCode.OK);
        var money = await JsonAsync(response);
        var wallet = money.GetProperty("wallets").EnumerateArray().Single();
        wallet.GetProperty("walletId").GetString().ShouldBe(sender.WalletId.ToString());
        wallet.GetProperty("type").GetString().ShouldBe("CustomerWallet");
        Paisa(wallet, "balance").ShouldBeLessThan(200_000 - 50_000 + 1, "Rs. 2,000 in, Rs. 500 and the fee out");
        var entries = money.GetProperty("transactions").GetProperty("items");
        entries.GetArrayLength().ShouldBe(2);
        entries[0].GetProperty("type").GetString().ShouldBe("P2PTransfer");

        using var statement = await ops.GetAsync(new Uri($"/api/ledger/ops/customers/{sender.Id.Value}/transactions?limit=1&direction=in", UriKind.Relative), Cancel);
        statement.StatusCode.ShouldBe(HttpStatusCode.OK);
        (await JsonAsync(statement)).GetProperty("items").GetArrayLength().ShouldBe(1);

        using var nobody = await ops.GetAsync(new Uri($"/api/ledger/ops/customers/{Guid.NewGuid()}", UriKind.Relative), Cancel);
        nobody.StatusCode.ShouldBe(HttpStatusCode.OK);
        var empty = await JsonAsync(nobody);
        empty.GetProperty("wallets").GetArrayLength().ShouldBe(0);
        empty.GetProperty("transactions").ValueKind.ShouldBe(System.Text.Json.JsonValueKind.Null);

        using var snooping = await recipient.Client.GetAsync(new Uri($"/api/ledger/ops/customers/{sender.Id.Value}", UriKind.Relative), Cancel);
        snooping.StatusCode.ShouldBe(HttpStatusCode.Forbidden);
    }
}
