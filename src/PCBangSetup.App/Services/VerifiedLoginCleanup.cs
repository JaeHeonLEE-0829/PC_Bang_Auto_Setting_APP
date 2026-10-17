using System.Runtime.InteropServices;
using System.Windows.Automation;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

// Called only after official service URL and account controls prove login success.
// A browser popup disappearing cannot invalidate that authentication evidence.
public static class VerifiedLoginCleanup
{
    public static async Task RunAsync(Func<CancellationToken, Task> dismiss, Action<string>? report, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        try { await dismiss(token); }
        catch (Exception ex) when (ex is UserActionRequiredException or ElementNotAvailableException or COMException or InvalidOperationException)
        {
            report?.Invoke("로그인 완료는 확인했습니다. 비밀번호 저장 안내가 남아 있으면 직접 취소해 주세요.");
        }
        token.ThrowIfCancellationRequested();
    }
}
