using G14Pilot.Sensors;

namespace G14Pilot.Clocks;

/// <summary>What one session's CPU clock looked like while the CPU was actually working.</summary>
public sealed record ClockStats(int BusySamples, double Minutes, int Median, int Mean, int P10, int P90, int Swing, int TempP90, int Dips)
{
    public double DipsPer10Min => Minutes <= 0 ? 0 : Dips / Minutes * 10;
}

/// <summary>
/// Watches the CPU clock during a session and answers two questions in plain numbers:
///  - is the CPU being held back right now? (clock well below the best it has sustained this session, or repeatedly dropping while hot)
///  - how much did the clock swing while busy? (a CPU that boosts, overheats, drops, recovers and repeats has a big swing)
/// Only samples where the CPU was busy count, because an idle CPU clocks down on purpose.
/// </summary>
public sealed class ClockWatch
{
    public const int BusyUtil = 30;          // % CPU load that counts as "working"
    public const int WarmupSec = 60;         // loading screens and the first boost don't count
    public const int WindowSec = 180;        // "how is it holding up lately"
    public const double LossOn = 0.05, LossOff = 0.03;
    public const int DipTempC = 88;

    readonly object _lock = new();
    readonly List<(float t, int clock, int util, int temp)> _s = new();
    DateTime _start = DateTime.MinValue;
    double _nextEval;
    double _best;                // best 3-minute median seen this session
    double _now;                 // latest 3-minute median
    bool _lossOn, _inDip;
    readonly List<double> _dipTimes = new();
    int _dips;
    float _lastT;
    ClockStats? _cached;
    int _cachedAt;

    public void Begin(DateTime now)
    {
        lock (_lock)
        {
            _s.Clear(); _dipTimes.Clear(); _cached = null;
            _start = now; _nextEval = 0; _best = _now = 0; _lossOn = _inDip = false; _dips = 0; _lastT = 0;
        }
    }

    public void Add(Reading r)
    {
        lock (_lock)
        {
            if (_start == DateTime.MinValue) _start = r.Time;
            if (r.CpuClockMhz <= 0 || r.CpuUtilPct < 0) return;
            float t = (float)(r.Time - _start).TotalSeconds;
            if (t < _lastT) return;                       // clock went backwards: ignore
            _lastT = t;
            if (_s.Count < 40_000) _s.Add((t, r.CpuClockMhz, r.CpuUtilPct, r.CpuTempC));
            if (t >= _nextEval) { _nextEval = t + 5; Evaluate(t, r.CpuTempC); }
        }
    }

    /// <summary>Median clock of busy samples in the last <paramref name="sec"/> seconds, or 0 if there are fewer than <paramref name="min"/>.</summary>
    double BusyMedian(double t, int sec, int min)
    {
        var v = new List<int>();
        for (int i = _s.Count - 1; i >= 0 && _s[i].t >= t - sec; i--)
            if (_s[i].util >= BusyUtil) v.Add(_s[i].clock);
        if (v.Count < min) return 0;
        v.Sort();
        return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2.0;
    }

    void Evaluate(float t, int cpuTemp)
    {
        if (t < WarmupSec) return;

        // slow trend: how does the last 3 minutes compare with the best 3 minutes so far?
        double m = BusyMedian(t, WindowSec, 60);
        if (m > 0 && t >= WindowSec)
        {
            _now = m;
            if (m > _best) _best = m;
            double loss = _best > 0 ? 1 - m / _best : 0;
            _lossOn = _lossOn ? loss >= LossOff : loss >= LossOn;
        }

        // sudden drops: the last 10 s well below the last 2 minutes, while hot
        double quick = BusyMedian(t, 10, 3), baseline = BusyMedian(t, 120, 40);
        if (quick > 0 && baseline > 0)
        {
            if (!_inDip && quick < 0.8 * baseline && cpuTemp >= DipTempC) { _inDip = true; _dips++; _dipTimes.Add(t); }
            else if (_inDip && quick >= 0.9 * baseline) _inDip = false;
        }
    }

    /// <summary>Fraction (0..1) the recent clock has fallen below the best this session, once there is enough data.</summary>
    public double Loss { get { lock (_lock) return _best > 0 && _now > 0 ? Math.Max(0, 1 - _now / _best) : 0; } }
    public int BestMhz { get { lock (_lock) return (int)_best; } }
    public int NowMhz { get { lock (_lock) return (int)_now; } }

    /// <summary>Sudden drops in the last 10 minutes.</summary>
    public int RecentDips { get { lock (_lock) return _dipTimes.Count(x => x >= _lastT - 600); } }
    public int TotalDips { get { lock (_lock) return _dips; } }

    /// <summary>The clock is being held back: it has slid well below its best, or keeps dropping while hot.</summary>
    public bool Throttling { get { lock (_lock) return _lossOn || _dipTimes.Count(x => x >= _lastT - 600) >= 3; } }

    public ClockStats Stats()
    {
        lock (_lock)
        {
            if (_cached is not null && _s.Count > 0 && _s.Count - _cachedAt < 5) return _cached;   // this sorts the whole session, so not on every screen refresh
            _cachedAt = _s.Count;
            return _cached = Compute();
        }
    }

    ClockStats Compute()
    {
        var busy = _s.Where(x => x.t >= WarmupSec && x.util >= BusyUtil).ToList();
        double minutes = busy.Count == 0 ? 0 : (_s[^1].t - WarmupSec) / 60.0;
        if (busy.Count == 0) return new ClockStats(0, 0, 0, 0, 0, 0, 0, 0, _dips);
        var clocks = busy.Select(x => x.clock).OrderBy(x => x).ToList();
        var temps = busy.Select(x => x.temp).Where(x => x > 0).OrderBy(x => x).ToList();
        int P(List<int> v, double p) => v.Count == 0 ? 0 : v[(int)(p * (v.Count - 1))];
        return new ClockStats(busy.Count, Math.Round(minutes, 1), P(clocks, 0.5), (int)Math.Round(clocks.Average()), P(clocks, 0.1), P(clocks, 0.9),
            P(clocks, 0.9) - P(clocks, 0.1), P(temps, 0.9), _dips);
    }

    /// <summary>Busy clock samples (after warm-up) that are more than <paramref name="slack"/> MHz above a limit: a way to see whether a cap is being obeyed.</summary>
    public (int over, int total) OverLimit(int limitMhz, int slack, int lastSeconds)
    {
        lock (_lock)
        {
            int over = 0, total = 0;
            for (int i = _s.Count - 1; i >= 0 && _s[i].t >= _lastT - lastSeconds; i--)
            {
                if (_s[i].util < BusyUtil) continue;
                total++;
                if (_s[i].clock > limitMhz + slack) over++;
            }
            return (over, total);
        }
    }
}
