using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public sealed class AnyDeskState(JournalStore store, string? roamingOverride = null, Func<bool>? runningOverride = null)
{
    private sealed record SavedFile(string Relative, byte[] Bytes, DateTime LastWriteUtc);
    private sealed record Snapshot(bool Existed, List<SavedFile> Files, List<string> Directories);
    private string Roaming => roamingOverride ?? Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
    private string Config => PathSafety.Child(Roaming, "AnyDesk");
    public static bool IsRunning()
    {
        var processes = Process.GetProcessesByName("AnyDesk");
        try { return processes.Any(p => !p.HasExited); }
        finally { foreach (var p in processes) p.Dispose(); }
    }

    public void Capture(SessionJournal journal)
    {
        if (journal.AnyDeskSnapshotTaken) return;
        var files = new List<SavedFile>(); var directories = new List<string>(); long size = 0;
        bool existed = Directory.Exists(Config);
        if (existed)
        {
            void Walk(string directory)
            {
                foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
                {
                    var relative = Path.GetRelativePath(Config, entry);
                    var safe = PathSafety.Child(Config, relative);
                    if (Directory.Exists(safe)) { directories.Add(relative); Walk(safe); }
                    else
                    {
                        var info = new FileInfo(safe);
                        size += info.Length;
                        if (size > 32L * 1024 * 1024) throw new SetupException("기존 AnyDesk 설정이 커서 자동 백업을 중단했습니다. 기존 AnyDesk를 직접 실행한 뒤 다시 시도해 주세요.");
                        files.Add(new SavedFile(relative, File.ReadAllBytes(safe), info.LastWriteTimeUtc));
                    }
                }
            }
            Walk(Config);
        }
        var plain = JsonSerializer.SerializeToUtf8Bytes(new Snapshot(existed, files, directories));
        try
        {
            File.WriteAllBytes(Path.Combine(store.SessionPath(journal), "anydesk.snapshot"), WindowsSecurity.Protect(plain));
            journal.AnyDeskConfigWasAbsent = !existed;
            journal.AnyDeskConfigRecorded = true;
            journal.AnyDeskSnapshotTaken = true;
            store.Save(journal); // Snapshot must be durable before AnyDesk is launched.
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            foreach (var file in files) CryptographicOperations.ZeroMemory(file.Bytes);
        }
    }

    public void Restore(SessionJournal journal)
    {
        if (!journal.AnyDeskSnapshotTaken) return;
        if ((runningOverride ?? IsRunning)()) throw new SetupException("다른 AnyDesk가 실행 중입니다. 해당 프로그램을 닫고 정리를 다시 시도해 주세요.");
        var path = PathSafety.Child(store.SessionPath(journal), "anydesk.snapshot");
        byte[] plain = WindowsSecurity.Unprotect(File.ReadAllBytes(path));
        Snapshot? snapshot = null;
        try
        {
            snapshot = JsonSerializer.Deserialize<Snapshot>(plain) ?? throw new InvalidDataException();
            // Validate EVERY destination before removing the active config directory.
            foreach (var file in snapshot.Files) _ = PathSafety.Child(Config, file.Relative);
            foreach (var directory in snapshot.Directories) _ = PathSafety.Child(Config, directory);
            PathSafety.DeleteTree(Roaming, "AnyDesk");
            if (snapshot.Existed)
            {
                Directory.CreateDirectory(Config);
                foreach (var directory in snapshot.Directories) Directory.CreateDirectory(PathSafety.Child(Config, directory));
                foreach (var file in snapshot.Files)
                {
                    var target = PathSafety.Child(Config, file.Relative);
                    Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                    File.WriteAllBytes(target, file.Bytes);
                    File.SetLastWriteTimeUtc(target, file.LastWriteUtc);
                }
            }
            journal.AnyDeskSnapshotTaken = false;
            store.Save(journal);
            File.Delete(path);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(plain);
            if (snapshot != null) foreach (var file in snapshot.Files) CryptographicOperations.ZeroMemory(file.Bytes);
        }
    }
}
