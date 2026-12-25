using System.Diagnostics;

namespace G14Pilot.Service;

public sealed class Hog { public string Name { get; set; } = ""; public double Pct { get; set; } }

/// <summary>
/// Notices which background apps really used the CPU while a game ran. One look every 30 seconds, so it costs next to nothing.
/// Only names and CPU time are read, and it sits out entirely while Valorant runs.
/// </summary>
public sealed class HogWatch
{
    public const double WorthNaming = 2.0;       // % of the whole CPU, averaged over the session
    static readonly HashSet<string> Ignore = new(StringComparer.OrdinalIgnoreCase)
    { "Idle", "System", "Registry", "Memory Compression", "Secure System", "dwm", "csrss", "services", "lsass", "svchost", "wininit", "winlogon", "smss", "audiodg", "fontdrvhost", "G14Pilot", "PresentMon", "WmiPrvSE", "vgc", "vgtray", "EasyAntiCheat", "EasyAntiCheat_EOS", "BEService" };

    readonly Func<Dictionary<int, (string Name, double CpuSec)>> _read;
    Dictionary<int, (string Name, double CpuSec)>? _before;
    readonly Dictionary<string, double> _used = new(StringComparer.OrdinalIgnoreCase);
    HashSet<string> _game = new(StringComparer.OrdinalIgnoreCase);
    double _seconds; DateTime _at;
    bool _on;

    public HogWatch(Func<Dictionary<int, (string, double)>>? read = null) => _read = read ?? ReadAll;

    public void Begin(IEnumerable<string> game, bool allowed) { _used.Clear(); _seconds = 0; _before = null; _at = DateTime.MinValue; _game = new(game, StringComparer.OrdinalIgnoreCase); _on = allowed; }
    public void Stop() { _on = false; _before = null; }

    public void Tick(DateTime now)
    {
        if (!_on || (now - _at).TotalSeconds < 30) return;
        var next = _read();
        if (_before is not null)
        {
            _seconds += (now - _at).TotalSeconds;
            foreach (var (id, p) in next)
                if (_before.TryGetValue(id, out var was) && was.Name == p.Name && p.CpuSec > was.CpuSec && !Ignore.Contains(p.Name) && !_game.Contains(p.Name))
                    _used[p.Name] = _used.GetValueOrDefault(p.Name) + p.CpuSec - was.CpuSec;
        }
        _before = next; _at = now;
    }

    /// <summary>The worst three, as a share of the whole CPU. Empty when nothing was worth naming.</summary>
    public List<Hog> End(int cores)
    {
        var res = _seconds < 120 ? new() : _used.Select(u => new Hog { Name = u.Key, Pct = Math.Round(u.Value / _seconds / cores * 100, 1) }).Where(h => h.Pct >= WorthNaming).OrderByDescending(h => h.Pct).Take(3).ToList();
        Stop();
        return res;
    }

    static Dictionary<int, (string, double)> ReadAll()
    {
        var d = new Dictionary<int, (string, double)>();
        foreach (var p in Process.GetProcesses())
        {
            try { d[p.Id] = (p.ProcessName, p.TotalProcessorTime.TotalSeconds); } catch { /* protected, or it just closed */ }
            finally { p.Dispose(); }
        }
        return d;
    }
}
