namespace PCBangSetup.App.Services;

public static class ExtensionInstallWaiter
{
    public static Task<bool> WaitAsync(Func<CancellationToken, Task<bool>> installed,
        Func<CancellationToken, Task<bool>> confirm, TimeSpan window, TimeSpan interval, CancellationToken token)
    {
        bool confirmed = false;
        return AuthenticationWaiter.WaitAsync(async ct =>
        {
            if (await installed(ct)) return true;
            if (!confirmed) confirmed = await confirm(ct);
            return false;
        }, window, interval, token);
    }
}
