using System.Runtime.InteropServices;

namespace G14Pilot.Sensors;

/// <summary>
/// CPU clock and utilisation from Windows performance counters (PDH), no kernel driver needed.
/// Clock uses the same formula as Task Manager: base frequency x % Processor Performance.
/// </summary>
internal sealed class PdhCpu : IDisposable
{
    const uint FmtDouble = 0x200;
    IntPtr _query, _utility, _perf, _freq;
    public bool Available { get; }

    public PdhCpu()
    {
        try
        {
            if (PdhOpenQueryW(null, IntPtr.Zero, out _query) != 0) return;
            bool ok =
                PdhAddEnglishCounterW(_query, @"\Processor Information(_Total)\% Processor Utility", IntPtr.Zero, out _utility) == 0 &&
                PdhAddEnglishCounterW(_query, @"\Processor Information(_Total)\% Processor Performance", IntPtr.Zero, out _perf) == 0 &&
                PdhAddEnglishCounterW(_query, @"\Processor Information(_Total)\Processor Frequency", IntPtr.Zero, out _freq) == 0;
            if (!ok) return;
            PdhCollectQueryData(_query); // rate counters need two samples
            Available = true;
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { }
    }

    public (int clockMhz, int utilPct) Read()
    {
        if (!Available || PdhCollectQueryData(_query) != 0) return (Reading.NA, Reading.NA);

        bool hasUtil = Get(_utility, out double util);
        bool hasPerf = Get(_perf, out double perf);
        bool hasFreq = Get(_freq, out double freq);

        int clock = hasPerf && hasFreq ? (int)Math.Round(freq * perf / 100.0) : Reading.NA;
        int u = hasUtil ? (int)Math.Round(Math.Min(100, util)) : Reading.NA;
        return (clock, u);
    }

    static bool Get(IntPtr counter, out double value)
    {
        value = 0;
        if (PdhGetFormattedCounterValue(counter, FmtDouble, out _, out var v) != 0 || v.CStatus != 0) return false;
        value = v.Value;
        return true;
    }

    public void Dispose()
    {
        if (_query != IntPtr.Zero) PdhCloseQuery(_query);
    }

    [StructLayout(LayoutKind.Sequential)]
    struct PdhValue { public uint CStatus; public double Value; }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhOpenQueryW(string? source, IntPtr user, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)] static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr user, out IntPtr counter);
    [DllImport("pdh.dll")] static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")] static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out PdhValue value);
    [DllImport("pdh.dll")] static extern uint PdhCloseQuery(IntPtr query);
}
