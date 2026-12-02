namespace WalletPK.Simulation.Domain;

/// <summary>How one action ended, from the virtual user's side.</summary>
public enum Outcome
{
    /// <summary>Accepted (2xx).</summary>
    Succeeded,

    /// <summary>Refused for a business reason the user can see (4xx: no money, a limit, the fraud engine).</summary>
    Declined,

    /// <summary>Turned away by the gateway's rate limiter (429).</summary>
    Throttled,

    /// <summary>The platform failed: a 5xx, a timeout, a dropped connection.</summary>
    Failed,

    /// <summary>Not started: too many already in flight.</summary>
    Skipped,
}

/// <summary>
/// Latency of one kind of action, recorded without locks or allocation. Buckets are 1 ms wide up to 100 ms, then
/// grow by 5% (about 2.5% error on a percentile), up to 60 s.
/// </summary>
public sealed class LatencyHistogram
{
    private const int LinearBuckets = 100;
    private const double Growth = 1.05;
    private static readonly double[] Bounds = BuildBounds();

    private readonly long[] _counts = new long[Bounds.Length + 1];
    private long _count;
    private long _sumMicros;
    private long _maxMicros;

    public long Count => Interlocked.Read(ref _count);

    public void Record(TimeSpan duration)
    {
        var ms = Math.Max(duration.TotalMilliseconds, 0);
        int index;
        if (ms < LinearBuckets)
        {
            index = (int)ms;
        }
        else
        {
            var found = Array.BinarySearch(Bounds, ms);
            index = found >= 0 ? found : ~found;
        }

        Interlocked.Increment(ref _counts[Math.Min(index, _counts.Length - 1)]);
        Interlocked.Increment(ref _count);
        var micros = (long)(ms * 1_000);
        Interlocked.Add(ref _sumMicros, micros);
        long max;
        while (micros > (max = Interlocked.Read(ref _maxMicros)) && Interlocked.CompareExchange(ref _maxMicros, micros, max) != max)
        {
        }
    }

    /// <summary>The <paramref name="percentile"/> (0–100) in milliseconds: the upper edge of its bucket.</summary>
    public double Percentile(double percentile)
    {
        var total = Count;
        if (total == 0)
        {
            return 0;
        }

        var rank = (long)Math.Ceiling(total * Math.Clamp(percentile, 0, 100) / 100d);
        long seen = 0;
        for (var index = 0; index < _counts.Length; index++)
        {
            seen += Interlocked.Read(ref _counts[index]);
            if (seen >= Math.Max(rank, 1))
            {
                // The bucket's upper edge, but never above the slowest seen.
                return Math.Min(index < Bounds.Length ? Bounds[index] : Bounds[^1], MaxMilliseconds);
            }
        }

        return MaxMilliseconds;
    }

    public double MeanMilliseconds => Count == 0 ? 0 : Interlocked.Read(ref _sumMicros) / 1_000d / Count;

    public double MaxMilliseconds => Interlocked.Read(ref _maxMicros) / 1_000d;

    private static double[] BuildBounds()
    {
        var bounds = new List<double>();
        for (var ms = 1; ms <= LinearBuckets; ms++)
        {
            bounds.Add(ms);
        }

        for (var edge = LinearBuckets * Growth; edge < 60_000; edge *= Growth)
        {
            bounds.Add(Math.Round(edge, 1));
        }

        bounds.Add(60_000);
        return [.. bounds];
    }
}

/// <summary>Counts and latencies of one kind of action.</summary>
public sealed class ActionStats
{
    private readonly long[] _outcomes = new long[Enum.GetValues<Outcome>().Length];

    public LatencyHistogram Latency { get; } = new();

    public void Record(Outcome outcome, TimeSpan duration)
    {
        Interlocked.Increment(ref _outcomes[(int)outcome]);
        if (outcome is Outcome.Succeeded or Outcome.Declined)
        {
            Latency.Record(duration);
        }
    }

    public long this[Outcome outcome] => Interlocked.Read(ref _outcomes[(int)outcome]);

    public long Total => _outcomes.Sum();

    public ActionSummary Summarise(string name) => new(
        name,
        Total,
        this[Outcome.Succeeded],
        this[Outcome.Declined],
        this[Outcome.Throttled],
        this[Outcome.Failed],
        this[Outcome.Skipped],
        Math.Round(Latency.Percentile(50), 1),
        Math.Round(Latency.Percentile(95), 1),
        Math.Round(Latency.Percentile(99), 1),
        Math.Round(Latency.MeanMilliseconds, 1),
        Math.Round(Latency.MaxMilliseconds, 1));
}

/// <summary>One action kind's figures.</summary>
/// <param name="Action">e.g. "P2PTransfer", or "P2PTransfer.completed" for end-to-end completion.</param>
/// <param name="Total">Every attempt.</param>
/// <param name="Succeeded">Accepted.</param>
/// <param name="Declined">Refused for a business reason.</param>
/// <param name="Throttled">Rate-limited.</param>
/// <param name="Failed">Platform failures.</param>
/// <param name="Skipped">Not started (too many in flight).</param>
/// <param name="P50Ms">Median latency of the answered ones.</param>
/// <param name="P95Ms">95th percentile.</param>
/// <param name="P99Ms">99th percentile.</param>
/// <param name="MeanMs">Mean.</param>
/// <param name="MaxMs">Slowest.</param>
public sealed record ActionSummary(
    string Action, long Total, long Succeeded, long Declined, long Throttled, long Failed, long Skipped,
    double P50Ms, double P95Ms, double P99Ms, double MeanMs, double MaxMs)
{
    /// <summary>Platform failures as a share of the attempts that reached it (0–1).</summary>
    public double ErrorRate => Total - Skipped == 0 ? 0 : (double)Failed / (Total - Skipped);
}

/// <summary>One second of a run: what was asked and what happened.</summary>
/// <param name="Second">Seconds since the start.</param>
/// <param name="TargetTps">The rate asked for.</param>
/// <param name="Started">Actions started.</param>
/// <param name="Succeeded">Answered and accepted.</param>
/// <param name="Declined">Refused for a business reason.</param>
/// <param name="Failed">Platform failures and throttling.</param>
/// <param name="P95Ms">The second's 95th percentile latency.</param>
public sealed record TimelinePoint(int Second, double TargetTps, int Started, int Succeeded, int Declined, int Failed, double P95Ms);

/// <summary>Money that moved from one city to another (for the money-flow map, M14.D4).</summary>
/// <param name="From">The payer's city.</param>
/// <param name="To">Where the money went: the payee's city, or the biller's, bank's or network's.</param>
/// <param name="Count">Payments accepted.</param>
/// <param name="AmountPaisa">Their total.</param>
public sealed record CityFlow(string From, string To, long Count, long AmountPaisa);

/// <summary>
/// Everything a run records: per-action stats, end-to-end completion, a per-second timeline (the last
/// <see cref="MaxSeconds"/> seconds are kept) and the money that moved between cities.
/// </summary>
public sealed class RunStatistics
{
    public const int MaxSeconds = 3_600;

    /// <summary>Seconds of city-to-city flows kept for the live map.</summary>
    public const int FlowSeconds = 10;

    private readonly Dictionary<string, ActionStats> _actions = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();
    private readonly Queue<TimelinePoint> _timeline = new();
    private readonly Dictionary<(string From, string To), (long Count, long Amount)> _flows = [];
    private readonly Queue<Dictionary<(string From, string To), (long Count, long Amount)>> _recentFlows = new();
    private Dictionary<(string From, string To), (long Count, long Amount)> _currentFlows = [];
    private SecondBucket _current = new(0, 0);

    public ActionStats For(string action)
    {
        lock (_gate)
        {
            if (!_actions.TryGetValue(action, out var stats))
            {
                stats = new ActionStats();
                _actions[action] = stats;
            }

            return stats;
        }
    }

    public void Record(ActionKind action, Outcome outcome, TimeSpan duration) => Record(action.ToString(), outcome, duration);

    public void Record(string action, Outcome outcome, TimeSpan duration)
    {
        For(action).Record(outcome, duration);
        var bucket = _current;
        switch (outcome)
        {
            case Outcome.Succeeded:
                Interlocked.Increment(ref bucket.Succeeded);
                bucket.Latency.Record(duration);
                break;
            case Outcome.Declined:
                Interlocked.Increment(ref bucket.Declined);
                bucket.Latency.Record(duration);
                break;
            case Outcome.Failed or Outcome.Throttled:
                Interlocked.Increment(ref bucket.Failed);
                break;
        }
    }

    /// <summary>An accepted payment of <paramref name="amountPaisa"/> from <paramref name="from"/> to <paramref name="to"/>.</summary>
    public void Flow(string from, string to, long amountPaisa)
    {
        if (string.IsNullOrEmpty(from) || string.IsNullOrEmpty(to) || amountPaisa <= 0)
        {
            return;
        }

        lock (_gate)
        {
            Add(_flows, (from, to), amountPaisa);
            Add(_currentFlows, (from, to), amountPaisa);
        }
    }

    /// <summary>Every flow of the run, the largest first.</summary>
    public IReadOnlyList<CityFlow> Flows(int top = 100)
    {
        lock (_gate)
        {
            return Ordered(_flows, top);
        }
    }

    /// <summary>The flows of the last <see cref="FlowSeconds"/> full seconds, the largest first.</summary>
    public IReadOnlyList<CityFlow> RecentFlows(int top = 60)
    {
        lock (_gate)
        {
            var sum = new Dictionary<(string From, string To), (long Count, long Amount)>();
            foreach (var second in _recentFlows)
            {
                foreach (var (key, (count, amount)) in second)
                {
                    var (seenCount, seenAmount) = sum.GetValueOrDefault(key);
                    sum[key] = (seenCount + count, seenAmount + amount);
                }
            }

            return Ordered(sum, top);
        }
    }

    private static void Add(Dictionary<(string From, string To), (long Count, long Amount)> flows, (string From, string To) key, long amount)
    {
        var (count, total) = flows.GetValueOrDefault(key);
        flows[key] = (count + 1, total + amount);
    }

    private static CityFlow[] Ordered(Dictionary<(string From, string To), (long Count, long Amount)> flows, int top) =>
        [.. flows
            .OrderByDescending(pair => pair.Value.Amount)
            .ThenBy(pair => pair.Key.From, StringComparer.Ordinal)
            .ThenBy(pair => pair.Key.To, StringComparer.Ordinal)
            .Take(top)
            .Select(pair => new CityFlow(pair.Key.From, pair.Key.To, pair.Value.Count, pair.Value.Amount))];

    public void Started(int count)
    {
        var bucket = _current;
        Interlocked.Add(ref bucket.Started, count);
    }

    /// <summary>Closes the current second and opens <paramref name="second"/>.</summary>
    public void Tick(int second, double targetTps)
    {
        lock (_gate)
        {
            if (second <= _current.Second)
            {
                _current.TargetTps = targetTps;
                return;
            }

            var closed = _current;
            _current = new SecondBucket(second, targetTps);
            _timeline.Enqueue(new TimelinePoint(closed.Second, closed.TargetTps, closed.Started, closed.Succeeded, closed.Declined, closed.Failed, Math.Round(closed.Latency.Percentile(95), 1)));
            while (_timeline.Count > MaxSeconds)
            {
                _timeline.Dequeue();
            }

            _recentFlows.Enqueue(_currentFlows);
            _currentFlows = [];
            while (_recentFlows.Count > FlowSeconds)
            {
                _recentFlows.Dequeue();
            }
        }
    }

    public IReadOnlyList<ActionSummary> Summary()
    {
        lock (_gate)
        {
            return [.. _actions.OrderBy(pair => pair.Key, StringComparer.Ordinal).Select(pair => pair.Value.Summarise(pair.Key))];
        }
    }

    public IReadOnlyList<TimelinePoint> Timeline(int lastSeconds = MaxSeconds)
    {
        lock (_gate)
        {
            return [.. _timeline.TakeLast(lastSeconds)];
        }
    }

    /// <summary>Actions answered per second over the last <paramref name="seconds"/> full seconds.</summary>
    public double AchievedTps(int seconds = 5)
    {
        var recent = Timeline(seconds);
        return recent.Count == 0 ? 0 : recent.Average(point => point.Succeeded + point.Declined);
    }

    private sealed class SecondBucket(int second, double targetTps)
    {
        public int Second { get; } = second;

        public double TargetTps { get; set; } = targetTps;

        public LatencyHistogram Latency { get; } = new();

        public int Started;
        public int Succeeded;
        public int Declined;
        public int Failed;
    }
}
