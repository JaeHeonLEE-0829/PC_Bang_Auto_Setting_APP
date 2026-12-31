using System.Text.Json;
using System.Text.RegularExpressions;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public enum ExtensionInstallationState { Unknown, NotInstalled, Enabled, Disabled }
public sealed record BrowserControl(string Name, string Id = "", string ClassName = "", string Label = "", string Help = "");
public sealed record BrowserPromptControl(string Name, bool Button = false, bool InDocument = false, bool Visible = true, bool Enabled = true);

/// <summary>Detection rules shared by the browser adapter and regression tests. No credentials are read.</summary>
public static class BrowserDetection
{
    public static bool HasPasswordSavePrompt(IEnumerable<BrowserPromptControl> controls)
    {
        var native = controls.Where(c => !c.InDocument && c.Visible).ToArray();
        bool title = native.Any(c => !c.Button && Regex.IsMatch(c.Name.Trim(),
            "^(비밀번호(?:를)?\\s*(?:저장|업데이트)(?:하시겠습니까|할까요)?\\s*\\??|(?:Save|Update)\\s+(?:your\\s+)?password\\s*\\??)$", RegexOptions.IgnoreCase));
        bool save = native.Any(c => c.Button && c.Enabled && Regex.IsMatch(c.Name.Trim(),
            "^(저장|저장하기|비밀번호 저장|업데이트|Save|Save password|Update)$", RegexOptions.IgnoreCase));
        bool cancel = native.Any(c => c.Button && c.Enabled && Regex.IsMatch(c.Name.Trim(),
            "^(취소|나중에|사용 안함|사용 안 함|저장 안함|저장 안 함|저장하지 않음|안 함|안함|아니요|Cancel|Not now|Never|No thanks)$", RegexOptions.IgnoreCase));
        return title && save && cancel;
    }

    /// <summary>
    /// The notice "… added to Brave" after an extension was installed. It is a window of its own that takes the keyboard from
    /// the page and stays when the page changes.
    /// </summary>
    public static bool IsExtensionAddedNotice(string title) => Regex.IsMatch(BrowserSemanticRules.Normalize(title),
        @"^.+(이\(가\)|이|가) (Brave|Chrome)에 추가됨$|^.+ (has been )?added to (Brave|Chrome)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static bool IsCloseButton(string name) => Regex.IsMatch(BrowserSemanticRules.Normalize(name), "^(닫기|Close)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static ExtensionInstallationState ReadExtension(string profile, string id)
    {
        if (!Regex.IsMatch(id, "^[a-p]{32}$")) throw new ArgumentException("Invalid extension ID.", nameof(id));
        try
        {
            var browserProfile = PathSafety.Child(profile, "Default");
            foreach (var name in new[] { "Secure Preferences", "Preferences" })
            {
                var file = PathSafety.Child(browserProfile, name);
                if (!File.Exists(file)) continue;
                using var json = ReadJson(file);
                if (!ObjectProperty(json.RootElement, "extensions", out var extensions) ||
                    !ObjectProperty(extensions, "settings", out var settings) ||
                    !ObjectProperty(settings, id, out var extension)) continue;

                // A registered extension is authoritative: do not override a disabled entry with a stale file.
                foreach (var key in new[] { "blacklist", "blacklist_state", "blocklist_state" })
                    if (extension.TryGetProperty(key, out var blocked) &&
                        (blocked.ValueKind == JsonValueKind.True ||
                         (blocked.ValueKind == JsonValueKind.Number && (!blocked.TryGetInt32(out var code) || code != 0))))
                        return ExtensionInstallationState.Disabled;
                if (extension.TryGetProperty("state", out var state) &&
                    (state.ValueKind != JsonValueKind.Number || !state.TryGetInt32(out var value) || value != 1))
                    return ExtensionInstallationState.Disabled;
                if (extension.TryGetProperty("disable_reasons", out var reasons))
                {
                    if (reasons.ValueKind == JsonValueKind.Array)
                    {
                        if (reasons.EnumerateArray().Any(reason => reason.ValueKind != JsonValueKind.Number ||
                            !reason.TryGetInt32(out var code) || code != 0)) return ExtensionInstallationState.Disabled;
                    }
                    else if (reasons.ValueKind != JsonValueKind.Number || !reasons.TryGetInt32(out var code) || code != 0)
                        return ExtensionInstallationState.Disabled;
                }

                // Recent Chromium versions omit state and infer enabled from an empty/absent disable_reasons.
                // Require both the registration and the manifest of its current installed version.
                if (!ObjectProperty(extension, "manifest", out var manifest) ||
                    !StringProperty(manifest, "version", out var version)) return ExtensionInstallationState.Unknown;
                var extensionRoot = PathSafety.Child(browserProfile, Path.Combine("Extensions", id));
                if (!Directory.Exists(extensionRoot)) return ExtensionInstallationState.NotInstalled;
                IEnumerable<string> directories;
                if (StringProperty(extension, "path", out var relative))
                {
                    var current = PathSafety.Child(Path.Combine(browserProfile, "Extensions"), relative);
                    if (!current.StartsWith(extensionRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                        return ExtensionInstallationState.Unknown;
                    directories = [current];
                }
                else directories = Directory.EnumerateDirectories(extensionRoot);
                foreach (var directory in directories)
                {
                    var manifestPath = PathSafety.Child(extensionRoot, Path.GetRelativePath(extensionRoot, Path.Combine(directory, "manifest.json")));
                    if (!File.Exists(manifestPath)) continue;
                    using var installed = ReadJson(manifestPath);
                    if (StringProperty(installed.RootElement, "version", out var installedVersion) && installedVersion == version)
                        return ExtensionInstallationState.Enabled;
                }
                return ExtensionInstallationState.NotInstalled;
            }
            return ExtensionInstallationState.NotInstalled;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        { return ExtensionInstallationState.Unknown; } // The browser may be replacing its preferences file.
    }

    private static JsonDocument ReadJson(string file)
    {
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonDocument.Parse(stream);
    }

    private static bool ObjectProperty(JsonElement parent, string key, out JsonElement value)
    {
        value = default;
        return parent.ValueKind == JsonValueKind.Object && parent.TryGetProperty(key, out value) && value.ValueKind == JsonValueKind.Object;
    }

    private static bool StringProperty(JsonElement parent, string key, out string value)
    {
        value = "";
        if (parent.ValueKind != JsonValueKind.Object || !parent.TryGetProperty(key, out var property) || property.ValueKind != JsonValueKind.String) return false;
        value = property.GetString() ?? "";
        return value.Length > 0;
    }

    public static bool IsServiceAddress(bool google, string address) => google
        ? BrowserAutomation.IsTrustedAddress(address, "www.youtube.com", "youtube.com", "myaccount.google.com")
        : BrowserAutomation.IsTrustedAddress(address, "chzzk.naver.com");

    public static bool IsAuthenticationAddress(bool google, string address) => google
        ? BrowserAutomation.IsTrustedAddress(address, "accounts.google.com")
        : BrowserAutomation.IsTrustedAddress(address, "nid.naver.com");

    public static bool IsUserInput(bool google, string name, string id, bool password, string help = "", string label = "")
    {
        return BrowserSemanticRules.Select([new SemanticControl(SemanticRole.Edit, name, id, help, label, Password: password)],
            google ? BrowserRule.GoogleIdentifierV1 : BrowserRule.NaverIdentifierV1).State == SelectionState.Unique;
    }

    public static bool IsStoreItemAddress(string address, string id) =>
        Regex.IsMatch(id, "^[a-p]{32}$") && BrowserAutomation.IsTrustedAddress(address, "chromewebstore.google.com") &&
        new Uri(address).AbsolutePath.StartsWith("/detail/", StringComparison.Ordinal) &&
        new Uri(address).AbsolutePath.TrimEnd('/').Split('/')[^1] == id;

    // Chromium may omit the leading scheme while leaving an unescaped https://
    // continuation URL in the query. Only the beginning identifies the page scheme.
    public static bool HasLeadingWebScheme(string displayed) =>
        displayed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
        displayed.StartsWith("http://", StringComparison.OrdinalIgnoreCase);

    public static bool DocumentAddressMatches(string displayed, string full)
    {
        if (!Uri.TryCreate(full, UriKind.Absolute, out var uri) || uri.Scheme != "https" || !uri.IsDefaultPort || !string.IsNullOrEmpty(uri.UserInfo)) return false;
        var host = displayed.Split('/')[0];
        // Only an exactly matching displayed host (or Chromium's elided www.) may identify a document.
        return host.Equals(uri.IdnHost, StringComparison.OrdinalIgnoreCase) ||
            (uri.IdnHost.StartsWith("www.", StringComparison.OrdinalIgnoreCase) && host.Equals(uri.IdnHost[4..], StringComparison.OrdinalIgnoreCase));
    }

    public static bool HasSignInAction(IEnumerable<BrowserControl> controls) => controls.Any(control =>
        new[] { control.Name, control.Label, control.Help }.Any(text => Regex.IsMatch(BrowserSemanticRules.Normalize(text),
            "^(로그인|로그인하기|로그인 하기|로그인하세요|Log in|Sign in)$", RegexOptions.IgnoreCase)));

    /// <summary>
    /// The service's own page with its controls and without a sign-in action. It proves nothing by itself: only after this
    /// session's own submission, and seen several times in a row, it means the login went through. That holds when the service
    /// renames its account button, as CHZZK did in December 2026.
    /// </summary>
    public static bool ShowsNoSignIn(bool google, string address, IReadOnlyCollection<BrowserControl> controls) =>
        IsServiceAddress(google, address) && controls.Count >= 10 && !HasSignInAction(controls);

    public static bool HasLoginEvidence(bool google, string address, IEnumerable<BrowserControl> controls)
    {
        if (!IsServiceAddress(google, address)) return false;
        var observed = controls.ToArray();
        bool Match(string pattern) => observed.Any(control => new[] { control.Name, control.Label, control.Help }
            .Any(text => Regex.IsMatch(BrowserSemanticRules.Normalize(text), pattern, RegexOptions.IgnoreCase)));
        // A visible sign-in action contradicts an account icon; never use page titles or channel avatars.
        if (HasSignInAction(observed)) return false;
        if (Match("^(로그아웃|Log out|Sign out)$")) return true;
        if (google)
            return Match("^(Google 계정:|Google Account:)") ||
                   Match("^(계정|계정 메뉴|계정 메뉴 열기|Account|Account menu|Open account menu|내 계정|My account)$");
        // CHZZK's account button has no name until the pointer is on it. The studio link beside it is there for signed-in visitors only.
        return Match("^(스튜디오|Studio|내 프로필|내 정보|내 메뉴|마이페이지|마이 페이지|프로필 메뉴|프로필 메뉴 열기|사용자 프로필|사용자 메뉴|유저 메뉴|My profile|My page|Profile menu|Open profile menu|User menu)$");
    }
}
