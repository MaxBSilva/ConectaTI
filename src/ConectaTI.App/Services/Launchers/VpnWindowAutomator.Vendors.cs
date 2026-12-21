using System.Windows.Automation;

namespace ConectaTI.App.Services.Launchers;

public sealed partial class VpnWindowAutomator
{
    private async Task<VpnUiAutomationOutcome> AutomateDrayTekSmartVpnCoreAsync(
        IReadOnlyList<string> profileCandidates,
        VpnLoginCredential? manualCredential,
        bool allowElevationEscalation,
        CancellationToken ct)
    {
        string[] drayTekProcs = ["SmartVPNClient", "SmartVPN"];
        string[] drayTekTitles = ["DrayTek", "Smart VPN"];

        IntPtr hwnd = IntPtr.Zero;
        IReadOnlyList<AutomationElement> roots = Array.Empty<AutomationElement>();
        var controlsReady = false;

        for (var attempt = 0; attempt < 22 && !ct.IsCancellationRequested; attempt++)
        {
            hwnd = FindCandidateWindow(drayTekProcs, drayTekTitles, includeHiddenWindows: attempt < 5);
            if (hwnd != IntPtr.Zero)
            {
                if (allowElevationEscalation && VpnElevationBridge.IsWindowHigherElevationThanCurrentProcess(hwnd))
                {
                    return await VpnElevationBridge.RunElevatedAutomationViaHelperAsync(
                        VpnAutomationVendorKind.DrayTekSmartVpn,
                        profileCandidates,
                        manualCredential,
                        _logger,
                        ct);
                }

                RestoreAndFocusWindow(hwnd);
                roots = WakeAndCollectSearchRoots(hwnd, isChromiumBased: false);

                var combos = FindAllAcrossRoots(roots, ControlType.ComboBox);
                var buttons = FindAllAcrossRoots(roots, ControlType.Button);
                if (combos.Count > 0 || buttons.Count > 0)
                {
                    controlsReady = true;
                    break;
                }
            }

            await Task.Delay(250, ct);
        }

        if (hwnd == IntPtr.Zero || roots.Count == 0)
            return new VpnUiAutomationOutcome(false, false, false, false, false);

        if (!controlsReady)
            return new VpnUiAutomationOutcome(true, false, false, false, false);

        if (IsDrayTekAlreadyConnected(roots))
        {
            return new VpnUiAutomationOutcome(
                WindowFound: true,
                ProfileSelected: false,
                CredentialsFilled: false,
                ConnectInvoked: false,
                AlreadyConnected: true,
                DetailMessage: L.Text("O DrayTek Smart VPN Client já possui uma VPN conectada."));
        }

        var profileSelected = false;
        string? matchedProfile = null;
        if (profileCandidates.Count > 0)
        {
            (profileSelected, matchedProfile) = await TrySelectMatchingProfileInComboBoxAsync(roots, hwnd, profileCandidates, ct);
            if (profileSelected)
            {
                await Task.Delay(200, ct);
                roots = WakeAndCollectSearchRoots(hwnd, isChromiumBased: false);
            }
        }

        var connectInvoked = await TryActivateDrayTekConnectToggleAsync(hwnd, roots, ct);
        var credsFilled = false;

        if (manualCredential is { HasAnyValue: true })
        {
            for (var waitAttempt = 0; waitAttempt < 8 && !ct.IsCancellationRequested; waitAttempt++)
            {
                await Task.Delay(250, ct);
                var dialogHwnd = FindModalDialogForProcesses(drayTekProcs, hwnd);
                var targetHwnd = dialogHwnd != IntPtr.Zero ? dialogHwnd : hwnd;
                var dialogRoots = WakeAndCollectSearchRoots(targetHwnd, isChromiumBased: false);
                var (userEdit, passEdit) = FindUsernameAndPasswordEdits(dialogRoots);
                if (userEdit is null && passEdit is null)
                    continue;

                if (FillOnlyEmptyCredentials(targetHwnd, userEdit, passEdit, manualCredential))
                {
                    credsFilled = true;
                    await Task.Delay(120, ct);
                    await TryActivateConnectButtonAsync(
                        targetHwnd,
                        dialogRoots,
                        isChromiumBased: false,
                        includeKeywords: ["ligar", "conectar", "connect", "ok", "entrar", "login"],
                        excludeKeywords: ["desligar", "desconectar", "disconnect", "cancelar", "cancel"],
                        ct);
                    break;
                }
            }
        }

        return new VpnUiAutomationOutcome(
            WindowFound: true,
            ProfileSelected: profileSelected,
            CredentialsFilled: credsFilled,
            ConnectInvoked: connectInvoked,
            AlreadyConnected: false,
            SelectedProfileName: matchedProfile);
    }

    private async Task<VpnUiAutomationOutcome> AutomateOpenVpnConnectCoreAsync(
        IReadOnlyList<string> profileCandidates,
        VpnLoginCredential? manualCredential,
        bool allowElevationEscalation,
        CancellationToken ct)
    {
        string[] ovpnProcs = ["OpenVPNConnect"];
        string[] ovpnTitles = ["OpenVPN Connect"];

        IntPtr hwnd = IntPtr.Zero;
        IReadOnlyList<AutomationElement> roots = Array.Empty<AutomationElement>();
        var controlsReady = false;

        for (var attempt = 0; attempt < 24 && !ct.IsCancellationRequested; attempt++)
        {
            hwnd = FindCandidateWindow(ovpnProcs, ovpnTitles, includeHiddenWindows: attempt < 5);
            if (hwnd != IntPtr.Zero)
            {
                if (allowElevationEscalation && VpnElevationBridge.IsWindowHigherElevationThanCurrentProcess(hwnd))
                {
                    return await VpnElevationBridge.RunElevatedAutomationViaHelperAsync(
                        VpnAutomationVendorKind.OpenVpnConnect,
                        profileCandidates,
                        manualCredential,
                        _logger,
                        ct);
                }

                RestoreAndFocusWindow(hwnd);
                roots = WakeAndCollectSearchRoots(hwnd, isChromiumBased: true);

                var buttons = FindAllAcrossRoots(roots, ControlType.Button);
                var edits = FindAllAcrossRoots(roots, ControlType.Edit);
                var texts = FindAllAcrossRoots(roots, ControlType.Text);
                if (buttons.Count > 0 || edits.Count > 0 || texts.Count > 3)
                {
                    controlsReady = true;
                    break;
                }
            }

            await Task.Delay(250, ct);
        }

        if (hwnd == IntPtr.Zero || roots.Count == 0)
            return new VpnUiAutomationOutcome(false, false, false, false, false);

        if (!controlsReady)
            return new VpnUiAutomationOutcome(true, false, false, false, false);

        var profileSelected = false;
        var connectInvoked = false;
        string? matchedProfile = null;

        // Se houver candidatos de perfil, tenta localizar o toggle correspondente na lista Electron do OpenVPN Connect (somente se desligado)
        if (profileCandidates.Count > 0)
        {
            var (foundCard, alreadyOn, cardProfile, toggled) = TryToggleMatchingOpenVpnConnectProfile(hwnd, roots, profileCandidates);
            if (alreadyOn)
            {
                return new VpnUiAutomationOutcome(
                    WindowFound: true,
                    ProfileSelected: true,
                    CredentialsFilled: false,
                    ConnectInvoked: false,
                    AlreadyConnected: true,
                    DetailMessage: L.Text("O OpenVPN Connect já possui esta VPN conectada."),
                    SelectedProfileName: cardProfile);
            }

            if (foundCard)
            {
                profileSelected = true;
                matchedProfile = cardProfile;
                connectInvoked = toggled;
                if (toggled)
                    await Task.Delay(250, ct);
                roots = WakeAndCollectSearchRoots(hwnd, isChromiumBased: true);
            }
        }

        var credsFilled = false;
        if (manualCredential is { HasAnyValue: true })
        {
            var (userEdit, passEdit) = FindUsernameAndPasswordEdits(roots);
            if (FillOnlyEmptyCredentials(hwnd, userEdit, passEdit, manualCredential))
            {
                credsFilled = true;
                await Task.Delay(120, ct);
                if (!connectInvoked)
                {
                    connectInvoked = await TryActivateConnectButtonAsync(
                        hwnd,
                        roots,
                        isChromiumBased: true,
                        includeKeywords: ["connect", "conectar", "signin", "login", "ok", "entrar"],
                        excludeKeywords: ["disconnect", "desconectar", "cancel", "cancelar"],
                        ct);
                }
            }
        }

        return new VpnUiAutomationOutcome(
            WindowFound: true,
            ProfileSelected: profileSelected,
            CredentialsFilled: credsFilled,
            ConnectInvoked: connectInvoked,
            AlreadyConnected: false,
            SelectedProfileName: matchedProfile);
    }

    private static bool IsDrayTekAlreadyConnected(IReadOnlyList<AutomationElement> roots)
    {
        if (FindButtonByKeywords(roots, ["desligar", "disconnect", "desconectar"]) is not null)
            return true;

        var texts = FindAllAcrossRoots(roots, ControlType.Text);
        foreach (var t in texts)
        {
            try
            {
                var norm = VpnClientLauncherService.CompactNormalize(t.Current.Name);
                if (norm.Contains("semligacao", StringComparison.Ordinal) ||
                    norm.Contains("notconnected", StringComparison.Ordinal) ||
                    norm.Contains("disconnected", StringComparison.Ordinal) ||
                    norm.Contains("desconectado", StringComparison.Ordinal))
                {
                    return false;
                }

                if (norm.Contains("estadoligado", StringComparison.Ordinal) ||
                    norm.Contains("statusconnected", StringComparison.Ordinal) ||
                    norm.Equals("ligado", StringComparison.Ordinal) ||
                    norm.Equals("connected", StringComparison.Ordinal))
                {
                    return true;
                }
            }
            catch { }
        }

        return false;
    }

    private static async Task<bool> TryActivateDrayTekConnectToggleAsync(
        IntPtr hwnd,
        IReadOnlyList<AutomationElement> roots,
        CancellationToken ct)
    {
        // DrayTek 5.x usa botão ou switch "Ligar" / "Connect" (que pode expor TogglePattern ou InvokePattern)
        var candidates = FindAllAcrossRoots(roots, ControlType.Button)
            .Concat(FindAllAcrossRoots(roots, ControlType.CheckBox));

        foreach (var ctrl in candidates)
        {
            try
            {
                if (!ctrl.Current.IsEnabled || ctrl.Current.IsOffscreen)
                    continue;

                var norm = VpnClientLauncherService.CompactNormalize(ctrl.Current.Name);
                if (norm.Contains("desligar", StringComparison.Ordinal) ||
                    norm.Contains("disconnect", StringComparison.Ordinal) ||
                    norm.Contains("desconectar", StringComparison.Ordinal))
                {
                    continue;
                }

                if (!norm.Equals("ligar", StringComparison.Ordinal) &&
                    !norm.Equals("connect", StringComparison.Ordinal) &&
                    !norm.Equals("conectar", StringComparison.Ordinal))
                {
                    continue;
                }

                if (ctrl.TryGetCurrentPattern(TogglePattern.Pattern, out var rawToggle))
                {
                    var toggle = (TogglePattern)rawToggle;
                    if (toggle.Current.ToggleState == ToggleState.On)
                        return false;
                    toggle.Toggle();
                    return true;
                }

                if (TryInvokeButton(ctrl))
                    return true;

                if (TryClickElementBoundsInsideWindow(hwnd, ctrl))
                    return true;
            }
            catch { }
        }

        return await TryActivateConnectButtonAsync(
            hwnd,
            roots,
            isChromiumBased: false,
            includeKeywords: ["ligar", "conectar", "connect"],
            excludeKeywords: ["desligar", "desconectar", "disconnect", "cancelar", "cancel"],
            ct);
    }

    private static (bool FoundCard, bool AlreadyOn, string? ProfileName, bool Toggled) TryToggleMatchingOpenVpnConnectProfile(
        IntPtr hwnd,
        IReadOnlyList<AutomationElement> roots,
        IReadOnlyList<string> profileCandidates)
    {
        var containers = FindAllAcrossRoots(roots, ControlType.ListItem)
            .Concat(FindAllAcrossRoots(roots, ControlType.Group))
            .ToList();

        foreach (var container in containers)
        {
            try
            {
                if (container.Current.IsOffscreen)
                    continue;

                var matchedCandidate = FindMatchingCandidateInSubtree(container, profileCandidates);
                if (matchedCandidate is null)
                    continue;

                var toggles = container.FindAll(
                    TreeScope.Descendants,
                    new OrCondition(
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
                        new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.CheckBox)));

                for (var i = 0; i < toggles.Count; i++)
                {
                    var ctrl = toggles[i];
                    if (!ctrl.Current.IsEnabled || ctrl.Current.IsOffscreen)
                        continue;

                    if (ctrl.TryGetCurrentPattern(TogglePattern.Pattern, out var rawToggle))
                    {
                        var toggle = (TogglePattern)rawToggle;
                        if (toggle.Current.ToggleState == ToggleState.On)
                            return (true, true, matchedCandidate, false);

                        toggle.Toggle();
                        return (true, false, matchedCandidate, true);
                    }

                    var btnNorm = VpnClientLauncherService.CompactNormalize(ctrl.Current.Name);
                    if (btnNorm.Contains("disconnect", StringComparison.Ordinal) ||
                        btnNorm.Contains("desconectar", StringComparison.Ordinal))
                    {
                        return (true, true, matchedCandidate, false);
                    }

                    if (btnNorm.Equals("connect", StringComparison.Ordinal) ||
                        btnNorm.Equals("conectar", StringComparison.Ordinal))
                    {
                        var invoked = TryInvokeButton(ctrl) || TryClickElementBoundsInsideWindow(hwnd, ctrl);
                        return (true, false, matchedCandidate, invoked);
                    }
                }
            }
            catch { }
        }

        return (false, false, null, false);
    }

    private static string? FindMatchingCandidateInSubtree(AutomationElement container, IReadOnlyList<string> profileCandidates)
    {
        try
        {
            var containerName = container.Current.Name;
            foreach (var candidate in profileCandidates)
            {
                if (ProfileNamesMatch(containerName, candidate))
                    return candidate;
            }

            var texts = container.FindAll(
                TreeScope.Descendants,
                new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));

            for (var i = 0; i < texts.Count; i++)
            {
                var text = texts[i].Current.Name;
                if (string.IsNullOrWhiteSpace(text))
                    continue;

                foreach (var candidate in profileCandidates)
                {
                    if (ProfileNamesMatch(text, candidate))
                        return candidate;
                }
            }
        }
        catch { }

        return null;
    }

    private static bool FillOnlyEmptyCredentials(
        IntPtr hwnd,
        AutomationElement? userEdit,
        AutomationElement? passEdit,
        VpnLoginCredential manualCredential)
    {
        var filled = false;
        if (userEdit is not null && !string.IsNullOrWhiteSpace(manualCredential.FormattedUsername))
        {
            var existingUser = TryGetElementText(userEdit);
            if (string.IsNullOrWhiteSpace(existingUser) && TrySetElementValue(hwnd, userEdit, manualCredential.FormattedUsername))
                filled = true;
        }

        if (passEdit is not null && !string.IsNullOrEmpty(manualCredential.Password))
        {
            var existingPass = TryGetElementText(passEdit);
            if (string.IsNullOrEmpty(existingPass) && TrySetElementValue(hwnd, passEdit, manualCredential.Password))
                filled = true;
        }

        return filled;
    }
}
