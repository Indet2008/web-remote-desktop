using System.Net;
using Remote;

internal static partial class Program
{
    static bool VpnCheckSkipped(PathString path, IPAddress ip)
    {
        if (!config.BlockVpn || ip == null || path == "/healthz" || path.StartsWithSegments("/agent"))
            return true;
        string text = (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
        return text == ipWatcher?.Current || config.VpnAllowedIps?.Contains(text) == true;
    }

    static void SaveBlock(HttpContext ctx, string ip, string reason)
    {
        try { db.AddBlock(ip, reason, ctx.Request.Path, ctx.Request.Headers.UserAgent.ToString()); }
        catch (Exception e) { Log($"차단 기록을 저장하지 못했습니다: {e.Message}"); }
    }

    static async Task BlockVpn(HttpContext ctx, RequestDelegate next)
    {
        IPAddress ip = ctx.Connection.RemoteIpAddress;
        if (!VpnCheckSkipped(ctx.Request.Path, ip) && await vpn.Detect(ip) is { Length: > 0 } kind)
        {
            string text = (ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).ToString();
            if (!vpnLogged.TryGetValue(text, out DateTime last) || DateTime.UtcNow - last > TimeSpan.FromHours(1))
            {
                vpnLogged[text] = DateTime.UtcNow;
                Log($"{kind} 접속 차단 {text}  (본인이라면 vpn allow {text})");
                SaveBlock(ctx, text, kind);
            }
            ctx.Response.StatusCode = 403;
            ctx.Response.ContentType = "text/plain; charset=utf-8";
            await ctx.Response.WriteAsync(Lang.For(ctx, $"VPN 이나 프록시로는 접속할 수 없습니다. 끄고 다시 접속해 주세요. (감지: {kind}, IP {text})"));
            return;
        }
        await next(ctx);
    }

    static void VpnCommand(string arg)
    {
        string[] parts = arg.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        config.VpnAllowedIps ??= new();
        switch (parts.Length > 0 ? parts[0].ToLowerInvariant() : "")
        {
            case "on":
            case "off":
                config.BlockVpn = parts[0].Equals("on", StringComparison.OrdinalIgnoreCase);
                config.Save();
                break;
            case "allow":
            case "remove":
                if (parts.Length < 2 || !IPAddress.TryParse(parts[1], out IPAddress ip))
                {
                    Console.WriteLine("  사용법: vpn allow IP / vpn remove IP");
                    return;
                }
                List<string> list = config.VpnAllowedIps.Where(x => x != ip.ToString()).ToList();
                if (parts[0].Equals("allow", StringComparison.OrdinalIgnoreCase))
                    list.Add(ip.ToString());
                config.VpnAllowedIps = list;
                config.Save();
                break;
            case "":
                break;
            default:
                Console.WriteLine("  사용법: vpn / vpn on / vpn off / vpn allow IP / vpn remove IP");
                return;
        }
        Console.WriteLine($"  VPN 차단    {(!config.BlockVpn ? "꺼짐" : vpn.Ready ? "켜짐" : "키가 없어 작동하지 않음")}  (확인해 둔 IP {vpn.Cached}개)");
        Console.WriteLine($"  예외 IP     {(config.VpnAllowedIps.Count == 0 ? "없음" : string.Join(", ", config.VpnAllowedIps))}");
    }
}
