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
    static void MapToolsApi(WebApplication app)
    {
        _ = Task.Run(async () =>
        {
            while (true)
            {
                await Task.Delay(TimeSpan.FromSeconds(30));
                foreach (var kv in terminals.ToArray())
                {
                    if (DateTime.UtcNow - kv.Value.LastSeen > TimeSpan.FromMinutes(3) && terminals.TryRemove(kv.Key, out TerminalSession gone))
                    {
                        Log($"터미널 닫힘 (응답 없음, {gone.Owner})");
                        gone.Dispose();
                    }
                }
            }
        });

        TerminalSession FindTerminal(HttpContext ctx, string id)
        {
            string hash = CurrentSession(ctx).TokenHash;
            return hash != null && terminals.TryGetValue(hash, out TerminalSession t) && t.Id == id ? t : null;
        }

        app.MapPost("/api/term/open", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            TermRequest req = await ctx.Request.ReadFromJsonAsync<TermRequest>();
            string hash = CurrentSession(ctx).TokenHash;
            if (terminals.TryRemove(hash, out TerminalSession old))
                old.Dispose();
            try
            {
                TerminalSession term = new(req?.Shell, email);
                TerminalSession other = null;
                terminals.AddOrUpdate(hash, term, (_, current) => { other = current; return term; });
                other?.Dispose();
                Log($"터미널 열림 ({term.Shell}, {email}, {ctx.Connection.RemoteIpAddress})");
                return Results.Json(new { id = term.Id, shell = term.Shell });
            }
            catch (Exception e)
            {
                Log($"터미널을 열지 못했습니다: {e.Message}");
                return Results.Json(new { error = e.Message }, statusCode: 500);
            }
        });

        app.MapPost("/api/term/input", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            TermRequest req = await ctx.Request.ReadFromJsonAsync<TermRequest>();
            TerminalSession term = FindTerminal(ctx, req?.Id);
            if (term == null)
                return Results.Json(new { error = "터미널이 닫혔습니다. 다시 여세요." }, statusCode: 410);
            string text = req.Text ?? "";
            if (text.Length > 8000)
                return Results.Json(new { error = "명령이 너무 깁니다." }, statusCode: 400);
            Log($"터미널 명령 ({email}): {Plain(text.Replace("\n", " ⏎ "))}{(text.Length > 200 ? "…" : "")}");
            term.Write(text);
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/term/poll", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            TermRequest req = await ctx.Request.ReadFromJsonAsync<TermRequest>();
            TerminalSession term = FindTerminal(ctx, req?.Id);
            if (term == null)
                return Results.Json(new { error = "터미널이 닫혔습니다. 다시 여세요." }, statusCode: 410);
            var (text, next, exited) = await term.Poll(req.Since, ctx.RequestAborted);
            return Results.Json(new { text, next, exited });
        });

        app.MapPost("/api/term/close", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            TermRequest req = await ctx.Request.ReadFromJsonAsync<TermRequest>();
            string hash = CurrentSession(ctx).TokenHash;
            if (FindTerminal(ctx, req?.Id) != null && terminals.TryRemove(hash, out TerminalSession term))
            {
                term.Dispose();
                Log($"터미널 닫힘 ({email})");
            }
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/logfolder", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            LogFolderRequest req = await ctx.Request.ReadFromJsonAsync<LogFolderRequest>();
            if (req?.Save == true)
            {
                if (RequireConfirm(ctx) is IResult confirm)
                    return confirm;
                if (SetLogFolder(req.Path, email) is string error)
                    return Results.Json(new { error }, statusCode: 400);
            }
            return Results.Json(new { path = FileLog.Folder, custom = FileLog.Custom, standard = FileLog.DefaultFolder });
        });

        app.MapPost("/api/logs", (HttpContext ctx) =>
        {
            if (AuthorizePost(ctx) == null)
                return Results.StatusCode(403);
            return Results.Json(new { logins = db.RecentLogins(100), conns = db.RecentConnections(100), blocks = db.RecentBlocks(100) });
        });

        app.MapPost("/api/services", (HttpContext ctx) =>
        {
            if (AuthorizePost(ctx) == null)
                return Results.StatusCode(403);
            try
            {
                return Results.Json(ServiceList.List());
            }
            catch (Exception e)
            {
                return Results.Json(new { error = e.Message }, statusCode: 500);
            }
        });

        app.MapPost("/api/services/control", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            ServiceRequest req = await ctx.Request.ReadFromJsonAsync<ServiceRequest>();
            string error = await ServiceList.Control(req?.Name, req?.Action);
            if (error != null)
                return Results.Json(new { error }, statusCode: 400);
            Log($"서비스 {req.Action} {req.Name} ({email})");
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/power/schedule", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            ScheduleRequest req = await ctx.Request.ReadFromJsonAsync<ScheduleRequest>();
            if (req?.Action == null)
                return Results.Json(PowerSchedule.Current());
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            if (req.Action == "cancel")
            {
                PowerSchedule.Cancel();
                Log($"전원 예약 취소 ({email})");
                return Results.Json(PowerSchedule.Current());
            }
            if (req.Action is not ("restart" or "shutdown" or "sleep") || req.Minutes < 1 || req.Minutes > 60 * 24 * 7)
                return Results.Json(new { error = "예약 값이 올바르지 않습니다 (1분 ~ 7일)." }, statusCode: 400);
            PowerSchedule.Set(req.Action, DateTime.UtcNow.AddMinutes(req.Minutes));
            Log($"전원 예약: {req.Action} {DateTime.Now.AddMinutes(req.Minutes):MM-dd HH:mm} ({email})");
            return Results.Json(PowerSchedule.Current());
        });

        app.MapPost("/api/procs", (HttpContext ctx) =>
        {
            if (AuthorizePost(ctx) == null)
                return Results.StatusCode(403);
            return Results.Json(ProcessList.List());
        });

        app.MapPost("/api/procs/kill", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            PidRequest req = await ctx.Request.ReadFromJsonAsync<PidRequest>();
            if (req == null)
                return Results.BadRequest();
            string name = ProcessList.Name(req.Pid);
            string error = ProcessList.Kill(req.Pid);
            if (error != null)
                return Results.Json(new { error }, statusCode: 400);
            Log($"프로그램 강제 종료 {name} (PID {req.Pid}, {email})");
            return Results.Json(new { ok = true });
        });
    }
}
