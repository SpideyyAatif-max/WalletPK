using WalletPK.Simulation.Application;
using WalletPK.Simulation.Domain;

namespace WalletPK.Simulation.UnitTests;

/// <summary>Latency percentiles, outcomes, the timeline, and how answers are classified.</summary>
public sealed class StatisticsTests
{
    [Fact]
    public void Percentiles_are_within_a_few_percent()
    {
        var histogram = new LatencyHistogram();
        for (var ms = 1; ms <= 1_000; ms++)
        {
            histogram.Record(TimeSpan.FromMilliseconds(ms - 0.5));
        }

        histogram.Count.ShouldBe(1_000);
        histogram.Percentile(50).ShouldBe(500, 500 * 0.05);
        histogram.Percentile(95).ShouldBe(950, 950 * 0.05);
        histogram.Percentile(99).ShouldBe(990, 990 * 0.05);
        histogram.MaxMilliseconds.ShouldBe(999.5, 0.01);
        histogram.MeanMilliseconds.ShouldBe(500, 0.5);
    }

    [Fact]
    public void Fast_answers_are_exact_to_the_millisecond()
    {
        var histogram = new LatencyHistogram();
        foreach (var ms in new[] { 3.2, 3.7, 4.1, 12.9 })
        {
            histogram.Record(TimeSpan.FromMilliseconds(ms));
        }

        histogram.Percentile(50).ShouldBe(4);
        histogram.Percentile(100).ShouldBe(12.9);
    }

    [Fact]
    public void An_empty_histogram_reads_zero() => new LatencyHistogram().Percentile(95).ShouldBe(0);

    [Fact]
    public void Only_answers_count_towards_latency_and_errors_exclude_skipped_actions()
    {
        var statistics = new RunStatistics();
        statistics.Record(ActionKind.P2PTransfer, Outcome.Succeeded, TimeSpan.FromMilliseconds(40));
        statistics.Record(ActionKind.P2PTransfer, Outcome.Declined, TimeSpan.FromMilliseconds(20));
        statistics.Record(ActionKind.P2PTransfer, Outcome.Failed, TimeSpan.FromSeconds(30));
        statistics.Record(ActionKind.P2PTransfer, Outcome.Skipped, TimeSpan.Zero);

        var summary = statistics.Summary().ShouldHaveSingleItem();
        summary.Action.ShouldBe("P2PTransfer");
        summary.Total.ShouldBe(4);
        (summary.Succeeded, summary.Declined, summary.Failed, summary.Skipped).ShouldBe((1L, 1L, 1L, 1L));
        summary.MaxMs.ShouldBe(40);
        summary.ErrorRate.ShouldBe(1d / 3, 0.0001);
    }

    [Fact]
    public void The_timeline_has_a_point_per_second()
    {
        var statistics = new RunStatistics();
        statistics.Tick(0, 10);
        statistics.Started(10);
        statistics.Record("TopUp", Outcome.Succeeded, TimeSpan.FromMilliseconds(30));
        statistics.Record("TopUp", Outcome.Throttled, TimeSpan.Zero);
        statistics.Tick(1, 20);
        statistics.Started(20);
        statistics.Record("TopUp", Outcome.Declined, TimeSpan.FromMilliseconds(10));
        statistics.Tick(2, 20);

        var timeline = statistics.Timeline();
        timeline.Count.ShouldBe(2);
        timeline[0].ShouldBe(new TimelinePoint(0, 10, 10, 1, 0, 1, 30));
        timeline[1].ShouldBe(new TimelinePoint(1, 20, 20, 0, 1, 0, 10));
        statistics.AchievedTps(2).ShouldBe(1);
    }

    [Theory]
    [InlineData(200, Outcome.Succeeded)]
    [InlineData(202, Outcome.Succeeded)]
    [InlineData(422, Outcome.Declined)]
    [InlineData(403, Outcome.Declined)]
    [InlineData(429, Outcome.Throttled)]
    [InlineData(401, Outcome.Failed)]
    [InlineData(500, Outcome.Failed)]
    [InlineData(503, Outcome.Failed)]
    [InlineData(0, Outcome.Failed)]
    public void Answers_are_classified_from_the_users_side(int status, Outcome outcome) =>
        ActionRunner.Classify(new ApiCall(status, null, TimeSpan.Zero)).ShouldBe(outcome);
}
