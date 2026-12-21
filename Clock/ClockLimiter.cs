using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using G14Pilot.Control;

namespace G14Pilot.Clocks;

/// <summary>
/// Holds the CPU's top clock at a fixed value. It only uses Windows' own power-plan setting
/// ("Maximum processor frequency"), so no kernel driver is involved and nothing can crash the PC the way a voltage change can:
/// the worst a cap can do is cost some speed, and it is removed when the game closes.
/// </summary>
public interface IClockLimiter
{
    bool Available { get; }
    string? Problem { get; }
    /// <summary>The cap this app has in place right now (MHz), or 0.</summary>
    int Current { get; }
    /// <summary>Saves the original setting to disk, then sets the cap and reads it back. False = not applied (and nothing is left changed).</summary>
    bool Apply(int mhz);
    /// <summary>True if the power plan was switched (by something else) since the cap went in.</summary>
    bool SchemeChanged();
    /// <summary>Puts the original setting back. True when confirmed (or there was nothing to restore).</summary>
    bool Restore();
    /// <summary>At start-up: undoes a cap that an earlier run left behind (crash, power cut).</summary>
    bool Recover();
}

public sealed class ClockState
{
    public bool Modified { get; set; }
    public List<ClockSchemeEntry> Entries { get; set; } = new();
    public DateTime? At { get; set; }

    public static ClockState Load(string path)
    {
        try { if (File.Exists(path)) return JsonSerializer.Deserialize<ClockState>(File.ReadAllText(path), ControlConfig.Json) ?? new(); }
        catch { }
        return new ClockState();
    }
    public void Save(string path) => Disk.WriteAtomic(path, JsonSerializer.Serialize(this, ControlConfig.Json));
}

/// <summary>A power plan we changed, with the AC / battery values it had before.</summary>
public sealed class ClockSchemeEntry
{
    public string Scheme { get; set; } = "";
    public int Ac { get; set; }
    public int Dc { get; set; }
}

/// <summary>The real thing: <c>powercfg</c> on the active power plan. Windows only; works without administrator rights.</summary>
public sealed class PowerPlanClock : IClockLimiter
{
    const string SubProcessor = "54533251-82be-4824-96c1-47b60b740d00";
    const string FreqMax = "75b0ae3f-bce0-45a7-8c89-c9611c25e100";

    readonly string _statePath;
    readonly ClockState _state;
    string? _problem;
    string? _scheme;
    int _current;

    public PowerPlanClock(string dataDir)
    {
        _statePath = Path.Combine(dataDir, "clock-state.json");
        _state = ClockState.Load(_statePath);
        if (!OperatingSystem.IsWindows()) _problem = "Clock management uses the Windows power plan, so it only works on Windows.";
    }

    public bool Available => _problem is null;
    public string? Problem => _problem;
    public int Current => _current;

    public bool Apply(int mhz)
    {
        if (_problem is not null || mhz < 1000 || mhz > 6000) return false;
        var scheme = ActiveScheme();
        if (scheme is null) { _problem = "Couldn't read the active Windows power plan."; return false; }
        var orig = Query(scheme);
        if (orig is null)
        {
            _problem = "This power plan has no \"Maximum processor frequency\" setting, so clock management can't be used.";
            return false;
        }

        // Write the original down BEFORE changing anything.
        if (!_state.Entries.Any(e => e.Scheme.Equals(scheme, StringComparison.OrdinalIgnoreCase)))
            _state.Entries.Add(new ClockSchemeEntry { Scheme = scheme, Ac = orig.Value.ac, Dc = orig.Value.dc });
        _state.Modified = true;
        _state.At = DateTime.Now;
        _state.Save(_statePath);

        bool ok = Set(scheme, mhz, mhz) && Query(scheme) is { } now && now.ac == mhz && now.dc == mhz;
        if (!ok) { Restore(); return false; }
        _scheme = scheme;
        _current = mhz;
        return true;
    }

    public bool SchemeChanged() => _scheme is not null && ActiveScheme() is { } s && !s.Equals(_scheme, StringComparison.OrdinalIgnoreCase);

    public bool Restore()
    {
        if (!_state.Modified) { _current = 0; return true; }
        bool all = true;
        foreach (var e in _state.Entries.ToList())
        {
            if (Set(e.Scheme, e.Ac, e.Dc) && Query(e.Scheme) is { } n && n.ac == e.Ac && n.dc == e.Dc) _state.Entries.Remove(e);
            else if (Query(e.Scheme) is null) _state.Entries.Remove(e);     // plan no longer exists: nothing to restore
            else all = false;
        }
        if (all)
        {
            _state.Modified = false; _state.Entries.Clear();
            _current = 0; _scheme = null;
        }
        _state.Save(_statePath);
        return all;
    }

    public bool Recover() => !_state.Modified || Restore();

    // ---- powercfg plumbing ----

    string? ActiveScheme() => ParseScheme(Run("/getactivescheme"));

    /// <summary>Pulls the plan's GUID out of <c>powercfg /getactivescheme</c> output.</summary>
    public static string? ParseScheme(string? output)
    {
        var m = output is null ? null : Regex.Match(output, @"[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12}");
        return m is { Success: true } ? m.Value.ToLowerInvariant() : null;
    }

    /// <summary>The last two hex numbers in <c>powercfg /query</c> output are always "current AC" then "current DC" (works in any language).</summary>
    public static (int ac, int dc)? ParseIndexes(string? output)
    {
        if (output is null) return null;
        var hex = Regex.Matches(output, @"0x[0-9a-fA-F]{8}").Select(x => Convert.ToInt64(x.Value, 16)).ToList();
        if (hex.Count < 2) return null;
        return ((int)Math.Min(hex[^2], int.MaxValue), (int)Math.Min(hex[^1], int.MaxValue));
    }

    /// <summary>Current AC and battery values (MHz, 0 = no limit), or null if the setting doesn't exist.</summary>
    (int ac, int dc)? Query(string scheme)
    {
        return ParseIndexes(Run($"/query {scheme} {SubProcessor} {FreqMax}"));
    }

    bool Set(string scheme, int ac, int dc)
    {
        if (Run($"/setacvalueindex {scheme} {SubProcessor} {FreqMax} {ac}") is null) return false;
        if (Run($"/setdcvalueindex {scheme} {SubProcessor} {FreqMax} {dc}") is null) return false;
        var active = ActiveScheme();
        if (active is not null && active.Equals(scheme, StringComparison.OrdinalIgnoreCase)) return Run($"/setactive {scheme}") is not null;
        return true;
    }

    static string? Run(string args)
    {
        try
        {
            var psi = new ProcessStartInfo("powercfg.exe", args)
            {
                UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
            };
            using var p = Process.Start(psi);
            if (p is null) return null;
            var task = p.StandardOutput.ReadToEndAsync();
            if (!p.WaitForExit(6000)) { try { p.Kill(); } catch { } return null; }
            var text = task.GetAwaiter().GetResult();
            return p.ExitCode == 0 ? text : null;
        }
        catch { return null; }
    }
}

/// <summary>Stand-in for tests and fake mode. Optionally pretends the CPU ignores the cap.</summary>
public sealed class SimulatedClock : IClockLimiter
{
    public bool Available { get; set; } = true;
    public string? Problem { get; set; }
    public int Current { get; private set; }
    public bool IgnoresCap { get; set; }
    public bool RefuseApply { get; set; }
    public bool Switched { get; set; }
    public int Applies, Restores;
    /// <summary>What a simulated CPU should treat as its cap (0 = none). Ignored caps read as 0.</summary>
    public int Effective => IgnoresCap ? 0 : Current;

    public bool Apply(int mhz) { if (RefuseApply) return false; Current = mhz; Applies++; return true; }
    public bool SchemeChanged() => Switched && Current > 0;
    public bool Restore() { Current = 0; Switched = false; Restores++; return true; }
    public bool Recover() => true;
}
