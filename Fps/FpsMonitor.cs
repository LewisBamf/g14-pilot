namespace G14Pilot.Fps;

/// <summary>
/// Starts frame capture when a game session begins and stops it when it ends. Stays off for Valorant (anti-cheat guard)
/// and while switched off. Never throws into the main loop.
/// </summary>
public sealed class FpsMonitor : IDisposable
{
    readonly IFrameSource _src;
    readonly FrameStats _stats = new();
    readonly object _lock = new();
    readonly string _cfgPath;
    bool _enabled = true;
    bool _active, _guarded;
    IReadOnlyCollection<string> _names = Array.Empty<string>();
    DateTime _startedAt;

    public FpsMonitor(IFrameSource src, string dataDir)
    {
        _src = src;
        _cfgPath = Path.Combine(dataDir, "fps.json");
        try { if (File.Exists(_cfgPath)) _enabled = !File.ReadAllText(_cfgPath).Contains("\"enabled\": false") && !File.ReadAllText(_cfgPath).Contains("\"enabled\":false"); } catch { }
    }

    public bool Enabled { get { lock (_lock) return _enabled; } }

    public void SetEnabled(bool on)
    {
        lock (_lock)
        {
            _enabled = on;
            try { File.WriteAllText(_cfgPath, "{ \"enabled\": " + (on ? "true" : "false") + " }"); } catch { }
            if (!on) _src.Stop();
            else if (_active && !_guarded) StartLocked();
        }
    }

    public void Begin(IReadOnlyCollection<string> processNames, string? guard)
    {
        lock (_lock)
        {
            _stats.Reset();
            _names = processNames; _active = true; _guarded = guard is not null; _startedAt = DateTime.Now;
            if (_enabled && !_guarded) StartLocked();
        }
    }

    void StartLocked() { try { _src.Start(_names, ms => _stats.Add(ms)); } catch { } }

    /// <summary>Valorant appeared (or went away) mid-session.</summary>
    public void SetGuard(string? guard)
    {
        lock (_lock)
        {
            bool g = guard is not null;
            if (g == _guarded) return;
            _guarded = g;
            if (g) _src.Stop();
            else if (_active && _enabled) StartLocked();
        }
    }

    /// <summary>Called every few seconds: if PresentMon died (game restarted, etc.) start it again.</summary>
    public void Tick()
    {
        lock (_lock)
        {
            if (_active && _enabled && !_guarded && !_src.Running && (DateTime.Now - _startedAt).TotalSeconds > 5) StartLocked();
        }
    }

    public FpsSnapshot End()
    {
        lock (_lock)
        {
            var snap = Snapshot();
            _active = false;
            try { _src.Stop(); } catch { }
            return snap;
        }
    }

    public FpsSnapshot Snapshot()
    {
        lock (_lock)
        {
            string state = !_enabled ? "off" : !_src.Available ? "unavailable" : _guarded ? "guarded" : !_active ? "waiting" : "capturing";
            string? why = state switch
            {
                "unavailable" => _src.Problem,
                "guarded" => "Paused while Valorant runs (anti-cheat).",
                _ => null,
            };
            return _stats.Snapshot(_src.Available, state, why);
        }
    }

    public void Dispose() { try { _src.Stop(); } catch { } }
}
