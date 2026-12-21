using System.Text.Json;
using System.Text.Json.Serialization;

namespace G14Pilot.Control;

public enum ControlMode { Off, Live }

public sealed class ControlConfig
{
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public ControlMode Mode { get; set; } = ControlMode.Off;

    /// <summary>The CPU temperature (C) to aim for. A session whose CPU ran above target+2 most of the time lowers next time's power limit; one that stayed below target-6 raises it.</summary>
    public int TargetC { get; set; } = 90;

    /// <summary>Learning never lowers the CPU power limit below this (W).</summary>
    public int MinW { get; set; } = 45;

    /// <summary>Your normal CPU limit (W). 0 = use whatever the laptop had when G14 Pilot started.</summary>
    public int NormalW { get; set; } = 0;

    /// <summary>Default CPU undervolt (Curve Optimizer steps, 0 to -25; 0 = leave alone). Profiles can override it.</summary>
    public int CoOffset { get; set; } = 0;

    /// <summary>What the Curve Optimizer is normally set to (put back after a game). Set this if you already run an undervolt in G-Helper.</summary>
    public int BaselineCo { get; set; } = 0;

    /// <summary>Default CPU temperature limit in C (0 = leave the CPU's own limit alone). Profiles can override it.</summary>
    public int TempLimitC { get; set; } = 0;

    /// <summary>How far the CPU power limit drops after a session that ran hot (W).</summary>
    public int StepDownW { get; set; } = 5;

    /// <summary>Learn each game's CPU power limit from how its sessions went (applied once when the game starts).</summary>
    public bool Learning { get; set; } = true;

    /// <summary>Also learn an undervolt, 2 steps at a time and only after clean sessions. OFF by default: it is the one setting that can crash a PC.</summary>
    public bool LearnUndervolt { get; set; } = false;

    /// <summary>Learning never goes beyond this undervolt (0 to -25). A restart during a session lowers it further for that game.</summary>
    public int MaxUndervolt { get; set; } = -10;

    /// <summary>How long (seconds) a game's settings wait for a quiet moment (low CPU load) before the power/temperature limits go in anyway. The undervolt never goes in under load.</summary>
    public int QuietWaitSec { get; set; } = 90;

    /// <summary>Sessions shorter than this (seconds) aren't used for learning.</summary>
    public int LearnMinSec { get; set; } = 480;

    /// <summary>
    /// Advanced, OFF by default. Normally G14 Pilot writes once when the game starts and then leaves the CPU alone.
    /// Some firmware quietly resets limits under load; turning this on re-writes the power limit (never the undervolt) this often.
    /// </summary>
    public bool KeepLimits { get; set; } = false;
    public int ReapplySec { get; set; } = 30;

    /// <summary>Settings-file version. Older files (v0.5) are reset to a safe state once.</summary>
    public int ConfigVersion { get; set; } = CurrentVersion;
    public const int CurrentVersion = 6;
    [JsonIgnore] public bool Migrated { get; set; }

    /// <summary>Clamp everything into sane ranges (also protects against hand-edited files).</summary>
    public ControlConfig Normalised()
    {
        var c = (ControlConfig)MemberwiseClone();
        c.TargetC = Math.Clamp(TargetC, 80, 94);
        c.MinW = Math.Clamp(MinW, Safety.MinW, 100);
        c.NormalW = NormalW == 0 ? 0 : Math.Clamp(NormalW, Math.Max(c.MinW, Safety.MinW), 120);
        c.CoOffset = Math.Clamp(CoOffset, Safety.MinCo, Safety.MaxCo);
        c.BaselineCo = Math.Clamp(BaselineCo, -40, 0);
        c.TempLimitC = TempLimitC == 0 ? 0 : Math.Clamp(TempLimitC, Safety.MinTempC, Safety.MaxTempC);
        c.StepDownW = Math.Clamp(StepDownW, 1, 10);
        c.MaxUndervolt = Math.Clamp(MaxUndervolt, Safety.MinCo, Safety.MaxCo);
        c.LearnMinSec = Math.Clamp(LearnMinSec, 120, 3600);
        c.QuietWaitSec = Math.Clamp(QuietWaitSec, 20, 300);
        c.ReapplySec = Math.Clamp(ReapplySec, 15, 120);
        return c;
    }

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        WriteIndented = true,
    };

    public static ControlConfig Load(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                var c = (JsonSerializer.Deserialize<ControlConfig>(File.ReadAllText(path), Json) ?? new ControlConfig());
                if (c.ConfigVersion < CurrentVersion)
                {
                    // Settings from before the "set once, then leave alone" design: start from a safe state.
                    c.Mode = ControlMode.Off;
                    c.CoOffset = 0;
                    c.ConfigVersion = CurrentVersion;
                    c.Migrated = true;
                }
                return c.Normalised();
            }
        }
        catch { /* corrupt file: fall back to safe defaults (Off) */ }
        return new ControlConfig();
    }

    public void Save(string path) => Disk.WriteAtomic(path, JsonSerializer.Serialize(this, Json));
}

/// <summary>Written to disk BEFORE the first change, so a crash or power cut can always be undone at next start.</summary>
public sealed class ControlState
{
    public bool Modified { get; set; }
    public bool LimitsChanged { get; set; }
    public bool TempChanged { get; set; }
    public bool CoChanged { get; set; }
    public int BaselineSplW { get; set; }
    public int BaselineSlowW { get; set; }
    public int BaselineFastW { get; set; }
    public int BaselineTempC { get; set; }
    public int BaselineCo { get; set; }
    public int AppliedW { get; set; }
    public DateTime? At { get; set; }

    public static ControlState Load(string path)
    {
        try { if (File.Exists(path)) return JsonSerializer.Deserialize<ControlState>(File.ReadAllText(path), ControlConfig.Json) ?? new(); }
        catch { }
        return new ControlState();
    }

    public void Save(string path) => Disk.WriteAtomic(path, JsonSerializer.Serialize(this, ControlConfig.Json));
}
