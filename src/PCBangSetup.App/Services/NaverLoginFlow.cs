using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public enum NaverLoginPage { Loading, Service, SignedOut, FormReady, Authenticated }

public static class NaverLoginPreparation
{
    public static async Task<NaverLoginPage> WaitAsync(
        Func<CancellationToken, Task<NaverLoginPage>> inspect,
        Func<CancellationToken, Task> openLogin, CancellationToken token,
        TimeSpan? window = null, TimeSpan? interval = null, int serviceGraceProbes = 6)
    {
        bool requested = false; int serviceProbes = 0;
        NaverLoginPage result = NaverLoginPage.Loading;
        bool ready = await AuthenticationWaiter.WaitAsync(async ct =>
        {
            var page = await inspect(ct);
            if (page is NaverLoginPage.Authenticated or NaverLoginPage.FormReady)
            { result = page; return true; }
            // A service URL is not proof that a navigation to the login form has
            // finished. Wait for the form instead of treating it as a missing input.
            bool needsLogin = page == NaverLoginPage.SignedOut ||
                (page == NaverLoginPage.Service && ++serviceProbes >= serviceGraceProbes);
            if (needsLogin && !requested)
            {
                requested = true;
                await openLogin(ct);
            }
            return false;
        }, window ?? TimeSpan.FromSeconds(60), interval ?? TimeSpan.FromMilliseconds(500), token);
        return ready ? result : NaverLoginPage.Loading;
    }
}

/// <summary>Preparing a form and waiting after submission are different stages.
/// The checkpoint precedes Enter, including when the UI disappears during submission.</summary>
public static class NaverLoginFlow
{
    public static async Task RunAsync(int phase, Action<int> checkpoint,
        Func<CancellationToken, Task<NaverLoginPage>> prepare,
        Func<Action, CancellationToken, Task> submit,
        Func<CancellationToken, Task<bool>> verify, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (phase < 2)
        {
            checkpoint(-1);
            var page = await prepare(token);
            if (page == NaverLoginPage.Authenticated) return;
            if (page != NaverLoginPage.FormReady)
                throw new UserActionRequiredException("네이버 로그인 화면과 아이디·비밀번호 입력란을 자동으로 기다렸지만 아직 확인하지 못했습니다. 전용 Brave 화면과 매장 정책을 확인해 주세요. 비밀번호는 제출하지 않았으며 추가 인증 대기가 아닙니다.", loginInputPending: true);
            token.ThrowIfCancellationRequested();
            await submit(() => { phase = 2; checkpoint(phase); }, token);
        }
        if (await verify(token)) return;
        throw new UserActionRequiredException("네이버 비밀번호 제출을 시도했습니다. 추가 인증이 표시되면 전용 Brave에서 직접 완료해 주세요. 비밀번호를 다시 제출하지 않고 최대 10분간 로그인 완료를 자동 확인합니다.");
    }
}
