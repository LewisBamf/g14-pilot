using System.Diagnostics;
using System.Text.RegularExpressions;

namespace G14Pilot.Control;

public sealed record VanguardReport(
    bool Windows, bool RiotClientOpen, bool ValorantRunning, string Vgk, string Vgc, string PawnIo, string Verdict, List<string> Advice);

/// <summary>
/// Looks (read-only, no driver touched) at the things behind Valorant's "your game requires a system restart" message:
/// Vanguard's own kernel driver (vgk) and service (vgc), and whether the PawnIO driver G-Helper / Sonos use is loaded.
/// </summary>
public static class VanguardCheck
{
    /// <summary>"running", "stopped", "starting", "stopping", "missing" (not installed) or "unknown".</summary>
    public static string ParseState(string? scOutput)
    {
        if (scOutput is null) return "unknown";
        if (scOutput.Contains("1060") || scOutput.Contains("does not exist", StringComparison.OrdinalIgnoreCase)) return "missing";
        var m = Regex.Match(scOutput, @"STATE\s*:\s*\d+\s+(\w+)");
        if (!m.Success) return "unknown";
        return m.Groups[1].Value.ToUpperInvariant() switch
        {
            "RUNNING" => "running", "STOPPED" => "stopped", "START_PENDING" => "starting", "STOP_PENDING" => "stopping", _ => "unknown",
        };
    }

    static string Sc(string service)
    {
        try
        {
            var psi = new ProcessStartInfo("sc.exe", $"query {service}") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            using var p = Process.Start(psi);
            if (p is null) return "unknown";
            var t = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(4000)) { try { p.Kill(); } catch { } return "unknown"; }
            return ParseState(t.GetAwaiter().GetResult() + " " + (p.ExitCode == 1060 ? "1060" : ""));
        }
        catch { return "unknown"; }
    }

    public static VanguardReport Run()
    {
        if (!OperatingSystem.IsWindows())
            return new VanguardReport(false, false, false, "unknown", "unknown", "unknown", "This check only works on Windows.", new());
        bool riot = KernelGuard.ActiveReason() is { } r && r.StartsWith("the Riot", StringComparison.Ordinal);
        bool game = KernelGuard.GameReason() is not null;
        return Judge(riot, game, Sc("vgk"), Sc("vgc"), Sc("PawnIO"));
    }

    /// <summary>The reasoning, separated out so it can be tested.</summary>
    public static VanguardReport Judge(bool riotOpen, bool valorant, string vgk, string vgc, string pawn)
    {
        var advice = new List<string>();
        string verdict;
        if (vgk == "missing")
            verdict = "Vanguard isn't installed yet. It installs itself the first time you launch Valorant.";
        else if (vgk != "running" && vgk != "unknown")
        {
            verdict = "Vanguard's own driver (vgk) is not running. That is exactly what \"your game requires a system restart\" means, and it isn't something G14 Pilot can start for you.";
            advice.Add("Restart the PC (a full restart, not a shutdown-and-boot with Fast Startup) and try again.");
            advice.Add("If it comes straight back after a restart: uninstall \"Riot Vanguard\" from Settings > Apps, then launch Valorant so it reinstalls.");
            advice.Add("This is more likely after the crash and boot loop earlier, or a Windows update, than anything G14 Pilot does: it doesn't load or start any driver of Vanguard's.");
        }
        else if (vgk == "unknown")
            verdict = "Couldn't read Vanguard's driver state (run G14 Pilot as administrator for a full check).";
        else
        {
            verdict = "Vanguard's driver is running.";
            if (vgc != "running") advice.Add("Vanguard's service (vgc) isn't running; restarting the Riot Client usually starts it.");
            else advice.Add("If Valorant still asks for a restart, close the Riot Client fully (tray icon > Exit) and open it again.");
        }
        if (pawn == "running")
            advice.Add("The PawnIO driver (used by G-Helper and G14 Pilot for CPU power limits) is loaded. G14 Pilot keeps its hands off it while the Riot Client or Valorant is open. " +
                       "Nothing known blocks it, but if Valorant still fails after a restart AND a Vanguard reinstall, try once with PawnIO stopped (administrator Command Prompt: sc stop PawnIO) after closing G-Helper.");
        if (riotOpen || valorant) advice.Add("G14 Pilot is not using the kernel driver right now (" + (valorant ? "Valorant is running" : "the Riot Client is open") + ").");
        return new VanguardReport(true, riotOpen, valorant, vgk, vgc, pawn, verdict, advice);
    }
}
