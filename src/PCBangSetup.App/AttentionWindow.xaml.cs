using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;

namespace PCBangSetup.App;

/// <summary>
/// Says that a step waits for the user, above every other window and without taking the keyboard. It is the app's own window:
/// a Windows notification would leave a record on the PC.
/// </summary>
public partial class AttentionWindow : Window
{
    private readonly Action open;

    public AttentionWindow(Action open)
    {
        InitializeComponent(); this.open = open;
        SizeChanged += (_, _) => Place();
    }

    public void Tell(string heading, string message) { HeadingText.Text = heading; MessageText.Text = message; }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        // Not activated by a click either, and not in Alt+Tab.
        SetWindowLongPtr(handle, -20, GetWindowLongPtr(handle, -20) | 0x08000000 | 0x00000080);
        Place();
    }

    private void Place()
    {
        var area = SystemParameters.WorkArea;
        Left = Math.Max(area.Left, area.Right - ActualWidth - 14);
        Top = Math.Max(area.Top, area.Bottom - ActualHeight - 14);
    }

    private void Dismiss(object sender, RoutedEventArgs e) => Hide();
    private void Open(object sender, RoutedEventArgs e) { Hide(); open(); }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint window, int index, nint value);

    [StructLayout(LayoutKind.Sequential)] private struct FlashInfo { public uint Size; public nint Window; public uint Flags, Count, Timeout; }
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool FlashWindowEx(ref FlashInfo info);
    /// <summary>Flashes a window's taskbar button until the window is opened, or stops it.</summary>
    public static void Flash(Window window, bool on)
    {
        var info = new FlashInfo { Size = (uint)Marshal.SizeOf<FlashInfo>(), Window = new WindowInteropHelper(window).Handle, Flags = on ? 15u : 0u, Count = on ? uint.MaxValue : 0 };
        if (info.Window != 0) FlashWindowEx(ref info);
    }
}
