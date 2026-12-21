using System.Text;
using G14Pilot.Sensors;

namespace G14Pilot.Diagnosis;

public enum Severity { Info, Warning, Critical }

public sealed record Finding(DateTime Time, string Rule, Severity Severity, string Message);

public sealed class Thresholds
{
    /// <summary>Ryzen mobile boosts until ~95C by design; at/above this we treat the CPU as at its thermal limit.</summary>
    public int CpuHotC { get; set; } = 93;
    /// <summary>GPU temperature we call "near its limit" (laptop RTX slowdown target is up to 87C).</summary>
    public int GpuNearLimitC { get; set; } = 84;
    /// <summary>A clock this far below its recent peak counts as a drop (0.12 = 12%).</summary>
    public double ClockDropFraction { get; set; } = 0.12;
    public int GpuBusyUtilPct { get; set; } = 80;
    public int PeakWindowSeconds { get; set; } = 3600;
}

/// <summary>Numbers about a session so far; the Advisor turns these into suggestions.</summary>
public sealed record SessionStats(
    double Seconds, double AvgCpuC, int MaxCpuC, double CpuHotFrac,
    double AvgGpuC, int MaxGpuC, double GpuThermalFrac, double GpuPlatformThermalFrac, int GpuTempWhileFlagged,
    double GpuBusyFrac, double FanCeilingFrac, int FanMax, bool StartedHot);

/// <summary>
/// Rule engine that turns a stream of readings into plain-English findings.
/// Read-only: it never touches hardware. Rules are heuristics; they say "likely", not "certain".
/// </summary>
public sealed class Diagnoser
{
    readonly Thresholds _t;
    readonly Window _cpuClock, _gpuClock, _fan20 = new(TimeSpan.FromSeconds(20));
    readonly Latch _cpuLimit = new(4, 8), _gpuDrop = new(3, 8), _gpuThermal = new(4, 5), _gpuHw = new(4, 5), _fanCeiling = new(15, 15);
    bool _thermalEmitted, _hwEmitted, _startHotChecked;
    readonly Dictionary<string, Finding> _lastStart = new();

    DateTime? _first, _last, _firstCpuHot, _firstGpuThermal;
    double _seconds, _cpuHotSec, _gpuThermalSec, _gpuBusySec, _platformThermalSec, _fanCeilSec, _startHotSec;
    double _cpuTempSum, _gpuTempSum, _gpuClockBusySum;
    int _cpuTempMax, _gpuTempMax, _gpuClockBusyMin = int.MaxValue, _fanMax, _flagGpuMax;
    readonly Dictionary<string, int> _counts = new();

    public Diagnoser(Thresholds? t = null)
    {
        _t = t ?? new Thresholds();
        var span = TimeSpan.FromSeconds(_t.PeakWindowSeconds);
        _cpuClock = new Window(span);
        _gpuClock = new Window(span);
    }

    public List<Finding> Observe(Reading r)
    {
        var found = new List<Finding>();
        double dt = _last is null ? 0 : Math.Min(5, (r.Time - _last.Value).TotalSeconds);
        _first ??= r.Time;
        _last = r.Time;
        _seconds += dt;
        double sinceStart = (r.Time - _first.Value).TotalSeconds;

        _cpuClock.Add(r.Time, r.CpuClockMhz);
        _gpuClock.Add(r.Time, r.GpuClockMhz);
        int fan = Math.Max(r.CpuFanRpm, r.GpuFanRpm);
        _fan20.Add(r.Time, fan);
        _fanMax = Math.Max(_fanMax, fan);

        bool cpuHot = r.CpuTempC >= _t.CpuHotC;
        bool thermalFlag = r.GpuThrottle.HasFlag(GpuThrottle.SwThermal) || r.GpuThrottle.HasFlag(GpuThrottle.HwThermal);
        bool hwFlag = r.GpuThrottle.HasFlag(GpuThrottle.HwSlowdown) || r.GpuThrottle.HasFlag(GpuThrottle.HwPowerBrake);
        bool gpuBusy = r.GpuUtilPct >= _t.GpuBusyUtilPct;

        // ---- statistics for the end-of-session summary and the Advisor ----
        if (r.CpuTempC > 0) { _cpuTempSum += r.CpuTempC * dt; _cpuTempMax = Math.Max(_cpuTempMax, r.CpuTempC); }
        if (r.GpuTempC > 0) { _gpuTempSum += r.GpuTempC * dt; _gpuTempMax = Math.Max(_gpuTempMax, r.GpuTempC); }
        if (cpuHot) { _cpuHotSec += dt; _firstCpuHot ??= r.Time; }
        if (thermalFlag)
        {
            _gpuThermalSec += dt; _firstGpuThermal ??= r.Time;
            if (r.GpuTempC > 0)
            {
                _flagGpuMax = Math.Max(_flagGpuMax, r.GpuTempC);
                if (r.GpuTempC < _t.GpuNearLimitC - 4) _platformThermalSec += dt;
            }
        }
        if (gpuBusy && r.GpuClockMhz > 0)
        {
            _gpuBusySec += dt;
            _gpuClockBusySum += r.GpuClockMhz * dt;
            _gpuClockBusyMin = Math.Min(_gpuClockBusyMin, r.GpuClockMhz);
        }
        if (sinceStart <= 10 && cpuHot) _startHotSec += dt;
        if (_fanCeiling.Active) _fanCeilSec += dt;

        if (!_startHotChecked && sinceStart >= 10)
        {
            _startHotChecked = true;
            if (_startHotSec >= 8)
                Emit(found, r.Time, "started-hot", Severity.Info,
                    $"The CPU was already at its thermal limit ({r.CpuTempC}\u00B0C) when this session began, so the laptop was heat-soaked or busy before the game started. " +
                    "A cool start would give a few minutes of higher clocks; compare sessions that start from a similar temperature.");
        }

        // ---- rule 1: CPU at its thermal limit and clocks have fallen ----
        int cpuPeak = _cpuClock.Max;
        bool cpuLimited = cpuHot && r.CpuClockMhz > 0 && cpuPeak > 0 &&
                          r.CpuClockMhz <= cpuPeak * (1 - _t.ClockDropFraction);
        var (s, e) = _cpuLimit.Update(cpuLimited, r.Time);
        if (s)
            Emit(found, r.Time, "cpu-thermal-limit", Severity.Warning,
                $"CPU hit its thermal limit ({r.CpuTempC}\u00B0C) and its clock fell to {r.CpuClockMhz} MHz, " +
                $"{Pct(cpuPeak, r.CpuClockMhz)}% below its recent peak ({cpuPeak} MHz). CPU fan {Rpm(r.CpuFanRpm)}. " +
                "This is likely why performance dropped.");
        if (e)
            EmitEnd(found, r.Time, "cpu-thermal-limit", Severity.Info,
                $"CPU clock is back within {(int)(_t.ClockDropFraction * 100)}% of its peak ({r.CpuClockMhz} MHz, {r.CpuTempC}\u00B0C) after {Dur(_cpuLimit.LastDuration)}.");

        // ---- rule 2: GPU clock dropped while busy, with the cause taken from NVML throttle flags ----
        int gpuPeak = _gpuClock.Max;
        bool gpuDrop = gpuBusy && r.GpuClockMhz > 0 && gpuPeak > 0 &&
                       r.GpuClockMhz <= gpuPeak * (1 - _t.ClockDropFraction);
        (s, e) = _gpuDrop.Update(gpuDrop, r.Time);
        if (s)
            Emit(found, r.Time, "gpu-clock-drop", CauseIsThermalOrHw(r) ? Severity.Warning : Severity.Info,
                $"GPU clock fell to {r.GpuClockMhz} MHz ({Pct(gpuPeak, r.GpuClockMhz)}% below its recent peak of {gpuPeak} MHz) " +
                $"at {r.GpuUtilPct}% load. Cause: {GpuCause(r)}.");
        if (e)
            EmitEnd(found, r.Time, "gpu-clock-drop", Severity.Info,
                $"GPU clock is back within {(int)(_t.ClockDropFraction * 100)}% of its peak ({r.GpuClockMhz} MHz, {r.GpuTempC}\u00B0C) after {Dur(_gpuDrop.LastDuration)}.");

        // ---- rule 3/4: authoritative throttle flags; messages are skipped while the clock-drop rule already explains it ----
        (s, e) = _gpuThermal.Update(thermalFlag, r.Time);
        if (s && !_gpuDrop.Active)
        {
            _thermalEmitted = true;
            Emit(found, r.Time, "gpu-thermal-flag", Severity.Warning, ThermalFlagMessage(r));
        }
        if (e && _thermalEmitted)
        {
            _thermalEmitted = false;
            EmitEnd(found, r.Time, "gpu-thermal-flag", Severity.Info, "GPU thermal slowdown flag cleared.");
        }

        (s, e) = _gpuHw.Update(hwFlag, r.Time);
        if (s && !_gpuDrop.Active)
        {
            _hwEmitted = true;
            Emit(found, r.Time, "gpu-hw-slowdown", Severity.Warning,
                "NVIDIA reports a hardware slowdown (power delivery or embedded-controller limit), not a normal thermal or power-cap throttle.");
        }
        if (e && _hwEmitted)
        {
            _hwEmitted = false;
            EmitEnd(found, r.Time, "gpu-hw-slowdown", Severity.Info, "GPU hardware slowdown flag cleared.");
        }

        // ---- rule 5: fans flat-lined at their ceiling while a chip is still hot ----
        bool plateau = _fan20.Max > 0 && (_fan20.Max - _fan20.Min) <= 150;
        bool chipHot = cpuHot || r.GpuTempC >= _t.GpuNearLimitC;
        bool fanCeiling = _fanMax >= 3000 && fan >= 0.97 * _fanMax && plateau && chipHot;
        (s, e) = _fanCeiling.Update(fanCeiling, r.Time);
        if (s)
            Emit(found, r.Time, "fan-ceiling", Severity.Warning,
                $"Fans are at their ceiling (~{fan} RPM) and a chip is still near its limit: cooling capacity is exhausted. " +
                "Only lowering heat output (power limit, undervolt, frame cap) or better cooling will help now.");
        if (e)
            EmitEnd(found, r.Time, "fan-ceiling", Severity.Info, "Cooling has headroom again.");

        return found;
    }

    bool CauseIsThermalOrHw(Reading x) =>
        x.GpuThrottle.HasFlag(GpuThrottle.SwThermal) || x.GpuThrottle.HasFlag(GpuThrottle.HwThermal) ||
        x.GpuThrottle.HasFlag(GpuThrottle.HwSlowdown) || x.GpuThrottle.HasFlag(GpuThrottle.HwPowerBrake);

    bool IsPlatformThermal(Reading r) =>
        (r.GpuThrottle.HasFlag(GpuThrottle.SwThermal) || r.GpuThrottle.HasFlag(GpuThrottle.HwThermal)) &&
        r.GpuTempC > 0 && r.GpuTempC < _t.GpuNearLimitC - 4;

    static string Flags(Reading r) => r.GpuThrottle.ToString().Replace(", ", " + ");

    string ThermalFlagMessage(Reading r) => IsPlatformThermal(r)
        ? $"NVIDIA reports thermal slowdown ({Flags(r)}) while the GPU is only {r.GpuTempC}\u00B0C. The GPU itself isn't hot, so the limit is coming from the " +
          $"platform: the GPU shares cooling with the CPU (now {r.CpuTempC}\u00B0C) and the firmware can cap it, or a firmware temperature target is set low. Cooling the CPU should help."
        : $"NVIDIA reports thermal slowdown ({Flags(r)}) at GPU {r.GpuTempC}\u00B0C (laptop limit is around 87\u00B0C).";

    string GpuCause(Reading r)
    {
        var f = r.GpuThrottle;
        if (IsPlatformThermal(r))
            return $"platform thermal limit ({Flags(r)}): the GPU is only {r.GpuTempC}\u00B0C, but it shares cooling with the CPU ({r.CpuTempC}\u00B0C), so the firmware is capping it";
        if (f.HasFlag(GpuThrottle.SwThermal) || f.HasFlag(GpuThrottle.HwThermal))
            return $"thermal slowdown ({Flags(r)}, GPU {r.GpuTempC}\u00B0C)";
        if (f.HasFlag(GpuThrottle.HwSlowdown) || f.HasFlag(GpuThrottle.HwPowerBrake))
            return "hardware slowdown (power delivery / embedded controller)";
        if (f.HasFlag(GpuThrottle.SwPowerCap))
            return "power limit (held at its power cap; not overheating)";
        return "no throttle flag set (check game load, frame cap or the voltage/frequency curve)";
    }

    void Emit(List<Finding> list, DateTime t, string rule, Severity sev, string msg)
    {
        var f = new Finding(t, rule, sev, msg);
        list.Add(f);
        _lastStart[rule] = f;
        if (sev != Severity.Info) _counts[rule] = _counts.GetValueOrDefault(rule) + 1;
    }

    static void EmitEnd(List<Finding> list, DateTime t, string rule, Severity sev, string msg) =>
        list.Add(new Finding(t, rule, sev, msg));

    /// <summary>Problems that are happening right now (rule latched on), with the message from when each started.</summary>
    public IReadOnlyList<Finding> ActiveFindings()
    {
        var active = new List<Finding>();
        void Add(string rule, bool on) { if (on && _lastStart.TryGetValue(rule, out var f)) active.Add(f); }
        Add("cpu-thermal-limit", _cpuLimit.Active);
        Add("gpu-clock-drop", _gpuDrop.Active);
        Add("gpu-thermal-flag", _gpuThermal.Active && _thermalEmitted);
        Add("gpu-hw-slowdown", _gpuHw.Active && _hwEmitted);
        Add("fan-ceiling", _fanCeiling.Active);
        return active;
    }

    public SessionStats Stats()
    {
        double S(double x) => _seconds > 0 ? x / _seconds : 0;
        return new SessionStats(
            _seconds, S(_cpuTempSum), _cpuTempMax, S(_cpuHotSec),
            S(_gpuTempSum), _gpuTempMax, S(_gpuThermalSec), S(_platformThermalSec), _flagGpuMax,
            S(_gpuBusySec), S(_fanCeilSec), _fanMax, _startHotSec >= 8);
    }

    static int Pct(int peak, int now) => peak <= 0 ? 0 : (int)Math.Round(100.0 * (peak - now) / peak);
    static string Rpm(int rpm) => rpm == Reading.NA ? "n/a" : $"{rpm} RPM";
    internal static string Dur(double sec)
    {
        var ts = TimeSpan.FromSeconds(Math.Max(0, sec));
        return ts.TotalHours >= 1 ? $"{(int)ts.TotalHours}h {ts.Minutes}m" :
               ts.TotalMinutes >= 1 ? $"{(int)ts.TotalMinutes}m {ts.Seconds:00}s" : $"{ts.Seconds}s";
    }

    public string Summary(string game)
    {
        double S(double x) => _seconds > 0 ? x / _seconds : 0;
        string at(DateTime? t) => t is null || _first is null ? "never" : $"first at {Dur((t.Value - _first.Value).TotalSeconds)}";

        var sb = new StringBuilder();
        sb.AppendLine($"Session summary: {game} ({Dur(_seconds)})");
        sb.AppendLine($"CPU temp: avg {S(_cpuTempSum):F0}, max {_cpuTempMax} \u00B0C; at/above {_t.CpuHotC}\u00B0C for {Dur(_cpuHotSec)} ({100 * S(_cpuHotSec):F0}%), {at(_firstCpuHot)}");
        sb.AppendLine($"GPU temp: avg {S(_gpuTempSum):F0}, max {_gpuTempMax} \u00B0C");
        sb.AppendLine($"GPU thermal slowdown: {Dur(_gpuThermalSec)} ({100 * S(_gpuThermalSec):F0}%), {at(_firstGpuThermal)}" +
                      (_platformThermalSec > 0 ? $"; {Dur(_platformThermalSec)} of it with the GPU itself under {_t.GpuNearLimitC - 4}\u00B0C (platform-driven)" : ""));
        if (_gpuBusySec > 0)
            sb.AppendLine($"GPU clock under load: avg {_gpuClockBusySum / _gpuBusySec:F0}, min {_gpuClockBusyMin} MHz");
        sb.AppendLine($"Fan max: {(_fanMax > 0 ? _fanMax + " RPM" : "n/a")}" + (_fanCeilSec > 0 ? $"; at its ceiling with a chip still hot for {Dur(_fanCeilSec)}" : ""));
        if (_startHotSec >= 8) sb.AppendLine("Started hot: yes (CPU was already at its limit in the first 10 s)");
        sb.AppendLine(_counts.Count == 0
            ? "Findings: none"
            : "Findings: " + string.Join(", ", _counts.Select(kv => $"{kv.Key} x{kv.Value}")));
        return sb.ToString();
    }

    // ---- helpers ----

    sealed class Window(TimeSpan span)
    {
        readonly Queue<(DateTime t, int v)> _q = new();
        public void Add(DateTime t, int v)
        {
            if (v >= 0) _q.Enqueue((t, v));
            while (_q.Count > 0 && t - _q.Peek().t > span) _q.Dequeue();
        }
        public int Max => _q.Count == 0 ? -1 : _q.Max(x => x.v);
        public int Min => _q.Count == 0 ? -1 : _q.Min(x => x.v);
    }

    /// <summary>Debounce: becomes active after the condition holds for onSec, inactive after it is false for offSec.</summary>
    sealed class Latch(double onSec, double offSec)
    {
        DateTime? _condSince, _clearSince, _activeSince;
        public bool Active { get; private set; }
        public double LastDuration { get; private set; }

        public (bool started, bool ended) Update(bool cond, DateTime now)
        {
            if (!Active)
            {
                if (!cond) { _condSince = null; return (false, false); }
                _condSince ??= now;
                if ((now - _condSince.Value).TotalSeconds < onSec) return (false, false);
                Active = true; _activeSince = _condSince; _clearSince = null;
                return (true, false);
            }

            if (cond) { _clearSince = null; return (false, false); }
            _clearSince ??= now;
            if ((now - _clearSince.Value).TotalSeconds < offSec) return (false, false);
            Active = false; _condSince = null;
            LastDuration = (now - _activeSince!.Value).TotalSeconds;
            return (false, true);
        }
    }
}
