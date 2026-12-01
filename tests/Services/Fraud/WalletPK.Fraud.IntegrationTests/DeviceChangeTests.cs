using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using WalletPK.Contracts.Fraud.V1;
using WalletPK.Contracts.Identity;
using WalletPK.Fraud.Application;
using WalletPK.Fraud.IntegrationTests.Infrastructure;
using WalletPK.Fraud.Infrastructure.Persistence;
using static WalletPK.Fraud.IntegrationTests.Infrastructure.FraudSteps;

namespace WalletPK.Fraud.IntegrationTests;

/// <summary>M10.F: a new phone right after a SIM change, and the customer's "This wasn't me".</summary>
[Collection(FraudCollection.Name)]
public class DeviceChangeTests(FraudFactory factory)
{
    /// <summary>A customer of a year whose phone was trusted <paramref name="deviceHours"/> ago, in cooling-off, after a SIM change.</summary>
    private async Task<TestUser> AfterSimSwapAsync(double simHoursAgo, double deviceHours = 0.5)
    {
        var user = await factory.UserAsync(accountDays: 365, deviceHours: deviceHours);
        var now = DateTimeOffset.UtcNow;
        await factory.Features.SetDeviceAsync(user.Id, user.DeviceId, now.AddHours(-deviceHours), now.AddHours(24 - deviceHours), now.AddHours(-simHoursAgo));
        return user;
    }

    private async Task<T> InDbAsync<T>(Func<FraudDbContext, Task<T>> query)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await query(scope.ServiceProvider.GetRequiredService<FraudDbContext>());
    }

    [Fact]
    public async Task Every_payment_from_a_new_phone_right_after_a_sim_change_needs_a_step_up()
    {
        var swapped = await AfterSimSwapAsync(simHoursAgo: 2);
        var longAgo = await AfterSimSwapAsync(simHoursAgo: 24 * 30);
        var someone = await factory.UserAsync();

        var small = await factory.ScoreAsync(swapped, 50_000, someone.WalletNumber);
        small.Action.ShouldBe(RiskAction.StepUp);
        small.Rules.ShouldContain("sim-swap-new-phone");
        small.Reason.ShouldContain("other phone");

        (await factory.ScoreAsync(longAgo, 50_000, someone.WalletNumber)).Rules.ShouldNotContain("sim-swap-new-phone", "a SIM change a month ago is not a swap in progress");

        // Confirmed (on the old phone or with a face check): that one payment goes through, the next asks again.
        await factory.Features.ConfirmStepUpAsync(swapped.Id, swapped.DeviceId, DateTimeOffset.UtcNow.AddMinutes(5));
        (await factory.ScoreAsync(swapped, 50_000, someone.WalletNumber)).Action.ShouldBe(RiskAction.Allow);
        (await factory.ScoreAsync(swapped, 50_000, someone.WalletNumber)).Action.ShouldBe(RiskAction.StepUp);
    }

    [Fact]
    public async Task A_phone_not_announced_yet_on_an_account_with_known_phones_needs_a_step_up()
    {
        var customer = await factory.UserAsync();
        var someone = await factory.UserAsync();

        // Signed in a moment ago: Identity's "device bound" is still on its way to the Fraud service.
        var justAdded = customer with { DeviceId = Guid.NewGuid() };
        var answer = await factory.ScoreAsync(justAdded, 50_000, someone.WalletNumber);
        answer.Action.ShouldBe(RiskAction.StepUp);
        answer.Rules.ShouldContain("device-just-added");

        // Once it has arrived, the phone is judged on what is known about it.
        await factory.Features.SetDeviceAsync(customer.Id, justAdded.DeviceId, DateTimeOffset.UtcNow.AddDays(-30), null);
        (await factory.ScoreAsync(justAdded, 50_000, someone.WalletNumber)).Rules.ShouldNotContain("device-just-added");

        // An account whose phones the service never heard of (older than the service) is not stepped up for it.
        var legacy = new TestUser(Guid.NewGuid(), NewNumber(), Guid.NewGuid());
        (await factory.ScoreAsync(legacy, 50_000, someone.WalletNumber)).Rules.ShouldNotContain("device-just-added");
    }

    [Fact]
    public async Task A_reported_phone_freezes_the_wallet_with_a_case_and_an_alert()
    {
        var victim = await AfterSimSwapAsync(simHoursAgo: 1);

        await factory.PublishAsync(new DeviceReported(victim.Id, victim.DeviceId, "Fraudster's phone", Guid.NewGuid(), DateTimeOffset.UtcNow));

        var alert = await WaitForAsync(() => InDbAsync(db => db.Set<FraudAlert>().AsNoTracking().FirstOrDefaultAsync(a => a.UserId == victim.Id && a.Kind == "Takeover", Cancel)));
        alert.Severity.ShouldBe("High");
        alert.Rules.ShouldBe(["customer-report"]);
        alert.CaseId.ShouldNotBeNull();
        var flag = await WaitForAsync(() => InDbAsync(db => db.Set<AccountFlag>().AsNoTracking().FirstOrDefaultAsync(f => f.UserId == victim.Id && f.Frozen, Cancel)));
        flag.ChangedBy.ShouldBe("customer");
    }

    [Fact]
    public async Task Three_reported_victims_who_tried_to_pay_one_wallet_freeze_it_as_a_mule_with_no_money_moved()
    {
        var mule = await factory.UserAsync(accountDays: 3);
        var victims = new List<TestUser>();
        for (var i = 0; i < 5; i++)
        {
            victims.Add(await AfterSimSwapAsync(simHoursAgo: 1));
        }

        // Every attempt asks for a step-up the fraudsters cannot give (the fifth sender to one wallet is also held
        // for review by the fan-in rule): nothing reaches the mule.
        foreach (var victim in victims)
        {
            (await factory.ScoreAsync(victim, 490_000, mule.WalletNumber)).Action.ShouldBeOneOf(RiskAction.StepUp, RiskAction.Review);
        }

        // Three of them see the approval request on their old phone and answer "This wasn't me".
        foreach (var victim in victims.Take(3))
        {
            await factory.PublishAsync(new DeviceReported(victim.Id, victim.DeviceId, "Not mine", Guid.NewGuid(), DateTimeOffset.UtcNow));
        }

        var ring = await WaitForAsync(() => InDbAsync(db => db.Set<FraudAlert>().AsNoTracking().FirstOrDefaultAsync(a => a.UserId == mule.Id && a.Kind == "Ring", Cancel)));
        ring.Counterparty.ShouldBe(mule.WalletNumber);
        (await WaitForAsync(() => InDbAsync(db => db.Set<AccountFlag>().AsNoTracking().FirstOrDefaultAsync(f => f.UserId == mule.Id && f.Frozen, Cancel)))).ChangedBy.ShouldBe("ring-detector");
    }

    private static async Task<T> WaitForAsync<T>(Func<Task<T?>> read, int seconds = 20)
        where T : class
    {
        var deadline = DateTime.UtcNow.AddSeconds(seconds);
        while (true)
        {
            if (await read() is { } found)
            {
                return found;
            }

            DateTime.UtcNow.ShouldBeLessThan(deadline, $"waited {seconds} s");
            await Task.Delay(100, Cancel);
        }
    }
}
