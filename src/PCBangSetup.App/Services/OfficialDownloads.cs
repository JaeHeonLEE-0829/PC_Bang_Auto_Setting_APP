using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public sealed class OfficialDownloads
{
    internal static readonly HttpClient DefaultHttp = CreateClient();
    private readonly HttpClient http;
    public OfficialDownloads(HttpClient? client = null) => http = client ?? DefaultHttp;
    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(10) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("PCBangSetup/1.0 (+https://github.com/brave/brave-browser)");
        return client;
    }

    public async Task<string> BraveAsync(string folder, Action<string> progress, CancellationToken token)
    {
        progress("공식 Brave 배포 정보를 확인하고 있습니다.");
        using var response = await http.GetAsync("https://api.github.com/repos/brave/brave-browser/releases/latest", token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
        var assets = json.RootElement.GetProperty("assets").EnumerateArray().ToArray();
        const string name = "BraveBrowserStandaloneSilentSetup.exe";
        string Asset(string assetName)
        {
            var item = assets.FirstOrDefault(x => x.GetProperty("name").GetString() == assetName);
            if (item.ValueKind == JsonValueKind.Undefined) throw new SetupException("공식 Brave 설치 파일을 찾지 못했습니다.");
            var url = item.GetProperty("browser_download_url").GetString()!;
            if (!url.StartsWith("https://github.com/brave/brave-browser/releases/download/", StringComparison.Ordinal)) throw new SetupException("공식 배포 주소를 확인할 수 없습니다.");
            return url;
        }
        var expectedText = await http.GetStringAsync(Asset(name + ".sha256"), token);
        var expected = Regex.Match(expectedText, "(?i)\\b[0-9a-f]{64}\\b").Value;
        if (expected.Length != 64) throw new SetupException("Brave 배포 파일의 검증값이 올바르지 않습니다.");
        var path = PathSafety.Child(folder, name);
        await DownloadAsync(Asset(name), path, progress, token);
        await using (var input = File.OpenRead(path))
        {
            var hash = Convert.ToHexString(await SHA256.HashDataAsync(input, token));
            if (!hash.Equals(expected, StringComparison.OrdinalIgnoreCase)) { File.Delete(path); throw new SetupException("다운로드 검증에 실패했습니다. 다시 시도해 주세요."); }
        }
        WindowsSecurity.VerifyPublisher(path, true);
        return path;
    }

    public Task<string> CloudVaultAsync(string folder, Action<string> progress, CancellationToken token) =>
        GitHubAssetAsync("JaeHeonLEE-0829/CloudVault", @"^CloudVault\.Setup\.\d+\.\d+\.\d+\.exe$", "CloudVault", folder, progress, token);

    /// <summary>rclone, the program CloudVault talks to Google Drive with, as its official ZIP.</summary>
    public Task<string> RcloneAsync(string folder, Action<string> progress, CancellationToken token) =>
        GitHubAssetAsync("rclone/rclone", @"^rclone-v\d+\.\d+\.\d+-windows-amd64\.zip$", "rclone", folder, progress, token);

    /// <summary>The one matching file of a repository's latest release, checked against the SHA-256 GitHub states for it.</summary>
    private async Task<string> GitHubAssetAsync(string repository, string pattern, string product, string folder, Action<string> progress, CancellationToken token)
    {
        progress($"공식 {product} 배포 정보를 확인하고 있습니다.");
        using var response = await http.GetAsync($"https://api.github.com/repos/{repository}/releases/latest", token);
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStreamAsync(token));
        var matches = json.RootElement.GetProperty("assets").EnumerateArray().Where(x => Regex.IsMatch(x.GetProperty("name").GetString() ?? "", pattern)).ToArray();
        if (matches.Length != 1) throw new SetupException($"공식 {product} 설치 파일을 찾지 못했습니다.");
        string name = matches[0].GetProperty("name").GetString()!, url = matches[0].GetProperty("browser_download_url").GetString() ?? "";
        if (!url.StartsWith($"https://github.com/{repository}/releases/download/", StringComparison.Ordinal)) throw new SetupException("공식 배포 주소를 확인할 수 없습니다.");
        string expected = matches[0].TryGetProperty("digest", out var digest) && digest.ValueKind == JsonValueKind.String ? digest.GetString()! : "";
        if (!Regex.IsMatch(expected, "(?i)^sha256:[0-9a-f]{64}$")) throw new SetupException($"{product} 배포 파일의 검증값이 올바르지 않습니다.");
        var path = PathSafety.Child(folder, name);
        async Task<bool> Verified()
        {
            await using var input = File.OpenRead(path);
            return ("sha256:" + Convert.ToHexString(await SHA256.HashDataAsync(input, token))).Equals(expected, StringComparison.OrdinalIgnoreCase);
        }
        // A retry after a later failure does not download the same file again.
        if (File.Exists(path) && await Verified()) return path;
        await DownloadAsync(url, path, progress, token);
        if (await Verified()) return path;
        File.Delete(path);
        throw new SetupException("다운로드 검증에 실패했습니다. 다시 시도해 주세요.");
    }

    public async Task<string> AnyDeskAsync(string folder, Action<string> progress, CancellationToken token)
    {
        var path = PathSafety.Child(folder, "AnyDesk.exe");
        await DownloadAsync("https://download.anydesk.com/AnyDesk.exe", path, progress, token);
        WindowsSecurity.VerifyPublisher(path, false);
        return path;
    }

    private async Task DownloadAsync(string url, string destination, Action<string> progress, CancellationToken token)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
        var part = destination + ".part";
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, token);
            response.EnsureSuccessStatusCode();
            var final = response.RequestMessage!.RequestUri!;
            if (final.Scheme != "https" || !(final.Host == "github.com" || final.Host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase) || final.Host == "download.anydesk.com"))
                throw new SetupException("공식 다운로드 서버를 확인할 수 없습니다.");
            long? total = response.Content.Headers.ContentLength;
            if (total > 700L * 1024 * 1024) throw new SetupException("설치 파일 크기가 예상 범위를 벗어났습니다.");
            await using (var source = await response.Content.ReadAsStreamAsync(token))
            await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920]; long received = 0; int last = -1;
                int read;
                while ((read = await source.ReadAsync(buffer, token)) > 0)
                {
                    received += read;
                    if (received > 700L * 1024 * 1024) throw new SetupException("설치 파일이 너무 큽니다.");
                    await output.WriteAsync(buffer.AsMemory(0, read), token);
                    int percent = total > 0 ? (int)(received * 100 / total.Value) : (int)(received / (1024 * 1024));
                    if (percent != last) { progress(total > 0 ? $"공식 파일 다운로드 {percent}%" : $"공식 파일 다운로드 {percent} MB"); last = percent; }
                }
                if (total.HasValue && total.Value != received) throw new IOException("다운로드가 중단되었습니다.");
            }
            File.Move(part, destination, true);
        }
        finally { if (File.Exists(part)) File.Delete(part); }
    }
}
