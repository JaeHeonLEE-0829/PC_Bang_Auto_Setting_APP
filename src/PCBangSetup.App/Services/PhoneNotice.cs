using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

/// <summary>
/// Reaches a user who left the seat while a step waits for them: an empty file in their own Google Drive is shared with their
/// own Naver address, Google mails that, and the Naver app shows the mail. It needs nothing beyond what the vault holds.
/// The file is deleted again; what this app left behind earlier is found by its mark.
/// </summary>
public sealed class PhoneNotice(HttpClient http, GoogleDriveSignIn signIn)
{
    private const string Files = "https://www.googleapis.com/drive/v3/files";
    private const string Mark = "pcbangNotice";

    /// <summary>The user's own Naver address, or null when the vault can not reach it: no Drive connection, or a phone number as the ID.</summary>
    public static string? Address(VaultData? vault) => HasDrive(vault) ? NaverAddress(vault) : null;
    public static bool HasDrive(VaultData? vault) => vault?.CloudVault is { RefreshToken.Length: > 0 };

    /// <summary>The address as other people in the room may see it.</summary>
    public static string Masked(string address) => address[..2] + "****" + address[address.IndexOf('@')..];

    public static string? NaverAddress(VaultData? vault)
    {
        if (vault == null) return null;
        string id = vault.Naver.UserName.Trim().ToLowerInvariant();
        if (id.EndsWith("@naver.com", StringComparison.Ordinal)) id = id[..^"@naver.com".Length];
        return Regex.IsMatch(id, "^[a-z0-9][a-z0-9_-]{4,19}$") && !Regex.IsMatch(id, @"^01\d{8,9}$") ? id + "@naver.com" : null;
    }

    /// <summary>Sends one notice. Null when Google accepted it, otherwise what to tell the user.</summary>
    public async Task<string?> SendAsync(VaultData vault, string title, string text, CancellationToken token)
    {
        if (Address(vault) is not { } address) return "보관함에 CloudVault 연결과 네이버 아이디가 모두 있어야 휴대폰으로 알릴 수 있습니다.";
        try
        {
            if (await signIn.AccessAsync(vault.CloudVault!, token) is not { } access) return "CloudVault의 Google 연결이 만료되어 휴대폰으로 알리지 못했습니다.";
            await RemoveAsync(access, token);
            using var created = await AskAsync(HttpMethod.Post, Files + "?fields=id", access,
                new { name = title, mimeType = "text/plain", appProperties = new Dictionary<string, string> { [Mark] = "1" } }, token);
            string id = created.RootElement.GetProperty("id").GetString()!;
            using var shared = await AskAsync(HttpMethod.Post, $"{Files}/{Uri.EscapeDataString(id)}/permissions?fields=id&sendNotificationEmail=true&emailMessage={Uri.EscapeDataString(text)}", access,
                new { type = "user", role = "reader", emailAddress = address }, token);
            return null;
        }
        catch (Exception ex) when (Known(ex, token)) { return "Google이 알림 메일을 보내지 못했습니다" + (ex is HttpRequestException { StatusCode: { } code } ? $"(응답 {(int)code})." : "."); }
    }

    /// <summary>Deletes the files of earlier notices. What can not be deleted now is deleted with the next notice.</summary>
    public async Task RemoveAsync(VaultData vault, CancellationToken token)
    {
        if (Address(vault) == null) return;
        try { if (await signIn.AccessAsync(vault.CloudVault!, token) is { } access) await RemoveAsync(access, token); }
        catch (Exception ex) when (Known(ex, token)) { }
    }

    private async Task RemoveAsync(string access, CancellationToken token)
    {
        string query = Uri.EscapeDataString($"appProperties has {{ key='{Mark}' and value='1' }} and 'me' in owners and trashed = false");
        using var found = await AskAsync(HttpMethod.Get, $"{Files}?fields=files(id)&pageSize=20&q={query}", access, null, token);
        foreach (var file in found.RootElement.GetProperty("files").EnumerateArray())
            using (await AskAsync(HttpMethod.Delete, Files + "/" + Uri.EscapeDataString(file.GetProperty("id").GetString()!), access, null, token)) { }
    }

    private async Task<JsonDocument> AskAsync(HttpMethod method, string url, string access, object? body, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token); limit.CancelAfter(TimeSpan.FromSeconds(20));
        using var request = new HttpRequestMessage(method, url);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", access);
        if (body != null) request.Content = JsonContent.Create(body);
        using var response = await http.SendAsync(request, limit.Token);
        response.EnsureSuccessStatusCode();
        string text = await response.Content.ReadAsStringAsync(limit.Token);
        return JsonDocument.Parse(text.Length == 0 ? "{}" : text);
    }

    private static bool Known(Exception ex, CancellationToken token) =>
        ex is HttpRequestException or JsonException or IOException or KeyNotFoundException or InvalidOperationException || ex is OperationCanceledException && !token.IsCancellationRequested;
}
