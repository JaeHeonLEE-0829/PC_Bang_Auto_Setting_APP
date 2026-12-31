using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public enum BrowserTabPurpose { Chzzk, YouTube, Extensions, Settings }
public sealed record BrowserTab(string Id, string Title, bool Selected);

public static class ServiceTabRouter
{
    public static string Home(BrowserTabPurpose purpose) => purpose switch
    {
        BrowserTabPurpose.Chzzk => "https://chzzk.naver.com/",
        BrowserTabPurpose.YouTube => "https://www.youtube.com/",
        BrowserTabPurpose.Settings => "brave://settings/appearance",
        _ => "https://chromewebstore.google.com/"
    };

    public static bool MatchesAddress(BrowserTabPurpose purpose, string address) => purpose switch
    {
        BrowserTabPurpose.Chzzk => BrowserDetection.IsServiceAddress(false, address) || BrowserDetection.IsAuthenticationAddress(false, address),
        BrowserTabPurpose.YouTube => BrowserDetection.IsServiceAddress(true, address) || BrowserDetection.IsAuthenticationAddress(true, address) ||
            PostLoginOffers.Host(true, address) != null,
        BrowserTabPurpose.Settings => BrowserSettingsRules.IsSettingsAddress(address),
        _ => BrowserAutomation.IsTrustedAddress(address, "chromewebstore.google.com")
    };

    private static bool MatchesTitle(BrowserTabPurpose purpose, string title) => (purpose switch
    {
        BrowserTabPurpose.Chzzk => new[] { "치지직", "CHZZK", "네이버", "NAVER" },
        BrowserTabPurpose.YouTube => new[] { "YouTube", "Google", "Account Recovery", "계정 복구" },
        BrowserTabPurpose.Settings => new[] { "설정", "Settings" },
        _ => new[] { "Chrome 웹 스토어", "Chrome 웹스토어", "Chrome Web Store" }
    }).Any(name => title.Contains(name, StringComparison.OrdinalIgnoreCase));

    public static async Task EnsureAsync(BrowserTabPurpose purpose,
        Func<CancellationToken, Task<string>> address, Func<IReadOnlyList<BrowserTab>> tabs,
        Func<string, CancellationToken, Task<bool>> select, Func<CancellationToken, Task<bool>> create,
        Func<string, CancellationToken, Task> navigate, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (MatchesAddress(purpose, await address(token))) return;
        var existing = tabs();
        var original = existing.FirstOrDefault(t => t.Selected);
        foreach (var tab in existing.Where(t => MatchesTitle(purpose, t.Title)))
        {
            token.ThrowIfCancellationRequested();
            // A title is only a discovery hint. Verify the actual official URL.
            if (await select(tab.Id, token) && MatchesAddress(purpose, await address(token))) return;
        }
        if (original != null) await select(original.Id, token);
        token.ThrowIfCancellationRequested();
        if (!await create(token))
            throw new UserActionRequiredException("새 탭을 확인하지 못해 기존 탭의 주소를 변경하지 않았습니다. 전용 Brave 창에서 다시 확인해 주세요.", loginInputPending: true);
        token.ThrowIfCancellationRequested();
        await navigate(Home(purpose), token);
    }
}
