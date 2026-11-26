using WalletPK.Simulation.Domain;

namespace WalletPK.Simulation.UnitTests;

/// <summary>M13.3: the rate, the ramp, a change of plan, and no flood after a stall.</summary>
public sealed class PacingTests
{
    private static double Drive(Pacer pacer, double fromSeconds, double toSeconds, double tick = 0.05)
    {
        var started = 0;
        for (var t = fromSeconds + tick; t <= toSeconds + 1e-9; t += tick)
        {
            started += pacer.Advance(TimeSpan.FromSeconds(t));
        }

        return started;
    }

    [Fact]
    public void A_flat_rate_starts_that_many_actions_a_second()
    {
        var pacer = new Pacer(new TrafficPlan(100));

        Drive(pacer, 0, 10).ShouldBe(1_000, 1);
        pacer.CurrentRate.ShouldBe(100);
    }

    [Fact]
    public void A_ramp_climbs_in_a_straight_line()
    {
        var pacer = new Pacer(new TrafficPlan(100, RampSeconds: 10));

        // The area under the climb is half the flat rate's.
        Drive(pacer, 0, 10).ShouldBe(500, 1);
        pacer.CurrentRate.ShouldBe(100);
        Drive(pacer, 10, 12).ShouldBe(200, 1);
    }

    [Fact]
    public void Half_way_up_the_ramp_the_rate_is_half()
    {
        var pacer = new Pacer(new TrafficPlan(80, RampSeconds: 20));
        pacer.Advance(TimeSpan.FromSeconds(10));

        pacer.CurrentRate.ShouldBe(40, 0.001);
    }

    [Fact]
    public void A_duration_ends_the_plan()
    {
        var pacer = new Pacer(new TrafficPlan(50, DurationSeconds: 4));

        Drive(pacer, 0, 10).ShouldBe(200, 1);
        pacer.Finished.ShouldBeTrue();
        pacer.CurrentRate.ShouldBe(0);
    }

    [Fact]
    public void A_new_plan_climbs_from_the_rate_in_force_not_from_zero()
    {
        var pacer = new Pacer(new TrafficPlan(20));
        Drive(pacer, 0, 5);

        pacer.Change(new TrafficPlan(60, RampSeconds: 10), TimeSpan.FromSeconds(5));
        pacer.CurrentRate.ShouldBe(20, 0.001);

        // From 20 to 60 over 10 s: 400 actions; then 60 a second.
        Drive(pacer, 5, 15).ShouldBe(400, 1);
        Drive(pacer, 15, 16).ShouldBe(60, 1);
    }

    [Fact]
    public void A_long_stall_releases_at_most_two_seconds_worth()
    {
        var pacer = new Pacer(new TrafficPlan(10));

        pacer.Advance(TimeSpan.FromMinutes(5)).ShouldBe(20);
        pacer.Advance(TimeSpan.FromMinutes(5).Add(TimeSpan.FromSeconds(1))).ShouldBe(10);
    }

    [Theory]
    [InlineData(-1, 0, 0, 200, "target")]
    [InlineData(10_000, 0, 0, 200, "target")]
    [InlineData(10, -5, 0, 200, "ramp")]
    [InlineData(10, 0, -1, 200, "duration")]
    [InlineData(10, 0, 0, 0, "in flight")]
    public void A_plan_out_of_range_is_refused(double tps, int ramp, int duration, int concurrency, string reason) =>
        new TrafficPlan(tps, ramp, duration, concurrency).Problem().ShouldNotBeNull().ShouldContain(reason);

    [Fact]
    public void A_mix_needs_a_positive_weight() =>
        new TrafficPlan(10, Mix: new Dictionary<ActionKind, double> { [ActionKind.TopUp] = 0 }).Problem().ShouldNotBeNull();
}
