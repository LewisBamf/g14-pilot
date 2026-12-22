using System.Diagnostics;

namespace G14Pilot.Service;

/// <summary>Runs one of Windows' own command-line tools with no window and returns what it printed (null = failed or timed out).</summary>
public static class Shell
{
    public static string? Run(string exe, string args, int timeoutMs = 6000)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            using var p = Process.Start(new ProcessStartInfo(SystemPath(exe), args)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
            if (p is null) return null;
            var text = p.StandardOutput.ReadToEndAsync();
            var err = p.StandardError.ReadToEndAsync();
            if (!p.WaitForExit(timeoutMs)) { try { p.Kill(); } catch { } return null; }
            return p.ExitCode == 0 ? text.GetAwaiter().GetResult() + err.GetAwaiter().GetResult() : null;
        }
        catch { return null; }
    }

    /// <summary>G14 Pilot runs as administrator, so tools are started by full path: never whatever happens to be first on PATH.</summary>
    public static string SystemPath(string exe) =>
        Path.IsPathRooted(exe) ? exe : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), exe);
}
