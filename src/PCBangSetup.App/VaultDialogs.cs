using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using PCBangSetup.App.Services;
using PCBangSetup.Core;

namespace PCBangSetup.App;

public sealed class PasswordPrompt : Window
{
    private readonly PasswordBox password = new();
    public string Password => password.Password;
    public PasswordPrompt(Window owner)
    {
        Style = (Style)Application.Current.FindResource(typeof(Window));
        Owner = owner; Title = "보관함 잠금 해제"; Width = 430; SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(25) };
        panel.Children.Add(new TextBlock { Text = "보관함 암호", FontSize = 20, FontWeight = FontWeights.Bold });
        panel.Children.Add(new TextBlock { Text = "암호는 이 PC에 저장하지 않습니다.", Margin = new Thickness(0, 8, 0, 18) });
        AutomationProperties.SetName(password, "보관함 암호"); panel.Children.Add(password);
        var open = new Button { Content = "잠금 해제", IsDefault = true, Style = (Style)FindResource("PrimaryButton"), Margin = new Thickness(0, 18, 0, 0) };
        open.Click += (_, _) => { if (password.Password.Length > 0) DialogResult = true; };
        panel.Children.Add(open); Content = panel;
        Loaded += (_, _) => password.Focus();
    }
    public void Clear() => password.Clear();
}

public sealed class VaultEditor : Window
{
    private readonly TextBox name = new() { Text = "나의 피시방 세팅" };
    private readonly TextBox naver = new(), google = new();
    private readonly TextBox anyDeskAddress = new() { Text = AnyDeskTarget.DefaultAddress };
    private readonly PasswordBox naverPassword = new(), googlePassword = new(), master = new(), confirm = new();
    private readonly PasswordBox anyDeskPassword = new();
    private readonly CheckBox anyDeskRemember = new() { Content = "AnyDesk의 ‘다음부터 자동 로그인’도 체크" };
    private readonly TextBlock cloudVaultText = new() { TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 6, 0, 0) };
    private CloudVaultConnection? cloudVault;
    public byte[]? Encrypted { get; private set; }
    public VaultData? Data { get; private set; }
    /// <summary>The key of <see cref="Encrypted"/>; whoever takes the vault clears it.</summary>
    public VaultKey? Key { get; private set; }

    public VaultEditor(Window owner, VaultData? existing = null)
    {
        Style = (Style)Application.Current.FindResource(typeof(Window));
        Owner = owner; Title = existing == null ? "새 암호화 보관함" : "비밀번호·주소 수정"; Width = 550; Height = 840; MinHeight = 600;
        if (existing != null)
        {
            name.Text = existing.Name; naver.Text = existing.Naver.UserName; google.Text = existing.Google.UserName;
            naverPassword.Password = existing.Naver.Password; googlePassword.Password = existing.Google.Password;
            anyDeskAddress.Text = existing.AnyDeskAddress;
            anyDeskPassword.Password = existing.AnyDeskPassword;
            anyDeskRemember.IsChecked = existing.AnyDeskRememberLogin;
            naver.IsReadOnly = google.IsReadOnly = true;
            cloudVault = existing.CloudVault;
        }
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ResizeMode = ResizeMode.CanResize;
        var panel = new StackPanel { Margin = new Thickness(26) };
        panel.Children.Add(new TextBlock { Text = existing == null ? "나의 세팅 보관함" : "비밀번호·주소 수정", FontSize = 23, FontWeight = FontWeights.Bold });
        panel.Children.Add(new TextBlock { Text = existing == null
            ? "계정은 암호화된 파일로만 저장합니다. 계정 입력을 비워두면 해당 로그인은 건너뜁니다."
            : "기존 비밀번호를 수정하고 저장할 보관함 암호를 입력하세요. 기존 보관함 암호를 다시 사용해도 됩니다. 아이디 변경은 새 보관함에서 가능합니다.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 6) });
        Add(panel, "보관함 이름", name);
        Add(panel, "네이버 아이디", naver);
        panel.Children.Add(new TextBlock { Text = "휴대폰 알림도 이 아이디의 네이버 메일로 갑니다. 전화번호 대신 아이디를 적어 주세요.", TextWrapping = TextWrapping.Wrap, FontSize = 11, Margin = new Thickness(0, 6, 0, 0) });
        Add(panel, "네이버 비밀번호", naverPassword);
        Add(panel, "Google 이메일", google); Add(panel, "Google 비밀번호", googlePassword);
        Add(panel, "집 PC AnyDesk 주소 · 비워두면 자동 연결 안 함", anyDeskAddress);
        Add(panel, "집 PC AnyDesk 접속 비밀번호 · 선택", anyDeskPassword);
        panel.Children.Add(new TextBlock { Text = "입력하면 연결할 때 자동 사용합니다. 비워두면 AnyDesk에서 직접 입력합니다.", TextWrapping = TextWrapping.Wrap, FontSize = 11 });
        panel.Children.Add(anyDeskRemember);
        panel.Children.Add(new TextBlock { Text = "자동 로그인은 이 PC의 AnyDesk에 로그인 토큰을 기억합니다. 원격 PC에서 이 기능을 허용해야 합니다.", TextWrapping = TextWrapping.Wrap, FontSize = 11 });
        AddCloudVault(panel);
        Add(panel, "보관함 암호 · 10자 이상", master); Add(panel, "보관함 암호 다시 입력", confirm);
        var error = new TextBlock { Foreground = System.Windows.Media.Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) }; panel.Children.Add(error);
        var save = new Button { Content = existing == null ? "암호화하고 저장 위치 선택" : "암호화하고 변경 저장", Style = (Style)FindResource("PrimaryButton"), Margin = new Thickness(0, 14, 0, 0) };
        save.Click += async (_, _) =>
        {
            if (master.Password != confirm.Password) { error.Text = "보관함 암호가 서로 다릅니다."; return; }
            save.IsEnabled = false;
            try
            {
                string address = AnyDeskTarget.Normalize(anyDeskAddress.Text);
                string remotePassword = anyDeskPassword.Password;
                bool remember = anyDeskRemember.IsChecked == true;
                string revision = existing != null && address == AnyDeskTarget.Normalize(existing.AnyDeskAddress) && remotePassword == existing.AnyDeskPassword && remember == existing.AnyDeskRememberLogin
                    ? existing.AnyDeskSettingsRevision : Guid.NewGuid().ToString("N");
                var data = new VaultData { Name = name.Text.Trim(), Naver = new Credentials(naver.Text.Trim(), naverPassword.Password), Google = new Credentials(google.Text.Trim(), googlePassword.Password), AnyDeskAddress = address, AnyDeskPassword = remotePassword, AnyDeskRememberLogin = remember, AnyDeskSettingsRevision = revision, CloudVault = cloudVault,
                    // Another client can mean another Google account, and its mail is not marked as VIP yet.
                    PhoneReady = existing?.PhoneReady == true && cloudVault?.ClientId == existing.CloudVault?.ClientId };
                string password = master.Password;
                var service = new VaultService();
                var key = await Task.Run(() => service.NewKey(data, password));
                Encrypted = service.Encrypt(data, key); Key = key;
                Data = data; DialogResult = true;
            }
            catch (ArgumentException ex) { error.Text = ex.Message; }
            catch (InvalidDataException ex) { error.Text = ex.Message; }
            catch { error.Text = "보관함을 만들지 못했습니다. 입력 내용을 확인해 주세요."; }
            finally { save.IsEnabled = true; }
        };
        panel.Children.Add(save); Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Closed += (_, _) => { naverPassword.Clear(); googlePassword.Clear(); anyDeskPassword.Clear(); master.Clear(); confirm.Clear(); };
    }

    private void AddCloudVault(Panel panel)
    {
        panel.Children.Add(new TextBlock { Text = "CloudVault 연결 · 선택", Style = (Style)Application.Current.FindResource("Label") });
        var take = new Button { Content = "이 PC의 CloudVault 연결 가져오기", Padding = new Thickness(12, 7, 12, 7) };
        var remove = new Button { Content = "연결 빼기", Padding = new Thickness(12, 7, 12, 7), Margin = new Thickness(8, 0, 0, 0) };
        void Show(string? problem = null)
        {
            remove.IsEnabled = cloudVault != null;
            cloudVaultText.Text = problem ?? (cloudVault == null
                ? "CloudVault를 쓰는 집 PC에서 누르세요. 클라이언트 ID·Google 로그인·보관함 열쇠를 이 암호화 보관함에 담아 피시방에서 바로 연결합니다. 비워두면 CloudVault를 건너뜁니다."
                : $"담긴 연결: 클라이언트 ID {cloudVault.MaskedClientId}. 피시방에서 설치·로그인하고 썸네일과 미리보기를 모두 끕니다.");
            if (problem == null) cloudVaultText.ClearValue(TextBlock.ForegroundProperty); else cloudVaultText.Foreground = System.Windows.Media.Brushes.Firebrick;
        }
        take.Click += (_, _) =>
        {
            var paths = CloudVaultPaths.Current;
            try { cloudVault = CloudVaultConnection.Import(paths.Settings, paths.RcloneConfig); Show(); }
            catch (InvalidDataException ex) { Show(ex.Message); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { Show("CloudVault 설정 파일을 읽지 못했습니다. 잠시 뒤 다시 눌러 주세요."); }
        };
        remove.Click += (_, _) => { cloudVault = null; Show(); };
        var row = new WrapPanel(); row.Children.Add(take); row.Children.Add(remove);
        panel.Children.Add(row); panel.Children.Add(cloudVaultText); Show();
    }

    private static void Add(Panel panel, string label, Control control)
    {
        panel.Children.Add(new TextBlock { Text = label, Style = (Style)Application.Current.FindResource("Label") });
        AutomationProperties.SetName(control, label); panel.Children.Add(control);
    }
}
