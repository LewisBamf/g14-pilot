using System.Text.Json;

namespace G14Pilot.Control;

/// <summary>
/// Pretend firmware for testing (used with --fake-sensors). Values persist in sim-power.json so crash recovery can be
/// tested; edit that file by hand to imitate another program (e.g. G-Helper) changing a limit.
/// Test hooks (environment variables): PILOT_SIM_SPL, PILOT_SIM_IGNORE_WRITES, PILOT_SIM_PROBLEM, PILOT_SIM_REAPPLY.
/// </summary>
public sealed class SimulatedPower : IPowerHardware
{
    readonly string _path;
    int _spl = 70, _slow = 70, _fast = 80, _temp = 95, _co;
    bool _open;
    public int OpenCount { get; private set; }
    public bool IgnoreWrites { get; set; }

    public string Name => "Simulated firmware";
    public string? Problem { get; }
    public bool NeedsReapply { get; }
    public bool SupportsCurveOffset => true;
    public bool SupportsTempLimit => true;

    public SimulatedPower(string dataDir)
    {
        _path = Path.Combine(dataDir, "sim-power.json");
        if (!File.Exists(_path) && int.TryParse(Environment.GetEnvironmentVariable("PILOT_SIM_SPL"), out var e)) { _spl = e; _slow = e; _fast = e; }
        IgnoreWrites = Environment.GetEnvironmentVariable("PILOT_SIM_IGNORE_WRITES") == "1";
        NeedsReapply = Environment.GetEnvironmentVariable("PILOT_SIM_REAPPLY") == "1";
        var prob = Environment.GetEnvironmentVariable("PILOT_SIM_PROBLEM");
        Problem = string.IsNullOrEmpty(prob) ? null : prob;
        Load();
    }

    void Load()
    {
        try
        {
            if (!File.Exists(_path)) { Save(); return; }
            using var d = JsonDocument.Parse(File.ReadAllText(_path));
            var r = d.RootElement;
            _spl = r.GetProperty("spl").GetInt32();
            _slow = r.GetProperty("slow").GetInt32();
            if (r.TryGetProperty("fast", out var f)) _fast = f.GetInt32();
            if (r.TryGetProperty("temp", out var t)) _temp = t.GetInt32();
            if (r.TryGetProperty("co", out var c)) _co = c.GetInt32();
        }
        catch { }
    }

    void Save() => File.WriteAllText(_path, JsonSerializer.Serialize(new { spl = _spl, slow = _slow, fast = _fast, temp = _temp, co = _co }));

    public bool Open() { if (Problem is not null) return false; _open = true; OpenCount++; return true; }
    public void Close() => _open = false;
    public bool IsOpen => _open;

    public CpuLimits Read() { Load(); return new(_spl, _slow, _fast, _temp); }

    public bool Set(CpuLimits l)
    {
        if (!_open || !Safety.PlausibleW(l.SplW) || !Safety.PlausibleW(l.SlowW)) return false;
        if (!IgnoreWrites) { _spl = l.SplW; _slow = l.SlowW; if (l.FastW > 0) _fast = l.FastW; Save(); }
        return true;
    }

    public bool SetCurveOffset(int steps)
    {
        if (!_open || steps < Safety.MinCo || steps > Safety.MaxCo) return false;
        if (!IgnoreWrites) { _co = steps; Save(); }
        return true;
    }

    public bool SetTempLimit(int celsius)
    {
        if (!_open || celsius < Safety.MinTempC || celsius > Safety.MaxTempC + 1) return false;
        if (!IgnoreWrites) { _temp = celsius; Save(); }
        return true;
    }

    public void Dispose() { }
}
