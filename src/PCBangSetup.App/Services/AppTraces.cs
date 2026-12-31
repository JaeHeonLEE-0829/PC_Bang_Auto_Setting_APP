using System.ComponentModel;
using System.Diagnostics;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

/// <summary>What this app itself puts on a PC: the records of a cleanup, their key, and the unpacked parts of the single-file exe.</summary>
public static class AppTraces
{
    /// <summary>Deletes the records and their key. False, and nothing deleted, while a session is still to be cleaned up.</summary>
    public static bool ForgetRecords(string dataRoot, JournalStore store)
    {
        if (!store.Forget()) return false;
        WindowsSecurity.ForgetJournalKey(dataRoot);
        return true;
    }

    /// <summary>
    /// The folder below %TEMP%\.net this exe unpacked its Windows libraries to, or null: found by the libraries in use, so that
    /// no other program's folder is ever taken for it.
    /// </summary>
    public static string? UnpackedFolder(IEnumerable<string> loadedModules, string temp)
    {
        var parent = Path.GetFullPath(Path.Combine(temp, ".net")) + Path.DirectorySeparatorChar;
        foreach (var module in loadedModules)
        {
            var full = Path.GetFullPath(module);
            // <temp>\.net\<app>\<build>\<library>.dll
            if (!full.StartsWith(parent, StringComparison.OrdinalIgnoreCase)) continue;
            var parts = full[parent.Length..].Split(Path.DirectorySeparatorChar);
            if (parts.Length == 3) return Path.Combine(parent, parts[0]);
        }
        return null;
    }

    /// <summary>
    /// Has that folder deleted after this process ended, which is when Windows lets go of the libraries. The folder is renamed
    /// first: that fails as long as anybody uses a file in it, so an app opened again meanwhile keeps its own.
    /// </summary>
    public static void RemoveUnpackedAfterExit()
    {
        try
        {
            using var self = Process.GetCurrentProcess();
            var modules = self.Modules.Cast<ProcessModule>().Select(m => m.FileName).Where(n => !string.IsNullOrEmpty(n)).ToArray();
            if (UnpackedFolder(modules!, Path.GetTempPath()) is not { } folder) return;
            RemoveAfterRelease(folder);
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException or IOException or ArgumentException or UnauthorizedAccessException) { /* Only Microsoft's libraries stay. */ }
    }

    public static Process? RemoveAfterRelease(string folder)
    {
        var info = new ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
        {
            UseShellExecute = false, CreateNoWindow = true, WorkingDirectory = Environment.SystemDirectory,
            Arguments = "/d /q /c \"for /l %i in (1,1,30) do @(ren \"%PCBANG_UNPACKED%\" \"%PCBANG_GONE%\" 2>nul && (rd /s /q \"%PCBANG_PARENT%\\%PCBANG_GONE%\" & rd \"%PCBANG_PARENT%\" 2>nul & exit)) || ping -n 2 127.0.0.1 >nul\""
        };
        info.Environment["PCBANG_UNPACKED"] = folder;
        info.Environment["PCBANG_PARENT"] = Path.GetDirectoryName(folder)!;
        info.Environment["PCBANG_GONE"] = Path.GetFileName(folder) + "." + Environment.ProcessId + ".gone";
        return Process.Start(info);
    }
}
