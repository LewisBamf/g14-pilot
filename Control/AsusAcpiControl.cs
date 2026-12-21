using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace G14Pilot.Control;

/// <summary>
/// The ONLY write path in G14 Pilot. It can set exactly two firmware values (CPU SPL and sPPT) and nothing else,
/// within an absolute 25-120 W range, using the same ATKACPI DEVS call G-Helper uses for these limits.
/// Device IDs and call format are from G-Helper's AsusACPI.cs (GPL-3.0).
/// </summary>
internal sealed class AsusAcpiControl : IPowerHardware
{
    const string DevicePath = @"\\.\ATKACPI";
    const uint IoctlCode = 0x0022240C;
    const uint Dsts = 0x53545344; // read
    const uint Devs = 0x53564544; // write

    const uint PptSpl = 0x001200A3;   // CPU sustained limit
    const uint PptSlow = 0x001200A0;  // CPU slow boost limit

    readonly SafeFileHandle _handle;
    public bool Connected { get; }

    public string Name => "ASUS firmware (ACPI)";
    public string? Problem => Connected ? null : "The ASUS driver isn't available.";
    public bool Open() => Connected;
    public void Close() { }
    public bool NeedsReapply => false;
    public bool SupportsCurveOffset => false;
    public bool SetCurveOffset(int steps) => false;
    public bool SupportsTempLimit => false;
    public bool SetTempLimit(int celsius) => false;

    public AsusAcpiControl()
    {
        try
        {
            _handle = CreateFileW(DevicePath, 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero);
            Connected = !_handle.IsInvalid;
        }
        catch
        {
            _handle = new SafeFileHandle(IntPtr.Zero, false);
            Connected = false;
        }
    }

    byte[] Call(uint method, uint deviceId, uint arg)
    {
        var args = new byte[8];
        BitConverter.GetBytes(deviceId).CopyTo(args, 0);
        BitConverter.GetBytes(arg).CopyTo(args, 4);

        var input = new byte[8 + args.Length];
        BitConverter.GetBytes(method).CopyTo(input, 0);
        BitConverter.GetBytes((uint)args.Length).CopyTo(input, 4);
        args.CopyTo(input, 8);

        var output = new byte[16];
        DeviceIoControl(_handle, IoctlCode, input, (uint)input.Length, output, (uint)output.Length, out _, IntPtr.Zero);
        return output;
    }

    int ReadDevice(uint id) => Connected ? BitConverter.ToInt32(Call(Dsts, id, 0), 0) - 65536 : -1;
    bool Write(uint id, int value) => Connected && BitConverter.ToInt32(Call(Devs, id, (uint)value), 0) == 1;

    public CpuLimits Read() => new(ReadDevice(PptSpl), ReadDevice(PptSlow), -1);

    public bool Set(CpuLimits l)
    {
        if (!Connected) return false;
        if (!Safety.PlausibleW(l.SplW) || !Safety.PlausibleW(l.SlowW)) return false;
        bool a = Write(PptSpl, l.SplW);
        bool b = Write(PptSlow, l.SlowW);
        return a && b;
    }

    public void Dispose() => _handle.Dispose();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, uint inLen, byte[] outBuf, uint outLen, out uint returned, IntPtr overlapped);
}
