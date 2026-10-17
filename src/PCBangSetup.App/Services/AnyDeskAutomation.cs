using System.Diagnostics;
using System.Text.RegularExpressions;
using System.Windows.Automation;
using System.Runtime.InteropServices;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public static class AnyDeskAutomation
{
    public static bool IsRememberLoginLabel(string name)
    {
        string compact = string.Concat(name.Where(c => !char.IsWhiteSpace(c)));
        return new[] { "지금부터자동으로로그인", "지금부터자동로그인", "다음부터자동로그인", "앞으로자동로그인", "앞으로자동으로로그인",
            "Loginautomaticallyfromnowon", "Loginautomatically" }.Contains(compact, StringComparer.OrdinalIgnoreCase);
    }

    public static bool ContainsTarget(string text, string address)
    {
        string target = AnyDeskTarget.Normalize(address);
        if (target.Length == 0) return false;
        return Regex.IsMatch(text, "(?<![0-9])" + string.Join("[\\s-]*", target.ToCharArray()) + "(?![0-9])");
    }

    public static async Task<bool> EnableRememberLoginAsync(string executable, string address, TimeSpan timeout, CancellationToken token)
    {
        WindowsSecurity.VerifyPublisher(executable, false);
        var elapsed = Stopwatch.StartNew();
        do
        {
            token.ThrowIfCancellationRequested();
            if (await Task.Run(() => TryEnableRememberLogin(executable, address), token)) return true;
            if (elapsed.Elapsed >= timeout) return false;
            await Task.Delay(500, token);
        } while (true);
    }

    private static bool TryEnableRememberLogin(string executable, string address)
    {
        var processes = Process.GetProcessesByName("AnyDesk");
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
                        var controls = root.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>()
                            .Where(e => !e.Current.IsOffscreen).ToArray();
                        bool target = ContainsTarget(root.Current.Name, address) || controls.Any(e => e.Current.ControlType == ControlType.Text && ContainsTarget(e.Current.Name, address));
                        if (!target) continue;
                        var choices = controls.Where(e => e.Current.ControlType == ControlType.CheckBox && e.Current.IsEnabled && IsRememberLoginLabel(e.Current.Name)).ToArray();
                        if (choices.Length != 1 || !choices[0].TryGetCurrentPattern(TogglePattern.Pattern, out var pattern)) continue;
                        using var stillMatches = ProcessTools.Match(tracked);
                        if (stillMatches == null || root.Current.ProcessId != process.Id) continue;
                        var toggle = (TogglePattern)pattern;
                        if (toggle.Current.ToggleState == ToggleState.Off) toggle.Toggle();
                        return toggle.Current.ToggleState == ToggleState.On;
                    }
                }
                catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or COMException or System.ComponentModel.Win32Exception or ArgumentException)
                { /* Dialogs can disappear when authentication finishes; never guess a checkbox. */ }
        }
        finally { foreach (var process in processes) process.Dispose(); }
        return false;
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
                if (process.MainWindowHandle == IntPtr.Zero || !ProcessTools.ExecutablePath(process).Equals(executable, StringComparison.OrdinalIgnoreCase)) continue;
                var windows = AutomationElement.RootElement.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ProcessIdProperty, process.Id));
                output.Add($"AnyDesk process windows={windows.Count}");
                foreach (AutomationElement root in windows)
                {
                    var controls = root.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>().ToArray();
                    output.Add($"AnyDesk window: controls={controls.Length}; checkboxes={controls.Count(e => e.Current.ControlType == ControlType.CheckBox)}; passwordInputs={controls.Count(e => e.Current.IsPassword)}");
                    foreach (var check in controls.Where(e => Regex.IsMatch(e.Current.Name, "자동.*로그인|로그인.*자동|automatically|remember", RegexOptions.IgnoreCase)))
                        output.Add($"Login checkbox: name={check.Current.Name}; type={check.Current.ControlType.ProgrammaticName}; enabled={check.Current.IsEnabled}; visible={!check.Current.IsOffscreen}; toggle={check.TryGetCurrentPattern(TogglePattern.Pattern, out _)}");
                }
            }
        return string.Join(Environment.NewLine, output);
    }, token);
}
