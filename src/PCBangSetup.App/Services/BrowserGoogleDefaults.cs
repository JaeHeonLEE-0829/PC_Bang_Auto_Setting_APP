using System.Windows.Automation;
using PCBangSetup.Core;

namespace PCBangSetup.App.Services;

public sealed partial class BrowserAutomation
{
    public Task<string> SettingsDiagnosticAsync(CancellationToken token) => Task.Run(() =>
    {
        token.ThrowIfCancellationRequested();
        string address = ReadValue(AddressBar());
        if (!BrowserSettingsRules.IsSettingsAddress(address))
        {
            string hint = Uri.TryCreate(address, UriKind.Absolute, out var location) && location.Scheme is "brave" or "chrome" && location.Host == "settings"
                ? $"internal-settings; recognizedPath=False; hasQuery={location.Query.Length > 0}; hasFragment={location.Fragment.Length > 0}"
                : $"not-recognized; length={address.Length}";
            return "Settings diagnostic stopped: " + hint;
        }
        var output = new List<string> { "Settings page verified: " + new Uri(address).AbsolutePath + "; credential fields are not read." };
        foreach (var type in new[] { ControlType.Button, ControlType.CheckBox, ControlType.Text, ControlType.RadioButton, ControlType.Edit, ControlType.Group })
            foreach (var element in Elements(Root(), type, visibleOnly: false).Where(e => BrowserSettingsRules.IsHomeToggle(e.Current.Name)))
            {
                object value = element.GetCurrentPropertyValue(TogglePattern.ToggleStateProperty, true);
                string state = value is ToggleState toggle ? toggle.ToString() : "unavailable";
                output.Add($"Home label: type={type.ProgrammaticName}; inDocument={InDocument(element)}; enabled={element.Current.IsEnabled}; state={state}; patterns={string.Join(',', element.GetSupportedPatterns().Select(p => p.ProgrammaticName))}");
                var children = element.FindAll(TreeScope.Descendants, Condition.TrueCondition).Cast<AutomationElement>().Take(20);
                foreach (var child in children)
                {
                    object childValue = child.GetCurrentPropertyValue(TogglePattern.ToggleStateProperty, true);
                    string childState = childValue is ToggleState childToggle ? childToggle.ToString() : "unavailable";
                    string label = child.Current.Name.Trim() switch { "사용 중지됨" => "disabled-status", "사용 중" => "enabled-status", "새 탭 페이지" => "new-tab-status", "" => "empty", _ => "other-redacted" };
                    output.Add($"Home child: type={child.Current.ControlType.ProgrammaticName}; label={label}; visible={!child.Current.IsOffscreen}; state={childState}; patterns={string.Join(',', child.GetSupportedPatterns().Select(p => p.ProgrammaticName))}");
                }
            }
        foreach (var radio in Elements(Root(), ControlType.RadioButton, visibleOnly: false).Where(InDocument))
        {
            int edits = Elements(radio, ControlType.Edit, visibleOnly: false).Count();
            string label = BrowserSettingsRules.IsHomeRadio(radio.Current.AutomationId, radio.Current.Name) ? "custom-home" : radio.Current.Name.Trim() is "새 탭 페이지" ? "new-tab" : "other-redacted";
            output.Add($"Radio: label={label}; edits={edits}; selected={RadioSelected(radio)}; patterns={string.Join(',', radio.GetSupportedPatterns().Select(p => p.ProgrammaticName))}");
        }
        foreach (var input in Elements(Root(), ControlType.Edit, visibleOnly: false).Where(e => InDocument(e) && !e.Current.IsPassword))
        {
            bool homeLabel = BrowserSettingsRules.IsHomeInput(input.Current.AutomationId, input.Current.Name, input.Current.LabeledBy?.Current.Name ?? "");
            output.Add($"Edit: homeLabel={homeLabel}; googleHome={homeLabel && BrowserSettingsRules.IsGoogleHome(ReadValue(input))}; visible={!input.Current.IsOffscreen}; enabled={input.Current.IsEnabled}; patterns={string.Join(',', input.GetSupportedPatterns().Select(p => p.ProgrammaticName))}");
            if (!BrowserSettingsRules.IsHomeInput(input.Current.AutomationId, input.Current.Name, input.Current.LabeledBy?.Current.Name ?? "")) continue;
            var parent = TreeWalker.ControlViewWalker.GetParent(input);
            for (int depth = 0; parent != null && depth < 5; depth++, parent = TreeWalker.ControlViewWalker.GetParent(parent))
            {
                output.Add($"Home edit ancestor: depth={depth}; type={parent.Current.ControlType.ProgrammaticName}; radios={Elements(parent, ControlType.RadioButton, visibleOnly: false).Count()}; edits={Elements(parent, ControlType.Edit, visibleOnly: false).Count()}");
                if (parent.Current.ControlType == ControlType.Document) break;
            }
        }
        output.Add($"Resolved home: toggle={HomeToggle() is { } resolvedToggle && ToggleOn(resolvedToggle)}; radio={HomeRadio() is { } resolvedRadio && RadioSelected(resolvedRadio)}; input={HomeInput() is { } resolvedInput && BrowserSettingsRules.IsGoogleHome(ReadValue(resolvedInput))}");
        foreach (var combo in Elements(Root(), ControlType.ComboBox, visibleOnly: false).Where(InDocument))
            output.Add($"Search combo: normalLabel={BrowserSettingsRules.IsNormalSearchCombo(combo.Current.Name)}; googleSelected={ComboIsGoogle(combo)}; patterns={string.Join(',', combo.GetSupportedPatterns().Select(p => p.ProgrammaticName))}");
        output.Add($"Google radio found={GoogleRadio() != null}");
        output.Add($"Search dialog: cancel={SettingsControl(ControlType.Button, e => e.Current.AutomationId == "cancelButton" || e.Current.Name.Trim() is "취소" or "Cancel") != null}; save={SettingsControl(ControlType.Button, e => e.Current.AutomationId == "setAsDefaultButton" || e.Current.Name.Trim() is "기본값으로 설정" or "기본으로 설정" or "Set as default") != null}");
        return string.Join(Environment.NewLine, output);
    }, token);

    private string CurrentTabAddress()
    {
        string raw = ReadValue(AddressBar());
        return BrowserSettingsRules.IsSettingsAddress(raw) ? raw : Address(false);
    }

    private void RequireSettings(string page)
    {
        if (!BrowserSettingsRules.IsSettingsAddress(ReadValue(AddressBar()), page))
            throw new UserActionRequiredException("전용 Brave의 설정 주소를 확인하지 못해 변경을 멈췄습니다. 설정 탭에서 다시 확인해 주세요.");
    }

    private async Task SettingsPageAsync(string page, CancellationToken token)
    {
        // The WebUI search dialog traps focus; close its own Cancel control before
        // navigating so subsequent key input cannot be captured by the modal.
        if (await Task.Run(() => BrowserSettingsRules.IsSettingsAddress(ReadValue(AddressBar()), "/search/defaultSearch"), token))
        {
            await Task.Run(() =>
            {
                var cancel = SettingsControl(ControlType.Button, e => e.Current.AutomationId == "cancelButton" || e.Current.Name.Trim() is "취소" or "Cancel");
                if (cancel != null) ActivateSettingsButton(cancel, "/search/defaultSearch", token);
            }, token);
            await Task.Delay(250, token);
        }
        await NavigateAsync("brave://settings" + page, token);
        for (int attempt = 0; attempt < 16; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (await Task.Run(() => BrowserSettingsRules.IsSettingsAddress(ReadValue(AddressBar()), page), token)) return;
            await Task.Delay(250, token);
        }
        throw new UserActionRequiredException("Brave 설정 페이지를 확인하지 못했습니다. 전용 브라우저를 표시한 뒤 다시 확인해 주세요.");
    }

    private AutomationElement? SettingsControl(ControlType type, Func<AutomationElement, bool> match) =>
        Elements(Root(), type, visibleOnly: false).FirstOrDefault(e => InDocument(e) && match(e));

    private Task<AutomationElement?> WaitSettingsControlAsync(ControlType type, Func<AutomationElement, bool> match, CancellationToken token) =>
        WaitSettingsControlAsync(() => SettingsControl(type, match), token);

    private async Task<AutomationElement?> WaitSettingsControlAsync(Func<AutomationElement?> read, CancellationToken token)
    {
        for (int attempt = 0; attempt < 12; attempt++)
        {
            token.ThrowIfCancellationRequested();
            var element = await Task.Run(read, token);
            if (element != null) return element;
            await Task.Delay(200, token);
        }
        return null;
    }

    private static bool RadioSelected(AutomationElement element) => element.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern)
        && ((SelectionItemPattern)pattern).Current.IsSelected;
    private static bool ToggleOn(AutomationElement element) => element.TryGetCurrentPattern(TogglePattern.Pattern, out var pattern)
        && ((TogglePattern)pattern).Current.ToggleState == ToggleState.On;

    private void SelectSettingsRadio(AutomationElement radio, string page, CancellationToken token)
    {
        RequireSettings(page); token.ThrowIfCancellationRequested();
        if (RadioSelected(radio)) return;
        if (!radio.Current.IsEnabled || !radio.TryGetCurrentPattern(SelectionItemPattern.Pattern, out var pattern))
            throw new UserActionRequiredException("Brave 설정 항목을 자동 선택할 수 없습니다. 해당 설정을 직접 선택한 뒤 다시 확인해 주세요.");
        if (radio.Current.ControlType == ControlType.RadioButton)
        {
            // UIA Select can return without Chromium dispatching the setting's change event.
            // Activate this observed radio natively, then let the flow reload and verify persistence.
            Focus(radio); RequireSettings(page); token.ThrowIfCancellationRequested(); Press(0x20);
        }
        else ((SelectionItemPattern)pattern).Select();
    }

    private void ActivateSettingsButton(AutomationElement button, string page, CancellationToken token)
    {
        RequireSettings(page); token.ThrowIfCancellationRequested();
        if (!button.Current.IsEnabled) throw new UserActionRequiredException("Brave 설정 버튼이 비활성 상태입니다. 매장 정책과 브라우저 설정을 확인해 주세요.");
        Focus(button); RequireSettings(page); token.ThrowIfCancellationRequested(); Press(0x20);
    }

    private AutomationElement? LabelledHomeRadio() => SettingsControl(ControlType.RadioButton,
        e => BrowserSettingsRules.IsHomeRadio(e.Current.AutomationId, e.Current.Name));
    private AutomationElement? HomeRadio()
    {
        var labelled = LabelledHomeRadio();
        if (labelled != null) return labelled;
        var input = HomeInput();
        if (input == null) return null;
        var parent = TreeWalker.ControlViewWalker.GetParent(input);
        for (int depth = 0; parent != null && depth < 5; depth++, parent = TreeWalker.ControlViewWalker.GetParent(parent))
        {
            if (parent.Current.ControlType == ControlType.Document) break;
            var radios = Elements(parent, ControlType.RadioButton, visibleOnly: false).ToArray();
            var inputs = Elements(parent, ControlType.Edit, visibleOnly: false).ToArray();
            int homeInputs = inputs.Count(e => !e.Current.IsPassword && BrowserSettingsRules.IsHomeInput(e.Current.AutomationId, e.Current.Name, e.Current.LabeledBy?.Current.Name ?? ""));
            if (BrowserSettingsRules.CanAssociateHomeChoice(radios.Length, homeInputs, inputs.Length)) return radios[0];
            if (radios.Length > 1) break;
        }
        return null;
    }
    // Chromium can label a surrounding Group and expose its actual switch unnamed.
    // Associate only the single readable switch in that exact home-button group.
    private AutomationElement? HomeToggle()
    {
        var root = Root(); var matches = new List<AutomationElement>();
        foreach (var type in new[] { ControlType.Button, ControlType.CheckBox })
            matches.AddRange(Elements(root, type, visibleOnly: false).Where(e => InDocument(e) &&
                BrowserSettingsRules.IsHomeToggle(e.Current.Name) && e.TryGetCurrentPattern(TogglePattern.Pattern, out _)));
        foreach (var group in Elements(root, ControlType.Group, visibleOnly: false).Where(e => InDocument(e) && BrowserSettingsRules.IsHomeToggle(e.Current.Name)))
        {
            var toggles = group.FindAll(TreeScope.Descendants, new OrCondition(
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox)))
                .Cast<AutomationElement>().Where(e => e.TryGetCurrentPattern(TogglePattern.Pattern, out _)).ToArray();
            if (toggles.Length == 1 && BrowserSettingsRules.IsHomeToggle(toggles[0].Current.Name, group.Current.Name, toggles.Length)) matches.Add(toggles[0]);
        }
        var unique = matches.DistinctBy(e => string.Join(':', e.GetRuntimeId())).ToArray();
        return unique.Length == 1 ? unique[0] : null;
    }
    private AutomationElement? HomeInput()
    {
        var labelled = Elements(Root(), ControlType.Edit, visibleOnly: false).Where(e => InDocument(e) && !e.Current.IsPassword &&
            BrowserSettingsRules.IsHomeInput(e.Current.AutomationId, e.Current.Name, e.Current.LabeledBy?.Current.Name ?? "")).ToArray();
        if (labelled.Length > 0) return labelled.Length == 1 ? labelled[0] : null;
        var radio = LabelledHomeRadio();
        var nested = radio == null ? null : Elements(radio, ControlType.Edit, visibleOnly: false).FirstOrDefault(e => !e.Current.IsPassword);
        return nested;
    }

    private async Task<bool> ReadGoogleHomeAsync(CancellationToken token)
    {
        await SettingsPageAsync("/appearance", token);
        await WaitSettingsControlAsync(HomeToggle, token);
        return await Task.Run(() =>
        {
            RequireSettings("/appearance");
            var toggle = HomeToggle();
            var radio = HomeRadio(); var input = HomeInput();
            return toggle != null && ToggleOn(toggle) && radio != null && RadioSelected(radio) && input != null && BrowserSettingsRules.IsGoogleHome(ReadValue(input));
        }, token);
    }

    private async Task SetGoogleHomeAsync(CancellationToken token)
    {
        await Task.Run(() =>
        {
            RequireSettings("/appearance");
            var toggle = HomeToggle();
            if (toggle == null || !toggle.TryGetCurrentPattern(TogglePattern.Pattern, out var pattern))
                throw new UserActionRequiredException("Brave의 ‘홈 버튼 표시’ 항목을 확인하지 못했습니다. 전용 Brave 설정에서 확인해 주세요.");
            if (((TogglePattern)pattern).Current.ToggleState == ToggleState.Off)
            { token.ThrowIfCancellationRequested(); ((TogglePattern)pattern).Toggle(); }
        }, token);
        var radio = await WaitSettingsControlAsync(HomeRadio, token)
            ?? throw new UserActionRequiredException("Brave의 맞춤 홈페이지 항목을 확인하지 못했습니다.");
        await Task.Run(() => SelectSettingsRadio(radio, "/appearance", token), token);
        await Task.Delay(200, token);
        await Task.Run(() =>
        {
            RequireSettings("/appearance");
            var input = HomeInput() ?? throw new UserActionRequiredException("Brave 홈페이지 주소 입력란을 확인하지 못했습니다.");
            if (!input.Current.IsEnabled || input.Current.IsPassword) throw new UserActionRequiredException("홈페이지 주소를 변경할 수 없습니다. 매장 설정 정책을 확인해 주세요.");
            Focus(input); RequireSettings("/appearance"); token.ThrowIfCancellationRequested();
            KeyChord(0x11, 0x41); TypeLiteral(BrowserSettingsRules.GoogleHome, input); Press(0x0D);
        }, token);
        await Task.Delay(350, token);
    }

    private AutomationElement? GoogleRadio()
    {
        var direct = SettingsControl(ControlType.RadioButton, e => BrowserSettingsRules.IsGoogleChoice(e.Current.Name) ||
            BrowserSettingsRules.IsGoogleChoice(e.Current.LabeledBy?.Current.Name ?? ""));
        if (direct != null) return direct;
        var matches = new List<AutomationElement>();
        foreach (var type in new[] { ControlType.Group, ControlType.Text })
            foreach (var label in Elements(Root(), type, visibleOnly: false).Where(e => InDocument(e) && BrowserSettingsRules.IsGoogleChoice(e.Current.Name)))
            {
                var parent = type == ControlType.Group ? label : TreeWalker.ControlViewWalker.GetParent(label);
                for (int depth = 0; parent != null && depth < 5; depth++, parent = TreeWalker.ControlViewWalker.GetParent(parent))
                {
                    if (parent.Current.ControlType == ControlType.Document) break;
                    var radios = Elements(parent, ControlType.RadioButton, visibleOnly: false).ToArray();
                    if (radios.Length == 1) { matches.Add(radios[0]); break; }
                    if (radios.Length > 1) break;
                }
            }
        var unique = matches.DistinctBy(e => string.Join(':', e.GetRuntimeId())).ToArray();
        return unique.Length == 1 ? unique[0] : null;
    }
    private AutomationElement? NormalSearchCombo() => SettingsControl(ControlType.ComboBox, e => BrowserSettingsRules.IsNormalSearchCombo(e.Current.Name));
    private static bool ComboIsGoogle(AutomationElement combo) => combo.TryGetCurrentPattern(SelectionPattern.Pattern, out var pattern)
        && ((SelectionPattern)pattern).Current.GetSelection() is { Length: 1 } selected && BrowserSettingsRules.IsGoogleChoice(selected[0].Current.Name);

    private async Task<bool> OpenSearchChoiceAsync(CancellationToken token)
    {
        await NavigateAsync("brave://settings/search/defaultSearch", token);
        for (int attempt = 0; attempt < 24; attempt++)
        {
            token.ThrowIfCancellationRequested();
            if (await Task.Run(() => BrowserSettingsRules.IsSettingsAddress(ReadValue(AddressBar()), "/search/defaultSearch") && GoogleRadio() != null, token)) return true;
            await Task.Delay(250, token);
        }
        // Older Brave versions expose the normal-window provider as a combo box.
        await SettingsPageAsync("/search", token);
        await WaitSettingsControlAsync(ControlType.ComboBox, e => BrowserSettingsRules.IsNormalSearchCombo(e.Current.Name), token);
        return false;
    }

    private async Task<bool> ReadGoogleSearchAsync(CancellationToken token)
    {
        bool dialog = await OpenSearchChoiceAsync(token);
        return await Task.Run(() =>
        {
            RequireSettings(dialog ? "/search/defaultSearch" : "/search");
            if (!dialog) { var combo = NormalSearchCombo(); return combo != null && ComboIsGoogle(combo); }
            var radio = GoogleRadio(); bool selected = radio != null && RadioSelected(radio);
            var cancel = SettingsControl(ControlType.Button, e => e.Current.AutomationId == "cancelButton" || e.Current.Name.Trim() is "취소" or "Cancel");
            if (cancel != null) ActivateSettingsButton(cancel, "/search/defaultSearch", token);
            return selected;
        }, token);
    }

    private async Task SetGoogleSearchAsync(CancellationToken token)
    {
        bool dialog = await OpenSearchChoiceAsync(token);
        if (dialog)
        {
            await Task.Run(() =>
            {
                var radio = GoogleRadio() ?? throw new UserActionRequiredException("Google 검색엔진 항목을 확인하지 못했습니다.");
                SelectSettingsRadio(radio, "/search/defaultSearch", token);
            }, token);
            await Task.Delay(200, token);
            await Task.Run(() =>
            {
                var save = SettingsControl(ControlType.Button, e => e.Current.AutomationId == "setAsDefaultButton" ||
                    e.Current.Name.Trim() is "기본값으로 설정" or "기본으로 설정" or "기본 검색엔진으로 설정" or "Set as default")
                    ?? throw new UserActionRequiredException("검색엔진의 기본값 저장 버튼을 확인하지 못했습니다.");
                ActivateSettingsButton(save, "/search/defaultSearch", token);
            }, token);
        }
        else
        {
            await Task.Run(() =>
            {
                RequireSettings("/search");
                var combo = NormalSearchCombo() ?? throw new UserActionRequiredException("일반 창의 검색엔진 선택란을 확인하지 못했습니다.");
                if (!combo.TryGetCurrentPattern(ExpandCollapsePattern.Pattern, out var expand))
                    throw new UserActionRequiredException("검색엔진 선택란을 자동으로 펼칠 수 없습니다.");
                token.ThrowIfCancellationRequested(); ((ExpandCollapsePattern)expand).Expand();
            }, token);
            var choice = await WaitSettingsControlAsync(ControlType.ListItem, e => BrowserSettingsRules.IsGoogleChoice(e.Current.Name), token)
                ?? throw new UserActionRequiredException("Google 검색엔진 선택 항목을 확인하지 못했습니다.");
            await Task.Run(() => SelectSettingsRadio(choice, "/search", token), token);
        }
        await Task.Delay(350, token);
    }

    public async Task ConfigureGoogleDefaultsAsync(CancellationToken token)
    {
        await EnsureTabAsync(BrowserTabPurpose.Settings, token);
        try { await GoogleDefaultsFlow.EnsureAsync(ReadGoogleHomeAsync, SetGoogleHomeAsync, ReadGoogleSearchAsync, SetGoogleSearchAsync, token); }
        catch (Exception ex) when (ex is ElementNotAvailableException or InvalidOperationException or System.Runtime.InteropServices.COMException)
        { throw new UserActionRequiredException("Brave 설정 화면이 전환되어 적용 여부를 확인하지 못했습니다. 설정 탭을 표시한 뒤 다시 확인해 주세요."); }
        report?.Invoke("전용 Brave의 Google 홈페이지와 일반 창 주소창 검색엔진을 확인했습니다.");
    }
}
