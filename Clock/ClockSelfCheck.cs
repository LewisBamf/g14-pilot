using G14Pilot.Sensors;

namespace G14Pilot.Clocks;

/// <summary>Developer check (--sim-clock): clock watching, cap learning and safety against a pretend CPU with a simple heat model.</summary>
public static class ClockSelfCheck
{
    static int _fail;
    static void Check(bool ok, string what) { Console.WriteLine($"  {(ok ? "PASS" : "FAIL")}  {what}"); if (!ok) _fail++; }

    public static int Run()
    {
        string dir = Path.Combine(Path.GetTempPath(), "g14pilot-simclock-" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        try
        {
            Parsing(); Watch(); Rules(); Converges(dir); Cool(dir); CoolingLimited(dir); Ignored(dir); Blocked(dir); Disabled(dir); Release(dir);
        }
        finally { try { Directory.Delete(dir, true); } catch { } }
        Console.WriteLine(_fail == 0 ? "\nAll clock checks passed." : $"\n{_fail} check(s) FAILED.");
        return _fail == 0 ? 0 : 1;
    }

    // ---- a tiny CPU: boosts to 3800 MHz, throttles to 1800 at 95 C until it is back to 90 C. Heat follows the clock. ----
    sealed class Cpu
    {
        public double T = 60;
        public bool Throttled;
        public int Shift;                      // +ve = worse cooling (dust), -ve = better
        public int Clock(int cap) => Throttled ? 1800 : Math.Min(3800, cap > 0 ? cap : 3800);
        public Reading Step(DateTime t, int cap, int util = 92)
        {
            int clock = Clock(cap);
            double teq = 91 + Shift + 0.02125 * (clock - 3000);
            T += (teq - T) / 40.0;
            if (T >= 95) Throttled = true; else if (Throttled && T <= 90) Throttled = false;
            return new Reading(t, (int)Math.Round(T), 70, 6400, 6200, clock, util, 1700, 95, 80000, 90000, GpuThrottle.None);
        }
    }

    /// <summary>Plays one game session: 15 minutes of busy CPU.</summary>
    static (ClockStats stats, int cap, Cpu cpu) Play(ClockManager m, ClockWatch w, SimulatedClock hw, Cpu cpu, string game, DateTime start, string? guard = null, bool allowed = true, int seconds = 900)
    {
        w.Begin(start);
        m.Begin(game, allowed, guard, start);
        int cap = hw.Current;
        for (int i = 1; i <= seconds; i++)
        {
            var r = cpu.Step(start.AddSeconds(i), hw.Effective);
            w.Add(r);
            m.Observe(r);
        }
        var st = w.Stats();
        m.End(game, start.AddSeconds(seconds));
        return (st, cap, cpu);
    }

    static ClockManager Make(string dir, string name, SimulatedClock hw, ClockWatch w, List<string> log)
    {
        string d = Path.Combine(dir, name);
        Directory.CreateDirectory(d);
        return new ClockManager(hw, w, d, (k, t) => log.Add(k + ": " + t));
    }

    static void Parsing()
    {
        Console.WriteLine("powercfg output parsing");
        string q = "Power Scheme GUID: 381b4222-f694-41f0-9685-ff5bb260df2e  (Balanced)\n  GUID Alias: SCHEME_BALANCED\n  Subgroup GUID: 54533251-82be-4824-96c1-47b60b740d00  (Processor power management)\n" +
                   "    Power Setting GUID: 75b0ae3f-bce0-45a7-8c89-c9611c25e100  (Maximum processor frequency)\n      Minimum Possible Setting: 0x00000000\n      Maximum Possible Setting: 0xffffffff\n" +
                   "      Possible Settings increment: 0x00000001\n      Possible Settings units: MHz\n    Current AC Power Setting Index: 0x00000bb8\n    Current DC Power Setting Index: 0x00000000\n";
        var v = PowerPlanClock.ParseIndexes(q);
        Check(v is { ac: 3000, dc: 0 }, $"reads AC 3000 / DC 0 from a real-shaped /query reply ({v})");
        Check(PowerPlanClock.ParseIndexes("Invalid Parameters") is null, "an error message gives null, not a guess");
        Check(PowerPlanClock.ParseScheme("Power Scheme GUID: 8C5E7FDA-E8BF-4A96-9A85-A6E23A8C635C  (High performance)") == "8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c", "reads the active plan's GUID");
    }

    static void Watch()
    {
        Console.WriteLine("Clock watching");
        var t0 = new DateTime(2026, 12, 20, 21, 0, 0);
        var steady = new ClockWatch(); steady.Begin(t0);
        var saw = new ClockWatch(); saw.Begin(t0);
        for (int i = 1; i <= 600; i++)
        {
            steady.Add(new Reading(t0.AddSeconds(i), 92, 70, 6000, 6000, 3300 + (i % 4) * 10, 90, 1700, 95, 0, 0, GpuThrottle.None));
            saw.Add(new Reading(t0.AddSeconds(i), 94, 70, 6000, 6000, i % 45 >= 30 ? 1800 : 3800, 90, 1700, 95, 0, 0, GpuThrottle.None));
        }
        var a = steady.Stats(); var b = saw.Stats();
        Check(a.Swing < 100 && !steady.Throttling, $"steady 3300 MHz: swing {a.Swing} MHz, not throttling");
        Check(b.Swing >= 1500 && saw.Throttling && b.Dips >= 8, $"3800/1800 sawtooth: swing {b.Swing} MHz, {b.Dips} drops, throttling");
        Check(b.Mean is > 3000 and < 3300, $"its average is {b.Mean} MHz (the speed a steady cap should aim for)");

        var idle = new ClockWatch(); idle.Begin(t0);
        for (int i = 1; i <= 600; i++) idle.Add(new Reading(t0.AddSeconds(i), 50, 50, 2000, 2000, i % 2 == 0 ? 600 : 3800, 8, 300, 5, 0, 0, GpuThrottle.None));
        Check(idle.Stats().BusySamples == 0, "an idle CPU clocking up and down is ignored");
    }

    static void Rules()
    {
        Console.WriteLine("Learning rules");
        var now = DateTime.Now;
        ClockStats S(int median, int mean, int p10, int p90, int temp, int dips = 0) => new(400, 20, median, mean, p10, p90, p90 - p10, temp, dips);
        string game = "Rocket_League";

        var g = new ClockGame();
        ClockManager.Learn(g, S(3800, 3070, 1800, 3800, 94, 30), 0, game, out var th, now);
        Check(g.CapMhz == 3000, $"swinging + hot, no cap yet -> hold at the average: {g.CapMhz} MHz");
        Check(th.Contains("3000"), "and says so: " + th);

        g = new ClockGame();
        ClockManager.Learn(g, S(3500, 3500, 3350, 3650, 94), 0, game, out _, now);
        Check(g.CapMhz == 0, "hot but steady, no cap yet -> leave the CPU alone");

        g = new ClockGame();
        ClockManager.Learn(g, S(3800, 3070, 1800, 3800, 70), 0, game, out _, now);
        Check(g.CapMhz == 0, "swinging but cool (just varying load) -> leave it alone");

        g = new ClockGame();
        ClockManager.Learn(g, new ClockStats(50, 1, 3000, 3000, 1500, 3800, 2300, 95, 9), 0, game, out _, now);
        Check(g.CapMhz == 0 && g.Note.Contains("Not enough"), "a 1-minute session teaches nothing");

        g = new ClockGame { CapMhz = 3000 };
        ClockManager.Learn(g, S(3000, 3000, 2900, 3050, 90), 3000, game, out _, now);
        Check(g.CapMhz == 3000 && g.Clean == 1, "steady at the cap but warm -> hold");

        g = new ClockGame { CapMhz = 3000 };
        ClockManager.Learn(g, S(3000, 3000, 2900, 3050, 84), 3000, game, out _, now);
        ClockManager.Learn(g, S(3000, 3000, 2900, 3050, 84), 3000, game, out th, now);
        Check(g.CapMhz == 3100 && g.Raised, $"two clean, cool sessions -> try 100 MHz more ({g.CapMhz})");
        ClockManager.Learn(g, S(2800, 2500, 1800, 3100, 93, 12), 3100, game, out th, now);
        Check(g.CapMhz == 3000 && g.CeilingMhz == 3000 && !g.Raised, "the step up swung again -> back down and never above that: " + th);
        for (int i = 0; i < 6; i++) ClockManager.Learn(g, S(3000, 3000, 2950, 3050, 80), 3000, game, out _, now);
        Check(g.CapMhz == 3000, "later clean sessions never go past the ceiling");

        g = new ClockGame { CapMhz = 3400 };
        ClockManager.Learn(g, S(3000, 2700, 1800, 3400, 94, 10), 3400, game, out th, now);
        Check(g.CapMhz == 3200, "still swinging at the cap -> 200 MHz lower");

        g = new ClockGame { CapMhz = ClockManager.FloorMhz };
        ClockManager.Learn(g, S(2300, 2300, 1800, 2600, 95, 10), ClockManager.FloorMhz, game, out th, now);
        Check(g.CapMhz == ClockManager.FloorMhz && g.CoolingLimited && th.Contains("thermal paste"), "swinging at the lowest cap -> never lower, blames cooling: " + th);

        g = new ClockGame();
        ClockManager.Learn(g, S(2000, 1800, 1200, 2600, 95, 20), 0, game, out _, now);
        Check(g.CapMhz == ClockManager.FloorMhz, "a very throttled CPU never gets a cap below the floor");
    }

    static void Converges(string dir)
    {
        Console.WriteLine("Several sessions on a CPU that overheats when it boosts");
        var w = new ClockWatch(); var hw = new SimulatedClock(); var log = new List<string>();
        var m = Make(dir, "conv", hw, w, log);
        var cpu = new Cpu();
        var t = new DateTime(2026, 12, 20, 18, 0, 0);

        var (s1, c1, _) = Play(m, w, hw, cpu, "Rocket_League", t);
        Check(c1 == 0 && s1.Swing > 1500, $"session 1 (no cap): clock swung {s1.P10}-{s1.P90} MHz, CPU {s1.TempP90} C");
        int cap = m.CapFor("Rocket_League");
        Check(cap is >= 2900 and <= 3100, $"Sonos chose a cap of {cap} MHz");
        Check(hw.Current == 0, "nothing left applied after the game closed");

        cpu = new Cpu();
        var (s2, c2, _) = Play(m, w, hw, cpu, "Rocket_League", t.AddDays(1));
        Check(c2 == cap && s2.Swing < 200 && s2.Dips == 0, $"session 2 (capped at {c2}): swing {s2.Swing} MHz, {s2.Dips} drops, CPU {s2.TempP90} C");
        Check(log.Any(x => x.StartsWith("act:") && x.Contains("Holding the CPU")), "the thinking box announced it");
        for (int i = 2; i < 7; i++) { cpu = new Cpu(); Play(m, w, hw, cpu, "Rocket_League", t.AddDays(i)); }
        int fin = m.CapFor("Rocket_League");
        Check(fin >= ClockManager.FloorMhz && fin <= 3200, $"after 7 sessions the cap is {fin} MHz: steady, nowhere near the floor or the boost limit");
        Check(hw.Applies == 6 && hw.Restores >= 7, $"applied once per session (6 times), restored every time ({hw.Restores})");

        // a game that never swings is never touched
        cpu = new Cpu { Shift = -25 };
        Play(m, w, hw, cpu, "Minecraft", t.AddDays(10));
        Check(m.CapFor("Minecraft") == 0, "a game that runs cool and steady gets no cap");

        // restart: what was learned is still there
        var m2 = new ClockManager(hw, w, Path.Combine(dir, "conv"), null);
        Check(m2.CapFor("Rocket_League") == fin, "learned cap survives a restart");
    }

    static void Cool(string dir)
    {
        Console.WriteLine("Cool laptop");
        var w = new ClockWatch(); var hw = new SimulatedClock(); var log = new List<string>();
        var m = Make(dir, "cool", hw, w, log);
        for (int i = 0; i < 4; i++) Play(m, w, hw, new Cpu { Shift = -20 }, "CS2", new DateTime(2026, 12, 1).AddDays(i));
        Check(hw.Applies == 0 && m.CapFor("CS2") == 0, "a laptop that never overheats is never capped");
    }

    static void CoolingLimited(string dir)
    {
        Console.WriteLine("Dusty laptop (cooling can't keep up even at the lowest clock)");
        var w = new ClockWatch(); var hw = new SimulatedClock(); var log = new List<string>();
        var m = Make(dir, "dust", hw, w, log);
        for (int i = 0; i < 9; i++) Play(m, w, hw, new Cpu { Shift = 18 }, "Rocket_League", new DateTime(2026, 12, 1).AddDays(i));
        int cap = m.CapFor("Rocket_League");
        var gm = m.Status().Games.First(x => x.Game == "Rocket_League");
        Check(cap == ClockManager.FloorMhz && gm.CoolingLimited, $"cap walks down to the floor ({cap}) and stops, flagged as a cooling problem");
        Check(log.Any(x => x.StartsWith("warn:") && x.Contains("thermal paste")), "it tells you to look at dust / thermal paste");
    }

    static void Ignored(string dir)
    {
        Console.WriteLine("A CPU that ignores the cap");
        var w = new ClockWatch(); var hw = new SimulatedClock { IgnoresCap = true }; var log = new List<string>();
        var m = Make(dir, "ign", hw, w, log);
        Play(m, w, hw, new Cpu(), "Rocket_League", new DateTime(2026, 12, 1));    // learns a cap
        Check(m.CapFor("Rocket_League") > 0, "learned a cap from the first session");
        Play(m, w, hw, new Cpu(), "Rocket_League", new DateTime(2026, 12, 2));    // applies it, sees nothing change
        var st = m.Status();
        Check(st.Ignored && hw.Current == 0, "cap applied, the clock didn't obey -> removed, clock management switched off");
        Check(log.Any(x => x.Contains("ignored the clock cap")), "and it says so");
        int applies = hw.Applies;
        Play(m, w, hw, new Cpu(), "Rocket_League", new DateTime(2026, 12, 3));
        Check(hw.Applies == applies, "never tried again");
        m.ResetAll();
        Check(!m.Status().Ignored, "reset gives it another chance");
    }

    static void Blocked(string dir)
    {
        Console.WriteLine("Guard and hands-off profiles");
        var w = new ClockWatch(); var hw = new SimulatedClock(); var log = new List<string>();
        var m = Make(dir, "blk", hw, w, log);
        Play(m, w, hw, new Cpu(), "Rocket_League", new DateTime(2026, 12, 1));
        int cap = m.CapFor("Rocket_League");
        Play(m, w, hw, new Cpu(), "Rocket_League", new DateTime(2026, 12, 2), guard: "Valorant / Vanguard is running");
        Check(hw.Applies == 0 && m.CapFor("Rocket_League") == cap, "anti-cheat guard -> no cap, nothing learned from that session");
        Play(m, w, hw, new Cpu(), "Rocket_League", new DateTime(2026, 12, 3), allowed: false);
        Check(hw.Applies == 0 && m.CapFor("Rocket_League") == cap, "hands-off profile -> no cap");

        // guard starts mid-session: cap comes off immediately
        w.Begin(new DateTime(2026, 12, 4)); m.Begin("Rocket_League", true, null, new DateTime(2026, 12, 4));
        Check(hw.Current == cap, "cap is on");
        m.SetGuard("Valorant / Vanguard is running");
        Check(hw.Current == 0, "guard appears mid-session -> cap taken off at once");
        m.End("Rocket_League", new DateTime(2026, 12, 4).AddMinutes(10));
    }

    static void Disabled(string dir)
    {
        Console.WriteLine("Switched off");
        var w = new ClockWatch(); var hw = new SimulatedClock(); var log = new List<string>();
        var m = Make(dir, "off", hw, w, log);
        Play(m, w, hw, new Cpu(), "Rocket_League", new DateTime(2026, 12, 1));
        m.SetEnabled(false);
        Play(m, w, hw, new Cpu(), "Rocket_League", new DateTime(2026, 12, 2));
        Check(hw.Applies == 0 && m.Status().Phase == "off", "switch off -> no cap, status says off");
        var m3 = new ClockManager(hw, w, Path.Combine(dir, "off"), null);
        Check(!m3.Enabled, "the switch is remembered after a restart");
        var hw2 = new SimulatedClock { Available = false, Problem = "no such setting" };
        var m2 = Make(dir, "unavail", hw2, w, log);
        Play(m2, w, hw2, new Cpu(), "Rocket_League", new DateTime(2026, 12, 1));
        Check(hw2.Applies == 0 && !m2.Status().Available, "unavailable limiter -> quietly does nothing");
    }

    static void Release(string dir)
    {
        Console.WriteLine("Quit while capped");
        var w = new ClockWatch(); var hw = new SimulatedClock(); var log = new List<string>();
        var m = Make(dir, "rel", hw, w, log);
        Play(m, w, hw, new Cpu(), "Rocket_League", new DateTime(2026, 12, 1));
        w.Begin(new DateTime(2026, 12, 2)); m.Begin("Rocket_League", true, null, new DateTime(2026, 12, 2));
        Check(hw.Current > 0, "capped during a game");
        m.Release();
        Check(hw.Current == 0, "app quitting -> cap removed");
        w.Begin(new DateTime(2026, 12, 3)); m.Begin("Rocket_League", true, null, new DateTime(2026, 12, 3));
        Check(hw.Current > 0, "capped again");
        m.SetEnabled(false);
        Check(hw.Current == 0, "switching it off mid-game takes the cap off at once");
    }
}
