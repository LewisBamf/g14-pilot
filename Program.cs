using System.Diagnostics;
using System.Text.Json;
using G14Pilot.Diagnosis;
using G14Pilot.Fans;
using G14Pilot.Tray;
using G14Pilot.Games;
using G14Pilot.Sensors;
using G14Pilot.Service;
using G14Pilot.Web;

namespace G14Pilot;

/// <summary>
/// Entry point and command line.
///   (none) run in the background    --open also show the window    --quit stop the running copy
///   --once one reading    --probe firmware settings    --simulate a fake session    --sim-* self-tests
///   --data-dir PATH  --interval SECONDS  --scenario NAME  --fake-sensors  --verbose
/// </summary>
static class Program
{
    internal static string DataDir = "";

    static int Main(string[] args)
    {
        try { return Run(args); }
        catch (Exception ex)
        {
            try
            {
                Directory.CreateDirectory(DataDir.Length > 0 ? DataDir : Path.GetTempPath());
                File.AppendAllText(Path.Combine(DataDir.Length > 0 ? DataDir : Path.GetTempPath(), "crash.log"), $"{DateTime.Now:s} {ex}\n\n");
            }
            catch { }
            Console.Error.WriteLine(ex.Message);
            return 1;
        }
    }

    static int Run(string[] args)
    {
        DataDir = Arg(args, "--data-dir") ??
                  Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "G14Pilot");
        string logDir = Path.Combine(DataDir, "logs");
        Directory.CreateDirectory(logDir);

        if (args.Contains("--quit")) return Quit();

        bool simulateCli = args.Contains("--simulate"), once = args.Contains("--once");
        bool fake = args.Contains("--fake-sensors"), verbose = args.Contains("--verbose"), open = args.Contains("--open");
        bool background = args.Contains("--background");
#if PILOT_GUI
        if (args.Length == 0) open = true;   // double-clicking the installed exe opens the dashboard
#endif
        double interval = double.TryParse(Arg(args, "--interval"), out var iv) && iv >= 0.05 ? iv : 1.0;
        string? forcedGame = Arg(args, "--game");

        var config = LoadConfig();
        var thresholds = config.Thresholds ?? new Thresholds();

        // CLI diagnostics
        if (simulateCli)
        {
            using var sim = new SimulatedSensors(new DateTime(2026, 12, 19, 21, 0, 0), Arg(args, "--scenario") ?? "heatsoak");
            Console.WriteLine(sim.Describe());
            using var session = new GameSession(logDir, "Simulated", new DateTime(2026, 12, 19, 21, 0, 0), thresholds, settings: sim.ReadSettings());
            for (int i = 0; i < sim.Duration; i++) session.Observe(sim.Read());
            Console.WriteLine();
            foreach (var x in Advisor.From(session.Stats())) Console.WriteLine($"SUGGESTION [{x.Severity}] {x.Title}\n  {x.Detail}");
            return 0;
        }

        using ISensorSource sensors = fake ? new SimulatedSensors(DateTime.Now, Arg(args, "--scenario") ?? "heatsoak") : new LiveSensors();

        if (args.Contains("--sim-learn")) return SimLearn();
        if (args.Contains("--sim-opt")) return SimOptimiser();
        if (args.Contains("--sim-fans")) return FanSelfCheck.Run();
        if (args.Contains("--sim-clock")) return Clocks.ClockSelfCheck.Run();
        if (args.Contains("--sim-guard")) return Control.GuardSelfCheck.Run();
        if (args.Contains("--sim-fps")) return Fps.FpsSelfCheck.Run();
        if (args.Contains("--sim-new")) return Service.FeatureSelfCheck.Run();
        if (args.Contains("--sim-laptop")) return Laptop.LaptopSelfCheck.Run();
        if (args.Contains("--vanguard")) { var v = Control.VanguardCheck.Run(); Console.WriteLine(v.Verdict); foreach (var a in v.Advice) Console.WriteLine(" - " + a); Console.WriteLine($"vgk: {v.Vgk}, vgc: {v.Vgc}, PawnIO: {v.PawnIo}, Riot Client open: {v.RiotClientOpen}, Valorant running: {v.ValorantRunning}"); return 0; }

        if (args.Contains("--probe"))
        {
            Console.WriteLine(sensors.Describe());
            Console.WriteLine();
            var route = Control.PowerBackend.Choose(DataDir, fake);
            Console.WriteLine($"Power route: {route.Name}");
            Console.WriteLine(route.Problem is null ? "  available" : "  NOT available: " + route.Problem);
            Console.WriteLine($"  running as administrator: {Control.ControlService.IsElevated()}");
            if (route.Problem is null && route.Open())
            {
                var l = route.Read();
                Console.WriteLine($"  reads: SPL {l.SplW} W, sPPT {l.SlowW} W, fPPT {l.FastW} W, CPU temperature limit {l.TempC} C  (-1 = not reported)");
                Console.WriteLine($"  undervolt supported: {route.SupportsCurveOffset}, temperature limit supported: {route.SupportsTempLimit}, needs re-applying: {route.NeedsReapply}");
                route.Close();
            }
            route.Dispose();
            Console.WriteLine();
            var settings = sensors.ReadSettings();
            if (settings.Count == 0) Console.WriteLine("No firmware settings could be read (ASUS driver not available).");
            foreach (var x in settings)
                Console.WriteLine($"{x.Id}  {(x.Supported ? x.Raw.ToString().PadLeft(6) : "  n/a ")}  {x.Name}");
            return 0;
        }

        if (once)
        {
            Console.WriteLine(sensors.Describe());
            sensors.Read();            // rate counters need a first sample
            Thread.Sleep(1000);
            Console.WriteLine(Format(sensors.Read()));
            return 0;
        }

        // launcher: reuse a running copy, or start the elevated one through its scheduled task
        if (open && !background)
        {
            if (ServiceRunning(out var runningPort)) { OpenAppWindow(runningPort); return 0; }
            if (!Control.ControlService.IsElevated() && TaskExists())
            {
                RunHidden("schtasks.exe", "/Run /TN \"G14 Pilot\"");
                for (int i = 0; i < 40; i++)
                {
                    Thread.Sleep(300);
                    if (ServiceRunning(out runningPort)) { OpenAppWindow(runningPort); return 0; }
                }
                // couldn't start it through the task: fall through and run it in this process instead
            }
        }

        // background service + dashboard
        Mutex mutex;
        bool first;
        try { mutex = new Mutex(true, "Local\\G14Pilot.SingleInstance", out first); }
        catch (UnauthorizedAccessException) { if (open) OpenAppWindow(ReadPort()); return 0; }   // an elevated copy owns it
        using var _ = mutex;
        if (!first)
        {
            if (open) OpenAppWindow(ReadPort());
            return 0;
        }

        var detector = new GameDetector(config.Games);
        var power = Control.PowerBackend.Choose(DataDir, fake);
        var control = new Control.ControlService(power, DataDir, Service.CrashWatch.ReadWindowsLog);
        var service = new PilotService(sensors, detector, logDir, thresholds, interval, echo: true, verbose, control);
        var thoughts = new Service.SonosThoughts();
        service.Thoughts = thoughts;
        IFanHardware fanHw;
        System.Threading.Timer? fanSim = null;
        if (fake) { var simFans = new SimulatedFans { Load = 12 }; fanHw = simFans; fanSim = new System.Threading.Timer(_ => simFans.Step(1), null, 1000, 1000); }
        else fanHw = new AsusFans();
        var fans = new FanManager(fanHw, DataDir, null, (k, t) => thoughts.Add(k, t));
        service.Fans = fans;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { fans.Release(); } catch { } };   // also covers a plain SIGTERM / system shutdown
        service.Insights = new Service.InsightEngine(DataDir, (k, t) => thoughts.Add(k, t));
        Clocks.IClockLimiter clockHw = fake ? new Clocks.SimulatedClock() : new Clocks.PowerPlanClock(DataDir);
        var clock = new Clocks.ClockManager(clockHw, service.Insights.Clock, DataDir, (k, t) => thoughts.Add(k, t));
        service.Clock = clock;
        Gpu.IGpuLimiter gpuHw = fake ? new Gpu.SimulatedGpuLimiter() : new Gpu.NvidiaSmi(DataDir);
        var gpu = new Gpu.GpuManager(gpuHw, DataDir, (k, t) => thoughts.Add(k, t));
        service.Gpu = gpu;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { gpu.Release(); } catch { } };
        service.Battery = new Service.PowerSource(DataDir);
        service.StockPath = Path.Combine(DataDir, "stock.json");
        service.Crash = new Service.CrashWatch(DataDir);
        if (service.Crash.CheckAtStart(Control.CrashCheck.Uptime(), DateTime.Now, Service.CrashWatch.ReadWindowsLog, control.UndervoltedAtCrash.Contains) is { } crash)
            thoughts.Add("warn", crash.What + " " + crash.Done);
        Fps.IFrameSource frames = fake ? new Fps.SimulatedFrameSource(() => service.LastCpuClock) : new Fps.PresentMonSource();
        service.Fps = new Fps.FpsMonitor(frames, DataDir);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { service.Fps.Dispose(); } catch { } };
        if (sensors is SimulatedSensors simSensors && clockHw is Clocks.SimulatedClock simClock) simSensors.CapProvider = () => simClock.Current;
        AppDomain.CurrentDomain.ProcessExit += (_, _) => { try { clock.Release(); } catch { } };
        service.Sonos = new Optimiser.OptimiserService(DataDir, OperatingSystem.IsWindows() && !fake ? new Optimiser.WindowsSettings() : new Optimiser.MemorySettings());
        if (forcedGame is not null) service.StartManual(forcedGame);
        service.OnGameAdded = (proc, label) => PilotConfigFile.AddGame(DataDir, proc, label);

        service.Prove = new Service.ProveTest(DataDir);
        var (product, model, bios) = Laptop.LaptopManager.Identify();
        Laptop.IDisplays screens = fake ? new Laptop.SimulatedDisplays() : new Laptop.WindowsDisplays();
        service.Laptop = new Laptop.LaptopManager(fake ? new Laptop.SimulatedAsusDevice() : new Laptop.AsusDevice(), screens, fake ? new Laptop.SimulatedKeyboardLight() : new Laptop.AsusKeyboardLight(),
            DataDir, () => service.ActiveId is not null, (k, t) => thoughts.Add(k, t)) { Model = product, Simulated = fake, HoldGpu = service.HoldGpu, GpuWaitMs = fake ? 1500 : 5000 };
        if (Laptop.LidLayout.For(product + " " + model) is { } layout)
            service.Lid = new Laptop.LidManager(fake ? new Laptop.SimulatedLid() : new Laptop.AsusLid(layout), layout, DataDir, () => { var (c, g, _, _) = fans.LastSeen(); return (c, g); });
        service.Drivers = new Laptop.DriverCheck(fake ? new Laptop.SimulatedDrivers() : new Laptop.WindowsDrivers(), DataDir, model, bios, fake ? Laptop.SimulatedDrivers.Site : null);

        using var updates = new Service.Updater(DataDir, () => service.ActiveId is not null, (k, t) => thoughts.Add(k, t));
        service.Updates = updates;
        if (!fake) updates.StartSchedule();

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

        using var server = new DashboardServer(service, new SessionStore(logDir, thresholds), () => cts.Cancel());
        server.Start();
        File.WriteAllText(Path.Combine(DataDir, "port.txt"), server.Port.ToString());
        Console.WriteLine($"G14 Pilot running. Dashboard: {server.Url}  (Ctrl+C to quit)");
        if (open) OpenAppWindow(server.Port);

        TrayIcon? tray = null;
        if (OperatingSystem.IsWindows() && !fake && !args.Contains("--no-tray"))
        {
            tray = new TrayIcon(BuildTrayHost(service, fans, control, () => OpenAppWindow(server.Port), () => cts.Cancel(), () => tray));
            tray.Start();
            fans.Notify = (title, text) => tray.Balloon(title, text);
        }

        service.Run(cts.Token);
        tray?.Dispose();
        fanSim?.Dispose();
        return 0;
    }

    static TrayHost BuildTrayHost(PilotService service, FanManager fans, Control.ControlService control,
                                  Action open, Action quit, Func<TrayIcon?> tray)
    {
        static T Clone<T>(T x) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(x, Control.ControlConfig.Json), Control.ControlConfig.Json)!;
        return new TrayHost
        {
            Tooltip = () =>
            {
                var (c, g, _, _) = fans.LastSeen();
                string temps = c > 0 ? $"CPU {c}\u00B0C  GPU {(g > 0 ? g + "\u00B0C" : "-")}" : "waiting";
                var st = fans.Status(DateTime.Now, service.ActiveId is not null);
                string fan = st.Applied == "firmware" ? "laptop's own" : char.ToUpperInvariant(st.Applied[0]) + st.Applied[1..];
                return $"G14 Pilot - {temps} - fans: {fan}";
            },
            FanMode = () => fans.Config.Mode,
            SetFanMode = m => fans.SetMode(m, DateTime.Now),
            ControlLive = () => control.Status().Mode.Equals("live", StringComparison.OrdinalIgnoreCase),
            SetControlLive = on =>
            {
                var cfg = Clone(control.Status().Config);
                cfg.Mode = on ? Control.ControlMode.Live : Control.ControlMode.Off;
                var (ok, err) = control.Update(cfg);
                if (!ok) tray()?.Balloon("Sonos power tuning", err ?? "Couldn't switch it on.");
            },
            OptimiserOn = () => service.Sonos?.Config.Enabled ?? false,
            SetOptimiserOn = on =>
            {
                if (service.Sonos is null) return;
                var cfg = Clone(service.Sonos.Config);
                cfg.Enabled = on;
                service.Sonos.Update(cfg);
            },
            BackToStock = () => tray()?.Balloon("G14 Pilot", service.BackToStock().Message),
            Open = open,
            Quit = quit,
        };
    }

    /// <summary>Developer check: runs the learning rules over made-up sessions (no hardware involved).</summary>
    static int SimLearn()
    {
        var cfg = new Control.ControlConfig { LearnUndervolt = true }.Normalised();
        var g = new Control.LearnedGame();
        Console.WriteLine("Hot game (CPU 93C), 70 W normal, undervolt learning on:");
        for (int n = 1; n <= 12; n++)
        {
            int hotP90 = g.SplW is > 0 and <= 55 ? 88 : 93;     // cools down once the limit is low enough
            int co = g.Co, spl = g.SplW;
            var o = new Control.Outcome(900, hotP90, hotP90 + 1, spl > 0 ? true : null, false);
            string note = Control.Tuner.Learn(g, o, cfg, cfg.TargetC, 70, cfg.MinW, true, true, co);
            Console.WriteLine($" session {n,2}: started at {(spl == 0 ? "normal" : spl + " W")}, undervolt {co,3}  ->  next {(g.SplW == 0 ? "normal" : g.SplW + " W")}, undervolt {g.Co,3}   {note}");
        }
        Console.WriteLine();
        Console.WriteLine("Crash while undervolt was -4 and PC restarted:");
        g.Co = -4; g.InFlight = new Control.InFlight { Started = DateTime.Now.AddMinutes(-20), Co = -4, SplW = 55 };
        var set = new Control.LearnedSet(); set.Games["Demo"] = g;
        foreach (var n in Control.CrashCheck.Apply(set, TimeSpan.FromMinutes(3), DateTime.Now)) Console.WriteLine(" " + n);
        Console.WriteLine($" -> undervolt {g.Co}, ceiling {g.CoCeiling}, crashes {g.Crashes}, safe mode {g.SafeMode}, disabled {g.Disabled}");
        ShowCatalog();
        return 0;
    }

    /// <summary>Developer check: the optimiser against real throwaway processes and fake settings (no Windows needed).</summary>
    static int SimOptimiser()
    {
        string dir = Path.Combine(Path.GetTempPath(), "g14pilot-simopt-" + Environment.ProcessId);
        Directory.CreateDirectory(dir);
        const string toast = @"Software\Microsoft\Windows\CurrentVersion\PushNotifications";
        var settings = new Optimiser.MemorySettings();
        settings.SetDword(toast, "ToastEnabled", 1);
        var procs = Enumerable.Range(0, 3).Select(_ => System.Diagnostics.Process.Start("sleep", "120")!).ToList();
        int Nice(System.Diagnostics.Process p) { p.Refresh(); return (int)p.PriorityClass; }
        try
        {
            var cfg = new Optimiser.OptimiserConfig { Enabled = true, SilenceNotifications = true, ExtraBackground = new() { "sleep", "spotify", "vgc", "EasyAntiCheat", "svchost.exe" } };
            Console.WriteLine("Your list after safety filtering: " + string.Join(", ", cfg.Normalised().ExtraBackground) + "   (spotify, vgc, EasyAntiCheat, svchost must be missing)");
            cfg.Save(Path.Combine(dir, "optimiser.json"));
            var opt = new Optimiser.OptimiserService(dir, settings);
            var before = procs.Select(Nice).ToList();
            var log = new List<string>();
            opt.Begin("Demo", new[] { "sleep" }, touchGame: true, new Control.ProfileSet(), a => log.Add(a.Reason));
            var during = procs.Select(Nice).ToList();
            Console.WriteLine($"priority before: {string.Join(",", before)}  during: {string.Join(",", during)}  toast during: {settings.GetDword(toast, "ToastEnabled")}");
            log.ForEach(l => Console.WriteLine("  log: " + l));

            Console.WriteLine("-- simulated crash: a NEW service starts with the same files while the 'game' is still running --");
            var opt2 = new Optimiser.OptimiserService(dir, settings);
            var after = procs.Select(Nice).ToList();
            Console.WriteLine($"priority after recovery: {string.Join(",", after)}  toast: {settings.GetDword(toast, "ToastEnabled")}  message: {opt2.Status().Message}");

            Console.WriteLine("-- normal end of game --");
            opt2.Begin("Demo", new[] { "sleep" }, true, new Control.ProfileSet(), null);
            opt2.End(l => Console.WriteLine("  log: " + l.Reason));
            Console.WriteLine($"priority after End: {string.Join(",", procs.Select(Nice))}  toast: {settings.GetDword(toast, "ToastEnabled")}");

            Console.WriteLine("-- toast value that did not exist before --");
            settings.Delete(toast, "ToastEnabled");
            opt2.Begin("Demo", Array.Empty<string>(), true, new Control.ProfileSet(), null);
            Console.WriteLine($"  during: {settings.GetDword(toast, "ToastEnabled")}");
            opt2.End(null);
            Console.WriteLine($"  after: {(settings.GetDword(toast, "ToastEnabled")?.ToString() ?? "absent (as before)")}");

            Console.WriteLine("-- Game Bar one-time tweak --");
            Console.WriteLine("  " + opt2.SetGameBarOff(true).Message + $" off now: {opt2.GameBarCaptureOff()}");
            Console.WriteLine("  " + opt2.SetGameBarOff(false).Message + $" off now: {opt2.GameBarCaptureOff()}");

            Console.WriteLine("-- per-game override: Optimiser=false skips everything --");
            var ps = new Control.ProfileSet(); ps.Games["Quiet"] = new Control.GameProfile { Optimiser = false };
            opt2.Begin("Quiet", new[] { "sleep" }, true, ps, null);
            Console.WriteLine($"  priority: {string.Join(",", procs.Select(Nice))}  active: {opt2.Status().Active}");
            return 0;
        }
        finally { foreach (var p in procs) { try { p.Kill(); } catch { } } try { Directory.Delete(dir, true); } catch { } }
    }

    /// <summary>Developer check: what the starter list gives for a few games.</summary>
    static void ShowCatalog()
    {
        var cfg = new Control.ControlConfig().Normalised();
        Console.WriteLine();
        Console.WriteLine("Starter profiles (global target 90 C):");
        foreach (var g in new[] { "CS2", "Cyberpunk_2077", "RocketLeague", "Valorant", "My_Indie_Game" })
        {
            var e = Control.ProfileStore.Resolve(cfg, new Control.ProfileSet(), g);
            Console.WriteLine($"  {g,-16} kind {e.Kind,-8} ({e.KindSource,-14}) target {e.TargetC} C  first-session limit {(e.StartW > 0 ? e.StartW + " W" : "normal")}  kernel driver {(e.AllowKernel ? "allowed" : "never")}");
        }
        var seen = Control.ProfileStore.Resolve(cfg, new Control.ProfileSet(), "My_Indie_Game", Games.GameKinds.FromUtil(97));
        Console.WriteLine($"  after sessions at 97% GPU: kind {seen.Kind} ({seen.KindSource}) target {seen.TargetC} C");
    }

    static bool ServiceRunning(out int port)
    {
        port = ReadPort() ?? 5114;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromMilliseconds(900) };
            using var r = http.GetAsync($"http://localhost:{port}/api/control").GetAwaiter().GetResult();
            return r.IsSuccessStatusCode;
        }
        catch { return false; }
    }

    static bool TaskExists() => RunHidden("schtasks.exe", "/Query /TN \"G14 Pilot\"") == 0;

    static int RunHidden(string file, string arguments)
    {
        try
        {
            using var p = Process.Start(new ProcessStartInfo(file, arguments)
            { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true });
            if (p is null) return -1;
            p.WaitForExit(5000);
            return p.HasExited ? p.ExitCode : -1;
        }
        catch { return -1; }
    }

    static int Quit()
    {
        int? port = ReadPort();
        if (port is null) return 0;
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            var req = new HttpRequestMessage(HttpMethod.Post, $"http://localhost:{port}/api/quit");
            req.Headers.Add("X-Pilot", "1");
            http.Send(req);
        }
        catch { /* not running */ }
        // Wait until it has really gone (it puts every setting back first), so an installer can replace the file.
        for (int i = 0; i < 80; i++)
        {
            try { if (!Mutex.TryOpenExisting("Local\\G14Pilot.SingleInstance", out var m)) break; m.Dispose(); }
            catch (UnauthorizedAccessException) { /* still there, running as administrator */ }
            Thread.Sleep(250);
        }
        return 0;
    }

    static int? ReadPort()
    {
        try { return int.Parse(File.ReadAllText(Path.Combine(DataDir, "port.txt")).Trim()); }
        catch { return null; }
    }

    /// <summary>
    /// Opens the dashboard as its own window (Edge/Chrome "app mode": no tabs, no address bar).
    /// Falls back to the default browser if neither is installed.
    /// </summary>
    static void OpenAppWindow(int? port)
    {
        string url = $"http://localhost:{port ?? 5114}/";
        try
        {
            string? browser = FindAppBrowser();
            if (browser is not null)
            {
                string profile = Path.Combine(DataDir, "ui-profile");
                Process.Start(new ProcessStartInfo(browser,
                    $"--app={url} --window-size=1280,820 --user-data-dir=\"{profile}\" --no-first-run --no-default-browser-check")
                { UseShellExecute = false });
                return;
            }
        }
        catch { /* fall through to the default browser */ }

        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch { /* no default browser registered */ }
    }

    static string? FindAppBrowser()
    {
        string?[] roots =
        {
            Environment.GetEnvironmentVariable("ProgramFiles(x86)"),
            Environment.GetEnvironmentVariable("ProgramFiles"),
            Environment.GetEnvironmentVariable("LOCALAPPDATA"),
        };
        foreach (var rel in new[] { @"Microsoft\Edge\Application\msedge.exe", @"Google\Chrome\Application\chrome.exe" })
            foreach (var root in roots)
            {
                if (string.IsNullOrEmpty(root)) continue;
                string path = Path.Combine(root, rel);
                if (File.Exists(path)) return path;
            }
        return null;
    }

    static string Format(Reading r) =>
        $"CPU {Fmt(r.CpuTempC, "\u00B0C")} {Fmt(r.CpuClockMhz, " MHz")} {Fmt(r.CpuUtilPct, "%")} fan {Fmt(r.CpuFanRpm, " RPM")} | " +
        $"GPU {Fmt(r.GpuTempC, "\u00B0C")} {Fmt(r.GpuClockMhz, " MHz")} {Fmt(r.GpuUtilPct, "%")} " +
        $"{(r.GpuPowerMw == Reading.NA ? "n/a" : $"{r.GpuPowerMw / 1000.0:F0} W")} fan {Fmt(r.GpuFanRpm, " RPM")} | throttle: {r.GpuThrottle}";

    static string Fmt(int v, string unit) => v == Reading.NA ? "n/a" : v + unit;

    static string? Arg(string[] args, string name)
    {
        int i = Array.IndexOf(args, name);
        return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
    }

    sealed class Config
    {
        public Dictionary<string, string>? Games { get; set; }
        public Thresholds? Thresholds { get; set; }
    }

    /// <summary>pilot.json in the data folder (or next to the exe).</summary>
    static Config LoadConfig()
    {
        foreach (var path in new[] { Path.Combine(DataDir, "pilot.json"), Path.Combine(AppContext.BaseDirectory, "pilot.json") })
        {
            if (!File.Exists(path)) continue;
            try
            {
                return JsonSerializer.Deserialize<Config>(File.ReadAllText(path),
                    new JsonSerializerOptions { PropertyNameCaseInsensitive = true }) ?? new Config();
            }
            catch (Exception ex) { Console.WriteLine($"{path} ignored: {ex.Message}"); }
        }
        return new Config();
    }
}
