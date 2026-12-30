using System.Net;
using System.Net.Sockets;

namespace Remote;

internal sealed class PublicIpWatcher
{
    private static readonly string[] Sources = ["https://api.ipify.org", "https://ipv4.icanhazip.com", "https://checkip.amazonaws.com"];
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(10) };

    private readonly Database _db;
    private readonly Mailer _mailer;
    private readonly AppConfig _config;
    private readonly Action<string> _log;

    public string Current { get; private set; }
    public string DomainIp { get; private set; }

    public PublicIpWatcher(Database db, Mailer mailer, AppConfig config, Action<string> log)
    {
        _db = db;
        _mailer = mailer;
        _config = config;
        _log = log;
        Current = db.GetSetting("public_ip");
    }

    public void Start() => Task.Run(async () =>
    {
        await Task.Delay(TimeSpan.FromSeconds(15));
        while (true)
        {
            try { await CheckAsync(); } catch { }
            await Task.Delay(TimeSpan.FromMinutes(Math.Max(1, _config.PublicIpCheckMinutes)));
        }
    });

    public async Task CheckAsync()
    {
        string ip = await FetchAsync();
        if (ip == null)
            return;
        DomainIp = await ResolveAsync(_config.PublicDomain);
        string previous = _db.GetSetting("public_ip");
        Current = ip;
        if (previous == ip)
            return;
        _db.SetSetting("public_ip", ip);
        if (previous == null)
        {
            _log($"공인 IP: {ip}");
            return;
        }
        _log($"공인 IP가 바뀌었습니다: {previous} → {ip}");
        if (!_config.PublicIpAlert)
            return;
        string dns = string.IsNullOrWhiteSpace(_config.PublicDomain) ? "-"
            : DomainIp == null ? $"{_config.PublicDomain} 조회 실패"
            : DomainIp == ip ? $"{_config.PublicDomain} → {DomainIp} (맞음)"
            : $"{_config.PublicDomain} → {DomainIp} (다름, DNS 수정 필요)";
        foreach (string email in _db.AdminEmails())
            _mailer.SendNotice(email, "집 공인 IP가 바뀌었습니다", new[]
            {
                ("PC", Environment.MachineName),
                ("이전 IP", previous),
                ("새 IP", ip),
                ("도메인", dns),
                ("시각", DateTime.Now.ToString("yyyy-MM-dd HH:mm")),
            }, "도메인이 새 IP를 가리키지 않으면 DNS 관리 화면에서 A 레코드 값을 새 IP로 바꿔 주세요.");
    }

    private static async Task<string> FetchAsync()
    {
        foreach (string url in Sources)
        {
            try
            {
                string text = (await Http.GetStringAsync(url)).Trim();
                if (IPAddress.TryParse(text, out IPAddress addr) && addr.AddressFamily == AddressFamily.InterNetwork)
                    return addr.ToString();
            }
            catch
            {
            }
        }
        return null;
    }

    private static async Task<string> ResolveAsync(string host)
    {
        if (string.IsNullOrWhiteSpace(host))
            return null;
        try
        {
            IPAddress[] list = await Dns.GetHostAddressesAsync(host.Trim(), AddressFamily.InterNetwork);
            return list.FirstOrDefault()?.ToString();
        }
        catch
        {
            return null;
        }
    }
}
