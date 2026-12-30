using System.Collections.Concurrent;
using System.Net;
using System.Net.Mail;
using System.Security.Cryptography;
using System.Text;

namespace Remote;

public sealed class SmtpSettings
{
    public string Host { get; set; } = "";
    public int Port { get; set; } = 587;
    public string User { get; set; } = "";
    public string Password { get; set; } = "";
    public string From { get; set; } = "";
    public string FromName { get; set; } = "Remote";

    public bool IsSet => !string.IsNullOrWhiteSpace(Host) && !string.IsNullOrWhiteSpace(From);
}

internal sealed class Mailer
{
    private readonly SmtpSettings _smtp;
    private readonly ConcurrentDictionary<string, Pending> _pending = new();

    private sealed class Pending
    {
        public byte[] Hash;
        public DateTime Expires;
        public DateTime Sent;
        public int Attempts;
    }

    public Mailer(SmtpSettings configured)
    {
        _smtp = configured ?? new SmtpSettings();
    }

    public bool Enabled => _smtp.IsSet;

    public string SendCode(string email)
    {
        email = Database.Normalize(email);
        if (_pending.TryGetValue(email, out Pending old) && DateTime.UtcNow - old.Sent < TimeSpan.FromSeconds(60))
            return "인증번호는 1분에 한 번만 보낼 수 있습니다.";

        foreach (var kv in _pending)
            if (kv.Value.Expires < DateTime.UtcNow)
                _pending.TryRemove(kv);
        string code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6");
        try
        {
            Send(email, Lang.T($"[Remote] 인증번호 {code}"), Lang.Html(Body(code)));
        }
        catch (Exception e)
        {
            return "메일을 보내지 못했습니다: " + e.Message;
        }

        _pending[email] = new Pending
        {
            Hash = SHA256.HashData(Encoding.UTF8.GetBytes(code)),
            Expires = DateTime.UtcNow.AddMinutes(10),
            Sent = DateTime.UtcNow,
        };
        return null;
    }

    public void SendNotice(string to, string title, IEnumerable<(string Label, string Value)> rows, string footer)
    {
        if (!Enabled)
            return;
        title = Lang.T(title);
        footer = Lang.T(footer);
        rows = rows.Select(r => (Lang.T(r.Label), Lang.T(r.Value))).ToArray();
        string Esc(string v) => WebUtility.HtmlEncode(v ?? "-");
        string table = string.Concat(rows.Select(r =>
            $"<tr><td style=\"padding:6px 12px 6px 0;color:#6f6f6f;white-space:nowrap\">{Esc(r.Label)}</td><td style=\"padding:6px 0;color:#1c1c1c\">{Esc(r.Value)}</td></tr>"));
        string html = $"""
            <div style="font-family:Pretendard,'Malgun Gothic',system-ui,sans-serif;background:#f5f5f4;padding:32px 16px">
              <div style="max-width:460px;margin:0 auto;background:#ffffff;border:1px solid #e3e3e1;border-radius:16px;padding:28px">
                <h1 style="margin:0 0 16px;font-size:20px;color:#1c1c1c">{Esc(title)}</h1>
                <table style="font-size:14px;border-collapse:collapse">{table}</table>
                <p style="margin:20px 0 0;color:#6f6f6f;font-size:13px">{Esc(footer)}</p>
              </div>
            </div>
            """;
        Task.Run(() =>
        {
            try { Send(to, "[Remote] " + title, html); }
            catch { }
        });
    }

    public string CheckCode(string email, string code)
    {
        email = Database.Normalize(email);
        if (!_pending.TryGetValue(email, out Pending p) || p.Expires < DateTime.UtcNow)
            return "인증번호를 먼저 받아 주세요. (10분이 지나면 다시 받아야 합니다)";
        if (Interlocked.Increment(ref p.Attempts) > 5)
        {
            _pending.TryRemove(email, out _);
            return "인증번호를 5번 틀렸습니다. 다시 받아 주세요.";
        }
        byte[] actual = SHA256.HashData(Encoding.UTF8.GetBytes((code ?? "").Trim()));
        if (!CryptographicOperations.FixedTimeEquals(actual, p.Hash))
            return "인증번호가 올바르지 않습니다.";
        _pending.TryRemove(email, out _);
        return null;
    }

    private void Send(string to, string subject, string html)
    {
        using SmtpClient client = new(_smtp.Host, _smtp.Port)
        {
            EnableSsl = true,
            DeliveryMethod = SmtpDeliveryMethod.Network,
            Credentials = string.IsNullOrEmpty(_smtp.User) ? null : new NetworkCredential(_smtp.User, _smtp.Password),
            Timeout = 20000,
        };
        using MailMessage msg = new()
        {
            From = new MailAddress(_smtp.From, _smtp.FromName, Encoding.UTF8),
            Subject = subject,
            SubjectEncoding = Encoding.UTF8,
            Body = html,
            BodyEncoding = Encoding.UTF8,
            IsBodyHtml = true,
        };
        msg.To.Add(to);
        client.Send(msg);
    }

    private static string Body(string code) => $"""
        <div style="font-family:Pretendard,'Malgun Gothic',system-ui,sans-serif;background:#f5f5f4;padding:32px 16px">
          <div style="max-width:420px;margin:0 auto;background:#ffffff;border:1px solid #e3e3e1;border-radius:16px;padding:28px">
            <h1 style="margin:0 0 6px;font-size:20px;color:#1c1c1c">Remote 이메일 인증</h1>
            <p style="margin:0 0 20px;color:#3d3d3d;font-size:14px">아래 인증번호를 Remote 화면에 입력하세요.</p>
            <div style="font-size:32px;font-weight:800;letter-spacing:8px;color:#1c1c1c;background:#f1f1f0;border-radius:8px;padding:14px;text-align:center">{code}</div>
            <p style="margin:20px 0 0;color:#6f6f6f;font-size:13px">인증번호는 10분 동안 유효합니다. 직접 요청하지 않았다면 이 메일을 무시하세요.</p>
          </div>
        </div>
        """;
}
