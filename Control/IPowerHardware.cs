namespace G14Pilot.Control;

/// <summary>CPU limits in watts (and the CPU thermal limit in C). -1 means "not reported".</summary>
public readonly record struct CpuLimits(int SplW, int SlowW, int FastW, int TempC = -1);

/// <summary>Absolute bounds no profile or setting can exceed.</summary>
public static class Safety
{
    public const int MinW = 25, MaxW = 120;
    public const int MinTempC = 75, MaxTempC = 95;
    public const int MinCo = -25, MaxCo = 0;      // Curve Optimizer steps; G-Helper allows -40, we stop at -25
    public static bool PlausibleW(int w) => w is >= MinW and <= MaxW;
}

/// <summary>
/// The only things the governor can touch. A backend reads the real values back so every change can be verified.
/// Open/Close bracket use of any kernel driver: nothing stays open while no game is running.
/// </summary>
public interface IPowerHardware : IDisposable
{
    string Name { get; }

    /// <summary>Why this backend can't be used right now (driver missing, needs admin...), or null.</summary>
    string? Problem { get; }

    bool Open();
    void Close();

    /// <summary>Current limits as the hardware reports them (-1 fields when unreadable). Requires Open().</summary>
    CpuLimits Read();

    /// <summary>Sets SPL / sPPT / fPPT. Refuses values outside <see cref="Safety"/>. FastW &lt;= 0 means "same as slow".</summary>
    bool Set(CpuLimits limits);

    /// <summary>Some firmware quietly resets limits under load; the governor re-writes them periodically if so.</summary>
    bool NeedsReapply { get; }

    bool SupportsCurveOffset { get; }
    /// <summary>All-core Curve Optimizer offset (negative = undervolt). Cannot be read back.</summary>
    bool SetCurveOffset(int steps);

    bool SupportsTempLimit { get; }
    bool SetTempLimit(int celsius);
}
