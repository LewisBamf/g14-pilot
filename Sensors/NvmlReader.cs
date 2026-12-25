using System.Reflection;
using System.Runtime.InteropServices;

namespace G14Pilot.Sensors;

/// <summary>Read-only NVIDIA NVML queries (temps, clocks, power, throttle reasons). No setters are declared.</summary>
internal sealed class NvmlReader : IDisposable
{
    IntPtr _dev;
    public bool Available { get; private set; }
    public string Status { get; private set; } = "not initialised";

    public NvmlReader()
    {
        try
        {
            int rc = Native.nvmlInit_v2();
            if (rc != 0) { Status = $"nvmlInit failed ({rc})"; return; }
            rc = Native.nvmlDeviceGetHandleByIndex_v2(0, out _dev);
            if (rc != 0) { Status = $"no GPU handle ({rc}); is the dGPU in Eco mode?"; return; }
            Available = true;
            Status = "ok";
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException or BadImageFormatException)
        {
            Status = "nvml.dll not found";
        }
    }

    public int Temp() => Available && Native.nvmlDeviceGetTemperature(_dev, 0, out uint t) == 0 ? (int)t : Reading.NA;
    public int ClockMhz() => Available && Native.nvmlDeviceGetClockInfo(_dev, 0, out uint c) == 0 ? (int)c : Reading.NA;
    public int PowerMw() => Available && Native.nvmlDeviceGetPowerUsage(_dev, out uint p) == 0 ? (int)p : Reading.NA;
    public int PowerLimitMw() => Available && Native.nvmlDeviceGetEnforcedPowerLimit(_dev, out uint p) == 0 ? (int)p : Reading.NA;
    public int UtilPct() => Available && Native.nvmlDeviceGetUtilizationRates(_dev, out var u) == 0 ? (int)u.gpu : Reading.NA;

    public GpuThrottle Throttle() =>
        Available && Native.nvmlDeviceGetCurrentClocksThrottleReasons(_dev, out ulong r) == 0 ? (GpuThrottle)r : GpuThrottle.None;

    public void Dispose()
    {
        if (Available) { try { Native.nvmlShutdown(); } catch { } }
        Available = false; Status = "the graphics chip is switched off";
    }

    static class Native
    {
        static Native()
        {
            NativeLibrary.SetDllImportResolver(typeof(Native).Assembly, Resolve);
        }

        static IntPtr Resolve(string name, Assembly asm, DllImportSearchPath? path)
        {
            if (name != "nvml") return IntPtr.Zero;
            string[] candidates =
            {
                "nvml.dll",
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "nvml.dll"),
                @"C:\Program Files\NVIDIA Corporation\NVSMI\nvml.dll",
            };
            foreach (var c in candidates)
                if (NativeLibrary.TryLoad(c, out var h)) return h;
            return IntPtr.Zero;
        }

        [StructLayout(LayoutKind.Sequential)]
        public struct Utilization { public uint gpu; public uint memory; }

        [DllImport("nvml")] public static extern int nvmlInit_v2();
        [DllImport("nvml")] public static extern int nvmlShutdown();
        [DllImport("nvml")] public static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out IntPtr device);
        [DllImport("nvml")] public static extern int nvmlDeviceGetTemperature(IntPtr device, int sensor, out uint temp);
        [DllImport("nvml")] public static extern int nvmlDeviceGetClockInfo(IntPtr device, int clockType, out uint mhz);
        [DllImport("nvml")] public static extern int nvmlDeviceGetPowerUsage(IntPtr device, out uint milliwatts);
        [DllImport("nvml")] public static extern int nvmlDeviceGetEnforcedPowerLimit(IntPtr device, out uint milliwatts);
        [DllImport("nvml")] public static extern int nvmlDeviceGetUtilizationRates(IntPtr device, out Utilization util);
        [DllImport("nvml")] public static extern int nvmlDeviceGetCurrentClocksThrottleReasons(IntPtr device, out ulong reasons);
    }
}
