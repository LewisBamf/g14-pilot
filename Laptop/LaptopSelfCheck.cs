using System.Runtime.InteropServices;
using G14Pilot.Service;

namespace G14Pilot.Laptop;

/// <summary>Developer check (<c>--sim-laptop</c>): the My laptop page, the check-up, Prove it and the background watch, with no hardware and no internet.</summary>
public static class LaptopSelfCheck
{
    static int _fails;
    static void Ok(string what, bool pass, string extra = "") { if (!pass) _fails++; Console.WriteLine($"{(pass ? "PASS" : "FAIL")}  {what}{(pass || extra == "" ? "" : "  [" + extra + "]")}"); }

    public static int Run()
    {
        _fails = 0;
        string root = Path.Combine(Path.GetTempPath(), "g14pilot-laptop-" + Environment.ProcessId);
        string Dir(string n) { var d = Path.Combine(root, n); Directory.CreateDirectory(d); return d; }
        try { Screens(Dir("s")); Battery(Dir("b")); Graphics(Dir("g")); Lid(Dir("l")); Drivers(Dir("d")).GetAwaiter().GetResult(); Check(); Prove(Dir("p")); Hogs(); Layouts(); if (OperatingSystem.IsWindows()) RealWindows(); }
        finally { try { Directory.Delete(root, true); } catch { } }
        Console.WriteLine(_fails == 0 ? "All good." : $"{_fails} FAILED");
        return _fails == 0 ? 0 : 1;
    }

    static LaptopManager New(string dir, SimulatedAsusDevice asus, SimulatedDisplays d, Func<bool>? game = null) => new(asus, d, new SimulatedKeyboardLight(), dir, game ?? (() => false), null) { GpuWaitMs = 20 };

    static void Screens(string dir)
    {
        const string Lap = @"\\.\DISPLAY1", Ext = @"\\.\DISPLAY2";
        Ok("rates: 59/60 and 143/144 are one choice each", WindowsDisplays.TidyRates(new[] { 60, 59, 143, 144, 240, 60, 100 }).SequenceEqual(new[] { 60, 100, 144, 240 }));
        bool game = false; var d = new SimulatedDisplays(); var a = new SimulatedAsusDevice();
        var m = New(dir, a, d, () => game);
        int Hz(string id) => d.All.First(x => x.Id == id).Hz;
        Ok("opening the page changes nothing", m.Displays().Count == 2 && a.Writes.Count == 0 && Hz(Ext) == 144);
        Ok("an external screen can change rate", m.SetRate(Ext, 240).Ok && Hz(Ext) == 240 && m.Pending is not null);
        Ok("a second change waits for the first to be kept", !m.SetRate(Lap, 60).Ok);
        m.Undo(); Ok("not confirming puts it back", Hz(Ext) == 144 && m.Pending is null);
        m.SetRate(Ext, 240); m.Keep(); Ok("confirming keeps it", Hz(Ext) == 240 && m.Pending is null);
        Ok("a rate the screen doesn't have is refused", !m.SetRate(Lap, 240).Ok && Hz(Lap) == 120);
        game = true; Ok("no rate changes during a game", !m.SetRate(Lap, 60).Ok && Hz(Lap) == 120); game = false;
        Ok("brightness on both screens", m.SetBrightness(Lap, 40) && m.SetBrightness(Ext, 55) && m.Displays(true).Select(x => x.Brightness).SequenceEqual(new int?[] { 40, 55 }));

        m.Tick(true, 80); Ok("unplugging does nothing unless asked", Hz(Lap) == 120);
        m.SetAutoRate(true); m.Tick(true, 80); Ok("auto: 60 Hz on battery, laptop screen only", Hz(Lap) == 60 && Hz(Ext) == 240);
        game = true; m.Tick(false, 80); Ok("auto: plugging in mid-game waits", Hz(Lap) == 60);
        game = false; m.Tick(false, 80); Ok("auto: back to 120 Hz after the game", Hz(Lap) == 120);
        m.Tick(true, 80); var m2 = New(dir, a, d); m2.Tick(false, 80); Ok("auto: survives a restart in between", Hz(Lap) == 120);
        m2.Tick(true, 70); m2.Dispose(); Ok("auto: closing the app puts the rate back", Hz(Lap) == 120);
    }

    static void Battery(string dir)
    {
        var a = new SimulatedAsusDevice(); var m = New(dir, a, new());
        Ok("charge limit is only touched once picked", a.Writes.Count == 0);
        Ok("limit 80%", m.SetChargeLimit(80).Ok && a.Values[Switch.BatteryLimit] == 80);
        Ok("silly limits are refused", !m.SetChargeLimit(10).Ok && !m.SetChargeLimit(140).Ok && a.Values[Switch.BatteryLimit] == 80);
        m.ChargeFullOnce(true); m.Tick(false, 85); Ok("one full charge lifts it", a.Values[Switch.BatteryLimit] == 100);
        m.Tick(false, 100); Ok("and then goes back to 80%", a.Values[Switch.BatteryLimit] == 80 && !m.Config.FullOnce);
        var b = new SimulatedAsusDevice(); _ = New(dir, b, new()); Ok("set again after a restart", b.Values[Switch.BatteryLimit] == 80);
        var h = LaptopManager.ParseHealth("<BatteryReport xmlns=\"http://schemas.microsoft.com/battery/2012\"><Batteries><Battery><DesignCapacity>76000</DesignCapacity><FullChargeCapacity>63840</FullChargeCapacity><CycleCount>214</CycleCount></Battery></Batteries></BatteryReport>");
        Ok("battery health from Windows' report", h is { Percent: 84, Cycles: 214 }, h?.ToString() ?? "null");
        Ok("a broken report is just left out", LaptopManager.ParseHealth("<nope/>") is null);
    }

    static void Graphics(string dir)
    {
        bool game = false; var holds = new List<bool>();
        var a = new SimulatedAsusDevice(); var d = new SimulatedDisplays();
        var m = new LaptopManager(a, d, new SimulatedKeyboardLight(), dir, () => game, null) { GpuWaitMs = 20, HoldGpu = holds.Add };
        Ok("graphics: off lets go of the chip first", m.SetGpu(false).Ok && m.GpuState() == "off" && holds.SequenceEqual(new[] { false }));
        Ok("graphics: on picks it up again", m.SetGpu(true).Ok && m.GpuState() == "on" && holds.SequenceEqual(new[] { false, true }));
        game = true; Ok("graphics: never during a game", !m.SetGpu(false).Ok && m.GpuState() == "on"); game = false;
        d.All[1] = d.All[1] with { Gpu = "NVIDIA GeForce RTX 3060 Laptop GPU" };
        Ok("graphics: refuses when a monitor would go dark", m.SetGpu(false) is { Ok: false } r && r.Message.Contains("LG"));
        a.Values[Switch.GpuMux] = 0; Ok("graphics: left alone when wired to the screen", m.GpuState() == "direct" && !m.SetGpu(false).Ok);
        Ok("only sensible values reach the driver", !AsusDevice.Allowed(Switch.GpuMux, 0) && !AsusDevice.Allowed(Switch.GpuEco, 2) && !AsusDevice.Allowed(Switch.BatteryLimit, 0));
    }

    static void Lid(string dir)
    {
        var l = LidLayout.For("ROG Zephyrus G14 GA401QM")!;
        Ok("lid: GA401 layout, every light has its own address", l.Rows == 55 && l.Lights.Count == l.Lights.Select(x => x.Address).Distinct().Count() && l.Lights.All(x => x.Address >= 1 && x.Address < l.Leds), $"{l.Lights.Count} lights");
        Ok("lid: other models aren't guessed at", LidLayout.For("ROG Strix G15") is null);
        var hw = new SimulatedLid(); var t = new DateTime(2026, 12, 24, 12, 34, 56);
        var m = new LidManager(hw, l, dir, () => (84, 71), run: false);
        Ok("lid: untouched until something is picked", m.Step(t) == -1 && hw.Wakes == 0);
        m.Save(new() { Mode = "clock", Brightness = 3 });
        int wait = m.Step(t); int lit = hw.Last!.Count(b => b > 0);
        Ok("lid: clock", wait == 1000 && hw.On && hw.Level == 3 && !hw.BuiltInOn && lit > 100, $"{lit} lit");
        var p = new LidPainter(l);
        int need = Count(LidFont.Big, "12:34") + Count(LidFont.Small, "24.12");
        Ok("lid: the whole clock fits", lit == need, $"{lit} of {need}");
        Ok("lid: temperatures fit, three digits too", p.Temps(84, 71).Count(b => b > 0) == Count(LidFont.Big, "C 84") + Count(LidFont.Small, "G 71") && p.Temps(100, 99).Count(b => b > 0) == Count(LidFont.Big, "C 100") + Count(LidFont.Small, "G 99"));
        m.Save(new() { Mode = "text", Text = "Lewis\u00e9", Scroll = true }); m.Step(t);
        Ok("lid: unknown letters are dropped", m.Config.Text == "Lewis");
        var (frames, delay, _) = m.Preview(new() { Mode = "text", Text = "Hello", Scroll = true });
        Ok("lid: scrolling text enters and leaves empty", frames.Count > 60 && delay == 100 && Convert.FromBase64String(frames[0]).All(b => b == 0) && Convert.FromBase64String(frames[^1]).All(b => b == 0) && frames.Any(f => Convert.FromBase64String(f).Any(b => b > 0)));
        Ok("lid: says when still text is too long", p.Text("Hello!", "", false).Fits && !p.Text("Far too long to fit on here", "", false).Fits);
        var pic = new LidPicture { DelayMs = 100, Frames = { Enumerable.Repeat((byte)200, l.Lights.Count).ToArray() } };
        Ok("lid: a picture the wrong size is refused", !m.SetPicture(new() { Frames = { new byte[5] } }) && m.SetPicture(pic));
        m.Save(new() { Mode = "picture" }); hw.Shown = 0; m.Step(t); m.Step(t.AddSeconds(10)); Ok("lid: a still picture is sent once", hw.Shown == 1 && hw.Last!.Count(b => b == 200) == l.Lights.Count);
        int wakes = hw.Wakes; m.Step(t.AddMinutes(20)); Ok("lid: set up again after sleep", hw.Wakes > wakes && hw.Shown == 2);
        m.SetBattery(true); m.Step(t.AddMinutes(21)); Ok("lid: dark on battery", !hw.On);
        m.SetBattery(false); m.Step(t.AddMinutes(21)); Ok("lid: back when plugged in", hw.On);
        var again = new LidManager(new SimulatedLid(), l, dir, () => (0, 0), run: false); Ok("lid: remembered next time", again.Config.Mode == "picture" && again.HasPicture);
        m.Save(new() { Mode = "clock" }); m.Step(t); m.Dispose(); Ok("lid: no stopped clock left behind on closing", !hw.On);
        static int Count(string[] font, string s) => s.Sum(c => Enumerable.Range(0, font[c - 32].Length / 4).Sum(i => System.Numerics.BitOperations.PopCount((uint)Convert.ToInt32(font[c - 32].Substring(i * 4, 4), 16))));
    }

    static async Task Drivers(string dir)
    {
        var c = new DriverCheck(new SimulatedDrivers(), dir, "GA401QM", "415", SimulatedDrivers.Site);
        var r = await c.Run();
        string State(string t) => r.Items.FirstOrDefault(i => i.Title.StartsWith(t))?.State ?? "hidden";
        Ok("drivers: newer BIOS and NVIDIA driver found", r.Error == "" && State("BIOS") == "new" && State("NVIDIA") == "new", string.Join(", ", r.Items.Select(i => i.Title + "=" + i.State)));
        Ok("drivers: older copies of the same thing aren't listed", r.Items.Count(i => i.Kind == "bios") == 1);
        Ok("drivers: up to date ones say so", State("AMD") == "ok" && State("Intel") == "ok" && State("Realtek") == "ok");
        Ok("drivers: Wi-Fi card this laptop hasn't got is hidden", State("MediaTek") == "hidden");
        Ok("drivers: can't tell means can't tell", State("Dolby") == "unknown");
        Ok("drivers: only links to ASUS", DriverCheck.SafeUrl("https://dlcdnets.asus.com/a.exe") != "" && DriverCheck.SafeUrl("https://asus.com.evil.example/a.exe") == "" && DriverCheck.SafeUrl("http://asus.com/a.exe") == "" && DriverCheck.SafeUrl("javascript:alert(1)") == "");
        var down = new DriverCheck(new SimulatedDrivers(), dir, "GA401QM", "415", _ => throw new HttpRequestException());
        var e = await down.Run(); Ok("drivers: offline keeps the last list and says why", e.Error.Contains("reached") && e.Items.Count == r.Items.Count);
        var odd = await new DriverCheck(new SimulatedDrivers(), dir, "GA401QM", "415", _ => Task.FromResult("<html>")).Run(); Ok("drivers: a changed site is explained, not a crash", odd.Error.Contains("couldn’t be read"));
    }

    static void Check()
    {
        var now = new DateTime(2026, 12, 24); var d = new SimulatedDisplays();
        CheckItem? One(CheckFacts f, string id) => Checkup.Judge(f, now).FirstOrDefault(i => i.Id.StartsWith(id));
        Ok("check-up: slow screen noticed", One(new() { Displays = { d.All[1] } }, "hz") is { State: "look" } a && a.Title.Contains("144") && a.Detail.Contains("240"));
        Ok("check-up: fast screen is fine", One(new() { Displays = { d.All[0] } }, "hz") is { State: "ok" });
        Ok("check-up: 60 Hz on battery is fine", One(new() { OnBattery = true, Displays = { d.All[0] with { Hz = 60 } } }, "hz") is { State: "ok" });
        Ok("check-up: Power saver noticed", One(new() { PowerPlan = "a1841308-3541-4fab-bc81-f71556f20b4a" }, "power") is { State: "look" });
        Ok("check-up: memory integrity is your choice, not a fault", One(new() { MemoryIntegrity = true }, "integrity") is { State: "choice" });
        Ok("check-up: old driver noticed, new one fine", One(new() { GpuDriverDate = now.AddMonths(-12) }, "gpudriver") is { State: "look" } && One(new() { GpuDriverDate = now.AddMonths(-2) }, "gpudriver") is { State: "ok" });
        Ok("check-up: what can't be read is left out", Checkup.Judge(new(), now).Count == 0);
        Ok("NVIDIA version numbers", Checkup.NvidiaVersion("31.0.15.4633") == "546.33" && Checkup.NvidiaVersion("32.0.15.6094") == "560.94");
    }

    static void Prove(string dir)
    {
        var now = new DateTime(2026, 12, 24);
        SessionRecord R(double avg, double low, double min = 20) => new() { Game = "CS2", Minutes = min, AvgFps = avg, Low1Fps = low, Date = now };
        ProveDto Play(Func<bool, int, SessionRecord> play, out ProveTest t)
        {
            t = new ProveTest(dir, new Random(3)); t.Start("CS2", now);
            for (int i = 0; i < 6; i++) { bool on = t.Next("cs2")!.Value; t.Finish(on, play(on, i)); }
            return t.Status()!;
        }
        var s = Play((on, i) => on ? R(200 + i, 150 + i) : R(198 + i, 120 + i), out var p);
        Ok("prove it: three rounds each way", s.Order.Count(x => x) == 3 && s.Rounds.Count == 6 && p.Next("CS2") is null);
        Ok("prove it: a clear gain is called", s.Verdict == "better" && s.Headline.Contains("1% low"), s.Headline);
        s = Play((on, i) => on ? R(200, 110) : R(200, 150), out _); Ok("prove it: a loss is admitted", s.Verdict == "worse", s.Headline);
        s = Play((on, i) => R(200, 150), out _); Ok("prove it: no difference is said plainly", s.Verdict == "same");
        s = Play((on, i) => R(200, on ? new[] { 100, 180, 170, 175, 165, 100 }[i] : new[] { 150, 90, 160, 150, 90, 170 }[i]), out _); Ok("prove it: noisy rounds are too close to call", s.Verdict == "unclear", s.Headline);
        p = new ProveTest(dir, new Random(1)); p.Start("CS2", now); bool n = p.Next("CS2")!.Value;
        p.Finish(n, R(200, 150, 5)); p.Finish(n, new() { Game = "CS2", Minutes = 30 }); p.Finish(n, null);
        Ok("prove it: short rounds and ones without fps don't count", p.Status() is { Rounds.Count: 0 } st && st.Note.Contains("didn’t count"));
        Ok("prove it: other games aren't touched", p.Next("RocketLeague") is null);
        p.Finish(n, R(200, 150)); Ok("prove it: carries on after a restart", new ProveTest(dir).Status() is { Rounds.Count: 1 });
        p.Stop(); Ok("prove it: can be stopped", p.Status() is null && new ProveTest(dir).Status() is null);
    }

    static void Hogs()
    {
        var t = new DateTime(2026, 12, 24, 20, 0, 0); double sec = 0;
        var w = new HogWatch(() => { sec += 30; return new() { [1] = ("Discord", sec * 0.8), [2] = ("cs2", sec * 8), [3] = ("notepad", sec * 0.01), [4] = ("svchost", sec * 2) }; });
        w.Begin(new[] { "cs2" }, true);
        for (int i = 0; i <= 20; i++) w.Tick(t.AddSeconds(30 * i));
        var h = w.End(16); Ok("background: names the busy app, not the game or Windows", h.Count == 1 && h[0] is { Name: "Discord", Pct: 5 }, string.Join(",", h.Select(x => $"{x.Name} {x.Pct}")));
        sec = 0; w.Begin(new[] { "cs2" }, false); w.Tick(t); w.Tick(t.AddMinutes(1)); Ok("background: hands off when told", sec == 0 && w.End(16).Count == 0);
    }

    /// <summary>Windows rejects these calls, or worse, if a structure is even one byte off.</summary>
    static void Layouts()
    {
        int Size(string n) => Marshal.SizeOf(typeof(WindowsDisplays).GetNestedType(n, System.Reflection.BindingFlags.NonPublic)!);
        foreach (var (n, want) in new[] { ("Adapter", 840), ("DevMode", 220), ("Path", 72), ("TargetName", 420), ("SourceName", 84), ("MonitorInfo", 104), ("Physical", 264) })
            Ok($"Windows structure {n}", Size(n) == want, $"{Size(n)}, should be {want}");
    }

    /// <summary>Read-only calls on a real Windows PC (GitHub's build machine). Nothing is changed.</summary>
    static void RealWindows()
    {
        void Runs(string what, Func<string> f, Func<string, bool>? good = null) { try { var r = f(); Ok("on Windows: " + what + " -> " + r, good?.Invoke(r) ?? true); } catch (Exception e) { Ok("on Windows: " + what, false, e.ToString()); } }
        Runs("installed drivers", () => new WindowsDrivers().Installed().Count.ToString(), n => int.Parse(n) > 10);
        Runs("staged drivers", () => new WindowsDrivers().Staged(new HashSet<string> { "PCI" }).Count.ToString());
        Runs("model", () => LaptopManager.Identify().ToString());
        Runs("screens", () => string.Join("; ", new WindowsDisplays().List(true).Select(d => $"{d.Name} {d.Width}x{d.Height} {d.Hz} Hz [{string.Join(",", d.Rates)}] brightness {d.Brightness?.ToString() ?? "none"}")));
        Runs("USB search", () => Hid.Open(_ => true, 1).Count.ToString());
        Runs("ASUS driver missing is fine", () => { using var a = new AsusDevice(); return a.Available + " " + a.Get(Switch.GpuEco); });
        Runs("check-up", () => string.Join("; ", Checkup.Judge(Checkup.Gather(new(), () => null), DateTime.Now).Select(i => i.Title)), t => t.Contains("power", StringComparison.OrdinalIgnoreCase));
    }
}
