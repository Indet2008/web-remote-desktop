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
    static HttpRequestMessage GitHubRequest(string url, string accept)
    {
        HttpRequestMessage req = new(HttpMethod.Get, url);
        req.Headers.UserAgent.ParseAdd("Remote/" + SystemControl.Version);
        req.Headers.Accept.ParseAdd(accept);
        req.Headers.Add("X-GitHub-Api-Version", "2022-11-28");
        if (!string.IsNullOrWhiteSpace(config.GitHubToken))
            req.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", config.GitHubToken.Trim());
        return req;
    }

    static string InstallRelease(byte[] exe, UpdateManifest m) =>
        m.Signed ? InstallUpdate(exe, m.Sha256, m.Version) : "업데이트 서명이 올바르지 않아 설치하지 않았습니다.";

    static string InstallUpdate(byte[] exe, string sha256, string version)
    {
        string error = SystemControl.ApplyUpdate(exe, sha256, version);
        if (error == null)
            SaveElevated();
        return error;
    }

    static void SaveElevated()
    {
        if (db == null)
            return;
        try
        {
            DateTime now = DateTime.UtcNow;
            db.SetSetting("elevated", JsonSerializer.Serialize(elevated.Where(kv => kv.Value > now).ToDictionary(kv => kv.Key, kv => kv.Value)));
        }
        catch (Exception e)
        {
            Log($"본인 확인 상태를 저장하지 못했습니다: {e.Message}");
        }
    }

    static void RestoreElevated()
    {
        try
        {
            string saved = db.GetSetting("elevated");
            if (string.IsNullOrEmpty(saved))
                return;
            db.SetSetting("elevated", "");
            DateTime now = DateTime.UtcNow;
            foreach (var kv in JsonSerializer.Deserialize<Dictionary<string, DateTime>>(saved))
                if (kv.Value > now && kv.Value <= now.AddMinutes(10))
                    elevated[kv.Key] = kv.Value;
        }
        catch (Exception e)
        {
            Log($"본인 확인 상태를 불러오지 못했습니다: {e.Message}");
        }
    }

    static bool RemoteInUse => !liveStreams.IsEmpty || !relays.IsEmpty || agentStreams > 0;

    static async Task AutoUpdate()
    {
        UpdateManifest m = await FetchManifest();
        if (m == null || !IsNewer(m.Version) || string.IsNullOrWhiteSpace(m.Url) || string.IsNullOrWhiteSpace(m.Sha256))
            return;
        if (!m.Signed)
        {
            Log($"경고: v{m.Version} 업데이트의 서명이 올바르지 않아 설치하지 않습니다.");
            return;
        }
        if (UpdateWatch.FailedBefore(SystemControl.ExePath, m.Sha256))
        {
            Log($"v{m.Version} 은 이 PC 에서 켜지지 않아 되돌린 버전이라 자동으로 설치하지 않습니다.");
            return;
        }
        if (RemoteInUse)
        {
            Log($"새 버전 v{m.Version} 이 있습니다. 원격 접속이 끝나면 자동으로 업데이트합니다.");
            for (DateTime limit = DateTime.UtcNow.AddHours(12); RemoteInUse && DateTime.UtcNow < limit;)
                await Task.Delay(TimeSpan.FromSeconds(30));
            m = await FetchManifest() ?? m;
            if (RemoteInUse || !IsNewer(m.Version) || UpdateWatch.FailedBefore(SystemControl.ExePath, m.Sha256))
                return;
            if (!m.Signed)
            {
                Log($"경고: v{m.Version} 업데이트의 서명이 올바르지 않아 설치하지 않습니다.");
                return;
            }
        }
        try
        {
            Log($"새 버전 v{m.Version} 자동 업데이트를 시작합니다.");
            string error = InstallRelease(await DownloadAsset(m.Url), m);
            Log(error == null ? $"v{m.Version} 적용, 재시작합니다." : $"자동 업데이트 실패: {error}");
        }
        catch (Exception e)
        {
            Log($"자동 업데이트 실패: {e.Message}");
        }
    }

    static async Task<byte[]> DownloadAsset(string url)
    {
        using HttpResponseMessage res = await Http.SendAsync(GitHubRequest(url, "application/octet-stream"));
        res.EnsureSuccessStatusCode();
        return await res.Content.ReadAsByteArrayAsync();
    }

    static async Task<UpdateManifest> FetchManifest()
    {
        if (string.IsNullOrWhiteSpace(config.GitHubRepo))
            return null;
        try
        {
            using HttpResponseMessage res = await Http.SendAsync(GitHubRequest($"https://api.github.com/repos/{config.GitHubRepo.Trim()}/releases/latest", "application/vnd.github+json"));
            res.EnsureSuccessStatusCode();
            using JsonDocument doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
            JsonElement root = doc.RootElement;
            string version = root.GetProperty("tag_name").GetString()?.TrimStart('v', 'V');
            string notes = root.TryGetProperty("body", out JsonElement body) ? body.GetString() : null;
            string url = null, sha = null, shaUrl = null;
            foreach (JsonElement asset in root.GetProperty("assets").EnumerateArray())
            {
                string name = asset.GetProperty("name").GetString() ?? "";
                if (name.Equals("Remote.exe", StringComparison.OrdinalIgnoreCase))
                {
                    url = asset.GetProperty("url").GetString();
                    if (asset.TryGetProperty("digest", out JsonElement d) && d.GetString() is string ds && ds.StartsWith("sha256:"))
                        sha = ds[7..];
                }
                else if (name.Equals("Remote.exe.sha256", StringComparison.OrdinalIgnoreCase))
                {
                    shaUrl = asset.GetProperty("url").GetString();
                }
            }
            if (sha == null && shaUrl != null)
                sha = System.Text.Encoding.UTF8.GetString(await DownloadAsset(shaUrl)).Trim().Split(' ', '\t', '\n')[0];
            (string text, string signature) = UpdateSignature.Split(notes);
            return new UpdateManifest(version, url, sha, text, signature);
        }
        catch (Exception e)
        {
            Log($"업데이트 확인 실패: {e.Message}");
            return null;
        }
    }

    static bool IsNewer(string version) =>
        System.Version.TryParse(version, out Version v) && System.Version.TryParse(SystemControl.Version, out Version cur) && v > cur;
}
