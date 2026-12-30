using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.ServiceProcess;
using Microsoft.Win32;

namespace Remote;

internal sealed class SecureService : ServiceBase
{
    public const string Name = "RemoteSecure";

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct STARTUPINFO
    {
        public int cb;
        public string lpReserved;
        public string lpDesktop;
        public string lpTitle;
        public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
        public short wShowWindow, cbReserved2;
        public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROCESS_INFORMATION
    {
        public IntPtr hProcess, hThread;
        public int dwProcessId, dwThreadId;
    }

    [DllImport("kernel32.dll")]
    private static extern int WTSGetActiveConsoleSessionId();

    [DllImport("kernel32.dll")]
    private static extern bool CloseHandle(IntPtr handle);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(IntPtr process, uint access, out IntPtr token);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DuplicateTokenEx(IntPtr token, uint access, IntPtr attributes, int level, int type, out IntPtr copy);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool SetTokenInformation(IntPtr token, int infoClass, ref int info, int length);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool CreateProcessAsUserW(IntPtr token, string app, System.Text.StringBuilder command, IntPtr processAttributes, IntPtr threadAttributes, bool inherit, uint flags, IntPtr environment, string folder, ref STARTUPINFO startup, out PROCESS_INFORMATION info);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenSCManagerW(string machine, string database, uint access);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateServiceW(IntPtr manager, string name, string display, uint access, uint type, uint start, uint error, string path, string group, IntPtr tag, string dependencies, string account, string password);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr OpenServiceW(IntPtr manager, string name, uint access);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool DeleteService(IntPtr service);

    [DllImport("advapi32.dll")]
    private static extern bool CloseServiceHandle(IntPtr handle);

    private readonly ManualResetEvent _stop = new(false);
    private Thread _worker;
    private Process _helper;
    private int _session = -1;

    public SecureService() => ServiceName = Name;

    protected override void OnStart(string[] args)
    {
        _worker = new Thread(Watch) { IsBackground = true };
        _worker.Start();
    }

    protected override void OnStop()
    {
        _stop.Set();
        _worker?.Join(5000);
        KillHelper();
    }

    private void Watch()
    {
        string last = null;
        int wait = 0;
        while (!_stop.WaitOne(wait))
        {
            wait = 2000;
            try
            {
                int session = WTSGetActiveConsoleSessionId();
                if (session <= 0)
                    continue;
                if (_helper is { HasExited: false } && _session == session)
                    continue;
                KillHelper();
                _helper = Launch(session);
                _session = session;
                last = null;
            }
            catch (Exception e)
            {
                wait = 10000;
                if (last == e.Message)
                    continue;
                last = e.Message;
                try { File.WriteAllText(ErrorFile, $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {e.Message}"); } catch { }
            }
        }
    }

    private void KillHelper()
    {
        try
        {
            if (_helper is { HasExited: false })
            {
                _helper.Kill();
                _helper.WaitForExit(3000);
            }
        }
        catch
        {
        }
        _helper?.Dispose();
        _helper = null;
    }

    private static Process Launch(int session)
    {
        IntPtr token = IntPtr.Zero, copy = IntPtr.Zero;
        try
        {
            if (!OpenProcessToken(Native.GetCurrentProcess(), 0x000B, out token)
                || !DuplicateTokenEx(token, 0x02000000, IntPtr.Zero, 2, 1, out copy)
                || !SetTokenInformation(copy, 12, ref session, 4))
                throw new Win32Exception();
            STARTUPINFO si = new() { cb = Marshal.SizeOf<STARTUPINFO>(), lpDesktop = "winsta0\\default" };
            string exe = Environment.ProcessPath;
            if (!CreateProcessAsUserW(copy, exe, new($"\"{exe}\" --secure-helper {Environment.ProcessId}"), IntPtr.Zero, IntPtr.Zero, false, 0x08000000, IntPtr.Zero, Folder, ref si, out PROCESS_INFORMATION pi))
                throw new Win32Exception();
            try
            {
                return Process.GetProcessById(pi.dwProcessId);
            }
            finally
            {
                CloseHandle(pi.hThread);
                CloseHandle(pi.hProcess);
            }
        }
        finally
        {
            if (copy != IntPtr.Zero) CloseHandle(copy);
            if (token != IntPtr.Zero) CloseHandle(token);
        }
    }

    private static string Folder => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), Name);

    private static string Exe => Path.Combine(Folder, Name + ".exe");

    private static string RuntimeFolder => Path.Combine(Folder, "runtime");

    private static string ErrorFile => Path.Combine(Folder, "last-error.txt");

    private static string VersionFile => Path.Combine(Folder, "version.txt");

    private static readonly object SetupGate = new();

    public static bool Installed
    {
        get
        {
            using RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Name);
            return key?.GetValue("ImagePath") != null;
        }
    }

    public static string Problem()
    {
        if (!Installed)
            return null;
        try
        {
            using ServiceController s = new(Name);
            if (s.Status != ServiceControllerStatus.Running)
                return "잠금 화면 도우미 서비스가 멈춰 있습니다. 껐다가 다시 켜 보세요.";
        }
        catch (Exception e)
        {
            return $"잠금 화면 도우미 상태를 확인하지 못했습니다: {e.Message}";
        }
        if (SecureDesktop.Reachable())
            return null;
        string detail = null;
        try { detail = File.Exists(ErrorFile) ? File.ReadAllText(ErrorFile) : null; } catch { }
        return "서비스는 켜져 있지만 도우미가 응답하지 않습니다." + (string.IsNullOrWhiteSpace(detail) ? "" : $" ({detail})");
    }

    public static void Install()
    {
        if (!SystemStats.IsAdmin)
            throw new InvalidOperationException("Remote 를 관리자 권한으로 실행해야 켤 수 있습니다.");
        lock (SetupGate)
        {
            StopService();
            Directory.CreateDirectory(Folder);
            if (Directory.Exists(RuntimeFolder))
                Retry(() => Directory.Delete(RuntimeFolder, true));
            if (File.Exists(ErrorFile))
                File.Delete(ErrorFile);
            try
            {
                Retry(() => File.Copy(Environment.ProcessPath, Exe, true));
            }
            catch
            {
                StartAgain();
                throw;
            }
            IntPtr manager = OpenSCManagerW(null, null, 0x0003);
            if (manager == IntPtr.Zero)
                throw new Win32Exception();
            try
            {
                if (!Installed)
                {
                    IntPtr created = CreateServiceW(manager, Name, Lang.T("Remote 잠금 화면 도우미"), 0xF01FF, 0x10, 2, 1, $"\"{Exe}\" --secure-service", null, IntPtr.Zero, null, null, null);
                    if (created == IntPtr.Zero)
                        throw new Win32Exception();
                    CloseServiceHandle(created);
                }
            }
            finally
            {
                CloseServiceHandle(manager);
            }
            using (RegistryKey key = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\" + Name, true))
            {
                key.SetValue("Environment", new[] { $"DOTNET_BUNDLE_EXTRACT_BASE_DIR={RuntimeFolder}" }, RegistryValueKind.MultiString);
                key.SetValue("Description", Lang.T("Remote 에서 Windows 잠금 화면과 UAC 확인 창을 보고 조작할 수 있게 합니다."));
            }
            using (Process p = Process.Start(new ProcessStartInfo("sc.exe", $"failure {Name} reset= 86400 actions= restart/5000/restart/5000/restart/30000") { UseShellExecute = false, CreateNoWindow = true }))
                p.WaitForExit(10000);
            using ServiceController s = new(Name);
            s.Start();
            s.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(30));
            File.WriteAllText(VersionFile, SystemControl.Version);
        }
        for (int i = 0; i < 20 && !SecureDesktop.Reachable(); i++)
            Thread.Sleep(500);
    }

    public static void Uninstall()
    {
        if (!SystemStats.IsAdmin)
            throw new InvalidOperationException("Remote 를 관리자 권한으로 실행해야 끌 수 있습니다.");
        lock (SetupGate)
        {
            StopService();
            IntPtr manager = OpenSCManagerW(null, null, 0x0001);
            if (manager == IntPtr.Zero)
                throw new Win32Exception();
            try
            {
                IntPtr service = OpenServiceW(manager, Name, 0x10000);
                if (service != IntPtr.Zero)
                {
                    bool ok = DeleteService(service);
                    int error = Marshal.GetLastWin32Error();
                    CloseServiceHandle(service);
                    if (!ok && error != 1072)
                        throw new Win32Exception(error);
                }
            }
            finally
            {
                CloseServiceHandle(manager);
            }
            try
            {
                if (Directory.Exists(RuntimeFolder))
                    Retry(() => Directory.Delete(RuntimeFolder, true));
                Retry(() => File.Delete(Exe));
                File.Delete(ErrorFile);
                File.Delete(VersionFile);
                Directory.Delete(Folder);
            }
            catch
            {
            }
        }
    }

    public static void Refresh(Action<string> log) => Task.Run(() =>
    {
        try
        {
            if (!Installed || !SystemStats.IsAdmin)
                return;
            if (File.Exists(Exe) && File.Exists(VersionFile) && File.ReadAllText(VersionFile) == SystemControl.Version)
                return;
            Install();
            log($"잠금 화면 도우미를 v{SystemControl.Version} 로 바꿨습니다.");
        }
        catch (Exception e)
        {
            log($"잠금 화면 도우미를 새 버전으로 바꾸지 못했습니다: {e.Message}");
        }
    });

    private static void StartAgain()
    {
        try
        {
            if (!Installed)
                return;
            using ServiceController s = new(Name);
            s.Start();
        }
        catch
        {
        }
    }

    private static void StopService()
    {
        if (!Installed)
            return;
        using ServiceController s = new(Name);
        if (s.Status == ServiceControllerStatus.Stopped)
            return;
        if (s.Status != ServiceControllerStatus.StopPending)
            s.Stop();
        s.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromSeconds(20));
    }

    private static void Retry(Action action)
    {
        for (int i = 0; ; i++)
        {
            try
            {
                action();
                return;
            }
            catch when (i < 15)
            {
                Thread.Sleep(400);
            }
        }
    }
}
