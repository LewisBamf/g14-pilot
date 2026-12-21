using G14Pilot.Clocks;
using G14Pilot.Control;
using G14Pilot.Diagnosis;
using G14Pilot.Fans;
using G14Pilot.Games;
using G14Pilot.Sensors;
using G14Pilot.Web;

namespace G14Pilot.Service;

/// <summary>
/// Background loop: waits for a game (or a manual "monitor now"), reads sensors, logs and diagnoses.
/// READ-ONLY with respect to the hardware.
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
                        _control.BeginSession(_session.Game, Record);
                        try { Clock?.Begin(_session.Game, _control.ResolveProfile(_session.Game).AllowKernel, _guardNow, now); } catch { }
                        try { Fps?.Begin(Sonos is null ? new[] { _session.Game } : Sonos.ProcessNamesFor(_session.Game, _detector.Known()).ToList(), _guardNow); } catch { }
                        Sonos?.Begin(_session.Game, Sonos.ProcessNamesFor(_session.Game, _detector.Known()),
                            _control.ResolveProfile(_session.Game).AllowKernel, _control.Profiles, Record);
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
                    Sonos?.Tick(Record);
                    try
                    {
                        Fans?.Tick(reading.Time, true, reading.CpuTempC, reading.GpuTempC, reading.CpuFanRpm, reading.GpuFanRpm);
                        var (cp, gp) = Fans?.CommandedPct() ?? (-1, -1);
                        Insights?.Observe(reading, cp, gp, Fans?.Config.HeatSoakCpuC ?? 88, Fans?.Config.HeatSoakAdvice ?? true, reading.Time);
                        Clock?.Observe(reading);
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
        try { Fps?.Dispose(); } catch { }
        _control.Dispose();   // restores the normal CPU limits if anything is still changed
    }

    /// <summary>Caller holds _gate. Restores normal limits first so the restore is logged in the session.</summary>
    void EndSession()
    {
        if (_session is null) return;
        _control.OnSessionEnd(Record);
        Sonos?.End(Record);
        int cap = Clock?.Status().CapMhz ?? 0;
        try { Clock?.End(_session.Game, DateTime.Now); } catch { }   // takes the clock cap off, then learns from the session
        G14Pilot.Fps.FpsSnapshot? fps = null;
        try { fps = Fps?.End(); } catch { }
        if (fps is { Frames: > 1000 })
            Thoughts.Add("info", $"{Pretty(_session.Game)}: {fps.SessionAvgFps:0} fps average, 1% low {fps.SessionLow1Fps:0}, {fps.SessionStutters} stutters.");
        Insights?.EndSession(_session.Game, DateTime.Now, fps, cap);
        Thoughts.Add("info", $"{Pretty(_session.Game)} closed. Everything put back to normal.");
        _session.Dispose();
        _session = null;
    }

    public ControlService Control => _control;

    /// <summary>Fan curves (Silent / Normal / Gaming). Optional; set after construction.</summary>
    public FanManager? Fans { get; set; }
    public InsightEngine? Insights { get; set; }
    /// <summary>Holds a steady CPU clock in games that boost and fall. Optional; set after construction.</summary>
    public ClockManager? Clock { get; set; }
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

    public LiveDto Snapshot(int windowSec)
    {
        windowSec = Math.Clamp(windowSec, 30, 1200);
        lock (_gate)
        {
            var s = _session;
            if (s is null)
                return new LiveDto(false, null, null, null, 0, new SeriesDto(), new(), new(), _sensors.Describe(), new(), new(), _control.Status(), new(),
                    Fans?.Status(DateTime.Now, false), IdleReading(), ThoughtList(), InsightList(), SonosState(false), Clock?.Status(), Fps?.Snapshot());

            var rows = s.Recent(windowSec);
            double elapsed = s.Latest is { } l ? (l.Time - s.Start).TotalSeconds : 0;
            return new LiveDto(
                true, s.Id, s.Game, s.Start, Math.Round(elapsed),
                SeriesDto.From(rows, s.Start),
                s.Findings.Select(f => FindingDto.From(f, s.Start)).ToList(),
                s.Active.Select(f => FindingDto.From(f, s.Start)).ToList(),
                _sensors.Describe(),
                Dials.Build(s, _t),
                Advisor.From(s.Stats()).Select(x => new SuggestionDto(x.Severity, x.Title, x.Detail)).ToList(),
                _control.Status(),
                s.Actions.Select(a => new ActionDto(Math.Round((a.Time - s.Start).TotalSeconds, 1), a.Kind, a.FromW, a.ToW, a.Reason)).ToList(),
                Fans?.Status(DateTime.Now, true), IdleReading(), ThoughtList(), InsightList(), SonosState(true), Clock?.Status(), Fps?.Snapshot());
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

    List<InsightDto> InsightList() =>
        (Insights?.Current() ?? new()).Select(i => new InsightDto(i.Id, i.Kind, i.Severity, i.Title, i.Detail)).ToList();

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
