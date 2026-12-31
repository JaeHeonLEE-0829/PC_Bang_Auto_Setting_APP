using System.Text;
using System.Text.RegularExpressions;

namespace PCBangSetup.App.Services;

public enum BrowserRule { WorkflowV1, AddressV1, GoogleIdentifierV1, GooglePasswordV1, NaverIdentifierV1, NaverPasswordV1, GoogleAccountChoiceV1, StoreAddV1, ExtensionConfirmV1, AccountEvidenceV1, PostLoginOfferV1 }
public enum SemanticRole { Other, Edit, ComboBox, Button, Link, MenuItem }
public enum SelectionState { Missing, Unique, Ambiguous }
public enum AutomationFailure { None, MissingCandidate, AmbiguousCandidates, UnsupportedStructure, Timeout, Challenge, AutomationBlocked, UnsafeTarget, ScreenReplaced, UserActionRequired }
public sealed record SemanticControl(SemanticRole Role, string Name = "", string Id = "", string Help = "", string Label = "",
    bool Password = false, bool InDocument = true, bool Enabled = true, bool Visible = true, bool Focusable = true);
public sealed record SemanticSelection(SelectionState State, int Index, int Count);
public sealed record CredentialTarget(bool OwnedWindow, bool OfficialOrigin, bool CorrectDocument, bool Foreground, bool Focused)
{
    public bool Safe => OwnedWindow && OfficialOrigin && CorrectDocument && Foreground && Focused;
}

/// <summary>Versioned, built-in rules. Origins and credential guards are independent of these alternative matching hints.
/// No downloaded rules, CSS selectors, positions or colors can authorize a credential submission.</summary>
public static class BrowserSemanticRules
{
    public static string Normalize(string text) => Regex.Replace(text.Normalize(NormalizationForm.FormKC), @"\s+", " ").Trim();
    private static bool Match(string text, string pattern) => Regex.IsMatch(Normalize(text), pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    public static bool IsVerification(string text) => Match(text,
        "인증.?코드|확인.?코드|일회용|verification.?code|one.?time|(^|[^a-z])(otp|totp|code)([^a-z]|$)");

    public static SemanticSelection Select(IEnumerable<SemanticControl> controls, BrowserRule rule, bool allowOffscreen = false)
    {
        var matches = controls.Select((control, index) => (control, index))
            .Where(pair => Matches(pair.control, rule, allowOffscreen)).Select(pair => pair.index).ToArray();
        return new(matches.Length == 0 ? SelectionState.Missing : matches.Length == 1 ? SelectionState.Unique : SelectionState.Ambiguous,
            matches.Length == 1 ? matches[0] : -1, matches.Length);
    }

    private static bool Matches(SemanticControl c, BrowserRule rule, bool allowOffscreen)
    {
        if (!c.Enabled || !c.Focusable || (!c.Visible && !allowOffscreen)) return false;
        bool input = c.Role is SemanticRole.Edit or SemanticRole.ComboBox;
        string label = string.Join(" ", c.Name, c.Help, c.Label);
        if (rule == BrowserRule.AddressV1)
            return input && !c.InDocument && !c.Password && Match(c.Name,
                "^(주소창 및 검색창|주소 및 검색창|주소창|Address and search bar|Address bar|Search or enter address)$");
        if (rule == BrowserRule.ExtensionConfirmV1)
            return c.Role == SemanticRole.Button && !c.InDocument && Match(c.Name, "^(확장 프로그램 추가|확장 추가|Add extension)$");
        if (!c.InDocument) return false;
        if (rule == BrowserRule.StoreAddV1)
            return c.Role is SemanticRole.Button or SemanticRole.Link && Match(c.Name, "^(Brave에 추가|Chrome에 추가|Add to Brave|Add to Chrome)$");
        if (rule == BrowserRule.GoogleAccountChoiceV1)
            return c.Role is SemanticRole.Button or SemanticRole.Link && Match(c.Name, "^(다른 계정 사용|Use another account)$");
        if (!input || IsVerification(string.Join(" ", label, c.Id))) return false;
        if (rule is BrowserRule.GooglePasswordV1 or BrowserRule.NaverPasswordV1)
            return c.Password && !Match(label, "새.?비밀번호|비밀번호.?확인|new password|confirm.*password|create.*password");
        if (c.Password) return false;
        // Label/name/help are alternatives; stable identifiers are a fallback hint, never a uniqueness bypass.
        return rule switch
        {
            BrowserRule.GoogleIdentifierV1 => Match(label, "이메일|휴대전화|e-?mail|phone") || c.Id == "identifierId",
            BrowserRule.NaverIdentifierV1 => Match(label, "아이디|전화번호|username|(^|[^a-z])ID([^a-z]|$)") || c.Id == "id",
            _ => false
        };
    }

    /// <summary>The field for the distorted letters by which a service checks that a person signs in. It is only recognised; the user answers it.</summary>
    public static bool IsLetterCheck(SemanticControl c) => c.InDocument && c.Visible && !c.Password && c.Role is SemanticRole.Edit or SemanticRole.ComboBox &&
        (c.Id == "ca" || Match(string.Join(" ", c.Name, c.Help, c.Label), "들리거나 표시된 텍스트|표시되거나 들리는 텍스트|hear or see|자동.?입력.?방지|보안.?문자|captcha"));

    /// <summary>Google's page for a second factor, a passkey or a robot check. Only its password page is this app's to answer.</summary>
    public static bool IsChallengeAddress(string address) => BrowserAutomation.IsTrustedAddress(address, "accounts.google.com") &&
        Regex.IsMatch(new Uri(address).AbsolutePath, "/challenge/(?!pwd(/|$))", RegexOptions.IgnoreCase);

    public static AutomationFailure Obstacle(IEnumerable<string> labels)
    {
        bool challenge = false;
        foreach (var label in labels)
        {
            if (Match(label, "브라우저 또는 앱이 안전하지|This browser or app may not be secure|automated queries|자동화된 요청|자동화된 쿼리"))
                return AutomationFailure.AutomationBlocked;
            challenge |= Match(label, "^(캡차|captcha|로봇이 아닙니다|I'm not a robot|2단계 인증|2-Step Verification|본인 확인|Verify it.s you|인증 코드를 입력(?:하세요|해 주세요)[.!]?|Enter (?:the )?verification code[.!]?)$");
        }
        return challenge ? AutomationFailure.Challenge : AutomationFailure.None;
    }
}
