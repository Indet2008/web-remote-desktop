using System.Net;
using System.Net.Sockets;
using System.Numerics;
using System.Reflection;

namespace Remote;

internal sealed class GeoFilter
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(30) };

    private readonly string _country;
    private readonly Action<string> _log;
    private volatile (uint Start, uint End)[] _v4 = [];
    private volatile (UInt128 Start, UInt128 End)[] _v6 = [];

    public bool Enabled { get; }
    public int RangeCount => _v4.Length + _v6.Length;

    public GeoFilter(string countries, Action<string> log)
    {
        _country = (countries ?? "").Trim().ToLowerInvariant();
        _log = log;
        Enabled = _country == "kr";
        if (!Enabled)
            return;
        Load(Embedded("geo_kr4"), Embedded("geo_kr6"));
        Load(ReadCache("4"), ReadCache("6"));
    }

    private static string CachePath(string v) => Path.Combine(AppContext.BaseDirectory, $"geo_kr{v}.zone");

    private static string ReadCache(string v)
    {
        try
        {
            string path = CachePath(v);
            return File.Exists(path) ? File.ReadAllText(path) : null;
        }
        catch
        {
            return null;
        }
    }

    private static void WriteCache(string v, string text)
    {
        string temp = CachePath(v) + ".new";
        File.WriteAllText(temp, text);
        File.Move(temp, CachePath(v), true);
    }

    private static string Embedded(string name)
    {
        using Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name);
        if (s == null)
            return "";
        using StreamReader r = new(s);
        return r.ReadToEnd();
    }

    private bool Load(string v4Text, string v6Text)
    {
        List<(uint, uint)> v4 = new();
        List<(UInt128, UInt128)> v6 = new();
        foreach (string raw in (v4Text + "\n" + v6Text).Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#') || !IPNetwork.TryParse(line, out IPNetwork net))
                continue;
            byte[] b = net.BaseAddress.GetAddressBytes();
            if (b.Length == 4)
            {
                uint start = (uint)b[0] << 24 | (uint)b[1] << 16 | (uint)b[2] << 8 | b[3];
                uint size = net.PrefixLength == 0 ? uint.MaxValue : (1u << (32 - net.PrefixLength)) - 1;
                v4.Add((start, start + size));
            }
            else
            {
                UInt128 start = ToUInt128(b);
                UInt128 size = net.PrefixLength == 0 ? UInt128.MaxValue : (UInt128.One << (128 - net.PrefixLength)) - 1;
                v6.Add((start, start + size));
            }
        }
        bool enough4 = v4.Count >= 100 && v4.Count >= _v4.Length / 2;
        bool enough6 = v6.Count > 0 && v6.Count >= _v6.Length / 2;
        if (enough4)
            _v4 = v4.OrderBy(x => x.Item1).ToArray();
        if (enough6)
            _v6 = v6.OrderBy(x => x.Item1).ToArray();
        return enough4 && enough6;
    }

    private static UInt128 ToUInt128(byte[] b)
    {
        UInt128 v = 0;
        foreach (byte x in b)
            v = (v << 8) | x;
        return v;
    }

    public bool Allowed(IPAddress ip)
    {
        if (!Enabled || ip == null)
            return true;
        if (ip.IsIPv4MappedToIPv6)
            ip = ip.MapToIPv4();
        if (IPAddress.IsLoopback(ip) || IsPrivate(ip))
            return true;
        byte[] b = ip.GetAddressBytes();
        if (b.Length == 4)
        {
            uint v = (uint)b[0] << 24 | (uint)b[1] << 16 | (uint)b[2] << 8 | b[3];
            return Contains(_v4, v);
        }
        return Contains(_v6, ToUInt128(b));
    }

    private static bool Contains<T>((T Start, T End)[] ranges, T v) where T : IComparisonOperators<T, T, bool>
    {
        int lo = 0, hi = ranges.Length - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            if (v < ranges[mid].Start)
                hi = mid - 1;
            else if (v > ranges[mid].End)
                lo = mid + 1;
            else
                return true;
        }
        return false;
    }

    public static bool IsPrivate(IPAddress ip)
    {
        byte[] b = ip.GetAddressBytes();
        if (ip.AddressFamily == AddressFamily.InterNetwork)
            return b[0] == 10 || (b[0] == 172 && b[1] >= 16 && b[1] <= 31) || (b[0] == 192 && b[1] == 168) || (b[0] == 169 && b[1] == 254) || (b[0] == 100 && b[1] >= 64 && b[1] <= 127);
        return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || (b[0] & 0xFE) == 0xFC;
    }

    public void StartRefresh() => Task.Run(async () =>
    {
        if (!Enabled)
            return;
        await Task.Delay(TimeSpan.FromMinutes(2));
        while (true)
        {
            bool done = false;
            try
            {
                string v4 = await Http.GetStringAsync("https://www.ipdeny.com/ipblocks/data/aggregated/kr-aggregated.zone");
                string v6 = await Http.GetStringAsync("https://www.ipdeny.com/ipv6/ipaddresses/aggregated/kr-aggregated.zone");
                done = Load(v4, v6);
                if (done)
                {
                    WriteCache("4", v4);
                    WriteCache("6", v6);
                }
            }
            catch
            {
            }
            await Task.Delay(done ? TimeSpan.FromDays(7) : TimeSpan.FromHours(6));
        }
    });
}
