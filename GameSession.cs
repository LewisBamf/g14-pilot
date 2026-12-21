using G14Pilot.Control;
using G14Pilot.Diagnosis;
using G14Pilot.Logging;
using G14Pilot.Sensors;
using G14Pilot.Service;

namespace G14Pilot;

/// <summary>One game session: CSV log + diagnoser + in-memory recent history for the dashboard.</summary>
public sealed class GameSession : IDisposable
{
    const int MaxRecent = 1200; // ~20 minutes at 1 Hz

    readonly SessionLogger _log;
    readonly Diagnoser _diag;
    readonly bool _echo, _verbose;
    readonly List<Reading> _recent = new();

    public string Id => _log.Id;
    public string Game { get; }
    public DateTime Start { get; }
    public Reading? Latest { get; private set; }
    public List<Finding> Findings { get; } = new();
    public List<ControlAction> Actions { get; } = new();

    // dial statistics (clocks only count while the chip is actually busy)
    public RunningStat CpuTemp { get; } = new();
    public RunningStat GpuTemp { get; } = new();
    public RunningStat CpuClock { get; } = new();
    public RunningStat GpuClock { get; } = new();
    public SessionStats Stats() => _diag.Stats();
    public IReadOnlyList<Finding> Active => _diag.ActiveFindings();

    public GameSession(string dir, string game, DateTime start, Thresholds t, bool echo = true, bool verbose = false,
                       IReadOnlyList<SettingValue>? settings = null)
    {
        Game = SessionLogger.Safe(game);
        Start = start;
        _echo = echo;
        _verbose = verbose;
        _log = new SessionLogger(dir, game, start);
        _diag = new Diagnoser(t);
        if (settings is { Count: > 0 }) _log.WriteSettings(settings);
        if (_echo) Console.WriteLine($"[{Game}] session started, logging to {_log.CsvPath}");
    }

    public void Observe(Reading r)
    {
        Latest = r;
        CpuTemp.Add(r.CpuTempC);
        GpuTemp.Add(r.GpuTempC);
        if (r.CpuUtilPct >= 40) CpuClock.Add(r.CpuClockMhz);
        if (r.GpuUtilPct >= 50) GpuClock.Add(r.GpuClockMhz);
        _recent.Add(r);
        if (_recent.Count > MaxRecent) _recent.RemoveRange(0, _recent.Count - MaxRecent);

        _log.Write(r);
        if (_echo && _verbose) Console.WriteLine(Format(r));

        foreach (var f in _diag.Observe(r))
        {
            Findings.Add(f);
            string tag = f.Severity switch { Severity.Critical => "CRIT", Severity.Warning => "WARN", _ => "info" };
            string line = $"[{Diagnoser.Dur((f.Time - Start).TotalSeconds),7}] {tag} {f.Rule}: {f.Message}";
            _log.WriteEvent(line);
            if (_echo) Console.WriteLine(line);
        }
    }

    public void RecordAction(ControlAction a)
    {
        Actions.Add(a);
        _log.WriteAction((a.Time - Start).TotalSeconds, a.Kind, a.FromW, a.ToW, a.Reason);
        if (_echo) Console.WriteLine($"[{Diagnoser.Dur((a.Time - Start).TotalSeconds),7}] CTRL {a.Kind}: {a.FromW} -> {a.ToW} W. {a.Reason}");
    }

    /// <summary>Readings from the last <paramref name="windowSec"/> seconds (by sensor time).</summary>
    public List<Reading> Recent(int windowSec)
    {
        if (_recent.Count == 0) return new();
        var cutoff = _recent[^1].Time.AddSeconds(-windowSec);
        return _recent.Where(r => r.Time >= cutoff).ToList();
    }

    static string Format(Reading r) =>
        $"{r.Time:HH:mm:ss} CPU {r.CpuTempC}C {r.CpuClockMhz}MHz | GPU {r.GpuTempC}C {r.GpuClockMhz}MHz {r.GpuUtilPct}% | fans {r.CpuFanRpm}/{r.GpuFanRpm} | {r.GpuThrottle}";

    public void Dispose()
    {
        string summary = _diag.Summary(Game);
        _log.WriteSummary(summary);
        if (_echo) Console.WriteLine(summary);
        _log.Dispose();
    }
}
