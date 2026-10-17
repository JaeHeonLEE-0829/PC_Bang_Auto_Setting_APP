using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using PCBangSetup.App;
using PCBangSetup.Core;

// An opt-in interactive integration test. It only creates and inspects its own
// windows; there is no synthetic input, browser control or global input hook.
internal static class ProgressOverlayProbe
{
    public static Task<int> RunAsync(string resultPath)
    {
        var completed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            Window? host = null; ProgressOverlayWindow? overlay = null; bool written = false;
            void Save(object result) { Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(resultPath))!); File.WriteAllText(resultPath, JsonSerializer.Serialize(result, new JsonSerializerOptions { WriteIndented = true })); written = true; }
            try
            {
                var area = SystemParameters.WorkArea;
                var button = new Button { Content = "진행도 바 아래의 클릭 확인 버튼", Height = 102, Width = Math.Min(350, area.Width - 24), HorizontalAlignment = HorizontalAlignment.Right };
                var panel = new StackPanel(); panel.Children.Add(button);
                panel.Children.Add(new TextBlock { Text = "오른쪽 위 진행도 바 가운데를 한 번 클릭해 주세요.\n아래 버튼에 클릭이 도착하면 본창을 최소화하고\n막대 유지 여부를 기록한 뒤 10초 후 닫습니다.", Margin = new Thickness(12), TextWrapping = TextWrapping.Wrap });
                host = new Window { Title = "진행도 바 클릭 통과 실검증", Width = 400, Height = 205, WindowStyle = WindowStyle.None, ResizeMode = ResizeMode.NoResize, Left = area.Right - 412, Top = area.Top + 12, Content = panel, ShowInTaskbar = true };
                host.Closed += (_, _) => { overlay?.Close(); if (!written) Save(new { ClickThrough = false, Cancelled = true }); Dispatcher.CurrentDispatcher.BeginInvokeShutdown(DispatcherPriority.Background); };
                host.Show();
                bool activeBefore = host.IsActive;
                overlay = new ProgressOverlayWindow();
                overlay.Update(new SetupProgressSnapshot(0, 0, 0, 1, "진행도 바 클릭 통과 테스트", "이 막대 가운데를 한 번 클릭해 주세요.", ProgressTone.Active, false, SetupActivity.Idle));
                overlay.Show();
                bool didNotActivate = activeBefore && host.IsActive && !overlay.IsActive;
                // Count actual pointer input only; Enter/Space on the button is
                // insufficient evidence that the overlay passed a mouse click.
                button.PreviewMouseLeftButtonUp += async (_, _) =>
                {
                    button.IsEnabled = false;
                    host.WindowState = WindowState.Minimized;
                    await Task.Delay(700);
                    nint handle = new WindowInteropHelper(overlay).Handle;
                    long style = GetWindowLongPtr(handle, -20).ToInt64();
                    bool visible = overlay.IsVisible && IsWindowVisible(handle);
                    bool pass = didNotActivate && visible && host.WindowState == WindowState.Minimized && (style & 0x08000028) == 0x08000028;
                    Save(new { ClickThrough = true, PointerInput = true, ShowDidNotActivate = didNotActivate, HostMinimized = host.WindowState == WindowState.Minimized, OverlayVisibleAfterMinimize = visible, NativeTopmost = (style & 8) != 0, NativeTransparent = (style & 0x20) != 0, NativeNoActivate = (style & 0x08000000) != 0, Passed = pass });
                    overlay.Update(new SetupProgressSnapshot(1, 0, 0, 1, "클릭 통과 확인 · 본창 최소화", "진행도 바를 유지합니다. 10초 후 테스트를 마칩니다.", ProgressTone.Success, false, SetupActivity.Idle));
                    await Task.Delay(10_000);
                    host.Close();
                    completed.TrySetResult(pass ? 0 : 1);
                };
                Dispatcher.Run();
                completed.TrySetResult(1);
            }
            catch (Exception ex) { completed.TrySetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        return completed.Task;
    }

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")] private static extern nint GetWindowLongPtr(nint window, int index);
    [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(nint window);
}
