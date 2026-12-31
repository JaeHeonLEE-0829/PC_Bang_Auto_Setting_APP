namespace PCBangSetup.Core;

public static class PathSafety
{
    public static string Child(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative)) throw new IOException("작업 경로가 올바르지 않습니다.");
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var full = Path.GetFullPath(Path.Combine(fullRoot, relative));
        if (!full.StartsWith(fullRoot, StringComparison.OrdinalIgnoreCase)) throw new IOException("작업 폴더 밖에는 접근할 수 없습니다.");
        RejectLinks(fullRoot.TrimEnd(Path.DirectorySeparatorChar));
        var current = Path.GetPathRoot(full)!;
        foreach (var part in full[current.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            RejectLinks(current);
        }
        return full;
    }

    public static void DeleteTree(string root, string relative)
    {
        var target = Child(root, relative);
        if (!Directory.Exists(target)) return;
        // Inspect the entire tree before deleting anything. Never follow junctions/symlinks.
        Inspect(target);
        Directory.Delete(target, true);
    }

    /// <summary>The same with patience: a process that has just ended may hold its files for a moment.</summary>
    public static async Task DeleteTreeAsync(string root, string relative)
    {
        for (int attempt = 0; ; attempt++)
            try { DeleteTree(root, relative); return; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && attempt < 8) { await Task.Delay(400); }
    }

    private static void Inspect(string directory)
    {
        RejectLinks(directory);
        foreach (var entry in Directory.EnumerateFileSystemEntries(directory))
        {
            RejectLinks(entry);
            if (Directory.Exists(entry)) Inspect(entry);
        }
    }

    private static void RejectLinks(string path)
    {
        if ((File.Exists(path) || Directory.Exists(path)) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("연결된 폴더는 자동 정리하지 않습니다. 실제 경로를 확인해 주세요.");
    }
}
