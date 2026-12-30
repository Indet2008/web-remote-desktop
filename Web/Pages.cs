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
    static void MapPages(WebApplication app)
    {
        app.MapGet("/", (HttpContext ctx) =>
        {
            string nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            ctx.Response.Headers["Content-Security-Policy"] =
                $"default-src 'none'; script-src 'self' 'nonce-{nonce}'; style-src 'self' 'unsafe-inline'; " +
                "img-src 'self' data: blob:; connect-src 'self'; manifest-src 'self'; form-action 'self'; " +
                "base-uri 'none'; frame-ancestors 'none'";
            return Results.Content(Resource("index.html").Replace("<script>", $"<script nonce=\"{nonce}\">"), "text/html; charset=utf-8");
        });
        app.MapGet("/emergency", (HttpContext ctx) =>
        {
            string nonce = Convert.ToBase64String(RandomNumberGenerator.GetBytes(16));
            ctx.Response.Headers["Content-Security-Policy"] =
                $"default-src 'none'; script-src 'self' 'nonce-{nonce}'; style-src 'self' 'unsafe-inline'; " +
                "connect-src 'self'; form-action 'none'; base-uri 'none'; frame-ancestors 'none'";
            return Results.Content(Resource("emergency.html").Replace("<script>", $"<script nonce=\"{nonce}\">"), "text/html; charset=utf-8");
        });

        app.MapPost("/api/emergency", async (HttpContext ctx) =>
        {
            string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "-";
            if (!SameOrigin(ctx))
                return Results.StatusCode(403);
            if (emergencyFails.TryGetValue(ip, out var f) && f.Fails >= 5 && f.Until > DateTime.UtcNow)
                return Results.Json(new { error = "너무 많이 틀렸습니다. 1시간 뒤 다시 시도하세요." }, statusCode: 429);
            EmergencyRequest req = await ctx.Request.ReadFromJsonAsync<EmergencyRequest>();
            await Task.Delay(500);
            byte[] given = System.Text.Encoding.UTF8.GetBytes((req?.Key ?? "").Trim().ToLowerInvariant());
            byte[] expected = System.Text.Encoding.UTF8.GetBytes(config.EmergencyKey.ToLowerInvariant());
            if (given.Length != expected.Length || !CryptographicOperations.FixedTimeEquals(given, expected))
            {
                emergencyFails.AddOrUpdate(ip, _ => (1, DateTime.UtcNow.AddHours(1)), (_, v) => (v.Until < DateTime.UtcNow ? 1 : v.Fails + 1, DateTime.UtcNow.AddHours(1)));
                Log($"비상 제어 키 틀림 {ip}");
                return Results.Json(new { error = "비상 키가 틀렸습니다." }, statusCode: 403);
            }
            emergencyFails.TryRemove(ip, out _);
            switch (req.Action)
            {
                case "restart":
                case "shutdown":
                    try
                    {
                        SystemControl.Power(req.Action);
                    }
                    catch (Exception e)
                    {
                        return Results.Json(new { error = e.Message }, statusCode: 500);
                    }
                    Log($"비상 제어: PC {(req.Action == "restart" ? "재부팅" : "끄기")} ({ip})");
                    foreach (string u in db.AdminEmails())
                        mailer.SendNotice(u, "비상 제어가 사용됐습니다", new[] { ("동작", req.Action == "restart" ? "PC 재부팅" : "PC 끄기"), ("IP", ip), ("시각", DateTime.Now.ToString("yyyy-MM-dd HH:mm")) }, "본인이 아니라면 config.json 의 EmergencyKey 를 지우고 Remote 를 다시 켜 새 키를 만드세요.");
                    return Results.Json(new { ok = true });
                case "app":
                    Log($"비상 제어: Remote 다시 시작 ({ip})");
                    string error = SystemControl.RestartSelf();
                    if (error != null)
                        return Results.Json(new { error }, statusCode: 500);
                    return Results.Json(new { ok = true });
                default:
                    return Results.Json(new { error = "알 수 없는 동작" }, statusCode: 400);
            }
        });

        app.MapGet("/qrcode.js", () => Results.Content(Resource("qrcode.js"), "text/javascript; charset=utf-8"));
        string lang = Resource("lang.js").Replace("__DICT__", Lang.Json());
        app.MapGet("/lang.js", () => Results.Content(lang, "text/javascript; charset=utf-8"));
        app.MapGet("/admin.css", () => Results.Content(Resource("admin.css"), "text/css; charset=utf-8"));
        app.MapGet("/manifest.webmanifest", () => Results.Content(Resource("manifest.webmanifest"), "application/manifest+json; charset=utf-8"));
        foreach (string icon in new[] { "icon-192.png", "icon-512.png", "apple-touch-icon.png" })
        {
            byte[] bytes = ResourceBytes(icon);
            app.MapGet("/" + icon, (HttpContext ctx) =>
            {
                ctx.Response.Headers.CacheControl = "public, max-age=86400";
                return Results.Bytes(bytes, "image/png");
            });
        }
    }
}
