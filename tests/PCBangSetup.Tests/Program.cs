using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using PCBangSetup.App.Services;
using PCBangSetup.Core;

if (args.Length == 2 && args[0] == "--probe-progress-overlay") return await ProgressOverlayProbe.RunAsync(args[1]);

// Installs and removes the real CloudVault: for an empty Windows Sandbox, refused on a PC that has one.
if (args.Length == 2 && args[0] == "--probe-cloudvault-step") return await CloudVaultProbe.RunAsync(args[1]);

if (args.Length == 2 && args[0] == "--probe-full-cycle") return await FullCycleProbe.RunAsync(args[1]);
if (args.Length == 2 && args[0] == "--probe-phone-guide") return await PhoneGuideProbe.RunAsync(args[1]);
if (args.Length == 2 && args[0] == "--probe-letters") return await LetterProbe.RunAsync(args[1]);
if (args.Length == 2 && args[0] == "--probe-drive") return await FullCycleProbe.RunDriveAsync(args[1]);

if (args.Length == 1 && args[0] == "--probe-semantic-v16") return await SemanticBrowserProbe.RunAsync();
if (args.Length == 2 && args[0] == "--cleanup-semantic-probe") return await SemanticBrowserProbe.CleanupAsync(args[1]);

if (args.Length == 1 && args[0] == "--probe-chzzk-entry")
{
    var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCBangSetup");
    var localStore = new JournalStore(Path.Combine(localRoot, "Sessions"), WindowsSecurity.JournalKey(localRoot));
    var journal = new SessionJournal { BraveExecutable = ProcessTools.FindBrave() ?? throw new InvalidOperationException("Brave is not installed.") };
    WindowsSecurity.VerifyPublisher(journal.BraveExecutable, true); localStore.Save(journal);
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    try
    {
        var browser = new BrowserAutomation(journal, localStore, Console.WriteLine);
        await browser.StartAsync(stop.Token);
        var page = await browser.PrepareNaverLoginAsync(stop.Token);
        Console.WriteLine($"Fresh CHZZK entry: {page}; credentialsSubmitted=False; manualRetry=False");
        return page == NaverLoginPage.FormReady ? 0 : 1;
    }
    finally
    {
        // Only this newly created, credential-free probe session is removed.
        var errors = await new SetupCoordinator(localStore).CleanupAsync([journal]);
        Console.WriteLine("Entry probe cleanup succeeded=" + (errors.Count == 0));
    }
}

if (args.Length == 2 && args[0] == "--stdin-probe")
{
    Console.InputEncoding = new UTF8Encoding(false);
    string value = await Console.In.ReadLineAsync() ?? "";
    string rest = await Console.In.ReadToEndAsync();
    // Publish the marker only after the writer has closed its handle.
    // File.Exists alone can otherwise race an in-progress write on Windows.
    string pending = args[1] + ".pending";
    await File.WriteAllTextAsync(pending, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))) + "\n" + (rest.Length == 0));
    File.Move(pending, args[1]);
    return 0;
}

if (args.Length == 1 && args[0] == "--diagnose-anydesk-controls")
{
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    Console.WriteLine(await AnyDeskAutomation.DiagnoseAsync(stop.Token));
    return 0;
}

if (args.Length == 1 && args[0] == "--process-tracking-child")
{
    await Task.Delay(1000);
    return 0;
}

if (args.Length == 2 && args[0] == "--check-extension-profile")
{
    foreach (var extension in SetupCatalog.Extensions)
        Console.WriteLine(extension.Key + ": " + BrowserDetection.ReadExtension(args[1], extension.Value));
    return 0;
}

if (args.Length == 1 && args[0] == "--verify-installed-signatures")
{
    foreach (var (name, path, brave) in new[] { ("Brave", ProcessTools.FindBrave(), true), ("AnyDesk", ProcessTools.FindAnyDesk() ?? ProcessTools.FindRunningAnyDesk(), false) })
    {
        if (path == null) { Console.WriteLine(name + ": not installed"); continue; }
        try { WindowsSecurity.VerifyPublisher(path, brave); Console.WriteLine(name + ": official publisher signature verified"); }
        catch (Exception ex) { Console.WriteLine(name + ": " + SetupCoordinator.SafeMessage(ex)); return 1; }
    }
    return 0;
}

var tests = new List<(string Name, Func<Task> Run)>();
if (args.Length == 2 && args[0] is "--diagnose-session-settings" or "--verify-session-google-defaults" or "--verify-session-pip")
{
    var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCBangSetup");
    var localStore = new JournalStore(Path.Combine(localRoot, "Sessions"), WindowsSecurity.JournalKey(localRoot));
    var journal = localStore.Load(args[1]);
    if (journal.Cleaned) throw new InvalidOperationException("The session is cleaned.");
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    var browser = new BrowserAutomation(journal, localStore, Console.WriteLine);
    if (args[0] == "--verify-session-pip")
    {
        await browser.InstallExtensionAsync(SetupCatalog.PipId, false, stop.Token);
        bool enabled = await browser.ExtensionInstalledAsync(SetupCatalog.PipId, stop.Token);
        Console.WriteLine("Google PiP installed and enabled=" + enabled + "; credentialsSubmitted=False");
        return enabled ? 0 : 1;
    }
    if (args[0] == "--verify-session-google-defaults")
    {
        try { await browser.ConfigureGoogleDefaultsAsync(stop.Token); Console.WriteLine("Google home and normal-window search were verified through the product settings flow; credentialsSubmitted=False"); }
        catch (Exception ex) { Console.WriteLine(SetupCoordinator.SafeMessage(ex)); Console.WriteLine(await browser.SettingsDiagnosticAsync(stop.Token)); return 1; }
    }
    else Console.WriteLine(await browser.SettingsDiagnosticAsync(stop.Token));
    return 0;
}
if (args.Length == 3 && args[0] == "--verify-session-login" && args[2] is "naver" or "google")
{
    var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCBangSetup");
    var localStore = new JournalStore(Path.Combine(localRoot, "Sessions"), WindowsSecurity.JournalKey(localRoot));
    var journal = localStore.Load(args[1]);
    if (journal.Cleaned) throw new InvalidOperationException("The session is cleaned.");
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(25));
    bool verified = await new BrowserAutomation(journal, localStore).VerifyLoginAsync(args[2] == "google", stop.Token, navigateToService: true);
    Console.WriteLine($"Service={args[2]}; verifiedLogin={verified}; credentialsSubmitted=False");
    return verified ? 0 : 1;
}
if (args.Length is 1 or 2 && args[0] == "--probe-service-tabs")
{
    var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCBangSetup");
    var localStore = new JournalStore(Path.Combine(localRoot, "Sessions"), WindowsSecurity.JournalKey(localRoot));
    var journal = args.Length == 2 ? localStore.Load(args[1]) : new SessionJournal { BraveExecutable = ProcessTools.FindBrave() };
    if (journal.Cleaned || journal.BraveExecutable == null) throw new InvalidOperationException("No active Brave test session.");
    WindowsSecurity.VerifyPublisher(journal.BraveExecutable, true); localStore.Save(journal);
    using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(90));
    var browser = new BrowserAutomation(journal, localStore);
    await browser.StartAsync(stop.Token); journal.Steps["brave"] = StepState.Completed; localStore.Save(journal);
    Console.WriteLine("Tab probe session=" + journal.Id);
    foreach (bool google in new[] { false, true, false, true })
    {
        await browser.EnsureServiceTabAsync(google, stop.Token);
        Console.WriteLine(await browser.ServiceTabsDiagnosticAsync(stop.Token));
    }
    return 0; // Keep the two public viewing pages open; no credentials used.
}
if (args.Length == 2 && args[0] == "--diagnose-session-cleanup")
{
    var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCBangSetup");
    var localStore = new JournalStore(Path.Combine(localRoot, "Sessions"), WindowsSecurity.JournalKey(localRoot));
    var journal = localStore.Load(args[1]);
    string root = localStore.SessionPath(journal);
    var found = ProcessTools.FindSessionProcesses(Path.Combine(root, "Profile"), Path.Combine(root, "Downloads", "AnyDesk.exe"));
    Console.WriteLine($"Session process discovery: {found.Count}; AnyDesk: {found.Count(p => Path.GetFileName(p.Executable).Equals("AnyDesk.exe", StringComparison.OrdinalIgnoreCase))}; cleaned={journal.Cleaned}; snapshotPending={journal.AnyDeskSnapshotTaken}");
    return 0;
}
if (args.Length == 2 && args[0] is "--diagnose-session-browser" or "--diagnose-session-store")
{
    var localRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCBangSetup");
    var localStore = new JournalStore(Path.Combine(localRoot, "Sessions"), WindowsSecurity.JournalKey(localRoot));
    var localJournal = localStore.Load(args[1]);
    if (localJournal.Cleaned) throw new InvalidOperationException("The selected session is already cleaned.");
    using var diagnosticStop = new CancellationTokenSource(TimeSpan.FromSeconds(15));
    var automation = new BrowserAutomation(localJournal, localStore);
    Console.WriteLine(args[0] == "--diagnose-session-store"
        ? await automation.ExtensionDiagnosticAsync(diagnosticStop.Token)
        : await automation.LoginDiagnosticAsync(diagnosticStop.Token));
    return 0;
}
void Test(string name, Action run) => tests.Add((name, () => { run(); return Task.CompletedTask; }));
void AsyncTest(string name, Func<Task> run) => tests.Add((name, run));
void Check(bool result, string message = "Assertion failed") { if (!result) throw new Exception(message); }
void Throws<T>(Action action) where T : Exception
{
    try { action(); } catch (T) { return; }
    throw new Exception("Expected " + typeof(T).Name);
}
var testRoot = Path.Combine(Path.GetTempPath(), "PCBangSetup-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(testRoot);
string Area() { var path = PathSafety.Child(testRoot, Guid.NewGuid().ToString("N")); Directory.CreateDirectory(path); return path; }
JournalStore Store(string area) => new(Path.Combine(area, "Sessions"), RandomNumberGenerator.GetBytes(32));
const string password = "테스트용-보관함-암호-1234";
var data = new VaultData { Name = "테스트 세팅", Naver = new Credentials("naver-test", "Naver-secret-123"), Google = new Credentials("test@example.test", "Google-secret-456"), AnyDeskPassword = "AnyDesk-synthetic-test-secret", AnyDeskRememberLogin = true };
var vault = new VaultService();
var encrypted = vault.Encrypt(data, password);

Test("Progress treats new steps and unknown historical IDs consistently without inventing completion", () =>
{
    var states = new Dictionary<string, StepState> { ["brave"] = StepState.Completed, ["old-removed-step"] = StepState.Completed };
    var progress = SetupProgress.Capture(states, SetupActivity.Idle);
    Check(progress.Total == SetupCatalog.Steps.Length && progress.Automatic == 1 && progress.Resolved == 1 && progress.Percent < 100);
    Check(SetupCatalog.Steps.Any(s => s.Id == "pip") && SetupCatalog.Steps.Any(s => s.Id == "browserdefaults"));
});
Test("Authentication waiting cannot increase progress or claim success", () =>
{
    var states = new Dictionary<string, StepState> { ["brave"] = StepState.Completed, ["google"] = StepState.WaitingForUser };
    var progress = SetupProgress.Capture(states, SetupActivity.SettingUp);
    Check(progress.Resolved == 1 && progress.Tone == ProgressTone.Waiting && progress.Heading == "입력 대기");
    Check(progress.Detail.Contains("YouTube") && !progress.IsIndeterminate);
});
Test("Manual login and skipped steps remain visibly distinct at the end of processing", () =>
{
    var states = SetupCatalog.Steps.ToDictionary(s => s.Id, _ => StepState.Completed);
    states["google"] = StepState.UserConfirmed; states["pip"] = StepState.Skipped;
    var progress = SetupProgress.Capture(states, SetupActivity.Idle);
    Check(progress.Percent == 100 && progress.Automatic == states.Count - 2 && progress.Manual == 1 && progress.Skipped == 1);
    Check(progress.Heading == "세팅 처리 종료" && progress.Tone == ProgressTone.Waiting && progress.CountText.Contains("직접 확인 1"));
});
Test("Failed and cancelled steps never become full progress", () =>
{
    var states = SetupCatalog.Steps.ToDictionary(s => s.Id, _ => StepState.Completed);
    states["pip"] = StepState.Failed;
    var failed = SetupProgress.Capture(states, SetupActivity.Idle);
    Check(failed.Percent < 100 && failed.Tone == ProgressTone.Error);
    states["pip"] = StepState.Cancelled;
    var cancelled = SetupProgress.Capture(states, SetupActivity.Idle);
    Check(cancelled.Percent < 100 && cancelled.Heading == "세팅 중단");
});
Test("Cleanup shows an honest indeterminate state and clears prior setup completion", () =>
{
    var states = SetupCatalog.Steps.ToDictionary(s => s.Id, _ => StepState.Completed);
    var cleaning = SetupProgress.Capture(states, SetupActivity.CleaningUp);
    Check(cleaning.IsIndeterminate && cleaning.PercentText == "정리 중");
    var incomplete = SetupProgress.Capture(states, SetupActivity.CleanupIncomplete);
    Check(incomplete.Tone == ProgressTone.Error && incomplete.Heading == "정리 확인 필요" && incomplete.Percent == 0 && incomplete.PercentText == "확인 필요");
    var cleaned = SetupProgress.Capture(states, SetupActivity.Cleaned);
    Check(cleaned.Resolved == 0 && cleaned.Heading == "정리 완료" && !cleaned.IsIndeterminate && cleaned.PercentText == "완료" && cleaned.Percent == 100);
});
Test("PiP uses the requested Google store item and has its own installation step", () =>
{
    Check(SetupCatalog.Extensions["pip"] == "hkgfoiooedgoejojocmhlaklaeopbecg");
    Check(SetupCatalog.Extensions.Values.Distinct().Count() == 3);
    Check(SetupCatalog.Extensions.All(e => SetupCatalog.Steps.Count(s => s.Id == e.Key) == 1));
});
Test("Settings changes require exact internal Brave settings addresses", () =>
{
    Check(BrowserSettingsRules.IsSettingsAddress("brave://settings/appearance", "/appearance"));
    Check(BrowserSettingsRules.IsSettingsAddress("chrome://settings/search/defaultSearch", "/search/defaultSearch"));
    foreach (var url in new[] { "https://settings/appearance", "https://example.test/brave://settings/appearance", "brave://settings.evil/appearance", "brave://user@settings/appearance", "brave://settings:80/appearance", "brave://settings/appearance?next=Google", "brave://settings/appearance#Google", " brave://settings/appearance", "brave://settings/search" })
        Check(!BrowserSettingsRules.IsSettingsAddress(url, "/appearance"), url);
    Check(!BrowserSettingsRules.IsGoogleHome("https://www.google.com.evil/") && !BrowserSettingsRules.IsGoogleChoice("Google fake"));
});
Test("Home settings match their own controls and exclude private search choices", () =>
{
    Check(BrowserSettingsRules.IsHomeToggle("홈 버튼 표시") && BrowserSettingsRules.IsHomeToggle("Show home button"));
    Check(BrowserSettingsRules.IsHomeRadio("custom-input", "") && !BrowserSettingsRules.IsHomeRadio("", "New tab page"));
    Check(BrowserSettingsRules.IsHomeInput("customHomePage", "", "") && !BrowserSettingsRules.IsHomeInput("input", "Password", ""));
    Check(BrowserSettingsRules.IsNormalSearchCombo("Search engine used in the address bar"));
    Check(BrowserSettingsRules.IsNormalSearchCombo("주소 표시줄에서 사용되는 검색 엔진"));
    Check(!BrowserSettingsRules.IsNormalSearchCombo("Private window search engine used in the address bar"));
});
Test("An unnamed home switch is matched only through its exact uniquely associated label group", () =>
{
    Check(BrowserSettingsRules.IsHomeToggle("", "홈 버튼 표시", 1));
    Check(BrowserSettingsRules.IsHomeToggle("", "Show home button", 1));
    Check(!BrowserSettingsRules.IsHomeToggle("", "탭 검색 버튼 표시", 1));
    Check(!BrowserSettingsRules.IsHomeToggle("", "홈 버튼 표시", 2));
    Check(!BrowserSettingsRules.IsHomeToggle("", "홈 버튼 표시", 0));
});
Test("An unnamed homepage choice requires one radio and its one labelled address field in the nearest group", () =>
{
    Check(BrowserSettingsRules.CanAssociateHomeChoice(1, 1, 1));
    Check(!BrowserSettingsRules.CanAssociateHomeChoice(2, 1, 1));
    Check(!BrowserSettingsRules.CanAssociateHomeChoice(1, 0, 1));
    Check(!BrowserSettingsRules.CanAssociateHomeChoice(1, 1, 2));
});
AsyncTest("Google defaults require readback and retry only settings still incomplete", async () =>
{
    bool home = false, search = false, allowSearch = false; int homeWrites = 0, searchWrites = 0;
    Task SetHome(CancellationToken _) { homeWrites++; home = true; return Task.CompletedTask; }
    Task SetSearch(CancellationToken _) { searchWrites++; search = allowSearch; return Task.CompletedTask; }
    try { await GoogleDefaultsFlow.EnsureAsync(_ => Task.FromResult(home), SetHome, _ => Task.FromResult(search), SetSearch, CancellationToken.None); throw new Exception("Unverified setting was accepted"); }
    catch (UserActionRequiredException) { }
    Check(homeWrites == 1 && searchWrites == 1);
    allowSearch = true;
    await GoogleDefaultsFlow.EnsureAsync(_ => Task.FromResult(home), SetHome, _ => Task.FromResult(search), SetSearch, CancellationToken.None);
    Check(homeWrites == 1 && searchWrites == 2 && home && search);
});
AsyncTest("Existing Google defaults perform no writes and cancellation cannot change settings", async () =>
{
    int writes = 0;
    Task Write(CancellationToken _) { writes++; return Task.CompletedTask; }
    await GoogleDefaultsFlow.EnsureAsync(_ => Task.FromResult(true), Write, _ => Task.FromResult(true), Write, CancellationToken.None);
    using var stop = new CancellationTokenSource(); stop.Cancel();
    try { await GoogleDefaultsFlow.EnsureAsync(_ => Task.FromResult(false), Write, _ => Task.FromResult(false), Write, stop.Token); throw new Exception("Cancellation ignored"); }
    catch (OperationCanceledException) { }
    Check(writes == 0);
});
AsyncTest("An old six-step session adds PiP and defaults while preserving installs and authentication phases", async () =>
{
    var store = Store(Area()); var journal = new SessionJournal { AnyDeskConnectionRequested = true };
    foreach (string id in new[] { "brave", "decibel", "autochzzk", "naver", "google", "anydesk" }) journal.Steps[id] = StepState.Completed;
    journal.LoginPhases["naver"] = 2; journal.LoginPhases["google"] = 2;
    store.Save(journal); var calls = new List<string>();
    var engine = new SetupCoordinator(store, (id, _, _, _) => { calls.Add(id); return Task.CompletedTask; });
    engine.ResumeSession(journal.Id);
    Check(engine.Journal!.Steps["pip"] == StepState.Pending && engine.Journal.Steps["browserdefaults"] == StepState.Pending);
    Check(engine.Journal.LoginPhases["naver"] == 2 && engine.Journal.LoginPhases["google"] == 2);
    await engine.RunAsync(new VaultData(), true, CancellationToken.None);
    Check(calls.SequenceEqual(new[] { "browserdefaults", "pip", "naver", "google", "cloudvault" }));
    Check(engine.Journal.Steps["brave"] == StepState.Completed && engine.Journal.AnyDeskConnectionRequested);
});
AsyncTest("Unverified homepage changes cannot advance into search settings", async () =>
{
    int searchCalls = 0;
    try
    {
        await GoogleDefaultsFlow.EnsureAsync(_ => Task.FromResult(false), _ => Task.CompletedTask,
            _ => { searchCalls++; return Task.FromResult(true); }, _ => { searchCalls++; return Task.CompletedTask; }, CancellationToken.None);
        throw new Exception("Unverified homepage was accepted");
    }
    catch (UserActionRequiredException) { }
    Check(searchCalls == 0);
});

Test("Legacy vaults default to manual AnyDesk authentication without remembered tokens", () =>
{
    var legacy = System.Text.Json.JsonSerializer.Deserialize<VaultData>("{\"Name\":\"legacy\",\"Naver\":{},\"Google\":{}}")!;
    Check(legacy.AnyDeskPassword == "" && !legacy.AnyDeskRememberLogin);
    var saved = vault.Decrypt(encrypted, password);
    Check(saved.AnyDeskPassword == data.AnyDeskPassword && saved.AnyDeskRememberLogin);
    Check(!Encoding.UTF8.GetString(encrypted).Contains(data.AnyDeskPassword) && !data.ToString().Contains(data.AnyDeskPassword));
});
Test("AnyDesk connection passwords reject line injection, nulls and excessive length", () =>
{
    foreach (var value in new[] { "a\nb", "a\rb", "a\0b", new string('x', 4097), null! })
        Throws<InvalidDataException>(() => vault.Encrypt(data with { AnyDeskPassword = value }, password));
    AnyDeskTarget.ValidatePassword("");
    AnyDeskTarget.ValidatePassword("비번 & | ^ ' \" 空格");
});
AsyncTest("AnyDesk passwords use stdin while arguments and journals contain no secret", async () =>
{
    var store = Store(Area()); var journal = new SessionJournal(); store.Save(journal); int count = 0;
    async Task Launch(string[] arguments, string? input, CancellationToken _)
    {
        Check(store.Load(journal.Id).AnyDeskConnectionRequested);
        Check(arguments.SequenceEqual(new[] { AnyDeskTarget.DefaultAddress, "--with-password" }));
        Check(input == data.AnyDeskPassword && arguments.All(a => !a.Contains(data.AnyDeskPassword)));
        count++; await Task.Yield();
    }
    Check(await AnyDeskSessionRequest.LaunchOnceAsync(journal, AnyDeskTarget.DefaultAddress, data.AnyDeskPassword, Launch, () => store.Save(journal), CancellationToken.None));
    Check(!await AnyDeskSessionRequest.LaunchOnceAsync(journal, AnyDeskTarget.DefaultAddress, data.AnyDeskPassword, Launch, () => store.Save(journal), CancellationToken.None));
    Check(count == 1 && !System.Text.Json.JsonSerializer.Serialize(journal).Contains(data.AnyDeskPassword));
});
AsyncTest("Empty AnyDesk passwords retain address-only requests and failed sends remain retryable", async () =>
{
    var journal = new SessionJournal();
    Check(await AnyDeskSessionRequest.LaunchOnceAsync(journal, AnyDeskTarget.DefaultAddress, "", (arguments, input, _) =>
    { Check(arguments.SequenceEqual(new[] { AnyDeskTarget.DefaultAddress }) && input == null); return Task.CompletedTask; }, () => { }, CancellationToken.None));
    journal.AnyDeskConnectionRequested = false;
    bool failed = false;
    try { await AnyDeskSessionRequest.LaunchOnceAsync(journal, AnyDeskTarget.DefaultAddress, data.AnyDeskPassword, (_, _, _) => throw new IOException(), () => { }, CancellationToken.None); }
    catch (IOException) { failed = true; }
    Check(failed && !journal.AnyDeskConnectionRequested);
    using var stop = new CancellationTokenSource(); stop.Cancel();
    try { await AnyDeskSessionRequest.LaunchOnceAsync(journal, AnyDeskTarget.DefaultAddress, data.AnyDeskPassword, (_, _, _) => throw new Exception("Must not launch"), () => { }, stop.Token); }
    catch (OperationCanceledException) { Check(!journal.AnyDeskConnectionRequested); return; }
    throw new Exception("Cancellation was ignored");
});
AsyncTest("The stdin process transport preserves Unicode and shell metacharacters without a shell", async () =>
{
    const string input = "연결 비번 & | ^ ' \" 空格";
    string marker = Path.Combine(Area(), "stdin-digest.txt");
    await ProcessTools.StartWithInputAsync(Environment.ProcessPath!, ["--stdin-probe", marker], input, CancellationToken.None);
    var elapsed = System.Diagnostics.Stopwatch.StartNew();
    while (!File.Exists(marker) && elapsed.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(50);
    Check(File.Exists(marker));
    var lines = await File.ReadAllLinesAsync(marker);
    Check(lines.Length == 2 && lines[0] == Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))));
    Check(lines[1] == "True");
});
Test("Remember-login matching accepts only the requested checkbox and exact remote address", () =>
{
    Check(AnyDeskAutomation.IsRememberLoginLabel("지금부터 자동으로 로그인"));
    Check(AnyDeskAutomation.IsRememberLoginLabel("나중에 자동 로그인"));
    Check(AnyDeskAutomation.IsRememberLoginLabel("Log in automatically from now on"));
    Check(!AnyDeskAutomation.IsRememberLoginLabel("다른 컴퓨터가 로그인 정보를 저장하도록 허용"));
    Check(!AnyDeskAutomation.IsRememberLoginLabel("비밀번호 저장"));
    Check(AnyDeskAutomation.ContainsTarget("117 943 6160 - AnyDesk", AnyDeskTarget.DefaultAddress));
    Check(!AnyDeskAutomation.ContainsTarget("01179436160 - AnyDesk", AnyDeskTarget.DefaultAddress));
    Check(!AnyDeskAutomation.ContainsTarget("11794361601 - AnyDesk", AnyDeskTarget.DefaultAddress));
    Check(!AnyDeskAutomation.ContainsTarget("AnyDesk", ""));
});
AsyncTest("Remembering AnyDesk login opens address-only then checkpoints selection before authentication", async () =>
{
    var store = Store(Area()); var journal = new SessionJournal(); var events = new List<string>();
    Check(await AnyDeskSessionRequest.LaunchWithAuthenticationAsync(journal, AnyDeskTarget.DefaultAddress, data.AnyDeskPassword, true,
        (arguments, input, _) => { Check(arguments.SequenceEqual(new[] { AnyDeskTarget.DefaultAddress }) && input == null); events.Add("address"); return Task.CompletedTask; },
        (checkpoint, _) =>
        {
            events.Add("choice"); checkpoint(RememberLoginResult.RequestedUnverified);
            var saved = store.Load(journal.Id);
            Check(saved.AnyDeskConnectionRequested && saved.AnyDeskRememberLoginRequested && !saved.AnyDeskRememberLoginApplied);
            events.Add("password");
            return Task.FromResult(RememberLoginResult.RequestedUnverified);
        }, () => store.Save(journal), CancellationToken.None));
    Check(events.SequenceEqual(new[] { "address", "choice", "password" }));
    Check(!System.Text.Json.JsonSerializer.Serialize(store.Load(journal.Id)).Contains(data.AnyDeskPassword));
});
AsyncTest("A readable checked state and an unverified custom click remain distinct after restart", async () =>
{
    foreach (var result in new[] { RememberLoginResult.Confirmed, RememberLoginResult.RequestedUnverified, RememberLoginResult.NotFound })
    {
        var store = Store(Area()); var journal = new SessionJournal();
        await AnyDeskSessionRequest.LaunchWithAuthenticationAsync(journal, AnyDeskTarget.DefaultAddress, "", true,
            (_, _, _) => Task.CompletedTask, (checkpoint, _) => { checkpoint(result); return Task.FromResult(result); }, () => store.Save(journal), CancellationToken.None);
        var saved = store.Load(journal.Id);
        Check(saved.AnyDeskRememberLoginRequested == (result != RememberLoginResult.NotFound));
        Check(saved.AnyDeskRememberLoginApplied == (result == RememberLoginResult.Confirmed));
    }
});
AsyncTest("Failure after an AnyDesk choice does not toggle or submit again on ordinary retry", async () =>
{
    var journal = new SessionJournal(); int launches = 0, authentications = 0;
    Task Launch(string[] a, string? p, CancellationToken _) { launches++; return Task.CompletedTask; }
    Task<RememberLoginResult> Authenticate(Action<RememberLoginResult> checkpoint, CancellationToken _)
    {
        authentications++; checkpoint(RememberLoginResult.RequestedUnverified); throw new UserActionRequiredException("synthetic interruption");
    }
    bool failed = false;
    try { await AnyDeskSessionRequest.LaunchWithAuthenticationAsync(journal, AnyDeskTarget.DefaultAddress, data.AnyDeskPassword, true, Launch, Authenticate, () => { }, CancellationToken.None); }
    catch (UserActionRequiredException) { failed = true; }
    Check(failed && journal.AnyDeskConnectionRequested && journal.AnyDeskRememberLoginRequested && !journal.AnyDeskRememberLoginApplied);
    Check(!await AnyDeskSessionRequest.LaunchWithAuthenticationAsync(journal, AnyDeskTarget.DefaultAddress, data.AnyDeskPassword, true, Launch, Authenticate, () => { }, CancellationToken.None));
    Check(launches == 1 && authentications == 1);
});
AsyncTest("Missing AnyDesk dialogs neither send a second password request nor claim selection", async () =>
{
    var journal = new SessionJournal(); int launches = 0;
    await AnyDeskSessionRequest.LaunchWithAuthenticationAsync(journal, AnyDeskTarget.DefaultAddress, data.AnyDeskPassword, true,
        (_, input, _) => { launches++; Check(input == null); return Task.CompletedTask; },
        (_, _) => Task.FromResult(RememberLoginResult.NotFound), () => { }, CancellationToken.None);
    Check(launches == 1 && !journal.AnyDeskRememberLoginApplied && !journal.AnyDeskRememberLoginRequested);
});
AsyncTest("Without remember-login the verified stdin route skips all dialog interactions", async () =>
{
    var journal = new SessionJournal();
    Check(await AnyDeskSessionRequest.LaunchWithAuthenticationAsync(journal, AnyDeskTarget.DefaultAddress, data.AnyDeskPassword, false,
        (arguments, input, _) => { Check(arguments.SequenceEqual(new[] { AnyDeskTarget.DefaultAddress, "--with-password" }) && input == data.AnyDeskPassword); return Task.CompletedTask; },
        (_, _) => throw new Exception("Must not touch a dialog"), () => { }, CancellationToken.None));
});
AsyncTest("Remember-login cancellation before launch cannot open or touch a dialog", async () =>
{
    using var stop = new CancellationTokenSource(); stop.Cancel(); var journal = new SessionJournal(); bool cancelled = false;
    try
    {
        await AnyDeskSessionRequest.LaunchWithAuthenticationAsync(journal, AnyDeskTarget.DefaultAddress, data.AnyDeskPassword, true,
            (_, _, _) => throw new Exception("Must not launch"), (_, _) => throw new Exception("Must not authenticate"), () => { }, stop.Token);
    }
    catch (OperationCanceledException) { cancelled = true; }
    Check(cancelled && !journal.AnyDeskConnectionRequested && !journal.AnyDeskRememberLoginRequested);
});
AsyncTest("An empty AnyDesk destination skips remembered-login automation entirely", async () =>
{
    var journal = new SessionJournal();
    Check(!await AnyDeskSessionRequest.LaunchWithAuthenticationAsync(journal, "", data.AnyDeskPassword, true,
        (_, _, _) => throw new Exception("Must not launch"), (_, _) => throw new Exception("Must not authenticate"), () => { }, CancellationToken.None));
});
AsyncTest("Remember-login still validates passwords before creating any connection", async () =>
{
    bool rejected = false;
    try
    {
        await AnyDeskSessionRequest.LaunchWithAuthenticationAsync(new SessionJournal(), AnyDeskTarget.DefaultAddress, "bad\npassword", true,
            (_, _, _) => throw new Exception("Must not launch"), (_, _) => throw new Exception("Must not authenticate"), () => { }, CancellationToken.None);
    }
    catch (InvalidDataException) { rejected = true; }
    Check(rejected);
});
AsyncTest("Editing only the AnyDesk password or remember option resets only its request", async () =>
{
    var engine = new SetupCoordinator(Store(Area()), (_, _, _, _) => Task.CompletedTask);
    await engine.RunAsync(data, false, CancellationToken.None);
    engine.Journal!.AnyDeskConnectionRequested = true; engine.Journal.AnyDeskRememberLoginApplied = true;
    engine.Journal.LoginPhases["google"] = 2;
    var updated = data with { AnyDeskPassword = "corrected-synthetic-secret" };
    engine.UpdateVault(data, updated);
    Check(!engine.Journal.AnyDeskConnectionRequested && !engine.Journal.AnyDeskRememberLoginApplied);
    Check(engine.Journal.Steps["anydesk"] == StepState.Pending && engine.Journal.Steps["google"] == StepState.Completed && engine.Journal.LoginPhases["google"] == 2);
    engine.Journal.AnyDeskConnectionRequested = true; engine.Journal.AnyDeskRememberLoginApplied = true;
    engine.UpdateVault(updated, updated with { AnyDeskRememberLogin = false });
    Check(!engine.Journal.AnyDeskConnectionRequested && !engine.Journal.AnyDeskRememberLoginApplied);
});
AsyncTest("Vault revisions requeue changed AnyDesk settings even without an open editor", async () =>
{
    var calls = new List<string>();
    var engine = new SetupCoordinator(Store(Area()), (id, _, _, _) => { calls.Add(id); return Task.CompletedTask; });
    var original = data with { AnyDeskSettingsRevision = Guid.NewGuid().ToString("N") };
    await engine.RunAsync(original, false, CancellationToken.None);
    engine.Journal!.AnyDeskConnectionRequested = true; engine.Journal.AnyDeskRememberLoginApplied = true;
    calls.Clear();
    await engine.RunAsync(original with { AnyDeskPassword = "updated-synthetic-secret", AnyDeskSettingsRevision = Guid.NewGuid().ToString("N") }, true, CancellationToken.None);
    Check(calls.SequenceEqual(new[] { "anydesk" }));
    Check(!engine.Journal.AnyDeskConnectionRequested && !engine.Journal.AnyDeskRememberLoginApplied);
});
AsyncTest("Explicit AnyDesk reconnect requeues only that step and preserves completed logins", async () =>
{
    var calls = new List<string>();
    var engine = new SetupCoordinator(Store(Area()), (id, _, _, _) => { calls.Add(id); return Task.CompletedTask; });
    await engine.RunAsync(data, false, CancellationToken.None);
    engine.Journal!.AnyDeskConnectionRequested = true; engine.Journal.AnyDeskRememberLoginApplied = true;
    calls.Clear(); engine.QueueAnyDeskReconnect();
    Check(!engine.Journal.AnyDeskConnectionRequested && !engine.Journal.AnyDeskRememberLoginApplied);
    Check(engine.Journal.Steps["anydesk"] == StepState.Pending && engine.Journal.Steps["google"] == StepState.Completed);
    await engine.RunAsync(data, true, CancellationToken.None);
    Check(calls.SequenceEqual(new[] { "anydesk" }));
});
AsyncTest("AnyDesk reconnect cannot target an absent or cleaned session", async () =>
{
    var engine = new SetupCoordinator(Store(Area()), (_, _, _, _) => Task.CompletedTask);
    Throws<SetupException>(engine.QueueAnyDeskReconnect);
    await engine.RunAsync(data, false, CancellationToken.None);
    engine.Journal!.Cleaned = true;
    Throws<SetupException>(engine.QueueAnyDeskReconnect);
});
Test("Only a complete native password save prompt is eligible for dismissal", () =>
{
    Check(BrowserDetection.HasPasswordSavePrompt([new("비밀번호를 저장하시겠습니까?"), new("저장", Button: true), new("사용 안함", Button: true)]));
    Check(BrowserDetection.HasPasswordSavePrompt([new("Save password?"), new("Save", Button: true), new("Never", Button: true)]));
    Check(BrowserDetection.HasPasswordSavePrompt([new("Update password?"), new("Update", Button: true), new("Cancel", Button: true)]));
});
Test("Web content and extension permission dialogs never trigger password prompt dismissal", () =>
{
    Check(!BrowserDetection.HasPasswordSavePrompt([new("비밀번호 저장", InDocument: true), new("저장", Button: true, InDocument: true), new("취소", Button: true, InDocument: true)]));
    Check(!BrowserDetection.HasPasswordSavePrompt([new("확장 프로그램을 추가하시겠습니까?"), new("확장 프로그램 추가", Button: true), new("취소", Button: true)]));
    Check(!BrowserDetection.HasPasswordSavePrompt([new("비밀번호 저장", Button: true), new("저장", Button: true), new("취소", Button: true)]));
});
Test("Hidden, disabled and incomplete native prompts are left alone", () =>
{
    Check(!BrowserDetection.HasPasswordSavePrompt([new("비밀번호 저장", Visible: false), new("저장", Button: true), new("취소", Button: true)]));
    Check(!BrowserDetection.HasPasswordSavePrompt([new("비밀번호 저장"), new("저장", Button: true), new("취소", Button: true, Enabled: false)]));
    Check(!BrowserDetection.HasPasswordSavePrompt([new("비밀번호 저장"), new("취소", Button: true)]));
});
AsyncTest("A newly started process retains its executable identity", async () =>
{
    var executable = Environment.ProcessPath!;
    var info = new System.Diagnostics.ProcessStartInfo(executable) { UseShellExecute = false, CreateNoWindow = true };
    info.ArgumentList.Add("--process-tracking-child");
    using var child = System.Diagnostics.Process.Start(info)!;
    try
    {
        var tracked = ProcessTools.Track(child);
        Check(tracked.Executable.Equals(executable, StringComparison.OrdinalIgnoreCase), "Started process image was not the executable");
        using var matched = ProcessTools.Match(tracked);
        Check(matched?.Id == child.Id);
    }
    finally { await child.WaitForExitAsync(); }
});
Test("Elided browser schemes are not inferred from continuation query URLs", () =>
{
    const string displayed = "accounts.google.com/v3/signin/identifier?continue=https://www.youtube.com/";
    Check(displayed.Contains("://", StringComparison.Ordinal));
    Check(!BrowserDetection.HasLeadingWebScheme(displayed));
    Check(!BrowserAutomation.IsTrustedAddress(displayed, "accounts.google.com"));
    Check(BrowserDetection.DocumentAddressMatches(displayed, "https://" + displayed));
    Check(BrowserDetection.HasLeadingWebScheme("https://" + displayed));
    Check(BrowserDetection.HasLeadingWebScheme("HTTPS://accounts.google.com/"));
    Check(BrowserDetection.HasLeadingWebScheme("http://accounts.google.com/"));
    foreach (var address in new[] { "", "example.test/?https://accounts.google.com/", " https://accounts.google.com/", "javascript:https://accounts.google.com/" })
        Check(!BrowserDetection.HasLeadingWebScheme(address));
});
AsyncTest("YouTube login gets its own tab and leaves a CHZZK stream at its original URL", async () =>
{
    var browser = new TabTestBrowser("chzzk", "My stream - CHZZK", "https://chzzk.naver.com/live/example");
    await browser.Ensure(BrowserTabPurpose.YouTube);
    Check(browser.Urls["chzzk"].EndsWith("/live/example") && browser.Urls.Count == 2);
    Check(browser.Urls[browser.Selected] == ServiceTabRouter.Home(BrowserTabPurpose.YouTube));
});
AsyncTest("Retries and resumed setup reuse both existing viewing tabs without reloads or duplicates", async () =>
{
    var browser = new TabTestBrowser("chzzk", "치지직", "https://chzzk.naver.com/live/example");
    browser.Add("youtube", "Video - YouTube", "https://www.youtube.com/watch?v=example");
    browser.Add("store", "Chrome Web Store", "https://chromewebstore.google.com/"); browser.Selected = "store";
    foreach (var purpose in new[] { BrowserTabPurpose.YouTube, BrowserTabPurpose.Chzzk, BrowserTabPurpose.YouTube, BrowserTabPurpose.Chzzk })
        await browser.Ensure(purpose);
    Check(browser.Urls.Count == 3 && browser.Navigations == 0 && browser.Urls["youtube"].EndsWith("v=example"));
});
Test("Offers after a sign-in are declined on their own pages only and never on a verification", () =>
{
    const string recovery = "https://gds.google.com/web/recoveryoptions?cardIndex=0&continue=https://www.youtube.com/";
    Check(PostLoginOffers.Host(true, recovery) == "gds.google.com" && ServiceTabRouter.MatchesAddress(BrowserTabPurpose.YouTube, recovery));
    Check(PostLoginOffers.Host(true, "https://accounts.google.com/v3/signin/speedbump/passkeyenrollment?x=1") == "accounts.google.com");
    Check(PostLoginOffers.Host(true, "https://myaccount.google.com/interstitials/birthday") == "myaccount.google.com");
    Check(PostLoginOffers.Host(false, "https://nid.naver.com/login/ext/deviceConfirm.naver") == "nid.naver.com");
    foreach (var other in new[] { "https://accounts.google.com/v3/signin/challenge/totp", "https://accounts.google.com/v3/signin/identifier?continue=/speedbump/", "https://myaccount.google.com/", "https://myaccount.google.com/security",
        "https://www.youtube.com/", "http://gds.google.com/web/recoveryoptions", "https://gds.google.com.evil.test/web/recoveryoptions", "" })
        Check(PostLoginOffers.Host(true, other) == null, other);
    Check(PostLoginOffers.Host(false, recovery) == null);
    foreach (var name in new[] { "취소", " 나중에\n", "건너뛰기", "Not now", "Cancel" }) Check(PostLoginOffers.IsDecline("gds.google.com", name), name);
    foreach (var name in new[] { "저장", "계속", "확인", "Save", "Continue", "취소 및 저장", "" }) Check(!PostLoginOffers.IsDecline("gds.google.com", name), name);
    Check(PostLoginOffers.IsDecline("accounts.google.com", "나중에") && !PostLoginOffers.IsDecline("accounts.google.com", "취소"));
    Check(PostLoginOffers.IsDecline("nid.naver.com", "등록안함") && !PostLoginOffers.IsDecline("nid.naver.com", "등록") && !PostLoginOffers.IsDecline("nid.naver.com", "취소") && !PostLoginOffers.IsDecline("nid.naver.com", "변경하기"));
});
Test("An offer that stays is left once by its address and a page of the sign-in itself never is", () =>
{
    var now = DateTime.UtcNow; const string first = "https://gds.google.com/web/recoveryoptions?cardIndex=0", second = "https://gds.google.com/web/homeaddress";
    var offers = new PostLoginOffers();
    Check(offers.Next(null, "https://www.youtube.com/", true, now) == OfferStep.None);
    Check(offers.Next("gds.google.com", first, true, now) == OfferStep.Decline);
    Check(offers.Next("gds.google.com", first, true, now.AddSeconds(1)) == OfferStep.None, "The page gets time to change");
    Check(offers.Next("gds.google.com", second, true, now.AddSeconds(4)) == OfferStep.Decline, "Next card");
    Check(offers.Next("gds.google.com", second, true, now.AddSeconds(8)) == OfferStep.Decline);
    Check(offers.Next("gds.google.com", second, true, now.AddSeconds(12)) == OfferStep.Leave);
    Check(offers.Next("gds.google.com", second, true, now.AddSeconds(60)) == OfferStep.None, "Only once");
    offers = new();
    Check(offers.Next("gds.google.com", first, false, now) == OfferStep.None, "Still loading");
    Check(offers.Next("gds.google.com", first, false, now.AddSeconds(4)) == OfferStep.Leave);
    offers = new();
    for (int i = 0; i < 10; i++) Check(offers.Next("nid.naver.com", "https://nid.naver.com/2fa", false, now.AddSeconds(i * 4)) == OfferStep.None);
    for (int i = 0; i < 10; i++) Check(offers.Next("accounts.google.com", "https://accounts.google.com/v3/signin/speedbump/x", i < 2, now.AddSeconds(60 + i * 4)) == (i < 2 ? OfferStep.Decline : OfferStep.None));
});
AsyncTest("A pending Google challenge and a Naver login page are preserved in their own tabs", async () =>
{
    var browser = new TabTestBrowser("challenge", "로그인 - Google 계정", "https://accounts.google.com/v3/signin/challenge/totp");
    await browser.Ensure(BrowserTabPurpose.YouTube);
    Check(browser.Urls.Count == 1 && browser.Navigations == 0);
    await browser.Ensure(BrowserTabPurpose.Chzzk);
    Check(browser.Urls["challenge"].Contains("/challenge/") && browser.Urls.Count == 2);
    browser.Urls[browser.Selected] = "https://nid.naver.com/nidlogin.login";
    await browser.Ensure(BrowserTabPurpose.Chzzk);
    Check(browser.Navigations == 1 && browser.Urls[browser.Selected].Contains("nidlogin"));
});
AsyncTest("Extension retries get a work tab without replacing either viewing page", async () =>
{
    var browser = new TabTestBrowser("chzzk", "CHZZK", "https://chzzk.naver.com/");
    browser.Add("youtube", "YouTube", "https://www.youtube.com/watch?v=example"); browser.Selected = "youtube";
    await browser.Ensure(BrowserTabPurpose.Extensions); await browser.Ensure(BrowserTabPurpose.Extensions);
    Check(browser.Urls.Count == 3 && browser.Navigations == 1);
    Check(browser.Urls["youtube"].EndsWith("v=example") && browser.Urls["chzzk"] == "https://chzzk.naver.com/");
});
AsyncTest("Google settings use a separate trusted tab and preserve both viewing URLs on retries", async () =>
{
    var browser = new TabTestBrowser("chzzk", "CHZZK", "https://chzzk.naver.com/live/example");
    browser.Add("youtube", "YouTube", "https://www.youtube.com/watch?v=example");
    browser.Add("spoof", "Settings", "https://example.test/settings"); browser.Selected = "youtube";
    await browser.Ensure(BrowserTabPurpose.Settings);
    string settings = browser.Selected;
    browser.Selected = "chzzk";
    await browser.Ensure(BrowserTabPurpose.Settings);
    Check(browser.Urls.Count == 4 && browser.Selected == settings && browser.Navigations == 1);
    Check(browser.Urls["chzzk"].EndsWith("/live/example") && browser.Urls["youtube"].EndsWith("v=example"));
    Check(browser.Urls["spoof"] == "https://example.test/settings");
});
AsyncTest("A service-like tab title does not authorize reusing or overwriting an unrelated website", async () =>
{
    var browser = new TabTestBrowser("other", "My page", "https://example.test/");
    browser.Add("spoof", "YouTube", "https://www.youtube.com.attacker.example/");
    await browser.Ensure(BrowserTabPurpose.YouTube);
    Check(browser.Urls.Count == 3 && browser.Urls["spoof"] == "https://www.youtube.com.attacker.example/");
    Check(browser.Urls["other"] == "https://example.test/" && browser.Urls[browser.Selected] == "https://www.youtube.com/");
});
AsyncTest("Failure to confirm a new tab never navigates an existing viewing tab", async () =>
{
    var browser = new TabTestBrowser("chzzk", "CHZZK", "https://chzzk.naver.com/live/example") { CanCreate = false };
    bool waiting = false;
    try { await browser.Ensure(BrowserTabPurpose.YouTube); }
    catch (UserActionRequiredException ex) { waiting = ex.LoginInputPending; }
    Check(waiting && browser.Urls.Count == 1 && browser.Navigations == 0 && browser.Urls["chzzk"].EndsWith("/live/example"));
});
AsyncTest("Cancelled tab preparation performs no selection, creation or navigation", async () =>
{
    var browser = new TabTestBrowser("chzzk", "CHZZK", "https://chzzk.naver.com/");
    using var stop = new CancellationTokenSource(); stop.Cancel(); bool cancelled = false;
    try { await browser.Ensure(BrowserTabPurpose.YouTube, stop.Token); } catch (OperationCanceledException) { cancelled = true; }
    Check(cancelled && browser.Urls.Count == 1 && browser.Navigations == 0 && browser.Selections == 0);
});
Test("Vault round trip preserves Unicode credentials", () => Check(vault.Decrypt(encrypted, password) == data));
Test("Existing vault payloads use the requested default AnyDesk address", () =>
{
    var legacy = System.Text.Json.JsonSerializer.Deserialize<VaultData>("{\"Name\":\"legacy\",\"Naver\":{},\"Google\":{}}")!;
    Check(legacy.AnyDeskAddress == "1179436160");
    Check(vault.Decrypt(encrypted, password).AnyDeskAddress == AnyDeskTarget.DefaultAddress);
    Check(!Encoding.UTF8.GetString(encrypted).Contains(AnyDeskTarget.DefaultAddress));
});
Test("AnyDesk targets normalize spaces and reject command arguments and controls", () =>
{
    Check(AnyDeskTarget.Normalize("1 179 436 160") == "1179436160");
    Check(AnyDeskTarget.Normalize("  ") == "");
    foreach (var value in new[] { "--settings:security", "1179436160 --with-password", "1179436160\n", "１２３４５６７８９", "123", "1234567890123" })
        Throws<InvalidDataException>(() => AnyDeskTarget.Normalize(value));
    Throws<InvalidDataException>(() => vault.Encrypt(data with { AnyDeskAddress = "123\n456" }, password));
});
Test("AnyDesk connection requests launch once across retry and journal recovery", () =>
{
    var store = Store(Area()); var journal = new SessionJournal(); store.Save(journal); var requests = new List<string[]>();
    Check(AnyDeskSessionRequest.LaunchOnce(journal, "1 179 436 160", args => requests.Add(args), () => store.Save(journal)));
    Check(!AnyDeskSessionRequest.LaunchOnce(journal, "1179436160", args => requests.Add(args), () => store.Save(journal)));
    var recovered = store.Load(journal.Id);
    Check(!AnyDeskSessionRequest.LaunchOnce(recovered, "1179436160", args => requests.Add(args), () => store.Save(recovered)));
    Check(requests.Count == 1 && requests[0].SequenceEqual(new[] { "1179436160" }));
});
Test("A failed AnyDesk launch remains retryable and an empty target does nothing", () =>
{
    var store = Store(Area()); var journal = new SessionJournal(); store.Save(journal); int launches = 0;
    Check(!AnyDeskSessionRequest.LaunchOnce(journal, "", _ => launches++, () => store.Save(journal)));
    Throws<InvalidOperationException>(() => AnyDeskSessionRequest.LaunchOnce(journal, "1179436160", _ => throw new InvalidOperationException(), () => store.Save(journal)));
    Check(!journal.AnyDeskConnectionRequested && !store.Load(journal.Id).AnyDeskConnectionRequested && launches == 0);
    Check(AnyDeskSessionRequest.LaunchOnce(journal, "1179436160", _ => launches++, () => store.Save(journal)) && launches == 1);
});
Test("Vault output contains neither IDs nor passwords", () =>
{
    string text = Encoding.UTF8.GetString(encrypted);
    Check(!text.Contains(data.Google.UserName) && !text.Contains(data.Google.Password) && !text.Contains(data.Naver.Password));
});
Test("Vault uses a fresh salt and nonce on each export", () => Check(!encrypted.SequenceEqual(vault.Encrypt(data, password))));
Test("An opened vault saves a small change under the same password, and never with a cleared key", () =>
{
    var (opened, key) = vault.Open(encrypted, password); Check(!opened.PhoneReady && opened == data);
    var again = vault.Encrypt(opened with { PhoneReady = true }, key); var saved = vault.Decrypt(again, password);
    Check(saved.PhoneReady && saved with { PhoneReady = false } == data);
    string Of(byte[] file, string name) => JsonNode.Parse(file)![name]!.GetValue<string>();
    Check(Of(again, "Salt") == Of(encrypted, "Salt") && Of(again, "Nonce") != Of(encrypted, "Nonce") && Of(vault.Encrypt(opened, key), "Nonce") != Of(again, "Nonce"));
    Throws<InvalidDataException>(() => vault.Decrypt(again, "wrong-password"));
    key.Dispose(); Throws<ObjectDisposedException>(() => vault.Encrypt(opened, key));
});
Test("Wrong vault password fails closed", () => Throws<InvalidDataException>(() => vault.Decrypt(encrypted, "wrong-password")));
Test("Ciphertext tampering fails authentication", () =>
{
    var node = JsonNode.Parse(encrypted)!; var cipher = Convert.FromBase64String((string)node["Ciphertext"]!); cipher[0] ^= 1;
    node["Ciphertext"] = Convert.ToBase64String(cipher); Throws<InvalidDataException>(() => vault.Decrypt(Encoding.UTF8.GetBytes(node.ToJsonString()), password));
});
Test("Vault metadata rejects KDF work-factor downgrade and resource abuse", () =>
{
    foreach (int iterations in new[] { 1, int.MaxValue })
    { var node = JsonNode.Parse(encrypted)!; node["Iterations"] = iterations; Throws<InvalidDataException>(() => vault.Decrypt(Encoding.UTF8.GetBytes(node.ToJsonString()), password)); }
});
Test("Truncated, null and oversized vaults are rejected", () =>
{
    Throws<InvalidDataException>(() => vault.Decrypt(encrypted.AsSpan(0, 20), password));
    Throws<InvalidDataException>(() => vault.Decrypt("null"u8, password));
    Throws<InvalidDataException>(() => vault.Decrypt(new byte[1_048_577], password));
});
Test("Control characters cannot become keystrokes in credential fields", () => Throws<InvalidDataException>(() => vault.Encrypt(data with { Naver = new Credentials("id\n", "pw") }, password)));
Test("Short master passwords are rejected", () => Throws<ArgumentException>(() => vault.Encrypt(data, "123")));
Test("Credential formatters never disclose secret values", () => Check(!data.ToString().Contains(data.Naver.Password) && !data.Naver.ToString().Contains(data.Naver.Password)));
AsyncTest("Encrypted vault moves between independent folders", async () =>
{
    var first = Path.Combine(Area(), "first.pcvault"); var second = Path.Combine(Area(), "second.pcvault");
    await VaultService.WriteAtomicAsync(first, encrypted); File.Copy(first, second);
    Check(await vault.ReadAsync(second, password) == data); Check(File.Exists(first));
});
Test("Journal authentication detects edits", () =>
{
    var store = Store(Area()); var journal = new SessionJournal(); store.Save(journal); Check(store.Load(journal.Id).Id == journal.Id);
    var path = Path.Combine(store.SessionPath(journal), "journal.json"); var node = JsonNode.Parse(File.ReadAllBytes(path))!;
    var payload = Convert.FromBase64String((string)node["Payload"]!); payload[2] ^= 1; node["Payload"] = Convert.ToBase64String(payload); File.WriteAllText(path, node.ToJsonString());
    Throws<InvalidDataException>(() => store.Load(journal.Id)); Check(store.Recover().Invalid == 1);
});
Test("A different journal key cannot authorize cleanup", () =>
{
    var root = Area(); var store = Store(root); var j = new SessionJournal(); store.Save(j);
    Throws<InvalidDataException>(() => new JournalStore(store.Root, RandomNumberGenerator.GetBytes(32)).Load(j.Id));
});
Test("Malformed journal envelopes are counted without breaking recovery", () =>
{
    var store = Store(Area());
    foreach (var text in new[] { "null", "{}", "{\"Payload\":null,\"Mac\":null}", "{\"Payload\":\"!\",\"Mac\":\"!\"}" })
    {
        var j = new SessionJournal(); store.Save(j);
        File.WriteAllText(Path.Combine(store.SessionPath(j), "journal.json"), text);
    }
    var recovered = store.Recover(); Check(recovered.Invalid == 4 && recovered.Sessions.Count == 0);
});
Test("PID reuse and an unexpected executable never match an owned process", () =>
{
    using var current = System.Diagnostics.Process.GetCurrentProcess(); var tracked = ProcessTools.Track(current);
    Check(ProcessTools.Match(tracked with { StartedUtcTicks = tracked.StartedUtcTicks - 1 }) == null);
    Check(ProcessTools.Match(tracked with { Executable = "C:\\wrong-program.exe" }) == null);
});
Test("Completed sessions are not offered for recovery", () =>
{
    var store = Store(Area()); var j = new SessionJournal { Cleaned = true }; store.Save(j); Check(store.Recover().Sessions.Count == 0);
});
Test("Path traversal, root deletion and sibling-prefix escapes are rejected", () =>
{
    var root = Area(); Throws<IOException>(() => PathSafety.Child(root, "..\\outside"));
    Throws<IOException>(() => PathSafety.Child(root, root));
    Throws<IOException>(() => PathSafety.Child(root, "..\\" + Path.GetFileName(root) + "-sibling\\file"));
    Throws<IOException>(() => PathSafety.Child(root, ".."));
});
Test("HTTPS origin validation excludes spoofed hosts, ports and userinfo", () =>
{
    Check(BrowserAutomation.IsTrustedAddress("https://accounts.google.com/signin", "accounts.google.com"));
    foreach (var address in new[] { "accounts.google.com", "http://accounts.google.com", "https://accounts.google.com.attacker.test", "https://accounts.google.com@attacker.test", "https://accounts.google.com:444", "javascript:alert(1)", "https://accounts.google.com\n.attacker.test" })
        Check(!BrowserAutomation.IsTrustedAddress(address, "accounts.google.com"), address);
});
JsonObject ExtensionEntry(string id = SetupCatalog.ChzzkId) => new() { ["manifest"] = new JsonObject { ["version"] = "2.8" }, ["path"] = id + "\\2.8_0", ["disable_reasons"] = new JsonArray() };
string ExtensionProfile(JsonObject entry, string preferenceFile = "Secure Preferences", bool installed = true, string id = SetupCatalog.ChzzkId)
{
    var profile = Area(); var folder = Path.Combine(profile, "Default"); Directory.CreateDirectory(folder);
    var preferences = new JsonObject { ["extensions"] = new JsonObject { ["settings"] = new JsonObject { [id] = entry } } };
    File.WriteAllText(Path.Combine(folder, preferenceFile), preferences.ToJsonString());
    if (installed)
    {
        var extension = Path.Combine(folder, "Extensions", id, "2.8_0"); Directory.CreateDirectory(extension);
        File.WriteAllText(Path.Combine(extension, "manifest.json"), "{\"version\":\"2.8\",\"manifest_version\":3}");
    }
    return profile;
}
Test("Installed Brave extensions without the legacy state field are recognized", () =>
{
    var entry = ExtensionEntry(); Check(entry["state"] == null);
    Check(BrowserDetection.ReadExtension(ExtensionProfile(entry), SetupCatalog.ChzzkId) == ExtensionInstallationState.Enabled);
    var noReasons = ExtensionEntry(); noReasons.Remove("disable_reasons");
    Check(BrowserDetection.ReadExtension(ExtensionProfile(noReasons), SetupCatalog.ChzzkId) == ExtensionInstallationState.Enabled);
});
Test("PiP registration must match its installed manifest and never accept disabled or missing files", () =>
{
    string id = SetupCatalog.PipId;
    Check(BrowserDetection.ReadExtension(ExtensionProfile(ExtensionEntry(id), id: id), id) == ExtensionInstallationState.Enabled);
    Check(BrowserDetection.ReadExtension(ExtensionProfile(ExtensionEntry(id), installed: false, id: id), id) == ExtensionInstallationState.NotInstalled);
    var disabled = ExtensionEntry(id); disabled["disable_reasons"] = new JsonArray(1);
    Check(BrowserDetection.ReadExtension(ExtensionProfile(disabled, id: id), id) == ExtensionInstallationState.Disabled);
});
Test("Legacy extension preferences and numeric disable reasons remain compatible", () =>
{
    var entry = ExtensionEntry(); entry["state"] = 1; entry["disable_reasons"] = 0;
    Check(BrowserDetection.ReadExtension(ExtensionProfile(entry, "Preferences"), SetupCatalog.ChzzkId) == ExtensionInstallationState.Enabled);
});
Test("Disabled, blocked and malformed extension states are never completed", () =>
{
    foreach (var (key, value) in new (string, JsonNode?)[] { ("state", JsonValue.Create(0)), ("state", JsonValue.Create("1")),
        ("disable_reasons", new JsonArray(1)), ("disable_reasons", new JsonArray("bad")), ("disable_reasons", JsonValue.Create(2)),
        ("disable_reasons", JsonValue.Create("bad")), ("blacklist", JsonValue.Create(true)), ("blacklist_state", JsonValue.Create(1)), ("blocklist_state", JsonValue.Create(1)) })
    {
        var entry = ExtensionEntry(); entry[key] = value;
        Check(BrowserDetection.ReadExtension(ExtensionProfile(entry), SetupCatalog.ChzzkId) == ExtensionInstallationState.Disabled, key);
    }
});
Test("Extension registration requires the matching installed manifest", () =>
{
    Check(BrowserDetection.ReadExtension(ExtensionProfile(ExtensionEntry(), installed: false), SetupCatalog.ChzzkId) == ExtensionInstallationState.NotInstalled);
    var entry = ExtensionEntry(); entry["manifest"]!["version"] = "3.0";
    Check(BrowserDetection.ReadExtension(ExtensionProfile(entry), SetupCatalog.ChzzkId) == ExtensionInstallationState.NotInstalled);
    var orphan = ExtensionProfile(ExtensionEntry()); File.WriteAllText(Path.Combine(orphan, "Default", "Secure Preferences"), "{}");
    Check(BrowserDetection.ReadExtension(orphan, SetupCatalog.ChzzkId) == ExtensionInstallationState.NotInstalled);
});
Test("Secure preferences override stale enabled preferences", () =>
{
    var disabled = ExtensionEntry(); disabled["disable_reasons"] = new JsonArray(1); var profile = ExtensionProfile(disabled);
    var stale = ExtensionProfile(ExtensionEntry(), "Preferences");
    File.Copy(Path.Combine(stale, "Default", "Preferences"), Path.Combine(profile, "Default", "Preferences"));
    Check(BrowserDetection.ReadExtension(profile, SetupCatalog.ChzzkId) == ExtensionInstallationState.Disabled);
});
Test("Extension detection tolerates partially written or invalid preference files", () =>
{
    foreach (var text in new[] { "null", "[]", "{", "{\"extensions\":null}", "{\"extensions\":{\"settings\":[]}}" })
    {
        var profile = ExtensionProfile(ExtensionEntry()); File.WriteAllText(Path.Combine(profile, "Default", "Secure Preferences"), text);
        Check(BrowserDetection.ReadExtension(profile, SetupCatalog.ChzzkId) != ExtensionInstallationState.Enabled);
    }
});
Test("Extension detection rejects a registration pointing outside its own directory", () =>
{
    var entry = ExtensionEntry(); entry["path"] = "..\\..\\elsewhere";
    Check(BrowserDetection.ReadExtension(ExtensionProfile(entry), SetupCatalog.ChzzkId) != ExtensionInstallationState.Enabled);
    Throws<ArgumentException>(() => BrowserDetection.ReadExtension(Area(), "..\\outside"));
});
Test("YouTube account controls and CHZZK profile labels confirm the intended service", () =>
{
    foreach (var name in new[] { "계정", "Account menu", "Google 계정: 테스트", "Google Account: Test", "  계정\n메뉴  " })
        Check(BrowserDetection.HasLoginEvidence(true, "https://www.youtube.com/", [new BrowserControl(name)]), name);
    Check(!BrowserDetection.HasLoginEvidence(true, "https://www.youtube.com/", [new BrowserControl("", "avatar-btn")]));
    foreach (var name in new[] { "사용자 프로필", "내 정보", "프로필 메뉴 열기", "My profile", "로그아웃" })
        Check(BrowserDetection.HasLoginEvidence(false, "https://chzzk.naver.com/", [new BrowserControl(name)]), name);
});
Test("Login evidence rejects signed-out pages, other sites and authentication screens", () =>
{
    foreach (var address in new[] { "https://attacker.example/", "https://www.youtube.com.attacker.example/", "http://www.youtube.com/", "https://accounts.google.com/" })
        Check(!BrowserDetection.HasLoginEvidence(true, address, [new BrowserControl("계정", "avatar-btn")]));
    Check(!BrowserDetection.HasLoginEvidence(false, "https://nid.naver.com/", [new BrowserControl("내 프로필")]));
    Check(!BrowserDetection.HasLoginEvidence(true, "https://www.youtube.com/", [new BrowserControl("계정"), new BrowserControl("로그인")]));
    Check(!BrowserDetection.HasLoginEvidence(false, "https://chzzk.naver.com/", [new BrowserControl("내 정보"), new BrowserControl("로그인하기")]));
    Check(!BrowserDetection.HasLoginEvidence(true, "https://www.youtube.com/", [new BrowserControl("채널 아바타")]));
    Check(!BrowserDetection.HasLoginEvidence(false, "https://chzzk.naver.com/", []));
    Check(!BrowserDetection.IsAuthenticationAddress(true, "https://accounts.google.com.attacker.example/"));
});
Test("An elided address only accepts a matching full HTTPS document URL", () =>
{
    Check(BrowserDetection.DocumentAddressMatches("chzzk.naver.com/", "https://chzzk.naver.com/"));
    Check(BrowserDetection.DocumentAddressMatches("youtube.com/watch", "https://www.youtube.com/watch"));
    foreach (var full in new[] { "http://chzzk.naver.com/", "https://attacker.example/", "https://chzzk.naver.com.attacker.example/", "https://name@chzzk.naver.com/", "https://chzzk.naver.com:444/" })
        Check(!BrowserDetection.DocumentAddressMatches("chzzk.naver.com/", full));
});
Test("Login field matching accepts the Google identifier and rejects passwords and OTPs", () =>
{
    Check(BrowserDetection.IsUserInput(true, "", "identifierId", false));
    Check(BrowserDetection.IsUserInput(true, "이메일 또는 휴대전화", "", false));
    Check(BrowserDetection.IsUserInput(false, "", "id", false));
    Check(!BrowserDetection.IsUserInput(true, "인증 코드 입력", "otp", false));
    Check(!BrowserDetection.IsUserInput(true, "Email", "identifierId", true));
});
Test("Login fields use associated labels and never confuse emailed OTPs with email inputs", () =>
{
    Check(BrowserDetection.IsUserInput(true, "", "", false, label: "이메일 또는 휴대전화"));
    Check(BrowserDetection.IsUserInput(true, "", "", false, help: "Email or phone"));
    Check(!BrowserDetection.IsUserInput(true, "이메일 인증 코드", "", false));
    Check(!BrowserDetection.IsUserInput(true, "Email verification code", "", false));
    Check(!BrowserDetection.IsUserInput(true, "Email", "otp", false));
    Check(!BrowserDetection.IsUserInput(true, "", "", false));
});
AsyncTest("Naver entry waits through the old service URL and opens the login form only once", async () =>
{
    var pages = new Queue<NaverLoginPage>([NaverLoginPage.Loading, NaverLoginPage.SignedOut,
        NaverLoginPage.Service, NaverLoginPage.Service, NaverLoginPage.Loading, NaverLoginPage.FormReady]);
    int opens = 0;
    var result = await NaverLoginPreparation.WaitAsync(_ => Task.FromResult(pages.Dequeue()),
        _ => { opens++; return Task.CompletedTask; }, CancellationToken.None,
        TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1));
    Check(result == NaverLoginPage.FormReady && opens == 1 && pages.Count == 0);
});
AsyncTest("Delayed CHZZK account controls avoid both login navigation and credential submission", async () =>
{
    int probes = 0;
    var result = await NaverLoginPreparation.WaitAsync(_ => Task.FromResult(++probes < 4 ? NaverLoginPage.Service : NaverLoginPage.Authenticated),
        _ => throw new Exception("An existing login must not be navigated away"), CancellationToken.None,
        TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1));
    Check(result == NaverLoginPage.Authenticated && probes == 4);
});
AsyncTest("A CHZZK page with no usable header proceeds to the official form after bounded preparation", async () =>
{
    int probes = 0, opens = 0;
    var result = await NaverLoginPreparation.WaitAsync(_ => Task.FromResult(++probes <= 6 ? NaverLoginPage.Service : NaverLoginPage.FormReady),
        _ => { opens++; return Task.CompletedTask; }, CancellationToken.None,
        TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(1));
    Check(result == NaverLoginPage.FormReady && opens == 1 && probes == 7);
});
AsyncTest("An unknown Naver entry neither navigates nor invents a form when its wait expires", async () =>
{
    var result = await NaverLoginPreparation.WaitAsync(_ => Task.FromResult(NaverLoginPage.Loading),
        _ => throw new Exception("Unknown pages must not be navigated"), CancellationToken.None,
        TimeSpan.FromMilliseconds(25), TimeSpan.FromMilliseconds(1));
    Check(result == NaverLoginPage.Loading);
});
AsyncTest("Naver submits only after both form fields are ready and checkpoints before Enter", async () =>
{
    var phases = new List<int>(); int submissions = 0;
    await NaverLoginFlow.RunAsync(0, phases.Add, _ => Task.FromResult(NaverLoginPage.FormReady),
        (mark, _) => { Check(phases.SequenceEqual(new[] { -1 })); mark(); Check(phases.Last() == 2); submissions++; return Task.CompletedTask; },
        _ => Task.FromResult(true), CancellationToken.None);
    Check(submissions == 1 && phases.SequenceEqual(new[] { -1, 2 }));
});
AsyncTest("Missing Naver input stays in preparation rather than claiming two-factor authentication", async () =>
{
    int phase = 0;
    try
    {
        await NaverLoginFlow.RunAsync(phase, n => phase = n, _ => Task.FromResult(NaverLoginPage.Loading),
            (_, _) => throw new Exception("Must not submit"), _ => throw new Exception("Must not enter challenge checking"), CancellationToken.None);
    }
    catch (UserActionRequiredException ex) { Check(ex.LoginInputPending && phase == -1); return; }
    throw new Exception("An unprepared form was treated as completed");
});
AsyncTest("An authenticated CHZZK entry returns without sending credentials", async () =>
{
    await NaverLoginFlow.RunAsync(-1, _ => { }, _ => Task.FromResult(NaverLoginPage.Authenticated),
        (_, _) => throw new Exception("Must not submit"), _ => throw new Exception("Already proved the account controls"), CancellationToken.None);
});
AsyncTest("Recovered Naver challenges never reopen a login form or repeat a password", async () =>
{
    for (int attempt = 0; attempt < 2; attempt++)
    {
        try
        {
            await NaverLoginFlow.RunAsync(2, _ => throw new Exception("Do not reset submission history"),
                _ => throw new Exception("Do not navigate during 2FA"), (_, _) => throw new Exception("Do not submit again"),
                _ => Task.FromResult(false), CancellationToken.None);
        }
        catch (UserActionRequiredException ex) { Check(!ex.LoginInputPending); continue; }
        throw new Exception("An unverified challenge was completed");
    }
});
AsyncTest("A Naver submission interrupted after its checkpoint cannot submit again on retry", async () =>
{
    int phase = 0, submissions = 0;
    try
    {
        await NaverLoginFlow.RunAsync(phase, n => phase = n, _ => Task.FromResult(NaverLoginPage.FormReady),
            (mark, _) => { mark(); submissions++; throw new System.Windows.Automation.ElementNotAvailableException(); },
            _ => Task.FromResult(false), CancellationToken.None);
    }
    catch (System.Windows.Automation.ElementNotAvailableException) { Check(phase == 2); }
    await NaverLoginFlow.RunAsync(phase, _ => throw new Exception("Do not clear history"),
        _ => throw new Exception("Do not reopen form"), (_, _) => throw new Exception("Do not submit again"), _ => Task.FromResult(true), CancellationToken.None);
    Check(submissions == 1);
});
AsyncTest("Cancellation while preparing Naver prevents any credential submission", async () =>
{
    using var stop = new CancellationTokenSource(); bool cancelled = false;
    try
    {
        await NaverLoginFlow.RunAsync(0, _ => { }, _ => { stop.Cancel(); return Task.FromResult(NaverLoginPage.FormReady); },
            (_, _) => throw new Exception("Must not submit after cancellation"), _ => Task.FromResult(false), stop.Token);
    }
    catch (OperationCanceledException) { cancelled = true; }
    Check(cancelled);
});
AsyncTest("A missing Google email input never submits a password or claims a second-factor stage", async () =>
{
    int phase = -1, passwordCalls = 0;
    try
    {
        await GoogleLoginFlow.RunAsync(phase, p => phase = p, _ => Task.FromResult(false), _ => Task.CompletedTask,
            (_, _) => Task.FromResult(IdentifierResult.Missing), (_, _) => { passwordCalls++; return Task.FromResult(false); }, CancellationToken.None);
        throw new Exception("Expected a login input wait");
    }
    catch (UserActionRequiredException ex) { Check(ex.LoginInputPending); }
    Check(phase == -1 && passwordCalls == 0);
});
AsyncTest("Google waits for the password page and resumes without repeating the email submission", async () =>
{
    int phase = -1, emailCalls = 0, passwordCalls = 0, submissions = 0; bool ready = false, signedIn = false;
    Task<IdentifierResult> Email(Action mark, CancellationToken _) { emailCalls++; mark(); return Task.FromResult(IdentifierResult.Submitted); }
    Task<bool> Password(Action mark, CancellationToken _)
    {
        passwordCalls++;
        if (!ready) return Task.FromResult(false);
        mark(); submissions++; signedIn = true; return Task.FromResult(true);
    }
    try
    {
        await GoogleLoginFlow.RunAsync(phase, p => phase = p, _ => Task.FromResult(signedIn), _ => Task.CompletedTask, Email, Password, CancellationToken.None);
        throw new Exception("Expected to wait for the password page");
    }
    catch (UserActionRequiredException ex) { Check(ex.LoginInputPending); }
    Check(phase == 1 && emailCalls == 1 && submissions == 0);
    ready = true;
    await GoogleLoginFlow.RunAsync(phase, p => phase = p, _ => Task.FromResult(signedIn), _ => Task.CompletedTask, Email, Password, CancellationToken.None);
    Check(phase == 2 && emailCalls == 1 && passwordCalls == 2 && submissions == 1);
});
AsyncTest("Google challenge waiting and recovered sessions never resubmit a password", async () =>
{
    int phase = -1, emailCalls = 0, passwordCalls = 0; bool signedIn = false;
    Task<IdentifierResult> Email(Action mark, CancellationToken _) { emailCalls++; mark(); return Task.FromResult(IdentifierResult.Submitted); }
    Task<bool> Password(Action mark, CancellationToken _) { passwordCalls++; mark(); return Task.FromResult(true); }
    for (int attempt = 0; attempt < 2; attempt++)
    {
        try
        {
            await GoogleLoginFlow.RunAsync(phase, p => phase = p, _ => Task.FromResult(signedIn), _ => Task.CompletedTask, Email, Password, CancellationToken.None);
            throw new Exception("Expected a submitted-login wait");
        }
        catch (UserActionRequiredException ex) { Check(!ex.LoginInputPending); }
    }
    Check(phase == 2 && emailCalls == 1 && passwordCalls == 1);
    signedIn = true;
    await GoogleLoginFlow.RunAsync(phase, p => phase = p, _ => Task.FromResult(signedIn), _ => Task.CompletedTask, Email, Password, CancellationToken.None);
    Check(passwordCalls == 1);
});
AsyncTest("A Google submit interrupted after its checkpoint remains protected on retry", async () =>
{
    int phase = 1, attempts = 0;
    Task<bool> Password(Action mark, CancellationToken _) { attempts++; mark(); throw new InvalidOperationException("Unknown submit outcome"); }
    try
    {
        await GoogleLoginFlow.RunAsync(phase, p => phase = p, _ => Task.FromResult(false), _ => Task.CompletedTask,
            (_, _) => throw new Exception("Email must not repeat"), Password, CancellationToken.None);
        throw new Exception("Expected an interrupted submit");
    }
    catch (InvalidOperationException) { }
    Check(phase == 2);
    try
    {
        await GoogleLoginFlow.RunAsync(phase, p => phase = p, _ => Task.FromResult(false), _ => Task.CompletedTask,
            (_, _) => throw new Exception("Email must not repeat"), Password, CancellationToken.None);
        throw new Exception("Expected a login wait");
    }
    catch (UserActionRequiredException ex) { Check(!ex.LoginInputPending); }
    Check(attempts == 1);
});
AsyncTest("An already-open Google password page and an existing login skip email submission", async () =>
{
    int phase = -1, passwordCalls = 0; bool signedIn = false;
    await GoogleLoginFlow.RunAsync(phase, p => phase = p, _ => Task.FromResult(signedIn), _ => Task.CompletedTask,
        (_, _) => Task.FromResult(IdentifierResult.PasswordPage), (mark, _) => { passwordCalls++; mark(); signedIn = true; return Task.FromResult(true); }, CancellationToken.None);
    Check(phase == 2 && passwordCalls == 1);
    await GoogleLoginFlow.RunAsync(0, _ => throw new Exception("No checkpoint for existing login"), _ => Task.FromResult(true),
        _ => throw new Exception("No navigation for existing login"), (_, _) => throw new Exception("No email input"), (_, _) => throw new Exception("No password input"), CancellationToken.None);
});
Test("Generated CHZZK classes alone never prove login; semantic labels survive CSS changes", () =>
{
    Check(!BrowserDetection.HasLoginEvidence(false, "https://chzzk.naver.com/", [new BrowserControl("", "", "_container_xyz_1 _profile_button_mzph5_36")]));
    Check(!BrowserDetection.HasLoginEvidence(false, "https://chzzk.naver.com/", [new BrowserControl("", "", "_profile_button_8vhvj_1810")]));
    Check(BrowserDetection.HasLoginEvidence(false, "https://chzzk.naver.com/", [new BrowserControl("내 프로필", "changed-id", "_profile_button_new_99")]));
    Check(!BrowserDetection.HasLoginEvidence(false, "https://chzzk.naver.com/", [new BrowserControl("로그인"), new BrowserControl("", "", "_profile_button_mzph5_36")]));
});
AsyncTest("Extension permissions can appear late and are confirmed once before registration completes", async () =>
{
    int probes = 0, confirmationProbes = 0, clicks = 0;
    Check(await ExtensionInstallWaiter.WaitAsync(_ => Task.FromResult(++probes >= 6), _ =>
    {
        confirmationProbes++;
        if (confirmationProbes < 3) return Task.FromResult(false);
        clicks++; return Task.FromResult(true);
    }, TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(2), CancellationToken.None));
    Check(confirmationProbes == 3 && clicks == 1);
});
AsyncTest("An installed extension does not trigger another permission action", async () =>
{
    Check(await ExtensionInstallWaiter.WaitAsync(_ => Task.FromResult(true), _ => throw new Exception("No extra confirmation"),
        TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(2), CancellationToken.None));
});
AsyncTest("Extension wait timeout and cancellation preserve an incomplete installation", async () =>
{
    Check(!await ExtensionInstallWaiter.WaitAsync(_ => Task.FromResult(false), _ => Task.FromResult(false),
        TimeSpan.FromMilliseconds(30), TimeSpan.FromMilliseconds(2), CancellationToken.None));
    using var stop = new CancellationTokenSource(); stop.Cancel(); bool cancelled = false;
    try
    {
        await ExtensionInstallWaiter.WaitAsync(_ => Task.FromResult(false), _ => Task.FromResult(false),
            TimeSpan.FromSeconds(1), TimeSpan.FromMilliseconds(2), stop.Token);
    }
    catch (OperationCanceledException) { cancelled = true; }
    Check(cancelled);
});
AsyncTest("Authentication waits through pending challenges without repeating submissions", async () =>
{
    int probes = 0;
    Check(AuthenticationWaiter.AutomaticWindow >= TimeSpan.FromMinutes(10));
    Check(await AuthenticationWaiter.WaitAsync(_ => Task.FromResult(++probes == 4), TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(2), CancellationToken.None));
    Check(probes == 4);
    Check(!await AuthenticationWaiter.WaitAsync(_ => Task.FromResult(false), TimeSpan.FromMilliseconds(35), TimeSpan.FromMilliseconds(2), CancellationToken.None));
    using var cancellation = new CancellationTokenSource(TimeSpan.FromMilliseconds(20)); bool cancelled = false;
    try { await AuthenticationWaiter.WaitAsync(_ => Task.FromResult(false), TimeSpan.FromSeconds(2), TimeSpan.FromMilliseconds(2), cancellation.Token); }
    catch (OperationCanceledException) { cancelled = true; }
    Check(cancelled);
});
Test("DPAPI protects the local journal key and snapshot payloads", () =>
{
    var bytes = RandomNumberGenerator.GetBytes(32); var protectedBytes = WindowsSecurity.Protect(bytes);
    Check(!bytes.SequenceEqual(protectedBytes) && WindowsSecurity.Unprotect(protectedBytes).SequenceEqual(bytes));
    var area = Path.Combine(Area(), "PCBangSetup"); var key = WindowsSecurity.JournalKey(area);
    Check(key.Length == 32 && !Directory.Exists(area)); // Opening the app writes nothing.
    WindowsSecurity.KeepJournalKey(area, key); Check(WindowsSecurity.JournalKey(area).SequenceEqual(key));
    WindowsSecurity.KeepJournalKey(area, RandomNumberGenerator.GetBytes(32)); Check(WindowsSecurity.JournalKey(area).SequenceEqual(key));
});
Test("A finished session leaves no record, no key and no folder; a new one can follow", () =>
{
    var data = Path.Combine(Area(), "PCBangSetup"); var key = WindowsSecurity.JournalKey(data);
    var records = new JournalStore(Path.Combine(data, "Sessions"), key, () => WindowsSecurity.KeepJournalKey(data, key));
    Check(AppTraces.ForgetRecords(data, records) && !Directory.Exists(data));
    for (int round = 0; round < 2; round++)
    {
        var session = new SessionJournal(); records.Save(session);
        Check(File.Exists(Path.Combine(data, "journal.key")) && WindowsSecurity.JournalKey(data).SequenceEqual(key));
        Check(!AppTraces.ForgetRecords(data, records) && records.Load(session.Id).Id == session.Id && File.Exists(Path.Combine(data, "journal.key")));
        session.Cleaned = true; records.Save(session);
        Check(AppTraces.ForgetRecords(data, records) && !Directory.Exists(data));
    }
});
Test("An open or unreadable record keeps every record and the key", () =>
{
    var data = Path.Combine(Area(), "PCBangSetup"); var key = WindowsSecurity.JournalKey(data);
    var records = new JournalStore(Path.Combine(data, "Sessions"), key, () => WindowsSecurity.KeepJournalKey(data, key));
    var finished = new SessionJournal { Cleaned = true }; records.Save(finished);
    var broken = new SessionJournal { Cleaned = true }; records.Save(broken);
    File.WriteAllText(Path.Combine(records.SessionPath(broken), "journal.json"), "{}");
    Check(!AppTraces.ForgetRecords(data, records) && File.Exists(Path.Combine(data, "journal.key")) && records.Load(finished.Id).Cleaned);
    Check(Directory.Exists(records.SessionPath(broken)));
});
Test("Files that are not the app's own stay in its folder", () =>
{
    var data = Path.Combine(Area(), "PCBangSetup"); var key = WindowsSecurity.JournalKey(data);
    var records = new JournalStore(Path.Combine(data, "Sessions"), key, () => WindowsSecurity.KeepJournalKey(data, key));
    records.Save(new SessionJournal { Cleaned = true });
    File.WriteAllText(Path.Combine(data, "mine.txt"), "x"); Directory.CreateDirectory(Path.Combine(records.Root, "mine")); File.WriteAllText(Path.Combine(records.Root, "mine", "a.txt"), "x");
    Check(AppTraces.ForgetRecords(data, records) && File.Exists(Path.Combine(data, "mine.txt")) && File.Exists(Path.Combine(records.Root, "mine", "a.txt")));
    Check(!File.Exists(Path.Combine(data, "journal.key")));
});
Test("Only the folder this exe unpacked itself to is recognised", () =>
{
    var temp = Area();
    Check(AppTraces.UnpackedFolder([@"C:\Windows\System32\kernel32.dll", Path.Combine(temp, ".net", "PCBangSetup", "a1b2", "wpfgfx_cor3.dll")], temp) == Path.Combine(temp, ".net", "PCBangSetup"));
    foreach (var other in new[] { @"C:\Windows\System32\kernel32.dll", Path.Combine(temp, "PCBangSetup", "a1b2", "x.dll"), Path.Combine(temp, ".net", "x.dll"), Path.Combine(temp, ".net", "PCBangSetup", "x.dll"),
        Path.Combine(temp, ".network", "PCBangSetup", "a1b2", "x.dll"), Path.Combine(temp, ".net", "PCBangSetup", "a1b2", "sub", "x.dll") })
        Check(AppTraces.UnpackedFolder([other], temp) == null, other);
});
AsyncTest("The unpacked folder goes once its files are released, and stays whole until then", async () =>
{
    var parent = Path.Combine(Area(), "한글 & (1)", ".net"); var folder = Path.Combine(parent, "PCBangSetup"); var build = Path.Combine(folder, "a1b2");
    Directory.CreateDirectory(build); string used = Path.Combine(build, "used.dll"), idle = Path.Combine(build, "idle.dll"); File.WriteAllText(used, "x"); File.WriteAllText(idle, "x");
    using (new FileStream(used, FileMode.Open, FileAccess.Read, FileShare.Read))
    {
        using var remover = AppTraces.RemoveAfterRelease(folder)!; await Task.Delay(1500);
        Check(File.Exists(used) && File.Exists(idle) && !remover.HasExited);
    }
    for (int i = 0; i < 60 && Directory.Exists(parent); i++) await Task.Delay(100);
    Check(!Directory.Exists(parent));
});
Test("The dedicated profile never offers to save a password and keeps its other settings", () =>
{
    var profile = Area(); BrowserPreferences.TurnOffPasswordSaving(profile);
    var file = Path.Combine(profile, "Default", "Preferences"); var written = JsonNode.Parse(File.ReadAllText(file))!;
    Check(!written["credentials_enable_service"]!.GetValue<bool>() && !written["credentials_enable_autosignin"]!.GetValue<bool>());
    File.WriteAllText(file, "{\"credentials_enable_service\":true,\"homepage\":\"https://www.google.com/\",\"profile\":{\"name\":\"치지직\"}}"); BrowserPreferences.TurnOffPasswordSaving(profile);
    written = JsonNode.Parse(File.ReadAllText(file))!;
    Check(!written["credentials_enable_service"]!.GetValue<bool>() && written["homepage"]!.GetValue<string>() == "https://www.google.com/" && written["profile"]!["name"]!.GetValue<string>() == "치지직");
    Check(Directory.GetFiles(Path.Combine(profile, "Default")).Length == 1);
    File.WriteAllText(file, "[1]"); BrowserPreferences.TurnOffPasswordSaving(profile); Check(File.ReadAllText(file) == "[1]");
    File.WriteAllText(file, "{broken"); Throws<System.Text.Json.JsonException>(() => BrowserPreferences.TurnOffPasswordSaving(profile)); Check(File.ReadAllText(file) == "{broken");
});
Test("Only the notice of an added extension is closed by itself", () =>
{
    foreach (var title in new[] { "Decibel Limiter이(가) Brave에 추가됨", "오토 치지직이(가) Brave에 추가됨", "Picture-in-Picture Extension (by Google)이(가) Brave에 추가됨", "Decibel Limiter has been added to Brave", "Decibel Limiter added to Chrome" })
        Check(BrowserDetection.IsExtensionAddedNotice(title), title);
    foreach (var title in new[] { "", "비밀번호를 저장하시겠습니까?", "\"Decibel Limiter\"을(를) 추가하시겠습니까?", "Windows 보안", "패스키 사용", "치지직 - CHZZK - Brave", "Brave에 추가됨" })
        Check(!BrowserDetection.IsExtensionAddedNotice(title), title);
    Check(BrowserDetection.IsCloseButton("닫기") && BrowserDetection.IsCloseButton("Close") && !BrowserDetection.IsCloseButton("취소") && !BrowserDetection.IsCloseButton("단축키 관리"));
});
Test("CHZZK's nameless account button is made up for by the studio link of signed-in visitors", () =>
{
    const string page = "https://chzzk.naver.com/";
    BrowserControl[] common = [new("오늘 하루 보지 않기"), new("닫기"), new("메뉴 확장"), new("치지직"), new("검색"), new("연말결산"), new("게임"), new("e스포츠"), new("스포츠"), new("엔터+"), new("치즈팜"), new("")];
    Check(BrowserDetection.HasLoginEvidence(false, page, [.. common, new("스튜디오")]));
    Check(!BrowserDetection.HasLoginEvidence(false, page, common) && !BrowserDetection.HasLoginEvidence(false, page, [.. common, new("로그인")]));
    Check(!BrowserDetection.HasLoginEvidence(false, page, [.. common, new("스튜디오"), new("로그인")]) && !BrowserDetection.HasLoginEvidence(true, "https://www.youtube.com/", [new("스튜디오")]));
    // The second proof, after this session's own submission.
    Check(BrowserDetection.ShowsNoSignIn(false, page, common) && !BrowserDetection.ShowsNoSignIn(false, page, [.. common, new("로그인")]));
    Check(!BrowserDetection.ShowsNoSignIn(false, page, common[..5]) && !BrowserDetection.ShowsNoSignIn(false, "https://nid.naver.com/", common) && !BrowserDetection.ShowsNoSignIn(true, "https://accounts.google.com/", common));
});
Test("Unsigned downloads cannot be launched as official installers", () =>
{
    var path = Path.Combine(Area(), "fake.exe"); File.WriteAllText(path, "not an executable"); Throws<SetupException>(() => WindowsSecurity.VerifyPublisher(path, true));
});
AsyncTest("Interrupted downloads remove their partial file", async () =>
{
    var folder = Area(); using var cancellation = new CancellationTokenSource();
    using var http = new HttpClient(new FakeHttpHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
    { RequestMessage = request, Content = new StreamContent(new InterruptedStream(cancellation)) }));
    bool cancelled = false;
    try { await new OfficialDownloads(http).AnyDeskAsync(folder, _ => { }, cancellation.Token); }
    catch (OperationCanceledException) { cancelled = true; }
    Check(cancelled && !File.Exists(Path.Combine(folder, "AnyDesk.exe.part")) && !File.Exists(Path.Combine(folder, "AnyDesk.exe")));
});
AsyncTest("An unexpected download redirect is rejected", async () =>
{
    var folder = Area(); using var http = new HttpClient(new FakeHttpHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
    { RequestMessage = new HttpRequestMessage(HttpMethod.Get, "https://attacker.example.test/AnyDesk.exe"), Content = new ByteArrayContent([1, 2, 3]) }));
    bool blocked = false;
    try { await new OfficialDownloads(http).AnyDeskAsync(folder, _ => { }, CancellationToken.None); } catch (SetupException) { blocked = true; }
    Check(blocked && Directory.GetFiles(folder).Length == 0);
});
AsyncTest("Tampered Brave release metadata cannot supply a third-party executable", async () =>
{
    var folder = Area(); using var http = new HttpClient(new FakeHttpHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
    { RequestMessage = request, Content = new StringContent("{\"assets\":[{\"name\":\"brave-v1.2.3-win32-x64.zip\",\"browser_download_url\":\"https://attacker.example.test/brave.zip\",\"digest\":\"sha256:0000000000000000000000000000000000000000000000000000000000000000\"}]}") }));
    bool blocked = false;
    try { await new OfficialDownloads(http).BraveAsync(folder, _ => { }, CancellationToken.None); } catch (SetupException) { blocked = true; }
    Check(blocked && Directory.GetFiles(folder).Length == 0);
});
AsyncTest("Brave comes as its own ZIP, not as another edition, its symbols or an installer", async () =>
{
    var folder = Area(); byte[] archive = [80, 75, 5, 6]; string hash = "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(archive)).ToLowerInvariant();
    string Entry(string name) => $"{{\"name\":\"{name}\",\"browser_download_url\":\"https://github.com/brave/brave-browser/releases/download/v1.2.3/{name}\",\"digest\":\"{hash}\"}}";
    var names = new[] { "brave-origin-v1.2.3-win32-x64.zip", "brave-v1.2.3-win32-x64-symbols.zip", "brave-v1.2.3-win32-arm64.zip", "brave-v1.2.3-win32-x64.zip", "brave-v1.2.3-win32-x64.zip.sha256", "BraveBrowserStandaloneSilentSetup.exe" };
    using var http = new HttpClient(new FakeHttpHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
    { RequestMessage = request, Content = request.RequestUri!.Host == "api.github.com" ? new StringContent("{\"assets\":[" + string.Join(',', names.Select(Entry)) + "]}") : new ByteArrayContent(archive) }));
    var file = await new OfficialDownloads(http).BraveAsync(folder, _ => { }, CancellationToken.None);
    Check(Path.GetFileName(file) == "brave-v1.2.3-win32-x64.zip" && File.ReadAllBytes(file).SequenceEqual(archive));
});
AsyncTest("The app finds a newer release of itself and nothing else", async () =>
{
    string answer = ""; HttpMethod? method = null;
    using var http = new HttpClient(new FakeHttpHandler(request => { method = request.Method; return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = new HttpRequestMessage(HttpMethod.Head, answer), Content = new ByteArrayContent([]) }; }));
    async Task<string?> Newer(string url, string current) { answer = url; return (await new AppUpdate(@"X:\PCBangSetup.exe", Version.Parse(current), new OfficialDownloads(http)).NewerAsync(CancellationToken.None))?.ToString(); }
    const string tag = "https://github.com/JaeHeonLEE-0829/PC_Bang_Auto_Setting_APP/releases/tag/";
    Check(await Newer(tag + "v1.0.19", "1.0.18") == "1.0.19" && method == HttpMethod.Head); Check(await Newer(tag + "v1.0.100", "1.0.18") == "1.0.100");
    Check(await Newer(tag + "v1.0.18", "1.0.18") == null); Check(await Newer(tag + "v1.0.9", "1.0.18") == null);
    Check(await Newer("https://github.com/JaeHeonLEE-0829/PC_Bang_Auto_Setting_APP/releases", "1.0.18") == null); Check(await Newer("https://attacker.example.test/releases/tag/v9.9.9", "1.0.18") == null);
    Check(await Newer(tag + "v2.0.0-beta", "1.0.18") == null);
});
AsyncTest("A downloaded version of the app is checked and what was broken off is removed", async () =>
{
    var home = Area(); var app = Path.Combine(home, "PCBangSetup.exe"); File.WriteAllText(app, "old");
    byte[] fresh = File.ReadAllBytes(Environment.ProcessPath!); var info = System.Diagnostics.FileVersionInfo.GetVersionInfo(Environment.ProcessPath!); var version = new Version(info.FileMajorPart, info.FileMinorPart, info.FileBuildPart);
    string hash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(fresh));
    using var http = new HttpClient(new FakeHttpHandler(request => new HttpResponseMessage(HttpStatusCode.OK)
    {
        RequestMessage = request, Content = request.RequestUri!.Host == "api.github.com"
        ? new StringContent($"{{\"assets\":[{{\"name\":\"PCBangSetup.exe\",\"browser_download_url\":\"https://github.com/JaeHeonLEE-0829/PC_Bang_Auto_Setting_APP/releases/download/v9/PCBangSetup.exe\",\"digest\":\"sha256:{hash}\"}}]}}") : new ByteArrayContent(fresh)
    }));
    var folder = Path.Combine(home, "PCBangSetup.update"); var update = new AppUpdate(Path.Combine(home, "PCBangSetup (1).exe"), new Version(0, 1, 0), new OfficialDownloads(http));
    Check(await update.DownloadAsync(version, _ => { }, CancellationToken.None) == Path.Combine(folder, "PCBangSetup (1).exe"));
    update = new AppUpdate(app, new Version(0, 1, 0), new OfficialDownloads(http));
    var file = await update.DownloadAsync(version, _ => { }, CancellationToken.None);
    Check(file == Path.Combine(folder, "PCBangSetup.exe") && File.ReadAllBytes(file).SequenceEqual(fresh) && File.ReadAllText(app) == "old");
    bool refused = false; try { await update.DownloadAsync(new Version(9, 9, 9), _ => { }, CancellationToken.None); } catch (SetupException) { refused = true; }
    Check(refused && !Directory.Exists(folder)); hash = new string('0', 64); refused = false;
    try { await update.DownloadAsync(version, _ => { }, CancellationToken.None); } catch (SetupException) { refused = true; }
    Check(refused && !Directory.Exists(folder) && File.ReadAllText(app) == "old");
});
Test("The new exe takes the old one's place, and leaves it where that is not possible", () =>
{
    var home = Area(); var app = Path.Combine(home, "PCBangSetup.exe"); var folder = Path.Combine(home, "PCBangSetup.update"); var fresh = Path.Combine(folder, "PCBangSetup.exe");
    Directory.CreateDirectory(folder); File.WriteAllText(app, "old"); File.WriteAllText(fresh, "new"); var opened = new List<string>();
    Check(AppUpdate.TakePlace(fresh, app, int.MaxValue, (target, argument) => opened.Add(target + argument)) && File.ReadAllText(app) == "new" && opened.SequenceEqual([app + AppUpdate.UpdatedArgument]));
    AppUpdate.RemoveRest(app); Check(!Directory.Exists(folder)); opened.Clear();
    Directory.CreateDirectory(folder); File.WriteAllText(fresh, "newer");
    using (new FileStream(app, FileMode.Open, FileAccess.Read, FileShare.Read))
        Check(!AppUpdate.TakePlace(fresh, app, int.MaxValue, (target, argument) => opened.Add(target + argument), TimeSpan.FromMilliseconds(300)));
    Check(File.ReadAllText(app) == "new" && opened.SequenceEqual([app + AppUpdate.FailedArgument]) && !File.Exists(app + ".part"));
    // The new exe runs meanwhile, so its own file stays where it is.
    opened.Clear();
    using (new FileStream(fresh, FileMode.Open, FileAccess.Read, FileShare.Read))
        Check(AppUpdate.TakePlace(fresh, app, int.MaxValue, (target, argument) => opened.Add(argument)) && File.ReadAllText(app) == "newer" && opened.SequenceEqual([AppUpdate.UpdatedArgument]));
    AppUpdate.RemoveRest(app); Check(Directory.GetFileSystemEntries(home).Length == 1);
});
Test("Only taskbar menus of this session's programs are removed", () =>
{
    var recent = Area(); var lists = Directory.CreateDirectory(Path.Combine(recent, "CustomDestinations")).FullName; var since = DateTime.UtcNow.AddMinutes(-1); const string session = @"C:\Users\사용자\AppData\Local\PCBangSetup\Sessions\0123";
    string Menu(string name, string text, bool odd = false, bool old = false)
    {
        var file = Path.Combine(lists, name + ".customDestinations-ms"); byte[] body = [.. (odd ? new byte[] { 1 } : []), .. Encoding.Unicode.GetBytes("..." + text + "...")];
        File.WriteAllBytes(file, body); if (old) File.SetCreationTimeUtc(file, DateTime.UtcNow.AddDays(-1)); return file;
    }
    var mine = Menu("a", session.ToUpperInvariant() + @"\Brave\brave.exe"); var shifted = Menu("b", session + @"\Profile https://example.com/", odd: true);
    var other = Menu("c", @"C:\Program Files\Other\other.exe"); var earlier = Menu("d", session, old: true); var empty = Path.Combine(lists, "e.customDestinations-ms"); File.WriteAllBytes(empty, []);
    ProgramTraces.ForgetTaskbarMenus(recent, [session], since);
    Check(!File.Exists(mine) && !File.Exists(shifted) && File.Exists(other) && File.Exists(earlier) && File.Exists(empty));
    var local = Area(); var icons = Directory.CreateDirectory(Path.Combine(local, "Packages", "Microsoft.Windows.Search_x", "LocalState", "AppIconCache", "100")).FullName;
    File.WriteAllText(Path.Combine(icons, "local_cloudvault"), ""); File.WriteAllText(Path.Combine(icons, "other"), ""); ProgramTraces.ForgetSearchIcon(local, "local_cloudvault");
    Check(Directory.GetFiles(icons).Select(Path.GetFileName).SequenceEqual(["other"])); ProgramTraces.ForgetSearchIcon(Area(), "local_cloudvault");
});
Test("AnyDesk's rest is removed only where it was not there before, and recordings stay", () =>
{
    var videos = Area(); var temp = Area(); string key = @"Software\PCBangSetupTests-" + Guid.NewGuid().ToString("N"); var traces = new AnyDeskTraces(videos, temp, key);
    void Create() { Directory.CreateDirectory(Path.Combine(videos, "AnyDesk", "screen recordings")); File.WriteAllText(Path.Combine(temp, "gcapi.dll"), ""); Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key).Dispose(); }
    try
    {
        var added = traces.Absent(); Check(added.Count == 3); Create(); Check(traces.Absent().Count == 0);
        traces.Remove([]); Check(traces.Absent().Count == 0); traces.Remove(added); Check(traces.Absent().Count == 3 && Directory.Exists(videos));
        Create(); File.WriteAllText(Path.Combine(videos, "AnyDesk", "screen recordings", "mine.anydesk"), ""); traces.Remove(added); Check(File.Exists(Path.Combine(videos, "AnyDesk", "screen recordings", "mine.anydesk")));
    }
    finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(key, false); }
});
Test("The icon on the desktop opens the dedicated browser and never replaces a file", () =>
{
    var desktop = Area(); var path = DesktopShortcut.Create(desktop, Path.Combine(Environment.SystemDirectory, "cmd.exe"), BrowserAutomation.Arguments(@"C:\Users\홍 길동\Profile"));
    Check(path == Path.Combine(desktop, DesktopShortcut.Name) && Encoding.Unicode.GetString(File.ReadAllBytes(path)) is var even && Encoding.Unicode.GetString(File.ReadAllBytes(path), 1, (int)new FileInfo(path).Length - 1) is var odd
        && (even + odd).Contains("\"--user-data-dir=C:\\Users\\홍 길동\\Profile\" --no-first-run"));
    Check(DesktopShortcut.Create(desktop, "x", []) == null);
});
Test("AnyDesk existing configuration is restored byte for byte", () =>
{
    var area = Area(); var store = Store(area); var j = new SessionJournal(); store.Save(j);
    var roaming = Path.Combine(area, "Roaming"); Directory.CreateDirectory(Path.Combine(roaming, "AnyDesk"));
    var config = Path.Combine(roaming, "AnyDesk", "system.conf"); File.WriteAllText(config, "existing-secret-token");
    var service = new AnyDeskState(store, roaming, () => false); service.Capture(j);
    Check(!Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(store.SessionPath(j), "anydesk.snapshot"))).Contains("existing-secret-token"));
    File.WriteAllText(config, "session-new-data"); File.WriteAllText(Path.Combine(roaming, "AnyDesk", "new.trace"), "new-log");
    service.Restore(j); Check(File.ReadAllText(config) == "existing-secret-token"); Check(!File.Exists(Path.Combine(roaming, "AnyDesk", "new.trace")));
});
Test("AnyDesk config created by this session is removed", () =>
{
    var area = Area(); var store = Store(area); var j = new SessionJournal(); store.Save(j); var roaming = Path.Combine(area, "Roaming"); Directory.CreateDirectory(roaming);
    var service = new AnyDeskState(store, roaming, () => false); service.Capture(j); Directory.CreateDirectory(Path.Combine(roaming, "AnyDesk"));
    File.WriteAllText(Path.Combine(roaming, "AnyDesk", "user.conf"), "new-data"); service.Restore(j); Check(!Directory.Exists(Path.Combine(roaming, "AnyDesk")));
});
Test("AnyDesk restore waits while another AnyDesk is running", () =>
{
    var area = Area(); var store = Store(area); var j = new SessionJournal(); store.Save(j); var roaming = Path.Combine(area, "Roaming"); Directory.CreateDirectory(roaming);
    var service = new AnyDeskState(store, roaming, () => true); service.Capture(j); Throws<SetupException>(() => service.Restore(j)); Check(j.AnyDeskSnapshotTaken);
});
AsyncTest("Setup pauses for user action and resumes only the pending step", async () =>
{
    var calls = new Dictionary<string, int>(); var store = Store(Area());
    var engine = new SetupCoordinator(store, (id, _, resume, _) =>
    {
        calls[id] = calls.GetValueOrDefault(id) + 1;
        if (id == "google" && !resume) throw new UserActionRequiredException("Additional authentication");
        return Task.CompletedTask;
    });
    engine.WaitingChanged += waiting => { if (waiting) engine.Continue(true); };
    await engine.RunAsync(data, false, CancellationToken.None);
    Check(engine.Journal!.Steps.Values.All(s => s == StepState.Completed)); Check(calls["google"] == 2 && calls["brave"] == 1);
});
AsyncTest("Retry does not rerun completed installation steps", async () =>
{
    var calls = new Dictionary<string, int>(); bool fail = true;
    var engine = new SetupCoordinator(Store(Area()), (id, _, _, _) =>
    { calls[id] = calls.GetValueOrDefault(id) + 1; if (id == "autochzzk" && fail) throw new SetupException("Offline"); return Task.CompletedTask; });
    await engine.RunAsync(data, false, CancellationToken.None); Check(engine.Journal!.Steps["autochzzk"] == StepState.Failed);
    fail = false; await engine.RunAsync(data, true, CancellationToken.None);
    Check(calls["brave"] == 1 && calls["autochzzk"] == 2 && engine.Journal.Steps["autochzzk"] == StepState.Completed);
});
AsyncTest("Cancellation during authentication leaves a recoverable session", async () =>
{
    var store = Store(Area()); using var cancellation = new CancellationTokenSource();
    var engine = new SetupCoordinator(store, (id, _, _, _) => { if (id == "naver") throw new UserActionRequiredException("2FA"); return Task.CompletedTask; });
    engine.WaitingChanged += waiting => { if (waiting) cancellation.Cancel(); };
    await engine.RunAsync(data, false, cancellation.Token); Check(engine.Journal!.Steps["naver"] == StepState.Cancelled); Check(store.Recover().Sessions.Count == 1);
});
AsyncTest("An explicit retry restores skipped extensions without rerunning completed setup", async () =>
{
    var calls = new Dictionary<string, int>(); bool allowInstall = false; var store = Store(Area());
    var engine = new SetupCoordinator(store, (id, _, _, _) =>
    {
        calls[id] = calls.GetValueOrDefault(id) + 1;
        if (id == "decibel" && !allowInstall) throw new UserActionRequiredException("Install extension");
        return Task.CompletedTask;
    });
    engine.WaitingChanged += waiting => { if (waiting) engine.Continue(false); };
    await engine.RunAsync(data, false, CancellationToken.None);
    Check(engine.Journal!.Steps["decibel"] == StepState.Skipped);
    allowInstall = true; engine.RetrySkippedSteps();
    Check(engine.Journal.Steps["decibel"] == StepState.Pending);
    await engine.RunAsync(data, true, CancellationToken.None);
    Check(engine.Journal.Steps["decibel"] == StepState.Completed && calls["decibel"] == 2 && calls["brave"] == 1);
    Check(store.Load(engine.Journal.Id).StepMessages["decibel"] == "준비 완료");
});
AsyncTest("User-confirmed logins advance once and are preserved on retry and recovery", async () =>
{
    var calls = new Dictionary<string, int>(); var store = Store(Area()); bool fail = true;
    var engine = new SetupCoordinator(store, (id, _, _, _) =>
    {
        calls[id] = calls.GetValueOrDefault(id) + 1;
        if (id is "naver" or "google") throw new UserActionRequiredException("Account menu is unavailable");
        if (id == "autochzzk" && fail) throw new SetupException("Offline");
        return Task.CompletedTask;
    });
    engine.WaitingChanged += waiting => { if (waiting) Check(engine.ConfirmLogin()); };
    Check(!engine.ConfirmLogin());
    await engine.RunAsync(data, false, CancellationToken.None);
    Check(engine.Journal!.Steps["naver"] == StepState.UserConfirmed && engine.Journal.Steps["google"] == StepState.UserConfirmed);
    Check(store.Load(engine.Journal.Id).Steps["google"] == StepState.UserConfirmed);
    fail = false; await engine.RunAsync(data, true, CancellationToken.None);
    Check(calls["naver"] == 1 && calls["google"] == 1 && calls["autochzzk"] == 2);
    Check(engine.WaitingStepId == null && !engine.ConfirmLogin());
});
AsyncTest("Completed two-factor authentication automatically advances without a second login attempt", async () =>
{
    var calls = new Dictionary<string, int>();
    var engine = new SetupCoordinator(Store(Area()), (id, _, _, _) =>
    {
        calls[id] = calls.GetValueOrDefault(id) + 1;
        if (id is "naver" or "google") throw new UserActionRequiredException("Waiting for 2FA");
        return Task.CompletedTask;
    }, async (_, token) => { await Task.Delay(30, token); return true; });
    await engine.RunAsync(data, false, CancellationToken.None);
    Check(engine.Journal!.Steps["naver"] == StepState.Completed && engine.Journal.Steps["google"] == StepState.Completed);
    Check(calls["naver"] == 1 && calls["google"] == 1 && engine.WaitingStepId == null);
});
AsyncTest("A replaced login element is retried without a failed badge or another password submission", async () =>
{
    var store = Store(Area()); int submissions = 0, probes = 0; var failures = new List<string>();
    SetupCoordinator? engine = null;
    engine = new SetupCoordinator(store, (id, _, _, _) =>
    {
        if (id == "naver")
        {
            submissions++; engine!.Journal!.LoginPhases[id] = 2;
            throw new UserActionRequiredException("Synthetic authentication in progress");
        }
        return Task.CompletedTask;
    }, (_, _) => ++probes == 1
        ? throw new System.Windows.Automation.ElementNotAvailableException("Synthetic DOM replacement") : Task.FromResult(true));
    engine.Updated += update => { if (update.State == StepState.Failed) failures.Add(update.Id); };
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(6));
    await engine.RunAsync(data, false, deadline.Token);
    Check(engine.Journal!.Steps["naver"] == StepState.Completed && failures.Count == 0);
    Check(submissions == 1 && probes == 2 && store.Load(engine.Journal.Id).LoginPhases["naver"] == 2);
});
AsyncTest("CHZZK entry screen replacements automatically resume input without a manual retry", async () =>
{
    int calls = 0, submissions = 0, manualWaits = 0; SetupCoordinator? engine = null;
    engine = new SetupCoordinator(Store(Area()), (id, _, _, _) =>
    {
        if (id == "naver")
        {
            calls++; engine!.Journal!.LoginPhases[id] = -1;
            if (calls <= 3) throw new System.Windows.Automation.ElementNotAvailableException("Synthetic initial CHZZK replacement");
            engine.Journal.LoginPhases[id] = 2; submissions++;
        }
        return Task.CompletedTask;
    });
    engine.WaitingChanged += waiting => { if (waiting) manualWaits++; };
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(4));
    await engine.RunAsync(data, false, deadline.Token);
    Check(engine.Journal!.Steps["naver"] == StepState.Completed && calls == 4 && submissions == 1 && manualWaits == 0);
});
AsyncTest("Persistent CHZZK replacements stop automatic input recovery after three retries", async () =>
{
    int calls = 0; using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(4));
    var engine = new SetupCoordinator(Store(Area()), (id, _, _, _) =>
    { if (id == "naver") { calls++; throw new System.Windows.Automation.ElementNotAvailableException(); } return Task.CompletedTask; });
    engine.WaitingChanged += waiting => { if (waiting) stop.Cancel(); };
    await engine.RunAsync(data, false, stop.Token);
    Check(calls == 4 && engine.Journal!.Steps["naver"] == StepState.Cancelled);
});
AsyncTest("A login redirect during the step pauses and verifies without resubmitting credentials", async () =>
{
    var store = Store(Area()); int submissions = 0; SetupCoordinator? engine = null;
    engine = new SetupCoordinator(store, (id, _, _, _) =>
    {
        if (id == "naver")
        {
            submissions++; engine!.Journal!.LoginPhases[id] = 2;
            throw new System.Windows.Automation.ElementNotAvailableException("Synthetic redirect after submission");
        }
        return Task.CompletedTask;
    }, (_, _) => Task.FromResult(true));
    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(3));
    await engine.RunAsync(data, false, deadline.Token);
    Check(engine.Journal!.Steps["naver"] == StepState.Completed && submissions == 1);
    Check(store.Load(engine.Journal.Id).LoginPhases["naver"] == 2);
});
AsyncTest("A vanished save-password popup cannot turn a verified login into a failure", async () =>
{
    int submissions = 0, dismisses = 0; var failed = new List<string>(); var store = Store(Area());
    var engine = new SetupCoordinator(store, (id, _, _, _) =>
    {
        if (id == "naver") { submissions++; throw new UserActionRequiredException("Synthetic challenge"); }
        return Task.CompletedTask;
    }, (_, _) => Task.FromResult(true), _ =>
    {
        dismisses++; throw new System.Windows.Automation.ElementNotAvailableException("Synthetic popup replacement");
    });
    engine.Updated += update => { if (update.State == StepState.Failed) failed.Add(update.Id); };
    await engine.RunAsync(data, false, CancellationToken.None);
    Check(engine.Journal!.Steps["naver"] == StepState.Completed && store.Load(engine.Journal.Id).Steps["naver"] == StepState.Completed);
    Check(submissions == 1 && dismisses == 1 && failed.Count == 0);
});
AsyncTest("Known post-login popup UI errors remain informational without retrying the popup", async () =>
{
    foreach (var error in new Exception[] { new UserActionRequiredException("Synthetic popup blocked"),
        new System.Runtime.InteropServices.COMException(), new InvalidOperationException() })
    {
        int calls = 0, reports = 0;
        await VerifiedLoginCleanup.RunAsync(_ => { calls++; throw error; }, _ => reports++, CancellationToken.None);
        Check(calls == 1 && reports == 1);
    }
});
AsyncTest("Cancellation after login confirmation still cancels setup and preserves submission history", async () =>
{
    using var stop = new CancellationTokenSource(); SetupCoordinator? engine = null;
    engine = new SetupCoordinator(Store(Area()), (id, _, _, _) =>
    {
        if (id == "naver") { engine!.Journal!.LoginPhases[id] = 2; throw new UserActionRequiredException("Synthetic challenge"); }
        return Task.CompletedTask;
    }, (_, _) => Task.FromResult(true), ct => { stop.Cancel(); return Task.FromCanceled(ct); });
    await engine.RunAsync(data, false, stop.Token);
    Check(engine.Journal!.Steps["naver"] == StepState.Cancelled && engine.Journal.LoginPhases["naver"] == 2);
});
AsyncTest("Unexpected non-UI errors in post-login cleanup are not silently hidden", async () =>
{
    bool failed = false;
    try { await VerifiedLoginCleanup.RunAsync(_ => throw new IOException("Synthetic storage error"), null, CancellationToken.None); }
    catch (IOException) { failed = true; }
    Check(failed);
});
AsyncTest("Password and target edits reset only the affected completed steps", async () =>
{
    var engine = new SetupCoordinator(Store(Area()), (_, _, _, _) => Task.CompletedTask);
    await engine.RunAsync(data, false, CancellationToken.None);
    engine.Journal!.LoginPhases["naver"] = 2; engine.Journal.LoginPhases["google"] = 2; engine.Journal.AnyDeskConnectionRequested = true;
    var updated = data with { Google = data.Google with { Password = "corrected-password" }, AnyDeskAddress = "987654321" };
    engine.UpdateVault(data, updated);
    Check(!engine.Journal.LoginPhases.ContainsKey("google") && engine.Journal.LoginPhases["naver"] == 2);
    Check(engine.Journal.Steps["google"] == StepState.Pending && engine.Journal.Steps["naver"] == StepState.Completed && engine.Journal.Steps["brave"] == StepState.Completed);
    Check(!engine.Journal.AnyDeskConnectionRequested && engine.Journal.Steps["anydesk"] == StepState.Pending);
});
AsyncTest("Session resume preserves the profile, completed installs and login submission phase", async () =>
{
    var store = Store(Area()); var first = new SetupCoordinator(store, (_, _, _, _) => Task.CompletedTask);
    await first.RunAsync(data, false, CancellationToken.None); var journal = first.Journal!;
    journal.Steps["naver"] = StepState.UserConfirmed; journal.Steps["google"] = StepState.Completed; journal.LoginPhases["google"] = 2;
    var profile = Path.Combine(store.SessionPath(journal), "Profile"); Directory.CreateDirectory(profile); File.WriteAllText(Path.Combine(profile, "keep.txt"), "keep"); store.Save(journal);
    var second = new SetupCoordinator(store); second.ResumeSession(journal.Id);
    Check(File.Exists(Path.Combine(profile, "keep.txt")) && second.Journal!.Steps["brave"] == StepState.Completed);
    Check(second.Journal!.Steps["naver"] == StepState.Pending && second.Journal.Steps["google"] == StepState.Pending && second.Journal.LoginPhases["google"] == 2);
});
AsyncTest("Manual login confirmation cannot complete extension installation", async () =>
{
    var engine = new SetupCoordinator(Store(Area()), (id, _, _, _) =>
    { if (id == "decibel") throw new UserActionRequiredException("Install extension"); return Task.CompletedTask; });
    engine.WaitingChanged += waiting => { if (waiting) { Check(!engine.ConfirmLogin()); engine.Continue(false); } };
    await engine.RunAsync(data, false, CancellationToken.None);
    Check(engine.Journal!.Steps["decibel"] == StepState.Skipped);
});
AsyncTest("Cancellation wins over a concurrent manual login confirmation", async () =>
{
    using var cancellation = new CancellationTokenSource();
    var engine = new SetupCoordinator(Store(Area()), (id, _, _, _) =>
    { if (id == "naver") throw new UserActionRequiredException("2FA"); return Task.CompletedTask; });
    engine.WaitingChanged += waiting => { if (waiting) { cancellation.Cancel(); engine.ConfirmLogin(); } };
    await engine.RunAsync(data, false, cancellation.Token);
    Check(engine.Journal!.Steps["naver"] == StepState.Cancelled && engine.WaitingStepId == null);
});
AsyncTest("Failed browser setup blocks dependent steps but permits CloudVault and AnyDesk", async () =>
{
    var calls = new List<string>(); var engine = new SetupCoordinator(Store(Area()), (id, _, _, _) =>
    { calls.Add(id); if (id == "brave") throw new SetupException("blocked"); return Task.CompletedTask; });
    await engine.RunAsync(data, false, CancellationToken.None);
    Check(calls.SequenceEqual(new[] { "brave", "cloudvault", "anydesk" })); Check(engine.Journal!.Steps["google"] == StepState.Failed);
});
AsyncTest("Cleanup preserves original vaults and ordinary downloads", async () =>
{
    var area = Area(); var store = Store(area); var j = new SessionJournal(); store.Save(j);
    Directory.CreateDirectory(Path.Combine(store.SessionPath(j), "Profile")); Directory.CreateDirectory(Path.Combine(store.SessionPath(j), "Downloads"));
    File.WriteAllText(Path.Combine(store.SessionPath(j), "Profile", "Cookies"), "session-cookie");
    var original = Path.Combine(area, "original.pcvault"); File.WriteAllBytes(original, encrypted); var ordinary = Path.Combine(area, "ordinary.pdf"); File.WriteAllText(ordinary, "user-download");
    var errors = await new SetupCoordinator(store).CleanupAsync([j]); Check(errors.Count == 0); Check(File.Exists(original) && File.Exists(ordinary));
    Check(!Directory.Exists(Path.Combine(store.SessionPath(j), "Profile")) && store.Load(j.Id).Cleaned);
    Check((await new SetupCoordinator(store).CleanupAsync([store.Load(j.Id)])).Count == 0);
});
AsyncTest("A locked profile remains recoverable and a second cleanup succeeds", async () =>
{
    var area = Area(); var store = Store(area); var j = new SessionJournal(); store.Save(j); var profile = Path.Combine(store.SessionPath(j), "Profile"); Directory.CreateDirectory(profile);
    var path = Path.Combine(profile, "Cookies"); File.WriteAllText(path, "locked-cookie"); var engine = new SetupCoordinator(store);
    using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    { Check((await engine.CleanupAsync([j])).Count > 0); Check(!store.Load(j.Id).Cleaned); }
    Check((await engine.CleanupAsync([j])).Count == 0 && store.Load(j.Id).Cleaned);
});

AsyncTest("Cleanup discovers multiple unrecorded AnyDesk images and preserves another location", async () =>
{
    var area = Area(); var store = Store(area); var journal = new SessionJournal(); store.Save(journal);
    var downloads = Path.Combine(store.SessionPath(journal), "Downloads"); Directory.CreateDirectory(downloads);
    var ownedImage = Path.Combine(downloads, "AnyDesk.exe");
    // A harmless native loopback process reproduces a running portable executable lock.
    File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), ownedImage);
    var foreignFolder = Path.Combine(area, "existing-program"); Directory.CreateDirectory(foreignFolder);
    var foreignImage = Path.Combine(foreignFolder, "AnyDesk.exe"); File.Copy(ownedImage, foreignImage);
    var originalVault = Path.Combine(area, "original.pcvault"); File.WriteAllBytes(originalVault, encrypted);
    using var first = CleanupTestProcess.Start(ownedImage);
    using var second = CleanupTestProcess.Start(ownedImage);
    using var foreign = CleanupTestProcess.Start(foreignImage);
    try
    {
        var found = ProcessTools.FindSessionProcesses(Path.Combine(store.SessionPath(journal), "Profile"), ownedImage);
        Check(found.Count == 2 && found.Any(p => p.Id == first.Id) && found.Any(p => p.Id == second.Id));
        Check(found.All(p => p.Id != foreign.Id) && journal.Processes.Count == 0);
        var errors = await new SetupCoordinator(store).CleanupAsync([journal]);
        Check(errors.Count == 0, string.Join("; ", errors));
        Check(first.HasExited && second.HasExited && !foreign.HasExited);
        Check(!Directory.Exists(downloads) && File.Exists(foreignImage) && File.Exists(originalVault));
        var saved = store.Load(journal.Id);
        Check(saved.Cleaned && saved.Processes.Count == 2 && saved.Processes.All(p => p.Id != foreign.Id));
        Check((await new SetupCoordinator(store).CleanupAsync([saved])).Count == 0);
    }
    finally
    {
        foreach (var process in new[] { first, second, foreign })
            if (!process.HasExited) { process.Kill(true); await process.WaitForExitAsync(); }
    }
});
AsyncTest("Stopping a program takes its own processes along and leaves a game that was started from it running", async () =>
{
    var area = Area(); string own = Path.Combine(area, "own.exe"), game = Path.Combine(area, "game.exe");
    File.Copy(Path.Combine(Environment.SystemDirectory, "cmd.exe"), own); File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), game);
    // own → own → game, as a browser, its helper and what a page started.
    using var program = Process.Start(new ProcessStartInfo(own, $"/c \"\"{own}\" /c \"\"{game}\" -n 60 127.0.0.1\"\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true })!;
    List<Process> Of(string image) => Process.GetProcessesByName(Path.GetFileNameWithoutExtension(image)).Where(p => { try { return ProcessTools.ExecutablePath(p).Equals(image, StringComparison.OrdinalIgnoreCase); } catch (System.ComponentModel.Win32Exception) { return false; } }).ToList();
    try
    {
        for (int i = 0; i < 100 && Of(game).Count == 0; i++) await Task.Delay(50);
        Check(Of(own).Count == 2 && Of(game).Count == 1, $"{Of(own).Count} {Of(game).Count}");
        await ProcessTools.StopOwnedAsync(ProcessTools.Track(program)); await Task.Delay(300);
        Check(program.HasExited && Of(own).Count == 0 && Of(game).Count == 1, $"{Of(own).Count} {Of(game).Count}");
    }
    finally { foreach (var left in Of(own).Concat(Of(game))) { left.Kill(); await left.WaitForExitAsync(); } }
});
Test("WinFsp is changed without closing the programs that hold its files", () => Check(WinFsp.Quietly.Contains("MSIRESTARTMANAGERCONTROL=Disable") && WinFsp.Quietly.Contains("/norestart")));
AsyncTest("Cleanup process stopping rejects a reused PID identity and a different image", async () =>
{
    var image = Path.Combine(Area(), "AnyDesk.exe"); File.Copy(Path.Combine(Environment.SystemDirectory, "ping.exe"), image);
    using var process = CleanupTestProcess.Start(image);
    var identity = ProcessTools.Track(process);
    try
    {
        await ProcessTools.StopOwnedAsync(identity with { StartedUtcTicks = identity.StartedUtcTicks + 1 });
        await ProcessTools.StopOwnedAsync(identity with { Executable = image + ".other" });
        Check(!process.HasExited);
    }
    finally { await ProcessTools.StopOwnedAsync(identity); }
    Check(process.HasExited);
});
AsyncTest("A locked portable download retains recovery state until the next cleanup", async () =>
{
    var store = Store(Area()); var journal = new SessionJournal(); store.Save(journal);
    string downloads = Path.Combine(store.SessionPath(journal), "Downloads"); Directory.CreateDirectory(downloads);
    string file = Path.Combine(downloads, "AnyDesk.exe"); File.WriteAllText(file, "synthetic locked download");
    var engine = new SetupCoordinator(store);
    using (var locked = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
    { Check((await engine.CleanupAsync([journal])).Count > 0 && !store.Load(journal.Id).Cleaned); }
    Check((await engine.CleanupAsync([store.Load(journal.Id)])).Count == 0 && store.Load(journal.Id).Cleaned);
    Check(!Directory.Exists(downloads));
});

SemanticRegressionTests.Register(Test, AsyncTest, Area, Store);
CloudVaultTests.Register(Test, AsyncTest, Area, Store);

int failed = 0;
try
{
    foreach (var test in tests)
    {
        try { await test.Run(); Console.WriteLine("PASS " + test.Name); }
        catch (Exception ex) { failed++; Console.WriteLine("FAIL " + test.Name + " [" + ex.GetType().Name + "] " + ex.Message); }
    }
    Console.WriteLine($"RESULT {tests.Count - failed}/{tests.Count} passed");
}
finally
{
    // The full resolved target is always a unique child of this process's temp test root.
    PathSafety.DeleteTree(Path.GetDirectoryName(testRoot)!, Path.GetFileName(testRoot));
}
return failed == 0 ? 0 : 1;

sealed class FakeHttpHandler(Func<HttpRequestMessage, HttpResponseMessage> response) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => Task.FromResult(response(request));
}

static class CleanupTestProcess
{
    public static System.Diagnostics.Process Start(string image)
    {
        var info = new System.Diagnostics.ProcessStartInfo(image)
        { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        info.ArgumentList.Add("-t"); info.ArgumentList.Add("127.0.0.1");
        return System.Diagnostics.Process.Start(info)!;
    }
}

sealed class TabTestBrowser
{
    public Dictionary<string, string> Urls { get; } = [];
    private readonly Dictionary<string, string> titles = [];
    public string Selected { get; set; }
    public bool CanCreate { get; set; } = true;
    public int Navigations { get; private set; }
    public int Selections { get; private set; }
    public TabTestBrowser(string id, string title, string url) { Selected = id; Add(id, title, url); }
    public void Add(string id, string title, string url) { Urls[id] = url; titles[id] = title; }
    public Task Ensure(BrowserTabPurpose purpose, CancellationToken token = default) => ServiceTabRouter.EnsureAsync(purpose,
        _ => Task.FromResult(Urls[Selected]), () => Urls.Keys.Select(k => new BrowserTab(k, titles[k], k == Selected)).ToArray(),
        (id, _) => { Selections++; if (!Urls.ContainsKey(id)) return Task.FromResult(false); Selected = id; return Task.FromResult(true); },
        _ => { if (!CanCreate) return Task.FromResult(false); string id = Guid.NewGuid().ToString("N"); Add(id, "New tab", "about:blank"); Selected = id; return Task.FromResult(true); },
        (url, _) => { Navigations++; Urls[Selected] = url; titles[Selected] = purpose.ToString(); return Task.CompletedTask; }, token);
}

sealed class InterruptedStream(CancellationTokenSource cancellation) : Stream
{
    private int reads;
    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (++reads > 1) { cancellation.Cancel(); return ValueTask.FromCanceled<int>(cancellation.Token); }
        buffer.Span[..16].Fill(42); return ValueTask.FromResult(16);
    }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
    public override void Flush() => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
