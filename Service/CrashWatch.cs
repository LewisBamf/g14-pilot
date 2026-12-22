using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using G14Pilot.Control;

namespace G14Pilot.Service;

/// <summary>What Windows' own event log says happened since a given moment.</summary>
public enum ShutdownKind
{
    /// <summary>The log couldn't be read, or says nothing either way. Treated as a crash, to be on the safe side.</summary>
    Unknown,
    /// <summary>Windows shut down or restarted normally (event 6006).</summary>
    Clean,
    /// <summary>The PC froze, blue-screened or lost power (Kernel-Power event 41).</summary>
    Hard,
}

public sealed class CrashReport
{
    public DateTime Noticed { get; set; }
    public string Game { get; set; } = "";
    public string What { get; set; } = "";
    public string Done { get; set; } = "";
    public bool Dismissed { get; set; }
}

/// <summary>
/// Notices when the PC went down while a game was being watched. A note is on disk for as long as a session runs, so if G14 Pilot starts up,
/// finds that note, and the PC has restarted since, something went wrong. Windows' event log then says whether it was a hard crash or an ordinary restart.
/// </summary>
public sealed class CrashWatch
{
    sealed class OpenSession { public string Game { get; set; } = ""; public DateTime Started { get; set; } }

    readonly string _openPath, _reportPath;
    public CrashReport? Latest { get; private set; }

    public CrashWatch(string dataDir)
    {
        _openPath = Path.Combine(dataDir, "session-open.json");
        _reportPath = Path.Combine(dataDir, "crash-report.json");
        Latest = Load<CrashReport>(_reportPath);
    }

    static T? Load<T>(string path) where T : class
    {
        try { return File.Exists(path) ? JsonSerializer.Deserialize<T>(File.ReadAllText(path), ControlConfig.Json) : null; } catch { return null; }
    }

    public void SessionStarted(string game, DateTime now) { try { Disk.WriteAtomic(_openPath, JsonSerializer.Serialize(new OpenSession { Game = game, Started = now }, ControlConfig.Json)); } catch { } }
    public void SessionEnded() { try { File.Delete(_openPath); } catch { } }

    /// <summary>Run once at start-up. <paramref name="undervoltBlocked"/> says whether an undervolt was active for that game when the PC went down.</summary>
    public CrashReport? CheckAtStart(TimeSpan uptime, DateTime now, Func<DateTime, (ShutdownKind Kind, string Detail)> log, Func<string, bool> undervoltBlocked)
    {
        var open = Load<OpenSession>(_openPath);
        SessionEnded();
        if (open is null || uptime >= now - open.Started - TimeSpan.FromSeconds(10)) return null;   // the PC never restarted: only the app stopped
        var (kind, detail) = log(open.Started);
        if (kind == ShutdownKind.Clean) return null;

        string game = open.Game.Replace('_', ' ');
        Latest = new CrashReport
        {
            Noticed = now, Game = open.Game,
            What = kind == ShutdownKind.Hard ? $"Windows recorded an unexpected shutdown while {game} was running{detail}." : $"The PC restarted while {game} was running.",
            Done = undervoltBlocked(open.Game)
                ? (kind == ShutdownKind.Hard ? $"An undervolt was active, so undervolting is now off for {game}." : $"An undervolt was active, so it's back to zero for {game} and will stay smaller from now on.") + " Your normal settings are in place."
                : "No undervolt was active, so Sonos isn't the likely cause. Your normal settings are in place.",
        };
        Save();
        return Latest;
    }

    public void Dismiss() { if (Latest is null) return; Latest.Dismissed = true; Save(); }
    void Save() { try { Disk.WriteAtomic(_reportPath, JsonSerializer.Serialize(Latest, ControlConfig.Json)); } catch { } }

    // ------------------------------------------------------------------ Windows event log (read-only)

    public static (ShutdownKind, string) ReadWindowsLog(DateTime since)
    {
        string t = since.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fff'Z'", CultureInfo.InvariantCulture);
        string? Query(string provider, int id) =>
            Shell.Run("wevtutil.exe", $"qe System /q:\"*[System[Provider[@Name='{provider}'] and (EventID={id}) and TimeCreated[@SystemTime>='{t}']]]\" /c:1 /rd:true /f:xml", 8000);
        return Judge(Query("Microsoft-Windows-Kernel-Power", 41), Query("EventLog", 6006));
    }

    /// <summary>Pure part (tested): event 41 = hard crash; no 41 but a 6006 = normal shutdown; anything else = unknown.</summary>
    public static (ShutdownKind, string) Judge(string? powerXml, string? cleanXml)
    {
        if (powerXml is not null && powerXml.Contains("<Event"))
        {
            var m = Regex.Match(powerXml, @"Name=['""]BugcheckCode['""]>(\d+)<");
            long code = m.Success && long.TryParse(m.Groups[1].Value, out var c) ? c : 0;
            return (ShutdownKind.Hard, code != 0 ? $" (blue screen, code 0x{code:X})" : " (a freeze or a sudden loss of power, not a blue screen)");
        }
        return cleanXml is not null && cleanXml.Contains("<Event") && powerXml is not null ? (ShutdownKind.Clean, "") : (ShutdownKind.Unknown, "");
    }
}
