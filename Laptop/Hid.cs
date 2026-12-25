using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace G14Pilot.Laptop;

/// <summary>Just enough USB HID to talk to the lid display and keyboard light: find an ASUS device, send it a feature report.</summary>
internal static class Hid
{
    public const ushort Asus = 0x0B05;

    public sealed record Device(SafeFileHandle Handle, int FeatureLength) : IDisposable
    {
        public bool SetFeature(byte[] data) => HidD_SetFeature(Handle, data, data.Length);
        public void Dispose() => Handle.Dispose();
    }

    /// <summary>Opens every matching device (shared, so ASUS's own software keeps working). The caller disposes them.</summary>
    public static List<Device> Open(Func<ushort, bool> product, int minFeature)
    {
        var found = new List<Device>();
        if (!OperatingSystem.IsWindows()) return found;
        try
        {
            HidD_GetHidGuid(out var guid);
            if (CM_Get_Device_Interface_List_SizeW(out uint len, ref guid, null, 0) != 0 || len < 2) return found;
            var buf = new char[len];
            if (CM_Get_Device_Interface_ListW(ref guid, null, buf, len, 0) != 0) return found;
            foreach (var path in new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries))
            {
                if (!path.Contains("vid_0b05", StringComparison.OrdinalIgnoreCase)) continue;
                var h = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                if (h.IsInvalid) { h.Dispose(); continue; }
                int feature = 0;
                var a = new Attributes { Size = Marshal.SizeOf<Attributes>() };
                if (HidD_GetAttributes(h, ref a) && a.Vendor == Asus && product(a.Product) && HidD_GetPreparsedData(h, out var pre))
                {
                    var caps = new byte[64];                    // HIDP_CAPS: usage, usage page, input, output, feature lengths (ushort each)
                    if (HidP_GetCaps(pre, caps) == 0x00110000) feature = BitConverter.ToUInt16(caps, 8);
                    HidD_FreePreparsedData(pre);
                }
                if (feature > 0 && feature >= minFeature) found.Add(new Device(h, feature)); else h.Dispose();
            }
        }
        catch { }
        return found;
    }

    [StructLayout(LayoutKind.Sequential)] struct Attributes { public int Size; public ushort Vendor, Product, Version; }
    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetAttributes(SafeFileHandle h, ref Attributes a);
    [DllImport("hid.dll", SetLastError = true)] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_SetFeature(SafeFileHandle h, byte[] data, int length);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr data);
    [DllImport("hid.dll")] [return: MarshalAs(UnmanagedType.U1)] static extern bool HidD_FreePreparsedData(IntPtr data);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr data, byte[] caps);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_List_SizeW(out uint len, ref Guid cls, string? id, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_Interface_ListW(ref Guid cls, string? id, char[] buffer, uint len, uint flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
}

/// <summary>The keyboard light: four levels, 0 = off. The laptop can't report the current one, so only what was set here is known.</summary>
public interface IKeyboardLight { bool Set(int level); }

public sealed class AsusKeyboardLight : IKeyboardLight
{
    // the laptop keyboards G-Helper knows
    static readonly HashSet<ushort> Products = new() { 0x1a30, 0x1854, 0x1869, 0x1866, 0x19b6, 0x1822, 0x1837, 0x184a, 0x183d, 0x8502, 0x1807, 0x17e0, 0x1abe, 0x1b4c, 0x1b6e, 0x1b2c, 0x8854 };

    public bool Set(int level)
    {
        if (level is < 0 or > 3) return false;
        bool ok = false;
        foreach (var d in Hid.Open(Products.Contains, 6))
            using (d)
            {
                var data = new byte[d.FeatureLength];
                new byte[] { 0x5A, 0xBA, 0xC5, 0xC4, (byte)level }.CopyTo(data, 0);
                ok |= d.SetFeature(data);
            }
        return ok;
    }
}

public sealed class SimulatedKeyboardLight : IKeyboardLight { public int Level = -1; public bool Set(int level) { if (level is < 0 or > 3) return false; Level = level; return true; } }
