using System.Runtime.InteropServices;

namespace PCBangSetup.App.Services;

/// <summary>How long nobody has touched the keyboard or the mouse. Windows only tells the time, not what was pressed.</summary>
public static class UserPresence
{
    [StructLayout(LayoutKind.Sequential)] private struct LastInput { public uint Size, Tick; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool GetLastInputInfo(ref LastInput info);

    public static TimeSpan Idle()
    {
        var last = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref last) ? TimeSpan.FromMilliseconds(unchecked((uint)Environment.TickCount - last.Tick)) : TimeSpan.Zero;
    }
}
