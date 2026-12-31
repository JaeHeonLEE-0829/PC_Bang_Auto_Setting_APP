using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;

namespace PCBangSetup.App.Services;

/// <summary>
/// Some PC rooms remove the Photos app, and a double-clicked picture of the vault then has nothing to open it. Only for such
/// types the dedicated Brave is entered, for the current user, until the cleanup. A type that has a program keeps it.
/// </summary>
public sealed class Viewers(string classes = @"Software\Classes", string explorer = @"Software\Microsoft\Windows\CurrentVersion")
{
    private const string Name = "PCBangSetup.View";
    /// <summary>What a browser shows by itself. It would download others, such as .mov, and leave a copy on the PC.</summary>
    public static readonly string[] Types = [".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp", ".mp4", ".webm", ".mp3", ".m4a", ".wav", ".ogg", ".pdf"];

    [DllImport("shlwapi.dll", CharSet = CharSet.Unicode)] private static extern int AssocQueryStringW(uint flags, uint what, string type, string? verb, StringBuilder text, ref uint length);
    [DllImport("shell32.dll")] private static extern void SHChangeNotify(int change, uint flags, IntPtr first, IntPtr second);

    /// <summary>The types Windows has no program for: neither a command nor an app, or only its own question which program to use.</summary>
    public static List<string> Missing() => Types.Where(type =>
        !IsProgram(Ask(1, type)) && Ask(18, type) is null or "{e44e9428-bdbc-4987-a099-40dc8fd255e7}").ToList();
    private static bool IsProgram(string? command) => command != null && !command.Contains(@"\OpenWith.exe", StringComparison.OrdinalIgnoreCase);
    private static string? Ask(uint what, string type)
    {
        uint length = 2048; var text = new StringBuilder((int)length);
        return AssocQueryStringW(0x40, what, type, null, text, ref length) == 0 ? text.ToString() : null;
    }

    public void Add(IEnumerable<string> types, string browser, IEnumerable<string> arguments)
    {
        using (var command = Registry.CurrentUser.CreateSubKey($@"{classes}\{Name}\shell\open\command"))
            // Chromium takes everything after this last switch as one file name.
            command.SetValue(null, $"\"{browser}\" {string.Join(" ", arguments.Select(a => "\"" + a + "\""))} --single-argument %1");
        foreach (var type in types)
        {
            using var key = Registry.CurrentUser.CreateSubKey(classes + "\\" + type);
            if (key.GetValue(null) is not string { Length: > 0 }) key.SetValue(null, Name);
        }
        Announce();
    }

    public void Remove()
    {
        foreach (var type in Types)
        {
            bool empty;
            using (var key = Registry.CurrentUser.OpenSubKey(classes + "\\" + type, true))
            {
                if (key == null) continue;
                if (key.GetValue(null) as string == Name) key.DeleteValue("", false);
                empty = key.ValueCount == 0 && key.SubKeyCount == 0;
            }
            if (empty) Registry.CurrentUser.DeleteSubKey(classes + "\\" + type, false);
        }
        Registry.CurrentUser.DeleteSubKeyTree(classes + "\\" + Name, false);
        // What Explorer noted when it used the entry.
        foreach (var type in Types)
            using (var programs = Registry.CurrentUser.OpenSubKey($@"{explorer}\Explorer\FileExts\{type}\OpenWithProgids", true)) programs?.DeleteValue(Name, false);
        using (var notes = Registry.CurrentUser.OpenSubKey(explorer + @"\ApplicationAssociationToasts", true))
            foreach (var note in notes?.GetValueNames().Where(n => n.StartsWith(Name + "_", StringComparison.Ordinal)).ToArray() ?? []) notes!.DeleteValue(note, false);
        Announce();
    }

    private static void Announce() => SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero);
}
