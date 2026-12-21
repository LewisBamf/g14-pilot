using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace G14Pilot.Sensors;

/// <summary>
/// READ-ONLY access to the ASUS ATKACPI driver (the same driver G-Helper uses).
/// Only the DSTS ("device status") call is implemented. There is deliberately no DEVS (write) method in this
/// class: Phase 1 cannot change any setting.
/// Call format and device IDs taken from G-Helper's AsusACPI.cs (GPL-3.0).
/// </summary>
internal sealed class AsusAcpiReader : IDisposable
{
    const string DevicePath = @"\\.\ATKACPI";
    const uint IoctlCode = 0x0022240C;
    const uint Dsts = 0x53545344; // "DSTS"

    public const uint TempCpu = 0x00120094;
    public const uint TempGpu = 0x00120097;
    public const uint CpuFan = 0x00110013;
    public const uint GpuFan = 0x00110014;

    readonly SafeFileHandle _handle;
    public bool Connected { get; }

    public AsusAcpiReader()
    {
        try
        {
            _handle = CreateFileW(DevicePath, 0xC0000000 /*GENERIC_READ|WRITE: the IOCTL needs it*/, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
            Connected = !_handle.IsInvalid;
        }
        catch
        {
            _handle = new SafeFileHandle(IntPtr.Zero, false);
            Connected = false;
        }
    }

    /// <summary>Raw DSTS value minus 65536, as G-Helper does. Negative means "not supported / failed".</summary>
    public int Get(uint deviceId)
    {
        if (!Connected) return -1;

        var args = new byte[8];
        BitConverter.GetBytes(deviceId).CopyTo(args, 0);

        var input = new byte[8 + args.Length];
        BitConverter.GetBytes(Dsts).CopyTo(input, 0);
        BitConverter.GetBytes((uint)args.Length).CopyTo(input, 4);
        args.CopyTo(input, 8);

        var output = new byte[16];
        if (!DeviceIoControl(_handle, IoctlCode, input, (uint)input.Length, output, (uint)output.Length, out _, IntPtr.Zero))
            return -1;

        return BitConverter.ToInt32(output, 0) - 65536;
    }

    public int Temp(uint deviceId)
    {
        int v = Get(deviceId);
        return v is > 0 and < 150 ? v : Reading.NA;
    }

    /// <summary>Fan speed in RPM (the firmware reports units of 100 RPM).</summary>
    public int FanRpm(uint deviceId)
    {
        int raw = Get(deviceId);
        int fan = raw & 0xFFFF;
        if (fan > 120 || (fan == 0 && raw < 0)) return Reading.NA;
        return fan * 100;
    }

    public void Dispose() => _handle.Dispose();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, uint inLen, byte[] outBuf, uint outLen, out uint returned, IntPtr overlapped);
}
