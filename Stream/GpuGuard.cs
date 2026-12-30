namespace Remote;

internal static class GpuGuard
{
    private const int MaxCrashes = 2;
    private static readonly object Gate = new();
    private static string _reason;
    private static bool _checked;
    private static bool _proved;
    private static int _crashes;
    private static int _running;
    private static bool _hooked;

    public static string Folder { get; set; } = AppContext.BaseDirectory;

    public static string Version { get; set; } = SystemControl.Version;

    private static string Trying => Path.Combine(Folder, "gpu.try");

    public static string Blocked
    {
        get
        {
            lock (Gate)
            {
                Check();
                return _reason;
            }
        }
    }

    private static void Check()
    {
        if (_checked)
            return;
        _checked = true;
        try
        {
            if (!File.Exists(Trying))
                return;
            string[] parts = File.ReadAllText(Trying).Split('|');
            if (parts.Length != 2 || parts[0] != Version || !int.TryParse(parts[1], out _crashes))
            {
                _crashes = 0;
                File.Delete(Trying);
                return;
            }
            if (_crashes >= MaxCrashes)
                _reason = "이 PC 에서 프로그램이 꺼진 적이 있어 끔";
        }
        catch
        {
        }
    }

    public static void Begin()
    {
        lock (Gate)
        {
            Check();
            if (_proved)
                return;
            _running++;
            if (!_hooked)
            {
                _hooked = true;
                AppDomain.CurrentDomain.ProcessExit += (_, _) => Closing(Environment.ExitCode);
            }
            try { File.WriteAllText(Trying, $"{Version}|{_crashes + 1}"); } catch { }
        }
    }

    public static void Closing(int exitCode)
    {
        lock (Gate)
        {
            if (_proved || _running == 0 || exitCode != 0)
                return;
            _running = 0;
            Restore(false);
        }
    }

    public static void End(bool proved)
    {
        lock (Gate)
        {
            if (_proved)
                return;
            _running = Math.Max(0, _running - 1);
            if (!proved && _running > 0)
                return;
            _proved = proved;
            Restore(proved);
        }
    }

    private static void Restore(bool proved)
    {
        try
        {
            if (proved || _crashes == 0)
                File.Delete(Trying);
            else
                File.WriteAllText(Trying, $"{Version}|{_crashes}");
        }
        catch
        {
        }
    }

    public static void Reset()
    {
        lock (Gate)
        {
            _checked = _proved = false;
            _crashes = _running = 0;
            _reason = null;
        }
    }
}
