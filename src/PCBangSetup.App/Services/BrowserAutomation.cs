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
    /// <summary>Opens the sign-in form, or passes a browser that is signed in already straight on to YouTube.</summary>
    private const string YouTubeSignIn = "https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fwww.youtube.com%2F";
    private readonly PostLoginOffers offers = new();
    private IntPtr window;
    private string Profile => PathSafety.Child(store.SessionPath(journal), "Profile");
    private readonly Dictionary<(BrowserRule, AutomationFailure, int), int> diagnosticCounts = new();

    private void Diagnose(AutomationStage stage, BrowserRule rule, AutomationFailure category, int candidates = 0)
    {
        lock (diagnosticCounts)
        {
            var key = (rule, category, candidates);
            int attempt = diagnosticCounts.GetValueOrDefault(key) + 1;
            diagnosticCounts[key] = attempt;
            // Polling the same unsupported screen must not fill a log every half second.
            if (attempt != 1 && attempt % 20 != 0) return;
            bool saved = AutomationDiagnostics.Append(store.SessionPath(journal), journal.BraveExecutable, stage, rule, category, attempt, candidates);
            if (!saved && attempt == 1) report?.Invoke("자동화 진단 기록을 저장하지 못했습니다. 세팅은 계속할 수 있습니다.");
        }
    }

    private static SemanticControl Describe(AutomationElement element, bool? document = null)
    {
        var c = element.Current;
        var role = c.ControlType == ControlType.Edit ? SemanticRole.Edit : c.ControlType == ControlType.ComboBox ? SemanticRole.ComboBox :
            c.ControlType == ControlType.Button ? SemanticRole.Button : c.ControlType == ControlType.Hyperlink ? SemanticRole.Link :
            c.ControlType == ControlType.MenuItem ? SemanticRole.MenuItem : SemanticRole.Other;
        return new(role, c.Name, c.AutomationId, c.HelpText, c.LabeledBy?.Current.Name ?? "", c.IsPassword,
            document ?? InDocument(element), c.IsEnabled, !c.IsOffscreen, c.IsKeyboardFocusable);
    }

    private AutomationElement? SelectControl(AutomationElement[] elements, BrowserRule rule, AutomationStage stage,
        bool allowOffscreen = false, Func<AutomationElement, bool>? document = null)
    {
        var result = BrowserSemanticRules.Select(elements.Select(e => Describe(e, document?.Invoke(e))), rule, allowOffscreen);
        Diagnose(stage, rule, result.State == SelectionState.Unique ? AutomationFailure.None :
            result.State == SelectionState.Ambiguous ? AutomationFailure.AmbiguousCandidates :
            elements.Length == 0 ? AutomationFailure.UnsupportedStructure : AutomationFailure.MissingCandidate, result.Count);
        if (result.State == SelectionState.Ambiguous)
            throw new UserActionRequiredException("같은 용도의 화면 요소가 여러 개여서 자동 조작을 멈췄습니다. 전용 Brave에서 해당 단계를 직접 진행한 뒤 ‘다시 확인’을 눌러 주세요.", loginInputPending: stage is AutomationStage.Identifier or AutomationStage.Password, reason: UserActionReason.AmbiguousScreen);
        return result.State == SelectionState.Unique ? elements[result.Index] : null;
    }

    /// <summary>How the dedicated browser is opened, by this app and by the icon on the desktop.</summary>
    public static string[] Arguments(string profile) =>
        ["--user-data-dir=" + profile, "--no-first-run", "--no-default-browser-check", "--disable-background-mode", "--force-renderer-accessibility=complete"];

    public async Task StartAsync(CancellationToken token)
    {
        if (TryBindWindow()) return;
        Directory.CreateDirectory(Profile);
        if (ProcessTools.FindSessionProcesses(Profile, Path.Combine(store.SessionPath(journal), "Downloads", "AnyDesk.exe")).Count == 0)
            try { BrowserPreferences.TurnOffPasswordSaving(Profile); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
            { report?.Invoke("전용 Brave의 비밀번호 저장 안내를 미리 끄지 못했습니다. 안내가 나오면 저장하지 않고 닫습니다."); }
        using var process = ProcessTools.Start(journal.BraveExecutable!, [.. Arguments(Profile), BrowserSettingsRules.GoogleHome]);
        lock (journal) journal.Processes.Add(ProcessTools.Track(process));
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
                { lock (journal) journal.Processes.Add(processInfo); store.Save(journal); }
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
        var address = SelectControl(Elements(Root(), ControlType.Edit).ToArray(), BrowserRule.AddressV1, AutomationStage.Address);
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

    /// <summary>
    /// Closes the notice that an extension was added. Nothing else is closed here: a permission, a passkey or a security
    /// window is the user's to answer.
    /// </summary>
    private bool CloseExtensionNotice()
    {
        bool closed = false;
        foreach (var popup in Native.PopupsOf(window))
            try
            {
                var notice = AutomationElement.FromHandle(popup);
                if (!BrowserDetection.IsExtensionAddedNotice(notice.Current.Name)) continue;
                closed |= Invoke(Elements(notice, ControlType.Button).FirstOrDefault(b => !InDocument(b) && BrowserDetection.IsCloseButton(b.Current.Name)));
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException or ArgumentException)
            { /* The notice went by itself. */ }
        return closed;
    }

    private void Focus(AutomationElement element)
    {
        if (Native.GetForegroundWindow() != window && CloseExtensionNotice()) Thread.Sleep(100);
        Native.SetForegroundWindow(window);
        if (element.Current.IsOffscreen && element.TryGetCurrentPattern(ScrollItemPattern.Pattern, out var scroll))
            ((ScrollItemPattern)scroll).ScrollIntoView();
        element.SetFocus();
        for (int attempt = 0; attempt < 6 && (Native.GetForegroundWindow() != window || !element.Current.HasKeyboardFocus); attempt++)
            Thread.Sleep(50);
        if (Native.GetForegroundWindow() != window || !element.Current.HasKeyboardFocus)
            throw new UserActionRequiredException("Brave가 입력을 받을 수 없습니다. 전용 Brave 창을 앞으로 가져온 뒤 다시 확인해 주세요.");
    }

    private void TypeLiteral(string text, AutomationElement target, string? authenticationHost = null)
    {
        if (authenticationHost != null) DemandCredentialTarget(target, authenticationHost);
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
        if (hosts.Length != 1 || !On(hosts) || !InAllowedDocument(field, hosts))
            throw new UserActionRequiredException("공식 로그인 문서를 확인할 수 없어 계정 입력을 멈췄습니다.", loginInputPending: true, reason: UserActionReason.UnsafeTarget);
        Focus(field);
        DemandCredentialTarget(field, hosts[0]);
        // Native typing also emits the input events used by Google's form. A UIA SetValue
        // can change a displayed value without the page accepting it as entered text.
        KeyChord(0x11, 0x41);
        TypeLiteral(text, field, hosts[0]);
    }

    private bool InAllowedDocument(AutomationElement element, params string[] hosts)
    {
        var root = Root(); int documents = 0; bool owned = false;
        var current = element;
        for (int depth = 0; depth < 128 && current != null; depth++, current = TreeWalker.RawViewWalker.GetParent(current))
        {
            if (Automation.Compare(current, root)) { owned = true; break; }
            if (current.Current.ControlType != ControlType.Document) continue;
            if (++documents > 1) return false; // Embedded documents/frames do not inherit the top page's trusted origin.
            string documentAddress = ReadValue(current);
            if (documentAddress.Length > 0 && !IsTrustedAddress(documentAddress, hosts)) return false;
        }
        return owned && documents == 1;
    }

    private void DemandCredentialTarget(AutomationElement field, string host)
    {
        bool google = host == "accounts.google.com";
        var current = FindInput(google, field.Current.IsPassword);
        var target = new CredentialTarget(current != null && Automation.Compare(current, field), On(host),
            InAllowedDocument(field, host), Native.GetForegroundWindow() == window, field.Current.HasKeyboardFocus);
        if (target.Safe) return;
        bool password = field.Current.IsPassword;
        Diagnose(password ? AutomationStage.Password : AutomationStage.Identifier,
            google ? password ? BrowserRule.GooglePasswordV1 : BrowserRule.GoogleIdentifierV1 : password ? BrowserRule.NaverPasswordV1 : BrowserRule.NaverIdentifierV1,
            AutomationFailure.UnsafeTarget);
        throw new UserActionRequiredException("전용 창·공식 주소·입력 문서·포커스를 확인하지 못해 계정 입력을 멈췄습니다. Brave에서 직접 진행한 뒤 다시 확인해 주세요.", loginInputPending: true, reason: UserActionReason.UnsafeTarget);
    }

    private AutomationElement? DocumentButton(BrowserRule rule, bool includeOffscreen = false) => SelectControl(
        new[] { ControlType.Button, ControlType.Hyperlink }.SelectMany(type => Elements(Root(), type, !includeOffscreen)).ToArray(),
        rule, rule == BrowserRule.StoreAddV1 ? AutomationStage.Extension : AutomationStage.Identifier, includeOffscreen,
        e => InAllowedDocument(e, rule == BrowserRule.StoreAddV1 ? "chromewebstore.google.com" : "accounts.google.com"));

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
        CloseExtensionNotice();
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
        await BrowserScreenRetry.ReadAsync(DismissPasswordSavePrompt,
            () => Diagnose(AutomationStage.Extension, BrowserRule.StoreAddV1, AutomationFailure.ScreenReplaced), token);
        await EnsureTabAsync(BrowserTabPurpose.Extensions, token);
        // Rechecking may start on an unrelated tab. Always bring the requested store item back.
        await NavigateAsync("https://chromewebstore.google.com/detail/" + id, token);
        bool invoked = false;
        for (int attempt = 0; attempt < 24 && !invoked; attempt++)
        {
            invoked = await BrowserScreenRetry.ReadAsync(() =>
            {
                if (!BrowserDetection.IsStoreItemAddress(Address(), id)) return false;
                DismissPasswordSavePrompt();
                // Chromium may mark the real enabled Add button offscreen. Focus/scroll
                // this exact control only after verifying the official extension item.
                var add = DocumentButton(BrowserRule.StoreAddV1, includeOffscreen: true);
                if (add == null) return false;
                // A background UIA Invoke can return without Chrome accepting a store install
                // gesture. Focus the observed button and send a native button activation once.
                Focus(add);
                token.ThrowIfCancellationRequested();
                if (!BrowserDetection.IsStoreItemAddress(Address(), id) || !InAllowedDocument(add, "chromewebstore.google.com") ||
                    Native.GetForegroundWindow() != window || !add.Current.HasKeyboardFocus)
                    throw new UserActionRequiredException("공식 확장 항목과 버튼 포커스를 다시 확인하지 못했습니다. 전용 Brave에서 직접 설치한 뒤 다시 확인해 주세요.");
                Press(0x20);
                return true;
            }, () => Diagnose(AutomationStage.Extension, BrowserRule.StoreAddV1, AutomationFailure.ScreenReplaced), token);
            if (!invoked) { if (await ExtensionInstalledAsync(id, token)) return; await Task.Delay(500, token); }
        }
        if (!invoked)
        {
            Diagnose(AutomationStage.Extension, BrowserRule.StoreAddV1, AutomationFailure.Timeout);
            throw new UserActionRequiredException("해당 확장 프로그램의 공식 스토어에서 설치 버튼을 확인하지 못했습니다. 직접 설치하거나 Brave 버전과 매장 정책을 확인한 뒤 다시 확인해 주세요.");
        }
        bool installed = await ExtensionInstallWaiter.WaitAsync(ct => ExtensionInstalledAsync(id, ct), ct => Task.Run(() =>
        {
            // The exact HTTPS store item was verified immediately before invoking Add above.
            // Only that session window's native confirmation outside web documents is eligible.
            // Focusing the omnibox here can dismiss the permission bubble before it is confirmed.
            try
            {
                if (!BrowserDetection.IsStoreItemAddress(Address(false), id)) return false;
                var confirm = SelectControl(Elements(Root(), ControlType.Button).ToArray(), BrowserRule.ExtensionConfirmV1, AutomationStage.Extension);
                return Invoke(confirm);
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
            { return false; }
        }, ct), TimeSpan.FromSeconds(45), TimeSpan.FromMilliseconds(500), token);
        if (installed)
        {
            // The notice comes a moment after the installation and would take the keyboard from the next step.
            for (int attempt = 0; attempt < 12 && !await Task.Run(CloseExtensionNotice, token); attempt++) await Task.Delay(250, token);
            return;
        }
        Diagnose(AutomationStage.Extension, BrowserRule.ExtensionConfirmV1, AutomationFailure.Timeout);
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
        try { await LoginCoreAsync(google, credentials, checkpoint, token); }
        catch (UserActionRequiredException ex) when (ex.Reason == UserActionReason.Unspecified)
        {
            // Classify a post-submission block/challenge without touching the form or repeating a submission.
            try { await Task.Run(() => CheckObstacle(google), token); }
            catch (Exception readError) when (readError is ElementNotAvailableException or InvalidOperationException or COMException ||
                readError is UserActionRequiredException { Reason: UserActionReason.Unspecified }) { }
            throw;
        }
    }

    private async Task LoginCoreAsync(bool google, Credentials credentials, Action checkpoint, CancellationToken token)
    {
        if (google)
        {
            await EnsureServiceTabAsync(true, token);
            await LoginGoogleAsync(credentials, checkpoint, token); return;
        }
        const string key = "naver";
        int phase = journal.LoginPhases.GetValueOrDefault(key);
        if (phase >= 2) await EnsureServiceTabAsync(false, token);
        await NaverLoginFlow.RunAsync(phase, updated => { lock (journal) journal.LoginPhases[key] = updated; checkpoint(); },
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
                    var controls = LoginControls(Root(), false);
                    if (BrowserDetection.HasLoginEvidence(false, address, controls)) return NaverLoginPage.Authenticated;
                    return BrowserDetection.HasSignInAction(controls) ? NaverLoginPage.SignedOut : NaverLoginPage.Service;
                }
                if (BrowserDetection.IsAuthenticationAddress(false, address))
                {
                    CheckObstacle(false);
                    if (FindInput(false, false) != null && FindInput(false, true) != null) return NaverLoginPage.FormReady;
                }
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or COMException or InvalidOperationException ||
                ex is UserActionRequiredException { Reason: UserActionReason.Unspecified })
            { /* The initial CHZZK page and the Naver form replace their accessibility elements. */ }
            return NaverLoginPage.Loading;
        }, ct), async ct =>
        {
            report?.Invoke("네이버 로그인 화면으로 이동한 뒤 입력란이 준비될 때까지 자동 확인합니다.");
            await NavigateAsync("https://nid.naver.com/nidlogin.login?mode=form&url=https%3A%2F%2Fchzzk.naver.com%2F", ct);
        }, token);
    }

    private BrowserControl[] LoginControls(AutomationElement root, bool google) => new[] { ControlType.Button, ControlType.Hyperlink, ControlType.MenuItem }
        .SelectMany(type => Elements(root, type)).Where(e => InAllowedDocument(e,
            google ? ["www.youtube.com", "youtube.com", "myaccount.google.com"] : ["chzzk.naver.com"]))
        .Where(e => e.Current.IsEnabled)
        .Select(e => new BrowserControl(e.Current.Name, Label: e.Current.LabeledBy?.Current.Name ?? "", Help: e.Current.HelpText)).ToArray();

    private async Task LoginGoogleAsync(Credentials credentials, Action checkpoint, CancellationToken token)
    {
        int phase = journal.LoginPhases.GetValueOrDefault("google");
        void SavePhase(int updated) { phase = updated; lock (journal) journal.LoginPhases["google"] = updated; checkpoint(); }
        await GoogleLoginFlow.RunAsync(phase, SavePhase,
            ct => VerifyLoginAsync(true, ct, navigateToService: phase >= 2),
            async ct =>
            {
                // Retry a still-unsubmitted login on the current Google page. A signed-out
                // service page must return to the form instead of being treated as a challenge.
                if (!await Task.Run(() => On("accounts.google.com"), ct))
                    await NavigateAsync(YouTubeSignIn, ct);
                SavePhase(-1);
                await Task.Run(() =>
                {
                    if (On("accounts.google.com")) Invoke(DocumentButton(BrowserRule.GoogleAccountChoiceV1));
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
        DemandCredentialTarget(field, host);
        token.ThrowIfCancellationRequested();
        markSubmitted();
        Press(0x0D);
    }, token);

    private AutomationElement? FindInput(bool google, bool password)
    {
        var root = Root();
        var rule = google ? password ? BrowserRule.GooglePasswordV1 : BrowserRule.GoogleIdentifierV1 :
            password ? BrowserRule.NaverPasswordV1 : BrowserRule.NaverIdentifierV1;
        return SelectControl(new[] { ControlType.Edit, ControlType.ComboBox }.SelectMany(type => Elements(root, type)).ToArray(), rule,
            password ? AutomationStage.Password : AutomationStage.Identifier,
            document: e => InAllowedDocument(e, google ? "accounts.google.com" : "nid.naver.com"));
    }

    // Read-only support probe; it never retrieves input values or accepts credentials.
    public Task<bool> LoginFormReadyAsync(bool google, CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        return BrowserDetection.IsAuthenticationAddress(google, Address(false)) && FindInput(google, false) != null &&
            (google || FindInput(false, true) != null);
    }, token);

    private void CheckObstacle(bool google)
    {
        var category = Obstacle(google, out bool letters);
        if (category == AutomationFailure.None) return;
        Diagnose(AutomationStage.LoginWait, BrowserRule.AccountEvidenceV1, category);
        throw new UserActionRequiredException(category == AutomationFailure.AutomationBlocked
            ? "서비스가 자동화 로그인을 차단했습니다. 전용 Brave에서 직접 로그인한 뒤 ‘다시 확인’을 눌러 주세요. 계정을 반복 제출하지 않습니다."
            : letters
                ? (google ? "Google이 " : "네이버가 ") + "사람인지 확인하는 문자를 표시했습니다. 전용 Brave에서 그림의 글자를 직접 입력하고 다음으로 넘겨 주세요. 그다음은 앱이 이어서 진행합니다."
                : "추가 인증이 표시됐습니다. 전용 Brave 또는 휴대폰에서 직접 완료해 주세요. 완료되면 앱이 이어서 진행합니다.",
            loginInputPending: journal.LoginPhases.GetValueOrDefault(google ? "google" : "naver") < 2,
            reason: category == AutomationFailure.AutomationBlocked ? UserActionReason.AutomationBlocked : UserActionReason.Challenge);
    }

    private AutomationFailure Obstacle(bool google, out bool letters)
    {
        letters = false; string address = Address(false);
        if (!BrowserDetection.IsAuthenticationAddress(google, address)) return AutomationFailure.None;
        var category = BrowserSemanticRules.Obstacle(Elements(Root(), ControlType.Text).Where(InDocument).Select(e => e.Current.Name));
        if (category == AutomationFailure.AutomationBlocked) return category;
        letters = new[] { ControlType.Edit, ControlType.ComboBox }.SelectMany(type => Elements(Root(), type)).Any(e => BrowserSemanticRules.IsLetterCheck(Describe(e)));
        return letters || google && BrowserSemanticRules.IsChallengeAddress(address) ? AutomationFailure.Challenge : category;
    }

    /// <summary>The user has answered the service's check and the form now asks for what this app enters. Only before the password was sent.</summary>
    public Task<bool> ChallengePassedAsync(bool google, CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        int phase = journal.LoginPhases.GetValueOrDefault(google ? "google" : "naver");
        if (phase >= 2 || !BrowserDetection.IsAuthenticationAddress(google, Address(false)) || Obstacle(google, out _) != AutomationFailure.None) return false;
        bool user = FindInput(google, false) != null, password = FindInput(google, true) != null;
        return google ? password || user && phase < 1 : user && password;
    }, token);

    /// <summary>Brings the dedicated browser to the front, when the user asks for it.</summary>
    public bool Show()
    {
        if (!TryBindWindow()) return false;
        if (Native.IsIconic(window)) Native.ShowWindow(window, 9);
        return Native.SetForegroundWindow(window);
    }

    /// <summary>
    /// While the user answers in the dedicated browser, windows that open because of this session go behind it again: an installer
    /// hands the front to this app, CloudVault and AnyDesk open their own. A window the user clicked stays in front.
    /// </summary>
    public Task StayInFrontAsync(CancellationToken token) => Task.Run(async () =>
    {
        var returned = new Dictionary<string, int>(); bool front = false; var click = Stopwatch.StartNew(); bool clicked = false;
        while (true)
        {
            if (Native.MousePressed()) { click.Restart(); clicked = true; }
            var now = Native.GetForegroundWindow();
            if (now != IntPtr.Zero && now == window) front = true;
            else if (front && now != IntPtr.Zero)
            {
                string name = Native.ProcessOf(now);
                bool ours = name == Path.GetFileNameWithoutExtension(Environment.ProcessPath) || name.StartsWith("CloudVault", StringComparison.OrdinalIgnoreCase) || name.StartsWith("AnyDesk", StringComparison.OrdinalIgnoreCase);
                int count = returned.GetValueOrDefault(name);
                front = ours && count < 3 && !(clicked && click.ElapsedMilliseconds < 600) && Native.SetForegroundWindow(window);
                if (front) returned[name] = count + 1;
            }
            await Task.Delay(100, token);
        }
    }, token);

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
                    CheckObstacle(google);
                    var field = FindInput(google, password);
                    return (Field: field, Finished: field == null && google && !password && FindInput(true, true) != null);
                }, token);
                if (observed.Field != null) return observed.Field;
                if (observed.Finished) return null;
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
            {
                Diagnose(password ? AutomationStage.Password : AutomationStage.Identifier,
                    google ? password ? BrowserRule.GooglePasswordV1 : BrowserRule.GoogleIdentifierV1 : password ? BrowserRule.NaverPasswordV1 : BrowserRule.NaverIdentifierV1,
                    AutomationFailure.ScreenReplaced);
            }
            if (elapsed.Elapsed < TimeSpan.FromSeconds(60)) await Task.Delay(500, token);
        }
        await Task.Run(() =>
        {
            bool official = On(google ? "accounts.google.com" : "nid.naver.com");
            int inputs = new[] { ControlType.Edit, ControlType.ComboBox }.SelectMany(type => Elements(Root(), type)).Count(InDocument);
            report?.Invoke($"{(google ? "Google" : "네이버")} {(password ? "비밀번호" : "이메일·아이디")} 입력 점검: 공식 로그인 주소 확인={(official ? "예" : "아니요")}, 문서 입력란={inputs}개. 계정 값은 기록하지 않습니다.");
            Diagnose(password ? AutomationStage.Password : AutomationStage.Identifier,
                google ? password ? BrowserRule.GooglePasswordV1 : BrowserRule.GoogleIdentifierV1 : password ? BrowserRule.NaverPasswordV1 : BrowserRule.NaverIdentifierV1,
                official ? AutomationFailure.Timeout : AutomationFailure.UnsafeTarget, inputs);
        }, token);
        return null;
    }

    public async Task<bool> VerifyLoginAsync(bool google, CancellationToken token, bool navigateToService = false, bool allowFocus = true)
    {
        if (navigateToService && allowFocus) await EnsureServiceTabAsync(google, token);
        bool submitted = journal.LoginPhases.GetValueOrDefault(google ? "google" : "naver") >= 2;
        int withoutSignIn = 0, signedOut = 0; bool passedOn = false;
        for (int attempt = 0; attempt < 8; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var offer = OfferStep.None;
                bool detected = await Task.Run(() =>
                {
                    var address = Address(allowFocus);
                    if (submitted && PostLoginOffers.Host(google, address) is { } host) { offer = AnswerOffer(host, address); return false; }
                    if (!BrowserDetection.IsServiceAddress(google, address)) return false;
                    var root = Root();
                    var controls = LoginControls(root, google);
                    if (BrowserDetection.HasLoginEvidence(google, address, controls)) return true;
                    signedOut = submitted && BrowserDetection.HasSignInAction(controls) ? signedOut + 1 : 0;
                    withoutSignIn = submitted && BrowserDetection.ShowsNoSignIn(google, address, controls) ? withoutSignIn + 1 : 0;
                    return withoutSignIn >= 5;
                }, token);
                if (offer == OfferStep.Leave) await NavigateAsync(YouTubeSignIn, token);
                if (offer != OfferStep.None) { attempt = 0; await Task.Delay(500, token); continue; }
                // A sign-in that was interrupted before its last step left Google signed in and YouTube not.
                if (google && navigateToService && allowFocus && !passedOn && signedOut >= 3)
                { passedOn = true; attempt = 0; await NavigateAsync(YouTubeSignIn, token); continue; }
                if (detected)
                {
                    Diagnose(AutomationStage.LoginEvidence, BrowserRule.AccountEvidenceV1, AutomationFailure.None, 1);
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

    /// <summary>Declines an offer of the service after this session's own sign-in. It needs neither the mouse nor the keyboard.</summary>
    private OfferStep AnswerOffer(string host, string address)
    {
        var decline = new[] { ControlType.Button, ControlType.Hyperlink }.SelectMany(type => Elements(Root(), type, visibleOnly: false))
            .FirstOrDefault(e => e.Current.IsEnabled && PostLoginOffers.IsDecline(host, e.Current.Name) && InAllowedDocument(e, host));
        var step = offers.Next(host, address, decline != null, DateTime.UtcNow);
        if (step == OfferStep.None) return step;
        Diagnose(AutomationStage.LoginWait, BrowserRule.PostLoginOfferV1, AutomationFailure.None, decline == null ? 0 : 1);
        if (step == OfferStep.Decline && !Invoke(decline)) return OfferStep.None;
        report?.Invoke("로그인 직후의 계정 설정 안내 화면을 저장하지 않고 넘겼습니다.");
        return step;
    }

    // Opt-in support probes use exactly the same allowlisted schema as persistent diagnostics.
    // Raw accessibility names (which can contain account identities) never leave this adapter.
    private string DiagnosticRecord(AutomationStage stage, BrowserRule rule, AutomationFailure category, int candidates) =>
        AutomationDiagnostics.Serialize(typeof(BrowserAutomation).Assembly.GetName().Version?.ToString(),
            journal.BraveExecutable == null ? null : FileVersionInfo.GetVersionInfo(journal.BraveExecutable).FileVersion,
            stage, rule, category, 1, candidates);

    public Task<string> ExtensionDiagnosticAsync(CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        if (!BrowserDetection.IsStoreItemAddress(Address(false), SetupCatalog.DecibelId))
            return DiagnosticRecord(AutomationStage.Extension, BrowserRule.StoreAddV1, AutomationFailure.UnsafeTarget, 0);
        var controls = new[] { ControlType.Button, ControlType.Hyperlink }.SelectMany(type => Elements(Root(), type, false));
        var selection = BrowserSemanticRules.Select(controls.Select(e => Describe(e, InAllowedDocument(e, "chromewebstore.google.com"))), BrowserRule.StoreAddV1, true);
        return DiagnosticRecord(AutomationStage.Extension, BrowserRule.StoreAddV1, selection.State == SelectionState.Unique ? AutomationFailure.None :
            selection.State == SelectionState.Ambiguous ? AutomationFailure.AmbiguousCandidates : AutomationFailure.MissingCandidate, selection.Count);
    }, token);

    public Task<string> LoginDiagnosticAsync(CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        string address = Address(false);
        bool google = BrowserDetection.IsServiceAddress(true, address);
        if (!google && !BrowserDetection.IsServiceAddress(false, address))
            return DiagnosticRecord(AutomationStage.LoginEvidence, BrowserRule.AccountEvidenceV1, AutomationFailure.UnsafeTarget, 0);
        bool evidence = BrowserDetection.HasLoginEvidence(google, address, LoginControls(Root(), google));
        return DiagnosticRecord(AutomationStage.LoginEvidence, BrowserRule.AccountEvidenceV1,
            evidence ? AutomationFailure.None : AutomationFailure.MissingCandidate, evidence ? 1 : 0);
    }, token);

    public async Task<string> DiagnosticAsync(CancellationToken token)
    {
        await NavigateAsync("https://chromewebstore.google.com/detail/" + SetupCatalog.DecibelId, token);
        await Task.Delay(5000, token);
        return await ExtensionDiagnosticAsync(token);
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
        [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint process);
        internal static bool MousePressed() => GetAsyncKeyState(1) != 0 | GetAsyncKeyState(2) != 0;
        internal static string ProcessOf(IntPtr window)
        {
            _ = GetWindowThreadProcessId(window, out uint id);
            try { using var process = Process.GetProcessById((int)id); return process.ProcessName; }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { return ""; }
        }
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool IsIconic(IntPtr window);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] internal static extern bool ShowWindow(IntPtr window, int command);
        private delegate bool WindowVisitor(IntPtr window, IntPtr state);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool EnumWindows(WindowVisitor visitor, IntPtr state);
        [DllImport("user32.dll")] [return: MarshalAs(UnmanagedType.Bool)] private static extern bool IsWindowVisible(IntPtr window);
        [DllImport("user32.dll")] private static extern IntPtr GetWindow(IntPtr window, uint relation);
        /// <summary>The visible windows the browser opened for this window of its own.</summary>
        internal static List<IntPtr> PopupsOf(IntPtr owner)
        {
            var found = new List<IntPtr>();
            if (owner != IntPtr.Zero) EnumWindows((candidate, _) => { if (IsWindowVisible(candidate) && GetWindow(candidate, 4) == owner) found.Add(candidate); return true; }, IntPtr.Zero);
            return found;
        }
        [DllImport("user32.dll", SetLastError = true)] internal static extern uint SendInput(uint count, Input[] inputs, int size);
    }
}
