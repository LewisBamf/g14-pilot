using System.Text.Json;
using G14Pilot.Control;
using G14Pilot.Sensors;

namespace G14Pilot.Gpu;

/// <summary>What Sonos has learned about how much graphics speed one game can spare.</summary>
public sealed class GpuGame
{
    public int CapMhz { get; set; }          // 0 = no cap
    public int NormalMhz { get; set; }       // typical clock without a cap
    public double NormalFps { get; set; }    // frame rate without a cap: the number a cap must not hurt
    public bool Settled { get; set; }        // the best cap has been found (or capping doesn't suit this game)
    public int Sessions { get; set; }
    public string Note { get; set; } = "";
}

public sealed class GpuData
{
    public bool Enabled { get; set; }        // off until switched on
    public Dictionary<string, GpuGame> Games { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>One session, boiled down.</summary>
public sealed record GpuStats(double Minutes, int CpuP90, int ClockMedian, int UtilP90, double Fps);
public sealed record GpuGameDto(string Game, int CapMhz, int NormalMhz, double NormalFps, bool Settled, string Note);
public sealed record GpuStatus(bool Enabled, bool Available, string? Problem, int CapMhz, List<GpuGameDto> Games);

/// <summary>
/// The CPU and GPU share the same heatpipes. In a game where the CPU is hot but the GPU is loafing (CS2, say), slowing the GPU a little
/// leaves more cooling for the CPU. Sonos only tries it where the frame rate is being measured, moves in 10% steps between sessions,
/// and goes back up the moment a step costs frames. The cap is set once at game start; during a game it is only ever lifted, never tightened.
/// </summary>
public sealed class GpuManager
{
    public const int FloorMhz = 900, HotC = 88, SpareUtil = 80, FullUtil = 92, MinMinutes = 8;
    public const double Step = 0.10, FpsLoss = 0.03;

    readonly IGpuLimiter _hw;
    readonly string _path;
    readonly Action<string, string>? _think;
    readonly object _lock = new();
    readonly GpuData _data = new();

    readonly List<int> _cpu = new(), _clock = new(), _util = new();
    string? _game;
    DateTime _start, _last, _fullSince;
    int _applied;
    bool _skip, _lifted;

    public GpuManager(IGpuLimiter hw, string dataDir, Action<string, string>? think)
    {
        _hw = hw; _think = think; _path = Path.Combine(dataDir, "gpu.json");
        try { if (File.Exists(_path)) _data = JsonSerializer.Deserialize<GpuData>(File.ReadAllText(_path), ControlConfig.Json) ?? new(); } catch { }
        _data.Games = new(_data.Games, StringComparer.OrdinalIgnoreCase);
    }

    void Save() { try { Disk.WriteAtomic(_path, JsonSerializer.Serialize(_data, ControlConfig.Json)); } catch { } }
    static string Pretty(string s) => s.Replace('_', ' ');

    public bool Enabled { get { lock (_lock) return _data.Enabled; } }
    public int CapMhz { get { lock (_lock) return _applied; } }

    public void SetEnabled(bool on)
    {
        lock (_lock) { _data.Enabled = on; Save(); if (!on) Lift(null); }
    }

    public void Reset(string? game)
    {
        lock (_lock) { if (string.IsNullOrEmpty(game)) _data.Games.Clear(); else _data.Games.Remove(game); Save(); }
    }

    void Lift(string? why)
    {
        if (_applied == 0) return;
        _hw.Restore(); _applied = 0;
        if (why is not null) _think?.Invoke("info", why);
    }

    public void Begin(string game, bool allowed, string? guard, DateTime now)
    {
        lock (_lock)
        {
            _cpu.Clear(); _clock.Clear(); _util.Clear();
            _game = game; _start = _last = now; _fullSince = DateTime.MinValue; _lifted = false;
            _skip = !allowed || guard is not null;
            if (_skip || !_data.Enabled || !_data.Games.TryGetValue(game, out var g) || g.CapMhz <= 0) return;
            if (_hw.Apply(g.CapMhz)) { _applied = g.CapMhz; _think?.Invoke("act", $"Holding the GPU at {g.CapMhz} MHz for {Pretty(game)} to leave more cooling for the CPU. Set once."); }
            else _think?.Invoke("warn", _hw.Problem ?? "Couldn't set the GPU clock cap.");
        }
    }

    public void Observe(Reading r)
    {
        lock (_lock)
        {
            if (_game is null) return;
            _last = r.Time;
            if ((r.Time - _start).TotalSeconds < 60) return;     // loading and warm-up
            if (r.CpuTempC > 0) _cpu.Add(r.CpuTempC);
            if (r.GpuUtilPct >= 30 && r.GpuClockMhz > 0) { _clock.Add(r.GpuClockMhz); _util.Add(r.GpuUtilPct); }

            // Fail-safe: the game suddenly needs the whole GPU, so give it back now instead of waiting for the session to end.
            if (_applied == 0) return;
            if (r.GpuUtilPct < 95) { _fullSince = DateTime.MinValue; return; }
            if (_fullSince == DateTime.MinValue) _fullSince = r.Time;
            else if ((r.Time - _fullSince).TotalSeconds >= 45) { _lifted = true; Lift("The game needs the whole GPU now, so I took the GPU cap off."); }
        }
    }

    /// <summary>This session can't be compared fairly (unplugged, paused): don't learn from it.</summary>
    public void SkipLearning() { lock (_lock) _skip = true; }

    public void SetGuard(string? guard) { if (guard is not null) lock (_lock) { _skip = true; Lift($"{guard}: the GPU cap was taken off."); } }

    public void End(double fps)
    {
        lock (_lock)
        {
            if (_game is not { } game) return;
            int cap = _applied;
            _game = null;
            Lift(null);
            if (_skip || !_data.Enabled || _hw.Problem is not null) return;
            if (!_data.Games.TryGetValue(game, out var g)) _data.Games[game] = g = new GpuGame();
            var s = new GpuStats((_last - _start).TotalMinutes, Pct(_cpu, .9), Pct(_clock, .5), Pct(_util, .9), fps);
            string note = Learn(g, s, cap, _lifted);
            Save();
            _think?.Invoke("info", $"{Pretty(game)} GPU: {note}");
        }
    }

    static int Pct(List<int> v, double p) => v.Count < 60 ? 0 : v.OrderBy(x => x).ElementAt((int)(p * (v.Count - 1)));
    static int Round15(double mhz) => (int)(mhz / 15) * 15;      // NVIDIA clocks move in 15 MHz steps

    /// <summary>Folds one finished session into the game's cap (pure, tested).</summary>
    public static string Learn(GpuGame g, GpuStats s, int cap, bool lifted)
    {
        g.Sessions++;
        if (s.Minutes < MinMinutes || s.ClockMedian == 0 || s.CpuP90 == 0) return g.Note = "Not enough play time to judge, so nothing changed.";
        if (s.Fps <= 0) return g.Note = "The frame rate wasn't measured, so the GPU is left alone.";

        if (lifted) { g.CapMhz = 0; g.Settled = true; return g.Note = "The game needed the full GPU, so it won't be capped again."; }

        if (cap == 0)
        {
            g.NormalFps = g.NormalFps > 0 ? (g.NormalFps + s.Fps) / 2 : s.Fps;
            g.NormalMhz = s.ClockMedian;
            if (g.Settled) return g.Note;
            if (s.CpuP90 < HotC) return g.Note = $"The CPU isn't short of cooling ({s.CpuP90}\u00B0C), so no cap is needed.";
            if (s.UtilP90 >= SpareUtil) return g.Note = $"The GPU is busy ({s.UtilP90}%), so it has nothing to spare.";
            g.CapMhz = Math.Max(FloorMhz, Round15(s.ClockMedian * (1 - Step)));
            return g.Note = $"The CPU is hot ({s.CpuP90}\u00B0C) while the GPU is only {s.UtilP90}% busy, so next time the GPU is held at {g.CapMhz} MHz.";
        }

        bool lostFrames = g.NormalFps > 0 && s.Fps < g.NormalFps * (1 - FpsLoss);
        if (lostFrames || s.UtilP90 >= FullUtil)
        {
            int back = Round15(cap + g.NormalMhz * Step);
            g.CapMhz = back >= g.NormalMhz * 0.97 ? 0 : back;
            g.Settled = true;
            string why = lostFrames ? $"{cap} MHz cost frames ({g.NormalFps:0} to {s.Fps:0} fps)" : $"{cap} MHz left the GPU flat out";
            return g.Note = g.CapMhz == 0 ? $"{why}, so this game runs without a cap." : $"{why}, so it goes back to {g.CapMhz} MHz and stays there.";
        }
        if (!g.Settled && s.CpuP90 >= HotC && s.UtilP90 < SpareUtil && cap > FloorMhz)
        {
            g.CapMhz = Math.Max(FloorMhz, Round15(cap - g.NormalMhz * Step));
            return g.Note = $"No frames lost at {cap} MHz and the CPU is still hot, so trying {g.CapMhz} MHz next time.";
        }
        g.Settled = true;
        return g.Note = $"No frames lost at {cap} MHz ({s.Fps:0} fps). Keeping it.";
    }

    public GpuStatus Status()
    {
        lock (_lock)
            return new GpuStatus(_data.Enabled, _hw.Problem is null, _hw.Problem, _applied,
                _data.Games.Select(x => new GpuGameDto(x.Key, x.Value.CapMhz, x.Value.NormalMhz, Math.Round(x.Value.NormalFps), x.Value.Settled, x.Value.Note)).ToList());
    }

    public void Release() { lock (_lock) { _hw.Restore(); _applied = 0; } }
}
