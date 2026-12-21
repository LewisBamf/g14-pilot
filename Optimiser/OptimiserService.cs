using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using G14Pilot.Control;

namespace G14Pilot.Optimiser;

/// <summary>
/// Sonos optimiser settings. Everything it does is user-level and reversible: it lowers the CPU priority of known background apps,
/// raises the game's priority, and can mute notification pop-ups while a game runs. It never closes, suspends or stops anything,
/// never touches a driver, and puts every value back when the game closes.
/// </summary>
public sealed class OptimiserConfig
{
    public bool Enabled { get; set; } = false;
    /// <summary>Lower the priority of background apps that don't need to be fast while you play.</summary>
    public bool LowerBackground { get; set; } = true;
    /// <summary>"belownormal" (gentle) or "idle" (they only get CPU the game doesn't want).</summary>
    public string BackgroundLevel { get; set; } = "belownormal";
    /// <summary>Your own additions: process names without .exe, e.g. "AcmeSync".</summary>
    public List<string> ExtraBackground { get; set; } = new();
    /// <summary>Raise the game's own priority to High (skipped for games set to "never touch").</summary>
    public bool RaiseGamePriority { get; set; } = true;
    /// <summary>Turn off notification pop-ups while a game runs.</summary>
    public bool SilenceNotifications { get; set; } = false;

    internal static readonly JsonSerializerOptions Json = ControlConfig.Json;

    public static OptimiserConfig Load(string path)
    {
        try { if (File.Exists(path)) return (JsonSerializer.Deserialize<OptimiserConfig>(File.ReadAllText(path), Json) ?? new()).Normalised(); }
        catch { }
        return new OptimiserConfig();
    }

    public void Save(string path) => Disk.WriteAtomic(path, JsonSerializer.Serialize(this, Json));

    public OptimiserConfig Normalised()
    {
        var c = (OptimiserConfig)MemberwiseClone();
        c.BackgroundLevel = BackgroundLevel == "idle" ? "idle" : "belownormal";
        c.ExtraBackground = (ExtraBackground ?? new())
            .Select(x => (x ?? "").Trim())
            .Select(x => x.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? x[..^4] : x)
            .Where(OptimiserService.IsAllowedName)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(60).ToList();
        return c;
    }
}

/// <summary>Reads and writes per-user (HKCU) DWORD settings. Faked in tests and on non-Windows systems.</summary>
public interface ISystemSettings
{
    int? GetDword(string key, string name);
    void SetDword(string key, string name, int value);
    void Delete(string key, string name);
}

public sealed class MemorySettings : ISystemSettings
{
    public readonly Dictionary<string, int> Values = new(StringComparer.OrdinalIgnoreCase);
    static string K(string key, string name) => key + "|" + name;
    public int? GetDword(string key, string name) => Values.TryGetValue(K(key, name), out var v) ? v : null;
    public void SetDword(string key, string name, int value) => Values[K(key, name)] = value;
    public void Delete(string key, string name) => Values.Remove(K(key, name));
}

public sealed class WindowsSettings : ISystemSettings
{
    public int? GetDword(string key, string name)
    {
        if (!OperatingSystem.IsWindows()) return null;
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key, writable: false);
        return k?.GetValue(name) is int v ? v : null;
    }

    public void SetDword(string key, string name, int value)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key, writable: true);
        k.SetValue(name, value, Microsoft.Win32.RegistryValueKind.DWord);
    }

    public void Delete(string key, string name)
    {
        if (!OperatingSystem.IsWindows()) return;
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key, writable: true);
        k?.DeleteValue(name, throwOnMissingValue: false);
    }
}

public sealed class RegEntry
{
    public string Key { get; set; } = "";
    public string Name { get; set; } = "";
    public bool Existed { get; set; }
    public int Old { get; set; }
}

public sealed class PrioEntry
{
    public int Pid { get; set; }
    public long StartTicks { get; set; }
    public string Name { get; set; } = "";
    public int Old { get; set; }       // ProcessPriorityClass value
    public bool IsGame { get; set; }
}

/// <summary>Everything changed right now. Saved to disk BEFORE the change, so a crash can't leave a setting stuck.</summary>
public sealed class OptimiserState
{
    public bool Active { get; set; }
    public string Game { get; set; } = "";
    public List<RegEntry> Registry { get; set; } = new();
    public List<PrioEntry> Priorities { get; set; } = new();
    /// <summary>Originals of the one-time Game Bar tweak, so it can be undone later.</summary>
    public List<RegEntry> GameBar { get; set; } = new();
}

public sealed record OptimiserStatus(
    bool Enabled, bool Active, string Game, int LoweredCount, List<string> LoweredNames, bool GamePriorityRaised, bool NotificationsSilenced,
    bool GameBarCaptureOff, OptimiserConfig Config, string[] BuiltIn, string Message);

public sealed record ScanItem(string Name, double CpuPct, int MemMb, bool InList, bool Protected);

public sealed class OptimiserService
{
    // Notifications: HKCU\...\PushNotifications ToastEnabled
    const string ToastKey = @"Software\Microsoft\Windows\CurrentVersion\PushNotifications";
    const string ToastName = "ToastEnabled";
    // Game Bar background capture
    static readonly (string Key, string Name)[] GameBarValues =
    {
        (@"System\GameConfigStore", "GameDVR_Enabled"),
        (@"Software\Microsoft\Windows\CurrentVersion\GameDVR", "AppCaptureEnabled"),
    };

    /// <summary>Background apps that are safe to run at lower priority while gaming. Only these (plus your own additions) are ever touched.</summary>
    public static readonly string[] BuiltIn =
    {
        "OneDrive", "GoogleDriveFS", "Dropbox", "ms-teams", "Teams", "Widgets", "WidgetService", "MicrosoftEdgeUpdate", "GoogleUpdate",
        "OfficeClickToRun", "SearchIndexer", "PhoneExperienceHost", "YourPhone", "CoreSync", "AdobeCollabSync", "CCXProcess", "Adobe Desktop Service",
    };

    /// <summary>Never lowered, even if you add them: system, audio, security, anti-cheat, music, voice chat, the tuning tools themselves.</summary>
    static readonly string[] Protected =
    {
        "System", "Idle", "Registry", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "svchost", "dwm", "explorer", "audiodg", "fontdrvhost",
        "MsMpEng", "MsSense", "SecurityHealthService", "NisSrv", "spotify", "discord", "G14Pilot", "GHelper", "ArmouryCrate.Service", "AsusOptimization",
        "vgc", "vgtray", "VALORANT", "VALORANT-Win64-Shipping", "RiotClientServices", "EpicOnlineServicesHelper", "steam", "obs64", "obs32",
    };

    public static bool IsAllowedName(string n) =>
        n.Length is > 0 and <= 60
        && n.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ' ')
        && !Protected.Contains(n, StringComparer.OrdinalIgnoreCase)
        && !n.Contains("anticheat", StringComparison.OrdinalIgnoreCase)
        && !n.Contains("battleye", StringComparison.OrdinalIgnoreCase)
        && !n.StartsWith("BEService", StringComparison.OrdinalIgnoreCase)
        && !n.StartsWith("EAAntiCheat", StringComparison.OrdinalIgnoreCase);

    readonly string _cfgPath, _statePath;
    readonly ISystemSettings _settings;
    readonly object _lock = new();
    OptimiserConfig _cfg;
    OptimiserState _state;
    string _message = "";
    DateTime _lastSweep;

    public OptimiserService(string dataDir, ISystemSettings settings)
    {
        _cfgPath = Path.Combine(dataDir, "optimiser.json");
        _statePath = Path.Combine(dataDir, "optimiser-state.json");
        _settings = settings;
        _cfg = OptimiserConfig.Load(_cfgPath);
        _state = LoadState();
        Recover();
    }

    OptimiserState LoadState()
    {
        try { if (File.Exists(_statePath)) return JsonSerializer.Deserialize<OptimiserState>(File.ReadAllText(_statePath), OptimiserConfig.Json) ?? new(); }
        catch { }
        return new OptimiserState();
    }

    void SaveState() { try { Disk.WriteAtomic(_statePath, JsonSerializer.Serialize(_state, OptimiserConfig.Json)); } catch { } }

    public OptimiserConfig Config { get { lock (_lock) return _cfg; } }

    public void Update(OptimiserConfig next)
    {
        lock (_lock)
        {
            _cfg = next.Normalised();
            _cfg.Save(_cfgPath);
            if (!_cfg.Enabled && _state.Active) Restore(null, "optimiser switched off");
        }
    }

    // ---------------------------------------------------------------- recovery

    /// <summary>Called on start-up: if the last run ended while settings were changed, put them back.</summary>
    void Recover()
    {
        if (!_state.Active && _state.Registry.Count == 0 && _state.Priorities.Count == 0) return;
        Restore(null, "recovering from a previous run");
        _message = "G14 Pilot stopped unexpectedly last time while the optimiser had changed some settings. They've been put back.";
    }

    // ---------------------------------------------------------------- begin / tick / end

    public void Begin(string game, IEnumerable<string> gameProcessNames, bool touchGame, ProfileSet profiles, Action<ControlAction>? sink)
    {
        lock (_lock)
        {
            if (_state.Active) Restore(sink, "new game started");

            profiles.Games.TryGetValue(game, out var p);
            bool on = p?.Optimiser ?? _cfg.Enabled;
            if (!on) return;

            
            _state = new OptimiserState { Active = true, Game = game, GameBar = _state.GameBar };
            _message = "";

            var plannedPrio = new List<(Process Proc, PrioEntry Entry, ProcessPriorityClass Target)>();
            try
            {
                if (_cfg.LowerBackground) PlanBackground(plannedPrio);
                if (_cfg.RaiseGamePriority && touchGame) PlanGame(gameProcessNames, plannedPrio);

                // Write down what we're about to change BEFORE changing it.
                foreach (var (_, e, _) in plannedPrio) _state.Priorities.Add(e);
                if (_cfg.SilenceNotifications) _state.Registry.Add(ReadReg(ToastKey, ToastName));
                SaveState();

                int lowered = 0; bool raised = false;
                foreach (var (proc, entry, target) in plannedPrio)
                {
                    if (TrySetPriority(proc, target)) { if (entry.IsGame) raised = true; else lowered++; }
                    else _state.Priorities.Remove(entry);
                }
                if (_cfg.SilenceNotifications) _settings.SetDword(ToastKey, ToastName, 0);
                SaveState();
                _lastSweep = DateTime.Now;

                var did = new List<string>();
                if (lowered > 0) did.Add($"lowered {lowered} background app{(lowered == 1 ? "" : "s")} to {(_cfg.BackgroundLevel == "idle" ? "idle" : "below normal")} priority");
                if (raised) did.Add("raised the game to high priority");
                if (_cfg.SilenceNotifications) did.Add("muted notification pop-ups");
                sink?.Invoke(new ControlAction(DateTime.Now, "info", 0, 0,
                    "Sonos optimiser: " + (did.Count > 0 ? string.Join(", ", did) : "nothing needed changing") + " (all put back when the game closes)"));
            }
            finally { foreach (var (proc, _, _) in plannedPrio) proc.Dispose(); }
        }
    }

    /// <summary>Every ~60 s while a game runs: catches background apps that started after the game did. Cheap and user-level only.</summary>
    public void Tick(Action<ControlAction>? sink)
    {
        lock (_lock)
        {
            if (!_state.Active || !_cfg.LowerBackground || (DateTime.Now - _lastSweep).TotalSeconds < 60) return;
            _lastSweep = DateTime.Now;

            var planned = new List<(Process Proc, PrioEntry Entry, ProcessPriorityClass Target)>();
            try
            {
                PlanBackground(planned);
                if (planned.Count == 0) return;
                foreach (var (_, e, _) in planned) _state.Priorities.Add(e);
                SaveState();
                int n = 0;
                foreach (var (proc, entry, target) in planned)
                    if (TrySetPriority(proc, target)) n++; else _state.Priorities.Remove(entry);
                SaveState();
                if (n > 0) sink?.Invoke(new ControlAction(DateTime.Now, "info", 0, 0, $"Sonos optimiser: {n} more background app{(n == 1 ? "" : "s")} started, lowered their priority"));
            }
            finally { foreach (var (proc, _, _) in planned) proc.Dispose(); }
        }
    }

    public void End(Action<ControlAction>? sink)
    {
        lock (_lock) { if (_state.Active || _state.Registry.Count > 0 || _state.Priorities.Count > 0) Restore(sink, "game closed"); }
    }

    // ---------------------------------------------------------------- planning

    HashSet<string> BackgroundNames() =>
        new(BuiltIn.Concat(_cfg.ExtraBackground), StringComparer.OrdinalIgnoreCase);

    ProcessPriorityClass BackgroundTarget => _cfg.BackgroundLevel == "idle" ? ProcessPriorityClass.Idle : ProcessPriorityClass.BelowNormal;

    void PlanBackground(List<(Process, PrioEntry, ProcessPriorityClass)> planned)
    {
        var names = BackgroundNames();
        int self = Environment.ProcessId;
        foreach (var p in Process.GetProcesses())
        {
            bool keep = false;
            try
            {
                if (p.Id == self || !names.Contains(p.ProcessName) || _state.Priorities.Any(e => e.Pid == p.Id && e.StartTicks == p.StartTime.Ticks)) continue;
                var current = p.PriorityClass;
                // Only ever LOWER: leave anything already at or below the target alone.
                if (Rank(current) <= Rank(BackgroundTarget)) continue;
                planned.Add((p, new PrioEntry { Pid = p.Id, StartTicks = p.StartTime.Ticks, Name = p.ProcessName, Old = (int)current }, BackgroundTarget));
                keep = true;
            }
            catch { /* exited, or access denied: skip it */ }
            finally { if (!keep) p.Dispose(); }
        }
    }

    void PlanGame(IEnumerable<string> processNames, List<(Process, PrioEntry, ProcessPriorityClass)> planned)
    {
        var names = new HashSet<string>(processNames, StringComparer.OrdinalIgnoreCase);
        if (names.Count == 0) return;
        foreach (var p in Process.GetProcesses())
        {
            bool keep = false;
            try
            {
                if (!names.Contains(p.ProcessName)) continue;
                var current = p.PriorityClass;
                if (Rank(current) >= Rank(ProcessPriorityClass.High)) continue;
                planned.Add((p, new PrioEntry { Pid = p.Id, StartTicks = p.StartTime.Ticks, Name = p.ProcessName, Old = (int)current, IsGame = true }, ProcessPriorityClass.High));
                keep = true;
            }
            catch { }
            finally { if (!keep) p.Dispose(); }
        }
    }

    static int Rank(ProcessPriorityClass c) => c switch
    {
        ProcessPriorityClass.Idle => 0, ProcessPriorityClass.BelowNormal => 1, ProcessPriorityClass.Normal => 2,
        ProcessPriorityClass.AboveNormal => 3, ProcessPriorityClass.High => 4, _ => 5,
    };

    static bool TrySetPriority(Process p, ProcessPriorityClass target)
    {
        try { p.PriorityClass = target; return true; }
        catch { return false; }
    }

    // ---------------------------------------------------------------- restore

    void Restore(Action<ControlAction>? sink, string why)
    {
        int back = 0;
        foreach (var e in _state.Priorities.ToList())
        {
            try
            {
                using var p = Process.GetProcessById(e.Pid);
                if (p.StartTime.Ticks == e.StartTicks && p.ProcessName.Equals(e.Name, StringComparison.OrdinalIgnoreCase))
                { p.PriorityClass = (ProcessPriorityClass)e.Old; back++; }
            }
            catch { /* the process has gone: nothing to restore */ }
        }
        foreach (var r in _state.Registry) WriteBack(r);

        bool hadAny = _state.Priorities.Count > 0 || _state.Registry.Count > 0;
        _state.Priorities.Clear();
        _state.Registry.Clear();
        _state.Active = false;
        SaveState();
        if (hadAny) sink?.Invoke(new ControlAction(DateTime.Now, "restored", 0, 0, $"Sonos optimiser: everything put back ({why})"));
    }

    RegEntry ReadReg(string key, string name)
    {
        int? v = _settings.GetDword(key, name);
        return new RegEntry { Key = key, Name = name, Existed = v.HasValue, Old = v ?? 0 };
    }

    void WriteBack(RegEntry r)
    {
        try { if (r.Existed) _settings.SetDword(r.Key, r.Name, r.Old); else _settings.Delete(r.Key, r.Name); } catch { }
    }

    // ---------------------------------------------------------------- one-time Game Bar tweak (with undo)

    public bool GameBarCaptureOff()
    {
        lock (_lock) return GameBarValues.All(v => _settings.GetDword(v.Key, v.Name) == 0);
    }

    /// <summary>Turns Xbox Game Bar's background recording off (or puts it back). It costs a little performance in every game while it is on.</summary>
    public (bool Ok, string Message) SetGameBarOff(bool off)
    {
        lock (_lock)
        {
            try
            {
                if (off)
                {
                    if (_state.GameBar.Count == 0)
                    {
                        foreach (var (k, n) in GameBarValues) _state.GameBar.Add(ReadReg(k, n));
                        SaveState();   // originals on disk before the change
                    }
                    foreach (var (k, n) in GameBarValues) _settings.SetDword(k, n, 0);
                    return (true, "Game Bar background recording is off. You can undo this any time.");
                }
                foreach (var r in _state.GameBar) WriteBack(r);
                if (_state.GameBar.Count == 0) foreach (var (k, n) in GameBarValues) _settings.Delete(k, n);
                _state.GameBar.Clear();
                SaveState();
                return (true, "Game Bar settings put back as they were.");
            }
            catch (Exception ex) { return (false, "Couldn't change it: " + ex.Message); }
        }
    }

    // ---------------------------------------------------------------- scan + status

    /// <summary>Read-only: what is using CPU or memory right now that you could add to the lower-priority list.</summary>
    public List<ScanItem> Scan()
    {
        var names = BackgroundNames();
        int self = Environment.ProcessId;
        var first = new Dictionary<int, (string Name, TimeSpan Cpu, long Mem)>();
        foreach (var p in Process.GetProcesses())
        {
            try { first[p.Id] = (p.ProcessName, p.TotalProcessorTime, p.WorkingSet64); } catch { }
            finally { p.Dispose(); }
        }
        var sw = Stopwatch.StartNew();
        Thread.Sleep(1200);
        var perName = new Dictionary<string, (double Cpu, long Mem)>(StringComparer.OrdinalIgnoreCase);
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                if (p.Id == self || !first.TryGetValue(p.Id, out var f)) continue;
                double cpu = (p.TotalProcessorTime - f.Cpu).TotalSeconds / sw.Elapsed.TotalSeconds * 100.0 / Environment.ProcessorCount;
                perName.TryGetValue(f.Name, out var acc);
                perName[f.Name] = (acc.Cpu + Math.Max(0, cpu), acc.Mem + p.WorkingSet64);
            }
            catch { }
            finally { p.Dispose(); }
        }
        return perName
            .Where(kv => kv.Value.Cpu >= 1.0 || kv.Value.Mem >= 300L * 1024 * 1024)
            .Select(kv => new ScanItem(kv.Key, Math.Round(kv.Value.Cpu, 1), (int)(kv.Value.Mem / (1024 * 1024)), names.Contains(kv.Key),
                Protected.Contains(kv.Key, StringComparer.OrdinalIgnoreCase) || !IsAllowedName(kv.Key)))
            .OrderByDescending(i => i.CpuPct).ThenByDescending(i => i.MemMb).Take(20).ToList();
    }

    public OptimiserStatus Status()
    {
        lock (_lock)
        {
            var lowered = _state.Priorities.Where(e => !e.IsGame).Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            return new OptimiserStatus(_cfg.Enabled, _state.Active, _state.Active ? _state.Game : "", lowered.Count, lowered,
                _state.Priorities.Any(e => e.IsGame), _state.Registry.Any(r => r.Name == ToastName), GameBarValues.All(v => _settings.GetDword(v.Key, v.Name) == 0),
                _cfg, BuiltIn, _message);
        }
    }

    public IEnumerable<string> ProcessNamesFor(string label, IReadOnlyDictionary<string, string> known) =>
        known.Where(k => k.Value.Equals(label, StringComparison.OrdinalIgnoreCase)).Select(k => k.Key);
}
