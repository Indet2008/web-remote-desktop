using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32;

namespace Remote;

internal static class SystemControl
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunName = "Remote";

    public static string Version => Assembly.GetExecutingAssembly().GetName().Version?.ToString(3) ?? "0.0.0";

    public static string ExePath => Environment.ProcessPath;

    [DllImport("powrprof.dll", SetLastError = true)]
    private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);

    [DllImport("user32.dll")]
    private static extern bool LockWorkStation();

    public static string RestartSelf()
    {
        try
        {
            Run("cmd.exe", $"/c ping 127.0.0.1 -n 4 >nul & start \"Remote\" /min \"{ExePath}\"");
        }
        catch (Exception e)
        {
            if (!TaskRegistered)
                return $"다시 켜는 프로그램을 실행하지 못했고 자동 실행 작업도 없어 종료하지 않았습니다 ({e.Message}).";
        }
        Task.Delay(800).ContinueWith(_ => Environment.Exit(0));
        return null;
    }

    private static void Shutdown(bool reboot)
    {
        try
        {
            if (RunWait("shutdown.exe", reboot ? "/r /f /t 3" : "/s /f /t 3") is 0 or 1115 or 1190 or -1)
                return;
        }
        catch
        {
        }
        if (Native.OpenProcessToken(Native.GetCurrentProcess(), 0x0028, out IntPtr token)
            && Native.LookupPrivilegeValue(null, "SeShutdownPrivilege", out long luid))
        {
            Native.TOKEN_PRIVILEGES tp = new() { Count = 1, Luid = luid, Attributes = 2 };
            Native.AdjustTokenPrivileges(token, false, ref tp, 0, IntPtr.Zero, IntPtr.Zero);
        }
        if (!Native.InitiateSystemShutdownEx(null, null, 3, true, reboot, 0x80000000))
            throw new InvalidOperationException("Windows 종료 명령이 거부됐습니다.");
    }

    public static bool Power(string action)
    {
        switch (action)
        {
            case "shutdown":
                Shutdown(false);
                return true;
            case "restart":
                Shutdown(true);
                return true;
            case "sleep":
                Task.Delay(1500).ContinueWith(_ => SetSuspendState(false, false, false));
                return true;
            case "lock":
                return LockWorkStation();
            default:
                return false;
        }
    }

    private const string TaskName = "Remote";

    public static bool AutoStart
    {
        get
        {
            using RegistryKey key = Registry.CurrentUser.OpenSubKey(RunKey);
            bool run = key?.GetValue(RunName) is string v && v.Contains(ExePath, StringComparison.OrdinalIgnoreCase);
            try
            {
                return run || TaskExists();
            }
            catch
            {
                return run;
            }
        }
        set
        {
            using (RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey))
                key.DeleteValue(RunName, false);
            if (TaskExists())
                RunWait("schtasks.exe", $"/Delete /TN \"{TaskName}\" /F");
            if (!value)
                return;
            if (SystemStats.IsAdmin)
            {
                string exe = ExePath.Replace("'", "''");
                string script = string.Join(" ",
                    $"$exe = '{exe}';",
                    "$user = [System.Security.Principal.WindowsIdentity]::GetCurrent().Name;",
                    "$action = New-ScheduledTaskAction -Execute $exe -WorkingDirectory (Split-Path $exe);",
                    "$trigger = New-ScheduledTaskTrigger -AtLogOn -User $user; $trigger.Delay = 'PT20S';",
                    "$repeat = New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 5);",
                    "$principal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest;",
                    "$settings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -ExecutionTimeLimit ([TimeSpan]::Zero) -RestartCount 999 -RestartInterval (New-TimeSpan -Minutes 1) -MultipleInstances IgnoreNew -StartWhenAvailable;",
                    $"Register-ScheduledTask -TaskName '{TaskName}' -Action $action -Trigger @($trigger, $repeat) -Principal $principal -Settings $settings -Force | Out-Null");
                string encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
                if (RunWait("powershell.exe", $"-NoProfile -NonInteractive -ExecutionPolicy Bypass -EncodedCommand {encoded}") != 0)
                    throw new InvalidOperationException("작업 스케줄러 등록에 실패했습니다.");
            }
            else
            {
                using RegistryKey key = Registry.CurrentUser.CreateSubKey(RunKey);
                key.SetValue(RunName, $"\"{ExePath}\"");
            }
        }
    }

    public static bool TaskRegistered => File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "Tasks", TaskName));

    private static bool TaskExists() => RunWait("schtasks.exe", $"/Query /TN \"{TaskName}\"") == 0;

    private static int RunWait(string file, string args)
    {
        using Process p = Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = false, CreateNoWindow = true });
        p.WaitForExit(30000);
        return p.HasExited ? p.ExitCode : -1;
    }

    public static IEnumerable<object> Adapters() =>
        NetworkInterface.GetAllNetworkInterfaces()
            .Where(n => n.OperationalStatus == OperationalStatus.Up
                && n.NetworkInterfaceType is NetworkInterfaceType.Ethernet or NetworkInterfaceType.Wireless80211)
            .Select(n => new
            {
                name = n.Name,
                wired = n.NetworkInterfaceType == NetworkInterfaceType.Ethernet,
                mac = string.Join("-", n.GetPhysicalAddress().GetAddressBytes().Select(b => b.ToString("X2"))),
                ip = n.GetIPProperties().UnicastAddresses
                    .FirstOrDefault(a => a.Address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.Address.ToString(),
            });

    private static readonly object UpdateGate = new();
    private static bool _updating;

    public static string ApplyUpdate(byte[] exe, string expectedSha256, string version)
    {
        if (exe.Length < 1024 * 1024 || exe[0] != 'M' || exe[1] != 'Z')
            return "올바른 Windows 실행 파일(exe)이 아닙니다.";

        if (!string.IsNullOrWhiteSpace(expectedSha256)
            && !Convert.ToHexString(SHA256.HashData(exe)).Equals(expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
            return "파일 해시가 일치하지 않습니다.";

        string current = ExePath;
        string staged = current + ".new";
        string old = current + ".old";
        lock (UpdateGate)
        {
            if (_updating)
                return "이미 업데이트를 진행 중입니다.";
            try
            {
                UpdateWatch.Begin(current);
                File.WriteAllBytes(staged, exe);
                if (File.Exists(old))
                    File.Delete(old);
                File.Move(current, old);
                try
                {
                    File.Move(staged, current);
                }
                catch
                {
                    File.Move(old, current);
                    throw;
                }
            }
            catch (Exception e)
            {
                try { File.Delete(staged); } catch { }
                return $"새 버전 파일로 교체하지 못했습니다: {e.Message}";
            }
            _updating = true;
        }

        try
        {
            bool strict = System.Version.TryParse(version, out Version v) && v >= new Version(2, 1, 0);
            ProcessStartInfo watch = new(old) { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Path.GetDirectoryName(current) };
            foreach (string a in new[] { UpdateWatch.Flag, current, Environment.ProcessId.ToString(), strict ? "strict" : "" })
                watch.ArgumentList.Add(a);
            try { Process.Start(watch); }
            catch { Run("cmd.exe", $"/c ping 127.0.0.1 -n 4 >nul & start \"Remote\" /min \"{current}\""); }
        }
        catch (Exception e)
        {
            return $"새 버전 파일은 교체했지만 자동 재시작을 하지 못했습니다 ({e.GetType().Name} {e.Message}). Remote 를 직접 껐다 켜면 새 버전으로 실행됩니다.";
        }
        Task.Delay(800).ContinueWith(_ => Environment.Exit(0));
        return null;
    }

    private static void Run(string file, string args)
    {
        try
        {
            Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = false, CreateNoWindow = true });
        }
        catch
        {
            Process.Start(new ProcessStartInfo(file, args) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Hidden });
        }
    }
}
