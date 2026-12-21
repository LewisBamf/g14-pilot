namespace G14Pilot.Games;

/// <summary>How a game tends to load the laptop. Used to pick sensible starting settings; real sessions then refine it.</summary>
public static class GameKinds
{
    public const string Cpu = "cpu";            // CPU-bound, or frame-capped well below what the GPU can do
    public const string Gpu = "gpu";            // GPU-bound: the CPU has spare headroom it can give back as heat
    public const string Balanced = "balanced";

    public static bool IsValid(string? k) => k is Cpu or Gpu or Balanced;

    public static string Describe(string kind) => kind switch
    {
        Cpu => "CPU-bound / frame-capped",
        Gpu => "GPU-bound",
        _ => "Balanced",
    };

    /// <summary>Degrees added to the target temperature for this kind of game.</summary>
    public static int TargetOffset(string kind) => kind switch { Gpu => -5, Cpu => +1, _ => 0 };

    /// <summary>Kind seen in real sessions: how busy the GPU was on average.</summary>
    public static string FromUtil(double avgGpuUtil) => avgGpuUtil >= 88 ? Gpu : avgGpuUtil < 65 ? Cpu : Balanced;
}

public sealed record KnownGame(string Process, string Label, string Kind, bool KernelHostile = false, string Note = "");

/// <summary>
/// A starter list of popular games: process name (as in Task Manager, without .exe), a name, how it usually loads a laptop,
/// and whether its anti-cheat is touchy about drivers. It only gives the first guess; each game's own sessions refine it.
/// Labels of games from earlier versions are kept as they were so existing sessions and profiles still match.
/// </summary>
public static class GameCatalog
{
    /// <summary>Session and profile names are stored with underscores instead of spaces (that is how a session's name is made safe), so catalog labels are too. The dashboard shows them with spaces.</summary>
    static readonly KnownGame[] Raw =
    {
        new("cs2", "CS2", GameKinds.Cpu, Note: "VAC anti-cheat; no driver issues expected"),
        new("dota2", "Dota 2", GameKinds.Cpu),
        new("VALORANT-Win64-Shipping", "Valorant", GameKinds.Cpu, KernelHostile: true, Note: "Vanguard anti-cheat: the driver is never touched while it runs"),
        new("League of Legends", "League of Legends", GameKinds.Cpu, KernelHostile: true, Note: "Vanguard anti-cheat: the driver is never touched while it runs"),
        new("RocketLeague", "RocketLeague", GameKinds.Balanced),
        new("RainbowSix", "Siege", GameKinds.Cpu, Note: "BattlEye anti-cheat"),
        new("RainbowSix_Vulkan", "Siege", GameKinds.Cpu, Note: "BattlEye anti-cheat"),
        new("RustClient", "Rust", GameKinds.Cpu),
        new("FSD-Win64-Shipping", "DeepRockGalactic", GameKinds.Balanced),
        new("FortniteClient-Win64-Shipping", "Fortnite", GameKinds.Balanced, Note: "Easy Anti-Cheat"),
        new("r5apex", "Apex Legends", GameKinds.Balanced, Note: "Easy Anti-Cheat"),
        new("r5apex_dx12", "Apex Legends", GameKinds.Balanced, Note: "Easy Anti-Cheat"),
        new("Overwatch", "Overwatch 2", GameKinds.Balanced),
        new("cod", "Call of Duty", GameKinds.Balanced),
        new("TslGame", "PUBG", GameKinds.Balanced, Note: "BattlEye anti-cheat"),
        new("EscapeFromTarkov", "Tarkov", GameKinds.Cpu, Note: "BattlEye anti-cheat"),
        new("Destiny2", "Destiny 2", GameKinds.Balanced),
        new("helldivers2", "Helldivers 2", GameKinds.Balanced),
        new("GTA5", "GTA V", GameKinds.Balanced),
        new("Fallout4", "Fallout 4", GameKinds.Balanced),
        new("SkyrimSE", "Skyrim", GameKinds.Balanced),
        new("bg3", "Baldurs Gate 3", GameKinds.Balanced),
        new("bg3_dx11", "Baldurs Gate 3", GameKinds.Balanced),
        new("eldenring", "Elden Ring", GameKinds.Gpu, Note: "Easy Anti-Cheat when online"),
        new("Cyberpunk2077", "Cyberpunk 2077", GameKinds.Gpu),
        new("RDR2", "Red Dead 2", GameKinds.Gpu),
        new("witcher3", "Witcher 3", GameKinds.Gpu),
        new("HogwartsLegacy", "Hogwarts Legacy", GameKinds.Gpu),
        new("Starfield", "Starfield", GameKinds.Gpu),
        new("ForzaHorizon5", "Forza Horizon 5", GameKinds.Gpu),
        new("Palworld-Win64-Shipping", "Palworld", GameKinds.Gpu),
    };

    public static readonly KnownGame[] All = Raw.Select(g => g with { Label = g.Label.Replace(' ', '_') }).ToArray();

    static readonly Dictionary<string, KnownGame> ByProcess = All.ToDictionary(g => g.Process, StringComparer.OrdinalIgnoreCase);

    public static KnownGame? ByProcessName(string process) => ByProcess.TryGetValue(process, out var g) ? g : null;

    public static KnownGame? ByLabel(string label) { label = label.Replace(' ', '_'); return All.FirstOrDefault(g => g.Label.Equals(label, StringComparison.OrdinalIgnoreCase)); }

    public static bool IsKernelHostile(string label) => ByLabel(label)?.KernelHostile ?? false;

    /// <summary>Process name -> label for every catalog game (used as the detector's built-in list).</summary>
    public static IEnumerable<KeyValuePair<string, string>> ProcessMap() => All.Select(g => new KeyValuePair<string, string>(g.Process, g.Label));

    /// <summary>A readable label for a process that isn't in the catalog: "my_game_x64" becomes "My_Game_X64".</summary>
    public static string GuessLabel(string process)
    {
        var known = ByProcessName(process);
        if (known is not null) return known.Label;
        var words = process.Replace('_', ' ').Replace('-', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return string.Join('_', words.Select(w => char.ToUpperInvariant(w[0]) + w[1..]));
    }
}
