namespace G14Pilot.Control;

/// <summary>Developer check (--sim-guard): which running programs switch the kernel-driver guard on.</summary>
public static class GuardSelfCheck
{
    static int _fail;
    static void Check(bool ok, string what) { Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) _fail++; }

    public static int Run()
    {
        Console.WriteLine("Riot / Vanguard guard");
        Check(KernelGuard.Match(new[] { "chrome", "Spotify", "RocketLeague" }, true) is null, "ordinary programs: no guard");
        Check(KernelGuard.Match(new[] { "RiotClientServices", "chrome" }, true) == "the Riot Client is open", "Riot Client open -> driver guard on");
        Check(KernelGuard.Match(new[] { "RiotClientUx" }, true) is not null && KernelGuard.Match(new[] { "riotclientservices" }, true) is not null, "also by its other process names, any letter case");
        Check(KernelGuard.Match(new[] { "RiotClientServices" }, false) is null, "the launcher alone doesn't make fans/clock step aside");
        Check(KernelGuard.Match(new[] { "VALORANT-Win64-Shipping", "RiotClientServices" }, true)!.StartsWith("Valorant"), "Valorant running wins over the launcher");
        Check(KernelGuard.Match(new[] { "VALORANT-Win64-Shipping" }, false) is not null, "Valorant running -> fans/clock step aside too");
        Check(KernelGuard.Match(new[] { "vgc", "vgtray" }, true) is null, "Vanguard's always-on helpers (vgc, vgtray) are not a trigger");

        Console.WriteLine("Vanguard check wording");
        Check(VanguardCheck.ParseState("STATE              : 4  RUNNING") == "running", "reads sc output: running");
        Check(VanguardCheck.ParseState("STATE              : 1  STOPPED") == "stopped", "reads sc output: stopped");
        Check(VanguardCheck.ParseState("[SC] EnumQueryServicesStatus:OpenService FAILED 1060: The specified service does not exist as an installed service.") == "missing", "reads sc output: not installed");
        var stopped = VanguardCheck.Judge(true, false, "stopped", "running", "running");
        Check(stopped.Verdict.Contains("not running") && stopped.Advice.Any(a => a.Contains("Restart the PC")) && stopped.Advice.Any(a => a.Contains("Riot Client is open")), "vgk stopped -> says that's the 'restart' message and what to do");
        Check(VanguardCheck.Judge(false, false, "running", "running", "stopped").Verdict.Contains("running"), "vgk running -> says so");
        Console.WriteLine(_fail == 0 ? "\nAll guard checks passed." : $"\n{_fail} check(s) FAILED.");
        return _fail == 0 ? 0 : 1;
    }
}
