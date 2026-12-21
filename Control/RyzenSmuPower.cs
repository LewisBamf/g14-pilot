using PawnIO;

namespace G14Pilot.Control;

/// <summary>
/// CPU power limits, temperature limit and Curve Optimizer through the Ryzen SMU, using the PawnIO driver and the same
/// commands G-Helper uses (ported code in Smu/). Needs administrator rights and the PawnIO driver. The driver is only
/// opened between Open() and Close(), i.e. while a game session is being managed.
/// </summary>
public sealed class RyzenSmuPower : IPowerHardware
{
    RyzenSmuService? _smu;
    string? _problem;
    bool _needsReapply, _supportsCo, _probed;

    public string Name => "Ryzen SMU (PawnIO driver)";
    public string? Problem => _problem;
    public bool NeedsReapply => _needsReapply;
    public bool SupportsCurveOffset => _supportsCo;
    public bool SupportsTempLimit => _problem is null;

    /// <param name="probeNow">False defers all driver access until the first Open() (used while a guarded game is running).</param>
    public RyzenSmuPower(bool probeNow = true) { if (probeNow) Probe(); }

    void Probe()
    {
        _probed = true;
        if (!OperatingSystem.IsWindows()) { _problem = "The Ryzen power route only exists on Windows."; return; }
        if (!CpuInfo.IsAMD) { _problem = "This isn't an AMD Ryzen CPU, so the Ryzen power route doesn't apply."; return; }

        using (var probe = new PawnIOWrapper())
        {
            switch (probe.Connect())
            {
                case PawnIOWrapper.ConnectResult.NotInstalled:
                    _problem = "The PawnIO driver isn't installed. Install it with:  winget install namazso.PawnIO  (it is the driver G-Helper uses for Ryzen power limits).";
                    return;
                case PawnIOWrapper.ConnectResult.AccessDenied:
                    _problem = "G14 Pilot needs administrator rights to use the Ryzen power route. The installer sets this up; if you started it by hand, use an administrator terminal.";
                    return;
                case PawnIOWrapper.ConnectResult.OtherError:
                    _problem = "The PawnIO driver is present but couldn't be opened.";
                    return;
            }
        }

        if (!OpenCore()) return;
        try
        {
            var family = _smu!.Family;
            if (family == CpuFamily.Unknown)
            {
                _problem = $"This CPU ({_smu.CpuCodeName}) isn't supported by the Ryzen power route.";
                return;
            }
            _needsReapply = family is CpuFamily.Renoir or CpuFamily.Mobile;   // G-Helper: firmware resets these under load
            _supportsCo = CpuInfo.IsSupportedUV() &&
                          family is CpuFamily.Renoir or CpuFamily.Mobile or CpuFamily.StrixPoint or CpuFamily.StrixHalo or CpuFamily.Raphael;
        }
        finally { CloseCore(); }
    }

    public bool Open()
    {
        if (!_probed) Probe();
        return _problem is null && OpenCore();
    }

    bool OpenCore()
    {
        if (_smu is not null) return true;
        try
        {
            var s = new RyzenSmuService();
            if (!s.Initialize(typeof(RyzenSmuPower).Assembly))
            {
                s.Dispose();
                _problem ??= "The PawnIO driver is installed but the Ryzen module couldn't be loaded.";
                return false;
            }
            _smu = s;
            return true;
        }
        catch (Exception ex)
        {
            _problem ??= $"Couldn't open the Ryzen power route: {ex.Message}";
            return false;
        }
    }

    public void Close() => CloseCore();

    void CloseCore()
    {
        _smu?.Dispose();
        _smu = null;
    }

    public CpuLimits Read()
    {
        if (_smu is null) return new(-1, -1, -1);
        try
        {
            var pl = _smu.GetPowerLimits();
            if (pl is null) return new(-1, -1, -1);
            return new((int)Math.Round(pl.Stapm), (int)Math.Round(pl.Slow), (int)Math.Round(pl.Fast), (int)Math.Round(pl.TctlTemp));
        }
        catch { return new(-1, -1, -1); }
    }

    public bool Set(CpuLimits l)
    {
        if (_smu is null) return false;
        int fast = l.FastW > 0 ? l.FastW : l.SlowW;
        if (!Safety.PlausibleW(l.SplW) || !Safety.PlausibleW(l.SlowW) || !Safety.PlausibleW(fast)) return false;
        try { return _smu.SetAllLimits(l.SplW, fast, l.SlowW); }
        catch { return false; }
    }

    public bool SetCurveOffset(int steps)
    {
        if (_smu is null || !_supportsCo || steps < Safety.MinCo || steps > Safety.MaxCo) return false;
        try { return _smu.SetCoAll(steps) == SmuStatus.OK; }
        catch { return false; }
    }

    public bool SetTempLimit(int celsius)
    {
        if (_smu is null || celsius < Safety.MinTempC || celsius > Safety.MaxTempC + 1) return false;
        try { return _smu.SetThm(celsius) == SmuStatus.OK; }
        catch { return false; }
    }

    public void Dispose() => Close();
}
