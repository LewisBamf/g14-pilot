using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace G14Pilot.Laptop;

/// <summary>The handful of laptop switches behind the ASUS driver that the My laptop page uses.</summary>
public enum Switch : uint
{
    BatteryLimit = 0x00120057,
    Overdrive = 0x00050019,
    OverdriveSupport = 0x00050020,
    GpuEco = 0x00090020,        // 1 = the NVIDIA chip is switched off
    GpuMux = 0x00090016,        // 0 = the screen is wired straight to the NVIDIA chip
    BootSound = 0x00130022,
}

public interface IAsusDevice : IDisposable
{
    bool Available { get; }
    /// <summary>Current value, or a negative number if this laptop doesn't have it.</summary>
    int Get(Switch what);
    bool Set(Switch what, int value);
}

/// <summary>ASUS ATKACPI, with device ids and call format from G-Helper (GPL-3.0). Only values that make sense for each switch are ever sent.</summary>
public sealed class AsusDevice : IAsusDevice
{
    readonly SafeFileHandle _h;
    public bool Available { get; }

    public AsusDevice()
    {
        try { _h = CreateFileW(@"\\.\ATKACPI", 0xC0000000, 3, IntPtr.Zero, 3, 0x80, IntPtr.Zero); Available = !_h.IsInvalid; }
        catch { _h = new SafeFileHandle(IntPtr.Zero, false); }
    }

    public static bool Allowed(Switch what, int value) => what switch
    {
        Switch.BatteryLimit => value is >= 40 and <= 100,
        Switch.Overdrive or Switch.GpuEco or Switch.BootSound => value is 0 or 1,
        _ => false,             // read only
    };

    public int Get(Switch what) => Available ? Call(0x53545344, what, 0) - 65536 : -1;
    public bool Set(Switch what, int value) => Available && Allowed(what, value) && Call(0x53564544, what, value) == 1;

    int Call(uint method, Switch what, int value)
    {
        var input = new byte[16];
        BitConverter.GetBytes(method).CopyTo(input, 0);
        BitConverter.GetBytes(8u).CopyTo(input, 4);
        BitConverter.GetBytes((uint)what).CopyTo(input, 8);
        BitConverter.GetBytes(value).CopyTo(input, 12);
        var output = new byte[16];
        lock (_h) DeviceIoControl(_h, 0x0022240C, input, 16, output, 16, out _, IntPtr.Zero);
        return BitConverter.ToInt32(output, 0);
    }

    public void Dispose() => _h.Dispose();

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.Bool)]
    static extern bool DeviceIoControl(SafeFileHandle h, uint code, byte[] inBuf, uint inLen, byte[] outBuf, uint outLen, out uint returned, IntPtr overlapped);
}

public sealed class SimulatedAsusDevice : IAsusDevice
{
    public readonly Dictionary<Switch, int> Values = new() { [Switch.OverdriveSupport] = 1, [Switch.Overdrive] = 1, [Switch.GpuEco] = 0, [Switch.BootSound] = 1, [Switch.GpuMux] = -65536, [Switch.BatteryLimit] = 100 };
    public readonly List<(Switch What, int Value)> Writes = new();
    public bool Available { get; set; } = true;
    public int Get(Switch what) => Available && Values.TryGetValue(what, out var v) ? v : -1;
    public bool Set(Switch what, int value)
    {
        if (!Available || !AsusDevice.Allowed(what, value)) return false;
        Values[what] = value; Writes.Add((what, value)); return true;
    }
    public void Dispose() { }
}
