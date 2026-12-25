using System.Diagnostics;
using System.Text.Json;
using G14Pilot.Control;

namespace G14Pilot.Fans;

public sealed record FanStatus(
    string Mode,            // what you chose: off / auto / silent / normal / gaming
    string Applied,         // what is in force: firmware / silent / normal / gaming
    string Why,             // one line: why that one
    bool Available,
    string? Problem,
    bool Tripped,
    string? TripReason,
    int HoldLeftSec,
    bool Verified,          // we could read our curve back from the laptop
    int CpuRpm, int GpuRpm,
    int CpuPct, int GpuPct, // what the curve currently asks for (-1 = laptop's own curve)
    FanCurve? FirmwareCpu, FanCurve? FirmwareGpu,
    bool Paused,
    List<string> Warnings,
    int CpuTemp = -1, int GpuTemp = -1,
    int PerfMode = -1, int PeakCpuRpm = 0, int PeakGpuRpm = 0);

/// <summary>
/// Applies the fan curves safely: every curve goes through <see cref="FanSafety"/>, what's applied is on disk before the laptop is touched,
/// and a watchdog hands the fans back if it gets too hot or they don't answer.
/// </summary>
public sealed class FanManager : IDisposable
{
    readonly IFanHardware _hw;
    readonly string _dir;
    readonly object _lock = new();
    FanConfig _cfg;

    string _applied = "firmware";
    string _why = "Fan control is off, so the laptop uses its own curve.";
    DateTime _appliedAt = DateTime.MinValue;
    DateTime _tripUntil = DateTime.MinValue, _failUntil = DateTime.MinValue, _nextModeCheck, _nextReadback, _nextGHelper;
    string? _tripReason;
    string? _guard;
    bool _verified, _wasTripped;
    int _modeAtApply = -1;
    readonly List<DateTime> _reapplies = new();
    DateTime? _extremeSince, _noRespSince, _slowSince;
    bool _slow;
    FanCurve? _fwCpu, _fwGpu;
    int _cpuRpm = -1, _gpuRpm = -1, _cpuT = -1, _gpuT = -1, _origPerf = -1, _peakCpu, _peakGpu, _perfNow = -1;
    bool _ghelper;
    string? _problem;

    /// <summary>(kind, text): shown in Sonos's "thinking" box. Kinds: info, act, warn.</summary>
    public Action<string, string>? Think { get; set; }
    /// <summary>A popup message for the user (tray balloon).</summary>
    public Action<string, string>? Notify { get; set; }

    string StatePath => Path.Combine(_dir, "fan-state.json");

    public FanManager(IFanHardware hw, string dataDir, FanConfig? cfg = null, Action<string, string>? think = null)
    {
        _hw = hw; _dir = dataDir; Think = think;
        _cfg = (cfg ?? FanConfig.Load(dataDir)).Normalised();
        Recover();
    }

    /// <summary>Battery mode is active: Auto prefers Silent while no game runs.</summary>
    public bool OnBattery { get; set; }
    /// <summary>A "without Sonos" round of Prove it: the laptop's own curve, whatever mode is picked.</summary>
    public bool SitOut { get; set; }
    public FanConfig Config { get { lock (_lock) return _cfg; } }
    public bool Available => _hw.Available;

    /// <summary>A previous run died with a custom curve applied: put the laptop's own curve back before anything else.</summary>
    void Recover()
    {
        try
        {
            if (!File.Exists(StatePath)) return;
            int orig = -1;
            try { orig = JsonDocument.Parse(File.ReadAllText(StatePath)).RootElement.GetProperty("origPerf").GetInt32(); } catch { }
            bool ok = orig >= 0 ? _hw.SetPerfMode(orig) : _hw.ResetToFirmware();
            if (ok) File.Delete(StatePath);
            Say("warn", ok ? "The last run ended with a custom fan curve still applied, so I put the laptop's own curve back." :
                             "The last run ended with a custom fan curve applied and I couldn't put it back yet. Will retry.");
        }
        catch { }
    }

    void Say(string kind, string text) => Think?.Invoke(kind, text);

    // settings

    public void SetMode(string mode, DateTime now)
    {
        lock (_lock)
        {
            if (!FanConfig.Modes.Contains(mode)) return;
            _cfg.Mode = mode; _cfg.Save(_dir);
            if (mode == "off") { Apply("firmware", now, "You turned fan control off."); }
            else { _tripUntil = DateTime.MinValue; _failUntil = DateTime.MinValue; _tripReason = null; _reapplies.Clear(); }
            Say("info", mode == "off" ? "Fan control off: the laptop's own curve is back in charge."
                                       : $"Fan mode set to {mode}.");
        }
    }

    /// <summary>Saves edited curves/schedule. Everything is re-checked by the safety rules; returns what had to change.</summary>
    public List<string> Update(FanConfig edited, DateTime now)
    {
        lock (_lock)
        {
            var changes = new List<string>();
            foreach (var (name, p) in new[] { ("silent", edited.Silent), ("normal", edited.Normal), ("gaming", edited.Gaming) })
            {
                if (p?.Cpu is null || p.Gpu is null) continue;
                var (c, a) = FanSafety.Sanitise(p.Cpu); var (g, b) = FanSafety.Sanitise(p.Gpu);
                a.AddRange(b);
                foreach (var x in a.Distinct()) changes.Add($"{name}: {x}");
                switch (name)
                {
                    case "silent": _cfg.Silent = new FanPreset(c, g); break;
                    case "normal": _cfg.Normal = new FanPreset(c, g); break;
                    default: _cfg.Gaming = new FanPreset(c, g); break;
                }
            }
            bool perfChanged = _cfg.PerfMode != edited.PerfMode;
            _cfg.PerfMode = edited.PerfMode;
            _cfg.AutoSilentSchedule = edited.AutoSilentSchedule;
            _cfg.SilentFromHour = edited.SilentFromHour; _cfg.SilentToHour = edited.SilentToHour;
            _cfg.HeatSoakAdvice = edited.HeatSoakAdvice; _cfg.HeatSoakCpuC = edited.HeatSoakCpuC;
            _cfg.Normalised(); _cfg.Save(_dir);
            if (_applied != "firmware")
            {
                if (perfChanged && _cfg.PerfMode == "keep" && _origPerf >= 0) { _hw.SetPerfMode(_origPerf); _origPerf = -1; }
                _appliedAt = DateTime.MinValue; Apply(_applied, now, "Settings changed.");   // use the new points now
            }
            return changes;
        }
    }

    public void ResetPresets(DateTime now)
    {
        lock (_lock)
        {
            _cfg.Silent = Defaults.Silent; _cfg.Normal = Defaults.Normal; _cfg.Gaming = Defaults.Gaming;
            _cfg.Save(_dir);
            if (_applied != "firmware") Apply(_applied, now, "Presets reset to the built-in curves.");
        }
    }

    /// <summary>Clears a watchdog hold so custom curves are tried again straight away.</summary>
    public void ClearTrip()
    {
        lock (_lock) { _tripUntil = DateTime.MinValue; _tripReason = null; _reapplies.Clear(); _failUntil = DateTime.MinValue; }
    }

    /// <summary>Called with the anti-cheat reason (Valorant) or null. Gaming is applied once, then the driver is left alone.</summary>
    public void SetGuard(string? reason, DateTime now)
    {
        lock (_lock)
        {
            if (reason is not null && _guard is null)
            {
                _guard = reason;
                if (_cfg.Mode is "auto" or "gaming" && _applied != "gaming" && now >= _tripUntil)
                { Apply("gaming", now, $"{reason}: setting Gaming fans once, then leaving the driver alone."); }
                Say("info", $"{reason}: fan control paused (not touching the driver).");
            }
            else if (reason is null && _guard is not null)
            {
                _guard = null;
                Say("info", "Anti-cheat game closed: fan control resumed.");
            }
        }
    }

    // the loop

    public static bool InSilentWindow(FanConfig c, DateTime now)
    {
        if (!c.AutoSilentSchedule || c.SilentFromHour == c.SilentToHour) return false;
        int h = now.Hour;
        return c.SilentFromHour < c.SilentToHour ? h >= c.SilentFromHour && h < c.SilentToHour
                                                  : h >= c.SilentFromHour || h < c.SilentToHour;
    }

    (string Name, string Why) Desired(DateTime now, bool game)
    {
        if (SitOut && _cfg.Mode != "off") return ("firmware", "Prove it: this round is without Sonos.");
        switch (_cfg.Mode)
        {
            case "silent": return ("silent", "You picked Silent.");
            case "normal": return ("normal", "You picked Normal.");
            case "gaming": return ("gaming", "You picked Gaming.");
            case "auto":
                if (game) return ("gaming", "A game is running, so maximum cooling.");
                if (OnBattery) return ("silent", "Running on battery, so keeping it quiet.");
                if (InSilentWindow(_cfg, now)) return ("silent", $"It's between {_cfg.SilentFromHour:00}:00 and {_cfg.SilentToHour:00}:00 and no game is running, so keeping it quiet.");
                return ("normal", "No game running, so the everyday curve.");
            default: return ("firmware", "Fan control is off, so the laptop uses its own curve.");
        }
    }

    /// <summary>Call every second during a game, every few seconds otherwise. Pass -1 for readings you don't have.</summary>
    public void Tick(DateTime now, bool game, int cpuTemp = -1, int gpuTemp = -1, int cpuRpm = -1, int gpuRpm = -1)
    {
        lock (_lock)
        {
            if (!_hw.Available) { _problem = _hw.Problem; return; }
            _problem = null;
            if (_guard is not null) return;     // Valorant & co: hands off

            if (cpuTemp <= 0) cpuTemp = _hw.ReadCpuTemp();
            if (gpuTemp <= 0) gpuTemp = _hw.ReadGpuTemp();
            if (cpuRpm < 0) cpuRpm = _hw.ReadRpm(Fan.Cpu);
            if (gpuRpm < 0) gpuRpm = _hw.ReadRpm(Fan.Gpu);
            _cpuRpm = cpuRpm; _gpuRpm = gpuRpm; _cpuT = cpuTemp; _gpuT = gpuTemp;
            if (cpuRpm > _peakCpu) _peakCpu = cpuRpm;
            if (gpuRpm > _peakGpu) _peakGpu = gpuRpm;

            if (now >= _nextGHelper)
            {
                _nextGHelper = now.AddSeconds(30);
                _ghelper = Service.ProcessList.IsRunning("GHelper");
            }

            // watchdog hold
            if (now < _tripUntil)
            {
                if (_applied != "firmware") Apply("firmware", now, _tripReason ?? "Watchdog");
                return;
            }
            if (_wasTripped)
            {
                _wasTripped = false; _tripReason = null;
                Say("info", "Watchdog hold over. Trying the custom fan curve again.");
            }

            var (want, why) = Desired(now, game);
            if (want != _applied && now >= _failUntil)
            {
                bool dwell = want == "gaming" || _applied == "firmware" || want == "firmware" || (now - _appliedAt).TotalSeconds >= 30;
                if (dwell) Apply(want, now, why);
            }
            else if (want == _applied) _why = why;

            if (_applied == "firmware") { _extremeSince = null; _noRespSince = null; return; }

            Watchdog(now, cpuTemp, gpuTemp, cpuRpm, gpuRpm);
            if (_tripUntil > now) return;
            CheckFollowing(now);

            // something else (Fn+F5, G-Helper) changed the laptop's mode -> it throws our curves away
            if (now >= _nextModeCheck)
            {
                _nextModeCheck = now.AddSeconds(5);
                int m = _hw.ReadPerfMode();
                _perfNow = m;
                if (m >= 0 && _modeAtApply >= 0 && m != _modeAtApply)
                {
                    Say("info", "The laptop's performance mode changed, which resets the fan curve. Putting mine back.");
                    Reapply(now);
                    if (_tripUntil > now) return;
                }
            }

            if (_verified && now >= _nextReadback)
            {
                _nextReadback = now.AddSeconds(60);
                var mine = _cfg.Preset(_applied).Cpu;
                var theirs = _hw.ReadCurve(Fan.Cpu, _hw.ReadPerfMode());
                if (theirs is not null && !theirs.SameAs(FanSafety.Sanitise(mine).Curve))
                {
                    Say("warn", "Something changed the fan curve behind my back. Putting mine back.");
                    Reapply(now);
                }
            }
        }
    }

    void Watchdog(DateTime now, int cpu, int gpu, int cpuRpm, int gpuRpm)
    {
        bool extreme = cpu >= 98 || gpu >= 92;
        _extremeSince = extreme ? _extremeSince ?? now : null;
        if (_extremeSince is { } e && (now - e).TotalSeconds >= 5)
        {
            Trip(now, $"Temperature hit {Math.Max(cpu, gpu)}\u00B0C on a custom fan curve.");
            return;
        }

        bool hot = cpu >= 80 || gpu >= 75;
        bool stalled = cpuRpm >= 0 && gpuRpm >= 0 && Math.Max(cpuRpm, gpuRpm) < 1500;
        _noRespSince = hot && stalled ? _noRespSince ?? now : null;
        if (_noRespSince is { } n && (now - n).TotalSeconds >= 10)
            Trip(now, $"It's {Math.Max(cpu, gpu)}\u00B0C but the fans are barely turning ({Math.Max(cpuRpm, gpuRpm)} RPM).");
    }

    /// <summary>Are the fans doing what the curve asks? Some G14 firmware only ever reports its factory curve, so the speed is the real proof.</summary>
    void CheckFollowing(DateTime now)
    {
        var (cpu, gpu) = CommandedPct();
        bool Lagging(int pct, int rpm) => pct >= 60 && rpm >= 0 && rpm < pct * 30;     // full speed is roughly 60 rpm per %
        _slowSince = Lagging(cpu, _cpuRpm) || Lagging(gpu, _gpuRpm) ? _slowSince ?? now : null;
        _slow = _slowSince is { } s && (now - s).TotalSeconds >= 20;
    }

    void Trip(DateTime now, string reason)
    {
        _hw.ResetToFirmware();
        TryDelete();
        _applied = "firmware"; _verified = false; _appliedAt = now;
        _tripUntil = now.AddMinutes(_cfg.WatchdogHoldMin);
        _tripReason = reason; _wasTripped = true;
        _extremeSince = null; _noRespSince = null;
        _why = "Watchdog: back on the laptop's own fan curve.";
        Say("warn", $"Watchdog: {reason} Back on the laptop's own fan curve for {_cfg.WatchdogHoldMin} min.");
        Notify?.Invoke("Fan watchdog", reason + " The laptop's own fan curve is back in charge.");
    }

    void Reapply(DateTime now)
    {
        _reapplies.RemoveAll(t => (now - t).TotalMinutes > 10);
        _reapplies.Add(now);
        if (_reapplies.Count > 3)
        {
            string r = _ghelper
                ? "Something keeps changing the fan curve. G-Helper is running, so untick \"Apply Fan Curve\" in it (or quit it)."
                : "Something keeps changing the fan curve, so I'm stepping back.";
            Trip(now, r);
            return;
        }
        string name = _applied;
        _appliedAt = DateTime.MinValue;
        Apply(name, now, "Re-applied.");
    }

    // applying

    void Apply(string name, DateTime now, string why)
    {
        if (name == "firmware")
        {
            if (_applied != "firmware") RestoreFirmware();
            TryDelete();
            if (_applied != "firmware") Say("act", "Fans: back to the laptop's own curve.");
            _applied = "firmware"; _verified = false; _appliedAt = now; _why = why;
            return;
        }

        var preset = _cfg.Preset(name);
        var cpu = FanSafety.Sanitise(preset.Cpu).Curve;
        var gpu = FanSafety.Sanitise(preset.Gpu).Curve;

        if (_applied == "firmware")
        {
            int m = _hw.ReadPerfMode();
            _fwCpu = _hw.ReadCurve(Fan.Cpu, m); _fwGpu = _hw.ReadCurve(Fan.Gpu, m);
        }

        // Turbo first (it resets curves, so it must come before ours)
        int curMode = _hw.ReadPerfMode();
        bool wantTurbo = _cfg.PerfMode == "turbo" && curMode >= 0 && curMode != 1;
        if (wantTurbo && _origPerf < 0) _origPerf = curMode;

        // written BEFORE the laptop is touched, so a crash leaves a note to clean up
        try { Disk.WriteAtomic(StatePath, JsonSerializer.Serialize(new { applied = name, since = now, origPerf = _origPerf })); } catch { }

        if (wantTurbo)
        {
            if (_hw.SetPerfMode(1)) Say("act", $"Laptop performance mode switched {PerfName(curMode)} \u2192 Turbo (it limits the fan speed in other modes).");
            else { Say("warn", "Couldn't switch the laptop to Turbo mode."); _origPerf = -1; }
        }

        bool ok = _hw.WriteCurve(Fan.Cpu, cpu) && _hw.WriteCurve(Fan.Gpu, gpu);
        if (!ok)
        {
            RestoreFirmware();
            TryDelete();
            _applied = "firmware"; _verified = false; _failUntil = now.AddMinutes(5); _appliedAt = now;
            _why = "The laptop refused the custom curve, so it's using its own.";
            Say("warn", "The laptop didn't accept the custom fan curve, so I put its own back. Will retry in 5 min.");
            return;
        }

        var back = _hw.ReadCurve(Fan.Cpu, _hw.ReadPerfMode());
        _verified = back is not null && back.SameAs(cpu);
        _modeAtApply = _hw.ReadPerfMode(); _perfNow = _modeAtApply;
        _slowSince = null; _slow = false;
        _applied = name; _appliedAt = now; _why = why; _nextModeCheck = now.AddSeconds(5); _nextReadback = now.AddSeconds(60);
        Say("act", $"Fans: {Cap(name)} curve applied. {why}");
    }

    /// <summary>Gives the laptop its own curve back, and its original performance mode if Sonos had switched it.</summary>
    void RestoreFirmware()
    {
        if (_origPerf >= 0) { _hw.SetPerfMode(_origPerf); Say("act", $"Laptop performance mode put back to {PerfName(_origPerf)}."); _origPerf = -1; }
        else _hw.ResetToFirmware();
    }

    public static string PerfName(int m) => m switch { 0 => "Balanced", 1 => "Turbo", 2 => "Silent", _ => "unknown" };

    void TryDelete() { try { if (File.Exists(StatePath)) File.Delete(StatePath); } catch { } }
    static string Cap(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    // status / shutdown

    /// <summary>What the applied curve currently asks for (cpu %, gpu %), or (-1,-1) on the laptop's own curve.</summary>
    public (int Cpu, int Gpu) CommandedPct()
    {
        lock (_lock)
        {
            if (_applied == "firmware") return (-1, -1);
            var p = _cfg.Preset(_applied);
            return (_cpuT > 0 ? (int)Math.Round(p.Cpu.SpeedAt(_cpuT)) : -1, _gpuT > 0 ? (int)Math.Round(p.Gpu.SpeedAt(_gpuT)) : -1);
        }
    }

    /// <summary>Latest temps/RPM Fan control has seen (used for the idle dashboard).</summary>
    public (int CpuT, int GpuT, int CpuRpm, int GpuRpm) LastSeen() { lock (_lock) return (_cpuT, _gpuT, _cpuRpm, _gpuRpm); }

    public FanStatus Status(DateTime now, bool game)
    {
        lock (_lock)
        {
            var warnings = new List<string>();
            if (_cfg.Mode != "off" && _ghelper)
                warnings.Add("G-Helper is running. If its \"Apply Fan Curve\" box is ticked it will fight Sonos over the fans. Untick it, or quit G-Helper.");
            if (_cfg.Mode != "off" && _applied != "firmware" && _perfNow is 0 or 2 && _cfg.PerfMode == "keep")
                warnings.Add($"The laptop is in {PerfName(_perfNow)} mode, and its firmware limits how fast the fans can spin in that mode (G-Helper's Turbo lets them run faster). Tick \"Switch the laptop to Turbo while fan control is on\" below, or put it in Turbo yourself.");
            if (_cfg.Mode != "off" && _applied != "firmware" && _slow)
                warnings.Add("The fans are turning much slower than the curve asks for. If it carries on, check the vents for dust, or pick Stock.");
            int cpuPct = -1, gpuPct = -1;
            if (_applied != "firmware" && _hw.Available)
            {
                var p = _cfg.Preset(_applied);
                int ct = _cpuT, gt = _gpuT;
                if (ct > 0) cpuPct = (int)Math.Round(p.Cpu.SpeedAt(ct));
                if (gt > 0) gpuPct = (int)Math.Round(p.Gpu.SpeedAt(gt));
            }
            return new FanStatus(
                _cfg.Mode, _applied, _guard is not null ? $"{_guard}: fan control paused." : _why,
                _hw.Available, _problem ?? (_hw.Available ? null : _hw.Problem),
                now < _tripUntil, now < _tripUntil ? _tripReason : null,
                now < _tripUntil ? (int)(_tripUntil - now).TotalSeconds : 0,
                _verified, _cpuRpm, _gpuRpm, cpuPct, gpuPct, _fwCpu, _fwGpu, _guard is not null, warnings, _cpuT, _gpuT, _perfNow, _peakCpu, _peakGpu);
        }
    }

    /// <summary>Quitting: the laptop's own fan curve goes back so nothing custom is left running without a watchdog.</summary>
    public void Release()
    {
        lock (_lock)
        {
            if (_applied != "firmware" && _hw.Available)
            {
                RestoreFirmware();
                Say("act", "Quitting: laptop's own fan curve restored.");
            }
            TryDelete();
            _applied = "firmware";
        }
    }

    public void Dispose() { Release(); _hw.Dispose(); }
}
