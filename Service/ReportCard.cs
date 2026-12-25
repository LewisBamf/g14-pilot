namespace G14Pilot.Service;

public sealed record ReportRow(string Label, string Value, string Change, string Trend);     // trend: better / worse / same / none
public sealed record ReportDto(string Game, DateTime Date, double Minutes, string Verdict, string Headline, string Detail,
    List<ReportRow> Rows, List<string> Did, string? SonosEffect, string? Background = null);

/// <summary>Turns a finished session into a short, honest summary: how it ran, what Sonos did, and how that compares with your usual.</summary>
public static class ReportCard
{
    const double Same = 0.03;   // changes under 3% are noise, not news

    public static ReportDto Build(SessionRecord s, IEnumerable<SessionRecord> history)
    {
        var all = history.Where(h => h.Game.Equals(s.Game, StringComparison.OrdinalIgnoreCase) && !h.OnBattery && h.Date <= s.Date && !ReferenceEquals(h, s)).ToList();
        var past = s.OnBattery ? new List<SessionRecord>() : all.TakeLast(5).ToList();
        var rows = new List<ReportRow>();

        void Row(string label, double? now, Func<SessionRecord, double?> pick, string unit, bool higherIsBetter, double absSame = 0)
        {
            if (now is not > 0) return;
            var old = Median(past.Select(pick));
            string value = $"{now:0}{unit}";
            if (old is not > 0) { rows.Add(new(label, value, "", "none")); return; }
            double diff = now.Value - old.Value;
            bool same = absSame > 0 ? Math.Abs(diff) < absSame : Math.Abs(diff) / old.Value < Same;
            rows.Add(new(label, value, same ? "same as usual" : $"{(diff > 0 ? "+" : "\u2212")}{Math.Abs(diff):0}{unit}", same ? "same" : diff > 0 == higherIsBetter ? "better" : "worse"));
        }
        Row("Average fps", s.AvgFps, h => h.AvgFps, "", true);
        Row("1% low", s.Low1Fps, h => h.Low1Fps, "", true);
        Row("CPU clock", s.CpuClock, h => h.CpuClock, " MHz", true);
        Row("CPU temp", s.CpuTemp, h => h.CpuTemp, "\u00B0C", false, 2);
        Row("GPU temp", s.GpuTemp, h => h.GpuTemp, "\u00B0C", false, 2);

        // The verdict follows what you feel: smoothness first, then frame rate, then (with no fps data) the CPU clock.
        var key = rows.FirstOrDefault(r => r.Label == "1% low" && r.Trend is "better" or "worse")
               ?? rows.FirstOrDefault(r => r.Label == "Average fps" && r.Trend is "better" or "worse")
               ?? (s.AvgFps is null ? rows.FirstOrDefault(r => r.Label == "CPU clock" && r.Trend is "better" or "worse") : null);
        string Trend(string label) => rows.FirstOrDefault(r => r.Label == label)?.Trend ?? "none";
        bool smoother = Trend("1% low") == "better" && Trend("Average fps") == "worse", faster = Trend("1% low") == "worse" && Trend("Average fps") == "better";
        string verdict = s.OnBattery ? "battery" : past.Count == 0 ? "first" : smoother || faster ? "mixed" : key?.Trend ?? "same";
        string headline = verdict switch
        {
            "battery" => "Played on battery", "first" => "First one logged", "better" => "Ran better than usual", "worse" => "Ran worse than usual", "mixed" => smoother ? "Smoother, but fewer frames" : "More frames, but less smooth", _ => "Ran the same as usual",
        };
        string detail = verdict switch
        {
            "battery" => "Not compared with your other sessions: laptops slow down when unplugged.",
            "first" => "Play it again and the next card compares the two.",
            "mixed" => $"The 1% low and the average moved in opposite directions, against your last {Sessions(past.Count)}.",
            "same" => $"Everything was within 3% of your last {Sessions(past.Count)}.",
            _ => $"{key!.Label} {key.Change} against your last {Sessions(past.Count)}.",
        };

        var did = new List<string>();
        if (s.PowerW > 0) did.Add($"CPU power {s.PowerW} W");
        if (s.ClockCapMhz > 0) did.Add($"CPU held at {s.ClockCapMhz} MHz");
        if (s.GpuCapMhz > 0) did.Add($"GPU held at {s.GpuCapMhz} MHz");
        if (s.FanMode is { Length: > 0 } f && f != "off") did.Add($"{char.ToUpper(f[0])}{f[1..]} fans");

        return new ReportDto(s.Game, s.Date, s.Minutes, verdict, headline, detail, rows, did, Effect(all.Append(s).Where(x => !x.OnBattery).ToList()),
            s.Hogs is { Count: > 0 } g ? "In the background: " + string.Join(", ", g.Select(x => $"{x.Name} used {x.Pct:0.#}% of the CPU")) + "." : null);
    }

    static string Sessions(int n) => n == 1 ? "session" : $"{n} sessions";

    /// <summary>Before and after: sessions Sonos tuned against sessions it left alone. Needs two of each, or it says nothing.</summary>
    static string? Effect(List<SessionRecord> all)
    {
        var on = all.Where(x => x.Tuned && x.Low1Fps > 0).ToList();
        var off = all.Where(x => !x.Tuned && x.Low1Fps > 0).ToList();
        if (on.Count < 2 || off.Count < 2) return null;
        double a = Median(on.Select(x => x.Low1Fps))!.Value, b = Median(off.Select(x => x.Low1Fps))!.Value, d = (a - b) / b;
        string how = Math.Abs(d) < Same ? "makes no real difference to" : d > 0 ? $"improves" : "lowers";
        string by = Math.Abs(d) < Same ? "" : $" by {Math.Abs(d) * 100:0}%";
        return $"So far Sonos {how} this game's 1% low{by} ({b:0} fps without, {a:0} with; {off.Count} and {on.Count} sessions).";
    }

    static double? Median(IEnumerable<double?> v)
    {
        var a = v.Where(x => x is > 0).Select(x => x!.Value).OrderBy(x => x).ToList();
        return a.Count == 0 ? null : a.Count % 2 == 1 ? a[a.Count / 2] : (a[a.Count / 2 - 1] + a[a.Count / 2]) / 2;
    }
}
