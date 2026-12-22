using System.Text.Json;
using G14Pilot.Control;
using G14Pilot.Service;

namespace G14Pilot.Gpu;

/// <summary>Holds the graphics chip's top clock at a value. Lowering a maximum clock can cost speed but can't make the chip unstable.</summary>
public interface IGpuLimiter
{
    string? Problem { get; }
    bool Apply(int mhz);
    bool Restore();
}

/// <summary>NVIDIA's own <c>nvidia-smi</c> tool, which comes with the graphics driver. Needs administrator rights; a reboot also clears it.</summary>
public sealed class NvidiaSmi : IGpuLimiter
{
    sealed class State { public bool Modified { get; set; } }
    readonly string _path;
    readonly State _state = new();

    public string? Problem { get; private set; }

    public NvidiaSmi(string dataDir)
    {
        _path = Path.Combine(dataDir, "gpu-state.json");
        try { if (File.Exists(_path)) _state = JsonSerializer.Deserialize<State>(File.ReadAllText(_path), ControlConfig.Json) ?? new(); } catch { }
        if (!OperatingSystem.IsWindows()) Problem = "The GPU clock cap only works on Windows.";
        else if (!File.Exists(Shell.SystemPath("nvidia-smi.exe"))) Problem = "NVIDIA's nvidia-smi tool wasn't found. It comes with the graphics driver.";
        else if (_state.Modified) Restore();   // an earlier run stopped without putting it back
    }

    void Save() { try { Disk.WriteAtomic(_path, JsonSerializer.Serialize(_state, ControlConfig.Json)); } catch { } }

    static bool Worked(string? output) => output is not null
        && !output.Contains("not supported", StringComparison.OrdinalIgnoreCase) && !output.Contains("permission", StringComparison.OrdinalIgnoreCase);

    public bool Apply(int mhz)
    {
        if (Problem is not null || mhz is < 600 or > 3000) return false;
        _state.Modified = true; Save();        // on disk before anything changes
        if (Worked(Shell.Run("nvidia-smi.exe", $"-i 0 -lgc 210,{mhz}"))) return true;
        Problem = "The graphics driver refused the clock cap, so this feature is off.";
        Restore();
        return false;
    }

    public bool Restore()
    {
        if (!_state.Modified) return true;
        if (!Worked(Shell.Run("nvidia-smi.exe", "-i 0 -rgc"))) return false;
        _state.Modified = false; Save();
        return true;
    }
}

/// <summary>Stand-in for tests and fake mode.</summary>
public sealed class SimulatedGpuLimiter : IGpuLimiter
{
    public string? Problem { get; set; }
    public int Current { get; private set; }
    public bool Apply(int mhz) { if (Problem is not null) return false; Current = mhz; return true; }
    public bool Restore() { Current = 0; return true; }
}
