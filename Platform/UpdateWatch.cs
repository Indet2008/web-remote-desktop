using System.Diagnostics;
using System.Security.Cryptography;

namespace Remote;

internal static class UpdateWatch
{
    public const string Flag = "--update-watch";

    public static TimeSpan Wait { get; set; } = TimeSpan.FromSeconds(150);

    private static string OkFile(string exe) => exe + ".ok";

    private static string FailedFile(string exe) => exe + ".failed";

    public static void Begin(string exe)
    {
        File.Delete(OkFile(exe));
    }

    public static void Healthy(string exe)
    {
        if (!File.Exists(exe + ".old"))
            return;
        try { File.WriteAllText(OkFile(exe), ""); } catch { }
        _ = Task.Run(async () =>
        {
            string old = exe + ".old";
            for (int i = 0; i < 60 && File.Exists(old); i++)
            {
                try { File.Delete(old); }
                catch { await Task.Delay(1000); }
            }
        });
    }

    public static bool FailedBefore(string exe, string sha256)
    {
        try
        {
            return !string.IsNullOrWhiteSpace(sha256) && File.Exists(FailedFile(exe))
                && File.ReadAllText(FailedFile(exe)).Trim().Equals(sha256.Trim(), StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static int Run(string exe, int parentPid, bool strict)
    {
        try
        {
            using Process parent = Process.GetProcessById(parentPid);
            parent.WaitForExit(30000);
        }
        catch
        {
        }
        Thread.Sleep(1000);
        Process started;
        try
        {
            started = Start(exe);
        }
        catch
        {
            started = null;
        }
        Stopwatch time = Stopwatch.StartNew();
        while (started != null && time.Elapsed < Wait)
        {
            if (File.Exists(OkFile(exe)))
            {
                try { File.Delete(OkFile(exe)); } catch { }
                return 0;
            }
            if (started.HasExited)
            {
                if (File.Exists(OkFile(exe)) || started.ExitCode == 0)
                    return 0;
                break;
            }
            Thread.Sleep(500);
        }
        if (started != null && !started.HasExited)
        {
            if (!strict)
                return 0;
            try { started.Kill(true); started.WaitForExit(10000); } catch { }
        }
        Restore(exe);
        return 1;
    }

    private static void Restore(string exe)
    {
        string old = exe + ".old", bad = exe + ".bad";
        string home = Path.GetDirectoryName(exe) ?? ".";
        FileLog.DefaultFolder = Path.Combine(home, "logs");
        try
        {
            using System.Text.Json.JsonDocument saved = System.Text.Json.JsonDocument.Parse(File.ReadAllText(Path.Combine(home, "config.json")));
            if (saved.RootElement.TryGetProperty("LogFolder", out System.Text.Json.JsonElement folder))
                FileLog.Use(folder.GetString());
        }
        catch
        {
        }
        FileLog.Write("업데이트 실패: 새 버전이 정상으로 켜지지 않아 이전 버전으로 되돌립니다");
        try { File.WriteAllText(FailedFile(exe), Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(exe)))); } catch { }
        for (int i = 0; i < 20; i++)
        {
            try
            {
                if (File.Exists(old))
                {
                    if (File.Exists(exe))
                        File.Move(exe, bad, true);
                    File.Move(old, exe);
                }
                break;
            }
            catch
            {
                Thread.Sleep(1000);
            }
        }
        if (!File.Exists(exe) && File.Exists(bad))
            File.Move(bad, exe);
        Start(exe);
        try { File.Delete(bad); } catch { }
    }

    private static Process Start(string exe) =>
        Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true, WindowStyle = ProcessWindowStyle.Minimized, WorkingDirectory = Path.GetDirectoryName(exe) });
}
