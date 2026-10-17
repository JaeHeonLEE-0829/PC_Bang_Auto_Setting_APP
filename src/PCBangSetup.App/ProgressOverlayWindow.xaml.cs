using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using PCBangSetup.Core;

namespace PCBangSetup.App;

/// <summary>A passive standalone window; minimising the main window does not hide it.</summary>
public partial class ProgressOverlayWindow : Window
{
    public ProgressOverlayWindow()
    {
        InitializeComponent();
        PositionInWorkArea();
        SystemParameters.StaticPropertyChanged += WorkAreaChanged;
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        // Only this app's own HWND is changed. No global hooks, game handles or input synthesis.
        var handle = new WindowInteropHelper(this).Handle;
        Marshal.SetLastPInvokeError(0);
        nint style = GetWindowLongPtr(handle, -20);
        int readError = Marshal.GetLastPInvokeError();
        if (style == 0 && readError != 0) throw new Win32Exception(readError);
        Marshal.SetLastPInvokeError(0);
        nint previous = SetWindowLongPtr(handle, -20, style | 0x08000000 | 0x00000020 | 0x00000080);
        int error = Marshal.GetLastPInvokeError();
        if (previous == 0 && error != 0) throw new Win32Exception(error);
    }

    public void Update(SetupProgressSnapshot snapshot)
    {
        HeadingText.Text = snapshot.Heading;
        DetailText.Text = snapshot.Detail;
        PercentText.Text = snapshot.PercentText;
        CountText.Text = snapshot.CountText;
        Gauge.IsIndeterminate = snapshot.IsIndeterminate;
        Gauge.Value = snapshot.Percent;
        Gauge.Foreground = PercentText.Foreground = Accent(snapshot.Tone);
    }

    public static Brush Accent(ProgressTone tone) => (Brush)new BrushConverter().ConvertFromString(tone switch
    {
        ProgressTone.Waiting => "#EAB45E", ProgressTone.Error => "#ED9292",
        ProgressTone.Neutral => "#A6B6CA", _ => "#7CE1CB"
    })!;

    private void WorkAreaChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SystemParameters.WorkArea)) Dispatcher.Invoke(PositionInWorkArea);
    }

    private void PositionInWorkArea()
    {
        var area = SystemParameters.WorkArea;
        Width = Math.Min(350, Math.Max(1, area.Width - 24));
        Left = Math.Max(area.Left, area.Right - Width - 12);
        Top = area.Top + Math.Min(12, Math.Max(0, area.Height - Height));
    }

    protected override void OnClosed(EventArgs e)
    {
        SystemParameters.StaticPropertyChanged -= WorkAreaChanged;
        base.OnClosed(e);
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW", SetLastError = true)]
    private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW", SetLastError = true)]
    private static extern nint SetWindowLongPtr(nint window, int index, nint value);
}
