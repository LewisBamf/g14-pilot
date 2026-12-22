using G14Pilot.Sensors;

namespace G14Pilot.Control;

public sealed record SelfTestResult(bool Ok, string Message, DateTime At);

public sealed record ControlStatus(
    string Mode,            // what the user chose: off / live
    string Effective,       // what is actually happening: off / live / paused / needs-test / unavailable / blocked
    bool Capable,
    bool Verified,
    string Backend,
    bool Elevated,
    int BaselineSplW,
    int BaselineSlowW,
    int BaselineTempC,
    int CapW,
    int LimitW,             // governor's current limit, or -1
    string Message,
    ControlConfig Config,
    List<ControlAction> Recent,
    SelfTestResult? LastSelfTest,
    string Notice,
    string? ActiveProfile,
    string? Guard,
    bool SupportsCo,
    bool SupportsTemp);

/// <summary>
/// Applies each game's settings ONCE, the moment the game is detected, then leaves the CPU completely alone until the game closes.
/// Nothing is written or read through the kernel driver while you play (the driver is closed again straight after the preset goes in).
/// What gets applied comes from earlier sessions: after every game G14 Pilot looks at how hot it ran and nudges the next preset one small step.
/// A PC restart during a session is treated as a crash: that game's undervolt is reset and capped below the value that failed.
/// It can only act if ALL of these hold:
///   1. the hardware reports its CPU limits back as plausible watts,
///   2. a self-test this run proved a change is accepted AND read back correctly,
///   3. the user switched Live on and the game's profile allows kernel access,
///   4. no anti-cheat guard is active and no other program is fighting over the limits.
/// Before the first change the original values are saved to disk; they are restored when the game closes, when the app
/// quits, on the kill switch, on any pause, when a guarded game starts, and at next start if the app died while changed.
/// </summary>
public sealed class ControlService : IDisposable
{
    readonly IPowerHardware _hw;
    readonly string _cfgPath, _statePath, _profilesPath, _learnedPath;
    readonly object _lock = new();
    readonly List<ControlAction> _recent = new();
    readonly List<int> _temps = new(), _gpuTemps = new();
    long _cpuUtilSum, _gpuUtilSum; int _cpuUtilN, _gpuUtilN;
    Preset? _pending;                 // chosen from earlier sessions but not written yet: waiting for a quiet moment
    DateTime _pendingSince, _coRetryUntil;
    int _quietRun;
    const int QuietUtilPct = 35, QuietTempC = 88, QuietReadings = 2;

    ControlConfig _cfg;
    ProfileSet _profiles;
    ControlState _state;
    EffectiveProfile? _eff;
    LearnedSet _learned;
    Preset? _preset;
    DateTime? _firstReading, _lastReading;
    bool _abort;
    bool _open, _initDone, _verified, _paused, _sessionActive;
    string _message = "", _notice = "", _unavailable = "";
    string? _guard;
    CpuLimits _base = new(-1, -1, -1);
    bool _baseKnown;
    int _appliedSpl = -1;
    DateTime _lastVerify = DateTime.MinValue, _lastWrite = DateTime.MinValue, _nextAutoTest = DateTime.MinValue, _nextInit = DateTime.MinValue;
    SelfTestResult? _lastTest;

    public ControlService(IPowerHardware hardware, string dataDir, Func<DateTime, (Service.ShutdownKind, string)>? shutdownLog = null)
    {
        _shutdownLog = shutdownLog;
        foreach (var (g, l) in LearnedStore.Load(Path.Combine(dataDir, "learned.json")).Games)
            if (l.InFlight is { Co: < 0 }) UndervoltedAtCrash.Add(g);
        _hw = hardware;
        _cfgPath = Path.Combine(dataDir, "control.json");
        _statePath = Path.Combine(dataDir, "control-state.json");
        _profilesPath = Path.Combine(dataDir, "profiles.json");
        _learnedPath = Path.Combine(dataDir, "learned.json");
        _cfg = ControlConfig.Load(_cfgPath);
        _profiles = ProfileStore.Load(_profilesPath);
        _state = ControlState.Load(_statePath);
        _learned = LearnedStore.Load(_learnedPath);

        if (_cfg.Migrated)
        {
            foreach (var p in _profiles.Games.Values) p.CoOffset = null;   // v0.5 undervolt settings are cleared once
            ProfileStore.Save(_profilesPath, _profiles);
            _cfg.Save(_cfgPath);
            _notice = "G14 Pilot was updated to a safer design: settings are applied once when a game starts, then left alone. " +
                      "Live control has been switched off and any old undervolt values were cleared, so turn it on again when you're ready.";
        }
        var crashes = CrashCheck.Apply(_learned, CrashCheck.Uptime(), DateTime.Now, _shutdownLog);
        if (crashes.Count > 0)
        {
            SaveLearned();
            _notice = JoinNotice(_notice, string.Join(" ", crashes));
        }
        _guard = KernelGuard.ActiveReason();
        TryInit();
    }

    readonly Func<DateTime, (Service.ShutdownKind, string)>? _shutdownLog;
    /// <summary>Games that had an undervolt in place when G14 Pilot last stopped without tidying up.</summary>
    public HashSet<string> UndervoltedAtCrash { get; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>This session can't be compared fairly (unplugged): don't learn from it.</summary>
    public void SkipLearning() { lock (_lock) _abort = true; }

    public bool Capable => _hw.Problem is null && _baseKnown;
    int SlowOffset => Math.Max(0, _base.SlowW - _base.SplW);
    int FastOffset => _base.FastW > 0 ? Math.Max(0, _base.FastW - _base.SplW) : -1;
    int CapFor(EffectiveProfile e) => Math.Clamp(e.NormalW > 0 ? e.NormalW : _base.SplW, Math.Max(e.MinW, Safety.MinW), Safety.MaxW);

    CpuLimits Desired(int spl) => new(
        spl,
        Math.Clamp(spl + SlowOffset, Safety.MinW, Safety.MaxW),
        FastOffset < 0 ? -1 : Math.Clamp(spl + FastOffset, Safety.MinW, Safety.MaxW));

    bool OpenHw()
    {
        if (_open) return true;
        if (_hw.Problem is not null || !_hw.Open()) return false;
        _open = true;
        return true;
    }

    void CloseHw()
    {
        if (!_open) return;
        _hw.Close();
        _open = false;
    }

    // ------------------------------------------------------------------ startup / recovery

    void TryInit()
    {
        lock (_lock)
        {
            if (_initDone) return;
            _nextInit = DateTime.Now.AddSeconds(30);

            if (_hw.Problem is not null) { _unavailable = _hw.Problem; _message = _unavailable; _initDone = true; return; }
            if (_guard is not null) { _message = $"Waiting: {_guard}, so G14 Pilot isn't touching the driver."; return; }
            if (!OpenHw()) { _unavailable = _hw.Problem ?? "Couldn't open the power backend."; _message = _unavailable; _initDone = true; return; }

            try
            {
                if (_state.Modified)
                {
                    // The app died (or was killed) while things were changed: put the originals back first.
                    _base = new CpuLimits(_state.BaselineSplW, _state.BaselineSlowW, _state.BaselineFastW, _state.BaselineTempC);
                    _baseKnown = Safety.PlausibleW(_base.SplW) && Safety.PlausibleW(_base.SlowW);
                    _notice = JoinNotice(_notice, RestoreAll("recovering from a previous run", null)
                        ? $"G14 Pilot stopped unexpectedly last time while it had changed your CPU settings. Your normal settings (CPU limit {_base.SplW} W) have been put back."
                        : "G14 Pilot stopped unexpectedly last time and couldn't confirm your normal CPU settings were restored. Open G-Helper and re-apply your profile.");
                }
                else CaptureBaseline();

                _initDone = true;
                static string Show(int w) => Safety.PlausibleW(w) ? $"{w} W" : "not reported";
                if (_baseKnown)
                {
                    _message = $"CPU limits read OK through {_hw.Name} (SPL {_base.SplW} W, sPPT {_base.SlowW} W). Run the self-test to allow live control.";
                }
                else
                {
                    _unavailable = $"Couldn't read your CPU's power limits through {_hw.Name} (SPL: {Show(_base.SplW)}, sPPT: {Show(_base.SlowW)}), so live control stays off. Nothing else is affected.";
                    _message = _unavailable;
                }
            }
            finally { CloseHw(); }
        }
    }

    void CaptureBaseline()
    {
        var r = _hw.Read();
        if (!Safety.PlausibleW(r.SplW)) { Thread.Sleep(500); r = _hw.Read(); }   // first read after wake can be busy
        _base = r;
        _baseKnown = Safety.PlausibleW(r.SplW) && Safety.PlausibleW(r.SlowW);
    }

    // ------------------------------------------------------------------ status / config / profiles

    public ControlStatus Status()
    {
        lock (_lock)
        {
            string effective = _guard is not null && Capable ? "blocked"
                : !Capable ? "unavailable"
                : _paused ? "paused"
                : _cfg.Mode == ControlMode.Off ? "off"
                : !_verified ? "needs-test"
                : "live";
            var cap = Capable ? CapFor(_eff ?? ProfileStore.Resolve(_cfg, _profiles, "")) : -1;
            return new ControlStatus(
                _cfg.Mode.ToString().ToLowerInvariant(), effective, Capable, _verified, _hw.Name, IsElevated(),
                _base.SplW, _base.SlowW, _base.TempC, cap, _appliedSpl > 0 ? _appliedSpl : -1,
                !Capable && _unavailable.Length > 0 ? _unavailable : (_guard is not null ? $"Paused while {_guard}. The kernel driver is not being touched." : _message),
                _cfg, _recent.TakeLast(25).ToList(), _lastTest, _notice,
                _sessionActive && _eff is not null
            ? (_pending is not null ? $"{_eff.Game}: waiting for a quiet moment to apply " + Describe(_pending) : DescribeApplied(_eff.Game, _preset))
            : null, _guard, _hw.SupportsCurveOffset, _hw.SupportsTempLimit);
        }
    }

    static string DescribeApplied(string game, Preset? p)
    {
        if (p is null || p.Empty) return $"{game}: watching only (nothing changed, so it can learn from this session)";
        var parts = new List<string>();
        if (p.SplW > 0) parts.Add($"CPU limit {p.SplW} W");
        if (p.TempC > 0) parts.Add($"CPU temp limit {p.TempC}\u00B0C");
        if (p.Co < 0) parts.Add($"undervolt {p.Co}");
        return $"{game}: " + string.Join(", ", parts) + " (set once at start)";
    }

    static string JoinNotice(string a, string b) => string.IsNullOrEmpty(a) ? b : string.IsNullOrEmpty(b) ? a : a + " " + b;

    void SaveLearned() { try { LearnedStore.Save(_learnedPath, _learned); } catch { /* best effort */ } }

    public LearnedSet Learned() { lock (_lock) return LearnedStore.Load(_learnedPath); }

    public void ResetLearned(string game)
    {
        lock (_lock)
        {
            _learned.Games.Remove(game);
            SaveLearned();
        }
    }

    public static bool IsElevated()
    {
        try
        {
            if (!OperatingSystem.IsWindows()) return false;
            using var id = System.Security.Principal.WindowsIdentity.GetCurrent();
            return new System.Security.Principal.WindowsPrincipal(id).IsInRole(System.Security.Principal.WindowsBuiltInRole.Administrator);
        }
        catch { return false; }
    }

    public ProfileSet Profiles { get { lock (_lock) return ProfileStore.Load(_profilesPath); } }

    public EffectiveProfile ResolveProfile(string game) { lock (_lock) return ProfileStore.Resolve(_cfg, _profiles, game, _learned.Games.TryGetValue(game, out var g) ? g.ObservedKind : null); }

    public void SaveProfile(string game, GameProfile profile)
    {
        lock (_lock)
        {
            _profiles.Games[game] = ProfileStore.Sanitise(profile);
            ProfileStore.Save(_profilesPath, _profiles);
        }
    }

    public void DeleteProfile(string game)
    {
        lock (_lock)
        {
            _profiles.Games.Remove(game);
            ProfileStore.Save(_profilesPath, _profiles);
        }
    }

    /// <summary>Applies new settings. Live can only be switched on after a successful self-test in this run.</summary>
    public (bool ok, string? error) Update(ControlConfig requested)
    {
        lock (_lock)
        {
            var next = requested.Normalised();
            if (next.Mode == ControlMode.Live)
            {
                if (!Capable) return (false, "Live control isn't available here (see the message above).");
                if (!_verified) return (false, "Run the control self-test first. Live control only switches on after it passes.");
            }

            bool wasLive = _cfg.Mode == ControlMode.Live;
            _cfg = next;
            _cfg.Save(_cfgPath);

            if (wasLive && next.Mode == ControlMode.Off)
            {
                _abort = true;
                RestoreAll("live control switched off", null);
                _sessionActive = false;
                CloseHw();
                _message = "Live control is off. Your normal settings are back.";
            }
            if (next.Mode == ControlMode.Live) { _paused = false; _message = "Live control is on."; }
            return (true, null);
        }
    }

    // ------------------------------------------------------------------ anti-cheat guard

    /// <summary>Called every few seconds with the reason a guarded game is running, or null.</summary>
    public void SetGuard(string? reason, Action<ControlAction>? sink = null)
    {
        lock (_lock)
        {
            bool was = _guard is not null;
            _guard = reason;
            if (reason is not null && !was)
            {
                // Put everything back and let go of the driver BEFORE the game's anti-cheat gets going.
                _abort = true;
                RestoreAll($"{reason}: driver released", sink);
                _sessionActive = false;
                _preset = null;
                _pending = null;
                CloseHw();
            }
        }
    }

    // ------------------------------------------------------------------ self-test

    /// <summary>
    /// Proves the control path works without changing anything lasting: read the limits, set them 1 W lower,
    /// confirm the hardware reports exactly that, put the originals back, confirm again. Only ever runs when no game is active.
    /// </summary>
    public SelfTestResult SelfTest(bool sessionActive)
    {
        lock (_lock)
        {
            SelfTestResult Done(bool ok, string msg)
            {
                _lastTest = new SelfTestResult(ok, msg, DateTime.Now);
                _verified = ok;
                if (!ok) _nextAutoTest = DateTime.Now.AddMinutes(5);
                return _lastTest;
            }

            if (sessionActive) return Done(false, "Not while a game is being monitored. Run it from the desktop before you start a game.");
            if (_guard is not null) return Done(false, $"Not while {_guard}. The driver isn't touched in that case.");
            if (!_initDone) TryInit();
            if (!Capable) return Done(false, !string.IsNullOrEmpty(_unavailable) ? _unavailable : "Live control isn't available on this laptop.");
            if (!OpenHw()) return Done(false, _hw.Problem ?? "Couldn't open the power backend.");

            try
            {
                if (_state.Modified && !RestoreAll("before the self-test", null))
                    return Done(false, "Couldn't restore your normal settings first, so the test was not run.");

                CaptureBaseline();
                var cur = _base;
                if (!_baseKnown || cur.SplW - 1 < Safety.MinW || cur.SlowW - 1 < Safety.MinW)
                    return Done(false, $"The hardware reported SPL {cur.SplW} W and sPPT {cur.SlowW} W, which G14 Pilot can't treat as real limits.");

                // Save the original values to disk BEFORE touching anything.
                _state = new ControlState
                {
                    Modified = true, LimitsChanged = true,
                    BaselineSplW = cur.SplW, BaselineSlowW = cur.SlowW, BaselineFastW = cur.FastW, BaselineTempC = cur.TempC,
                    AppliedW = cur.SplW - 1, At = DateTime.Now,
                };
                _state.Save(_statePath);

                var test = new CpuLimits(cur.SplW - 1, cur.SlowW - 1, cur.FastW > Safety.MinW ? cur.FastW - 1 : -1);
                bool wrote = _hw.Set(test);
                bool sawChange = wrote && ReadBack(test, tolerance: 0);
                bool restored = _hw.Set(cur) && ReadBack(cur, tolerance: 0);

                if (restored) { _state.Modified = false; _state.LimitsChanged = false; _state.Save(_statePath); }

                if (!restored)
                    return Done(false, $"The test couldn't confirm your original limits ({cur.SplW} W) were restored. They're saved and will be retried; if in doubt, open G-Helper and re-apply your profile.");
                if (!wrote) return Done(false, "The hardware refused the change. Live control stays off.");
                if (!sawChange) return Done(false, "The change was accepted but the hardware didn't report it back, so G14 Pilot couldn't tell whether it worked. Live control stays off.");

                _message = "Control self-test passed: changes are accepted and reported back. Your limits are unchanged.";
                return Done(true, $"Passed. Set {test.SplW} W, read it back, restored {cur.SplW} W (sPPT {cur.SlowW} W) and confirmed.");
            }
            finally { if (!_sessionActive) CloseHw(); }
        }
    }

    bool ReadBack(CpuLimits expected, int tolerance)
    {
        for (int i = 0; i < 4; i++)
        {
            Thread.Sleep(250);
            var r = _hw.Read();
            if (Math.Abs(r.SplW - expected.SplW) <= tolerance && Math.Abs(r.SlowW - expected.SlowW) <= tolerance
                && (expected.FastW <= 0 || Math.Abs(r.FastW - expected.FastW) <= tolerance))
                return true;
        }
        return false;
    }

    /// <summary>Called while idle: retries start-up, and verifies the control path if Live was chosen earlier.</summary>
    public void TickIdle()
    {
        bool init, test;
        lock (_lock)
        {
            init = !_initDone && _guard is null && DateTime.Now >= _nextInit;
            test = _cfg.Mode == ControlMode.Live && !_verified && !_paused && _guard is null && _initDone && Capable && DateTime.Now >= _nextAutoTest;
        }
        if (init) TryInit();
        if (test) SelfTest(sessionActive: false);
    }

    // ------------------------------------------------------------------ sessions

    sealed record Preset(int SplW, int Co, int TempC)
    {
        public bool Empty => SplW <= 0 && Co >= 0 && TempC <= 0;
    }

    bool CoPinned(string game)
    {
        _profiles.Games.TryGetValue(game, out var p);
        return p?.CoOffset is not null || _cfg.CoOffset != 0;
    }

    /// <summary>What to apply at the start of a game. Everything here comes from settings or earlier sessions, never from the live game.</summary>
    Preset ComputePreset(string game, LearnedGame lg, EffectiveProfile e)
    {
        int cap = CapFor(e);

        int spl = 0;
        if (e.Governor && _cfg.Learning && lg.SplW > 0)
        {
            int v = Math.Clamp(lg.SplW, Math.Max(e.MinW, Safety.MinW), cap);
            if (v < cap) spl = v;
        }

        int temp = !lg.SafeMode && _hw.SupportsTempLimit && e.TempLimitC > 0 ? e.TempLimitC : 0;

        int co = 0;
        if (!lg.SafeMode && _hw.SupportsCurveOffset)
        {
            bool pinned = CoPinned(game);
            co = pinned ? e.CoOffset : (_cfg.LearnUndervolt ? lg.Co : 0);
            if (!pinned) co = Math.Max(co, Tuner.Ceiling(_cfg, lg));
            co = Math.Clamp(Math.Max(co, lg.CoCeiling ?? Safety.MinCo), Safety.MinCo, Safety.MaxCo);   // a crash ceiling also caps values you set by hand
        }
        return new Preset(spl, co, temp);
    }

    public void BeginSession(string game, Action<ControlAction> sink)
    {
        lock (_lock)
        {
            _sessionActive = false;
            _abort = false;
            _preset = null;
            _appliedSpl = -1;
            _temps.Clear(); _gpuTemps.Clear();
            _cpuUtilSum = _gpuUtilSum = 0; _cpuUtilN = _gpuUtilN = 0;
            _pending = null; _quietRun = 0;
            _firstReading = _lastReading = null;
            _eff = ProfileStore.Resolve(_cfg, _profiles, game, _learned.Games.TryGetValue(game, out var seen) ? seen.ObservedKind : null);
            if (_cfg.Mode != ControlMode.Live || !Capable || !_verified || _paused) return;

            if (!_eff.AllowKernel)
            {
                Record(new ControlAction(DateTime.Now, "info", 0, 0, $"Kernel access is turned off for {game} in its profile, so nothing is being changed"), sink);
                return;
            }
            if (_guard is not null)
            {
                Record(new ControlAction(DateTime.Now, "info", 0, 0, $"{_guard}, so nothing is being changed"), sink);
                return;
            }

            var lg = _learned.Get(game);
            if (lg.Disabled)
            {
                Record(new ControlAction(DateTime.Now, "info", 0, 0, $"Nothing is applied for {game}: the PC restarted during earlier sessions. Reset it on the Profiles tab to try again"), sink);
                return;
            }

            // A game seen for the first time starts from the starter guess for its kind (e.g. GPU-bound games start with a lower CPU limit).
            if (!lg.Seeded && lg.Sessions == 0 && lg.SplW == 0 && _eff.Governor && _cfg.Learning && _eff.StartW > 0)
                lg.SplW = Math.Clamp(_eff.StartW, Math.Max(_eff.MinW, Safety.MinW), CapFor(_eff));
            lg.Seeded = true;

            var preset = ComputePreset(game, lg, _eff);
            _sessionActive = true;
            _lastWrite = DateTime.Now;

            if (preset.Empty)
            {
                _preset = preset;
                Record(new ControlAction(DateTime.Now, "info", 0, 0, "Profile loaded. " + DescribeApplied(game, preset)), sink);
                return;
            }

            // Nothing is written yet. Writing a voltage or power change while the CPU is flat out (or at its thermal limit) is the risky moment,
            // so the preset waits for the first quiet moment (CPU load low), normally during the launch/loading phase.
            _pending = preset;
            _pendingSince = DateTime.Now;
            _coRetryUntil = DateTime.Now.AddMinutes(10);
            Record(new ControlAction(DateTime.Now, "info", 0, 0,
                $"Profile loaded ({_eff.Kind} game, {_eff.KindSource}). Waiting for a quiet moment to apply it once: {Describe(preset)}"), sink);
        }
    }

    static string Describe(Preset p)
    {
        var parts = new List<string>();
        if (p.SplW > 0) parts.Add($"CPU limit {p.SplW} W");
        if (p.TempC > 0) parts.Add($"CPU temp limit {p.TempC}\u00B0C");
        if (p.Co < 0) parts.Add($"undervolt {p.Co}");
        return string.Join(", ", parts);
    }

    bool IsQuiet(Reading r) =>
        r.CpuUtilPct >= 0 && r.CpuUtilPct < QuietUtilPct && (r.CpuTempC < 0 || r.CpuTempC < QuietTempC);

    /// <summary>Writes the chosen settings to the CPU, once. The undervolt goes in only when <paramref name="withUndervolt"/> (a quiet moment).</summary>
    void ApplyPreset(Preset want, bool withUndervolt, Action<ControlAction> sink)
    {
        var preset = withUndervolt ? want : want with { Co = 0 };
        if (preset.Empty) { _preset ??= preset; return; }

        if (!OpenHw())
        {
            Record(new ControlAction(DateTime.Now, "warning", 0, 0, _hw.Problem ?? "Couldn't open the power backend"), sink);
            _preset ??= new Preset(0, 0, 0);
            return;
        }
        if (!_state.Modified) CaptureBaseline();

        // Write down what we're about to do BEFORE doing it: if the PC restarts, the next start knows what was active.
        var lg = _learned.Get(_eff!.Game);
        lg.InFlight = new InFlight { Started = DateTime.Now, SplW = preset.SplW, Co = preset.Co, TempLimitC = preset.TempC };
        lg.LastPlayed = DateTime.Now;
        SaveLearned();

        // Safest first: temperature limit, then power limit, undervolt last.
        if (preset.TempC > 0) ApplyTempLimit(preset.TempC, sink);
        if (preset.SplW > 0) ApplyPresetLimit(preset.SplW, sink);
        if (preset.Co < 0) ApplyCurveOffset(preset.Co, sink);
        _preset = _preset is { Empty: false } earlier
            ? new Preset(Math.Max(earlier.SplW, preset.SplW), Math.Min(earlier.Co, preset.Co), Math.Max(earlier.TempC, preset.TempC))
            : preset;

        // Let go of the driver: nothing is written, read or held open again until the game closes
        // (unless you turned on "Keep limits applied").
        if (!(_cfg.KeepLimits && _hw.NeedsReapply && preset.SplW > 0)) CloseHw();
    }

    /// <summary>Called for each reading while a preset is waiting. Applies it at the first quiet moment, or limits-only after a while.</summary>
    void TryApplyPending(Reading r, Action<ControlAction> sink)
    {
        if (_pending is not { } want) return;

        _quietRun = IsQuiet(r) ? _quietRun + 1 : 0;
        bool quiet = _quietRun >= QuietReadings;

        // Only the undervolt is left (the limits are already in): wait for a quiet moment for up to 10 minutes, then give up for this session.
        if (want.SplW <= 0 && want.TempC <= 0)
        {
            if (DateTime.Now > _coRetryUntil)
            {
                _pending = null;
                Record(new ControlAction(DateTime.Now, "info", 0, 0, "The CPU never went quiet, so the undervolt was not applied this session (it is never written under load)"), sink);
            }
            else if (quiet)
            {
                _pending = null;
                Record(new ControlAction(DateTime.Now, "info", 0, 0, $"Quiet moment found (CPU load {r.CpuUtilPct}%): applying the undervolt once"), sink);
                ApplyPreset(want, withUndervolt: true, sink);
            }
            return;
        }

        bool waited = (DateTime.Now - _pendingSince).TotalSeconds >= _cfg.QuietWaitSec;
        if (quiet)
        {
            _pending = null;
            Record(new ControlAction(DateTime.Now, "info", 0, 0, $"Quiet moment found (CPU load {r.CpuUtilPct}%): applying the profile once"), sink);
            ApplyPreset(want, withUndervolt: true, sink);
        }
        else if (waited)
        {
            // Never write an undervolt under load. Power/temperature limits are the same kind of change G-Helper makes at any time, so they go in;
            // the undervolt keeps waiting for a quiet moment (a loading screen or menu) for the next few minutes.
            Record(new ControlAction(DateTime.Now, "info", 0, 0,
                want.Co < 0 ? "The CPU stayed busy, so the undervolt is held back until a quiet moment; applying the power/temperature limits only"
                            : "The CPU stayed busy; applying the limits now"), sink);
            _pending = want.Co < 0 ? new Preset(0, want.Co, 0) : null;
            ApplyPreset(want, withUndervolt: false, sink);
        }
    }

    void MarkChanged(Action<ControlState> change)
    {
        if (!_state.Modified)
            _state = new ControlState
            {
                BaselineSplW = _base.SplW, BaselineSlowW = _base.SlowW, BaselineFastW = _base.FastW,
                BaselineTempC = _base.TempC, BaselineCo = _cfg.BaselineCo,
            };
        _state.Modified = true;
        change(_state);
        _state.At = DateTime.Now;
        _state.Save(_statePath);
    }

    void ApplyTempLimit(int c, Action<ControlAction> sink)
    {
        MarkChanged(s => s.TempChanged = true);
        bool ok = _hw.SetTempLimit(c);
        int now = ok ? ReadTemp() : -1;
        Record(new ControlAction(DateTime.Now, ok ? "applied" : "warning", _base.TempC, c,
            ok ? (now >= 0 && Math.Abs(now - c) <= 1 ? $"CPU temperature limit set to {c}\u00B0C (confirmed)" : $"CPU temperature limit set to {c}\u00B0C (the CPU reports {now}\u00B0C)")
               : "The CPU temperature limit was refused"), sink);
    }

    int ReadTemp() { Thread.Sleep(400); return _hw.Read().TempC; }

    void ApplyPresetLimit(int spl, Action<ControlAction> sink)
    {
        MarkChanged(s => { s.LimitsChanged = true; s.AppliedW = spl; });
        var want = Desired(spl);
        if (_hw.Set(want))
        {
            _appliedSpl = spl;
            bool seen = ReadBack(want, tolerance: 1);
            Record(new ControlAction(DateTime.Now, "lowered", _base.SplW, spl,
                seen ? "CPU power limit set once for this game, from its profile and past sessions (confirmed)"
                     : "CPU power limit set once for this game, from its profile and past sessions (the hardware didn't report it back yet)"), sink);
        }
        else Record(new ControlAction(DateTime.Now, "warning", _base.SplW, spl, "The CPU power limit change was refused"), sink);
    }

    void ApplyCurveOffset(int steps, Action<ControlAction> sink)
    {
        MarkChanged(s => s.CoChanged = true);
        bool ok = _hw.SetCurveOffset(steps);
        Record(new ControlAction(DateTime.Now, ok ? "applied" : "warning", _cfg.BaselineCo, steps,
            ok ? $"CPU undervolt set to {steps} once, before the game loads (can't be read back; resets on reboot)" : "The CPU undervolt was refused"), sink);
    }

    /// <summary>
    /// Called once per sensor reading. It only WATCHES: it never touches the hardware (unless "Keep limits applied" is on,
    /// and then only the power limit). Returns the CPU limit that was set for this game in watts, or -1.
    /// </summary>
    public int OnReading(Reading r, Action<ControlAction> sink)
    {
        lock (_lock)
        {
            if (!_sessionActive) return Reading.NA;

            _firstReading ??= r.Time;
            _lastReading = r.Time;
            if ((r.Time - _firstReading.Value).TotalSeconds >= 60)   // first minute = loading + warm-up
            {
                if (r.CpuTempC > 0) _temps.Add(r.CpuTempC);
                if (r.GpuTempC > 0) _gpuTemps.Add(r.GpuTempC);
                if (r.CpuUtilPct >= 0) { _cpuUtilSum += r.CpuUtilPct; _cpuUtilN++; }
                if (r.GpuUtilPct >= 0) { _gpuUtilSum += r.GpuUtilPct; _gpuUtilN++; }
            }

            TryApplyPending(r, sink);

            if (_cfg.KeepLimits && _open && _appliedSpl > 0 && _hw.NeedsReapply && (DateTime.Now - _lastWrite).TotalSeconds >= _cfg.ReapplySec)
            {
                _lastWrite = DateTime.Now;
                _hw.Set(Desired(_appliedSpl));
            }
            return _appliedSpl > 0 ? _appliedSpl : Reading.NA;
        }
    }

    static int P90(List<int> v) => v.Count == 0 ? -1 : v.OrderBy(x => x).ElementAt((int)(0.9 * (v.Count - 1)));

    Outcome BuildOutcome(bool? stuck)
    {
        double secs = _firstReading is { } a && _lastReading is { } b ? (b - a).TotalSeconds : 0;
        int cpuU = _cpuUtilN > 0 ? (int)(_cpuUtilSum / _cpuUtilN) : -1, gpuU = _gpuUtilN > 0 ? (int)(_gpuUtilSum / _gpuUtilN) : -1;
        if (_temps.Count == 0) return new Outcome(secs, 0, 0, stuck, _abort, cpuU, gpuU, P90(_gpuTemps));
        return new Outcome(secs, P90(_temps), _temps.Max(), stuck, _abort, cpuU, gpuU, P90(_gpuTemps));
    }

    void FinishLearning(bool? stuck, Action<ControlAction>? sink)
    {
        if (_eff is null) return;
        var g = _learned.Get(_eff.Game);
        bool coTunable = _cfg.LearnUndervolt && _hw.SupportsCurveOffset && !g.SafeMode && !CoPinned(_eff.Game);
        bool powerTunable = _eff.Governor && _cfg.Learning;
        string note = Tuner.Learn(g, BuildOutcome(stuck), _cfg, _eff.TargetC, CapFor(_eff), _eff.MinW, powerTunable, coTunable, _preset?.Co ?? 0);
        g.InFlight = null;
        SaveLearned();
        Record(new ControlAction(DateTime.Now, "info", 0, 0, "Learned for next time: " + note), sink);
    }

    void Pause(string why, Action<ControlAction>? sink)
    {
        _paused = true;
        _abort = true;
        _message = why;
        RestoreAll("paused", sink);
        _sessionActive = false;
        _preset = null;
    }

    // ------------------------------------------------------------------ restore

    bool RestoreAll(string why, Action<ControlAction>? sink)
    {
        if (!_state.Modified) return true;
        if (!OpenHw())
        {
            Record(new ControlAction(DateTime.Now, "warning", 0, 0, $"Couldn't open the driver to restore your normal settings ({why})"), sink);
            return false;
        }

        bool ok = true;
        bool hadLimits = _state.LimitsChanged;
        int fromW = _state.AppliedW;

        if (_state.LimitsChanged)
        {
            var b = new CpuLimits(_state.BaselineSplW, _state.BaselineSlowW, _state.BaselineFastW);
            bool r = Safety.PlausibleW(b.SplW) && Safety.PlausibleW(b.SlowW) && _hw.Set(b) && ReadBack(b, tolerance: 1);
            if (r) { _state.LimitsChanged = false; _appliedSpl = -1; } else ok = false;
        }
        if (_state.TempChanged)
        {
            int t = _state.BaselineTempC is >= Safety.MinTempC and <= 105 ? Math.Min(_state.BaselineTempC, Safety.MaxTempC + 1) : Safety.MaxTempC;
            if (_hw.SetTempLimit(t)) _state.TempChanged = false; else ok = false;
        }
        if (_state.CoChanged)
        {
            if (_hw.SetCurveOffset(Math.Clamp(_state.BaselineCo, Safety.MinCo, Safety.MaxCo))) _state.CoChanged = false; else ok = false;
        }

        if (!_state.LimitsChanged && !_state.TempChanged && !_state.CoChanged)
        {
            _state.Modified = false;
            bool any = false;
            foreach (var g in _learned.Games.Values) if (g.InFlight is not null) { g.InFlight = null; any = true; }
            if (any) SaveLearned();
        }
        _state.Save(_statePath);
        Record(new ControlAction(DateTime.Now, ok ? "restored" : "warning", hadLimits ? fromW : 0, hadLimits ? _state.BaselineSplW : 0,
            ok ? $"Normal CPU settings restored ({why})" : $"Could not confirm your normal CPU settings were restored ({why})"), sink);
        return ok;
    }

    /// <summary>Game closed: check the limits stayed applied, put everything back, learn from the session, let go of the driver.</summary>
    public void OnSessionEnd(Action<ControlAction> sink)
    {
        lock (_lock)
        {
            bool had = _sessionActive;
            bool? stuck = null;
            if (had && _appliedSpl > 0 && _guard is null && OpenHw())
            {
                // The game has closed, so this is a quiet moment for one read: did our limit survive the session?
                var actual = _hw.Read();
                if (actual.SplW > 0) stuck = Math.Abs(actual.SplW - _appliedSpl) <= 1;
            }

            RestoreAll("game closed", sink);
            if (had) FinishLearning(stuck, sink);
            _preset = null;
            _pending = null;
            _appliedSpl = -1;
            _sessionActive = false;
            CloseHw();
        }
    }

    /// <summary>Kill switch: turn live control off and restore immediately.</summary>
    public (bool ok, string message) KillSwitch()
    {
        lock (_lock)
        {
            if (!Capable) return (true, "Live control isn't available here, so nothing has been changed.");
            _cfg.Mode = ControlMode.Off;
            _cfg.Save(_cfgPath);
            _abort = true;
            _sessionActive = false;
            _preset = null;
            if (!_state.Modified) { _message = "Live control is off. Nothing was changed, so nothing needed restoring."; CloseHw(); return (true, _message); }
            bool ok = RestoreAll("restore button", null);
            CloseHw();
            _message = ok ? "Live control is off. Your normal settings are back." : "Couldn't confirm your normal settings were restored. Open G-Helper and re-apply your profile.";
            return (ok, _message);
        }
    }

    void Record(ControlAction a, Action<ControlAction>? sink)
    {
        _recent.Add(a);
        if (_recent.Count > 60) _recent.RemoveRange(0, _recent.Count - 60);
        sink?.Invoke(a);
    }

    public void Dispose()
    {
        lock (_lock)
        {
            RestoreAll("app closing", null);
            CloseHw();
        }
        _hw.Dispose();
    }
}
