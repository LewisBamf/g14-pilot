using G14Pilot.Clocks;
using G14Pilot.Control;
using G14Pilot.Diagnosis;
using G14Pilot.Fans;
using G14Pilot.Games;
using G14Pilot.Sensors;
using G14Pilot.Web;

namespace G14Pilot.Service;

/// <summary>
/// Background loop: waits for a game (or a manual "monitor now"), reads sensors, logs and diagnoses, and tells the parts that
/// change things (power, clocks, fans, optimiser) when a game starts and ends.
/// </summary>
public sealed class PilotService
{
    readonly ISensorSource _sensors;
    readonly GameDetector _detector;
    readonly string _logDir;
    readonly Thresholds _t;
    readonly ControlService _control;
    readonly double _intervalSec;
    readonly bool _echo, _verbose;

    readonly object _gate = new();
    readonly object _sensorGate = new();   // the sensor source isn't thread-safe
    readonly AutoResetEvent _wake = new(false);
    GameSession? _session;
    DateTime _lastSeen, _nextDetect, _suppressUntil;
    string? _detected, _manual;
    bool _endNow;
    string? _guardNow;

    public PilotService(ISensorSource sensors, GameDetector detector, string logDir, Thresholds t,
                        double intervalSec, bool echo, bool verbose, ControlService control)
    {
        _control = control;
        _sensors = sensors; _detector = detector; _logDir = logDir; _t = t;
        _intervalSec = intervalSec; _echo = echo; _verbose = verbose;
    }

    public string? ActiveId { get { lock (_gate) return _session?.Id; } }

    public void Run(CancellationToken ct)
    {
        var waits = new WaitHandle[] { ct.WaitHandle, _wake };

        while (!ct.IsCancellationRequested)
        {
            var now = DateTime.Now;
            string? manual;
            lock (_gate)
            {
                manual = _manual;
                if (_endNow)
                {
                    _endNow = false;
                    EndSession();
                }
            }

            TickBattery();
            if (now >= _nextDetect)
            {
                _detected = now < _suppressUntil ? null : _detector.Detect();
                string? guard = KernelGuard.ActiveReason();   // Valorant running or Riot Client open: release the kernel driver
                string? gameGuard = KernelGuard.GameReason(); // Valorant itself: fans and clocks step aside too
                lock (_gate)
                {
                    _control.SetGuard(guard, _session is null ? null : Record);
                    Fans?.SetGuard(gameGuard, now);
                    _guardNow = gameGuard;
                    Clock?.SetGuard(gameGuard);
                    Gpu?.SetGuard(gameGuard);
                    try { Fps?.SetGuard(gameGuard); Fps?.Tick(); } catch { }
                    NoteGuard(guard);
                }
                _nextDetect = now.AddSeconds(3);
            }

            string? game = manual ?? _detected;
            lock (_gate)
            {
                if (game is not null)
                {
                    _lastSeen = now;
                    if (_session is null)
                    {
                        _session = new GameSession(_logDir, game, now, _t, _echo, _verbose, SafeSettings());
                        Thoughts.Add("info", $"{Pretty(_session.Game)} detected. Starting to watch it.", now);
                        Insights?.BeginSession(now);
                        Crash?.SessionStarted(_session.Game, now);
                        _report = null; _sessionOnBattery = _onBattery;
                        bool allowed = _control.ResolveProfile(_session.Game).AllowKernel;
                        var names = Sonos is null ? new[] { _session.Game } : Sonos.ProcessNamesFor(_session.Game, _detector.Known()).ToArray();
                        try { Hogs.Begin(names, _guardNow is null); } catch { }
                        _round = _onBattery || IsStock ? null : Prove?.Next(_session.Game);
                        bool sitOut = _round == false;       // a "without Sonos" round: watch and measure, change nothing
                        if (Fans is not null) Fans.SitOut = sitOut;
                        if (_round is { } on) Thoughts.Add("info", on ? "Prove it: this round is with Sonos." : "Prove it: this round is without Sonos, so I'm only measuring.", now);
                        if (!_onBattery && !sitOut) _control.BeginSession(_session.Game, Record);     // unplugged: the laptop's own battery limits apply, nothing to tune
                        try { Clock?.Begin(_session.Game, allowed, sitOut ? "this round is without Sonos" : _guardNow, now); } catch { }
                        try { Gpu?.Begin(_session.Game, allowed && !_onBattery && !sitOut, _guardNow, now); } catch { }
                        try { Fps?.Begin(names, _guardNow); } catch { }
                        if (!sitOut) Sonos?.Begin(_session.Game, names, allowed, _control.Profiles, Record);
                        if (_round is not null) { _control.SkipLearning(); Clock?.SkipLearning(); Gpu?.SkipLearning(); }
                    }
                }
                else if (_session is not null && (now - _lastSeen).TotalSeconds > 15)
                {
                    EndSession();
                }
            }

            if (_session is null)
            {
                _control.TickIdle();               // verifies the control path while nothing is running
                try { Fans?.Tick(DateTime.Now, false); } catch { }
                WaitHandle.WaitAny(waits, 5000);   // idle: don't touch the GPU while no game runs
                continue;
            }

            Reading reading;
            lock (_sensorGate) reading = _sensors.Read();
            LastCpuClock = reading.CpuClockMhz;
            lock (_gate)
            {
                if (_session is { } cur)
                {
                    int limit = _control.OnReading(reading, Record);
                    cur.Observe(reading with { CpuLimitW = limit });
                    if (_round != false) Sonos?.Tick(Record);
                    try { if (_guardNow is not null) Hogs.Stop(); else Hogs.Tick(reading.Time); } catch { }
                    try
                    {
                        Fans?.Tick(reading.Time, true, reading.CpuTempC, reading.GpuTempC, reading.CpuFanRpm, reading.GpuFanRpm);
                        var (cp, gp) = Fans?.CommandedPct() ?? (-1, -1);
                        Insights?.Observe(reading, cp, gp, Fans?.Config.HeatSoakCpuC ?? 88, Fans?.Config.HeatSoakAdvice ?? true, reading.Time);
                        Clock?.Observe(reading);
                        Gpu?.Observe(reading);
                    }
                    catch { /* fan/insight problems must never stop the logger */ }
                }
            }
            WaitHandle.WaitAny(waits, TimeSpan.FromSeconds(_intervalSec));
        }

        lock (_gate) EndSession();
        Sonos?.End(null);
        try { Fans?.Dispose(); } catch { }   // laptop's own fan curve goes back
        try { Clock?.Release(); } catch { }  // and no clock cap is left behind
        try { Gpu?.Release(); } catch { }
        try { Fps?.Dispose(); } catch { }
        try { Lid?.Dispose(); } catch { }
        try { Laptop?.Dispose(); } catch { }
        _control.Dispose();   // restores the normal CPU limits if anything is still changed
    }

    /// <summary>Caller holds _gate. Restores normal limits first so the restore is logged in the session.</summary>
    void EndSession()
    {
        if (_session is null) return;
        int powerW = _control.Status().LimitW, gpuCap = Gpu?.CapMhz ?? 0;
        _control.OnSessionEnd(Record);
        Crash?.SessionEnded();
        Sonos?.End(Record);
        int cap = Clock?.Status().CapMhz ?? 0;
        try { Clock?.End(_session.Game, DateTime.Now); } catch { }   // takes the clock cap off, then learns from the session
        G14Pilot.Fps.FpsSnapshot? fps = null;
        try { fps = Fps?.End(); } catch { }
        if (fps is { Frames: > 1000 })
            Thoughts.Add("info", $"{Pretty(_session.Game)}: {fps.SessionAvgFps:0} fps average, 1% low {fps.SessionLow1Fps:0}, {fps.SessionStutters} stutters.");
        try { Gpu?.End(fps is { Frames: > 1000 } ? fps.SessionAvgFps : 0); } catch { }
        var rec = Insights?.EndSession(_session.Game, DateTime.Now, fps, r =>
        {
            r.OnBattery = _sessionOnBattery;
            if (cap > 0) r.ClockCapMhz = cap;
            if (gpuCap > 0) r.GpuCapMhz = gpuCap;
            if (powerW > 0) r.PowerW = powerW;
            r.FanMode = _round == false ? "off" : Fans?.Config.Mode;
            if (Hogs.End(Environment.ProcessorCount) is { Count: > 0 } hogs) r.Hogs = hogs;
        });
        if (Fans is not null) Fans.SitOut = false;
        if (_round is { } wasOn && Prove?.Finish(wasOn, rec) is { Length: > 0 } said) Thoughts.Add("info", said);
        _round = null;
        if (rec is not null) { _report = ReportCard.Build(rec, Insights!.History); _reportAt = DateTime.Now; }
        Thoughts.Add("info", $"{Pretty(_session.Game)} closed. Everything put back to normal.");
        _session.Dispose();
        _session = null;
    }

    public ControlService Control => _control;

    /// <summary>With-and-without test. Optional; set after construction.</summary>
    public ProveTest? Prove { get; set; }
    public HogWatch Hogs { get; } = new();
    bool? _round;       // this session is a Prove it round: with Sonos (true) or without (false)

    /// <summary>Why Prove it can't start for a game, or null.</summary>
    public string? ProveBlocked(string game)
    {
        lock (_gate)
        {
            if (_session is not null) return "Close the game first, so the first round starts clean.";
            if (IsStock) return "Sonos is off. Turn it on first.";
            if (Fps is null || Fps.Snapshot() is { State: "off" or "unavailable" }) return "Frame rate capture is off, and that’s what this test compares. Turn it on from Home.";
            if (game.Equals("Valorant", StringComparison.OrdinalIgnoreCase)) return "Valorant can’t be tested, because G14 Pilot keeps its hands off while it runs.";
            bool any = Fans?.Config.Mode is { } m && m != "off" || Clock is { Enabled: true } || Gpu is { Enabled: true } || _control.Status().Config.Mode == ControlMode.Live || Sonos is { Config.Enabled: true };
            return any ? null : "Nothing is switched on for Sonos to prove. Turn on fans or tuning first.";
        }
    }

    // the laptop itself

    public G14Pilot.Laptop.LaptopManager? Laptop { get; set; }
    public G14Pilot.Laptop.LidManager? Lid { get; set; }
    public G14Pilot.Laptop.DriverCheck? Drivers { get; set; }
    public void HoldGpu(bool hold) { if (!hold) { try { Gpu?.Release(); } catch { } } lock (_sensorGate) _sensors.HoldGpu(hold); }

    // battery mode

    bool _onBattery, _sessionOnBattery;
    int _batteryPct = -1;

    /// <summary>
    /// Unplugged: quieter fans and a lower CPU ceiling, but only ever switched on between games.
    /// Plugging back in only gives speed back, so that happens straight away.
    /// </summary>
    void TickBattery()
    {
        var (unplugged, pct) = PowerSource.Read();
        try { Laptop?.Tick(unplugged, pct); Lid?.SetBattery(unplugged); } catch { }
        lock (_gate)
        {
            _batteryPct = pct;
            if (unplugged && _session is not null && !_sessionOnBattery)
            {
                _sessionOnBattery = true;      // half the session was unplugged: don't let anything learn from it
                _control.SkipLearning(); Clock?.SkipLearning(); Gpu?.SkipLearning();
            }
            bool want = unplugged && Battery is { Enabled: true };
            if (want == _onBattery || (want && _session is not null)) return;
            _onBattery = want;
            if (Fans is not null) Fans.OnBattery = want;
            Clock?.SetBattery(want);
            Thoughts.Add(want ? "act" : "info", want ? "Running on battery, so I'm keeping things quiet and cool." : "Plugged in again. Full speed is back.");
        }
    }

    public BatteryStatus? BatteryNow() => Battery is null ? null : new(Battery.Enabled, PowerSource.Read().OnBattery, _batteryPct, _onBattery);

    // report card

    ReportDto? _report;
    DateTime _reportAt;
    public void DismissReport() { lock (_gate) _report = null; }

    /// <summary>The latest report card for every game played, newest first.</summary>
    public List<ReportDto> Reports()
    {
        var h = Insights?.History ?? Array.Empty<SessionRecord>();
        return h.GroupBy(x => x.Game, StringComparer.OrdinalIgnoreCase).Select(g => ReportCard.Build(g.Last(), h)).OrderByDescending(r => r.Date).ToList();
    }

    // back to stock

    /// <summary>What was switched on before "Back to stock", so it can all be switched on again with one click.</summary>
    sealed class StockMemory { public string FanMode { get; set; } = "off"; public bool Power { get; set; } public bool Clock { get; set; } public bool Gpu { get; set; } public bool Optimiser { get; set; } public bool Battery { get; set; } }
    public string? StockPath { get; set; }
    public bool IsStock => StockPath is not null && File.Exists(StockPath);

    /// <summary>The panic button: everything G14 Pilot changes goes back to how the laptop came, and stays that way until <see cref="LeaveStock"/>.</summary>
    public (bool Ok, string Message) BackToStock()
    {
        lock (_gate)
        {
            if (StockPath is not null && !IsStock)
            {
                var m = new StockMemory
                {
                    FanMode = Fans?.Config.Mode ?? "off", Power = _control.Status().Config.Mode == ControlMode.Live, Clock = Clock?.Enabled ?? false,
                    Gpu = Gpu?.Enabled ?? false, Optimiser = Sonos?.Config.Enabled ?? false, Battery = Battery?.Enabled ?? false,
                };
                try { Disk.WriteAtomic(StockPath, System.Text.Json.JsonSerializer.Serialize(m, ControlConfig.Json)); } catch { }
            }
            // Each step stands alone: one failing must not stop the rest.
            bool ok = true;
            void Step(Action a) { try { a(); } catch { ok = false; } }
            Step(() => { if (!_control.KillSwitch().ok) ok = false; });
            Step(() => Clock?.SetEnabled(false));
            Step(() => Gpu?.SetEnabled(false));
            Step(() => Fans?.SetMode("off", DateTime.Now));
            Step(() => { Sonos?.End(Record); SetOptimiser(false); });
            Step(() => { Battery?.SetEnabled(false); _onBattery = false; if (Fans is not null) Fans.OnBattery = false; Clock?.SetBattery(false); });
            string msg = ok ? "Everything is back to stock. Sonos stays off until you switch it back on."
                            : "Most things are back to stock, but one setting couldn't be confirmed. Restart the laptop to be sure.";
            Thoughts.Add(ok ? "act" : "warn", msg);
            return (ok, msg);
        }
    }

    public (bool Ok, string Message) LeaveStock()
    {
        lock (_gate)
        {
            if (!IsStock) return (true, "Nothing to switch back on.");
            StockMemory? m = null;
            try { m = System.Text.Json.JsonSerializer.Deserialize<StockMemory>(File.ReadAllText(StockPath!), ControlConfig.Json); } catch { }
            try { File.Delete(StockPath!); } catch { }
            if (m is null) return (false, "Couldn't read what was on before, so switch on what you want from the main screen.");
            Fans?.SetMode(m.FanMode, DateTime.Now);
            Clock?.SetEnabled(m.Clock);
            Gpu?.SetEnabled(m.Gpu);
            Battery?.SetEnabled(m.Battery);
            if (m.Optimiser) SetOptimiser(true);
            string extra = "";
            if (m.Power)
            {
                var cfg = System.Text.Json.JsonSerializer.Deserialize<ControlConfig>(System.Text.Json.JsonSerializer.Serialize(_control.Status().Config, ControlConfig.Json), ControlConfig.Json)!;
                cfg.Mode = ControlMode.Live;
                if (!_control.Update(cfg).ok) extra = " Power tuning needs its self-test again (Sonos page).";
            }
            Thoughts.Add("act", "Sonos is back on, with the settings you had before.");
            return (true, "Sonos is back on." + extra);
        }
    }

    void SetOptimiser(bool on)
    {
        if (Sonos is null || Sonos.Config.Enabled == on) return;
        var cfg = System.Text.Json.JsonSerializer.Deserialize<G14Pilot.Optimiser.OptimiserConfig>(System.Text.Json.JsonSerializer.Serialize(Sonos.Config, ControlConfig.Json), ControlConfig.Json)!;
        cfg.Enabled = on;
        Sonos.Update(cfg);
    }

    /// <summary>Fan curves (Silent / Normal / Gaming). Optional; set after construction.</summary>
    public FanManager? Fans { get; set; }
    public InsightEngine? Insights { get; set; }
    /// <summary>Holds a steady CPU clock in games that boost and fall. Optional; set after construction.</summary>
    public ClockManager? Clock { get; set; }
    /// <summary>GPU clock cap for games where only the CPU is hot. Optional; set after construction.</summary>
    public G14Pilot.Gpu.GpuManager? Gpu { get; set; }
    public PowerSource? Battery { get; set; }
    public CrashWatch? Crash { get; set; }
    public Updater? Updates { get; set; }
    /// <summary>Frame-rate capture (PresentMon). Optional; set after construction.</summary>
    public G14Pilot.Fps.FpsMonitor? Fps { get; set; }
    /// <summary>Latest CPU clock read (for the simulated frame source).</summary>
    public int LastCpuClock { get; private set; }
    public SonosThoughts Thoughts { get; set; } = new();

    string? _lastGuard;
    /// <summary>Caller holds _gate. Tells the thinking box when the Riot Client / Valorant guard switches on or off.</summary>
    void NoteGuard(string? guard)
    {
        if (guard == _lastGuard) return;
        if (guard is not null) Thoughts.Add("info", guard[0] == 't' ? "The Riot Client is open, so I'm keeping my hands off the kernel driver until it closes." : guard + ", so I'm keeping my hands off the kernel driver.");
        else if (_lastGuard is not null) Thoughts.Add("info", "Riot / Valorant closed. Driver access is allowed again.");
        _lastGuard = guard;
    }

    /// <summary>Caller holds _gate. Logs an action in the session and tells the "thinking" box about it.</summary>
    void Record(ControlAction a)
    {
        _session?.RecordAction(a);
        string kind = a.Kind switch { "warning" => "warn", "info" => "info", _ => "act" };
        if (!string.IsNullOrWhiteSpace(a.Reason)) Thoughts.Add(kind, a.Reason);
    }

    static string Pretty(string label) => label.Replace('_', ' ');

    /// <summary>The Sonos optimiser (background-app priority etc.). Optional; set after construction.</summary>
    public G14Pilot.Optimiser.OptimiserService? Sonos { get; set; }
    public GameDetector Detector => _detector;

    /// <summary>Raised when a game is added from the dashboard so the caller can persist it.</summary>
    public Action<string, string>? OnGameAdded { get; set; }

    public void AddGame(string process, string label)
    {
        _detector.Add(process, label);
        OnGameAdded?.Invoke(process, label);
    }

    public void StartManual(string label)
    {
        lock (_gate) { _manual = SessionNameOrDefault(label); _suppressUntil = DateTime.MinValue; }
        _nextDetect = DateTime.MinValue;
        _wake.Set();
    }

    public void StopMonitoring()
    {
        lock (_gate)
        {
            _manual = null;
            _endNow = true;
            _suppressUntil = DateTime.Now.AddSeconds(60); // so a still-running game doesn't instantly restart it
        }
        _wake.Set();
    }

    static string SessionNameOrDefault(string label) =>
        string.IsNullOrWhiteSpace(label) ? "Manual" : label.Trim();

    /// <summary>Everything the dashboard shows. <paramref name="lite"/> leaves out what only the Live details page needs (that page is the expensive one).</summary>
    public LiveDto Snapshot(int windowSec, bool lite = false)
    {
        windowSec = Math.Clamp(windowSec, 30, 1200);
        lock (_gate)
        {
            var s = _session;
            var dto = new LiveDto
            {
                Running = s is not null, Control = _control.Status(), Fans = Fans?.Status(DateTime.Now, s is not null), Idle = IdleReading(),
                Thoughts = ThoughtList(), Insights = InsightList(), SonosState = SonosState(s is not null), Clock = Clock?.Status(), Fps = Fps?.Snapshot(),
                Gpu = Gpu?.Status(), Battery = BatteryNow(), Stock = IsStock, Update = Updates?.Status(),
                Report = s is null && _report is not null && DateTime.Now - _reportAt < TimeSpan.FromMinutes(30) ? _report : null,
                Sensors = lite ? "" : _sensors.Describe(),
            };
            if (s is null) return dto;
            var rows = s.Recent(windowSec);
            dto = dto with
            {
                SessionId = s.Id, Game = s.Game, Start = s.Start,
                ElapsedSec = s.Latest is { } l ? Math.Round((l.Time - s.Start).TotalSeconds) : 0,
                Series = lite ? SeriesDto.Lite(rows, s.Start) : SeriesDto.From(rows, s.Start),
            };
            if (lite) return dto;
            return dto with
            {
                Findings = s.Findings.Select(f => FindingDto.From(f, s.Start)).ToList(),
                Active = s.Active.Select(f => FindingDto.From(f, s.Start)).ToList(),
                Dials = Dials.Build(s, _t),
                Suggestions = Advisor.From(s.Stats()).Select(x => new SuggestionDto(x.Severity, x.Title, x.Detail)).ToList(),
                Actions = s.Actions.Select(a => new ActionDto(Math.Round((a.Time - s.Start).TotalSeconds, 1), a.Kind, a.FromW, a.ToW, a.Reason)).ToList(),
            };
        }
    }

    IdleDto? IdleReading()
    {
        if (Fans is null || !Fans.Available) return null;
        var (c, g, cr, gr) = Fans.LastSeen();
        return new IdleDto(c, g, cr, gr);
    }

    List<ThoughtDto> ThoughtList() =>
        Thoughts.Recent(14).Select(t => new ThoughtDto(t.Time.ToString("HH:mm:ss"), t.Kind, t.Text)).ToList();

    List<InsightDto> InsightList()
    {
        var list = (Insights?.Current() ?? new()).Select(i => new InsightDto(i.Id, i.Kind, i.Severity, i.Title, i.Detail)).ToList();
        if (Crash?.Latest is { Dismissed: false } c) list.Insert(0, new InsightDto("crash", "crash", "warn", "The PC went down mid-game", c.What + " " + c.Done));
        return list;
    }

    /// <summary>waiting / watching / acting / warn: drives the glow colour of the "thinking" box.</summary>
    string SonosState(bool inSession)
    {
        var last = Thoughts.Recent(1).FirstOrDefault();
        if (last is not null)
        {
            double age = (DateTime.Now - last.Time).TotalSeconds;
            if (last.Kind == "warn" && age < 120) return "warn";
            if (last.Kind == "act" && age < 15) return "acting";
        }
        return inSession ? "watching" : "waiting";
    }

    IReadOnlyList<SettingValue> SafeSettings()
    {
        try { lock (_sensorGate) return _sensors.ReadSettings(); }
        catch { return Array.Empty<SettingValue>(); }
    }

    /// <summary>Current firmware settings as the ASUS driver reports them (read-only).</summary>
    public List<SettingDto> SettingsSnapshot() =>
        SafeSettings().Select(x => new SettingDto(x.Name, x.Id, x.Raw, x.Supported)).ToList();

    /// <summary>Writes two fake sessions into the log folder (a 25-minute heat-soak and a short Rocket League style one).</summary>
    public string GenerateDemo()
    {
        string id = Demo("Demo", "heatsoak", DateTime.Now.AddMinutes(-27));
        Demo("Demo_RL", "rocketleague", DateTime.Now.AddMinutes(-5));
        return id;
    }

    string Demo(string name, string scenario, DateTime start)
    {
        using var sim = new SimulatedSensors(start, scenario);
        using var session = new GameSession(_logDir, name, start, _t, echo: false, settings: sim.ReadSettings());
        for (int i = 0; i < sim.Duration; i++) session.Observe(sim.Read());
        return session.Id;
    }
}
