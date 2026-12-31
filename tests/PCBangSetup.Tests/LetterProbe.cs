using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using PCBangSetup.App;
using PCBangSetup.App.Services;
using PCBangSetup.Core;

/// <summary>
/// The whole app in Windows Sandbox against a stand-in for Google on this PC: the login stops at the distorted letters, the other
/// steps go on, somebody answers later, and the app enters the password by itself. No real account and no real Google page.
/// </summary>
internal static class LetterProbe
{
    private const string Password = "synthetic-password-1";
    private static volatile bool answered, signedIn;
    private static int submissions, wrong;
    private static readonly string Hosts = Path.Combine(Environment.SystemDirectory, @"drivers\etc\hosts");

    public static async Task<int> RunAsync(string report)
    {
        if (Environment.UserName != "WDAGUtilityAccount") { Console.WriteLine("REFUSED: only in Windows Sandbox."); return 2; }
        int failures = 0; var clock = Stopwatch.StartNew(); var lines = new List<string>();
        void Note(string text) { lock (lines) { lines.Add($"{clock.Elapsed.TotalSeconds:0.0} {text}"); File.WriteAllLines(report, lines); } }
        void Expect(string name, bool value) { if (!value) failures++; Note((value ? "ok " : "NOT AS EXPECTED ") + name); }
        using var server = Serve(Note);
        File.AppendAllText(Hosts, "\r\n127.0.0.1 accounts.google.com gds.google.com www.youtube.com youtube.com\r\n");

        var http = CloudVaultProbe.Http(); var paths = CloudVaultPaths.Current;
        var setup = new CloudVaultSetup(paths, new CloudVaultSystem(paths), new OfficialDownloads(http), new GoogleDriveSignIn(http)) { HiddenListLimit = TimeSpan.FromSeconds(1), DriveLimit = TimeSpan.FromSeconds(1) };
        var told = new List<string>(); SetupCoordinator? engine = null; var started = new TaskCompletionSource<Task>(); System.Windows.Threading.Dispatcher? ui = null;
        var thread = new Thread(() =>
        {
            try
            {
                var app = new PCBangSetup.App.App(); app.InitializeComponent();
                ui = app.Dispatcher; const BindingFlags Hidden = BindingFlags.Instance | BindingFlags.NonPublic;
                // The app opens its window itself as soon as the dispatcher runs.
                _ = app.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.ApplicationIdle, new Action(() =>
                {
                var window = (MainWindow)app.MainWindow;
                engine = (SetupCoordinator)typeof(MainWindow).GetField("coordinator", Hidden)!.GetValue(window)!;
                typeof(SetupCoordinator).GetField("cloudVault", Hidden)!.SetValue(engine, setup);
                Func<VaultData, string, CancellationToken, Task<string?>> phone = (_, step, _) => { told.Add(step); return Task.FromResult<string?>(null); };
                typeof(SetupCoordinator).GetField("tellPhone", Hidden)!.SetValue(engine, phone);
                engine.Logged += Note; string last = "";
                engine.Updated += update => { string text = $"[{update.Id}] {update.State}: {update.Message}"; if (!text.Contains('%') && text != last) Note(last = text); };
                engine.WaitingChanged += waiting => Note(waiting ? "WAITING for " + engine.WaitingStepId : "no longer waiting");
                typeof(MainWindow).GetField("vault", Hidden)!.SetValue(window, new VaultData { Google = new("synthetic@example.test", Password), CloudVault = CloudVaultProbe.MadeUpConnection(), AnyDeskAddress = "" });
                started.SetResult((Task)typeof(MainWindow).GetMethod("RunSetup", Hidden)!.Invoke(window, [false])!);
                }));
                System.Windows.Threading.Dispatcher.Run();
            }
            catch (Exception ex) { Note("UI FAILED: " + ex); started.TrySetException(ex); }
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA); thread.Start();
        try
        {
            var run = await started.Task;
            bool Done(string id) => engine!.Journal?.Steps.GetValueOrDefault(id) is StepState.Completed or StepState.Failed;
            async Task Until(Func<bool> reached, int seconds) { var wait = Stopwatch.StartNew(); while (!reached() && wait.Elapsed.TotalSeconds < seconds) await Task.Delay(300); }
            await Until(() => engine!.WaitingStepId == "google" || run.IsCompleted, 420);
            Expect("lettersNoticed", engine!.WaitingStepId == "google" && engine.Journal!.StepMessages["google"].Contains("문자"));
            await Until(() => Done("cloudvault") && Done("anydesk"), 300);
            Expect("othersWentOn", Done("cloudvault") && Done("anydesk") && engine.WaitingStepId == "google");
            Expect("phoneToldOnce", told.SequenceEqual(new[] { "YouTube 로그인" }));
            Expect("nothingSubmittedYet", submissions == 0 && wrong == 0);
            await Task.Delay(4000); answered = true; Note("the letters are answered");
            var after = Stopwatch.StartNew(); await Until(() => submissions > 0, 60); Note($"password after {after.Elapsed.TotalSeconds:0.0}s");
            Expect("passwordEnteredOnce", submissions == 1 && wrong == 0);
            await Until(() => run.IsCompleted, 90);
            Expect("loginCompleted", run.IsCompleted && signedIn && engine.Journal!.Steps["google"] == StepState.Completed && submissions == 1);
            File.WriteAllText(report + ".ready", "");
            await Task.Delay(4000);
            Expect("cleanup", (await engine.CleanupAsync([engine.Journal!])).Count == 0);
        }
        catch (Exception ex) { failures++; Note("FAILED: " + ex); }
        ui?.BeginInvokeShutdown(System.Windows.Threading.DispatcherPriority.Normal);
        Note("failures " + failures); return failures;
    }

    private static TcpListener Serve(Action<string> note)
    {
        using var rootKey = RSA.Create(2048); using var key = RSA.Create(2048); var now = DateTimeOffset.UtcNow.AddDays(-1);
        var rootRequest = new CertificateRequest("CN=PCBang probe root", rootKey, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        rootRequest.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
        rootRequest.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        rootRequest.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(rootRequest.PublicKey, false));
        using var root = rootRequest.CreateSelfSigned(now, now.AddDays(20));
        using (var trusted = new X509Store(StoreName.Root, StoreLocation.LocalMachine)) { trusted.Open(OpenFlags.ReadWrite); trusted.Add(X509CertificateLoader.LoadCertificate(root.Export(X509ContentType.Cert))); }
        var request = new CertificateRequest("CN=accounts.google.com", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        var names = new SubjectAlternativeNameBuilder(); foreach (var host in new[] { "accounts.google.com", "gds.google.com", "www.youtube.com", "youtube.com" }) names.AddDnsName(host);
        request.CertificateExtensions.Add(names.Build());
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        using var issued = request.Create(root, now, now.AddDays(10), RandomNumberGenerator.GetBytes(8));
        var certificate = X509CertificateLoader.LoadPkcs12(issued.CopyWithPrivateKey(key).Export(X509ContentType.Pfx), null);
        var listener = new TcpListener(IPAddress.Loopback, 443); listener.Start();
        _ = Task.Run(async () =>
        {
            while (true)
            {
                TcpClient client; try { client = await listener.AcceptTcpClientAsync(); } catch (Exception) { return; }
                _ = Task.Run(async () =>
                {
                    try
                    {
                        using var _ = client; using var tls = new SslStream(client.GetStream()); await tls.AuthenticateAsServerAsync(certificate);
                        using var reader = new StreamReader(tls, Encoding.UTF8, false, 4096, true);
                        string first = await reader.ReadLineAsync() ?? "", host = "", line;
                        while ((line = await reader.ReadLineAsync() ?? "").Length > 0) if (line.StartsWith("Host:", StringComparison.OrdinalIgnoreCase)) host = line[5..].Trim();
                        var (status, extra, body) = Page(host, first.Split(' ').ElementAtOrDefault(1) ?? "/", note);
                        byte[] bytes = Encoding.UTF8.GetBytes(body);
                        await tls.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {status}\r\nContent-Type: text/html; charset=utf-8\r\nContent-Length: {bytes.Length}\r\nCache-Control: no-store\r\nConnection: close\r\n{extra}\r\n"));
                        await tls.WriteAsync(bytes); await tls.FlushAsync();
                    }
                    catch (Exception ex) when (ex is IOException or System.Security.Authentication.AuthenticationException or ObjectDisposedException) { }
                });
            }
        });
        return listener;
    }

    private static (string, string, string) Page(string host, string path, Action<string> note)
    {
        static (string, string, string) Html(string title, string body) => ("200 OK", "", $"<!doctype html><html lang=ko><meta charset=utf-8><title>{title}</title><body style='font:18px sans-serif;margin:60px'>{body}</body></html>");
        static (string, string, string) To(string address) => ("302 Found", "Location: " + address + "\r\n", "");
        if (host.EndsWith("youtube.com"))
            return Html("YouTube", signedIn ? "<button aria-label='계정 메뉴'>A</button><button>만들기</button>" : "<a href='https://accounts.google.com/ServiceLogin'>로그인</a>");
        if (host == "gds.google.com") return Html("계정 복구", "<h1>언제든지 로그인할 수 있도록 설정하세요</h1><button onclick=\"location='https://www.youtube.com/'\">취소</button> <button>저장</button>");
        if (path.StartsWith("/state")) return ("200 OK", "", answered ? "1" : "0");
        if (path.StartsWith("/submit"))
        {
            string typed = Uri.UnescapeDataString(path[(path.IndexOf('=') + 1)..]);
            if (typed == Password) { submissions++; signedIn = true; note("server: the right password arrived"); return To("https://gds.google.com/web/recoveryoptions?x=1"); }
            wrong++; note("server: something else arrived as the password"); return To("/v3/signin/challenge/pwd");
        }
        if (path.StartsWith("/v3/signin/challenge/pwd"))
            return Html("로그인", "<h1>시작하기</h1><input id=p type=password aria-label='비밀번호 입력' autofocus onkeydown=\"if(event.key=='Enter')location='/submit?p='+encodeURIComponent(this.value)\"> <button>다음</button>");
        if (path.StartsWith("/v3/signin/identifier"))
            return Html("로그인", """
                <h1>로그인</h1><p><input id=identifierId type=email aria-label='이메일 또는 휴대전화' autofocus size=40></p>
                <div id=check hidden><p style='font:italic 40px serif'>letters</p><input id=ca type=text aria-label='들리거나 표시된 텍스트 입력' size=40></div><p><button>다음</button></p>
                <script>identifierId.onkeydown=e=>{if(e.key!='Enter')return;check.hidden=false;ca.focus();
                setInterval(async()=>{if(await(await fetch('/state')).text()=='1')location='/v3/signin/challenge/pwd?x=1'},500)}</script>
                """);
        return signedIn ? To("https://www.youtube.com/") : To("/v3/signin/identifier?continue=youtube");
    }
}
