namespace G14Pilot.Fps;

/// <summary>Live and whole-session frame numbers. Fps values are frames per second; 0 = no data.</summary>
public sealed record FpsSnapshot(
    bool Available, string State, string? Why,          // State: off / waiting / capturing / unavailable / guarded
    double AvgFps, double Low1Fps, double FrameMs, int StuttersPer10Min,
    double SessionAvgFps, double SessionLow1Fps, int SessionStutters, int Frames);

/// <summary>
/// Frame-time maths. Feed it one frame time (ms) per presented frame.
///  - average fps: frames / time over the last 10 s
///  - 1% low: 1000 / (99th-percentile frame time) over the last 30 s, and over the whole session
///  - stutter: a frame more than 2.5x the recent median AND over 20 ms (a visible hitch at any frame rate above 50)
/// </summary>
public sealed class FrameStats
{
    readonly object _lock = new();
    readonly Queue<(double t, double ms)> _win = new();   // last 30 s
    readonly int[] _hist = new int[2001];                 // whole session: 0.1 ms buckets up to 200 ms (cheap, no sorting)
    readonly Queue<double> _stutters = new();            // times of stutters, last 10 min
    double _t;                                            // seconds since start, from summed frame times
    int _stutterTotal;
    long _frames;
    double _sumMs;
    readonly double[] _last = new double[240], _sorted = new double[240];   // recent frames, for the median
    double _median;

    public void Reset() { lock (_lock) { _win.Clear(); Array.Clear(_hist); _stutters.Clear(); _t = 0; _stutterTotal = 0; _frames = 0; _sumMs = 0; _median = 0; } }

    public void Add(double ms)
    {
        if (!(ms > 0.2 && ms < 2000)) return;    // junk / pauses (alt-tab, loading) are ignored
        lock (_lock)
        {
            _t += ms / 1000.0;
            double med = _median;
            if (med > 0 && ms > 2.5 * med && ms > 20) { _stutters.Enqueue(_t); _stutterTotal++; }
            _win.Enqueue((_t, ms));
            while (_win.Count > 0 && _win.Peek().t < _t - 30) _win.Dequeue();
            while (_stutters.Count > 0 && _stutters.Peek() < _t - 600) _stutters.Dequeue();
            _hist[Math.Min(2000, (int)(ms * 10))]++;
            _last[_frames % _last.Length] = ms;
            _frames++; _sumMs += ms;
            if (_frames % 30 == 0) _median = Median();     // the median barely moves, so refreshing it every 30 frames is plenty
        }
    }

    double Median()
    {
        int n = (int)Math.Min(_frames, _last.Length);
        Array.Copy(_last, _sorted, n);
        Array.Sort(_sorted, 0, n);
        return _sorted[n / 2];
    }

    static double P99(IEnumerable<double> ms)
    {
        var v = ms.OrderBy(x => x).ToList();
        if (v.Count < 50) return 0;
        return v[(int)Math.Floor(0.99 * (v.Count - 1))];
    }

    double HistP99()
    {
        if (_frames < 50) return 0;
        long target = (long)Math.Ceiling(0.99 * _frames), run = 0;
        for (int i = 0; i < _hist.Length; i++) { run += _hist[i]; if (run >= target) return (i + 0.5) / 10.0; }
        return 200;
    }

    public FpsSnapshot Snapshot(bool available, string state, string? why)
    {
        lock (_lock)
        {
            var last10 = _win.Where(x => x.t >= _t - 10).Select(x => x.ms).ToList();
            double avg = last10.Count > 10 ? 1000.0 * last10.Count / last10.Sum() : 0;
            double p99 = P99(_win.Select(x => x.ms));
            double sp99 = HistP99();
            return new FpsSnapshot(available, state, why,
                Math.Round(avg, 1), p99 > 0 ? Math.Round(1000 / p99, 1) : 0, last10.Count > 0 ? Math.Round(last10.Average(), 2) : 0,
                _stutters.Count,
                _sumMs > 0 ? Math.Round(1000.0 * _frames / _sumMs, 1) : 0, sp99 > 0 ? Math.Round(1000 / sp99, 1) : 0, _stutterTotal, (int)Math.Min(_frames, int.MaxValue));
        }
    }
}
