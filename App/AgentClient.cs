using System.Collections.Concurrent;
using System.IO.Pipelines;
using System.Net;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;
using Remote;

internal static partial class Program
{
    static volatile bool agentOnline;
    static volatile int agentStreams;
    static bool agentMode;
    static string agentSecret;
    static int agentPort;
    static readonly ConcurrentDictionary<string, TaskCompletionSource<string>> uploadFailures = new();
    static readonly HttpClient agentHttp = new(new SocketsHttpHandler { UseProxy = false, AllowAutoRedirect = false, UseCookies = false }) { Timeout = Timeout.InfiniteTimeSpan };

    static (string Email, string TokenHash) AgentSession(HttpContext ctx)
    {
        IPAddress remote = ctx.Connection.RemoteIpAddress;
        string secret = ctx.Request.Headers["X-Remote-Internal"].ToString();
        if (agentSecret == null || remote == null || !IPAddress.IsLoopback(remote) || secret.Length == 0
            || !CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(agentSecret)))
            return (null, null);
        string email = ctx.Request.Headers["X-Remote-User"].ToString();
        if (email.Length == 0)
            return (null, null);
        return (email, "hub:" + ctx.Request.Headers["X-Remote-Session"]);
    }

    static void StartAgentWeb()
    {
        agentMode = true;
        agentSecret = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        db = new(Database.FilePath);
        startedAt = DateTime.Now;
        CookieName = "remote_session";
        https = false;
        WebApplicationBuilder builder = WebApplication.CreateBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MaxRequestBodySize = 1024 * 1024;
            k.Listen(IPAddress.Loopback, 0);
        });
        app = builder.Build();
        app.Use(FileLog.CatchRequest);
        app.Use(GuardApi);
        MapFilesApi(app);
        MapToolsApi(app);
        MapSystemApi(app);
        app.StartAsync().GetAwaiter().GetResult();
        string address = app.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>().Addresses.First();
        agentPort = new Uri(address).Port;
        PowerSchedule.Init(db, Log);
    }

    static async Task<string> ReceiveTextMessage(WebSocket ws, byte[] buffer, CancellationToken ct)
    {
        using MemoryStream ms = new();
        while (true)
        {
            WebSocketReceiveResult r = await ws.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close)
                return null;
            ms.Write(buffer, 0, r.Count);
            if (ms.Length > 1024 * 1024)
                return null;
            if (r.EndOfMessage)
                return r.MessageType == WebSocketMessageType.Text ? Encoding.UTF8.GetString(ms.ToArray()) : null;
        }
    }

    static async Task AgentHttpTunnel(string token)
    {
        ClientWebSocket ws;
        try
        {
            ws = await AgentConnect("/agent/tunnel?id=" + Uri.EscapeDataString(token), CancellationToken.None);
        }
        catch (Exception e)
        {
            Log($"요청 연결을 열지 못했습니다: {e.GetBaseException().Message}");
            return;
        }
        using (ws)
        {
            Pipe pipe = new();
            TaskCompletionSource<string> failure = new(TaskCreationOptions.RunContinuationsAsynchronously);
            uploadFailures[token] = failure;
            using CancellationTokenSource local = new();
            try
            {
                byte[] buffer = new byte[64 * 1024];
                string headText = await ReceiveTextMessage(ws, buffer, CancellationToken.None);
                if (headText == null)
                    return;
                using JsonDocument head = JsonDocument.Parse(headText);
                JsonElement h = head.RootElement;
                string method = h.GetProperty("method").GetString();
                string path = h.GetProperty("path").GetString() ?? "";
                if (!path.StartsWith("/api/", StringComparison.Ordinal))
                    return;
                HttpRequestMessage req = new(new HttpMethod(method), $"http://127.0.0.1:{agentPort}{path}");
                req.Headers.TryAddWithoutValidation("X-Remote-Internal", agentSecret);
                req.Headers.TryAddWithoutValidation("X-Remote-Request", token);
                req.Headers.TryAddWithoutValidation("X-Remote-User", h.GetProperty("email").GetString());
                req.Headers.TryAddWithoutValidation("X-Remote-Session", h.GetProperty("session").GetString() ?? "");
                req.Headers.TryAddWithoutValidation("X-Remote-Elevated", h.GetProperty("elevated").GetBoolean() ? "1" : "0");
                req.Headers.TryAddWithoutValidation("X-Remote-Totp", h.GetProperty("totp").GetBoolean() ? "1" : "0");
                Task body = Task.Run(async () =>
                {
                    Exception failed = new IOException("메인 PC 와 연결이 끊겼습니다");
                    try
                    {
                        while (true)
                        {
                            WebSocketReceiveResult r = await ws.ReceiveAsync(buffer, CancellationToken.None);
                            if (r.MessageType == WebSocketMessageType.Text)
                                failed = null;
                            if (r.MessageType != WebSocketMessageType.Binary)
                                break;
                            await pipe.Writer.WriteAsync(buffer.AsMemory(0, r.Count));
                        }
                    }
                    catch
                    {
                    }
                    finally
                    {
                        await pipe.Writer.CompleteAsync(failed);
                    }
                });
                if (method is not ("GET" or "HEAD"))
                {
                    req.Content = new StreamContent(pipe.Reader.AsStream());
                    string contentType = h.TryGetProperty("contentType", out JsonElement ct) ? ct.GetString() : null;
                    if (!string.IsNullOrEmpty(contentType))
                        req.Content.Headers.TryAddWithoutValidation("Content-Type", contentType);
                    if (h.TryGetProperty("length", out JsonElement len) && len.ValueKind == JsonValueKind.Number)
                    {
                        req.Content.Headers.ContentLength = len.GetInt64();
                        req.Headers.ExpectContinue = len.GetInt64() > 64 * 1024;
                    }
                }
                else
                {
                    await body;
                }
                Task<HttpResponseMessage> request = agentHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, local.Token);
                bool failed = await Task.WhenAny(request, failure.Task) == failure.Task;
                if (failed)
                {
                    local.Cancel();
                    _ = request.ContinueWith(t => { if (t.IsCompletedSuccessfully) t.Result.Dispose(); else _ = t.Exception; });
                }
                using HttpResponseMessage res = failed
                    ? new(HttpStatusCode.BadRequest) { Content = JsonContent.Create(new { error = await failure.Task }) }
                    : await request;
                byte[] resHead = JsonSerializer.SerializeToUtf8Bytes(new
                {
                    status = (int)res.StatusCode,
                    contentType = res.Content.Headers.ContentType?.ToString(),
                    disposition = res.Content.Headers.ContentDisposition?.ToString(),
                    length = res.Content.Headers.ContentLength,
                });
                await ws.SendAsync(resHead, WebSocketMessageType.Text, true, CancellationToken.None);
                byte[] chunk = new byte[64 * 1024];
                await using (Stream s = await res.Content.ReadAsStreamAsync())
                {
                    int n;
                    while ((n = await s.ReadAsync(chunk)) > 0)
                        await ws.SendAsync(new ArraySegment<byte>(chunk, 0, n), WebSocketMessageType.Binary, true, CancellationToken.None);
                }
                await ws.SendAsync("{}"u8.ToArray(), WebSocketMessageType.Text, true, CancellationToken.None);
                using CancellationTokenSource t = new(TimeSpan.FromSeconds(3));
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", t.Token);
                await pipe.Reader.CompleteAsync();
                using CancellationTokenSource end = new(TimeSpan.FromSeconds(60));
                if (await Task.WhenAny(body, Task.Delay(Timeout.Infinite, end.Token)) == body)
                    try { while ((await ws.ReceiveAsync(chunk, end.Token)).MessageType != WebSocketMessageType.Close) { } }
                    catch (Exception e) when (FileLog.Harmless(e)) { }
            }
            catch (Exception e)
            {
                if (!FileLog.Harmless(e.GetBaseException()))
                    Log($"요청 처리 오류: {e.GetBaseException().Message}");
            }
            finally
            {
                uploadFailures.TryRemove(token, out _);
                await pipe.Reader.CompleteAsync();
            }
        }
    }

    static void ReportUploadFailure(HttpContext ctx, string error)
    {
        if (agentMode && uploadFailures.TryGetValue(ctx.Request.Headers["X-Remote-Request"].ToString(), out TaskCompletionSource<string> failure))
            failure.TrySetResult(error);
    }

    static string AgentHubUrl()
    {
        string hub = (config.AgentHub ?? "").Trim().TrimEnd('/');
        if (hub.Length == 0)
            hub = (config.PublicDomain ?? "").Trim().TrimEnd('/');
        if (hub.Length == 0)
            return "";
        if (!hub.StartsWith("http://", StringComparison.OrdinalIgnoreCase) && !hub.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
            hub = "https://" + hub;
        return hub;
    }

    static Uri AgentSocketUri(string path)
    {
        string hub = AgentHubUrl();
        string ws = hub.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ? "wss://" + hub[8..] : "ws://" + hub[7..];
        return new Uri(ws + path);
    }

    static bool PlainPublicHub(string hub)
    {
        if (!(hub ?? "").Trim().StartsWith("http://", StringComparison.OrdinalIgnoreCase) || !Uri.TryCreate(hub.Trim(), UriKind.Absolute, out Uri uri))
            return false;
        if (uri.IsLoopback || !uri.Host.Contains('.') && uri.HostNameType == UriHostNameType.Dns)
            return false;
        return !IPAddress.TryParse(uri.Host.Trim('[', ']'), out IPAddress ip) || !GeoFilter.IsPrivate(ip);
    }

    static bool SetupAgent(string key, string hub)
    {
        key = (key ?? "").Trim();
        if (!key.StartsWith("rk", StringComparison.Ordinal) || key.Length < 20)
        {
            Console.WriteLine("연결 키가 올바르지 않습니다. 메인 PC 의 Remote 사이트 → PC 목록 → PC 추가에서 받은 키를 넣어 주세요.");
            return false;
        }
        if (string.IsNullOrWhiteSpace(hub) && string.IsNullOrWhiteSpace(config.PublicDomain))
        {
            Console.Write("메인 PC 주소 (예: https://remote.example.com): ");
            hub = Console.ReadLine() ?? "";
            if (string.IsNullOrWhiteSpace(hub))
            {
                Console.WriteLine("메인 PC 주소를 입력하지 않았습니다.");
                return false;
            }
        }
        if (PlainPublicHub(hub))
        {
            Console.WriteLine("인터넷 주소는 https 로만 연결할 수 있습니다. http 로 연결하면 연결 키와 화면이 암호화되지 않습니다.");
            return false;
        }
        config.AgentKey = key;
        config.AgentHub = string.IsNullOrWhiteSpace(hub) ? "" : hub.Trim();
        config.Save();
        Console.WriteLine($"이 PC 를 {AgentHubUrl()} 에 연결하도록 저장했습니다.");
        return true;
    }

    static async Task<ClientWebSocket> AgentConnect(string path, CancellationToken ct)
    {
        ClientWebSocket ws = new();
        ws.Options.SetRequestHeader(AgentKeyHeader, config.AgentKey.Trim());
        ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        using CancellationTokenSource t = CancellationTokenSource.CreateLinkedTokenSource(ct);
        t.CancelAfter(TimeSpan.FromSeconds(20));
        try
        {
            await ws.ConnectAsync(AgentSocketUri(path), t.Token);
            return ws;
        }
        catch
        {
            ws.Dispose();
            throw;
        }
    }

    static async Task AgentSend(ClientWebSocket ws, SemaphoreSlim gate, object message)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(message);
        await gate.WaitAsync();
        try
        {
            using CancellationTokenSource t = new(TimeSpan.FromSeconds(10));
            await ws.SendAsync(data, WebSocketMessageType.Text, true, t.Token);
        }
        finally
        {
            gate.Release();
        }
    }

    static void RunAgent()
    {
        string hub = AgentHubUrl();
        if (hub.Length == 0)
        {
            Fail("메인 PC 주소가 없습니다. config.json 의 AgentHub 에 메인 PC 의 https 주소를 넣고 다시 실행하세요.");
            return;
        }
        Log($"다른 PC 모드: {hub} 에 연결해 원격 접속을 받습니다. (PC 이름 {Environment.MachineName})");
        if (PlainPublicHub(hub))
            Log("경고: 메인 PC 에 http 로 연결해 연결 키와 화면이 암호화되지 않습니다. config.json 의 AgentHub 를 https 주소로 바꾸세요.");
        try
        {
            StartAgentWeb();
        }
        catch (Exception e)
        {
            Log($"파일·터미널 등 메뉴용 내부 서버를 켜지 못했습니다: {e.Message}");
        }
        Tray.Start(hub, () => Task.CompletedTask, Log);
        SessionKeeper.Start(Log);
        StartHostGuard();
        SecureService.Refresh(Log);
        if (config.PreventSleep)
        {
            Thread awake = new(() =>
            {
                Native.SetThreadExecutionState(Native.ES_CONTINUOUS | Native.ES_SYSTEM_REQUIRED);
                Thread.Sleep(Timeout.Infinite);
            }) { IsBackground = true, Name = "awake" };
            awake.Start();
        }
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
        _ = Task.Run(AgentConsoleLoop);
        UpdateWatch.Healthy(SystemControl.ExePath);
        AgentLoop().GetAwaiter().GetResult();
    }

    static async Task AgentLoop()
    {
        string lastError = null;
        int delay = 2;
        while (true)
        {
            try
            {
                using ClientWebSocket ws = await AgentConnect("/agent/connect", CancellationToken.None);
                SemaphoreSlim gate = new(1, 1);
                await AgentSend(ws, gate, new { t = "hello", version = SystemControl.Version, machine = Environment.MachineName, nets = WakeOnLan.Mine() });
                agentOnline = true;
                lastError = null;
                delay = 2;
                Log("메인 PC 에 연결했습니다. 사이트의 PC 목록에서 이 PC 를 고르면 원격 접속됩니다.");
                await AgentControl(ws, gate);
                agentOnline = false;
                Log("메인 PC 와 연결이 끊겼습니다. 다시 연결합니다.");
            }
            catch (Exception e)
            {
                agentOnline = false;
                string message = e.Message.Contains("403")
                    ? "연결 키가 올바르지 않거나 메인 PC 에서 이 PC 를 삭제했습니다. 새 키를 받아 Remote.exe --agent 키 로 다시 설정하세요."
                    : $"메인 PC 에 연결하지 못했습니다: {e.GetBaseException().Message}";
                if (message != lastError)
                {
                    Log(message);
                    lastError = message;
                }
                if (e.Message.Contains("403"))
                    delay = 60;
            }
            await Task.Delay(TimeSpan.FromSeconds(delay));
            delay = Math.Min(delay * 2, 60);
        }
    }

    static async Task AgentControl(ClientWebSocket ws, SemaphoreSlim gate)
    {
        using CancellationTokenSource stop = new();
        _ = Task.Run(async () =>
        {
            while (!stop.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(TimeSpan.FromSeconds(30), stop.Token);
                    await AgentSend(ws, gate, new { t = "ping" });
                }
                catch
                {
                    return;
                }
            }
        });
        byte[] buffer = new byte[16 * 1024];
        try
        {
            while (ws.State == WebSocketState.Open)
            {
                using CancellationTokenSource idle = new(TimeSpan.FromSeconds(90));
                WebSocketReceiveResult r = await ws.ReceiveAsync(buffer, idle.Token);
                if (r.MessageType == WebSocketMessageType.Close)
                    return;
                if (r.MessageType != WebSocketMessageType.Text || !r.EndOfMessage)
                    continue;
                using JsonDocument doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(buffer, 0, r.Count));
                JsonElement m = doc.RootElement;
                string type = m.TryGetProperty("t", out JsonElement t) ? t.GetString() : null;
                if (type == "open" && m.TryGetProperty("id", out JsonElement id))
                {
                    string token = id.GetString();
                    string user = m.TryGetProperty("email", out JsonElement em) && em.ValueKind == JsonValueKind.String ? em.GetString() : null;
                    bool view = m.TryGetProperty("view", out JsonElement vo) && vo.ValueKind == JsonValueKind.True;
                    bool guest = m.TryGetProperty("guest", out JsonElement go) && go.ValueKind == JsonValueKind.True;
                    _ = Task.Run(() => AgentTunnel(token, user, view, guest));
                }
                else if (type == "http" && m.TryGetProperty("id", out JsonElement hid))
                {
                    string token = hid.GetString();
                    _ = Task.Run(() => AgentHttpTunnel(token));
                }
            }
        }
        catch
        {
        }
        finally
        {
            stop.Cancel();
        }
    }

    static async Task AgentTunnel(string token, string user, bool view, bool guest)
    {
        ClientWebSocket ws;
        try
        {
            ws = await AgentConnect("/agent/tunnel?id=" + Uri.EscapeDataString(token), CancellationToken.None);
        }
        catch (Exception e)
        {
            Log($"원격 연결을 열지 못했습니다: {e.GetBaseException().Message}");
            return;
        }
        using (ws)
        {
            if (HostGuard.Blocked)
            {
                Log("원격 연결 거부: 트레이 메뉴에서 원격을 끊은 상태입니다");
                await SendText(ws, StreamSession.ClosedMessage());
                await CloseQuietly(ws);
                return;
            }
            Interlocked.Increment(ref agentStreams);
            System.Diagnostics.Stopwatch time = System.Diagnostics.Stopwatch.StartNew();
            Log("원격 연결 시작 (메인 PC 경유)");
            using CancellationTokenSource cts = new();
            StreamSession session = new(ws, config, Log) { User = ChatName(user), Stop = cts.Cancel, ViewOnly = view, Guest = guest };
            Task send = session.RunAsync(cts.Token);
            _ = send.ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    Log($"화면 전송 중단: {t.Exception?.GetBaseException().Message}");
                    FileLog.Error("화면 전송 중단 상세", t.Exception);
                    session.Ended($"화면 전송 중단: {t.Exception?.GetBaseException().Message}");
                }
                else if (!cts.IsCancellationRequested)
                    session.Ended("화면을 45초 동안 보내지 못함");
                try { cts.Cancel(); } catch { }
            });
            try
            {
                session.Ended(await ReceiveInput(ws, session, cts.Token));
            }
            catch
            {
                session.Ended("메인 PC 와의 회선이 끊김");
            }
            finally
            {
                cts.Cancel();
                try { await send; } catch { }
                try { await session.Inputs.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
                if (!view)
                    try { InputInjector.ReleaseAll(session); } catch { }
                Interlocked.Decrement(ref agentStreams);
                Log($"원격 연결 종료 {time.Elapsed:hh\\:mm\\:ss} · {session.EndReason}");
            }
        }
    }

    static async Task AgentConsoleLoop()
    {
        while (true)
        {
            string line;
            try { line = Console.ReadLine(); }
            catch { await Task.Delay(1000); continue; }
            if (line == null)
            {
                await Task.Delay(1000);
                continue;
            }
            string[] parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            string cmd = parts.Length > 0 ? parts[0].ToLowerInvariant() : "";
            string arg = parts.Length > 1 ? parts[1].Trim() : "";
            try
            {
                switch (cmd)
                {
                    case "":
                        break;
                    case "help":
                    case "?":
                    case "도움말":
                        Console.WriteLine("""
                              status   연결 상태
                              update   업데이트 확인, 새 버전이 있으면 설치
                              log      로그 폴더 보기 (log 경로: 바꾸기, log reset: 기본 폴더로)
                              unlink   이 PC 의 연결 키를 지우고 종료 (다음 실행 때 메인 PC 로 설정)
                              stop     Remote 종료
                            """);
                        break;
                    case "status":
                        Console.WriteLine($"  v{SystemControl.Version} · 메인 PC {AgentHubUrl()} · {(agentOnline ? "연결됨" : "연결 안 됨")} · 원격 접속 {agentStreams}개");
                        break;
                    case "update":
                        await RunCommand("update", "");
                        break;
                    case "log":
                        LogFolderCommand(arg);
                        break;
                    case "unlink":
                        Console.Write("  연결 키를 지울까요? 메인 PC 에서 이 PC 로 원격 접속할 수 없게 됩니다. (y/n): ");
                        if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase)) { Console.WriteLine("  취소했습니다."); break; }
                        if (TypedRemotely()) break;
                        config.AgentKey = "";
                        config.AgentHub = "";
                        config.Save();
                        Log("연결 키를 지웠습니다. Remote 를 종료합니다.");
                        Environment.Exit(0);
                        break;
                    case "stop":
                    case "exit":
                    case "quit":
                        Console.Write("  Remote 를 종료할까요? (y/n): ");
                        if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase)) { Console.WriteLine("  취소했습니다."); break; }
                        if (TypedRemotely()) break;
                        Log("명령어로 Remote 를 종료합니다.");
                        Environment.Exit(0);
                        break;
                    default:
                        Console.WriteLine($"  알 수 없는 명령어: {cmd}  (목록은 help)");
                        break;
                }
            }
            catch (Exception e)
            {
                Console.WriteLine($"명령 실패: {e.Message}");
            }
        }
    }
}
