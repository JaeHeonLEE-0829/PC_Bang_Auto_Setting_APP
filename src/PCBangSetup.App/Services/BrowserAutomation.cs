using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

/// <summary>Only the browser process launched with this session's own profile is targeted.
/// No WebDriver, remote debugging endpoint, clipboard or cookie migration is used.</summary>
public sealed class BrowserAutomation(SessionJournal journal, JournalStore store, Action<string>? report = null)
{
    private IntPtr window;
    private string Profile => PathSafety.Child(store.SessionPath(journal), "Profile");
    private static readonly string[] AddressNames = ["주소창 및 검색창", "주소 및 검색창", "주소창", "Address and search bar", "Address bar", "Search or enter address"];

    public async Task StartAsync(CancellationToken token)
    {
        if (TryBindWindow()) return;
        Directory.CreateDirectory(Profile);
        using var process = ProcessTools.Start(journal.BraveExecutable!, "--user-data-dir=" + Profile,
            "--no-first-run", "--no-default-browser-check", "--disable-background-mode", "--force-renderer-accessibility=complete", "about:blank");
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

    private static IEnumerable<AutomationElement> Elements(AutomationElement root, ControlType type)
    {
        var collection = root.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, type),
            new PropertyCondition(AutomationElement.IsOffscreenProperty, false)));
        foreach (AutomationElement element in collection) yield return element;
    }

    private static bool InDocument(AutomationElement element)
    {
        var current = element;
        for (int i = 0; i < 30 && current != null; i++, current = TreeWalker.ControlViewWalker.GetParent(current))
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
        if (!address.TryGetCurrentPattern(ValuePattern.Pattern, out var value)) return "";
        var pattern = (ValuePattern)value;
        var text = pattern.Current.Value;
        if (text.Contains("://", StringComparison.Ordinal)) return text;
        foreach (var document in Elements(Root(), ControlType.Document))
        {
            // Chromium exposes a document's full URL through its value when the provider supports it.
            if (document.TryGetCurrentPattern(ValuePattern.Pattern, out var documentValue))
            {
                var full = ((ValuePattern)documentValue).Current.Value;
                if (BrowserDetection.DocumentAddressMatches(text, full)) return full;
            }
        }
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
                if (currentAddress.TryGetCurrentPattern(ValuePattern.Pattern, out var currentValue))
                    text = ((ValuePattern)currentValue).Current.Value;
                if (text.Contains("://", StringComparison.Ordinal)) break;
            }
        }
        finally
        {
            if (previous != null)
                try { previous.SetFocus(); } catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException) { }
        }
        return text;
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

    private void Focus(AutomationElement element)
    {
        Native.SetForegroundWindow(window);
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
        if (field.TryGetCurrentPattern(ValuePattern.Pattern, out var value) && !((ValuePattern)value).Current.IsReadOnly)
            ((ValuePattern)value).SetValue(text);
        else { KeyChord(0x11, 0x41); TypeLiteral(text, field); }
    }

    private AutomationElement? DocumentButton(string pattern)
    {
        foreach (var type in new[] { ControlType.Button, ControlType.Hyperlink })
        {
            var match = Elements(Root(), type).FirstOrDefault(e => InDocument(e) && e.Current.IsEnabled && Regex.IsMatch(e.Current.Name, pattern, RegexOptions.IgnoreCase));
            if (match != null) return match;
        }
        return null;
    }

    private static bool Invoke(AutomationElement? element)
    {
        if (element == null || !element.TryGetCurrentPattern(InvokePattern.Pattern, out var pattern)) return false;
        ((InvokePattern)pattern).Invoke(); return true;
    }

    public async Task InstallExtensionAsync(string id, bool resume, CancellationToken token)
    {
        if (await ExtensionInstalledAsync(id, token)) return;
        // Rechecking may start on an unrelated tab. Always bring the requested store item back.
        await NavigateAsync("https://chromewebstore.google.com/detail/" + id, token);
        bool invoked = false;
        for (int attempt = 0; attempt < 24 && !invoked; attempt++)
        {
            invoked = await Task.Run(() => On("chromewebstore.google.com") && Address().Contains("/" + id, StringComparison.Ordinal) &&
                Invoke(DocumentButton("^(Brave에 추가|Chrome에 추가|Add to Brave|Add to Chrome)$")), token);
            if (!invoked) { if (await ExtensionInstalledAsync(id, token)) return; await Task.Delay(500, token); }
        }
        if (!invoked) throw new UserActionRequiredException("해당 확장 프로그램의 공식 스토어에서 설치 버튼을 확인하지 못했습니다. 직접 설치하거나 Brave 버전과 매장 정책을 확인한 뒤 다시 확인해 주세요.");
        await Task.Delay(800, token);
        await Task.Run(() =>
        {
            if (!On("chromewebstore.google.com") || !Address().Contains("/" + id, StringComparison.Ordinal)) return;
            // Only Chrome's own permission UI (outside webpage documents) may be confirmed.
            var confirm = Elements(Root(), ControlType.Button).FirstOrDefault(e => !InDocument(e) &&
                Regex.IsMatch(e.Current.Name, "^(확장 프로그램 추가|확장 추가|Add extension)$", RegexOptions.IgnoreCase));
            Invoke(confirm);
        }, token);
        for (int i = 0; i < 20; i++)
        {
            if (await ExtensionInstalledAsync(id, token)) return;
            await Task.Delay(500, token);
        }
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
        string key = google ? "google" : "naver";
        int phase = journal.LoginPhases.GetValueOrDefault(key);
        // Recognize an existing session before opening the login form. On resume, check the service
        // even if the user switched tabs; never navigate away from an authentication/2FA page.
        if (await VerifyLoginAsync(google, token, navigateToService: phase != 0)) return;
        if (phase == 0)
        {
            journal.LoginPhases[key] = -1; checkpoint();
            await NavigateAsync(google ? "https://accounts.google.com/ServiceLogin?continue=https%3A%2F%2Fwww.youtube.com%2F" :
                "https://nid.naver.com/nidlogin.login?mode=form&url=https%3A%2F%2Fchzzk.naver.com%2F", token);
            phase = -1;
        }
        if (phase <= 0)
        {
            var user = await WaitForInputAsync(google, false, token);
            if (google)
            {
                if (user != null)
                {
                    await Task.Run(() =>
                    {
                        Fill(user, credentials.UserName, "accounts.google.com");
                        journal.LoginPhases[key] = 1; checkpoint();
                        report?.Invoke("Google 이메일을 자동 입력했습니다.");
                        if (On("accounts.google.com")) Invoke(DocumentButton("^(다음|Next)$"));
                    }, token);
                }
                else if (await Task.Run(() => On("accounts.google.com") && Elements(Root(), ControlType.Edit).Any(e => InDocument(e) && e.Current.IsPassword), token))
                { journal.LoginPhases[key] = 1; checkpoint(); }
            }
            else if (user != null)
            {
                var password = await WaitForInputAsync(false, true, token);
                if (password != null)
                    await Task.Run(() =>
                    {
                        Fill(user, credentials.UserName, "nid.naver.com");
                        Fill(password, credentials.Password, "nid.naver.com");
                        journal.LoginPhases[key] = 2; checkpoint();
                        report?.Invoke("네이버 아이디·비밀번호를 자동 입력했습니다. 추가 인증이 있으면 직접 완료해 주세요.");
                        if (On("nid.naver.com")) Invoke(DocumentButton("^(로그인|Log in|Sign in)$"));
                    }, token);
            }
        }
        if (google && journal.LoginPhases.GetValueOrDefault(key) == 1)
        {
            var password = await WaitForInputAsync(true, true, token);
            if (password != null)
                await Task.Run(() =>
                {
                    Fill(password, credentials.Password, "accounts.google.com");
                    journal.LoginPhases[key] = 2; checkpoint();
                    report?.Invoke("Google 비밀번호를 자동 입력했습니다. 추가 인증이 있으면 직접 완료해 주세요.");
                    if (On("accounts.google.com")) Invoke(DocumentButton("^(다음|Next)$"));
                }, token);
        }
        if (await VerifyLoginAsync(google, token)) return;
        throw new UserActionRequiredException("전용 Brave에서 추가 인증을 완료해 주세요. 비밀번호를 반복 제출하지 않고 최대 10분 동안 로그인 완료를 자동 확인합니다. 비밀번호가 틀렸다면 ‘비밀번호·주소 수정’을 사용할 수 있습니다.");
    }

    private async Task<AutomationElement?> WaitForInputAsync(bool google, bool password, CancellationToken token)
    {
        for (int attempt = 0; attempt < 40; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var field = await Task.Run(() =>
            {
                if (!On(google ? "accounts.google.com" : "nid.naver.com")) return null;
                return Elements(Root(), ControlType.Edit).FirstOrDefault(e => InDocument(e) && e.Current.IsEnabled &&
                    (password ? e.Current.IsPassword : BrowserDetection.IsUserInput(google, e.Current.Name, e.Current.AutomationId, e.Current.IsPassword)));
            }, token);
            if (field != null) return field;
            if (google && !password && await Task.Run(() => On("accounts.google.com") && Elements(Root(), ControlType.Edit).Any(e => InDocument(e) && e.Current.IsPassword), token)) return null;
            // A successful redirect needs no more credential input.
            if (await Task.Run(() => BrowserDetection.IsServiceAddress(google, Address()), token)) return null;
            if (attempt < 39) await Task.Delay(500, token);
        }
        return null;
    }

    public async Task<bool> VerifyLoginAsync(bool google, CancellationToken token, bool navigateToService = false, bool allowFocus = true)
    {
        if (navigateToService)
        {
            var address = await Task.Run(() => Address(), token);
            if (!BrowserDetection.IsServiceAddress(google, address) && !BrowserDetection.IsAuthenticationAddress(google, address))
                await NavigateAsync(google ? "https://www.youtube.com/" : "https://chzzk.naver.com/", token);
        }
        for (int attempt = 0; attempt < 8; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (await Task.Run(() =>
                {
                    var address = Address(allowFocus);
                    if (!BrowserDetection.IsServiceAddress(google, address)) return false;
                    var root = Root();
                    var controls = new[] { ControlType.Button, ControlType.Hyperlink, ControlType.MenuItem }
                        .SelectMany(type => Elements(root, type)).Where(InDocument)
                        .Where(e => e.Current.IsEnabled)
                        .Select(e => new BrowserControl(e.Current.Name, e.Current.AutomationId, e.Current.ClassName)).ToArray();
                    if (BrowserDetection.HasLoginEvidence(google, address, controls)) return true;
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
                }, token)) return true;
            }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
            { /* Redirects and dynamically replaced account menus can invalidate a UIA snapshot. */ }
            if (attempt < 7) await Task.Delay(500, token);
        }
        return false;
    }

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
