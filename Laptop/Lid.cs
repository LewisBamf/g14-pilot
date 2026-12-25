using System.Text;
using System.Text.Json;
using G14Pilot.Control;

namespace G14Pilot.Laptop;

/// <summary>Where every light on the lid sits. Layouts are from G-Helper / Starlight (GPL-3.0).</summary>
public sealed class LidLayout
{
    public readonly int Rows, Columns, Leds, PageLength, FullRows, LedStart;
    public readonly bool Ga401;
    /// <summary>Row, column and buffer address of each light, top to bottom.</summary>
    public readonly List<(int X, int Y, int Address)> Lights = new();
    readonly int[] _start, _first;

    LidLayout(bool ga401)
    {
        Ga401 = ga401;
        (Columns, Rows, Leds, PageLength, FullRows, LedStart) = ga401 ? (33, 55, 1245, 410, 5, 1) : (34, 61, 1450, 490, 11, 0);
        _start = new int[Rows]; _first = new int[Rows];
        int at = LedStart;
        for (int y = 0; y < Rows; y++)
        {
            _start[y] = at; _first[y] = First(y); at += Pitch(y);
            for (int x = _first[y]; x < Columns; x++)
                if (Address(x, y) is >= 0 and var a) Lights.Add((x, y, a));
        }
    }

    /// <summary>Layout for a model name such as "ROG Zephyrus G14 GA401QM", or null if its lid isn't supported.</summary>
    public static LidLayout? For(string model) =>
        model.Contains("GA401", StringComparison.OrdinalIgnoreCase) ? new(true) : model.Contains("GA402", StringComparison.OrdinalIgnoreCase) ? new(false) : null;

    int First(int y) => Ga401 && y < 5 && y % 2 == 0 ? 1 : (Math.Max(0, y - FullRows) + 1) / 2;
    int Pitch(int y) => !Ga401 ? Columns - First(y) : y is 0 or 2 or 4 ? 33 : y is 1 or 3 ? 35 : 36 - y / 2;

    public int Address(int x, int y)
    {
        if (y < 0 || y >= Rows || x < _first[y] || x >= Columns) return -1;
        int a = _start[y] - _first[y] + x;
        return a < Leds ? a : -1;
    }

    /// <summary>Letters run along the lid's slanted edge, so text pixels are turned onto the diagonal.</summary>
    public int Diagonal(int x, int y, int dx, int dy)
    {
        x += dx; y -= dy;
        return x - y == -1 ? -1 : Address((x - y) / 2, x + y);
    }
}

public sealed class LidConfig
{
    /// <summary>"" = never set here (left alone), off, builtin, clock, temps, text, picture.</summary>
    public string Mode { get; set; } = "";
    public int Brightness { get; set; } = 2;       // 1..3
    public int Animation { get; set; }             // 0 or 1: the lid's own two
    public string Text { get; set; } = "Hello!";
    public string Text2 { get; set; } = "";
    public bool Scroll { get; set; }
    public bool OffOnBattery { get; set; } = true;

    public static readonly string[] Modes = { "", "off", "builtin", "clock", "temps", "text", "picture" };
    public LidConfig Tidy()
    {
        if (!Modes.Contains(Mode)) Mode = "";
        Brightness = Math.Clamp(Brightness, 1, 3); Animation = Math.Clamp(Animation, 0, 1);
        static string Clean(string? s) => new((s ?? "").Where(c => c is >= ' ' and <= '~').Take(40).ToArray());
        Text = Clean(Text); Text2 = Clean(Text2);
        return this;
    }
}

public sealed class LidPicture { public int DelayMs { get; set; } = 100; public List<byte[]> Frames { get; set; } = new(); }

/// <summary>Draws clock, temperatures and text as rows of lights. Pure: no hardware, so the preview shows exactly what the lid gets.</summary>
public sealed class LidPainter
{
    readonly LidLayout _l;
    public LidPainter(LidLayout layout) => _l = layout;

    static (string[] Font, int Height) Font(bool big) => big ? (LidFont.Big, LidFont.BigHeight) : (LidFont.Small, LidFont.SmallHeight);
    public static int WidthOf(string text, bool big) => text.Sum(c => Font(big).Font[c - 32].Length / 4);

    /// <summary>Writes a line and returns how many of its dots fell off the lid. <paramref name="up"/> = how far above the slanted edge, <paramref name="shift"/> = along it.</summary>
    int Line(byte[]? led, string text, bool big, int up, int shift)
    {
        var (font, height) = Font(big);
        int bottom = _l.Rows - _l.FullRows, x0 = 0, dy = _l.Rows - _l.FullRows - _l.FullRows / 2 - 1, lost = 0;
        foreach (char c in text)
        {
            var g = font[c - 32];
            for (int i = 0; i < g.Length; i += 4, x0++)
            {
                int col = Convert.ToInt32(g.Substring(i, 4), 16);
                for (int y = 0; y < height; y++)
                {
                    if ((col >> y & 1) == 0) continue;
                    int a = _l.Diagonal(x0, bottom - up - height + y, shift, dy);
                    if (a < 0) lost++; else if (led is not null) led[a] = 255;
                }
            }
        }
        return lost;
    }

    /// <summary>The middle of the stretch where the whole line shows, or the least-bad spot.</summary>
    (int Shift, int Lost) Fit(string text, bool big, int up)
    {
        var tries = Enumerable.Range(4, 40).Select(s => (Shift: s, Lost: Line(null, text, big, up, s))).ToList();
        int least = tries.Min(t => t.Lost);
        var good = tries.Where(t => t.Lost == least).ToList();
        return good[Math.Min(good.Count / 2, 6)];
    }

    const int Low = -1, High = 12;      // the big line sits on the slanted edge, where there's most room; the small one above it

    bool Place(byte[] led, string text, bool big, int up) { var f = Fit(text, big, up); Line(led, text, big, up, f.Shift); return f.Lost == 0; }

    byte[] Pair(string small, string big) { var led = new byte[_l.Leds]; Place(led, small, false, High); Place(led, big, true, Low); return led; }
    public byte[] Clock(DateTime now) => Pair(now.ToString("dd.MM"), now.ToString("HH:mm"));
    public byte[] Temps(int cpu, int gpu) => Pair(gpu > 0 ? $"G {gpu}" : "G --", cpu > 0 ? $"C {cpu}" : "C --");

    /// <summary>One or two lines, still or scrolling. <c>Fits</c> is false when a still line is too long for the lid.</summary>
    public (List<byte[]> Frames, bool Fits) Text(string one, string two, bool scroll)
    {
        bool pair = one.Length > 0 && two.Length > 0;
        string low = pair ? two : one + two;
        if (!scroll)
        {
            var led = new byte[_l.Leds];
            bool ok = Place(led, low, Fit(low, true, Low).Lost == 0, Low);
            if (pair) ok &= Place(led, one, false, High);
            return (new() { led }, ok);
        }
        int width = Math.Max(WidthOf(low, true), pair ? WidthOf(one, false) : 0);
        var frames = new List<byte[]>();
        for (int s = _l.Rows + 30; s >= -width - 8; s--)
        {
            var led = new byte[_l.Leds];
            Line(led, low, true, Low, s);
            if (pair) Line(led, one, false, High, s);
            frames.Add(led);
        }
        int first = frames.FindIndex(f => f.Any(b => b > 0)), last = frames.FindLastIndex(f => f.Any(b => b > 0));
        return (first < 0 ? new() { frames[0] } : frames.GetRange(first - 1, Math.Min(last + 2, frames.Count) - first + 1), true);
    }
}

public interface ILidHardware : IDisposable
{
    bool Open();
    void Wake();
    void Power(bool on);
    void Brightness(int level);
    void BuiltIn(bool on, int animation);
    void Show(byte[] leds);
}

/// <summary>The real lid, over USB. Packets are the ones G-Helper sends.</summary>
public sealed class AsusLid : ILidHardware
{
    readonly LidLayout _l;
    Hid.Device? _dev;
    public AsusLid(LidLayout layout) => _l = layout;

    public bool Open()
    {
        if (_dev is not null) return true;
        var all = Hid.Open(p => p == 0x193B, 640);
        _dev = all.FirstOrDefault();
        foreach (var d in all.Skip(1)) d.Dispose();
        return _dev is not null;
    }

    void Send(byte[] head, byte[]? data = null)
    {
        var p = new byte[640];
        p[0] = 0x5E; head.CopyTo(p, 1); data?.CopyTo(p, 1 + head.Length);
        if (_dev is not null && !_dev.SetFeature(p)) { _dev.Dispose(); _dev = null; throw new IOException("The lid didn't answer."); }
    }

    public void Wake() => Send(Encoding.ASCII.GetBytes("ASUS Tech.Inc."));
    public void Power(bool on) { Send(new byte[] { 0xC3, 0x01, on ? (byte)0 : (byte)0x80 }); if (!on) Send(new byte[] { 0xC3, 0x01, 0x80 }); }
    public void Brightness(int level) => Send(new byte[] { 0xC0, 0x04, (byte)Math.Clamp(level, 0, 3) });
    public void BuiltIn(bool on, int animation)
    {
        Send(new byte[] { 0xC4, 0x01, on ? (byte)0 : (byte)0x80 });
        if (on) Send(new byte[] { 0xC5, (byte)((animation & 1) | 1 << 1 | 1 << 2 | 1 << 3) });    // starfield asleep, "See ya" shutting down, static start
    }

    public void Show(byte[] leds)
    {
        for (int start = 0; start < _l.Leds; start += _l.PageLength)
        {
            int n = Math.Min(_l.PageLength, _l.Leds - start);
            var head = new byte[] { 0xC0, 0x02, (byte)(start + 1), (byte)((start + 1) >> 8), (byte)n, (byte)(n >> 8) };
            Send(head, leds[start..(start + n)]);
        }
        Send(new byte[] { 0xC0, 0x03 });
    }

    public void Dispose() { _dev?.Dispose(); _dev = null; }
}

public sealed class SimulatedLid : ILidHardware
{
    public bool Present = true, On, BuiltInOn; public int Level, Shown, Wakes; public byte[]? Last;
    public bool Open() => Present;
    public void Wake() => Wakes++;
    public void Power(bool on) => On = on;
    public void Brightness(int level) => Level = level;
    public void BuiltIn(bool on, int animation) => BuiltInOn = on;
    public void Show(byte[] leds) { Shown++; Last = leds; }
    public void Dispose() { }
}

/// <summary>Keeps the lid showing what was picked. Does nothing at all until something is picked here.</summary>
public sealed class LidManager : IDisposable
{
    readonly ILidHardware _hw;
    readonly LidLayout _layout;
    readonly LidPainter _paint;
    readonly string _path, _picPath;
    readonly Func<(int Cpu, int Gpu)> _temps;
    readonly object _lock = new();
    readonly System.Threading.Timer _timer;
    LidConfig _cfg = new();
    LidPicture? _pic;
    List<byte[]> _frames = new();
    int _i;
    bool _dirty = true, _battery, _dark;
    DateTime _last = DateTime.MinValue, _retry = DateTime.MinValue;

    public string? Problem { get; private set; }
    public LidLayout Layout => _layout;
    public LidConfig Config { get { lock (_lock) return JsonSerializer.Deserialize<LidConfig>(JsonSerializer.Serialize(_cfg))!; } }
    public bool HasPicture { get { lock (_lock) return _pic is not null; } }

    public LidManager(ILidHardware hw, LidLayout layout, string dataDir, Func<(int, int)> temps, bool run = true)
    {
        _hw = hw; _layout = layout; _temps = temps; _paint = new(layout);
        _path = Path.Combine(dataDir, "lid.json"); _picPath = Path.Combine(dataDir, "lid-picture.json");
        try { if (File.Exists(_path)) _cfg = (JsonSerializer.Deserialize<LidConfig>(File.ReadAllText(_path), ControlConfig.Json) ?? new()).Tidy(); } catch { }
        try { if (File.Exists(_picPath)) _pic = Check(JsonSerializer.Deserialize<LidPicture>(File.ReadAllText(_picPath), ControlConfig.Json)); } catch { }
        _timer = new System.Threading.Timer(_ => Step(DateTime.Now), null, run && _cfg.Mode != "" ? 500 : Timeout.Infinite, Timeout.Infinite);
    }

    public bool Found() { lock (_lock) { bool ok = _hw.Open(); Problem = ok ? null : "This laptop’s lid display wasn’t found."; return ok; } }
    public void SetBattery(bool on) { lock (_lock) { if (_battery == on) return; _battery = on; _dirty = true; if (_cfg.Mode != "") _timer.Change(50, Timeout.Infinite); } }

    public void Save(LidConfig cfg)
    {
        lock (_lock)
        {
            _cfg = cfg.Tidy(); _dirty = true; _retry = DateTime.MinValue;
            try { Disk.WriteAtomic(_path, JsonSerializer.Serialize(_cfg, ControlConfig.Json)); } catch { }
            if (_cfg.Mode != "") _timer.Change(10, Timeout.Infinite);
        }
    }

    /// <summary>Frames hold one byte per light, in the order of <see cref="LidLayout.Lights"/>.</summary>
    LidPicture? Check(LidPicture? p)
    {
        if (p is null || p.Frames is null || p.Frames.Count is 0 or > 150 || p.Frames.Any(f => f is null || f.Length != _layout.Lights.Count)) return null;
        p.DelayMs = Math.Clamp(p.DelayMs, 50, 2000);
        return p;
    }

    public bool SetPicture(LidPicture? p)
    {
        if (Check(p) is not { } ok) return false;
        lock (_lock) { _pic = ok; _dirty = true; try { Disk.WriteAtomic(_picPath, JsonSerializer.Serialize(ok, ControlConfig.Json)); } catch { } }
        return true;
    }

    byte[] Spread(byte[] lights) { var led = new byte[_layout.Leds]; for (int i = 0; i < lights.Length; i++) led[_layout.Lights[i].Address] = lights[i]; return led; }
    byte[] Gather(byte[] led) => _layout.Lights.Select(l => led[l.Address]).ToArray();

    (List<byte[]> Frames, int Delay) Frames(LidConfig c, DateTime now) => c.Mode switch
    {
        "clock" => (new() { _paint.Clock(now) }, 1000),
        "temps" => (new() { _paint.Temps(_temps().Cpu, _temps().Gpu) }, 2000),
        "text" => (_paint.Text(c.Text, c.Text2, c.Scroll).Frames, 100),
        "picture" when _pic is not null => (_pic.Frames.Select(Spread).ToList(), _pic.DelayMs),
        _ => (new(), 0),
    };

    /// <summary>What these settings would look like, for the page. Nothing is sent to the lid.</summary>
    public (List<string> Frames, int Delay, bool Fits) Preview(LidConfig c)
    {
        lock (_lock)
        {
            var (f, d) = Frames(c.Tidy(), DateTime.Now);
            return (f.Select(x => Convert.ToBase64String(Gather(x))).ToList(), d, c.Mode != "text" || _paint.Text(c.Text, c.Text2, c.Scroll).Fits);
        }
    }

    /// <summary>One step of the show; returns the wait until the next, or -1 when there's nothing more to do.</summary>
    public int Step(DateTime now)
    {
        int next = -1;
        lock (_lock)
        {
            try
            {
                if (_cfg.Mode == "") return -1;
                if (now < _retry) { next = 5000; return next; }
                if (_last != DateTime.MinValue && (now - _last).TotalSeconds > 30) _dirty = true;    // the laptop was asleep: the lid forgets
                if (!_hw.Open()) { Problem = "This laptop’s lid display wasn’t found."; _retry = now.AddMinutes(1); next = 60000; return next; }
                Problem = null;
                bool dark = _cfg.Mode == "off" || (_battery && _cfg.OffOnBattery) || (_cfg.Mode == "picture" && _pic is null);
                if (_dirty)
                {
                    _hw.Wake(); _hw.Power(!dark); _i = 0; _dark = dark;
                    if (!dark)
                    {
                        _hw.Brightness(_cfg.Brightness);
                        _hw.BuiltIn(_cfg.Mode == "builtin", _cfg.Animation);
                    }
                    (_frames, _) = Frames(_cfg, now);
                    _dirty = false;
                }
                _last = now;
                if (_dark || _cfg.Mode == "builtin") { next = 10000; return next; }        // only watching for a wake-up from sleep
                bool live = _cfg.Mode is "clock" or "temps";
                if (live) (_frames, _) = Frames(_cfg, now);
                if (!live && _frames.Count == 1 && _i > 0) { next = 10000; return next; }                  // a still picture only needs sending once
                _hw.Show(_frames[_i++ % _frames.Count]);
                next = _cfg.Mode switch { "clock" => 1000, "temps" => 2000, "picture" => _pic!.DelayMs, _ => 100 };
            }
            catch (Exception e) { Problem = e.Message; _dirty = true; _retry = now.AddSeconds(10); next = 10000; }
            finally { if (next > 0) { try { _timer.Change(next, Timeout.Infinite); } catch (ObjectDisposedException) { } } }
        }
        return next;
    }

    /// <summary>Closing: a stopped clock is worse than a dark lid, so moving pictures are switched off and the lid's own animation is left alone.</summary>
    public void Dispose()
    {
        lock (_lock)
        {
            _timer.Dispose();
            try { if ((_cfg.Mode is "clock" or "temps" || (_frames.Count > 1 && _cfg.Mode is ("text" or "picture"))) && !_dark && _hw.Open()) _hw.Power(false); } catch { }
            _hw.Dispose();
        }
    }
}
