using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using System.Runtime.InteropServices;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public enum RememberLoginResult { NotFound, Confirmed, RequestedUnverified }

public static class AnyDeskAutomation
{
    public static bool IsRememberLoginLabel(string name)
    {
        string compact = string.Concat(name.Where(c => !char.IsWhiteSpace(c)));
        return new[] { "지금부터자동으로로그인", "지금부터자동로그인", "다음부터자동로그인", "나중에자동로그인", "앞으로자동로그인", "앞으로자동으로로그인",
            "Loginautomaticallyfromnowon", "Loginautomatically" }.Contains(compact, StringComparer.OrdinalIgnoreCase);
    }
    public static bool IsSubmitLabel(string name) => name is "확인" or "연결" or "로그인" or "OK" or "Connect" or "Log in";
    public static bool ContainsTarget(string text, string address)
    {
        string target = AnyDeskTarget.Normalize(address);
        if (target.Length == 0) return false;
        return Regex.IsMatch(text, "(?<![0-9])" + string.Join("[\\s-]*", target.ToCharArray()) + "(?![0-9])");
    }
    public static Task<RememberLoginResult> EnableRememberLoginAsync(string executable, string address, TimeSpan timeout, CancellationToken token, bool freshDialog = false)
        => WaitForDialogAsync(executable, address, null, timeout, token, freshDialog, null);
    public static Task<RememberLoginResult> AuthenticateAsync(string executable, string address, string password, TimeSpan timeout, Action<RememberLoginResult> checkpoint, CancellationToken token, ISet<string>? existingDialogs = null)
    {
        AnyDeskTarget.ValidatePassword(password);
        return WaitForDialogAsync(executable, address, password, timeout, token, true, checkpoint, existingDialogs);
    }
    public static ISet<string> CaptureExistingDialogs(string executable)
    {
        WindowsSecurity.VerifyPublisher(executable, false);
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var process in Process.GetProcessesByName("AnyDesk"))
            using (process)
                try
                {
                    var tracked = ProcessTools.Track(process);
                    if (!tracked.Executable.Equals(executable, StringComparison.OrdinalIgnoreCase)) continue;
                    var windows = AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id));
                    foreach (AutomationElement root in windows)
                        foreach (AutomationElement element in root.FindAll(TreeScope.Descendants, Condition.TrueCondition))
                            if (IsRememberLoginLabel(element.Current.Name)) keys.Add(DialogKey(tracked, element));
                }
                catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException or System.ComponentModel.Win32Exception or ArgumentException)
                { throw new UserActionRequiredException("기존 AnyDesk 인증 창을 확인하지 못해 새 연결을 멈췄습니다. 현재 화면을 확인한 뒤 다시 시도해 주세요."); }
        return keys;
    }
    private static string DialogKey(TrackedProcess process, AutomationElement choice) => $"{process.Id}:{process.StartedUtcTicks}:{choice.Current.NativeWindowHandle}";
    private static async Task<RememberLoginResult> WaitForDialogAsync(string executable, string address, string? password, TimeSpan timeout, CancellationToken token, bool freshDialog, Action<RememberLoginResult>? checkpoint, ISet<string>? existingDialogs = null)
    {
        WindowsSecurity.VerifyPublisher(executable, false);
        var elapsed = Stopwatch.StartNew();
        do
        {
            token.ThrowIfCancellationRequested();
            var result = await Task.Run(() => TryDialog(executable, address, password, freshDialog, checkpoint, token, existingDialogs), token);
            if (result != RememberLoginResult.NotFound || elapsed.Elapsed >= timeout) return result;
            await Task.Delay(500, token);
        } while (true);
    }
    private static RememberLoginResult TryDialog(string executable, string address, string? password, bool freshDialog, Action<RememberLoginResult>? checkpoint, CancellationToken token, ISet<string>? existingDialogs)
    {
        var processes = Process.GetProcessesByName("AnyDesk");
        bool acted = false;
        try
        {
            foreach (var process in processes)
                try
                {
                    var tracked = ProcessTools.Track(process);
                    if (!tracked.Executable.Equals(executable, StringComparison.OrdinalIgnoreCase)) continue;
                    var windows = AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id));
                    foreach (AutomationElement root in windows)
                    {
                        var controls = root.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>().Where(e => !e.Current.IsOffscreen && e.Current.IsEnabled).ToArray();
                        if (!ContainsTarget(root.Current.Name, address) && !controls.Any(e => e.Current.ControlType == ControlType.Text && ContainsTarget(e.Current.Name, address))) continue;
                        var choices = controls.Where(e => IsRememberLoginLabel(e.Current.Name)).ToArray();
                        var inputs = controls.Where(e => e.Current.ControlType == ControlType.Edit && e.Current.IsPassword).ToArray();
                        var buttons = controls.Where(e => IsSubmitLabel(e.Current.Name)).ToArray();
                        if (choices.Length != 1 || inputs.Length != 1 || buttons.Length != 1) continue;
                        if (existingDialogs?.Contains(DialogKey(tracked, choices[0])) == true) continue;
                        IntPtr choice = new(choices[0].Current.NativeWindowHandle), input = new(inputs[0].Current.NativeWindowHandle), submit = new(buttons[0].Current.NativeWindowHandle);
                        using var stillMatches = ProcessTools.Match(tracked);
                        if (stillMatches == null || root.Current.ProcessId != process.Id || !AnyDeskAccessibleControls.SameAuthenticationDialog(process.Id, choice, input, submit)) continue;
                        if (password?.Length > 0 && (!inputs[0].TryGetCurrentPattern(ValuePattern.Pattern, out _) || !AnyDeskAccessibleControls.IsSubmitButton(submit))) continue;
                        token.ThrowIfCancellationRequested();
                        RememberLoginResult result;
                        if (choices[0].TryGetCurrentPattern(TogglePattern.Pattern, out var pattern))
                        {
                            var toggle = (TogglePattern)pattern;
                            acted = true;
                            if (toggle.Current.ToggleState == ToggleState.Off) toggle.Toggle();
                            result = toggle.Current.ToggleState == ToggleState.On ? RememberLoginResult.Confirmed : RememberLoginResult.RequestedUnverified;
                        }
                        else
                        {
                            // Only once in the fresh dialog created by this connection request.
                            // The custom control has no readable checked state; never claim one.
                            if (!freshDialog || !AnyDeskAccessibleControls.IsRememberCheckbox(choice)) continue;
                            acted = true;
                            if (!AnyDeskAccessibleControls.Click(choice)) throw new UserActionRequiredException("AnyDesk 자동 로그인 선택 동작을 완료하지 못했습니다. 인증 창을 확인해 주세요.");
                            result = RememberLoginResult.RequestedUnverified;
                        }
                        checkpoint?.Invoke(result);
                        if (password?.Length > 0)
                        {
                            token.ThrowIfCancellationRequested();
                            if (!AnyDeskAccessibleControls.SameAuthenticationDialog(process.Id, choice, input, submit))
                                throw new UserActionRequiredException("AnyDesk 인증 창이 바뀌어 비밀번호 전송을 멈췄습니다.");
                            ((ValuePattern)inputs[0].GetCurrentPattern(ValuePattern.Pattern)).SetValue(password);
                            token.ThrowIfCancellationRequested();
                            if (!AnyDeskAccessibleControls.IsSubmitButton(submit) || !AnyDeskAccessibleControls.Click(submit))
                                throw new UserActionRequiredException("AnyDesk 비밀번호를 입력했지만 제출을 확인하지 못했습니다. 인증 창을 확인해 주세요.");
                        }
                        return result;
                    }
                }
                catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException or System.ComponentModel.Win32Exception or ArgumentException)
                {
                    if (acted) throw new UserActionRequiredException("AnyDesk 인증 창이 바뀌었습니다. 비밀번호를 반복 제출하지 않았습니다. 현재 화면을 확인해 주세요.");
                }
        }
        finally { foreach (var process in processes) process.Dispose(); }
        return RememberLoginResult.NotFound;
    }
    public static Task<string> DiagnoseAsync(CancellationToken token) => Task.Run(() =>
    {
        var executable = ProcessTools.FindRunningAnyDesk() ?? throw new InvalidOperationException("AnyDesk is not running.");
        WindowsSecurity.VerifyPublisher(executable, false);
        var output = new List<string>();
        foreach (var process in Process.GetProcessesByName("AnyDesk"))
            using (process)
            {
                token.ThrowIfCancellationRequested();
                if (!ProcessTools.ExecutablePath(process).Equals(executable, StringComparison.OrdinalIgnoreCase)) continue;
                var windows = AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id));
                foreach (AutomationElement root in windows)
                {
                    var controls = root.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>().ToArray();
                    output.Add($"AnyDesk window: controls={controls.Length}; checkboxes={controls.Count(e => e.Current.ControlType == ControlType.CheckBox)}; passwordInputs={controls.Count(e => e.Current.IsPassword)}; defaultTarget={ContainsTarget(root.Current.Name, AnyDeskTarget.DefaultAddress) || controls.Any(e => e.Current.ControlType == ControlType.Text && ContainsTarget(e.Current.Name, AnyDeskTarget.DefaultAddress))}");
                    foreach (var check in controls.Where(e => IsRememberLoginLabel(e.Current.Name)))
                        output.Add($"Login checkbox: name={check.Current.Name}; type={check.Current.ControlType.ProgrammaticName}; enabled={check.Current.IsEnabled}; visible={!check.Current.IsOffscreen}; toggle={check.TryGetCurrentPattern(TogglePattern.Pattern, out _)}; nativeCustom={AnyDeskAccessibleControls.IsRememberCheckbox(new IntPtr(check.Current.NativeWindowHandle))}");
                    foreach (var input in controls.Where(e => e.Current.IsPassword))
                        output.Add($"Password input: valuePattern={input.TryGetCurrentPattern(ValuePattern.Pattern, out _)}");
                    foreach (var submit in controls.Where(e => IsSubmitLabel(e.Current.Name)))
                        output.Add($"Submit button: name={submit.Current.Name}; nativeCustom={AnyDeskAccessibleControls.IsSubmitButton(new IntPtr(submit.Current.NativeWindowHandle))}");
                }
            }
        return string.Join(Environment.NewLine, output);
    }, token);
}
