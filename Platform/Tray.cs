using System.Diagnostics;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;

namespace Remote;

internal static class Tray
{
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public int cbSize;
        public IntPtr hWnd;
        public int uID;
        public int uFlags;
        public int uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string szTip;
        public int dwState;
        public int dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string szInfo;
        public int uVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string szInfoTitle;
        public int dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public int cbSize;
        public int style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        public string lpszMenuName;
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MSG
    {
        public IntPtr hwnd;
        public uint message;
        public IntPtr wParam;
        public IntPtr lParam;
        public uint time;
        public int x;
        public int y;
        public uint lPrivate;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern bool Shell_NotifyIconW(int message, ref NOTIFYICONDATA data);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEX cls);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(int exStyle, string className, string title, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DispatchMessageW(ref MSG msg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string name);

    [DllImport("user32.dll")]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool AppendMenuW(IntPtr menu, int flags, IntPtr id, string text);

    [DllImport("user32.dll")]
    private static extern int TrackPopupMenu(IntPtr menu, int flags, int x, int y, int reserved, IntPtr hwnd, IntPtr rect);

    [DllImport("user32.dll")]
    private static extern bool DestroyMenu(IntPtr menu);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out POINT point);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int MessageBoxW(IntPtr hwnd, string text, string caption, int type);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string name);

    [DllImport("user32.dll")]
    private static extern bool ChangeWindowMessageFilterEx(IntPtr hwnd, uint msg, uint action, IntPtr info);

    private const int CallbackMessage = 0x8001;
    private const int MenuToggle = 1, MenuBrowser = 2, MenuRestart = 3, MenuExit = 4, MenuChat = 5, MenuViewOnly = 6, MenuBlock = 7;

    private static IntPtr _console;
    private static IntPtr _window;
    private static IntPtr _hicon;
    private static uint _taskbarCreated;
    private static bool _added;
    private static WndProc _proc;
    private static string _url;
    private static Func<Task> _stop;
    private static Action<string> _log;

    public static bool ConsoleVisible => _console != IntPtr.Zero && IsWindowVisible(_console);

    public static void ShowConsole(bool show)
    {
        if (_console == IntPtr.Zero)
            return;
        if (show)
        {
            ShowWindow(_console, 9);
            SetForegroundWindow(_console);
        }
        else
        {
            ShowWindow(_console, 0);
        }
    }

    public static void Start(string url, Func<Task> stop, Action<string> log)
    {
        _console = Native.GetConsoleWindow();
        _url = url;
        _stop = stop;
        _log = log;
        ChatWindow.Log = log;
        Thread thread = new(() =>
        {
            try
            {
                Run();
            }
            catch (Exception e)
            {
                log($"트레이 아이콘을 만들지 못해 Remote 창을 그대로 둡니다: {e.Message}");
                ShowConsole(true);
            }
        }) { IsBackground = true, Name = "tray" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
    }

    private static IntPtr LoadIcon()
    {
        try
        {
            using Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("web/icon-192.png");
            using Bitmap source = new(s);
            using Bitmap small = new(source, new Size(32, 32));
            return small.GetHicon();
        }
        catch
        {
            return SystemIcons.Application.Handle;
        }
    }

    private static NOTIFYICONDATA IconData() => new()
    {
        cbSize = Marshal.SizeOf<NOTIFYICONDATA>(),
        hWnd = _window,
        uID = 1,
        uFlags = 0x1 | 0x2 | 0x4,
        uCallbackMessage = CallbackMessage,
        hIcon = _hicon,
        szTip = $"Remote {SystemControl.Version}",
        szInfo = "",
        szInfoTitle = "",
    };

    private static bool AddIcon()
    {
        NOTIFYICONDATA data = IconData();
        return Shell_NotifyIconW(0, ref data);
    }

    private static bool Added()
    {
        if (!AddIcon())
            return false;
        if (_added)
            return true;
        _added = true;
        _log("트레이 아이콘을 만들었습니다. 아이콘을 더블클릭하면 이 창이 다시 보입니다.");
        ShowConsole(false);
        return true;
    }

    private static void RemoveIcon()
    {
        NOTIFYICONDATA data = IconData();
        Shell_NotifyIconW(2, ref data);
    }

    private static void Run()
    {
        _proc = Proc;
        IntPtr instance = GetModuleHandleW(null);
        WNDCLASSEX cls = new()
        {
            cbSize = Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
            hInstance = instance,
            lpszClassName = "RemoteTrayWindow",
        };
        if (RegisterClassExW(ref cls) == 0)
            throw new InvalidOperationException($"RegisterClassEx {Marshal.GetLastWin32Error()}");
        _window = CreateWindowExW(0, "RemoteTrayWindow", "Remote", 0, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
        if (_window == IntPtr.Zero)
            throw new InvalidOperationException($"CreateWindowEx {Marshal.GetLastWin32Error()}");
        _taskbarCreated = RegisterWindowMessageW("TaskbarCreated");
        ChangeWindowMessageFilterEx(_window, CallbackMessage, 1, IntPtr.Zero);
        ChangeWindowMessageFilterEx(_window, _taskbarCreated, 1, IntPtr.Zero);
        _hicon = LoadIcon();
        AppDomain.CurrentDomain.ProcessExit += (_, _) => RemoveIcon();
        for (int i = 0; i < 30 && !Added(); i++)
            Thread.Sleep(2000);
        if (!_added)
        {
            _log("작업 표시줄이 아직 준비되지 않아 Remote 창을 그대로 둡니다. 준비되면 트레이 아이콘으로 바꿉니다.");
            ShowConsole(true);
        }
        while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private static IntPtr Proc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            if (msg == CallbackMessage)
            {
                int ev = (int)((long)lParam & 0xFFFF);
                if (ev == 0x0203)
                    ShowConsole(!ConsoleVisible);
                else if (ev == 0x0205)
                    ShowMenu(hwnd);
                return IntPtr.Zero;
            }
            if (_taskbarCreated != 0 && msg == _taskbarCreated)
            {
                for (int i = 0; i < 5 && !Added(); i++)
                    Thread.Sleep(1000);
                return IntPtr.Zero;
            }
        }
        catch (Exception e)
        {
            _log($"트레이 오류: {e.Message}");
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern IntPtr SetWindowsHookExW(int id, HookProc proc, IntPtr module, int thread);

    [DllImport("user32.dll")]
    private static extern bool UnhookWindowsHookEx(IntPtr hook);

    [DllImport("user32.dll")]
    private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);

    private static readonly HookProc DropRemoteMouse = (code, w, l) => code >= 0 && (Marshal.ReadInt32(l, 12) & 0x01) != 0 ? 1 : CallNextHookEx(IntPtr.Zero, code, w, l);
    private static readonly HookProc DropRemoteKeys = (code, w, l) => code >= 0 && (Marshal.ReadInt32(l, 8) & 0x10) != 0 ? 1 : CallNextHookEx(IntPtr.Zero, code, w, l);

    private static void ShowMenu(IntPtr hwnd)
    {
        if (InputInjector.PressedWithin(1000))
        {
            ShowMenu(hwnd, false);
            return;
        }
        InputInjector.ReleaseAll();
        IntPtr module = GetModuleHandleW(null);
        IntPtr mouse = SetWindowsHookExW(14, DropRemoteMouse, module, 0);
        IntPtr keys = SetWindowsHookExW(13, DropRemoteKeys, module, 0);
        try
        {
            ShowMenu(hwnd, mouse != IntPtr.Zero && keys != IntPtr.Zero);
        }
        finally
        {
            if (mouse != IntPtr.Zero)
                UnhookWindowsHookEx(mouse);
            if (keys != IntPtr.Zero)
                UnhookWindowsHookEx(keys);
        }
    }

    private static void ShowMenu(IntPtr hwnd, bool local)
    {
        IntPtr menu = CreatePopupMenu();
        int guarded = local ? 0 : 0x1;
        try
        {
            AppendMenuW(menu, 0, MenuToggle, Lang.T(ConsoleVisible ? "Remote 창 숨기기" : "Remote 창 보기"));
            AppendMenuW(menu, 0, MenuChat, Lang.T("채팅"));
            AppendMenuW(menu, 0, MenuBrowser, Lang.T("브라우저로 열기"));
            AppendMenuW(menu, 0x800, IntPtr.Zero, null);
            AppendMenuW(menu, guarded | (HostGuard.ViewOnly ? 0x8 : 0), MenuViewOnly, Lang.T("원격은 보기만 허용"));
            AppendMenuW(menu, guarded, MenuBlock, Lang.T(HostGuard.Blocked ? $"원격 접속 다시 허용 ({HostGuard.MinutesLeft}분 남음)" : $"원격 끊기 ({HostGuard.BlockMinutes}분 동안 막기)"));
            AppendMenuW(menu, 0x800, IntPtr.Zero, null);
            AppendMenuW(menu, 0, MenuRestart, Lang.T("다시 시작"));
            AppendMenuW(menu, guarded, MenuExit, Lang.T("종료"));
            GetCursorPos(out POINT p);
            SetForegroundWindow(hwnd);
            int id = TrackPopupMenu(menu, 0x100 | 0x2, p.X, p.Y, 0, hwnd, IntPtr.Zero);
            PostMessageW(hwnd, 0, IntPtr.Zero, IntPtr.Zero);
            Handle(hwnd, id);
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private static void Handle(IntPtr hwnd, int id)
    {
        switch (id)
        {
            case MenuToggle:
                ShowConsole(!ConsoleVisible);
                break;
            case MenuChat:
                Task.Run(ChatWindow.Open);
                break;
            case MenuBrowser:
                try { Process.Start(new ProcessStartInfo(_url) { UseShellExecute = true }); }
                catch (Exception e) { _log($"브라우저를 열지 못했습니다: {e.Message}"); }
                break;
            case MenuViewOnly:
                HostGuard.SetViewOnly(!HostGuard.ViewOnly);
                break;
            case MenuBlock:
                if (HostGuard.Blocked)
                    HostGuard.Unblock();
                else
                    HostGuard.Block();
                break;
            case MenuRestart:
            {
                _log("트레이 메뉴로 Remote 를 다시 시작합니다.");
                string error = SystemControl.RestartSelf();
                if (error != null)
                    _log(error);
                break;
            }
            case MenuExit:
                if (MessageBoxW(hwnd, Lang.T("Remote 를 종료할까요?\n종료하면 원격 접속이 끊기고 다시 켜기 전까지 접속할 수 없습니다.\n(자동 실행을 등록했다면 5분 안에 다시 켜집니다)"), "Remote", 0x4 | 0x20 | 0x100 | 0x10000) != 6)
                    break;
                _log("트레이 메뉴로 Remote 를 종료합니다.");
                RemoveIcon();
                Task.Run(async () =>
                {
                    try { await _stop(); } catch { }
                    Environment.Exit(0);
                });
                break;
        }
    }
}
