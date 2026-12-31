using System.Security.Cryptography;
using System.Text.Json;

namespace PCBangSetup.Core;

/// <param name="beforeRecord">Called before a record is written: the key that signs it has to be on this PC first.</param>
public sealed class JournalStore(string root, byte[] authenticationKey, Action? beforeRecord = null)
{
    private sealed record SignedJournal(string Payload, string Mac);
    public string Root { get; } = Path.GetFullPath(root);
    public string SessionPath(SessionJournal journal)
    {
        if (!Guid.TryParseExact(journal.Id, "N", out _)) throw new InvalidDataException("세션 식별자가 올바르지 않습니다.");
        return PathSafety.Child(Root, journal.Id);
    }

    public void Save(SessionJournal journal)
    {
        // A login that waits for the user goes on beside CloudVault, and both write here. Collections change under the same lock.
        lock (journal)
        {
            var folder = SessionPath(journal);
            beforeRecord?.Invoke();
            Directory.CreateDirectory(folder);
            byte[] payload = JsonSerializer.SerializeToUtf8Bytes(journal);
            byte[] mac = HMACSHA256.HashData(authenticationKey, payload);
            var file = Path.Combine(folder, "journal.json");
            var temp = file + ".tmp";
            File.WriteAllBytes(temp, JsonSerializer.SerializeToUtf8Bytes(new SignedJournal(Convert.ToBase64String(payload), Convert.ToBase64String(mac))));
            File.Move(temp, file, true);
        }
    }

    public SessionJournal Load(string id)
    {
        var path = Path.Combine(SessionPath(new SessionJournal { Id = id }), "journal.json");
        if (new FileInfo(path).Length > 1_048_576) throw new InvalidDataException("변경 기록이 너무 큽니다.");
        try
        {
            var signed = JsonSerializer.Deserialize<SignedJournal>(File.ReadAllBytes(path)) ?? throw new InvalidDataException();
            var payload = Convert.FromBase64String(signed.Payload);
            var mac = Convert.FromBase64String(signed.Mac);
            if (!CryptographicOperations.FixedTimeEquals(mac, HMACSHA256.HashData(authenticationKey, payload))) throw new InvalidDataException();
            var journal = JsonSerializer.Deserialize<SessionJournal>(payload) ?? throw new InvalidDataException();
            if (journal.Version != 1 || journal.Id != id) throw new InvalidDataException();
            return journal;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or InvalidDataException or NullReferenceException)
        { throw new InvalidDataException("변경 기록을 검증할 수 없어 자동 정리를 중단했습니다."); }
    }

    /// <summary>
    /// Deletes the records of cleaned-up sessions. False when a session is still open or a record can not be read: everything
    /// stays then, because the key and the records are what a later cleanup needs.
    /// </summary>
    public bool Forget()
    {
        var (open, invalid) = Recover();
        if (open.Count > 0 || invalid > 0) return false;
        if (!Directory.Exists(Root)) return true;
        foreach (var folder in Directory.EnumerateDirectories(Root).Select(d => Path.GetFileName(d)!).Where(name => Guid.TryParseExact(name, "N", out _)).ToArray())
            PathSafety.DeleteTree(Root, folder);
        if (!Directory.EnumerateFileSystemEntries(Root).Any()) Directory.Delete(Root);
        return true;
    }

    public (List<SessionJournal> Sessions, int Invalid) Recover()
    {
        var sessions = new List<SessionJournal>(); int invalid = 0;
        if (!Directory.Exists(Root)) return (sessions, 0);
        foreach (var dir in Directory.EnumerateDirectories(Root))
        {
            if (!Guid.TryParseExact(Path.GetFileName(dir), "N", out _)) continue;
            try { var j = Load(Path.GetFileName(dir)); if (!j.Cleaned) sessions.Add(j); }
            catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException) { invalid++; }
        }
        return (sessions.OrderBy(s => s.CreatedUtc).ToList(), invalid);
    }
}
