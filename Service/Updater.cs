using System.Diagnostics;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text.Json;
using G14Pilot.Control;

namespace G14Pilot.Service;

public sealed record UpdateStatus(string Current, string? Latest, string State, string Message, int Percent, bool AutoInstall, string Notes);

/// <summary>
/// Looks for a newer release on GitHub, downloads its installer, checks it, and runs it.
///  - Nothing is installed while a game is running.
///  - The file must come from this project's own releases page and match the SHA-256 GitHub lists for it, or it is deleted.
///  - When G14 Pilot runs as administrator the download goes into its own folder in Program Files, which ordinary programs can't write to,
///    so the file can't be swapped between the check and the launch.
/// </summary>
public sealed class Updater : IDisposable
{
    public const string Repo = "https://github.com/LewisBamf/g14-pilot";
    const string Feed = "https://api.github.com/repos/LewisBamf/g14-pilot/releases/latest";
    const string AssetName = "G14Pilot-Setup.exe";

    sealed class Config { public bool AutoInstall { get; set; } }
    sealed record Release(Version Version, string Url, string Sha256, long Size, string Notes);

    readonly HttpClient _http;
    readonly string _feed, _downloads, _cfgPath, _dir;
    readonly Func<bool> _gameRunning;
    readonly Action<string> _launch;
    readonly Action<string, string>? _think;
    readonly object _lock = new();
    readonly Config _cfg = new();
    Release? _found;
    string _state = "idle", _message = "";
    int _percent;
    Timer? _timer;

    public static Version Current { get; } = Trim(typeof(Updater).Assembly.GetName().Version ?? new Version(0, 0, 0));
    static Version Trim(Version v) => new(v.Major, v.Minor, Math.Max(0, v.Build));

    /// <param name="feed">Only the self-test passes this (a pretend GitHub on localhost), together with <paramref name="launch"/>.</param>
    public Updater(string dataDir, Func<bool> gameRunning, Action<string, string>? think, string? feed = null, Action<string>? launch = null)
    {
        _feed = feed ?? Feed;
        _downloads = feed is null ? Repo + "/releases/download/" : new Uri(new Uri(feed), "/").ToString();
        _gameRunning = gameRunning; _think = think; _launch = launch ?? Launch;
        _dir = Path.Combine(feed is null && ControlService.IsElevated() ? AppContext.BaseDirectory : dataDir, "update");
        _cfgPath = Path.Combine(dataDir, "update.json");
        try { if (File.Exists(_cfgPath)) _cfg = JsonSerializer.Deserialize<Config>(File.ReadAllText(_cfgPath), ControlConfig.Json) ?? new(); } catch { }
        _http = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("G14Pilot", Current.ToString()));
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        try { if (Directory.Exists(_dir)) Directory.Delete(_dir, true); } catch { }   // the last update's installer
    }

    /// <summary>First look a minute after start-up, then every 12 hours.</summary>
    public void StartSchedule() => _timer = new Timer(_ => _ = Background(), null, TimeSpan.FromMinutes(1), TimeSpan.FromHours(12));

    async Task Background()
    {
        if (_gameRunning()) return;
        await Check();
        if (_cfg.AutoInstall && Status().State == "available") await Install();
    }

    public void SetAutoInstall(bool on) { lock (_lock) { _cfg.AutoInstall = on; try { Disk.WriteAtomic(_cfgPath, JsonSerializer.Serialize(_cfg, ControlConfig.Json)); } catch { } } }

    void Set(string state, string message, int percent = 0) { lock (_lock) { _state = state; _message = message; _percent = percent; } }

    public UpdateStatus Status() { lock (_lock) return new(Current.ToString(), _found?.Version.ToString(), _state, _message, _percent, _cfg.AutoInstall, _found?.Notes ?? ""); }

    bool Busy { get { lock (_lock) return _state is "checking" or "downloading" or "installing"; } }

    public async Task Check()
    {
        if (Busy) return;
        Set("checking", "Looking for a new version\u2026");
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
            var found = Parse(await _http.GetStringAsync(_feed, cts.Token), _downloads);
            bool newer = found is not null && found.Version > Current;
            bool firstSeen;
            lock (_lock) { firstSeen = newer && _found?.Version != found!.Version; _found = newer ? found : null; }
            Set(newer ? "available" : "current", newer ? $"Version {found!.Version} is ready to install." : "You have the latest version.");
            if (firstSeen) _think?.Invoke("info", $"Version {found!.Version} of G14 Pilot is out. You can install it from the menu.");
        }
        catch (Exception ex) { Set("failed", "Couldn't reach GitHub to check for updates. " + (ex is TaskCanceledException ? "It took too long to answer." : ex.Message)); }
    }

    /// <summary>Reads GitHub's release description. Null if it has no usable installer: wrong name, no checksum, or a download address outside this project.</summary>
    static Release? Parse(string json, string downloads)
    {
        using var doc = JsonDocument.Parse(json);
        var r = doc.RootElement;
        if (!Version.TryParse((r.GetProperty("tag_name").GetString() ?? "").TrimStart('v'), out var v)) return null;
        string notes = r.TryGetProperty("body", out var b) && b.ValueKind == JsonValueKind.String ? b.GetString()! : "";
        foreach (var a in r.GetProperty("assets").EnumerateArray())
        {
            if (a.GetProperty("name").GetString() != AssetName) continue;
            string url = a.GetProperty("browser_download_url").GetString() ?? "";
            string digest = a.TryGetProperty("digest", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : "";
            if (!url.StartsWith(downloads, StringComparison.Ordinal) || !digest.StartsWith("sha256:") || digest.Length != 71) return null;
            return new Release(Trim(v), url, digest[7..], a.GetProperty("size").GetInt64(), notes.Length > 1500 ? notes[..1500] : notes);
        }
        return null;
    }

    public async Task Install()
    {
        Release? r;
        lock (_lock) r = _found;
        if (r is null || Busy) return;
        if (_gameRunning()) { Set("available", "It will install once you've closed your game."); return; }
        string file = Path.Combine(_dir, AssetName);
        try
        {
            Set("downloading", $"Downloading version {r.Version}\u2026");
            Directory.CreateDirectory(_dir);
            using (var res = await _http.GetAsync(r.Url, HttpCompletionOption.ResponseHeadersRead))
            {
                res.EnsureSuccessStatusCode();
                await using var from = await res.Content.ReadAsStreamAsync();
                await using var to = File.Create(file);
                var buf = new byte[1 << 16];
                long done = 0;
                for (int n; (n = await from.ReadAsync(buf)) > 0;)
                {
                    done += n;
                    if (done > r.Size) throw new InvalidDataException("The download was bigger than it should be.");
                    await to.WriteAsync(buf.AsMemory(0, n));
                    Set("downloading", $"Downloading version {r.Version}\u2026", (int)(done * 100 / Math.Max(1, r.Size)));
                }
            }
            await using (var f = File.OpenRead(file))
                if (!Convert.ToHexString(await SHA256.HashDataAsync(f)).Equals(r.Sha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("The download didn't match GitHub's checksum, so it was deleted.");
            if (_gameRunning()) { Set("available", "A game started, so the update is waiting until you close it."); return; }
            Set("installing", $"Installing version {r.Version}. G14 Pilot restarts by itself.", 100);
            _launch(file);
            _ = Task.Delay(TimeSpan.FromMinutes(3)).ContinueWith(_ => { if (Status().State == "installing") Set("failed", "The installer didn't finish. Try again, or download it from GitHub."); });
        }
        catch (Exception ex)
        {
            try { File.Delete(file); } catch { }
            Set("failed", "The update didn't install. " + ex.Message);
        }
    }

    /// <summary>The installer closes this copy (which puts every setting back first), replaces it, and starts the new one.</summary>
    static void Launch(string file) =>
        Process.Start(new ProcessStartInfo(file, "/SILENT /SUPPRESSMSGBOXES /NORESTART") { UseShellExecute = true });

    public void Dispose() { _timer?.Dispose(); _http.Dispose(); }
}
