using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

/// <summary>WinFsp, the driver behind a drive letter of rclone. Without one CloudVault can list, send and fetch files but not open them.</summary>
public static class WinFsp
{
    private const string Uninstall = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall";
    /// <summary>
    /// Explorer, games and the PC room's own programs load a file of WinFsp as soon as they look at the network drives. Without
    /// the last word Windows Installer closes every one of them, unasked, to replace or remove that file.
    /// </summary>
    public const string Quietly = " /qn /norestart MSIRESTARTMANAGERCONTROL=Disable";
    /// <summary>The file CloudVault itself looks for.</summary>
    public static bool Present => File.Exists(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "WinFsp", "bin", "winfsp-x64.dll"));

    public static async Task InstallAsync(string installer)
    {
        // Held open from the check of its signature to the end, so that nobody can put another file in its place.
        using var hold = new FileStream(installer, FileMode.Open, FileAccess.Read, FileShare.Read);
        WindowsSecurity.VerifyPublisher(installer, "NAVIMATICS LLC");
        await RunAsync("/i \"" + installer + "\"" + Quietly);
        if (!Present) throw new SetupException("WinFsp 설치를 확인하지 못했습니다.");
    }

    public static async Task UninstallAsync()
    {
        if (Product() is { } product) await RunAsync("/x " + product + Quietly);
        if (Present) throw new SetupException("WinFsp 제거가 끝나지 않았습니다. ‘해제 및 정리’를 다시 눌러 주세요.");
    }

    private static string? Product()
    {
        foreach (var view in new[] { RegistryView.Registry32, RegistryView.Registry64 })
        {
            using var machine = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, view);
            using var programs = machine.OpenSubKey(Uninstall);
            foreach (var name in programs?.GetSubKeyNames() ?? [])
            {
                if (!Regex.IsMatch(name, @"^\{[0-9A-Fa-f-]{36}\}$")) continue;
                using var program = programs!.OpenSubKey(name);
                if (program != null && (program.GetValue("DisplayName") as string)?.StartsWith("WinFsp", StringComparison.Ordinal) == true &&
                    (program.GetValue("Publisher") as string)?.StartsWith("Navimatics", StringComparison.OrdinalIgnoreCase) == true) return name;
            }
        }
        return null;
    }

    /// <summary>Windows Installer with administrator rights: Windows asks the user where the app itself has none.</summary>
    private static async Task RunAsync(string arguments)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "msiexec.exe"), arguments) { UseShellExecute = true, Verb = "runas", WorkingDirectory = Environment.SystemDirectory };
        Process? started;
        try { started = await Task.Run(() => Process.Start(info)); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { throw new SetupException("Windows의 관리자 승인이 없어 WinFsp를 바꾸지 않았습니다."); }
        catch (Win32Exception) { throw new SetupException("Windows 설치 프로그램을 시작하지 못했습니다. 매장 정책을 확인해 주세요."); }
        using var process = started ?? throw new SetupException("Windows 설치 프로그램을 시작하지 못했습니다. 매장 정책을 확인해 주세요.");
        using var limit = new CancellationTokenSource(TimeSpan.FromMinutes(4));
        await process.WaitForExitAsync(limit.Token);
        if (process.ExitCode is not (0 or 3010)) throw new SetupException($"Windows 설치 프로그램이 WinFsp를 처리하지 못했습니다(오류 {process.ExitCode}).");
    }
}

/// <summary>Whether Explorer draws thumbnails. While the vault is a drive it would show and store pictures of its files.</summary>
public static class ExplorerThumbnails
{
    // SHELLSTATE: a word of flags, six numbers, a second word of flags with fIconsOnly as its fifth.
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct ShellState { public uint First; public uint A, B; public int C, D; public uint E, F; public uint Second; }
    [DllImport("shell32.dll")] private static extern void SHGetSetSettings(ref ShellState state, uint mask, [MarshalAs(UnmanagedType.Bool)] bool set);
    private const uint IconsOnlyMask = 0x01000000, IconsOnly = 0x10;

    public static bool Shown
    {
        get { var state = new ShellState(); SHGetSetSettings(ref state, IconsOnlyMask, false); return (state.Second & IconsOnly) == 0; }
        set { var state = new ShellState { Second = value ? 0 : IconsOnly }; SHGetSetSettings(ref state, IconsOnlyMask, true); }
    }
}

/// <summary>
/// What Windows notes about files opened from the vault's drive: the names under "recent files" and in the menus of the
/// taskbar. A menu that was there before is put back as it was; one made since is deleted.
/// </summary>
public sealed class DriveTraces(string recent, string recentDocuments)
{
    public static DriveTraces Current => new(Environment.GetFolderPath(Environment.SpecialFolder.Recent), @"Software\Microsoft\Windows\CurrentVersion\Explorer\RecentDocs");
    private const string Menus = "AutomaticDestinations";

    /// <summary>Keeps the menus that are there now. They are the PC's own and stay in the session folder.</summary>
    public void Keep(string backup)
    {
        var folder = Path.Combine(recent, Menus);
        if (!Directory.Exists(folder) || Directory.Exists(backup)) return;
        Directory.CreateDirectory(backup);
        foreach (var file in Directory.EnumerateFiles(folder, "*.automaticDestinations-ms").Where(f => new FileInfo(f).Length < 8 * 1024 * 1024))
            try { File.WriteAllBytes(Path.Combine(backup, Path.GetFileName(file)), Read(file)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    public void Forget(string drive, string backup, DateTime sinceUtc)
    {
        string root = drive.TrimEnd('\\') + "\\";
        var links = new List<string>();
        if (Directory.Exists(recent))
            foreach (var link in Directory.EnumerateFiles(recent, "*.lnk").ToArray())
                try
                {
                    var info = new FileInfo(link);
                    if (info.LastWriteTimeUtc < sinceUtc || info.Length > 1024 * 1024 || !ProgramTraces.Mentions(Read(link), [root], ansi: true)) continue;
                    File.Delete(link); links.Add(Path.GetFileName(link));
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        if (links.Count > 0) ForgetDocuments(links);
        var folder = Path.Combine(recent, Menus);
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder, "*.automaticDestinations-ms").ToArray())
            try
            {
                if (new FileInfo(file) is { } info && (info.LastWriteTimeUtc < sinceUtc || info.Length > 8 * 1024 * 1024) || !ProgramTraces.Mentions(Read(file), [root])) continue;
                var before = Path.Combine(backup, Path.GetFileName(file));
                // One from before that could not be kept is left alone: it is the PC's.
                if (File.Exists(before)) File.WriteAllBytes(file, File.ReadAllBytes(before));
                else if (File.GetCreationTimeUtc(file) >= sinceUtc) File.Delete(file);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Explorer is writing it. */ }
    }

    /// <summary>The registry's list of the same recent files: numbered entries and their order.</summary>
    private void ForgetDocuments(IReadOnlyCollection<string> links)
    {
        using var documents = Registry.CurrentUser.OpenSubKey(recentDocuments, true);
        if (documents == null) return;
        foreach (var kind in documents.GetSubKeyNames()) { using var key = documents.OpenSubKey(kind, true); if (key != null) Clear(key); }
        Clear(documents);
        void Clear(RegistryKey key)
        {
            var gone = key.GetValueNames().Where(n => uint.TryParse(n, out _) && key.GetValue(n) is byte[] value && ProgramTraces.Mentions(value, links)).ToArray();
            if (gone.Length == 0) return;
            if (key.GetValue("MRUListEx") is byte[] order && order.Length % 4 == 0)
            {
                var numbers = gone.Select(uint.Parse).ToHashSet();
                key.SetValue("MRUListEx", order.Chunk(4).Where(n => !numbers.Contains(BitConverter.ToUInt32(n))).SelectMany(n => n).ToArray(), RegistryValueKind.Binary);
            }
            foreach (var name in gone) key.DeleteValue(name, false);
        }
    }

    private static byte[] Read(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var bytes = new byte[stream.Length]; stream.ReadExactly(bytes); return bytes;
    }
}
