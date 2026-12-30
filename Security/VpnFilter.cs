using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace Remote;

internal sealed class VpnFilter(string key, Action<string> log)
{
    private const int MaxCached = 5000;
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(4) };
    private readonly ConcurrentDictionary<string, (Lazy<Task<string>> Check, DateTime Until)> _seen = new();
    private long _pauseUntil;
    private long _loggedAt = long.MinValue;

    public bool Ready => !string.IsNullOrWhiteSpace(key);

    public int Cached => _seen.Count;

    private static string CacheKey(IPAddress ip)
    {
        if (ip.AddressFamily != AddressFamily.InterNetworkV6)
            return ip.ToString();
        byte[] b = ip.GetAddressBytes();
        Array.Clear(b, 8, 8);
        return new IPAddress(b).ToString();
    }

    public async Task<string> Detect(IPAddress ip)
    {
        if (!Ready || ip == null)
            return null;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || GeoFilter.IsPrivate(ip))
            return null;
        string id = CacheKey(ip);
        DateTime now = DateTime.UtcNow;
        if (_seen.TryGetValue(id, out var hit) && hit.Until > now)
            return await hit.Check.Value;
        if (Environment.TickCount64 < Interlocked.Read(ref _pauseUntil))
            return null;
        if (_seen.Count >= MaxCached)
            foreach (var kv in _seen)
                if (kv.Value.Until <= now || _seen.Count >= MaxCached)
                    _seen.TryRemove(kv.Key, out _);
        Lazy<Task<string>> fresh = new(() => Ask(id, ip));
        var entry = _seen.AddOrUpdate(id, (fresh, now.AddHours(24)), (_, old) => old.Until > now ? old : (fresh, now.AddHours(24)));
        return await entry.Check.Value;
    }

    private async Task<string> Ask(string id, IPAddress ip)
    {
        try
        {
            string json = await Http.GetStringAsync($"https://proxycheck.io/v3/{Uri.EscapeDataString(ip.ToString())}?key={Uri.EscapeDataString(key.Trim())}");
            return Parse(json);
        }
        catch (Exception e)
        {
            _seen.TryRemove(id, out _);
            Interlocked.Exchange(ref _pauseUntil, Environment.TickCount64 + 60_000);
            long now = Environment.TickCount64;
            if (_loggedAt == long.MinValue || now - _loggedAt > 3_600_000)
            {
                _loggedAt = now;
                log($"VPN 확인을 하지 못해 통과시켰습니다: {(e is TaskCanceledException ? "응답 시간 초과" : e is HttpRequestException h ? $"연결 오류 {(int?)h.StatusCode}" : e.Message)}");
            }
            return null;
        }
    }

    public static string Parse(string json)
    {
        using JsonDocument doc = JsonDocument.Parse(json);
        foreach (JsonProperty p in doc.RootElement.EnumerateObject())
        {
            if (p.Value.ValueKind != JsonValueKind.Object || !p.Value.TryGetProperty("detections", out JsonElement d))
                continue;
            foreach ((string name, string label) in new[] { ("tor", "토르"), ("vpn", "VPN"), ("proxy", "프록시"), ("hosting", "서버·호스팅"), ("anonymous", "익명 접속") })
                if (d.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.True)
                    return label;
            return "";
        }
        string status = doc.RootElement.TryGetProperty("status", out JsonElement s) ? s.GetString() : "?";
        string message = doc.RootElement.TryGetProperty("message", out JsonElement m) ? m.GetString() : "";
        throw new InvalidDataException($"proxycheck.io {status} {message}".Trim());
    }
}
