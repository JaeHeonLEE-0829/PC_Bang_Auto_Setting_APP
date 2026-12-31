using System.Security.Principal;
using System.Windows;

namespace PCBangSetup.App;

public partial class App : Application
{
    private Mutex? mutex;
    private bool sole;
    private MainWindow? main;
    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        if (e.Args is [Services.AppUpdate.ReplaceArgument, var target, var old] && int.TryParse(old, out int oldProcess))
        {
            // Started by an older version to take its place; the app itself is the exe that opens next.
            try { Services.AppUpdate.TakePlace(Environment.ProcessPath!, target, oldProcess, Services.AppUpdate.Open); }
            catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { MessageBox.Show("업데이트를 마쳤습니다. 피시방 세팅을 다시 열어 주세요.", "피시방 세팅"); }
            Shutdown(); return;
        }
        if (e.Args is [Services.AppUpdate.UpdatedArgument or Services.AppUpdate.FailedArgument, var updater] && int.TryParse(updater, out int updaterProcess))
            Services.AppUpdate.WaitForEnd(updaterProcess, DateTime.UtcNow.AddSeconds(10));
        string sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        mutex = new Mutex(true, "Local\\PCBangSetup-" + sid, out bool first);
        if (!first) { MessageBox.Show("이미 실행 중입니다. 작업 표시줄에서 피시방 세팅 앱을 열어 주세요.", "피시방 세팅"); Shutdown(2); return; }
        sole = true;
        DispatcherUnhandledException += (_, args) =>
        {
            args.Handled = true;
            MessageBox.Show("작업을 완료하지 못했습니다. 앱을 다시 열면 미완료 정리를 확인할 수 있습니다.", "피시방 세팅");
            Shutdown(1);
        };
        try { main = new MainWindow(e.Args); MainWindow = main; main.Show(); }
        catch { MessageBox.Show("작업 폴더 또는 Windows 변경 기록 키를 열 수 없습니다. 기존 기록을 삭제하지 말고 파일 권한을 확인해 주세요.", "피시방 세팅"); Shutdown(1); }
    }
    protected override void OnExit(ExitEventArgs e)
    {
        // With nothing left to clean up, the app takes its own files along. A second copy that only said so touches nothing.
        // Handing over to a new version it leaves the unpacked files: the new one uses the same folder and removes it.
        if (sole && main?.ForgetTraces() == true && !main.HandedOver) Services.AppTraces.RemoveUnpackedAfterExit();
        mutex?.Dispose(); base.OnExit(e);
    }
}
