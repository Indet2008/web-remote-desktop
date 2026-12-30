using System.Diagnostics;
using System.Text;

namespace Remote;

internal sealed class TerminalSession : IDisposable
{
    private const int MaxBuffer = 400_000;

    private readonly Process _p;
    private readonly StringBuilder _buf = new();
    private readonly object _lock = new();
    private long _base;
    private volatile bool _exited;
    private TaskCompletionSource _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string Shell { get; }
    public string Owner { get; }
    public DateTime LastSeen { get; private set; } = DateTime.UtcNow;
    public bool Exited => _exited;

    public TerminalSession(string shell, string owner)
    {
        Shell = shell == "powershell" ? "powershell" : "cmd";
        Owner = owner;
        ProcessStartInfo psi = Shell == "powershell"
            ? new("powershell.exe", "-NoLogo -NoProfile -ExecutionPolicy Bypass -Command -")
            : new("cmd.exe", "/K chcp 65001>nul");
        psi.UseShellExecute = false;
        psi.CreateNoWindow = true;
        psi.RedirectStandardInput = true;
        psi.RedirectStandardOutput = true;
        psi.RedirectStandardError = true;
        psi.StandardOutputEncoding = Encoding.UTF8;
        psi.StandardErrorEncoding = Encoding.UTF8;
        psi.StandardInputEncoding = new UTF8Encoding(false);
        psi.WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        _p = Process.Start(psi) ?? throw new InvalidOperationException("터미널을 시작하지 못했습니다");
        Task pumps = Task.WhenAll(Pump(_p.StandardOutput), Pump(_p.StandardError));
        _ = Task.Run(async () =>
        {
            try
            {
                await _p.WaitForExitAsync();
                await Task.WhenAny(pumps, Task.Delay(1000));
            }
            catch
            {
            }
            Finish();
        });
        if (Shell == "powershell")
        {
            Write("[Console]::OutputEncoding=[Text.Encoding]::UTF8; $OutputEncoding=[Text.Encoding]::UTF8; function prompt { '' }");
            Append($"PowerShell · {psi.WorkingDirectory}\r\n");
        }
    }

    private async Task Pump(StreamReader reader)
    {
        char[] chunk = new char[4096];
        try
        {
            while (true)
            {
                int n = await reader.ReadAsync(chunk.AsMemory());
                if (n <= 0)
                    return;
                Append(new string(chunk, 0, n));
            }
        }
        catch
        {
        }
    }

    private void Finish()
    {
        lock (_lock)
        {
            if (_exited)
                return;
            _buf.Append("\r\n[터미널이 종료되었습니다]\r\n");
            _exited = true;
        }
        Append("");
    }

    private void Append(string text)
    {
        TaskCompletionSource signal;
        lock (_lock)
        {
            _buf.Append(text);
            if (_buf.Length > MaxBuffer)
            {
                int cut = _buf.Length - MaxBuffer / 2;
                _buf.Remove(0, cut);
                _base += cut;
            }
            signal = _signal;
            _signal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        }
        signal.TrySetResult();
    }

    public static string Command(string shell, string text)
    {
        text = text.Replace("\r", "").TrimEnd('\n');
        if (!text.Contains('\n'))
            return text;
        return shell == "powershell"
            ? $". ([ScriptBlock]::Create([Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('{Convert.ToBase64String(Encoding.UTF8.GetBytes(text))}'))))"
            : text.Replace("\n", "\r\n");
    }

    public void Write(string line)
    {
        LastSeen = DateTime.UtcNow;
        if (_exited)
            return;
        try
        {
            _p.StandardInput.Write(Command(Shell, line) + "\r\n");
            _p.StandardInput.Flush();
        }
        catch (Exception e) when (e is IOException or InvalidOperationException)
        {
            Append($"\r\n[명령을 전달하지 못했습니다: {e.Message}]\r\n");
        }
    }

    public async Task<(string Text, long Next, bool Exited)> Poll(long since, CancellationToken ct)
    {
        LastSeen = DateTime.UtcNow;
        Task wait;
        lock (_lock)
        {
            long end = _base + _buf.Length;
            if (since < end || _exited)
                return Read(since);
            wait = _signal.Task;
        }
        await Task.WhenAny(wait, Task.Delay(20000, ct));
        LastSeen = DateTime.UtcNow;
        lock (_lock)
            return Read(since);
    }

    private (string Text, long Next, bool Exited) Read(long since)
    {
        string text = Slice(since);
        long next = _base + _buf.Length;
        if (!_exited && text.Length > 1 && char.IsHighSurrogate(text[^1]))
            return (text[..^1], next - 1, false);
        return (text, next, _exited);
    }

    private string Slice(long since)
    {
        long start = Math.Max(since, _base);
        int offset = (int)(start - _base);
        return offset >= _buf.Length ? "" : _buf.ToString(offset, _buf.Length - offset);
    }

    public void Dispose()
    {
        Finish();
        try
        {
            if (!_p.HasExited)
                _p.Kill(true);
        }
        catch
        {
        }
        _p.Dispose();
    }
}
