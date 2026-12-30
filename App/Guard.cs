using Remote;

internal static partial class Program
{
    static readonly string[] GuardFreeApi = { "/api/update/check", "/api/update/install" };

    static void StartHostGuard()
    {
        HostGuard.OnBlock = () =>
        {
            foreach (string key in terminals.Keys.ToArray())
                if (terminals.TryRemove(key, out TerminalSession term))
                    term.Dispose();
        };
        HostGuard.Init(config, Log);
    }

    static bool GuardAllows(string method, PathString path)
    {
        if (!path.StartsWithSegments("/api"))
            return true;
        if (HttpMethods.IsGet(method) && (path == "/api/system" || path == "/api/display"))
            return true;
        return GuardFreeApi.Concat(HubOnlyApi).Any(p => path.StartsWithSegments(p));
    }

    static async Task GuardApi(HttpContext ctx, RequestDelegate next)
    {
        if ((HostGuard.Blocked || HostGuard.ViewOnly) && !GuardAllows(ctx.Request.Method, ctx.Request.Path))
        {
            if (CurrentUser(ctx) == null)
            {
                ctx.Response.StatusCode = 401;
                return;
            }
            ctx.Response.StatusCode = 423;
            await ctx.Response.WriteAsJsonAsync(new { error = HostGuard.Blocked ? "PC 앞에 있는 사람이 원격을 끊어 지금은 쓸 수 없습니다." : "이 PC 는 '보기만 허용' 상태라 쓸 수 없습니다. PC 앞에서 트레이 메뉴로 끌 수 있습니다." });
            return;
        }
        await next(ctx);
    }

    static bool TypedRemotely()
    {
        if (!InputInjector.PressedWithin(3000))
            return false;
        Console.WriteLine("  원격으로는 종료할 수 없습니다. PC 앞에서 입력하세요.");
        return true;
    }
}
