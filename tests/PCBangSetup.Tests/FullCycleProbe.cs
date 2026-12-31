using System.Diagnostics;
using System.IO;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using PCBangSetup.App.Services;
using PCBangSetup.Core;

/// <summary>
/// The whole setup and its cleanup for real on an empty PC (Windows Sandbox): Brave, its settings, the extensions, CloudVault,
/// AnyDesk. No account is used: after the extensions only the empty Naver form is opened, which is where a notice that keeps
/// the keyboard used to stop the app. Refuses to run where any of the programs is already.
/// </summary>
static class FullCycleProbe
{
    public static async Task<int> RunAsync(string report)
    {
        var paths = CloudVaultPaths.Current;
        if (ProcessTools.FindBrave() != null || Directory.Exists(ProcessTools.BraveUserRoot) || ProcessTools.FindAnyDesk() != null || AnyDeskState.IsRunning() ||
            Directory.Exists(paths.InstallFolder) || Directory.Exists(paths.Profile) || File.Exists(paths.RcloneConfig) || File.Exists(paths.Rclone))
        { Console.WriteLine("REFUSED: this PC has one of the programs already."); return 2; }
        var result = new JsonObject(); var log = new JsonArray(); int failures = 0; var clock = Stopwatch.StartNew();
        void Note(string text) { lock (log) log.Add($"{clock.Elapsed.TotalSeconds:0.0} {text}"); Console.WriteLine(text); }
        void Expect(string name, bool value) { result[name] = value; if (!value) { failures++; Note("NOT AS EXPECTED: " + name); } }
        var root = Path.Combine(paths.Local, "PCBangSetup"); var key = WindowsSecurity.JournalKey(root);
        var store = new JournalStore(Path.Combine(root, "Sessions"), key, () => WindowsSecurity.KeepJournalKey(root, key));
        var http = CloudVaultProbe.Http(); var system = new CloudVaultSystem(paths);
        var coordinator = new SetupCoordinator(store, cloudVault: new CloudVaultSetup(paths, system, new OfficialDownloads(http), new GoogleDriveSignIn(http)));
        string last = "";
        coordinator.Logged += Note;
        coordinator.Updated += u => { if (!u.Message.Contains('%') && last != u.Id + u.State + u.Message) Note($"[{u.Id}] {u.State}: {u.Message}"); last = u.Id + u.State + u.Message; };
        // Nobody is here to answer: a step that waits for the user is a failure of this probe, and is skipped.
        coordinator.WaitingChanged += waiting => { if (waiting) { failures++; Note("WAITS FOR THE USER: " + coordinator.WaitingStepId); _ = Task.Delay(1000).ContinueWith(_ => coordinator.Continue(false)); } };
        try
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromMinutes(12));
            await coordinator.RunAsync(new VaultData { AnyDeskAddress = "", CloudVault = CloudVaultProbe.MadeUpConnection() }, false, stop.Token);
            result["setupSeconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1);
            var journal = coordinator.Journal!;
            foreach (var step in SetupCatalog.Steps) Expect("step:" + step.Id, journal.Steps.GetValueOrDefault(step.Id) == (step.Id is "naver" or "google" ? StepState.Skipped : StepState.Completed));
            var browser = new BrowserAutomation(journal, store, Note);
            var login = Stopwatch.StartNew();
            Expect("naverFormAfterExtensions", await browser.PrepareNaverLoginAsync(stop.Token) == NaverLoginPage.FormReady && await browser.LoginFormReadyAsync(false, stop.Token));
            result["naverFormSeconds"] = Math.Round(login.Elapsed.TotalSeconds, 1);
            var preferences = JsonNode.Parse(File.ReadAllText(Path.Combine(store.SessionPath(journal), "Profile", "Default", "Preferences")))!;
            Expect("noPasswordSaving", preferences["credentials_enable_service"]?.GetValue<bool>() == false);
            Expect("cloudVaultRuns", system.IsRunning());
            await File.WriteAllTextAsync(report + ".ready", ""); await Task.Delay(4000);
            var cleanup = Stopwatch.StartNew();
            var errors = await coordinator.CleanupAsync([journal]); result["cleanupSeconds"] = Math.Round(cleanup.Elapsed.TotalSeconds, 1);
            foreach (var error in errors) Note("LEFT: " + error);
            Expect("cleanupComplete", errors.Count == 0);
            Expect("recordsForgotten", AppTraces.ForgetRecords(root, store) && !Directory.Exists(root));
        }
        catch (Exception ex) { failures++; Note("FAILED: " + ex.GetType().Name + " " + ex.Message); }
        result["log"] = log; result["failures"] = failures;
        await File.WriteAllTextAsync(report, result.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return failures == 0 ? 0 : 1;
    }
}
