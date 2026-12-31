using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace PCBangSetup.Core;

/// <summary>
/// The key of an opened vault, so that the app can save a small change without asking for the password again. It never leaves
/// the memory and is cleared when the vault is locked.
/// </summary>
public sealed class VaultKey : IDisposable
{
    private readonly byte[] key;
    private bool cleared;
    internal VaultKey(byte[] salt, int iterations, byte[] key) { Salt = salt; Iterations = iterations; this.key = key; }
    internal byte[] Salt { get; }
    internal int Iterations { get; }
    // A cleared key is all zeros: nothing may be encrypted with it.
    internal byte[] Key => cleared ? throw new ObjectDisposedException(nameof(VaultKey)) : key;
    public void Dispose() { cleared = true; CryptographicOperations.ZeroMemory(key); }
    public override string ToString() => "[보관함 열쇠]";
}

public sealed class VaultService
{
    private const int Iterations = 600_000;
    private const int MaxBytes = 1_048_576;
    private sealed record Envelope(int Version, string Kdf, int Iterations, string Salt, string Nonce, string Tag, string Ciphertext);

    public byte[] Encrypt(VaultData data, string password)
    {
        using var key = NewKey(data, password);
        return Encrypt(data, key);
    }

    /// <summary>A key for a new vault file, made from its password.</summary>
    public VaultKey NewKey(VaultData data, string password)
    {
        if (password.Length < 10 || password.Length > 1024)
            throw new ArgumentException("보관함 암호는 10~1,024자로 입력해 주세요.");
        Validate(data);
        byte[] salt = RandomNumberGenerator.GetBytes(16);
        return new VaultKey(salt, Iterations, Rfc2898DeriveBytes.Pbkdf2(password, salt, Iterations, HashAlgorithmName.SHA256, 32));
    }

    /// <summary>Encrypts with the key of the opened vault: the password stays the same, and every file gets its own nonce.</summary>
    public byte[] Encrypt(VaultData data, VaultKey key)
    {
        Validate(data);
        byte[] nonce = RandomNumberGenerator.GetBytes(12), plain = JsonSerializer.SerializeToUtf8Bytes(data), cipher = new byte[plain.Length], tag = new byte[16];
        try
        {
            using var aes = new AesGcm(key.Key, 16);
            aes.Encrypt(nonce, plain, cipher, tag, Aad(key.Iterations));
            return JsonSerializer.SerializeToUtf8Bytes(new Envelope(1, "PBKDF2-SHA256", key.Iterations,
                Convert.ToBase64String(key.Salt), Convert.ToBase64String(nonce), Convert.ToBase64String(tag), Convert.ToBase64String(cipher)));
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public VaultData Decrypt(ReadOnlySpan<byte> bytes, string password)
    {
        var (data, key) = Open(bytes, password);
        key.Dispose(); return data;
    }

    /// <summary>Decrypts a vault and hands over its key as well. The caller clears it.</summary>
    public (VaultData Data, VaultKey Key) Open(ReadOnlySpan<byte> bytes, string password)
    {
        if (bytes.Length > MaxBytes || password.Length > 1024) throw new InvalidDataException("보관함 크기가 올바르지 않습니다.");
        byte[]? key = null, plain = null;
        try
        {
            var envelope = JsonSerializer.Deserialize<Envelope>(bytes) ?? throw new InvalidDataException();
            if (envelope.Version != 1 || envelope.Kdf != "PBKDF2-SHA256" || envelope.Iterations is < Iterations or > 2_000_000)
                throw new InvalidDataException();
            var salt = Convert.FromBase64String(envelope.Salt);
            var nonce = Convert.FromBase64String(envelope.Nonce);
            var tag = Convert.FromBase64String(envelope.Tag);
            var cipher = Convert.FromBase64String(envelope.Ciphertext);
            if (salt.Length != 16 || nonce.Length != 12 || tag.Length != 16 || cipher.Length is < 2 or > MaxBytes)
                throw new InvalidDataException();
            plain = new byte[cipher.Length];
            key = Rfc2898DeriveBytes.Pbkdf2(password, salt, envelope.Iterations, HashAlgorithmName.SHA256, 32);
            using var aes = new AesGcm(key, 16);
            aes.Decrypt(nonce, cipher, tag, plain, Aad(envelope.Iterations));
            var data = JsonSerializer.Deserialize<VaultData>(plain) ?? throw new InvalidDataException();
            Validate(data);
            var opened = new VaultKey(salt, envelope.Iterations, key); key = null;
            return (data, opened);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or CryptographicException or InvalidDataException or ArgumentException or NullReferenceException)
        { throw new InvalidDataException("암호가 다르거나 보관함이 손상되었습니다."); }
        finally
        {
            if (key != null) CryptographicOperations.ZeroMemory(key);
            if (plain != null) CryptographicOperations.ZeroMemory(plain);
        }
    }

    public async Task<VaultData> ReadAsync(string path, string password)
    {
        if (new FileInfo(path).Length > MaxBytes) throw new InvalidDataException("보관함 파일이 너무 큽니다.");
        return Decrypt(await File.ReadAllBytesAsync(path), password);
    }

    public static async Task WriteAtomicAsync(string path, byte[] encrypted)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try { await File.WriteAllBytesAsync(temp, encrypted); File.Move(temp, path, true); }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }

    private static byte[] Aad(int iterations) => Encoding.UTF8.GetBytes($"PCBangSetup|1|PBKDF2-SHA256|{iterations}|AES-256-GCM");
    private static void Validate(VaultData data)
    {
        if (data.Name is null || data.Name.Length > 100 || data.Naver is null || data.Google is null) throw new InvalidDataException();
        _ = AnyDeskTarget.Normalize(data.AnyDeskAddress);
        AnyDeskTarget.ValidatePassword(data.AnyDeskPassword);
        if (data.AnyDeskSettingsRevision is null || (data.AnyDeskSettingsRevision.Length != 0 && !Guid.TryParseExact(data.AnyDeskSettingsRevision, "N", out _)))
            throw new InvalidDataException("AnyDesk 설정 변경 기록이 올바르지 않습니다.");
        data.CloudVault?.Validate();
        foreach (var c in new[] { data.Naver, data.Google })
            if (c.UserName is null || c.Password is null || c.UserName.Length > 320 || c.Password.Length > 4096 ||
                c.UserName.Any(char.IsControl) || c.Password.Any(char.IsControl) ||
                (string.IsNullOrWhiteSpace(c.UserName) != string.IsNullOrEmpty(c.Password)))
                throw new InvalidDataException("계정의 아이디와 비밀번호를 함께 입력해 주세요.");
    }
}
