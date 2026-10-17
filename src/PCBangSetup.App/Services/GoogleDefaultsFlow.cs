using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public static class GoogleDefaultsFlow
{
    public static async Task EnsureAsync(Func<CancellationToken, Task<bool>> readHome,
        Func<CancellationToken, Task> setHome, Func<CancellationToken, Task<bool>> readSearch,
        Func<CancellationToken, Task> setSearch, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (!await readHome(token))
        {
            token.ThrowIfCancellationRequested();
            await setHome(token);
            token.ThrowIfCancellationRequested();
            if (!await readHome(token)) throw new UserActionRequiredException("Google 홈페이지 설정을 확인하지 못했습니다. 전용 Brave 설정을 확인한 뒤 다시 확인해 주세요.");
        }
        token.ThrowIfCancellationRequested();
        if (!await readSearch(token))
        {
            token.ThrowIfCancellationRequested();
            await setSearch(token);
            token.ThrowIfCancellationRequested();
            if (!await readSearch(token)) throw new UserActionRequiredException("Google 검색엔진 설정을 확인하지 못했습니다. 전용 Brave 설정을 확인한 뒤 다시 확인해 주세요.");
        }
        token.ThrowIfCancellationRequested();
    }
}
