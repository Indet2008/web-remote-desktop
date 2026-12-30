using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace Remote;

internal sealed class CertificateStore
{
    private readonly string _path;
    private readonly string _password;
    private readonly Action<string> _log;
    private readonly object _gate = new();
    private X509Certificate2 _current;
    private DateTime _stamp;
    private DateTime _checked;
    private string _problem;

    public CertificateStore(string path, string password, Action<string> log)
    {
        _path = Environment.ExpandEnvironmentVariables(path.Trim());
        _password = password ?? "";
        _log = log;
        if (!File.Exists(_path))
            throw new ConfigException($"인증서 파일이 없습니다: {_path}\nconfig.json 의 CertificatePath 를 확인해 주세요.");
        _current = Load();
        _stamp = File.GetLastWriteTimeUtc(_path);
        _checked = DateTime.UtcNow;
        _log($"인증서: {_current.GetNameInfo(X509NameType.DnsName, false)} (만료 {_current.NotAfter:yyyy-MM-dd})");
    }

    private X509Certificate2 Load()
    {
        try
        {
            return new X509Certificate2(_path, _password);
        }
        catch (CryptographicException)
        {
            try
            {
                return new X509Certificate2(_path, _password, X509KeyStorageFlags.MachineKeySet);
            }
            catch (CryptographicException e)
            {
                throw new ConfigException($"인증서를 열지 못했습니다: {e.Message.Trim()}\nconfig.json 의 CertificatePassword 가 인증서를 만들 때 정한 비밀번호와 같은지 확인해 주세요.");
            }
        }
    }

    public DateTime Expires => _current.NotAfter;

    public X509Certificate2 Get()
    {
        if (DateTime.UtcNow - _checked < TimeSpan.FromMinutes(1))
            return _current;
        lock (_gate)
        {
            if (DateTime.UtcNow - _checked < TimeSpan.FromMinutes(1))
                return _current;
            _checked = DateTime.UtcNow;
            try
            {
                DateTime stamp = File.GetLastWriteTimeUtc(_path);
                if (stamp != _stamp && File.Exists(_path))
                {
                    X509Certificate2 next = Load();
                    _current = next;
                    _stamp = stamp;
                    _problem = null;
                    _log($"새 인증서를 읽었습니다 (만료 {next.NotAfter:yyyy-MM-dd})");
                }
            }
            catch (Exception e)
            {
                if (_problem != e.Message)
                    _log("새 인증서를 읽지 못해 이전 인증서를 계속 씁니다: " + e.Message);
                _problem = e.Message;
            }
            return _current;
        }
    }
}
