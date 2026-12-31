using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Text;

namespace PCBangSetup.App.Services;

/// <summary>The icon that opens the dedicated browser again after its window was closed: any other Brave icon opens a browser without the logins.</summary>
public static class DesktopShortcut
{
    public const string Name = "내 Brave.lnk";

    [ComImport, Guid("00021401-0000-0000-C000-000000000046")] private class ShellLink;
    [ComImport, InterfaceType(ComInterfaceType.InterfaceIsIUnknown), Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int length, IntPtr data, uint flags);
        void GetIDList(out IntPtr list);
        void SetIDList(IntPtr list);
        void GetDescription([MarshalAs(UnmanagedType.LPWStr)] StringBuilder text, int length);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string text);
        void GetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] StringBuilder folder, int length);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string folder);
        void GetArguments([MarshalAs(UnmanagedType.LPWStr)] StringBuilder arguments, int length);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string arguments);
        void GetHotkey(out short key);
        void SetHotkey(short key);
        void GetShowCmd(out int show);
        void SetShowCmd(int show);
        void GetIconLocation([MarshalAs(UnmanagedType.LPWStr)] StringBuilder file, int length, out int index);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string file, int index);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string path, uint reserved);
        void Resolve(IntPtr window, uint flags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string file);
    }

    /// <summary>The path of the new icon, or null when a file of that name is there already: it is not ours to replace.</summary>
    public static string? Create(string desktop, string executable, IEnumerable<string> arguments)
    {
        var path = Path.Combine(desktop, Name);
        if (File.Exists(path)) return null;
        var link = new ShellLink();
        try
        {
            var shell = (IShellLinkW)link;
            shell.SetPath(executable); shell.SetWorkingDirectory(Path.GetDirectoryName(executable)!);
            shell.SetArguments(string.Join(' ', arguments.Select(a => a.Contains(' ') ? '"' + a + '"' : a)));
            shell.SetIconLocation(executable, 0); shell.SetDescription("피시방 세팅이 로그인해 둔 브라우저");
            ((IPersistFile)link).Save(path, true);
        }
        finally { Marshal.FinalReleaseComObject(link); }
        return path;
    }
}
