using System.Diagnostics;
using System.Security.Cryptography;

namespace Remote;

internal static class VirtualDisplaySetup
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    public static (string Url, string Sha256) Package(Version windows) => windows.Build >= 22000
        ? ("https://builds.parsec.app/vdd/parsec-vdd-0.45.0.0.exe", "e23332448fdaf5aa017cb308db5ef6855fac526a7ded05d80c039404126d5362")
        : ("https://builds.parsec.app/vdd/parsec-vdd-0.41.0.0.exe", "317977c5abd58f1c3f7b27ef7f96947efd07e6d35b27e415cea5daa6007629b1");

    public static async Task<string> Install(HttpClient http, Func<bool> installed)
    {
        if (installed())
            return null;
        if (!SystemStats.IsAdmin)
            return "Remote 를 관리자 권한으로 실행해야 설치할 수 있습니다.";
        if (Environment.OSVersion.Version.Build < 18362)
            return "Windows 10 1903 이상에서만 쓸 수 있습니다.";
        if (!await Gate.WaitAsync(0))
            return "이미 설치하는 중입니다.";
        string folder = Path.Combine(Path.GetTempPath(), "remote-vdd-" + Guid.NewGuid().ToString("N"));
        try
        {
            (string url, string sha256) = Package(Environment.OSVersion.Version);
            byte[] data;
            using (CancellationTokenSource limit = new(TimeSpan.FromSeconds(60)))
                data = await http.GetByteArrayAsync(url, limit.Token);
            if (!Matches(data, sha256))
                return "받은 드라이버 파일이 확인된 파일과 달라 설치하지 않았습니다.";
            Directory.CreateDirectory(folder);
            string file = Path.Combine(folder, "parsec-vdd.exe");
            await File.WriteAllBytesAsync(file, data);
            using (FileStream held = new(file, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (!Convert.ToHexString(await SHA256.HashDataAsync(held)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                    return "드라이버 파일이 바뀌어 설치하지 않았습니다.";
                using Process setup = Process.Start(new ProcessStartInfo(file, "/S") { UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = folder });
                using CancellationTokenSource limit = new(TimeSpan.FromSeconds(60));
                try
                {
                    await setup.WaitForExitAsync(limit.Token);
                }
                catch (OperationCanceledException)
                {
                    return "설치가 1분 안에 끝나지 않았습니다. 잠시 뒤 시스템 메뉴를 다시 열어 확인하세요.";
                }
            }
            for (int i = 0; i < 20; i++)
            {
                if (installed())
                    return null;
                await Task.Delay(500);
            }
            return "설치했지만 드라이버가 켜지지 않았습니다. PC 를 다시 시작한 뒤 확인하세요.";
        }
        catch (Exception e)
        {
            return $"설치하지 못했습니다: {e.Message}";
        }
        finally
        {
            Gate.Release();
            try { Directory.Delete(folder, true); } catch { }
        }
    }

    public static bool Matches(byte[] data, string sha256) => Convert.ToHexString(SHA256.HashData(data)).Equals(sha256, StringComparison.OrdinalIgnoreCase);
}
