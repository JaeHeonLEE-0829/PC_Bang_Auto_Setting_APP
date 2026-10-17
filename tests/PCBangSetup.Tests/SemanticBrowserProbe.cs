using System.IO;
using PCBangSetup.App.Services;
using PCBangSetup.Core;

static class SemanticBrowserProbe
{
    private const string Marker = "credential-free-semantic-v16";
    private static async Task<bool> CleanAsync(JournalStore store, SessionJournal journal)
    {
        for (int attempt = 0; attempt < 3; attempt++)
        {
            var errors = await new SetupCoordinator(store).CleanupAsync([journal]);
            if (errors.Count == 0) return true;
            Console.WriteLine("LIVE own probe cleanup pending; attempt=" + (attempt + 1));
            await Task.Delay(1000);
            journal = store.Load(journal.Id);
        }
        return false;
    }

    public static async Task<int> CleanupAsync(string id)
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCBangSetup");
        var store = new JournalStore(Path.Combine(root, "Sessions"), WindowsSecurity.JournalKey(root));
        var journal = store.Load(id);
        if (File.ReadAllText(PathSafety.Child(store.SessionPath(journal), "semantic-probe.marker")) != Marker ||
            journal.OwnsBraveInstallation || journal.AnyDeskSnapshotTaken || journal.AnyDeskConnectionRequested)
            throw new InvalidOperationException("Not a disposable semantic probe session");
        bool cleaned = await CleanAsync(store, journal);
        Console.WriteLine("LIVE previous own probe cleanup=" + cleaned);
        return cleaned ? 0 : 1;
    }

    // Explicit opt-in only: real Brave, fresh disposable profile, official origins, no vault or account values.
    public static async Task<int> RunAsync()
    {
        var root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PCBangSetup");
        var store = new JournalStore(Path.Combine(root, "Sessions"), WindowsSecurity.JournalKey(root));
        var journal = new SessionJournal { BraveExecutable = ProcessTools.FindBrave() ?? throw new InvalidOperationException("Brave unavailable") };
        WindowsSecurity.VerifyPublisher(journal.BraveExecutable, true); store.Save(journal);
        File.WriteAllText(PathSafety.Child(store.SessionPath(journal), "semantic-probe.marker"), Marker);
        Console.WriteLine("LIVE disposable probe session=" + journal.Id);
        using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(5));
        bool passed = false, cleaned;
        try
        {
            var browser = new BrowserAutomation(journal, store, Console.WriteLine);
            await browser.StartAsync(stop.Token);
            bool naver = await browser.PrepareNaverLoginAsync(stop.Token) == NaverLoginPage.FormReady && await browser.LoginFormReadyAsync(false, stop.Token);
            Console.WriteLine("LIVE Naver unique official form=" + naver + "; credentialsSubmitted=False");
            await browser.NavigateAsync("https://accounts.google.com/ServiceLogin?service=youtube&continue=https%3A%2F%2Fwww.youtube.com%2F", stop.Token);
            bool google = await AuthenticationWaiter.WaitAsync(ct => browser.LoginFormReadyAsync(true, ct), TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(500), stop.Token);
            Console.WriteLine("LIVE Google unique official identifier=" + google + "; credentialsSubmitted=False");
            bool extensions = true;
            foreach (var extension in SetupCatalog.Extensions)
            {
                await browser.InstallExtensionAsync(extension.Value, false, stop.Token);
                bool enabled = await browser.ExtensionInstalledAsync(extension.Value, stop.Token);
                extensions &= enabled;
                Console.WriteLine("LIVE extension=" + extension.Key + "; registeredCurrentVersionEnabled=" + enabled);
            }
            passed = naver && google && extensions;
        }
        catch (Exception ex) { Console.WriteLine("LIVE probe incomplete: " + ex.GetType().Name + "; " + SetupCoordinator.SafeMessage(ex)); }
        finally
        {
            cleaned = await CleanAsync(store, journal);
            Console.WriteLine("LIVE own probe profile cleanup=" + cleaned);
        }
        Console.WriteLine("LIVE RESULT=" + (passed && cleaned ? "PASS" : "INCOMPLETE"));
        return passed && cleaned ? 0 : 1;
    }
}
