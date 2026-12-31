using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

/// <summary>
/// Installs CloudVault, connects it to the user's own Google client and vault, and keeps every preview off: written before
/// its first start, and switched off at once in one that was there before. What it adds is noted in the journal first, so
/// that a cleanup removes that and nothing else.
/// </summary>
public sealed class CloudVaultSetup(CloudVaultPaths paths, CloudVaultSystem system, OfficialDownloads downloads, GoogleDriveSignIn signIn)
{
    /// <summary>The first version that shares its hidden list between PCs and shows no name of the vault before it has it.</summary>
    public static readonly Version MinimumVersion = new(13, 33, 0);
    public string InstallFolder => paths.InstallFolder;
    public TimeSpan SignInLimit { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan StartLimit { get; init; } = TimeSpan.FromSeconds(40);
    public TimeSpan HiddenListLimit { get; init; } = TimeSpan.FromSeconds(20);

    public async Task PrepareAsync(SessionJournal journal, CloudVaultConnection wanted, string downloadFolder, Func<string, CancellationToken, Task>? openInBrowser,
        Action<string> progress, Action<string> log, Action checkpoint, CancellationToken token)
    {
        try { wanted.Validate(); } catch (InvalidDataException ex) { throw new SetupException(ex.Message); }
        var mine = journal.CloudVault ??= new(); checkpoint();
        var present = Present(wanted);
        bool foreignConfig = File.Exists(paths.RcloneConfig) && !mine.OwnsRcloneConfig, foreignProfile = Directory.Exists(paths.Profile) && !mine.OwnsProfile;
        if (foreignConfig && present?.SameVault(wanted) != true)
            throw new SetupException("이 PC에 다른 rclone 연결이 이미 있어 바꾸지 않았습니다. 기존 CloudVault·rclone 설정을 그대로 두었습니다.");
        if (foreignProfile && !SameNames(wanted))
            throw new SetupException("이 PC에 다른 CloudVault 설정이 이미 있어 바꾸지 않았습니다. 기존 설정을 그대로 두었습니다.");

        progress("CloudVault의 Google 연결을 확인하고 있습니다.");
        var connection = await SignedInAsync(present?.SameVault(wanted) == true ? present : wanted, wanted, foreignConfig, openInBrowser, progress, log, token);

        await InstallAsync(mine, downloadFolder, progress, log, checkpoint, token);

        // From here on the sign-in is on this PC, until the cleanup.
        if (!foreignConfig && (present == null || !CloudVaultConnection.Same(present, connection)))
        {
            if (system.IsRunning())
            {
                if (!mine.OwnsInstallation) throw new UserActionRequiredException("실행 중인 CloudVault를 트레이에서 종료한 뒤 ‘다시 확인’을 눌러 주세요. 연결은 종료된 상태에서만 넣습니다.");
                await system.StopAsync();
            }
            if (!Directory.Exists(paths.Cache)) mine.OwnsCache = true;
            mine.OwnsRcloneConfig = true; checkpoint();
            WriteAtomic(paths.Roaming, "rclone\\rclone.conf", connection.ToConfig());
        }
        if (!foreignProfile)
        {
            mine.OwnsProfile = true; checkpoint();
            if (!system.IsRunning()) WriteSettings(connection);
        }
        else if (!PreviewsOff() && mine.Previews == null && ReadSettings() is { } before)
        {
            var ui = before["ui"] as JsonObject;
            mine.Previews = new(Value<string>(ui, "preview"), Flag(ui, "folderPreviews"), Flag(ui, "thumbnails")); checkpoint();
        }

        progress("CloudVault를 미리보기가 모두 꺼진 상태로 켜고 있습니다.");
        system.StartWithoutPreviews();
        var until = DateTime.UtcNow + StartLimit;
        while (!system.IsRunning() || !PreviewsOff())
        {
            if (DateTime.UtcNow > until)
                throw new SetupException(system.IsRunning() ? "CloudVault의 미리보기를 끄지 못했습니다. CloudVault의 설정 > 보관함에서 ‘썸네일 보기’를 직접 꺼 주세요."
                    : "CloudVault가 켜지지 않았습니다. 매장 실행 정책을 확인해 주세요.");
            await Task.Delay(200, token);
        }
        log("CloudVault를 켰습니다. 썸네일·폴더 안 미리보기·마우스 미리보기가 모두 꺼진 것을 확인했습니다.");

        // Not a reason to stop: until the list is here CloudVault itself shows nothing of the vault.
        progress("CloudVault가 숨긴 목록을 받고 있습니다.");
        until = DateTime.UtcNow + HiddenListLimit;
        while (!HiddenListTaken() && DateTime.UtcNow < until) await Task.Delay(200, token);
        log(HiddenListTaken() ? "숨긴 목록을 받았습니다. 집에서 숨긴 파일은 이 PC에서도 보이지 않습니다."
            : "숨긴 목록을 아직 받지 못했습니다. 받을 때까지 CloudVault가 보관함의 파일 이름을 보여 주지 않습니다.");
    }

    /// <summary>The connection with a Google sign-in that works: the one on this PC, the vault's, or a new one the user grants in the dedicated Brave.</summary>
    private async Task<CloudVaultConnection> SignedInAsync(CloudVaultConnection first, CloudVaultConnection wanted, bool foreign, Func<string, CancellationToken, Task>? openInBrowser,
        Action<string> progress, Action<string> log, CancellationToken token)
    {
        var state = await signIn.CheckAsync(first, token);
        if (state == DriveSignInState.Expired && first.RefreshToken != wanted.RefreshToken && !foreign) { first = wanted; state = await signIn.CheckAsync(first, token); }
        switch (state)
        {
            case DriveSignInState.Valid: log("CloudVault의 Google 로그인과 클라이언트 ID가 유효합니다."); return first;
            case DriveSignInState.ClientRejected: throw new SetupException("Google이 CloudVault의 클라이언트 ID를 거부했습니다. 집 PC의 CloudVault에서 연결을 확인하고 다시 가져와 주세요.");
            case DriveSignInState.Unknown: throw new SetupException("CloudVault의 Google 로그인 상태를 확인하지 못했습니다. 인터넷 연결을 확인하고 다시 시도해 주세요.");
        }
        if (foreign) throw new SetupException("이 PC의 CloudVault 로그인이 만료되었습니다. CloudVault의 ‘연결 설정’에서 다시 로그인해 주세요.");
        if (openInBrowser == null) throw new SetupException("CloudVault의 Google 로그인이 만료되어 다시 승인해야 합니다. Brave 준비 후 다시 시도해 주세요.");
        progress("Google 로그인이 만료되었습니다. 전용 Brave에 열린 Google 화면에서 계정을 고르고 접근을 허용해 주세요.");
        var renewed = await signIn.SignInAsync(first, openInBrowser, SignInLimit, token);
        log("CloudVault에 새로 로그인했습니다. 보관함에는 이전 로그인이 남아 있으니 집 PC에서 CloudVault에 다시 로그인한 뒤 연결을 새로 가져오면 다음부터 이 화면이 나오지 않습니다.");
        return renewed;
    }

    private async Task InstallAsync(CloudVaultChanges mine, string downloadFolder, Action<string> progress, Action<string> log, Action checkpoint, CancellationToken token)
    {
        var version = system.InstalledVersion();
        bool install = version == null || version < MinimumVersion, rclone = !system.HasRclone();
        if (install && version != null && system.IsRunning())
            throw new UserActionRequiredException("실행 중인 CloudVault가 썸네일을 끌 수 없는 이전 버전입니다. 트레이에서 종료한 뒤 ‘다시 확인’을 누르면 새 버전으로 바꿉니다.");
        if (!install && !rclone) return;
        // Side by side: the wait is as long as the larger file.
        var archive = rclone ? downloads.RcloneAsync(downloadFolder, install ? _ => { } : progress, token) : null;
        var installer = install ? downloads.CloudVaultAsync(downloadFolder, progress, token) : null;
        await Task.WhenAll(new Task?[] { archive, installer }.OfType<Task>());
        token.ThrowIfCancellationRequested();
        if (archive != null)
        {
            mine.OwnsRclone = true; checkpoint();
            ExtractRclone(await archive);
        }
        if (installer == null) return;
        progress("CloudVault를 설치하고 있습니다.");
        if (version == null) { mine.OwnsInstallation = true; checkpoint(); }
        await system.InstallAsync(await installer);
        if (system.InstalledVersion() is not { } now || now < MinimumVersion) throw new SetupException("CloudVault 설치를 확인하지 못했습니다. 매장 설치 권한 또는 보안 정책을 확인해 주세요.");
        log($"CloudVault {now.Major}.{now.Minor}을 현재 Windows 사용자 범위에 설치했습니다.");
    }

    private void ExtractRclone(string archive)
    {
        var target = PathSafety.Child(paths.Local, Path.GetRelativePath(paths.Local, paths.Rclone));
        Directory.CreateDirectory(Path.GetDirectoryName(target)!);
        using var zip = ZipFile.OpenRead(archive);
        var files = zip.Entries.Where(e => e.Name.Equals("rclone.exe", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (files.Length != 1 || files[0].Length > 300L * 1024 * 1024) throw new SetupException("rclone 배포 파일의 내용이 예상과 다릅니다.");
        var part = target + ".part";
        try { files[0].ExtractToFile(part, true); File.Move(part, target, true); }
        finally { if (File.Exists(part)) File.Delete(part); }
    }

    private CloudVaultConnection? Present(CloudVaultConnection names) =>
        File.Exists(paths.RcloneConfig) ? CloudVaultConnection.FromConfig(CloudVaultConnection.ReadSmall(paths.RcloneConfig), names) : null;

    private bool SameNames(CloudVaultConnection wanted)
    {
        var settings = ReadSettings();
        return (Value<string>(settings, "driveRemote") ?? "gdrive") == wanted.DriveRemote && (Value<string>(settings, "vaultRemote") ?? "gcrypt") == wanted.VaultRemote &&
            (Value<string>(settings, "vaultFolder") ?? "vault") == wanted.VaultFolder;
    }

    private void WriteSettings(CloudVaultConnection connection)
    {
        var settings = ReadSettings() ?? new JsonObject();
        settings["driveRemote"] = connection.DriveRemote; settings["vaultRemote"] = connection.VaultRemote; settings["vaultFolder"] = connection.VaultFolder;
        settings["recoveryKitSaved"] = connection.RecoveryKitSaved;
        settings["autoUpdate"] = false; // The session is short, and an update would restart the app in the middle of it.
        if (settings["ui"] is not JsonObject ui) settings["ui"] = ui = new JsonObject();
        ui["thumbnails"] = false; ui["folderPreviews"] = false; ui["preview"] = "off";
        WriteAtomic(paths.Roaming, "cloudvault\\settings.json", settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    public bool PreviewsOff() => ReadSettings()?["ui"] is JsonObject ui && Flag(ui, "thumbnails") == false && Flag(ui, "folderPreviews") == false && Value<string>(ui, "preview") == "off";

    public bool HiddenListTaken() => Flag(ReadJson(paths.HiddenSync), "synced") == true;

    private JsonObject? ReadSettings() => ReadJson(paths.Settings);

    private static JsonObject? ReadJson(string file)
    {
        // CloudVault may be replacing the file at this moment: no answer then, and the caller looks again.
        try { return File.Exists(file) ? JsonNode.Parse(CloudVaultConnection.ReadSmall(file)) as JsonObject : null; }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException or InvalidDataException) { return null; }
    }

    private static T? Value<T>(JsonObject? from, string name) where T : class => from?[name] is JsonValue value && value.TryGetValue(out T? found) ? found : null;
    private static bool? Flag(JsonObject? from, string name) => from?[name] is JsonValue value && value.TryGetValue(out bool found) ? found : null;

    private static void WriteAtomic(string root, string relative, string text)
    {
        var path = PathSafety.Child(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var part = path + ".pcbang.tmp";
        try { File.WriteAllText(part, text, new UTF8Encoding(false)); File.Move(part, path, true); }
        finally { if (File.Exists(part)) File.Delete(part); }
    }

    /// <summary>Removes what this session added and puts a changed preview choice back. Says what is left; the rest can be tried again.</summary>
    public async Task<List<string>> CleanupAsync(SessionJournal journal, Action<string> log, Action checkpoint)
    {
        var errors = new List<string>();
        if (journal.CloudVault is not { } mine) return errors;
        if (mine.OwnsInstallation || mine.OwnsProfile || mine.OwnsRcloneConfig || mine.OwnsRclone)
            try { await system.StopAsync(); }
            catch (Exception ex) { errors.Add("CloudVault 종료: " + SetupCoordinator.SafeMessage(ex)); return errors; }

        async Task Remove(bool owned, string what, Func<Task> remove, Action done)
        {
            if (!owned) return;
            try { await remove(); done(); checkpoint(); }
            catch (Exception ex) { errors.Add(what + ": " + SetupCoordinator.SafeMessage(ex)); }
        }
        // The sign-in goes first, whatever happens to the rest.
        await Remove(mine.OwnsRcloneConfig, "CloudVault 로그인 정보 삭제", () => { DeleteConfig(); return Task.CompletedTask; }, () => mine.OwnsRcloneConfig = false);
        await Remove(mine.OwnsProfile, "CloudVault 설정 삭제", () => PathSafety.DeleteTreeAsync(paths.Roaming, "cloudvault"), () => mine.OwnsProfile = false);
        await Remove(mine.OwnsCache, "CloudVault 임시 파일 삭제", () => PathSafety.DeleteTreeAsync(paths.Local, "rclone"), () => mine.OwnsCache = false);
        await Remove(mine.OwnsInstallation, "CloudVault 제거", async () =>
        {
            if (File.Exists(paths.Uninstaller)) await system.UninstallAsync();
            await PathSafety.DeleteTreeAsync(paths.Local, "Programs\\CloudVault");
            RemoveIfEmpty(Path.Combine(paths.Local, "Programs"));
            await PathSafety.DeleteTreeAsync(paths.Local, "cloudvault-updater");
            ProgramTraces.ForgetSearchIcon(paths.Local, "local_cloudvault");
            // The Explorer menu's file, which Explorer may still have open; nothing of the user's is in it.
            try { PathSafety.DeleteTree(paths.Local, "CloudVault"); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log("탐색기가 쓰고 있는 CloudVault 메뉴 파일 하나가 남았습니다: " + Path.Combine(paths.Local, "CloudVault")); }
        }, () => mine.OwnsInstallation = false);
        await Remove(mine.OwnsRclone, "rclone 제거", () =>
        {
            var file = PathSafety.Child(paths.Local, Path.GetRelativePath(paths.Local, paths.Rclone));
            if (File.Exists(file)) File.Delete(file);
            RemoveIfEmpty(Path.GetDirectoryName(file)!); RemoveIfEmpty(Path.GetDirectoryName(Path.GetDirectoryName(file)!)!);
            return Task.CompletedTask;
        }, () => mine.OwnsRclone = false);
        if (mine.Previews is { } before)
        {
            if (system.IsRunning()) log("CloudVault가 켜져 있어 미리보기는 꺼진 상태로 두었습니다. CloudVault의 설정 > 보관함에서 다시 켤 수 있습니다.");
            else if (ReadSettings() is { } settings && settings["ui"] is JsonObject ui)
            {
                void Put(string name, JsonNode? value) { if (value == null) ui.Remove(name); else ui[name] = value; }
                Put("preview", before.Preview); Put("folderPreviews", before.FolderPreviews); Put("thumbnails", before.Thumbnails);
                try { File.WriteAllText(paths.Settings, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }), new UTF8Encoding(false)); }
                catch (Exception ex) { errors.Add("CloudVault 미리보기 설정 복구: " + SetupCoordinator.SafeMessage(ex)); return errors; }
            }
            mine.Previews = null; checkpoint();
        }
        return errors;
    }

    private void DeleteConfig()
    {
        var folder = PathSafety.Child(paths.Roaming, "rclone");
        if (!Directory.Exists(folder)) return;
        // rclone saves through files named rclone.conf<digits> and rclone.conf.old<digits>; one it could not finish holds the sign-in too.
        foreach (var file in Directory.EnumerateFiles(folder, "rclone.conf*").Where(f => Regex.IsMatch(Path.GetFileName(f), @"^rclone\.conf(\.old)?\d*(\.pcbang\.tmp)?$", RegexOptions.IgnoreCase)).ToArray())
            File.Delete(file);
        RemoveIfEmpty(folder);
    }

    private static void RemoveIfEmpty(string folder)
    {
        try { if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
