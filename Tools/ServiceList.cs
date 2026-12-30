using System.ServiceProcess;

namespace Remote;

internal static class ServiceList
{
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
    {
        "RpcSs", "RpcEptMapper", "DcomLaunch", "LSM", "SamSs", "Winmgmt", "EventLog", "PlugPlay", "Power", "BrokerInfrastructure", "CoreMessagingRegistrar", "SystemEventsBroker", "gpsvc", "ProfSvc", "Schedule", "Dhcp", "Dnscache", "nsi", "BFE", "mpssvc", "AudioEndpointBuilder"
    };

    public sealed record Item(string Name, string Display, string Status, string Start);

    public static List<Item> List()
    {
        List<Item> items = new();
        foreach (ServiceController s in ServiceController.GetServices())
        {
            using (s)
            {
                try
                {
                    string start;
                    try { start = s.StartType.ToString(); } catch { start = "Unknown"; }
                    items.Add(new Item(s.ServiceName, s.DisplayName, s.Status.ToString(), start));
                }
                catch
                {
                }
            }
        }
        return items.OrderBy(i => i.Status == "Running" ? 0 : 1).ThenBy(i => i.Display, StringComparer.CurrentCultureIgnoreCase).ToList();
    }

    private static List<string> StartDependents(string[] dependents)
    {
        List<string> failed = new();
        foreach (string d in dependents.Reverse())
        {
            try
            {
                using ServiceController dep = new(d);
                if (dep.Status == ServiceControllerStatus.Running)
                    continue;
                dep.Start();
                dep.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(25));
            }
            catch
            {
                failed.Add(d);
            }
        }
        return failed;
    }

    private static void StartLater(string name, string[] dependents)
    {
        try
        {
            using ServiceController s = new(name);
            s.WaitForStatus(ServiceControllerStatus.Stopped, TimeSpan.FromMinutes(10));
            s.Start();
            s.WaitForStatus(ServiceControllerStatus.Running, TimeSpan.FromSeconds(60));
            List<string> failed = StartDependents(dependents);
            FileLog.Write($"늦게 멈춘 서비스를 다시 켰습니다: {name}" + (failed.Count == 0 ? "" : $" (함께 멈춘 서비스를 켜지 못함: {string.Join(", ", failed)})"));
        }
        catch (Exception e)
        {
            FileLog.Error($"늦게 멈춘 서비스를 다시 켜지 못했습니다: {name}", e);
        }
    }

    public static async Task<string> Control(string name, string action)
    {
        if (string.IsNullOrWhiteSpace(name))
            return "서비스 이름이 없습니다.";
        if (action != "start" && Protected.Contains(name))
            return $"{name} 은(는) Windows 핵심 서비스라 멈출 수 없습니다.";
        return await Task.Run(() =>
        {
            try
            {
                using ServiceController s = new(name);
                TimeSpan wait = TimeSpan.FromSeconds(25);
                switch (action)
                {
                    case "start":
                        if (s.Status != ServiceControllerStatus.Running)
                        {
                            s.Start();
                            s.WaitForStatus(ServiceControllerStatus.Running, wait);
                        }
                        return null;
                    case "stop":
                        if (s.Status != ServiceControllerStatus.Stopped)
                        {
                            s.Stop(true);
                            s.WaitForStatus(ServiceControllerStatus.Stopped, wait);
                        }
                        return null;
                    case "restart":
                        string[] dependents = s.DependentServices.Where(d => d.Status == ServiceControllerStatus.Running).Select(d => d.ServiceName).ToArray();
                        if (s.Status != ServiceControllerStatus.Stopped)
                        {
                            s.Stop(true);
                            try
                            {
                                s.WaitForStatus(ServiceControllerStatus.Stopped, wait);
                            }
                            catch (System.ServiceProcess.TimeoutException)
                            {
                                _ = Task.Run(() => StartLater(name, dependents));
                                return "멈추는 데 오래 걸리고 있습니다. 10분 안에 멈추면 자동으로 다시 켭니다. 잠시 뒤 상태를 확인하세요.";
                            }
                        }
                        s.Start();
                        s.WaitForStatus(ServiceControllerStatus.Running, wait);
                        List<string> failed = StartDependents(dependents);
                        return failed.Count == 0 ? null : $"다시 시작했지만 함께 멈춘 서비스를 켜지 못했습니다: {string.Join(", ", failed)}";
                    default:
                        return "알 수 없는 동작입니다.";
                }
            }
            catch (System.ServiceProcess.TimeoutException)
            {
                return "시간 안에 끝나지 않았습니다. 잠시 뒤 상태를 다시 확인하세요.";
            }
            catch (Exception e)
            {
                return e.InnerException?.Message ?? e.Message;
            }
        });
    }
}
