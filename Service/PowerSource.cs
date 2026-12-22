using System.Runtime.InteropServices;
using System.Text.Json;
using G14Pilot.Control;

namespace G14Pilot.Service;

public sealed record BatteryStatus(bool Enabled, bool OnBattery, int Percent, bool Active);

/// <summary>Knows whether the laptop is unplugged, and remembers whether battery mode is switched on.</summary>
public sealed class PowerSource
{
    sealed class Config { public bool Enabled { get; set; } = true; }

    readonly string _path;
    Config _cfg = new();

    public PowerSource(string dataDir)
    {
        _path = Path.Combine(dataDir, "battery.json");
        try { if (File.Exists(_path)) _cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(_path), ControlConfig.Json) ?? new(); } catch { }
    }

    public bool Enabled => _cfg.Enabled;
    public void SetEnabled(bool on) { _cfg.Enabled = on; try { Disk.WriteAtomic(_path, JsonSerializer.Serialize(_cfg, ControlConfig.Json)); } catch { } }

    /// <summary>(running on battery?, charge in % or -1). Anything unknown counts as plugged in, so nothing is changed on a guess.</summary>
    public static (bool OnBattery, int Percent) Read()
    {
        if (Environment.GetEnvironmentVariable("PILOT_SIM_BATTERY_FILE") is { } sim) return (File.Exists(sim), 64);   // test hook
        if (!OperatingSystem.IsWindows()) return (false, -1);
        try
        {
            if (!GetSystemPowerStatus(out var s)) return (false, -1);
            return (s.ACLineStatus == 0, s.BatteryLifePercent <= 100 ? s.BatteryLifePercent : -1);
        }
        catch { return (false, -1); }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct SystemPowerStatus { public byte ACLineStatus, BatteryFlag, BatteryLifePercent, SystemStatusFlag; public int BatteryLifeTime, BatteryFullLifeTime; }
    [DllImport("kernel32.dll")] static extern bool GetSystemPowerStatus(out SystemPowerStatus s);
}
