using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public static class AnyDeskSessionRequest
{
    public static bool LaunchOnce(SessionJournal journal, string address, Action<string[]> launch, Action checkpoint)
        => LaunchOnceAsync(journal, address, "", (arguments, _, _) => { launch(arguments); return Task.CompletedTask; }, checkpoint, CancellationToken.None).GetAwaiter().GetResult();

    public static async Task<bool> LaunchOnceAsync(SessionJournal journal, string address, string password,
        Func<string[], string?, CancellationToken, Task> launch, Action checkpoint, CancellationToken token)
    {
        var target = AnyDeskTarget.Normalize(address);
        AnyDeskTarget.ValidatePassword(password);
        token.ThrowIfCancellationRequested();
        if (target.Length == 0 || journal.AnyDeskConnectionRequested) return false;
        // Persist the request first so restarting/retrying setup does not open repeated connections.
        journal.AnyDeskConnectionRequested = true;
        try
        {
            checkpoint();
            // The password travels only through a private stdin pipe, never argv.
            await launch(password.Length == 0 ? [target] : [target, "--with-password"], password.Length == 0 ? null : password, token);
        }
        catch
        {
            journal.AnyDeskConnectionRequested = false;
            checkpoint();
            throw;
        }
        return true;
    }
}
