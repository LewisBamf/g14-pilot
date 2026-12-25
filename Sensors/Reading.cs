namespace G14Pilot.Sensors;

[Flags]
public enum GpuThrottle : ulong
{
    None = 0,
    GpuIdle = 0x1,
    AppClocks = 0x2,
    SwPowerCap = 0x4,
    HwSlowdown = 0x8,
    SyncBoost = 0x10,
    SwThermal = 0x20,
    HwThermal = 0x40,
    HwPowerBrake = 0x80,
    DisplayClock = 0x100,
}

/// <summary>One sensor snapshot. Any field a sensor couldn't provide is <see cref="NA"/> (-1).</summary>
public readonly record struct Reading(
    DateTime Time,
    int CpuTempC,
    int GpuTempC,
    int CpuFanRpm,
    int GpuFanRpm,
    int CpuClockMhz,
    int CpuUtilPct,
    int GpuClockMhz,
    int GpuUtilPct,
    int GpuPowerMw,
    int GpuPowerLimitMw,
    GpuThrottle GpuThrottle,
    int CpuLimitW = -1)
{
    public const int NA = -1;
}

public interface ISensorSource : IDisposable
{
    Reading Read();

    /// <summary>Lets go of the graphics chip, or picks it up again, around switching it off and on.</summary>
    void HoldGpu(bool hold) { }

    /// <summary>Human-readable status of each sensor (what works, what doesn't).</summary>
    string Describe();

    /// <summary>Current firmware settings (read-only). Empty when the sensor source can't read them.</summary>
    IReadOnlyList<SettingValue> ReadSettings() => Array.Empty<SettingValue>();
}
