using System.Text.RegularExpressions;

namespace PCBangSetup.App.Services;

public enum OfferStep { None, Decline, Leave }

/// <summary>
/// Pages that Google and Naver put between an accepted password and the page that was asked for: recovery details, a home
/// address, a passkey, registering this PC. Each one offers to change the account and waits for an answer, so the app
/// declines and changes nothing. A verification of the sign-in itself is never one of these pages.
/// </summary>
public sealed class PostLoginOffers
{
    private const int MostDeclines = 10;
    private static readonly TimeSpan PageChange = TimeSpan.FromSeconds(3);
    private string lastAddress = "";
    private int declines, sameAddress;
    private DateTime notBefore;
    private bool left;

    /// <summary>The host of such a page, or null for every other page.</summary>
    public static string? Host(bool google, string address)
    {
        if (!google) return BrowserAutomation.IsTrustedAddress(address, "nid.naver.com") ? "nid.naver.com" : null;
        if (!BrowserAutomation.IsTrustedAddress(address, "gds.google.com", "myaccount.google.com", "accounts.google.com")) return null;
        var uri = new Uri(address);
        bool offer = uri.IdnHost.ToLowerInvariant() switch
        {
            "gds.google.com" => true,
            "myaccount.google.com" => Regex.IsMatch(uri.AbsolutePath, "^/(u/\\d+/)?(interstitials|signinoptions)/", RegexOptions.IgnoreCase),
            _ => uri.AbsolutePath.Contains("/speedbump/", StringComparison.OrdinalIgnoreCase)
        };
        return offer ? uri.IdnHost.ToLowerInvariant() : null;
    }

    public static bool IsDecline(string host, string name) => Regex.IsMatch(BrowserSemanticRules.Normalize(name), host switch
    {
        "nid.naver.com" => "^(등록 ?안 ?함|다음에 변경(하기)?|나중에 변경(하기)?|Don.t register|Do not register|Change (it )?later)$",
        // Cancelling here could end the sign-in itself; only postponing is safe.
        "accounts.google.com" => "^(나중에|나중에 하기|건너뛰기|Not now|Skip|Maybe later)$",
        _ => "^(취소|나중에|나중에 하기|건너뛰기|아니요|아니요, 괜찮습니다|사용 안 ?함|Cancel|Not now|Skip|No thanks|Maybe later)$"
    }, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    /// <summary>
    /// What to do on the page that is shown now. These two Google hosts are reached by a signed-in browser only, so a page that
    /// cannot be declined there is left once by its address. The others are left to the user.
    /// </summary>
    public OfferStep Next(string? host, string address, bool canDecline, DateTime now)
    {
        if (host == null || now < notBefore) return OfferStep.None;
        if (address != lastAddress) { lastAddress = address; sameAddress = 0; }
        if (canDecline && sameAddress < 2 && declines < MostDeclines)
        {
            sameAddress++; declines++; notBefore = now + PageChange;
            return OfferStep.Decline;
        }
        if (host is not ("gds.google.com" or "myaccount.google.com") || left) return OfferStep.None;
        // A page that is still loading has no buttons yet.
        if (!canDecline && sameAddress == 0) { sameAddress = 2; notBefore = now + PageChange; return OfferStep.None; }
        left = true; notBefore = now + PageChange;
        return OfferStep.Leave;
    }
}
