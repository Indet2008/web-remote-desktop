using System.Diagnostics;

namespace Remote;

internal static class ProcessList
{
    private static readonly object Lock = new();
    private static Dictionary<int, (TimeSpan Cpu, DateTime At)> _prev = new();
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "System", "Idle", "smss", "csrss", "wininit", "winlogon", "services", "lsass", "lsaiso", "svchost", "fontdrvhost", "Registry", "Memory Compression", "dwm"
    };

    public sealed record Item(int Pid, string Name, string Title, long Memory, double? Cpu, bool App);

    public static List<Item> List()
    {
        DateTime now = DateTime.UtcNow;
        Dictionary<int, (TimeSpan, DateTime)> next = new();
        List<Item> items = new();
        int cores = Environment.ProcessorCount;
        lock (Lock)
        {
            foreach (Process p in Process.GetProcesses())
            {
                using (p)
                {
                    try
                    {
                        double? cpu = null;
                        try
                        {
                            TimeSpan t = p.TotalProcessorTime;
                            next[p.Id] = (t, now);
                            if (_prev.TryGetValue(p.Id, out var old) && now > old.At)
                                cpu = Math.Round(Math.Clamp((t - old.Cpu).TotalMilliseconds / (now - old.At).TotalMilliseconds / cores * 100, 0, 100), 1);
                        }
                        catch
                        {
                        }
                        string title = "";
                        try { title = p.MainWindowTitle ?? ""; } catch { }
                        long mem = 0;
                        try { mem = p.WorkingSet64; } catch { }
                        items.Add(new Item(p.Id, p.ProcessName, title, mem, cpu, title.Length > 0));
                    }
                    catch
                    {
                    }
                }
            }
            _prev = next;
        }
        return items.OrderByDescending(i => i.Cpu ?? 0).ThenByDescending(i => i.Memory).ToList();
    }

    public static string Kill(int pid)
    {
        if (pid <= 4 || pid == Environment.ProcessId)
            return "이 프로세스는 끌 수 없습니다.";
        try
        {
            using Process p = Process.GetProcessById(pid);
            if (Protected.Contains(p.ProcessName))
                return $"{p.ProcessName} 은(는) Windows 핵심 프로세스라 끌 수 없습니다.";
            p.Kill(!p.ProcessName.Equals("explorer", StringComparison.OrdinalIgnoreCase));
            p.WaitForExit(3000);
            return null;
        }
        catch (ArgumentException)
        {
            return "이미 종료된 프로세스입니다.";
        }
        catch (Exception e)
        {
            return e.Message;
        }
    }

    public static string Name(int pid)
    {
        try
        {
            using Process p = Process.GetProcessById(pid);
            return p.ProcessName;
        }
        catch
        {
            return pid.ToString();
        }
    }
}
