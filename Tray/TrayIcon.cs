using System.Reflection;
using System.Runtime.InteropServices;

namespace G14Pilot.Tray;

/// <summary>What the tray icon can ask the app to do. Every member is optional-safe: exceptions are swallowed.</summary>
public sealed class TrayHost
{
    public Func<string> Tooltip { get; init; } = () => "G14 Pilot";
    public Func<string> FanMode { get; init; } = () => "off";
    public Action<string> SetFanMode { get; init; } = _ => { };
    public Func<bool> ControlLive { get; init; } = () => false;
    public Action<bool> SetControlLive { get; init; } = _ => { };
    public Func<bool> OptimiserOn { get; init; } = () => false;
    public Action<bool> SetOptimiserOn { get; init; } = _ => { };
    /// <summary>The panic button: tray menu or Ctrl+Alt+End.</summary>
    public Action BackToStock { get; init; } = () => { };
    public Action Open { get; init; } = () => { };
    public Action Quit { get; init; } = () => { };
}

/// <summary>
/// System-tray icon using only the Windows API (no WinForms), so the single-file build stays small.
/// A hidden message-only window owns the icon; left-click opens the dashboard, right-click shows the menu.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    const uint WM_USER = 0x400, WM_CALLBACK = WM_USER + 1, WM_COMMAND = 0x111, WM_TIMER = 0x113, WM_CLOSE = 0x10, WM_DESTROY = 2, WM_HOTKEY = 0x312;
    const uint WM_LBUTTONUP = 0x202, WM_RBUTTONUP = 0x205, WM_LBUTTONDBLCLK = 0x203;
    const uint NIM_ADD = 0, NIM_MODIFY = 1, NIM_DELETE = 2;
    const uint NIF_MESSAGE = 1, NIF_ICON = 2, NIF_TIP = 4, NIF_INFO = 0x10;
    const uint MF_STRING = 0, MF_GRAYED = 1, MF_CHECKED = 8, MF_POPUP = 0x10, MF_SEPARATOR = 0x800;
    const uint TPM_RIGHTBUTTON = 2, TPM_BOTTOMALIGN = 0x20, TPM_RETURNCMD = 0x100;
    static readonly IntPtr HWND_MESSAGE = new(-3);

    const int CmdOpen = 1, CmdFanBase = 10, CmdControl = 20, CmdOptimiser = 21, CmdStock = 30, CmdQuit = 99;
    static readonly string[] FanModes = { "auto", "silent", "normal", "gaming", "off" };
    static readonly string[] FanLabels = { "Auto (recommended)", "Silent", "Normal", "Gaming", "Laptop's own curve (off)" };

    readonly TrayHost _host;
    Thread? _thread;
    IntPtr _hwnd, _icon;
    uint _taskbarCreated;
    static WndProcDelegate? _proc;     // must stay alive as long as the window exists
    string _lastTip = "";

    public bool Running => _hwnd != IntPtr.Zero;

    public TrayIcon(TrayHost host) { _host = host; }

    public void Start()
    {
        if (!OperatingSystem.IsWindows() || _thread is not null) return;
        var ready = new ManualResetEventSlim(false);
        _thread = new Thread(() => Loop(ready)) { IsBackground = true, Name = "G14PilotTray" };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        ready.Wait(3000);
    }

    /// <summary>Shows a balloon/toast message from the tray icon (thread-safe).</summary>
    public void Balloon(string title, string text)
    {
        if (_hwnd == IntPtr.Zero) return;
        var d = NewData();
        d.uFlags = NIF_INFO;
        d.szInfoTitle = Trim(title, 63);
        d.szInfo = Trim(text, 255);
        d.dwInfoFlags = 1; // info icon
        Shell_NotifyIcon(NIM_MODIFY, ref d);
    }

    void Loop(ManualResetEventSlim ready)
    {
        try
        {
            _proc = WndProc;
            IntPtr hInst = GetModuleHandle(null);
            var wc = new WNDCLASSEX
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(), lpfnWndProc = _proc, hInstance = hInst, lpszClassName = "G14PilotTrayWindow",
            };
            RegisterClassEx(ref wc);
            _hwnd = CreateWindowEx(0, wc.lpszClassName, "G14 Pilot", 0, 0, 0, 0, 0, HWND_MESSAGE, IntPtr.Zero, hInst, IntPtr.Zero);
            if (_hwnd == IntPtr.Zero) { ready.Set(); return; }

            _icon = LoadEmbeddedIcon();
            _taskbarCreated = RegisterWindowMessage("TaskbarCreated");
            AddIcon();
            SetTimer(_hwnd, 1, 5000, IntPtr.Zero);
            RegisterHotKey(_hwnd, 1, 0x4003, 0x23);    // Ctrl + Alt + End (no auto-repeat); if another program owns it, the menu still works
            ready.Set();

            while (GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                TranslateMessage(ref msg);
                DispatchMessage(ref msg);
            }
        }
        catch { ready.Set(); }
        finally { _hwnd = IntPtr.Zero; }
    }

    IntPtr LoadEmbeddedIcon()
    {
        try
        {
            using var s = Assembly.GetExecutingAssembly().GetManifestResourceStream("tray.png");
            if (s is not null)
            {
                using var ms = new MemoryStream();
                s.CopyTo(ms);
                var bytes = ms.ToArray();
                var h = CreateIconFromResourceEx(bytes, (uint)bytes.Length, true, 0x00030000, 32, 32, 0);
                if (h != IntPtr.Zero) return h;
            }
        }
        catch { }
        return LoadIcon(IntPtr.Zero, new IntPtr(32512));   // IDI_APPLICATION
    }

    NOTIFYICONDATA NewData() => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(), hWnd = _hwnd, uID = 1,
        szTip = "", szInfo = "", szInfoTitle = "",
    };

    void AddIcon()
    {
        var d = NewData();
        d.uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP;
        d.uCallbackMessage = WM_CALLBACK;
        d.hIcon = _icon;
        d.szTip = Trim(SafeTip(), 127);
        _lastTip = d.szTip;
        Shell_NotifyIcon(NIM_ADD, ref d);
    }

    string SafeTip() { try { return _host.Tooltip(); } catch { return "G14 Pilot"; } }
    static string Trim(string s, int n) => s.Length <= n ? s : s[..n];

    void UpdateTip()
    {
        string tip = Trim(SafeTip(), 127);
        if (tip == _lastTip) return;
        _lastTip = tip;
        var d = NewData();
        d.uFlags = NIF_TIP;
        d.szTip = tip;
        Shell_NotifyIcon(NIM_MODIFY, ref d);
    }

    IntPtr WndProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (msg == WM_CALLBACK)
            {
                uint ev = (uint)(lParam.ToInt64() & 0xFFFF);
                if (ev == WM_LBUTTONUP || ev == WM_LBUTTONDBLCLK) Safe(_host.Open);
                else if (ev == WM_RBUTTONUP) ShowMenu();
                return IntPtr.Zero;
            }
            if (msg == WM_HOTKEY) { Task.Run(() => Safe(_host.BackToStock)); return IntPtr.Zero; }
            if (msg == WM_TIMER) { UpdateTip(); return IntPtr.Zero; }
            if (msg == _taskbarCreated && _taskbarCreated != 0) { AddIcon(); return IntPtr.Zero; }   // Explorer restarted
            if (msg == WM_CLOSE) { RemoveIcon(); DestroyWindow(hWnd); return IntPtr.Zero; }
            if (msg == WM_DESTROY) { PostQuitMessage(0); return IntPtr.Zero; }
        }
        catch { /* never let an exception cross into the OS */ }
        return DefWindowProc(hWnd, msg, wParam, lParam);
    }

    static void Safe(Action a) { try { a(); } catch { } }

    void ShowMenu()
    {
        string fan = "off"; bool live = false, opt = false; string tip = SafeTip();
        try { fan = _host.FanMode(); live = _host.ControlLive(); opt = _host.OptimiserOn(); } catch { }

        IntPtr menu = CreatePopupMenu(), fans = CreatePopupMenu();
        for (int i = 0; i < FanModes.Length; i++)
            AppendMenu(fans, MF_STRING | (FanModes[i] == fan ? MF_CHECKED : 0), (UIntPtr)(CmdFanBase + i), FanLabels[i]);

        AppendMenu(menu, MF_STRING, (UIntPtr)CmdOpen, "Open G14 Pilot");
        AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);
        AppendMenu(menu, MF_STRING | MF_GRAYED, UIntPtr.Zero, tip);
        AppendMenu(menu, MF_POPUP, (UIntPtr)(ulong)fans.ToInt64(), "Fans");
        AppendMenu(menu, MF_STRING | (live ? MF_CHECKED : 0), (UIntPtr)CmdControl, "Sonos power tuning");
        AppendMenu(menu, MF_STRING | (opt ? MF_CHECKED : 0), (UIntPtr)CmdOptimiser, "Sonos optimiser");
        AppendMenu(menu, MF_SEPARATOR, UIntPtr.Zero, null);
        AppendMenu(menu, MF_STRING, (UIntPtr)CmdStock, "Back to stock\tCtrl+Alt+End");
        AppendMenu(menu, MF_STRING, (UIntPtr)CmdQuit, "Quit (restores normal settings)");
        SetMenuDefaultItem(menu, CmdOpen, false);

        GetCursorPos(out var pt);
        SetForegroundWindow(_hwnd);   // so the menu closes when you click elsewhere
        int cmd = TrackPopupMenuEx(menu, TPM_RIGHTBUTTON | TPM_BOTTOMALIGN | TPM_RETURNCMD, pt.X, pt.Y, _hwnd, IntPtr.Zero);
        PostMessage(_hwnd, 0, IntPtr.Zero, IntPtr.Zero);
        DestroyMenu(menu);   // also destroys the submenu

        switch (cmd)
        {
            case CmdOpen: Safe(_host.Open); break;
            case CmdControl: Safe(() => _host.SetControlLive(!live)); break;
            case CmdOptimiser: Safe(() => _host.SetOptimiserOn(!opt)); break;
            case CmdStock: Task.Run(() => Safe(_host.BackToStock)); break;
            case CmdQuit: Safe(_host.Quit); break;
            case >= CmdFanBase and < CmdFanBase + 5: Safe(() => _host.SetFanMode(FanModes[cmd - CmdFanBase])); break;
        }
        UpdateTip();
    }

    void RemoveIcon()
    {
        var d = NewData();
        Shell_NotifyIcon(NIM_DELETE, ref d);
    }

    public void Dispose()
    {
        var h = _hwnd;
        if (h != IntPtr.Zero) PostMessage(h, WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
        _thread?.Join(1500);
    }

    // ---------------------------------------------------------------- Win32

    delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct WNDCLASSEX
    {
        public uint cbSize, style;
        public WndProcDelegate lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public IntPtr hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct NOTIFYICONDATA
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID, uFlags, uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public uint dwState, dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)]
    struct MSG { public IntPtr hwnd; public uint message; public IntPtr wParam, lParam; public uint time; public POINT pt; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern IntPtr CreateWindowEx(uint exStyle, string cls, string name, uint style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr inst, IntPtr param);
    [DllImport("user32.dll")] static extern IntPtr DefWindowProc(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool DestroyWindow(IntPtr h);
    [DllImport("user32.dll")] static extern void PostQuitMessage(int code);
    [DllImport("user32.dll")] static extern int GetMessage(out MSG msg, IntPtr h, uint min, uint max);
    [DllImport("user32.dll")] static extern bool TranslateMessage(ref MSG msg);
    [DllImport("user32.dll")] static extern IntPtr DispatchMessage(ref MSG msg);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern UIntPtr SetTimer(IntPtr h, uint id, uint ms, IntPtr proc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern uint RegisterWindowMessage(string s);
    [DllImport("user32.dll")] static extern bool RegisterHotKey(IntPtr h, int id, uint mods, uint key);
    [DllImport("user32.dll")] static extern IntPtr CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern bool AppendMenu(IntPtr menu, uint flags, UIntPtr id, string? text);
    [DllImport("user32.dll")] static extern bool SetMenuDefaultItem(IntPtr menu, uint item, bool byPos);
    [DllImport("user32.dll")] static extern bool DestroyMenu(IntPtr menu);
    [DllImport("user32.dll")] static extern int TrackPopupMenuEx(IntPtr menu, uint flags, int x, int y, IntPtr hwnd, IntPtr tpm);
    [DllImport("user32.dll")] static extern bool GetCursorPos(out POINT p);
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr LoadIcon(IntPtr inst, IntPtr name);
    [DllImport("user32.dll")] static extern IntPtr CreateIconFromResourceEx(byte[] bits, uint size, bool icon, uint ver, int cx, int cy, uint flags);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] static extern bool Shell_NotifyIcon(uint msg, ref NOTIFYICONDATA data);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] static extern IntPtr GetModuleHandle(string? name);
}
