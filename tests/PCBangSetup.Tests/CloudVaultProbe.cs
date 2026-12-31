using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using PCBangSetup.App.Services;
using PCBangSetup.Core;

/// <summary>
/// The CloudVault step for real on an empty PC (Windows Sandbox): official downloads, silent installation, start, previews,
/// removal. The connection is made up and Google's answer to it is simulated. Refuses to run where CloudVault or rclone is.
/// </summary>
static class CloudVaultProbe
{
    /// <summary>Google's yes, and optionally a CloudVault that is not released yet (PCBANG_PROBE_INSTALLER): everything else is the real network.</summary>
    internal sealed class ProbeNetwork : DelegatingHandler
    {
        private readonly string? installer = Environment.GetEnvironmentVariable("PCBANG_PROBE_INSTALLER");
        public ProbeNetwork() : base(new HttpClientHandler()) { }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            HttpResponseMessage Answer(HttpContent content) => new(HttpStatusCode.OK) { RequestMessage = request, Content = content };
            var url = request.RequestUri!;
            if (url.Host == "oauth2.googleapis.com") return Task.FromResult(Answer(new StringContent("{\"access_token\":\"synthetic\",\"expires_in\":3599}")));
            const string repository = "JaeHeonLEE-0829/CloudVault";
            if (installer != null && url.AbsoluteUri == $"https://api.github.com/repos/{repository}/releases/latest")
            {
                using var file = File.OpenRead(installer); string name = Path.GetFileName(installer).Replace(' ', '.');
                var asset = new JsonObject { ["name"] = name, ["browser_download_url"] = $"https://github.com/{repository}/releases/download/probe/{name}", ["digest"] = "sha256:" + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(file)).ToLowerInvariant() };
                return Task.FromResult(Answer(new StringContent(new JsonObject { ["assets"] = new JsonArray(asset) }.ToJsonString())));
            }
            if (installer != null && url.AbsoluteUri.StartsWith($"https://github.com/{repository}/releases/download/probe/")) return Task.FromResult(Answer(new StreamContent(File.OpenRead(installer))));
            return base.SendAsync(request, token);
        }
    }

    internal static HttpClient Http()
    {
        var http = new HttpClient(new ProbeNetwork()) { Timeout = TimeSpan.FromMinutes(10) }; http.DefaultRequestHeaders.UserAgent.ParseAdd("PCBangSetup/1.0");
        return http;
    }

    internal static CloudVaultConnection MadeUpConnection() => new()
    {
        RecoveryKitSaved = true,
        Drive = new() { ["type"] = "drive", ["client_id"] = "123456789012-abcdefghijklmnopqrstuvwxyz012345.apps.googleusercontent.com", ["client_secret"] = "synthetic-client-secret-000", ["scope"] = "drive",
            ["token"] = "{\"access_token\":\"synthetic\",\"token_type\":\"Bearer\",\"refresh_token\":\"synthetic\",\"expiry\":\"2099-01-01T00:00:00Z\"}" },
        // rclone's obscured form of a made-up word; no vault has it.
        Vault = new() { ["type"] = "crypt", ["remote"] = "gdrive:vault", ["password"] = "AAAAAAAAAAAAAAAAAAAAABjj2_9sxJ0uXG8" }
    };

    public static async Task<int> RunAsync(string report)
    {
        var paths = CloudVaultPaths.Current;
        if (Directory.Exists(paths.InstallFolder) || Directory.Exists(paths.Profile) || File.Exists(paths.RcloneConfig) || File.Exists(paths.Rclone))
        { Console.WriteLine("REFUSED: this PC has a CloudVault or rclone of its own."); return 2; }
        var result = new JsonObject(); var log = new JsonArray(); int failures = 0;
        void Note(string text) { log.Add(text); Console.WriteLine(text); }
        void Expect(string name, bool value) { result[name] = value; if (!value) failures++; }
        var root = Path.Combine(paths.Local, "PCBangSetup"); var store = new JournalStore(Path.Combine(root, "Sessions"), WindowsSecurity.JournalKey(root));
        var journal = new SessionJournal(); store.Save(journal);
        var http = Http();
        var system = new CloudVaultSystem(paths); var setup = new CloudVaultSetup(paths, system, new OfficialDownloads(http), new GoogleDriveSignIn(http));
        var connection = MadeUpConnection();
        // The command lines of the main processes: Electron's own children have --type.
        static string[] MainInstances()
        {
            var info = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, RedirectStandardOutput = true, CreateNoWindow = true };
            foreach (var arg in new[] { "-NoProfile", "-Command", "Get-CimInstance Win32_Process -Filter \"Name='CloudVault.exe'\" | Where-Object { $_.CommandLine -notlike '*--type=*' } | ForEach-Object { '' + $_.ProcessId + ' ' + $_.CommandLine }" }) info.ArgumentList.Add(arg);
            using var process = Process.Start(info)!; string text = process.StandardOutput.ReadToEnd(); process.WaitForExit();
            return text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        }
        string last = "";
        Task Prepare() => setup.PrepareAsync(journal, connection, Path.Combine(store.SessionPath(journal), "Downloads"), null,
            m => { if (!m.Contains('%') && m != last) Note(last = m); }, Note, () => store.Save(journal), CancellationToken.None);
        try
        {
            var clock = Stopwatch.StartNew(); await Prepare(); result["firstSetupSeconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1);
            result["version"] = system.InstalledVersion()?.ToString();
            Expect("installed", File.Exists(paths.Executable)); Expect("running", system.IsRunning()); Expect("previewsOff", setup.PreviewsOff());
            for (int i = 0; i < 60 && Process.GetProcessesByName("rclone").Length == 0; i++) await Task.Delay(500);
            Expect("stillRunning", system.IsRunning()); Expect("stillOff", setup.PreviewsOff());
            Expect("rcloneStarted", Process.GetProcessesByName("rclone").Length > 0);
            // Somebody switches everything on; the next check has to switch it off while CloudVault runs.
            await system.StopAsync();
            var settings = JsonNode.Parse(File.ReadAllText(paths.Settings))!; settings["ui"]!["thumbnails"] = true; settings["ui"]!["folderPreviews"] = true; settings["ui"]!["preview"] = "large"; File.WriteAllText(paths.Settings, settings.ToJsonString());
            using (ProcessTools.Start(paths.Executable)) { }
            await Task.Delay(12000);
            Expect("switchedOnAgain", system.IsRunning() && !setup.PreviewsOff());
            clock.Restart(); await Prepare(); result["switchOffSeconds"] = Math.Round(clock.Elapsed.TotalSeconds, 2);
            Expect("offWhileRunning", system.IsRunning() && setup.PreviewsOff());
            await Task.Delay(5000); var instances = MainInstances(); result["instances"] = new JsonArray(instances.Select(i => (JsonNode)i).ToArray()); Expect("oneInstance", instances.Length == 1);
            await File.WriteAllTextAsync(report + ".ready", "");
            await Task.Delay(6000); // For the screenshot.
            clock.Restart(); var errors = await setup.CleanupAsync(journal, Path.Combine(store.SessionPath(journal), "Downloads"), Note, () => store.Save(journal)); result["cleanupSeconds"] = Math.Round(clock.Elapsed.TotalSeconds, 1);
            foreach (var error in errors) Note("LEFT: " + error);
            Expect("cleanupComplete", errors.Count == 0 && !system.IsRunning());
            foreach (var (name, path) in new[] { ("install", paths.InstallFolder), ("profile", paths.Profile), ("rcloneConfig", Path.GetDirectoryName(paths.RcloneConfig)!), ("rclone", paths.Rclone), ("cache", paths.Cache),
                ("shell", Path.Combine(paths.Local, "CloudVault")), ("updater", Path.Combine(paths.Local, "cloudvault-updater")),
                ("desktopLink", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "CloudVault.lnk")), ("startMenuLink", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Programs), "CloudVault.lnk")) })
            {
                Expect("gone:" + name, !Directory.Exists(path) && !File.Exists(path));
                if (Directory.Exists(path)) foreach (var entry in Directory.EnumerateFileSystemEntries(path, "*", SearchOption.AllDirectories)) Note("LEFT: " + entry);
            }
            using var verb = Registry.CurrentUser.OpenSubKey(@"Software\Classes\AllFilesystemObjects\shell\CloudVault.Upload"); Expect("gone:explorerVerb", verb == null);
            using var run = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Run"); Expect("gone:autostart", run?.GetValueNames().Any(n => n.Contains("cloudvault", StringComparison.OrdinalIgnoreCase)) != true);
            using var uninstall = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall");
            Expect("gone:uninstallEntry", uninstall?.GetSubKeyNames().Any(n => { using var key = uninstall.OpenSubKey(n); return (key?.GetValue("DisplayName") as string)?.StartsWith("CloudVault") == true; }) != true);
        }
        catch (Exception ex) { failures++; Note("FAILED: " + ex.GetType().Name + " " + ex.Message); }
        result["log"] = log; result["failures"] = failures;
        await File.WriteAllTextAsync(report, result.ToJsonString(new JsonSerializerOptions { WriteIndented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping }));
        return failures == 0 ? 0 : 1;
    }
}
