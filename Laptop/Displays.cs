using System.Runtime.InteropServices;
using G14Pilot.Service;

namespace G14Pilot.Laptop;

/// <summary>One screen as Windows sees it. <paramref name="Id"/> is Windows' own name for it, such as \\.\DISPLAY1.</summary>
public sealed record DisplayInfo(string Id, string Name, bool BuiltIn, bool Main, int Width, int Height, int Hz, List<int> Rates, string Gpu, int? Brightness = null)
{
    public int MaxHz => Rates.Count > 0 ? Rates[^1] : Hz;
}

public interface IDisplays
{
    /// <summary>Every active screen. Brightness is slow to ask for (external screens answer over the cable), so it's optional.</summary>
    List<DisplayInfo> List(bool brightness);
    bool SetRate(string id, int hz);
    bool SetBrightness(string id, int percent);
}

/// <summary>
/// Screens through Windows itself: refresh rates work on any screen; brightness uses the panel driver for the laptop's own screen
/// and DDC/CI (the standard most monitors speak over HDMI and DisplayPort) for the rest.
/// </summary>
public sealed class WindowsDisplays : IDisplays
{
    /// <summary>Windows often lists both 59 and 60, or 143 and 144, for what is one mode.</summary>
    public static List<int> TidyRates(IEnumerable<int> rates)
    {
        var all = rates.Where(r => r >= 24).Distinct().OrderBy(r => r).ToList();
        return all.Where(r => !all.Contains(r + 1)).ToList();
    }

    public List<DisplayInfo> List(bool brightness)
    {
        var res = new List<DisplayInfo>();
        if (!OperatingSystem.IsWindows()) return res;
        var names = Names();
        var a = new Adapter { cb = Marshal.SizeOf<Adapter>() };
        for (uint i = 0; EnumDisplayDevicesW(null, i, ref a, 0); i++, a.cb = Marshal.SizeOf<Adapter>())
        {
            if ((a.Flags & 1) == 0) continue;               // not part of the desktop
            var now = NewMode();
            if (!EnumDisplaySettingsExW(a.Name, -1, ref now, 0)) continue;
            var rates = new List<int>();
            var m = NewMode();
            for (int n = 0; EnumDisplaySettingsExW(a.Name, n, ref m, 0); n++)
                if (m.Width == now.Width && m.Height == now.Height && m.Bits == now.Bits) rates.Add(m.Hz);
            names.TryGetValue(a.Name, out var who);
            bool built = who.BuiltIn;
            var tidy = TidyRates(rates);
            int hz = tidy.Contains(now.Hz) || !tidy.Contains(now.Hz + 1) ? now.Hz : now.Hz + 1;
            res.Add(new DisplayInfo(a.Name, built ? "Laptop screen" : who.Name is { Length: > 0 } ? who.Name : "External screen", built, (a.Flags & 4) != 0,
                now.Width, now.Height, hz, tidy, a.Text, brightness ? (built ? Panel.Get() : Monitor(a.Name, null)) : null));
        }
        return res.OrderByDescending(d => d.BuiltIn).ToList();
    }

    public bool SetRate(string id, int hz)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var m = NewMode();
        if (!EnumDisplaySettingsExW(id, -1, ref m, 0)) return false;
        m.Hz = hz;
        const int test = 2, save = 1;
        return ChangeDisplaySettingsExW(id, ref m, IntPtr.Zero, test, IntPtr.Zero) == 0 && ChangeDisplaySettingsExW(id, ref m, IntPtr.Zero, save, IntPtr.Zero) == 0;
    }

    public bool SetBrightness(string id, int percent)
    {
        if (!OperatingSystem.IsWindows()) return false;
        percent = Math.Clamp(percent, 0, 100);
        return Names().TryGetValue(id, out var who) && who.BuiltIn ? Panel.Set(percent) : Monitor(id, percent) is not null;
    }

    // external screens: DDC/CI, code 0x10 = brightness

    /// <summary>Reads (or sets) brightness in percent; null when the screen doesn't answer.</summary>
    static int? Monitor(string id, int? set)
    {
        int? result = null;
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, _, _, _) =>
        {
            var info = new MonitorInfo { cb = Marshal.SizeOf<MonitorInfo>() };
            if (!GetMonitorInfoW(h, ref info) || info.Device != id) return true;
            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(h, out uint n) || n == 0) return false;
            var phys = new Physical[n];
            if (!GetPhysicalMonitorsFromHMONITOR(h, n, phys)) return false;
            try
            {
                if (GetVCPFeatureAndVCPFeatureReply(phys[0].Handle, 0x10, out _, out uint cur, out uint max) && max > 0)
                    result = set is not { } p ? (int)Math.Round(cur * 100.0 / max) : SetVCPFeature(phys[0].Handle, 0x10, (uint)Math.Round(max * p / 100.0)) ? p : null;
            }
            finally { DestroyPhysicalMonitors(n, phys); }
            return false;
        }, IntPtr.Zero);
        return result;
    }

    /// <summary>The laptop's own backlight, through the panel driver, with Windows' WMI method as the second try.</summary>
    static class Panel
    {
        static T Lcd<T>(Func<IntPtr, T> use, T none)
        {
            var h = CreateFileW(@"\\.\LCD", 0xC0000000, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h == new IntPtr(-1)) return none;
            try { return use(h); } finally { CloseHandle(h); }
        }
        public static int? Get() => Lcd<int?>(h =>
        {
            var b = new byte[3];                            // which supply it's for, level plugged in, level on battery
            return DeviceIoControl(h, 0x230498, null, 0, b, 3, out _, IntPtr.Zero) ? (PowerSource.Read().OnBattery ? b[2] : b[1]) : null;
        }, null);
        public static bool Set(int p)
        {
            if (Lcd(h => DeviceIoControl(h, 0x23049C, new byte[] { 3, (byte)p, (byte)p }, 3, null, 0, out _, IntPtr.Zero), false)) return true;
            return Shell.Run(@"WindowsPowerShell\v1.0\powershell.exe", $"-NoProfile -Command \"Get-CimInstance -Namespace root/wmi -ClassName WmiMonitorBrightnessMethods | Invoke-CimMethod -MethodName WmiSetBrightness -Arguments @{{Timeout=1;Brightness={p}}}\"") is not null;
        }
    }

    // which screen is which

    static Dictionary<string, (string Name, bool BuiltIn)> Names()
    {
        var map = new Dictionary<string, (string, bool)>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (GetDisplayConfigBufferSizes(2, out uint np, out uint nm) != 0) return map;
            var paths = new Path[np]; var modes = new byte[nm * 64];
            if (QueryDisplayConfig(2, ref np, paths, ref nm, modes, IntPtr.Zero) != 0) return map;
            for (int i = 0; i < np; i++)
            {
                var t = new TargetName { Type = 2, Size = (uint)Marshal.SizeOf<TargetName>(), Luid = paths[i].TargetLuid, Id = paths[i].TargetId };
                var s = new SourceName { Type = 1, Size = (uint)Marshal.SizeOf<SourceName>(), Luid = paths[i].SourceLuid, Id = paths[i].SourceId };
                if (DisplayConfigGetDeviceInfo(ref t) != 0 || DisplayConfigGetDeviceInfo(ref s) != 0) continue;
                bool built = t.Technology is 0x80000000 or 11 or 6;      // internal, embedded DisplayPort, LVDS
                if (!map.ContainsKey(s.Gdi) || built) map[s.Gdi] = (t.Friendly, built);
            }
        }
        catch { }
        return map;
    }

    static DevMode NewMode() => new() { DeviceName = "", FormName = "", Size = (short)Marshal.SizeOf<DevMode>() };

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct Adapter
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Text;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public short SpecVersion, DriverVersion, Size, DriverExtra;
        public int Fields, PosX, PosY, Orientation, FixedOutput;
        public short Color, Duplex, YRes, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public short LogPixels;
        public int Bits, Width, Height, DisplayFlags, Hz, IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    [StructLayout(LayoutKind.Sequential)] struct Luid { public uint Low; public int High; }
    [StructLayout(LayoutKind.Sequential)]
    struct Path
    {
        public Luid SourceLuid; public uint SourceId, SourceMode, SourceFlags;
        public Luid TargetLuid; public uint TargetId, TargetMode, Technology, Rotation, Scaling, RateNum, RateDen, ScanLine, Available, TargetFlags, Flags;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct TargetName
    {
        public uint Type, Size; public Luid Luid; public uint Id, Flags, Technology; public ushort Maker, Product; public uint Connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string Friendly;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
    }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct SourceName { public uint Type, Size; public Luid Luid; public uint Id; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Gdi; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct MonitorInfo { public int cb, L, T, R, B, WL, WT, WR, WB; public uint Flags; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode, Pack = 1)]
    struct Physical { public IntPtr Handle; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Text; }
    delegate bool EachMonitor(IntPtr monitor, IntPtr dc, IntPtr rect, IntPtr data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplayDevicesW(string? device, uint i, ref Adapter a, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool EnumDisplaySettingsExW(string device, int mode, ref DevMode m, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int ChangeDisplaySettingsExW(string device, ref DevMode m, IntPtr wnd, int flags, IntPtr param);
    [DllImport("user32.dll")] static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] static extern int QueryDisplayConfig(uint flags, ref uint np, [Out] Path[] paths, ref uint nm, [Out] byte[] modes, IntPtr topology);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref TargetName t);
    [DllImport("user32.dll")] static extern int DisplayConfigGetDeviceInfo(ref SourceName s);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr dc, IntPtr clip, EachMonitor each, IntPtr data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr monitor, out uint n);
    [DllImport("dxva2.dll")] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr monitor, uint n, [Out] Physical[] list);
    [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitors(uint n, Physical[] list);
    [DllImport("dxva2.dll")] static extern bool GetVCPFeatureAndVCPFeatureReply(IntPtr monitor, byte code, out int type, out uint current, out uint max);
    [DllImport("dxva2.dll")] static extern bool SetVCPFeature(IntPtr monitor, byte code, uint value);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);
    [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] static extern bool DeviceIoControl(IntPtr h, uint code, byte[]? input, int inLen, byte[]? output, int outLen, out int returned, IntPtr overlapped);
}

public sealed class SimulatedDisplays : IDisplays
{
    public List<DisplayInfo> All = new()
    {
        new(@"\\.\DISPLAY1", "Laptop screen", true, false, 2560, 1440, 120, new() { 60, 120 }, "AMD Radeon(TM) Graphics", 70),
        new(@"\\.\DISPLAY2", "LG ULTRAGEAR", false, true, 2560, 1440, 144, new() { 60, 100, 120, 144, 165, 240 }, "AMD Radeon(TM) Graphics", 85),
    };
    public List<DisplayInfo> List(bool brightness) => All.Select(d => brightness ? d : d with { Brightness = null }).ToList();
    bool Change(string id, Func<DisplayInfo, DisplayInfo> f) { int i = All.FindIndex(d => d.Id == id); if (i < 0) return false; All[i] = f(All[i]); return true; }
    public bool SetRate(string id, int hz) => Change(id, d => d with { Hz = hz });
    public bool SetBrightness(string id, int percent) => Change(id, d => d with { Brightness = percent });
}
