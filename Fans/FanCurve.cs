using System.Text.Json;
using System.Text.Json.Serialization;
using G14Pilot.Control;

namespace G14Pilot.Fans;

/// <summary>
/// One fan curve: 8 points of (temperature C, fan speed %). The laptop's firmware interpolates between the points
/// and holds the last point's speed above the last temperature. This is the same 16-byte layout G-Helper uses
/// (8 temperatures, then 8 speeds).
/// </summary>
public sealed class FanCurve
{
    public const int Points = 8;
    public int[] Temps { get; set; } = new int[Points];
    public int[] Speeds { get; set; } = new int[Points];

    public FanCurve() { }
    public FanCurve(int[] temps, int[] speeds) { Temps = temps; Speeds = speeds; }

    public FanCurve Clone() => new((int[])Temps.Clone(), (int[])Speeds.Clone());

    public byte[] ToBytes()
    {
        var b = new byte[16];
        for (int i = 0; i < Points; i++) { b[i] = (byte)Temps[i]; b[8 + i] = (byte)Speeds[i]; }
        return b;
    }

    public static FanCurve? FromBytes(byte[] b)
    {
        if (b.Length < 16 || b.Take(16).All(x => x == 0)) return null;
        var c = new FanCurve();
        for (int i = 0; i < Points; i++) { c.Temps[i] = b[i]; c.Speeds[i] = b[8 + i]; }
        return c;
    }

    public bool SameAs(FanCurve o) => Temps.SequenceEqual(o.Temps) && Speeds.SequenceEqual(o.Speeds);

    /// <summary>Fan speed % this curve asks for at a temperature.</summary>
    public double SpeedAt(double temp)
    {
        if (temp <= Temps[0]) return Speeds[0];
        for (int i = 1; i < Points; i++)
            if (temp <= Temps[i])
            {
                double f = (temp - Temps[i - 1]) / Math.Max(1.0, Temps[i] - Temps[i - 1]);
                return Speeds[i - 1] + f * (Speeds[i] - Speeds[i - 1]);
            }
        return Speeds[Points - 1];
    }
}

/// <summary>
/// The safety rules every curve goes through before it can reach the hardware, whoever or whatever wrote it
/// (the editor, a hand-edited file, a bug). A curve can be quieter than the laptop's own, but never so quiet that
/// the chip is left to cook.
/// </summary>
public static class FanSafety
{
    // temperature C -> minimum fan speed %. Between points it is a straight line; above the last it stays at 100.
    static readonly (int T, int Pct)[] Floor = { (60, 0), (70, 25), (75, 40), (80, 55), (85, 70), (90, 85), (95, 100) };

    public const int MinTemp = 25, MaxLastTemp = 92, MinGap = 3;

    /// <summary>The slowest the fan may run at this temperature.</summary>
    public static int FloorAt(double temp)
    {
        if (temp <= Floor[0].T) return Floor[0].Pct;
        for (int i = 1; i < Floor.Length; i++)
            if (temp <= Floor[i].T)
            {
                double f = (temp - Floor[i - 1].T) / (double)(Floor[i].T - Floor[i - 1].T);
                return (int)Math.Ceiling(Floor[i - 1].Pct + f * (Floor[i].Pct - Floor[i - 1].Pct));
            }
        return 100;
    }

    public static (int T, int Pct)[] FloorLine => Floor;

    /// <summary>
    /// Returns a safe copy plus a list of what had to be changed (empty if nothing).
    /// Rules: temperatures rise by at least 3 C and stop by 92 C; speeds 0-100 and never fall as it gets hotter;
    /// every point at or above the floor line; the last point is 100 %, so anything hotter than the curve runs flat out.
    /// </summary>
    public static (FanCurve Curve, List<string> Changes) Sanitise(FanCurve input)
    {
        var c = new FanCurve();
        var changes = new List<string>();
        if (input.Temps is not { Length: FanCurve.Points } || input.Speeds is not { Length: FanCurve.Points })
        {
            changes.Add("Curve was not 8 points, so it was replaced.");
            return (Defaults.Normal.Cpu.Clone(), changes);
        }

        // temperatures: strictly rising, last point <= 92
        for (int i = 0; i < FanCurve.Points; i++)
        {
            int t = Math.Clamp(input.Temps[i], MinTemp, 100);
            int lo = i == 0 ? MinTemp : c.Temps[i - 1] + MinGap;
            if (t < lo) t = lo;
            c.Temps[i] = t;
        }
        if (c.Temps[^1] > MaxLastTemp)
        {
            c.Temps[^1] = MaxLastTemp;
            for (int i = FanCurve.Points - 2; i >= 0; i--)
                if (c.Temps[i] > c.Temps[i + 1] - MinGap) c.Temps[i] = c.Temps[i + 1] - MinGap;
        }
        if (!c.Temps.SequenceEqual(input.Temps)) changes.Add("Temperatures nudged so they rise steadily and finish by 92 C.");

        // speeds
        bool raised = false;
        int prev = 0;
        for (int i = 0; i < FanCurve.Points; i++)
        {
            int s = Math.Clamp(input.Speeds[i], 0, 100);
            int floor = FloorAt(c.Temps[i]);
            if (s < floor) { s = floor; raised = true; }
            if (s < prev) { s = prev; raised = true; }
            c.Speeds[i] = s; prev = s;
        }
        if (c.Speeds[^1] != 100) { c.Speeds[^1] = 100; raised = true; }
        if (raised) changes.Add("Some speeds were raised to the safety minimum for their temperature.");
        return (c, changes);
    }
}

public sealed record FanPreset(FanCurve Cpu, FanCurve Gpu);

public static class Defaults
{
    // Silent: for late at night. Fans stay off until ~58 C, then follow the safety line closely.
    public static FanPreset Silent => new(
        new FanCurve(new[] { 30, 50, 58, 64, 70, 76, 82, 90 }, new[] { 0, 0, 0, 12, 25, 45, 62, 100 }),
        new FanCurve(new[] { 30, 50, 58, 64, 70, 76, 82, 90 }, new[] { 0, 0, 0, 12, 25, 45, 62, 100 }));

    // Normal: everyday use, quiet at idle, ramps early enough to stay out of the 80s.
    public static FanPreset Normal => new(
        new FanCurve(new[] { 30, 45, 52, 58, 64, 70, 78, 88 }, new[] { 0, 10, 20, 28, 38, 52, 72, 100 }),
        new FanCurve(new[] { 30, 45, 52, 58, 64, 70, 78, 88 }, new[] { 0, 10, 20, 28, 38, 52, 72, 100 }));

    // Gaming: maximum effort. Starts at 30 % so the heat never gets a head start, flat out from 86 C.
    public static FanPreset Gaming => new(
        new FanCurve(new[] { 30, 45, 55, 62, 68, 74, 80, 86 }, new[] { 30, 40, 55, 70, 80, 90, 95, 100 }),
        new FanCurve(new[] { 30, 45, 55, 62, 68, 74, 80, 86 }, new[] { 30, 40, 55, 70, 80, 90, 95, 100 }));

    public static FanPreset For(string name) => name switch { "silent" => Silent, "gaming" => Gaming, _ => Normal };
}

/// <summary>Saved settings for fan control (fans.json).</summary>
public sealed class FanConfig
{
    public const int CurrentVersion = 1;
    public int ConfigVersion { get; set; } = CurrentVersion;

    /// <summary>off = leave the laptop's own fan curve alone (default). auto = pick by what you're doing. silent / normal / gaming = fixed preset.</summary>
    public string Mode { get; set; } = "off";

    public FanPreset Silent { get; set; } = Defaults.Silent;
    public FanPreset Normal { get; set; } = Defaults.Normal;
    public FanPreset Gaming { get; set; } = Defaults.Gaming;

    /// <summary>
    /// keep = leave the laptop's performance mode alone. turbo = switch to Turbo while fan control is on (and back afterwards).
    /// The firmware caps how fast the fans may spin in the other modes, so a custom curve can't reach full speed there.
    /// </summary>
    public string PerfMode { get; set; } = "keep";

    /// <summary>In auto mode: use Silent between these hours when no game is running.</summary>
    public bool AutoSilentSchedule { get; set; } = true;
    public int SilentFromHour { get; set; } = 23;
    public int SilentToHour { get; set; } = 7;

    /// <summary>Heat-soak advice on/off and the CPU temperature that counts as "hot and fans flat out".</summary>
    public bool HeatSoakAdvice { get; set; } = true;
    public int HeatSoakCpuC { get; set; } = 88;

    /// <summary>How long (minutes) fan control stays off after the watchdog gives up on a custom curve.</summary>
    public int WatchdogHoldMin { get; set; } = 10;

    public static readonly string[] Modes = { "off", "auto", "silent", "normal", "gaming" };

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
    };

    public FanConfig Normalised()
    {
        if (!Modes.Contains(Mode)) Mode = "off";
        if (PerfMode != "turbo") PerfMode = "keep";
        SilentFromHour = Math.Clamp(SilentFromHour, 0, 23);
        SilentToHour = Math.Clamp(SilentToHour, 0, 23);
        HeatSoakCpuC = Math.Clamp(HeatSoakCpuC, 80, 95);
        WatchdogHoldMin = Math.Clamp(WatchdogHoldMin, 2, 120);
        Silent = Fix(Silent, Defaults.Silent); Normal = Fix(Normal, Defaults.Normal); Gaming = Fix(Gaming, Defaults.Gaming);
        return this;
    }

    static FanPreset Fix(FanPreset? p, FanPreset fallback)
    {
        if (p?.Cpu is null || p.Gpu is null) return fallback;
        return new FanPreset(FanSafety.Sanitise(p.Cpu).Curve, FanSafety.Sanitise(p.Gpu).Curve);
    }

    public FanPreset Preset(string name) => name switch { "silent" => Silent, "gaming" => Gaming, _ => Normal };

    public static FanConfig Load(string dir)
    {
        try
        {
            string path = Path.Combine(dir, "fans.json");
            if (File.Exists(path))
                return (JsonSerializer.Deserialize<FanConfig>(File.ReadAllText(path), Json) ?? new FanConfig()).Normalised();
        }
        catch { /* unreadable file: fall back to safe defaults (fans off = laptop's own curve) */ }
        return new FanConfig();
    }

    public void Save(string dir)
    {
        try { Directory.CreateDirectory(dir); Disk.WriteAtomic(Path.Combine(dir, "fans.json"), JsonSerializer.Serialize(Normalised(), Json)); }
        catch { }
    }
}
