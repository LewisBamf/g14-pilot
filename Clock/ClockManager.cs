using System.Text.Json;
using G14Pilot.Control;
using G14Pilot.Sensors;

namespace G14Pilot.Clocks;

/// <summary>What Sonos has learned about one game's CPU clock behaviour.</summary>
public sealed class ClockGame
{
    /// <summary>Top clock to hold this game at (MHz). 0 = leave the CPU alone.</summary>
    public int CapMhz { get; set; }
    /// <summary>Highest cap that has been tried and was NOT steady, minus one step; 0 = none found yet.</summary>
    public int CeilingMhz { get; set; }
    /// <summary>The last change was an upward step (so a bad result means "go back", not "go further down").</summary>
    public bool Raised { get; set; }
    public int Clean { get; set; }
    public int Sessions { get; set; }
    public int LastMedian { get; set; }
    public int LastSwing { get; set; }
    public int LastTempP90 { get; set; }
    public int LastDips { get; set; }
    /// <summary>At the lowest cap the clock still swings while hot: that is a cooling problem, not a settings one.</summary>
    public bool CoolingLimited { get; set; }
    public string Note { get; set; } = "";
    public DateTime? LastPlayed { get; set; }
}

public sealed class ClockData
{
    /// <summary>The one on/off switch (Sonos page). On by default: it only ever acts on games it has seen swing.</summary>
    public bool Enabled { get; set; } = true;
    /// <summary>This CPU / driver didn't obey the cap, so clock management is off for good (until you reset it).</summary>
    public bool Ignored { get; set; }
    public string IgnoredWhy { get; set; } = "";
    public Dictionary<string, ClockGame> Games { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record ClockStatus(
    bool Enabled, bool Available, string? Problem, bool Ignored, string IgnoredWhy,
    string? Game, int CapMhz, string Phase,           // phase: off / waiting / watching / holding / blocked
    int Swing, int Loss, int Dips, bool Throttling, int NowMhz, int BestMhz,
    List<ClockGameDto> Games);

public sealed record ClockGameDto(string Game, int CapMhz, int Sessions, int LastMedian, int LastSwing, int LastTempP90, bool CoolingLimited, string Note);

/// <summary>
/// Sonos clock management. A CPU that boosts to 3800 MHz, overheats, falls to 1800 and climbs again gives a juddery game.
/// Sonos watches each session; when it sees that pattern while the CPU is hot, it remembers a steady clock that the cooling can hold
/// and caps the CPU there when that game starts (once, at load, never during the game). It then nudges the cap up or down a little each
/// session until the clock stops swinging at the highest speed it can hold. Nothing here uses a driver.
/// </summary>
public sealed class ClockManager : IDisposable
{
    public const int FloorMhz = 2600, MaxMhz = 4400, StepDown = 200, StepUp = 100;
    public const int SwingLimit = 600, HotC = 88, MinBusySamples = 120, CoolEnoughC = 86;

    readonly IClockLimiter _hw;
    readonly ClockWatch _watch;
    readonly string _path;
    readonly Action<string, string>? _think;
    readonly object _lock = new();
    ClockData _data = new();

    string? _game;
    int _applied;
    bool _guarded, _verified, _reapplied, _blocked, _active;
    DateTime _firstBusy = DateTime.MinValue;
    bool _battery, _skip;
    /// <summary>Top CPU clock while unplugged with battery mode on.</summary>
    public const int BatteryMhz = 2800;

    public ClockManager(IClockLimiter hw, ClockWatch watch, string dataDir, Action<string, string>? think)
    {
        _hw = hw; _watch = watch; _think = think;
        _path = Path.Combine(dataDir, "clock.json");
        try { if (File.Exists(_path)) _data = JsonSerializer.Deserialize<ClockData>(File.ReadAllText(_path), ControlConfig.Json) ?? new(); }
        catch { _data = new(); }
        _data.Games = new Dictionary<string, ClockGame>(_data.Games, StringComparer.OrdinalIgnoreCase);
        try { _hw.Recover(); } catch { }   // a cap left behind by a crash goes away at start-up
    }

    public bool Enabled { get { lock (_lock) return _data.Enabled; } }

    public void SetEnabled(bool on)
    {
        lock (_lock)
        {
            if (_data.Enabled == on) return;
            _data.Enabled = on; Save();
            if (!on && _applied > 0) { _hw.Restore(); _applied = 0; _think?.Invoke("info", "Clock management switched off: the CPU clock cap was taken off."); }
        }
    }

    void Save() { try { Disk.WriteAtomic(_path, JsonSerializer.Serialize(_data, ControlConfig.Json)); } catch { } }

    ClockGame Get(string game) { if (!_data.Games.TryGetValue(game, out var g)) _data.Games[game] = g = new ClockGame(); return g; }

    static string Pretty(string s) => s.Replace('_', ' ');

    // ------------------------------------------------------------------ session lifecycle

    /// <param name="allowed">False when the game's profile says hands off.</param>
    /// <param name="guardReason">Anti-cheat guard (Valorant): no cap while it runs.</param>
    public void Begin(string game, bool allowed, string? guardReason, DateTime now)
    {
        lock (_lock)
        {
            _game = game; _applied = 0; _verified = _reapplied = _blocked = false; _guarded = guardReason is not null; _active = true;
            _firstBusy = DateTime.MinValue;
            _skip = _battery;
            if (_battery || !Enabled) return;     // unplugged: battery mode is already holding the clock
            if (!_hw.Available || _data.Ignored) return;
            var g = Get(game);
            if (g.CapMhz <= 0) return;
            if (!allowed) { _blocked = true; _think?.Invoke("info", $"Clock management is skipped for {Pretty(game)} (hands-off profile)."); return; }
            if (_guarded) { _blocked = true; _think?.Invoke("info", $"Clock management is skipped while {guardReason}."); return; }

            if (_hw.Apply(g.CapMhz))
            {
                _applied = g.CapMhz;
                _think?.Invoke("act", $"Holding the CPU at {g.CapMhz} MHz for {Pretty(game)}: it was boosting then falling last time. Set once, no changes mid-game.");
            }
            else _think?.Invoke("warn", "Couldn't set the CPU clock cap" + (_hw.Problem is null ? "." : ": " + _hw.Problem));
        }
    }

    /// <summary>One reading. Checks (once) that the cap is really being obeyed.</summary>
    public void Observe(Reading r)
    {
        lock (_lock)
        {
            if (!_active || _applied <= 0 || _verified) return;
            if (r.CpuUtilPct >= ClockWatch.BusyUtil && _firstBusy == DateTime.MinValue) _firstBusy = r.Time;
            if (_firstBusy == DateTime.MinValue || (r.Time - _firstBusy).TotalSeconds < 90) return;

            var (over, total) = _watch.OverLimit(_applied, 250, 60);
            if (total < 30) return;                   // not enough busy time yet
            if (over < 0.5 * total) { _verified = true; return; }

            // The clock is well above the cap. Maybe the power plan was switched by something else: try once on the new plan.
            if (!_reapplied && _hw.SchemeChanged())
            {
                _reapplied = true;
                if (_hw.Apply(_applied)) { _think?.Invoke("info", "The Windows power plan was switched, so the clock cap was set again on the new plan."); return; }
            }
            _verified = true;
            _hw.Restore();
            _applied = 0;
            _data.Ignored = true;
            _data.IgnoredWhy = "The CPU kept running well above the cap, so this PC doesn't obey it.";
            Save();
            _think?.Invoke("warn", "The CPU ignored the clock cap, so clock management is switched off (nothing else is affected).");
        }
    }

    /// <summary>Game closed: put the CPU back to normal, then learn from the session.</summary>
    public void End(string game, DateTime now)
    {
        lock (_lock)
        {
            if (!_active) return;
            _active = false;
            bool wasCapped = _applied > 0;
            int cap = _applied;
            _applied = 0;
            if (!_battery) try { _hw.Restore(); } catch { }
            if (_skip || !Enabled || !_hw.Available || _data.Ignored || _blocked || _guarded) return;

            var s = _watch.Stats();
            var g = Get(game);
            string note = Learn(g, s, wasCapped ? cap : 0, game, out string thought, now);
            g.Note = note;
            g.LastPlayed = now;
            Save();
            if (thought.Length > 0) _think?.Invoke(g.CoolingLimited ? "warn" : "info", thought);
        }
    }

    /// <summary>The anti-cheat guard turned on mid-session: take the cap off straight away.</summary>
    public void SetGuard(string? reason)
    {
        lock (_lock)
        {
            if (reason is not null && !_guarded)
            {
                _guarded = true;
                if (_applied > 0)
                {
                    _hw.Restore(); _applied = 0;
                    _think?.Invoke("info", $"{reason}: the clock cap was taken off.");
                }
            }
            else if (reason is null) _guarded = false;
        }
    }

    /// <summary>This session can't be compared fairly (unplugged): don't learn from it.</summary>
    public void SkipLearning() { lock (_lock) _skip = true; }

    /// <summary>Battery mode on or off. The caller only switches it on between games; switching it off just gives speed back, so that's fine any time.</summary>
    public void SetBattery(bool on)
    {
        lock (_lock)
        {
            if (on == _battery || (on && (_active || !_hw.Available || _data.Ignored))) return;
            _battery = on ? _hw.Apply(BatteryMhz) : !_hw.Restore();
        }
    }

    /// <summary>App is closing: never leave a cap behind.</summary>
    public void Release() { lock (_lock) { try { _hw.Restore(); } catch { } _applied = 0; _battery = false; } }
    public void Dispose() => Release();

    // ------------------------------------------------------------------ learning

    static int Down100(int v) => v / 100 * 100;

    /// <summary>
    /// Folds one finished session into the game's clock settings. Returns the one-line note; <paramref name="thought"/> is what to show live.
    /// "Unsteady" = the busy clock swung by 600 MHz or more (10th to 90th percentile) while the CPU ran hot, or it dropped repeatedly while hot.
    /// </summary>
    public static string Learn(ClockGame g, ClockStats s, int cappedAt, string game, out string thought, DateTime now)
    {
        thought = "";
        string name = Pretty(game);
        g.Sessions++;
        if (s.BusySamples < MinBusySamples || s.Minutes < 4)
            return g.Note = "Not enough time with the CPU busy to judge its clocks, so nothing changed.";

        g.LastMedian = s.Median; g.LastSwing = s.Swing; g.LastTempP90 = s.TempP90; g.LastDips = s.Dips;
        bool hot = s.TempP90 >= HotC;
        bool unsteady = hot && (s.Swing >= SwingLimit || (s.Dips >= 4 && s.DipsPer10Min >= 2));
        g.CoolingLimited = false;

        if (cappedAt == 0)
        {
            if (!unsteady)
            {
                g.Clean++;
                thought = "";
                return $"Clocks were steady ({s.P10}\u2013{s.P90} MHz, CPU {s.TempP90}\u00B0C), so no cap is needed.";
            }
            int cap = Math.Clamp(Down100(s.Mean), FloorMhz, MaxMhz);   // the average clock: steady at that speed runs cooler than swinging around it
            g.CapMhz = cap; g.Clean = 0; g.Raised = false; g.CeilingMhz = 0;
            thought = $"{name}: the CPU boosted and fell back ({s.P10}\u2013{s.P90} MHz while at {s.TempP90}\u00B0C). Next time it will be held at {cap} MHz.";
            return $"CPU clock swung {s.P10}\u2013{s.P90} MHz while hot, so next time it will be held at {cap} MHz.";
        }

        // a capped session
        if (unsteady)
        {
            g.Clean = 0;
            if (g.Raised)
            {
                int back = Math.Max(FloorMhz, cappedAt - StepUp);
                g.CeilingMhz = back; g.CapMhz = back; g.Raised = false;
                thought = $"{name}: {cappedAt} MHz was too high (the clock started swinging again), so it goes back to {back} MHz and stays there.";
                return $"{cappedAt} MHz swung again, so back to {back} MHz.";
            }
            if (cappedAt > FloorMhz)
            {
                int next = Math.Max(FloorMhz, cappedAt - StepDown);
                g.CapMhz = next;
                thought = $"{name}: even held at {cappedAt} MHz the clock still swung ({s.P10}\u2013{s.P90} MHz at {s.TempP90}\u00B0C). Next time {next} MHz.";
                return $"Still swinging at {cappedAt} MHz, so next time {next} MHz.";
            }
            g.CoolingLimited = true;
            thought = $"{name}: even at the lowest cap ({FloorMhz} MHz) the CPU still swings while hot ({s.TempP90}\u00B0C). That points at cooling \u2014 dust in the heatsink or dried-out thermal paste \u2014 not at settings.";
            return $"Still swinging at the lowest cap ({FloorMhz} MHz): the cooling can't keep up (dust or thermal paste).";
        }

        // steady with the cap
        g.Clean++;
        g.Raised = false;
        bool binding = s.Median >= cappedAt - 120;
        int top = g.CeilingMhz > 0 ? g.CeilingMhz : MaxMhz;
        if (g.Clean >= 2 && binding && s.TempP90 <= CoolEnoughC && cappedAt + StepUp <= top)
        {
            g.CapMhz = cappedAt + StepUp; g.Clean = 0; g.Raised = true;
            thought = $"{name}: steady at {cappedAt} MHz and running cool ({s.TempP90}\u00B0C), so it tries {g.CapMhz} MHz next time.";
            return $"Steady and cool at {cappedAt} MHz, so trying {g.CapMhz} MHz next time.";
        }
        thought = $"{name}: steady at {cappedAt} MHz (CPU {s.TempP90}\u00B0C). Keeping it.";
        return $"Steady at {cappedAt} MHz ({s.TempP90}\u00B0C), so it stays there.";
    }

    // ------------------------------------------------------------------ status / settings

    public ClockStatus Status()
    {
        lock (_lock)
        {
            bool on = Enabled;
            string phase = !on ? "off" : _blocked || _guarded ? "blocked" : _applied > 0 ? "holding" : _active ? "watching" : "waiting";
            var st = _active ? _watch.Stats() : new ClockStats(0, 0, 0, 0, 0, 0, 0, 0, 0);
            var games = _data.Games.Where(x => x.Value.Sessions > 0 || x.Value.CapMhz > 0)
                .OrderByDescending(x => x.Value.LastPlayed ?? DateTime.MinValue)
                .Select(x => new ClockGameDto(x.Key, x.Value.CapMhz, x.Value.Sessions, x.Value.LastMedian, x.Value.LastSwing, x.Value.LastTempP90, x.Value.CoolingLimited, x.Value.Note))
                .ToList();
            return new ClockStatus(on, _hw.Available, _hw.Problem, _data.Ignored, _data.IgnoredWhy, _active ? _game : null, _applied, phase,
                st.Swing, (int)Math.Round(_watch.Loss * 100), _watch.RecentDips, _watch.Throttling, _watch.NowMhz, _watch.BestMhz, games);
        }
    }

    public void ResetGame(string game) { lock (_lock) { _data.Games.Remove(game); Save(); } }

    /// <summary>Forget everything, including a "this PC ignores the cap" verdict, and try again from scratch.</summary>
    public void ResetAll() { lock (_lock) { bool on = _data.Enabled; _data = new ClockData { Enabled = on }; Save(); } }
    public int CapFor(string game) { lock (_lock) return _data.Games.TryGetValue(game, out var g) ? g.CapMhz : 0; }
}
