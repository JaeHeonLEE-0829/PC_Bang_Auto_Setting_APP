using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Win32;
using PCBangSetup.App.Services;
using PCBangSetup.Core;

/// <summary>The CloudVault step in temporary folders, with made-up connections and answers. Nothing here reaches the CloudVault of this PC.</summary>
static class CloudVaultTests
{
    private static void Check(bool value, [System.Runtime.CompilerServices.CallerLineNumber] int line = 0) { if (!value) throw new Exception("CloudVault assertion failed at line " + line); }
    private static void Check(bool value, string what) { if (!value) throw new Exception("Assertion failed: " + what); }
    private static T Throws<T>(Action action) where T : Exception { try { action(); } catch (T ex) { return ex; } throw new Exception("Expected " + typeof(T).Name); }
    private static async Task<T> ThrowsAsync<T>(Func<Task> action) where T : Exception { try { await action(); } catch (T ex) { return ex; } throw new Exception("Expected " + typeof(T).Name); }

    private const string ClientId = "123456789012-abcdefghijklmnopqrstuvwxyz012345.apps.googleusercontent.com", Secret = "synthetic-client-secret-000", Refresh = "synthetic-refresh-token=1";
    private static string Token(string refresh) => "{\"access_token\":\"synthetic-access\",\"token_type\":\"Bearer\",\"refresh_token\":\"" + refresh + "\",\"expiry\":\"2026-01-01T00:00:00Z\"}";
    private static CloudVaultConnection Connection() => new()
    {
        RecoveryKitSaved = true,
        Drive = new() { ["type"] = "drive", ["client_id"] = ClientId, ["client_secret"] = Secret, ["scope"] = "drive", ["token"] = Token(Refresh) },
        Vault = new() { ["type"] = "crypt", ["remote"] = "gdrive:vault", ["password"] = "synthetic-obscured-1", ["password2"] = "synthetic-obscured-2", ["filename_encryption"] = "standard" }
    };

    private const string ViewerKey = @"Software\PCBangSetup.Tests.Viewers";
    private sealed class FakeSystem(CloudVaultPaths paths) : CloudVaultSystem(paths)
    {
        public Version? Version; public bool Running, RclonePresent, IgnoresSwitch, FailsUninstall, NoHiddenList;
        public bool WinFsp = true, RefusesWinFsp, NoDrive; public bool Thumbnails = true; public string? Letter = "X:"; public bool? ThumbnailsAtStart;
        public override bool HasWinFsp() => WinFsp;
        public override Task InstallWinFspAsync(string installer)
        { Calls.Add("driver"); Check(File.Exists(installer)); if (RefusesWinFsp) throw new SetupException("synthetic refusal"); WinFsp = true; return Task.CompletedTask; }
        public override Task UninstallWinFspAsync() { Calls.Add("remove driver"); if (RefusesWinFsp) throw new SetupException("synthetic refusal"); WinFsp = false; return Task.CompletedTask; }
        public override void ForgetNotifications() => Calls.Add("notifications");
        public override string? FreeDrive() => Letter;
        public override bool DriveReady(string drive) => Running && !NoDrive && WinFsp && JsonNode.Parse(File.ReadAllText(Paths.Settings))!["autoMount"]?.GetValue<bool>() == true;
        public override bool ExplorerThumbnailsShown { get => Thumbnails; set => Thumbnails = value; }
        public List<string> WithoutProgram { get; } = [];
        public override List<string> TypesWithoutProgram() => WithoutProgram;
        public override Viewers Viewers { get; } = new(ViewerKey + @"\Classes", ViewerKey + @"\Windows");
        public override DriveTraces Traces => new(Path.Combine(Paths.Roaming, "Recent"), @"Software\PCBangSetup.Tests\none");
        public List<string> Calls { get; } = [];
        public string? SettingsAtStart, ConfigAtStart;
        public override Version? InstalledVersion() => Version;
        public override bool HasRclone() => RclonePresent || File.Exists(Paths.Rclone);
        private CloudVaultPaths Paths { get; } = paths;
        public override Task InstallAsync(string installer)
        {
            Calls.Add("install"); Check(File.Exists(installer)); Version = new(13, 33, 0);
            Directory.CreateDirectory(Paths.InstallFolder); File.WriteAllText(Paths.Executable, "app"); File.WriteAllText(Paths.Uninstaller, "uninstaller");
            return Task.CompletedTask;
        }
        public override Task UninstallAsync()
        {
            Calls.Add("uninstall"); if (FailsUninstall) throw new IOException("busy");
            File.Delete(Paths.Executable); Version = null; return Task.CompletedTask;
        }
        public override void StartWithoutPreviews()
        {
            Calls.Add("start"); Running = true; ThumbnailsAtStart = Thumbnails;
            SettingsAtStart = File.Exists(Paths.Settings) ? File.ReadAllText(Paths.Settings) : null;
            ConfigAtStart = File.Exists(Paths.RcloneConfig) ? File.ReadAllText(Paths.RcloneConfig) : null;
            if (IgnoresSwitch) return;
            // What the real one does with --previews-off.
            Directory.CreateDirectory(Paths.Profile);
            var settings = SettingsAtStart == null ? new JsonObject() : JsonNode.Parse(SettingsAtStart)!.AsObject();
            var ui = settings["ui"] as JsonObject ?? new JsonObject(); ui["thumbnails"] = false; ui["folderPreviews"] = false; ui["preview"] = "off";
            if (settings["ui"] == null) settings["ui"] = ui;
            File.WriteAllText(Paths.Settings, settings.ToJsonString());
            if (!NoHiddenList) File.WriteAllText(Paths.HiddenSync, "{\"version\":1,\"synced\":true,\"shown\":[]}");
        }
        public override bool IsRunning() => Running;
        public override Task StopAsync() { Calls.Add("stop"); Running = false; return Task.CompletedTask; }
    }

    /// <summary>GitHub's and Google's answers.</summary>
    private sealed class Net
    {
        public string TokenAnswer = "{\"access_token\":\"synthetic-access\",\"expires_in\":3599}";
        public Func<string, string>? Token; public bool WrongDigest, NoDigest, ForeignUrl;
        public List<string> Urls { get; } = []; public List<string> Forms { get; } = [];
        public HttpClient Client() => new(new FakeHttpHandler(Answer));
        private static byte[] Zip()
        {
            using var memory = new MemoryStream();
            using (var zip = new ZipArchive(memory, ZipArchiveMode.Create, true))
            { using var entry = zip.CreateEntry("rclone-v1.0.0-windows-amd64/rclone.exe").Open(); entry.Write("synthetic rclone"u8); }
            return memory.ToArray();
        }
        private static readonly byte[] Archive = Zip(), Installer = Encoding.UTF8.GetBytes("synthetic installer");
        private HttpResponseMessage Answer(HttpRequestMessage request)
        {
            string url = request.RequestUri!.ToString(); lock (Urls) Urls.Add(url);
            HttpContent content;
            if (url == "https://oauth2.googleapis.com/token")
            {
                string form = request.Content!.ReadAsStringAsync().GetAwaiter().GetResult(); lock (Forms) Forms.Add(form);
                content = new StringContent(Token?.Invoke(form) ?? TokenAnswer);
            }
            else if (url.StartsWith("https://api.github.com/"))
            {
                bool rclone = url.Contains("rclone/rclone"), driver = url.Contains("winfsp/winfsp"); byte[] bytes = rclone ? Archive : Installer;
                string name = rclone ? "rclone-v1.0.0-windows-amd64.zip" : driver ? "winfsp-1.0.1.msi" : "CloudVault.Setup.13.33.0.exe", repository = rclone ? "rclone/rclone" : driver ? "winfsp/winfsp" : "JaeHeonLEE-0829/CloudVault";
                string hash = WrongDigest ? new string('0', 64) : Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();
                var asset = new JsonObject { ["name"] = name, ["browser_download_url"] = (ForeignUrl ? "https://attacker.example.test/" : $"https://github.com/{repository}/releases/download/v1/") + name };
                if (!NoDigest) asset["digest"] = "sha256:" + hash;
                content = new StringContent(new JsonObject { ["assets"] = new JsonArray(new JsonObject { ["name"] = "notes.txt", ["browser_download_url"] = "x" }, asset) }.ToJsonString());
            }
            else content = new ByteArrayContent(url.EndsWith(".zip") ? Archive : Installer);
            return new HttpResponseMessage(HttpStatusCode.OK) { RequestMessage = request, Content = content };
        }
    }

    private sealed class Bench
    {
        public CloudVaultPaths Paths; public FakeSystem System; public Net Net = new(); public CloudVaultSetup Setup; public SessionJournal Journal = new();
        public List<string> Log { get; } = []; public int Checkpoints; public Func<string, CancellationToken, Task>? Open; public string Area;
        public Bench(string area, int port = 0)
        {
            Area = area; Paths = new(Path.Combine(area, "Local"), Path.Combine(area, "Roaming")); Directory.CreateDirectory(Paths.Local); Directory.CreateDirectory(Paths.Roaming);
            System = new(Paths); var http = Net.Client();
            Setup = new(Paths, System, new OfficialDownloads(http), new GoogleDriveSignIn(http, port)) { StartLimit = TimeSpan.FromMilliseconds(600), HiddenListLimit = TimeSpan.FromMilliseconds(400), DriveLimit = TimeSpan.FromMilliseconds(400), SendLimit = TimeSpan.FromMilliseconds(700), SignInLimit = TimeSpan.FromSeconds(5) };
        }
        public Task<string?> Prepare(CloudVaultConnection? connection = null) => Setup.PrepareAsync(Journal, connection ?? Connection(), Path.Combine(Area, "Downloads"), Open, Log.Add, Log.Add, () => Checkpoints++, CancellationToken.None);
        public Task<List<string>> Clean() => Setup.CleanupAsync(Journal, Path.Combine(Area, "Downloads"), Log.Add, () => Checkpoints++);
        public JsonObject Settings() => JsonNode.Parse(File.ReadAllText(Paths.Settings))!.AsObject();
        public void ForeignProfile(string json) { Directory.CreateDirectory(Paths.Profile); File.WriteAllText(Paths.Settings, json); }
        public void ForeignConfig(string text) { Directory.CreateDirectory(Path.GetDirectoryName(Paths.RcloneConfig)!); File.WriteAllText(Paths.RcloneConfig, text); }
    }
    private static bool AllOff(string? settings) => settings != null && JsonNode.Parse(settings)!["ui"] is JsonObject ui &&
        !ui["thumbnails"]!.GetValue<bool>() && !ui["folderPreviews"]!.GetValue<bool>() && ui["preview"]!.GetValue<string>() == "off";
    private static int FreePort() { using var probe = new TcpListener(IPAddress.Loopback, 0); probe.Start(); return ((IPEndPoint)probe.LocalEndpoint).Port; }

    public static void Register(Action<string, Action> test, Action<string, Func<Task>> asyncTest, Func<string> area, Func<string, JournalStore> store)
    {
        asyncTest("The hidden list is waited for, and a missing one is said instead of failing the setup", async () =>
        {
            var b = new Bench(area()); await b.Prepare();
            Check(b.Setup.HiddenListTaken() && b.Log.Any(l => l.StartsWith("숨긴 목록을 받았습니다")));
            var late = new Bench(area()); late.System.NoHiddenList = true; await late.Prepare();
            Check(!late.Setup.HiddenListTaken() && late.Setup.PreviewsOff() && late.Log.Any(l => l.StartsWith("숨긴 목록을 아직 받지 못했습니다")));
            foreach (var text in new[] { "", "{", "[]", "{\"synced\":false}", "{\"synced\":\"true\"}" })
            { File.WriteAllText(late.Paths.HiddenSync, text); Check(!late.Setup.HiddenListTaken()); }
        });
        asyncTest("The vault becomes a drive: the driver first, thumbnails off before the start, all of it undone later", async () =>
        {
            var b = new Bench(area()); b.System.WinFsp = false; b.System.Letter = "W:";
            Check(await b.Prepare() == "W:" && b.System.Calls.SequenceEqual(["install", "driver", "start"]) && b.System.ThumbnailsAtStart == false);
            var settings = JsonNode.Parse(b.System.SettingsAtStart!)!; Check(settings["autoMount"]!.GetValue<bool>() && settings["mountPoint"]!.GetValue<string>() == "W:");
            Check(b.Journal.CloudVault is { OwnsWinFsp: true, Drive: "W:", HidExplorerThumbnails: true });
            b.System.Letter = "V:"; Check(await b.Prepare() == "W:" && b.System.Calls.Count(c => c == "driver") == 1); // A second run keeps the letter.
            Check((await b.Clean()).Count == 0 && b.System.Thumbnails && !b.System.WinFsp && b.System.Calls.Last() == "remove driver");
            Check(b.Journal.CloudVault is { OwnsWinFsp: false, Drive: null, HidExplorerThumbnails: false });
        });
        asyncTest("A driver, a letter and an Explorer setting of the PC's own stay as they are", async () =>
        {
            var b = new Bench(area()); b.System.Thumbnails = false; Check(await b.Prepare() == "X:");
            Check(b.Journal.CloudVault is { OwnsWinFsp: false, HidExplorerThumbnails: false } && (await b.Clean()).Count == 0);
            Check(b.System.WinFsp && !b.System.Thumbnails && !b.System.Calls.Contains("remove driver"));
            var full = new Bench(area()); full.System.Letter = null; Check(await full.Prepare() == null && !full.Settings()["autoMount"]!.GetValue<bool>() && full.System.Thumbnails);
        });
        asyncTest("Without the driver CloudVault is still set up, and a drive that does not come is said", async () =>
        {
            var b = new Bench(area()); b.System.WinFsp = false; b.System.RefusesWinFsp = true;
            Check(await b.Prepare() == null && b.System.Running && b.Setup.PreviewsOff() && b.System.Thumbnails && !b.Settings()["autoMount"]!.GetValue<bool>());
            Check(b.Journal.CloudVault is { OwnsWinFsp: false, Drive: null } && b.Log.Any(l => l.Contains("synthetic refusal")) && (await b.Clean()).Count == 0);
            // Allowed at the second try: CloudVault is started anew, because it connects its drive when it starts.
            var again = new Bench(area()); again.System.WinFsp = false; again.System.RefusesWinFsp = true; await again.Prepare(); again.System.RefusesWinFsp = false; again.System.Calls.Clear();
            Check(await again.Prepare() == "X:" && again.System.Calls.SequenceEqual(["driver", "stop", "start"]));
            again.System.RefusesWinFsp = true; Check((await again.Clean()).Single().Contains("WinFsp") && again.Journal.CloudVault!.OwnsWinFsp && !Directory.Exists(again.Paths.InstallFolder));
            again.System.RefusesWinFsp = false; Check((await again.Clean()).Count == 0 && !again.System.WinFsp);
            var slow = new Bench(area()); slow.System.NoDrive = true; Check(await slow.Prepare() == null && slow.Log.Any(l => l.Contains("‘연결’")) && slow.Journal.CloudVault!.Drive == "X:");
        });
        asyncTest("Files on the drive that were not sent yet hold the cleanup once", async () =>
        {
            var b = new Bench(area()); await b.Prepare(); string notes = Path.Combine(b.Paths.Cache, "vfsMeta", "gcrypt"), note = Path.Combine(notes, "a.txt");
            Directory.CreateDirectory(notes); File.WriteAllText(note, "{\"Dirty\":true}"); File.WriteAllText(Path.Combine(notes, "b.txt"), "{\"Dirty\":false}");
            Check(b.Setup.WaitingFiles() == 1); using (File.Open(Path.Combine(notes, "b.txt"), FileMode.Open, FileAccess.Read, FileShare.None)) Check(b.Setup.WaitingFiles() == 2);
            Check((await b.Clean()).Single().Contains("파일 1개") && b.System.Running && File.Exists(b.Paths.RcloneConfig) && File.Exists(note) && b.Journal.CloudVault!.Drive == "X:");
            Check((await b.Clean()).Count == 0 && !Directory.Exists(b.Paths.Cache));
            var sent = new Bench(area()); await sent.Prepare(); notes = Path.Combine(sent.Paths.Cache, "vfsMeta"); Directory.CreateDirectory(notes); note = Path.Combine(notes, "a.txt"); File.WriteAllText(note, "{\"Dirty\":true}");
            _ = Task.Delay(200).ContinueWith(_ => File.WriteAllText(note, "{\"Dirty\":false}")); Check((await sent.Clean()).Count == 0);
        });
        test("Only recent files of the vault's drive are forgotten, and a menu from before is put back", () =>
        {
            const string key = @"Software\PCBangSetup.Tests\RecentDocs"; var folder = area(); string recent = Path.Combine(folder, "Recent"), menus = Path.Combine(recent, "AutomaticDestinations"), backup = Path.Combine(folder, "backup");
            byte[] Wide(string text) => Encoding.Unicode.GetBytes(text); void Put(string path, byte[] bytes, int minutes) { File.WriteAllBytes(path, bytes); File.SetCreationTimeUtc(path, DateTime.UtcNow.AddMinutes(minutes)); File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddMinutes(minutes)); }
            Directory.CreateDirectory(menus); var since = DateTime.UtcNow.AddMinutes(-5); var traces = new DriveTraces(recent, key);
            string shared = Path.Combine(menus, "a.automaticDestinations-ms"), fresh = Path.Combine(menus, "b.automaticDestinations-ms"), other = Path.Combine(menus, "c.automaticDestinations-ms");
            Put(shared, Wide(@"C:\Games\x.txt"), -60); traces.Keep(backup);
            Put(shared, Wide(@"C:\Games\x.txt X:\비밀\film.mp4"), 0); File.SetCreationTimeUtc(shared, DateTime.UtcNow.AddMinutes(-60)); Put(fresh, [1, .. Wide(@"X:\film.mp4")], 0); Put(other, Wide(@"D:\film.mp4"), 0);
            string mine = Path.Combine(recent, "film.mp4.lnk"), ansi = Path.Combine(recent, "note.lnk"), theirs = Path.Combine(recent, "report.lnk"), old = Path.Combine(recent, "old.lnk");
            Put(mine, Wide(@"X:\비밀\film.mp4"), 0); Put(ansi, Encoding.Latin1.GetBytes(@"X:\note.txt"), 0); Put(theirs, Wide(@"D:\report.txt"), 0); Put(old, Wide(@"X:\their-own.txt"), -60);
            try
            {
                using (var documents = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(key)) using (var kind = documents.CreateSubKey(".mp4"))
                {
                    documents.SetValue("0", Wide("report.txt\0report.lnk\0")); documents.SetValue("7", Wide("film.mp4\0film.mp4.lnk\0")); documents.SetValue("MRUListEx", new byte[] { 7, 0, 0, 0, 0, 0, 0, 0, 255, 255, 255, 255 });
                    kind.SetValue("0", Wide("film.mp4\0film.mp4.lnk\0")); kind.SetValue("MRUListEx", new byte[] { 0, 0, 0, 0, 255, 255, 255, 255 });
                }
                traces.Forget("X:", backup, since);
                Check(!File.Exists(mine) && !File.Exists(ansi) && File.Exists(theirs) && File.Exists(old));
                Check(File.ReadAllBytes(shared).SequenceEqual(Wide(@"C:\Games\x.txt")) && !File.Exists(fresh) && File.Exists(other));
                using var after = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(key)!; using var films = after.OpenSubKey(".mp4")!;
                Check(after.GetValueNames().Order().SequenceEqual(["0", "MRUListEx"]) && ((byte[])after.GetValue("MRUListEx")!).SequenceEqual(new byte[] { 0, 0, 0, 0, 255, 255, 255, 255 }));
                Check(films.GetValueNames().SequenceEqual(["MRUListEx"]) && ((byte[])films.GetValue("MRUListEx")!).SequenceEqual(new byte[] { 255, 255, 255, 255 }));
            }
            finally { Microsoft.Win32.Registry.CurrentUser.DeleteSubKeyTree(@"Software\PCBangSetup.Tests", false); }
        });
        test("CloudVault connection is imported with its own remote names and written back unchanged", () =>
        {
            var folder = area(); string settings = Path.Combine(folder, "settings.json"), config = Path.Combine(folder, "rclone.conf");
            var original = Connection() with { DriveRemote = "mydrive", VaultRemote = "myvault", VaultFolder = "보관/함" };
            original = original with { Vault = new(original.Vault) { ["remote"] = "mydrive:보관/함" } };
            File.WriteAllText(settings, "{\"driveRemote\":\"mydrive\",\"vaultRemote\":\"myvault\",\"vaultFolder\":\"보관/함\",\"recoveryKitSaved\":true,\"ui\":{}}");
            File.WriteAllText(config, "# comment\r\n[other]\r\ntype = mega\r\npass = private-other\r\n\r\n" + original.ToConfig().Replace("\n", "\r\n"));
            var taken = CloudVaultConnection.Import(settings, config);
            Check(CloudVaultConnection.Same(taken, original) && taken.RefreshToken == Refresh && taken.RecoveryKitSaved);
            Check(!taken.ToConfig().Contains("private-other") && CloudVaultConnection.Same(CloudVaultConnection.FromConfig(taken.ToConfig(), taken with { Drive = [], Vault = [] }), taken));
        });
        test("CloudVault import explains a missing, locked or unfinished connection", () =>
        {
            var folder = area(); string settings = Path.Combine(folder, "settings.json"), config = Path.Combine(folder, "rclone.conf");
            Throws<InvalidDataException>(() => CloudVaultConnection.Import(settings, config));
            File.WriteAllText(config, "# Encrypted rclone configuration File\n\nRCLONE_ENCRYPT_V0:\nAAAA"); Check(Throws<InvalidDataException>(() => CloudVaultConnection.Import(settings, config)).Message.Contains("암호로 잠겨"));
            File.WriteAllText(config, "[gdrive]\ntype = drive\n"); Throws<InvalidDataException>(() => CloudVaultConnection.Import(settings, config));
            var shared = Connection(); shared.Drive.Remove("client_id"); File.WriteAllText(config, Raw(shared)); Check(Throws<InvalidDataException>(() => CloudVaultConnection.Import(settings, config)).Message.Contains("클라이언트 ID"));
            var loggedOut = Connection(); loggedOut.Drive.Remove("token"); File.WriteAllText(config, loggedOut.ToConfig()); Check(Throws<InvalidDataException>(() => CloudVaultConnection.Import(settings, config)).Message.Contains("로그인"));
            static string Raw(CloudVaultConnection c) => "[gdrive]\n" + string.Join("\n", c.Drive.Select(p => p.Key + " = " + p.Value)) + "\n[gcrypt]\n" + string.Join("\n", c.Vault.Select(p => p.Key + " = " + p.Value));
        });
        test("CloudVault connection cannot smuggle lines or sections into rclone.conf", () =>
        {
            foreach (var bad in new[] { "x\ny", "x\r[evil]", "x\0" })
                Throws<InvalidDataException>(() => (Connection() with { Drive = new(Connection().Drive) { ["scope"] = bad } }).ToConfig());
            Throws<InvalidDataException>(() => (Connection() with { DriveRemote = "a]\n[b" }).ToConfig());
            Throws<InvalidDataException>(() => (Connection() with { Drive = new(Connection().Drive) { ["bad key"] = "x" } }).ToConfig());
            Throws<InvalidDataException>(() => (Connection() with { Drive = null! }).Validate());
            Throws<InvalidDataException>(() => (Connection() with { Vault = new(Connection().Vault) { ["remote"] = "elsewhere:vault" } }).Validate());
        });
        test("CloudVault connection travels only inside the encrypted vault and older vaults still open", () =>
        {
            var service = new VaultService(); var data = new VaultData { Name = "test", CloudVault = Connection() };
            var bytes = service.Encrypt(data, "synthetic-master-password"); string raw = Encoding.UTF8.GetString(bytes);
            Check(!raw.Contains(ClientId) && !raw.Contains(Secret) && !raw.Contains(Refresh) && !raw.Contains("synthetic-obscured"));
            Check(CloudVaultConnection.Same(service.Decrypt(bytes, "synthetic-master-password").CloudVault, data.CloudVault));
            Check(service.Decrypt(service.Encrypt(new VaultData { Name = "old" }, "synthetic-master-password"), "synthetic-master-password").CloudVault == null);
            Check(!data.CloudVault!.ToString().Contains(Secret) && !data.ToString().Contains(Refresh) && data.CloudVault.MaskedClientId == "123456…2345");
            Check(!JsonSerializer.Serialize(data.CloudVault).Contains("MaskedClientId"));
            Throws<InvalidDataException>(() => service.Encrypt(data with { CloudVault = Connection() with { VaultFolder = "" } }, "synthetic-master-password"));
        });
        asyncTest("A fresh PC gets CloudVault with every preview off before its first start", async () =>
        {
            var b = new Bench(area()); await b.Prepare();
            Check(b.System.Calls.SequenceEqual(["install", "start"]));
            Check(AllOff(b.System.SettingsAtStart) && b.System.ConfigAtStart == Connection().ToConfig());
            var settings = b.Settings(); Check(!settings["autoUpdate"]!.GetValue<bool>() && settings["recoveryKitSaved"]!.GetValue<bool>() && settings["vaultRemote"]!.GetValue<string>() == "gcrypt");
            Check(File.ReadAllText(b.Paths.Rclone) == "synthetic rclone" && !File.Exists(b.Paths.Rclone + ".part"));
            Check(b.Journal.CloudVault is { OwnsInstallation: true, OwnsProfile: true, OwnsRcloneConfig: true, OwnsRclone: true, OwnsCache: true, Previews: null });
            string journal = JsonSerializer.Serialize(b.Journal), log = string.Join("\n", b.Log);
            foreach (var secret in new[] { ClientId, Secret, Refresh, "synthetic-access", "synthetic-obscured" }) Check(!journal.Contains(secret) && !log.Contains(secret) && !b.Net.Urls.Any(u => u.Contains(secret)));
        });
        asyncTest("CloudVault cleanup removes exactly what the session added", async () =>
        {
            var b = new Bench(area());
            string other = Path.Combine(b.Paths.Local, "Microsoft", "WinGet", "Packages", "keep.txt"), app = Path.Combine(b.Paths.Local, "Programs", "Other", "keep.txt"), roaming = Path.Combine(b.Paths.Roaming, "rclone", "notes.txt");
            foreach (var file in new[] { other, app, roaming }) { Directory.CreateDirectory(Path.GetDirectoryName(file)!); File.WriteAllText(file, "keep"); }
            await b.Prepare();
            Directory.CreateDirectory(Path.Combine(b.Paths.Cache, "vfs")); File.WriteAllText(Path.Combine(b.Paths.Cache, "vfs", "seen.jpg"), "x");
            File.WriteAllText(b.Paths.RcloneConfig + "123456789", "half-saved sign-in"); File.WriteAllText(b.Paths.RcloneConfig + ".old987", "half-saved sign-in"); File.WriteAllText(b.Paths.RcloneConfig + ".mine", "keep");
            Directory.CreateDirectory(Path.Combine(b.Paths.Local, "cloudvault-updater"));
            Check((await b.Clean()).Count == 0);
            Check(!Directory.Exists(b.Paths.InstallFolder) && !Directory.Exists(b.Paths.Profile) && !Directory.Exists(b.Paths.Cache) && !File.Exists(b.Paths.Rclone) && !Directory.Exists(Path.Combine(b.Paths.Local, "cloudvault-updater")));
            Check(Directory.GetFiles(Path.Combine(b.Paths.Roaming, "rclone")).Select(Path.GetFileName).Order().SequenceEqual(["notes.txt", "rclone.conf.mine"]));
            Check(File.Exists(other) && File.Exists(app) && !Directory.Exists(Path.Combine(b.Paths.Local, "Microsoft", "WinGet", "Links")));
            Check(b.System.Calls.SequenceEqual(["install", "start", "stop", "uninstall", "notifications"]) && b.Journal.CloudVault is { OwnsInstallation: false, OwnsProfile: false, OwnsRcloneConfig: false, OwnsRclone: false, OwnsCache: false });
            b.System.Calls.Clear(); Check((await b.Clean()).Count == 0 && b.System.Calls.Count == 0);
        });
        asyncTest("A failed CloudVault removal keeps its record and still deletes the sign-in", async () =>
        {
            var b = new Bench(area()); await b.Prepare(); b.System.FailsUninstall = true;
            Check((await b.Clean()).Count == 1 && b.Journal.CloudVault is { OwnsInstallation: true, OwnsProfile: false, OwnsRcloneConfig: false } && !File.Exists(b.Paths.RcloneConfig));
            b.System.FailsUninstall = false; Check((await b.Clean()).Count == 0 && !Directory.Exists(b.Paths.InstallFolder));
        });
        asyncTest("Another rclone or CloudVault setup on the PC is never overwritten", async () =>
        {
            var b = new Bench(area()); b.ForeignConfig("[work]\ntype = s3\n");
            await ThrowsAsync<SetupException>(() => b.Prepare());
            Check(File.ReadAllText(b.Paths.RcloneConfig) == "[work]\ntype = s3\n" && b.System.Calls.Count == 0 && b.Net.Urls.Count == 0);
            Check((await b.Clean()).Count == 0 && File.Exists(b.Paths.RcloneConfig));
            var c = new Bench(area()); c.ForeignProfile("{\"vaultRemote\":\"theirs\"}");
            await ThrowsAsync<SetupException>(() => c.Prepare());
            Check(File.ReadAllText(c.Paths.Settings) == "{\"vaultRemote\":\"theirs\"}" && !File.Exists(c.Paths.RcloneConfig));
        });
        asyncTest("A CloudVault that was there has its previews switched off while it runs and gets them back", async () =>
        {
            var b = new Bench(area()); b.System.Version = new(13, 33, 0); b.System.Running = true; b.System.RclonePresent = true;
            b.ForeignConfig(Connection().ToConfig()); b.ForeignProfile("{\"driveRemote\":\"gdrive\",\"mine\":7,\"ui\":{\"preview\":\"normal\",\"previewPx\":512,\"folderPreviews\":true}}");
            await b.Prepare();
            Check(b.System.Calls.SequenceEqual(["start"]) && AllOff(File.ReadAllText(b.Paths.Settings)) && File.ReadAllText(b.Paths.RcloneConfig) == Connection().ToConfig());
            Check(b.Journal.CloudVault is { OwnsInstallation: false, OwnsProfile: false, OwnsRcloneConfig: false, OwnsRclone: false, OwnsCache: false, Previews: { Preview: "normal", FolderPreviews: true, Thumbnails: null } });
            await b.Prepare(); Check(b.Journal.CloudVault!.Previews!.Preview == "normal"); // A second run does not take the off state for the user's.
            b.System.Running = false; Check((await b.Clean()).Count == 0);
            var ui = b.Settings()["ui"]!.AsObject(); Check(ui["preview"]!.GetValue<string>() == "normal" && ui["folderPreviews"]!.GetValue<bool>() && !ui.ContainsKey("thumbnails") && ui["previewPx"]!.GetValue<int>() == 512 && b.Settings()["mine"]!.GetValue<int>() == 7);
            Check(!b.System.Calls.Contains("stop") && !b.System.Calls.Contains("uninstall") && File.Exists(b.Paths.RcloneConfig));
        });
        asyncTest("An older CloudVault is updated when closed and never ended when running", async () =>
        {
            var b = new Bench(area()); b.System.Version = new(13, 31, 0); b.System.Running = true; b.System.RclonePresent = true; b.ForeignConfig(Connection().ToConfig());
            await ThrowsAsync<UserActionRequiredException>(() => b.Prepare()); Check(b.System.Calls.Count == 0);
            b.System.Running = false; await b.Prepare();
            Check(b.System.Calls.SequenceEqual(["install", "start"]) && !b.Journal.CloudVault!.OwnsInstallation);
        });
        asyncTest("Previews that stay on are reported and not taken for done", async () =>
        {
            var b = new Bench(area()); b.System.Version = new(13, 33, 0); b.System.RclonePresent = true; b.System.IgnoresSwitch = true;
            b.ForeignConfig(Connection().ToConfig()); b.ForeignProfile("{\"ui\":{\"preview\":\"large\"}}");
            Check((await ThrowsAsync<SetupException>(() => b.Prepare())).Message.Contains("미리보기"));
        });
        asyncTest("Setting up again keeps the newer sign-in on the PC and repairs switched-on previews", async () =>
        {
            var b = new Bench(area()); await b.Prepare();
            string refreshed = Connection().WithToken(Token(Refresh).Replace("synthetic-access", "newer-access")).ToConfig(); File.WriteAllText(b.Paths.RcloneConfig, refreshed);
            var settings = b.Settings(); settings["ui"]!["thumbnails"] = true; settings["ui"]!["preview"] = "large"; File.WriteAllText(b.Paths.Settings, settings.ToJsonString());
            await b.Prepare();
            Check(File.ReadAllText(b.Paths.RcloneConfig) == refreshed && AllOff(File.ReadAllText(b.Paths.Settings)) && !b.System.Calls.Contains("stop") && b.System.Calls.Count(c => c == "install") == 1);
            var changed = Connection(); changed.Vault["password"] = "synthetic-obscured-3"; b.System.Calls.Clear(); await b.Prepare(changed);
            Check(b.System.Calls.SequenceEqual(["stop", "start"]) && File.ReadAllText(b.Paths.RcloneConfig) == changed.ToConfig());
        });
        asyncTest("CloudVault downloads need GitHub's own address and a matching SHA-256", async () =>
        {
            foreach (var spoil in new Action<Net>[] { n => n.WrongDigest = true, n => n.NoDigest = true, n => n.ForeignUrl = true })
            {
                var b = new Bench(area()); spoil(b.Net); await ThrowsAsync<SetupException>(() => b.Prepare());
                Check(b.System.Calls.Count == 0 && !File.Exists(b.Paths.Rclone) && !File.Exists(b.Paths.RcloneConfig) && !b.Net.Urls.Any(u => u.Contains("attacker")));
            }
            var again = new Bench(area()); var downloads = new OfficialDownloads(again.Net.Client()); string folder = Path.Combine(again.Area, "Downloads");
            await downloads.CloudVaultAsync(folder, _ => { }, CancellationToken.None); await downloads.CloudVaultAsync(folder, _ => { }, CancellationToken.None);
            Check(again.Net.Urls.Count(u => u.EndsWith(".exe")) == 1);
        });
        asyncTest("The state of a CloudVault sign-in is read without guessing", async () =>
        {
            foreach (var (answer, expected) in new[] { ("{\"access_token\":\"a\"}", DriveSignInState.Valid), ("{\"error\":\"invalid_grant\"}", DriveSignInState.Expired),
                ("{\"error\":\"invalid_client\"}", DriveSignInState.ClientRejected), ("{\"error\":\"backend_error\"}", DriveSignInState.Unknown), ("<html>", DriveSignInState.Unknown), ("[]", DriveSignInState.Unknown) })
            {
                var net = new Net { TokenAnswer = answer }; Check(await new GoogleDriveSignIn(net.Client()).CheckAsync(Connection(), CancellationToken.None) == expected);
                Check(net.Forms.Single().Contains("grant_type=refresh_token") && net.Urls.Single() == "https://oauth2.googleapis.com/token");
            }
            foreach (var answer in new[] { "{\"error\":\"invalid_client\"}", "{\"error\":\"backend_error\"}" })
            { var b = new Bench(area()); b.Net.TokenAnswer = answer; await ThrowsAsync<SetupException>(() => b.Prepare()); Check(!File.Exists(b.Paths.RcloneConfig) && b.System.Calls.Count == 0); }
        });
        asyncTest("Files without a program open in the dedicated Brave until the cleanup, and the PC's own programs stay", async () =>
        {
            Registry.CurrentUser.DeleteSubKeyTree(ViewerKey, false);
            try
            {
                string? Of(string key, string? value = null) { using var opened = Registry.CurrentUser.OpenSubKey(ViewerKey + "\\" + key); return opened?.GetValue(value) as string; }
                var b = new Bench(area()); b.Journal.BraveExecutable = @"C:\Session\Brave\brave.exe"; b.System.WithoutProgram.AddRange([".jpg", ".png"]);
                using (var png = Registry.CurrentUser.CreateSubKey(ViewerKey + @"\Classes\.png")) png.SetValue(null, "Someone.Else");
                using (var note = Registry.CurrentUser.CreateSubKey(ViewerKey + @"\Windows\Explorer\FileExts\.jpg\OpenWithProgids")) { note.SetValue("PCBangSetup.View", ""); note.SetValue("jpegfile", ""); }
                await b.Prepare();
                Check(b.Journal.CloudVault!.AddedViewers && Of(@"Classes\.jpg") == "PCBangSetup.View" && Of(@"Classes\.png") == "Someone.Else" && Of(@"Classes\.mp4") == null);
                string command = Of(@"Classes\PCBangSetup.View\shell\open\command")!;
                Check(command.StartsWith("\"C:\\Session\\Brave\\brave.exe\" \"--user-data-dir=") && command.Contains("Profile\"") && command.EndsWith(" --single-argument %1"), command);
                Check((await b.Clean()).Count == 0 && !b.Journal.CloudVault.AddedViewers);
                Check(Of(@"Classes\PCBangSetup.View\shell\open\command") == null && Of(@"Classes\.png") == "Someone.Else" && Of(@"Windows\Explorer\FileExts\.jpg\OpenWithProgids", "PCBangSetup.View") == null && Of(@"Windows\Explorer\FileExts\.jpg\OpenWithProgids", "jpegfile") == "");
                using (var classes = Registry.CurrentUser.OpenSubKey(ViewerKey + @"\Classes")) Check(classes!.GetSubKeyNames().SequenceEqual([".png"]));
                var none = new Bench(area()); none.Journal.BraveExecutable = "x"; await none.Prepare(); Check(!none.Journal.CloudVault!.AddedViewers);
            }
            finally { Registry.CurrentUser.DeleteSubKeyTree(ViewerKey, false); }
        });
        asyncTest("The phone notice goes to the user's own Naver address only, and its file is deleted again", async () =>
        {
            VaultData With(string naver, CloudVaultConnection? connection) => new() { Naver = new(naver, "synthetic"), CloudVault = connection };
            foreach (var (id, address) in new[] { ("Synthetic-id", "synthetic-id@naver.com"), ("synthetic_1@naver.com", "synthetic_1@naver.com"), ("01012345678", null), ("someone@example.test", null), ("", null) })
                Check(PhoneNotice.Address(With(id, Connection())) == address, id);
            Check(PhoneNotice.Address(With("synthetic-id", null)) == null && PhoneNotice.Address(null) == null);
            Check(!PhoneNotice.HasDrive(With("synthetic-id", null)) && PhoneNotice.NaverAddress(With("synthetic-id", null)) == "synthetic-id@naver.com" && PhoneNotice.Masked("synthetic-id@naver.com") == "sy****@naver.com");

            var asked = new List<string>(); bool refused = false;
            var client = new HttpClient(new FakeHttpHandler(request =>
            {
                string url = request.RequestUri!.AbsoluteUri, body = request.Content?.ReadAsStringAsync().GetAwaiter().GetResult() ?? "";
                if (url.StartsWith("https://oauth2.googleapis.com/")) return new(HttpStatusCode.OK) { Content = new StringContent("{\"access_token\":\"synthetic-access\"}") };
                Check(url.StartsWith("https://www.googleapis.com/drive/v3/files") && request.Headers.Authorization!.ToString() == "Bearer synthetic-access");
                asked.Add(request.Method + " " + request.RequestUri.AbsolutePath + " " + body);
                if (url.Contains("/permissions") && refused) return new(HttpStatusCode.Forbidden) { Content = new StringContent("{}") };
                return new(HttpStatusCode.OK) { Content = new StringContent(request.Method == HttpMethod.Get ? "{\"files\":[{\"id\":\"old1\"}]}" : request.Method == HttpMethod.Delete ? "" : "{\"id\":\"new1\"}") };
            }));
            var notice = new PhoneNotice(client, new GoogleDriveSignIn(client)); var vault = With("synthetic-id", Connection());
            Check(await notice.SendAsync(vault, "title", "text", CancellationToken.None) == null);
            Check(asked.Count == 4 && asked[0].StartsWith("GET /drive/v3/files ") && asked[1].StartsWith("DELETE /drive/v3/files/old1") && asked[2].Contains("pcbangNotice") &&
                asked[3].StartsWith("POST /drive/v3/files/new1/permissions") && asked[3].Contains("\"synthetic-id@naver.com\"") && asked[3].Contains("\"reader\""), string.Join("|", asked));
            asked.Clear(); await notice.RemoveAsync(vault, CancellationToken.None); Check(asked.Count == 2 && asked[1].StartsWith("DELETE"));
            refused = true; Check((await notice.SendAsync(vault, "title", "text", CancellationToken.None))!.Contains("403"));
            asked.Clear(); Check(await notice.SendAsync(With("01012345678", Connection()), "title", "text", CancellationToken.None) != null && asked.Count == 0);
        });
        asyncTest("An expired CloudVault sign-in is renewed through Google's page, answering only its own request", async () =>
        {
            int port = FreePort(); var b = new Bench(area(), port); string? challenge = null;
            b.Net.Token = form => form.Contains("grant_type=refresh_token") ? "{\"error\":\"invalid_grant\"}" : "{\"access_token\":\"new-access\",\"refresh_token\":\"new-refresh\",\"expires_in\":3599}";
            b.Open = async (url, token) =>
            {
                Check(url.StartsWith("https://accounts.google.com/o/oauth2/v2/auth?") && !url.Contains(Secret));
                var query = url[(url.IndexOf('?') + 1)..].Split('&').Select(p => p.Split('=', 2)).ToDictionary(p => p[0], p => Uri.UnescapeDataString(p[1]));
                Check(query["client_id"] == ClientId && query["access_type"] == "offline" && query["code_challenge_method"] == "S256" && query["redirect_uri"] == $"http://127.0.0.1:{port}/");
                challenge = query["code_challenge"];
                _ = Task.Run(async () =>
                {
                    using var http = new HttpClient();
                    using var silent = new TcpClient(); await silent.ConnectAsync(IPAddress.Loopback, port, token); silent.Close();
                    Check((await http.GetAsync($"http://127.0.0.1:{port}/?state=someone-else&code=forged", token)).StatusCode == HttpStatusCode.BadRequest);
                    Check((await http.GetAsync($"http://127.0.0.1:{port}/favicon.ico", token)).StatusCode == HttpStatusCode.BadRequest);
                    await http.GetAsync($"http://127.0.0.1:{port}/?state={Uri.EscapeDataString(query["state"])}&code=real%2Fcode&scope=x", token);
                }, token);
                await Task.CompletedTask;
            };
            await b.Prepare();
            string exchange = Uri.UnescapeDataString(b.Net.Forms.Single(f => f.Contains("authorization_code"))); Check(exchange.Contains("code=real/code") && !exchange.Contains("forged"));
            string verifier = exchange.Split('&').Single(p => p.StartsWith("code_verifier="))["code_verifier=".Length..];
            Check(Convert.ToBase64String(SHA256.HashData(Encoding.ASCII.GetBytes(verifier))).TrimEnd('=').Replace('+', '-').Replace('/', '_') == challenge);
            var written = CloudVaultConnection.FromConfig(File.ReadAllText(b.Paths.RcloneConfig), Connection())!; Check(written.RefreshToken == "new-refresh" && written.ClientId == ClientId);
            Check(!string.Join("\n", b.Log).Contains("new-refresh"));
        });
        asyncTest("A refused or unanswered CloudVault consent waits for the user and leaves no sign-in behind", async () =>
        {
            int port = FreePort(); var b = new Bench(area(), port); b.Net.TokenAnswer = "{\"error\":\"invalid_grant\"}";
            b.Open = (url, token) =>
            {
                string state = url.Split('&').Single(p => p.StartsWith("state="))["state=".Length..];
                _ = Task.Run(async () => { using var http = new HttpClient(); await http.GetAsync($"http://127.0.0.1:{port}/?error=access_denied&state={state}", token); }, token);
                return Task.CompletedTask;
            };
            await ThrowsAsync<UserActionRequiredException>(() => b.Prepare()); Check(!File.Exists(b.Paths.RcloneConfig) && b.System.Calls.Count == 0);
            b.Open = null; Check((await ThrowsAsync<SetupException>(() => b.Prepare())).Message.Contains("Brave"));
            var signIn = new GoogleDriveSignIn(b.Net.Client(), FreePort());
            await ThrowsAsync<UserActionRequiredException>(() => signIn.SignInAsync(Connection(), (_, _) => Task.CompletedTask, TimeSpan.FromMilliseconds(300), CancellationToken.None));
        });
        asyncTest("The CloudVault step does not need Brave, is skipped without a connection and follows vault changes", async () =>
        {
            var b = new Bench(area()); var journals = store(area());
            var engine = new SetupCoordinator(journals, (id, _, _, _) => id == "brave" ? throw new SetupException("no browser") : Task.CompletedTask, cloudVault: b.Setup);
            var data = new VaultData { Name = "test", AnyDeskAddress = "" };
            await engine.RunAsync(data, false, CancellationToken.None);
            Check(engine.Journal!.Steps["brave"] == StepState.Failed && engine.Journal.Steps["google"] == StepState.Failed && engine.Journal.Steps["cloudvault"] == StepState.Completed);
            engine.UpdateVault(data, data with { Name = "renamed" }); Check(engine.Journal.Steps["cloudvault"] == StepState.Completed);
            var connected = data with { CloudVault = Connection() };
            engine.UpdateVault(data, connected); Check(engine.Journal.Steps["cloudvault"] == StepState.Pending);
            engine.Journal.Steps["cloudvault"] = StepState.Completed; engine.UpdateVault(connected, connected with { CloudVault = Connection() }); Check(engine.Journal.Steps["cloudvault"] == StepState.Completed);
            var resumed = new SetupCoordinator(journals, cloudVault: b.Setup); resumed.ResumeSession(engine.Journal.Id); Check(resumed.Journal!.Steps["cloudvault"] == StepState.Pending);
        });
        asyncTest("Ending a session cleans CloudVault up before the session counts as cleaned", async () =>
        {
            var b = new Bench(area()); var journals = store(area()); journals.Save(b.Journal); await b.Prepare(); journals.Save(b.Journal);
            var engine = new SetupCoordinator(journals, cloudVault: b.Setup); b.System.FailsUninstall = true;
            Check((await engine.CleanupAsync([journals.Load(b.Journal.Id)])).Count > 0 && !journals.Load(b.Journal.Id).Cleaned && !File.Exists(b.Paths.RcloneConfig));
            b.System.FailsUninstall = false;
            Check((await engine.CleanupAsync([journals.Load(b.Journal.Id)])).Count == 0 && journals.Load(b.Journal.Id).Cleaned && !Directory.Exists(b.Paths.InstallFolder));
        });
    }
}
