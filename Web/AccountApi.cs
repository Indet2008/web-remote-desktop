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
    static void MapAccountApi(WebApplication app)
    {
        app.MapGet("/api/account", (HttpContext ctx) =>
        {
            var (email, hash) = CurrentSession(ctx);
            if (email == null)
                return Results.Unauthorized();
            bool admin = db.GetAccess(email)?.Admin == true;
            return Results.Json(new
            {
                me = email,
                totp = db.HasTotp(email),
                users = admin ? db.ListUsers() : new(),
                pcs = admin ? PcNames().Select(p => new { id = p.Id, name = p.Name }) : null,
                sessions = db.ListSessions(email, hash),
                logins = admin ? db.RecentLogins(50) : new(),
                connections = admin ? db.RecentConnections(50) : new(),
            });
        });


        app.MapPost("/api/totp/setup", (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            byte[] secret = Totp.NewSecret();
            totpSetups[email] = (secret, DateTime.UtcNow.AddMinutes(10));
            return Results.Json(new { uri = Totp.Uri(secret, email), key = Totp.Base32(secret) });
        });

        app.MapPost("/api/totp/enable", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            TotpRequest req = await ctx.Request.ReadFromJsonAsync<TotpRequest>();
            if (!totpSetups.TryGetValue(email, out var setup) || setup.Expires < DateTime.UtcNow)
                return Results.Json(new { error = "QR 코드가 만료됐습니다. 다시 시작해 주세요." }, statusCode: 400);
            long? step = Totp.Match(setup.Secret, req?.Code, 0);
            if (step == null)
                return Results.Json(new { error = "인증 코드가 올바르지 않습니다. 앱에 표시된 6자리를 입력하세요." }, statusCode: 400);
            db.SetTotp(email, Totp.Protect(setup.Secret), step.Value);
            totpSetups.TryRemove(email, out _);
            Log($"2단계 인증 켬 ({email})");
            SecurityNotice(ctx, email, "2단계 인증을 켰습니다");
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/totp/disable", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            TotpRequest req = await ctx.Request.ReadFromJsonAsync<TotpRequest>();
            string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
            if (TooManyTries(ip, email))
                return Results.Json(new { error = "시도가 너무 많습니다. 잠시 후 다시 시도하세요." }, statusCode: 429);
            await Task.Delay(400);
            var totp = db.GetTotp(email);
            if (req == null || !db.Verify(email, req.Password))
                return Results.Json(new { error = "비밀번호가 올바르지 않습니다." }, statusCode: 400);
            if (totp.Secret != null)
            {
                long? step = Totp.Match(Totp.Unprotect(totp.Secret), req.Code, totp.LastStep);
                if (step == null || !db.UseTotpStep(email, step.Value))
                    return Results.Json(new { error = "인증 코드가 올바르지 않습니다." }, statusCode: 400);
            }
            ClearTries(ip, email);
            db.SetTotp(email, null, 0);
            Log($"2단계 인증 끔 ({email})");
            SecurityNotice(ctx, email, "2단계 인증을 껐습니다");
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/account/password", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (db.HasTotp(email) && RequireConfirm(ctx) is IResult confirm)
                return confirm;
            PasswordRequest req = await ctx.Request.ReadFromJsonAsync<PasswordRequest>();
            string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
            if (TooManyTries(ip, email))
                return Results.Json(new { error = "시도가 너무 많습니다. 잠시 후 다시 시도하세요." }, statusCode: 429);
            await Task.Delay(400);
            if (req == null || !db.Verify(email, req.Current))
                return Results.Json(new { error = "현재 비밀번호가 올바르지 않습니다." }, statusCode: 400);
            ClearTries(ip, email);
            if ((req.Next ?? "").Length < 10)
                return Results.Json(new { error = "새 비밀번호는 10자 이상이어야 합니다." }, statusCode: 400);
            db.SetUser(email, req.Next);
            int revoked = db.DeleteOtherSessions(email, CurrentSession(ctx).TokenHash);
            Log($"비밀번호 변경 ({email}), 다른 기기 {revoked}개 로그아웃");
            SecurityNotice(ctx, email, "비밀번호를 바꿨습니다");
            return Results.Json(new { ok = true, revoked });
        });

        app.MapPost("/api/account/email/code", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            EmailChangeRequest req = await ctx.Request.ReadFromJsonAsync<EmailChangeRequest>();
            string target = Database.Normalize(req?.Email);
            if (!target.Contains('@') || target.Length > 200)
                return Results.Json(new { error = "이메일 형식이 아닙니다." }, statusCode: 400);
            if (target == email)
                return Results.Json(new { error = "지금 쓰는 이메일과 같습니다." }, statusCode: 400);
            if (db.UserExists(target))
                return Results.Json(new { error = "이미 다른 계정이 쓰는 이메일입니다." }, statusCode: 400);
            if (!mailer.Enabled)
                return Results.Json(new { ok = true, skipped = true });
            if (!mailLimits.TryBegin(email, out _))
                return Results.Json(new { error = "인증번호를 너무 많이 보냈습니다. 15분 뒤 다시 시도하세요." }, statusCode: 429);
            string error = await Task.Run(() => mailer.SendCode(target));
            if (error != null)
                return Results.Json(new { error }, statusCode: 400);
            Log($"이메일 변경 인증번호 발송 {target} ({email})");
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/account/email", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            EmailChangeRequest req = await ctx.Request.ReadFromJsonAsync<EmailChangeRequest>();
            string target = Database.Normalize(req?.Email);
            if (!target.Contains('@') || target.Length > 200)
                return Results.Json(new { error = "이메일 형식이 아닙니다." }, statusCode: 400);
            if (target == email)
                return Results.Json(new { error = "지금 쓰는 이메일과 같습니다." }, statusCode: 400);
            if (db.UserExists(target))
                return Results.Json(new { error = "이미 다른 계정이 쓰는 이메일입니다." }, statusCode: 400);
            if (mailer.Enabled && mailer.CheckCode(target, req.Code) is string codeError)
                return Results.Json(new { error = codeError }, statusCode: 400);
            if (!db.RenameUser(email, target))
                return Results.Json(new { error = "이메일을 바꾸지 못했습니다." }, statusCode: 400);
            accountLocks.Clear(email);
            Log($"계정 이메일 변경 {email} → {target}");
            string ip = ctx.Connection.RemoteIpAddress?.ToString();
            var rows = new[] { ("이전 이메일", email), ("새 이메일", target), ("시각", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")), ("IP", ip), ("PC", Environment.MachineName) };
            _ = Task.Run(() =>
            {
                try { mailer.SendNotice(email, "Remote 계정 이메일이 바뀌었습니다", rows, "본인이 바꾼 게 아니라면 새 이메일로 로그인해 비밀번호를 바꾸거나, PC 의 Remote 창에서 users 명령으로 확인하세요."); } catch { }
                try { mailer.SendNotice(target, "Remote 계정 이메일이 바뀌었습니다", rows, "이제 이 이메일로 로그인합니다. 비밀번호와 2단계 인증은 그대로입니다."); } catch { }
            });
            return Results.Json(new { ok = true, email = target });
        });

        app.MapPost("/api/account/users", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            NewUserRequest req = await ctx.Request.ReadFromJsonAsync<NewUserRequest>();
            string target = Database.Normalize(req?.Email);
            if (!target.Contains('@') || target.Length > 200)
                return Results.Json(new { error = "이메일 형식이 아닙니다." }, statusCode: 400);
            if ((req.Password ?? "").Length < 10)
                return Results.Json(new { error = "비밀번호는 10자 이상이어야 합니다." }, statusCode: 400);
            if (db.UserExists(target))
                return Results.Json(new { error = "이미 있는 계정입니다." }, statusCode: 400);
            Access access = RequestedAccess(req, out string accessError);
            if (access == null)
                return Results.Json(new { error = accessError }, statusCode: 400);
            if (mailer.Enabled && mailer.CheckCode(target, req.Code) is string codeError)
                return Results.Json(new { error = codeError }, statusCode: 400);
            db.SetUser(target, req.Password);
            db.SetAccess(target, access);
            Log($"계정 추가 {target} [{RoleName(access.Role)}] ({email})");
            SecurityNotice(ctx, email, "새 계정을 추가했습니다", ("추가한 계정", target), ("권한", RoleName(access.Role)));
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/account/users/code", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            NewUserRequest req = await ctx.Request.ReadFromJsonAsync<NewUserRequest>();
            string target = Database.Normalize(req?.Email);
            if (!target.Contains('@') || target.Length > 200)
                return Results.Json(new { error = "이메일 형식이 아닙니다." }, statusCode: 400);
            if (db.UserExists(target))
                return Results.Json(new { error = "이미 있는 계정입니다." }, statusCode: 400);
            if (!mailer.Enabled)
                return Results.Json(new { ok = true, skipped = true });
            if (!mailLimits.TryBegin(email, out _))
                return Results.Json(new { error = "인증번호를 너무 많이 보냈습니다. 15분 뒤 다시 시도하세요." }, statusCode: 429);
            string error = await Task.Run(() => mailer.SendCode(target));
            if (error != null)
                return Results.Json(new { error }, statusCode: 400);
            Log($"인증번호 발송 {target} ({email})");
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/account/users/delete", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            NewUserRequest req = await ctx.Request.ReadFromJsonAsync<NewUserRequest>();
            string target = Database.Normalize(req?.Email);
            if (target == email)
                return Results.Json(new { error = "지금 로그인한 계정은 삭제할 수 없습니다." }, statusCode: 400);
            if (!db.DeleteUser(target))
                return Results.Json(new { error = "없는 계정입니다." }, statusCode: 400);
            Kick(target);
            RevokeSharesBy(target);
            Log($"계정 삭제 {target} ({email})");
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/account/users/access", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            NewUserRequest req = await ctx.Request.ReadFromJsonAsync<NewUserRequest>();
            string target = Database.Normalize(req?.Email);
            if (target == email)
                return Results.Json(new { error = "지금 로그인한 계정의 권한은 바꿀 수 없습니다." }, statusCode: 400);
            Access access = RequestedAccess(req, out string accessError);
            if (access == null)
                return Results.Json(new { error = accessError }, statusCode: 400);
            if (!db.SetAccess(target, access))
                return Results.Json(new { error = "없는 계정입니다." }, statusCode: 400);
            Kick(target);
            if (!access.Admin)
                RevokeSharesBy(target);
            Log($"계정 권한 변경 {target} [{RoleName(access.Role)}] ({email})");
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/account/sessions/revoke", async (HttpContext ctx) =>
        {
            var (email, hash) = CurrentSession(ctx);
            if (AuthorizePost(ctx) == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            RevokeRequest req = await ctx.Request.ReadFromJsonAsync<RevokeRequest>();
            int count = req?.Id == "others" ? db.DeleteOtherSessions(email, hash) : db.DeleteSessionById(email, req?.Id ?? "") ? 1 : 0;
            Log($"기기 로그아웃 {count}개 ({email})");
            return Results.Json(new { ok = true, count });
        });
    }
}
