using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PCBangSetup.Core;

/// <summary>
/// The two rclone sections CloudVault works with: the Google Drive sign-in (own OAuth client and token) and the
/// encrypted vault on it. Kept only inside the encrypted .pcvault file; never logged.
/// </summary>
public sealed partial record CloudVaultConnection
{
    public string DriveRemote { get; init; } = "gdrive";
    public string VaultRemote { get; init; } = "gcrypt";
    public string VaultFolder { get; init; } = "vault";
    public bool RecoveryKitSaved { get; init; }
    public Dictionary<string, string> Drive { get; init; } = [];
    public Dictionary<string, string> Vault { get; init; } = [];

    [GeneratedRegex(@"^\d+-[a-z0-9]+\.apps\.googleusercontent\.com$", RegexOptions.IgnoreCase)] private static partial Regex ClientIdFormat();
    [GeneratedRegex(@"^[\w.+@-][\w.+@ -]{0,63}$")] private static partial Regex RemoteName();
    [GeneratedRegex(@"^[a-z0-9_]{1,64}$")] private static partial Regex OptionName();

    public override string ToString() => "[CloudVault 연결 정보]";
    [System.Text.Json.Serialization.JsonIgnore] public string ClientId => Drive.GetValueOrDefault("client_id", "");
    [System.Text.Json.Serialization.JsonIgnore] public string ClientSecret => Drive.GetValueOrDefault("client_secret", "");
    /// <summary>The client id as CloudVault shows it: enough to recognise, not the whole value.</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string MaskedClientId => ClientIdFormat().IsMatch(ClientId) && ClientId[..ClientId.IndexOf('.')] is { Length: > 10 } part ? part[..6] + "…" + part[^4..] : "확인 필요";

    [System.Text.Json.Serialization.JsonIgnore]
    public string RefreshToken
    {
        get
        {
            try
            {
                using var token = JsonDocument.Parse(Drive.GetValueOrDefault("token", ""));
                return token.RootElement.ValueKind == JsonValueKind.Object && token.RootElement.TryGetProperty("refresh_token", out var value) && value.ValueKind == JsonValueKind.String
                    ? value.GetString() ?? "" : "";
            }
            catch (JsonException) { return ""; }
        }
    }

    public static bool Same(CloudVaultConnection? a, CloudVaultConnection? b) => JsonSerializer.Serialize(a) == JsonSerializer.Serialize(b);

    /// <summary>The same Google client and the same encrypted vault, whatever the sign-in is now.</summary>
    public bool SameVault(CloudVaultConnection other) =>
        DriveRemote == other.DriveRemote && VaultRemote == other.VaultRemote && VaultFolder == other.VaultFolder && ClientId == other.ClientId &&
        new[] { "remote", "password", "password2" }.All(key => Vault.GetValueOrDefault(key, "") == other.Vault.GetValueOrDefault(key, ""));

    /// <summary>The same connection signed in anew. rclone keeps the token as one line of JSON.</summary>
    public CloudVaultConnection WithToken(string tokenJson) => this with { Drive = new(Drive) { ["token"] = tokenJson } };

    public void Validate()
    {
        if (Drive is null || Vault is null || DriveRemote is null || VaultRemote is null || VaultFolder is null) throw Invalid();
        if (!RemoteName().IsMatch(DriveRemote) || !RemoteName().IsMatch(VaultRemote) || DriveRemote == VaultRemote) throw Invalid();
        if (VaultFolder.Length is 0 or > 400 || VaultFolder.Any(char.IsControl)) throw Invalid();
        foreach (var section in new[] { Drive, Vault })
            if (section.Count > 60 || section.Any(p => !OptionName().IsMatch(p.Key) || p.Value is null || p.Value.Length > 16384 || p.Value.Any(char.IsControl))) throw Invalid();
        if (Drive.GetValueOrDefault("type") != "drive" || Vault.GetValueOrDefault("type") != "crypt") throw Invalid();
        if (!ClientIdFormat().IsMatch(ClientId) || ClientSecret.Length < 20)
            throw new InvalidDataException("CloudVault가 내 클라이언트 ID로 연결되어 있지 않습니다. CloudVault의 ‘연결 설정’에서 내 클라이언트 ID로 로그인한 뒤 다시 가져와 주세요.");
        if (Vault.GetValueOrDefault("password", "").Length == 0 || Vault.GetValueOrDefault("remote") != DriveRemote + ":" + VaultFolder)
            throw new InvalidDataException("CloudVault의 암호화 보관함 설정을 확인하지 못했습니다. CloudVault에서 보관함이 열리는지 확인해 주세요.");
    }

    private static InvalidDataException Invalid() => new("CloudVault 연결 정보가 올바르지 않습니다. 집 PC에서 다시 가져와 주세요.");

    /// <summary>Reads the connection the CloudVault of this PC uses. Changes nothing.</summary>
    public static CloudVaultConnection Import(string settingsFile, string rcloneConfig)
    {
        if (!File.Exists(rcloneConfig)) throw new InvalidDataException("이 PC에서 CloudVault의 Google 연결을 찾지 못했습니다. CloudVault를 쓰는 집 PC에서 가져와 주세요.");
        string text = ReadSmall(rcloneConfig);
        if (text.Contains("RCLONE_ENCRYPT_V", StringComparison.Ordinal)) throw new InvalidDataException("rclone 설정이 별도 암호로 잠겨 있어 가져올 수 없습니다.");
        string drive = "gdrive", vault = "gcrypt", folder = "vault"; bool kit = false;
        if (File.Exists(settingsFile))
            try
            {
                using var settings = JsonDocument.Parse(ReadSmall(settingsFile));
                string Text(string name, string fallback) => settings.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : fallback;
                drive = Text("driveRemote", drive); vault = Text("vaultRemote", vault); folder = Text("vaultFolder", folder);
                kit = settings.RootElement.TryGetProperty("recoveryKitSaved", out var saved) && saved.ValueKind == JsonValueKind.True;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException) { throw new InvalidDataException("CloudVault 설정 파일을 읽지 못했습니다. CloudVault를 한 번 실행한 뒤 다시 가져와 주세요."); }
        var connection = FromConfig(text, new CloudVaultConnection { DriveRemote = drive, VaultRemote = vault, VaultFolder = folder, RecoveryKitSaved = kit })
            ?? throw new InvalidDataException("이 PC의 CloudVault에 Google 로그인과 암호화 보관함이 모두 있어야 가져올 수 있습니다.");
        connection.Validate();
        if (connection.RefreshToken.Length == 0) throw new InvalidDataException("CloudVault의 Google 로그인이 끝나지 않았습니다. CloudVault에서 로그인한 뒤 다시 가져와 주세요.");
        return connection;
    }

    /// <summary>The two sections <paramref name="names"/> speaks of, as an rclone.conf has them; null when one is missing.</summary>
    public static CloudVaultConnection? FromConfig(string text, CloudVaultConnection names)
    {
        var sections = ParseConfig(text);
        return sections.TryGetValue(names.DriveRemote, out var drive) && sections.TryGetValue(names.VaultRemote, out var vault)
            ? names with { Drive = drive, Vault = vault } : null;
    }

    public static string ReadSmall(string path)
    {
        if (new FileInfo(path).Length > 1_048_576) throw new InvalidDataException("설정 파일이 너무 큽니다.");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8);
        return reader.ReadToEnd();
    }

    public static Dictionary<string, Dictionary<string, string>> ParseConfig(string text)
    {
        var result = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        Dictionary<string, string>? current = null;
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] is '#' or ';') continue;
            if (line[0] == '[' && line[^1] == ']') { result[line[1..^1]] = current = new(StringComparer.Ordinal); continue; }
            int equals = line.IndexOf('=');
            if (current != null && equals > 0) current[line[..equals].Trim()] = line[(equals + 1)..].Trim();
        }
        return result;
    }

    /// <summary>An rclone.conf with these two sections only.</summary>
    public string ToConfig()
    {
        Validate();
        var text = new StringBuilder();
        foreach (var (name, section) in new[] { (DriveRemote, Drive), (VaultRemote, Vault) })
        {
            text.Append('[').Append(name).Append("]\n").Append("type = ").Append(section["type"]).Append('\n');
            foreach (var (key, value) in section.Where(p => p.Key != "type")) text.Append(key).Append(" = ").Append(value).Append('\n');
            text.Append('\n');
        }
        return text.ToString();
    }
}
