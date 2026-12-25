using System.Text.Json;
using G14Pilot.Control;

namespace G14Pilot.Service;

public sealed class ProveState
{
    public string Game { get; set; } = "";
    /// <summary>Which rounds have Sonos on, in the order they'll be played.</summary>
    public List<bool> Order { get; set; } = new();
    public List<ProveRound> Rounds { get; set; } = new();
    public DateTime Started { get; set; }
}
public sealed class ProveRound { public bool On { get; set; } public double Avg { get; set; } public double Low { get; set; } public double Minutes { get; set; } public DateTime Date { get; set; } }

/// <summary>Verdict: running, better, worse, same, unclear.</summary>
public sealed record ProveDto(string Game, List<bool> Order, List<ProveRound> Rounds, bool NextOn, string Verdict, string Headline, string Detail, double OnAvg, double OffAvg, double OnLow, double OffLow, string Note);

/// <summary>
/// Does Sonos actually help? Plays a game six times, three with Sonos and three without, in a mixed-up order, and only claims a
/// difference when every round on one side beats every round on the other. Learning is paused so both sides stay the same throughout.
/// </summary>
public sealed class ProveTest
{
    public const int Each = 3, MinMinutes = 8;
    const double Same = 0.03;

    readonly string _path;
    readonly object _lock = new();
    readonly Random _rnd;
    ProveState? _s;
    string _note = "";

    public ProveTest(string dataDir, Random? rnd = null)
    {
        _rnd = rnd ?? Random.Shared; _path = Path.Combine(dataDir, "prove.json");
        try { if (File.Exists(_path)) _s = JsonSerializer.Deserialize<ProveState>(File.ReadAllText(_path), ControlConfig.Json); } catch { }
        if (_s is not null && (_s.Order.Count != Each * 2 || _s.Rounds.Count > _s.Order.Count)) _s = null;
    }
    void Save() { try { if (_s is null) File.Delete(_path); else Disk.WriteAtomic(_path, JsonSerializer.Serialize(_s, ControlConfig.Json)); } catch { } }

    public void Start(string game, DateTime now)
    {
        lock (_lock)
        {
            var order = new List<bool>();
            for (int i = 0; i < Each; i++) { bool first = _rnd.Next(2) == 0; order.Add(first); order.Add(!first); }     // pairs, so a slow drift hits both sides
            _s = new() { Game = game, Order = order, Started = now }; _note = ""; Save();
        }
    }
    public void Stop() { lock (_lock) { _s = null; _note = ""; Save(); } }

    /// <summary>null = this game isn't being tested; otherwise whether Sonos should be on for the session that's starting.</summary>
    public bool? Next(string game)
    {
        lock (_lock) return _s is { } s && s.Rounds.Count < s.Order.Count && s.Game.Equals(game, StringComparison.OrdinalIgnoreCase) ? s.Order[s.Rounds.Count] : null;
    }

    /// <summary>Files a finished round, or says why it didn't count.</summary>
    public string Finish(bool on, SessionRecord? r)
    {
        lock (_lock)
        {
            if (_s is null || _s.Rounds.Count >= _s.Order.Count || _s.Order[_s.Rounds.Count] != on) return "";
            string no = r is null || r.Minutes < MinMinutes ? $"it was under {MinMinutes} minutes" : r.OnBattery ? "the laptop was unplugged" : r.AvgFps is not > 0 || r.Low1Fps is not > 0 ? "no frame rate was recorded" : "";
            if (no != "") return _note = $"The last round didn’t count because {no}. The next one repeats it.";
            _s.Rounds.Add(new() { On = on, Avg = r!.AvgFps!.Value, Low = r.Low1Fps!.Value, Minutes = r.Minutes, Date = r.Date }); _note = ""; Save();
            return _s.Rounds.Count < _s.Order.Count ? $"Prove it: round {_s.Rounds.Count} of {_s.Order.Count} done." : "Prove it: all rounds done. " + Status()!.Headline + ".";
        }
    }

    static double Median(IEnumerable<double> v) { var a = v.OrderBy(x => x).ToList(); return a.Count == 0 ? 0 : a.Count % 2 == 1 ? a[a.Count / 2] : (a[a.Count / 2 - 1] + a[a.Count / 2]) / 2; }

    public ProveDto? Status()
    {
        lock (_lock)
        {
            if (_s is not { } s) return null;
            var on = s.Rounds.Where(r => r.On).ToList(); var off = s.Rounds.Where(r => !r.On).ToList();
            double oa = Median(on.Select(r => r.Avg)), fa = Median(off.Select(r => r.Avg)), ol = Median(on.Select(r => r.Low)), fl = Median(off.Select(r => r.Low));
            bool done = s.Rounds.Count == s.Order.Count;
            string verdict = "running", head = $"Round {s.Rounds.Count + 1} of {s.Order.Count}", detail = "";
            if (done)
            {
                (string V, double D) Compare(Func<ProveRound, double> pick, double a, double b)
                {
                    double d = b > 0 ? (a - b) / b : 0;
                    if (Math.Abs(d) < Same) return ("same", d);
                    return (d > 0 ? on.Min(pick) > off.Max(pick) : on.Max(pick) < off.Min(pick)) ? (d > 0 ? "better" : "worse", d) : ("unclear", d);
                }
                var low = Compare(r => r.Low, ol, fl); var avg = Compare(r => r.Avg, oa, fa);
                var key = low.V is "better" or "worse" ? low : avg.V is "better" or "worse" ? avg : low.V == "unclear" || avg.V == "unclear" ? ("unclear", 0) : ("same", 0);
                string what = key == low ? "1% low" : "average fps";
                bool split = low.V is "better" or "worse" && avg.V is "better" or "worse" && low.V != avg.V;
                verdict = split ? "unclear" : key.Item1;
                head = split ? (low.V == "better" ? "Smoother, but fewer frames with Sonos" : "More frames, but less smooth with Sonos")
                    : verdict switch { "better" => $"Sonos raises the {what} by {Math.Abs(key.Item2) * 100:0}%", "worse" => $"Sonos lowers the {what} by {Math.Abs(key.Item2) * 100:0}%", "same" => "Sonos makes no real difference here", _ => "Too close to call" };
                detail = split ? "The average and the 1% low moved in opposite directions."
                    : verdict switch { "better" or "worse" => $"Every round with Sonos {(verdict == "better" ? "beat" : "was behind")} every round without it.", "same" => "Both sides were within 3% of each other.", _ => "The rounds varied more than the gap between them, so this proves nothing either way." };
            }
            return new(s.Game, s.Order, s.Rounds, !done && s.Order[s.Rounds.Count], verdict, head, detail, oa, fa, ol, fl, _note);
        }
    }
}
