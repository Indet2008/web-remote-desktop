using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Remote;

internal static partial class Program
{
    static void EndStreams()
    {
        foreach (var kv in liveStreams.Values)
        {
            kv.Session.Ended("Remote 가 종료됨");
            try { kv.Cts.Cancel(); } catch { }
        }
        foreach (Relay r in relays.Values)
        {
            r.EndReason ??= "Remote 가 종료됨";
            r.Stop(null);
        }
        foreach (AgentConn a in agents.Values)
            try { a.Cts.Cancel(); } catch { }
    }

    static void SaveOpenConnections()
    {
        const string reason = "Remote 가 꺼지거나 다시 시작됨";
        foreach (var kv in liveStreams)
            try { db.EndConnection(kv.Key, DateTime.Now - kv.Value.Started, reason); } catch { }
        foreach (Relay r in relays.Values)
            if (r.ConnId != 0)
                try { db.EndConnection(r.ConnId, DateTime.UtcNow - r.Since, r.EndReason ?? reason); } catch { }
    }

    static void MapStreamApi(WebApplication app)
    {
        app.Lifetime.ApplicationStopping.Register(EndStreams);
        AppDomain.CurrentDomain.ProcessExit += (_, _) => SaveOpenConnections();
        app.Map("/ws", async (HttpContext ctx) =>
        {
            string email = CurrentUser(ctx);
            if (email == null || !ctx.WebSockets.IsWebSocketRequest || !SameOrigin(ctx))
            {
                Log($"원격 연결 거부 {ctx.Connection.RemoteIpAddress}");
                ctx.Response.StatusCode = 403;
                return;
            }

            string pcId = ctx.Request.Query["pc"].ToString();
            Access access = db.GetAccess(email);
            if (access?.Sees(pcId) != true)
            {
                ctx.Response.StatusCode = 403;
                return;
            }
            if (pcId.Length > 0)
            {
                await RelayToAgent(ctx, email, pcId, access);
                return;
            }

            if (HostGuard.Blocked)
            {
                using WebSocket refused = await ctx.WebSockets.AcceptWebSocketAsync();
                await SendText(refused, StreamSession.ClosedMessage());
                await CloseQuietly(refused);
                return;
            }

            bool view = access.View;
            int slot = view ? 1 : 0;
            string who = access.Guest ? "공유 링크" : email;
            int limit = view ? MaxViewers : config.SingleViewer ? 1 : Math.Max(1, config.MaxStreams);
            string newIp = ctx.Connection.RemoteIpAddress?.ToString();
            (string client, bool auto) = PageOf(ctx);
            var rivals = liveStreams.Values.Where(v => v.View == view).OrderBy(v => v.Started).ToArray();
            if (auto && rivals.Length >= limit && !rivals.Any(v => v.Session.Client == client))
            {
                using WebSocket late = await ctx.WebSockets.AcceptWebSocketAsync();
                await RefuseReturn(ctx, late, who, newIp, rivals[^1].Ip);
                return;
            }
            if (!view && config.SingleViewer && !liveStreams.IsEmpty)
            {
                foreach (var kv in liveStreams.Where(kv => !kv.Value.View).ToArray())
                {
                    Log($"새 접속({newIp}, {who})이 들어와 기존 연결을 끊습니다 ({kv.Value.Ip}, {kv.Value.Email})");
                    kv.Value.Session.Ended(ReplacedBy(kv.Value.Ip, newIp));
                    try { await kv.Value.Session.Kick(newIp); await Task.WhenAny(kv.Value.Session.Closed, Task.Delay(700)); } catch { }
                    try { kv.Value.Cts.Cancel(); } catch { }
                }
                for (int i = 0; i < 30 && Volatile.Read(ref activeStreams[slot]) > 0; i++)
                    await Task.Delay(100);
            }
            else if (Volatile.Read(ref activeStreams[slot]) >= limit)
            {
                var oldest = liveStreams.Where(kv => kv.Value.View == view).OrderBy(kv => client == null || kv.Value.Session.Client != client).ThenBy(kv => kv.Value.Started).FirstOrDefault();
                if (oldest.Value.Cts != null)
                {
                    Log($"동시 연결 {limit}개 초과: 가장 오래된 연결을 끊습니다 ({oldest.Value.Ip}, {oldest.Value.Email})");
                    oldest.Value.Session.Ended(ReplacedBy(oldest.Value.Ip, newIp));
                    try { await oldest.Value.Session.Kick(newIp); await Task.WhenAny(oldest.Value.Session.Closed, Task.Delay(700)); } catch { }
                    try { oldest.Value.Cts.Cancel(); } catch { }
                    for (int i = 0; i < 30 && Volatile.Read(ref activeStreams[slot]) >= limit; i++)
                        await Task.Delay(100);
                }
            }
            if (Interlocked.Increment(ref activeStreams[slot]) > limit)
            {
                Interlocked.Decrement(ref activeStreams[slot]);
                Log($"원격 연결 거부 {ctx.Connection.RemoteIpAddress}: 동시 연결 {limit}개 초과");
                ctx.Response.StatusCode = 429;
                return;
            }
            string ip = ctx.Connection.RemoteIpAddress?.ToString();
            string wsHash = CurrentSession(ctx).TokenHash;
            WebSocket accepted = null;
            long connId;
            try
            {
                accepted = await ctx.WebSockets.AcceptWebSocketAsync();
                connId = db.StartConnection(who, ip, ctx.Request.Headers.UserAgent.ToString());
            }
            catch
            {
                Interlocked.Decrement(ref activeStreams[slot]);
                accepted?.Dispose();
                throw;
            }
            using WebSocket ws = accepted;
            Log($"원격 연결 시작 {ip} ({who})");
            NoteLastDrop(ctx, who, connId, client);
            Stopwatch connTime = Stopwatch.StartNew();
            using CancellationTokenSource cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted);
            StreamSession session = new(ws, config, Log) { User = access.Guest ? GuestName : ChatName(email), Stop = cts.Cancel, ViewOnly = view, Guest = access.Guest, Client = client };
            StopAtExpiry(email, cts);
            liveStreams[connId] = (email, ip, DateTime.Now, cts, session, view);
            Task send = session.RunAsync(cts.Token);
            _ = send.ContinueWith(t =>
            {
                if (t.IsFaulted)
                {
                    Log($"화면 전송 중단 ({ip}): {t.Exception?.GetBaseException().Message}");
                    FileLog.Error("화면 전송 중단 상세", t.Exception);
                    session.Ended($"화면 전송 중단: {t.Exception?.GetBaseException().Message}");
                }
                else if (!cts.IsCancellationRequested)
                    session.Ended("화면을 45초 동안 보내지 못함");
                try { cts.Cancel(); } catch { }
            });
            WatchSession(wsHash, cts.Token, () =>
            {
                Log($"로그아웃된 기기의 원격 연결을 끊습니다 ({ip}, {who})");
                session.Ended("로그아웃됨");
                cts.Cancel();
            });
            try
            {
                session.Ended(await ReceiveInput(ws, session, cts.Token));
            }
            catch (Exception e) when (e is WebSocketException or IOException)
            {
                session.Ended("회선이 갑자기 끊김");
            }
            catch (OperationCanceledException)
            {
                session.Ended(ctx.RequestAborted.IsCancellationRequested ? "회선이 갑자기 끊김" : "연결 정리됨");
            }
            finally
            {
                session.MarkClosed();
                cts.Cancel();
                try { await send; } catch { }
                try { await session.Inputs.WaitAsync(TimeSpan.FromSeconds(1)); } catch { }
                Interlocked.Decrement(ref activeStreams[slot]);
                liveStreams.TryRemove(connId, out _);
                if (!view)
                    try { InputInjector.ReleaseAll(session); } catch { }
                db.TouchSession(wsHash);
                db.EndConnection(connId, connTime.Elapsed, session.EndReason);
                Log($"원격 연결 종료 {ip} ({who}) {connTime.Elapsed:hh\\:mm\\:ss} · {session.EndReason}");
            }
        });
    }

    static void WatchSession(string hash, CancellationToken ct, Action revoked) => _ = Task.Run(async () =>
    {
        DateTime expires = DateTime.MinValue, touched = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (db.SessionExpiry(hash) is DateTime until)
                {
                    expires = until;
                    if (DateTime.UtcNow - touched > TimeSpan.FromMinutes(5))
                    {
                        db.TouchSession(hash);
                        touched = DateTime.UtcNow;
                    }
                }
                else if (expires == DateTime.MinValue || DateTime.UtcNow < expires)
                {
                    if (hash != null && terminals.TryRemove(hash, out TerminalSession term))
                        term.Dispose();
                    revoked();
                    return;
                }
            }
            catch
            {
            }
            try { await Task.Delay(TimeSpan.FromSeconds(10), ct); } catch { return; }
        }
    });

    static string ReplacedBy(string oldIp, string newIp) => oldIp == newIp ? "같은 곳에서 다시 접속" : $"다른 곳({newIp})에서 접속";

    static readonly ConcurrentDictionary<string, long> pageConns = new();

    static (string Client, bool Auto) PageOf(HttpContext ctx)
    {
        string id = ctx.Request.Query["cid"].ToString();
        if (id.Length is < 8 or > 40 || !id.All(char.IsAsciiLetterOrDigit))
            return (null, false);
        return (id, ctx.Request.Query["auto"] == "1");
    }

    static async Task RefuseReturn(HttpContext ctx, WebSocket ws, string who, string ip, string rivalIp)
    {
        Log($"다른 곳({rivalIp})에서 쓰는 중이라 자동 재연결을 받지 않았습니다 ({ip}, {who})");
        NoteLastDrop(ctx, who, 0, PageOf(ctx).Client);
        await SendText(ws, new { t = "kicked", ip = rivalIp ?? "다른 곳" });
        await CloseQuietly(ws);
    }

    static void NoteLastDrop(HttpContext ctx, string who, long connId, string client)
    {
        long before = 0;
        if (client != null)
        {
            pageConns.TryGetValue(client, out before);
            if (connId != 0)
            {
                if (pageConns.Count > 500)
                    pageConns.Clear();
                pageConns[client] = connId;
            }
        }
        string why = ctx.Request.Query["why"].ToString();
        string note = why switch
        {
            "silent" => "브라우저가 30초 동안 신호를 받지 못함",
            "slow" => "브라우저가 10초 안에 연결하지 못함",
            _ when int.TryParse(why, out int code) && code is >= 1000 and < 5000 => $"브라우저 종료 코드 {code}",
            _ => null,
        };
        if (note == null)
            return;
        if (int.TryParse(ctx.Request.Query["gap"], out int gap) && gap is >= 0 and < 100000)
            note += $", 마지막 신호 {gap}초 전";
        if (ctx.Request.Query["hid"] == "1")
            note += ", 창이 가려져 있었음";
        try
        {
            if (before != 0)
                db.NoteConnection(before, note);
            else if (connId != 0)
                db.NoteConnection(who, connId, note);
        }
        catch (Exception e) { Log($"끊긴 이유를 저장하지 못했습니다: {e.Message}"); }
        if (connId != 0)
            Log($"다시 연결됨 ({who}): {note}");
    }

    static string ChatName(string email) => string.IsNullOrWhiteSpace(email) ? "원격 사용자" : email.Split('@')[0];

    static async Task<string> ReceiveInput(WebSocket ws, StreamSession session, CancellationToken ct)
    {
        byte[] buffer = new byte[16 * 1024];
        int bad = 0;
        while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
        {
            using MemoryStream ms = new();
            WebSocketReceiveResult result;
            do
            {
                using CancellationTokenSource idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                idle.CancelAfter(TimeSpan.FromSeconds(90));
                try
                {
                    result = await ws.ReceiveAsync(buffer, idle.Token);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return "브라우저에서 90초 동안 응답 없음";
                }
                if (result.MessageType == WebSocketMessageType.Close)
                    return "브라우저가 닫음";
                ms.Write(buffer, 0, result.Count);
                if (ms.Length > 4 * 1024 * 1024)
                    return "너무 큰 입력";
            }
            while (!result.EndOfMessage);

            try
            {
                using JsonDocument doc = JsonDocument.Parse(ms.ToArray());
                session.Handle(doc.RootElement);
            }
            catch (Exception e)
            {
                if (++bad <= 3)
                    Log($"입력 처리 오류: {e.Message}{(bad == 3 ? " (이 연결에서는 더 기록하지 않습니다)" : "")}");
            }
        }
        return "연결 정리됨";
    }
}
