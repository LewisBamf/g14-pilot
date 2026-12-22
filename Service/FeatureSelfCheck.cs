using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using G14Pilot.Control;
using G14Pilot.Gpu;
using G14Pilot.Sensors;

namespace G14Pilot.Service;

/// <summary>Developer check (<c>--sim-new</c>): updater, crash watch, GPU cap, report card and battery mode, with no hardware and no internet.</summary>
public static class FeatureSelfCheck
{
    static int _fails;
    static void Ok(string what, bool pass, string extra = "") { if (!pass) _fails++; Console.WriteLine($"{(pass ? "PASS" : "FAIL")}  {what}{(pass || extra == "" ? "" : "  [" + extra + "]")}"); }

    public static int Run()
    {
        _fails = 0;
        string dir = Path.Combine(Path.GetTempPath(), "g14pilot-new-" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        try { Update(dir).GetAwaiter().GetResult(); Crash(dir); GpuCap(dir); Report(); Battery(dir); Cheap(); }
        finally { try { Directory.Delete(dir, true); } catch { } }
        Console.WriteLine(_fails == 0 ? "All good." : $"{_fails} FAILED");
        return _fails == 0 ? 0 : 1;
    }

    // ------------------------------------------------------------------ updater, against a pretend GitHub on this machine

    static async Task Update(string dir)
    {
        byte[] exe = Encoding.ASCII.GetBytes("pretend installer " + new string('x', 200_000));
        string good = Convert.ToHexString(SHA256.HashData(exe)).ToLowerInvariant();
        string tag = "v99.0.0", digest = "sha256:" + good, host = "";
        var web = new HttpListener();
        int port = 5200;
        for (; port < 5230; port++) { try { web = new HttpListener(); web.Prefixes.Add($"http://localhost:{port}/"); web.Start(); break; } catch (HttpListenerException) { } }
        string root = $"http://localhost:{port}/";
        host = root;
        _ = Task.Run(async () =>
        {
            while (web.IsListening)
            {
                HttpListenerContext c; try { c = await web.GetContextAsync(); } catch { break; }
                byte[] body = c.Request.Url!.AbsolutePath == "/latest"
                    ? Encoding.UTF8.GetBytes($"{{\"tag_name\":\"{tag}\",\"body\":\"New things\",\"assets\":[{{\"name\":\"G14Pilot-Setup.exe\",\"size\":{exe.Length},\"digest\":{(digest == "" ? "null" : $"\"{digest}\"")},\"browser_download_url\":\"{host}G14Pilot-Setup.exe\"}}]}}")
                    : exe;
                c.Response.ContentLength64 = body.Length; try { c.Response.OutputStream.Write(body); c.Response.Close(); } catch { }
            }
        });
        bool game = false; string? launched = null;
        using var u = new Updater(dir, () => game, null, root + "latest", f => launched = f);

        await u.Check();
        Ok("update: a newer version is offered", u.Status() is { State: "available", Latest: "99.0.0", Notes: "New things" }, u.Status().Message);
        game = true; await u.Install();
        Ok("update: never installs while a game runs", launched is null && u.Status().State == "available");
        game = false; await u.Install();
        Ok("update: downloads, checks and starts the installer", launched is not null && File.ReadAllBytes(launched).SequenceEqual(exe) && u.Status().State == "installing");

        async Task<(string State, string? Ran, bool FileLeft)> Try()
        {
            string? ran = null; string d = Path.Combine(dir, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(d);
            using var x = new Updater(d, () => false, null, root + "latest", f => ran = f);
            await x.Check(); await x.Install();
            return (x.Status().State, ran, File.Exists(Path.Combine(d, "update", "G14Pilot-Setup.exe")));
        }
        digest = "sha256:" + new string('0', 64);
        var bad = await Try(); Ok("update: a file that fails its checksum is deleted, not run", bad is { State: "failed", Ran: null, FileLeft: false }, bad.ToString());
        digest = ""; var none = await Try(); Ok("update: a release without a checksum is ignored", none is { State: "current", Ran: null });
        digest = "sha256:" + good; host = "https://example.com/"; var away = await Try(); Ok("update: a download from anywhere else is ignored", away is { State: "current", Ran: null });
        host = root; tag = "v0.0.1"; var old = await Try(); Ok("update: never goes backwards", old is { State: "current", Ran: null });
        web.Stop();
        var off = await Try(); Ok("update: no internet is reported, nothing breaks", off is { State: "failed", Ran: null });
    }

    // ------------------------------------------------------------------ crash watch

    static void Crash(string dir)
    {
        const string blue = "<Event><EventData><Data Name='BugcheckCode'>278</Data></EventData></Event>", freeze = "<Event><EventData><Data Name='BugcheckCode'>0</Data></EventData></Event>";
        Ok("crash: blue screen recognised", CrashWatch.Judge(blue, "") is (ShutdownKind.Hard, var d) && d.Contains("0x116"));
        Ok("crash: freeze / power loss recognised", CrashWatch.Judge(freeze, "<Event/>").Item1 == ShutdownKind.Hard);
        Ok("crash: a normal restart is not a crash", CrashWatch.Judge("", "<Event/>").Item1 == ShutdownKind.Clean);
        Ok("crash: an unreadable log is 'unknown', never 'clean'", CrashWatch.Judge(null, "<Event/>").Item1 == ShutdownKind.Unknown && CrashWatch.Judge("", "").Item1 == ShutdownKind.Unknown);

        var now = DateTime.Now;
        LearnedGame After(ShutdownKind k, int co)
        {
            var set = new LearnedSet(); var g = set.Get("CS2"); g.Co = co; g.InFlight = new InFlight { Started = now.AddMinutes(-30), Co = co };
            CrashCheck.Apply(set, TimeSpan.FromMinutes(5), now, _ => (k, "")); return g;
        }
        Ok("crash: confirmed crash turns undervolting off for the game", After(ShutdownKind.Hard, -6) is { Co: 0, CoCeiling: 0, Crashes: 1 });
        Ok("crash: unknown keeps the careful old rule", After(ShutdownKind.Unknown, -6) is { Co: 0, CoCeiling: -4, Crashes: 1 });
        Ok("crash: a normal restart costs nothing", After(ShutdownKind.Clean, -6) is { Co: -6, CoCeiling: null, Crashes: 0 });

        CrashReport? Start(TimeSpan up, ShutdownKind k) { var w = new CrashWatch(dir); w.SessionStarted("CS2", now.AddMinutes(-30)); return new CrashWatch(dir).CheckAtStart(up, now, _ => (k, ""), _ => true); }
        Ok("crash: reported once, with the game and what was done", Start(TimeSpan.FromMinutes(5), ShutdownKind.Hard) is { Game: "CS2" } r && r.Done.Contains("undervolting is now off"));
        Ok("crash: not reported again next time", new CrashWatch(dir).CheckAtStart(TimeSpan.FromMinutes(1), now, _ => (ShutdownKind.Hard, ""), _ => true) is null);
        Ok("crash: only the app stopping isn't a crash", Start(TimeSpan.FromHours(9), ShutdownKind.Hard) is null);
        Ok("crash: the message stays until dismissed", new CrashWatch(dir).Latest is { Dismissed: false });
        new CrashWatch(dir).Dismiss();
        Ok("crash: dismissed stays dismissed", new CrashWatch(dir).Latest is { Dismissed: true });
    }

    // ------------------------------------------------------------------ GPU cap

    static void GpuCap(string dir)
    {
        GpuStats S(int cpu, int clock, int util, double fps, double min = 20) => new(min, cpu, clock, util, fps);
        var g = new GpuGame();
        GpuManager.Learn(g, S(94, 1700, 60, 0), 0, false); Ok("gpu: no cap without a measured frame rate", g.CapMhz == 0);
        GpuManager.Learn(g, S(94, 1700, 97, 200), 0, false); Ok("gpu: a busy GPU is never capped", g.CapMhz == 0);
        GpuManager.Learn(g, S(75, 1700, 60, 200), 0, false); Ok("gpu: a cool CPU needs no cap", g.CapMhz == 0);
        GpuManager.Learn(g, S(94, 1700, 60, 200), 0, false); Ok("gpu: hot CPU + idle GPU gives a first 10% step", g.CapMhz == 1530, g.CapMhz.ToString());
        GpuManager.Learn(g, S(93, 1530, 66, 200), 1530, false); Ok("gpu: no frames lost, so one more step", g.CapMhz == 1350, g.CapMhz.ToString());
        GpuManager.Learn(g, S(92, 1350, 76, 185), 1350, false); Ok("gpu: lost frames, so straight back up and settled", g is { CapMhz: 1515, Settled: true }, g.CapMhz.ToString());
        GpuManager.Learn(g, S(94, 1515, 60, 200), 1515, false); Ok("gpu: once settled it stays put", g.CapMhz == 1515);

        Reading R(DateTime t, int util, int clock) => new(t, 94, 70, 5000, 5000, 3000, 80, clock, util, 60000, 80000, GpuThrottle.None);
        var hw = new SimulatedGpuLimiter();
        File.WriteAllText(Path.Combine(dir, "gpu.json"), "{\"enabled\":true,\"games\":{\"CS2\":{\"capMhz\":1500,\"normalMhz\":1700,\"normalFps\":200}}}");
        var m = new GpuManager(hw, dir, null); var t0 = new DateTime(2026, 1, 1);
        m.Begin("CS2", true, "Valorant is running", t0); Ok("gpu: stays out while Valorant runs", hw.Current == 0); m.End(0);
        m.Begin("CS2", true, null, t0); Ok("gpu: cap set at game start", hw.Current == 1500);
        for (int i = 0; i < 120; i++) m.Observe(R(t0.AddSeconds(i), 70, 1500));
        Ok("gpu: untouched during normal play", hw.Current == 1500);
        for (int i = 120; i < 170; i++) m.Observe(R(t0.AddSeconds(i), 99, 1500));
        Ok("gpu: handed back mid-game if the game needs it all", hw.Current == 0);
        for (int i = 170; i < 900; i++) m.Observe(R(t0.AddSeconds(i), 99, 1700));
        m.End(180); Ok("gpu: and that game isn't capped again", m.Status().Games[0] is { CapMhz: 0, Settled: true }, m.Status().Games[0].ToString());
    }

    // ------------------------------------------------------------------ report card

    static void Report()
    {
        var d = new DateTime(2026, 1, 1);
        SessionRecord S(int day, double fps, double low, int cap = 0, bool bat = false) => new() { Date = d.AddDays(day), Game = "CS2", Minutes = 20, AvgFps = fps, Low1Fps = low, CpuTemp = 94, CpuClock = 3000, ClockCapMhz = cap, OnBattery = bat };
        var h = new List<SessionRecord> { S(1, 200, 120), S(2, 200, 120), S(3, 80, 40, bat: true) };
        Ok("report: first session has nothing to compare", ReportCard.Build(h[0], h).Verdict == "first");
        Ok("report: within 3% is 'the same'", ReportCard.Build(h[1], h).Verdict == "same");
        Ok("report: battery sessions aren't compared", ReportCard.Build(h[2], h).Verdict == "battery");
        var better = S(4, 202, 150, 3000); h.Add(better); var r = ReportCard.Build(better, h);
        Ok("report: smoother = better, and says what Sonos did", r.Verdict == "better" && r.Did.Contains("CPU held at 3000 MHz") && r.Detail.StartsWith("1% low +30"), r.Detail);
        Ok("report: no with/without claim from one session", r.SonosEffect is null);
        var b2 = S(5, 202, 150, 3000); h.Add(b2);
        Ok("report: with/without after two of each", ReportCard.Build(b2, h).SonosEffect?.Contains("improves this game's 1% low by 25%") == true, ReportCard.Build(b2, h).SonosEffect ?? "none");
        Ok("report: smoother but slower isn't called better", ReportCard.Build(S(6, 150, 170), h) is { Verdict: "mixed", Headline: "Smoother, but fewer frames" });
        Ok("report: worse is called worse", ReportCard.Build(S(6, 150, 90), h).Verdict == "worse");
    }

    // ------------------------------------------------------------------ battery

    static void Battery(string dir)
    {
        var hw = new Clocks.SimulatedClock(); var c = new Clocks.ClockManager(hw, new Clocks.ClockWatch(), dir, null); var now = DateTime.Now;
        c.SetBattery(true); Ok("battery: CPU ceiling lowered while unplugged", hw.Current == Clocks.ClockManager.BatteryMhz);
        c.Begin("CS2", true, null, now); c.End("CS2", now); Ok("battery: still held after a game, nothing learned", hw.Current == Clocks.ClockManager.BatteryMhz && c.Status().Games.Count == 0);
        c.SetBattery(false); Ok("battery: full speed when plugged in", hw.Current == 0);
        c.Begin("CS2", true, null, now); c.SetBattery(true); Ok("battery: never slowed down mid-game", hw.Current == 0);
        c.End("CS2", now);
    }

    // ------------------------------------------------------------------ cost

    static void Cheap()
    {
        int before = ProcessList.Scans;
        for (int i = 0; i < 20; i++) { ProcessList.Names(); KernelGuard.ActiveReason(); KernelGuard.GameReason(); }
        Ok("cost: one process scan is shared by everyone", ProcessList.Scans - before <= 1);
        var f = new Fps.FrameStats(); var sw = Stopwatch.StartNew();
        for (int i = 0; i < 14_400; i++) f.Add(i % 1000 == 999 ? 40 : 4.2);      // a minute at 240 fps, a hitch every 1000 frames
        Ok($"cost: a minute of 240 fps takes {sw.ElapsedMilliseconds} ms of CPU", sw.ElapsedMilliseconds < 200);
        Ok("cost: stutters are still counted exactly", f.Snapshot(true, "", null).SessionStutters == 14);
    }
}
