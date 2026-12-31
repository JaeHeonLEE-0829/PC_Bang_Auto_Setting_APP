using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

/// <summary>
/// Puts the newest release in the place of this exe, wherever that lies (usually a USB stick). The new exe is downloaded into
/// a folder beside it, checked, and started from there: it waits for this app to end, takes its place and opens it. So a
/// download or a copy that breaks off leaves the old exe as it was, and nothing is written to the PC itself.
/// </summary>
public sealed class AppUpdate(string executable, Version current, OfficialDownloads downloads)
{
    public const string ReplaceArgument = "--replace", UpdatedArgument = "--updated", FailedArgument = "--update-failed";
    private const string FolderName = "PCBangSetup.update";
    private string Home => Path.GetDirectoryName(executable)!;

    /// <summary>The update of the running app, or null for a build that is not the single published exe.</summary>
    public static AppUpdate? ForThisApp()
    {
        if (Environment.ProcessPath is not { } path || File.Exists(Path.ChangeExtension(path, ".deps.json"))) return null;
        var version = typeof(AppUpdate).Assembly.GetName().Version!;
        return new AppUpdate(path, new Version(version.Major, version.Minor, version.Build), new OfficialDownloads());
    }

    public async Task<Version?> NewerAsync(CancellationToken token) => await downloads.LatestAppVersionAsync(token) is { } latest && latest > current ? latest : null;

    /// <summary>Downloads that version and returns its exe, checked against GitHub's SHA-256 and its own version number.</summary>
    public async Task<string> DownloadAsync(Version wanted, Action<string> progress, CancellationToken token)
    {
        await PathSafety.DeleteTreeAsync(Home, FolderName);
        try
        {
            if (new DriveInfo(Path.GetPathRoot(executable)!).AvailableFreeSpace < 500L * 1024 * 1024) throw new SetupException("앱이 있는 드라이브에 500 MB 이상의 여유 공간이 필요합니다.");
            var file = await downloads.AppAsync(PathSafety.Child(Home, FolderName), progress, token);
            var info = FileVersionInfo.GetVersionInfo(file);
            if (new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart) != wanted) throw new SetupException("받은 파일의 버전이 릴리즈와 다릅니다.");
            // Under the name of the exe it replaces: Windows' libraries are unpacked into a folder of that name, which the app removes at its end.
            var named = PathSafety.Child(Path.GetDirectoryName(file)!, Path.GetFileName(executable));
            if (!named.Equals(file, StringComparison.OrdinalIgnoreCase)) File.Move(file, named, true);
            return named;
        }
        catch { RemoveRest(executable); throw; }
    }

    /// <summary>Starts the new exe, which waits for this process to end.</summary>
    public void Hand(string newExecutable)
    {
        using var process = Process.Start(new ProcessStartInfo(newExecutable, [ReplaceArgument, executable, Environment.ProcessId.ToString()]) { UseShellExecute = false, WorkingDirectory = Home })
            ?? throw new SetupException("새 버전을 시작하지 못했습니다.");
    }

    /// <summary>What the new exe does when it was started for this: it becomes the old one's file and opens it. False: the old one stayed and was opened.</summary>
    public static bool TakePlace(string self, string target, int oldProcess, Action<string, string> open, TimeSpan? limit = null)
    {
        var until = DateTime.UtcNow + (limit ?? TimeSpan.FromSeconds(40));
        WaitForEnd(oldProcess, until);
        while (true)
            try
            {
                // A copy, not the file itself: .NET reads the rest of a running single-file exe by its path, and ends in an error once that is gone.
                File.Copy(self, target + ".part", true); File.Move(target + ".part", target, true);
                open(target, UpdatedArgument);
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                if (DateTime.UtcNow < until) { Thread.Sleep(400); continue; }
                try { File.Delete(target + ".part"); } catch (Exception inner) when (inner is IOException or UnauthorizedAccessException) { }
                open(target, FailedArgument);
                return false;
            }
    }

    public static void Open(string target, string argument)
    {
        using var process = Process.Start(new ProcessStartInfo(target, [argument, Environment.ProcessId.ToString()]) { UseShellExecute = false, WorkingDirectory = Path.GetDirectoryName(target)! });
    }

    public static void WaitForEnd(int processId, DateTime until)
    {
        try { using var process = Process.GetProcessById(processId); process.WaitForExit((int)Math.Max(0, (until - DateTime.UtcNow).TotalMilliseconds)); }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception) { /* It has ended. */ }
    }

    /// <summary>The same for the new exe, whose file may still be held for a moment after it opened this one.</summary>
    public static async Task RemoveRestAsync(string executable)
    {
        try { await PathSafety.DeleteTreeAsync(Path.GetDirectoryName(executable)!, FolderName); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* The next start tries again. */ }
    }

    /// <summary>Deletes what an update left beside the exe, one that was broken off as well.</summary>
    public static void RemoveRest(string executable)
    {
        try { PathSafety.DeleteTree(Path.GetDirectoryName(executable)!, FolderName); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* The next start tries again. */ }
    }
}
