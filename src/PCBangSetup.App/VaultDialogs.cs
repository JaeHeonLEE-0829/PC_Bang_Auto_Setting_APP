using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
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
    public byte[]? Encrypted { get; private set; }
    public VaultData? Data { get; private set; }

    public VaultEditor(Window owner, VaultData? existing = null)
    {
        Style = (Style)Application.Current.FindResource(typeof(Window));
        Owner = owner; Title = existing == null ? "새 암호화 보관함" : "비밀번호·주소 수정"; Width = 550; Height = 745; MinHeight = 600;
        if (existing != null)
        {
            name.Text = existing.Name; naver.Text = existing.Naver.UserName; google.Text = existing.Google.UserName;
            naverPassword.Password = existing.Naver.Password; googlePassword.Password = existing.Google.Password;
            anyDeskAddress.Text = existing.AnyDeskAddress;
            naver.IsReadOnly = google.IsReadOnly = true;
        }
        WindowStartupLocation = WindowStartupLocation.CenterOwner; ResizeMode = ResizeMode.CanResize;
        var panel = new StackPanel { Margin = new Thickness(26) };
        panel.Children.Add(new TextBlock { Text = existing == null ? "나의 세팅 보관함" : "비밀번호·주소 수정", FontSize = 23, FontWeight = FontWeights.Bold });
        panel.Children.Add(new TextBlock { Text = existing == null
            ? "계정은 암호화된 파일로만 저장합니다. 계정 입력을 비워두면 해당 로그인은 건너뜁니다."
            : "기존 비밀번호를 수정하고 저장할 보관함 암호를 입력하세요. 기존 보관함 암호를 다시 사용해도 됩니다. 아이디 변경은 새 보관함에서 가능합니다.",
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 6) });
        Add(panel, "보관함 이름", name);
        Add(panel, "네이버 아이디", naver); Add(panel, "네이버 비밀번호", naverPassword);
        Add(panel, "Google 이메일", google); Add(panel, "Google 비밀번호", googlePassword);
        Add(panel, "집 PC AnyDesk 주소 · 비워두면 자동 연결 안 함", anyDeskAddress);
        Add(panel, "보관함 암호 · 10자 이상", master); Add(panel, "보관함 암호 다시 입력", confirm);
        var error = new TextBlock { Foreground = System.Windows.Media.Brushes.Firebrick, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 0) }; panel.Children.Add(error);
        var save = new Button { Content = existing == null ? "암호화하고 저장 위치 선택" : "암호화하고 변경 저장", Style = (Style)FindResource("PrimaryButton"), Margin = new Thickness(0, 14, 0, 0) };
        save.Click += async (_, _) =>
        {
            if (master.Password != confirm.Password) { error.Text = "보관함 암호가 서로 다릅니다."; return; }
            save.IsEnabled = false;
            try
            {
                var data = new VaultData { Name = name.Text.Trim(), Naver = new Credentials(naver.Text.Trim(), naverPassword.Password), Google = new Credentials(google.Text.Trim(), googlePassword.Password), AnyDeskAddress = AnyDeskTarget.Normalize(anyDeskAddress.Text) };
                string password = master.Password;
                Encrypted = await Task.Run(() => new VaultService().Encrypt(data, password));
                Data = data; DialogResult = true;
            }
            catch (ArgumentException ex) { error.Text = ex.Message; }
            catch (InvalidDataException ex) { error.Text = ex.Message; }
            catch { error.Text = "보관함을 만들지 못했습니다. 입력 내용을 확인해 주세요."; }
            finally { save.IsEnabled = true; }
        };
        panel.Children.Add(save); Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        Closed += (_, _) => { naverPassword.Clear(); googlePassword.Clear(); master.Clear(); confirm.Clear(); };
    }

    private static void Add(Panel panel, string label, Control control)
    {
        panel.Children.Add(new TextBlock { Text = label, Style = (Style)Application.Current.FindResource("Label") });
        AutomationProperties.SetName(control, label); panel.Children.Add(control);
    }
}
