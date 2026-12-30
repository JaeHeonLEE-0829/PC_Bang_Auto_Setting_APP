using System.Windows;
using System.Windows.Controls;

namespace PCBangSetup.App;

public enum ExitChoice { Cancel, Preserve, Cleanup }

public sealed class ExitDialog : Window
{
    public ExitChoice Choice { get; private set; }

    public ExitDialog(Window owner)
    {
        Owner = owner; Title = "사용 종료"; Width = 510; SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize; WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var panel = new StackPanel { Margin = new Thickness(24) };
        panel.Children.Add(new TextBlock { Text = "종료 방법을 선택하세요", FontSize = 21, FontWeight = FontWeights.Bold });
        panel.Children.Add(new TextBlock { Text = "앱을 업데이트하거나 로그인을 이어가려면 브라우저를 유지하세요. 다음 실행에서 같은 보관함을 열어 이전 세션을 이어갈 수 있습니다.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 12, 0, 16) });
        var preserve = new Button { Content = "브라우저 유지하고 종료", IsDefault = true, Style = (Style)FindResource("PrimaryButton") };
        preserve.Click += (_, _) => { Choice = ExitChoice.Preserve; DialogResult = true; };
        panel.Children.Add(preserve);
        var cleanup = new Button { Content = "해제·정리하고 종료", Margin = new Thickness(0, 10, 0, 0) };
        cleanup.Click += (_, _) => { Choice = ExitChoice.Cleanup; DialogResult = true; };
        panel.Children.Add(cleanup);
        panel.Children.Add(new TextBlock { Text = "해제·정리는 이번 전용 프로필의 로그인과 확장, 이번에 설치한 CloudVault와 그 로그인을 삭제합니다. CloudVault에서 전송 중인 파일은 중단됩니다.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 10) });
        panel.Children.Add(new Button { Content = "계속 사용", IsCancel = true });
        Content = panel;
        Loaded += (_, _) => preserve.Focus();
    }
}
