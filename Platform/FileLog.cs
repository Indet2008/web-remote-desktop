using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.RegularExpressions;

namespace Remote;

internal static class FileLog
{
    private const long MaxBytes = 20 * 1024 * 1024;

    private const int KeepDays = 30;

    private static readonly object Gate = new();

    private static readonly Regex Problem = new("오류|실패|못했|못함|못해|중단|끊김|끊겼|켜지지 않|초과|경고|틀림|거부|잘못|응답 없음|응답하지 않|쓸 수 없|할 수 없|열 수 없|Exception", RegexOptions.Compiled);

    private static DateTime _cleaned;

    public static string DefaultFolder { get; set; } = Path.Combine(AppContext.BaseDirectory, "logs");

    private static string _folder;

    public static string Folder => _folder ?? DefaultFolder;

    public static bool Custom => _folder != null;

    public static string Use(string path)
    {
        path = Environment.ExpandEnvironmentVariables((path ?? "").Trim().Trim('"').Trim());
        if (path.Length == 0)
        {
            Switch(null);
            return null;
        }
        try
        {
            if (path.StartsWith(@"\\") || path.StartsWith("//"))
                return "네트워크 폴더는 쓸 수 없습니다. 이 PC 의 폴더를 적어 주세요.";
            if (!Path.IsPathFullyQualified(path))
                return @"드라이브부터 전체 경로를 적어 주세요. (예: D:\RemoteLogs)";
            path = Path.GetFullPath(path);
            if (File.Exists(path))
                return "폴더가 아니라 파일입니다. 폴더 경로를 적어 주세요.";
            Directory.CreateDirectory(path);
            string test = Path.Combine(path, $".remote-{Guid.NewGuid():N}.tmp");
            using (new FileStream(test, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose)) { }
        }
        catch (Exception e)
        {
            return $"이 폴더에 저장할 수 없습니다: {e.Message}";
        }
        Switch(path);
        return null;
    }

    private static void Switch(string folder)
    {
        lock (Gate)
        {
            _folder = folder;
            _cleaned = default;
        }
    }

    public static void Start()
    {
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Error("처리되지 않은 오류로 Remote 가 종료됩니다", e.ExceptionObject as Exception);
        TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            if (!e.Exception.Flatten().InnerExceptions.All(Harmless))
                Error("백그라운드 작업 오류", e.Exception);
        };
    }

    public static bool Harmless(Exception e) =>
        e is OperationCanceledException or IOException or SocketException or WebSocketException or ObjectDisposedException or BadHttpRequestException;

    public static void Write(string text) => Append(Lang.T(text), Problem.IsMatch(text));

    public static void Error(string text, Exception e) => Append($"{Lang.T(text)}{Environment.NewLine}{e}", true);

    public static async Task CatchRequest(HttpContext ctx, RequestDelegate next)
    {
        try
        {
            await next(ctx);
        }
        catch (Exception e) when (e is System.Text.Json.JsonException or InvalidOperationException && e.StackTrace?.Contains("HttpRequestJsonExtensions") == true && !ctx.Response.HasStarted)
        {
            ctx.Response.StatusCode = 400;
        }
        catch (Exception e) when (!Harmless(e))
        {
            Error($"요청 처리 오류 {ctx.Request.Method} {ctx.Request.Path}", e);
            throw;
        }
    }

    private static void Append(string text, bool problem)
    {
        DateTime now = DateTime.Now;
        byte[] line = Encoding.UTF8.GetBytes($"[{now:yyyy-MM-dd HH:mm:ss}] {text}{Environment.NewLine}");
        lock (Gate)
        {
            if (!TryAppend(Folder, now, line, problem) && Custom)
                TryAppend(DefaultFolder, now, line, problem);
        }
    }

    private static bool TryAppend(string folder, DateTime now, byte[] line, bool problem)
    {
        try
        {
            Directory.CreateDirectory(folder);
            if (_cleaned != now.Date)
            {
                _cleaned = now.Date;
                Cleanup(folder, now);
            }
            AppendTo(folder, $"remote-{now:yyyy-MM-dd}.log", line);
            if (problem)
                AppendTo(folder, $"error-{now:yyyy-MM-dd}.log", line);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void AppendTo(string folder, string name, byte[] line)
    {
        using FileStream f = new(Path.Combine(folder, name), FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        if (f.Length < MaxBytes)
            f.Write(line);
    }

    private static void Cleanup(string folder, DateTime now)
    {
        foreach (string file in Directory.GetFiles(folder, "*.log"))
        {
            Match m = Regex.Match(Path.GetFileName(file), @"^(?:remote|error)-(\d{4}-\d{2}-\d{2})\.log$");
            if (m.Success && DateTime.TryParse(m.Groups[1].Value, out DateTime day) && day < now.Date.AddDays(-KeepDays))
            {
                try { File.Delete(file); } catch { }
            }
        }
    }
}
