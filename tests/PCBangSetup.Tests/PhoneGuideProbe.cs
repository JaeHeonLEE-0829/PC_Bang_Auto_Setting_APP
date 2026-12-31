using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using PCBangSetup.App;
using PCBangSetup.Core;

/// <summary>
/// Opt-in: walks through the phone guide outside the screen, with made-up accounts and without sending anything, and writes a
/// picture of every state.
/// </summary>
internal static class PhoneGuideProbe
{
    private const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;

    public static Task<int> RunAsync(string folder)
    {
        Directory.CreateDirectory(folder);
        var completed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                var app = new PCBangSetup.App.App { ShutdownMode = ShutdownMode.OnExplicitShutdown }; app.InitializeComponent();
                int failures = 0; void Expect(string what, bool ok) { Console.WriteLine((ok ? "ok " : "NOT ") + what); if (!ok) failures++; }
                var vault = new VaultData { Naver = new("synthetic-id", "synthetic"), CloudVault = CloudVaultProbe.MadeUpConnection() };

                int sent = 0; string? problem = "Google이 알림 메일을 보내지 못했습니다(응답 500).";
                var guide = Aside(new PhoneGuideWindow(vault, () => { sent++; return Task.FromResult<string?>(problem); }));
                T Of<T>(string name) where T : FrameworkElement => (T)guide.FindName(name);
                async Task Press(string name) { Of<Button>(name).RaiseEvent(new RoutedEventArgs(Button.ClickEvent)); await Settle(); }
                guide.Loaded += async (_, _) =>
                {
                    try
                    {
                        await Settle(); Save(guide, folder, "1-start");
                        Expect("addressMasked", Of<TextBlock>("SendText").Text.Contains("sy****@naver.com") && !Of<TextBlock>("SendText").Text.Contains("synthetic"));
                        Expect("laterStepsWait", !Of<Button>("AgainButton").IsEnabled && !Of<Button>("VipButton").IsVisible && !Of<Button>("SeenButton").IsVisible);
                        await Press("SendButton"); Save(guide, folder, "2-problem");
                        Expect("problemStaysAtStepOne", sent == 1 && Of<Button>("SendButton").IsVisible && !Of<Button>("VipButton").IsVisible);
                        problem = null; await Press("SendButton"); Save(guide, folder, "3-vip");
                        Expect("vipStep", sent == 2 && Of<Button>("VipButton").IsVisible && !Of<Button>("SendButton").IsVisible);
                        await Press("VipButton"); Save(guide, folder, "4-check");
                        Expect("noAnswerBeforeTheSecondMail", Of<Button>("AgainButton").IsEnabled && !Of<Button>("SeenButton").IsVisible);
                        await Press("AgainButton"); Expect("asked", sent == 3 && Of<Button>("SeenButton").IsVisible && !guide.Confirmed);
                        await Press("NotSeenButton"); Save(guide, folder, "5-help"); Expect("help", Of<Border>("HelpPanel").IsVisible && !guide.Confirmed);
                        await Press("SeenButton");
                    }
                    catch (Exception ex) { Expect(ex.ToString(), false); guide.Close(); }
                };
                Expect("confirmed", guide.ShowDialog() == true && guide.Confirmed);

                foreach (var (name, data) in new[] { ("6-ready", vault with { PhoneReady = true }), ("7-missing", vault with { CloudVault = null, Naver = new("01012345678", "synthetic") }) })
                {
                    var other = Aside(new PhoneGuideWindow(data, () => Task.FromResult<string?>(null)));
                    other.Loaded += async (_, _) => { await Settle(); Save(other, folder, name); other.Close(); };
                    Expect(name, other.ShowDialog() == false && !other.Confirmed);
                }

                foreach (var (name, data) in new[] { ("8-main", vault), ("9-main-ready", vault with { PhoneReady = true }) })
                {
                    var main = Aside(new MainWindow(["--smoke", Path.Combine(folder, name + ".png")]));
                    typeof(MainWindow).GetField("vault", Hidden)!.SetValue(main, data);
                    main.Loaded += (_, _) => Expect(name, main.FindName("PhoneBanner") is Border banner && banner.Visibility == (data.PhoneReady ? Visibility.Collapsed : Visibility.Visible));
                    main.ShowDialog();
                }

                // The answer is kept in the vault file, under the password the user already has. The window is never shown.
                const string password = "synthetic-master-password"; var service = new VaultService(); var file = Path.Combine(folder, "vault.pcvault");
                var bytes = service.Encrypt(vault, password); File.WriteAllBytes(file, bytes);
                // Between dialogs this thread has no context of its own, as the app's window thread does.
                SynchronizationContext.SetSynchronizationContext(new DispatcherSynchronizationContext());
                var quiet = new MainWindow([]);
                typeof(MainWindow).GetMethod("SetVault", Hidden)!.Invoke(quiet, [vault, bytes, service.Open(bytes, password).Key, file]);
                var remembered = (Task)typeof(MainWindow).GetMethod("RememberPhoneAsync", Hidden)!.Invoke(quiet, [vault])!;
                var frame = new DispatcherFrame(); _ = remembered.ContinueWith(_ => frame.Continue = false, TaskScheduler.Default); if (!remembered.IsCompleted) Dispatcher.PushFrame(frame);
                if (remembered.Exception is { } failed) Console.WriteLine(failed.InnerException);
                var kept = service.Decrypt(File.ReadAllBytes(file), password);
                Expect("remembered", remembered.IsCompletedSuccessfully && kept.PhoneReady && kept.Naver == vault.Naver && CloudVaultConnection.Same(kept.CloudVault, vault.CloudVault) && Directory.GetFiles(folder, "*.tmp").Length == 0);
                Expect("buttonSaysReady", quiet.FindName("PhoneButton") is Button { Content: "휴대폰 알림 ✓" }); File.Delete(file);
                completed.SetResult(failures == 0 ? 0 : 1);
            }
            catch (Exception ex) { completed.SetException(ex); }
        });
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        return completed.Task;
    }

    private static T Aside<T>(T window) where T : Window
    {
        window.WindowStartupLocation = WindowStartupLocation.Manual; window.Left = -20000; window.Top = 0;
        window.ShowActivated = false; window.ShowInTaskbar = false; return window;
    }

    private static async Task Settle() => await Dispatcher.CurrentDispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);

    private static void Save(Window window, string folder, string name)
    {
        var bitmap = new RenderTargetBitmap((int)window.ActualWidth, (int)window.ActualHeight, 96, 96, PixelFormats.Pbgra32); bitmap.Render(window);
        var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(folder, name + ".png")); encoder.Save(stream);
    }
}
