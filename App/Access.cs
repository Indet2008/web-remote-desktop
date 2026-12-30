using Remote;

internal static partial class Program
{
    const int MaxViewers = 3;
    const string GuestName = "공유 링크 손님";

    static string RoleName(string role) => role switch { "admin" => "관리자", "control" => "조작", "guest" => "공유 링크", _ => "보기만" };

    static List<(string Id, string Name)> PcNames() =>
        LoadPcs().OrderBy(p => p.Created).Select(p => (p.Id, p.Name)).Prepend(("", MainPcName())).ToList();

    static Access RequestedAccess(NewUserRequest req, out string error)
    {
        error = null;
        if (!Access.ValidRole(req?.Role))
            error = "권한을 고르세요.";
        else if (req.Role != "admin" && req.Pcs != null)
        {
            HashSet<string> known = PcNames().Select(p => p.Id).ToHashSet();
            string[] pcs = req.Pcs.Where(known.Contains).Distinct().ToArray();
            if (pcs.Length > 0)
                return new Access(req.Role, pcs);
            error = "볼 수 있는 PC 를 하나 이상 고르세요.";
        }
        return error == null ? new Access(req.Role, null) : null;
    }

    static async Task CheckAccess(HttpContext ctx, RequestDelegate next)
    {
        PathString path = ctx.Request.Path;
        bool open = !path.StartsWithSegments("/api") && !path.StartsWithSegments("/ws")
            || path == "/api/login" || path == "/api/emergency" || path == "/api/share/join";
        if (!open && CurrentUser(ctx) is { } email)
        {
            Access access = db.GetAccess(email);
            if (access == null)
            {
                ctx.Response.StatusCode = 401;
                return;
            }
            if (!access.Allows(path.Value, HttpMethods.IsGet(ctx.Request.Method), ctx.Request.Query["pc"].ToString()))
            {
                ctx.Response.StatusCode = 403;
                await ctx.Response.WriteAsJsonAsync(new { error = "이 계정에는 권한이 없습니다." });
                return;
            }
        }
        await next(ctx);
    }

    static void StopAtExpiry(string email, CancellationTokenSource cts)
    {
        if (!Access.IsGuest(email))
            return;
        TimeSpan left = (db.ShareExpiry(email) ?? DateTime.MinValue) - DateTime.UtcNow;
        cts.CancelAfter(left > TimeSpan.Zero ? left : TimeSpan.Zero);
    }

    static bool RevokeShare(string id)
    {
        bool found = db.DeleteShare(id);
        Kick(Access.GuestPrefix + id);
        return found;
    }

    static void RevokeSharesBy(string email)
    {
        foreach (var s in db.ListShares())
            if (s.By == email)
                RevokeShare(s.Id);
    }
}
