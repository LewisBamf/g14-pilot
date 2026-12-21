namespace G14Pilot.Fps;

/// <summary>Developer check (--sim-fps): CSV parsing, fps maths and the capture lifecycle.</summary>
public static class FpsSelfCheck
{
    static int _fail;
    static void Check(bool ok, string what) { Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) _fail++; }

    sealed class FakeSource : IFrameSource
    {
        public bool Available { get; set; } = true;
        public string? Problem { get; set; }
        public bool Running { get; private set; }
        public int Starts;
        public Action<double>? Sink;
        public void Start(IReadOnlyCollection<string> n, Action<double> f) { Running = true; Starts++; Sink = f; }
        public void Stop() { Running = false; }
        public void Dispose() => Stop();
    }

    public static int Run()
    {
        Console.WriteLine("PresentMon CSV parsing");
        var p = new CsvFrameParser();
        Check(p.Parse("Capturing...") is null && !p.HasHeader, "ignores chatter before the header");
        Check(p.Parse("Application,ProcessID,SwapChainAddress,Runtime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,MsBetweenPresents,MsBetweenDisplayChange") is null && p.HasHeader, "finds the v1 header (MsBetweenPresents)");
        Check(p.Parse("RocketLeague.exe,1234,0x1,DXGI,0,0,1,Hardware: Independent Flip,4.812,4.800") == 4.812, "reads a v1 row");
        var p2 = new CsvFrameParser();
        p2.Parse("Application,ProcessID,SwapChainAddress,PresentRuntime,SyncInterval,PresentFlags,AllowsTearing,PresentMode,FrameType,CPUStartTime,FrameTime,CPUBusy,CPUWait");
        Check(p2.Parse("cs2.exe,99,0x2,DXGI,0,0,1,Hardware Composed: Independent Flip,Application,1234.5,6.25,4.1,2.15") == 6.25, "reads a v2 row (FrameTime)");
        Check(p2.Parse("cs2.exe,99,0x2,DXGI,0,0,1,x,Application,1,NA,1,1") is null, "a non-number is skipped");

        Console.WriteLine("Frame maths");
        var s = new FrameStats();
        for (int i = 0; i < 6000; i++) s.Add(5.0);                 // 200 fps, 30 s
        var a = s.Snapshot(true, "capturing", null);
        Check(Math.Abs(a.AvgFps - 200) < 1 && Math.Abs(a.Low1Fps - 200) < 1 && a.StuttersPer10Min == 0, $"steady 5 ms: {a.AvgFps} fps, 1% low {a.Low1Fps}, no stutters");
        for (int i = 0; i < 6000; i++) s.Add(i % 50 == 0 ? 40 : 5);  // a 40 ms hitch every 50 frames
        var b = s.Snapshot(true, "capturing", null);
        Check(b.Low1Fps < 30 && b.StuttersPer10Min >= 100 && b.AvgFps > 150, $"hitches: avg {b.AvgFps}, 1% low {b.Low1Fps}, {b.StuttersPer10Min} stutters");
        s.Add(5000); s.Add(-1); s.Add(double.NaN);
        Check(s.Snapshot(true, "", null).Frames == 12000, "pauses and junk values are ignored");
        var c = new FrameStats();
        for (int i = 0; i < 3000; i++) c.Add(i % 2 == 0 ? 4 : 6);
        Check(c.Snapshot(true, "", null).StuttersPer10Min == 0, "normal frame-to-frame jitter isn't a stutter");

        Console.WriteLine("Lifecycle");
        string dir = Path.Combine(Path.GetTempPath(), "g14pilot-simfps-" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        try
        {
            var src = new FakeSource();
            var m = new FpsMonitor(src, dir);
            Check(m.Snapshot().State == "waiting", "waits for a game");
            m.Begin(new[] { "RocketLeague" }, null);
            Check(src.Running && m.Snapshot().State == "capturing", "game starts -> capture starts");
            for (int i = 0; i < 2000; i++) src.Sink!(5);
            m.SetGuard("Valorant / Vanguard is running");
            Check(!src.Running && m.Snapshot().State == "guarded", "Valorant -> capture stops");
            m.SetGuard(null);
            Check(src.Running, "Valorant gone -> resumes");
            var end = m.End();
            Check(!src.Running && end.Frames == 2000 && Math.Abs(end.SessionAvgFps - 200) < 1, "game ends -> stopped, session numbers kept");
            m.SetEnabled(false);
            m.Begin(new[] { "RocketLeague" }, null);
            Check(!src.Running && m.Snapshot().State == "off", "switched off -> never starts");
            Check(!new FpsMonitor(src, dir).Enabled, "the switch is remembered");
            m.SetEnabled(true);
            Check(src.Running, "switched on mid-game -> starts");
            m.End();
            var bad = new FakeSource { Available = false, Problem = "PresentMon.exe wasn't found" };
            var m2 = new FpsMonitor(bad, Path.Combine(dir, "x"));
            Directory.CreateDirectory(Path.Combine(dir, "x"));
            m2.Begin(new[] { "RocketLeague" }, null);
            Check(m2.Snapshot().State == "unavailable" && m2.Snapshot().Why!.Contains("PresentMon"), "missing PresentMon -> says why, nothing breaks");
        }
        finally { try { Directory.Delete(dir, true); } catch { } }

        Console.WriteLine(_fail == 0 ? "\nAll fps checks passed." : $"\n{_fail} check(s) FAILED.");
        return _fail == 0 ? 0 : 1;
    }
}
