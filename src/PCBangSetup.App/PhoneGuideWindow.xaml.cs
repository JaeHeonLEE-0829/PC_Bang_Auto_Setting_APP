using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using PCBangSetup.App.Services;
using PCBangSetup.Core;

namespace PCBangSetup.App;

/// <summary>
/// Leads a first-time user through the phone notice: a trial mail, the VIP mark without which the Naver app stays silent, and
/// a second mail that has to show up. Only the user can see that, so only their answer counts as ready.
/// </summary>
public partial class PhoneGuideWindow : Window
{
    private static readonly Brush Done = new SolidColorBrush(Color.FromRgb(8, 127, 116)), Later = new SolidColorBrush(Color.FromRgb(212, 221, 232)), Edge = new SolidColorBrush(Color.FromRgb(225, 231, 239));
    private readonly Func<Task<string?>> send;
    private readonly bool ready;
    /// <summary>The user saw a notice of this app on the phone.</summary>
    public bool Confirmed { get; private set; }

    public PhoneGuideWindow(VaultData vault, Func<Task<string?>> send)
    {
        InitializeComponent(); this.send = send; ready = vault.PhoneReady;
        // PC rooms scale their screens differently; what does not fit is scrolled.
        MaxHeight = SystemParameters.WorkArea.Height;
        if (PhoneNotice.Address(vault) is not { } address) { ShowMissing(vault); return; }
        SendText.Text = $"내 네이버 메일({PhoneNotice.Masked(address)})로 메일을 한 통 보냅니다. 다른 사람에게는 가지 않습니다.";
        if (ready)
        {
            TitleText.Text = "휴대폰 알림이 준비되어 있습니다";
            CheckText.Text = "다시 시험하려면 휴대폰에서 네이버 앱을 닫고 메일을 보내 보세요. 1분 안에 알림이 떠야 합니다.";
        }
        Show(ready ? 3 : 1);
    }

    private void ShowMissing(VaultData vault)
    {
        StepsPanel.Visibility = Visibility.Collapsed; MissingPanel.Visibility = Visibility.Visible;
        MissingDrive.Text = PhoneNotice.HasDrive(vault) ? "✓ CloudVault 연결이 있습니다."
            : "✕ CloudVault 연결이 없습니다. CloudVault를 쓰는 집 PC에서 이 앱을 열고, ‘비밀번호·주소 수정’에서 ‘이 PC의 CloudVault 연결 가져오기’를 누른 뒤 저장해 주세요. 알림 메일을 내 구글 계정으로 보내는 데 필요합니다.";
        MissingNaver.Text = PhoneNotice.NaverAddress(vault) != null ? "✓ 네이버 아이디가 있습니다."
            : "✕ 메일을 받을 네이버 아이디가 없습니다. 전화번호로 로그인하도록 저장했다면 메일 주소를 알 수 없으니, ‘새로 만들기’에서 네이버 아이디로 보관함을 만들어 주세요.";
    }

    private void Show(int step)
    {
        var cards = new[] { (Card1, Number1, NumberText1), (Card2, Number2, NumberText2), (Card3, Number3, NumberText3) };
        for (int i = 0; i < cards.Length; i++)
        {
            var (card, number, text) = cards[i]; int own = i + 1;
            card.BorderBrush = own == step ? Done : Edge; card.Opacity = own > step ? 0.55 : 1;
            number.Background = own <= step ? Done : Later; text.Text = own < step ? "✓" : own.ToString();
        }
        SendButton.Visibility = step == 1 ? Visibility.Visible : Visibility.Collapsed;
        VipButton.Visibility = step == 2 ? Visibility.Visible : Visibility.Collapsed;
        AgainButton.IsEnabled = step == 3;
        MailPicture.Visibility = step < 3 ? Visibility.Visible : Visibility.Collapsed;
        NoticePicture.Visibility = step == 3 ? Visibility.Visible : Visibility.Collapsed;
        ClockText.Text = DateTime.Now.ToString("H:mm");
    }

    private async void Send(object sender, RoutedEventArgs e)
    {
        if (await SendAsync(SendButton) is { } problem) { Tell(SendResult, problem, true); return; }
        Tell(SendResult, "보냈습니다. 이 첫 메일은 알림이 뜨지 않는 것이 정상입니다.", false);
        Show(2);
    }

    private void Vip(object sender, RoutedEventArgs e) => Show(3);

    private async void Again(object sender, RoutedEventArgs e)
    {
        HelpPanel.Visibility = Visibility.Collapsed;
        if (await SendAsync(AgainButton) is { } problem) { Tell(CheckText, problem, true); return; }
        Tell(CheckText, "보냈습니다. 휴대폰을 1분쯤 지켜봐 주세요. 알림이 떴나요?", false);
        AgainButton.Content = "다시 보내기"; AgainButton.Style = (Style)FindResource("Small");
        SeenButton.Visibility = NotSeenButton.Visibility = Visibility.Visible;
    }

    private void NotSeen(object sender, RoutedEventArgs e) => HelpPanel.Visibility = Visibility.Visible;
    private void Seen(object sender, RoutedEventArgs e) { Confirmed = true; DialogResult = true; }

    private async Task<string?> SendAsync(Button button)
    {
        var label = button.Content; button.IsEnabled = false; button.Content = "보내는 중…";
        try { return await send(); }
        finally { button.Content = label; button.IsEnabled = true; }
    }

    private static void Tell(TextBlock text, string message, bool problem)
    {
        text.Text = message; text.Visibility = Visibility.Visible;
        text.Foreground = problem ? Brushes.Firebrick : Done;
    }
}
