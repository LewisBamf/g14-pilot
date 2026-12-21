using System.Globalization;
using G14Pilot.Diagnosis;
using G14Pilot.Sensors;

namespace G14Pilot.Logging;

/// <summary>Writes one CSV of readings, one events file and one summary file per game session.</summary>
public sealed class SessionLogger : IDisposable
{
    readonly StreamWriter _csv;
    readonly StreamWriter _events;
    readonly string _summaryPath, _settingsPath, _actionsPath;
    readonly DateTime _start;
    readonly string _game;

    public string CsvPath { get; }

    /// <summary>File stem, also the session's id in the dashboard.</summary>
    public string Id { get; }

    /// <summary>Letters, digits, '_' and '-' only (keeps file names and CSV safe).</summary>
    public static string Safe(string name)
    {
        var clean = new string(name.Select(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-' ? c : '_').ToArray());
        return clean.Length is > 0 and <= 40 ? clean : (clean.Length == 0 ? "Game" : clean[..40]);
    }

    public SessionLogger(string dir, string game, DateTime start)
    {
        Directory.CreateDirectory(dir);
        game = Safe(game);
        _game = game;
        _start = start;
        Id = $"{start:yyyyMMdd_HHmmss}_{game}";
        string stem = Path.Combine(dir, Id);
        CsvPath = stem + ".csv";
        _summaryPath = stem + ".summary.txt";
        _settingsPath = stem + ".settings.json";
        _actionsPath = stem + ".actions.txt";
        _csv = new StreamWriter(CsvPath) { AutoFlush = true };
        _events = new StreamWriter(stem + ".events.txt") { AutoFlush = true };
        _csv.WriteLine("time,elapsed_s,game,cpu_temp_c,gpu_temp_c,cpu_fan_rpm,gpu_fan_rpm,cpu_clock_mhz,cpu_util_pct," +
                       "gpu_clock_mhz,gpu_util_pct,gpu_power_w,gpu_power_limit_w,gpu_throttle,cpu_limit_w");
    }

    static string N(int v) => v == Reading.NA ? "" : v.ToString(CultureInfo.InvariantCulture);
    static string W(int mw) => mw == Reading.NA ? "" : (mw / 1000.0).ToString("F1", CultureInfo.InvariantCulture);

    public void Write(Reading r)
    {
        double elapsed = (r.Time - _start).TotalSeconds;
        _csv.WriteLine(string.Join(',',
            r.Time.ToString("s", CultureInfo.InvariantCulture),
            elapsed.ToString("F0", CultureInfo.InvariantCulture),
            _game,
            N(r.CpuTempC), N(r.GpuTempC), N(r.CpuFanRpm), N(r.GpuFanRpm),
            N(r.CpuClockMhz), N(r.CpuUtilPct), N(r.GpuClockMhz), N(r.GpuUtilPct),
            W(r.GpuPowerMw), W(r.GpuPowerLimitMw),
            r.GpuThrottle == GpuThrottle.None ? "" : r.GpuThrottle.ToString().Replace(", ", "|"),
            N(r.CpuLimitW)));
    }

    public void WriteEvent(string line) => _events.WriteLine(line);

    /// <summary>One governor action per line: seconds-into-session, kind, from W, to W, reason (tab separated).</summary>
    public void WriteAction(double t, string kind, int from, int to, string reason) =>
        File.AppendAllText(_actionsPath, $"{t:F1}\t{kind}\t{from}\t{to}\t{reason.Replace('\t', ' ').Replace('\n', ' ')}\n");

    /// <summary>Firmware settings captured when the session started (read-only snapshot).</summary>
    public void WriteSettings(IReadOnlyList<SettingValue> settings) =>
        File.WriteAllText(_settingsPath, System.Text.Json.JsonSerializer.Serialize(settings.Select(x => new { name = x.Name, id = x.Id, raw = x.Raw, supported = x.Supported })));

    public void WriteSummary(string text) => File.WriteAllText(_summaryPath, text);

    public void Dispose()
    {
        _csv.Dispose();
        _events.Dispose();
    }
}
