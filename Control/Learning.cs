using System.Text.Json;
using System.Text.Json.Serialization;

namespace G14Pilot.Control;

/// <summary>One thing the governor/learning did or noticed. Shown in the session log and on the dashboard.</summary>
public sealed record ControlAction(DateTime Time, string Kind, int FromW, int ToW, string Reason);

/// <summary>Writes a file so that a power cut or crash can never leave half a file behind.</summary>
public static class Disk
{
    public static void WriteAtomic(string path, string text)
    {
        string tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var w = new StreamWriter(fs))
        {
            w.Write(text);
            w.Flush();
            fs.Flush(flushToDisk: true);
        }
        File.Move(tmp, path, overwrite: true);
    }
}

/// <summary>What was applied when a game started. Written to disk BEFORE anything is changed.</summary>
public sealed class InFlight
{
    public DateTime Started { get; set; }
    public int SplW { get; set; }        // 0 = power limit not changed
    public int Co { get; set; }          // 0 = no undervolt
    public int TempLimitC { get; set; }  // 0 = not changed
}

/// <summary>Everything G14 Pilot has learned about one game.</summary>
public sealed class LearnedGame
{
    /// <summary>CPU power limit to start this game with (W). 0 = leave the laptop's normal limit alone.</summary>
    public int SplW { get; set; }
    /// <summary>Undervolt to start this game with (Curve Optimizer steps, 0 to -25).</summary>
    public int Co { get; set; }
    /// <summary>Learned "never go beyond this" for the undervolt. Set when the PC restarted during a session. Null = no crash seen.</summary>
    public int? CoCeiling { get; set; }
    public int Sessions { get; set; }
    /// <summary>Sessions with enough data to learn from.</summary>
    public int GoodSessions { get; set; }
    /// <summary>Clean sessions in a row at the current undervolt value.</summary>
    public int CleanAtCo { get; set; }
    public int Crashes { get; set; }
    /// <summary>After a restart that wasn't the undervolt's fault: only the power limit is applied for this game.</summary>
    public bool SafeMode { get; set; }
    /// <summary>Repeated restarts: nothing is applied for this game until you reset it.</summary>
    public bool Disabled { get; set; }
    public string Note { get; set; } = "";
    public DateTime? LastPlayed { get; set; }

    /// <summary>The starter CPU limit has been applied to this game's first session already.</summary>
    public bool Seeded { get; set; }

    // What the game's real sessions looked like (blended across sessions: each new one counts half).
    public string? ObservedKind { get; set; }
    public int AvgCpuUtil { get; set; }
    public int AvgGpuUtil { get; set; }
    public int P90CpuC { get; set; }
    public int P90GpuC { get; set; }
    public InFlight? InFlight { get; set; }
}

public sealed class LearnedSet
{
    public Dictionary<string, LearnedGame> Games { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public LearnedGame Get(string game)
    {
        if (!Games.TryGetValue(game, out var g)) Games[game] = g = new LearnedGame();
        return g;
    }
}

public static class LearnedStore
{
    public static LearnedSet Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var set = JsonSerializer.Deserialize<LearnedSet>(File.ReadAllText(path), ControlConfig.Json) ?? new();
                set.Games = new Dictionary<string, LearnedGame>(set.Games, StringComparer.OrdinalIgnoreCase);
                return set;
            }
        }
        catch { /* corrupt file: start fresh (safe: nothing learned = nothing applied) */ }
        return new LearnedSet();
    }

    public static void Save(string path, LearnedSet set) =>
        Disk.WriteAtomic(path, JsonSerializer.Serialize(set, ControlConfig.Json));
}

/// <summary>What one finished game session looked like.</summary>
public sealed record Outcome(double Seconds, int P90C, int MaxC, bool? LimitsStuck, bool Aborted,
    int AvgCpuUtil = -1, int AvgGpuUtil = -1, int P90GpuC = -1);

public static class Tuner
{
    public const int UndervoltStep = 2;
    public const int PowerUpStepW = 2;

    /// <summary>Folds one session's load into the game's characteristics. Each new session counts half, so it adapts but isn't jumpy.</summary>
    static void Observe(LearnedGame g, Outcome o)
    {
        int Blend(int old, int now) => now < 0 ? old : g.GoodSessions <= 1 || old == 0 ? now : (old + now + 1) / 2;
        g.AvgCpuUtil = Blend(g.AvgCpuUtil, o.AvgCpuUtil);
        g.AvgGpuUtil = Blend(g.AvgGpuUtil, o.AvgGpuUtil);
        g.P90CpuC = Blend(g.P90CpuC, o.P90C);
        g.P90GpuC = Blend(g.P90GpuC, o.P90GpuC);
        if (o.AvgGpuUtil >= 0) g.ObservedKind = Games.GameKinds.FromUtil(g.AvgGpuUtil);
    }

    /// <summary>Effective undervolt ceiling (most negative value allowed) for a game.</summary>
    public static int Ceiling(ControlConfig c, LearnedGame g) =>
        Math.Max(Math.Max(c.MaxUndervolt, Safety.MinCo), g.CoCeiling ?? Safety.MinCo);

    /// <summary>
    /// Learns from a finished, clean session by moving the next session's preset one small step. Returns a one-line summary.
    /// Never raises the undervolt after a restart: that is handled by <see cref="CrashCheck"/>.
    /// </summary>
    public static string Learn(LearnedGame g, Outcome o, ControlConfig c, int targetC, int capW, int minW, bool powerTunable, bool undervoltTunable, int appliedCo)
    {
        g.Sessions++;
        g.LastPlayed = DateTime.Now;

        if (o.Aborted) return g.Note = "The session was interrupted (driver released or control paused), so it wasn't used for tuning.";
        if (o.Seconds < c.LearnMinSec)
            return g.Note = $"Only {o.Seconds / 60:F1} min of data (needs {c.LearnMinSec / 60}+), so nothing was changed for next time.";

        g.GoodSessions++;
        Observe(g, o);
        var parts = new List<string>();
        bool hot = o.P90C >= targetC + 2;
        bool cool = o.MaxC <= targetC - 6;

        if (powerTunable)
        {
            int cur = g.SplW > 0 ? g.SplW : capW;
            if (g.SplW > 0 && o.LimitsStuck == false)
                parts.Add("the CPU limit didn't seem to stay applied, so it wasn't changed (turn on \"Keep limits applied\" if this repeats)");
            else if (hot && cur > minW)
            {
                int next = Math.Max(minW, cur - c.StepDownW);
                g.SplW = next;
                parts.Add($"CPU ran hot ({o.P90C}\u00B0C most of the time): next time CPU limit {cur} \u2192 {next} W");
            }
            else if (cool && g.SplW > 0)
            {
                int next = Math.Min(capW, cur + PowerUpStepW);
                g.SplW = next >= capW ? 0 : next;
                parts.Add($"CPU stayed cool (max {o.MaxC}\u00B0C): next time CPU limit {cur} \u2192 {(g.SplW == 0 ? "normal" : g.SplW + " W")}");
            }
            else parts.Add($"temperatures were in the target band ({o.P90C}\u00B0C), so the CPU limit stays {(g.SplW > 0 ? g.SplW + " W" : "normal")}");
        }

        if (undervoltTunable)
        {
            if (appliedCo == g.Co) g.CleanAtCo++;
            int ceiling = Ceiling(c, g);
            int need = g.Co == 0 ? 3 : 2;
            if (g.CleanAtCo >= need && !cool && g.Co > ceiling)
            {
                int next = Math.Max(ceiling, g.Co - UndervoltStep);
                parts.Add($"{g.CleanAtCo} clean sessions at undervolt {g.Co}: next time {next}");
                g.Co = next;
                g.CleanAtCo = 0;
            }
            else if (g.Co > ceiling)
                parts.Add($"undervolt stays at {g.Co} ({g.CleanAtCo}/{need} clean sessions before the next step)");
            else
                parts.Add($"undervolt is at its limit ({g.Co})");
        }

        g.Note = parts.Count == 0 ? "Nothing to tune for this game." : char.ToUpper(parts[0][0]) + string.Join("; ", parts)[1..] + ".";
        return g.Note;
    }
}

/// <summary>
/// Run once at start-up. If a game session was "in flight" and the PC has restarted since, treat it as a crash:
/// back the undervolt off (and cap it below the value that failed), never learn upward from it.
/// </summary>
public static class CrashCheck
{
    public static TimeSpan Uptime()
    {
        if (double.TryParse(Environment.GetEnvironmentVariable("PILOT_SIM_UPTIME_SEC"), out var s)) return TimeSpan.FromSeconds(s);   // test hook
        return TimeSpan.FromMilliseconds(Environment.TickCount64);
    }

    public static List<string> Apply(LearnedSet set, TimeSpan uptime, DateTime now, Func<DateTime, (Service.ShutdownKind Kind, string Detail)>? log = null)
    {
        var notes = new List<string>();
        foreach (var (game, g) in set.Games)
        {
            if (g.InFlight is not { } f) continue;
            g.InFlight = null;

            bool restarted = uptime < (now - f.Started) - TimeSpan.FromSeconds(10);
            if (!restarted)
            {
                g.Note = "G14 Pilot stopped while this game was running (the PC did not restart), so that session wasn't counted.";
                continue;
            }

            var kind = log?.Invoke(f.Started).Kind ?? Service.ShutdownKind.Unknown;
            if (kind == Service.ShutdownKind.Clean)
            {
                g.Note = "Windows was restarted normally while this game was running, so that session wasn't counted.";
                continue;
            }

            g.Crashes++;
            g.CleanAtCo = 0;
            if (f.Co < 0 && kind == Service.ShutdownKind.Hard)
            {
                g.Co = 0; g.CoCeiling = 0;      // a confirmed crash: no second chances until you press Forget
                g.Note = $"Windows recorded an unexpected shutdown while {game} was running with undervolt {f.Co}. Undervolting is now off for this game.";
            }
            else if (f.Co < 0)
            {
                g.CoCeiling = Math.Min(0, f.Co + Tuner.UndervoltStep);   // e.g. restarted at -4 -> never beyond -2
                g.Co = 0;
                string cap = g.CoCeiling == 0 ? "undervolt is now blocked for this game" : $"undervolt will never go beyond {g.CoCeiling}";
                g.Note = $"The PC restarted while {game} was running with undervolt {f.Co}. Undervolt reset to 0 and {cap}.";
            }
            else if (g.SafeMode)
            {
                g.Disabled = true;
                g.Note = $"The PC restarted a second time while {game} was running, so G14 Pilot won't apply anything for it until you reset it.";
            }
            else
            {
                g.SafeMode = true;
                g.Note = $"The PC restarted while {game} was running. Only the CPU power limit will be applied for it from now on (no undervolt, no temperature limit).";
            }
            notes.Add(g.Note);
        }
        return notes;
    }
}
