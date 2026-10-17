using System.Security.Principal;
using System.Windows;

namespace PCBangSetup.App;

public partial class App : Application
{
    private Mutex? mutex;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        string sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        mutex = new Mutex(true, "Local\\PCBangSetup-" + sid, out bool first);
        if (!first) { MessageBox.Show("이미 실행 중입니다. 작업 표시줄에서 피시방 세팅 앱을 열어 주세요.", "피시방 세팅"); Shutdown(2); return; }
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            MessageBox.Show("작업을 완료하지 못했습니다. 앱을 다시 열면 미완료 정리를 확인할 수 있습니다.", "피시방 세팅");
            Shutdown(1);
        };
        try { var window = new MainWindow(e.Args); MainWindow = window; window.Show(); }
        catch { MessageBox.Show("작업 폴더 또는 Windows 변경 기록 키를 열 수 없습니다. 기존 기록을 삭제하지 말고 파일 권한을 확인해 주세요.", "피시방 세팅"); Shutdown(1); }
    }
    protected override void OnExit(ExitEventArgs e)
    {
        mutex?.Dispose(); base.OnExit(e);
    }
}
