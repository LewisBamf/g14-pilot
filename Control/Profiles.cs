using System.Diagnostics;
using System.Text.Json;

namespace G14Pilot.Control;

/// <summary>Per-game overrides. Any field left null inherits the default from the Power governor settings.</summary>
public sealed class GameProfile
{
    /// <summary>Run the power governor for this game (it adjusts the CPU power limit to hold the target temperature).</summary>
    public bool? Governor { get; set; }
    public int? TargetC { get; set; }
    public int? MinW { get; set; }
    public int? NormalW { get; set; }
    /// <summary>CPU undervolt for this game (Curve Optimizer steps, 0 to -25).</summary>
    public int? CoOffset { get; set; }
    /// <summary>CPU temperature limit for this game in C (0 = off).</summary>
    public int? TempLimitC { get; set; }
    /// <summary>False = never touch the kernel driver while this game runs (the default for Valorant).</summary>
    public bool? AllowKernel { get; set; }
    /// <summary>How this game loads the laptop: "cpu", "gpu" or "balanced". Empty = use what the catalog / real sessions say.</summary>
    public string? Kind { get; set; }
    /// <summary>CPU power limit (W) to start the very first session with. Empty = automatic (GPU-bound games start lower).</summary>
    public int? StartW { get; set; }
    /// <summary>Run the Sonos optimiser (background priority etc.) for this game. Empty = follow the optimiser's own switch.</summary>
    public bool? Optimiser { get; set; }
}

public sealed class ProfileSet
{
    public Dictionary<string, GameProfile> Games { get; set; } = new(StringComparer.OrdinalIgnoreCase);
}

public sealed record EffectiveProfile(
    string Game, bool Governor, int TargetC, int MinW, int NormalW, int CoOffset, int TempLimitC, bool AllowKernel,
    string Kind, string KindSource, int StartW);

public static class ProfileStore
{
    public static ProfileSet Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var set = JsonSerializer.Deserialize<ProfileSet>(File.ReadAllText(path), ControlConfig.Json) ?? new();
                set.Games = new Dictionary<string, GameProfile>(set.Games, StringComparer.OrdinalIgnoreCase);
                return set;
            }
        }
        catch { }
        return new ProfileSet();
    }

    public static void Save(string path, ProfileSet set) => Disk.WriteAtomic(path, JsonSerializer.Serialize(set, ControlConfig.Json));

    /// <summary>Games whose anti-cheat is known to be touchy about kernel drivers.</summary>
    public static bool IsKernelHostile(string game) => Games.GameCatalog.IsKernelHostile(game);

    /// <summary>Works out the settings for a game: your overrides first, then what real sessions showed, then the catalog's guess.</summary>
    public static EffectiveProfile Resolve(ControlConfig cfg, ProfileSet set, string game, string? observedKind = null)
    {
        set.Games.TryGetValue(game, out var p);
        p ??= new GameProfile();

        string kind, source;
        var known = Games.GameCatalog.ByLabel(game);
        if (Games.GameKinds.IsValid(p.Kind)) { kind = p.Kind!; source = "set by you"; }
        else if (Games.GameKinds.IsValid(observedKind)) { kind = observedKind!; source = "seen in your sessions"; }
        else if (known is not null) { kind = known.Kind; source = "starter list"; }
        else { kind = Games.GameKinds.Balanced; source = "not known yet"; }
        bool guessed = source != "not known yet";

        int startW = p.StartW ?? (guessed && kind == Games.GameKinds.Gpu ? GpuStartW : 0);
        int target = p.TargetC ?? cfg.TargetC + (guessed ? Games.GameKinds.TargetOffset(kind) : 0);

        return new EffectiveProfile(
            game,
            p.Governor ?? true,
            Math.Clamp(target, 80, 94),
            Math.Clamp(p.MinW ?? cfg.MinW, Safety.MinW, 100),
            p.NormalW ?? cfg.NormalW,
            Math.Clamp(p.CoOffset ?? cfg.CoOffset, Safety.MinCo, Safety.MaxCo),
            (p.TempLimitC ?? cfg.TempLimitC) is var t && t == 0 ? 0 : Math.Clamp(t, Safety.MinTempC, Safety.MaxTempC),
            p.AllowKernel ?? !IsKernelHostile(game),
            kind, source, startW == 0 ? 0 : Math.Clamp(startW, Safety.MinW, Safety.MaxW));
    }

    /// <summary>First-session CPU limit for GPU-bound games: the CPU has headroom to give back, which also cools the shared heatpipes.</summary>
    public const int GpuStartW = 50;

    public static GameProfile Sanitise(GameProfile p) => new()
    {
        Governor = p.Governor,
        TargetC = p.TargetC is { } a ? Math.Clamp(a, 80, 94) : null,
        MinW = p.MinW is { } b ? Math.Clamp(b, Safety.MinW, 100) : null,
        NormalW = p.NormalW is { } c ? (c == 0 ? 0 : Math.Clamp(c, Safety.MinW, Safety.MaxW)) : null,
        CoOffset = p.CoOffset is { } d ? Math.Clamp(d, Safety.MinCo, Safety.MaxCo) : null,
        TempLimitC = p.TempLimitC is { } e ? (e == 0 ? 0 : Math.Clamp(e, Safety.MinTempC, Safety.MaxTempC)) : null,
        AllowKernel = p.AllowKernel,
        Kind = Games.GameKinds.IsValid(p.Kind) ? p.Kind : null,
        StartW = p.StartW is { } f ? (f == 0 ? 0 : Math.Clamp(f, Safety.MinW, Safety.MaxW)) : null,
        Optimiser = p.Optimiser,
    };
}

/// <summary>
/// Anti-cheat guard. While Valorant is running, or while the Riot Client (the launcher, where Vanguard does its start-up checks) is open,
/// the kernel driver is not touched at all: any changes are restored and the driver is closed first.
/// Fan and clock control don't use that driver, so they only step aside for the game itself (<see cref="GameReason"/>).
/// </summary>
public static class KernelGuard
{
    static readonly string[] GameNames = { "VALORANT", "VALORANT-Win64-Shipping" };
    static readonly string[] LauncherNames = { "RiotClientServices", "RiotClientUx", "RiotClientUxRender", "Riot Client" };

    /// <summary>Pure matcher (testable): which reason, if any, do these running process names give?</summary>
    public static string? Match(IEnumerable<string> processNames, bool includeLauncher)
    {
        var names = processNames.ToList();
        if (names.Any(n => GameNames.Contains(n, StringComparer.OrdinalIgnoreCase))) return "Valorant / Vanguard is running";
        if (includeLauncher && names.Any(n => LauncherNames.Contains(n, StringComparer.OrdinalIgnoreCase))) return "the Riot Client is open";
        return null;
    }

    static List<string> Names()
    {
        var list = new List<string>();
        try
        {
            foreach (var p in Process.GetProcesses())
            {
                try { list.Add(p.ProcessName); } catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
        return list;
    }

    static string? Sim(string file) { var f = Environment.GetEnvironmentVariable(file); return f is not null && File.Exists(f) ? f : null; }

    /// <summary>Reason the kernel driver must stay untouched (Valorant running OR the Riot Client open), or null.</summary>
    public static string? ActiveReason()
    {
        if (Sim("PILOT_SIM_GUARD_FILE") is not null) return "Valorant / Vanguard is running (simulated)";
        if (Sim("PILOT_SIM_RIOT_FILE") is not null) return "the Riot Client is open (simulated)";
        return Match(Names(), includeLauncher: true);
    }

    /// <summary>Valorant itself is running (fans and clocks step aside for this; the launcher alone doesn't matter to them).</summary>
    public static string? GameReason()
    {
        if (Sim("PILOT_SIM_GUARD_FILE") is not null) return "Valorant / Vanguard is running (simulated)";
        return Match(Names(), includeLauncher: false);
    }
}
