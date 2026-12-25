using G14Pilot.Service;

namespace G14Pilot.Laptop;

/// <summary>What the check-up looked at. Null = couldn't be read, so it's left out rather than guessed.</summary>
public sealed class CheckFacts
{
    public List<DisplayInfo> Displays { get; set; } = new();
    public bool OnBattery { get; set; }
    public string? PowerPlan { get; set; }          // GUID of the active plan
    public string? PowerMode { get; set; }          // GUID of the plugged-in "power mode" slider
    public bool? GameMode { get; set; }
    public bool? GameBarRecording { get; set; }
    public bool? MemoryIntegrity { get; set; }
    public DateTime? GpuDriverDate { get; set; }
    public string GpuDriver { get; set; } = "";
    public double? FreeGb { get; set; }
    public double? DiskGb { get; set; }
}

/// <summary>State: ok, look (worth changing), choice (a real trade-off, yours to make). Link opens the matching Windows page.</summary>
public sealed record CheckItem(string Id, string State, string Title, string Detail, string Link = "", string LinkText = "");

/// <summary>Looks for settings that hold games back. Reads only: it never changes any of them.</summary>
public static class Checkup
{
    const string Saver = "a1841308-3541-4fab-bc81-f71556f20b4a", SlowMode = "961cc777-2547-4f9d-8174-7d86181b8a7a";

    /// <summary>The only addresses the page can ask to open.</summary>
    public static readonly Dictionary<string, string> Links = new()
    {
        ["display"] = "ms-settings:display-advanced", ["power"] = "ms-settings:powersleep", ["gamemode"] = "ms-settings:gaming-gamemode",
        ["integrity"] = "windowsdefender://coreisolation", ["storage"] = "ms-settings:storagesense", ["nvidia"] = "https://www.nvidia.com/en-gb/drivers/",
    };

    public static List<CheckItem> Judge(CheckFacts f, DateTime now)
    {
        var l = new List<CheckItem>();
        foreach (var d in f.Displays)
        {
            bool slow = d.Hz < d.MaxHz * 0.97 && !(d.BuiltIn && f.OnBattery);
            l.Add(slow ? new("hz-" + d.Id, "look", $"{d.Name} is at {d.Hz} Hz", $"It can do {d.MaxHz} Hz at this resolution. Change it under Screens.")
                       : new("hz-" + d.Id, "ok", $"{d.Name} is at {d.Hz} Hz", d.Hz >= d.MaxHz * 0.97 ? "The fastest it offers at this resolution." : "Slowed down while on battery."));
        }
        if (f.PowerPlan is not null || f.PowerMode is not null)
            l.Add(f.PowerPlan == Saver ? new("power", "look", "Windows is on the Power saver plan", "It holds the CPU back even when plugged in.", "power", "Open power settings")
                : f.PowerMode == SlowMode ? new("power", "look", "Windows power mode is set to Best power efficiency", "Balanced or Best performance lets the CPU boost in games.", "power", "Open power settings")
                : new("power", "ok", "Windows power plan", "Nothing holding the CPU back."));
        if (f.GameMode is { } gm)
            l.Add(gm ? new("gamemode", "ok", "Game Mode is on", "Windows Update won’t restart or install drivers mid-game.") : new("gamemode", "look", "Game Mode is off", "With it on, Windows Update stays out of the way while you play.", "gamemode", "Open Game Mode"));
        if (f.GameBarRecording is { } gb)
            l.Add(gb ? new("gamebar", "look", "Game Bar can record in the background", "That costs a little performance in every game. You can switch it off on the Sonos page.") : new("gamebar", "ok", "Game Bar background recording is off", ""));
        if (f.GpuDriverDate is { } dd)
        {
            int months = (int)((now - dd).TotalDays / 30.4);
            l.Add(months >= 9 ? new("gpudriver", "look", $"NVIDIA driver is about {months} months old", $"You have {f.GpuDriver}. New games often need a newer one.", "nvidia", "Open NVIDIA’s driver page") : new("gpudriver", "ok", "NVIDIA driver is recent", f.GpuDriver));
        }
        if (f.FreeGb is { } free && f.DiskGb is > 0 and var size)
            l.Add(free < 20 || free / size < 0.08 ? new("disk", "look", $"Only {free:0} GB free on the Windows drive", "Windows and games slow down when it’s nearly full.", "storage", "Open storage settings") : new("disk", "ok", $"{free:0} GB free on the Windows drive", ""));
        if (f.MemoryIntegrity is { } mi)
            l.Add(mi ? new("integrity", "choice", "Memory integrity is on", "It protects Windows from bad drivers. Turning it off can give a few percent more fps in some games and nothing in others, and makes the PC less secure. Some anti-cheats want it on, so it’s fine to leave.", "integrity", "Open Core isolation")
                     : new("integrity", "ok", "Memory integrity is off", "A little faster in some games, but Windows is less protected from bad drivers."));
        return l.OrderBy(i => i.State switch { "look" => 0, "choice" => 1, _ => 2 }).ToList();
    }

    public static CheckFacts Gather(List<DisplayInfo> displays, Func<bool?> gameBar)
    {
        var f = new CheckFacts { Displays = displays, OnBattery = PowerSource.Read().OnBattery };
        if (!OperatingSystem.IsWindows()) return f;
        static void Try(Action a) { try { a(); } catch { } }
        static object? Reg(string path, string name) { using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(path); return k?.GetValue(name); }
        Try(() => f.PowerPlan = (Reg(@"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes", "ActivePowerScheme") as string)?.ToLowerInvariant());
        Try(() => f.PowerMode = (Reg(@"SYSTEM\CurrentControlSet\Control\Power\User\PowerSchemes", "ActiveOverlayAcPowerScheme") as string)?.ToLowerInvariant());
        Try(() => f.MemoryIntegrity = Reg(@"SYSTEM\CurrentControlSet\Control\DeviceGuard\Scenarios\HypervisorEnforcedCodeIntegrity", "Enabled") is int v ? v == 1 : false);
        Try(() => { using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\GameBar"); f.GameMode = k?.GetValue("AutoGameModeEnabled") is not int g || g != 0; });
        Try(() => f.GameBarRecording = gameBar());
        Try(() =>
        {
            using var cls = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Class\{4d36e968-e325-11ce-bfc1-08002be10318}");
            foreach (var n in cls?.GetSubKeyNames().Where(x => x.All(char.IsDigit)) ?? Array.Empty<string>())
            {
                using var k = cls!.OpenSubKey(n);
                if (k?.GetValue("DriverDesc") is not string desc || !desc.Contains("NVIDIA") || k.GetValue("DriverDate") is not string date) continue;
                if (!DateTime.TryParseExact(date, new[] { "M-d-yyyy", "MM-dd-yyyy" }, null, System.Globalization.DateTimeStyles.None, out var d) || d <= (f.GpuDriverDate ?? DateTime.MinValue)) continue;
                f.GpuDriverDate = d; f.GpuDriver = NvidiaVersion(k.GetValue("DriverVersion") as string ?? "");
            }
        });
        Try(() => { var c = new DriveInfo(Path.GetPathRoot(Environment.SystemDirectory)!); f.FreeGb = c.AvailableFreeSpace / 1e9; f.DiskGb = c.TotalSize / 1e9; });
        return f;
    }

    /// <summary>Windows writes 31.0.15.4633 for what NVIDIA calls 546.33.</summary>
    public static string NvidiaVersion(string v)
    {
        string digits = v.Replace(".", "");
        return digits.Length >= 5 ? digits[^5..^2] + "." + digits[^2..] : v;
    }

    public static CheckFacts Fake(List<DisplayInfo> displays) => new()
    {
        Displays = displays, PowerPlan = "381b4222-f694-41f0-9685-ff5bb260df2e", GameMode = true, GameBarRecording = true, MemoryIntegrity = true,
        GpuDriver = "537.42", GpuDriverDate = DateTime.Now.AddMonths(-14), FreeGb = 212, DiskGb = 1000,
    };
}
