using G14Pilot.Sensors;
using G14Pilot.Service;

namespace G14Pilot.Fans;

/// <summary>Developer check (--sim-fans): fan safety rules, presets, schedule, watchdog and recovery against a pretend laptop.</summary>
public static class FanSelfCheck
{
    static int _fail;
    static void Check(bool ok, string what) { Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) _fail++; }

    public static int Run()
    {
        string dir = Path.Combine(Path.GetTempPath(), "g14pilot-simfans-" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        try
        {
            Safety(); Presets(dir); Schedule(dir); Watchdog(dir); PerfModeCheck(dir); NotResponding(dir); Recovery(dir); ModeChange(dir); Refusal(dir); Guard(dir); NoReadback(dir); HeatSoak(); LongTerm();
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
        Console.WriteLine(_fail == 0 ? "\nAll fan checks passed." : $"\n{_fail} check(s) FAILED.");
        return _fail == 0 ? 0 : 1;
    }

    static FanManager New(string dir, SimulatedFans hw, string mode, List<string>? log = null)
    {
        var cfg = new FanConfig { Mode = mode };
        return new FanManager(hw, dir, cfg, (k, t) => log?.Add($"{k}: {t}"));
    }

    static void Safety()
    {
        Console.WriteLine("Safety rules");
        foreach (var p in new[] { Defaults.Silent, Defaults.Normal, Defaults.Gaming })
        {
            Check(FanSafety.Sanitise(p.Cpu).Changes.Count == 0 && FanSafety.Sanitise(p.Gpu).Changes.Count == 0, "built-in presets already satisfy the rules");
        }
        var bad = new FanCurve(new[] { 90, 80, 70, 60, 50, 40, 30, 20 }, new[] { 0, 0, 0, 0, 0, 0, 0, 0 });
        var (fixedC, ch) = FanSafety.Sanitise(bad);
        Check(ch.Count > 0, "a 'fans off' curve is corrected: " + string.Join(" | ", ch));
        bool rising = true; for (int i = 1; i < 8; i++) rising &= fixedC.Temps[i] >= fixedC.Temps[i - 1] + FanSafety.MinGap;
        Check(rising && fixedC.Temps[7] <= FanSafety.MaxLastTemp, $"temperatures rise by >=3 and end <= 92: {string.Join(",", fixedC.Temps)}");
        bool floors = true; for (int i = 0; i < 8; i++) floors &= fixedC.Speeds[i] >= FanSafety.FloorAt(fixedC.Temps[i]);
        Check(floors && fixedC.Speeds[7] == 100, $"speeds respect the floor, last point 100: {string.Join(",", fixedC.Speeds)}");
        Check(FanSafety.FloorAt(95) == 100 && FanSafety.FloorAt(50) == 0 && FanSafety.FloorAt(80) == 55, "floor line: 95C->100%, 50C->0%, 80C->55%");
        var wild = new FanCurve(new[] { 0, 0, 0, 0, 0, 0, 0, 500 }, new[] { -5, 200, 10, 10, 10, 10, 10, 10 });
        var (w, _) = FanSafety.Sanitise(wild);
        Check(w.Speeds.All(s => s is >= 0 and <= 100) && w.Temps.All(t => t is >= 25 and <= 100), "out-of-range numbers are clamped");
        Check(FanSafety.Sanitise(new FanCurve(new[] { 1, 2 }, new[] { 1, 2 })).Changes.Count > 0, "a curve with the wrong number of points is replaced");
    }

    static void Presets(string dir)
    {
        Console.WriteLine("Presets and apply");
        var hw = new SimulatedFans(); var t0 = new DateTime(2026, 12, 20, 14, 0, 0);
        var log = new List<string>();
        using var fm = New(dir, hw, "gaming", log);
        fm.Tick(t0, false);
        var st = fm.Status(t0, false);
        Check(st.Applied == "gaming" && hw.CustomActive && hw.Writes == 2, "Gaming applied: CPU and GPU curve written once each");
        Check(st.Verified, "curve read back from the laptop matches");
        Check(File.Exists(Path.Combine(dir, "fan-state.json")), "a note was written to disk before/while applied (crash recovery)");
        var fw = st.FirmwareCpu;
        Check(fw is not null, "the laptop's own curve was captured first (for display)");
        fm.Tick(t0.AddSeconds(5), false);
        Check(hw.Writes == 2, "no repeated writes while nothing changes");
        fm.SetMode("off", t0.AddSeconds(10));
        Check(!hw.CustomActive && !File.Exists(Path.Combine(dir, "fan-state.json")), "Off puts the laptop's own curve back and clears the note");

        fm.SetMode("silent", t0.AddSeconds(20)); fm.Tick(t0.AddSeconds(21), false);
        // user edits Silent to something unsafe: it must be corrected before hitting the hardware
        var edited = new FanConfig { Mode = "silent" };
        edited.Silent = new FanPreset(new FanCurve(new[] { 30, 40, 50, 60, 70, 80, 90, 92 }, new int[8]), Defaults.Silent.Gpu);
        var changes = fm.Update(edited, t0.AddSeconds(22));
        var written = hw.ReadCurve(Fan.Cpu, 1)!;
        Check(changes.Count > 0 && written.Speeds[7] == 100 && written.Speeds[6] >= FanSafety.FloorAt(written.Temps[6]), "an unsafe edit is corrected before it reaches the laptop");
        fm.Release();
        Check(!hw.CustomActive, "quitting restores the laptop's own curve");
    }

    static void Schedule(string dir)
    {
        Console.WriteLine("Auto mode");
        var hw = new SimulatedFans(); var day = new DateTime(2026, 12, 20, 12, 0, 0); var night = new DateTime(2026, 12, 20, 23, 30, 0);
        using var fm = New(dir, hw, "auto");
        fm.Tick(night, false);
        Check(fm.Status(night, false).Applied == "silent", "23:30, no game -> Silent");
        fm.Tick(night.AddSeconds(2), true);
        Check(fm.Status(night, true).Applied == "gaming", "game starts -> Gaming immediately");
        fm.Tick(night.AddSeconds(10), false);
        Check(fm.Status(night, false).Applied == "gaming", "game ends: waits (30 s minimum) before changing");
        fm.Tick(night.AddSeconds(40), false);
        Check(fm.Status(night, false).Applied == "silent", "...then back to Silent");
        var noon = night.AddHours(12.5);
        fm.Tick(noon, false);
        Check(fm.Status(noon, false).Applied == "normal", "midday, no game -> Normal");
        Check(FanManager.InSilentWindow(new FanConfig { SilentFromHour = 1, SilentToHour = 5 }, new DateTime(2026, 1, 1, 3, 0, 0)) &&
              !FanManager.InSilentWindow(new FanConfig { SilentFromHour = 1, SilentToHour = 5 }, new DateTime(2026, 1, 1, 6, 0, 0)), "same-day silent window works");
        Check(!FanManager.InSilentWindow(new FanConfig { AutoSilentSchedule = false }, night), "schedule can be switched off");
        fm.Release();
    }

    static void Watchdog(string dir)
    {
        Console.WriteLine("Watchdog: far too hot on a custom curve");
        var hw = new SimulatedFans { Load = 40 };
        var log = new List<string>(); var notes = new List<string>();
        using var fm = New(dir, hw, "silent", log); fm.Notify = (a, b) => notes.Add(a + ": " + b);
        var t = new DateTime(2026, 12, 20, 12, 0, 0);
        fm.Tick(t, false);
        hw.Cpu = 99; hw.Gpu = 60;
        for (int i = 0; i < 8; i++) { t = t.AddSeconds(1); fm.Tick(t, true, 99, 60); }
        var st = fm.Status(t, true);
        Check(st.Tripped && st.Applied == "firmware" && !hw.CustomActive, "99C for 5 s -> laptop's own curve back");
        Check(notes.Count == 1, "user is told (tray message): " + notes.FirstOrDefault());
        for (int i = 0; i < 100; i++) { t = t.AddSeconds(1); fm.Tick(t, true, 70, 60); }
        Check(fm.Status(t, true).Applied == "firmware", "stays on the laptop's own curve during the hold (10 min)");
        t = t.AddMinutes(11); fm.Tick(t, false, 50, 45);
        var after = fm.Status(t, false);
        Check(!after.Tripped && after.Applied == "silent", "after the hold, custom curves are tried again");
        fm.Release();
    }

    static void PerfModeCheck(string dir)
    {
        Console.WriteLine("Performance mode (fan speed cap)");
        var hw = new SimulatedFans { PerfMode = 0 };
        var t = new DateTime(2026, 12, 20, 12, 0, 0);
        using (var fm = New(dir, hw, "gaming"))
        {
            fm.Tick(t, false);
            var st = fm.Status(t, false);
            Check(hw.PerfMode == 0 && st.Warnings.Any(w => w.Contains("limits how fast the fans")), "Balanced + 'keep': mode untouched, user told the firmware caps the fans");
            fm.Release();
        }
        var cfg = new FanConfig { Mode = "gaming", PerfMode = "turbo" };
        using (var fm = new FanManager(hw, dir, cfg))
        {
            fm.Tick(t, false);
            var st = fm.Status(t, false);
            Check(hw.PerfMode == 1 && hw.CustomActive && st.Applied == "gaming" && !st.Warnings.Any(w => w.Contains("limits how fast")), "'turbo' option: switched to Turbo first, then the curve written (Turbo resets curves)");
            int w = hw.Writes;
            fm.Tick(t.AddSeconds(30), false);
            Check(hw.Writes == w, "and no re-apply loop afterwards");
            fm.Release();
            Check(hw.PerfMode == 0 && !hw.CustomActive, "quitting puts the original mode (Balanced) back");
        }
        // crash while switched: the next start puts the original mode back
        var hw2 = new SimulatedFans { PerfMode = 2 };
        var crashed = new FanManager(hw2, dir, new FanConfig { Mode = "silent", PerfMode = "turbo" });
        crashed.Tick(t, false);
        Check(hw2.PerfMode == 1, "switched Silent -> Turbo");
        using var next = new FanManager(hw2, dir, new FanConfig { Mode = "off" });
        Check(hw2.PerfMode == 2 && !hw2.CustomActive, "after a crash, the next start restores Silent mode and the laptop's own curve");
    }

    static void NotResponding(string dir)
    {
        Console.WriteLine("Watchdog: fans not answering");
        var hw = new SimulatedFans { Load = 50, FanBroken = true };
        using var fm = New(dir, hw, "normal");
        var t = new DateTime(2026, 12, 20, 12, 0, 0);
        fm.Tick(t, false);
        for (int i = 0; i < 60 && !fm.Status(t, false).Tripped; i++) { hw.Step(1); t = t.AddSeconds(1); fm.Tick(t, false); }
        var st = fm.Status(t, false);
        Check(st.Tripped && st.TripReason!.Contains("barely turning"), $"hot with stopped fans -> trip at {hw.ReadCpuTemp()}C: {st.TripReason}");
        fm.Release();
        // a healthy quiet system must NOT trip: idle at 45C with fans at 0 RPM in Silent
        var hw2 = new SimulatedFans { Load = 5 };
        using var fm2 = New(dir, hw2, "silent");
        t = new DateTime(2026, 12, 20, 12, 0, 0);
        for (int i = 0; i < 300; i++) { hw2.Step(1); t = t.AddSeconds(1); fm2.Tick(t, false); }
        Check(!fm2.Status(t, false).Tripped && fm2.Status(t, false).Applied == "silent", "idle with fans off in Silent does not trip");
        fm2.Release();
    }

    static void Recovery(string dir)
    {
        Console.WriteLine("Crash recovery");
        var hw = new SimulatedFans();
        var fm = New(dir, hw, "gaming");
        fm.Tick(DateTime.Now, false);
        Check(hw.CustomActive, "custom curve in force");
        // pretend the app was killed: no Release, no Dispose
        var log = new List<string>();
        using var fm2 = New(dir, hw, "off", log);
        Check(!hw.CustomActive, "a new start puts the laptop's own curve back: " + log.FirstOrDefault());
        Check(!File.Exists(Path.Combine(dir, "fan-state.json")), "and clears the note");
    }

    static void ModeChange(string dir)
    {
        Console.WriteLine("Something else changes the curve (Fn+F5 / G-Helper)");
        var hw = new SimulatedFans();
        var log = new List<string>();
        using var fm = New(dir, hw, "normal", log);
        var t = new DateTime(2026, 12, 20, 12, 0, 0);
        fm.Tick(t, false);
        hw.PerfMode = 2; hw.FirmwareChangedCurves();
        t = t.AddSeconds(6); fm.Tick(t, false);
        Check(hw.CustomActive, "performance mode change -> curve re-applied");
        for (int i = 0; i < 5; i++) { hw.PerfMode = (hw.PerfMode + 1) % 3; hw.FirmwareChangedCurves(); t = t.AddSeconds(6); fm.Tick(t, false); }
        var st = fm.Status(t, false);
        Check(st.Tripped && st.TripReason!.Contains("keeps changing"), "repeated fighting -> gives up instead of looping: " + st.TripReason);
        fm.Release();
    }

    static void Refusal(string dir)
    {
        Console.WriteLine("Laptop refuses the curve");
        var hw = new SimulatedFans { RefuseWrites = true };
        var log = new List<string>();
        using var fm = New(dir, hw, "gaming", log);
        var t = new DateTime(2026, 12, 20, 12, 0, 0);
        fm.Tick(t, false);
        Check(fm.Status(t, false).Applied == "firmware" && hw.Resets >= 1 && log.Any(l => l.Contains("didn't accept")), "refused -> back to the laptop's own curve, user told");
        int w = hw.Writes; hw.RefuseWrites = false;
        fm.Tick(t.AddMinutes(1), false);
        Check(fm.Status(t, false).Applied == "firmware", "no retry for 5 minutes");
        fm.Tick(t.AddMinutes(6), false);
        Check(fm.Status(t, false).Applied == "gaming", "retried after that");
        fm.Release();
    }

    static void Guard(string dir)
    {
        Console.WriteLine("Anti-cheat (Valorant)");
        var hw = new SimulatedFans();
        using var fm = New(dir, hw, "auto");
        var t = new DateTime(2026, 12, 20, 12, 0, 0);
        fm.Tick(t, false);
        fm.SetGuard("Valorant", t);
        int w = hw.Writes;
        Check(fm.Status(t, true).Applied == "gaming", "Gaming set once as the game starts");
        fm.Tick(t.AddSeconds(5), true, 99, 60, 5000, 5000);
        fm.Tick(t.AddSeconds(6), false);
        Check(hw.Writes == w && fm.Status(t, true).Paused, "then fan control leaves the driver alone");
        fm.SetGuard(null, t.AddMinutes(30));
        Check(!fm.Status(t, true).Paused, "and resumes afterwards");
        fm.Release();
    }

    static void NoReadback(string dir)
    {
        Console.WriteLine("Laptop can't read curves back");
        var hw = new SimulatedFans { ReadbackWorks = false };
        using var fm = New(dir, hw, "gaming");
        var t = new DateTime(2026, 12, 20, 12, 0, 0);
        fm.Tick(t, false);
        for (int i = 1; i <= 200; i++) fm.Tick(t.AddSeconds(i), false);
        var st = fm.Status(t, false);
        Check(!st.Verified && st.Warnings.Count == 0 && hw.Writes == 2 && !st.Tripped, "no false alarm, and no re-applying in a loop");
        for (int i = 201; i <= 230; i++) fm.Tick(t.AddSeconds(i), false, 88, 60, 5600, 3500);
        Check(fm.Status(t, false).Warnings.Count == 0, "fans at the speed asked for: nothing to say");
        for (int i = 231; i <= 245; i++) fm.Tick(t.AddSeconds(i), false, 88, 60, 2000, 3500);
        Check(fm.Status(t, false).Warnings.Count == 0, "a fan still spinning up isn't reported");
        for (int i = 246; i <= 260; i++) fm.Tick(t.AddSeconds(i), false, 88, 60, 2000, 3500);
        Check(fm.Status(t, false).Warnings.Any(w => w.Contains("slower than the curve asks")), "a fan that stays slow is reported");
        for (int i = 261; i <= 263; i++) fm.Tick(t.AddSeconds(i), false, 88, 60, 5600, 3500);
        Check(fm.Status(t, false).Warnings.Count == 0, "and the message clears once it speeds up");
        fm.Release();
    }

    static void HeatSoak()
    {
        Console.WriteLine("Heat soak insight (needs the clock to fall, not just a high temperature)");
        string Dir(string n) => Path.Combine(Path.GetTempPath(), "g14pilot-" + n + "-" + Environment.ProcessId);
        var t0 = new DateTime(2026, 12, 20, 20, 0, 0);
        Reading R(DateTime t, int cpu, int rpm, int clock, int util = 95) => new(t, cpu, 75, rpm, rpm, clock, util, 1700, 98, 80000, 90000, GpuThrottle.None);
        // a CPU that boosts, then slides as the chassis heats
        int Sliding(int sec) => sec < 240 ? 3800 : Math.Max(3200, 3800 - (sec - 240) * 3 / 2);

        // 1) hot, fans flat out, clock sliding down -> warns, with the clock numbers in the message
        var thoughts = new List<string>();
        var ie = new InsightEngine(Dir("ie"), (k, t) => thoughts.Add(k + ": " + t));
        ie.BeginSession(t0);
        var now = t0;
        for (int i = 1; i <= 600; i++) { now = t0.AddSeconds(i); ie.Observe(R(now, 93, 5600, Sliding(i)), 100, 100, 88, true, now); }
        Check(ie.SoakLevel == 0, "10 minutes in, clock only just starting to slide: nothing yet");
        for (int i = 601; i <= 1050; i++) { now = t0.AddSeconds(i); ie.Observe(R(now, 93, 5600, Sliding(i)), 100, 100, 88, true, now); }
        Check(ie.SoakLevel == 1 && ie.Current().Any(x => x.Id == "heatsoak"), "hot + clock sliding for ~8 min -> 'heat soak building'");
        for (int i = 1051; i <= 1900; i++) { now = t0.AddSeconds(i); ie.Observe(R(now, 94, 5600, Sliding(i)), 100, 100, 88, true, now); }
        var s1 = ie.Current().First(x => x.Id == "heatsoak");
        Check(ie.SoakLevel == 2 && s1.Title.Contains("Strong") && s1.Detail.Contains("10 min"), "~18 min -> 'strong heat soak', suggests ~10 min rest");
        Check(s1.Detail.Contains("3800") && s1.Detail.Contains("MHz"), "message quotes the clock: " + s1.Detail[..Math.Min(150, s1.Detail.Length)] + "...");
        for (int i = 1; i <= 70; i++) { now = now.AddSeconds(1); ie.Observe(R(now, 70, 3000, 3300, 20), 50, 50, 88, true, now); }
        Check(ie.SoakLevel == 0 && ie.Current().All(x => x.Id != "heatsoak"), "a minute of cool-down clears it");

        // 2) very hot but the clock is rock steady -> no soak, and it says why
        var calm = new List<string>();
        var ie2 = new InsightEngine(Dir("ie2"), (k, t) => calm.Add(k + ": " + t));
        ie2.BeginSession(t0);
        for (int i = 1; i <= 30 * 60; i++) { now = t0.AddSeconds(i); ie2.Observe(R(now, 96, 6400, 3350 + (i % 3) * 10), 100, 100, 88, true, now); }
        Check(ie2.SoakLevel == 0 && ie2.Current().All(x => x.Id != "heatsoak"), "96 C for 30 min with a steady clock: NOT heat soak");
        Check(calm.Count(x => x.Contains("holding")) == 1 && calm.All(x => !x.StartsWith("warn")), "it says once that the clock is holding, no warning");

        // 3) boost-and-fall sawtooth while hot -> counts as throttling even though the average is flat
        var ie3 = new InsightEngine(Dir("ie3"), null);
        ie3.BeginSession(t0);
        for (int i = 1; i <= 25 * 60; i++) { now = t0.AddSeconds(i); int clk = i % 45 >= 30 ? 1800 : 3800; ie3.Observe(R(now, 94, 6400, clk), 100, 100, 88, true, now); }
        Check(ie3.SoakLevel >= 1, "repeated drops from 3800 to 1800 while hot -> heat soak (level " + ie3.SoakLevel + ")");

        // 4) a short temperature dip doesn't reset a soak
        var ie4 = new InsightEngine(Dir("ie4"), null);
        ie4.BeginSession(t0);
        for (int i = 1; i <= 800; i++) { now = t0.AddSeconds(i); ie4.Observe(R(now, 93, 5600, Sliding(i)), 100, 100, 88, true, now); }
        int before = (int)Math.Round(ie4.SoakMinutes + 0.0);
        for (int i = 801; i <= 820; i++) { now = t0.AddSeconds(i); ie4.Observe(R(now, 80, 5600, Sliding(i)), 100, 100, 88, true, now); }
        for (int i = 821; i <= 1300; i++) { now = t0.AddSeconds(i); ie4.Observe(R(now, 93, 5600, Sliding(i)), 100, 100, 88, true, now); }
        Check(ie4.SoakLevel == 1, "a 20 s temperature dip doesn't reset the clock");

        // 5) advice can be switched off
        var ie5 = new InsightEngine(Dir("ie5"), null);
        ie5.BeginSession(t0);
        for (int i = 1; i <= 25 * 60; i++) { now = t0.AddSeconds(i); ie5.Observe(R(now, 93, 5600, Sliding(i)), 100, 100, 88, false, now); }
        Check(ie5.SoakLevel == 0, "advice can be switched off");

        foreach (var d in new[] { "ie", "ie2", "ie3", "ie4", "ie5" }) { try { Directory.Delete(Dir(d), true); } catch { } }
    }

    static void LongTerm()
    {
        Console.WriteLine("Fan health and cooling trend");
        SessionRecord S(int i, double cpuRpmPct, double temp) => new() { Date = DateTime.Now.AddDays(-30 + i), Game = "X", Minutes = 30, CpuRpmPerPct = cpuRpmPct, GpuRpmPerPct = 55, CoolCpuTemp = (int)Math.Round(temp), CoolCpuClock = 3700, CoolCpuUtil = 95 };
        var healthy = Enumerable.Range(0, 10).Select(i => S(i, 56 + (i % 2) * 0.4, 88 + (i % 3) * 0.5)).ToList();
        Check(InsightEngine.Evaluate(healthy).Count == 0, "steady history -> nothing to say");
        var slow = healthy.Take(8).Concat(new[] { S(8, 49, 88), S(9, 49.5, 88) }).ToList();
        var r = InsightEngine.Evaluate(slow);
        Check(r.Any(x => x.Id == "fan-cpu") && r.All(x => x.Id != "cooling-trend"), "CPU fan 12% slower for the same command -> flagged: " + r.FirstOrDefault()?.Title);
        var dusty = healthy.Take(8).Concat(new[] { S(8, 56, 94), S(9, 56, 95) }).ToList();
        r = InsightEngine.Evaluate(dusty);
        Check(r.Any(x => x.Id == "cooling-trend") && r.All(x => x.Id != "fan-cpu"), "+6C at the same load with fans maxed -> flagged as dust/paste: " + r.FirstOrDefault()?.Title);
        var different = healthy.Take(8).Concat(new[] { new SessionRecord { Date = DateTime.Now.AddDays(-1), CpuRpmPerPct = 56, CoolCpuTemp = 95, CoolCpuClock = 2600, CoolCpuUtil = 60 }, new SessionRecord { Date = DateTime.Now, CpuRpmPerPct = 56, CoolCpuTemp = 95, CoolCpuClock = 2600, CoolCpuUtil = 60 } }).ToList();
        Check(InsightEngine.Evaluate(different).All(x => x.Id != "cooling-trend"), "hotter because the load was different -> not flagged");
        Check(InsightEngine.Evaluate(healthy.Take(3).ToList()).Count == 0, "too little history -> not flagged");
    }
}
