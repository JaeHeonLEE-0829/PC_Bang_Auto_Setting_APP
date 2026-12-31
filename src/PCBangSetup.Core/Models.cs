using System.Text.Json.Serialization;

namespace PCBangSetup.Core;

public sealed record Credentials(string UserName = "", string Password = "")
{
    [JsonIgnore] public bool IsConfigured => !string.IsNullOrWhiteSpace(UserName) && Password.Length > 0;
    // Never allow a credential's generated record formatter to expose a password.
    public override string ToString() => "[계정 정보]";
}

public sealed record VaultData
{
    public string Name { get; init; } = "나의 피시방 세팅";
    public Credentials Naver { get; init; } = new();
    public Credentials Google { get; init; } = new();
    public string AnyDeskAddress { get; init; } = AnyDeskTarget.DefaultAddress;
    public string AnyDeskPassword { get; init; } = "";
    public bool AnyDeskRememberLogin { get; init; }
    public string AnyDeskSettingsRevision { get; init; } = "";
    /// <summary>The CloudVault connection taken from the user's own PC; null while none was taken.</summary>
    public CloudVaultConnection? CloudVault { get; init; }
    /// <summary>The user saw a notice of this app on the phone: the Naver app was told to announce it (see PhoneNotice).</summary>
    public bool PhoneReady { get; init; }
    public override string ToString() => "[잠금 해제된 보관함]";
}

public enum StepState { Pending, Running, WaitingForUser, Completed, Skipped, Failed, Cancelled, UserConfirmed }
public sealed record StepUpdate(string Id, StepState State, string Message);
public enum UserActionReason { Unspecified, AmbiguousScreen, Challenge, AutomationBlocked, UnsafeTarget }
public sealed class UserActionRequiredException(string message, bool loginInputPending = false, UserActionReason reason = UserActionReason.Unspecified) : Exception(message)
{
    public bool LoginInputPending { get; } = loginInputPending;
    public UserActionReason Reason { get; } = reason;
}
public sealed class SetupException(string message) : Exception(message);

public sealed record TrackedProcess(int Id, long StartedUtcTicks, string Executable);

public sealed class SessionJournal
{
    public int Version { get; set; } = 1;
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
    public bool Cleaned { get; set; }
    public string? BraveExecutable { get; set; }
    public bool OwnsBraveInstallation { get; set; }
    public string? BraveInstalledHash { get; set; }
    /// <summary>No Brave was on this PC, so what a running Brave writes to the registry is this session's.</summary>
    public bool OwnsBraveRegistry { get; set; }
    /// <summary>The icon on the desktop that opens the dedicated browser again.</summary>
    public string? BrowserShortcut { get; set; }
    /// <summary>What AnyDesk creates outside its settings folder and was not there before (see AnyDeskTraces).</summary>
    public List<string> AnyDeskAdded { get; set; } = [];
    public bool AnyDeskConfigWasAbsent { get; set; }
    public bool AnyDeskConfigRecorded { get; set; }
    public bool AnyDeskSnapshotTaken { get; set; }
    public List<TrackedProcess> Processes { get; set; } = [];
    public Dictionary<string, StepState> Steps { get; set; } = [];
    public Dictionary<string, string> StepMessages { get; set; } = [];
    public Dictionary<string, int> LoginPhases { get; set; } = [];
    public bool AnyDeskConnectionRequested { get; set; }
    public bool AnyDeskRememberLoginApplied { get; set; }
    public bool AnyDeskRememberLoginRequested { get; set; }
    public string AnyDeskSettingsRevision { get; set; } = "";
    public CloudVaultChanges? CloudVault { get; set; }
}

/// <summary>What this session added for CloudVault, written down before each change. Holds no account data.</summary>
public sealed class CloudVaultChanges
{
    public bool OwnsInstallation { get; set; }
    public bool OwnsProfile { get; set; }
    public bool OwnsRcloneConfig { get; set; }
    public bool OwnsRclone { get; set; }
    public bool OwnsCache { get; set; }
    public bool OwnsWinFsp { get; set; }
    /// <summary>The drive letter the vault was given on this PC, such as "X:".</summary>
    public string? Drive { get; set; }
    /// <summary>Explorer showed thumbnails before, and does again after the cleanup.</summary>
    public bool HidExplorerThumbnails { get; set; }
    /// <summary>Types without a program on this PC open in the dedicated browser until the cleanup.</summary>
    public bool AddedViewers { get; set; }
    /// <summary>The user was told once that files on the drive were not sent yet.</summary>
    public bool ToldOfWaitingFiles { get; set; }
    /// <summary>The preview settings as they were in a profile that is not ours; null while nothing was changed.</summary>
    public CloudVaultPreviewBackup? Previews { get; set; }
}

public sealed record CloudVaultPreviewBackup(string? Preview, bool? FolderPreviews, bool? Thumbnails);

public static class AnyDeskTarget
{
    public const string DefaultAddress = "1179436160";
    public static void ValidatePassword(string password)
    {
        if (password is null || password.Length > 4096 || password.Any(char.IsControl))
            throw new InvalidDataException("AnyDesk 접속 비밀번호는 줄바꿈 없이 4,096자 이내로 입력해 주세요.");
    }
    public static string Normalize(string address)
    {
        if (address is null || address.Any(char.IsControl)) throw new InvalidDataException("AnyDesk 주소에는 숫자와 공백만 입력해 주세요.");
        var compact = address.Replace(" ", "", StringComparison.Ordinal);
        if (compact.Length == 0) return "";
        if (compact.Length is < 6 or > 12 || compact.Any(c => c is < '0' or > '9'))
            throw new InvalidDataException("AnyDesk 주소는 6~12자리 숫자로 입력해 주세요. 비워두면 연결 요청을 건너뜁니다.");
        return compact;
    }
}

public static class SetupCatalog
{
    public const string DecibelId = "jhdflfacjalpcajleapijmclnbilnjlh";
    public const string ChzzkId = "allhnmkjihlbpgmlkckolpfbnmphbplh";
    public const string PipId = "hkgfoiooedgoejojocmhlaklaeopbecg";
    public static readonly IReadOnlyDictionary<string, string> Extensions = new Dictionary<string, string>
    {
        ["decibel"] = DecibelId, ["autochzzk"] = ChzzkId, ["pip"] = PipId
    };
    public static readonly (string Id, string Name, string Description)[] Steps =
    [
        ("brave", "Brave 브라우저", "설치된 Brave 확인 · 없으면 이번 세션 폴더에서 실행"),
        ("browserdefaults", "Google 기본 설정", "전용 Brave의 홈페이지 · 주소창 검색엔진 설정"),
        ("decibel", "데시벨 리미터", "브라우저 탭의 갑작스러운 큰 소리 제한"),
        ("autochzzk", "오토 치지직", "공식 Chrome 웹 스토어 확장 설치"),
        ("pip", "Picture-in-Picture · Google", "영상을 항상 위 작은 창으로 시청 · Alt+P"),
        ("naver", "치지직 로그인", "네이버 로그인 · 추가 인증 시 대기"),
        ("google", "YouTube 로그인", "Google 로그인 · 추가 인증 시 대기"),
        ("cloudvault", "CloudVault", "설치 · 내 클라이언트 ID로 Google 연결 · 미리보기 끄기"),
        ("anydesk", "AnyDesk", "집 PC 주소 자동 전달 · 연결 요청")
    ];
}
