using System.Diagnostics;
using System.IO.Compression;
using System.Text;

namespace G14Pilot.Diagnosis;

/// <summary>
/// One zip with what's needed to judge G14 Pilot on real hardware: its settings and what it learned, the last few session logs,
/// a live snapshot, the Vanguard check, Windows' unexpected-shutdown events (Kernel-Power 41) and basic system info.
/// Nothing is sent anywhere; the file is saved to the Desktop for the user to share if they choose.
/// </summary>
public static class Bundle
{
    public static string Create(string dataDir, string liveJson)
    {
        string desk = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
        if (string.IsNullOrEmpty(desk) || !Directory.Exists(desk)) desk = dataDir;
        string path = Path.Combine(desk, $"G14Pilot-diagnostics-{DateTime.Now:yyyyMMdd-HHmm}.zip");
        using var fs = File.Create(path);
        using var zip = new ZipArchive(fs, ZipArchiveMode.Create);

        void Text(string name, string content)
        {
            var e = zip.CreateEntry(name, CompressionLevel.Optimal);
            using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
            w.Write(content);
        }
        void Add(string file, string name) { try { zip.CreateEntryFromFile(file, name, CompressionLevel.Optimal); } catch { } }

        // settings + learned data (small json files at the top of the data folder)
        try { foreach (var f in Directory.GetFiles(dataDir, "*.json")) if (new FileInfo(f).Length < 5_000_000) Add(f, "data/" + Path.GetFileName(f)); } catch { }
        try { var c = Path.Combine(dataDir, "crash.log"); if (File.Exists(c)) Add(c, "data/crash.log"); } catch { }
        // the 5 most recent sessions (csv + events)
        try
        {
            var logs = Path.Combine(dataDir, "logs");
            var stems = Directory.GetFiles(logs, "*.csv").OrderByDescending(File.GetLastWriteTimeUtc).Take(5)
                .Select(f => Path.Combine(logs, Path.GetFileNameWithoutExtension(f)));
            foreach (var st in stems)
                foreach (var ext in new[] { ".csv", ".events.txt" })
                    if (File.Exists(st + ext)) Add(st + ext, "logs/" + Path.GetFileName(st + ext));
        }
        catch { }

        Text("live.json", liveJson);
        try
        {
            var v = Control.VanguardCheck.Run();
            Text("vanguard.txt", v.Verdict + "\n" + string.Join("\n", v.Advice.Select(a => " - " + a)) + $"\nvgk {v.Vgk}, vgc {v.Vgc}, PawnIO {v.PawnIo}\n");
        }
        catch { }
        Text("system.txt",
            $"G14 Pilot {typeof(Bundle).Assembly.GetName().Version}\nOS {Environment.OSVersion} ({(Environment.Is64BitOperatingSystem ? "64" : "32")}-bit)\n" +
            $"Machine {Environment.MachineName.Length} chars (name not stored)\nCPUs {Environment.ProcessorCount}\nCreated {DateTime.Now:s}\n");
        Text("unexpected-shutdowns.txt", Run("wevtutil.exe", "qe System /q:\"*[System[(EventID=41)]]\" /c:10 /rd:true /f:text")
            ?? "Couldn't read the Windows event log (Windows only).");
        Text("power-plan.txt", Run("powercfg.exe", "/getactivescheme") ?? "n/a");
        return path;
    }

    static string? Run(string exe, string args)
    {
        if (!OperatingSystem.IsWindows()) return null;
        try
        {
            var psi = new ProcessStartInfo(exe, args) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var t = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(8000)) { try { p.Kill(); } catch { } return null; }
            return t.GetAwaiter().GetResult();
        }
        catch { return null; }
    }
}
