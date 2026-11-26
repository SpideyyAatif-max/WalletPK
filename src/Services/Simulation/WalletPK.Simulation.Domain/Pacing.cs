namespace WalletPK.Simulation.Domain;

/// <summary>
/// The traffic plan (M13.3): how fast to go, how to get there, and what to do. Rates are in actions per second;
/// each action is one thing a user does (one payment, one balance check).
/// </summary>
/// <param name="TargetTps">The rate to reach.</param>
/// <param name="RampSeconds">How long the climb from zero takes (linear; 0 = at once).</param>
/// <param name="DurationSeconds">How long to run at all, ramp included (0 = until stopped).</param>
/// <param name="MaxConcurrency">At most this many requests in flight (protects a laptop; excess actions are skipped and counted).</param>
/// <param name="Mix">Overrides the profiles' own weights when set: how often each action happens across everyone.</param>
/// <param name="Profiles">Which profiles act (empty: all users in the pool).</param>
/// <param name="TrackCompletionRate">The share of transfers whose completion is followed to the end (end-to-end latency).</param>
public sealed record TrafficPlan(
    double TargetTps,
    int RampSeconds = 0,
    int DurationSeconds = 0,
    int MaxConcurrency = 200,
    IReadOnlyDictionary<ActionKind, double>? Mix = null,
    IReadOnlyList<string>? Profiles = null,
    double TrackCompletionRate = 0.1)
{
    public const double MaxTps = 2_000;

    public string? Problem() =>
        TargetTps is < 0 or > MaxTps ? $"The target is 0 to {MaxTps:0} actions a second."
        : RampSeconds is < 0 or > 3_600 ? "The ramp is 0 to 3,600 seconds."
        : DurationSeconds is < 0 or > 86_400 ? "The duration is 0 (until stopped) to 86,400 seconds."
        : MaxConcurrency is < 1 or > 5_000 ? "At most 1 to 5,000 requests in flight."
        : TrackCompletionRate is < 0 or > 1 ? "The share of transfers followed to completion is 0 to 1."
        : Mix is not null && (Mix.Values.Any(weight => weight < 0) || Mix.Values.Sum() <= 0) ? "The mix needs at least one positive weight and none negative."
        : null;
}

/// <summary>
/// Turns the plan into actions to start (open model: arrivals do not wait for earlier ones to finish, so a slow
/// system sees load pile up as it would from real phones). Each tick asks how many are due since the last one.
/// The caller's clock excludes pauses. A change of plan climbs from the rate in force, not from zero, and its
/// duration counts from the change.
/// </summary>
public sealed class Pacer
{
    private TrafficPlan _plan;
    private TimeSpan _segmentStart;
    private double _fromRate;
    private double _dueAtSegmentStart;
    private long _started;

    public Pacer(TrafficPlan plan) => _plan = plan ?? throw new ArgumentNullException(nameof(plan));

    public TrafficPlan Plan => _plan;

    /// <summary>Actions handed out so far (including any a stall made the pacer drop).</summary>
    public long Started => _started;

    /// <summary>Running time, pauses excluded.</summary>
    public TimeSpan Elapsed { get; private set; }

    /// <summary>The rate in force now.</summary>
    public double CurrentRate => Rate(Elapsed - _segmentStart);

    /// <summary>Whether a plan with a duration has run its course.</summary>
    public bool Finished => _plan.DurationSeconds > 0 && (Elapsed - _segmentStart).TotalSeconds >= _plan.DurationSeconds;

    /// <summary>Moves the clock to <paramref name="elapsed"/> and returns how many actions to start now.</summary>
    public int Advance(TimeSpan elapsed)
    {
        Elapsed = elapsed;
        var due = _dueAtSegmentStart + Due(elapsed - _segmentStart);
        var now = (long)Math.Floor(due + 1e-9) - _started;
        if (now <= 0)
        {
            return 0;
        }

        // A long stall (a laptop asleep) must not release a flood: at most two seconds' worth at once.
        var cap = (long)Math.Ceiling(Math.Max(_plan.TargetTps, 1) * 2);
        _started += now;
        return (int)Math.Min(now, cap);
    }

    /// <summary>A new plan from <paramref name="elapsed"/>.</summary>
    public void Change(TrafficPlan plan, TimeSpan elapsed)
    {
        ArgumentNullException.ThrowIfNull(plan);
        _fromRate = Finished ? 0 : Rate(elapsed - _segmentStart);
        _dueAtSegmentStart = _started;
        _segmentStart = elapsed;
        _plan = plan;
        Elapsed = elapsed;
    }

    private double Rate(TimeSpan sinceStart)
    {
        var t = sinceStart.TotalSeconds;
        if (_plan.DurationSeconds > 0 && t >= _plan.DurationSeconds)
        {
            return 0;
        }

        return _plan.RampSeconds <= 0 || t >= _plan.RampSeconds
            ? _plan.TargetTps
            : _fromRate + ((_plan.TargetTps - _fromRate) * Math.Max(t, 0) / _plan.RampSeconds);
    }

    /// <summary>The area under the rate curve from the segment's start.</summary>
    private double Due(TimeSpan sinceStart)
    {
        var t = Math.Max(sinceStart.TotalSeconds, 0);
        if (_plan.DurationSeconds > 0)
        {
            t = Math.Min(t, _plan.DurationSeconds);
        }

        if (_plan.RampSeconds <= 0)
        {
            return _plan.TargetTps * t;
        }

        var ramp = Math.Min(t, _plan.RampSeconds);
        var climbed = (_fromRate * ramp) + ((_plan.TargetTps - _fromRate) * ramp * ramp / (2d * _plan.RampSeconds));
        return climbed + (_plan.TargetTps * Math.Max(t - _plan.RampSeconds, 0));
    }
}
