using System.IO.Compression;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public sealed class SetupCoordinator
{
    private readonly JournalStore store;
    private readonly OfficialDownloads downloads = new();
    private readonly AnyDeskState anyDesk;
    private readonly AnyDeskTraces anyDeskTraces = AnyDeskTraces.Current;
    private readonly CloudVaultSetup cloudVault;
    private BrowserAutomation? browser;
    private enum Continuation { Retry, Skip, ConfirmLogin, LoginDetected }
    private TaskCompletionSource<Continuation>? continuation;
    private const int MostPhoneNotices = 3;
    private readonly SemaphoreSlim keyboard = new(1, 1), attention = new(1, 1);
    private readonly Func<string, CancellationToken, Task<bool>>? loginReady;
    private readonly Func<VaultData, string, CancellationToken, Task<string?>>? tellPhone;
    private readonly Func<TimeSpan> idle;
    private Task login = Task.CompletedTask;
    private int phoneNotices;
    public TimeSpan PhoneAfter { get; init; } = TimeSpan.FromSeconds(30);
    public string? WaitingStepId { get; private set; }
    /// <summary>The service itself asks for the user. Other waits can end by themselves within seconds, while a page changes.</summary>
    public bool WaitingForCheck { get; private set; }
    private readonly Func<string, VaultData, bool, CancellationToken, Task>? stepRunner;
    private readonly Func<string, CancellationToken, Task<bool>>? loginProbe;
    private readonly Func<CancellationToken, Task>? loginCleanup;
    public SessionJournal? Journal { get; private set; }
    public event Action<StepUpdate>? Updated;
    public event Action<string>? Logged;
    public event Action<bool>? WaitingChanged;

    public SetupCoordinator(JournalStore store, Func<string, VaultData, bool, CancellationToken, Task>? stepRunner = null,
        Func<string, CancellationToken, Task<bool>>? loginProbe = null, Func<CancellationToken, Task>? loginCleanup = null, CloudVaultSetup? cloudVault = null,
        Func<string, CancellationToken, Task<bool>>? loginReady = null, Func<VaultData, string, CancellationToken, Task<string?>>? tellPhone = null, Func<TimeSpan>? idle = null)
    { this.loginReady = loginReady; this.idle = idle ?? UserPresence.Idle; this.tellPhone = tellPhone ?? (stepRunner != null ? null : (vault, step, token) =>
        PhoneNotice.Address(vault) == null ? Task.FromResult<string?>("자리를 비운 동안 휴대폰으로 알리려면 보관함에 CloudVault 연결과 네이버 아이디가 있어야 합니다.")
            : NoticeAsync(vault, "피시방에서 확인이 필요합니다 · " + step, "피시방 세팅 앱이 ‘" + step + "’에서 직접 확인이 필요해 기다리고 있습니다. 자리에서 화면을 확인해 주세요.", token)); this.cloudVault = cloudVault ?? new CloudVaultSetup(CloudVaultPaths.Current, new CloudVaultSystem(CloudVaultPaths.Current), downloads, new GoogleDriveSignIn(OfficialDownloads.DefaultHttp)); this.store = store; this.stepRunner = stepRunner; this.loginProbe = loginProbe; this.loginCleanup = loginCleanup; anyDesk = new AnyDeskState(store); }

    public async Task RunAsync(VaultData vault, bool onlyFailed, CancellationToken token)
    {
        if (Journal == null || Journal.Cleaned)
        {
            Journal = new SessionJournal(); store.Save(Journal); phoneNotices = 0;
            browser = new BrowserAutomation(Journal, store, message => Logged?.Invoke(message));
        }
        // A vault may have been edited before an old session was resumed. An opaque
        // revision detects that without storing a password or a password hash here.
        if (vault.AnyDeskSettingsRevision.Length > 0 && Journal.AnyDeskSettingsRevision != vault.AnyDeskSettingsRevision)
        {
            Journal.AnyDeskSettingsRevision = vault.AnyDeskSettingsRevision;
            Journal.AnyDeskConnectionRequested = false; Journal.AnyDeskRememberLoginApplied = false; Journal.AnyDeskRememberLoginRequested = false;
            Update("anydesk", StepState.Pending, "보관함의 변경된 AnyDesk 설정으로 연결을 준비합니다.");
        }
        login = Task.CompletedTask;
        foreach (var step in SetupCatalog.Steps)
        {
            if (onlyFailed && Journal.Steps.GetValueOrDefault(step.Id) is StepState.Completed or StepState.UserConfirmed or StepState.Skipped) continue;
            if (token.IsCancellationRequested) break;
            if (step.Id is not "brave" and not "cloudvault" and not "anydesk" && Journal.Steps.GetValueOrDefault("brave") != StepState.Completed)
            { Update(step.Id, StepState.Failed, "Brave 준비 후 다시 시도해 주세요."); continue; }
            var (stop, later) = await RunStepToEndAsync(step.Id, vault, null, step.Id == "google", token);
            // Google asks for a person: CloudVault and AnyDesk do not have to wait for that answer.
            if (later != null) login = RunStepToEndAsync(step.Id, vault, later, false, token);
            if (stop) break;
        }
        await login;
        Logged?.Invoke("세팅 처리가 끝났습니다. 각 항목의 완료·건너뜀·실패 상태를 확인해 주세요.");
    }

    /// <summary>One step with everything the user has to answer in it. With <paramref name="mayGoOn"/> a check by the service comes back as Later instead.</summary>
    private async Task<(bool Stop, UserActionRequiredException? Later)> RunStepToEndAsync(string id, VaultData vault, UserActionRequiredException? question, bool mayGoOn, CancellationToken token)
    {
        try
        {
            while (true)
            {
                if (question == null)
                {
                    // Everything but CloudVault types or clicks, so only one of those runs at a time.
                    bool types = id != "cloudvault";
                    if (types) await keyboard.WaitAsync(token);
                    try
                    {
                        bool resume = Journal!.Steps.GetValueOrDefault(id) == StepState.WaitingForUser;
                        Update(id, StepState.Running, resume ? "완료 여부를 다시 확인하고 있습니다." : "준비하고 있습니다.");
                        await RunStepWithLoginScreenRecoveryAsync(id, vault, resume, token);
                        break;
                    }
                    catch (UserActionRequiredException ex) { question = ex; Record(id, ex.Reason); }
                    finally { if (types) keyboard.Release(); }
                    if (mayGoOn && question.Reason is UserActionReason.Challenge or UserActionReason.AutomationBlocked)
                        return (false, new UserActionRequiredException(question.Message + " 그동안 CloudVault와 AnyDesk는 계속 준비합니다.", question.LoginInputPending, question.Reason));
                }
                var choice = await AskUserAsync(id, vault, question, token);
                question = null;
                token.ThrowIfCancellationRequested();
                if (choice == Continuation.Skip) { Update(id, StepState.Skipped, "사용자가 이 단계를 건너뛰었습니다."); break; }
                if (choice == Continuation.ConfirmLogin)
                { Update(id, StepState.UserConfirmed, "사용자가 전용 Brave에서 로그인 완료를 직접 확인했습니다."); break; }
                if (choice == Continuation.LoginDetected)
                {
                    Update(id, StepState.Completed, "로그인 완료를 자동으로 확인했습니다.");
                    await VerifiedLoginCleanup.RunAsync(ct => loginCleanup != null ? loginCleanup(ct)
                        : stepRunner == null ? browser!.DismissPasswordSavePromptAsync(ct) : Task.CompletedTask,
                        message => Logged?.Invoke(message), token);
                    break;
                }
            }
            if (Journal!.Steps.GetValueOrDefault(id) == StepState.Running) Update(id, StepState.Completed, "준비 완료");
        }
        catch (OperationCanceledException) { Update(id, StepState.Cancelled, "중단했습니다. 해제 및 정리로 임시 환경을 제거할 수 있습니다."); return (true, null); }
        catch (Exception ex) { Update(id, StepState.Failed, SafeMessage(ex)); }
        return (false, null);
    }

    private void Record(string id, UserActionReason reason) => AutomationDiagnostics.Append(store.SessionPath(Journal!), Journal!.BraveExecutable,
        id is "google" or "naver" ? AutomationStage.LoginWait : SetupCatalog.Extensions.ContainsKey(id) ? AutomationStage.Extension : AutomationStage.Setup,
        id is "google" or "naver" ? BrowserRule.AccountEvidenceV1 : SetupCatalog.Extensions.ContainsKey(id) ? BrowserRule.StoreAddV1 : BrowserRule.WorkflowV1,
        reason switch
        {
            UserActionReason.AmbiguousScreen => AutomationFailure.AmbiguousCandidates,
            UserActionReason.Challenge => AutomationFailure.Challenge,
            UserActionReason.AutomationBlocked => AutomationFailure.AutomationBlocked,
            UserActionReason.UnsafeTarget => AutomationFailure.UnsafeTarget,
            _ => AutomationFailure.UserActionRequired
        });

    /// <summary>Waits for the user's answer to one question; a second question waits for its turn.</summary>
    private async Task<Continuation> AskUserAsync(string id, VaultData vault, UserActionRequiredException question, CancellationToken token)
    {
        await attention.WaitAsync(token);
        try
        {
            var pending = continuation = new TaskCompletionSource<Continuation>(TaskCreationOptions.RunContinuationsAsynchronously);
            WaitingStepId = id; WaitingForCheck = question.Reason is UserActionReason.Challenge or UserActionReason.AutomationBlocked;
            Update(id, StepState.WaitingForUser, question.Message);
            WaitingChanged?.Invoke(true);
            using var answered = CancellationTokenSource.CreateLinkedTokenSource(token);
            var monitor = !pending.Task.IsCompleted && (id is "naver" or "google") && (stepRunner == null || loginProbe != null)
                ? MonitorLoginAsync(id, pending, question, answered.Token) : Task.CompletedTask;
            var phone = TellPhoneAsync(id, vault, answered.Token);
            var front = id is "naver" or "google" && stepRunner == null && browser != null ? browser.StayInFrontAsync(answered.Token) : Task.CompletedTask;
            try { return await pending.Task.WaitAsync(token); }
            finally
            {
                answered.Cancel();
                try { await monitor; } catch (OperationCanceledException) { }
                try { await phone; } catch (OperationCanceledException) { }
                try { await front; } catch (OperationCanceledException) { }
                continuation = null; WaitingStepId = null; WaitingChanged?.Invoke(false);
            }
        }
        finally { attention.Release(); }
    }

    /// <summary>After <see cref="PhoneAfter"/>, and only while nobody uses this PC. At the seat the sound and the notice are enough.</summary>
    private async Task TellPhoneAsync(string id, VaultData vault, CancellationToken token)
    {
        if (tellPhone == null || phoneNotices >= MostPhoneNotices) return;
        var waited = System.Diagnostics.Stopwatch.StartNew();
        while (waited.Elapsed < PhoneAfter || idle() < PhoneAfter) await Task.Delay(PhoneAfter < TimeSpan.FromSeconds(1) ? 20 : 1000, token);
        phoneNotices++;
        string name = SetupCatalog.Steps.First(step => step.Id == id).Name;
        var problem = await tellPhone(vault, name, token);
        Logged?.Invoke(problem ?? "자리를 비우신 것 같아 네이버 메일로도 알렸습니다." + (vault.PhoneReady ? "" : " 휴대폰에 알림이 뜨려면 ‘휴대폰 알림 준비’를 한 번 해 두어야 합니다."));
    }

    /// <summary>A notice the user asked for, to see whether it reaches the phone.</summary>
    public Task<string?> TryPhoneAsync(VaultData vault, CancellationToken token) => NoticeAsync(vault, "피시방 세팅 알림 시험", "피시방 세팅 앱의 알림 시험입니다. 이 메일이 휴대폰에 떴다면 준비가 끝났습니다.", token);

    private async Task<string?> NoticeAsync(VaultData vault, string title, string text, CancellationToken token)
    {
        var notice = new PhoneNotice(OfficialDownloads.DefaultHttp, new GoogleDriveSignIn(OfficialDownloads.DefaultHttp));
        var problem = await notice.SendAsync(vault, title, text + " 함께 온 파일은 알림용 빈 파일이며 앱이 곧 지웁니다.", token);
        // Google writes the mail when the file is shared; the file itself is not needed for long.
        if (problem == null) _ = Task.Run(async () => { await Task.Delay(TimeSpan.FromSeconds(45)); await notice.RemoveAsync(vault, CancellationToken.None); });
        return problem;
    }

    /// <summary>Shows the screen on which the user has to answer. False when that is the app's own window.</summary>
    public bool ShowWaitingScreen() => WaitingStepId is { } id && id is not "cloudvault" and not "anydesk" && browser?.Show() == true;

    public void Continue(bool retry) => continuation?.TrySetResult(retry ? Continuation.Retry : Continuation.Skip);

    public bool ConfirmLogin() => WaitingStepId is "naver" or "google" && continuation?.TrySetResult(Continuation.ConfirmLogin) == true;

    public void QueueAnyDeskReconnect()
    {
        if (Journal == null || Journal.Cleaned || continuation != null) throw new SetupException("진행 중인 세팅을 마친 뒤 AnyDesk 다시 연결을 눌러 주세요.");
        Journal.AnyDeskConnectionRequested = false; Journal.AnyDeskRememberLoginApplied = false; Journal.AnyDeskRememberLoginRequested = false;
        Update("anydesk", StepState.Pending, "사용자가 AnyDesk 다시 연결을 요청했습니다. 기존 연결을 종료하지 않고 새 연결 요청을 준비합니다.");
    }

    public void RetrySkippedSteps()
    {
        if (Journal == null || Journal.Cleaned) return;
        if (continuation != null) throw new SetupException("진행 중인 세팅을 중단한 뒤 건너뛴 항목을 다시 시도해 주세요.");
        foreach (var id in Journal.Steps.Where(step => step.Value == StepState.Skipped).Select(step => step.Key).ToArray())
            Update(id, StepState.Pending, "건너뛴 항목을 다시 시도합니다.");
    }

    public void ResumeSession(string id)
    {
        if (Journal is { Cleaned: false } || continuation != null) throw new SetupException("이미 진행 중인 세션이 있습니다.");
        var recovered = store.Load(id);
        if (recovered.Cleaned) throw new SetupException("이미 정리한 세션은 이어갈 수 없습니다.");
        Journal = recovered;
        browser = new BrowserAutomation(recovered, store, message => Logged?.Invoke(message));
        foreach (var step in SetupCatalog.Steps)
        {
            var state = recovered.Steps.GetValueOrDefault(step.Id);
            if (state is StepState.Running or StepState.WaitingForUser or StepState.Cancelled) state = StepState.Pending;
            // Browser sessions may expire between app launches. Recheck their current state while
            // preserving the submission phase, so recovery never resubmits a password for 2FA.
            if ((step.Id is "naver" or "google") && (state is StepState.Completed or StepState.UserConfirmed)) state = StepState.Pending;
            if (step.Id == "anydesk" && !recovered.AnyDeskConnectionRequested) state = StepState.Pending;
            // CloudVault's previews may have been switched on since, and its sign-in may have ended.
            if (step.Id == "cloudvault" && state is StepState.Completed) state = StepState.Pending;
            Update(step.Id, state, state is StepState.Completed or StepState.UserConfirmed ? "이전 세션에서 완료했습니다." : "이전 세션을 이어서 확인합니다.");
        }
        Logged?.Invoke("이전 전용 브라우저와 설치 상태를 이어갑니다.");
    }

    private async Task MonitorLoginAsync(string id, TaskCompletionSource<Continuation> pending, UserActionRequiredException question, CancellationToken token)
    {
        // Once the user has answered the service's check, the app enters what is still missing by itself. A refused browser is not tried again.
        bool check = question.Reason == UserActionReason.Challenge && question.LoginInputPending, goOn = false;
        var window = check ? TimeSpan.FromHours(1) : AuthenticationWaiter.AutomaticWindow;
        bool confirmed = await AuthenticationWaiter.WaitAsync(async probeToken =>
        {
            try
            {
                if (check && (loginReady != null ? await loginReady(id, probeToken) : browser != null && await browser.ChallengePassedAsync(id == "google", probeToken)))
                    return goOn = true;
                return loginProbe != null ? await loginProbe(id, probeToken)
                    : await browser!.VerifyLoginAsync(id == "google", probeToken, allowFocus: false);
            }
            catch (Exception ex) when (ex is UserActionRequiredException or SetupException or System.Windows.Automation.ElementNotAvailableException or System.Runtime.InteropServices.COMException or InvalidOperationException)
            { return false; }
        }, window, TimeSpan.FromSeconds(check ? 1 : 2), token);
        if (confirmed) pending.TrySetResult(goOn ? Continuation.Retry : Continuation.LoginDetected);
        else if (!token.IsCancellationRequested && WaitingStepId == id)
            Update(id, StepState.WaitingForUser, question.LoginInputPending
                ? "로그인 자동 입력이 아직 완료되지 않았습니다. 전용 Brave의 이메일·비밀번호 화면을 확인한 뒤 ‘다시 확인’을 눌러 주세요. 추가 인증 단계로 판정하지 않았습니다."
                : "10분 동안 자동 확인했습니다. 인증을 계속 완료한 뒤 ‘다시 확인’을 누를 수 있습니다. 비밀번호 수정도 가능합니다.");
    }

    public void UpdateVault(VaultData previous, VaultData updated)
    {
        if (Journal == null || Journal.Cleaned) return;
        if (continuation != null) throw new SetupException("세팅을 중단한 뒤 비밀번호를 수정해 주세요.");
        if (previous.Naver.UserName != updated.Naver.UserName || previous.Google.UserName != updated.Google.UserName)
            throw new SetupException("다른 아이디로 로그인하려면 새 보관함과 새 세션을 사용해 주세요.");
        foreach (var (id, before, after) in new[] { ("naver", previous.Naver, updated.Naver), ("google", previous.Google, updated.Google) })
        {
            if (before == after) continue;
            Journal.LoginPhases.Remove(id);
            Update(id, StepState.Pending, "비밀번호를 수정했습니다. 변경·실패 항목 재시도로 다시 로그인할 수 있습니다.");
        }
        if (AnyDeskTarget.Normalize(previous.AnyDeskAddress) != AnyDeskTarget.Normalize(updated.AnyDeskAddress) ||
            previous.AnyDeskPassword != updated.AnyDeskPassword || previous.AnyDeskRememberLogin != updated.AnyDeskRememberLogin)
        {
            Journal.AnyDeskConnectionRequested = false;
            Journal.AnyDeskRememberLoginApplied = false; Journal.AnyDeskRememberLoginRequested = false;
            Update("anydesk", StepState.Pending, "AnyDesk 주소·접속 비밀번호·자동 로그인 설정을 수정했습니다. 다시 시도하면 변경한 설정으로 연결을 요청합니다.");
        }
        if (!CloudVaultConnection.Same(previous.CloudVault, updated.CloudVault))
            Update("cloudvault", StepState.Pending, "CloudVault 연결을 수정했습니다. 다시 시도하면 변경한 연결로 준비합니다.");
        store.Save(Journal);
    }

    private async Task RunStepWithLoginScreenRecoveryAsync(string id, VaultData vault, bool resume, CancellationToken token)
    {
        for (int attempt = 0; ; attempt++)
        {
            try { await RunStepAsync(id, vault, resume, token); return; }
            catch (Exception ex) when (SetupCatalog.Extensions.ContainsKey(id) &&
                ex is System.Windows.Automation.ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                AutomationDiagnostics.Append(store.SessionPath(Journal!), Journal!.BraveExecutable, AutomationStage.Extension,
                    BrowserRule.StoreAddV1, AutomationFailure.UnsupportedStructure, attempt + 1);
                throw new UserActionRequiredException("확장 스토어 화면이 반복해서 바뀌어 자동 설치를 확인하지 못했습니다. 전용 Brave에서 해당 확장을 직접 설치한 뒤 ‘다시 확인’을 눌러 주세요.");
            }
            catch (System.Windows.Automation.ElementNotAvailableException) when (id is "naver" or "google")
            {
                bool inputPending = Journal!.LoginPhases.GetValueOrDefault(id) < 2;
                AutomationDiagnostics.Append(store.SessionPath(Journal), Journal.BraveExecutable, AutomationStage.LoginWait,
                    BrowserRule.AccountEvidenceV1, AutomationFailure.ScreenReplaced, attempt + 1);
                if (inputPending && attempt < 3)
                {
                    Update(id, StepState.Running, "로그인 화면이 전환되어 입력 준비를 자동으로 다시 확인합니다. 비밀번호는 아직 제출하지 않았습니다.");
                    await Task.Delay(500, token);
                    continue;
                }
                throw new UserActionRequiredException("로그인 화면이 전환되어 현재 상태를 다시 확인하고 있습니다. 로그인 실패로 판정하지 않았습니다. 전용 Brave에서 필요한 인증만 완료해 주세요.",
                    loginInputPending: inputPending);
            }
        }
    }

    private async Task RunStepAsync(string id, VaultData vault, bool resume, CancellationToken token)
    {
        if (stepRunner != null) { await stepRunner(id, vault, resume, token); return; }
        if (SetupCatalog.Extensions.TryGetValue(id, out var extensionId))
        { await browser!.InstallExtensionAsync(extensionId, resume, token); return; }
        switch (id)
        {
            case "brave": await PrepareBraveAsync(token); break;
            case "browserdefaults": await browser!.ConfigureGoogleDefaultsAsync(token); break;
            case "naver":
            case "google":
                var credentials = id == "google" ? vault.Google : vault.Naver;
                if (!credentials.IsConfigured) { Update(id, StepState.Skipped, "보관함에 계정이 등록되지 않았습니다."); break; }
                await browser!.LoginAsync(id == "google", credentials, () => store.Save(Journal!), token);
                Update(id, StepState.Completed, "로그인 완료를 자동으로 확인했습니다."); break;
            case "cloudvault":
                if (vault.CloudVault == null)
                { Update(id, StepState.Skipped, "보관함에 CloudVault 연결이 없습니다. 집 PC에서 ‘비밀번호·주소 수정’의 ‘이 PC의 CloudVault 연결 가져오기’로 등록할 수 있습니다."); break; }
                var drive = await PrepareCloudVaultAsync(vault.CloudVault, token);
                Update(id, StepState.Completed, "설치 · Google 연결 확인 · 썸네일과 미리보기 모두 꺼짐 · " + (drive == null ? "드라이브 연결 안 됨" : drive + " 연결")); break;
            case "anydesk":
                await PrepareAnyDeskAsync(vault.AnyDeskAddress, vault.AnyDeskPassword, vault.AnyDeskRememberLogin, token);
                Update(id, StepState.Completed, !Journal!.AnyDeskConnectionRequested ? "AnyDesk 준비 완료 · 자동 연결 사용 안 함"
                    : Journal.AnyDeskRememberLoginRequested && !Journal.AnyDeskRememberLoginApplied ? "연결 요청 완료 · 자동 로그인 선택 전달(상태 자동 확인 불가)"
                    : vault.AnyDeskRememberLogin && !Journal.AnyDeskRememberLoginApplied ? "연결 요청 완료 · 자동 로그인 체크는 확인되지 않았습니다."
                    : Journal.AnyDeskRememberLoginApplied ? "연결 요청과 자동 로그인 체크를 확인했습니다."
                    : vault.AnyDeskPassword.Length > 0 ? "접속 비밀번호 자동 전달 · 연결 요청 완료" : "연결 요청 완료 · 필요한 인증은 AnyDesk에서 직접 진행해 주세요.");
                break;
        }
    }

    private void Update(string id, StepState state, string message)
    {
        lock (Journal!) { Journal.Steps[id] = state; Journal.StepMessages[id] = message; }
        store.Save(Journal);
        Updated?.Invoke(new StepUpdate(id, state, message));
    }

    private async Task PrepareBraveAsync(CancellationToken token)
    {
        var j = Journal!;
        var workFolder = store.SessionPath(j);
        var disk = new DriveInfo(Path.GetPathRoot(workFolder)!);
        if (disk.AvailableFreeSpace < 2048L * 1024 * 1024)
            throw new SetupException("작업 드라이브에 2 GB 이상의 여유 공간이 필요합니다.");
        var writeTest = PathSafety.Child(workFolder, "write-check.tmp");
        await File.WriteAllTextAsync(writeTest, "", token); File.Delete(writeTest);
        string? existing = ProcessTools.FindBrave();
        if (existing == null)
        {
            // Not installed: an installation brings an updater, scheduled tasks and a question about the taskbar, and leaves
            // folders behind that make the next session take Brave for the PC's own.
            j.OwnsBraveRegistry = true; store.Save(j);
            existing = PathSafety.Child(workFolder, "Brave\\brave.exe");
            if (!File.Exists(existing))
            {
                var archive = await downloads.BraveAsync(Path.Combine(workFolder, "Downloads"), m => Updated?.Invoke(new StepUpdate("brave", StepState.Running, m)), token);
                Updated?.Invoke(new StepUpdate("brave", StepState.Running, "Brave를 이번 세션 폴더에 풀고 있습니다."));
                await PathSafety.DeleteTreeAsync(workFolder, "Brave.part");
                await Task.Run(() => ZipFile.ExtractToDirectory(archive, PathSafety.Child(workFolder, "Brave.part")), token);
                Directory.Move(PathSafety.Child(workFolder, "Brave.part"), PathSafety.Child(workFolder, "Brave"));
                File.Delete(archive);
                if (!File.Exists(existing)) throw new SetupException("Brave 실행 파일을 찾지 못했습니다. 다시 시도해 주세요.");
                Logged?.Invoke("Brave를 설치하지 않고 이번 세션 폴더에서 실행합니다. 정리할 때 폴더째 지웁니다.");
            }
        }
        WindowsSecurity.VerifyPublisher(existing, true);
        j.BraveExecutable = existing; store.Save(j);
        token.ThrowIfCancellationRequested();
        browser ??= new BrowserAutomation(j, store, message => Logged?.Invoke(message));
        await browser.StartAsync(token);
        if (j.BrowserShortcut == null)
            try
            {
                j.BrowserShortcut = DesktopShortcut.Create(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), existing, BrowserAutomation.Arguments(Path.Combine(workFolder, "Profile")));
                store.Save(j);
                if (j.BrowserShortcut != null) Logged?.Invoke("브라우저 창을 닫았다면 바탕 화면의 ‘내 Brave’로 다시 여세요. 정리할 때 함께 지웁니다.");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Runtime.InteropServices.COMException) { /* The browser itself is open. */ }
    }

    private async Task<string?> PrepareCloudVaultAsync(CloudVaultConnection connection, CancellationToken token)
    {
        var j = Journal!;
        // Google's page opens as a tab of the dedicated browser, where the user is signed in and answers it.
        Func<string, CancellationToken, Task>? open = j.Steps.GetValueOrDefault("brave") != StepState.Completed || j.BraveExecutable == null ? null : async (url, ct) =>
        {
            browser ??= new BrowserAutomation(j, store, message => Logged?.Invoke(message));
            await login.WaitAsync(ct); // The user is answering in that browser: no second page over the first.
            await browser.StartAsync(ct);
            using var process = ProcessTools.Start(j.BraveExecutable, "--user-data-dir=" + Path.Combine(store.SessionPath(j), "Profile"), url);
        };
        return await cloudVault.PrepareAsync(j, connection, Path.Combine(store.SessionPath(j), "Downloads"), open,
            m => Updated?.Invoke(new StepUpdate("cloudvault", StepState.Running, m)), m => Logged?.Invoke(m), () => store.Save(j), token);
    }

    private async Task PrepareAnyDeskAsync(string address, string password, bool remember, CancellationToken token)
    {
        if (AnyDeskState.IsRunning())
        {
            Logged?.Invoke("실행 중인 AnyDesk를 그대로 사용합니다. 해당 프로세스는 해제 시 종료하지 않습니다.");
            if (AnyDeskTarget.Normalize(address).Length > 0 && !Journal!.AnyDeskConnectionRequested)
            {
                var running = ProcessTools.FindRunningAnyDesk() ?? ProcessTools.FindAnyDesk()
                    ?? throw new SetupException("실행 중인 AnyDesk의 파일 위치를 확인하지 못했습니다.");
                WindowsSecurity.VerifyPublisher(running, false);
                await RequestAnyDeskAsync(running, address, password, remember, token);
            }
            return;
        }
        var j = Journal!;
        var executable = ProcessTools.FindAnyDesk() ?? await downloads.AnyDeskAsync(Path.Combine(store.SessionPath(j), "Downloads"),
            m => Updated?.Invoke(new StepUpdate("anydesk", StepState.Running, m)), token);
        WindowsSecurity.VerifyPublisher(executable, false);
        if (!j.AnyDeskSnapshotTaken) j.AnyDeskAdded = anyDeskTraces.Absent();
        anyDesk.Capture(j);
        using var process = ProcessTools.Start(executable);
        lock (j) j.Processes.Add(ProcessTools.Track(process));
        store.Save(j);
        await Task.Delay(2000, token);
        if (process.HasExited && !AnyDeskState.IsRunning()) throw new SetupException("AnyDesk 실행을 확인하지 못했습니다. 매장 실행 정책을 확인해 주세요.");
        await RequestAnyDeskAsync(executable, address, password, remember, token);
    }

    private async Task RequestAnyDeskAsync(string executable, string address, string password, bool remember, CancellationToken token)
    {
        bool canRemember = remember;
        if (remember && !Journal!.AnyDeskSnapshotTaken)
        {
            try { anyDesk.Capture(Journal); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SetupException)
            {
                canRemember = false;
                Logged?.Invoke("기존 AnyDesk 설정 백업을 완료하지 못해 자동 로그인 체크는 생략합니다. 기존 연결과 설정은 유지합니다.");
            }
        }
        var existingDialogs = canRemember ? AnyDeskAutomation.CaptureExistingDialogs(executable) : null;
        if (await AnyDeskSessionRequest.LaunchWithAuthenticationAsync(Journal!, address, password, canRemember,
            (arguments, input, ct) => ProcessTools.StartWithInputAsync(executable, arguments, input, ct),
            (checkpoint, ct) => AnyDeskAutomation.AuthenticateAsync(executable, address, password, TimeSpan.FromSeconds(30), checkpoint, ct, existingDialogs),
            () => store.Save(Journal!), token))
        {
            Logged?.Invoke("집 PC AnyDesk 주소 " + AnyDeskTarget.Normalize(address) + "로 연결을 요청했습니다.");
            if (password.Length > 0 && (!canRemember || Journal!.AnyDeskRememberLoginRequested))
                Logged?.Invoke("보관함의 AnyDesk 접속 비밀번호를 자동 전달했습니다. 추가 승인이 표시되면 직접 완료해 주세요.");
            if (canRemember)
                Logged?.Invoke(Journal!.AnyDeskRememberLoginApplied ? "AnyDesk ‘다음부터 자동 로그인’ 체크 상태를 확인했습니다."
                    : Journal.AnyDeskRememberLoginRequested ? "AnyDesk ‘나중에 자동 로그인’ 선택 동작을 전달했습니다. 이 버전은 체크 상태를 자동으로 읽을 수 없습니다."
                    : "새 인증 창을 찾지 못했습니다. 이미 자동 연결됐는지 AnyDesk 화면을 확인해 주세요. 기존 연결은 유지합니다.");
        }
    }

    public async Task<List<string>> CleanupAsync(IEnumerable<SessionJournal> sessions)
    {
        var errors = new List<string>();
        foreach (var session in sessions)
        {
            var localErrors = new List<string>();
            var root = store.SessionPath(session);
            string profile = Path.Combine(root, "Profile"), portableAnyDesk = Path.Combine(root, "Downloads", "AnyDesk.exe");
            // A closing launcher can leave/restart a background process. Discover,
            // checkpoint, and drain again before restoring config or deleting exe.
            for (int pass = 0; pass < 3; pass++)
            {
                foreach (var orphan in ProcessTools.FindSessionProcesses(profile, portableAnyDesk))
                    if (!session.Processes.Any(p => p.Id == orphan.Id && p.StartedUtcTicks == orphan.StartedUtcTicks)) session.Processes.Add(orphan);
                store.Save(session);
                var stopErrors = new List<string>();
                foreach (var tracked in session.Processes.AsEnumerable().Reverse())
                {
                    try { await ProcessTools.StopOwnedAsync(tracked); }
                    catch (Exception ex) { stopErrors.Add("이번 세션 프로그램 종료: " + SafeMessage(ex)); }
                }
                if (ProcessTools.FindSessionProcesses(profile, portableAnyDesk).Count == 0)
                {
                    await Task.Delay(250);
                    if (ProcessTools.FindSessionProcesses(profile, portableAnyDesk).Count == 0)
                    { localErrors.AddRange(stopErrors); break; }
                }
                if (pass == 2) { localErrors.AddRange(stopErrors); break; }
                await Task.Delay(250);
            }
            bool anyDeskStillRunning = ProcessTools.FindSessionProcesses(profile, portableAnyDesk)
                .Any(p => p.Executable.Equals(portableAnyDesk, StringComparison.OrdinalIgnoreCase));
            if (anyDeskStillRunning)
                localErrors.Add("이번 세션의 AnyDesk가 아직 실행 중입니다. AnyDesk 프로그램을 종료한 뒤 ‘해제 및 정리’를 다시 눌러 주세요. 설정 백업과 실행 파일은 보존했습니다.");
            else
            {
                try { anyDesk.Restore(session); anyDeskTraces.Remove(session.AnyDeskAdded); session.AnyDeskAdded = []; }
                catch (Exception ex) { localErrors.Add("AnyDesk 설정 복구: " + SafeMessage(ex)); }
            }
            var folders = new List<string> { root };
            if (session.CloudVault is { OwnsInstallation: true }) folders.Add(cloudVault.InstallFolder);
            try { localErrors.AddRange(await cloudVault.CleanupAsync(session, Path.Combine(root, "Downloads"), m => Logged?.Invoke(m), () => store.Save(session))); }
            catch (Exception ex) { localErrors.Add("CloudVault 정리: " + SafeMessage(ex)); }
            try { await RemoveOwnedBraveAsync(session); }
            catch (Exception ex) { localErrors.Add("Brave 제거: " + SafeMessage(ex)); }
            foreach (var relative in new[] { "Profile", "Downloads", "Brave", "Brave.part", CloudVaultSetup.MenuFolder })
            {
                if (relative == "Downloads" && anyDeskStillRunning || relative == CloudVaultSetup.MenuFolder && session.CloudVault?.Drive != null) continue;
                try { await PathSafety.DeleteTreeAsync(root, relative); }
                catch (Exception ex) { localErrors.Add(relative + " 정리: " + SafeMessage(ex)); }
            }
            try
            {
                if (session.BrowserShortcut is { } icon && File.Exists(icon)) File.Delete(icon);
                session.BrowserShortcut = null;
                if (session.OwnsBraveRegistry && ProcessTools.FindBrave() == null) ProgramTraces.ForgetBraveRegistry();
                session.OwnsBraveRegistry = false;
                ProgramTraces.ForgetTaskbarMenus(Environment.GetFolderPath(Environment.SpecialFolder.Recent), folders, session.CreatedUtc);
            }
            catch (Exception ex) { localErrors.Add("Windows에 남은 실행 기록 정리: " + SafeMessage(ex)); }
            if (localErrors.Count == 0)
            {
                var unusedSnapshot = PathSafety.Child(root, "anydesk.snapshot");
                if (File.Exists(unusedSnapshot)) File.Delete(unusedSnapshot);
                session.Cleaned = true; store.Save(session);
                if (Journal?.Id == session.Id) { Journal = null; browser = null; }
                Logged?.Invoke("전용 프로필과 임시 환경을 정리했습니다. 원본 보관함과 일반 다운로드 파일은 보존했습니다.");
            }
            else
            {
                store.Save(session);
                localErrors.Add("남은 작업 폴더: " + root);
                errors.AddRange(localErrors);
            }
        }
        return errors;
    }

    private async Task RemoveOwnedBraveAsync(SessionJournal session)
    {
        if (!session.OwnsBraveInstallation) return;
        var root = ProcessTools.BraveUserRoot;
        string exe = PathSafety.Child(root, "Application\\brave.exe");
        if (!File.Exists(exe)) { session.OwnsBraveInstallation = false; store.Save(session); return; }
        var installers = Directory.EnumerateFiles(PathSafety.Child(root, "Application"), "setup.exe", SearchOption.AllDirectories)
            .Where(p => Path.GetFileName(Path.GetDirectoryName(p)) == "Installer").OrderByDescending(p => p, StringComparer.Ordinal).ToArray();
        if (installers.Length == 0) throw new SetupException("공식 제거 프로그램을 찾지 못했습니다. Windows 앱 설정에서 Brave를 제거해 주세요.");
        var uninstaller = PathSafety.Child(root, Path.GetRelativePath(root, installers[0]));
        WindowsSecurity.VerifyPublisher(uninstaller, true);
        using var process = ProcessTools.Start(uninstaller, "--uninstall", "--force-uninstall");
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await process.WaitForExitAsync(timeout.Token);
        if (File.Exists(exe)) throw new SetupException("Brave 제거가 완료되지 않았습니다. 남은 제거 안내를 확인한 뒤 정리를 재시도해 주세요.");
        session.OwnsBraveInstallation = false; store.Save(session);
    }

    public async Task<string> ProbeAsync(CancellationToken token)
    {
        Journal = new SessionJournal(); store.Save(Journal);
        Journal.BraveExecutable = ProcessTools.FindBrave() ?? throw new SetupException("점검할 기존 Brave가 없습니다.");
        store.Save(Journal);
        browser = new BrowserAutomation(Journal, store, message => Logged?.Invoke(message));
        await browser.StartAsync(token);
        return await browser.DiagnosticAsync(token);
    }

    public static string SafeMessage(Exception ex) => ex switch
    {
        SetupException or UserActionRequiredException => ex.Message,
        OperationCanceledException => "시간이 초과되었거나 작업이 중단되었습니다.",
        System.Net.Http.HttpRequestException => "공식 서버에 연결하지 못했습니다. 인터넷 연결을 확인하고 다시 시도해 주세요.",
        UnauthorizedAccessException => "파일 접근 또는 실행이 차단되었습니다. 매장 정책과 파일 권한을 확인해 주세요.",
        IOException => "파일이 사용 중이거나 저장 공간이 부족합니다. 관련 프로그램을 닫고 다시 시도해 주세요.",
        System.Windows.Automation.ElementNotAvailableException => "화면이 바뀌었습니다. 전용 Brave에서 작업을 완료한 뒤 다시 확인해 주세요.",
        _ => "자동 처리를 완료하지 못했습니다. 해당 프로그램의 화면을 확인한 뒤 다시 시도해 주세요."
    };
}
