using System.Text.Json;
using G14Pilot.Clocks;
using G14Pilot.Control;
using G14Pilot.Sensors;

namespace G14Pilot.Service;

public sealed record Thought(DateTime Time, string Kind, string Text);

/// <summary>What Sonos is thinking and doing, newest last. Shown in the glowing box on the dashboard.</summary>
public sealed class SonosThoughts
{
    readonly List<Thought> _items = new();
    readonly object _lock = new();
    const int Max = 40;

    /// <summary>kind: info (noticed something), act (changed something), warn (needs your attention).</summary>
    public void Add(string kind, string text, DateTime? now = null)
    {
        var t = now ?? DateTime.Now;
        lock (_lock)
        {
            if (_items.Count > 0 && _items[^1].Text == text && (t - _items[^1].Time).TotalSeconds < 120) return;
            _items.Add(new Thought(t, kind, text));
            if (_items.Count > Max) _items.RemoveAt(0);
        }
    }

    public List<Thought> Recent(int n = 12)
    {
        lock (_lock) return _items.Skip(Math.Max(0, _items.Count - n)).ToList();
    }
}

public sealed record Insight(string Id, string Kind, string Severity, string Title, string Detail);

/// <summary>One finished session, boiled down for long-term comparison.</summary>
public sealed class SessionRecord
{
    public DateTime Date { get; set; }
    public string Game { get; set; } = "";
    public double Minutes { get; set; }
    public double? CpuRpmPerPct { get; set; }
    public double? GpuRpmPerPct { get; set; }
    public int? CoolCpuTemp { get; set; }
    public int? CoolCpuClock { get; set; }
    public int? CoolCpuUtil { get; set; }
    public double? AvgFps { get; set; }
    public double? Low1Fps { get; set; }
    public int? Stutters { get; set; }
    public int? ClockCapMhz { get; set; }
    public int? GpuCapMhz { get; set; }
    /// <summary>CPU power limit Sonos set for the session (W).</summary>
    public int? PowerW { get; set; }
    public string? FanMode { get; set; }
    public int? CpuTemp { get; set; }
    public int? GpuTemp { get; set; }
    public int? CpuClock { get; set; }
    public bool OnBattery { get; set; }
    [System.Text.Json.Serialization.JsonIgnore] public bool Tuned => ClockCapMhz > 0 || GpuCapMhz > 0 || PowerW > 0;
}

public sealed class InsightHistory { public List<SessionRecord> Sessions { get; set; } = new(); }

/// <summary>
/// Spots things worth telling you about, in plain words:
///  - heat soak: hot with the fans flat out AND the CPU clock visibly being held back (sliding down, or dropping again and again) -> suggests a rest.
///    Hot alone is not enough: a CPU that sits at 96 C but keeps its clock is just running at its ceiling;
///  - fan health: a fan spins noticeably slower for the same command than it used to;
///  - cooling trend: the CPU runs hotter than it used to at the same load with the fans flat out (dust / dried paste).
/// The laptop has no airflow sensor, so dust is inferred from these trends, never measured directly.
/// </summary>
public sealed class InsightEngine
{
    readonly string _path;
    readonly object _lock = new();
    InsightHistory _hist = new();
    Action<string, string>? _think;
    readonly ClockWatch _clock;

    // heat soak
    double _hotSec, _coolSec;
    bool _calmNoted;
    int _soakBest, _soakNow, _soakDips;
    int _level;                                  // 0 none, 1 building, 2 strong, 3 severe
    int _maxRpmSeen = 0, _soakPeak;
    DateTime _last = DateTime.MinValue;

    // this session
    readonly List<(int cpuT, int clock, int util, int cpuRpm, int cpuPct, int gpuRpm, int gpuPct, int gpuT)> _samples = new();
    int _n;
    DateTime _start;
    List<Insight> _longTerm = new();

    public InsightEngine(string dataDir, Action<string, string>? think, ClockWatch? clock = null)
    {
        _path = Path.Combine(dataDir, "insights.json");
        _think = think;
        _clock = clock ?? new ClockWatch();
        try { if (File.Exists(_path)) _hist = JsonSerializer.Deserialize<InsightHistory>(File.ReadAllText(_path)) ?? new(); }
        catch { _hist = new(); }
        _longTerm = Evaluate(_hist.Sessions);
    }

    /// <summary>The CPU clock tracker for the current session (shared with clock management).</summary>
    public ClockWatch Clock => _clock;

    public IReadOnlyList<SessionRecord> History { get { lock (_lock) return _hist.Sessions.ToList(); } }

    public void BeginSession(DateTime now)
    {
        lock (_lock) { _samples.Clear(); _n = 0; _start = now; _last = now; _calmNoted = false; _clock.Begin(now); }
    }

    /// <summary>One sensor reading during a session. cpuPct/gpuPct = what the fan curve asks for (-1 = laptop's own curve).</summary>
    public void Observe(Reading r, int cpuPct, int gpuPct, int hotCpuC, bool advice, DateTime now)
    {
        lock (_lock)
        {
            double dt = _last == DateTime.MinValue ? 1 : Math.Clamp((now - _last).TotalSeconds, 0, 5);
            _last = now;
            if (r.CpuFanRpm > _maxRpmSeen) _maxRpmSeen = r.CpuFanRpm;

            // ---- heat soak: hot + fans maxed + the clock is being held back ----
            _clock.Add(r);
            int cpu = r.CpuTempC, gpu = r.GpuTempC;
            bool hotTemp = cpu >= hotCpuC || gpu >= hotCpuC - 8;
            double best = Math.Max(_maxRpmSeen, 3000);
            bool fansMaxed = r.CpuFanRpm < 0 || r.CpuFanRpm >= 0.88 * best || Math.Max(cpuPct, gpuPct) >= 90;
            bool gpuFlag = (r.GpuThrottle & (GpuThrottle.SwThermal | GpuThrottle.HwThermal | GpuThrottle.HwSlowdown)) != 0 && gpu >= hotCpuC - 8;
            bool held = _clock.Throttling || gpuFlag;
            bool soaking = hotTemp && fansMaxed && held;
            if (soaking)
            {
                _hotSec += dt; _coolSec = 0; _soakPeak = Math.Max(cpu, gpu);
                _soakBest = _clock.BestMhz; _soakNow = _clock.NowMhz; _soakDips = _clock.RecentDips;
            }
            else
            {
                _coolSec += dt;
                if (_coolSec >= 60)
                {
                    _hotSec = 0;
                    if (_level > 0)
                    {
                        _level = 0;
                        _think?.Invoke("info", hotTemp ? "Heat soak cleared - the clocks are holding up again." : "Heat soak cleared - temperatures came back down.");
                    }
                }
                // hot for a long time but the clock is fine: say so once, so a high number alone doesn't worry anyone
                if (advice && hotTemp && fansMaxed && !_calmNoted && (now - _start).TotalMinutes >= 10 && _clock.NowMhz > 0 && !held)
                {
                    _calmNoted = true;
                    _think?.Invoke("info", $"CPU is at {cpu}\u00B0C but the clock is holding ({_clock.NowMhz} MHz), so it's running at its thermal ceiling, not heat-soaking. No need to pause.");
                }
            }

            if (advice)
            {
                int level = _hotSec >= 40 * 60 ? 3 : _hotSec >= 18 * 60 ? 2 : _hotSec >= 8 * 60 ? 1 : 0;
                if (level > _level)
                {
                    _level = level;
                    var s = SoakInsight(_hotSec, Math.Max(cpu, gpu));
                    if (s is not null) _think?.Invoke("warn", s.Title + " " + s.Detail);
                }
            }

            // ---- keep a sample every 5 s for the end-of-session summary ----
            if (++_n % 5 == 0 && _samples.Count < 4000)
                _samples.Add((cpu, r.CpuClockMhz, r.CpuUtilPct, r.CpuFanRpm, cpuPct, r.GpuFanRpm, gpuPct, gpu));
        }
    }

    Insight? SoakInsight(double hotSec, int temp)
    {
        int min = (int)(hotSec / 60);
        if (_level == 0) return null;
        int rest = _level switch { 1 => 5, 2 => 10, _ => 15 };
        string sev = _level >= 2 ? "warn" : "info";
        string title = _level switch { 1 => "Heat soak building", 2 => "Strong heat soak detected", _ => "Severe heat soak" };
        string evidence = _soakBest > 0 && _soakNow > 0 && _soakNow < _soakBest * 0.97
            ? $"the CPU clock has slid from {_soakBest} to {_soakNow} MHz at the same load" + (_soakDips >= 3 ? $" and dropped {_soakDips} times in the last 10 min" : "")
            : _soakDips >= 3 ? $"the CPU clock has dropped {_soakDips} times in the last 10 min" : "the clocks are being held back";
        string detail =
            $"It has been around {temp}\u00B0C with the fans flat out for about {min} min and {evidence}, so the whole chassis is warming through. " +
            $"Consider pausing for ~{rest} min (or lifting the back of the laptop / cooling the room) to let it reset - " +
            "the temperature will drop faster than it climbed, and clocks will hold better afterwards.";
        return new Insight("heatsoak", "soak", sev, title, detail);
    }

    /// <summary>What is worth showing right now (live heat-soak first, then long-term findings).</summary>
    public List<Insight> Current()
    {
        lock (_lock)
        {
            var list = new List<Insight>();
            if (_level > 0 && SoakInsight(_hotSec, _soakPeak) is { } s) list.Add(s);
            list.AddRange(_longTerm);
            return list;
        }
    }

    public int SoakMinutes { get { lock (_lock) return (int)(_hotSec / 60); } }
    public int SoakLevel { get { lock (_lock) return _level; } }

    /// <summary>Files the finished session and returns its record, or null if it was too short to mean anything (under 5 minutes).</summary>
    public SessionRecord? EndSession(string game, DateTime now, G14Pilot.Fps.FpsSnapshot? fps = null, Action<SessionRecord>? fill = null)
    {
        lock (_lock)
        {
            _hotSec = 0; _coolSec = 0; _level = 0; _soakBest = _soakNow = _soakDips = 0;
            double minutes = (_last - _start).TotalMinutes;   // from reading times, not the wall clock
            SessionRecord? saved = null;
            if (minutes >= 5 && _samples.Count >= 50)
            {
                var rec = new SessionRecord { Date = now, Game = game, Minutes = Math.Round(minutes, 1) };
                if (fps is { Frames: > 1000 }) { rec.AvgFps = fps.SessionAvgFps; rec.Low1Fps = fps.SessionLow1Fps; rec.Stutters = fps.SessionStutters; }
                fill?.Invoke(rec);
                int? Typical(IEnumerable<int> v) { var a = v.Where(x => x > 0).Select(x => (double)x).ToList(); return a.Count >= 20 ? (int)Median(a) : null; }
                var steady = _samples.Skip(12).ToList();       // the first minute is loading
                rec.CpuTemp = Typical(steady.Select(x => x.cpuT));
                rec.GpuTemp = Typical(steady.Select(x => x.gpuT));
                rec.CpuClock = Typical(steady.Where(x => x.util >= ClockWatch.BusyUtil).Select(x => x.clock));

                // fan health: RPM per commanded %, only when the fan was commanded >= 60 % and holding steady
                rec.CpuRpmPerPct = RpmPerPct(_samples.Select(x => (x.cpuRpm, x.cpuPct)));
                rec.GpuRpmPerPct = RpmPerPct(_samples.Select(x => (x.gpuRpm, x.gpuPct)));

                // cooling: CPU temp when the CPU is busy and the fans are flat out
                double best = Math.Max(_maxRpmSeen, 3000);
                var hot = _samples.Where(x => x.util >= 70 && x.clock > 0 && x.cpuT > 0 &&
                                              (x.cpuPct >= 90 || (x.cpuPct < 0 && x.cpuRpm >= 0.9 * best))).ToList();
                if (hot.Count >= 60)
                {
                    rec.CoolCpuTemp = (int)Median(hot.Select(x => (double)x.cpuT));
                    rec.CoolCpuClock = (int)Median(hot.Select(x => (double)x.clock));
                    rec.CoolCpuUtil = (int)Median(hot.Select(x => (double)x.util));
                }
                _hist.Sessions.Add(rec);
                if (_hist.Sessions.Count > 200) _hist.Sessions.RemoveRange(0, _hist.Sessions.Count - 200);
                try { Disk.WriteAtomic(_path, JsonSerializer.Serialize(_hist)); } catch { }
                _longTerm = Evaluate(_hist.Sessions);
                saved = rec;
            }
            _samples.Clear();
            return saved;
        }
    }

    public void ClearHistory()
    {
        lock (_lock)
        {
            _hist = new(); _longTerm = new();
            try { if (File.Exists(_path)) File.Delete(_path); } catch { }
        }
    }

    static double? RpmPerPct(IEnumerable<(int rpm, int pct)> pairs)
    {
        var list = pairs.ToList();
        var ok = new List<double>();
        for (int i = 1; i < list.Count; i++)
        {
            var (rpm, pct) = list[i];
            if (rpm <= 0 || pct < 60) continue;
            int prev = list[i - 1].rpm;
            if (prev <= 0 || Math.Abs(rpm - prev) > 0.03 * rpm) continue;       // still speeding up / slowing down
            ok.Add(rpm / (double)pct);
        }
        return ok.Count >= 20 ? Math.Round(Median(ok), 1) : null;
    }

    static double Median(IEnumerable<double> v)
    {
        var a = v.OrderBy(x => x).ToList();
        if (a.Count == 0) return 0;
        return a.Count % 2 == 1 ? a[a.Count / 2] : (a[a.Count / 2 - 1] + a[a.Count / 2]) / 2;
    }

    // ------------------------------------------------------------------ long-term rules

    public static List<Insight> Evaluate(IReadOnlyList<SessionRecord> all)
    {
        var sessions = all.Where(s => !s.OnBattery).ToList();   // unplugged laptops run slower and cooler: not comparable
        var res = new List<Insight>();

        foreach (var (name, pick) in new (string, Func<SessionRecord, double?>)[] { ("CPU", s => s.CpuRpmPerPct), ("GPU", s => s.GpuRpmPerPct) })
        {
            var v = sessions.Select(pick).Where(x => x is not null).Select(x => x!.Value).ToList();
            if (v.Count < 5) continue;
            double baseline = Median(v.Take(v.Count - 2));
            double now = Median(v.TakeLast(2));
            double drop = 1 - now / baseline;
            if (drop >= 0.08)
                res.Add(new Insight($"fan-{name.ToLowerInvariant()}", "fan", "warn", $"{name} fan is spinning slower than it used to",
                    $"For the same fan command, the {name} fan now turns about {drop * 100:0}% slower than in earlier sessions " +
                    $"({baseline:0} \u2192 {now:0} RPM per 1% of speed). That can mean dust clogging the fan, a sticking or worn bearing, or a loose connector. " +
                    "Cleaning the vents is the first thing to try. (The laptop has no airflow sensor, so this is inferred, not measured.)"));
        }

        var cool = sessions.Where(s => s.CoolCpuTemp is not null).ToList();
        if (cool.Count >= 4)
        {
            var latest = cool.TakeLast(2).ToList();
            var older = cool.Take(cool.Count - 2).Where(o => latest.All(l =>
                Math.Abs(o.CoolCpuUtil!.Value - l.CoolCpuUtil!.Value) <= 15 && Math.Abs(o.CoolCpuClock!.Value - l.CoolCpuClock!.Value) <= 250)).ToList();
            if (older.Count >= 3)
            {
                double baseline = Median(older.Select(o => (double)o.CoolCpuTemp!.Value));
                double recent = latest.Average(l => l.CoolCpuTemp!.Value);
                if (recent >= baseline + 4)
                    res.Add(new Insight("cooling-trend", "cooling", "warn", "CPU is running hotter than it used to",
                        $"At the same load and with the fans flat out, the CPU now sits around {recent:0}\u00B0C versus {baseline:0}\u00B0C in earlier sessions. " +
                        "That pattern usually means dust in the heatsink fins or dried-out thermal paste. Blow the vents out with compressed air first; " +
                        "if that doesn't bring it back, a repaste is worth considering. (Inferred from temperatures - the laptop can't measure airflow directly.)"));
            }
        }
        return res;
    }
}
