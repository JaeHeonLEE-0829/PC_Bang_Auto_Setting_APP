using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

/// <summary>Only the browser process launched with this session's own profile is targeted.
/// No WebDriver, remote debugging endpoint, clipboard or cookie migration is used.</summary>
public sealed partial class BrowserAutomation(SessionJournal journal, JournalStore store, Action<string>? report = null)
{
    private IntPtr window;
    private string Profile => PathSafety.Child(store.SessionPath(journal), "Profile");
    private static readonly string[] AddressNames = ["주소창 및 검색창", "주소 및 검색창", "주소창", "Address and search bar", "Address bar", "Search or enter address"];

    public async Task StartAsync(CancellationToken token)
    {
        if (TryBindWindow()) return;
        Directory.CreateDirectory(Profile);
        using var process = ProcessTools.Start(journal.BraveExecutable!, "--user-data-dir=" + Profile,
            "--no-first-run", "--no-default-browser-check", "--disable-background-mode", "--force-renderer-accessibility=complete", BrowserSettingsRules.GoogleHome);
        journal.Processes.Add(ProcessTools.Track(process));
        store.Save(journal);
        for (int i = 0; i < 60; i++)
        {
            token.ThrowIfCancellationRequested();
            if (TryBindWindow()) return;
            await Task.Delay(250, token);
        }
        throw new SetupException("전용 Brave 창을 찾지 못했습니다. 브라우저 실행을 허용한 뒤 다시 시도해 주세요.");
    }

    private bool TryBindWindow()
    {
        foreach (var tracked in journal.Processes.Where(p => string.Equals(p.Executable, journal.BraveExecutable, StringComparison.OrdinalIgnoreCase)).Reverse())
        {
            using var process = ProcessTools.Match(tracked);
            if (process == null) continue;
            process.Refresh();
            if (process.MainWindowHandle != IntPtr.Zero) { window = process.MainWindowHandle; return true; }
        }
        foreach (var processInfo in ProcessTools.FindSessionProcesses(Profile, Path.Combine(store.SessionPath(journal), "Downloads", "AnyDesk.exe")))
        {
            if (!string.Equals(processInfo.Executable, journal.BraveExecutable, StringComparison.OrdinalIgnoreCase)) continue;
            using var process = ProcessTools.Match(processInfo);
            if (process?.MainWindowHandle is { } handle && handle != IntPtr.Zero)
            {
                if (!journal.Processes.Any(p => p.Id == processInfo.Id && p.StartedUtcTicks == processInfo.StartedUtcTicks))
                { journal.Processes.Add(processInfo); store.Save(journal); }
                window = handle; return true;
            }
        }
        return false;
    }

    private AutomationElement Root()
    {
        if (!TryBindWindow()) throw new SetupException("전용 Brave 창이 닫혔습니다. 브라우저 단계를 다시 실행해 주세요.");
        return AutomationElement.FromHandle(window);
    }

    private static IEnumerable<AutomationElement> Elements(AutomationElement root, ControlType type, bool visibleOnly = true)
    {
        Condition condition = new PropertyCondition(AutomationElement.ControlTypeProperty, type);
        if (visibleOnly) condition = new AndCondition(condition, new PropertyCondition(AutomationElement.IsOffscreenProperty, false));
        var collection = root.FindAll(TreeScope.Descendants, condition);
        foreach (AutomationElement element in collection) yield return element;
    }

    private static bool InDocument(AutomationElement element)
    {
        var current = element;
        for (int i = 0; i < 64 && current != null; i++, current = TreeWalker.RawViewWalker.GetParent(current))
            if (current.Current.ControlType == ControlType.Document) return true;
        return false;
    }

    private AutomationElement AddressBar()
    {
        var address = Elements(Root(), ControlType.Edit).FirstOrDefault(e =>
            !InDocument(e) && AddressNames.Contains(e.Current.Name, StringComparer.OrdinalIgnoreCase));
        return address ?? throw new UserActionRequiredException("주소창을 확인할 수 없습니다. Brave 창을 표시하고 한국어 또는 영어 UI에서 다시 확인해 주세요.");
    }

    public static bool IsTrustedAddress(string value, params string[] hosts)
    {
        if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl)) return false;
        return Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https" &&
               uri.IsDefaultPort && string.IsNullOrEmpty(uri.UserInfo) && hosts.Contains(uri.IdnHost, StringComparer.OrdinalIgnoreCase);
    }

    private string Address(bool reveal = true)
    {
        var address = AddressBar();
        var text = ReadValue(address);
        if (BrowserDetection.HasLeadingWebScheme(text)) return text;
        foreach (var document in Elements(Root(), ControlType.Document))
        {
            // Chromium exposes a document's full URL through its value when the provider supports it.
            var full = ReadValue(document);
            if (BrowserDetection.DocumentAddressMatches(text, full)) return full;
        }
        var documentAddress = BrowserDocumentAddress.Read(window, text);
        if (documentAddress.Length > 0) return documentAddress;
        if (!reveal) return ""; // Background 2FA checks must never steal focus or touch input fields.
        // Focusing alone can leave Chromium's displayed (scheme-elided) value unchanged.
        // Ctrl+L explicitly reveals the URL; wait for the accessibility value to catch up.
        var previous = AutomationElement.FocusedElement;
        try
        {
            Focus(address);
            KeyChord(0x11, 0x4C);
            for (int i = 0; i < 8; i++)
            {
                Thread.Sleep(50);
                var currentAddress = AddressBar();
                text = ReadValue(currentAddress);
                if (BrowserDetection.HasLeadingWebScheme(text)) break;
            }
        }
        finally
        {
            if (previous != null)
                try { previous.SetFocus(); } catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { }
        }
        return text;
    }

    private static string ReadValue(AutomationElement element)
    {
        // Some Chromium providers expose Value.Value without advertising ValuePattern.
        if (element.GetCurrentPropertyValue(ValuePattern.ValueProperty, true) is string value && value.Length > 0) return value;
        return element.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) ? ((ValuePattern)pattern).Current.Value : "";
    }

    private bool On(params string[] hosts) => IsTrustedAddress(Address(), hosts);

    public async Task NavigateAsync(string url, CancellationToken token)
    {
        await Task.Run(() =>
        {
            token.ThrowIfCancellationRequested();
            var address = AddressBar();
            Focus(address);
            KeyChord(0x11, 0x41); // Ctrl+A, scoped to the observed address bar.
            TypeLiteral(url, address);
            Press(0x0D);
        }, token);
        await Task.Delay(1500, token);
    }

    private IEnumerable<AutomationElement> NativeTabs() => Elements(Root(), ControlType.TabItem, visibleOnly: false).Where(e => !InDocument(e));
    private static string TabId(AutomationElement tab) => string.Join(":", tab.GetRuntimeId());
    private static bool Selected(AutomationElement tab) => tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern) && ((SelectionItemPattern)pattern).Current.IsSelected;
    private IReadOnlyList<BrowserTab> ReadTabs() => NativeTabs().Select(e => new BrowserTab(TabId(e), e.Current.Name, Selected(e))).ToArray();

    private Task<bool> SelectTabAsync(string id, CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        try
        {
            var tab = NativeTabs().FirstOrDefault(t => TabId(t) == id);
            if (tab == null || !tab.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern)) return false;
            ((SelectionItemPattern)pattern).Select();
            for (int attempt = 0; attempt < 10; attempt++)
            {
                token.ThrowIfCancellationRequested();
                if (Selected(tab)) { Thread.Sleep(150); return true; }
                Thread.Sleep(100);
            }
        }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { }
        return false;
    }, token);

    private Task<bool> CreateTabAsync(CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        var before = ReadTabs();
        if (before.Count == 0) return false;
        Focus(AddressBar());
        KeyChord(0x11, 0x54); // Ctrl+T, only in the bound dedicated Brave window.
        for (int attempt = 0; attempt < 25; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var after = ReadTabs();
            if (after.Count > before.Count && after.Any(t => t.Selected && before.All(old => old.Id != t.Id))) return true;
            Thread.Sleep(100);
        }
        return false;
    }, token);

    public Task EnsureServiceTabAsync(bool google, CancellationToken token) => EnsureTabAsync(google ? BrowserTabPurpose.YouTube : BrowserTabPurpose.Chzzk, token);
    private Task EnsureTabAsync(BrowserTabPurpose purpose, CancellationToken token) => ServiceTabRouter.EnsureAsync(purpose,
        ct => Task.Run(() => CurrentTabAddress(), ct), ReadTabs, SelectTabAsync, CreateTabAsync, NavigateAsync, token);

    public Task<string> ServiceTabsDiagnosticAsync(CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        var tabs = ReadTabs();
        string address = Address(false);
        return $"Native tabs={tabs.Count}; selectedChzzk={BrowserDetection.IsServiceAddress(false, address)}; selectedYouTube={BrowserDetection.IsServiceAddress(true, address)}";
    }, token);

    private void Focus(AutomationElement element)
    {
        Native.SetForegroundWindow(window);
        if (element.Current.IsOffscreen && element.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var scroll))
            ((ScrollItemPattern)scroll).ScrollIntoView();
        element.SetFocus();
        for (int attempt = 0; attempt < 6 && (Native.GetForegroundWindow() != window || !element.Current.HasKeyboardFocus); attempt++)
            Thread.Sleep(50);
        if (Native.GetForegroundWindow() != window || !element.Current.HasKeyboardFocus)
            throw new UserActionRequiredException("Brave가 입력을 받을 수 없습니다. 전용 Brave 창을 앞으로 가져온 뒤 다시 확인해 주세요.");
    }

    private void TypeLiteral(string text, AutomationElement target)
    {
        if (Native.GetForegroundWindow() != window || !target.Current.HasKeyboardFocus)
            throw new UserActionRequiredException("입력 창이 바뀌어 자동 입력을 멈췄습니다. 전용 Brave 창에서 계속해 주세요.");
        var inputs = new Native.Input[text.Length * 2];
        for (int i = 0; i < text.Length; i++)
        {
            inputs[i * 2] = Native.Unicode(text[i], false);
            inputs[i * 2 + 1] = Native.Unicode(text[i], true);
        }
        try
        {
            if (inputs.Length > 0 && Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.Input>()) != inputs.Length)
                throw new UserActionRequiredException("Windows가 자동 입력을 허용하지 않았습니다. 직접 입력 후 다시 확인해 주세요.");
        }
        finally { Array.Clear(inputs); }
    }

    private static void KeyChord(ushort modifier, ushort key)
    {
        var inputs = new[] { Native.Key(modifier, false), Native.Key(key, false), Native.Key(key, true), Native.Key(modifier, true) };
        if (Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.Input>()) != inputs.Length) throw new UserActionRequiredException("Windows가 키 입력을 허용하지 않았습니다.");
    }
    private static void Press(ushort key)
    {
        var inputs = new[] { Native.Key(key, false), Native.Key(key, true) };
        if (Native.SendInput(2, inputs, Marshal.SizeOf<Native.Input>()) != 2) throw new UserActionRequiredException("Windows가 키 입력을 허용하지 않았습니다.");
    }

    private void Fill(AutomationElement field, string text, params string[] hosts)
    {
        if (!On(hosts) || !InDocument(field)) throw new UserActionRequiredException("공식 로그인 페이지를 확인할 수 없어 계정 입력을 멈췄습니다.");
        Focus(field);
        // Recheck origin after focusing the field and before sending any secret.
        if (!On(hosts)) throw new UserActionRequiredException("로그인 주소가 바뀌어 자동 입력을 멈췄습니다.");
        // Native typing also emits the input events used by Google's form. A UIA SetValue
        // can change a displayed value without the page accepting it as entered text.
        KeyChord(0x11, 0x41);
        TypeLiteral(text, field);
    }

    private AutomationElement? DocumentButton(string pattern, bool includeOffscreen = false)
    {
        foreach (var type in new[] { ControlType.Button, ControlType.Hyperlink })
        {
            var match = Elements(Root(), type, visibleOnly: !includeOffscreen).FirstOrDefault(e => InDocument(e) && e.Current.IsEnabled &&
                (!includeOffscreen || e.Current.IsKeyboardFocusable) && Regex.IsMatch(e.Current.Name.Trim(), pattern, RegexOptions.IgnoreCase));
            if (match != null) return match;
        }
        return null;
    }

    private static bool Invoke(AutomationElement? element)
    {
        if (element == null || !element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)) return false;
        ((InvokePattern)pattern).Invoke(); return true;
    }

    private static BrowserPromptControl[] NativePromptControls(AutomationElement root)
    {
        var types = new[] { ControlType.Text, ControlType.Window, ControlType.Pane, ControlType.Group, ControlType.Button };
        return types.SelectMany(type => Elements(root, type)).Where(e => !InDocument(e))
            .Select(e => new BrowserPromptControl(e.Current.Name, e.Current.ControlType == ControlType.Button,
                Visible: !e.Current.IsOffscreen, Enabled: e.Current.IsEnabled)).ToArray();
    }

    public Task<bool> DismissPasswordSavePromptAsync(CancellationToken token) => Task.Run(DismissPasswordSavePrompt, token);

    private bool DismissPasswordSavePrompt()
    {
        if (!BrowserDetection.HasPasswordSavePrompt(NativePromptControls(Root()))) return false;
        Native.SetForegroundWindow(window);
        if (Native.GetForegroundWindow() != window)
            throw new UserActionRequiredException("전용 Brave의 비밀번호 저장 창을 취소한 뒤 다시 확인해 주세요.");
        // Escape dismisses this identified browser-native prompt without saving a
        // credential or changing the site's password-saving preference.
        Press(0x1B);
        Thread.Sleep(150);
        if (BrowserDetection.HasPasswordSavePrompt(NativePromptControls(Root())))
            throw new UserActionRequiredException("비밀번호 저장 창이 남아 있습니다. 저장하지 않고 취소한 뒤 다시 확인해 주세요.");
        report?.Invoke("Brave 비밀번호 저장 안내를 취소했습니다. 브라우저에 비밀번호를 저장하지 않습니다.");
        return true;
    }

    public async Task InstallExtensionAsync(string id, bool resume, CancellationToken token)
    {
        if (await ExtensionInstalledAsync(id, token)) return;
        await Task.Run(() => DismissPasswordSavePrompt(), token);
        await EnsureTabAsync(BrowserTabPurpose.Extensions, token);
        // Rechecking may start on an unrelated tab. Always bring the requested store item back.
        await NavigateAsync("https://chromewebstore.google.com/detail/" + id, token);
        bool invoked = false;
        for (int attempt = 0; attempt < 24 && !invoked; attempt++)
        {
            invoked = await Task.Run(() =>
            {
                if (!On("chromewebstore.google.com") || !Address().Contains("/" + id, StringComparison.Ordinal)) return false;
                DismissPasswordSavePrompt();
                // Chromium may mark the real enabled Add button offscreen. Focus/scroll
                // this exact control only after verifying the official extension item.
                var add = DocumentButton("^(Brave에 추가|Chrome에 추가|Add to Brave|Add to Chrome)$", includeOffscreen: true);
                if (add == null) return false;
                // A background UIA Invoke can return without Chrome accepting a store install
                // gesture. Focus the observed button and send a native button activation once.
                Focus(add);
                token.ThrowIfCancellationRequested();
                Press(0x20);
                return true;
            }, token);
            if (!invoked) { if (await ExtensionInstalledAsync(id, token)) return; await Task.Delay(500, token); }
        }
        if (!invoked) throw new UserActionRequiredException("해당 확장 프로그램의 공식 스토어에서 설치 버튼을 확인하지 못했습니다. 직접 설치하거나 Brave 버전과 매장 정책을 확인한 뒤 다시 확인해 주세요.");
        bool installed = await ExtensionInstallWaiter.WaitAsync(ct => ExtensionInstalledAsync(id, ct), ct => Task.Run(() =>
        {
            // The exact HTTPS store item was verified immediately before invoking Add above.
            // Only that session window's native confirmation outside web documents is eligible.
            // Focusing the omnibox here can dismiss the permission bubble before it is confirmed.
            try
            {
                var confirm = Elements(Root(), ControlType.Button).FirstOrDefault(e => !InDocument(e) && e.Current.IsEnabled &&
                    Regex.IsMatch(e.Current.Name, "^(확장 프로그램 추가|확장 추가|Add extension)$", RegexOptions.IgnoreCase));
                return Invoke(confirm);
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
            { return false; }
        }, ct), TimeSpan.FromSeconds(45), TimeSpan.FromMilliseconds(500), token);
        if (installed) return;
        throw new UserActionRequiredException("설치 완료를 확인하지 못했습니다. 전용 Brave에서 확장 설치 또는 권한 승인을 마친 뒤 다시 확인해 주세요.");
    }

    public Task<bool> ExtensionInstalledAsync(string id, CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        var installation = BrowserDetection.ReadExtension(Profile, id);
        if (installation == ExtensionInstallationState.Disabled)
            throw new UserActionRequiredException("확장은 설치되어 있지만 사용 중지 또는 차단 상태입니다. 전용 Brave의 확장 프로그램 관리 화면에서 상태를 확인한 뒤 다시 확인해 주세요.");
        return installation == ExtensionInstallationState.Enabled;
    }, token);

    public async Task LoginAsync(bool google, Credentials credentials, Action checkpoint, CancellationToken token)
    {
        if (google)
        {
            await EnsureServiceTabAsync(true, token);
            await LoginGoogleAsync(credentials, checkpoint, token); return;
        }
        const string key = "naver";
        int phase = journal.LoginPhases.GetValueOrDefault(key);
        if (phase >= 2) await EnsureServiceTabAsync(false, token);
        await NaverLoginFlow.RunAsync(phase, updated => { journal.LoginPhases[key] = updated; checkpoint(); },
            PrepareNaverLoginAsync,
            async (markSubmitted, ct) =>
            {
                var fields = await Task.Run(() =>
                {
                    if (!On("nid.naver.com")) throw new ElementNotAvailableException("Naver form redirected before submission.");
                    var user = FindInput(false, false); var password = FindInput(false, true);
                    if (user == null || password == null) throw new ElementNotAvailableException("Naver form was replaced before submission.");
                    return (User: user, Password: password);
                }, ct);
                await SubmitLoginFieldAsync(fields.Password, credentials.Password, "nid.naver.com", markSubmitted, ct, fields.User, credentials.UserName);
                report?.Invoke("네이버 아이디·비밀번호를 자동 입력하고 로그인을 요청했습니다. 추가 인증이 표시되면 직접 완료해 주세요.");
            }, ct => VerifyLoginAsync(false, ct, allowFocus: false), token);
        await VerifiedLoginCleanup.RunAsync(ct => DismissPasswordSavePromptAsync(ct), report, token);
    }

    // Also used by the opt-in live entry probe. It never reads or submits credentials.
    public async Task<NaverLoginPage> PrepareNaverLoginAsync(CancellationToken token)
    {
        report?.Invoke("치지직 화면과 로그인 상태를 확인하고 네이버 입력 화면을 자동으로 준비합니다.");
        await EnsureServiceTabAsync(false, token);
        return await NaverLoginPreparation.WaitAsync(ct => Task.Run(() =>
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                string address = Address(false);
                if (BrowserDetection.IsServiceAddress(false, address))
                {
                    var controls = LoginControls(Root());
                    if (BrowserDetection.HasLoginEvidence(false, address, controls)) return NaverLoginPage.Authenticated;
                    return BrowserDetection.HasSignInAction(controls) ? NaverLoginPage.SignedOut : NaverLoginPage.Service;
                }
                if (BrowserDetection.IsAuthenticationAddress(false, address) && FindInput(false, false) != null && FindInput(false, true) != null)
                    return NaverLoginPage.FormReady;
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or COMException or InvalidOperationException or UserActionRequiredException)
            { /* The initial CHZZK page and the Naver form replace their accessibility elements. */ }
            return NaverLoginPage.Loading;
        }, ct), async ct =>
        {
            report?.Invoke("네이버 로그인 화면으로 이동한 뒤 입력란이 준비될 때까지 자동 확인합니다.");
            await NavigateAsync("https://nid.naver.com/nidlogin.login?mode=form&url=https%3A%2F%2Fchzzk.naver.com%2F", ct);
        }, token);
    }

    private static BrowserControl[] LoginControls(AutomationElement root) => new[] { ControlType.Button, ControlType.Hyperlink, ControlType.MenuItem }
        .SelectMany(type => Elements(root, type)).Where(InDocument).Where(e => e.Current.IsEnabled)
        .Select(e => new BrowserControl(e.Current.Name, e.Current.AutomationId, e.Current.ClassName)).ToArray();

    private async Task LoginGoogleAsync(Credentials credentials, Action checkpoint, CancellationToken token)
    {
        int phase = journal.LoginPhases.GetValueOrDefault("google");
        void SavePhase(int updated) { phase = updated; journal.LoginPhases["google"] = updated; checkpoint(); }
        await GoogleLoginFlow.RunAsync(phase, SavePhase,
            ct => VerifyLoginAsync(true, ct, navigateToService: phase >= 2),
            async ct =>
            {
                // Retry a still-unsubmitted login on the current Google page. A signed-out
                // service page must return to the form instead of being treated as a challenge.
                if (!await Task.Run(() => On("accounts.google.com"), ct))
                    await NavigateAsync("https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fwww.youtube.com%2F", ct);
                SavePhase(-1);
                await Task.Run(() =>
                {
                    if (On("accounts.google.com")) Invoke(DocumentButton("^(다른 계정 사용|Use another account)$"));
                }, ct);
            },
            async (markSubmitted, ct) =>
            {
                var user = await WaitForInputAsync(true, false, ct);
                if (user == null)
                {
                    bool passwordPage = await Task.Run(() => On("accounts.google.com") && FindInput(true, true) != null, ct);
                    return passwordPage ? IdentifierResult.PasswordPage : IdentifierResult.Missing;
                }
                await SubmitLoginFieldAsync(user, credentials.UserName, "accounts.google.com", markSubmitted, ct);
                report?.Invoke("Google 이메일을 자동 입력하고 다음 단계를 요청했습니다.");
                return IdentifierResult.Submitted;
            },
            async (markSubmitted, ct) =>
            {
                var password = await WaitForInputAsync(true, true, ct);
                if (password == null) return false;
                await SubmitLoginFieldAsync(password, credentials.Password, "accounts.google.com", markSubmitted, ct);
                report?.Invoke("Google 비밀번호를 자동 입력하고 로그인을 요청했습니다. 추가 인증이 표시되면 직접 완료해 주세요.");
                return true;
            }, token);
    }

    private Task SubmitLoginFieldAsync(AutomationElement field, string text, string host, Action markSubmitted,
        CancellationToken token, AutomationElement? user = null, string? userName = null) => Task.Run(() =>
    {
        if (user != null && userName != null) Fill(user, userName, host);
        Fill(field, text, host);
        Focus(field);
        if (!On(host) || Native.GetForegroundWindow() != window || !field.Current.HasKeyboardFocus)
            throw new UserActionRequiredException("로그인 입력란의 포커스를 확인하지 못해 제출을 멈췄습니다.", loginInputPending: true);
        token.ThrowIfCancellationRequested();
        markSubmitted();
        Press(0x0D);
    }, token);

    private AutomationElement? FindInput(bool google, bool password)
    {
        var root = Root();
        return new[] { ControlType.Edit, ControlType.ComboBox }.SelectMany(type => Elements(root, type))
            .FirstOrDefault(e => InDocument(e) && e.Current.IsEnabled &&
                (password ? e.Current.IsPassword : BrowserDetection.IsUserInput(google, e.Current.Name,
                    e.Current.AutomationId, e.Current.IsPassword, e.Current.HelpText, e.Current.LabeledBy?.Current.Name ?? "")));
    }

    private async Task<AutomationElement?> WaitForInputAsync(bool google, bool password, CancellationToken token)
    {
        var elapsed = Stopwatch.StartNew();
        while (elapsed.Elapsed < TimeSpan.FromSeconds(60))
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var observed = await Task.Run(() =>
                {
                    string address = Address();
                    if (BrowserDetection.IsServiceAddress(google, address)) return (Field: (AutomationElement?)null, Finished: true);
                    if (!BrowserDetection.IsAuthenticationAddress(google, address)) return (Field: (AutomationElement?)null, Finished: false);
                    var field = FindInput(google, password);
                    return (Field: field, Finished: field == null && google && !password && FindInput(true, true) != null);
                }, token);
                if (observed.Field != null) return observed.Field;
                if (observed.Finished) return null;
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
            { /* Google replaces the form and its labels while advancing to the next screen. */ }
            if (elapsed.Elapsed < TimeSpan.FromSeconds(60)) await Task.Delay(500, token);
        }
        await Task.Run(() =>
        {
            bool official = On(google ? "accounts.google.com" : "nid.naver.com");
            int inputs = new[] { ControlType.Edit, ControlType.ComboBox }.SelectMany(type => Elements(Root(), type)).Count(InDocument);
            report?.Invoke($"{(google ? "Google" : "네이버")} {(password ? "비밀번호" : "이메일·아이디")} 입력 점검: 공식 로그인 주소 확인={(official ? "예" : "아니요")}, 문서 입력란={inputs}개. 계정 값은 기록하지 않습니다.");
        }, token);
        return null;
    }

    public async Task<bool> VerifyLoginAsync(bool google, CancellationToken token, bool navigateToService = false, bool allowFocus = true)
    {
        if (navigateToService && allowFocus) await EnsureServiceTabAsync(google, token);
        for (int attempt = 0; attempt < 8; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                bool detected = await Task.Run(() =>
                {
                    var address = Address(allowFocus);
                    if (!BrowserDetection.IsServiceAddress(google, address)) return false;
                    var root = Root();
                    var controls = LoginControls(root);
                    if (BrowserDetection.HasLoginEvidence(google, address, controls))
                    {
                        return true;
                    }
                    if (!google && allowFocus)
                    {
                        // CHZZK's profile button has an empty accessible name until focus/hover
                        // renders its localized tooltip. Probe focus only; never click unknown buttons.
                        var previous = AutomationElement.FocusedElement;
                        try
                        {
                            foreach (var button in Elements(root, ControlType.Button).Where(InDocument)
                                .Where(e => e.Current.IsEnabled && e.Current.IsKeyboardFocusable && string.IsNullOrWhiteSpace(e.Current.Name)).Take(16))
                            {
                                Focus(button); Thread.Sleep(120);
                                if (BrowserDetection.HasLoginEvidence(false, Address(), [new BrowserControl(button.Current.Name, button.Current.AutomationId)])) return true;
                            }
                        }
                        finally
                        {
                            if (previous != null)
                                try { previous.SetFocus(); } catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { }
                        }
                    }
                    return false;
                }, token);
                if (detected)
                {
                    if (allowFocus) await VerifiedLoginCleanup.RunAsync(ct => DismissPasswordSavePromptAsync(ct), report, token);
                    return true;
                }
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
            { /* Redirects and dynamically replaced account menus can invalidate a UIA snapshot. */ }
            catch (UserActionRequiredException) when (!allowFocus)
            { /* A passive probe may observe the address bar between page replacements. */ }
            if (attempt < 7) await Task.Delay(500, token);
        }
        return false;
    }

    public Task<string> ExtensionDiagnosticAsync(CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        string address = Address(false);
        bool official = IsTrustedAddress(address, "chromewebstore.google.com");
        var output = new List<string> { $"Official store={official}; requestedDecibel={official && address.Contains("/" + SetupCatalog.DecibelId, StringComparison.Ordinal)}" };
        if (!official) return string.Join(Environment.NewLine, output);
        var root = Root();
        output.Add($"Native password save prompt={BrowserDetection.HasPasswordSavePrompt(NativePromptControls(root))}");
        foreach (var type in new[] { ControlType.Button, ControlType.Hyperlink })
        {
            var elements = Elements(root, type).ToArray();
            output.Add($"{type.ProgrammaticName}: visible={elements.Length}; inDocument={elements.Count(InDocument)}");
            foreach (var element in elements.Where(e => Regex.IsMatch(e.Current.Name, "Brave|Chrome|추가|Add to", RegexOptions.IgnoreCase)))
                output.Add($"Store candidate: name={element.Current.Name}; enabled={element.Current.IsEnabled}; document={InDocument(element)}");
        }
        output.Add($"Selected Add button={DocumentButton("^(Brave에 추가|Chrome에 추가|Add to Brave|Add to Chrome)$", includeOffscreen: true) != null}");
        foreach (AutomationElement element in root.FindAll(TreeScope.Descendants, Condition.TrueCondition))
            if (Regex.IsMatch(element.Current.Name, "Brave에 추가|Chrome에 추가|Add to Brave|Add to Chrome", RegexOptions.IgnoreCase))
                output.Add($"Add candidate: type={element.Current.ControlType.ProgrammaticName}; name={element.Current.Name}; enabled={element.Current.IsEnabled}; offscreen={element.Current.IsOffscreen}; focusable={element.Current.IsKeyboardFocusable}; document={InDocument(element)}");
        foreach (var element in Elements(root, ControlType.Button).Where(e => !InDocument(e) && Regex.IsMatch(e.Current.Name, "저장|취소|나중에|안함|안 함|Never|Save|Cancel", RegexOptions.IgnoreCase)))
            output.Add($"Native prompt candidate: name={element.Current.Name}; enabled={element.Current.IsEnabled}");
        return string.Join(Environment.NewLine, output);
    }, token);

    public Task<string> LoginDiagnosticAsync(CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        var root = Root();
        string displayed = ReadValue(AddressBar());
        var output = new List<string>
        {
            $"Omnibox: length={displayed.Length}; schemeVisible={displayed.Contains("://", StringComparison.Ordinal)}; schemeAtStart={displayed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)}; trustedGoogle={IsTrustedAddress(displayed, "accounts.google.com")}; containsGoogleHost={displayed.Contains("accounts.google.com", StringComparison.OrdinalIgnoreCase)}; whitespaceAtEdge={displayed != displayed.Trim()}"
        };
        var documents = Elements(root, ControlType.Document).ToArray();
        output.Add($"UIA documents={documents.Length}; fullHttpsValues={documents.Count(d => Uri.TryCreate(ReadValue(d), UriKind.Absolute, out var uri) && uri.Scheme == "https")}");
        var full = BrowserDocumentAddress.Read(window, displayed, output.Add);
        output.Add($"MSAA trustedGoogle={IsTrustedAddress(full, "accounts.google.com")}; trustedYouTube={BrowserDetection.IsServiceAddress(true, full)}");
        output.Add($"Resolved address trustedGoogle={IsTrustedAddress(Address(false), "accounts.google.com")}");
        string resolved = Address(false);
        output.Add($"Service page: chzzk={BrowserDetection.IsServiceAddress(false, resolved)}; youtube={BrowserDetection.IsServiceAddress(true, resolved)}");
        if (BrowserDetection.IsServiceAddress(false, resolved) || BrowserDetection.IsServiceAddress(true, resolved))
            foreach (bool visibleOnly in new[] { true, false })
            {
                var controls = new[] { ControlType.Button, ControlType.Hyperlink, ControlType.MenuItem }
                    .SelectMany(type => Elements(root, type, visibleOnly)).Where(InDocument).Where(e => e.Current.IsEnabled).ToArray();
                var evidence = controls.Select(e => new BrowserControl(e.Current.Name, e.Current.AutomationId, e.Current.ClassName)).ToArray();
                output.Add($"Service controls: visibleOnly={visibleOnly}; count={controls.Length}; chzzkEvidence={BrowserDetection.HasLoginEvidence(false, resolved, evidence)}; youtubeEvidence={BrowserDetection.HasLoginEvidence(true, resolved, evidence)}; unnamed={controls.Count(e => string.IsNullOrWhiteSpace(e.Current.Name))}; profileClass={controls.Count(e => e.Current.ClassName.Contains("profile", StringComparison.OrdinalIgnoreCase))}");
            }
        if (BrowserDetection.IsServiceAddress(false, resolved))
            foreach (var type in new[] { ControlType.Button, ControlType.Hyperlink, ControlType.Image, ControlType.Group, ControlType.Text })
            {
                var nodes = Elements(root, type, visibleOnly: false).Where(InDocument).ToArray();
                output.Add($"CHZZK label evidence: type={type.ProgrammaticName}; name={nodes.Count(e => BrowserDetection.HasLoginEvidence(false, resolved, [new BrowserControl(e.Current.Name)]))}; help={nodes.Count(e => BrowserDetection.HasLoginEvidence(false, resolved, [new BrowserControl(e.Current.HelpText)]))}; profileClass={nodes.Count(e => e.Current.ClassName.Contains("profile", StringComparison.OrdinalIgnoreCase))}");
            }
        var fields = new[] { ControlType.Edit, ControlType.ComboBox }.SelectMany(type => Elements(root, type)).Where(InDocument).ToArray();
        output.Add($"Document inputs={fields.Length}; Google identifier matches={fields.Count(e => BrowserDetection.IsUserInput(true, e.Current.Name, e.Current.AutomationId, e.Current.IsPassword, e.Current.HelpText, e.Current.LabeledBy?.Current.Name ?? ""))}; password inputs={fields.Count(e => e.Current.IsPassword)}");
        for (int i = 0; i < fields.Length; i++)
        {
            var field = fields[i];
            output.Add($"Input {i}: enabled={field.Current.IsEnabled}; focusable={field.Current.IsKeyboardFocusable}; password={field.Current.IsPassword}; identifier={BrowserDetection.IsUserInput(true, field.Current.Name, field.Current.AutomationId, field.Current.IsPassword, field.Current.HelpText, field.Current.LabeledBy?.Current.Name ?? "")}");
        }
        output.Add($"Selected identifier={FindInput(true, false) != null}; selected password={FindInput(true, true) != null}");
        return string.Join(Environment.NewLine, output);
    }, token);

    public async Task<string> DiagnosticAsync(CancellationToken token)
    {
        await NavigateAsync("https://chromewebstore.google.com/detail/" + SetupCatalog.DecibelId, token);
        await Task.Delay(5000, token);
        return await Task.Run(() =>
        {
            var address = AddressBar();
            var add = DocumentButton("^(Brave에 추가|Chrome에 추가|Add to Brave|Add to Chrome)$");
            var buttons = string.Join(" | ", Elements(Root(), ControlType.Button).Select(e => e.Current.Name).Take(35));
            return $"주소창 UIA: {address.Current.Name}\n공식 스토어 주소 확인: {On("chromewebstore.google.com")}\n확장 설치 버튼 UIA: {add?.Current.Name ?? "미노출 / 수동 설치 필요"}\n버튼 진단: {buttons}";
        }, token);
    }

    private static class Native
    {
        [StructLayout(LayoutKind.Sequential)] internal struct Keyboard { public ushort Key, Scan; public uint Flags, Time; public IntPtr Extra; }
        [StructLayout(LayoutKind.Sequential)] internal struct Mouse { public int X, Y; public uint Data, Flags, Time; public IntPtr Extra; }
        [StructLayout(LayoutKind.Explicit)] internal struct Union { [FieldOffset(0)] public Keyboard Keyboard; [FieldOffset(0)] public Mouse Mouse; }
        [StructLayout(LayoutKind.Sequential)] internal struct Input { public uint Type; public Union Data; }
        internal static Input Key(ushort key, bool up) => new() { Type = 1, Data = new Union { Keyboard = new Keyboard { Key = key, Flags = up ? 2u : 0u } } };
        internal static Input Unicode(char value, bool up) => new() { Type = 1, Data = new Union { Keyboard = new Keyboard { Scan = value, Flags = 4u | (up ? 2u : 0u) } } };
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool SetForegroundWindow(IntPtr window);
        [DllImport("user32.dll")] internal static extern IntPtr GetForegroundWindow();
        [DllImport("user32.dll", SetLastError = true)] internal static extern uint SendInput(uint count, Input[] inputs, int size);
    }
}
