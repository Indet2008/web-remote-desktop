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
    static bool CreateAccount(string intro)
    {
        Console.WriteLine(intro);
        Console.Write("이메일: ");
        string email = Console.ReadLine()?.Trim() ?? "";
        string password = ReadPassword("비밀번호 (10자 이상): ");
        if (!email.Contains('@') || password.Length < 10 || password != ReadPassword("비밀번호 확인: "))
        {
            Console.WriteLine("이메일 형식이 아니거나, 비밀번호가 10자 미만이거나, 확인이 일치하지 않습니다.");
            return false;
        }
        if (mailer.Enabled)
        {
            string sendError = mailer.SendCode(email);
            if (sendError != null)
            {
                Console.WriteLine(sendError);
                return false;
            }
            Console.WriteLine($"{email} 으로 인증번호를 보냈습니다. (스팸함도 확인하세요)");
            string codeError = "인증번호를 입력하지 않았습니다.";
            for (int i = 0; i < 5 && codeError != null; i++)
            {
                Console.Write("인증번호 6자리: ");
                codeError = mailer.CheckCode(email, Console.ReadLine());
                if (codeError != null)
                    Console.WriteLine(codeError);
            }
            if (codeError != null)
                return false;
        }
        else
        {
            Console.WriteLine("메일 설정이 없어 이메일 인증 없이 계정을 만듭니다.");
        }
        bool isNew = !db.UserExists(email);
        db.SetUser(email, password);
        if (isNew)
            db.SetAccess(email, new Access("admin", null));
        else if (Kick(Database.Normalize(email)) is > 0 and int devices)
            Console.WriteLine($"비밀번호가 바뀌어 로그인된 기기 {devices}개를 로그아웃했습니다.");
        Console.WriteLine($"계정 {email} 저장 완료 ({Database.FilePath})");
        return true;
    }

    static string Plain(string text, int max = 200)
    {
        return string.Concat((text ?? "").Take(max).Select(c => char.IsControl(c) || c is '\u2028' or '\u2029' ? ' ' : c));
    }

    static bool TooManyTries(string ip, string email)
    {
        if (!lockouts.TryBegin(ip, out _))
            return true;
        if (confirmLocks.TryBegin(email, out _))
            return false;
        lockouts.Refund(ip);
        return true;
    }

    static void ClearTries(string ip, string email)
    {
        lockouts.Clear(ip);
        confirmLocks.Clear(email);
    }

    static void SecurityNotice(HttpContext ctx, string email, string title, params (string Label, string Value)[] more) =>
        mailer.SendNotice(email, title, new[] { ("계정", email), ("시각", DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss")), ("IP", ctx.Connection.RemoteIpAddress?.ToString()), ("기기", ctx.Request.Headers.UserAgent.ToString()) }.Concat(more),
            "본인이 한 일이 아니라면 바로 비밀번호를 바꾸고 다른 기기를 모두 로그아웃하세요.");

    static IResult RequireConfirm(HttpContext ctx)
    {
        if (agentMode)
            return ctx.Request.Headers["X-Remote-Elevated"] == "1" ? null : Results.Json(new { need = "confirm", totp = ctx.Request.Headers["X-Remote-Totp"] == "1" }, statusCode: 401);
        string hash = CurrentSession(ctx).TokenHash;
        if (hash != null && elevated.TryGetValue(hash, out DateTime until) && until > DateTime.UtcNow)
            return null;
        return Results.Json(new { need = "confirm", totp = db.HasTotp(CurrentUser(ctx)) }, statusCode: 401);
    }

    static bool SameOrigin(HttpContext ctx) =>
        Uri.TryCreate(ctx.Request.Headers.Origin.ToString(), UriKind.Absolute, out Uri origin) && origin.Authority == ctx.Request.Host.Value;

    static string AuthorizePost(HttpContext ctx)
    {
        if (agentMode)
            return CurrentUser(ctx);
        if (!SameOrigin(ctx))
            return null;
        return CurrentUser(ctx);
    }

    static string CurrentUser(HttpContext ctx) => CurrentSession(ctx).Email;

    static (string Email, string TokenHash) CurrentSession(HttpContext ctx)
    {
        if (agentMode)
            return AgentSession(ctx);
        if (!ctx.Request.Cookies.TryGetValue(CookieName, out string token) || string.IsNullOrEmpty(token))
            return (null, null);
        string email = db.GetSessionUser(token, out string hash);
        return (email, email == null ? null : hash);
    }

    static string Resource(string name)
    {
        using Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("web/" + name);
        using StreamReader r = new(s);
        return r.ReadToEnd();
    }

    static byte[] ResourceBytes(string name)
    {
        using Stream s = Assembly.GetExecutingAssembly().GetManifestResourceStream("web/" + name);
        using MemoryStream m = new();
        s.CopyTo(m);
        return m.ToArray();
    }

    static void Fail(string message)
    {
        FileLog.Write("시작 실패: " + message);
        Console.ForegroundColor = ConsoleColor.Red;
        Console.WriteLine();
        Console.WriteLine("오류: " + message);
        Console.ResetColor();
        Console.WriteLine();
        Console.WriteLine("고친 뒤 Remote 를 다시 실행해 주세요. 아무 키나 누르면 닫힙니다.");
        try { Console.ReadKey(true); } catch { }
    }

    static string SetLogFolder(string path, string who)
    {
        string before = FileLog.Folder;
        string error = FileLog.Use(path);
        if (error != null)
            return error;
        string old = config.LogFolder;
        config.LogFolder = FileLog.Custom ? FileLog.Folder : "";
        try
        {
            config.Save();
        }
        catch (Exception e)
        {
            config.LogFolder = old;
            FileLog.Use(old);
            return $"설정을 저장하지 못했습니다: {e.Message}";
        }
        Log($"로그 폴더 변경: {before} → {FileLog.Folder} ({who})");
        return null;
    }

    static void LogFolderCommand(string arg)
    {
        if (arg.Length > 0)
        {
            string error = SetLogFolder(arg.Equals("reset", StringComparison.OrdinalIgnoreCase) ? "" : arg, "콘솔");
            if (error != null)
            {
                Console.WriteLine($"  {error}");
                return;
            }
        }
        Console.WriteLine($"  로그 폴더  {FileLog.Folder}{(FileLog.Custom ? "" : "  (기본)")}");
    }

    static void Log(string text)
    {
        LogQueue.Write($"[{DateTime.Now:HH:mm:ss}] {text}");
        if (text.StartsWith("터미널 명령 (", StringComparison.Ordinal))
        {
            int end = text.IndexOf("): ", StringComparison.Ordinal);
            text = end < 0 ? "터미널 명령" : text[..(end + 1)];
        }
        string key = config?.EmergencyKey;
        FileLog.Write(string.IsNullOrEmpty(key) ? text : text.Replace(key, "(숨김)"));
    }

    static string ReadPassword(string prompt)
    {
        Console.Write(prompt);
        var sb = new System.Text.StringBuilder();
        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(true);
            if (key.Key == ConsoleKey.Enter)
                break;
            if (key.Key == ConsoleKey.Backspace)
            {
                if (sb.Length > 0)
                    sb.Length--;
                continue;
            }
            if (!char.IsControl(key.KeyChar))
                sb.Append(key.KeyChar);
        }
        Console.WriteLine();
        return sb.ToString();
    }

    static int AutoStartSetup(string mode)
    {
        Console.Title = Lang.T("Remote 자동 실행 설정");
        try
        {
            if (!SystemStats.IsAdmin)
            {
                Console.WriteLine("관리자 권한이 필요합니다. autostart.bat 를 다시 실행하고 '예' 를 누르세요.");
                return Pause(1);
            }
            if (string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase))
            {
                SystemControl.AutoStart = false;
                Console.WriteLine("Remote 자동 실행을 해제했습니다.");
                return Pause(0);
            }

            Console.WriteLine("Remote 자동 실행을 등록합니다.");
            Console.WriteLine(" - Windows 에 로그인하면 20초 뒤 관리자 권한으로 Remote 실행");
            Console.WriteLine(" - 실행 시간 제한 없음, Remote 가 꺼져 있으면 5분 안에 다시 실행");
            Console.WriteLine();
            SystemControl.AutoStart = true;
            if (!SystemControl.TaskRegistered)
            {
                Console.WriteLine("등록에 실패했습니다. 작업 스케줄러를 확인하세요.");
                return Pause(1);
            }
            Console.WriteLine($"등록 완료: {Environment.ProcessPath}");
            Console.WriteLine();
            Console.WriteLine("재부팅 후 비밀번호 입력 없이 바로 켜지려면 Windows 자동 로그인도 설정하세요.");
            Console.WriteLine("  Win+R > netplwiz > \"사용자 이름과 암호를 입력해야...\" 체크 해제");
            Console.WriteLine();
            Console.Write("지금 Remote 를 관리자 권한으로 바로 실행할까요? [Y/N] ");
            ConsoleKey key;
            do key = Console.ReadKey(true).Key; while (key != ConsoleKey.Y && key != ConsoleKey.N);
            Console.WriteLine(key == ConsoleKey.Y ? "Y" : "N");
            if (key == ConsoleKey.N)
                return Pause(0);

            int self = Environment.ProcessId;
            foreach (Process p in Process.GetProcessesByName("Remote"))
            {
                using (p)
                {
                    if (p.Id == self)
                        continue;
                    Console.WriteLine("이미 실행 중인 Remote 를 종료하고 다시 켭니다.");
                    try { p.Kill(true); p.WaitForExit(5000); } catch { }
                }
            }
            Thread.Sleep(1500);
            using Process run = Process.Start(new ProcessStartInfo("schtasks.exe", "/Run /TN \"Remote\"") { UseShellExecute = false, CreateNoWindow = true });
            run?.WaitForExit(10000);
            Console.WriteLine(run?.ExitCode == 0 ? "Remote 를 실행했습니다." : "실행하지 못했습니다. Remote.exe 를 직접 실행하세요.");
            return Pause(0);
        }
        catch (Exception e)
        {
            Console.WriteLine("실패했습니다: " + e.Message);
            return Pause(1);
        }
    }

    static int Pause(int code)
    {
        Console.WriteLine();
        Console.Write("아무 키나 누르면 닫힙니다.");
        try { Console.ReadKey(true); } catch { }
        return code;
    }
}
