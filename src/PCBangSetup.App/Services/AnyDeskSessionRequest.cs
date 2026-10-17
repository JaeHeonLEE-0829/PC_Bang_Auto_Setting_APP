using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public static class AnyDeskSessionRequest
{
    public static async Task<bool> LaunchWithAuthenticationAsync(SessionJournal journal, string address, string password, bool remember,
        Func<string[], string?, CancellationToken, Task> launch,
        Func<Action<RememberLoginResult>, CancellationToken, Task<RememberLoginResult>> authenticate, Action checkpoint, CancellationToken token)
    {
        AnyDeskTarget.ValidatePassword(password);
        // Show the fresh authentication dialog before sending its password when remembering login.
        if (!await LaunchOnceAsync(journal, address, remember ? "" : password, launch, checkpoint, token)) return false;
        if (remember)
        {
            void RememberCheckpoint(RememberLoginResult result)
            {
                journal.AnyDeskRememberLoginRequested = result != RememberLoginResult.NotFound;
                journal.AnyDeskRememberLoginApplied = result == RememberLoginResult.Confirmed;
                checkpoint();
            }
            var result = await authenticate(RememberCheckpoint, token);
            RememberCheckpoint(result);
        }
        return true;
    }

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
