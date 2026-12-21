using System.Diagnostics;

namespace G14Pilot.Games;

/// <summary>Finds a running game by process name (without ".exe"). Extend via pilot.json.</summary>
public sealed class GameDetector
{
    /// <summary>The built-in starter list of popular games (see <see cref="GameCatalog"/>). Add your own from the Profiles tab.</summary>
    static readonly Dictionary<string, string> Defaults = new(GameCatalog.ProcessMap(), StringComparer.OrdinalIgnoreCase);

    readonly Dictionary<string, string> _map;

    public GameDetector(IReadOnlyDictionary<string, string>? extra = null)
    {
        _map = new Dictionary<string, string>(Defaults, StringComparer.OrdinalIgnoreCase);
        if (extra is not null)
            foreach (var (proc, label) in extra) _map[proc] = label;
    }

    public IReadOnlyDictionary<string, string> Known() { lock (_map) return new Dictionary<string, string>(_map, StringComparer.OrdinalIgnoreCase); }

    public void Add(string process, string label) { lock (_map) _map[process] = label; }

    public string? Detect()
    {
        foreach (var p in Process.GetProcesses())
        {
            try
            {
                string? label;
                lock (_map) _map.TryGetValue(p.ProcessName, out label);
                if (label is not null) return label;
            }
            catch { /* process exited mid-enumeration */ }
            finally { p.Dispose(); }
        }
        return null;
    }
}
