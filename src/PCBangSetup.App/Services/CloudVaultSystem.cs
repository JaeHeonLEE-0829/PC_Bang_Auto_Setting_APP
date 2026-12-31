using System.ComponentModel;
using System.Diagnostics;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

/// <summary>Where CloudVault and rclone keep their files for the current Windows user.</summary>
public sealed record CloudVaultPaths(string Local, string Roaming)
{
    public static CloudVaultPaths Current => new(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData));
    public string InstallFolder => Path.Combine(Local, "Programs", "CloudVault");
    public string Executable => Path.Combine(InstallFolder, "CloudVault.exe");
    public string Uninstaller => Path.Combine(InstallFolder, "Uninstall CloudVault.exe");
    public string Profile => Path.Combine(Roaming, "cloudvault");
    public string Settings => Path.Combine(Profile, "settings.json");
    /// <summary>CloudVault's note of its shared hidden list: "synced" once it was taken over on this PC.</summary>
    public string HiddenSync => Path.Combine(Profile, "hidden-sync.json");
    public string RcloneConfig => Path.Combine(Roaming, "rclone", "rclone.conf");
    /// <summary>The first place CloudVault looks for rclone in, so that it also finds it when started from the Start menu.</summary>
    public string Rclone => Path.Combine(Local, "Microsoft", "WinGet", "Links", "rclone.exe");
    public string Cache => Path.Combine(Local, "rclone");
}

/// <summary>What the CloudVault step does to Windows itself; tests put their own in its place.</summary>
public class CloudVaultSystem(CloudVaultPaths paths)
{
    private static readonly TimeSpan InstallerLimit = TimeSpan.FromMinutes(5);

    public virtual Version? InstalledVersion()
    {
        if (!File.Exists(paths.Executable)) return null;
        var info = FileVersionInfo.GetVersionInfo(paths.Executable);
        return new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
    }

    /// <summary>Whether CloudVault will find an rclone on this PC: the same places, in the same order.</summary>
    public virtual bool HasRclone() => File.Exists(paths.Rclone) || (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
        .Any(folder => { try { return Path.IsPathFullyQualified(folder) && File.Exists(Path.Combine(folder, "rclone.exe")); } catch (ArgumentException) { return false; } });

    public virtual async Task InstallAsync(string installer)
    {
        // Not stopped halfway by a cancelled setup: a half-written installation is worse than a finished one.
        using var process = ProcessTools.Start(installer, "/S");
        using var limit = new CancellationTokenSource(InstallerLimit);
        await process.WaitForExitAsync(limit.Token);
    }

    public virtual async Task UninstallAsync()
    {
        // Run from a copy: it ends every process whose program lies in the installation folder, and there it would end itself.
        var folder = Directory.CreateTempSubdirectory("pcbang-cloudvault-").FullName;
        try
        {
            var copy = Path.Combine(folder, "uninstall.exe"); File.Copy(paths.Uninstaller, copy);
            // NSIS: with _?= its end is the end of the work. It has to be the last argument, unquoted.
            using var process = Process.Start(new ProcessStartInfo(copy, "/S /currentuser _?=" + paths.InstallFolder) { UseShellExecute = false, WorkingDirectory = folder })
                ?? throw new SetupException("CloudVault 제거 프로그램을 시작하지 못했습니다.");
            using var limit = new CancellationTokenSource(InstallerLimit);
            await process.WaitForExitAsync(limit.Token);
            if (process.ExitCode != 0 || File.Exists(paths.Executable)) throw new SetupException("CloudVault 제거가 끝나지 않았습니다. ‘해제 및 정리’를 다시 눌러 주세요.");
        }
        finally { try { Directory.Delete(folder, true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { } }
    }

    /// <summary>
    /// Starts CloudVault with every preview off; one that runs already turns them off at once and shows itself. Started as
    /// administrator CloudVault starts itself anew with ordinary rights, which takes seconds: --lowered leaves that out where
    /// this start only passes the request on.
    /// </summary>
    public virtual void StartWithoutPreviews()
    {
        using var process = IsRunning() ? ProcessTools.Start(paths.Executable, "--previews-off", "--lowered") : ProcessTools.Start(paths.Executable, "--previews-off");
    }

    public virtual bool HasWinFsp() => WinFsp.Present;
    public virtual Task InstallWinFspAsync(string installer) => WinFsp.InstallAsync(installer);
    public virtual Task UninstallWinFspAsync() => WinFsp.UninstallAsync();
    /// <summary>CloudVault's usual X:, or another letter where a PC room uses that one itself.</summary>
    public virtual string? FreeDrive()
    {
        var used = DriveInfo.GetDrives().Select(d => char.ToUpperInvariant(d.Name[0])).ToHashSet();
        return "XWVUTSRQYZPON".Where(c => !used.Contains(c)).Select(c => c + ":").FirstOrDefault();
    }
    public virtual bool DriveReady(string drive) => Directory.Exists(drive + "\\");
    public virtual bool ExplorerThumbnailsShown { get => ExplorerThumbnails.Shown; set => ExplorerThumbnails.Shown = value; }
    public virtual DriveTraces Traces => DriveTraces.Current;
    public virtual List<string> TypesWithoutProgram() => Services.Viewers.Missing();
    public virtual Viewers Viewers { get; } = new();
    /// <summary>The name of the installed app, and the one its first start sends notifications under.</summary>
    public virtual void ForgetNotifications() => ProgramTraces.ForgetNotifications("local.cloudvault", "electron.app.CloudVault");

    public virtual bool IsRunning() { var found = Running(); foreach (var process in found) process.Dispose(); return found.Count > 0; }

    // CloudVault may run an rclone or ffmpeg that the PC already had, from another place.
    private bool Own(string image) => image.StartsWith(paths.InstallFolder + "\\", StringComparison.OrdinalIgnoreCase) ||
        Path.GetFileName(image).ToLowerInvariant() is "rclone.exe" or "ffmpeg.exe";

    /// <summary>
    /// Ends CloudVault with what it runs for itself (rclone), not with what the user opened from it. Closing its window would
    /// only put it in the tray.
    /// </summary>
    public virtual async Task StopAsync()
    {
        for (int pass = 0; pass < 5; pass++)
        {
            var found = Running();
            if (found.Count == 0) return;
            foreach (var process in found)
                using (process)
                    try
                    {
                        ProcessTools.KillWithOwn(process, Own);
                        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                        await process.WaitForExitAsync(limit.Token);
                    }
                    catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or AggregateException or OperationCanceledException) { }
            await Task.Delay(300);
        }
        if (IsRunning()) throw new SetupException("CloudVault를 종료하지 못했습니다. 트레이의 CloudVault를 종료한 뒤 다시 시도해 주세요.");
    }

    private List<Process> Running()
    {
        var result = new List<Process>();
        foreach (var (name, image) in new[] { ("CloudVault", paths.Executable), ("rclone", paths.Rclone) })
            foreach (var process in Process.GetProcessesByName(name))
                try
                {
                    if (ProcessTools.ExecutablePath(process).Equals(image, StringComparison.OrdinalIgnoreCase)) result.Add(process); else process.Dispose();
                }
                catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { process.Dispose(); }
        return result;
    }
}
