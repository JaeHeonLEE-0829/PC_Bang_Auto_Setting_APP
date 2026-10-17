using System.Text.RegularExpressions;

namespace PCBangSetup.App.Services;

public static class BrowserSettingsRules
{
    public const string GoogleHome = "https://www.google.com/";
    public static bool IsSettingsAddress(string value, string? page = null)
    {
        if (value != value.Trim() || value.Any(char.IsControl) || !Uri.TryCreate(value, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme is not ("brave" or "chrome") || uri.Host != "settings" || uri.Port != -1 ||
            uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0) return false;
        string path = uri.AbsolutePath.TrimEnd('/');
        if (page != null) return path.Equals(page.TrimEnd('/'), StringComparison.OrdinalIgnoreCase);
        return path is "" or "/appearance" or "/search" or "/search/defaultSearch" or "/searchEngines";
    }
    public static bool IsGoogleHome(string value) => value is "https://www.google.com" or GoogleHome;
    public static bool IsGoogleChoice(string name) => name.Trim().Equals("Google", StringComparison.OrdinalIgnoreCase);
    public static bool IsHomeToggle(string name) => Regex.IsMatch(name.Trim(), "^(홈 버튼 표시|홈버튼 표시|Show home button)(\\s|$)", RegexOptions.IgnoreCase);
    public static bool IsHomeToggle(string name, string groupName, int groupToggles) =>
        IsHomeToggle(name) || (groupToggles == 1 && IsHomeToggle(groupName));
    public static bool CanAssociateHomeChoice(int radios, int homeInputs, int allInputs) => radios == 1 && homeInputs == 1 && allInputs == 1;
    public static bool IsHomeRadio(string id, string name) => id == "custom-input" ||
        Regex.IsMatch(name.Trim(), "^(맞춤 웹 주소 입력|사용자 지정 웹 주소 입력|Enter custom web address)(\\s|$)", RegexOptions.IgnoreCase);
    public static bool IsHomeInput(string id, string name, string label) => id == "customHomePage" ||
        Regex.IsMatch(string.Join(" ", name, label), "홈페이지|홈 페이지|home.?page|custom web address|맞춤 웹 주소", RegexOptions.IgnoreCase);
    public static bool IsNormalSearchCombo(string name) => Regex.IsMatch(name,
        "주소.*검색\\s*엔진|일반 (창|탭)|Search engine used in the address bar|Standard (window|tab)|Normal (window|tab)", RegexOptions.IgnoreCase)
        && !Regex.IsMatch(name, "비공개|시크릿|Private|Incognito", RegexOptions.IgnoreCase);
}
