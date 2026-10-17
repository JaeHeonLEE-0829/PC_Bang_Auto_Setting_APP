namespace PCBangSetup.App.Services;

public static class AuthenticationWaiter
{
    public static readonly TimeSpan AutomaticWindow = TimeSpan.FromMinutes(10);
    public static async Task<bool> WaitAsync(Func<CancellationToken, Task<bool>> probe, TimeSpan window, TimeSpan interval, CancellationToken token)
    {
        using var budget = new CancellationTokenSource(window);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(token, budget.Token);
        try
        {
            while (true)
            {
                linked.Token.ThrowIfCancellationRequested();
                if (await probe(linked.Token)) return true;
                await Task.Delay(interval, linked.Token);
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested && budget.IsCancellationRequested)
        { return false; }
    }
}
