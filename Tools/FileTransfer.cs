using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using System.Security.Cryptography;

namespace Remote;

internal static class FileTransfer
{
    private static readonly ConcurrentDictionary<string, (string Path, string Email, DateTime Expires)> Tickets = new();

    private const int MaxEntries = 20000;
    private static readonly object FinishGate = new();

    public static string DefaultFolder(AppConfig config)
    {
        string folder = string.IsNullOrWhiteSpace(config.FileFolder)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads")
            : Environment.ExpandEnvironmentVariables(config.FileFolder);
        try
        {
            Directory.CreateDirectory(folder);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new IOException($"받는 폴더 {folder} 를 쓸 수 없습니다. config.json 의 FileFolder 를 확인하세요.");
        }
        return folder;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetDiskFreeSpaceExW(string folder, out ulong available, out ulong total, out ulong free);

    public static long? FreeSpace(string folder)
    {
        try
        {
            return GetDiskFreeSpaceExW(folder, out ulong available, out _, out _) ? (long)Math.Min(available, long.MaxValue) : null;
        }
        catch
        {
            return null;
        }
    }

    private static string DriveName(DriveInfo d)
    {
        try
        {
            return d.IsReady ? $"{d.Name.TrimEnd('\\')} {d.VolumeLabel}".Trim() + $" · 남은 공간 {d.AvailableFreeSpace / 1073741824}GB" : null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    public static object List(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            var places = new[]
            {
                ("바탕 화면", Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)),
                ("다운로드", Path.Combine(home, "Downloads")),
                ("문서", Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)),
            }.Where(p => Directory.Exists(p.Item2)).Select(p => new { name = p.Item1, path = p.Item2, dir = true, size = 0L, modified = (string)null });
            var drives = DriveInfo.GetDrives().Select(d => (Drive: d, Name: DriveName(d))).Where(d => d.Name != null).Select(d => new
            {
                name = d.Name,
                path = d.Drive.RootDirectory.FullName,
                dir = true,
                size = 0L,
                modified = (string)null,
            });
            return new { path = "", parent = (string)null, entries = places.Concat(drives).ToList() };
        }

        DirectoryInfo dir = new(Path.GetFullPath(path));
        if (!dir.Exists)
            throw new DirectoryNotFoundException("폴더가 없습니다.");
        EnumerationOptions opts = new() { IgnoreInaccessible = true, AttributesToSkip = FileAttributes.System };
        var folders = dir.EnumerateDirectories("*", opts).OrderBy(d => d.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(d => new { name = d.Name, path = d.FullName, dir = true, size = 0L, modified = d.LastWriteTime.ToString("yyyy-MM-dd HH:mm") });
        var files = dir.EnumerateFiles("*", opts).OrderBy(f => f.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(f => new { name = f.Name, path = f.FullName, dir = false, size = f.Length, modified = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm") });
        var all = folders.Concat(files).ToList();
        return new { path = dir.FullName, parent = dir.Parent?.FullName ?? "", total = all.Count, entries = all.Take(MaxEntries).ToList() };
    }

    public static string SafeName(string name)
    {
        name = Path.GetFileName(name ?? "");
        foreach (char c in Path.GetInvalidFileNameChars())
            name = name.Replace(c, '_');
        name = name.Trim().TrimEnd('.');
        return name.Length == 0 ? "file" : name;
    }

    public static string UniquePath(string folder, string name)
    {
        string path = Path.Combine(folder, name);
        string stem = Path.GetFileNameWithoutExtension(name), ext = Path.GetExtension(name);
        for (int i = 1; File.Exists(path) || Directory.Exists(path); i++)
            path = Path.Combine(folder, $"{stem} ({i}){ext}");
        return path;
    }

    public static string Finish(string temp, string folder, string name)
    {
        for (int i = 0; ; i++)
        {
            string path = null;
            try
            {
                lock (FinishGate)
                {
                    path = UniquePath(folder, name);
                    File.Move(temp, path);
                }
                return path;
            }
            catch (IOException) when (i < 20 && File.Exists(path))
            {
            }
        }
    }

    public static string CreateTicket(string path, string email)
    {
        foreach (var kv in Tickets)
            if (kv.Value.Expires < DateTime.UtcNow)
                Tickets.TryRemove(kv.Key, out _);
        string token = Convert.ToHexString(RandomNumberGenerator.GetBytes(24));
        Tickets[token] = (path, email, DateTime.UtcNow.AddMinutes(1));
        return token;
    }

    public static string UseTicket(string token, string email)
    {
        if (token == null || !Tickets.TryRemove(token, out var t) || t.Expires < DateTime.UtcNow || t.Email != email)
            return null;
        return t.Path;
    }
}
