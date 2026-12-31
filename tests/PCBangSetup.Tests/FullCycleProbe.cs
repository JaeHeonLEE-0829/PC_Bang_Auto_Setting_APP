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
            WinFsp.Present || Directory.Exists(paths.InstallFolder) || Directory.Exists(paths.Profile) || File.Exists(paths.RcloneConfig) || File.Exists(paths.Rclone))
        { Console.WriteLine("REFUSED: this PC has one of the programs already."); return 2; }
        var result = new JsonObject(); var log = new JsonArray(); int failures = 0; var clock = Stopwatch.StartNew();
        void Note(string text) { lock (log) log.Add($"{clock.Elapsed.TotalSeconds:0.0} {text}"); Console.WriteLine(text); }
        void Expect(string name, bool value) { result[name] = value; if (!value) { failures++; Note("NOT AS EXPECTED: " + name); } }
        var root = Path.Combine(paths.Local, "PCBangSetup"); var key = WindowsSecurity.JournalKey(root);
        var store = new JournalStore(Path.Combine(root, "Sessions"), key, () => WindowsSecurity.KeepJournalKey(root, key));
        var http = CloudVaultProbe.Http(); var system = new CloudVaultSystem(paths);
        var setup = new CloudVaultSetup(paths, system, new OfficialDownloads(http), new GoogleDriveSignIn(http)); var coordinator = new SetupCoordinator(store, cloudVault: setup);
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
            await TryDriveAsync(paths, system, setup, journal, Expect, Note);
            await File.WriteAllTextAsync(report + ".ready", ""); await Task.Delay(4000);
            using var others = new Bystanders(); await others.ReadyAsync(); Expect("programHoldsWinFsp", others.Holding);
            var cleanup = Stopwatch.StartNew();
            var errors = await coordinator.CleanupAsync([journal]); result["cleanupSeconds"] = Math.Round(cleanup.Elapsed.TotalSeconds, 1);
            foreach (var error in errors) Note("LEFT: " + error);
            Expect("cleanupComplete", errors.Count == 0);
            Expect("explorerUntouched", others.ExplorerUntouched); Expect("otherProgramUntouched", others.ProgramUntouched);
            Expect("lateFileSent", Directory.Exists(Cloud) && Directory.EnumerateFiles(Path.Combine(Cloud, "vault")).Count() == 3);
            Expect("driverGone", !WinFsp.Present); Expect("thumbnailsBack", ExplorerThumbnails.Shown); Expect("recentForgotten", !Recent().Any());
            if (Directory.Exists(Cloud)) Directory.Delete(Cloud, true);
            Expect("recordsForgotten", AppTraces.ForgetRecords(root, store) && !Directory.Exists(root));
        }
        catch (Exception ex) { failures++; Note("FAILED: " + ex.GetType().Name + " " + ex.Message); }
        result["log"] = log; result["failures"] = failures;
        await File.WriteAllTextAsync(report, result.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return failures == 0 ? 0 : 1;
    }

    /// <summary>Only CloudVault and its drive, for a closer look at them: the same guard, the same stand-in for Google Drive.</summary>
    public static async Task<int> RunDriveAsync(string report)
    {
        var paths = CloudVaultPaths.Current;
        if (WinFsp.Present || Directory.Exists(paths.InstallFolder) || Directory.Exists(paths.Profile) || File.Exists(paths.RcloneConfig) || File.Exists(paths.Rclone)) { Console.WriteLine("REFUSED: this PC has one of the programs already."); return 2; }
        int failures = 0; var clock = Stopwatch.StartNew(); var lines = new List<string>();
        void Note(string text) { lines.Add($"{clock.Elapsed.TotalSeconds:0.0} {text}"); File.WriteAllLines(report, lines); }
        void Expect(string name, bool value) { if (!value) failures++; Note((value ? "ok " : "NOT AS EXPECTED ") + name); }
        var root = Path.Combine(Path.GetTempPath(), "pcbang-drive-probe"); string downloads = Path.Combine(root, "Downloads"); Directory.CreateDirectory(downloads);
        var http = CloudVaultProbe.Http(); var system = new CloudVaultSystem(paths); var journal = new SessionJournal();
        var setup = new CloudVaultSetup(paths, system, new OfficialDownloads(http), new GoogleDriveSignIn(http)) { HiddenListLimit = TimeSpan.FromSeconds(1), DriveLimit = TimeSpan.FromSeconds(1) };
        try
        {
            string last = ""; void Progress(string text) { if (!text.Contains('%') && text != last) Note(last = text); }
            await setup.PrepareAsync(journal, CloudVaultProbe.MadeUpConnection(), downloads, null, Progress, Note, () => { }, CancellationToken.None);
            await TryDriveAsync(paths, system, setup, journal, Expect, Note);
            var log = Path.Combine(paths.Profile, "logs", "app.log"); if (File.Exists(log)) File.Copy(log, report + ".app.log", true);
            using var others = new Bystanders(); await others.ReadyAsync(); Expect("programHoldsWinFsp", others.Holding);
            foreach (var error in await setup.CleanupAsync(journal, downloads, Note, () => { })) { failures++; Note("LEFT: " + error); }
            Expect("explorerUntouched", others.ExplorerUntouched); Expect("otherProgramUntouched", others.ProgramUntouched);
            Expect("lateFileSent", Directory.Exists(Cloud) && Directory.EnumerateFiles(Path.Combine(Cloud, "vault")).Count() == 3);
            Expect("driverGone", !WinFsp.Present); Expect("thumbnailsBack", ExplorerThumbnails.Shown); Expect("recentForgotten", !Recent().Any());
        }
        catch (Exception ex) { failures++; Note("FAILED: " + ex); }
        Note("failures " + failures); return failures;
    }

    /// <summary>
    /// Stands in for the PC room's own programs: Explorer as it is, and a window of another program that holds WinFsp's file, as
    /// games and management programs do. All of them have to be the same processes after the cleanup.
    /// </summary>
    private sealed class Bystanders : IDisposable
    {
        private readonly Process holder; private readonly List<(int Id, DateTime Started)> explorer = Explorers();
        private static List<(int, DateTime)> Explorers() => Process.GetProcessesByName("explorer").Select(p => { using (p) return (p.Id, p.StartTime); }).OrderBy(p => p.Id).ToList();
        public Bystanders()
        {
            string dll = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), "WinFsp", "bin", "winfsp-x64.dll");
            string script = "Add-Type -AssemblyName System.Windows.Forms; Add-Type -Name N -Namespace L -MemberDefinition '[DllImport(\"kernel32.dll\",CharSet=CharSet.Unicode)] public static extern IntPtr LoadLibraryW(string p);'; " +
                $"if ([L.N]::LoadLibraryW('{dll}') -eq [IntPtr]::Zero) {{ exit 3 }}; $f = New-Object Windows.Forms.Form; $f.Text = 'pcbang program'; [Windows.Forms.Application]::Run($f)";
            var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true };
            foreach (var part in new[] { "-NoProfile", "-ExecutionPolicy", "Bypass", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)) }) info.ArgumentList.Add(part);
            holder = Process.Start(info)!;
        }
        public bool Holding { get { holder.Refresh(); try { return !holder.HasExited && holder.Modules.Cast<ProcessModule>().Any(m => m.ModuleName.StartsWith("winfsp", StringComparison.OrdinalIgnoreCase)); } catch (System.ComponentModel.Win32Exception) { return false; } } }
        public async Task ReadyAsync() { for (int i = 0; i < 240 && !Holding; i++) await Task.Delay(250); await Task.Delay(1000); }
        public bool ExplorerUntouched => explorer.Count > 0 && Explorers().SequenceEqual(explorer);
        public bool ProgramUntouched => !holder.HasExited;
        public void Dispose() { if (!holder.HasExited) holder.Kill(); holder.Dispose(); }
    }

    private static readonly string Cloud = Path.Combine(Path.GetTempPath(), "pcbang-probe-cloud");
    private static IEnumerable<string> Recent() => Directory.EnumerateFiles(Environment.GetFolderPath(Environment.SpecialFolder.Recent), "drive note*.lnk");

    /// <summary>The made-up sign-in reaches no Google Drive. A folder of this PC stands in for it, so that the driver, the letter and CloudVault are the real ones.</summary>
    private static async Task TryDriveAsync(CloudVaultPaths paths, CloudVaultSystem system, CloudVaultSetup setup, SessionJournal journal, Action<string, bool> expect, Action<string> note)
    {
        expect("driverInstalled", WinFsp.Present); expect("thumbnailsOff", !ExplorerThumbnails.Shown);
        await system.StopAsync(); Directory.CreateDirectory(Path.Combine(Cloud, "vault"));
        var vault = CloudVaultProbe.MadeUpConnection().Vault;
        await File.WriteAllTextAsync(paths.RcloneConfig, $"[gdrive]\ntype = alias\nremote = {Cloud}\n\n[gcrypt]\n" + string.Join("\n", vault.Select(p => p.Key + " = " + p.Value)) + "\n");
        system.StartWithoutPreviews();
        string drive = journal.CloudVault!.Drive!; var clock = Stopwatch.StartNew();
        while (!system.DriveReady(drive) && clock.Elapsed.TotalSeconds < 60) await Task.Delay(250);
        note($"{drive} ready={system.DriveReady(drive)} after {clock.Elapsed.TotalSeconds:0.0}s"); expect("driveConnected", system.DriveReady(drive));
        if (!system.DriveReady(drive)) return;
        string file = drive + "\\drive note.txt"; await File.WriteAllTextAsync(file, "synthetic");
        using (var opened = Process.Start(new ProcessStartInfo(file) { UseShellExecute = true })) { await Task.Delay(4000); expect("fileOpens", opened is { HasExited: false }); opened?.Kill(); }
        expect("recentNoted", Recent().Any());
        string picture = drive + "\\picture note.png";
        await File.WriteAllBytesAsync(picture, Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mNkYPhfDwAChwGA60e6kgAAAABJRU5ErkJggg=="));
        note("types without a program: " + string.Join(" ", Viewers.Missing()) + ", entered: " + journal.CloudVault.AddedViewers);
        if (journal.CloudVault.AddedViewers)
        {
            using (Process.Start(new ProcessStartInfo(picture) { UseShellExecute = true })) { }
            static bool Shown() => Process.GetProcessesByName("brave").Any(p => { using (p) return p.MainWindowTitle.Contains("picture note.png"); });
            clock.Restart(); while (!Shown() && clock.Elapsed.TotalSeconds < 15) await Task.Delay(300);
            expect("pictureOpensInBrave", Shown());
        }
        clock.Restart(); while (setup.WaitingFiles() > 0 && clock.Elapsed.TotalSeconds < 40) await Task.Delay(500);
        expect("fileSent", setup.WaitingFiles() == 0 && Directory.EnumerateFiles(Path.Combine(Cloud, "vault")).Count() == 2);
        // This one is still on its way when the cleanup begins.
        await File.WriteAllBytesAsync(drive + "\\drive note 2.bin", new byte[3_000_000]); expect("fileWaits", setup.WaitingFiles() == 1);
    }
}
