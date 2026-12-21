using System.Globalization;
using System.Text.RegularExpressions;
using G14Pilot.Diagnosis;
using G14Pilot.Sensors;

namespace G14Pilot.Web;

/// <summary>Reads finished (and in-progress) session CSVs from the log folder and re-runs the diagnoser over them.</summary>
public sealed partial class SessionStore
{
    readonly string _dir;
    readonly Thresholds _t;
    readonly Dictionary<string, (long len, DateTime stamp, SessionMeta meta)> _cache = new();

    public SessionStore(string dir, Thresholds t) { _dir = dir; _t = t; }

    [GeneratedRegex("^[A-Za-z0-9_\\-]{1,120}$")]
    private static partial Regex IdPattern();

    public static bool ValidId(string id) => IdPattern().IsMatch(id);

    string Path_(string id, string ext) => Path.Combine(_dir, id + ext);

    public List<SessionMeta> List()
    {
        var result = new List<SessionMeta>();
        if (!Directory.Exists(_dir)) return result;

        foreach (var file in Directory.EnumerateFiles(_dir, "*.csv"))
        {
            string id = Path.GetFileNameWithoutExtension(file);
            if (!ValidId(id)) continue;
            try
            {
                var info = new FileInfo(file);
                if (_cache.TryGetValue(id, out var c) && c.len == info.Length && c.stamp == info.LastWriteTimeUtc)
                {
                    result.Add(c.meta with { Note = ReadNote(id) });
                    continue;
                }
                var (game, rows) = ReadCsv(file);
                if (rows.Count == 0) continue;
                var (meta, _, _, _) = Analyse(id, game, rows);
                _cache[id] = (info.Length, info.LastWriteTimeUtc, meta);
                result.Add(meta);
            }
            catch (IOException) { /* being written right now; skip this poll */ }
        }
        return result.OrderByDescending(m => m.Start).ToList();
    }

    public SessionDetail? Load(string id)
    {
        if (!ValidId(id) || !File.Exists(Path_(id, ".csv"))) return null;
        var (game, rows) = ReadCsv(Path_(id, ".csv"));
        if (rows.Count == 0) return null;
        var (meta, findings, summary, stats) = Analyse(id, game, rows);
        var t0 = rows[0].Time;
        return new SessionDetail(
            meta, summary, SeriesDto.From(rows, t0),
            findings.Select(f => FindingDto.From(f, t0)).ToList(),
            Advisor.From(stats).Select(x => new SuggestionDto(x.Severity, x.Title, x.Detail)).ToList(),
            ReadSettings(id),
            ReadActions(id));
    }

    public bool Delete(string id)
    {
        if (!ValidId(id)) return false;
        bool any = false;
        foreach (var ext in new[] { ".csv", ".events.txt", ".summary.txt", ".note.txt", ".settings.json", ".actions.txt" })
        {
            var p = Path_(id, ext);
            if (File.Exists(p)) { File.Delete(p); any = true; }
        }
        _cache.Remove(id);
        return any;
    }

    public bool SetNote(string id, string note)
    {
        if (!ValidId(id) || !File.Exists(Path_(id, ".csv"))) return false;
        note = note.Trim();
        if (note.Length > 500) note = note[..500];
        var p = Path_(id, ".note.txt");
        if (note.Length == 0) { if (File.Exists(p)) File.Delete(p); }
        else File.WriteAllText(p, note);
        return true;
    }

    List<ActionDto> ReadActions(string id)
    {
        var list = new List<ActionDto>();
        var p = Path_(id, ".actions.txt");
        if (!File.Exists(p)) return list;
        foreach (var line in File.ReadLines(p))
        {
            var f = line.Split('\t');
            if (f.Length >= 5 && double.TryParse(f[0], NumberStyles.Float, CultureInfo.InvariantCulture, out var t)
                && int.TryParse(f[2], out var from) && int.TryParse(f[3], out var to))
                list.Add(new ActionDto(t, f[1], from, to, f[4]));
        }
        return list;
    }

    List<SettingDto>? ReadSettings(string id)
    {
        var p = Path_(id, ".settings.json");
        if (!File.Exists(p)) return null;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(File.ReadAllText(p));
            return doc.RootElement.EnumerateArray().Select(e => new SettingDto(
                e.GetProperty("name").GetString() ?? "", e.GetProperty("id").GetString() ?? "",
                e.GetProperty("raw").GetInt32(), e.GetProperty("supported").GetBoolean())).ToList();
        }
        catch { return null; }
    }

    string? ReadNote(string id)
    {
        var p = Path_(id, ".note.txt");
        return File.Exists(p) ? File.ReadAllText(p) : null;
    }

    (SessionMeta meta, List<Finding> findings, string summary, SessionStats stats) Analyse(string id, string game, List<Reading> rows)
    {
        var diag = new Diagnoser(_t);
        var findings = new List<Finding>();
        int cpuMax = 0, gpuMax = 0;
        foreach (var r in rows)
        {
            findings.AddRange(diag.Observe(r));
            cpuMax = Math.Max(cpuMax, r.CpuTempC);
            gpuMax = Math.Max(gpuMax, r.GpuTempC);
        }
        var meta = new SessionMeta(
            id, game, rows[0].Time, (rows[^1].Time - rows[0].Time).TotalSeconds,
            cpuMax, gpuMax, findings.Count(f => f.Severity != Severity.Info), ReadNote(id));
        return (meta, findings, diag.Summary(game), diag.Stats());
    }

    static (string game, List<Reading> rows) ReadCsv(string path)
    {
        var rows = new List<Reading>();
        string game = "";
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var sr = new StreamReader(fs);
        sr.ReadLine(); // header
        string? line;
        while ((line = sr.ReadLine()) is not null)
        {
            var f = line.Split(',');
            if (f.Length < 13 || !DateTime.TryParse(f[0], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) continue;
            if (game.Length == 0) game = f[2];

            int I(int i) => i < f.Length && int.TryParse(f[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : Reading.NA;
            int Mw(int i) => i < f.Length && double.TryParse(f[i], NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? (int)Math.Round(v * 1000) : Reading.NA;

            var throttle = GpuThrottle.None;
            if (f.Length > 13 && f[13].Length > 0)
                Enum.TryParse(f[13].Replace("|", ","), out throttle);

            rows.Add(new Reading(time, I(3), I(4), I(5), I(6), I(7), I(8), I(9), I(10), Mw(11), Mw(12), throttle, I(14)));
        }
        return (game, rows);
    }
}
