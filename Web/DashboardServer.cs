using System.Net;
using System.Reflection;
using System.Text;
using System.Text.Json;
using G14Pilot.Service;

namespace G14Pilot.Web;

/// <summary>
/// Local-only dashboard (http://localhost:PORT). No external network, no CDN.
/// Writes (POST/DELETE) require an X-Pilot header, which other websites can't send cross-origin.
/// </summary>
public sealed class DashboardServer : IDisposable
{
    static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>The dashboard, put together once from the page, style and script built into the exe.</summary>
    static readonly Lazy<byte[]> Page = new(() => Encoding.UTF8.GetBytes(
        Asset("index.html").Replace("{{VERSION}}", Updater.Current.ToString()).Replace("{{CSS}}", Asset("app.css")).Replace("{{JS}}", Asset("app.js"))));

    static string Asset(string name)
    {
        using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name) ?? throw new InvalidOperationException(name + " missing from build");
        using var r = new StreamReader(s, Encoding.UTF8);
        return r.ReadToEnd();
    }

    readonly HttpListener _listener;
    readonly PilotService _service;
    readonly SessionStore _store;
    readonly Action _quit;

    public int Port { get; }
    public string Url => $"http://localhost:{Port}/";

    public DashboardServer(PilotService service, SessionStore store, Action quit, int firstPort = 5114)
    {
        _service = service; _store = store; _quit = quit;

        for (int p = firstPort; p < firstPort + 10; p++)
        {
            var l = new HttpListener();
            l.Prefixes.Add($"http://localhost:{p}/");
            try { l.Start(); _listener = l; Port = p; return; }
            catch (HttpListenerException) { l.Close(); }
        }
        throw new InvalidOperationException($"No free port between {firstPort} and {firstPort + 9}.");
    }

    public void Start() => Task.Run(AcceptLoop);

    object FansPayload()
    {
        var f = _service.Fans;
        if (f is null) return new { available = false };
        return new
        {
            status = f.Status(DateTime.Now, _service.ActiveId is not null),
            config = f.Config,
            floor = Fans.FanSafety.FloorLine.Select(x => new[] { x.T, x.Pct }),
            defaults = new { silent = Fans.Defaults.Silent, normal = Fans.Defaults.Normal, gaming = Fans.Defaults.Gaming },
            limits = new { minTemp = Fans.FanSafety.MinTemp, maxLastTemp = Fans.FanSafety.MaxLastTemp, minGap = Fans.FanSafety.MinGap },
        };
    }

    async Task AcceptLoop()
    {
        while (_listener.IsListening)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { break; }
            _ = Task.Run(() => Handle(ctx));
        }
    }

    void Handle(HttpListenerContext ctx)
    {
        try
        {
            var req = ctx.Request;
            string method = req.HttpMethod;
            string[] seg = req.Url!.AbsolutePath.Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);

            if (method != "GET" && req.Headers["X-Pilot"] is null)
            {
                Send(ctx, 403, "text/plain", "Missing X-Pilot header");
                return;
            }

            // static page
            if (seg.Length == 0)
            {
                Send(ctx, 200, "text/html; charset=utf-8", Page.Value);
                return;
            }

            if (seg[0] != "api") { Send(ctx, 404, "text/plain", "Not found"); return; }

            switch ((method, seg.Length > 1 ? seg[1] : ""))
            {
                case ("GET", "live"):
                    int window = int.TryParse(req.QueryString["window"], out var w) ? w : 300;
                    SendJson(ctx, _service.Snapshot(window, req.QueryString["lite"] == "1"));
                    return;

                case ("GET", "profiles"):
                {
                    var set = _service.Control.Profiles;
                    var st = _service.Control.Status();
                    var known = _service.Detector.Known();
                    var labels = known.Values.Concat(set.Games.Keys).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(x => x).ToList();
                    SendJson(ctx, new
                    {
                        defaults = new { st.Config.TargetC, st.Config.MinW, st.Config.NormalW, st.Config.CoOffset, st.Config.TempLimitC },
                        supportsCo = st.SupportsCo, supportsTemp = st.SupportsTemp, effective = st.Effective,
                        games = labels.Select(l => new
                        {
                            label = l,
                            processes = known.Where(k => k.Value.Equals(l, StringComparison.OrdinalIgnoreCase)).Select(k => k.Key).ToList(),
                            profile = set.Games.TryGetValue(l, out var p) ? p : null,
                            catalogNote = Games.GameCatalog.ByLabel(l)?.Note,
                            inCatalog = Games.GameCatalog.ByLabel(l) is not null,
                            effective = _service.Control.ResolveProfile(l),
                        }),
                    });
                    return;
                }

                case ("POST", "profiles") when seg.Length == 3:
                {
                    var profile = Read<Control.GameProfile>(req, Control.ControlConfig.Json);
                    if (profile is null || !SessionStore.ValidId(seg[2])) { Send(ctx, 400, "text/plain", "Bad profile"); return; }
                    _service.Control.SaveProfile(seg[2], profile);
                    SendJson(ctx, new { ok = true, effective = _service.Control.ResolveProfile(seg[2]) });
                    return;
                }

                case ("GET", "learned"):
                    SendJson(ctx, _service.Control.Learned().Games.Select(kv => new
                    {
                        game = kv.Key,
                        splW = kv.Value.SplW, co = kv.Value.Co, coCeiling = kv.Value.CoCeiling,
                        sessions = kv.Value.Sessions, goodSessions = kv.Value.GoodSessions, cleanAtCo = kv.Value.CleanAtCo,
                        crashes = kv.Value.Crashes, safeMode = kv.Value.SafeMode, disabled = kv.Value.Disabled,
                        note = kv.Value.Note, lastPlayed = kv.Value.LastPlayed,
                        observedKind = kv.Value.ObservedKind, avgCpuUtil = kv.Value.AvgCpuUtil, avgGpuUtil = kv.Value.AvgGpuUtil,
                        p90CpuC = kv.Value.P90CpuC, p90GpuC = kv.Value.P90GpuC,
                    }).OrderBy(x => x.game));
                    return;

                case ("DELETE", "learned") when seg.Length == 3 && SessionStore.ValidId(seg[2]):
                    _service.Control.ResetLearned(seg[2]);
                    SendJson(ctx, new { ok = true });
                    return;

                case ("DELETE", "profiles") when seg.Length == 3 && SessionStore.ValidId(seg[2]):
                    _service.Control.DeleteProfile(seg[2]);
                    SendJson(ctx, new { ok = true });
                    return;

                case ("GET", "processes"):
                {
                    // Programs with a window right now, so you can pick the game instead of typing its name.
                    string[] shell = { "explorer", "ApplicationFrameHost", "SystemSettings", "TextInputHost", "ShellExperienceHost", "SearchHost", "StartMenuExperienceHost", "dwm", "G14Pilot", "msedge", "chrome", "firefox", "Spotify", "Taskmgr", "cmd", "powershell", "WindowsTerminal" };
                    var list = new List<object>();
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var p in System.Diagnostics.Process.GetProcesses())
                    {
                        try
                        {
                            if (p.MainWindowHandle == IntPtr.Zero || string.IsNullOrWhiteSpace(p.MainWindowTitle)) continue;
                            if (shell.Contains(p.ProcessName, StringComparer.OrdinalIgnoreCase) || !seen.Add(p.ProcessName)) continue;
                            var known = Games.GameCatalog.ByProcessName(p.ProcessName);
                            list.Add(new { process = p.ProcessName, title = p.MainWindowTitle, known = known?.Label });
                        }
                        catch { }
                        finally { p.Dispose(); }
                    }
                    SendJson(ctx, list.OrderBy(x => ((dynamic)x).process.ToString()));
                    return;
                }

                case ("GET", "fans"):
                    SendJson(ctx, FansPayload());
                    return;

                case ("POST", "fans") when seg.Length == 3 && seg[2] == "mode":
                {
                    string mode = Text(req, "mode");
                    if (_service.Fans is null || !Fans.FanConfig.Modes.Contains(mode)) { SendJson(ctx, new { ok = false, error = "Unknown fan mode." }); return; }
                    _service.Fans.SetMode(mode, DateTime.Now);
                    SendJson(ctx, new { ok = true, fans = FansPayload() });
                    return;
                }

                case ("POST", "fans") when seg.Length == 2:
                {
                    var cfg = Read<Fans.FanConfig>(req, Fans.FanConfig.Json);
                    if (cfg is null || _service.Fans is null) { SendJson(ctx, new { ok = false, error = "Couldn't read those settings." }); return; }
                    var changes = _service.Fans.Update(cfg, DateTime.Now);
                    SendJson(ctx, new { ok = true, changes, fans = FansPayload() });
                    return;
                }

                case ("POST", "fans") when seg.Length == 3 && seg[2] == "reset-presets":
                    _service.Fans?.ResetPresets(DateTime.Now);
                    SendJson(ctx, new { ok = true, fans = FansPayload() });
                    return;

                case ("POST", "fans") when seg.Length == 3 && seg[2] == "clear-trip":
                    _service.Fans?.ClearTrip();
                    SendJson(ctx, new { ok = true, fans = FansPayload() });
                    return;

                case ("POST", "fps"):
                {
                    bool? on = Flag(req);
                    if (_service.Fps is null || on is null) { SendJson(ctx, new { ok = false, error = "Couldn't read that." }); return; }
                    _service.Fps.SetEnabled(on.Value);
                    SendJson(ctx, new { ok = true });
                    return;
                }

                case ("POST", "gpu") when seg.Length == 2:
                    if (_service.Gpu is null || Flag(req) is not { } gpuOn) { SendJson(ctx, new { ok = false, error = "Couldn't read that." }); return; }
                    _service.Gpu.SetEnabled(gpuOn);
                    SendJson(ctx, new { ok = true });
                    return;

                case ("POST", "gpu") when seg.Length == 3 && seg[2] == "reset":
                    _service.Gpu?.Reset(Text(req, "game"));
                    SendJson(ctx, new { ok = true });
                    return;

                case ("POST", "battery"):
                    if (_service.Battery is null || Flag(req) is not { } batOn) { SendJson(ctx, new { ok = false, error = "Couldn't read that." }); return; }
                    _service.Battery.SetEnabled(batOn);
                    SendJson(ctx, new { ok = true });
                    return;

                case ("POST", "stock"):
                {
                    var (ok, message) = seg.Length == 3 && seg[2] == "undo" ? _service.LeaveStock() : _service.BackToStock();
                    SendJson(ctx, new { ok, message });
                    return;
                }

                case ("POST", "crash"):
                    _service.Crash?.Dismiss();
                    SendJson(ctx, new { ok = true });
                    return;

                case ("GET", "reports"):
                    SendJson(ctx, _service.Reports());
                    return;

                case ("POST", "reports"):
                    _service.DismissReport();
                    SendJson(ctx, new { ok = true });
                    return;

                case ("GET", "update"):
                    SendJson(ctx, (object?)_service.Updates?.Status() ?? new { state = "off", current = Updater.Current.ToString() });
                    return;

                case ("POST", "update") when seg.Length == 3 && _service.Updates is { } up:
                    if (seg[2] == "check") up.Check().Wait(TimeSpan.FromSeconds(25));
                    else if (seg[2] == "install") _ = Task.Run(up.Install);
                    else if (seg[2] == "auto" && Flag(req) is { } auto) up.SetAutoInstall(auto);
                    SendJson(ctx, up.Status());
                    return;

                case ("POST", "diagnostics"):
                {
                    try
                    {
                        var live = JsonSerializer.Serialize(_service.Snapshot(300), Json);
                        var file = Diagnosis.Bundle.Create(Program.DataDir, live);
                        if (OperatingSystem.IsWindows()) { try { System.Diagnostics.Process.Start("explorer.exe", $"/select,\"{file}\""); } catch { } }
                        SendJson(ctx, new { ok = true, file });
                    }
                    catch (Exception ex) { SendJson(ctx, new { ok = false, error = ex.Message }); }
                    return;
                }

                case ("GET", "vanguard"):
                    SendJson(ctx, Control.VanguardCheck.Run());
                    return;

                case ("GET", "clock"):
                    SendJson(ctx, (object?)_service.Clock?.Status() ?? new { available = false });
                    return;

                case ("POST", "clock") when seg.Length == 2:
                {
                    bool? on = Flag(req);
                    if (_service.Clock is null || on is null) { SendJson(ctx, new { ok = false, error = "Couldn't read that." }); return; }
                    _service.Clock.SetEnabled(on.Value);
                    SendJson(ctx, new { ok = true, clock = _service.Clock.Status() });
                    return;
                }

                case ("POST", "clock") when seg.Length == 3 && seg[2] == "reset":
                {
                    string game = Text(req, "game");
                    if (_service.Clock is null) { SendJson(ctx, new { ok = false, error = "Clock management isn't available." }); return; }
                    if (game.Length == 0) _service.Clock.ResetAll(); else _service.Clock.ResetGame(game);
                    SendJson(ctx, new { ok = true, clock = _service.Clock.Status() });
                    return;
                }

                case ("GET", "insights"):
                    SendJson(ctx, new
                    {
                        current = (_service.Insights?.Current() ?? new()),
                        sessionsRecorded = _service.Insights?.History.Count ?? 0,
                        history = _service.Insights?.History ?? (IReadOnlyList<Service.SessionRecord>)Array.Empty<Service.SessionRecord>(),
                    });
                    return;

                case ("POST", "insights") when seg.Length == 3 && seg[2] == "clear":
                    _service.Insights?.ClearHistory();
                    SendJson(ctx, new { ok = true });
                    return;

                case ("GET", "optimiser") when seg.Length == 2:
                    SendJson(ctx, (object?)_service.Sonos?.Status() ?? new { });
                    return;

                case ("POST", "optimiser") when seg.Length == 2:
                {
                    var cfg = Read<Optimiser.OptimiserConfig>(req, Control.ControlConfig.Json);
                    if (cfg is null || _service.Sonos is null) { SendJson(ctx, new { ok = false, error = "Couldn't read those settings." }); return; }
                    _service.Sonos.Update(cfg);
                    SendJson(ctx, new { ok = true, status = _service.Sonos.Status() });
                    return;
                }

                case ("GET", "optimiser") when seg.Length == 3 && seg[2] == "scan":
                    SendJson(ctx, _service.Sonos?.Scan() ?? new List<Optimiser.ScanItem>());
                    return;

                case ("POST", "optimiser") when seg.Length == 3 && seg[2] == "gamebar":
                {
                    if (_service.Sonos is null) { SendJson(ctx, new { ok = false, message = "Not available." }); return; }
                    var (ok, message) = _service.Sonos.SetGameBarOff(req.QueryString["off"] == "1");
                    SendJson(ctx, new { ok, message, status = _service.Sonos.Status() });
                    return;
                }

                case ("POST", "games"):
                {
                    var json = Body(req);
                    using var doc = JsonDocument.Parse(json);
                    string proc = (doc.RootElement.GetProperty("process").GetString() ?? "").Trim();
                    if (proc.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) proc = proc[..^4];
                    string wanted = doc.RootElement.TryGetProperty("label", out var lab) ? lab.GetString() ?? "" : "";
                    string label = Logging.SessionLogger.Safe(string.IsNullOrWhiteSpace(wanted) ? Games.GameCatalog.GuessLabel(proc) : wanted);
                    if (proc.Length == 0 || proc.Length > 80 || proc.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is '_' or '-' or '.' or ' ')))
                    { SendJson(ctx, new { ok = false, error = "Use the game's process name, e.g. cs2 (as shown in Task Manager, without .exe)." }); return; }
                    _service.AddGame(proc, label);
                    SendJson(ctx, new { ok = true, label });
                    return;
                }

                case ("GET", "control"):
                    SendJson(ctx, _service.Control.Status());
                    return;

                case ("POST", "control") when seg.Length == 2:
                {
                    var cfg = Read<Control.ControlConfig>(req, Control.ControlConfig.Json);
                    if (cfg is null) { SendJson(ctx, new { ok = false, error = "Couldn't read those settings." }); return; }
                    var (ok, error) = _service.Control.Update(cfg);
                    SendJson(ctx, new { ok, error, status = _service.Control.Status() });
                    return;
                }

                case ("POST", "control") when seg.Length == 3 && seg[2] == "selftest":
                {
                    var result = _service.Control.SelfTest(sessionActive: _service.ActiveId is not null);
                    SendJson(ctx, new { ok = result.Ok, message = result.Message, status = _service.Control.Status() });
                    return;
                }

                case ("POST", "control") when seg.Length == 3 && seg[2] == "restore":
                {
                    var (ok, message) = _service.Control.KillSwitch();
                    SendJson(ctx, new { ok, message, status = _service.Control.Status() });
                    return;
                }

                case ("GET", "settings"):
                    SendJson(ctx, _service.SettingsSnapshot());
                    return;

                case ("GET", "sessions"):
                    SendJson(ctx, new { active = _service.ActiveId, sessions = _store.List() });
                    return;

                case ("GET", "session") when seg.Length == 3:
                    var detail = _store.Load(seg[2]);
                    if (detail is null) Send(ctx, 404, "text/plain", "No such session");
                    else SendJson(ctx, detail);
                    return;

                case ("POST", "session") when seg.Length == 4 && seg[3] == "note":
                    var body = Body(req);
                    SendJson(ctx, new { ok = _store.SetNote(seg[2], body.Length > 2000 ? body[..2000] : body) });
                    return;

                case ("DELETE", "session") when seg.Length == 3:
                    if (seg[2] == _service.ActiveId) { Send(ctx, 409, "text/plain", "Stop monitoring first"); return; }
                    SendJson(ctx, new { ok = _store.Delete(seg[2]) });
                    return;

                case ("POST", "monitor") when seg.Length == 3 && seg[2] == "start":
                    _service.StartManual(req.QueryString["label"] ?? "Manual");
                    SendJson(ctx, new { ok = true });
                    return;

                case ("POST", "monitor") when seg.Length == 3 && seg[2] == "stop":
                    _service.StopMonitoring();
                    SendJson(ctx, new { ok = true });
                    return;

                case ("POST", "demo"):
                    SendJson(ctx, new { id = _service.GenerateDemo() });
                    return;

                case ("POST", "quit"):
                    SendJson(ctx, new { ok = true });
                    Task.Run(() => { Thread.Sleep(200); _quit(); });
                    return;
            }

            Send(ctx, 404, "text/plain", "Not found");
        }
        catch (Exception ex)
        {
            try { Send(ctx, 500, "text/plain", ex.Message); } catch { }
        }
    }

    // reading requests
    static string Body(HttpListenerRequest req) { using var r = new StreamReader(req.InputStream, Encoding.UTF8); return r.ReadToEnd(); }
    static T? Read<T>(HttpListenerRequest req, JsonSerializerOptions o) where T : class { try { return JsonSerializer.Deserialize<T>(Body(req), o); } catch { return null; } }
    /// <summary>The "enabled" switch in a posted body, or null if it isn't there.</summary>
    static bool? Flag(HttpListenerRequest req)
    {
        try { using var d = JsonDocument.Parse(Body(req)); return d.RootElement.TryGetProperty("enabled", out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null; }
        catch { return null; }
    }
    static string Text(HttpListenerRequest req, string name)
    {
        try { using var d = JsonDocument.Parse(Body(req)); return d.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : ""; }
        catch { return ""; }
    }

    static void SendJson(HttpListenerContext ctx, object value) =>
        Send(ctx, 200, "application/json", JsonSerializer.SerializeToUtf8Bytes(value, Json));

    static void Send(HttpListenerContext ctx, int status, string type, string text) =>
        Send(ctx, status, type, Encoding.UTF8.GetBytes(text));

    static void Send(HttpListenerContext ctx, int status, string type, byte[] bytes)
    {
        var res = ctx.Response;
        res.StatusCode = status;
        res.ContentType = type;
        res.Headers["Cache-Control"] = "no-store";
        res.ContentLength64 = bytes.Length;
        res.OutputStream.Write(bytes, 0, bytes.Length);
        res.OutputStream.Close();
    }

    public void Dispose()
    {
        try { _listener.Stop(); _listener.Close(); } catch { }
    }
}
