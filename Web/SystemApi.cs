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
    static void MapSystemApi(WebApplication app)
    {
        VirtualDisplay.Init(config, Log);
        app.MapGet("/healthz", (HttpContext ctx) =>
        {
            try
            {
                db.GetSetting("health");
                return Results.Text(IPAddress.IsLoopback(ctx.Connection.RemoteIpAddress ?? IPAddress.None) ? "ok " + SystemControl.Version : "ok");
            }
            catch
            {
                return Results.Text("db", statusCode: 503);
            }
        });

        app.MapGet("/api/system", (HttpContext ctx) =>
        {
            if (CurrentUser(ctx) == null)
                return Results.Unauthorized();
            string folder = null;
            try { folder = FileTransfer.DefaultFolder(config); }
            catch (IOException) { }
            return Results.Json(new
            {
                version = SystemControl.Version,
                autoStart = SystemControl.AutoStart,
                updateUrl = !string.IsNullOrWhiteSpace(config.GitHubRepo),
                repo = config.GitHubRepo,
                machine = Environment.MachineName,
                adapters = SystemControl.Adapters(),
                publicIp = ipWatcher?.Current,
                domain = config.PublicDomain,
                domainIp = ipWatcher?.DomainIp,
                secure = SecureService.Installed,
                secureReady = SystemStats.IsAdmin,
                viewOnly = HostGuard.ViewOnly,
                virtualDisplay = VirtualDisplay.State(),
                fileFolder = folder,
            });
        });

        app.MapGet("/api/display", (HttpContext ctx) =>
        {
            if (CurrentUser(ctx) == null)
                return Results.Unauthorized();
            var cur = DisplayModes.Current;
            return Results.Json(new
            {
                width = cur.Width,
                height = cur.Height,
                modes = DisplayModes.List().Select(m => new { width = m.Width, height = m.Height }),
            });
        });

        app.MapPost("/api/display", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            DisplayRequest req = await ctx.Request.ReadFromJsonAsync<DisplayRequest>();
            if (req == null)
                return Results.BadRequest();
            string error = DisplayModes.Set(req.Width, req.Height);
            if (error != null)
                return Results.Json(new { ok = false, error });
            Log($"화면 해상도를 {req.Width}×{req.Height} 로 바꿈 ({email})");
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/power", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            ActionRequest req = await ctx.Request.ReadFromJsonAsync<ActionRequest>();
            if (req == null || !SystemControl.Power(req.Action))
                return Results.BadRequest();
            Log($"전원 명령 '{req.Action}' ({email})");
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/autostart", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            ToggleRequest req = await ctx.Request.ReadFromJsonAsync<ToggleRequest>();
            SystemControl.AutoStart = req?.Enabled == true;
            Log($"자동 실행 {(SystemControl.AutoStart ? "켬" : "끔")} ({email})");
            return Results.Json(new { autoStart = SystemControl.AutoStart });
        });

        app.MapPost("/api/secure", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            ToggleRequest req = await ctx.Request.ReadFromJsonAsync<ToggleRequest>();
            bool on = req?.Enabled == true;
            string error = null;
            try
            {
                await Task.Run(on ? SecureService.Install : SecureService.Uninstall);
                if (on)
                    error = await Task.Run(SecureService.Problem);
            }
            catch (Exception e)
            {
                error = e.Message;
            }
            Log($"잠금 화면·UAC 조작 {(on ? "켜기" : "끄기")} ({email}){(error == null ? "" : ": " + error)}");
            return Results.Json(new { enabled = SecureService.Installed, error });
        });

        app.MapPost("/api/virtual-display", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            VirtualDisplayRequest req = await ctx.Request.ReadFromJsonAsync<VirtualDisplayRequest>();
            if (req == null || req.Mode != null && !VirtualDisplay.ValidMode(req.Mode))
                return Results.BadRequest();
            if (req.Mode != null)
            {
                VirtualDisplay.SetMode(req.Mode);
                Log($"가상 모니터 설정: {req.Mode} ({email})");
            }
            string error = null;
            if (req.Install)
            {
                Log($"가상 모니터 드라이버 설치 시작 ({email})");
                error = await VirtualDisplaySetup.Install(Http, () => VirtualDisplay.Installed);
                Log(error == null ? "가상 모니터 드라이버를 설치했습니다." : $"가상 모니터 드라이버 설치 실패: {error}");
                VirtualDisplay.Retry();
            }
            return Results.Json(new { state = VirtualDisplay.State(), error });
        });

        app.MapPost("/api/update/upload", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            var limit = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (limit is { IsReadOnly: false })
                limit.MaxRequestBodySize = 300L * 1024 * 1024;
            using MemoryStream ms = new();
            await ctx.Request.Body.CopyToAsync(ms);
            Log($"업데이트 파일 업로드 {ms.Length / 1024 / 1024}MB ({email})");
            string error = InstallUpdate(ms.ToArray(), null, null);
            if (error != null)
                return Results.Json(new { error }, statusCode: 400);
            Log("업데이트 적용, 재시작합니다.");
            return Results.Json(new { ok = true });
        });

        app.MapGet("/api/update/check", async (HttpContext ctx) =>
        {
            if (CurrentUser(ctx) == null)
                return Results.Unauthorized();
            UpdateManifest m = await FetchManifest();
            if (m == null)
                return Results.Json(new { error = "업데이트 정보를 가져오지 못했습니다." }, statusCode: 502);
            return Results.Json(new { current = SystemControl.Version, latest = m.Version, available = IsNewer(m.Version), notes = m.Notes });
        });

        app.MapPost("/api/update/install", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            UpdateManifest m = await FetchManifest();
            if (m == null || string.IsNullOrWhiteSpace(m.Url) || string.IsNullOrWhiteSpace(m.Sha256))
                return Results.Json(new { error = "업데이트 정보가 올바르지 않습니다." }, statusCode: 502);
            if (!IsNewer(m.Version))
                return Results.Json(new { error = "이미 최신 버전입니다." }, statusCode: 400);
            if (!m.Signed)
            {
                Log($"경고: v{m.Version} 업데이트의 서명이 올바르지 않아 설치하지 않았습니다 ({email})");
                return Results.Json(new { error = "업데이트 서명이 올바르지 않아 설치하지 않았습니다." }, statusCode: 502);
            }
            Log($"업데이트 다운로드 {m.Version} ({email})");
            byte[] exe;
            try
            {
                exe = await DownloadAsset(m.Url);
            }
            catch (Exception e)
            {
                Log($"업데이트 다운로드 실패: {e.Message}");
                return Results.Json(new { error = $"새 버전을 내려받지 못했습니다: {e.Message}" }, statusCode: 502);
            }
            string error = InstallRelease(exe, m);
            if (error != null)
                return Results.Json(new { error }, statusCode: 400);
            Log($"업데이트 {m.Version} 적용, 재시작합니다.");
            return Results.Json(new { ok = true });
        });
    }
}
