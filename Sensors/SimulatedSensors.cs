namespace G14Pilot.Sensors;

/// <summary>
/// Deterministic fake 25-minute gaming session with a heat-soak, for testing the diagnoser without the laptop.
/// 1 second of virtual time per Read().
/// </summary>
public sealed class SimulatedSensors : ISensorSource
{
    public const int DurationSeconds = 1500;
    readonly string _scenario;
    int _t;

    /// <summary>Length of this scenario in seconds.</summary>
    public int Duration => _scenario == "rocketleague" ? 281 : DurationSeconds;
    readonly DateTime _start;

    /// <param name="scenario">"heatsoak" (default), "rocketleague" (shaped like a real 4m41s G14 session) or "loading" (quiet for 25 s, then busy).</param>
    public SimulatedSensors(DateTime? start = null, string scenario = "heatsoak")
    {
        _start = start ?? new DateTime(2026, 12, 19, 21, 0, 0);
        _scenario = scenario;
    }

    /// <summary>For the "boostfall" scenario: the CPU clock cap in force (0 = none), so a cap actually calms the pretend CPU.</summary>
    public Func<int>? CapProvider { get; set; }
    double _bfTemp = 60; bool _bfThrottled;

    /// <summary>A CPU that boosts to 3800 MHz, hits 95 C, falls to 1800 until 90 C, and repeats; a cap near 3000 MHz holds it steady.</summary>
    Reading ReadBoostFall(int t)
    {
        int cap = CapProvider?.Invoke() ?? 0;
        int clock = _bfThrottled ? 1800 : Math.Min(3800, cap > 0 ? cap : 3800);
        double teq = 91 + 0.02125 * (clock - 3000);
        _bfTemp += (teq - _bfTemp) / 40.0;
        if (_bfTemp >= 95) _bfThrottled = true; else if (_bfThrottled && _bfTemp <= 90) _bfThrottled = false;
        return new Reading(_start.AddSeconds(t), (int)Math.Round(_bfTemp), (int)Math.Round(55 + 11.0 * Math.Min(t, 900) / 900), 6200, 6000,
            clock, 92, 1700, 90, 70000, 80000, GpuThrottle.None);
    }

    public Reading Read()
    {
        if (_scenario == "boostfall") return ReadBoostFall(_t++);
        if (_scenario == "rocketleague") return ReadRocketLeague(_t++);
        var r = ReadHeatSoak(_t);
        // "loading": quiet for the first 25 s (launcher / loading screen), then flat out like a game
        if (_scenario == "loading") r = r with { CpuUtilPct = _t < 25 ? 12 : 90, GpuUtilPct = _t < 25 ? 5 : 97 };
        // "dip": busy for 30 s, a quiet 30 s (a loading screen), then busy again
        if (_scenario == "dip") r = r with { CpuUtilPct = _t is >= 30 and < 60 ? 14 : 92, GpuUtilPct = _t is >= 30 and < 60 ? 8 : 97 };
        _t++;
        return CapProvider?.Invoke() is > 0 and var cap && r.CpuClockMhz > cap ? r with { CpuClockMhz = cap } : r;
    }

    /// <summary>
    /// CPU pinned at ~95C from the first second, clock sagging at ~1 minute; GPU flagged "thermal slowdown"
    /// from ~1m40 while only 55-66C: the shape of a real session on a heat-soaked G14.
    /// </summary>
    Reading ReadRocketLeague(int t)
    {
        double wobble = Math.Sin(t / 5.0);
        int cpuTemp = (int)Math.Round(95 + wobble * 0.9);
        int cpuClock = t < 61 ? 3550 + (int)(30 * wobble) : t < 81 ? (int)(3550 - (t - 61) * 49) : 2580 + (int)(40 * wobble);
        int fan = Math.Min(7200, 6900 + t * 3);

        int gpuTemp = (int)Math.Round(55 + 11.0 * t / 281);
        bool flagged = t >= 99 && t < 264;
        bool dip = t >= 224 && t < 236;            // brief lull in load
        int gpuUtil = dip ? 70 : 84;
        int gpuClock = !flagged ? 1785 - (t % 7) * 3 : t < 151 ? 1785 - (t - 99) * 9 : (dip ? 1330 : 1300 + (int)(10 * wobble));

        return new Reading(
            Time: _start.AddSeconds(t),
            CpuTempC: cpuTemp, GpuTempC: gpuTemp,
            CpuFanRpm: fan, GpuFanRpm: Math.Min(7000, fan - 200),
            CpuClockMhz: cpuClock, CpuUtilPct: 58,
            GpuClockMhz: gpuClock, GpuUtilPct: gpuUtil,
            GpuPowerMw: flagged ? 52000 : 72000, GpuPowerLimitMw: 80000,
            GpuThrottle: flagged ? GpuThrottle.SwThermal : GpuThrottle.None);
    }

    Reading ReadHeatSoak(int t)
    {
        double wobble = Math.Sin(t / 7.0);

        // CPU heats to its ~95C boost ceiling around minute 5, then clocks sag.
        int cpuTemp = (int)Math.Round(t < 300 ? 60 + 35.0 * t / 300 : 95 + wobble);
        int cpuClock = (int)Math.Round(t < 290 ? 4300 + 30 * wobble : 3300 + 60 * wobble);

        // GPU heats more slowly; hits the ~87C thermal slowdown near minute 8, user caps FPS at ~minute 18.
        bool capped = t >= 1100;
        int gpuTemp = (int)Math.Round(capped ? Math.Max(74, 87 - (t - 1100) / 10.0) : t < 480 ? 55 + 32.0 * t / 480 : 86.5 + wobble / 2);
        bool gpuThermal = !capped && t >= 480;
        int gpuClock = (int)Math.Round(capped ? 1600 : gpuThermal ? 1350 + 20 * wobble : 1700 + 15 * wobble);
        int gpuUtil = capped ? 72 : 98;

        var flags = GpuThrottle.None;
        if (!capped && t > 60 && t % 10 < 7) flags |= GpuThrottle.SwPowerCap;   // normal at full load
        if (gpuThermal) flags |= GpuThrottle.SwThermal;

        int fan = (int)Math.Round(Math.Min(6200, 2800 + 3400.0 * t / 420));
        if (capped) fan = Math.Max(3600, fan - (t - 1100) * 8);

        return new Reading(
            Time: _start.AddSeconds(t),
            CpuTempC: cpuTemp,
            GpuTempC: gpuTemp,
            CpuFanRpm: fan,
            GpuFanRpm: fan,
            CpuClockMhz: cpuClock,
            CpuUtilPct: 62,
            GpuClockMhz: gpuClock,
            GpuUtilPct: gpuUtil,
            GpuPowerMw: gpuThermal ? 68000 : 80000,
            GpuPowerLimitMw: 80000,
            GpuThrottle: flags);
    }

    public IReadOnlyList<SettingValue> ReadSettings() => new SettingValue[]
    {
        new("Performance mode (0 balanced, 1 turbo, 2 silent)", "0x00120075", 1, true),
        new("CPU sustained power limit, SPL (W)", "0x001200A3", 70, true),
        new("CPU slow boost limit, sPPT (W)", "0x001200A0", 70, true),
        new("CPU fast boost limit, fPPT (W)", "0x001200C1", 0, false),
        new("GPU dynamic boost (W)", "0x001200C0", 15, true),
        new("GPU temperature target (C)", "0x001200C2", 87, true),
    };

    public string Describe() => "SIMULATED sensors (no hardware access)";
    public void Dispose() { }
}
