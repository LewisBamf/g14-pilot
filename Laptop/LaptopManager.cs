using System.Text.Json;
using System.Xml.Linq;
using G14Pilot.Control;
using G14Pilot.Service;

namespace G14Pilot.Laptop;

public sealed class LaptopConfig
{
    /// <summary>Stop charging at this percentage. 0 = never set here, so left alone.</summary>
    public int ChargeLimit { get; set; }
    /// <summary>One charge to 100%, then back to the limit.</summary>
    public bool FullOnce { get; set; }
    /// <summary>Laptop screen drops to 60 Hz on battery and returns to its best when plugged in.</summary>
    public bool AutoRate { get; set; }
    /// <summary>Rate to go back to after battery (0 = nothing waiting).</summary>
    public int RateBefore { get; set; }
    public int Keyboard { get; set; } = -1;
}

public sealed record BatteryHealth(int DesignMwh, int FullMwh, int Cycles) { public int Percent => DesignMwh > 0 ? Math.Min(100, (int)Math.Round(FullMwh * 100.0 / DesignMwh)) : 0; }
public sealed record PendingRate(string Id, string Name, int Hz, int Before, DateTime Until);

/// <summary>
/// The My laptop page: screens, charge limit, graphics chip and the small switches. Rules that hold everywhere:
/// nothing changes until it's picked, nothing here changes while a game runs, and a new refresh rate undoes itself unless it's confirmed.
/// </summary>
public sealed class LaptopManager : IDisposable
{
    public const int KeepSeconds = 15;

    readonly IAsusDevice _asus;
    readonly IDisplays _displays;
    readonly IKeyboardLight _keys;
    readonly string _path;
    readonly Func<bool> _inGame;
    readonly Action<string, string>? _think;
    readonly object _lock = new();
    LaptopConfig _cfg = new();
    PendingRate? _pending;
    System.Threading.Timer? _undo;
    bool? _unplugged;

    public string Model { get; init; } = "";
    /// <summary>Lets go of the graphics chip (false) or picks it up again (true), so it can be switched off cleanly.</summary>
    public Action<bool>? HoldGpu { get; set; }
    /// <summary>How long to wait for the chip to come and go. Shortened by the self-test.</summary>
    public int GpuWaitMs { get; set; } = 5000;

    public LaptopManager(IAsusDevice asus, IDisplays displays, IKeyboardLight keys, string dataDir, Func<bool> inGame, Action<string, string>? think)
    {
        _asus = asus; _displays = displays; _keys = keys; _inGame = inGame; _think = think;
        _path = Path.Combine(dataDir, "laptop.json");
        try { if (File.Exists(_path)) _cfg = JsonSerializer.Deserialize<LaptopConfig>(File.ReadAllText(_path), ControlConfig.Json) ?? new(); } catch { }
        if (_cfg.ChargeLimit is not 0 and (< 40 or > 100)) _cfg.ChargeLimit = 0;
        if (_cfg.ChargeLimit > 0) _asus.Set(Switch.BatteryLimit, _cfg.FullOnce ? 100 : _cfg.ChargeLimit);    // some firmware forgets it over a restart
    }

    void Save() { try { Disk.WriteAtomic(_path, JsonSerializer.Serialize(_cfg, ControlConfig.Json)); } catch { } }
    public LaptopConfig Config { get { lock (_lock) return _cfg; } }

    // screens

    List<DisplayInfo> _seen = new();
    DateTime _seenAt = DateTime.MinValue;

    /// <summary>The screens, remembered for 20 seconds because monitors are slow to answer. Never asks a monitor anything during a game.</summary>
    public List<DisplayInfo> Displays(bool fresh = false)
    {
        lock (_lock)
        {
            if (!fresh && DateTime.Now - _seenAt < TimeSpan.FromSeconds(20)) return _seen;
            bool game = _inGame();
            var old = _seen;
            _seen = _displays.List(!game).Select(d => d.Brightness is null ? d with { Brightness = old.FirstOrDefault(o => o.Id == d.Id)?.Brightness } : d).ToList();
            _seenAt = DateTime.Now;
            return _seen;
        }
    }

    public PendingRate? Pending { get { lock (_lock) return _pending; } }

    public (bool Ok, string Message) SetRate(string id, int hz)
    {
        lock (_lock)
        {
            if (_inGame()) return (false, "Changing the refresh rate can make a game stutter or minimise, so do it once you’ve closed the game.");
            if (_pending is not null) return (false, "Keep or undo the last change first.");
            var d = Displays(true).FirstOrDefault(x => x.Id == id);
            if (d is null) return (false, "That screen isn’t connected any more.");
            if (!d.Rates.Contains(hz)) return (false, $"{d.Name} doesn’t offer {hz} Hz at this resolution.");
            if (d.Hz == hz) return (true, "");
            if (!_displays.SetRate(id, hz)) return (false, $"Windows didn’t accept {hz} Hz on {d.Name}.");
            _pending = new(id, d.Name, hz, d.Hz, DateTime.Now.AddSeconds(KeepSeconds));
            _undo?.Dispose();
            _undo = new System.Threading.Timer(_ => Undo(), null, KeepSeconds * 1000, Timeout.Infinite);
            _seenAt = DateTime.MinValue;
            return (true, "");
        }
    }

    public void Keep()
    {
        lock (_lock)
        {
            if (_pending is not { } p) return;
            _undo?.Dispose(); _undo = null; _pending = null;
            if (_cfg.RateBefore != 0 && _displays.List(false).Any(d => d.Id == p.Id && d.BuiltIn)) { _cfg.RateBefore = 0; Save(); }   // chosen by hand: don't swap it back later
            _think?.Invoke("act", $"{p.Name} set to {p.Hz} Hz.");
        }
    }

    public void Undo()
    {
        lock (_lock)
        {
            if (_pending is not { } p) return;
            _undo?.Dispose(); _undo = null; _pending = null; _seenAt = DateTime.MinValue;
            _displays.SetRate(p.Id, p.Before);
        }
    }

    public bool SetBrightness(string id, int percent)
    {
        lock (_lock)
        {
            if (!_displays.SetBrightness(id, Math.Clamp(percent, 0, 100))) return false;
            _seen = _seen.Select(d => d.Id == id ? d with { Brightness = percent } : d).ToList();
            return true;
        }
    }

    public void SetAutoRate(bool on)
    {
        lock (_lock)
        {
            _cfg.AutoRate = on;
            if (!on) RestoreRate();
            Save(); _unplugged = null;                 // look at the plug again on the next tick
        }
    }

    void RestoreRate()
    {
        if (_cfg.RateBefore <= 0) return;
        var d = _displays.List(false).FirstOrDefault(x => x.BuiltIn);
        if (d is null) return;                         // lid shut: try again later
        if (d.Rates.Contains(_cfg.RateBefore)) _displays.SetRate(d.Id, _cfg.RateBefore);
        _think?.Invoke("act", $"Laptop screen back to {_cfg.RateBefore} Hz.");
        _cfg.RateBefore = 0; Save(); _seenAt = DateTime.MinValue;
    }

    /// <summary>Called every few seconds with the state of the plug. Screen changes wait until no game is running.</summary>
    public void Tick(bool unplugged, int percent)
    {
        lock (_lock)
        {
            if (_cfg.FullOnce && (percent >= 99 || _cfg.ChargeLimit == 0)) { _cfg.FullOnce = false; Save(); if (_cfg.ChargeLimit > 0) _asus.Set(Switch.BatteryLimit, _cfg.ChargeLimit); }
            if (_unplugged == unplugged || _inGame() || _pending is not null) return;
            _unplugged = unplugged;
            if (!unplugged) { RestoreRate(); return; }
            if (!_cfg.AutoRate || _cfg.RateBefore > 0) return;
            var d = _displays.List(false).FirstOrDefault(x => x.BuiltIn);
            int low = d?.Rates.FirstOrDefault(r => r >= 60) ?? 0;
            if (d is null || low == 0 || d.Hz <= low || !_displays.SetRate(d.Id, low)) return;
            _cfg.RateBefore = d.Hz; Save(); _seenAt = DateTime.MinValue;
            _think?.Invoke("act", $"On battery, so the laptop screen is at {low} Hz.");
        }
    }

    // battery

    public (bool Ok, string Message) SetChargeLimit(int percent)
    {
        lock (_lock)
        {
            if (!_asus.Set(Switch.BatteryLimit, percent)) return (false, "The laptop didn’t accept that charge limit.");
            _cfg.ChargeLimit = percent; _cfg.FullOnce = false; Save();
            return (true, "");
        }
    }

    public (bool Ok, string Message) ChargeFullOnce(bool on)
    {
        lock (_lock)
        {
            if (_cfg.ChargeLimit is 0 or 100) return (false, "There’s no limit to lift.");
            if (!_asus.Set(Switch.BatteryLimit, on ? 100 : _cfg.ChargeLimit)) return (false, "The laptop didn’t accept that.");
            _cfg.FullOnce = on; Save();
            return (true, "");
        }
    }

    BatteryHealth? _health; bool _healthTried;
    readonly object _healthLock = new();            // Windows takes a few seconds over this, and nothing else should wait for it
    public BatteryHealth? Health()
    {
        lock (_healthLock)
        {
            if (_healthTried) return _health;
            _healthTried = true;
            if (Environment.GetEnvironmentVariable("PILOT_SIM_BATTERY_FILE") is not null || !OperatingSystem.IsWindows()) return _health = Simulated ? new(76000, 63800, 214) : null;
            string file = Path.Combine(Path.GetTempPath(), $"g14pilot-battery-{Environment.ProcessId}.xml");
            try { if (Shell.Run("powercfg.exe", $"/batteryreport /xml /output \"{file}\"", 15000) is not null) _health = ParseHealth(File.ReadAllText(file)); }
            catch { }
            finally { try { File.Delete(file); } catch { } }
            return _health;
        }
    }
    public bool Simulated { get; init; }

    public static BatteryHealth? ParseHealth(string xml)
    {
        try
        {
            var b = XDocument.Parse(xml).Descendants().First(e => e.Name.LocalName == "Battery");
            int N(string name) => int.TryParse(b.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value, out var v) ? v : 0;
            var h = new BatteryHealth(N("DesignCapacity"), N("FullChargeCapacity"), N("CycleCount"));
            return h.DesignMwh > 0 && h.FullMwh > 0 ? h : null;
        }
        catch { return null; }
    }

    // graphics chip

    volatile string _gpuBusy = "";
    public string GpuBusy => _gpuBusy;
    /// <summary>on, off, direct (wired to the screen, needs a restart to change) or none.</summary>
    public string GpuState()
    {
        int eco = _asus.Get(Switch.GpuEco), mux = _asus.Get(Switch.GpuMux);
        return mux == 0 ? "direct" : eco == 1 ? "off" : eco == 0 ? "on" : "none";
    }

    /// <summary>Why the chip can't be switched off right now, or null.</summary>
    public string? GpuOffBlocked()
    {
        if (_inGame()) return "A game is running.";
        var d = _displays.List(false).FirstOrDefault(x => !x.BuiltIn && x.Gpu.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));
        return d is null ? null : $"{d.Name} is plugged into it and would go dark.";
    }

    public (bool Ok, string Message) SetGpu(bool on)
    {
        lock (_lock)
        {
            string s = GpuState();
            if (s is "none" or "direct") return (false, "This laptop can’t switch its graphics chip off right now.");
            if (_gpuBusy.Length > 0) return (false, "Still busy with the last change.");
            if (on == (s == "on")) return (true, "");
            if (!on && GpuOffBlocked() is { } why) return (false, why);
            if (on && _inGame()) return (false, "Close the game first.");
            _gpuBusy = on ? "Switching on…" : "Switching off…";
        }
        string msg = "";
        bool ok = false;
        try
        {
            if (!on) HoldGpu?.Invoke(false);
            _asus.Set(Switch.GpuEco, on ? 0 : 1);
            for (int i = 0; i < 10 && !ok; i++) { Thread.Sleep(GpuWaitMs / 10); ok = GpuState() == (on ? "on" : "off"); }
            if (on || !ok)
            {
                if (ok) Thread.Sleep(GpuWaitMs);          // Windows needs a moment to load the driver again
                HoldGpu?.Invoke(true);
            }
            msg = ok ? "" : on ? "It didn’t switch on. Restart the laptop and try again." : "It didn’t switch off: something is probably still using it. Nothing has changed.";
            if (!ok && !on) _asus.Set(Switch.GpuEco, 0);
            _think?.Invoke(ok ? "act" : "warn", ok ? $"NVIDIA graphics switched {(on ? "on" : "off to save power")}." : "NVIDIA graphics: " + msg);
        }
        finally { _gpuBusy = ""; }
        return (ok, msg);
    }

    // small switches

    public int Overdrive() => _asus.Get(Switch.OverdriveSupport) == 1 ? _asus.Get(Switch.Overdrive) : -1;
    public int BootSound() => _asus.Get(Switch.BootSound) is var v and (0 or 1) ? v : -1;
    public bool Toggle(string what, bool on) => what switch
    {
        "overdrive" => Overdrive() >= 0 && _asus.Set(Switch.Overdrive, on ? 1 : 0),
        "bootsound" => BootSound() >= 0 && _asus.Set(Switch.BootSound, on ? 1 : 0),
        _ => false,
    };
    public bool SetKeyboard(int level)
    {
        lock (_lock) { if (!_keys.Set(level)) return false; _cfg.Keyboard = level; Save(); return true; }
    }

    public bool Available => _asus.Available;

    /// <summary>Raw readings for the diagnostics file.</summary>
    public string Describe()
    {
        var w = new StringWriter();
        w.WriteLine($"Model {Model}");
        foreach (var s in Enum.GetValues<Switch>()) w.WriteLine($"{s} = {_asus.Get(s)}");
        foreach (var d in _displays.List(false)) w.WriteLine($"{d.Id} {d.Name} {d.Width}x{d.Height} {d.Hz} Hz of [{string.Join(", ", d.Rates)}] on {d.Gpu}");
        return w.ToString();
    }

    public void Dispose()
    {
        Undo();
        lock (_lock) if (_cfg.RateBefore > 0) RestoreRate();
        _asus.Dispose();
    }

    /// <summary>"ROG Zephyrus G14 GA401QM" and "GA401QM.415": model and BIOS from the registry.</summary>
    public static (string Product, string Model, string Bios) Identify()
    {
        if (!OperatingSystem.IsWindows()) return ("ROG Zephyrus G14 GA401QM", "GA401QM", "415");
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\BIOS");
            string name = (k?.GetValue("SystemProductName") as string ?? "").Split('_')[0].Trim();
            var bios = (k?.GetValue("BIOSVersion") as string ?? "").Split('.');
            return (name, bios.Length > 1 ? bios[0] : name.Split(' ')[^1], bios.Length > 1 ? bios[1] : "");
        }
        catch { return ("", "", ""); }
    }
}
