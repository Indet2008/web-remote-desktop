using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Text;

namespace Remote;

internal static class ChatWindow
{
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
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    private delegate IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEX cls);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowExW(int exStyle, string className, string title, int style, int x, int y, int w, int h, IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DefWindowProcW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetMessageW(out MSG msg, IntPtr hwnd, uint min, uint max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool IsDialogMessageW(IntPtr dialog, ref MSG msg);

    [DllImport("user32.dll")]
    private static extern bool TranslateMessage(ref MSG msg);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr DispatchMessageW(ref MSG msg);

    [DllImport("user32.dll")]
    private static extern bool PostMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hwnd, uint msg, IntPtr wParam, string lParam);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr window, int command);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr window);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int w, int h, uint flags);

    [DllImport("user32.dll")]
    private static extern bool MoveWindow(IntPtr window, int x, int y, int w, int h, bool repaint);

    [DllImport("user32.dll")]
    private static extern bool GetClientRect(IntPtr window, out RECT rect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextLengthW(IntPtr window);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowTextW(IntPtr window, StringBuilder text, int max);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SetWindowTextW(IntPtr window, string text);

    [DllImport("user32.dll")]
    private static extern bool FlashWindow(IntPtr window, bool invert);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool SystemParametersInfoW(uint action, uint param, out RECT rect, uint winIni);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForSystem();

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(IntPtr window);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr instance, IntPtr name);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFontW(int height, int width, int escapement, int orientation, int weight, uint italic, uint underline, uint strikeOut, uint charSet, uint outPrecision, uint clipPrecision, uint quality, uint pitchAndFamily, string face);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr obj);

    [DllImport("gdi32.dll")]
    private static extern IntPtr GetStockObject(int obj);

    [DllImport("gdi32.dll")]
    private static extern uint SetBkColor(IntPtr hdc, uint color);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandleW(string name);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct InputSource
    {
        public int Device;
        public int Origin;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr WindowFromPoint(POINT point);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr window, IntPtr process);

    [DllImport("user32.dll")]
    private static extern bool GetCurrentInputMessageSource(out InputSource source);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    private static volatile uint _threadId;

    private static bool Owns(IntPtr window) =>
        window != IntPtr.Zero && _threadId != 0 && GetWindowThreadProcessId(window, IntPtr.Zero) == _threadId;

    public static bool IsAt(int x, int y) => _threadId != 0 && Owns(WindowFromPoint(new POINT { X = x, Y = y }));

    public static bool HasFocus() => _threadId != 0 && Owns(GetForegroundWindow());

    private static bool IsRemoteInput(uint message)
    {
        if (message is not ((>= 0x0100 and <= 0x0109) or (>= 0x0201 and <= 0x020E) or (>= 0x00A1 and <= 0x00AD)))
            return false;
        try
        {
            return GetCurrentInputMessageSource(out InputSource source) && source.Origin == 2;
        }
        catch
        {
            return false;
        }
    }

    private const uint WM_SIZE = 0x0005, WM_CLOSE = 0x0010, WM_SETFONT = 0x0030, WM_COMMAND = 0x0111, WM_SYSCOMMAND = 0x0112, WM_CTLCOLORSTATIC = 0x0138, WM_DPICHANGED = 0x02E0;
    private const uint WM_FLUSH = 0x8001, WM_ALERT = 0x8002, WM_OPEN = 0x8003, WM_TITLE = 0x8004;
    private const uint EM_SETSEL = 0x00B1, EM_REPLACESEL = 0x00C2, EM_SETLIMITTEXT = 0x00C5, EM_SETCUEBANNER = 0x1501;
    private const int IdSend = 1, IdCancel = 2, IdLog = 10, IdInput = 11;
    private static readonly IntPtr HwndTopmost = new(-1);

    private static readonly ConcurrentQueue<string> _pending = new();
    private static readonly object _gate = new();
    private static readonly ManualResetEventSlim _ready = new();
    private static WndProc _proc;
    private static Thread _thread;
    private static IntPtr _window, _log, _input, _send, _font;
    private static int _dpi = 96;
    private static bool _anyText;
    private static bool _closeAsked;

    public static Action<string> Log = _ => { };

    public static void Receive(string from, string text)
    {
        if (!Ensure())
            return;
        Add($"[{DateTime.Now:HH:mm}] {from}: {text}");
        PostMessageW(_window, WM_ALERT, IntPtr.Zero, IntPtr.Zero);
    }

    public static void Notice(string text)
    {
        if (_window == IntPtr.Zero)
            return;
        Add($"— {Lang.T(text)} —");
        PostMessageW(_window, WM_TITLE, IntPtr.Zero, IntPtr.Zero);
    }

    public static void Open()
    {
        if (Ensure())
            PostMessageW(_window, WM_OPEN, IntPtr.Zero, IntPtr.Zero);
    }

    private static void Add(string line)
    {
        _pending.Enqueue(line.Replace("\r\n", "\n").Replace("\r", "\n").Replace("\n", "\r\n"));
        PostMessageW(_window, WM_FLUSH, IntPtr.Zero, IntPtr.Zero);
    }

    private static bool Ensure()
    {
        lock (_gate)
        {
            if (_thread == null)
            {
                _thread = new Thread(Run) { IsBackground = true, Name = "chat" };
                _thread.SetApartmentState(ApartmentState.STA);
                _thread.Start();
            }
        }
        return _ready.Wait(TimeSpan.FromSeconds(5)) && _window != IntPtr.Zero;
    }

    private static int S(int value) => value * _dpi / 96;

    private static void Run()
    {
        try
        {
            _proc = Proc;
            _threadId = GetCurrentThreadId();
            IntPtr instance = GetModuleHandleW(null);
            try { _dpi = (int)GetDpiForSystem(); } catch { _dpi = 96; }
            WNDCLASSEX cls = new()
            {
                cbSize = Marshal.SizeOf<WNDCLASSEX>(),
                lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_proc),
                hInstance = instance,
                hCursor = LoadCursorW(IntPtr.Zero, new IntPtr(32512)),
                hbrBackground = new IntPtr(16),
                lpszClassName = "RemoteChatWindow",
            };
            if (RegisterClassExW(ref cls) == 0)
                throw new InvalidOperationException($"RegisterClassEx {Marshal.GetLastWin32Error()}");
            int w = S(380), h = S(460);
            int x = 100, y = 100;
            if (SystemParametersInfoW(0x0030, 0, out RECT work, 0))
            {
                x = work.Right - w - S(16);
                y = work.Bottom - h - S(16);
            }
            _window = CreateWindowExW(0x8 | 0x80, "RemoteChatWindow", Lang.T("Remote 채팅"), 0x00CC0000, x, y, w, h, IntPtr.Zero, IntPtr.Zero, instance, IntPtr.Zero);
            if (_window == IntPtr.Zero)
                throw new InvalidOperationException($"CreateWindowEx {Marshal.GetLastWin32Error()}");
            _log = CreateWindowExW(0x200, "EDIT", "", 0x40000000 | 0x10000000 | 0x00200000 | 0x4 | 0x40 | 0x800, 0, 0, 0, 0, _window, new IntPtr(IdLog), instance, IntPtr.Zero);
            _input = CreateWindowExW(0x200, "EDIT", "", 0x40000000 | 0x10000000 | 0x00010000 | 0x80, 0, 0, 0, 0, _window, new IntPtr(IdInput), instance, IntPtr.Zero);
            _send = CreateWindowExW(0, "BUTTON", Lang.T("보내기"), 0x40000000 | 0x10000000 | 0x00010000 | 0x1, 0, 0, 0, 0, _window, new IntPtr(IdSend), instance, IntPtr.Zero);
            SendMessageW(_log, EM_SETLIMITTEXT, new IntPtr(1 << 20), IntPtr.Zero);
            SendMessageW(_input, EM_SETLIMITTEXT, new IntPtr(2000), IntPtr.Zero);
            SendMessageW(_input, EM_SETCUEBANNER, new IntPtr(1), Lang.T("메시지를 입력하고 Enter"));
            ApplyFont();
            Layout();
            UpdateTitle();
            ShowWindow(_window, 0);
        }
        catch (Exception e)
        {
            Log($"채팅 창을 만들지 못했습니다: {e.Message}");
            _window = IntPtr.Zero;
            _threadId = 0;
            _ready.Set();
            return;
        }
        _ready.Set();
        while (GetMessageW(out MSG msg, IntPtr.Zero, 0, 0) > 0)
        {
            if (IsRemoteInput(msg.message))
                continue;
            if (IsDialogMessageW(_window, ref msg))
                continue;
            TranslateMessage(ref msg);
            DispatchMessageW(ref msg);
        }
    }

    private static void ApplyFont()
    {
        IntPtr old = _font;
        _font = CreateFontW(-S(15), 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Malgun Gothic");
        foreach (IntPtr c in new[] { _log, _input, _send })
            SendMessageW(c, WM_SETFONT, _font, new IntPtr(1));
        if (old != IntPtr.Zero)
            DeleteObject(old);
    }

    private static void Layout()
    {
        GetClientRect(_window, out RECT r);
        int w = r.Right, h = r.Bottom;
        int m = S(8), bw = S(72), ih = S(30);
        MoveWindow(_log, m, m, Math.Max(0, w - 2 * m), Math.Max(0, h - 3 * m - ih), true);
        MoveWindow(_input, m, h - m - ih, Math.Max(0, w - 3 * m - bw), ih, true);
        MoveWindow(_send, w - m - bw, h - m - ih, bw, ih, true);
    }

    private static void UpdateTitle()
    {
        int n = 0;
        try { n = StreamSession.LiveCount; } catch { }
        SetWindowTextW(_window, Lang.T(n > 0 ? $"Remote 채팅 · 원격 접속 {n}명" : "Remote 채팅 · 원격 접속 없음"));
    }

    private static void Flush()
    {
        while (_pending.TryDequeue(out string line))
        {
            int len = GetWindowTextLengthW(_log);
            if (len > 900_000)
            {
                SetWindowTextW(_log, "");
                len = 0;
                _anyText = false;
            }
            SendMessageW(_log, EM_SETSEL, new IntPtr(len), new IntPtr(len));
            SendMessageW(_log, EM_REPLACESEL, IntPtr.Zero, (_anyText ? "\r\n" : "") + line);
            _anyText = true;
        }
    }

    private static void DoSend()
    {
        int len = GetWindowTextLengthW(_input);
        StringBuilder sb = new(len + 1);
        GetWindowTextW(_input, sb, len + 1);
        string text = sb.ToString().Trim();
        if (text.Length == 0)
            return;
        int sent = 0;
        try { sent = StreamSession.ChatAll(text); } catch { }
        if (sent == 0)
        {
            _pending.Enqueue(Lang.T("— 원격 접속 중인 사용자가 없어 보내지 못했습니다 —"));
        }
        else
        {
            _pending.Enqueue($"[{DateTime.Now:HH:mm}] {Lang.T("나")}: {text}");
            SetWindowTextW(_input, "");
        }
        Flush();
        UpdateTitle();
    }

    private static IntPtr Proc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        try
        {
            switch (msg)
            {
                case WM_SIZE:
                    if (_send != IntPtr.Zero)
                        Layout();
                    return IntPtr.Zero;
                case WM_SYSCOMMAND when ((long)wParam & 0xFFF0) == 0xF060:
                    _closeAsked = true;
                    try { return DefWindowProcW(hwnd, msg, wParam, lParam); }
                    finally { _closeAsked = false; }
                case WM_SYSCOMMAND when ((long)wParam & 0xFFF0) is 0xF020 or 0xF030:
                    return IntPtr.Zero;
                case WM_CLOSE:
                    if (_closeAsked)
                        ShowWindow(hwnd, 0);
                    return IntPtr.Zero;
                case WM_COMMAND:
                {
                    int id = (int)((long)wParam & 0xFFFF);
                    if (id == IdSend)
                    {
                        DoSend();
                        return IntPtr.Zero;
                    }
                    if (id == IdCancel)
                    {
                        ShowWindow(hwnd, 0);
                        return IntPtr.Zero;
                    }
                    break;
                }
                case WM_CTLCOLORSTATIC:
                    if (lParam == _log)
                    {
                        SetBkColor(wParam, 0xFFFFFF);
                        return GetStockObject(0);
                    }
                    break;
                case WM_DPICHANGED:
                {
                    _dpi = (int)((long)wParam & 0xFFFF);
                    RECT s = Marshal.PtrToStructure<RECT>(lParam);
                    SetWindowPos(hwnd, IntPtr.Zero, s.Left, s.Top, s.Right - s.Left, s.Bottom - s.Top, 0x0004 | 0x0010);
                    ApplyFont();
                    Layout();
                    return IntPtr.Zero;
                }
                case WM_FLUSH:
                    Flush();
                    return IntPtr.Zero;
                case WM_TITLE:
                    UpdateTitle();
                    return IntPtr.Zero;
                case WM_ALERT:
                    UpdateTitle();
                    if (!IsWindowVisible(hwnd) || IsIconic(hwnd))
                        ShowWindow(hwnd, IsIconic(hwnd) ? 4 : 8);
                    if (IsIconic(hwnd))
                        ShowWindow(hwnd, 4);
                    SetWindowPos(hwnd, HwndTopmost, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010 | 0x0040);
                    FlashWindow(hwnd, true);
                    return IntPtr.Zero;
                case WM_OPEN:
                    UpdateTitle();
                    ShowWindow(hwnd, IsIconic(hwnd) ? 9 : 5);
                    if (IsIconic(hwnd))
                        ShowWindow(hwnd, 9);
                    SetForegroundWindow(hwnd);
                    SetFocus(_input);
                    return IntPtr.Zero;
            }
        }
        catch (Exception e)
        {
            Log($"채팅 창 오류: {e.Message}");
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }
}
