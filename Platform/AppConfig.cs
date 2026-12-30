using System.Text.Json;
using System.Text.Json.Serialization;

namespace Remote;

public sealed class UserAccount
{
    public string Email { get; set; } = "";
    public string Salt { get; set; } = "";
    public string Hash { get; set; } = "";
}

public sealed class AppConfig
{
    public string Language { get; set; } = "auto";
    public int Port { get; set; } = 8443;
    public string CertificatePath { get; set; } = "";
    public string CertificatePassword { get; set; } = "";
    public int MaxFps { get; set; } = 15;
    public int JpegQuality { get; set; } = 60;
    public int MaxWidth { get; set; } = 1920;
    public bool FastCapture { get; set; } = true;
    public string VirtualDisplay { get; set; } = "auto";
    public int SessionHours { get; set; } = 12;
    public int SessionIdleMinutes { get; set; } = 60;
    public int MaxStreams { get; set; } = 2;
    public bool LoginAlertEmail { get; set; } = true;
    public bool PublicIpAlert { get; set; } = true;
    public int PublicIpCheckMinutes { get; set; } = 10;
    public string PublicDomain { get; set; } = "";
    public string FileFolder { get; set; } = "";
    public string LogFolder { get; set; } = "";
    public bool PreventSleep { get; set; } = true;
    public bool SingleViewer { get; set; } = true;
    public string AllowedCountry { get; set; } = "KR";
    public bool BlockVpn { get; set; } = true;
    public string ProxyCheckKey { get; set; } = "";
    public List<string> VpnAllowedIps { get; set; } = new();
    public bool Watchdog { get; set; } = true;
    public string EmergencyKey { get; set; } = "";
    public string GitHubRepo { get; set; } = "";
    public string GitHubToken { get; set; } = "";
    public bool AutoUpdate { get; set; } = false;
    public int UpdateCheckHours { get; set; } = 1;
    public SmtpSettings Smtp { get; set; } = new();
    public bool ViewOnly { get; set; }
    public string AgentHub { get; set; } = "";
    public string AgentKey { get; set; } = "";
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<UserAccount> Users { get; set; }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    public static string FilePath => Path.Combine(AppContext.BaseDirectory, "config.json");

    public static AppConfig Load()
    {
        if (!File.Exists(FilePath))
            return new AppConfig();
        try
        {
            return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(FilePath), Options) ?? new AppConfig();
        }
        catch (JsonException e)
        {
            string where = e.LineNumber is long line ? $"{line + 1}번째 줄" : "알 수 없는 위치";
            string hint = e.Message.Contains("escapable", StringComparison.OrdinalIgnoreCase)
                ? "경로의 \\ 는 \\\\ 로 두 번 쓰거나 / 로 바꿔 주세요. (예: \"C:/Remote/remote.pfx\")"
                : "쉼표(,), 따옴표(\"), 중괄호({ })가 빠지거나 남지 않았는지 확인해 주세요.";
            throw new ConfigException($"config.json {where}이 잘못됐습니다 ({e.Path}). {hint}");
        }
    }

    private static readonly object SaveGate = new();

    public void Save()
    {
        lock (SaveGate)
        {
            string text = JsonSerializer.Serialize(this, Options);
            if (!File.Exists(FilePath))
            {
                File.WriteAllText(FilePath, text);
                return;
            }
            string temp = FilePath + ".new";
            try
            {
                using (FileStream file = new(temp, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    file.Write(System.Text.Encoding.UTF8.GetBytes(text));
                    file.Flush(true);
                }
                File.Replace(temp, FilePath, null);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                File.WriteAllText(FilePath, text);
                try { File.Delete(temp); } catch { }
            }
        }
    }
}

internal sealed class ConfigException(string message) : Exception(message);
