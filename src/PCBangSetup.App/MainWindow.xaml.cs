using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Microsoft.Win32;
using PCBangSetup.App.Services;
using PCBangSetup.Core;

namespace PCBangSetup.App;

public partial class MainWindow : Window
{
    public string AppVersion => "PERSONAL EDITION  ·  v" + typeof(MainWindow).Assembly.GetName().Version?.ToString(3);
    public ObservableCollection<StepView> Steps { get; } = new(SetupCatalog.Steps.Select((s, i) => new StepView(s.Id, s.Name, s.Description, i + 1)));
    private readonly JournalStore store;
    private readonly string dataRoot;
    private readonly SetupCoordinator coordinator;
    private List<SessionJournal> recovered = [];
    private VaultData? vault;
    private byte[]? encryptedVault;
    private VaultKey? vaultKey;
    private string? sourceVault;
    private bool busy, closeAllowed, cancellable;
    private CancellationTokenSource? cancellation;
    private Task? operation;
    private readonly string[] args;
    private SetupActivity activity;
    private ProgressOverlayWindow? progressOverlay;
    private bool overlayRequested;

    public MainWindow(string[] args)
    {
        InitializeComponent(); DataContext = this; this.args = args;
        dataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCBangSetup");
        var key = WindowsSecurity.JournalKey(dataRoot);
        store = new JournalStore(Path.Combine(dataRoot, "Sessions"), key, () => WindowsSecurity.KeepJournalKey(dataRoot, key));
        coordinator = new SetupCoordinator(store);
        coordinator.Updated += update => Dispatcher.Invoke(() =>
        {
            Steps.First(s => s.Id == update.Id).Set(update.State, update.Message);
            RefreshProgress();
            if (update.State == StepState.Failed) System.Media.SystemSounds.Asterisk.Play();
            if (update.State is StepState.WaitingForUser or StepState.Failed) AppendLog(update.Message);
        });
        coordinator.Logged += message => Dispatcher.Invoke(() => AppendLog(message));
        coordinator.WaitingChanged += waiting => Dispatcher.Invoke(() =>
        {
            WaitPanel.Visibility = waiting ? Visibility.Visible : Visibility.Collapsed;
            ConfirmLoginButton.Visibility = waiting && coordinator.WaitingStepId is "naver" or "google" ? Visibility.Visible : Visibility.Collapsed;
            callLater.Stop(); callAgain.Stop();
            if (!waiting) { AttentionWindow.Flash(this, false); attention?.Hide(); }
            else if (coordinator.WaitingForCheck) CallUser();
            else callLater.Start();
            RefreshButtons();
        });
        callLater.Tick += (_, _) => { callLater.Stop(); CallUser(); };
        callAgain.Tick += (_, _) => { callAgain.Stop(); if (UserPresence.Idle() >= TimeSpan.FromSeconds(10)) System.Media.SystemSounds.Exclamation.Play(); };
        Loaded += OnLoaded;
        Closed += (_, _) => { progressOverlay?.Close(); progressOverlay = null; callLater.Stop(); callAgain.Stop(); attention?.Close(); attention = null; };
    }

    private AttentionWindow? attention;
    private readonly System.Windows.Threading.DispatcherTimer callLater = new() { Interval = TimeSpan.FromSeconds(5) }, callAgain = new() { Interval = TimeSpan.FromSeconds(20) };

    /// <summary>A sound, a notice above every window and a flashing taskbar button; one more sound later, then the phone (see SetupCoordinator).</summary>
    private void CallUser()
    {
        if (coordinator.WaitingStepId is not { } id) return;
        AttentionWindow.Flash(this, true);
        System.Media.SystemSounds.Exclamation.Play(); callAgain.Start();
        attention ??= new AttentionWindow(() =>
        {
            if (coordinator.ShowWaitingScreen()) return;
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
        });
        var row = Steps.First(s => s.Id == id);
        attention.Tell(row.Name + " · 직접 확인이 필요합니다", row.Message);
        attention.Show();
    }

    private bool phoneLater;
    private void PhoneLater(object sender, RoutedEventArgs e) { phoneLater = true; RefreshButtons(); }

    /// <summary>Leads through the phone notice and, once the user saw one, notes that in the vault for every other PC room.</summary>
    private async void PreparePhone(object sender, RoutedEventArgs e)
    {
        if (busy || vault is not { } current) return;
        var guide = new PhoneGuideWindow(current, () => coordinator.TryPhoneAsync(current, CancellationToken.None)) { Owner = this };
        guide.ShowDialog();
        if (guide.Confirmed && !current.PhoneReady) await RememberPhoneAsync(current);
    }

    private async Task RememberPhoneAsync(VaultData current)
    {
        if (vaultKey == null || sourceVault == null) return;
        SetBusy(true);
        try
        {
            vault = current with { PhoneReady = true };
            encryptedVault = new VaultService().Encrypt(vault, vaultKey);
            await VaultService.WriteAtomicAsync(sourceVault, encryptedVault);
            AppendLog("휴대폰 알림 준비를 마쳤습니다. 보관함에 기억해 두어 다른 피시방에서도 다시 하지 않아도 됩니다.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        { AppendLog("휴대폰 알림 준비를 마쳤습니다. 보관함 파일에 쓸 수 없어 기억하지 못했습니다. 다음에 열 때 한 번 더 확인해 주세요."); }
        finally { SetBusy(false); }
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        DriveLabel.Text = string.Join("\n", DriveInfo.GetDrives().Where(d => d.DriveType == DriveType.Removable && d.IsReady).Select(d => $"{d.Name}  {d.VolumeLabel}"));
        if (DriveLabel.Text.Length == 0) DriveLabel.Text = "연결된 USB 없음\n다운로드 방식으로 사용 가능";
        RefreshRecovery();
        RefreshProgress();
        if (args.Length >= 2 && args[0] == "--smoke")
        {
            await Dispatcher.InvokeAsync(() => { }, System.Windows.Threading.DispatcherPriority.ApplicationIdle);
            var bitmap = new RenderTargetBitmap((int)ActualWidth, (int)ActualHeight, 96, 96, PixelFormats.Pbgra32);
            bitmap.Render(this);
            var encoder = new PngBitmapEncoder(); encoder.Frames.Add(BitmapFrame.Create(bitmap));
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[1]))!);
            using (var stream = File.Create(args[1])) encoder.Save(stream);
            closeAllowed = true; Close();
        }
        else if (args.Length >= 2 && args[0] == "--probe-browser")
        {
            SetBusy(true); cancellation = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            try
            {
                operation = Task.Run(async () =>
                {
                    string result;
                    try { result = await coordinator.ProbeAsync(cancellation.Token); }
                    catch (Exception ex) { result = SetupCoordinator.SafeMessage(ex); }
                    Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(args[1]))!);
                    await File.WriteAllTextAsync(args[1], result);
                });
                await operation;
                AppendLog("브라우저 점검이 끝났습니다. 20초 후 테스트 프로필을 정리합니다.");
                await Task.Delay(TimeSpan.FromSeconds(20));
                await Task.Run(() => coordinator.CleanupAsync(new[] { coordinator.Journal! }.Where(j => j != null)));
            }
            finally { SetBusy(false); RefreshRecovery(); }
        }
        else await UpdateAsync();
    }

    private CancellationTokenSource? updating;
    /// <summary>The new version was started and waits for this one to end.</summary>
    public bool HandedOver { get; private set; }
    private void SkipUpdate(object sender, RoutedEventArgs e) => updating?.Cancel();

    /// <summary>Asks for a newer version at every start and puts it in this exe's place. Without an answer the app is used as it is.</summary>
    private async Task UpdateAsync()
    {
        if (AppUpdate.ForThisApp() is not { } update) return;
        await AppUpdate.RemoveRestAsync(Environment.ProcessPath!);
        if (args is [AppUpdate.UpdatedArgument, ..]) { AppendLog($"새 버전 {typeof(MainWindow).Assembly.GetName().Version?.ToString(3)}(으)로 바꿨습니다."); return; }
        if (args is [AppUpdate.FailedArgument, ..]) { AppendLog("새 버전으로 바꾸지 못해 지금 버전으로 계속합니다. USB의 쓰기 금지와 남은 공간을 확인해 주세요."); return; }
        // A session that is still open is finished with the version that began it.
        if (RecoveryBanner.Visibility == Visibility.Visible) return;
        updating = new CancellationTokenSource(); bool found = false;
        SetBusy(true);
        try
        {
            Version? newer;
            using (var answer = CancellationTokenSource.CreateLinkedTokenSource(updating.Token))
            { answer.CancelAfter(TimeSpan.FromSeconds(5)); newer = await update.NewerAsync(answer.Token); }
            if (newer == null) return;
            found = true; UpdateBanner.Visibility = Visibility.Visible;
            void Tell(string message) => UpdateText.Text = $"새 버전 {newer}(으)로 바꾸고 있습니다. 끝나면 앱이 다시 열립니다.\n{message}";
            Tell("다운로드를 준비하고 있습니다.");
            var file = await update.DownloadAsync(newer, message => Dispatcher.BeginInvoke(() => Tell(message)), updating.Token);
            updating.Token.ThrowIfCancellationRequested();
            update.Hand(file);
            HandedOver = true; closeAllowed = true; Close();
        }
        catch (OperationCanceledException) when (updating.IsCancellationRequested) { AppendLog("업데이트를 건너뛰었습니다. 다음에 열 때 다시 확인합니다."); }
        catch (Exception ex)
        {
            AppUpdate.RemoveRest(Environment.ProcessPath!);
            AppendLog(found ? "새 버전으로 바꾸지 못해 지금 버전으로 계속합니다. " + SetupCoordinator.SafeMessage(ex) : "새 버전이 있는지 확인하지 못했습니다. 지금 버전으로 계속합니다.");
        }
        finally { UpdateBanner.Visibility = Visibility.Collapsed; updating.Dispose(); updating = null; if (!HandedOver) SetBusy(false); }
    }

    private void RefreshRecovery()
    {
        var recovery = store.Recover(); recovered = recovery.Sessions;
        RecoveryBanner.Visibility = recovered.Count > 0 || recovery.Invalid > 0 ? Visibility.Visible : Visibility.Collapsed;
        RecoveryText.Text = recovery.Invalid > 0
            ? $"검증할 수 없는 기록 {recovery.Invalid}개가 있습니다. 원본 기록은 보존했습니다. 정상 기록 {recovered.Count}개는 ‘해제 및 정리’로 정리할 수 있습니다."
            : recovered.Count == 1
                ? "이전 세션이 있습니다. 보관함을 열고 ‘이전 세션 이어가기’를 누르면 현재 브라우저를 유지합니다."
                : $"미완료 세션 {recovered.Count}개가 있습니다. 새 세팅 전에 ‘해제 및 정리’를 눌러 주세요.";
        RefreshButtons();
    }

    private void RefreshButtons()
    {
        bool active = coordinator.Journal is { Cleaned: false };
        StartButton.IsEnabled = !busy && vault != null && recovered.Count == 0 && !active;
        RetryButton.IsEnabled = !busy && vault != null && active && Steps.Any(s => s.State is StepState.Pending or StepState.Failed or StepState.Cancelled or StepState.Skipped);
        AnyDeskReconnectButton.IsEnabled = !busy && vault != null && active && AnyDeskTarget.Normalize(vault.AnyDeskAddress).Length > 0;
        CleanupButton.IsEnabled = !busy && (active || recovered.Count > 0);
        OpenVaultButton.IsEnabled = NewVaultButton.IsEnabled = !busy && !active;
        ExportButton.IsEnabled = !busy && encryptedVault != null;
        LockButton.IsEnabled = !busy && vault != null && !active;
        PhoneButton.IsEnabled = !busy && vault != null;
        PhoneButton.Content = vault?.PhoneReady == true ? "휴대폰 알림 ✓" : "휴대폰 알림 준비";
        // Only to those who can use it, and never over another message in the same place.
        PhoneBanner.Visibility = !busy && !phoneLater && vault is { PhoneReady: false } && PhoneNotice.Address(vault) != null &&
            RecoveryBanner.Visibility != Visibility.Visible && UpdateBanner.Visibility != Visibility.Visible ? Visibility.Visible : Visibility.Collapsed;
        EditVaultButton.IsEnabled = vault != null && (!busy || coordinator.WaitingStepId != null);
        ResumeButton.IsEnabled = !busy && vault != null && !active && recovered.Count == 1;
        UsbButton.IsEnabled = !busy;
        StopButton.Visibility = busy && cancellable ? Visibility.Visible : Visibility.Collapsed;
    }

    private void SetBusy(bool value, bool canCancel = false) { busy = value; cancellable = canCancel; RefreshButtons(); if (!value) WaitPanel.Visibility = Visibility.Collapsed; RefreshProgress(); }
    private void OverlayToggleChanged(object sender, RoutedEventArgs e) { if (IsLoaded) RefreshProgress(); }
    private void RefreshProgress()
    {
        var snapshot = SetupProgress.Capture(Steps.ToDictionary(s => s.Id, s => s.State), activity);
        ProgressHeading.Text = snapshot.Heading;
        ProgressDetail.Text = snapshot.Detail;
        ProgressCount.Text = snapshot.CountText;
        ProgressPercent.Text = snapshot.PercentText;
        ProgressGauge.Value = snapshot.Percent;
        ProgressGauge.IsIndeterminate = snapshot.IsIndeterminate;
        if (!overlayRequested || OverlayToggle.IsChecked != true) { progressOverlay?.Hide(); return; }
        try
        {
            progressOverlay ??= new ProgressOverlayWindow();
            progressOverlay.Update(snapshot);
            if (!progressOverlay.IsVisible) progressOverlay.Show();
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
        {
            progressOverlay?.Close(); progressOverlay = null;
            OverlayToggle.IsChecked = false;
            AppendLog("항상 위 진행도 창을 표시하지 못했습니다. 본창의 진행도로 계속 확인할 수 있습니다.");
        }
    }
    private void AppendLog(string text)
    {
        string line = $"{DateTime.Now:HH:mm}  {text}";
        var lines = (LogText.Text + "\n" + line).Split('\n');
        LogText.Text = string.Join("\n", lines.TakeLast(50)); LogScroll.ScrollToEnd();
    }

    private async void OpenVault(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { AddToRecent = false, Filter = "암호화 보관함 (*.pcvault)|*.pcvault", Title = "보관함 열기" };
        if (picker.ShowDialog(this) != true) return;
        var prompt = new PasswordPrompt(this);
        if (prompt.ShowDialog() != true) { prompt.Clear(); return; }
        SetBusy(true);
        try
        {
            var service = new VaultService(); string password = prompt.Password; prompt.Clear();
            if (new FileInfo(picker.FileName).Length > 1_048_576) throw new InvalidDataException("보관함 파일이 너무 큽니다.");
            byte[] bytes = await File.ReadAllBytesAsync(picker.FileName);
            var (data, key) = await Task.Run(() => service.Open(bytes, password));
            SetVault(data, bytes, key, picker.FileName);
        }
        catch (InvalidDataException ex) { MessageBox.Show(this, ex.Message, "보관함 확인"); }
        catch { MessageBox.Show(this, "보관함 파일을 열 수 없습니다. 파일 위치와 권한을 확인해 주세요.", "보관함 확인"); }
        finally { prompt.Clear(); SetBusy(false); }
    }

    private async void NewVault(object sender, RoutedEventArgs e)
    {
        var editor = new VaultEditor(this);
        if (editor.ShowDialog() != true || editor.Encrypted == null || editor.Data == null || editor.Key == null) return;
        var picker = new SaveFileDialog { AddToRecent = false, Filter = "암호화 보관함 (*.pcvault)|*.pcvault", FileName = "내세팅.pcvault", Title = "암호화 보관함 저장", AddExtension = true, DefaultExt = ".pcvault" };
        if (picker.ShowDialog(this) != true) return;
        try { await VaultService.WriteAtomicAsync(picker.FileName, editor.Encrypted); SetVault(editor.Data, editor.Encrypted, editor.Key, picker.FileName); }
        catch { MessageBox.Show(this, "보관함을 저장하지 못했습니다. 쓰기 가능한 위치를 선택해 주세요.", "저장 실패"); }
    }

    private async void EditVault(object sender, RoutedEventArgs e)
    {
        if (vault == null || sourceVault == null || (busy && coordinator.WaitingStepId == null)) return;
        if (busy)
        {
            cancellation?.Cancel();
            if (operation != null) { try { await operation; } catch { } }
        }
        var previous = vault;
        var editor = new VaultEditor(this, previous);
        if (editor.ShowDialog() != true || editor.Encrypted == null || editor.Data == null || editor.Key == null) return;
        SetBusy(true);
        try
        {
            // Preserve the previous encrypted vault before atomically replacing the selected file.
            if (File.Exists(sourceVault)) File.Copy(sourceVault, sourceVault + ".bak", true);
            await VaultService.WriteAtomicAsync(sourceVault, editor.Encrypted);
            coordinator.UpdateVault(previous, editor.Data);
            SetVault(editor.Data, editor.Encrypted, editor.Key, sourceVault);
            AppendLog("비밀번호·주소를 수정했습니다. 이전 암호화 보관함은 .bak 파일로 보존했습니다. 미완료 항목 재시도를 눌러 주세요.");
        }
        catch (Exception ex) { MessageBox.Show(this, SetupCoordinator.SafeMessage(ex), "보관함 수정"); }
        finally { SetBusy(false); }
    }

    private void SetVault(VaultData data, byte[] bytes, VaultKey key, string path)
    {
        if (!ReferenceEquals(vaultKey, key)) vaultKey?.Dispose();
        vault = data; encryptedVault = bytes; vaultKey = key; sourceVault = path;
        VaultTitle.Text = string.IsNullOrWhiteSpace(data.Name) ? "나의 피시방 세팅" : data.Name;
        VaultSubtitle.Text = path; VaultSubtitle.ToolTip = path;
        VaultBadge.Text = "열림"; VaultBadge.Foreground = new SolidColorBrush(System.Windows.Media.Color.FromRgb(8, 127, 116));
        AppendLog("보관함을 열었습니다. 계정 정보는 메모리에서만 사용합니다."); RefreshButtons();
    }

    private async void ExportVault(object sender, RoutedEventArgs e)
    {
        if (encryptedVault == null) return;
        var picker = new SaveFileDialog { AddToRecent = false, Filter = "암호화 보관함 (*.pcvault)|*.pcvault", FileName = "내세팅.pcvault", DefaultExt = ".pcvault", AddExtension = true };
        if (picker.ShowDialog(this) != true) return;
        try { await VaultService.WriteAtomicAsync(picker.FileName, encryptedVault); AppendLog("암호화 보관함을 내보냈습니다: " + picker.FileName); }
        catch { MessageBox.Show(this, "보관함을 내보내지 못했습니다. 저장 위치를 확인해 주세요.", "내보내기"); }
    }

    private void LockVault(object sender, RoutedEventArgs e) => ClearVault();
    private void ClearVault()
    {
        vault = null; vaultKey?.Dispose(); vaultKey = null;
        if (encryptedVault != null) CryptographicOperations.ZeroMemory(encryptedVault);
        encryptedVault = null;
        VaultTitle.Text = "보관함을 열어 시작하세요";
        VaultSubtitle.Text = sourceVault == null ? "처음이라면 새 보관함에 계정을 등록해 주세요." : "원본 보관함 보존: " + sourceVault;
        VaultBadge.Text = "잠김"; VaultBadge.Foreground = System.Windows.Media.Brushes.SlateGray; RefreshButtons();
    }

    private async void CopyToUsb(object sender, RoutedEventArgs e)
    {
        var removable = DriveInfo.GetDrives().FirstOrDefault(d => d.DriveType == DriveType.Removable && d.IsReady);
        var picker = new OpenFolderDialog { Title = "앱을 담을 USB 또는 휴대 폴더 선택", InitialDirectory = removable?.RootDirectory.FullName ?? Environment.GetFolderPath(Environment.SpecialFolder.Desktop) };
        if (picker.ShowDialog(this) != true) return;
        SetBusy(true);
        try
        {
            string executable = Environment.ProcessPath!;
            if (File.Exists(Path.ChangeExtension(executable, ".deps.json")))
                throw new SetupException("개발 실행본입니다. artifacts\\publish의 배포용 실행 파일에서 USB 복사를 사용해 주세요.");
            var folder = PathSafety.Child(picker.FolderName, "PCBangSetup"); Directory.CreateDirectory(folder);
            var target = PathSafety.Child(folder, "PCBangSetup.exe");
            if (!Path.GetFullPath(executable).Equals(target, StringComparison.OrdinalIgnoreCase))
                await Task.Run(() => File.Copy(executable, target, true));
            if (encryptedVault != null)
            {
                var destination = Path.Combine(folder, "내세팅.pcvault");
                if (File.Exists(destination)) destination = Path.Combine(folder, "내세팅-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".pcvault");
                await VaultService.WriteAtomicAsync(destination, encryptedVault);
            }
            AppendLog("휴대용 앱 복사 완료: " + folder);
            MessageBox.Show(this, "복사했습니다.\n" + folder + "\n\n보관함 암호는 함께 저장하지 않습니다.", "USB 준비 완료");
        }
        catch (Exception ex) { MessageBox.Show(this, SetupCoordinator.SafeMessage(ex), "USB 복사"); }
        finally { SetBusy(false); }
    }

    private async void StartSetup(object sender, RoutedEventArgs e) => await RunSetup(false);
    private async void RetrySetup(object sender, RoutedEventArgs e)
    {
        if (busy || vault == null) return;
        coordinator.RetrySkippedSteps();
        await RunSetup(true);
    }
    private async void ReconnectAnyDesk(object sender, RoutedEventArgs e)
    {
        if (busy || vault == null) return;
        try { coordinator.QueueAnyDeskReconnect(); await RunSetup(true); }
        catch (Exception ex) { AppendLog(SetupCoordinator.SafeMessage(ex)); RefreshButtons(); }
    }
    private async void ResumeSetup(object sender, RoutedEventArgs e)
    {
        if (busy || vault == null || recovered.Count != 1) return;
        try
        {
            coordinator.ResumeSession(recovered[0].Id);
            recovered = [];
            RecoveryBanner.Visibility = Visibility.Collapsed;
            await RunSetup(true);
        }
        catch (Exception ex) { AppendLog(SetupCoordinator.SafeMessage(ex)); RefreshButtons(); }
    }
    private async Task RunSetup(bool onlyFailed)
    {
        if (vault == null || busy) return;
        if (!onlyFailed)
            foreach (var row in Steps) row.Set(StepState.Pending, SetupCatalog.Steps.First(s => s.Id == row.Id).Description);
        activity = SetupActivity.SettingUp; overlayRequested = true;
        SetBusy(true, true); cancellation?.Dispose(); cancellation = new CancellationTokenSource();
        var currentVault = vault;
        try { operation = Task.Run(() => coordinator.RunAsync(currentVault, onlyFailed, cancellation.Token)); await operation; }
        catch (Exception ex) { AppendLog(SetupCoordinator.SafeMessage(ex)); }
        finally { activity = SetupActivity.Idle; SetBusy(false); }
    }

    private void StopSetup(object sender, RoutedEventArgs e) { cancellation?.Cancel(); AppendLog("중단을 요청했습니다. 진행 중인 설치는 종료를 기다립니다."); }
    private void ContinueSetup(object sender, RoutedEventArgs e) => coordinator.Continue(true);
    private void ConfirmLogin(object sender, RoutedEventArgs e) => coordinator.ConfirmLogin();
    private void SkipStep(object sender, RoutedEventArgs e) => coordinator.Continue(false);

    private IEnumerable<SessionJournal> PendingSessions() => recovered.Concat(coordinator.Journal == null ? [] : new[] { coordinator.Journal })
        .Where(j => !j.Cleaned).DistinctBy(j => j.Id).ToArray();

    private async void Cleanup(object sender, RoutedEventArgs e)
    {
        // CloudVault is ended with its transfers; the exit dialog says the same.
        if (PendingSessions().Any(j => j.CloudVault is { OwnsInstallation: true } or { OwnsProfile: true }) &&
            MessageBox.Show(this, "CloudVault도 종료하고 제거합니다. 올리거나 받는 중인 파일이 있으면 중단됩니다.\n\n전송이 끝났다면 확인을 눌러 주세요.", "해제 및 정리", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        await CleanupAll();
    }
    private async Task<bool> CleanupAll()
    {
        if (busy) return false;
        activity = SetupActivity.CleaningUp; overlayRequested = true;
        SetBusy(true);
        try
        {
            AppendLog("전용 프로필과 이번에 추가한 환경을 정리하고 있습니다.");
            var pending = PendingSessions().ToArray();
            var errors = await Task.Run(() => coordinator.CleanupAsync(pending));
            ClearVault();
            if (errors.Count > 0) { activity = SetupActivity.CleanupIncomplete; RefreshProgress(); foreach (var error in errors) AppendLog(error); MessageBox.Show(this, string.Join("\n", errors), "정리가 필요한 항목"); return false; }
            foreach (var row in Steps) row.Set(StepState.Pending, SetupCatalog.Steps.First(s => s.Id == row.Id).Description);
            activity = SetupActivity.Cleaned;
            ForgetTraces();
            AppendLog("정리 완료. 원본 보관함 위치: " + (sourceVault ?? "등록되지 않음")); return true;
        }
        catch (Exception ex) { activity = SetupActivity.CleanupIncomplete; AppendLog(SetupCoordinator.SafeMessage(ex)); return false; }
        finally { SetBusy(false); RefreshRecovery(); }
    }

    /// <summary>Deletes the records of finished sessions with their key. False while something is still to be cleaned up.</summary>
    public bool ForgetTraces()
    {
        try { return AppTraces.ForgetRecords(dataRoot, store); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; }
    }

    private async void OnClosing(object? sender, CancelEventArgs e)
    {
        if (closeAllowed) return;
        if (updating != null) { updating.Cancel(); ClearVault(); return; }
        if (!busy && !PendingSessions().Any()) { ClearVault(); return; }
        e.Cancel = true;
        var dialog = new ExitDialog(this);
        if (dialog.ShowDialog() != true) return;
        var choice = dialog.Choice;
        cancellation?.Cancel();
        if (operation != null) { try { await operation; } catch { /* Operation already reports its own error. */ } }
        SetBusy(false);
        if (choice == ExitChoice.Cleanup && !await CleanupAll()) return;
        ClearVault(); closeAllowed = true;
        // Closing can still be on the stack when an already-completed operation is awaited.
        // Queue the final close after this cancelled Closing event has returned.
        _ = Dispatcher.BeginInvoke(new Action(Close));
    }
}
