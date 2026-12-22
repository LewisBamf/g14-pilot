using G14Pilot.Diagnosis;
using G14Pilot.Sensors;

namespace G14Pilot.Web;

/// <summary>Column-oriented time series (compact JSON, easy to chart). Missing sensor values are null.</summary>
public sealed class SeriesDto
{
    public List<double> T { get; } = new();
    public List<int?> CpuTemp { get; } = new();
    public List<int?> GpuTemp { get; } = new();
    public List<int?> CpuFan { get; } = new();
    public List<int?> GpuFan { get; } = new();
    public List<int?> CpuClock { get; } = new();
    public List<int?> CpuUtil { get; } = new();
    public List<int?> GpuClock { get; } = new();
    public List<int?> GpuUtil { get; } = new();
    public List<double?> GpuPower { get; } = new();
    public List<double?> GpuLimit { get; } = new();
    public List<int?> CpuLimit { get; } = new();
    public List<long> GpuThrottle { get; } = new();

    static int? N(int v) => v == Reading.NA ? null : v;
    static double? W(int mw) => mw == Reading.NA ? null : Math.Round(mw / 1000.0, 1);

    /// <summary>For the main screen: a thinned temperature trace, and just the latest value of everything else.</summary>
    public static SeriesDto Lite(IReadOnlyList<Reading> rows, DateTime t0)
    {
        if (rows.Count == 0) return new();
        var s = From(new[] { rows[^1] }, t0);
        s.T.Clear(); s.CpuTemp.Clear(); s.GpuTemp.Clear();
        int stride = Math.Max(1, (rows.Count + 119) / 120);
        for (int i = (rows.Count - 1) % stride; i < rows.Count; i += stride)      // counted from the end, so the newest reading is always in
        {
            s.T.Add(Math.Round((rows[i].Time - t0).TotalSeconds, 1)); s.CpuTemp.Add(N(rows[i].CpuTempC)); s.GpuTemp.Add(N(rows[i].GpuTempC));
        }
        return s;
    }

    public static SeriesDto From(IReadOnlyList<Reading> rows, DateTime t0, int maxPoints = 1200)
    {
        var s = new SeriesDto();
        if (rows.Count == 0) return s;
        int stride = Math.Max(1, (int)Math.Ceiling(rows.Count / (double)maxPoints));

        for (int i = 0; i < rows.Count; i += stride)
        {
            Add(rows[i]);
            if (i + stride >= rows.Count && i != rows.Count - 1) Add(rows[^1]); // always keep the final point
        }
        return s;

        void Add(Reading r)
        {
            s.T.Add(Math.Round((r.Time - t0).TotalSeconds, 1));
            s.CpuTemp.Add(N(r.CpuTempC)); s.GpuTemp.Add(N(r.GpuTempC));
            s.CpuFan.Add(N(r.CpuFanRpm)); s.GpuFan.Add(N(r.GpuFanRpm));
            s.CpuClock.Add(N(r.CpuClockMhz)); s.CpuUtil.Add(N(r.CpuUtilPct));
            s.GpuClock.Add(N(r.GpuClockMhz)); s.GpuUtil.Add(N(r.GpuUtilPct));
            s.GpuPower.Add(W(r.GpuPowerMw)); s.GpuLimit.Add(W(r.GpuPowerLimitMw));
            s.CpuLimit.Add(N(r.CpuLimitW));
            s.GpuThrottle.Add((long)r.GpuThrottle);
        }
    }
}

public sealed record FindingDto(double T, string Rule, string Severity, string Message)
{
    public static FindingDto From(Finding f, DateTime t0) =>
        new(Math.Round((f.Time - t0).TotalSeconds, 1), f.Rule, f.Severity.ToString().ToLowerInvariant(), f.Message);
}

public sealed record LiveDto
{
    public bool Running { get; init; }
    public string? SessionId { get; init; }
    public string? Game { get; init; }
    public DateTime? Start { get; init; }
    public double ElapsedSec { get; init; }
    public SeriesDto Series { get; init; } = new();
    public List<FindingDto> Findings { get; init; } = new();
    public List<FindingDto> Active { get; init; } = new();
    public string Sensors { get; init; } = "";
    public List<DialDto> Dials { get; init; } = new();
    public List<SuggestionDto> Suggestions { get; init; } = new();
    public G14Pilot.Control.ControlStatus? Control { get; init; }
    public List<ActionDto> Actions { get; init; } = new();
    public G14Pilot.Fans.FanStatus? Fans { get; init; }
    public IdleDto? Idle { get; init; }
    public List<ThoughtDto> Thoughts { get; init; } = new();
    public List<InsightDto> Insights { get; init; } = new();
    public string SonosState { get; init; } = "waiting";
    public G14Pilot.Clocks.ClockStatus? Clock { get; init; }
    public G14Pilot.Fps.FpsSnapshot? Fps { get; init; }
    public G14Pilot.Gpu.GpuStatus? Gpu { get; init; }
    public G14Pilot.Service.BatteryStatus? Battery { get; init; }
    /// <summary>"Back to stock" was pressed and nothing has been switched back on yet.</summary>
    public bool Stock { get; init; }
    public G14Pilot.Service.ReportDto? Report { get; init; }
    public G14Pilot.Service.UpdateStatus? Update { get; init; }
}

public sealed record ThoughtDto(string Time, string Kind, string Text);
public sealed record InsightDto(string Id, string Kind, string Severity, string Title, string Detail);
/// <summary>Plain temperatures/fan speeds for when no game is running (so the dashboard is never empty).</summary>
public sealed record IdleDto(int CpuTemp, int GpuTemp, int CpuRpm, int GpuRpm);

public sealed record SessionMeta(
    string Id, string Game, DateTime Start, double DurationSec, int CpuMaxC, int GpuMaxC, int Findings, string? Note);

public sealed record SessionDetail(
    SessionMeta Meta, string Summary, SeriesDto Series, List<FindingDto> Findings,
    List<SuggestionDto> Suggestions, List<SettingDto>? Settings, List<ActionDto> Actions);

public sealed record ActionDto(double T, string Kind, int FromW, int ToW, string Reason);

public sealed record SuggestionDto(string Severity, string Title, string Detail);

public sealed record SettingDto(string Name, string Id, int Raw, bool Supported);

/// <summary>One dial on the Live page. Zone is good / warn / bad / idle.</summary>
public sealed record DialDto(
    string Key, string Label, string Unit, double? Value, double Min, double Max,
    string Mode, double? WarnAt, double? BadAt, string Zone,
    double? Avg, double? Normal, double? Worst, string WorstZone, List<FindingDto> Info);
