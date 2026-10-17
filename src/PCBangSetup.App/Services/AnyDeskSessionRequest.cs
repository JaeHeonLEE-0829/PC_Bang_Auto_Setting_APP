using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public static class AnyDeskSessionRequest
{
    public static bool LaunchOnce(SessionJournal journal, string address, Action<string[]> launch, Action checkpoint)
    {
        var target = AnyDeskTarget.Normalize(address);
        if (target.Length == 0 || journal.AnyDeskConnectionRequested) return false;
        // Persist the request first so restarting/retrying setup does not open repeated connections.
        journal.AnyDeskConnectionRequested = true;
        try { checkpoint(); launch([target]); }
        catch
        {
            journal.AnyDeskConnectionRequested = false;
            checkpoint();
            throw;
        }
        return true;
    }
}
