using G14Pilot.Diagnosis;
using G14Pilot.Sensors;
using G14Pilot.Web;

namespace G14Pilot.Service;

/// <summary>Builds the "clear from a glance" dials: value, zone colour, and the three reference marks.</summary>
public static class Dials
{
    public static List<DialDto> Build(GameSession s, Thresholds t)
    {
        var r = s.Latest;
        var recent = s.Recent(60);
        var info = s.Active;
        var dials = new List<DialDto>();

        // ---- temperatures: high is bad; "normal" mark = first reading of the session ----
        dials.Add(TempDial("cpuTemp", "CPU temperature", r?.CpuTempC, s.CpuTemp, recent.Select(x => x.CpuTempC), 30, 105, 88, t.CpuHotC,
            Pick(info, "cpu-thermal-limit", "fan-ceiling")));
        dials.Add(TempDial("gpuTemp", "GPU temperature", r?.GpuTempC, s.GpuTemp, recent.Select(x => x.GpuTempC), 30, 100, t.GpuNearLimitC - 6, t.GpuNearLimitC,
            Pick(info, "gpu-thermal-flag", "fan-ceiling")));

        // ---- clocks: low is bad; "normal" mark = best sustained clock this session ----
        dials.Add(ClockDial("cpuClock", "CPU clock", r?.CpuClockMhz, r?.CpuUtilPct ?? -1, 40, s.CpuClock,
            recent.Where(x => x.CpuUtilPct >= 40).Select(x => x.CpuClockMhz), t, Pick(info, "cpu-thermal-limit")));
        dials.Add(ClockDial("gpuClock", "GPU clock", r?.GpuClockMhz, r?.GpuUtilPct ?? -1, 50, s.GpuClock,
            recent.Where(x => x.GpuUtilPct >= 50).Select(x => x.GpuClockMhz), t, Pick(info, "gpu-clock-drop", "gpu-thermal-flag", "gpu-hw-slowdown")));
        return dials;
    }

    static List<FindingDto> Pick(IReadOnlyList<Finding> active, params string[] rules) =>
        active.Where(f => rules.Contains(f.Rule))
              .Select(f => new FindingDto(0, f.Rule, f.Severity.ToString().ToLowerInvariant(), f.Message)).ToList();

    static string HighBad(double v, double warn, double bad) => v >= bad ? "bad" : v >= warn ? "warn" : "good";
    static string LowBad(double v, double warn, double bad) => v <= bad ? "bad" : v <= warn ? "warn" : "good";

    static DialDto TempDial(string key, string label, int? now, RunningStat stat, IEnumerable<int> recent,
                            double min, double max, double warn, double bad, List<FindingDto> info)
    {
        double? value = now is > 0 ? now : null;
        var valid = recent.Where(v => v > 0).ToList();
        double? worst = valid.Count > 0 ? valid.Max() : null;
        return new DialDto(key, label, "\u00B0C", value, min, max, "high-bad", warn, bad,
            value is null ? "idle" : HighBad(value.Value, warn, bad),
            stat.Avg, stat.First, worst, worst is null ? "idle" : HighBad(worst.Value, warn, bad), info);
    }

    static DialDto ClockDial(string key, string label, int? now, int util, int busyUtil, RunningStat stat,
                             IEnumerable<int> recentBusy, Thresholds t, List<FindingDto> info)
    {
        double? normal = stat.BestSustained;
        double max = normal is null ? 5000 : Math.Ceiling(normal.Value * 1.15 / 250) * 250;
        double? warn = normal * (1 - t.ClockDropFraction);
        double? bad = normal * (1 - 2 * t.ClockDropFraction);
        double? value = now is > 0 ? now : null;

        string zone = value is null || normal is null || util < busyUtil ? "idle" : LowBad(value.Value, warn!.Value, bad!.Value);
        var valid = recentBusy.Where(v => v > 0).ToList();
        double? worst = valid.Count > 0 && normal is not null ? valid.Min() : null;
        string worstZone = worst is null ? "idle" : LowBad(worst.Value, warn!.Value, bad!.Value);

        return new DialDto(key, label, "MHz", value, 0, max, "low-bad", warn, bad, zone,
            stat.Avg, normal, worst, worstZone, info);
    }
}
