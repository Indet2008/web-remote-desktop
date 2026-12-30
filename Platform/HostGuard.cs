namespace Remote;

internal static class HostGuard
{
    public const int BlockMinutes = 10;

    private static AppConfig _config;
    private static Action<string> _log;
    private static long _blockedUntil;

    public static Action OnBlock { get; set; }

    public static bool ViewOnly => _config?.ViewOnly == true;

    public static int MinutesLeft
    {
        get
        {
            long left = Interlocked.Read(ref _blockedUntil) - Environment.TickCount64;
            return left <= 0 ? 0 : (int)Math.Ceiling(left / 60000.0);
        }
    }

    public static bool Blocked => MinutesLeft > 0;

    public static void Init(AppConfig config, Action<string> log)
    {
        _config = config;
        _log = log;
        if (ViewOnly)
            log("'보기만 허용' 이 켜져 있습니다. 트레이 메뉴에서 끌 수 있습니다.");
    }

    public static void SetViewOnly(bool on)
    {
        _config.ViewOnly = on;
        if (on)
            try { InputInjector.ReleaseAll(); } catch { }
        StreamSession.SendAll(new { t = "guard", view = on });
        _log(on ? "트레이 메뉴에서 '보기만 허용' 을 켰습니다. 원격으로 조작할 수 없습니다." : "트레이 메뉴에서 '보기만 허용' 을 껐습니다.");
        try { _config.Save(); }
        catch (Exception e) { _log($"설정을 저장하지 못했습니다: {e.Message}"); }
    }

    public static void Block()
    {
        Interlocked.Exchange(ref _blockedUntil, Environment.TickCount64 + BlockMinutes * 60000L);
        _log($"트레이 메뉴에서 원격을 끊었습니다. {BlockMinutes}분 동안 접속을 막습니다.");
        StreamSession.StopAll();
        try { OnBlock?.Invoke(); } catch { }
    }

    public static void Unblock()
    {
        Interlocked.Exchange(ref _blockedUntil, 0);
        _log("트레이 메뉴에서 원격 접속을 다시 허용했습니다.");
    }
}
