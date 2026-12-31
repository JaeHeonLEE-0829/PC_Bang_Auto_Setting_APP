using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public enum DriveSignInState { Valid, Expired, ClientRejected, Unknown }

/// <summary>
/// The Google side of the CloudVault connection: whether the sign-in in the vault still works, and a new one through the
/// dedicated Brave when it does not. The user grants the access on Google's page; tokens never reach a log.
/// </summary>
public sealed class GoogleDriveSignIn(HttpClient http, int port = GoogleDriveSignIn.RclonePort)
{
    // rclone's own loopback address: a client that signs in with rclone accepts it.
    public const int RclonePort = 53682;
    private const string TokenUrl = "https://oauth2.googleapis.com/token";
    private const string Scope = "https://www.googleapis.com/auth/drive";

    public async Task<DriveSignInState> CheckAsync(CloudVaultConnection connection, CancellationToken token)
    {
        if (connection.RefreshToken.Length == 0) return DriveSignInState.Expired;
        try
        {
            using var answer = await PostAsync(new()
            {
                ["grant_type"] = "refresh_token", ["client_id"] = connection.ClientId,
                ["client_secret"] = connection.ClientSecret, ["refresh_token"] = connection.RefreshToken
            }, token);
            if (Text(answer.RootElement, "access_token").Length > 0) return DriveSignInState.Valid;
            return Text(answer.RootElement, "error") switch
            {
                "invalid_grant" => DriveSignInState.Expired,
                "invalid_client" or "unauthorized_client" or "deleted_client" => DriveSignInState.ClientRejected,
                _ => DriveSignInState.Unknown
            };
        }
        catch (Exception ex) when (ex is HttpRequestException or JsonException or IOException || ex is OperationCanceledException && !token.IsCancellationRequested)
        { return DriveSignInState.Unknown; }
    }

    /// <summary>A short-lived access to the user's own Drive, or null when the sign-in in the vault no longer works.</summary>
    public async Task<string?> AccessAsync(CloudVaultConnection connection, CancellationToken token)
    {
        using var answer = await PostAsync(new()
        {
            ["grant_type"] = "refresh_token", ["client_id"] = connection.ClientId,
            ["client_secret"] = connection.ClientSecret, ["refresh_token"] = connection.RefreshToken
        }, token);
        return Text(answer.RootElement, "access_token") is { Length: > 0 } access ? access : null;
    }

    /// <summary>Opens Google's own page with <paramref name="open"/> and waits until the user has allowed the access there.</summary>
    public async Task<CloudVaultConnection> SignInAsync(CloudVaultConnection connection, Func<string, CancellationToken, Task> open, TimeSpan limit, CancellationToken token)
    {
        string state = Random(), verifier = Random();
        string redirect = $"http://127.0.0.1:{port}/";
        using var listener = new TcpListener(IPAddress.Loopback, port);
        try { listener.Start(); }
        catch (SocketException) { throw new SetupException("Google 로그인 응답을 받을 자리를 다른 프로그램이 쓰고 있습니다. CloudVault·rclone 로그인 창을 닫고 다시 시도해 주세요."); }
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(token); budget.CancelAfter(limit);
        try
        {
            string challenge = Url64(SHA256.HashData(Encoding.ASCII.GetBytes(verifier)));
            await open("https://accounts.google.com/o/oauth2/v2/auth?" + Query(new()
            {
                ["client_id"] = connection.ClientId, ["redirect_uri"] = redirect, ["response_type"] = "code", ["scope"] = Scope,
                ["access_type"] = "offline", ["prompt"] = "consent", ["state"] = state, ["code_challenge"] = challenge, ["code_challenge_method"] = "S256"
            }), budget.Token);
            string code = await ReceiveAsync(listener, state, budget.Token);
            using var answer = await PostAsync(new()
            {
                ["grant_type"] = "authorization_code", ["client_id"] = connection.ClientId, ["client_secret"] = connection.ClientSecret,
                ["code"] = code, ["code_verifier"] = verifier, ["redirect_uri"] = redirect
            }, budget.Token);
            string access = Text(answer.RootElement, "access_token"), refresh = Text(answer.RootElement, "refresh_token");
            if (access.Length == 0 || refresh.Length == 0) throw new SetupException("Google이 CloudVault 연결을 승인하지 않았습니다. 클라이언트 ID를 확인한 뒤 다시 시도해 주세요.");
            int seconds = answer.RootElement.TryGetProperty("expires_in", out var value) && value.TryGetInt32(out int number) ? number : 0;
            return connection.WithToken(JsonSerializer.Serialize(new { access_token = access, token_type = "Bearer", refresh_token = refresh, expiry = DateTime.UtcNow.AddSeconds(seconds).ToString("yyyy-MM-ddTHH:mm:ssZ") }));
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        { throw new UserActionRequiredException("CloudVault의 Google 연결 승인을 기다리다 시간이 지났습니다. ‘다시 확인’을 누르면 승인 화면을 다시 엽니다."); }
        catch (JsonException) { throw new SetupException("Google 응답을 읽지 못했습니다. 다시 시도해 주세요."); }
        finally { listener.Stop(); }
    }

    private static async Task<string> ReceiveAsync(TcpListener listener, string state, CancellationToken token)
    {
        while (true)
        {
            using var client = await listener.AcceptTcpClientAsync(token);
            string? line;
            try
            {
                // One silent connection (a browser opens spare ones) must not hold the answer up.
                using var patience = CancellationTokenSource.CreateLinkedTokenSource(token); patience.CancelAfter(TimeSpan.FromSeconds(5));
                using var reader = new StreamReader(client.GetStream(), Encoding.ASCII, false, 4096, leaveOpen: true);
                line = await reader.ReadLineAsync(patience.Token);
            }
            catch (Exception ex) when (ex is IOException || ex is OperationCanceledException && !token.IsCancellationRequested) { continue; }
            var parts = line?.Split(' ');
            var query = parts is { Length: >= 2 } && parts[0] == "GET" && parts[1].StartsWith("/?", StringComparison.Ordinal) ? Parse(parts[1][2..]) : [];
            // Only the answer to this request counts; anything else that finds the port is turned away.
            bool ours = CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(query.GetValueOrDefault("state", "")), Encoding.UTF8.GetBytes(state));
            string code = ours ? query.GetValueOrDefault("code", "") : "";
            bool refused = ours && code.Length == 0;
            byte[] body = Encoding.UTF8.GetBytes("<!doctype html><meta charset=utf-8><title>CloudVault</title><p>" +
                (code.Length > 0 ? "CloudVault 연결 승인을 받았습니다. 이 탭은 닫아도 됩니다." : "CloudVault 연결을 승인하지 않았습니다.") + "</p>");
            byte[] head = Encoding.ASCII.GetBytes($"HTTP/1.1 {(code.Length > 0 ? "200 OK" : "400 Bad Request")}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {body.Length}\r\nCache-Control: no-store\r\nReferrer-Policy: no-referrer\r\nConnection: close\r\n\r\n");
            try { await client.GetStream().WriteAsync(head, token); await client.GetStream().WriteAsync(body, token); } catch (IOException) { }
            if (refused) throw new UserActionRequiredException("CloudVault의 Google 연결을 승인하지 않았습니다. ‘다시 확인’을 누르면 승인 화면을 다시 엽니다.");
            if (code.Length > 0) return code;
        }
    }

    private async Task<JsonDocument> PostAsync(Dictionary<string, string> form, CancellationToken token)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(token); limit.CancelAfter(TimeSpan.FromSeconds(20));
        using var content = new FormUrlEncodedContent(form);
        using var response = await http.PostAsync(TokenUrl, content, limit.Token);
        return JsonDocument.Parse(await response.Content.ReadAsStringAsync(limit.Token));
    }

    private static string Text(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";
    private static string Random() => Url64(RandomNumberGenerator.GetBytes(32));
    private static string Url64(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    private static string Query(Dictionary<string, string> values) => string.Join("&", values.Where(p => p.Value.Length > 0).Select(p => p.Key + "=" + Uri.EscapeDataString(p.Value)));
    private static Dictionary<string, string> Parse(string query)
    {
        var result = new Dictionary<string, string>();
        foreach (var pair in query.Split('&')) { int i = pair.IndexOf('='); if (i > 0) result[pair[..i]] = Uri.UnescapeDataString(pair[(i + 1)..].Replace('+', ' ')); }
        return result;
    }
}
