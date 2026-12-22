using System.Diagnostics;
using System.Globalization;

namespace G14Pilot.Fps;

/// <summary>A source of frame times for one game. Start/Stop are idempotent and never throw.</summary>
public interface IFrameSource : IDisposable
{
    bool Available { get; }
    string? Problem { get; }
    /// <summary>Begin delivering frame times (ms) for any of these process names (without .exe).</summary>
    void Start(IReadOnlyCollection<string> processNames, Action<double> onFrame);
    void Stop();
    bool Running { get; }
}

/// <summary>
/// Frame capture with Intel's open-source PresentMon console app (MIT licence, bundled next to G14 Pilot as tools\PresentMon.exe).
/// It reads the frame events Windows already records (ETW): nothing is injected into the game. Needs administrator rights, which G14 Pilot has.
/// </summary>
public sealed class PresentMonSource : IFrameSource
{
    readonly string? _exe;
    readonly object _lock = new();
    Process? _p;
    string? _problem;
    int _failures;
    const string Session = "G14Pilot";

    public PresentMonSource(string? exePath = null)
    {
        _exe = exePath ?? Find();
        if (!OperatingSystem.IsWindows()) _problem = "Frame capture only works on Windows.";
        else if (_exe is null) _problem = "PresentMon.exe wasn't found next to G14 Pilot (the installer puts it in the tools folder).";
    }

    static string? Find()
    {
        var dir = AppContext.BaseDirectory;
        foreach (var c in new[] { Path.Combine(dir, "tools", "PresentMon.exe"), Path.Combine(dir, "PresentMon.exe") })
            if (File.Exists(c)) return c;
        try
        {
            var hit = Directory.GetFiles(Path.Combine(dir, "tools"), "PresentMon*.exe").OrderByDescending(x => x).FirstOrDefault();
            if (hit is not null) return hit;
        }
        catch { }
        return null;
    }

    public bool Available => _problem is null;
    public string? Problem => _problem;
    public bool Running { get { lock (_lock) return _p is { HasExited: false }; } }

    public void Start(IReadOnlyCollection<string> processNames, Action<double> onFrame)
    {
        lock (_lock)
        {
            if (_problem is not null || _p is { HasExited: false } || processNames.Count == 0) return;
            var args = new List<string> { "--stop_existing_session", "--session_name", Session, "--output_stdout", "--no_console_stats" };
            string[] light = { "--no_track_gpu", "--no_track_input", "--no_track_display" };   // only frame times are used: the rest is wasted work
            args.AddRange(light);
            foreach (var n in processNames) { args.Add("--process_name"); args.Add(n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n : n + ".exe"); }
            if (!Launch(args, onFrame))
            {
                // a build that doesn't know the optional switches: try the bare minimum once
                args.RemoveAll(a => a == "--no_console_stats" || light.Contains(a));
                if (!Launch(args, onFrame)) { _failures++; if (_failures >= 3) _problem = "PresentMon wouldn't start (tried 3 times), so frame capture is off until G14 Pilot restarts."; }
            }
        }
    }

    bool Launch(List<string> args, Action<double> onFrame)
    {
        try
        {
            var psi = new ProcessStartInfo(_exe!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
            foreach (var a in args) psi.ArgumentList.Add(a);
            var p = Process.Start(psi);
            if (p is null) return false;
            var parser = new CsvFrameParser();
            p.OutputDataReceived += (_, e) => { if (e.Data is { } line && parser.Parse(line) is double ms) onFrame(ms); };
            p.ErrorDataReceived += (_, _) => { };
            p.BeginOutputReadLine(); p.BeginErrorReadLine();
            if (p.WaitForExit(800)) { p.Dispose(); return false; }   // died straight away = bad arguments
            try { p.PriorityClass = ProcessPriorityClass.BelowNormal; } catch { }
            _p = p;
            return true;
        }
        catch { return false; }
    }

    public void Stop()
    {
        lock (_lock)
        {
            if (_p is null) return;
            try { if (!_p.HasExited) { _p.Kill(entireProcessTree: true); _p.WaitForExit(2000); } } catch { }
            _p.Dispose(); _p = null;
            // make sure the trace session doesn't linger if PresentMon was killed mid-write
            try { using var x = Process.Start(new ProcessStartInfo("logman.exe", $"stop {Session} -ets") { UseShellExecute = false, CreateNoWindow = true }); x?.WaitForExit(3000); } catch { }
        }
    }

    public void Dispose() => Stop();
}

/// <summary>Reads PresentMon CSV lines. Works with old (MsBetweenPresents) and new (FrameTime / MsBetweenAppStart) column names.</summary>
public sealed class CsvFrameParser
{
    int _col = -1, _cols;
    static readonly string[] Preferred = { "MsBetweenPresents", "FrameTime", "MsBetweenAppStart", "msBetweenPresents" };

    public double? Parse(string line)
    {
        if (string.IsNullOrWhiteSpace(line)) return null;
        var parts = line.Split(',');
        if (_col < 0 || parts[0] == "Application")
        {
            if (parts[0] != "Application") return null;      // not a header yet
            _cols = parts.Length;
            foreach (var name in Preferred)
            {
                int i = Array.FindIndex(parts, x => x.Trim().Equals(name, StringComparison.OrdinalIgnoreCase));
                if (i >= 0) { _col = i; break; }
            }
            return null;
        }
        if (_col < 0 || parts.Length <= _col) return null;
        return double.TryParse(parts[_col], NumberStyles.Float, CultureInfo.InvariantCulture, out var ms) ? ms : null;
    }

    public bool HasHeader => _col >= 0;
}

/// <summary>Fake mode: a game at ~200 fps whose frames hitch when the simulated CPU throttles.</summary>
public sealed class SimulatedFrameSource : IFrameSource
{
    readonly Func<int> _cpuClock;
    Timer? _timer;
    Action<double>? _sink;
    readonly Random _rng = new(7);
    public SimulatedFrameSource(Func<int> cpuClock) { _cpuClock = cpuClock; }
    public bool Available => true;
    public string? Problem => null;
    public bool Running => _timer is not null;
    public void Start(IReadOnlyCollection<string> processNames, Action<double> onFrame)
    {
        if (_timer is not null) return;
        _sink = onFrame;
        _timer = new Timer(_ =>
        {
            int clk = _cpuClock();
            double baseMs = clk <= 0 ? 4.8 : 4.8 * 3400.0 / Math.Max(1500, clk);   // CPU bound: frame time follows clock
            for (int i = 0; i < 50; i++)
            {
                double ms = baseMs * (0.92 + 0.16 * _rng.NextDouble());
                if (_rng.NextDouble() < (clk < 2000 ? 0.02 : 0.002)) ms *= 6;     // hitches, far more while throttled
                _sink?.Invoke(ms);
            }
        }, null, 0, 250);
    }
    public void Stop() { _timer?.Dispose(); _timer = null; }
    public void Dispose() => Stop();
}
