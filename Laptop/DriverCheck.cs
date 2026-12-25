using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using G14Pilot.Control;

namespace G14Pilot.Laptop;

/// <summary>State: new, ok (up to date), unknown (can't tell what's installed).</summary>
public sealed record DriverItem(string Kind, string Category, string Title, string Version, string Installed, string Date, string Url, string State);
public sealed class DriverResult { public DateTime Checked { get; set; } public List<DriverItem> Items { get; set; } = new(); public string Error { get; set; } = ""; }

/// <summary>One installed driver. Extension = matched by an add-on package rather than the device itself.</summary>
public sealed record LocalDriver(string MatchId, string Version, bool Extension, string Entry);

public interface ILocalDrivers
{
    List<LocalDriver> Installed();
    /// <summary>Newest version on this PC for each hardware id, including drivers that are present but not in use.</summary>
    Dictionary<string, string> Staged(IReadOnlySet<string> ids);
    /// <summary>Firmware version by the start of its name, for the separate firmware downloads.</summary>
    string? Firmware(string key);
}

/// <summary>
/// Compares ASUS's own download list for this model with what's installed. It only looks and links: nothing is downloaded or installed here.
/// The matching rules are G-Helper's (GPL-3.0).
/// </summary>
public sealed class DriverCheck
{
    static readonly string[] Skip = { "MyASUS", "ASUS Smart Display Control", "Aura Wallpaper", "Virtual Pet", "Virtual Pet- Ultimate Edition", "Virtual Assistant" };
    sealed record Offer(string Category, string Title, string Version, string Url, string Date, string[] Ids);

    readonly ILocalDrivers _local;
    readonly string _path, _model, _bios;
    readonly Func<string, Task<string>> _get;
    readonly object _lock = new();
    DriverResult? _last;
    bool _busy;

    public DriverCheck(ILocalDrivers local, string dataDir, string model, string bios, Func<string, Task<string>>? get = null)
    {
        _local = local; _model = model; _bios = bios; _get = get ?? Download;
        _path = Path.Combine(dataDir, "drivers.json");
        try { if (File.Exists(_path)) _last = JsonSerializer.Deserialize<DriverResult>(File.ReadAllText(_path), ControlConfig.Json); } catch { }
    }

    public DriverResult? Last { get { lock (_lock) return _last; } }
    public bool Busy { get { lock (_lock) return _busy; } }
    public string Model => _model;
    public string Bios => _bios;

    static async Task<string> Download(string url)
    {
        using var http = new HttpClient(new HttpClientHandler { AutomaticDecompression = DecompressionMethods.All }) { Timeout = TimeSpan.FromSeconds(25) };
        http.DefaultRequestHeaders.Add("User-Agent", "G14Pilot");
        return await http.GetStringAsync(url);
    }

    public async Task<DriverResult> Run()
    {
        lock (_lock) { if (_busy) return _last ?? new(); _busy = true; }
        var res = new DriverResult { Checked = DateTime.Now };
        try
        {
            if (!Regex.IsMatch(_model, "^[A-Za-z0-9-]{3,20}$")) throw new InvalidOperationException("This laptop’s model name couldn’t be read.");
            string q = $"?website=global&model={_model}&cpu={_model}";
            var bios = await Fetch($"https://rog.asus.com/support/webapi/product/GetPDBIOS{q}&systemCode=rog");
            var drivers = await Fetch($"https://rog.asus.com/support/webapi/product/GetPDDrivers{q}&osid=52&systemCode=rog");
            if (bios.Count + drivers.Count == 0) throw new InvalidOperationException($"ASUS’s site has no downloads listed for {_model}.");
            res.Items = MatchBios(bios).Concat(MatchDrivers(drivers)).ToList();
        }
        catch (Exception e)
        {
            res.Error = e is InvalidOperationException ? e.Message : e is HttpRequestException or TaskCanceledException ? "ASUS’s site couldn’t be reached. Check the internet connection and try again." : "ASUS’s download list couldn’t be read. It may have changed.";
            res.Items = Last?.Items ?? new();
        }
        lock (_lock)
        {
            _busy = false; _last = res;
            if (res.Error == "") try { Disk.WriteAtomic(_path, JsonSerializer.Serialize(res, ControlConfig.Json)); } catch { }
        }
        return res;
    }

    async Task<List<Offer>> Fetch(string url)
    {
        var list = Parse(await _get(url));
        return list.Count > 0 ? list : Parse(await _get(url + "&tag=" + Random.Shared.Next(10, 99)));    // the site sometimes answers with nothing the first time
    }

    static List<Offer> Parse(string json)
    {
        var res = new List<Offer>();
        using var d = JsonDocument.Parse(json);
        if (!d.RootElement.TryGetProperty("Result", out var r) || r.ValueKind != JsonValueKind.Object || !r.TryGetProperty("Obj", out var groups) || groups.ValueKind != JsonValueKind.Array) return res;
        static string S(JsonElement e, string n) => e.TryGetProperty(n, out var v) ? v.ToString().Trim() : "";
        foreach (var g in groups.EnumerateArray())
        {
            if (!g.TryGetProperty("Files", out var files) || files.ValueKind != JsonValueKind.Array) continue;
            string before = "";
            foreach (var f in files.EnumerateArray())          // newest first; repeats of a title are older versions
            {
                string title = S(f, "Title"), version = S(f, "Version").Replace("V", "");
                if (title.Contains("Realtek LAN")) title += " " + Major(version);
                if (title != before && !Skip.Contains(title) && !title.Contains("Armoury Crate"))
                {
                    string url = f.TryGetProperty("DownloadUrl", out var u) && u.ValueKind == JsonValueKind.Object ? S(u, "Global") : "";
                    var ids = f.TryGetProperty("HardwareInfoList", out var h) && h.ValueKind == JsonValueKind.Array ? h.EnumerateArray().Select(x => Clean(S(x, "hardwareid"))).Where(x => x.Length > 3).ToArray() : Array.Empty<string>();
                    res.Add(new(S(g, "Name"), title, version, SafeUrl(url), S(f, "ReleaseDate"), ids));
                }
                before = title;
            }
        }
        return res;
    }

    /// <summary>Only links to ASUS's own servers are ever shown.</summary>
    public static string SafeUrl(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var u) && u.Scheme == "https" && (u.Host == "asus.com" || u.Host.EndsWith(".asus.com", StringComparison.OrdinalIgnoreCase)) ? u.AbsoluteUri : "";

    static string Clean(string id) { int i = id.IndexOf("&REV_", StringComparison.OrdinalIgnoreCase); return i < 0 ? id : id[..i]; }
    static int Major(string v) => Version.TryParse(v, out var x) ? x.Major : -1;
    static string? Newest(IEnumerable<string> v) => v.Where(x => Version.TryParse(x, out _)).OrderByDescending(Version.Parse).FirstOrDefault();

    IEnumerable<DriverItem> MatchBios(List<Offer> offers) => offers.Select(o =>
    {
        bool fw = o.Title.Contains("Firmware", StringComparison.OrdinalIgnoreCase);
        string have = (fw ? _local.Firmware(o.Title.Split('_', ' ')[0]) : _bios) ?? "";
        string state = int.TryParse(o.Version, out var a) && int.TryParse(have, out var b) ? (a > b ? "new" : "ok") : "unknown";
        return new DriverItem("bios", o.Category, o.Title, o.Version, have, o.Date, o.Url, state);
    });

    List<DriverItem> MatchDrivers(List<Offer> offers)
    {
        var local = _local.Installed();
        var have = offers.Select(o => InstalledFor(local, o)).ToArray();
        var hidden = NotFitted(offers, local, have);
        var ask = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (int i = 0; i < offers.Count; i++) if (!hidden.Contains(i) && (have[i] is null || Major(have[i]!) != Major(offers[i].Version))) ask.UnionWith(offers[i].Ids);
        var staged = ask.Count > 0 ? _local.Staged(ask) : new();
        var res = new List<DriverItem>();
        for (int i = 0; i < offers.Count; i++)
        {
            if (hidden.Contains(i)) continue;
            var o = offers[i];
            string? v = have[i];
            if (v is null || Major(v) != Major(o.Version)) v = Newest(o.Ids.Where(staged.ContainsKey).Select(h => staged[h]).Where(x => Major(x) == Major(o.Version))) ?? v;
            string state = Version.TryParse(o.Version, out var offered) && Version.TryParse(v, out var mine) ? (offered > mine ? "new" : "ok") : "unknown";
            res.Add(new("driver", o.Category, o.Title, o.Version, v ?? "", o.Date, o.Url, state));
        }
        return res;
    }

    static string? InstalledFor(List<LocalDriver> local, Offer o)
    {
        int major = Major(o.Version);
        if (o.Ids.Length > 0)
        {
            var hit = local.Where(d => o.Ids.Any(id => d.MatchId.Contains(id, StringComparison.OrdinalIgnoreCase))).ToList();
            var pool = hit.Where(d => Major(d.Version) == major).ToList();
            if (pool.Count == 0) pool = hit.Where(d => !d.Extension || Major(d.Version) > major).ToList();
            if (pool.Count == 0) pool = hit;
            return Newest(pool.Select(d => d.Version));
        }
        string key = o.Title.Split(' ')[0];
        return key.Length < 3 ? null : Newest(local.Where(d => d.Extension && Major(d.Version) == major && d.Entry.Contains(key, StringComparison.OrdinalIgnoreCase)).Select(d => d.Version));
    }

    /// <summary>ASUS lists a driver for every Wi-Fi card it ever fitted to a model. Hides the ones for cards this laptop doesn't have.</summary>
    static HashSet<int> NotFitted(List<Offer> offers, List<LocalDriver> local, string?[] have)
    {
        var hide = new HashSet<int>();
        foreach (var keys in new[] { new[] { "Bluetooth" }, new[] { "WLAN", "Wireless LAN", "Wi-Fi", "WiFi" }, new[] { "Realtek LAN" }, new[] { "Card Reader", "CardReader" } })
        {
            bool Is(string s) => keys.Any(k => s.Contains(k, StringComparison.OrdinalIgnoreCase));
            var group = Enumerable.Range(0, offers.Count).Where(n => offers[n].Ids.Length > 0 && Is(offers[n].Title)).ToList();
            if (!group.Any(n => have[n] is not null) && !local.Any(d => !d.Extension && Is(d.Entry))) continue;
            bool exact = group.Any(n => have[n] is not null && Major(offers[n].Version) == Major(have[n]!));
            foreach (int n in group) if (have[n] is null || (exact && Major(offers[n].Version) != Major(have[n]!))) hide.Add(n);
        }
        return hide;
    }
}

/// <summary>Installed driver versions, from Windows' device manager data (read only).</summary>
public sealed class WindowsDrivers : ILocalDrivers
{
    static readonly Guid Dev = new("a45c254e-df1c-4efd-8020-67d146a850e0"), Drv = new("a8b865dd-2e3d-4094-ad97-e593a70c75d6"), Ext = new("540b947e-8b40-45bc-a8a2-6a0b894cbda2");

    public List<LocalDriver> Installed()
    {
        var list = new List<LocalDriver>();
        foreach (var id in Present())
        {
            if (CM_Locate_DevNodeW(out uint dev, id, 0) != 0) continue;
            if (One(dev, Drv, 3) is { } version)
            {
                string name = One(dev, Dev, 2) ?? "";
                foreach (var hw in Many(dev, Dev, 3)) list.Add(new(hw, version, false, name));
            }
            foreach (var entry in Many(dev, Ext, 15))          // inf:match,section,date,version
            {
                int colon = entry.IndexOf(':');
                if (colon < 0) continue;
                var p = entry[(colon + 1)..].Split(',');
                if (p.Length >= 2 && Version.TryParse(p[^1], out _)) list.Add(new(p[0], p[^1], true, entry));
            }
        }
        try
        {
            using var asus = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SOFTWARE\ASUS");
            foreach (var n in asus?.GetSubKeyNames() ?? Array.Empty<string>())
            {
                using var k = asus!.OpenSubKey(n);
                if (k?.GetValue("DisplayVersion") is string v && Version.TryParse(v, out _)) list.Add(new("", v, true, n));
            }
        }
        catch { }
        return list;
    }

    public Dictionary<string, string> Staged(IReadOnlySet<string> ids)
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        string[] files;
        try { files = Directory.GetFiles(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "INF"), "oem*.inf"); } catch { return map; }
        foreach (var f in files)
        {
            try
            {
                if (new FileInfo(f).Length > 2 << 20) continue;
                string text = File.ReadAllText(f);
                var hit = ids.Where(id => text.Contains(id, StringComparison.OrdinalIgnoreCase)).ToList();
                string v = hit.Count == 0 ? "" : Regex.Match(text, @"DriverVer\s*=[^,\r\n]*,\s*([0-9][0-9.]*)").Groups[1].Value;
                if (!Version.TryParse(v, out var ver)) continue;
                foreach (var id in hit) if (!map.TryGetValue(id, out var cur) || ver > Version.Parse(cur)) map[id] = v;
            }
            catch { }
        }
        return map;
    }

    public string? Firmware(string key)
    {
        if (key.Length < 2) return null;
        foreach (var id in Present())
        {
            if (!id.StartsWith(@"UEFI\RES", StringComparison.OrdinalIgnoreCase) || CM_Locate_DevNodeW(out uint dev, id, 0) != 0) continue;
            if (One(dev, Dev, 2)?.Contains(key, StringComparison.OrdinalIgnoreCase) != true || One(dev, Drv, 9) == "Microsoft") continue;
            return One(dev, Drv, 3)?.Split('.')[^1];
        }
        return null;
    }

    static string[] Present()
    {
        if (CM_Get_Device_ID_List_SizeW(out uint len, null, 0x100) != 0 || len == 0) return Array.Empty<string>();
        var b = new char[len];
        return CM_Get_Device_ID_ListW(null, b, len, 0x100) == 0 ? new string(b).Split('\0', StringSplitOptions.RemoveEmptyEntries) : Array.Empty<string>();
    }
    static string? Raw(uint dev, Guid group, uint id)
    {
        var key = new Key { Group = group, Id = id };
        var b = new byte[2048]; uint size = 2048;
        int rc = CM_Get_DevNode_PropertyW(dev, in key, out _, b, ref size, 0);
        if (rc == 0x1A) { b = new byte[size]; rc = CM_Get_DevNode_PropertyW(dev, in key, out _, b, ref size, 0); }
        return rc != 0 || size == 0 ? null : Encoding.Unicode.GetString(b, 0, (int)size);
    }
    static string? One(uint dev, Guid g, uint id) => Raw(dev, g, id)?.TrimEnd('\0');
    static string[] Many(uint dev, Guid g, uint id) => Raw(dev, g, id)?.Split('\0', StringSplitOptions.RemoveEmptyEntries) ?? Array.Empty<string>();

    [StructLayout(LayoutKind.Sequential)] struct Key { public Guid Group; public uint Id; }
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_ID_List_SizeW(out uint len, string? filter, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Get_Device_ID_ListW(string? filter, char[] buffer, uint len, uint flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)] static extern int CM_Locate_DevNodeW(out uint dev, string id, uint flags);
    [DllImport("cfgmgr32.dll")] static extern int CM_Get_DevNode_PropertyW(uint dev, in Key key, out uint type, byte[] buffer, ref uint size, uint flags);
}

public sealed class SimulatedDrivers : ILocalDrivers
{
    public List<LocalDriver> List = new()
    {
        new(@"PCI\VEN_10DE&DEV_2520&SUBSYS_12", "31.0.15.3742", false, "NVIDIA GeForce RTX 3060 Laptop GPU"), new(@"PCI\VEN_1002&DEV_1638&SUBSYS_16", "31.0.14051.5006", false, "AMD Radeon(TM) Graphics"),
        new(@"PCI\VEN_8086&DEV_2723", "22.200.0.6", false, "Intel(R) Wi-Fi 6 AX200"), new(@"HDAUDIO\FUNC_01&VEN_10EC&DEV_0289", "6.0.9279.1", false, "Realtek(R) Audio"),
    };
    public Dictionary<string, string> Extra = new();
    public List<LocalDriver> Installed() => List;
    public Dictionary<string, string> Staged(IReadOnlySet<string> ids) => Extra.Where(e => ids.Contains(e.Key)).ToDictionary(e => e.Key, e => e.Value);
    public string? Firmware(string key) => null;

    /// <summary>A pretend ASUS answer in the shape G-Helper reads.</summary>
    public static Task<string> Site(string url)
    {
        static object F(string t, string v, string date, params string[] ids) => new { Title = t, Version = v, ReleaseDate = date, DownloadUrl = new { Global = $"https://dlcdnets.asus.com/pub/ASUS/{Uri.EscapeDataString(t)}_{v}.exe" }, HardwareInfoList = ids.Length == 0 ? null : ids.Select(i => new { hardwareid = i }) };
        object groups = url.Contains("GetPDBIOS")
            ? new[] { new { Name = "BIOS", Files = new[] { F("BIOS for ASUS EZ Flash Utility", "416", "2024/03/11"), F("BIOS for ASUS EZ Flash Utility", "415", "2023/08/02") } } }
            : new[]
            {
                new { Name = "Graphics", Files = new[] { F("NVIDIA Graphics Driver", "V31.0.15.4633", "2024/01/22", @"PCI\VEN_10DE&DEV_2520&REV_A1"), F("AMD Graphics Driver", "V31.0.14051.5006", "2023/06/05", @"PCI\VEN_1002&DEV_1638") } },
                new { Name = "Wireless", Files = new[] { F("Intel WLAN Driver", "V22.200.0.6", "2023/04/12", @"PCI\VEN_8086&DEV_2723"), F("MediaTek WLAN Driver", "V3.3.0.633", "2023/02/01", @"PCI\VEN_14C3&DEV_7961") } },
                new { Name = "Audio", Files = new[] { F("Realtek Audio Driver", "V6.0.9279.1", "2022/01/17", @"HDAUDIO\FUNC_01&VEN_10EC&DEV_0289"), F("Dolby Atmos", "V3.20602.610.0", "2022/01/17") } },
            };
        return Task.FromResult(JsonSerializer.Serialize(new { Result = new { Obj = groups } }));
    }
}
