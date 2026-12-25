namespace G14Pilot.Sensors;

/// <summary>Real laptop sensors: ASUS ACPI (temps, fans) + NVML (GPU) + PDH (CPU clock/util).</summary>
public sealed class LiveSensors : ISensorSource
{
    readonly AsusAcpiReader _acpi = new();
    NvmlReader _nvml = new();
    readonly PdhCpu _cpu = new();

    public void HoldGpu(bool hold) { _nvml.Dispose(); if (hold) _nvml = new NvmlReader(); }

    public Reading Read()
    {
        var (clock, util) = _cpu.Read();

        int gpuTemp = _acpi.Temp(AsusAcpiReader.TempGpu);
        if (gpuTemp == Reading.NA) gpuTemp = _nvml.Temp();

        return new Reading(
            Time: DateTime.Now,
            CpuTempC: _acpi.Temp(AsusAcpiReader.TempCpu),
            GpuTempC: gpuTemp,
            CpuFanRpm: _acpi.FanRpm(AsusAcpiReader.CpuFan),
            GpuFanRpm: _acpi.FanRpm(AsusAcpiReader.GpuFan),
            CpuClockMhz: clock,
            CpuUtilPct: util,
            GpuClockMhz: _nvml.ClockMhz(),
            GpuUtilPct: _nvml.UtilPct(),
            GpuPowerMw: _nvml.PowerMw(),
            GpuPowerLimitMw: _nvml.PowerLimitMw(),
            GpuThrottle: _nvml.Throttle());
    }

    public IReadOnlyList<SettingValue> ReadSettings()
    {
        var list = new List<SettingValue>();
        if (!_acpi.Connected) return list;
        foreach (var (name, id) in HardwareSettings.All)
        {
            int raw = _acpi.Get(id);
            list.Add(new SettingValue(name, $"0x{id:X8}", raw >= 0 ? raw : -1, raw >= 0));
        }
        return list;
    }

    public string Describe() =>
        $"ASUS ACPI (temps/fans): {(_acpi.Connected ? "connected" : "NOT available (ATKACPI driver missing or access denied)")}\n" +
        $"NVML (GPU clocks/power/throttle): {_nvml.Status}\n" +
        $"Windows counters (CPU clock/util): {(_cpu.Available ? "ok" : "NOT available")}";

    public void Dispose()
    {
        _acpi.Dispose();
        _nvml.Dispose();
        _cpu.Dispose();
    }
}
