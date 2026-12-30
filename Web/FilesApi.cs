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
    static string UploadError(Exception e) => e switch
    {
        UnauthorizedAccessException => "이 폴더에 저장할 권한이 없습니다.",
        IOException { HResult: unchecked((int)0x80070070) or unchecked((int)0x80070027) } => "저장할 공간이 부족합니다.",
        _ => e.Message,
    };

    static void MapFilesApi(WebApplication app)
    {
        app.MapPost("/api/files/list", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            PathRequest req = await ctx.Request.ReadFromJsonAsync<PathRequest>();
            try
            {
                return Results.Json(FileTransfer.List(req?.Path));
            }
            catch (Exception e)
            {
                return Results.Json(new { error = e is UnauthorizedAccessException ? "접근 권한이 없는 폴더입니다." : e.Message }, statusCode: 400);
            }
        });

        app.MapPost("/api/files/upload", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            var limit = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (limit is { IsReadOnly: false })
                limit.MaxRequestBodySize = 8L * 1024 * 1024 * 1024;
            string folder = ctx.Request.Query["dir"].ToString();
            try
            {
                folder = string.IsNullOrWhiteSpace(folder) ? FileTransfer.DefaultFolder(config) : Path.GetFullPath(folder);
                if (!Directory.Exists(folder))
                    return Results.Json(new { error = "폴더가 없습니다." }, statusCode: 400);
                if (ctx.Request.ContentLength is long need && FileTransfer.FreeSpace(folder) is long free && need > free)
                    return Results.Json(new { error = $"저장할 공간이 부족합니다. (파일 {need / 1048576}MB, 남은 공간 {free / 1048576}MB)" }, statusCode: 400);
                string name = FileTransfer.SafeName(ctx.Request.Query["name"]), path;
                string temp = Path.Combine(folder, $"{Guid.NewGuid():N}.uploading");
                try
                {
                    await using (FileStream fs = new(temp, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 16, true))
                        await ctx.Request.Body.CopyToAsync(fs, ctx.RequestAborted);
                    path = FileTransfer.Finish(temp, folder, name);
                }
                catch (Exception e)
                {
                    try { File.Delete(temp); } catch { }
                    if (!ctx.RequestAborted.IsCancellationRequested)
                        ReportUploadFailure(ctx, UploadError(e));
                    throw;
                }
                Log($"파일 받음: {path} ({new FileInfo(path).Length / 1024}KB, {email})");
                return Results.Json(new { ok = true, path });
            }
            catch (Exception e)
            {
                return Results.Json(new { error = UploadError(e) }, statusCode: 400);
            }
        });

        app.MapPost("/api/clipboard/image", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            var bodyLimit = ctx.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>();
            if (bodyLimit is { IsReadOnly: false })
                bodyLimit.MaxRequestBodySize = ClipboardSync.MaxImageBytes + 1024 * 1024;
            using MemoryStream ms = new();
            byte[] buffer = new byte[81920];
            int read;
            while ((read = await ctx.Request.Body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
            {
                ms.Write(buffer, 0, read);
                if (ms.Length > ClipboardSync.MaxImageBytes)
                    return Results.Json(new { error = "이미지가 너무 큽니다 (최대 12MB)." }, statusCode: 400);
            }
            bool paste = ctx.Request.Query["paste"] == "1";
            byte[] png = ms.ToArray();
            bool ok = await Task.Run(() => ClipboardSync.SetImage(png));
            if (!ok)
                return Results.Json(new { error = "원격 클립보드에 이미지를 넣지 못했습니다." }, statusCode: 400);
            if (paste)
            {
                await Task.Delay(30);
                if (!InputInjector.Paste())
                    return Results.Json(new { error = "원격 PC 의 채팅 창에는 붙여 넣을 수 없습니다. 이미지는 원격 클립보드에 넣었습니다." }, statusCode: 400);
            }
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/files/ticket", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            PathRequest req = await ctx.Request.ReadFromJsonAsync<PathRequest>();
            if (string.IsNullOrWhiteSpace(req?.Path) || !File.Exists(req.Path))
                return Results.Json(new { error = "파일이 없습니다." }, statusCode: 400);
            return Results.Json(new { token = FileTransfer.CreateTicket(Path.GetFullPath(req.Path), email) });
        });

        app.MapGet("/api/files/download", (HttpContext ctx) =>
        {
            string email = CurrentUser(ctx);
            if (email == null)
                return Results.Unauthorized();
            string path = FileTransfer.UseTicket(ctx.Request.Query["token"], email);
            if (path == null || !File.Exists(path))
                return Results.NotFound();
            Log($"파일 보냄: {path} ({email})");
            try
            {
                FileStream fs = new(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16, true);
                return Results.File(fs, "application/octet-stream", Path.GetFileName(path), enableRangeProcessing: false);
            }
            catch (Exception e)
            {
                return Results.Json(new { error = e.Message }, statusCode: 400);
            }
        });
    }
}
