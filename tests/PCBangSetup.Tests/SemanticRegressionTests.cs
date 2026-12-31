using System.IO;
using System.Text.Json;
using System.Windows.Automation;
using PCBangSetup.App.Services;
using PCBangSetup.Core;

static class SemanticRegressionTests
{
    private static void Check(bool value) { if (!value) throw new Exception("Semantic regression assertion failed"); }
    private static void Check(bool value, string what) { if (!value) throw new Exception("Assertion failed: " + what); }
    public static void Register(Action<string, Action> test, Action<string, Func<Task>> asyncTest, Func<string> area, Func<string, JournalStore> store)
    {
        test("Semantic identifiers survive reordered controls, changed IDs and Korean/English labels", () =>
        {
            foreach (var label in new[] { "이메일 또는 휴대전화", "Email or phone", "  Email\n or  phone  ", "Ｅｍａｉｌ or phone" })
            {
                var controls = new[] { new SemanticControl(SemanticRole.Button, "Next"), new SemanticControl(SemanticRole.Edit, Id: "changed-9834", Label: label) };
                var result = BrowserSemanticRules.Select(controls, BrowserRule.GoogleIdentifierV1);
                Check(result.State == SelectionState.Unique && result.Index == 1 && result.Count == 1);
                Check(BrowserSemanticRules.Select(controls.Reverse(), BrowserRule.GoogleIdentifierV1).Index == 0);
            }
            foreach (var label in new[] { "아이디 또는 전화번호", "Username", "ID", "User ID" })
                Check(BrowserSemanticRules.Select([new SemanticControl(SemanticRole.ComboBox, Help: label)], BrowserRule.NaverIdentifierV1).State == SelectionState.Unique);
        });
        test("Matching alternatives cannot rank away a duplicate semantic identifier", () =>
        {
            var result = BrowserSemanticRules.Select([new SemanticControl(SemanticRole.Edit, Id: "identifierId"),
                new SemanticControl(SemanticRole.Edit, Label: "Email or phone")], BrowserRule.GoogleIdentifierV1);
            Check(result.State == SelectionState.Ambiguous && result.Count == 2 && result.Index == -1);
        });
        test("An unsupported or ambiguous screen never returns an actionable index", () =>
        {
            foreach (var count in new[] { 0, 2, 3, 10 })
            {
                var result = BrowserSemanticRules.Select(Enumerable.Repeat(new SemanticControl(SemanticRole.Edit, Name: "Email"), count), BrowserRule.GoogleIdentifierV1);
                Check(result.Index == -1 && result.Count == count && result.State != SelectionState.Unique);
            }
        });
        test("Input role, visibility, document and enabled/focusable guards are mandatory", () =>
        {
            var valid = new SemanticControl(SemanticRole.Edit, Name: "Email", Id: "identifierId");
            foreach (var invalid in new[] { valid with { Role = SemanticRole.Button }, valid with { Visible = false }, valid with { InDocument = false },
                valid with { Enabled = false }, valid with { Focusable = false }, valid with { Password = true } })
                Check(BrowserSemanticRules.Select([invalid], BrowserRule.GoogleIdentifierV1).State == SelectionState.Missing);
        });
        test("Email OTPs and verification labels override stable identifier fallback", () =>
        {
            foreach (var label in new[] { "Email verification code", "이메일 인증 코드", "one time code", "TOTP", "OTP" })
                Check(BrowserSemanticRules.Select([new SemanticControl(SemanticRole.Edit, Id: "identifierId", Label: label)], BrowserRule.GoogleIdentifierV1).State == SelectionState.Missing);
        });
        test("Password selection requires the password flag and rejects reset and OTP fields", () =>
        {
            foreach (var rule in new[] { BrowserRule.GooglePasswordV1, BrowserRule.NaverPasswordV1 })
            {
                Check(BrowserSemanticRules.Select([new SemanticControl(SemanticRole.Edit, Label: "비밀번호", Password: true)], rule).State == SelectionState.Unique);
                Check(BrowserSemanticRules.Select([new SemanticControl(SemanticRole.Edit, Label: "Password")], rule).State == SelectionState.Missing);
                foreach (var label in new[] { "New password", "Confirm password", "새 비밀번호", "비밀번호 확인", "OTP" })
                    Check(BrowserSemanticRules.Select([new SemanticControl(SemanticRole.Edit, Label: label, Password: true)], rule).State == SelectionState.Missing);
                Check(BrowserSemanticRules.Select(Enumerable.Repeat(new SemanticControl(SemanticRole.Edit, Password: true), 2), rule).State == SelectionState.Ambiguous);
            }
        });
        test("Store buttons support both languages and remain ambiguous across roles", () =>
        {
            foreach (var name in new[] { "Brave에 추가", "Chrome에 추가", "Add to Brave", "Add to Chrome" })
            {
                var button = new SemanticControl(SemanticRole.Button, name);
                Check(BrowserSemanticRules.Select([button], BrowserRule.StoreAddV1).State == SelectionState.Unique);
                Check(BrowserSemanticRules.Select([button, button with { Role = SemanticRole.Link }], BrowserRule.StoreAddV1).State == SelectionState.Ambiguous);
                Check(BrowserSemanticRules.Select([button with { Visible = false }], BrowserRule.StoreAddV1, true).State == SelectionState.Unique);
                Check(BrowserSemanticRules.Select([button with { Visible = false }], BrowserRule.StoreAddV1).State == SelectionState.Missing);
            }
        });
        test("Extension permission confirmation excludes web content and duplicate native controls", () =>
        {
            var button = new SemanticControl(SemanticRole.Button, "Add extension", InDocument: false);
            Check(BrowserSemanticRules.Select([button], BrowserRule.ExtensionConfirmV1).State == SelectionState.Unique);
            Check(BrowserSemanticRules.Select([button with { InDocument = true }], BrowserRule.ExtensionConfirmV1).State == SelectionState.Missing);
            Check(BrowserSemanticRules.Select([button, button], BrowserRule.ExtensionConfirmV1).State == SelectionState.Ambiguous);
        });
        test("Extension URLs must identify the exact official store item", () =>
        {
            string id = SetupCatalog.DecibelId;
            Check(BrowserDetection.IsStoreItemAddress("https://chromewebstore.google.com/detail/decibel-limiter/" + id, id));
            foreach (var url in new[] { "https://chromewebstore.google.com/detail/" + SetupCatalog.ChzzkId + "?next=/" + id,
                "https://chromewebstore.google.com/other/" + id, "https://chromewebstore.google.com.evil.test/detail/" + id,
                "http://chromewebstore.google.com/detail/" + id, "https://name@chromewebstore.google.com/detail/" + id })
                Check(!BrowserDetection.IsStoreItemAddress(url, id));
        });
        test("Every credential guard is independently required before secret typing", () =>
        {
            for (int mask = 0; mask < 32; mask++)
                Check(new CredentialTarget((mask & 1) != 0, (mask & 2) != 0, (mask & 4) != 0, (mask & 8) != 0, (mask & 16) != 0).Safe == (mask == 31));
        });
        test("Login evidence uses associated labels and rejects unlabeled IDs, CSS and channel profiles", () =>
        {
            Check(BrowserDetection.HasLoginEvidence(true, "https://www.youtube.com/", [new BrowserControl("", "changed", Label: "Account menu")]));
            Check(!BrowserDetection.HasLoginEvidence(true, "https://www.youtube.com/", [new BrowserControl("", "avatar-btn", "account-css")]));
            Check(!BrowserDetection.HasLoginEvidence(false, "https://chzzk.naver.com/", [new BrowserControl("프로필", "", "_profile_button_mzph5_36")]));
            Check(!BrowserDetection.HasLoginEvidence(true, "https://www.youtube.com/", [new BrowserControl("Account menu"), new BrowserControl("", Label: "Sign in")]));
        });
        test("Automation block, challenge and normal login screens have distinct diagnoses", () =>
        {
            Check(BrowserSemanticRules.Obstacle(["This browser or app may not be secure"]) == AutomationFailure.AutomationBlocked);
            Check(BrowserSemanticRules.Obstacle(["2단계 인증"]) == AutomationFailure.Challenge);
            Check(BrowserSemanticRules.Obstacle(["Verify it’s you"]) == AutomationFailure.Challenge);
            Check(BrowserSemanticRules.Obstacle(["Email or phone", "2단계 인증 도움말", "설정에서 2단계 인증을 켜세요"]) == AutomationFailure.None);
            Check(BrowserSemanticRules.Obstacle(["captcha", "자동화된 요청"]) == AutomationFailure.AutomationBlocked);
        });
        test("A service's check for a person is recognised by its field or address, and ordinary login fields are not", () =>
        {
            SemanticControl Edit(string name, string id = "", bool password = false, bool visible = true, bool document = true) => new(SemanticRole.Edit, name, id, Password: password, Visible: visible, InDocument: document);
            foreach (var name in new[] { "들리거나 표시된 텍스트 입력", "Type the text you hear or see", "자동입력 방지 문자를 입력하세요" }) Check(BrowserSemanticRules.IsLetterCheck(Edit(name)), name);
            Check(BrowserSemanticRules.IsLetterCheck(Edit("", "ca")));
            foreach (var other in new[] { Edit("이메일 또는 휴대전화", "identifierId"), Edit("비밀번호 입력", "", true), Edit("아이디 또는 전화번호", "id"), Edit("", "ca", visible: false), Edit("주소창 및 검색창 captcha", document: false) })
                Check(!BrowserSemanticRules.IsLetterCheck(other), other.Name);
            foreach (var path in new[] { "v3/signin/challenge/dp?x=1", "v3/signin/challenge/pk/presend", "signin/v2/challenge/recaptcha", "v3/signin/challenge/totp" })
                Check(BrowserSemanticRules.IsChallengeAddress("https://accounts.google.com/" + path), path);
            foreach (var address in new[] { "https://accounts.google.com/v3/signin/challenge/pwd?x=1", "https://accounts.google.com/v3/signin/identifier?continue=/challenge/dp", "https://example.test/v3/signin/challenge/dp" })
                Check(!BrowserSemanticRules.IsChallengeAddress(address), address);
        });
        asyncTest("While Google checks for a person the other steps go on, and the login goes on by itself afterwards", async () =>
        {
            var calls = new List<string>(); bool answered = false; int asked = 0;
            var engine = new SetupCoordinator(store(area()), (id, _, resume, _) =>
            {
                lock (calls) calls.Add(id + (resume ? "+" : ""));
                if (id == "google" && !resume) throw new UserActionRequiredException("letters", loginInputPending: true, reason: UserActionReason.Challenge);
                if (id == "anydesk") answered = true;
                return Task.CompletedTask;
            }, (_, _) => Task.FromResult(false), loginReady: (_, _) => Task.FromResult(answered));
            engine.WaitingChanged += waiting => { if (waiting) { asked++; Check(engine.WaitingStepId == "google" && engine.Journal!.StepMessages["google"].Contains("CloudVault")); } };
            await engine.RunAsync(new VaultData(), false, new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);
            Check(calls.TakeLast(4).SequenceEqual(new[] { "google", "cloudvault", "anydesk", "google+" }), string.Join(",", calls));
            Check(asked == 1 && engine.WaitingStepId == null && engine.Journal!.Steps.Values.All(state => state == StepState.Completed));
        });
        asyncTest("A second factor after the password is waited for beside the other steps without another submission", async () =>
        {
            int submissions = 0; bool approved = false; SetupCoordinator? engine = null;
            engine = new SetupCoordinator(store(area()), (id, _, _, _) =>
            {
                if (id == "google") { submissions++; engine!.Journal!.LoginPhases[id] = 2; throw new UserActionRequiredException("phone", reason: UserActionReason.Challenge); }
                if (id == "anydesk") approved = true;
                return Task.CompletedTask;
            }, (_, _) => Task.FromResult(approved), loginReady: (_, _) => throw new Exception("the form is not asked for after the password"));
            await engine.RunAsync(new VaultData(), false, new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);
            Check(submissions == 1 && engine.Journal!.Steps["google"] == StepState.Completed && engine.Journal.Steps["anydesk"] == StepState.Completed);
        });
        asyncTest("A refused browser is never tried again by itself, and stopping ends both the login and the step beside it", async () =>
        {
            int google = 0; using var stop = new CancellationTokenSource(); var cloud = new TaskCompletionSource();
            var engine = new SetupCoordinator(store(area()), async (id, _, _, ct) =>
            {
                if (id == "google") { google++; throw new UserActionRequiredException("refused", loginInputPending: true, reason: UserActionReason.AutomationBlocked); }
                if (id == "cloudvault") { stop.CancelAfter(1500); await Task.Delay(Timeout.Infinite, ct); }
            }, (_, _) => Task.FromResult(false), loginReady: (_, _) => Task.FromResult(true));
            await engine.RunAsync(new VaultData(), false, stop.Token);
            Check(google == 1 && engine.Journal!.Steps["google"] == StepState.Cancelled && engine.Journal.Steps["cloudvault"] == StepState.Cancelled && engine.WaitingStepId == null);
        });
        asyncTest("Two questions are asked one after the other", async () =>
        {
            var asked = new List<string>();
            var engine = new SetupCoordinator(store(area()), (id, _, resume, _) =>
                !resume && id == "google" ? throw new UserActionRequiredException("letters", reason: UserActionReason.Challenge)
                : !resume && id == "cloudvault" ? throw new UserActionRequiredException("sign in") : Task.CompletedTask);
            engine.WaitingChanged += waiting => { if (waiting) { asked.Add(engine.WaitingStepId!); _ = Task.Run(async () => { await Task.Delay(150); engine.Continue(true); }); } };
            await engine.RunAsync(new VaultData(), false, new CancellationTokenSource(TimeSpan.FromSeconds(20)).Token);
            Check(asked.SequenceEqual(new[] { "google", "cloudvault" }) && engine.Journal!.Steps.Values.All(state => state == StepState.Completed));
        });
        asyncTest("The phone is told once per question, only when nobody is at the PC", async () =>
        {
            foreach (bool away in new[] { true, false })
            {
                var told = new List<string>();
                var engine = new SetupCoordinator(store(area()), (id, _, resume, _) => id is "naver" or "decibel" && !resume ? throw new UserActionRequiredException("check") : Task.CompletedTask,
                    tellPhone: (_, step, _) => { told.Add(step); return Task.FromResult<string?>(null); }, idle: () => away ? TimeSpan.FromMinutes(5) : TimeSpan.Zero) { PhoneAfter = TimeSpan.FromMilliseconds(100) };
                engine.WaitingChanged += waiting => { if (waiting) _ = Task.Run(async () => { await Task.Delay(700); engine.Continue(true); }); };
                await engine.RunAsync(new VaultData(), false, CancellationToken.None);
                Check(away ? told.SequenceEqual(new[] { "데시벨 리미터", "치지직 로그인" }) : told.Count == 0, string.Join(",", told));
            }
        });
        asyncTest("Records written by two steps at once stay whole", async () =>
        {
            var journals = store(area()); var journal = new SessionJournal();
            await Task.WhenAll(Enumerable.Range(0, 4).Select(n => Task.Run(() =>
            { for (int i = 0; i < 60; i++) { lock (journal) journal.StepMessages[n + "-" + i] = "x"; journals.Save(journal); } })));
            Check(journals.Load(journal.Id).StepMessages.Count == 240);
        });
        test("Diagnostics serialize only allowlisted fields and strip injected identities/URLs", () =>
        {
            const string secret = "test-account@example.test/password?token=123#cookie";
            var record = AutomationDiagnostics.Serialize(secret, "140.0.2.0 " + secret, AutomationStage.Identifier,
                BrowserRule.GoogleIdentifierV1, AutomationFailure.AmbiguousCandidates, 2, 3);
            using var json = JsonDocument.Parse(record);
            Check(!record.Contains(secret) && !record.Contains("example.test") && json.RootElement.GetProperty("app").GetString() == "unknown");
            Check(json.RootElement.EnumerateObject().Select(p => p.Name).Order().SequenceEqual(new[] { "schema", "app", "browser", "stage", "rule", "category", "attempt", "candidates" }.Order()));
            Check(json.RootElement.GetProperty("candidates").GetInt32() == 3);
            Check(AutomationDiagnostics.VersionOnly("1.0.16+abcdef1234") == "1.0.16");
            Check(AutomationDiagnostics.VersionOnly("1.0.16\n") == "unknown");
        });
        test("Diagnostics reject undefined enum labels and bound untrusted counts", () =>
        {
            using var json = JsonDocument.Parse(AutomationDiagnostics.Serialize("1.0.16", "140.0.0.0", (AutomationStage)999,
                (BrowserRule)999, (AutomationFailure)999, -1, int.MaxValue));
            Check(json.RootElement.GetProperty("stage").GetString() == "unknown" && json.RootElement.GetProperty("rule").GetString() == "unknown");
            Check(json.RootElement.GetProperty("attempt").GetInt32() == 0 && json.RootElement.GetProperty("candidates").GetInt32() == 10000);
        });
        test("Local diagnostics remain bounded and tolerate locked files", () =>
        {
            string path = area(), file = Path.Combine(path, "automation-diagnostics.jsonl");
            Check(AutomationDiagnostics.Append(path, null, AutomationStage.Password, BrowserRule.NaverPasswordV1, AutomationFailure.MissingCandidate));
            using (var locked = new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
                Check(!AutomationDiagnostics.Append(path, null, AutomationStage.Password, BrowserRule.NaverPasswordV1, AutomationFailure.Timeout));
            File.WriteAllText(file, new string(' ', AutomationDiagnostics.MaxBytes));
            Check(!AutomationDiagnostics.Append(path, null, AutomationStage.Password, BrowserRule.NaverPasswordV1, AutomationFailure.Timeout));
            Check(new FileInfo(file).Length == AutomationDiagnostics.MaxBytes);
        });
        asyncTest("A transient Google screen replacement retries input preparation without losing checkpoints", async () =>
        {
            int attempts = 0; var journalStore = store(area());
            var engine = new SetupCoordinator(journalStore, (id, _, _, _) =>
            {
                if (id == "google" && ++attempts <= 2) throw new ElementNotAvailableException();
                return Task.CompletedTask;
            });
            await engine.RunAsync(new VaultData(), false, CancellationToken.None);
            Check(attempts == 3 && engine.Journal!.Steps["google"] == StepState.Completed);
        });
        asyncTest("Store screen reads recover from replacement with a fixed retry bound", async () =>
        {
            int reads = 0, replaced = 0;
            int result = await BrowserScreenRetry.ReadAsync(() => ++reads < 3 ? throw new ElementNotAvailableException() : 42,
                () => replaced++, CancellationToken.None, TimeSpan.Zero);
            Check(result == 42 && reads == 3 && replaced == 2);
            reads = 0;
            try
            {
                await BrowserScreenRetry.ReadAsync<int>(() => { reads++; throw new ElementNotAvailableException(); }, () => { }, CancellationToken.None, TimeSpan.Zero);
                throw new Exception("Unbounded replacement accepted");
            }
            catch (ElementNotAvailableException) { Check(reads == 4); }
        });
        asyncTest("Ambiguous or unsafe screens bypass read retries and never trigger another action", async () =>
        {
            int reads = 0;
            try
            {
                await BrowserScreenRetry.ReadAsync<int>(() => { reads++; throw new UserActionRequiredException("Synthetic ambiguity", reason: UserActionReason.AmbiguousScreen); },
                    () => throw new Exception("Must not retry ambiguity"), CancellationToken.None, TimeSpan.Zero);
                throw new Exception("Ambiguity accepted");
            }
            catch (UserActionRequiredException) { Check(reads == 1); }
        });
        asyncTest("Store screen replacement exhaustion pauses only the affected extension", async () =>
        {
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            var engine = new SetupCoordinator(store(area()), (id, _, _, _) =>
                id == "pip" ? throw new ElementNotAvailableException() : Task.CompletedTask);
            bool waited = false;
            engine.WaitingChanged += waiting =>
            {
                if (!waiting) return;
                waited = engine.WaitingStepId == "pip" && engine.Journal!.Steps["pip"] == StepState.WaitingForUser;
                Check(engine.Journal!.Steps["decibel"] == StepState.Completed);
                stop.Cancel();
            };
            await engine.RunAsync(new VaultData(), false, stop.Token);
            Check(waited && engine.Journal!.Steps["pip"] == StepState.Cancelled && engine.Journal.Steps["decibel"] == StepState.Completed);
        });
        asyncTest("Post-password Google screen replacement cannot resubmit on automatic recheck", async () =>
        {
            int submissions = 0; var journalStore = store(area()); SetupCoordinator? engine = null;
            engine = new SetupCoordinator(journalStore, (id, _, _, _) =>
            {
                if (id == "google") { submissions++; engine!.Journal!.LoginPhases[id] = 2; throw new ElementNotAvailableException(); }
                return Task.CompletedTask;
            }, (_, _) => Task.FromResult(true));
            using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await engine.RunAsync(new VaultData(), false, stop.Token);
            Check(submissions == 1 && engine.Journal!.Steps["google"] == StepState.Completed && journalStore.Load(engine.Journal.Id).LoginPhases["google"] == 2);
        });
        asyncTest("Ambiguous extension fallback rechecks real outcome and preserves completed steps", async () =>
        {
            var calls = new Dictionary<string, int>(); SetupCoordinator? engine = null; int waits = 0;
            engine = new SetupCoordinator(store(area()), (id, _, _, _) =>
            {
                calls[id] = calls.GetValueOrDefault(id) + 1;
                if (id == "decibel" && calls[id] == 1) throw new UserActionRequiredException("Synthetic ambiguous screen", reason: UserActionReason.AmbiguousScreen);
                return Task.CompletedTask;
            });
            engine.WaitingChanged += waiting => { if (waiting) { waits++; Check(engine.Journal!.Steps["decibel"] == StepState.WaitingForUser); engine.Continue(true); } };
            await engine.RunAsync(new VaultData(), false, CancellationToken.None);
            Check(waits == 1 && calls["brave"] == 1 && calls["decibel"] == 2 && engine.Journal!.Steps["decibel"] == StepState.Completed);
            await engine.RunAsync(new VaultData(), true, CancellationToken.None);
            Check(calls["brave"] == 1 && calls["decibel"] == 2);
        });
    }
}
