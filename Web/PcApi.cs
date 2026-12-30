using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Remote;

internal static partial class Program
{
    internal sealed record PcEntry(string Id, string Name, string KeyHash, DateTime Created, PcNet[] Nets = null);

    sealed class AgentConn
    {
        public string Id;
        public WebSocket Ws;
        public string Version = "";
        public string Machine = "";
        public string Ip = "";
        public DateTime Since = DateTime.Now;
        public readonly SemaphoreSlim SendLock = new(1, 1);
        public readonly CancellationTokenSource Cts = new();
    }

    sealed class Relay
    {
        public CancellationTokenSource Cts;
        public volatile WebSocket Tunnel;
        public volatile string KickedBy;
        public string PcId;
        public string Email;
        public bool View;
        public string Ip;
        public string Client;
        public volatile bool Partial;
        public string EndReason;
        public long ConnId;
        public DateTime Since = DateTime.UtcNow;

        public void Stop(string kickedBy)
        {
            KickedBy = kickedBy;
            EndReason ??= "로그아웃·권한 변경·공유 종료";
            WebSocket t = Tunnel;
            if (t != null)
                t.Abort();
            else
                try { Cts.Cancel(); } catch { }
        }
    }

    static readonly ConcurrentDictionary<string, AgentConn> agents = new();
    static readonly ConcurrentDictionary<string, (string PcId, TaskCompletionSource<WebSocket> Socket, TaskCompletionSource Done)> tunnels = new();
    static readonly ConcurrentDictionary<string, Relay> relays = new();
    static readonly object pcLock = new();
    const string AgentKeyHeader = "X-Remote-Agent-Key";

    static List<PcEntry> LoadPcs()
    {
        string json = db.GetSetting("pcs");
        if (string.IsNullOrWhiteSpace(json))
            return new();
        try
        {
            return JsonSerializer.Deserialize<List<PcEntry>>(json) ?? new();
        }
        catch
        {
            return new();
        }
    }

    static void SavePcs(List<PcEntry> list) => db.SetSetting("pcs", JsonSerializer.Serialize(list));

    static string MainPcName() => db.GetSetting("mainPcName") is { Length: > 0 } name ? name : "메인 서버 PC";

    static void SaveNets(string id, JsonElement json)
    {
        PcNet[] nets = json.Deserialize<PcNet[]>()?.Where(n => n != null && WakeOnLan.ValidMac(n.Mac)).Take(6).ToArray();
        if (nets is not { Length: > 0 })
            return;
        lock (pcLock)
        {
            List<PcEntry> list = LoadPcs();
            int i = list.FindIndex(p => p.Id == id);
            if (i < 0 || list[i].Nets != null && list[i].Nets.SequenceEqual(nets))
                return;
            list[i] = list[i] with { Nets = nets };
            SavePcs(list);
        }
    }

    static string HashAgentKey(string key) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key ?? "")));

    static PcEntry FindPcByKey(string key)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;
        byte[] hash = Encoding.ASCII.GetBytes(HashAgentKey(key.Trim()));
        foreach (PcEntry pc in LoadPcs())
            if (CryptographicOperations.FixedTimeEquals(hash, Encoding.ASCII.GetBytes(pc.KeyHash)))
                return pc;
        return null;
    }

    static string CleanPcName(string name)
    {
        name = (name ?? "").Trim();
        if (name.Length > 40)
            name = name[..40];
        return name;
    }

    static string HubUrl(HttpContext ctx) =>
        string.IsNullOrWhiteSpace(config.PublicDomain) ? $"{ctx.Request.Scheme}://{ctx.Request.Host}" : $"https://{config.PublicDomain}";

    static async Task SendAgent(AgentConn conn, object message)
    {
        byte[] data = JsonSerializer.SerializeToUtf8Bytes(message);
        await conn.SendLock.WaitAsync();
        try
        {
            using CancellationTokenSource t = CancellationTokenSource.CreateLinkedTokenSource(conn.Cts.Token);
            t.CancelAfter(TimeSpan.FromSeconds(10));
            await conn.Ws.SendAsync(data, WebSocketMessageType.Text, true, t.Token);
        }
        finally
        {
            conn.SendLock.Release();
        }
    }

    static async Task SendText(WebSocket ws, object message)
    {
        try
        {
            using CancellationTokenSource t = new(TimeSpan.FromSeconds(3));
            await ws.SendAsync(JsonSerializer.SerializeToUtf8Bytes(message), WebSocketMessageType.Text, true, t.Token);
        }
        catch
        {
        }
    }

    static async Task CloseQuietly(WebSocket ws)
    {
        try
        {
            using CancellationTokenSource t = new(TimeSpan.FromSeconds(3));
            if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", t.Token);
        }
        catch
        {
        }
    }

    static async Task Pump(WebSocket from, WebSocket to, CancellationToken ct, Relay relay = null)
    {
        byte[] buffer = new byte[64 * 1024];
        while (!ct.IsCancellationRequested)
        {
            WebSocketReceiveResult r = await from.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close)
                return;
            await to.SendAsync(new ArraySegment<byte>(buffer, 0, r.Count), r.MessageType, r.EndOfMessage, ct);
            if (relay != null)
                relay.Partial = !r.EndOfMessage;
        }
    }

    static async Task PumpFiltered(WebSocket from, WebSocket to, Func<string, bool> allow, bool binary, CancellationToken ct, Relay relay = null)
    {
        byte[] buffer = new byte[64 * 1024];
        using MemoryStream text = new();
        bool tooLong = false;
        while (!ct.IsCancellationRequested)
        {
            WebSocketReceiveResult r = await from.ReceiveAsync(buffer, ct);
            if (r.MessageType == WebSocketMessageType.Close)
                return;
            if (r.MessageType == WebSocketMessageType.Binary)
            {
                if (binary)
                {
                    await to.SendAsync(new ArraySegment<byte>(buffer, 0, r.Count), r.MessageType, r.EndOfMessage, ct);
                    if (relay != null)
                        relay.Partial = !r.EndOfMessage;
                }
                continue;
            }
            tooLong |= text.Length + r.Count > 64 * 1024;
            if (!tooLong)
                text.Write(buffer, 0, r.Count);
            if (!r.EndOfMessage)
                continue;
            byte[] message = text.ToArray();
            text.SetLength(0);
            bool send = !tooLong && allow(MessageType(message));
            tooLong = false;
            if (send)
                await to.SendAsync(message, WebSocketMessageType.Text, true, ct);
        }
    }

    static string MessageType(byte[] json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("t", out JsonElement t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    static void MapPcApi(WebApplication app)
    {
        app.MapGet("/api/pcs", (HttpContext ctx) =>
        {
            if (CurrentUser(ctx) is not { } user || db.GetAccess(user) is not { } access)
                return Results.StatusCode(401);
            if (!access.Admin)
                return Results.Json(new
                {
                    pcs = PcNames().Where(p => access.Sees(p.Id)).Select(p => new { id = p.Id, name = p.Name, self = p.Id == "", online = p.Id == "" || agents.ContainsKey(p.Id) }),
                });
            List<object> list = new() { new { id = "", name = MainPcName(), machine = Environment.MachineName, online = true, self = true, version = SystemControl.Version } };
            foreach (PcEntry pc in LoadPcs().OrderBy(p => p.Created))
            {
                agents.TryGetValue(pc.Id, out AgentConn a);
                list.Add(new { id = pc.Id, name = pc.Name, online = a != null, self = false, version = a?.Version, machine = a?.Machine, since = a?.Since.ToString("yyyy-MM-dd HH:mm"), canWake = pc.Nets is { Length: > 0 } });
            }
            return Results.Json(new { pcs = list, hub = HubUrl(ctx) });
        });

        app.MapGet("/api/pcs/download", (HttpContext ctx) =>
        {
            if (CurrentUser(ctx) == null)
                return Results.StatusCode(401);
            bool bat = ctx.Request.Query["f"] == "bat";
            string path = bat ? Path.Combine(AppContext.BaseDirectory, "autostart.bat") : Environment.ProcessPath;
            if (string.IsNullOrEmpty(path) || !File.Exists(path))
                return Results.Text(bat ? "메인 PC 의 Remote 폴더에 autostart.bat 이 없습니다. GitHub 릴리스에서 받아 주세요." : "Remote.exe 를 찾지 못했습니다.", "text/plain; charset=utf-8", statusCode: 404);
            FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return Results.File(fs, "application/octet-stream", bat ? "autostart.bat" : "Remote.exe");
        });

        app.MapPost("/api/pcs/add", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            PcRequest req = await ctx.Request.ReadFromJsonAsync<PcRequest>();
            string name = CleanPcName(req?.Name);
            if (name.Length == 0)
                return Results.Json(new { error = "PC 이름을 입력하세요." }, statusCode: 400);
            string id = Convert.ToHexString(RandomNumberGenerator.GetBytes(6)).ToLowerInvariant();
            string key = "rk" + Convert.ToHexString(RandomNumberGenerator.GetBytes(24)).ToLowerInvariant();
            lock (pcLock)
            {
                List<PcEntry> list = LoadPcs();
                if (list.Count >= 20)
                    return Results.Json(new { error = "PC 는 20대까지 등록할 수 있습니다." }, statusCode: 400);
                list.Add(new PcEntry(id, name, HashAgentKey(key), DateTime.Now));
                SavePcs(list);
            }
            Log($"PC 등록: {name} ({email})");
            return Results.Json(new { id, name, key, hub = HubUrl(ctx) });
        });

        app.MapPost("/api/pcs/rename", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            PcRequest req = await ctx.Request.ReadFromJsonAsync<PcRequest>();
            string name = CleanPcName(req?.Name);
            if (name.Length == 0)
                return Results.Json(new { error = "PC 이름을 입력하세요." }, statusCode: 400);
            if (req.Id == "")
            {
                db.SetSetting("mainPcName", name);
                return Results.Json(new { ok = true });
            }
            lock (pcLock)
            {
                List<PcEntry> list = LoadPcs();
                int i = list.FindIndex(p => p.Id == req.Id);
                if (i < 0)
                    return Results.Json(new { error = "없는 PC 입니다." }, statusCode: 404);
                list[i] = list[i] with { Name = name };
                SavePcs(list);
            }
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/pcs/wake", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            PcRequest req = await ctx.Request.ReadFromJsonAsync<PcRequest>();
            PcEntry pc = LoadPcs().FirstOrDefault(p => p.Id == req?.Id);
            if (pc == null)
                return Results.Json(new { error = "없는 PC 입니다." }, statusCode: 404);
            if (agents.ContainsKey(pc.Id))
                return Results.Json(new { error = "이미 켜져 있습니다." }, statusCode: 400);
            if (pc.Nets is not { Length: > 0 })
                return Results.Json(new { error = "이 PC 의 네트워크 정보가 아직 없습니다. 2.0.0 이상으로 메인 PC 에 한 번 연결되면 켤 수 있습니다." }, statusCode: 400);
            if (await WakeOnLan.Send(pc.Nets) == 0)
                return Results.Json(new { error = "켜는 신호를 보내지 못했습니다. 메인 PC 의 네트워크 연결을 확인하세요." }, statusCode: 500);
            Log($"전원 켜기 신호: {pc.Name} ({email})");
            return Results.Json(new { ok = true, lan = WakeOnLan.OnMyLan(pc.Nets), wired = pc.Nets.Any(n => n.Wired) });
        });

        app.MapPost("/api/pcs/delete", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            PcRequest req = await ctx.Request.ReadFromJsonAsync<PcRequest>();
            PcEntry removed;
            lock (pcLock)
            {
                List<PcEntry> list = LoadPcs();
                removed = list.FirstOrDefault(p => p.Id == req?.Id);
                if (removed == null)
                    return Results.Json(new { error = "없는 PC 입니다." }, statusCode: 404);
                list.Remove(removed);
                SavePcs(list);
            }
            if (agents.TryRemove(removed.Id, out AgentConn conn))
                try { conn.Cts.Cancel(); } catch { }
            foreach (Relay relay in relays.Values)
                if (relay.PcId == removed.Id)
                    relay.Stop(null);
            Log($"PC 삭제: {removed.Name} ({email})");
            return Results.Json(new { ok = true });
        });

        app.Map("/agent/connect", async (HttpContext ctx) =>
        {
            PcEntry pc = FindPcByKey(ctx.Request.Headers[AgentKeyHeader].ToString());
            if (pc == null || !ctx.WebSockets.IsWebSocketRequest)
            {
                Log($"PC 연결 거부 {ctx.Connection.RemoteIpAddress}: 키가 올바르지 않습니다");
                ctx.Response.StatusCode = 403;
                return;
            }
            using WebSocket ws = await ctx.WebSockets.AcceptWebSocketAsync();
            AgentConn conn = new() { Id = pc.Id, Ws = ws, Ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "" };
            if (agents.TryGetValue(pc.Id, out AgentConn old))
                try { old.Cts.Cancel(); } catch { }
            agents[pc.Id] = conn;
            using CancellationTokenSource linked = CancellationTokenSource.CreateLinkedTokenSource(conn.Cts.Token, ctx.RequestAborted);
            _ = Task.Run(async () =>
            {
                while (!linked.IsCancellationRequested)
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(30), linked.Token);
                        await SendAgent(conn, new { t = "ping" });
                    }
                    catch
                    {
                        return;
                    }
                }
            });
            bool logged = false;
            byte[] buffer = new byte[16 * 1024];
            try
            {
                while (!linked.IsCancellationRequested)
                {
                    using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
                    idle.CancelAfter(TimeSpan.FromSeconds(90));
                    WebSocketReceiveResult r = await ws.ReceiveAsync(buffer, idle.Token);
                    if (r.MessageType == WebSocketMessageType.Close)
                        break;
                    if (r.MessageType != WebSocketMessageType.Text || !r.EndOfMessage)
                        continue;
                    using JsonDocument doc = JsonDocument.Parse(new ReadOnlyMemory<byte>(buffer, 0, r.Count));
                    JsonElement m = doc.RootElement;
                    if (m.TryGetProperty("t", out JsonElement t) && t.GetString() == "hello")
                    {
                        conn.Version = m.TryGetProperty("version", out JsonElement v) ? Plain(v.GetString(), 20) : "";
                        conn.Machine = m.TryGetProperty("machine", out JsonElement mc) ? Plain(mc.GetString(), 64) : "";
                        if (m.TryGetProperty("nets", out JsonElement nets) && nets.ValueKind == JsonValueKind.Array)
                            SaveNets(pc.Id, nets);
                        if (!logged)
                        {
                            logged = true;
                            Log($"PC 연결됨: {pc.Name} ({conn.Machine}, {conn.Ip}, v{conn.Version})");
                        }
                    }
                }
            }
            catch
            {
            }
            finally
            {
                linked.Cancel();
                agents.TryRemove(new KeyValuePair<string, AgentConn>(pc.Id, conn));
                await CloseQuietly(ws);
                if (logged && !agents.ContainsKey(pc.Id))
                    Log($"PC 연결 끊김: {pc.Name}");
            }
        });

        app.Map("/agent/tunnel", async (HttpContext ctx) =>
        {
            PcEntry pc = FindPcByKey(ctx.Request.Headers[AgentKeyHeader].ToString());
            string id = ctx.Request.Query["id"].ToString();
            if (pc == null || !ctx.WebSockets.IsWebSocketRequest || !tunnels.TryGetValue(id, out var pending) || pending.PcId != pc.Id || !tunnels.TryRemove(id, out pending))
            {
                ctx.Response.StatusCode = 403;
                return;
            }
            using WebSocket ws = await ctx.WebSockets.AcceptWebSocketAsync();
            if (!pending.Socket.TrySetResult(ws))
                return;
            await pending.Done.Task;
        });
    }

    static readonly string[] HubOnlyApi = { "/api/me", "/api/login", "/api/logout", "/api/confirm", "/api/account", "/api/totp", "/api/pcs", "/api/logs", "/api/emergency", "/api/share" };

    static bool IsAgentApi(HttpContext ctx, out string pcId)
    {
        pcId = ctx.Request.Query["pc"].ToString();
        if (pcId.Length == 0 || !ctx.Request.Path.StartsWithSegments("/api"))
            return false;
        foreach (string p in HubOnlyApi)
            if (ctx.Request.Path.StartsWithSegments(p))
                return false;
        return true;
    }

    static async Task ProxyToAgent(HttpContext ctx, string pcId)
    {
        (string email, string hash) = CurrentSession(ctx);
        if (email == null)
        {
            ctx.Response.StatusCode = 401;
            return;
        }
        bool isGet = HttpMethods.IsGet(ctx.Request.Method) || HttpMethods.IsHead(ctx.Request.Method);
        if (!isGet && AuthorizePost(ctx) == null)
        {
            ctx.Response.StatusCode = 403;
            return;
        }
        PcEntry pc = LoadPcs().FirstOrDefault(p => p.Id == pcId);
        if (pc == null || !agents.TryGetValue(pc.Id, out AgentConn agent))
        {
            ctx.Response.StatusCode = 503;
            await ctx.Response.WriteAsJsonAsync(new { error = $"{pc?.Name ?? "PC"} 가 꺼져 있거나 메인 PC 와 연결되지 않았습니다." });
            return;
        }
        string path = ctx.Request.Path.Value ?? "";
        if (path is "/api/files/upload" or "/api/update/upload" && RequireConfirm(ctx) is IResult confirm)
        {
            await confirm.ExecuteAsync(ctx);
            return;
        }
        var limit = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
        if (limit is { IsReadOnly: false })
            limit.MaxRequestBodySize = path switch
            {
                "/api/files/upload" => 8L * 1024 * 1024 * 1024,
                "/api/update/upload" => 300L * 1024 * 1024,
                "/api/clipboard/image" => 13L * 1024 * 1024,
                _ => 1024 * 1024,
            };
        bool isElevated = hash != null && elevated.TryGetValue(hash, out DateTime until) && until > DateTime.UtcNow;
        QueryString query = QueryString.Create(ctx.Request.Query.Where(kv => kv.Key != "pc").SelectMany(kv => kv.Value.Select(v => new KeyValuePair<string, string>(kv.Key, v))));
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        TaskCompletionSource<WebSocket> socket = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        tunnels[token] = (pc.Id, socket, done);
        WebSocket tunnel = null;
        CancellationToken ct = ctx.RequestAborted;
        try
        {
            try
            {
                await SendAgent(agent, new { t = "http", id = token });
                tunnel = await socket.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
            }
            catch
            {
                if (!ct.IsCancellationRequested)
                {
                    ctx.Response.StatusCode = 504;
                    await ctx.Response.WriteAsJsonAsync(new { error = $"{pc.Name} 가 응답하지 않습니다." });
                }
                return;
            }
            byte[] head = JsonSerializer.SerializeToUtf8Bytes(new
            {
                method = ctx.Request.Method,
                path = path + query.ToUriComponent(),
                email,
                session = hash ?? "",
                elevated = isElevated,
                totp = db.HasTotp(email),
                contentType = ctx.Request.ContentType,
                length = ctx.Request.ContentLength,
            });
            await tunnel.SendAsync(head, WebSocketMessageType.Text, true, ct);
            byte[] buffer = new byte[64 * 1024];
            Task<string> answer = ReceiveTextMessage(tunnel, buffer, ct);
            if (!isGet)
            {
                byte[] part = new byte[64 * 1024];
                int n;
                while (!answer.IsCompleted && (n = await ctx.Request.Body.ReadAsync(part, ct)) > 0)
                {
                    Task sending = tunnel.SendAsync(new ArraySegment<byte>(part, 0, n), WebSocketMessageType.Binary, true, ct);
                    if (await Task.WhenAny(sending, answer) == sending)
                    {
                        if (sending.IsFaulted && await Task.WhenAny(answer, Task.Delay(2000, ct)) == answer && answer.IsCompletedSuccessfully)
                            break;
                        await sending;
                        continue;
                    }
                    _ = sending.ContinueWith(t => t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                    break;
                }
            }
            if (!answer.IsCompleted)
                await tunnel.SendAsync("{}"u8.ToArray(), WebSocketMessageType.Text, true, ct);
            string resHead = await answer;
            if (resHead == null)
            {
                ctx.Response.StatusCode = 502;
                await ctx.Response.WriteAsJsonAsync(new { error = $"{pc.Name} 에서 답을 받지 못했습니다. 잠시 뒤 다시 시도하세요." });
                return;
            }
            using (JsonDocument doc = JsonDocument.Parse(resHead))
            {
                JsonElement h = doc.RootElement;
                ctx.Response.StatusCode = h.GetProperty("status").GetInt32();
                if (h.TryGetProperty("contentType", out JsonElement type) && type.ValueKind == JsonValueKind.String)
                    ctx.Response.ContentType = type.GetString() is string ct2 && (ct2.StartsWith("application/json", StringComparison.OrdinalIgnoreCase) || ct2.StartsWith("text/plain", StringComparison.OrdinalIgnoreCase)) ? ct2 : "application/octet-stream";
                if (h.TryGetProperty("disposition", out JsonElement disp) && disp.ValueKind == JsonValueKind.String)
                    ctx.Response.Headers.ContentDisposition = disp.GetString();
                if (h.TryGetProperty("length", out JsonElement len) && len.ValueKind == JsonValueKind.Number)
                    ctx.Response.ContentLength = len.GetInt64();
            }
            while (true)
            {
                WebSocketReceiveResult r = await tunnel.ReceiveAsync(buffer, ct);
                if (r.MessageType != WebSocketMessageType.Binary)
                    break;
                await ctx.Response.Body.WriteAsync(buffer.AsMemory(0, r.Count), ct);
            }
        }
        catch (Exception e)
        {
            if (!ctx.Response.HasStarted && !ct.IsCancellationRequested)
            {
                ctx.Response.StatusCode = 502;
                await ctx.Response.WriteAsJsonAsync(new { error = $"{pc.Name} 와 통신하지 못했습니다: {e.Message}" });
            }
            else
            {
                ctx.Abort();
            }
        }
        finally
        {
            tunnels.TryRemove(token, out _);
            if (tunnel != null)
                await CloseQuietly(tunnel);
            done.TrySetResult();
        }
    }

    static async Task RelayToAgent(HttpContext ctx, string email, string pcId, Access access)
    {
        PcEntry pc = LoadPcs().FirstOrDefault(p => p.Id == pcId);
        using WebSocket browser = await ctx.WebSockets.AcceptWebSocketAsync();
        if (pc == null || !agents.TryGetValue(pc.Id, out AgentConn agent))
        {
            await SendText(browser, new { t = "offline" });
            await CloseQuietly(browser);
            return;
        }
        string ip = ctx.Connection.RemoteIpAddress?.ToString();
        string who = Access.IsGuest(email) ? "공유 링크" : email;
        (string client, bool auto) = PageOf(ctx);
        Relay me = new() { Cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted), PcId = pc.Id, Email = email, View = access.View, Ip = ip, Client = client };
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
        Relay previous = null;
        if (access.View)
        {
            Relay[] viewers = relays.Values.Where(r => r.View && r.PcId == pc.Id).OrderBy(r => r.Since).ToArray();
            if (viewers.Length >= MaxViewers)
                previous = viewers.FirstOrDefault(r => client != null && r.Client == client) ?? viewers[0];
        }
        else
        {
            relays.TryGetValue(pc.Id, out previous);
        }
        if (previous != null && auto && previous.Client != client)
        {
            await RefuseReturn(ctx, browser, who, ip, previous.Ip);
            me.Cts.Dispose();
            return;
        }
        if (previous != null)
        {
            Log($"{pc.Name}: 새 접속({ip}, {who})이 들어와 기존 연결을 끊습니다");
            previous.EndReason ??= ReplacedBy(previous.Ip, ip);
            previous.Stop(ip ?? "다른 곳");
        }
        string relayKey = access.View ? pc.Id + "/" + token : pc.Id;
        relays[relayKey] = me;
        StopAtExpiry(email, me.Cts);
        WatchSession(CurrentSession(ctx).TokenHash, me.Cts.Token, () =>
        {
            Log($"로그아웃된 기기의 원격 연결을 끊습니다 ({ip}, {who}) → {pc.Name}");
            me.EndReason ??= "로그아웃됨";
            me.Stop(null);
        });
        TaskCompletionSource<WebSocket> socket = new(TaskCreationOptions.RunContinuationsAsynchronously);
        TaskCompletionSource done = new(TaskCreationOptions.RunContinuationsAsynchronously);
        tunnels[token] = (pc.Id, socket, done);
        long connId = 0;
        System.Diagnostics.Stopwatch connTime = System.Diagnostics.Stopwatch.StartNew();
        WebSocket tunnel = null;
        Task down = null;
        try
        {
            await SendAgent(agent, new { t = "open", id = token, email = access.Guest ? GuestName : email, view = access.View, guest = access.Guest });
            tunnel = await socket.Task.WaitAsync(TimeSpan.FromSeconds(15), me.Cts.Token);
            me.Tunnel = tunnel;
            if (me.KickedBy != null || me.Cts.IsCancellationRequested)
                tunnel.Abort();
            Log($"원격 연결 시작 {ip} ({who}) → {pc.Name}");
            me.ConnId = connId = db.StartConnection(who, ip, $"[{pc.Name}] " + ctx.Request.Headers.UserAgent);
            NoteLastDrop(ctx, who, connId, client);
            Task a = access.View ? PumpFiltered(browser, tunnel, t => Access.MaySend(t, access.Guest), false, me.Cts.Token) : Pump(browser, tunnel, me.Cts.Token);
            Task b = down = access.View ? PumpFiltered(tunnel, browser, t => Access.MayReceive(t, access.Guest), true, me.Cts.Token, me) : Pump(tunnel, browser, me.Cts.Token, me);
            Task first = await Task.WhenAny(a, b);
            me.EndReason ??= access.Guest && !(db.ShareExpiry(email) > DateTime.UtcNow.AddSeconds(2)) ? "공유 시간이 끝남" : ctx.RequestAborted.IsCancellationRequested ? "브라우저 쪽 회선이 끊김" : first == a ? a.IsCompletedSuccessfully ? "브라우저가 닫음" : "브라우저 쪽 회선이 끊김" : b.IsCompletedSuccessfully ? $"{pc.Name} 가 닫음" : $"{pc.Name} 쪽 회선이 끊김";
        }
        catch
        {
            if (tunnel == null && me.KickedBy == null)
                await SendText(browser, new { t = "offline" });
        }
        finally
        {
            tunnels.TryRemove(token, out _);
            relays.TryRemove(new KeyValuePair<string, Relay>(relayKey, me));
            if (me.KickedBy != null)
            {
                if (down != null)
                    await Task.WhenAny(down, Task.Delay(1000));
                if (me.Partial)
                    try
                    {
                        using CancellationTokenSource end = new(TimeSpan.FromSeconds(3));
                        await browser.SendAsync(ArraySegment<byte>.Empty, WebSocketMessageType.Binary, true, end.Token);
                    }
                    catch
                    {
                    }
                await SendText(browser, new { t = "kicked", ip = me.KickedBy });
            }
            if (tunnel != null)
                await CloseQuietly(tunnel);
            await CloseQuietly(browser);
            try { me.Cts.Cancel(); } catch { }
            done.TrySetResult();
            if (connId != 0)
            {
                db.EndConnection(connId, connTime.Elapsed, me.EndReason);
                Log($"원격 연결 종료 {ip} ({who}) → {pc.Name} {connTime.Elapsed:hh\\:mm\\:ss} · {me.EndReason}");
            }
            me.Cts.Dispose();
        }
    }
}
