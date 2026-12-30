using System.Diagnostics;

namespace Remote;

internal interface IVirtualScreens
{
    bool Installed { get; }

    bool Alive { get; }

    bool RealMonitor();

    bool RealBeside(string device);

    HashSet<string> Virtual();

    (int Width, int Height) Size(string device);

    bool Plug();

    void Unplug();

    void Extend();

    bool SetSize(string device, int width, int height);

    bool MakePrimary(string device);

    bool HideEmpty(string device);
}

internal sealed class VirtualDisplayLogic(IVirtualScreens screens, Func<double> clock, Action<string> log)
{
    public const double GraceMs = 60000;
    private const double CheckMs = 1000;
    private const double ExtendAfterMs = 4000;
    private const double GiveUpMs = 12000;
    private const int YieldChecks = 3;

    private HashSet<string> _before = new();
    private (int Width, int Height) _size;
    private double _pluggedAt;
    private double _checkAt;
    private double _retryAt;
    private double _emptyAt = double.NegativeInfinity;
    private bool _extended;
    private bool _alone;
    private int _primaryTries;
    private int _hideTries;
    private bool _hidden;
    private bool _gaveUp;
    private int _realSeen;
    private bool _yielded;
    private int _users;

    public string Mode { get; set; } = "auto";

    public bool Plugged { get; private set; }

    public string Device { get; private set; }

    public string Error { get; private set; }

    public bool Idle => !Plugged && _users == 0 && clock() - _emptyAt >= GraceMs;

    public void Enter()
    {
        if (_users++ == 0)
            _gaveUp = _yielded = false;
        _checkAt = 0;
    }

    public void Leave()
    {
        if (--_users == 0)
            _emptyAt = clock();
    }

    public void Retry()
    {
        _gaveUp = false;
        _retryAt = _checkAt = 0;
        Error = null;
    }

    public void Tick()
    {
        double now = clock();
        bool wanted = Mode != "off" && (_users > 0 || Plugged && now - _emptyAt < GraceMs);
        if (Plugged)
        {
            if (!wanted)
            {
                Remove();
                log("가상 모니터를 껐습니다.");
                return;
            }
            if (!screens.Alive)
            {
                Remove();
                _retryAt = now + 10000;
                Error = "가상 모니터 드라이버와 연결이 끊김";
                log("가상 모니터 드라이버와 연결이 끊겨 다시 켭니다.");
                return;
            }
        }
        if (now < _checkAt)
            return;
        _checkAt = now + CheckMs;
        if (!Plugged)
        {
            if (!wanted || _gaveUp || now < _retryAt || !screens.Installed || Mode != "always" && screens.RealMonitor())
                return;
            _before = screens.Virtual();
            _alone = !screens.RealMonitor();
            _primaryTries = 0;
            _hideTries = 0;
            _realSeen = 0;
            _hidden = false;
            (int width, int height) = screens.Size(null);
            if (_size.Width == 0)
                _size = width >= 1280 && height >= 720 ? (width, height) : (1920, 1080);
            if (!screens.Plug())
            {
                screens.Unplug();
                _retryAt = now + 10000;
                Error = "가상 모니터 드라이버가 응답하지 않음";
                return;
            }
            Plugged = true;
            _pluggedAt = now;
            _extended = false;
            return;
        }
        if (Device != null)
        {
            (int width, int height) = screens.Size(Device);
            if (width > 0)
                _size = (width, height);
            if (Mode == "auto" && !_yielded && screens.RealBeside(Device))
            {
                if (++_realSeen < YieldChecks)
                    return;
                _yielded = true;
                Remove();
                log("진짜 모니터가 연결되어 가상 모니터를 껐습니다.");
                return;
            }
            _realSeen = 0;
            BecomePrimary();
            HideEmpty();
            return;
        }
        string found = screens.Virtual().FirstOrDefault(d => !_before.Contains(d));
        if (found != null)
        {
            Device = found;
            Error = null;
            if (!screens.SetSize(found, _size.Width, _size.Height) && _size != (1920, 1080))
                screens.SetSize(found, 1920, 1080);
            log($"가상 모니터를 켰습니다 ({_size.Width}×{_size.Height}, 60Hz).");
            BecomePrimary();
        }
        else if (now - _pluggedAt > GiveUpMs)
        {
            Remove();
            _gaveUp = true;
            Error = "가상 모니터가 윈도우에 나타나지 않음";
            log("가상 모니터가 윈도우에 나타나지 않아 껐습니다.");
        }
        else if (!_extended && now - _pluggedAt > ExtendAfterMs)
        {
            _extended = true;
            screens.Extend();
        }
    }

    private void BecomePrimary()
    {
        if (!_alone || _primaryTries >= 5)
            return;
        _primaryTries++;
        if (screens.MakePrimary(Device))
        {
            _alone = false;
            _hideTries = 3;
            log("진짜 모니터가 없어 가상 모니터를 주 모니터로 씁니다.");
        }
        else if (_primaryTries == 5)
        {
            Error = "가상 모니터를 주 모니터로 바꾸지 못함";
            log("가상 모니터를 주 모니터로 바꾸지 못했습니다. 모니터 메뉴에서 직접 고르세요.");
        }
    }

    private void HideEmpty()
    {
        if (_hidden || _hideTries == 0)
            return;
        _hideTries--;
        _hidden = screens.HideEmpty(Device);
        if (_hidden)
            log("모니터가 없는 빈 화면을 껐습니다. 이제 화면은 가상 모니터 하나입니다.");
        else if (_hideTries == 0)
            log("모니터가 없는 빈 화면을 끄지 못해 모니터가 2개로 보입니다.");
    }

    private void Remove()
    {
        if (_hidden)
        {
            _hidden = false;
            screens.Extend();
        }
        screens.Unplug();
        Plugged = false;
        Device = null;
    }
}

internal static class VirtualDisplay
{
    private static readonly object Gate = new();
    private static readonly VirtualScreens Screens = new();
    private static readonly long Start = Stopwatch.GetTimestamp();
    private static readonly VirtualDisplayLogic Logic = new(Screens, () => Stopwatch.GetElapsedTime(Start).TotalMilliseconds, text => _log?.Invoke(text));
    private static Action<string> _log;
    private static AppConfig _config;
    private static bool _running;
    private static volatile bool _on;

    public static bool ValidMode(string mode) => mode is "auto" or "always" or "off";

    public static void Init(AppConfig config, Action<string> log)
    {
        lock (Gate)
        {
            _config = config;
            _log = log;
            Logic.Mode = ValidMode(config.VirtualDisplay) ? config.VirtualDisplay : "auto";
        }
    }

    public static bool On => _on;

    public static bool Installed => Screens.Installed;

    public static object State()
    {
        bool installed = Screens.Installed;
        lock (Gate)
            return new { installed, mode = Logic.Mode, on = Logic.Device != null, error = Logic.Error };
    }

    public static void SetMode(string mode)
    {
        lock (Gate)
        {
            Logic.Mode = mode;
            Logic.Retry();
            _config.VirtualDisplay = mode;
            _config.Save();
        }
    }

    public static void Retry()
    {
        lock (Gate)
            Logic.Retry();
    }

    public static void Enter()
    {
        lock (Gate)
        {
            Logic.Enter();
            if (_running)
                return;
            _running = true;
            new Thread(Loop) { IsBackground = true, Name = "virtual-display" }.Start();
        }
    }

    public static void Leave()
    {
        lock (Gate)
            Logic.Leave();
    }

    private static void Loop()
    {
        while (true)
        {
            lock (Gate)
            {
                try
                {
                    Logic.Tick();
                }
                catch (Exception e)
                {
                    FileLog.Error("가상 모니터 오류", e);
                }
                _on = Logic.Device != null;
                if (Logic.Idle)
                {
                    _running = false;
                    return;
                }
            }
            Thread.Sleep(200);
        }
    }
}
