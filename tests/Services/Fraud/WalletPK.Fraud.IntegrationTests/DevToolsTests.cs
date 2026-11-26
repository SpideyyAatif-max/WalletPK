using System.Net;
using System.Net.Http.Json;
using WalletPK.Contracts.Fraud.V1;
using WalletPK.Fraud.IntegrationTests.Infrastructure;
using static WalletPK.Fraud.IntegrationTests.Infrastructure.FraudSteps;

namespace WalletPK.Fraud.IntegrationTests;

/// <summary>The Development-only hook the simulator uses to make its brand-new accounts look established (S6).</summary>
[Collection(FraudCollection.Name)]
public class DevToolsTests(FraudFactory factory)
{
    [Fact]
    public async Task An_aged_account_on_a_new_phone_is_judged_like_an_established_one()
    {
        // A new user on its first phone: the SIM-swap rule does not apply to an account this young.
        var user = await factory.UserAsync(accountDays: 0.1, deviceHours: 1);
        (await factory.ScoreAsync(user, 3_000_000, NewNumber())).Rules.ShouldNotContain("sim-swap-drain");

        using var compliance = factory.ClientFor("compliance");
        using var aged = await compliance.PutAsJsonAsync(new Uri($"/api/fraud/dev/accounts/{user.Id}/registered-at", UriKind.Relative),
            new { registeredAt = DateTimeOffset.UtcNow.AddDays(-30) }, Cancel);
        aged.StatusCode.ShouldBe(HttpStatusCode.NoContent);

        var answer = await factory.ScoreAsync(user, 3_000_000, NewNumber());
        answer.Action.ShouldBe(RiskAction.Block);
        answer.Rules.ShouldContain("sim-swap-drain");
    }

    [Fact]
    public async Task Only_compliance_staff_can_age_an_account_and_never_into_the_future()
    {
        var path = new Uri($"/api/fraud/dev/accounts/{Guid.NewGuid()}/registered-at", UriKind.Relative);
        using var customer = factory.ClientFor("customer");
        using var compliance = factory.ClientFor("compliance");

        using var refused = await customer.PutAsJsonAsync(path, new { registeredAt = DateTimeOffset.UtcNow.AddDays(-30) }, Cancel);
        refused.StatusCode.ShouldBe(HttpStatusCode.Forbidden);

        using var future = await compliance.PutAsJsonAsync(path, new { registeredAt = DateTimeOffset.UtcNow.AddDays(1) }, Cancel);
        future.StatusCode.ShouldBe(HttpStatusCode.BadRequest);
    }
}
