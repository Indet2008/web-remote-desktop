using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace Remote;

internal sealed unsafe class VirtualScreens : IVirtualScreens
{
    private const uint Add = 0x0022e004;
    private const uint RemoveOne = 0x0022a008;
    private const uint Update = 0x0022a00c;
    private const string MonitorId = "PSCCDD0";
    private const int DeadAfter = 10;
    private static readonly Guid Adapter = new("00b41627-04c4-429e-a26e-0265cf50c8fa");

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDevice
    {
        public int Size;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Name;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Text;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Id;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Key;
    }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool EnumDisplayDevicesW(string device, uint index, ref DisplayDevice info, uint flags);

    [DllImport("user32.dll")]
    private static extern int SetDisplayConfig(uint paths, IntPtr path, uint modes, IntPtr mode, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_List_SizeW(out uint length, in Guid type, string device, uint flags);

    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    private static extern int CM_Get_Device_Interface_ListW(in Guid type, string device, [Out] char[] buffer, uint length, uint flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint disposition, uint flags, IntPtr template);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint code, byte* input, uint inputSize, byte* output, uint outputSize, IntPtr returned, NativeOverlapped* overlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResultEx(SafeFileHandle device, NativeOverlapped* overlapped, out uint bytes, uint timeout, bool alertable);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetOverlappedResult(SafeFileHandle device, NativeOverlapped* overlapped, out uint bytes, bool wait);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CancelIoEx(SafeFileHandle device, NativeOverlapped* overlapped);

    private SafeFileHandle _handle;
    private int _index = -1;
    private Thread _pinger;
    private volatile bool _stop;
    private volatile int _fails;

    public bool Installed => DevicePath() != null;

    public bool Alive => _fails < DeadAfter;

    private static string DevicePath()
    {
        try
        {
            if (CM_Get_Device_Interface_List_SizeW(out uint length, Adapter, null, 0) != 0 || length < 2)
                return null;
            char[] buffer = new char[length];
            if (CM_Get_Device_Interface_ListW(Adapter, null, buffer, length, 0) != 0)
                return null;
            string first = new string(buffer).Split('\0')[0];
            return first.Length == 0 ? null : first;
        }
        catch
        {
            return null;
        }
    }

    private static DisplayDevice New() => new() { Size = Marshal.SizeOf<DisplayDevice>() };

    private static List<(string Device, string Monitor)> Active()
    {
        List<(string, string)> list = new();
        DisplayDevice adapter = New();
        for (uint i = 0; EnumDisplayDevicesW(null, i, ref adapter, 0); i++, adapter = New())
        {
            if ((adapter.Flags & 1) == 0)
                continue;
            DisplayDevice monitor = New();
            for (uint m = 0; EnumDisplayDevicesW(adapter.Name, m, ref monitor, 0); m++, monitor = New())
                if ((monitor.Flags & 1) != 0)
                    list.Add((adapter.Name, monitor.Id ?? ""));
        }
        return list;
    }

    private static List<string> Attached()
    {
        List<string> list = new();
        DisplayDevice adapter = New();
        for (uint i = 0; EnumDisplayDevicesW(null, i, ref adapter, 0); i++, adapter = New())
            if ((adapter.Flags & 1) != 0)
                list.Add(adapter.Name);
        return list;
    }

    private static List<string> Empty(string keep)
    {
        HashSet<string> real = Active().Where(m => Real(m.Monitor)).Select(m => m.Device).ToHashSet();
        return Attached().Where(d => d != keep && !real.Contains(d)).ToList();
    }

    public bool HideEmpty(string device)
    {
        foreach (bool save in new[] { false, true })
        {
            foreach (string empty in Empty(device))
            {
                if (!Attached().Contains(device))
                    break;
                DisplayModes.Detach(empty, save);
            }
            Thread.Sleep(300);
            if (!Attached().Contains(device))
            {
                Extend();
                return false;
            }
            if (Empty(device).Count == 0)
                return true;
        }
        return false;
    }

    public static bool Real(string monitorId) =>
        monitorId.StartsWith(@"MONITOR\", StringComparison.OrdinalIgnoreCase) && !monitorId.StartsWith(@"MONITOR\Default_Monitor", StringComparison.OrdinalIgnoreCase);

    public bool RealBeside(string device) =>
        Active().Any(m => m.Device != device && Real(m.Monitor) && !m.Monitor.Contains(MonitorId, StringComparison.OrdinalIgnoreCase));

    public bool RealMonitor() => Active().Any(m => Real(m.Monitor));

    public HashSet<string> Virtual() => Active().Where(m => m.Monitor.Contains(MonitorId, StringComparison.OrdinalIgnoreCase)).Select(m => m.Device).ToHashSet();

    public (int Width, int Height) Size(string device) => DisplayModes.SizeOf(device);

    public bool SetSize(string device, int width, int height) => DisplayModes.SetOn(device, width, height, 60);

    public bool MakePrimary(string device) => DisplayModes.MakePrimary(device, Attached());

    public void Extend() => SetDisplayConfig(0, IntPtr.Zero, 0, IntPtr.Zero, 0x80 | 0x4);

    public bool Plug()
    {
        string path = DevicePath();
        if (path == null)
            return false;
        SafeFileHandle handle = CreateFileW(path, 0xC0000000, 3, IntPtr.Zero, 3, 0x80 | 0x20000000 | 0x40000000 | 0x80000000, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            handle.Dispose();
            return false;
        }
        _handle = handle;
        _fails = 0;
        _stop = false;
        if (!Control(handle, Add, 0, 5000, out int index))
            return false;
        _index = index;
        _pinger = new Thread(() => Ping(handle)) { IsBackground = true, Name = "virtual-display-ping", Priority = ThreadPriority.AboveNormal };
        _pinger.Start();
        return true;
    }

    private void Ping(SafeFileHandle handle)
    {
        while (!_stop)
        {
            _fails = Control(handle, Update, 0, 500, out _) ? 0 : _fails + 1;
            Thread.Sleep(80);
        }
    }

    public void Unplug()
    {
        SafeFileHandle handle = _handle;
        if (handle == null)
            return;
        if (_index >= 0)
        {
            Control(handle, RemoveOne, (ushort)((_index & 0xFF) << 8 | _index >> 8 & 0xFF), 2000, out _);
            Control(handle, Update, 0, 500, out _);
        }
        _stop = true;
        _pinger?.Join(3000);
        _pinger = null;
        _index = -1;
        _handle = null;
        handle.Dispose();
    }

    private static bool Control(SafeFileHandle handle, uint code, ushort data, uint timeout, out int result)
    {
        result = 0;
        using ManualResetEvent done = new(false);
        byte* memory = (byte*)NativeMemory.AllocZeroed((nuint)(64 + sizeof(NativeOverlapped)));
        try
        {
            NativeOverlapped* overlapped = (NativeOverlapped*)(memory + 64);
            overlapped->EventHandle = done.SafeWaitHandle.DangerousGetHandle();
            *(ushort*)memory = data;
            if (!DeviceIoControl(handle, code, memory, 32, memory + 32, 4, IntPtr.Zero, overlapped) && Marshal.GetLastPInvokeError() != 997)
                return false;
            if (!GetOverlappedResultEx(handle, overlapped, out _, timeout, false))
            {
                int error = Marshal.GetLastPInvokeError();
                if (error is 258 or 996)
                {
                    CancelIoEx(handle, overlapped);
                    GetOverlappedResult(handle, overlapped, out _, true);
                }
                return false;
            }
            result = *(int*)(memory + 32);
            return true;
        }
        catch (ObjectDisposedException)
        {
            return false;
        }
        finally
        {
            NativeMemory.Free(memory);
        }
    }
}
