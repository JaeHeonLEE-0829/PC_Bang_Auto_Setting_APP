using System.IO;
using System.Text;
using Microsoft.Win32;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

/// <summary>What Windows notes about a program that ran: its taskbar menu (with the pages it opened last) and its picture in the search.</summary>
public static class ProgramTraces
{
    /// <summary>Deletes the taskbar menus made since then that lead into one of these folders.</summary>
    public static void ForgetTaskbarMenus(string recent, IReadOnlyCollection<string> folders, DateTime sinceUtc)
    {
        foreach (var kind in new[] { "CustomDestinations", "AutomaticDestinations" })
        {
            var folder = Path.Combine(recent, kind);
            if (!Directory.Exists(folder)) continue;
            foreach (var file in Directory.EnumerateFiles(folder, "*Destinations-ms").ToArray())
                try
                {
                    var info = new FileInfo(file);
                    if (info.CreationTimeUtc < sinceUtc || info.Length > 8 * 1024 * 1024 || !Mentions(File.ReadAllBytes(file), folders)) continue;
                    File.Delete(file);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* Explorer is writing it; the paths in it lead nowhere. */ }
        }
    }

    internal static bool Mentions(byte[] bytes, IReadOnlyCollection<string> folders, bool ansi = false)
    {
        if (ansi && Encoding.Latin1.GetString(bytes) is var plain && folders.Any(f => plain.Contains(f, StringComparison.OrdinalIgnoreCase))) return true;
        // The texts lie at even and at odd places of the file.
        string even = Encoding.Unicode.GetString(bytes), odd = bytes.Length == 0 ? "" : Encoding.Unicode.GetString(bytes, 1, bytes.Length - 1);
        return folders.Any(f => even.Contains(f, StringComparison.OrdinalIgnoreCase) || odd.Contains(f, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>Deletes what Windows keeps of a program's notifications, by the name it sent them under.</summary>
    public static void ForgetNotifications(params string[] programs)
    {
        foreach (var kind in new[] { @"Notifications\Settings", @"PushNotifications\Backup" })
            foreach (var program in programs)
                Registry.CurrentUser.DeleteSubKeyTree(@"Software\Microsoft\Windows\CurrentVersion\" + kind + "\\" + program, false);
    }

    /// <summary>Deletes the pictures the Windows 10 search keeps of a program that is gone. A name may end in *.</summary>
    public static void ForgetSearchIcon(string localAppData, string program)
    {
        var packages = Path.Combine(localAppData, "Packages");
        if (!Directory.Exists(packages)) return;
        foreach (var search in Directory.EnumerateDirectories(packages, "Microsoft.Windows.Search_*"))
        {
            var cache = Path.Combine(search, "LocalState", "AppIconCache");
            if (!Directory.Exists(cache)) continue;
            foreach (var icon in Directory.EnumerateDirectories(cache).SelectMany(size => Directory.EnumerateFiles(size, program)).ToArray())
                try { File.Delete(icon); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
    }

    public const string BraveKey = @"Software\BraveSoftware";
    public static void ForgetBraveRegistry() => Registry.CurrentUser.DeleteSubKeyTree(BraveKey, false);
}

/// <summary>What AnyDesk creates outside its settings folder: empty folders for recordings, and the file and note of its Chrome offer.</summary>
public sealed class AnyDeskTraces(string videos, string temp, string offerKey)
{
    public static AnyDeskTraces Current => new(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), Path.GetTempPath(), @"Software\Google\No Chrome Offer Until");
    private string Recordings => Path.Combine(videos, "AnyDesk");
    private string OfferFile => Path.Combine(temp, "gcapi.dll");

    /// <summary>Which of them are not there: asked before AnyDesk starts, so that nothing of the PC's own is removed later.</summary>
    public List<string> Absent()
    {
        var absent = new List<string>();
        if (videos.Length > 0 && !Directory.Exists(Recordings)) absent.Add("recordings");
        if (!File.Exists(OfferFile)) absent.Add("offer-file");
        using var key = Registry.CurrentUser.OpenSubKey(offerKey);
        if (key == null) absent.Add("offer-note");
        return absent;
    }

    /// <summary>Removes them. A recording the user made stays, with its folder.</summary>
    public void Remove(IReadOnlyCollection<string> added)
    {
        if (added.Contains("recordings") && videos.Length > 0 && Directory.Exists(PathSafety.Child(videos, "AnyDesk")) &&
            !Directory.EnumerateFiles(Recordings, "*", SearchOption.AllDirectories).Any()) PathSafety.DeleteTree(videos, "AnyDesk");
        if (added.Contains("offer-file") && File.Exists(OfferFile)) File.Delete(OfferFile);
        if (added.Contains("offer-note")) Registry.CurrentUser.DeleteSubKeyTree(offerKey, false);
    }
}
