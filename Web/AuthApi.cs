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
    static void MapAuthApi(WebApplication app)
    {
        app.MapGet("/api/me", (HttpContext ctx) =>
        {
            string email = CurrentUser(ctx);
            Access access = email == null ? null : db.GetAccess(email);
            if (access == null)
                return Results.Unauthorized();
            return Results.Json(new { email = access.Guest ? "" : email, role = access.Role, expires = access.Guest ? db.ShareExpiry(email) : null });
        });

        app.MapPost("/api/login", async (HttpContext ctx) =>
        {
            string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
            LoginRequest req = await ctx.Request.ReadFromJsonAsync<LoginRequest>();
            if (!lockouts.TryBegin(ip, out _))
                return Results.Json(new { error = "로그인 시도가 너무 많습니다. 잠시 후 다시 시도하세요." }, statusCode: 429);
            await Task.Delay(400);
            string ua = ctx.Request.Headers.UserAgent.ToString();
            string account = Database.Normalize(req?.Email);
            if (account.Length > 200)
                return Results.Json(new { error = "이메일 또는 비밀번호가 올바르지 않습니다." }, statusCode: 401);
            int af = 0;
            if (account.Length > 0 && !accountLocks.TryBegin(account, out af))
            {
                lockouts.Refund(ip);
                return Results.Json(new { error = "이 계정은 로그인 실패가 많아 잠시 잠겼습니다. 15분 뒤 다시 시도하세요." }, statusCode: 429);
            }
            IResult Fail(string reason, string message)
            {
                db.AddLoginLog(ip, req?.Email, false, ua);
                if (account.Length > 0)
                {
                    if (af == 10 && db.UserExists(account))
                        mailer.SendNotice(account, "로그인 실패가 반복돼 계정을 잠갔습니다", new[] { ("시각", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")), ("마지막 시도 IP", ip), ("기기", ua) },
                            "15분 동안 이 계정으로 로그인할 수 없습니다. 본인이 아니라면 비밀번호를 바꾸고 2단계 인증을 켜 두세요.");
                }
                Log($"로그인 실패 {ip} ({Plain(account)}) {reason}");
                return Results.Json(new { error = message }, statusCode: 401);
            }

            if (req == null || !db.Verify(req.Email, req.Password))
                return Fail("비밀번호", "이메일 또는 비밀번호가 올바르지 않습니다.");

            var totp = db.GetTotp(req.Email);
            if (totp.Secret != null)
            {
                if (string.IsNullOrWhiteSpace(req.Code))
                {
                    lockouts.Refund(ip);
                    accountLocks.Refund(account);
                    return Results.Json(new { need = "totp" });
                }
                long? step = Totp.Match(Totp.Unprotect(totp.Secret), req.Code, totp.LastStep);
                if (step == null || !db.UseTotpStep(req.Email, step.Value))
                    return Fail("인증 코드", "인증 코드가 올바르지 않습니다.");
            }

            lockouts.Clear(ip);
            accountLocks.Clear(account);
            bool newIp = !db.KnownLoginIp(account, ip);
            db.AddLoginLog(ip, req.Email, true, ua);
            if (newIp && config.LoginAlertEmail)
                mailer.SendNotice(account, "새 위치에서 로그인했습니다", new[] { ("시각", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")), ("IP", ip), ("기기", ua), ("PC", Environment.MachineName) },
                    "본인이 아니라면 바로 메뉴 → 계정에서 비밀번호를 바꾸고 다른 기기를 모두 로그아웃하세요.");
            string token = db.CreateSession(req.Email, TimeSpan.FromHours(config.SessionHours), ip, ua);
            db.GetSessionUser(token, out string newHash);
            elevated[newHash] = DateTime.UtcNow.AddMinutes(10);
            ctx.Response.Cookies.Append(CookieName, token, new CookieOptions
            {
                HttpOnly = true,
                Secure = https,
                SameSite = SameSiteMode.Strict,
                Path = "/",
                MaxAge = TimeSpan.FromHours(config.SessionHours),
            });
            Log($"로그인 성공 {ip} ({req.Email})");
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/confirm", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
            TotpRequest req = await ctx.Request.ReadFromJsonAsync<TotpRequest>();
            if (TooManyTries(ip, email))
                return Results.Json(new { error = "시도가 너무 많습니다. 잠시 후 다시 시도하세요." }, statusCode: 429);
            await Task.Delay(400);
            bool ok = req != null && db.Verify(email, req.Password);
            var totp = db.GetTotp(email);
            bool used = false;
            if (ok && totp.Secret != null)
            {
                byte[] secret = Totp.Unprotect(totp.Secret);
                long? step = Totp.Match(secret, req.Code, totp.LastStep);
                ok = step != null && db.UseTotpStep(email, step.Value);
                used = !ok && Totp.Match(secret, req.Code, 0) != null;
            }
            if (!ok)
            {
                Log($"본인 확인 실패 {ip} ({email})");
                return Results.Json(new { error = used ? "이미 쓴 인증 코드입니다. 인증 앱에 새 코드가 나오면 입력하세요." : totp.Secret != null ? "비밀번호 또는 인증 코드가 올바르지 않습니다." : "비밀번호가 올바르지 않습니다." }, statusCode: 400);
            }
            ClearTries(ip, email);
            elevated[CurrentSession(ctx).TokenHash] = DateTime.UtcNow.AddMinutes(10);
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/logout", (HttpContext ctx) =>
        {
            if (AuthorizePost(ctx) == null)
                return Results.StatusCode(403);
            if (ctx.Request.Cookies.TryGetValue(CookieName, out string token))
                db.DeleteSession(token);
            ctx.Response.Cookies.Delete(CookieName, new CookieOptions { HttpOnly = true, Secure = https, SameSite = SameSiteMode.Strict, Path = "/" });
            return Results.Json(new { ok = true });
        });
    }
}
