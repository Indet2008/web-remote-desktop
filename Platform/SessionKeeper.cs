using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Remote;

internal static class SessionKeeper
{
    private const int WTSConnectState = 8;
    private const int WTSDisconnected = 4;

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSQuerySessionInformationW(IntPtr server, int sessionId, int infoClass, out IntPtr buffer, out int bytes);

    [DllImport("wtsapi32.dll")]
    private static extern void WTSFreeMemory(IntPtr memory);

    [DllImport("wtsapi32.dll", SetLastError = true)]
    private static extern bool WTSEnumerateSessionsW(IntPtr server, int reserved, int version, out IntPtr sessions, out int count);

    [StructLayout(LayoutKind.Sequential)]
    private struct WTS_SESSION_INFO
    {
        public int SessionId;
        public IntPtr WinStationName;
        public int State;
    }

    [DllImport("kernel32.dll")]
    private static extern int WTSGetActiveConsoleSessionId();

    private static readonly TimeSpan Grace = TimeSpan.FromSeconds(20);

    public static string LastResult { get; private set; }

    public static bool Disconnected
    {
        get
        {
            int id = Process.GetCurrentProcess().SessionId;
            if (!WTSQuerySessionInformationW(IntPtr.Zero, id, WTSConnectState, out IntPtr buf, out int bytes) || buf == IntPtr.Zero)
                return false;
            try { return bytes >= 4 && Marshal.ReadInt32(buf) == WTSDisconnected; }
            finally { WTSFreeMemory(buf); }
        }
    }

    private static bool OtherSessionConnecting
    {
        get
        {
            int self = Process.GetCurrentProcess().SessionId;
            int console = WTSGetActiveConsoleSessionId();
            if (!WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out IntPtr list, out int count) || list == IntPtr.Zero)
                return true;
            try
            {
                int size = Marshal.SizeOf<WTS_SESSION_INFO>();
                for (int i = 0; i < count; i++)
                {
                    WTS_SESSION_INFO info = Marshal.PtrToStructure<WTS_SESSION_INFO>(list + i * size);
                    if (info.SessionId != self && info.SessionId != 0 && info.SessionId != console && info.State is 1 or 2 or 9)
                        return true;
                }
                return false;
            }
            finally { WTSFreeMemory(list); }
        }
    }

    public static void Start(Action<string> log) => Task.Run(async () =>
    {
        DateTime nextTry = DateTime.MinValue;
        DateTime? since = null;
        int fails = 0;
        while (true)
        {
            await Task.Delay(TimeSpan.FromSeconds(3));
            try
            {
                if (!Disconnected || OtherSessionConnecting)
                {
                    since = null;
                    continue;
                }
                since ??= DateTime.UtcNow;
                if (DateTime.UtcNow - since < Grace || DateTime.UtcNow < nextTry)
                    continue;
                bool ok = MoveToConsole(out string error);
                if (ok)
                {
                    fails = 0;
                    since = null;
                    nextTry = DateTime.UtcNow.AddSeconds(10);
                    log("원격 데스크톱 연결이 끊겨 세션을 PC 화면으로 옮겼습니다.");
                }
                else
                {
                    fails++;
                    nextTry = DateTime.UtcNow.AddSeconds(Math.Min(300, 15 * fails));
                    if (fails <= 3)
                        log($"원격 데스크톱 세션을 PC 화면으로 옮기지 못했습니다: {error}");
                }
            }
            catch { }
        }
    });

    public static bool MoveToConsole(out string error)
    {
        error = null;
        if (!SystemStats.IsAdmin)
        {
            error = "관리자 권한이 필요합니다";
            LastResult = error;
            return false;
        }
        int id = Process.GetCurrentProcess().SessionId;
        string tscon = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "tscon.exe");
        ProcessStartInfo psi = new(tscon, $"{id} /dest:console")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using Process p = Process.Start(psi);
        Task<string> normal = p.StandardOutput.ReadToEndAsync(), problem = p.StandardError.ReadToEndAsync();
        if (!p.WaitForExit(10000))
        {
            try { p.Kill(); } catch { }
            error = "시간 초과";
        }
        else if (p.ExitCode != 0)
            error = Task.WaitAll(new Task[] { normal, problem }, 2000) && (normal.Result + problem.Result).Trim() is { Length: > 0 } output ? output : $"종료 코드 {p.ExitCode}";
        LastResult = error == null ? $"{DateTime.Now:HH:mm:ss} 성공" : $"{DateTime.Now:HH:mm:ss} 실패: {error}";
        return error == null;
    }
}
