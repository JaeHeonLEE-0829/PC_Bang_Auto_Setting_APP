using System.Runtime.InteropServices;
using System.Windows.Automation;

namespace PCBangSetup.App.Services;

/// <summary>For read/preparation operations only. Never wrap credential submission or an uncheckpointed action.</summary>
public static class BrowserScreenRetry
{
    public static async Task<T> ReadAsync<T>(Func<T> read, Action replaced, CancellationToken token, TimeSpan? interval = null)
    {
        for (int attempt = 0; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try { return await Task.Run(read, token); }
            catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException)
            {
                replaced();
                if (attempt >= 3) throw;
                await Task.Delay(interval ?? TimeSpan.FromMilliseconds(500), token);
            }
        }
    }
}
