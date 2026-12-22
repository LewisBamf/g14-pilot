using System.Diagnostics;

namespace G14Pilot.Service;

/// <summary>
/// One shared list of running program names. Game detection, the anti-cheat guard and the G-Helper check all need it every few seconds;
/// listing every process is the most expensive thing G14 Pilot does while idle, so it's done once and shared for a moment.
/// </summary>
public static class ProcessList
{
    static readonly object Lock = new();
    static HashSet<string> _names = new(StringComparer.OrdinalIgnoreCase);
    static long _at = long.MinValue;
    const int MaxAgeMs = 2000;

    /// <summary>How many times the whole process list has really been read (for the self-test).</summary>
    public static int Scans { get; private set; }

    public static IReadOnlySet<string> Names()
    {
        lock (Lock)
        {
            long now = Environment.TickCount64;
            if (_at != long.MinValue && now - _at < MaxAgeMs) return _names;
            var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                foreach (var p in Process.GetProcesses())
                {
                    try { set.Add(p.ProcessName); } catch { /* it exited while we were looking */ }
                    finally { p.Dispose(); }
                }
            }
            catch { }
            _names = set; _at = now; Scans++;
            return _names;
        }
    }

    public static bool IsRunning(string name) => Names().Contains(name);
}
