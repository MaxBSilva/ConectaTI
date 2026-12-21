using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using ConectaTI.App.Models;

namespace ConectaTI.App.Services.Launchers;

public enum VpnUnreachableDecision
{
    Cancel = 0,
    OpenVpn = 1,
    ConnectAnyway = 2
}

/// <summary>
/// Credencial manual transitória em memória para acionamento de VPNs.
/// ToString omite intencionalmente a senha para nunca vazar em logs ou diagnósticos.
/// </summary>
public sealed record VpnLoginCredential(string Username, string Domain, string Password)
{
    public string FormattedUsername => string.IsNullOrWhiteSpace(Domain)
        ? (Username ?? string.Empty).Trim()
        : $"{Domain.Trim()}\\{(Username ?? string.Empty).Trim()}";

    public bool HasAnyValue => !string.IsNullOrWhiteSpace(FormattedUsername) || !string.IsNullOrEmpty(Password);

    public override string ToString() => $"VpnLoginCredential(User={Username}, Domain={Domain})";
}

public sealed record DiscoveredVpnProfile(
    string ProfileName,
    string SuggestedApp,
    string? SuggestedServer = null,
    string? SourceDetail = null,
    string? ConfiguredUsername = null)
{
    public string MenuHeader => string.IsNullOrWhiteSpace(SuggestedServer)
        ? $"{ProfileName}  —  {SuggestedApp}"
        : $"{ProfileName}  —  {SuggestedApp} ({SuggestedServer})";

    public string SecondarySubtitle => string.IsNullOrWhiteSpace(SuggestedServer)
        ? SuggestedApp
        : $"{SuggestedApp} • {SuggestedServer}";
}

public sealed record VpnLaunchResolution(
    bool Found,
    string DisplayClientName,
    string TargetPathOrUri,
    IReadOnlyList<string> Arguments,
    bool UseShellExecute,
    bool IsWindowsNativeFallback,
    string? HintMessage = null,
    bool PassedCredentialsDirectly = false,
    string? MatchedProfileName = null,
    VpnAutomationVendorKind AutomationVendor = VpnAutomationVendorKind.None,
    string? StandardInputPayload = null)
{
    // Sobrescreve ToString para garantir que StandardInputPayload e senhas em Arguments nunca apareçam em logs
    public override string ToString() => $"VpnLaunchResolution(Found={Found}, Client={DisplayClientName}, Profile={MatchedProfileName})";
}

public sealed record VpnLaunchOutcome(
    bool Started,
    bool UsedWindowsFallback,
    string ClientDisplayName,
    string StatusMessage,
    string? ErrorMessage = null,
    bool PassedCredentialsDirectly = false,
    string? MatchedProfileName = null,
    bool UiAutomationHandled = false);

/// <summary>
/// Localiza, descobre perfis locais, restaura janelas minimizadas na bandeja e aciona cada família de VPN
/// conforme sua mecânica real no Windows (CLI nativa, pipe stdin, IPC .ovpn, UAC ou Windows UI Automation).
/// </summary>
public sealed partial class VpnClientLauncherService
{
    public const string WindowsVpnSettingsUri = "ms-settings:network-vpn";
    private const int ErrorElevationRequired = 740;

    public static IReadOnlyList<string> CommonVpnClientPresets { get; } =
    [
        "FortiClient",
        "DrayTek Smart VPN Client",
        "OpenVPN GUI",
        "OpenVPN Connect",
        "OpenConnect GUI",
        "Radmin VPN",
        "Cisco Secure Client (AnyConnect)",
        "SonicWall NetExtender",
        "Palo Alto GlobalProtect",
        "WireGuard",
        "Tailscale",
        "ZeroTier",
        "LogMeIn Hamachi",
        "Sophos Connect",
        "WatchGuard Mobile VPN",
        "Check Point Endpoint",
        "Ivanti / Pulse Secure",
        "SoftEther VPN",
        "Pritunl",
        "Cloudflare WARP",
        "VPN do Windows"
    ];

    private sealed record KnownVpnVendor(
        string DisplayName,
        string[] Keywords,
        string[] WindowProcessNames,
        string[] RelativeCandidatePaths,
        string[] StartMenuPatterns,
        VpnAutomationVendorKind AutomationKind = VpnAutomationVendorKind.None,
        string[]? UninstallPatterns = null,
        bool RequiresElevationShellExecute = false);

    private static readonly KnownVpnVendor[] KnownVendors =
    [
        new(
            DisplayName: "FortiClient",
            Keywords: ["forticlient", "fortcliente", "fortclient", "fortinet", "fortivpn", "fortitray", "forti"],
            // Nunca incluir FortiTray aqui: FortiTray.exe é apenas o controlador da bandeja e não abre a janela!
            WindowProcessNames: ["FortiClientConsole"],
            RelativeCandidatePaths:
            [
                @"Fortinet\FortiClient\FortiClientConsole.exe",
                @"Fortinet\FortiClient\FortiClient.exe"
            ],
            StartMenuPatterns: ["FortiClient"],
            AutomationKind: VpnAutomationVendorKind.FortiClient,
            UninstallPatterns: ["FortiClient"]),

        new(
            DisplayName: "DrayTek Smart VPN Client",
            Keywords: ["draytek", "smartvpnclient", "smartvpn", "vigorvpn"],
            // Nunca incluir SmartVPNService aqui: SmartVPNService.exe é serviço de fundo
            WindowProcessNames: ["SmartVPNClient", "SmartVPN"],
            RelativeCandidatePaths:
            [
                @"DrayTek\Smart VPN Client\SmartVPNClient.exe",
                @"DrayTek\SmartVPNClient\SmartVPNClient.exe",
                @"DrayTek\Smart VPN Client\SmartVPN.exe",
                @"DrayTek\SmartVPN\SmartVPNClient.exe"
            ],
            StartMenuPatterns: ["Smart VPN Client", "Smart VPN", "DrayTek"],
            AutomationKind: VpnAutomationVendorKind.DrayTekSmartVpn,
            UninstallPatterns: ["DrayTek", "Smart VPN Client"],
            RequiresElevationShellExecute: true),

        new(
            DisplayName: "OpenConnect GUI",
            Keywords: ["openconnect", "openconect", "openconnectgui"],
            WindowProcessNames: ["openconnect-gui"],
            RelativeCandidatePaths:
            [
                @"OpenConnect-GUI\openconnect-gui.exe",
                @"OpenConnect\openconnect-gui.exe"
            ],
            StartMenuPatterns: ["OpenConnect"],
            AutomationKind: VpnAutomationVendorKind.OpenConnectGui,
            UninstallPatterns: ["OpenConnect-GUI", "OpenConnect"]),

        new(
            DisplayName: "OpenVPN Connect",
            Keywords: ["openvpnconnect", "ovpnconnect", "openvpnv3", "openvpn3"],
            WindowProcessNames: ["OpenVPNConnect"],
            RelativeCandidatePaths:
            [
                @"OpenVPN Connect\OpenVPNConnect.exe",
                @"OpenVPN Technologies\OpenVPN Connect\OpenVPNConnect.exe"
            ],
            StartMenuPatterns: ["OpenVPN Connect"],
            AutomationKind: VpnAutomationVendorKind.OpenVpnConnect,
            UninstallPatterns: ["OpenVPN Connect"]),

        new(
            DisplayName: "OpenVPN GUI",
            Keywords: ["openvpngui", "opengui", "openvpn", "ovpn"],
            WindowProcessNames: ["openvpn-gui", "OpenVPNConnect"],
            RelativeCandidatePaths:
            [
                @"OpenVPN\bin\openvpn-gui.exe",
                @"OpenVPN Connect\OpenVPNConnect.exe",
                @"OpenConnect-GUI\openconnect-gui.exe"
            ],
            StartMenuPatterns: ["OpenVPN", "OpenConnect"],
            AutomationKind: VpnAutomationVendorKind.OpenVpnGuiAuthDialog,
            UninstallPatterns: ["OpenVPN"]),

        new(
            DisplayName: "Radmin VPN",
            Keywords: ["radminvpn", "radmin", "rvrvpngui", "famatech"],
            // Nunca incluir RvControlSvc (serviço Windows); apenas a interface RvRvpnGui
            WindowProcessNames: ["RvRvpnGui"],
            RelativeCandidatePaths:
            [
                @"Radmin VPN\RvRvpnGui.exe",
                @"Famatech\Radmin VPN\RvRvpnGui.exe",
                @"Radmin VPN\RadminVPN.exe",
                @"Famatech\Radmin VPN\RadminVPN.exe"
            ],
            StartMenuPatterns: ["Radmin VPN"],
            UninstallPatterns: ["Radmin VPN"]),

        new(
            DisplayName: "Cisco Secure Client / AnyConnect",
            Keywords: ["anyconnect", "ciscosecure", "ciscovpn", "vpnui", "cscui", "cisco"],
            WindowProcessNames: ["csc_ui", "vpnui"],
            RelativeCandidatePaths:
            [
                @"Cisco\Cisco Secure Client\UI\csc_ui.exe",
                @"Cisco\Cisco AnyConnect Secure Mobility Client\vpnui.exe"
            ],
            StartMenuPatterns: ["Cisco Secure Client", "AnyConnect"],
            AutomationKind: VpnAutomationVendorKind.GenericGui,
            UninstallPatterns: ["Cisco Secure Client", "Cisco AnyConnect"]),

        new(
            DisplayName: "SonicWall NetExtender",
            Keywords: ["netextender", "sonicwall", "negui", "mobileconnect"],
            WindowProcessNames: ["NEGui", "NetExtender"],
            RelativeCandidatePaths:
            [
                @"SonicWall\SSL-VPN\NetExtender\NEGui.exe",
                @"SonicWALL\SSL-VPN\NetExtender\NEGui.exe"
            ],
            StartMenuPatterns: ["NetExtender", "SonicWall"],
            AutomationKind: VpnAutomationVendorKind.GenericGui,
            UninstallPatterns: ["NetExtender", "SonicWall"]),

        new(
            DisplayName: "Palo Alto GlobalProtect",
            Keywords: ["globalprotect", "paloalto", "pangpa"],
            WindowProcessNames: ["PanGPA"],
            RelativeCandidatePaths:
            [
                @"Palo Alto Networks\GlobalProtect\PanGPA.exe"
            ],
            StartMenuPatterns: ["GlobalProtect"],
            AutomationKind: VpnAutomationVendorKind.GenericGui,
            UninstallPatterns: ["GlobalProtect"]),

        new(
            DisplayName: "WireGuard",
            Keywords: ["wireguard"],
            WindowProcessNames: ["wireguard"],
            RelativeCandidatePaths:
            [
                @"WireGuard\wireguard.exe"
            ],
            StartMenuPatterns: ["WireGuard"],
            UninstallPatterns: ["WireGuard"]),

        new(
            DisplayName: "Tailscale",
            Keywords: ["tailscale"],
            WindowProcessNames: ["tailscale-ipn"],
            RelativeCandidatePaths:
            [
                @"Tailscale\tailscale-ipn.exe"
            ],
            StartMenuPatterns: ["Tailscale"],
            UninstallPatterns: ["Tailscale"]),

        new(
            DisplayName: "ZeroTier",
            Keywords: ["zerotier"],
            WindowProcessNames: ["zerotier_desktop_ui"],
            RelativeCandidatePaths:
            [
                @"ZeroTier\One\zerotier_desktop_ui.exe"
            ],
            StartMenuPatterns: ["ZeroTier"],
            UninstallPatterns: ["ZeroTier"]),

        new(
            DisplayName: "LogMeIn Hamachi",
            Keywords: ["hamachi", "logmeinhamachi"],
            WindowProcessNames: ["hamachi-2-ui"],
            RelativeCandidatePaths:
            [
                @"LogMeIn Hamachi\hamachi-2-ui.exe",
                @"LogMeIn Hamachi\x64\hamachi-2-ui.exe"
            ],
            StartMenuPatterns: ["Hamachi"],
            UninstallPatterns: ["Hamachi"]),

        new(
            DisplayName: "Sophos Connect",
            Keywords: ["sophos", "scgui"],
            WindowProcessNames: ["scgui"],
            RelativeCandidatePaths:
            [
                @"Sophos\Connect\GUI\scgui.exe",
                @"Sophos\Sophos SSL VPN Client\bin\openvpn-gui.exe"
            ],
            StartMenuPatterns: ["Sophos Connect", "Sophos SSL VPN"],
            AutomationKind: VpnAutomationVendorKind.GenericGui,
            UninstallPatterns: ["Sophos Connect", "Sophos SSL VPN"]),

        new(
            DisplayName: "WatchGuard Mobile VPN",
            Keywords: ["watchguard", "wgsslvpnc"],
            WindowProcessNames: ["wgsslvpnc"],
            RelativeCandidatePaths:
            [
                @"WatchGuard\WatchGuard Mobile VPN with SSL\wgsslvpnc.exe"
            ],
            StartMenuPatterns: ["WatchGuard"],
            AutomationKind: VpnAutomationVendorKind.GenericGui,
            UninstallPatterns: ["WatchGuard"]),

        new(
            DisplayName: "Check Point Endpoint VPN",
            Keywords: ["checkpoint", "capsulevpn", "trgui", "endpointconnect"],
            WindowProcessNames: ["TrGUI"],
            RelativeCandidatePaths:
            [
                @"CheckPoint\Endpoint Connect\TrGUI.exe",
                @"CheckPoint\Endpoint Security\Endpoint Connect\TrGUI.exe"
            ],
            StartMenuPatterns: ["Endpoint Connect", "Check Point"],
            AutomationKind: VpnAutomationVendorKind.GenericGui,
            UninstallPatterns: ["Check Point", "Endpoint Connect"]),

        new(
            DisplayName: "Ivanti / Pulse Secure",
            Keywords: ["pulsesecure", "ivanti", "pulseui", "isac"],
            WindowProcessNames: ["Pulse", "PulseUI", "Ivanti"],
            RelativeCandidatePaths:
            [
                @"Common Files\Pulse Secure\JamUI\Pulse.exe",
                @"Pulse Secure\Pulse\Pulse.exe",
                @"Ivanti\Ivanti Secure Access Client\Pulse.exe"
            ],
            StartMenuPatterns: ["Pulse Secure", "Ivanti Secure"],
            AutomationKind: VpnAutomationVendorKind.GenericGui,
            UninstallPatterns: ["Ivanti Secure", "Pulse Secure"]),

        new(
            DisplayName: "SoftEther VPN",
            Keywords: ["softether", "vpncmgr"],
            WindowProcessNames: ["vpncmgr", "vpncmgr_x64"],
            RelativeCandidatePaths:
            [
                @"SoftEther VPN Client\vpncmgr_x64.exe",
                @"SoftEther VPN Client\vpncmgr.exe"
            ],
            StartMenuPatterns: ["SoftEther"],
            UninstallPatterns: ["SoftEther"]),

        new(
            DisplayName: "Pritunl",
            Keywords: ["pritunl"],
            WindowProcessNames: ["pritunl", "Pritunl"],
            RelativeCandidatePaths:
            [
                @"Pritunl\pritunl.exe"
            ],
            StartMenuPatterns: ["Pritunl"],
            AutomationKind: VpnAutomationVendorKind.GenericGui,
            UninstallPatterns: ["Pritunl"]),

        new(
            DisplayName: "Cloudflare WARP",
            Keywords: ["cloudflarewarp", "cloudflare", "warp"],
            WindowProcessNames: ["Cloudflare WARP"],
            RelativeCandidatePaths:
            [
                @"Cloudflare\Cloudflare WARP\Cloudflare WARP.exe"
            ],
            StartMenuPatterns: ["Cloudflare WARP"],
            UninstallPatterns: ["Cloudflare WARP"])
    ];

    private static readonly string[] WindowsNativeKeywords =
    [
        "vpnwindows", "vpndowindows", "windows", "nativa", "rasphone", "rasdial", "discador", "l2tp", "pptp", "sstp", "ikev2"
    ];

    private static readonly HashSet<string> ProfileNoiseTokens = new(StringComparer.Ordinal)
    {
        "vpn", "openvpn", "openvpngui", "opengui", "openconnect", "openconect", "open", "gui",
        "connect", "client", "cliente", "ovpn", "acesso", "servidor", "srv", "prod", "producao",
        "homolog", "homologacao", "forticlient", "fortcliente", "fortclient", "radmin", "matriz", "filial",
        "smartvpn", "draytek"
    };

    private static readonly HashSet<string> TraySingleInstanceProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "openconnect-gui",
        "RvRvpnGui",
        "SmartVPNClient",
        "SmartVPN"
    };

    private static readonly HashSet<string> IgnoredBackgroundOrInstallerExes = new(StringComparer.OrdinalIgnoreCase)
    {
        "FortiTray.exe",
        "SmartVPNService.exe",
        "RvControlSvc.exe",
        "msiexec.exe"
    };

    private readonly AppLogger? _logger;
    private readonly Func<ProcessStartInfo, bool>? _customStarter;
    private readonly Action<string>? _customStdinObserver;
    private readonly IReadOnlyList<string>? _customProgramRoots;
    private readonly IReadOnlyList<string>? _customStartMenuRoots;
    private readonly IReadOnlyList<string>? _customOpenVpnConfigRoots;
    private readonly IReadOnlyList<string>? _customRasPhonebookFiles;
    private readonly IReadOnlyList<DiscoveredVpnProfile>? _customDiscoveredProfiles;
    private readonly Func<string, bool>? _customIsProcessRunning;
    private readonly IReadOnlyList<string>? _customOpenVpnConnectDataRoots;
    private readonly IReadOnlyList<string>? _customDrayTekConfigRoots;
    private readonly VpnWindowAutomator _windowAutomator;

    public VpnClientLauncherService(
        AppLogger? logger = null,
        Func<ProcessStartInfo, bool>? customStarter = null,
        IReadOnlyList<string>? customProgramRoots = null,
        IReadOnlyList<string>? customStartMenuRoots = null,
        IReadOnlyList<string>? customOpenVpnConfigRoots = null,
        IReadOnlyList<string>? customRasPhonebookFiles = null,
        Func<string, bool>? customIsProcessRunning = null,
        Action<string>? customStdinObserver = null,
        IReadOnlyList<DiscoveredVpnProfile>? customDiscoveredProfiles = null,
        IReadOnlyList<string>? customOpenVpnConnectDataRoots = null,
        IReadOnlyList<string>? customDrayTekConfigRoots = null)
    {
        _logger = logger;
        _customStarter = customStarter;
        _customProgramRoots = customProgramRoots;
        _customStartMenuRoots = customStartMenuRoots;
        _customOpenVpnConfigRoots = customOpenVpnConfigRoots;
        _customRasPhonebookFiles = customRasPhonebookFiles;
        _customIsProcessRunning = customIsProcessRunning;
        _customStdinObserver = customStdinObserver;
        _customDiscoveredProfiles = customDiscoveredProfiles;
        _customOpenVpnConnectDataRoots = customOpenVpnConnectDataRoots;
        _customDrayTekConfigRoots = customDrayTekConfigRoots;
        _windowAutomator = new VpnWindowAutomator(logger);
    }

    public VpnLaunchResolution Resolve(ConnectionEntry entry, VpnLoginCredential? credential = null)
    {
        ArgumentNullException.ThrowIfNull(entry);

        var rawApp = (entry.VpnApp ?? string.Empty).Trim();
        var rawName = (entry.VpnName ?? string.Empty).Trim();
        var rawNotes = (entry.VpnNotes ?? string.Empty).Trim();

        // 0. Caso VpnApp ou VpnName aponte diretamente para um arquivo .ovpn existente
        var explicitOvpnPath = TryResolveExplicitOvpnFilePath(rawApp) ?? TryResolveExplicitOvpnFilePath(rawName);
        if (!string.IsNullOrWhiteSpace(explicitOvpnPath))
        {
            return BuildOpenVpnExplicitFileResolution(explicitOvpnPath, credential);
        }

        // Cache local da sessão de resolução para evitar varreduras duplicadas de disco/Registro/CLI
        IReadOnlyList<DiscoveredVpnProfile>? cachedProfiles = null;
        IReadOnlyList<DiscoveredVpnProfile> GetProfiles() => cachedProfiles ??= DiscoverInstalledVpnProfiles();

        // 1. Caminho explícito de executável/atalho informado em VpnApp
        if (!string.IsNullOrWhiteSpace(rawApp))
        {
            var expanded = Environment.ExpandEnvironmentVariables(rawApp.Trim('"'));
            if (File.Exists(expanded))
            {
                var resolvedTarget = expanded.EndsWith(".lnk", StringComparison.OrdinalIgnoreCase)
                    ? TryResolveShortcutTarget(expanded) ?? expanded
                    : expanded;
                var display = Path.GetFileNameWithoutExtension(resolvedTarget);
                var inferredVendor = FindVendorByText(CompactNormalize(display));
                return BuildExecutableResolution(
                    locatedPath: resolvedTarget,
                    displayName: inferredVendor?.DisplayName ?? (string.IsNullOrWhiteSpace(display) ? rawApp : display),
                    entry: entry,
                    credential: credential,
                    vendor: inferredVendor,
                    getProfiles: GetProfiles);
            }
        }

        // 2. Verifica se é explicitamente VPN nativa do Windows
        var normApp = CompactNormalize(rawApp);
        var normCombined = CompactNormalize($"{rawApp} {rawName} {rawNotes}");

        if (!string.IsNullOrEmpty(normApp) && WindowsNativeKeywords.Any(normApp.Contains))
        {
            return BuildWindowsNativeResolution(entry, credential, GetProfiles());
        }

        // 3. Identificação tolerante a variações ("fortcliente", "draytek", "smart vpn", "open connect", "openvpn connect", etc.)
        var matchedVendor = FindVendorByText(normApp) ?? FindVendorByText(normCombined);
        if (matchedVendor is not null)
        {
            var located = TryLocateVendorExecutableOrShortcut(matchedVendor);

            // Se o usuário digitou apenas "OpenVPN" (casou com OpenVPN GUI), não achou .ovpn mas tem perfil no OpenVPN Connect, promove para ele
            if (matchedVendor.DisplayName == "OpenVPN GUI" &&
                (normApp == "openvpn" || normApp == "ovpn" || string.IsNullOrEmpty(normApp)))
            {
                var hasOvpnGuiMatch = !string.IsNullOrWhiteSpace(located) &&
                                      Path.GetFileName(located).Equals("openvpn-gui.exe", StringComparison.OrdinalIgnoreCase) &&
                                      !string.IsNullOrWhiteSpace(TryMatchOpenVpnProfileFile(located, entry));

                if (!hasOvpnGuiMatch)
                {
                    var connectRes = TryBuildOpenVpnConnectMatchResolution(entry, credential, GetProfiles);
                    if (connectRes is not null)
                        return connectRes;
                }
            }

            if (!string.IsNullOrWhiteSpace(located))
            {
                return BuildExecutableResolution(
                    locatedPath: located,
                    displayName: matchedVendor.DisplayName,
                    entry: entry,
                    credential: credential,
                    vendor: matchedVendor,
                    getProfiles: GetProfiles);
            }

            return new VpnLaunchResolution(
                Found: false,
                DisplayClientName: matchedVendor.DisplayName,
                TargetPathOrUri: string.Empty,
                Arguments: Array.Empty<string>(),
                UseShellExecute: false,
                IsWindowsNativeFallback: false);
        }

        // 4. Busca genérica no Registro App Paths / PATH / Uninstall / Menu Iniciar / Área de Trabalho
        if (!string.IsNullOrWhiteSpace(rawApp))
        {
            var genericMatch = TrySearchGenericApp(rawApp);
            if (!string.IsNullOrWhiteSpace(genericMatch))
            {
                var inferredVendor = FindVendorByText(CompactNormalize(Path.GetFileNameWithoutExtension(genericMatch)));
                return BuildExecutableResolution(
                    locatedPath: genericMatch,
                    displayName: inferredVendor?.DisplayName ?? rawApp,
                    entry: entry,
                    credential: credential,
                    vendor: inferredVendor,
                    getProfiles: GetProfiles);
            }

            return new VpnLaunchResolution(
                Found: false,
                DisplayClientName: rawApp,
                TargetPathOrUri: string.Empty,
                Arguments: Array.Empty<string>(),
                UseShellExecute: false,
                IsWindowsNativeFallback: false);
        }

        // 5. Se VpnApp estiver em branco: prioriza OpenVPN GUI (.ovpn correspondente), depois OpenVPN Connect (perfil correspondente), depois VPN do Windows
        var openVpnVendor = KnownVendors.First(v => v.DisplayName == "OpenVPN GUI");
        var openVpnExe = TryLocateVendorExecutableOrShortcut(openVpnVendor);
        if (!string.IsNullOrWhiteSpace(openVpnExe) &&
            Path.GetFileName(openVpnExe).Equals("openvpn-gui.exe", StringComparison.OrdinalIgnoreCase))
        {
            var matchedOvpn = TryMatchOpenVpnProfileFile(openVpnExe, entry);
            if (!string.IsNullOrWhiteSpace(matchedOvpn))
            {
                return BuildOpenVpnGuiProfileResolution(openVpnExe, matchedOvpn, credential);
            }
        }

        var openVpnConnectMatch = TryBuildOpenVpnConnectMatchResolution(entry, credential, GetProfiles);
        if (openVpnConnectMatch is not null)
            return openVpnConnectMatch;

        return BuildWindowsNativeResolution(entry, credential, GetProfiles());
    }

    public VpnLaunchOutcome Launch(ConnectionEntry entry, VpnLoginCredential? credential = null)
    {
        var resolution = Resolve(entry, credential);
        if (!resolution.Found)
            return BuildNotFoundOutcome(resolution);

        return ExecuteResolution(resolution);
    }

    public async Task<VpnLaunchOutcome> LaunchAsync(
        ConnectionEntry entry,
        VpnLoginCredential? credential = null,
        CancellationToken cancellationToken = default)
    {
        // Em uso real (sem starter sintético de teste), mantém varredura de disco/Registro/processos fora da UI thread
        var resolution = _customStarter is null
            ? await Task.Run(() => Resolve(entry, credential), cancellationToken)
            : Resolve(entry, credential);

        if (!resolution.Found)
            return BuildNotFoundOutcome(resolution);

        // Caso especial: VPN nativa do Windows sem credencial manual no ConectaTI (tenta rasdial direto, com fallback para rasphone + UIA)
        if (_customStarter is null &&
            resolution.IsWindowsNativeFallback &&
            Path.GetFileName(resolution.TargetPathOrUri).Equals("rasdial.exe", StringComparison.OrdinalIgnoreCase) &&
            resolution.Arguments.Count == 1)
        {
            var rasName = resolution.Arguments[0];
            var dialedDirectly = await TryDialSavedWindowsRasAsync(resolution.TargetPathOrUri, rasName, cancellationToken);
            if (dialedDirectly)
            {
                return new VpnLaunchOutcome(
                    Started: true,
                    UsedWindowsFallback: true,
                    ClientDisplayName: resolution.DisplayClientName,
                    StatusMessage: L.Format("VPN do Windows '{0}' conectada.", rasName),
                    PassedCredentialsDirectly: true,
                    MatchedProfileName: rasName,
                    UiAutomationHandled: true);
            }

            var rasphone = FindSystemOrRootExecutable("rasphone.exe");
            if (!string.IsNullOrWhiteSpace(rasphone))
            {
                var rasphoneRes = new VpnLaunchResolution(
                    Found: true,
                    DisplayClientName: resolution.DisplayClientName,
                    TargetPathOrUri: rasphone,
                    Arguments: ["-d", rasName],
                    UseShellExecute: false,
                    IsWindowsNativeFallback: true,
                    HintMessage: L.Format("Abrindo discador da VPN '{0}'...", rasName),
                    MatchedProfileName: rasName,
                    AutomationVendor: VpnAutomationVendorKind.WindowsRasphone);

                var dialerOutcome = await Task.Run(() => ExecuteResolution(rasphoneRes), cancellationToken);
                if (!dialerOutcome.Started)
                    return dialerOutcome;

                var rasUia = await _windowAutomator.AutomateWithCandidatesAsync(
                    VpnAutomationVendorKind.WindowsRasphone,
                    [rasName],
                    credential,
                    allowElevationEscalation: true,
                    cancellationToken);

                if (rasUia.ConnectInvoked || rasUia.AlreadyConnected)
                {
                    var msg = rasUia.AlreadyConnected && !string.IsNullOrWhiteSpace(rasUia.DetailMessage)
                        ? rasUia.DetailMessage!
                        : L.Format("Conectando '{0}' em {1}...", rasName, resolution.DisplayClientName);
                    return dialerOutcome with { StatusMessage = msg, UiAutomationHandled = true };
                }

                return dialerOutcome;
            }
        }

        var outcome = _customStarter is null
            ? await Task.Run(() => ExecuteResolution(resolution), cancellationToken)
            : ExecuteResolution(resolution);

        if (!outcome.Started || _customStarter is not null || resolution.AutomationVendor == VpnAutomationVendorKind.None)
            return outcome;

        var profileCandidates = BuildProfileCandidates(entry, resolution.MatchedProfileName);
        var uia = await _windowAutomator.AutomateWithCandidatesAsync(
            resolution.AutomationVendor,
            profileCandidates,
            credential,
            allowElevationEscalation: true,
            cancellationToken);

        if (uia.ElevationDeclined && !string.IsNullOrWhiteSpace(uia.DetailMessage))
            return outcome with { StatusMessage = uia.DetailMessage!, UiAutomationHandled = false };

        if (uia.AlreadyConnected && !string.IsNullOrWhiteSpace(uia.DetailMessage))
            return outcome with { StatusMessage = uia.DetailMessage!, UiAutomationHandled = true };

        var activeProfile = uia.SelectedProfileName
                            ?? resolution.MatchedProfileName
                            ?? (!string.IsNullOrWhiteSpace(entry.VpnName) ? entry.VpnName.Trim() : null);

        if (uia.ConnectInvoked)
        {
            var connectedMsg = !string.IsNullOrWhiteSpace(activeProfile)
                ? L.Format("Conectando '{0}' em {1}...", activeProfile, resolution.DisplayClientName)
                : L.Format("Conexão acionada em {0}...", resolution.DisplayClientName);
            return outcome with { StatusMessage = connectedMsg, MatchedProfileName = activeProfile, UiAutomationHandled = true };
        }

        if (uia.ProfileSelected || uia.CredentialsFilled)
        {
            var preppedMsg = !string.IsNullOrWhiteSpace(activeProfile)
                ? L.Format("{0} aberto com perfil '{1}' selecionado.", resolution.DisplayClientName, activeProfile)
                : outcome.StatusMessage;
            return outcome with { StatusMessage = preppedMsg, MatchedProfileName = activeProfile, UiAutomationHandled = true };
        }

        return outcome;
    }

    public VpnLaunchOutcome LaunchWindowsVpnSettingsFallback()
    {
        var fallback = new VpnLaunchResolution(
            Found: true,
            DisplayClientName: L.Text("VPN do Windows"),
            TargetPathOrUri: WindowsVpnSettingsUri,
            Arguments: Array.Empty<string>(),
            UseShellExecute: true,
            IsWindowsNativeFallback: true);
        return ExecuteResolution(fallback);
    }

    private static VpnLaunchOutcome BuildNotFoundOutcome(VpnLaunchResolution resolution)
    {
        return new VpnLaunchOutcome(
            Started: false,
            UsedWindowsFallback: false,
            ClientDisplayName: resolution.DisplayClientName,
            StatusMessage: L.Format("Cliente VPN '{0}' não localizado automaticamente.", resolution.DisplayClientName),
            ErrorMessage: L.Format(
                "Não foi possível localizar o cliente VPN '{0}' neste computador.\n\nDica: no bloco 'VPN do cliente', use o botão '...' ao lado de Aplicativo para indicar o executável (ou arquivo .ovpn) ou abra as Configurações de VPN do Windows.",
                resolution.DisplayClientName));
    }

    private VpnLaunchResolution? TryBuildOpenVpnConnectMatchResolution(
        ConnectionEntry entry,
        VpnLoginCredential? credential,
        Func<IReadOnlyList<DiscoveredVpnProfile>> getProfiles)
    {
        var connectVendor = KnownVendors.First(v => v.DisplayName == "OpenVPN Connect");
        var connectExe = TryLocateVendorExecutableOrShortcut(connectVendor);
        if (string.IsNullOrWhiteSpace(connectExe) ||
            !Path.GetFileName(connectExe).Equals("OpenVPNConnect.exe", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var profileId = TryResolveOpenVpnConnectProfileId(connectExe, entry, resolvedProfileName: null, getProfiles());
        if (string.IsNullOrWhiteSpace(profileId))
            return null;

        return BuildExecutableResolution(connectExe, connectVendor.DisplayName, entry, credential, connectVendor, getProfiles);
    }

    private VpnLaunchResolution BuildExecutableResolution(
        string locatedPath,
        string displayName,
        ConnectionEntry entry,
        VpnLoginCredential? credential,
        KnownVpnVendor? vendor,
        Func<IReadOnlyList<DiscoveredVpnProfile>> getProfiles)
    {
        var exeFileName = Path.GetFileName(locatedPath);
        var rawVpnName = (entry.VpnName ?? string.Empty).Trim();
        var rawVpnServer = (entry.VpnServer ?? string.Empty).Trim();
        var profiles = getProfiles();
        var effectiveProfileName = TryResolveConfiguredProfileName(entry, vendor?.DisplayName ?? displayName, profiles)
                                   ?? (string.IsNullOrWhiteSpace(rawVpnName) ? null : rawVpnName);

        // 1. OpenVPN GUI: aciona perfil .ovpn direto (--command connect quando aberto na bandeja, --connect quando fechado)
        if (exeFileName.Equals("openvpn-gui.exe", StringComparison.OrdinalIgnoreCase))
        {
            var matchedOvpn = TryMatchOpenVpnProfileFile(locatedPath, entry);
            if (!string.IsNullOrWhiteSpace(matchedOvpn))
                return BuildOpenVpnGuiProfileResolution(locatedPath, matchedOvpn, credential);

            var trayHint = IsProcessCurrentlyRunning("openvpn-gui")
                ? L.Text("OpenVPN GUI ativo na bandeja do Windows (use a seta '▾' em Nome da VPN para vincular o perfil .ovpn e conectar direto).")
                : null;

            return new VpnLaunchResolution(
                Found: true,
                DisplayClientName: displayName,
                TargetPathOrUri: locatedPath,
                Arguments: Array.Empty<string>(),
                UseShellExecute: false,
                IsWindowsNativeFallback: false,
                HintMessage: trayHint);
        }

        // 2. OpenVPN Connect v3: resolve ID via disco (config.json / profiles\*.ovpn) e CLI (--list-profiles), conectando via --connect-shortcut=<id>
        if (exeFileName.Equals("OpenVPNConnect.exe", StringComparison.OrdinalIgnoreCase))
        {
            var canQueryProfiles = _customProgramRoots is null || _customOpenVpnConnectDataRoots is not null;
            if (canQueryProfiles)
            {
                var profileId = TryResolveOpenVpnConnectProfileId(locatedPath, entry, effectiveProfileName, profiles);
                if (!string.IsNullOrWhiteSpace(profileId))
                {
                    var label = effectiveProfileName ?? profileId;
                    return new VpnLaunchResolution(
                        Found: true,
                        DisplayClientName: $"OpenVPN Connect ({label})",
                        TargetPathOrUri: locatedPath,
                        Arguments: [$"--connect-shortcut={profileId}"],
                        UseShellExecute: false,
                        IsWindowsNativeFallback: false,
                        HintMessage: L.Format("Conectando perfil '{0}' no OpenVPN Connect...", label),
                        MatchedProfileName: label,
                        AutomationVendor: credential is { HasAnyValue: true }
                            ? VpnAutomationVendorKind.OpenVpnConnect
                            : VpnAutomationVendorKind.None);
                }
            }

            return new VpnLaunchResolution(
                Found: true,
                DisplayClientName: "OpenVPN Connect",
                TargetPathOrUri: locatedPath,
                Arguments: ["--force-renderer-accessibility"],
                UseShellExecute: false,
                IsWindowsNativeFallback: false,
                HintMessage: !string.IsNullOrWhiteSpace(effectiveProfileName)
                    ? L.Format("Abrindo {0} para o perfil '{1}'...", "OpenVPN Connect", effectiveProfileName)
                    : L.Format("Abrindo {0}...", "OpenVPN Connect"),
                MatchedProfileName: effectiveProfileName,
                AutomationVendor: VpnAutomationVendorKind.OpenVpnConnect);
        }

        // 3. DrayTek Smart VPN Client: exige elevação UAC (UseShellExecute = true) para evitar erro Win32 740
        if (exeFileName.Equals("SmartVPNClient.exe", StringComparison.OrdinalIgnoreCase) ||
            exeFileName.Equals("SmartVPN.exe", StringComparison.OrdinalIgnoreCase) ||
            vendor?.RequiresElevationShellExecute == true)
        {
            return new VpnLaunchResolution(
                Found: true,
                DisplayClientName: "DrayTek Smart VPN Client",
                TargetPathOrUri: locatedPath,
                Arguments: Array.Empty<string>(),
                UseShellExecute: true,
                IsWindowsNativeFallback: false,
                HintMessage: !string.IsNullOrWhiteSpace(effectiveProfileName)
                    ? L.Format("Abrindo {0} para o perfil '{1}'...", "DrayTek Smart VPN Client", effectiveProfileName)
                    : L.Format("Abrindo {0}...", "DrayTek Smart VPN Client"),
                MatchedProfileName: effectiveProfileName,
                AutomationVendor: VpnAutomationVendorKind.DrayTekSmartVpn);
        }

        // 4. FortiClient Console (7.x / 8.x): abre sempre o FortiClientConsole.exe com acessibilidade habilitada e automatiza via UIA
        if (exeFileName.Equals("FortiClientConsole.exe", StringComparison.OrdinalIgnoreCase) ||
            exeFileName.Equals("FortiClient.exe", StringComparison.OrdinalIgnoreCase))
        {
            var targetForti = locatedPath;
            if (exeFileName.Equals("FortiClient.exe", StringComparison.OrdinalIgnoreCase))
            {
                var dir = Path.GetDirectoryName(locatedPath);
                var consoleSibling = !string.IsNullOrWhiteSpace(dir) ? Path.Combine(dir, "FortiClientConsole.exe") : null;
                if (!string.IsNullOrWhiteSpace(consoleSibling) && File.Exists(consoleSibling))
                    targetForti = consoleSibling;
            }

            return new VpnLaunchResolution(
                Found: true,
                DisplayClientName: "FortiClient",
                TargetPathOrUri: targetForti,
                Arguments: ["--force-renderer-accessibility"],
                UseShellExecute: false,
                IsWindowsNativeFallback: false,
                HintMessage: !string.IsNullOrWhiteSpace(effectiveProfileName)
                    ? L.Format("Abrindo FortiClient para o perfil '{0}'...", effectiveProfileName)
                    : L.Text("Abrindo console do FortiClient..."),
                MatchedProfileName: effectiveProfileName,
                AutomationVendor: VpnAutomationVendorKind.FortiClient);
        }

        // 5. Utilitário CLI oficial FortiSSLVPNclient.exe (quando apontado explicitamente pelo analista)
        if (exeFileName.Equals("FortiSSLVPNclient.exe", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(effectiveProfileName))
        {
            var args = new List<string> { "connect", "-s", effectiveProfileName };
            var passedCreds = false;
            if (credential is not null && !string.IsNullOrWhiteSpace(credential.FormattedUsername) && !string.IsNullOrEmpty(credential.Password))
            {
                args.Add("-u");
                args.Add($"{credential.FormattedUsername}:{credential.Password}");
                passedCreds = true;
            }

            return new VpnLaunchResolution(
                Found: true,
                DisplayClientName: $"FortiClient CLI ({effectiveProfileName})",
                TargetPathOrUri: locatedPath,
                Arguments: args,
                UseShellExecute: false,
                IsWindowsNativeFallback: false,
                HintMessage: L.Format("Conectando '{0}' via FortiSSLVPNclient...", effectiveProfileName),
                PassedCredentialsDirectly: passedCreds,
                MatchedProfileName: effectiveProfileName);
        }

        // 6. Cisco Secure Client / AnyConnect: quando há Usuário + Senha manuais e vpncli.exe disponível, autentica via pipe StandardInput (-s)
        if ((exeFileName.Equals("csc_ui.exe", StringComparison.OrdinalIgnoreCase) ||
             exeFileName.Equals("vpnui.exe", StringComparison.OrdinalIgnoreCase) ||
             exeFileName.Equals("vpncli.exe", StringComparison.OrdinalIgnoreCase)) &&
            credential is not null &&
            !string.IsNullOrWhiteSpace(credential.FormattedUsername) &&
            !string.IsNullOrEmpty(credential.Password))
        {
            var ciscoTarget = !string.IsNullOrWhiteSpace(rawVpnServer) ? rawVpnServer : effectiveProfileName;
            var vpnCliPath = TryFindCiscoVpnCli(locatedPath);
            if (!string.IsNullOrWhiteSpace(ciscoTarget) && !string.IsNullOrWhiteSpace(vpnCliPath))
            {
                var stdinPayload = $"connect {ciscoTarget}\n{credential.FormattedUsername}\n{credential.Password}\ny\n";
                return new VpnLaunchResolution(
                    Found: true,
                    DisplayClientName: $"{displayName} ({ciscoTarget})",
                    TargetPathOrUri: vpnCliPath,
                    Arguments: ["-s"],
                    UseShellExecute: false,
                    IsWindowsNativeFallback: false,
                    HintMessage: L.Format("Conectando Cisco VPN em '{0}'...", ciscoTarget),
                    PassedCredentialsDirectly: true,
                    MatchedProfileName: ciscoTarget,
                    StandardInputPayload: stdinPayload);
            }
        }

        // 7. SonicWall NetExtender: quando há Servidor + Usuário + Senha manuais e NECLI.exe ao lado do NEGui.exe, conecta via CLI
        if (exeFileName.Equals("NEGui.exe", StringComparison.OrdinalIgnoreCase) &&
            credential is not null &&
            !string.IsNullOrWhiteSpace(credential.Username) &&
            !string.IsNullOrEmpty(credential.Password) &&
            !string.IsNullOrWhiteSpace(rawVpnServer))
        {
            var dir = Path.GetDirectoryName(locatedPath);
            var neCli = !string.IsNullOrWhiteSpace(dir) ? Path.Combine(dir, "NECLI.exe") : null;
            if (!string.IsNullOrWhiteSpace(neCli) && File.Exists(neCli))
            {
                var cliArgs = new List<string>
                {
                    "connect",
                    "-s", rawVpnServer,
                    "-u", credential.Username.Trim(),
                    "-p", credential.Password
                };
                if (!string.IsNullOrWhiteSpace(credential.Domain))
                {
                    cliArgs.Add("-d");
                    cliArgs.Add(credential.Domain.Trim());
                }

                return new VpnLaunchResolution(
                    Found: true,
                    DisplayClientName: displayName,
                    TargetPathOrUri: neCli,
                    Arguments: cliArgs,
                    UseShellExecute: false,
                    IsWindowsNativeFallback: false,
                    HintMessage: L.Format("Conectando SonicWall NetExtender em {0}...", rawVpnServer),
                    PassedCredentialsDirectly: true);
            }
        }

        var useShell = !locatedPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
        var automationKind = vendor?.AutomationKind ?? VpnAutomationVendorKind.None;
        if (automationKind == VpnAutomationVendorKind.GenericGui &&
            credential is not { HasAnyValue: true } &&
            string.IsNullOrWhiteSpace(effectiveProfileName))
        {
            automationKind = VpnAutomationVendorKind.None;
        }

        return new VpnLaunchResolution(
            Found: true,
            DisplayClientName: displayName,
            TargetPathOrUri: locatedPath,
            Arguments: Array.Empty<string>(),
            UseShellExecute: useShell,
            IsWindowsNativeFallback: false,
            MatchedProfileName: effectiveProfileName,
            AutomationVendor: automationKind);
    }

    private VpnLaunchResolution BuildOpenVpnExplicitFileResolution(string ovpnFilePath, VpnLoginCredential? credential)
    {
        var openVpnGuiExe = FindSpecificExecutableAmongVendors("openvpn-gui.exe");
        if (!string.IsNullOrWhiteSpace(openVpnGuiExe))
            return BuildOpenVpnGuiProfileResolution(openVpnGuiExe, ovpnFilePath, credential);

        var baseName = Path.GetFileNameWithoutExtension(ovpnFilePath);
        return new VpnLaunchResolution(
            Found: true,
            DisplayClientName: $"OpenVPN ({baseName})",
            TargetPathOrUri: ovpnFilePath,
            Arguments: Array.Empty<string>(),
            UseShellExecute: true,
            IsWindowsNativeFallback: false,
            HintMessage: L.Format("Abrindo perfil VPN '{0}'...", baseName),
            MatchedProfileName: baseName);
    }

    private VpnLaunchResolution BuildOpenVpnGuiProfileResolution(
        string openVpnGuiExePath,
        string ovpnFilePath,
        VpnLoginCredential? credential)
    {
        var baseName = Path.GetFileNameWithoutExtension(ovpnFilePath);
        var fileName = Path.GetFileName(ovpnFilePath);
        var alreadyRunning = IsProcessCurrentlyRunning("openvpn-gui");

        IReadOnlyList<string> args = alreadyRunning
            ? ["--command", "connect", baseName]
            : ["--connect", fileName];

        var hint = alreadyRunning
            ? L.Format("Conectando perfil '{0}' no OpenVPN GUI...", baseName)
            : L.Format("Iniciando OpenVPN GUI e conectando perfil '{0}'...", baseName);

        // Regra de não interferência: se não há usuário/senha manuais cadastrados no ConectaTI (ex.: Polividros.ovpn),
        // AutomationVendor permanece None e o OpenVPN GUI conecta sozinho com o login salvo nele.
        var automation = credential is { HasAnyValue: true }
            ? VpnAutomationVendorKind.OpenVpnGuiAuthDialog
            : VpnAutomationVendorKind.None;

        return new VpnLaunchResolution(
            Found: true,
            DisplayClientName: $"OpenVPN GUI ({baseName})",
            TargetPathOrUri: openVpnGuiExePath,
            Arguments: args,
            UseShellExecute: false,
            IsWindowsNativeFallback: false,
            HintMessage: hint,
            MatchedProfileName: baseName,
            AutomationVendor: automation);
    }

    private VpnLaunchOutcome ExecuteResolution(VpnLaunchResolution resolution)
    {
        try
        {
            // Se o processo gráfico já tiver janela aberta, minimizada ou oculta na bandeja (exceto openvpn-gui IPC), restaura primeiro
            if (_customStarter is null &&
                resolution.TargetPathOrUri.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) &&
                !Path.GetFileName(resolution.TargetPathOrUri).Equals("openvpn-gui.exe", StringComparison.OrdinalIgnoreCase) &&
                string.IsNullOrEmpty(resolution.StandardInputPayload))
            {
                var procName = Path.GetFileNameWithoutExtension(resolution.TargetPathOrUri);
                var restoredExisting = VpnWindowAutomator.TryRestoreProcessWindow([procName], [resolution.DisplayClientName, procName]);

                // Para apps que escondem janela única na bandeja (ou exigem UAC como DrayTek), não abre segunda instância redundante
                if (restoredExisting && TraySingleInstanceProcesses.Contains(procName))
                {
                    var restoredStatus = !string.IsNullOrWhiteSpace(resolution.HintMessage)
                        ? resolution.HintMessage!
                        : L.Format("Cliente VPN restaurado da bandeja: {0}", resolution.DisplayClientName);

                    _logger?.Info("VPN", $"Janela do cliente VPN restaurada da bandeja: {resolution.DisplayClientName}");
                    return new VpnLaunchOutcome(
                        Started: true,
                        UsedWindowsFallback: false,
                        ClientDisplayName: resolution.DisplayClientName,
                        StatusMessage: restoredStatus,
                        PassedCredentialsDirectly: resolution.PassedCredentialsDirectly,
                        MatchedProfileName: resolution.MatchedProfileName);
                }
            }

            var hasStdin = !string.IsNullOrEmpty(resolution.StandardInputPayload);
            var psi = BuildStartInfo(resolution, useShellExecute: !hasStdin && resolution.UseShellExecute, hasStdin);

            if (_customStarter is not null)
            {
                if (hasStdin)
                    _customStdinObserver?.Invoke(resolution.StandardInputPayload!);

                var ok = _customStarter(psi);
                if (!ok)
                {
                    return new VpnLaunchOutcome(
                        Started: false,
                        UsedWindowsFallback: resolution.IsWindowsNativeFallback,
                        ClientDisplayName: resolution.DisplayClientName,
                        StatusMessage: L.Format("Não foi possível iniciar {0}.", resolution.DisplayClientName),
                        ErrorMessage: L.Format("Falha ao iniciar '{0}'.", resolution.DisplayClientName));
                }
            }
            else
            {
                StartProcessWithElevationFallback(psi, resolution, hasStdin);
            }

            var status = !string.IsNullOrWhiteSpace(resolution.HintMessage)
                ? resolution.HintMessage!
                : L.Format("Cliente VPN aberto: {0}", resolution.DisplayClientName);

            // Nunca registra argumentos nem payloads stdin no log para preservar segredos
            _logger?.Info("VPN", $"Cliente VPN acionado: {resolution.DisplayClientName}");
            return new VpnLaunchOutcome(
                Started: true,
                UsedWindowsFallback: resolution.IsWindowsNativeFallback,
                ClientDisplayName: resolution.DisplayClientName,
                StatusMessage: status,
                PassedCredentialsDirectly: resolution.PassedCredentialsDirectly,
                MatchedProfileName: resolution.MatchedProfileName);
        }
        catch (Exception ex)
        {
            _logger?.Warn("VPN", $"Erro ao iniciar cliente VPN '{resolution.DisplayClientName}': {ex.Message}");
            return new VpnLaunchOutcome(
                Started: false,
                UsedWindowsFallback: resolution.IsWindowsNativeFallback,
                ClientDisplayName: resolution.DisplayClientName,
                StatusMessage: L.Format("Erro ao abrir {0}.", resolution.DisplayClientName),
                ErrorMessage: ex.Message);
        }
    }

    private static ProcessStartInfo BuildStartInfo(VpnLaunchResolution resolution, bool useShellExecute, bool hasStdin)
    {
        var psi = new ProcessStartInfo
        {
            FileName = resolution.TargetPathOrUri,
            UseShellExecute = useShellExecute
        };

        var dir = Path.GetDirectoryName(resolution.TargetPathOrUri);
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir))
            psi.WorkingDirectory = dir;

        if (!useShellExecute)
        {
            foreach (var arg in resolution.Arguments)
                psi.ArgumentList.Add(arg);

            if (hasStdin)
            {
                psi.RedirectStandardInput = true;
                psi.CreateNoWindow = true;
            }
        }
        else if (resolution.Arguments.Count > 0)
        {
            psi.Arguments = string.Join(" ", resolution.Arguments.Select(EscapeShellArgument));
        }

        return psi;
    }

    private static void StartProcessWithElevationFallback(ProcessStartInfo psi, VpnLaunchResolution resolution, bool hasStdin)
    {
        Process? proc;
        try
        {
            proc = Process.Start(psi);
        }
        catch (Win32Exception w32) when (w32.NativeErrorCode == ErrorElevationRequired && !hasStdin && !psi.UseShellExecute)
        {
            var elevatedPsi = BuildStartInfo(resolution, useShellExecute: true, hasStdin: false);
            proc = Process.Start(elevatedPsi);
        }

        if (proc is not null && hasStdin)
        {
            try
            {
                proc.StandardInput.Write(resolution.StandardInputPayload);
                proc.StandardInput.Flush();
                proc.StandardInput.Close();
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }
        else
        {
            proc?.Dispose();
        }
    }

    private static string EscapeShellArgument(string arg)
    {
        if (string.IsNullOrEmpty(arg))
            return "\"\"";

        if (!arg.Any(ch => char.IsWhiteSpace(ch) || ch == '"'))
            return arg;

        return "\"" + arg.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"";
    }

    private VpnLaunchResolution BuildWindowsNativeResolution(
        ConnectionEntry entry,
        VpnLoginCredential? credential,
        IReadOnlyList<DiscoveredVpnProfile>? precomputedProfiles = null)
    {
        var cleanName = TryResolveConfiguredProfileName(entry, "VPN do Windows", precomputedProfiles)
                        ?? (entry.VpnName ?? string.Empty).Trim();

        if (!string.IsNullOrWhiteSpace(cleanName) && RasPhonebookContainsEntry(cleanName))
        {
            var rasdial = FindSystemOrRootExecutable("rasdial.exe");
            if (!string.IsNullOrWhiteSpace(rasdial))
            {
                if (credential is not null &&
                    !string.IsNullOrWhiteSpace(credential.FormattedUsername) &&
                    !string.IsNullOrEmpty(credential.Password))
                {
                    return new VpnLaunchResolution(
                        Found: true,
                        DisplayClientName: $"VPN do Windows ({cleanName})",
                        TargetPathOrUri: rasdial,
                        Arguments: [cleanName, credential.FormattedUsername, credential.Password],
                        UseShellExecute: false,
                        IsWindowsNativeFallback: true,
                        HintMessage: L.Format("Conectando VPN do Windows '{0}'...", cleanName),
                        PassedCredentialsDirectly: true,
                        MatchedProfileName: cleanName);
                }

                // Sem senha manual no ConectaTI: aciona rasdial direto usando a credencial já salva no Windows (com fallback para rasphone em LaunchAsync)
                return new VpnLaunchResolution(
                    Found: true,
                    DisplayClientName: $"VPN do Windows ({cleanName})",
                    TargetPathOrUri: rasdial,
                    Arguments: [cleanName],
                    UseShellExecute: false,
                    IsWindowsNativeFallback: true,
                    HintMessage: L.Format("Conectando VPN do Windows '{0}'...", cleanName),
                    PassedCredentialsDirectly: true,
                    MatchedProfileName: cleanName,
                    AutomationVendor: VpnAutomationVendorKind.WindowsRasphone);
            }

            var rasphone = FindSystemOrRootExecutable("rasphone.exe");
            if (!string.IsNullOrWhiteSpace(rasphone))
            {
                return new VpnLaunchResolution(
                    Found: true,
                    DisplayClientName: $"VPN do Windows ({cleanName})",
                    TargetPathOrUri: rasphone,
                    Arguments: ["-d", cleanName],
                    UseShellExecute: false,
                    IsWindowsNativeFallback: true,
                    HintMessage: L.Format("Abrindo discador da VPN '{0}'...", cleanName),
                    MatchedProfileName: cleanName,
                    AutomationVendor: VpnAutomationVendorKind.WindowsRasphone);
            }
        }

        return new VpnLaunchResolution(
            Found: true,
            DisplayClientName: L.Text("VPN do Windows"),
            TargetPathOrUri: WindowsVpnSettingsUri,
            Arguments: Array.Empty<string>(),
            UseShellExecute: true,
            IsWindowsNativeFallback: true);
    }

    private static async Task<bool> TryDialSavedWindowsRasAsync(string rasdialPath, string entryName, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = rasdialPath,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };
            psi.ArgumentList.Add(entryName);

            using var proc = Process.Start(psi);
            if (proc is null)
                return false;

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(4.5));
            await proc.WaitForExitAsync(timeoutCts.Token);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }
}
