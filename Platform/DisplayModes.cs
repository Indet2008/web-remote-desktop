using System.Runtime.InteropServices;

namespace Remote;

internal static class DisplayModes
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const int DM_PELSWIDTH = 0x80000;
    private const int DM_PELSHEIGHT = 0x100000;
    private const int DM_DISPLAYFREQUENCY = 0x400000;
    private const int CDS_UPDATEREGISTRY = 0x1;
    private const int CDS_TEST = 0x2;
    private const int CDS_SET_PRIMARY = 0x10;
    private const int CDS_NORESET = 0x10000000;
    private const int DM_POSITION = 0x20;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public short dmSpecVersion;
        public short dmDriverVersion;
        public short dmSize;
        public short dmDriverExtra;
        public int dmFields;
        public int dmPositionX;
        public int dmPositionY;
        public int dmDisplayOrientation;
        public int dmDisplayFixedOutput;
        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public short dmLogPixels;
        public int dmBitsPerPel;
        public int dmPelsWidth;
        public int dmPelsHeight;
        public int dmDisplayFlags;
        public int dmDisplayFrequency;
        public int dmICMMethod;
        public int dmICMIntent;
        public int dmMediaType;
        public int dmDitherType;
        public int dmReserved1;
        public int dmReserved2;
        public int dmPanningWidth;
        public int dmPanningHeight;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplaySettingsW(string device, int mode, ref DEVMODE devMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int ChangeDisplaySettingsExW(string device, ref DEVMODE devMode, IntPtr hwnd, int flags, IntPtr param);

    [DllImport("user32.dll", EntryPoint = "ChangeDisplaySettingsExW", CharSet = CharSet.Unicode)]
    private static extern int ApplyDisplaySettings(string device, IntPtr devMode, IntPtr hwnd, int flags, IntPtr param);

    private static DEVMODE New() => new() { dmSize = (short)Marshal.SizeOf<DEVMODE>() };

    public static (int Width, int Height) Current
    {
        get
        {
            DEVMODE dm = New();
            return EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm) ? (dm.dmPelsWidth, dm.dmPelsHeight) : (0, 0);
        }
    }

    public static (int Width, int Height) SizeOf(string device)
    {
        DEVMODE dm = New();
        return EnumDisplaySettingsW(device, ENUM_CURRENT_SETTINGS, ref dm) ? (dm.dmPelsWidth, dm.dmPelsHeight) : (0, 0);
    }

    public static int? HzAt(System.Drawing.Rectangle region)
    {
        for (int i = 1; i <= 16; i++)
        {
            DEVMODE dm = New();
            if (EnumDisplaySettingsW($@"\\.\DISPLAY{i}", ENUM_CURRENT_SETTINGS, ref dm) && dm.dmPelsWidth == region.Width && dm.dmPelsHeight == region.Height && dm.dmPositionX == region.X && dm.dmPositionY == region.Y)
                return dm.dmDisplayFrequency;
        }
        return null;
    }

    public static bool SetOn(string device, int width, int height, int hz)
    {
        DEVMODE dm = New();
        if (!EnumDisplaySettingsW(device, ENUM_CURRENT_SETTINGS, ref dm))
            return false;
        dm.dmPelsWidth = width;
        dm.dmPelsHeight = height;
        dm.dmDisplayFrequency = hz;
        dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_DISPLAYFREQUENCY;
        return ChangeDisplaySettingsExW(device, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero) is 0 or 1;
    }

    private static int _changes;

    public static int Changes => Volatile.Read(ref _changes);

    public static bool MakePrimary(string device, List<string> active)
    {
        Dictionary<string, DEVMODE> modes = new();
        foreach (string name in active)
        {
            DEVMODE dm = New();
            if (EnumDisplaySettingsW(name, ENUM_CURRENT_SETTINGS, ref dm))
                modes[name] = dm;
        }
        if (!modes.TryGetValue(device, out DEVMODE main))
            return false;
        if (main.dmPositionX == 0 && main.dmPositionY == 0)
            return true;
        foreach (string name in modes.Keys.OrderByDescending(n => n == device))
        {
            DEVMODE dm = modes[name];
            dm.dmPositionX -= main.dmPositionX;
            dm.dmPositionY -= main.dmPositionY;
            dm.dmFields = DM_POSITION;
            int flags = CDS_UPDATEREGISTRY | CDS_NORESET | (name == device ? CDS_SET_PRIMARY : 0);
            if (ChangeDisplaySettingsExW(name, ref dm, IntPtr.Zero, flags, IntPtr.Zero) is not (0 or 1))
                return false;
        }
        if (ApplyDisplaySettings(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero) is not (0 or 1))
            return false;
        Interlocked.Increment(ref _changes);
        DEVMODE after = New();
        return EnumDisplaySettingsW(device, ENUM_CURRENT_SETTINGS, ref after) && after.dmPositionX == 0 && after.dmPositionY == 0;
    }

    public static void Detach(string device, bool save)
    {
        DEVMODE dm = New();
        dm.dmFields = DM_POSITION | DM_PELSWIDTH | DM_PELSHEIGHT;
        ChangeDisplaySettingsExW(device, ref dm, IntPtr.Zero, save ? CDS_UPDATEREGISTRY | CDS_NORESET : 0, IntPtr.Zero);
        if (save)
            ApplyDisplaySettings(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
        Interlocked.Increment(ref _changes);
    }

    public static List<(int Width, int Height)> List()
    {
        HashSet<(int, int)> seen = [];
        DEVMODE dm = New();
        for (int i = 0; EnumDisplaySettingsW(null, i, ref dm); i++)
        {
            if (dm.dmBitsPerPel >= 32 && dm.dmPelsWidth >= 800 && dm.dmPelsHeight >= 600)
                seen.Add((dm.dmPelsWidth, dm.dmPelsHeight));
            dm = New();
        }
        var cur = Current;
        if (cur.Width > 0)
            seen.Add(cur);
        return seen.OrderByDescending(m => m.Item1 * m.Item2).ThenByDescending(m => m.Item1).ToList();
    }

    public static string Set(int width, int height)
    {
        if (!List().Contains((width, height)))
            return "이 PC 에서 쓸 수 없는 해상도입니다";
        DEVMODE dm = New();
        if (!EnumDisplaySettingsW(null, ENUM_CURRENT_SETTINGS, ref dm))
            return "현재 해상도를 읽지 못했습니다";
        dm.dmPelsWidth = width;
        dm.dmPelsHeight = height;
        dm.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT;
        int test = ChangeDisplaySettingsExW(null, ref dm, IntPtr.Zero, CDS_TEST, IntPtr.Zero);
        if (test != 0)
            return $"해상도를 바꿀 수 없습니다 (코드 {test})";
        int result = ChangeDisplaySettingsExW(null, ref dm, IntPtr.Zero, CDS_UPDATEREGISTRY, IntPtr.Zero);
        return result is 0 or 1 ? null : $"해상도를 바꾸지 못했습니다 (코드 {result})";
    }
}
