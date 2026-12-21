using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace G14Pilot.Fans;

public enum Fan { Cpu, Gpu }

/// <summary>What fan control needs from the laptop. Real = ASUS ATKACPI; simulated = for testing without hardware.</summary>
public interface IFanHardware : IDisposable
{
    bool Available { get; }
    string? Problem { get; }

    /// <summary>Firmware performance mode (G-Helper numbers: 0 balanced, 1 turbo, 2 silent), or -1.</summary>
    int ReadPerfMode();

    /// <summary>Sets the firmware performance mode (0 balanced, 1 turbo, 2 silent). The firmware discards custom curves when this changes.</summary>
    bool SetPerfMode(int mode);

    /// <summary>The curve the firmware holds for this fan in this mode, or null.</summary>
    FanCurve? ReadCurve(Fan fan, int perfMode);

    bool WriteCurve(Fan fan, FanCurve curve);

    /// <summary>Puts the laptop's own default curves back (re-applies the current performance mode, as G-Helper's "reset" does).</summary>
    bool ResetToFirmware();

    int ReadCpuTemp();
    int ReadGpuTemp();
    int ReadRpm(Fan fan);   // -1 if unknown
}

/// <summary>
/// Real fan control through the ASUS ATKACPI driver, ported from G-Helper (GPL-3.0):
/// DEVS with [device id][16 bytes] writes a curve, DSTS with the device id and a mode argument reads one.
/// </summary>
internal sealed class AsusFans : IFanHardware
{
    const string DevicePath = @"\\.\ATKACPI";
    const uint IoctlCode = 0x0022240C;
    const uint Dsts = 0x53545344, Devs = 0x53564544;

    const uint CpuCurve = 0x00110024, GpuCurve = 0x00110025;
    const uint PerfMode = 0x00120075;
    const uint TempCpu = 0x00120094, TempGpu = 0x00120097;
    const uint CpuFanId = 0x00110013, GpuFanId = 0x00110014;

    readonly SafeFileHandle _handle;
    public bool Available { get; }
    public string? Problem => Available ? null : "The ASUS driver isn't available (is this an ASUS laptop with Armoury Crate / its ACPI driver installed?).";

    public AsusFans()
    {
        try
        {
            _handle = CreateFileW(DevicePath, 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
            Available = !_handle.IsInvalid;
        }
        catch { _handle = new SafeFileHandle(IntPtr.Zero, false); Available = false; }
    }

    byte[] Call(uint method, byte[] args)
    {
        var input = new byte[8 + args.Length];
        BitConverter.GetBytes(method).CopyTo(input, 0);
        BitConverter.GetBytes((uint)args.Length).CopyTo(input, 4);
        args.CopyTo(input, 8);
        var output = new byte[16];
        if (!DeviceIoControl(_handle, IoctlCode, input, (uint)input.Length, output, (uint)output.Length, out _, IntPtr.Zero))
            return new byte[16];
        return output;
    }

    static byte[] Args8(uint id, uint status)
    {
        var a = new byte[8];
        BitConverter.GetBytes(id).CopyTo(a, 0);
        BitConverter.GetBytes(status).CopyTo(a, 4);
        return a;
    }

    int Get(uint id) => Available ? BitConverter.ToInt32(Call(Dsts, Args8(id, 0)), 0) - 65536 : -1;

    public int ReadPerfMode() { int v = Get(PerfMode); return v is >= 0 and <= 3 ? v : -1; }

    public bool SetPerfMode(int mode)
    {
        if (!Available || mode is < 0 or > 2) return false;
        return BitConverter.ToInt32(Call(Devs, Args8(PerfMode, (uint)mode)), 0) == 1;
    }

    public FanCurve? ReadCurve(Fan fan, int perfMode)
    {
        if (!Available) return null;
        // "because it's asus, and modes are swapped here" (G-Helper)
        uint status = perfMode switch { 1 => 2u, 2 => 1u, _ => 0u };
        var raw = Call(Dsts, Args8(fan == Fan.Gpu ? GpuCurve : CpuCurve, status));
        return FanCurve.FromBytes(raw);
    }

    public bool WriteCurve(Fan fan, FanCurve curve)
    {
        if (!Available) return false;
        var bytes = curve.ToBytes();
        if (bytes.All(b => b == 0)) return false;
        var args = new byte[4 + bytes.Length];
        BitConverter.GetBytes(fan == Fan.Gpu ? GpuCurve : CpuCurve).CopyTo(args, 0);
        bytes.CopyTo(args, 4);
        return BitConverter.ToInt32(Call(Devs, args), 0) == 1;
    }

    public bool ResetToFirmware()
    {
        if (!Available) return false;
        int mode = ReadPerfMode();
        if (mode < 0) return false;
        return BitConverter.ToInt32(Call(Devs, Args8(PerfMode, (uint)mode)), 0) == 1;
    }

    public int ReadCpuTemp() { int v = Get(TempCpu); return v is > 0 and < 150 ? v : -1; }
    public int ReadGpuTemp() { int v = Get(TempGpu); return v is > 0 and < 150 ? v : -1; }

    public int ReadRpm(Fan fan)
    {
        int raw = Get(fan == Fan.Gpu ? GpuFanId : CpuFanId);
        int f = raw & 0xFFFF;
        if (f > 120 || (f == 0 && raw < 0)) return -1;
        return f * 100;
    }

    public void Dispose() => _handle.Dispose();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, uint inLen, byte[] outBuf, uint outLen, out uint returned, IntPtr overlapped);
}

/// <summary>
/// A pretend laptop for testing: temperatures follow a simple thermal model driven by <see cref="Load"/> and the fan speed
/// the current curve asks for. Switches let tests simulate a fan that doesn't respond or a driver that refuses writes.
/// </summary>
public sealed class SimulatedFans : IFanHardware
{
    public bool Available { get; set; } = true;
    public string? Problem => Available ? null : "Simulated: driver unavailable.";
    public int PerfMode { get; set; } = 1;
    public double Load { get; set; } = 10;          // 0..80: how hard the CPU is working
    public double GpuLoad { get; set; } = 10;
    public bool FanBroken { get; set; }             // fan ignores the curve and stays still
    public bool RefuseWrites { get; set; }
    public bool ReadbackWorks { get; set; } = true;
    public double Cpu { get; set; } = 40;
    public double Gpu { get; set; } = 40;
    public double MaxRpm { get; set; } = 6000;
    public int Writes { get; private set; }
    public int Resets { get; private set; }

    FanCurve _firmwareCpu = Defaults.Normal.Cpu, _firmwareGpu = Defaults.Normal.Gpu;
    FanCurve? _cpu, _gpu;      // null = firmware default is in force

    FanCurve CpuCurve => _cpu ?? _firmwareCpu;
    FanCurve GpuCurve => _gpu ?? _firmwareGpu;
    public double CpuPct => FanBroken ? 0 : CpuCurve.SpeedAt(Cpu);
    public double GpuPct => FanBroken ? 0 : GpuCurve.SpeedAt(Gpu);
    public bool CustomActive => _cpu is not null || _gpu is not null;

    /// <summary>Advance the thermal model.</summary>
    public void Step(double seconds)
    {
        double cpuTarget = 35 + Load * (1.25 - 0.55 * CpuPct / 100.0);
        double gpuTarget = 35 + GpuLoad * (1.1 - 0.5 * GpuPct / 100.0);
        double k = 1 - Math.Exp(-seconds / 18.0);
        Cpu += (cpuTarget - Cpu) * k;
        Gpu += (gpuTarget - Gpu) * k;
    }

    public int ReadPerfMode() => Available ? PerfMode : -1;
    public bool SetPerfMode(int mode) { if (!Available || RefuseWrites) return false; PerfMode = mode; _cpu = null; _gpu = null; return true; }
    public FanCurve? ReadCurve(Fan fan, int perfMode)
    {
        if (!Available) return null;
        if (!ReadbackWorks) return fan == Fan.Gpu ? _firmwareGpu.Clone() : _firmwareCpu.Clone();
        return (fan == Fan.Gpu ? GpuCurve : CpuCurve).Clone();
    }
    public bool WriteCurve(Fan fan, FanCurve curve)
    {
        if (!Available || RefuseWrites) return false;
        Writes++;
        if (fan == Fan.Gpu) _gpu = curve.Clone(); else _cpu = curve.Clone();
        return true;
    }
    public bool ResetToFirmware() { if (!Available) return false; Resets++; _cpu = null; _gpu = null; return true; }
    public void FirmwareChangedCurves() { _cpu = null; _gpu = null; }   // e.g. Fn+F5 mode switch
    public int ReadCpuTemp() => Available ? (int)Math.Round(Cpu) : -1;
    public int ReadGpuTemp() => Available ? (int)Math.Round(Gpu) : -1;
    public int ReadRpm(Fan fan) => !Available ? -1 : (int)Math.Round((fan == Fan.Gpu ? GpuPct : CpuPct) / 100.0 * MaxRpm / 100) * 100;
    public void Dispose() { }
}
