using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Remote;

if (args.Length > 0 && args[0] == "--secure-service")
{
    System.ServiceProcess.ServiceBase.Run(new SecureService());
    return;
}
if (args.Length > 0 && args[0] == "--secure-helper")
{
    Environment.ExitCode = SecureHelper.Run(args.Length > 1 ? args[1] : "");
    return;
}
if (args.Length > 3 && args[0] == UpdateWatch.Flag)
{
    Environment.ExitCode = UpdateWatch.Run(args[1], int.TryParse(args[2], out int parentPid) ? parentPid : 0, args[3] == "strict");
    return;
}
if (args.Length > 0 && args[0] == "--autostart")
{
    string language = "";
    try { language = AppConfig.Load().Language; } catch { }
    Lang.Use(language);
    Lang.Attach();
    Environment.ExitCode = AutoStartSetup(args.Length > 1 ? args[1] : "on");
    return;
}

Lang.Use("");
Lang.Attach();
FileLog.Start();
Native.SetProcessDpiAwarenessContext(new IntPtr(-4));
Console.Title = $"Remote {SystemControl.Version}";
Native.LockConsole();
Console.CancelKeyPress += (_, e) =>
{
    e.Cancel = true;
    Console.WriteLine("Ctrl+C 로는 종료되지 않습니다. 종료하려면 stop 을 입력하세요.");
};

try
{
    config = AppConfig.Load();
}
catch (ConfigException e)
{
    Fail(e.Message);
    return;
}
Lang.Use(config.Language);
if (FileLog.Use(config.LogFolder) is string logError)
    Log($"경고: 로그 폴더 {config.LogFolder} 를 쓸 수 없어 {FileLog.Folder} 에 저장합니다. {logError}");

int agentIndex = Array.IndexOf(args, "--agent");
if (agentIndex >= 0 && !SetupAgent(agentIndex + 1 < args.Length ? args[agentIndex + 1] : "", agentIndex + 2 < args.Length ? args[agentIndex + 2] : ""))
{
    try { Console.ReadKey(true); } catch { }
    return;
}
bool accountTool = args.Contains("--add-user") || args.Contains("--reset-2fa") || args.Contains("--delete-user");
if (!accountTool && !SingleInstance.Acquire(SystemControl.ExePath, TimeSpan.FromSeconds(5)))
{
    Console.WriteLine("Remote 가 이미 실행 중입니다. 작업 표시줄 오른쪽 아래 트레이 아이콘을 확인하세요.");
    if (agentIndex >= 0)
    {
        Console.WriteLine("바꾼 연결 키는 실행 중인 Remote 를 트레이 메뉴에서 다시 시작하면 적용됩니다. 아무 키나 누르면 닫힙니다.");
        try { Console.ReadKey(true); } catch { }
    }
    return;
}
if (!string.IsNullOrWhiteSpace(config.AgentKey))
{
    RunAgent();
    return;
}

db = new(Database.FilePath);
if (config.Users is { Count: > 0 })
{
    foreach (UserAccount u in config.Users)
        if (!db.UserExists(u.Email))
        {
            db.SetUserHash(u.Email, u.Salt, u.Hash);
            db.SetAccess(u.Email, new Access("admin", null));
        }
    Console.WriteLine($"config.json의 계정 {db.CountUsers()}개를 remote.db로 옮겼습니다.");
    config.Users = null;
}
newEmergencyKey = false;
if (string.IsNullOrWhiteSpace(config.EmergencyKey))
{
    config.EmergencyKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
    newEmergencyKey = true;
}
if (config.UpdateCheckHours == 6)
    config.UpdateCheckHours = 1;
config.Save();
db.Cleanup();
RestoreElevated();
mailer = new(config.Smtp);
db.IdleTimeout = TimeSpan.FromMinutes(Math.Max(0, config.SessionIdleMinutes));
ipWatcher = new(db, mailer, config, Log);

int resetIndex = Array.IndexOf(args, "--reset-2fa");
if (resetIndex >= 0)
{
    string target = resetIndex + 1 < args.Length ? args[resetIndex + 1] : "";
    if (db.UserExists(target))
    {
        db.SetTotp(target, null, 0);
        Console.WriteLine($"{Database.Normalize(target)} 계정의 2단계 인증을 껐습니다.");
    }
    else
    {
        Console.WriteLine("사용법: Remote.exe --reset-2fa 이메일");
    }
    return;
}

int deleteIndex = Array.IndexOf(args, "--delete-user");
if (deleteIndex >= 0)
{
    string target = deleteIndex + 1 < args.Length ? Database.Normalize(args[deleteIndex + 1]) : "";
    if (!db.UserExists(target))
    {
        Console.WriteLine(target.Length == 0 ? "사용법: Remote.exe --delete-user 이메일" : $"{target} 계정이 없습니다.");
        return;
    }
    if (db.CountUsers() == 1)
        Console.WriteLine("마지막 계정입니다. 삭제하면 다음 실행 때 새 계정을 만들어야 합니다.");
    Console.Write($"{target} 계정을 삭제할까요? (y/n): ");
    if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase))
    {
        Console.WriteLine("취소했습니다.");
        return;
    }
    db.DeleteUser(target);
    RevokeSharesBy(target);
    Console.WriteLine($"{target} 계정을 삭제했습니다. 그 계정으로 로그인된 기기도 모두 로그아웃됩니다.");
    return;
}

if (db.CountUsers() == 0 && !args.Contains("--add-user"))
{
    Console.WriteLine("처음 실행입니다.");
    Console.WriteLine(" - 이 PC 를 다른 PC 로 쓰려면: 메인 PC 의 Remote 사이트 → PC 목록 → PC 추가에서 받은 연결 키를 붙여 넣고 Enter");
    Console.WriteLine(" - 이 PC 를 메인 PC 로 쓰려면: 그냥 Enter (로그인할 계정을 만듭니다)");
    Console.Write("연결 키: ");
    string agentKey = Console.ReadLine()?.Trim() ?? "";
    if (agentKey.Length > 0)
    {
        if (SetupAgent(agentKey, ""))
        {
            RunAgent();
            return;
        }
        try { Console.ReadKey(true); } catch { }
        return;
    }
}

if (args.Contains("--add-user") || db.CountUsers() == 0)
{
    if (!CreateAccount(db.CountUsers() == 0 ? "처음 실행입니다. 로그인할 계정을 만듭니다." : "계정을 추가하거나 비밀번호를 바꿉니다."))
    {
        Console.ReadKey(true);
        return;
    }
}

if (!SingleInstance.Acquire(SystemControl.ExePath, TimeSpan.FromSeconds(1)))
{
    Console.WriteLine("저장했습니다. 이미 실행 중인 Remote 에 바로 적용됩니다. 아무 키나 누르면 닫힙니다.");
    try { Console.ReadKey(true); } catch { }
    return;
}
db.CloseOrphans();
https = !string.IsNullOrWhiteSpace(config.CertificatePath);
certs = null;
if (https)
{
    try
    {
        certs = new CertificateStore(config.CertificatePath, config.CertificatePassword, Log);
    }
    catch (ConfigException e)
    {
        Fail(e.Message);
        return;
    }
}
startedAt = DateTime.Now;
CookieName = !string.IsNullOrWhiteSpace(config.CertificatePath) ? "__Host-remote_session" : "remote_session";

WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
builder.Logging.ClearProviders();
builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(5));
builder.WebHost.ConfigureKestrel(k =>
{
    k.AddServerHeader = false;
    k.Limits.MaxConcurrentConnections = 500;
    k.Limits.MaxConcurrentUpgradedConnections = 300;
    k.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(15);
    k.Limits.MaxRequestHeadersTotalSize = 16 * 1024;
    k.Limits.MaxRequestBodySize = 1024 * 1024;
    k.Listen(IPAddress.Any, config.Port, listen =>
    {
        if (https)
            listen.UseHttps(o =>
            {
                o.SslProtocols = System.Security.Authentication.SslProtocols.Tls12 | System.Security.Authentication.SslProtocols.Tls13;
                o.ServerCertificateSelector = (_, _) => certs.Get();
            });
    });
});

app = builder.Build();
app.Use(FileLog.CatchRequest);
app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15) });

geo = new(config.AllowedCountry, Log);
app.Use(async (ctx, next) =>
{
    IPAddress remoteIp = ctx.Connection.RemoteIpAddress;
    if (!geo.Allowed(remoteIp) && ctx.Request.Path != "/healthz")
    {
        string key = remoteIp?.ToString() ?? "-";
        if (!geoLogged.TryGetValue(key, out DateTime last) || DateTime.UtcNow - last > TimeSpan.FromHours(1))
        {
            geoLogged[key] = DateTime.UtcNow;
            Log($"해외 접속 차단 {key} {Plain(ctx.Request.Path)}");
            SaveBlock(ctx, key, "해외");
        }
        ctx.Response.StatusCode = 403;
        ctx.Response.ContentType = "text/plain; charset=utf-8";
        await ctx.Response.WriteAsync(Lang.For(ctx, "이 원격 프로그램은 한국에서만 접속할 수 있습니다."));
        return;
    }
    await next();
});
vpn = new(config.ProxyCheckKey, Log);
app.Use(BlockVpn);

app.Use(async (ctx, next) =>
{
    ctx.Response.Headers["Content-Security-Policy"] = "default-src 'none'; base-uri 'none'; form-action 'none'; frame-ancestors 'none'";
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    ctx.Response.Headers["Permissions-Policy"] = "camera=(), microphone=(), geolocation=(), payment=(), usb=()";
    ctx.Response.Headers["Cross-Origin-Opener-Policy"] = "same-origin";
    ctx.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
    ctx.Response.Headers["Cache-Control"] = "no-store";
    if (https)
        ctx.Response.Headers["Strict-Transport-Security"] = "max-age=31536000";
    await next();
});

app.Use(CheckAccess);
app.Use(async (ctx, next) =>
{
    if (IsAgentApi(ctx, out string pcId))
    {
        await ProxyToAgent(ctx, pcId);
        return;
    }
    await next();
});
app.Use(GuardApi);

MapPages(app);
MapAuthApi(app);
MapAccountApi(app);
MapShareApi(app);
MapFilesApi(app);
MapToolsApi(app);
MapSystemApi(app);
MapStreamApi(app);
MapPcApi(app);

if (!SystemStats.IsAdmin)
    Log("안내: 정확한 CPU 온도를 보려면 Remote를 관리자 권한으로 실행하고 PawnIO 드라이버를 설치하세요 (winget install namazso.PawnIO).");
Log($"Remote 시작: {(https ? "https" : "http")}://0.0.0.0:{config.Port}  계정 {db.CountUsers()}개");
if (!https)
    Log("경고: 인증서가 없어 HTTP로 동작합니다. 외부에 공개할 때는 반드시 HTTPS를 쓰세요.");
ipWatcher.Start();
geo.StartRefresh();
PowerSchedule.Init(db, Log);
SessionKeeper.Start(Log);
StartHostGuard();
SecureService.Refresh(Log);
if (geo.Enabled)
    Log($"한국 IP 에서만 접속을 받습니다 (대역 {geo.RangeCount}개, 집 안 네트워크는 항상 허용)");
if (config.BlockVpn && vpn.Ready)
    Log("VPN·프록시 접속을 막습니다 (끄기: vpn off, 예외 추가: vpn allow IP)");
else if (config.BlockVpn)
    Log("VPN·프록시 차단은 config.json 의 ProxyCheckKey 에 proxycheck.io 키를 넣으면 작동합니다.");
if (newEmergencyKey)
{
    Log($"비상 제어 키를 만들었습니다: {config.EmergencyKey}  (주소 /emergency{(mailer.Enabled ? ", 계정 메일로도 보냈습니다" : "")})");
    foreach (string u in db.AdminEmails())
        mailer.SendNotice(u, "Remote 비상 제어 키", new[] { ("비상 키", config.EmergencyKey), ("주소", string.IsNullOrWhiteSpace(config.PublicDomain) ? "/emergency" : $"https://{config.PublicDomain}/emergency"), ("PC", Environment.MachineName) }, "로그인이 안 될 때 이 주소에서 비상 키로 Remote 재시작, PC 재부팅·끄기를 할 수 있습니다. 이 메일을 안전하게 보관하세요.");
}
if (config.PreventSleep)
{
    Thread awake = new(() =>
    {
        Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED);
        Thread.Sleep(Timeout.Infinite);
    }) { IsBackground = true, Name = "awake" };
    awake.Start();
    Log("Remote 가 켜져 있는 동안 PC 가 절전 모드로 들어가지 않습니다. (모니터 꺼짐은 그대로)");
}
if (config.Watchdog)
{
    Thread watchdog = new(() =>
    {
        using HttpClient probe = new(new HttpClientHandler { ServerCertificateCustomValidationCallback = (_, _, _, _) => true }) { Timeout = TimeSpan.FromSeconds(15) };
        string url = $"{(https ? "https" : "http")}://127.0.0.1:{config.Port}/healthz";
        Thread.Sleep(TimeSpan.FromMinutes(1));
        int fails = 0;
        while (true)
        {
            bool ok;
            try
            {
                Task<HttpResponseMessage> probeTask = probe.GetAsync(url);
                ok = probeTask.Wait(TimeSpan.FromSeconds(20));
                if (ok)
                    probeTask.Result.Dispose();
            }
            catch { ok = false; }
            fails = ok ? 0 : fails + 1;
            if (fails >= 3 && SystemControl.TaskRegistered)
            {
                Log($"Remote 가 응답하지 않아 종료합니다. 자동 실행 작업이 5분 안에 다시 켭니다.");
                Environment.Exit(3);
            }
            Thread.Sleep(TimeSpan.FromSeconds(30));
        }
    }) { IsBackground = true, Name = "watchdog" };
    watchdog.Start();
}
Tray.Start(string.IsNullOrWhiteSpace(config.PublicDomain) ? $"{(https ? "https" : "http")}://localhost:{config.Port}" : $"https://{config.PublicDomain}", async () => await app.StopAsync(), Log);
Log("Remote 창은 숨겨지고 작업 표시줄 오른쪽 아래 트레이 아이콘으로 실행됩니다. 아이콘을 더블클릭하면 이 창이 다시 보입니다.");
Log("명령어를 입력할 수 있습니다. 목록은 help");
_ = Task.Run(ConsoleLoop);

if (config.AutoUpdate)
{
    _ = Task.Run(async () =>
    {
        await Task.Delay(TimeSpan.FromSeconds(20));
        while (true)
        {
            await AutoUpdate();
            await Task.Delay(TimeSpan.FromHours(Math.Max(1, config.UpdateCheckHours)));
        }
    });
}

_ = Task.Run(async () =>
{
    while (true)
    {
        await Task.Delay(TimeSpan.FromMinutes(10));
        DateTime now = DateTime.UtcNow;
        lockouts.Cleanup();
        accountLocks.Cleanup();
        confirmLocks.Cleanup();
        mailLimits.Cleanup();
        foreach (var kv in geoLogged) if (now - kv.Value > TimeSpan.FromHours(1)) geoLogged.TryRemove(kv.Key, out _);
        foreach (var kv in vpnLogged) if (now - kv.Value > TimeSpan.FromHours(1)) vpnLogged.TryRemove(kv.Key, out _);
        foreach (var kv in emergencyFails) if (kv.Value.Until < now) emergencyFails.TryRemove(kv.Key, out _);
        foreach (var kv in totpSetups) if (kv.Value.Expires < now) totpSetups.TryRemove(kv.Key, out _);
        foreach (var kv in elevated) if (kv.Value < now) elevated.TryRemove(kv.Key, out _);
        try { db.Cleanup(); }
        catch (Exception e) { Log($"오래된 기록을 정리하지 못했습니다: {e.Message}"); }
    }
});

app.Lifetime.ApplicationStarted.Register(() => UpdateWatch.Healthy(SystemControl.ExePath));
app.Run();
