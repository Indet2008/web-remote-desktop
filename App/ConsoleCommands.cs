using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.WebSockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Remote;

internal static partial class Program
{
    static async Task ConsoleLoop()
    {
        while (true)
        {
            string line;
            try { line = Console.ReadLine(); }
            catch (Exception e)
            {
                Log($"콘솔 입력 오류: {e.GetType().Name} {e.Message}");
                await Task.Delay(1000);
                continue;
            }
            if (line == null)
            {
                await Task.Delay(1000);
                continue;
            }
            string[] parts = line.Trim().Split(' ', 2, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
                continue;
            string cmd = parts[0].ToLowerInvariant();
            string arg = parts.Length > 1 ? parts[1].Trim() : "";
            try
            {
                await RunCommand(cmd, arg);
            }
            catch (Exception e)
            {
                Console.WriteLine($"명령 실패: {e.GetType().Name} {e.Message}".TrimEnd());
                Log($"명령 실패 ({cmd}): {e}");
            }
        }
    }

    static async Task RunCommand(string cmd, string arg)
    {
        switch (cmd)
        {
            case "help":
            case "?":
            case "도움말":
                Console.WriteLine("""
                      status               상태 (버전, 접속 중, 공인 IP, 인증서)
                      users                계정 목록
                      adduser              계정 추가 / 비밀번호 변경
                      deluser 이메일        계정 삭제
                      admin 이메일          그 계정을 관리자로 바꾸기
                      reset2fa 이메일       2단계 인증 끄기
                      sessions             로그인된 기기 목록
                      kick 이메일           그 계정 강제 로그아웃 + 원격 연결 끊기
                      kick all             모든 계정 강제 로그아웃 + 원격 연결 끊기
                      logins [개수]         최근 로그인 기록 (기본 15개)
                      conns [개수]          최근 원격 접속 기록 (기본 15개)
                      update               업데이트 확인, 새 버전이 있으면 설치
                      ip                   공인 IP 다시 확인
                      vpn                  VPN 차단 상태 (vpn on / vpn off / vpn allow IP / vpn remove IP)
                      emergency            비상 제어 키와 주소 보기 (emergency new: 새 키 만들기)
                      log                  로그 폴더 보기 (log 경로: 바꾸기, log reset: 기본 폴더로)
                      clear                화면 지우기
                      stop                 Remote 종료
                    """);
                return;
            case "status":
            {
                TimeSpan up = DateTime.Now - startedAt;
                Console.WriteLine($"  버전        v{SystemControl.Version}  (실행 {(int)up.TotalDays}일 {up:hh\\:mm})");
                Console.WriteLine($"  주소        {(https ? "https" : "http")}://0.0.0.0:{config.Port}");
                Console.WriteLine($"  계정        {db.CountUsers()}개");
                Console.WriteLine($"  공인 IP     {ipWatcher.Current ?? "-"}" + (string.IsNullOrWhiteSpace(config.PublicDomain) ? "" : $"  ({config.PublicDomain} → {ipWatcher.DomainIp ?? "-"}{(ipWatcher.Current != null && ipWatcher.Current == ipWatcher.DomainIp ? ", 맞음" : ipWatcher.DomainIp == null ? "" : ", 다름!")})"));
                Console.WriteLine($"  인증서      {(certs == null ? "없음 (HTTP)" : $"만료 {certs.Expires:yyyy-MM-dd} ({(certs.Expires - DateTime.Now).Days}일 남음)")}");
                Console.WriteLine($"  자동 업데이트 {(config.AutoUpdate ? "켜짐" : "꺼짐")}  자동 실행 {(SystemControl.AutoStart ? "켜짐" : "꺼짐")}  관리자 권한 {(SystemStats.IsAdmin ? "예" : "아니요")}");
                foreach (string line in ConnectionLines())
                    Console.WriteLine("  원격 연결    " + line);
                return;
            }
            case "users":
                foreach (string u in db.UserEmails())
                    Console.WriteLine($"  {u}  [{RoleName(db.GetAccess(u)?.Role)}]{(db.HasTotp(u) ? "  [2단계 인증]" : "")}");
                return;
            case "adduser":
                Console.WriteLine("  (계정 추가 중에는 로그가 섞여 보일 수 있습니다)");
                CreateAccount("계정을 추가하거나 비밀번호를 바꿉니다.");
                return;
            case "deluser":
            {
                string target = Database.Normalize(arg);
                if (!db.UserExists(target)) { Console.WriteLine("  사용법: deluser 이메일 (없는 계정입니다)"); return; }
                Console.Write($"  {target} 계정을 삭제할까요? (y/n): ");
                if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase)) { Console.WriteLine("  취소했습니다."); return; }
                Kick(target);
                db.DeleteUser(target);
                RevokeSharesBy(target);
                Console.WriteLine($"  {target} 계정을 삭제했습니다.");
                return;
            }
            case "admin":
            {
                string target = Database.Normalize(arg);
                if (!db.SetAccess(target, new Access("admin", null))) { Console.WriteLine("  사용법: admin 이메일 (없는 계정입니다)"); return; }
                Kick(target);
                Console.WriteLine($"  {target} 계정을 관리자로 바꿨습니다. 다시 로그인하면 적용됩니다.");
                return;
            }
            case "reset2fa":
            {
                string target = Database.Normalize(arg);
                if (!db.UserExists(target)) { Console.WriteLine("  사용법: reset2fa 이메일 (없는 계정입니다)"); return; }
                db.SetTotp(target, null, 0);
                Console.WriteLine($"  {target} 계정의 2단계 인증을 껐습니다.");
                return;
            }
            case "sessions":
            {
                var list = db.AllSessions();
                if (list.Count == 0) Console.WriteLine("  로그인된 기기가 없습니다.");
                foreach (var x in list)
                    Console.WriteLine($"  {x.Email}  {x.Ip}  마지막 {ToLocal(x.LastSeen)}  {Device(x.UserAgent)}");
                return;
            }
            case "kick":
            {
                if (arg.Equals("all", StringComparison.OrdinalIgnoreCase))
                {
                    int n = 0;
                    foreach (string u in db.UserEmails()) n += Kick(u);
                    foreach (var s in db.ListShares()) RevokeShare(s.Id);
                    Console.WriteLine($"  모두 로그아웃시켰습니다. (세션 {n}개)");
                    return;
                }
                string target = Database.Normalize(arg);
                if (!db.UserExists(target)) { Console.WriteLine("  사용법: kick 이메일 / kick all"); return; }
                Console.WriteLine($"  {target} 로그아웃 (세션 {Kick(target)}개)");
                return;
            }
            case "logins":
                foreach (JsonElement x in JsonSerializer.SerializeToElement(db.RecentLogins(Count(arg))).EnumerateArray().Reverse())
                    Console.WriteLine($"  {ToLocal(x.GetProperty("time").GetString())}  {(x.GetProperty("success").GetBoolean() ? "성공" : "실패")}  {Str(x, "ip")}  {Str(x, "email")}  {Device(Str(x, "userAgent"))}");
                return;
            case "conns":
                foreach (JsonElement x in JsonSerializer.SerializeToElement(db.RecentConnections(Count(arg))).EnumerateArray().Reverse())
                {
                    string dur = x.GetProperty("seconds").ValueKind == JsonValueKind.Number ? TimeSpan.FromSeconds(x.GetProperty("seconds").GetInt64()).ToString(@"hh\:mm\:ss") : "접속 중";
                    Console.WriteLine($"  {ToLocal(x.GetProperty("started").GetString())}  {dur}  {Str(x, "ip")}  {Str(x, "email")}  {Device(Str(x, "userAgent"))}");
                }
                return;
            case "update":
            {
                if (string.IsNullOrWhiteSpace(config.GitHubRepo)) { Console.WriteLine("  config.json 의 GitHubRepo 가 비어 있어 확인할 수 없습니다."); return; }
                Console.WriteLine("  업데이트 확인 중…");
                UpdateManifest m = await FetchManifest();
                if (m == null) { Console.WriteLine("  업데이트 정보를 가져오지 못했습니다."); return; }
                if (!IsNewer(m.Version)) { Console.WriteLine($"  최신 버전입니다. (v{SystemControl.Version})"); return; }
                Console.WriteLine($"  v{m.Version} 을 설치합니다. 설치 후 자동으로 재시작합니다.");
                if (string.IsNullOrWhiteSpace(m.Url)) { Console.WriteLine("  릴리스에 Remote.exe 가 없습니다."); return; }
                if (!m.Signed) { Console.WriteLine("  업데이트 서명이 올바르지 않아 설치하지 않습니다."); return; }
                byte[] file = await DownloadAsset(m.Url);
                Console.WriteLine($"  받음 {file.Length / 1048576}MB, 적용 중…");
                string error = InstallRelease(file, m);
                Console.WriteLine(error == null ? "  적용 완료, 재시작합니다." : "  실패: " + error);
                return;
            }
            case "ip":
                await ipWatcher.CheckAsync();
                Console.WriteLine($"  공인 IP {ipWatcher.Current ?? "확인 실패"}" + (string.IsNullOrWhiteSpace(config.PublicDomain) ? "" : $"  ({config.PublicDomain} → {ipWatcher.DomainIp ?? "-"})"));
                return;
            case "vpn":
                VpnCommand(arg);
                return;
            case "emergency":
                if (arg.Equals("new", StringComparison.OrdinalIgnoreCase))
                {
                    config.EmergencyKey = Convert.ToHexString(RandomNumberGenerator.GetBytes(16)).ToLowerInvariant();
                    config.Save();
                    Console.WriteLine("  새 비상 키를 만들었습니다. 이전 키는 더 이상 쓸 수 없습니다.");
                }
                Console.WriteLine($"  비상 키  {config.EmergencyKey}");
                Console.WriteLine($"  주소     {(string.IsNullOrWhiteSpace(config.PublicDomain) ? "" : "https://" + config.PublicDomain)}/emergency");
                return;
            case "log":
                LogFolderCommand(arg);
                return;
            case "clear":
            case "cls":
                Console.Clear();
                return;
            case "stop":
            case "exit":
            case "quit":
                Console.Write("  Remote 를 종료할까요? 종료하면 원격 접속이 끊기고 다시 켜기 전까지 접속할 수 없습니다. (y/n): ");
                if (!string.Equals(Console.ReadLine()?.Trim(), "y", StringComparison.OrdinalIgnoreCase)) { Console.WriteLine("  취소했습니다."); return; }
                if (TypedRemotely()) return;
                Log("명령어로 Remote 를 종료합니다.");
                await app.StopAsync();
                Environment.Exit(0);
                return;
            default:
                Console.WriteLine($"  알 수 없는 명령어: {cmd}  (목록은 help)");
                return;
        }
    }

    static List<string> ConnectionLines()
    {
        static string Who(string email) => Access.IsGuest(email) ? "공유 링크" : email;
        List<PcEntry> pcs = LoadPcs();
        List<string> lines = liveStreams.Values.Select(s => $"{Who(s.Email)}  {s.Ip}  {DateTime.Now - s.Started:hh\\:mm\\:ss}째").ToList();
        lines.AddRange(relays.Values.Select(r => $"{Who(r.Email)}  {r.Ip}  {DateTime.UtcNow - r.Since:hh\\:mm\\:ss}째  → {pcs.FirstOrDefault(p => p.Id == r.PcId)?.Name ?? "-"}"));
        if (lines.Count == 0)
            lines.Add("없음");
        return lines;
    }

    static int Kick(string email)
    {
        int n = db.DeleteUserSessions(email);
        foreach (var kv in liveStreams)
            if (kv.Value.Email == email)
                try { kv.Value.Cts.Cancel(); } catch { }
        foreach (Relay r in relays.Values)
            if (r.Email == email)
                r.Stop(null);
        return n;
    }

    static int Count(string arg) => int.TryParse(arg, out int n) ? Math.Clamp(n, 1, 200) : 15;

    static string Str(JsonElement x, string name) => x.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String ? v.GetString() : "-";

    static string ToLocal(string utc) => DateTime.TryParse(utc, null, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out DateTime t) ? t.ToLocalTime().ToString("MM-dd HH:mm") : utc;

    static string Device(string ua)
    {
        if (string.IsNullOrEmpty(ua) || ua == "-")
            return "";
        string os = ua.Contains("Android") ? "Android" : ua.Contains("iPhone") || ua.Contains("iPad") ? "iOS" : ua.Contains("Windows") ? "Windows" : ua.Contains("Mac OS") ? "macOS" : ua.Contains("Linux") ? "Linux" : "";
        string br = ua.Contains("Edg/") ? "Edge" : ua.Contains("Whale") ? "Whale" : ua.Contains("SamsungBrowser") ? "Samsung" : ua.Contains("Chrome/") ? "Chrome" : ua.Contains("Firefox/") ? "Firefox" : ua.Contains("Safari/") ? "Safari" : "";
        return string.Join(" · ", new[] { br, os }.Where(x => x.Length > 0));
    }
}
