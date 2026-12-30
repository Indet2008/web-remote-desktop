using Remote;

internal static partial class Program
{
    static void MapShareApi(WebApplication app)
    {
        app.MapGet("/api/share", (HttpContext ctx) =>
        {
            if (CurrentUser(ctx) == null)
                return Results.Unauthorized();
            Dictionary<string, string> names = PcNames().ToDictionary(p => p.Id, p => p.Name);
            return Results.Json(db.ListShares().Select(s => new
            {
                id = s.Id,
                pc = names.GetValueOrDefault(s.Pc, "지워진 PC"),
                expires = s.Expires,
                joins = s.Joins,
                watching = liveStreams.Values.Count(v => v.Email == Access.GuestPrefix + s.Id) + relays.Values.Count(r => r.Email == Access.GuestPrefix + s.Id),
            }));
        });

        app.MapPost("/api/share/create", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            if (RequireConfirm(ctx) is IResult confirm)
                return confirm;
            ShareRequest req = await ctx.Request.ReadFromJsonAsync<ShareRequest>();
            string pc = req?.Pc ?? "";
            string name = PcNames().Where(p => p.Id == pc).Select(p => p.Name).FirstOrDefault();
            if (name == null)
                return Results.Json(new { error = "없는 PC 입니다." }, statusCode: 404);
            if (db.ListShares().Count >= 20)
                return Results.Json(new { error = "공유 링크는 20개까지 만들 수 있습니다. 안 쓰는 링크를 끊어 주세요." }, statusCode: 400);
            int minutes = Math.Clamp(req.Minutes, 5, 24 * 60);
            DateTime expires = DateTime.UtcNow.AddMinutes(minutes);
            (string id, string token) = db.CreateShare(pc, email, expires);
            Log($"공유 링크 만듦: {name}, {minutes}분 ({email})");
            return Results.Json(new { id, url = $"{HubUrl(ctx)}/#share={token}", expires });
        });

        app.MapPost("/api/share/revoke", async (HttpContext ctx) =>
        {
            string email = AuthorizePost(ctx);
            if (email == null)
                return Results.StatusCode(403);
            ShareRequest req = await ctx.Request.ReadFromJsonAsync<ShareRequest>();
            if (!RevokeShare(req?.Id))
                return Results.Json(new { error = "이미 끝난 링크입니다." }, statusCode: 404);
            Log($"공유 링크 끊음 ({email})");
            return Results.Json(new { ok = true });
        });

        app.MapPost("/api/share/join", async (HttpContext ctx) =>
        {
            if (!SameOrigin(ctx))
                return Results.StatusCode(403);
            if (CurrentUser(ctx) is { } already && !Access.IsGuest(already))
                return Results.Json(new { ok = true, account = true });
            ShareRequest req = await ctx.Request.ReadFromJsonAsync<ShareRequest>();
            string ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "?";
            if (db.FindShare(req?.Token) is not { } share)
            {
                await Task.Delay(400);
                return Results.Json(new { error = "공유 시간이 끝났거나 끊긴 링크입니다." }, statusCode: 400);
            }
            TimeSpan left = share.Expires - DateTime.UtcNow;
            string token = db.CreateSession(Access.GuestPrefix + share.Id, left, ip, ctx.Request.Headers.UserAgent.ToString());
            db.CountShareJoin(share.Id);
            ctx.Response.Cookies.Append(CookieName, token, new CookieOptions
            {
                HttpOnly = true,
                Secure = https,
                SameSite = SameSiteMode.Strict,
                Path = "/",
                MaxAge = left,
            });
            Log($"공유 링크로 접속 {ip}");
            return Results.Json(new { ok = true });
        });
    }
}
