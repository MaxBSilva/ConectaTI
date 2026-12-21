using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using System.Xml.Linq;
using ConectaTI.App;
using ConectaTI.App.Data;
using ConectaTI.App.Localization;
using ConectaTI.App.Models;
using ConectaTI.App.Security;
using ConectaTI.App.Services;
using ConectaTI.App.Services.Diagnostics;
using ConectaTI.App.Services.ImportExport;
using ConectaTI.App.Services.Launchers;
using ConectaTI.App.Services.Updates;
using ConectaTI.App.ViewModels;
using ConectaTI.App.Views;
using Xunit;

namespace ConectaTI.Tests;

public sealed class PreReleaseEnhancementsTests : IDisposable
{
    private readonly string _tempRoot = Path.Combine(Path.GetTempPath(), "ConectaTI_PreRel_" + Guid.NewGuid().ToString("N"));

    private (AppPaths Paths, AppLogger Logger, SettingsService Settings, SqliteRepository Repo, CredentialVaultService Vault, MainViewModel Vm, List<ProcessStartInfo> Launches) CreateHarness()
    {
        var paths = new AppPaths(_tempRoot);
        var logger = new AppLogger(paths);
        var settings = new SettingsService(paths, logger);
        settings.Load();

        // Cria executáveis fictícios temporários para testar geração de planos e lançamentos sem abrir apps reais
        var fakeDir = Path.Combine(_tempRoot, "fake-clients");
        Directory.CreateDirectory(fakeDir);
        string MakeExe(string name)
        {
            var p = Path.Combine(fakeDir, name);
            File.WriteAllText(p, "stub");
            return p;
        }
        settings.Current.MstscExecutablePath = MakeExe("mstsc.exe");
        settings.Current.PuttyExecutablePath = MakeExe("putty.exe");
        settings.Current.OpenSshExecutablePath = MakeExe("ssh.exe");
        settings.Current.WinScpExecutablePath = MakeExe("WinSCP.exe");
        settings.Current.VncExecutablePath = MakeExe("vncviewer.exe");
        settings.Save();

        var repo = new SqliteRepository(paths, logger);
        repo.InitializeAndMigrate();
        var vault = new CredentialVaultService(settings, repo, logger);
        var clipboard = new ClipboardService(logger);
        var launches = new List<ProcessStartInfo>();
        var launcher = new ConnectionLauncherService(
            paths,
            settings,
            repo,
            vault,
            clipboard,
            logger,
            customProcessStarter: psi => { launches.Add(psi); return 4000 + launches.Count; });
        var importExport = new ImportExportService(repo, vault, logger);
        var diag = new NetworkDiagnosticService();
        var vm = new MainViewModel(paths, logger, settings, repo, vault, clipboard, launcher, importExport, diag);
        return (paths, logger, settings, repo, vault, vm, launches);
    }

    [Fact]
    public Task DeleteKey_InListBox_ConfirmsSingleAndBatchDelete_AndPermanentDeleteInTrash()
        => StaTest.RunAsync(async () =>
        {
            LocalizationService.Current.SetLanguage(AppLanguage.Portuguese);
            var h = CreateHarness();
            var c1 = new ConnectionEntry { Name = "AlfaLog ERP", ClientName = "AlfaLog", Host = "198.51.100.11", Port = 3389, Protocol = ConnectionProtocol.Rdp };
            var c2 = new ConnectionEntry { Name = "BetaTextil HCM", ClientName = "BetaTextil", Host = "198.51.100.12", Port = 3389, Protocol = ConnectionProtocol.Rdp };
            var c3 = new ConnectionEntry { Name = "GamaAgro DB", ClientName = "GamaAgro", Host = "198.51.100.13", Port = 22, Protocol = ConnectionProtocol.Ssh };
            await h.Repo.SaveConnectionsBatchAsync([c1, c2, c3]);
            await h.Vm.InitializeAsync(seedDemoIfEmpty: false);

            var prompts = new List<(string Title, string Message)>();
            var confirmAnswer = false;

            var window = new MainWindow(h.Vm);
            try
            {
                window.Show();
                await PumpDispatcherAsync();

                h.Vm.ConfirmDeleteCallback = (title, msg) =>
                {
                    prompts.Add((title, msg));
                    return confirmAnswer;
                };

                var listBox = (ListBox)window.FindName("ConnectionsListBox")!;
                var firstItem = h.Vm.FilteredConnections.First(c => c.Id == c1.Id);
                listBox.SelectedItems.Clear();
                listBox.SelectedItem = firstItem;
                h.Vm.SelectedConnection = firstItem;
                listBox.Focus();
                await PumpDispatcherAsync();

                // 1) Delete cancelado pelo usuário: nada é removido
                confirmAnswer = false;
                RaiseKeyDown(listBox, Key.Delete);
                await PumpDispatcherAsync();
                Assert.Single(prompts);
                Assert.Contains("AlfaLog ERP", prompts[0].Message);
                Assert.Equal(3, h.Vm.TotalConnectionsCount);

                // 2) Delete confirmado para 1 item: move para a Lixeira
                confirmAnswer = true;
                RaiseKeyDown(listBox, Key.Delete);
                await PumpDispatcherAsync();
                Assert.Equal(2, h.Vm.TotalConnectionsCount);
                Assert.Equal(1, h.Vm.TrashCount);

                // 3) Delete em lote para 2 itens selecionados
                prompts.Clear();
                listBox.SelectedItems.Clear();
                foreach (var item in h.Vm.FilteredConnections)
                    listBox.SelectedItems.Add(item);
                RaiseKeyDown(listBox, Key.Delete);
                await PumpDispatcherAsync();
                Assert.Single(prompts);
                Assert.Contains("2", prompts[0].Message);
                Assert.Contains("BetaTextil HCM", prompts[0].Message);
                Assert.Contains("GamaAgro DB", prompts[0].Message);
                Assert.Equal(0, h.Vm.TotalConnectionsCount);
                Assert.Equal(3, h.Vm.TrashCount);

                // 4) Delete dentro da Lixeira: pede exclusão definitiva e remove do banco
                await h.Vm.SetViewModeAsync(ConnectionViewMode.Trash);
                await PumpDispatcherAsync();
                prompts.Clear();
                listBox.SelectedItems.Clear();
                var trashFirst = h.Vm.FilteredConnections.First();
                listBox.SelectedItem = trashFirst;
                h.Vm.SelectedConnection = trashFirst;
                RaiseKeyDown(listBox, Key.Delete);
                await PumpDispatcherAsync();
                Assert.Single(prompts);
                Assert.Contains("Excluir Definitivamente", prompts[0].Title);
                Assert.Equal(2, h.Vm.TrashCount);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task DeleteKey_InsideSearchOrNameTextBox_NeverTriggersConnectionDelete()
        => StaTest.RunAsync(async () =>
        {
            var h = CreateHarness();
            var c1 = new ConnectionEntry { Name = "DeltaCorp PRD", Host = "198.51.100.21", Port = 3389, Protocol = ConnectionProtocol.Rdp };
            await h.Repo.SaveConnectionAsync(c1);
            await h.Vm.InitializeAsync(seedDemoIfEmpty: false);

            var confirmCalled = false;
            var window = new MainWindow(h.Vm);
            try
            {
                window.Show();
                await PumpDispatcherAsync();

                h.Vm.ConfirmDeleteCallback = (_, _) => { confirmCalled = true; return true; };

                var searchBox = (TextBox)window.FindName("SearchTextBox")!;
                searchBox.Focus();
                RaiseKeyDown(searchBox, Key.Delete);
                await PumpDispatcherAsync();

                var nameBox = (TextBox)window.FindName("ConnectionNameTextBox")!;
                nameBox.Focus();
                RaiseKeyDown(nameBox, Key.Delete);
                await PumpDispatcherAsync();

                Assert.False(confirmCalled);
                Assert.Equal(1, h.Vm.TotalConnectionsCount);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public void StartupPriorityService_BuildsValidOnLogonXml_AndHandlesFallbackCleanly()
    {
        var xml = WindowsStartupPriorityService.BuildScheduledTaskXml(
            @"C:\Apps\ConectaTI & Co\ConectaTI.exe",
            StartupWebsitesService.WindowsStartupArg,
            @"CORP\analista.teste");

        var doc = XDocument.Parse(xml);
        XNamespace ns = "http://schemas.microsoft.com/windows/2004/02/mit/task";
        Assert.NotNull(doc.Root?.Element(ns + "Triggers")?.Element(ns + "LogonTrigger"));
        Assert.Equal("5", doc.Root?.Element(ns + "Settings")?.Element(ns + "Priority")?.Value);
        Assert.Equal("PT0S", doc.Root?.Element(ns + "Settings")?.Element(ns + "ExecutionTimeLimit")?.Value);
        Assert.Equal("false", doc.Root?.Element(ns + "Settings")?.Element(ns + "DisallowStartIfOnBatteries")?.Value);
        Assert.Equal("LeastPrivilege", doc.Root?.Element(ns + "Principals")?.Element(ns + "Principal")?.Element(ns + "RunLevel")?.Value);
        Assert.Equal(StartupWebsitesService.WindowsStartupArg, doc.Root?.Element(ns + "Actions")?.Element(ns + "Exec")?.Element(ns + "Arguments")?.Value);

        var runValueName = "ConectaTI_TestStartup_" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            // Modo prioritário bem-sucedido: ativa ScheduledTask e não deixa duplicidade em HKCU\Run
            var okPriority = WindowsStartupPriorityService.ApplyStartupRegistration(
                enabled: true,
                prioritize: true,
                customRunValueName: runValueName,
                exePathOverride: @"C:\Fake\ConectaTI.exe",
                createTaskOverride: (_, _, _) => true,
                deleteTaskOverride: () => true);
            Assert.True(okPriority.Success);
            Assert.Equal(WindowsStartupMode.ScheduledTask, okPriority.ActiveMode);
            Assert.False(WindowsStartupPriorityService.IsRegistryRunEnabled(runValueName));

            // Fallback quando tarefa prioritária falha (ex.: UAC cancelado): cai para RegistryRun
            var fallback = WindowsStartupPriorityService.ApplyStartupRegistration(
                enabled: true,
                prioritize: true,
                customRunValueName: runValueName,
                exePathOverride: @"C:\Fake\ConectaTI.exe",
                createTaskOverride: (_, _, _) => false,
                deleteTaskOverride: () => true);
            Assert.False(fallback.Success);
            Assert.Equal(WindowsStartupMode.RegistryRun, fallback.ActiveMode);

            // Desativação limpa
            var disabled = WindowsStartupPriorityService.ApplyStartupRegistration(
                enabled: false,
                prioritize: false,
                customRunValueName: runValueName,
                exePathOverride: @"C:\Fake\ConectaTI.exe",
                createTaskOverride: (_, _, _) => true,
                deleteTaskOverride: () => true);
            Assert.True(disabled.Success);
            Assert.Equal(WindowsStartupMode.Disabled, disabled.ActiveMode);
            Assert.False(WindowsStartupPriorityService.IsRegistryRunEnabled(runValueName));
        }
        finally
        {
            WindowsStartupPriorityService.ApplyStartupRegistration(
                enabled: false,
                prioritize: false,
                customRunValueName: runValueName,
                createTaskOverride: (_, _, _) => false,
                deleteTaskOverride: () => true);
        }
    }

    [Fact]
    public async Task ExternalClientDetector_AndSinglePassInitialize_AvoidRedundantWork()
    {
        var h = CreateHarness();
        // Todos os caminhos já preenchidos no harness -> não deve relatar mudança
        Assert.False(ExternalClientDetector.AutoPopulateMissingPaths(h.Settings.Current));
        Assert.False(ExternalClientDetector.EnsureDefaultMstscPath(h.Settings.Current));

        var active = new ConnectionEntry { Name = "Orion ERP", Host = "198.51.100.31", Port = 3389 };
        var deleted = new ConnectionEntry { Name = "Orion Antigo", Host = "198.51.100.32", Port = 3389, IsDeleted = true };
        await h.Repo.SaveConnectionsBatchAsync([active, deleted]);

        await h.Vm.InitializeAsync(seedDemoIfEmpty: false);
        Assert.Equal(1, h.Vm.TotalConnectionsCount);
        Assert.Equal(1, h.Vm.TrashCount);
        Assert.Equal(active.Id, h.Vm.SelectedConnection?.Id);
    }

    [Fact]
    public void RdpQuickRedirections_AndWindowTracker_WorkWithoutSchemaMigration()
    {
        var entry = new ConnectionEntry
        {
            Name = "Sigma ERP",
            Host = "198.51.100.40",
            Port = 3389,
            Environment = EnvironmentType.Production
        };

        Assert.True(entry.RdpOptions.RedirectClipboard);
        Assert.False(entry.RdpOptions.RedirectDrives);
        Assert.False(entry.RdpOptions.RedirectPrinters);
        Assert.False(entry.RdpOptions.PinConnectionBar);

        var baseline = entry.RdpOptions.Clone();
        entry.RdpOptions.RedirectDrives = true;
        entry.RdpOptions.RedirectPrinters = true;
        entry.RdpOptions.PinConnectionBar = true;
        entry.RdpOptions.RedirectClipboard = false;

        Assert.False(entry.RdpOptions.SameValues(baseline));

        var built = RdpFileService.Build(entry);
        Assert.Contains("drivestoredirect:s:*", built);
        Assert.Contains("redirectdrives:i:1", built);
        Assert.Contains("redirectprinters:i:1", built);
        Assert.Contains("pinconnectionbar:i:1", built);
        Assert.Contains("redirectclipboard:i:0", built);

        // Round-trip de importação .rdp preserva os 4 checkboxes
        var imported = RdpFileService.Import(built, "Sigma ERP").Entry;
        Assert.False(imported.RdpOptions.RedirectClipboard);
        Assert.True(imported.RdpOptions.RedirectDrives);
        Assert.True(imported.RdpOptions.RedirectPrinters);
        Assert.True(imported.RdpOptions.PinConnectionBar);

        // Formatação do RdpSessionWindowTracker
        var title = RdpSessionWindowTracker.FormatWindowTitle("Sigma ERP", "198.51.100.40:3389");
        Assert.Contains("Sigma ERP", title);
        Assert.Contains("198.51.100.40:3389", title);

        var prodBadge = RdpSessionWindowTracker.FormatOverlayBadgeText("Sigma ERP", EnvironmentType.Production, "198.51.100.40");
        Assert.Equal("[PROD] Sigma ERP", prodBadge);
        Assert.DoesNotContain("198.51.100.40", prodBadge);

        var testBadge = RdpSessionWindowTracker.FormatOverlayBadgeText("Sigma HML", EnvironmentType.Staging, "198.51.100.41");
        Assert.Equal("[HML] Sigma HML", testBadge);
        Assert.DoesNotContain("198.51.100.41", testBadge);

        using var tracker = new RdpSessionWindowTracker();
        tracker.TrackLaunchedSession(999991, "Sigma ERP", EnvironmentType.Production, "198.51.100.40");
        Assert.Equal(1, tracker.TrackedSessionCount);
        Assert.True(tracker.UntrackSession(999991));
        Assert.Equal(0, tracker.TrackedSessionCount);
    }

    [Fact]
    public async Task AutoPuttyEnhancements_MultiConnect_ProtocolOverride_AndTrayQueries_PreservePersistedRecords()
    {
        var h = CreateHarness();
        var ssh = new ConnectionEntry
        {
            Name = "Linux App 01",
            Host = "198.51.100.51",
            Port = 2222,
            Username = "suporte",
            Protocol = ConnectionProtocol.Ssh,
            IsFavorite = true,
            IsActive = true
        };
        var rdp = new ConnectionEntry
        {
            Name = "Windows ERP 01",
            Host = "198.51.100.52",
            Port = 3389,
            Username = "analista",
            Protocol = ConnectionProtocol.Rdp,
            IsFavorite = false,
            IsActive = true
        };
        var inactiveFav = new ConnectionEntry
        {
            Name = "Antigo Inativo",
            Host = "198.51.100.53",
            Port = 3389,
            Protocol = ConnectionProtocol.Rdp,
            IsFavorite = true,
            IsActive = false
        };
        await h.Repo.SaveConnectionsBatchAsync([ssh, rdp, inactiveFav]);
        await h.Vm.InitializeAsync(seedDemoIfEmpty: false);

        // 1) Multi-Connect abre os 2 acessos sem gravar rascunhos pendentes
        h.Vm.EditingEntry.Name = "Rascunho Nao Salvo";
        var started = await h.Vm.ConnectMultipleAsync([ssh, rdp]);
        Assert.Equal(2, started);
        Assert.Equal(2, h.Launches.Count);
        var persistedSsh = await h.Repo.GetConnectionByIdAsync(ssh.Id);
        Assert.Equal("Linux App 01", persistedSsh!.Name);

        // 2) Abrir com protocolo alternativo: SSH -> WinSCP (SFTP) mantém porta 2222; SSH -> RDP usa 3389; cadastro original permanece intacto
        h.Launches.Clear();
        Assert.True(await h.Vm.ConnectWithProtocolOverrideAsync(ssh, ConnectionProtocol.Sftp));
        Assert.Single(h.Launches);
        Assert.EndsWith("WinSCP.exe", h.Launches[0].FileName, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(h.Launches[0].ArgumentList, a => a.Contains("sftp://suporte@198.51.100.51:2222/", StringComparison.OrdinalIgnoreCase));

        h.Launches.Clear();
        Assert.True(await h.Vm.ConnectWithProtocolOverrideAsync(ssh, ConnectionProtocol.Rdp));
        Assert.Single(h.Launches);
        Assert.EndsWith("mstsc.exe", h.Launches[0].FileName, StringComparison.OrdinalIgnoreCase);

        var sshAfterOverride = await h.Repo.GetConnectionByIdAsync(ssh.Id);
        Assert.Equal(ConnectionProtocol.Ssh, sshAfterOverride!.Protocol);
        Assert.Equal(2222, sshAfterOverride.Port);

        // 3) Consultas rápidas da bandeja excluem inativos e retornam recentes ordenados
        var trayFavs = h.Vm.GetTrayFavoriteConnections();
        Assert.Single(trayFavs);
        Assert.Equal(ssh.Id, trayFavs[0].Id);

        var trayRecents = h.Vm.GetTrayRecentConnections();
        Assert.Equal(2, trayRecents.Count);
    }

    [Fact]
    public void StartupUpdatePrompt_ShouldPromptLogic_RespectsPreferenceAndDismissedVersion()
    {
        var available = new UpdateCheckResult(
            Success: true,
            IsUpdateAvailable: true,
            InstalledVersion: "2.2.0",
            AvailableVersion: "2.3.0",
            InstalledHotKeyTextVersion: "2.2.0",
            AvailableHotKeyTextVersion: "2.3.0",
            StatusMessage: "Nova versão disponível",
            ReleaseNotes: "- Inicialização acelerada\n- Badge WTS");

        var upToDate = available with { IsUpdateAvailable = false, AvailableVersion = "2.2.0" };
        var failed = available with { Success = false, IsUpdateAvailable = false, ErrorMessage = "Offline" };

        var settings = new AppSettings { AutoCheckUpdatesOnStartup = true, DismissedUpdateVersion = string.Empty };

        Assert.False(AppUpdateService.ShouldPromptForUpdate(null, settings));
        Assert.False(AppUpdateService.ShouldPromptForUpdate(upToDate, settings));
        Assert.False(AppUpdateService.ShouldPromptForUpdate(failed, settings));
        Assert.True(AppUpdateService.ShouldPromptForUpdate(available, settings));

        // Desabilitado nas configurações
        settings.AutoCheckUpdatesOnStartup = false;
        Assert.False(AppUpdateService.ShouldPromptForUpdate(available, settings));

        // Reabilitado, porém versão v2.3.0 ignorada
        settings.AutoCheckUpdatesOnStartup = true;
        settings.DismissedUpdateVersion = "v2.3.0";
        Assert.False(AppUpdateService.ShouldPromptForUpdate(available, settings));

        // Quando surgir versão ainda mais recente (2.4.0), volta a alertar
        var newer = available with { AvailableVersion = "2.4.0" };
        Assert.True(AppUpdateService.ShouldPromptForUpdate(newer, settings));
    }

    [Fact]
    public Task StartupUpdatePopup_HandlesOfflineSilently_PersistsDismissedVersion_AndConstructsDialog()
        => StaTest.RunAsync(async () =>
        {
            var h = CreateHarness();
            await h.Vm.InitializeAsync(seedDemoIfEmpty: false);

            var window = new MainWindow(h.Vm);
            try
            {
                var v230 = new UpdateCheckResult(
                    Success: true,
                    IsUpdateAvailable: true,
                    InstalledVersion: "2.2.0",
                    AvailableVersion: "2.3.0",
                    InstalledHotKeyTextVersion: "2.2.0",
                    AvailableHotKeyTextVersion: "2.3.0",
                    StatusMessage: "Nova versão disponível",
                    ReleaseNotes: "Melhorias de inicialização e bandeja.");

                // 1) Construção do popup temático sem erros em STA
                var dialog = new UpdateAvailableDialog(v230);
                Assert.Equal(UpdatePromptDecision.RemindLater, dialog.Decision);

                // 2) Falha de rede/exceção na checagem é silenciada sem interromper a UI
                var promptCalls = 0;
                var offlineDecision = await window.CheckForUpdatesSilentlyOnStartupAsync(
                    checkerOverride: _ => throw new InvalidOperationException("Sem conexão"),
                    initialDelay: TimeSpan.Zero,
                    promptOverride: _ =>
                    {
                        promptCalls++;
                        return UpdatePromptDecision.RemindLater;
                    });
                Assert.Null(offlineDecision);
                Assert.Equal(0, promptCalls);

                // 3) "Ignorar esta versão" persiste DismissedUpdateVersion e suprime novo alerta para v2.3.0
                var skipDecision = await window.CheckForUpdatesSilentlyOnStartupAsync(
                    checkerOverride: _ => Task.FromResult(v230),
                    initialDelay: TimeSpan.Zero,
                    promptOverride: _ =>
                    {
                        promptCalls++;
                        return UpdatePromptDecision.SkipThisVersion;
                    });
                Assert.Equal(UpdatePromptDecision.SkipThisVersion, skipDecision);
                Assert.Equal(1, promptCalls);
                Assert.Equal("2.3.0", h.Settings.Current.DismissedUpdateVersion);

                var reloadedSettings = new SettingsService(h.Paths, h.Logger).Load();
                Assert.Equal("2.3.0", reloadedSettings.DismissedUpdateVersion);

                var suppressed = await window.CheckForUpdatesSilentlyOnStartupAsync(
                    checkerOverride: _ => Task.FromResult(v230),
                    initialDelay: TimeSpan.Zero,
                    promptOverride: _ =>
                    {
                        promptCalls++;
                        return UpdatePromptDecision.UpdateNow;
                    });
                Assert.Null(suppressed);
                Assert.Equal(1, promptCalls);

                // 4) Nova versão v2.4.0 volta a acionar o popup normalmente
                var v240 = v230 with { AvailableVersion = "2.4.0" };
                var newerDecision = await window.CheckForUpdatesSilentlyOnStartupAsync(
                    checkerOverride: _ => Task.FromResult(v240),
                    initialDelay: TimeSpan.Zero,
                    promptOverride: _ =>
                    {
                        promptCalls++;
                        return UpdatePromptDecision.RemindLater;
                    });
                Assert.Equal(UpdatePromptDecision.RemindLater, newerDecision);
                Assert.Equal(2, promptCalls);
            }
            finally
            {
                window.Close();
            }
        });

    [Fact]
    public Task HeaderFixedButtons_ActionBarAlignment_AndInvertedVpnSectionOrder_WorkCorrectly()
        => StaTest.RunAsync(async () =>
        {
            var h = CreateHarness();
            var entry = new ConnectionEntry
            {
                Name = "Orion VPN Server",
                Host = "198.51.100.77",
                Port = 3389,
                VpnName = "Orion-Tunnel",
                VpnApp = "FortiClient"
            };
            await h.Repo.SaveConnectionAsync(entry);
            await h.Vm.InitializeAsync(seedDemoIfEmpty: false);

            var window = new MainWindow(h.Vm);
            try
            {
                window.Width = 620;
                window.Height = 500;
                window.UpdateAdaptiveHeaderAndPaneBounds(620);

                var importBtn = (Button)window.FindName("ImportRdpButton");
                var pinBtn = (System.Windows.Controls.Primitives.ToggleButton)window.FindName("AlwaysOnTopHeaderButton");
                var updatesBtn = (Button)window.FindName("CheckUpdatesHeaderButton");
                var menuPin = (MenuItem)window.FindName("MenuAlwaysOnTopItem");

                Assert.Equal(Visibility.Visible, importBtn.Visibility);
                Assert.Equal(Visibility.Visible, pinBtn.Visibility);
                Assert.Equal(Visibility.Visible, updatesBtn.Visibility);

                // Toggle "Sempre no topo" na barra superior sincroniza Topmost, menu e settings.json
                Assert.False(window.Topmost);
                pinBtn.IsChecked = true;
                pinBtn.RaiseEvent(new RoutedEventArgs(System.Windows.Controls.Primitives.ButtonBase.ClickEvent));
                Assert.True(window.Topmost);
                Assert.True(menuPin.IsChecked);
                Assert.True(h.Settings.Current.AlwaysOnTop);

                // Botão Conectar VPN abaixo de Conectar e alinhado de ponta a ponta
                var connectBtn = (Button)window.FindName("ConnectMainButton");
                var connectVpnBtn = (Button)window.FindName("ConnectVpnMainButton");
                Assert.Equal(HorizontalAlignment.Stretch, connectBtn.HorizontalAlignment);
                Assert.Equal(HorizontalAlignment.Stretch, connectVpnBtn.HorizontalAlignment);
                Assert.Equal(Visibility.Visible, connectVpnBtn.Visibility);

                // VPN do cliente deve aparecer acima de Mais opções no painel de detalhes
                var vpnExpander = (Expander)window.FindName("ClientVpnExpander");
                var moreExpander = (Expander)window.FindName("MoreOptionsExpander");
                var parentPanel = Assert.IsType<StackPanel>(vpnExpander.Parent);
                Assert.Same(parentPanel, moreExpander.Parent);
                Assert.True(
                    parentPanel.Children.IndexOf(vpnExpander) < parentPanel.Children.IndexOf(moreExpander),
                    "O bloco 'VPN do cliente' deve aparecer acima de 'Mais opções'.");
            }
            finally
            {
                window.Close();
            }
        });

    [Theory]
    [InlineData(480, 380)]
    [InlineData(620, 500)]
    [InlineData(1000, 700)]
    [InlineData(1920, 1080)]
    public void VpnProfilePicker_BoundsAreProportionalToWindow(double windowWidth, double windowHeight)
    {
        var (width, maxHeight) = MainWindow.CalculateVpnProfilePickerBounds(windowWidth, windowHeight);

        Assert.InRange(width, 220, windowWidth - 20);
        Assert.InRange(maxHeight, 180, windowHeight - 20);
        Assert.True(width <= 520);
        Assert.True(maxHeight <= 480);
    }

    [Fact]
    public Task VpnProfilePicker_ScrollableOverlay_FiltersAndAppliesDraftWithoutAutoSaving()
        => StaTest.RunAsync(async () =>
        {
            var h = CreateHarness();
            var entry = new ConnectionEntry
            {
                Name = "Orion Servidor",
                Host = "198.51.100.88",
                Port = 3389
            };
            await h.Repo.SaveConnectionAsync(entry);
            await h.Vm.InitializeAsync(seedDemoIfEmpty: false);

            var profiles = Enumerable.Range(1, 45)
                .Select(i => new DiscoveredVpnProfile(
                    ProfileName: i == 37 ? "São Paulo Matriz VPN" : $"Cliente Ficticio {i:00}",
                    SuggestedApp: i % 2 == 0 ? "FortiClient" : "OpenVPN Connect",
                    SuggestedServer: $"198.51.100.{100 + i}"))
                .ToList();

            var window = new MainWindow(h.Vm);
            try
            {
                window.Width = 620;
                window.Height = 500;
                window.Show();
                await PumpDispatcherAsync();

                await window.OpenVpnProfilePickerAsync(profiles);
                await PumpDispatcherAsync();

                var overlay = (Grid)window.FindName("VpnProfilePickerOverlay");
                var card = (Border)window.FindName("VpnProfilePickerCard");
                var listBox = (ListBox)window.FindName("VpnProfilesListBox");
                var filterBox = (TextBox)window.FindName("VpnProfileFilterBox");

                Assert.Equal(Visibility.Visible, overlay.Visibility);
                Assert.True(card.Width < window.Width);
                Assert.True(card.MaxHeight < window.Height);
                Assert.Equal(ScrollBarVisibility.Auto, ScrollViewer.GetVerticalScrollBarVisibility(listBox));
                Assert.Equal(45, listBox.Items.Count);

                // Filtro sem diferenciar acentos/maiúsculas encontra o perfil #37
                filterBox.Text = "sao paulo";
                await PumpDispatcherAsync();
                Assert.Single(listBox.Items);

                // Enter no filtro seleciona o perfil correspondente no rascunho em memória sem persistir no SQLite
                RaiseKeyDown(filterBox, Key.Enter);
                await PumpDispatcherAsync();

                Assert.Equal(Visibility.Collapsed, overlay.Visibility);
                Assert.Equal("São Paulo Matriz VPN", h.Vm.EditingEntry.VpnName);
                Assert.Equal("OpenVPN Connect", h.Vm.EditingEntry.VpnApp);
                Assert.Equal("198.51.100.137", h.Vm.EditingEntry.VpnServer);
                Assert.True(h.Vm.HasPendingChanges);

                var persisted = await h.Repo.GetConnectionByIdAsync(entry.Id);
                Assert.Equal(string.Empty, persisted!.VpnName);

                // Reabre e testa fechamento via Esc sem alterar o rascunho
                await window.OpenVpnProfilePickerAsync(profiles);
                await PumpDispatcherAsync();
                Assert.Equal(Visibility.Visible, overlay.Visibility);

                RaiseKeyDown(filterBox, Key.Escape);
                await PumpDispatcherAsync();
                Assert.Equal(Visibility.Collapsed, overlay.Visibility);
                Assert.Equal("São Paulo Matriz VPN", h.Vm.EditingEntry.VpnName);
            }
            finally
            {
                window.Close();
            }
        });

    private static void RaiseKeyDown(UIElement target, Key key)
    {
        var source = PresentationSource.FromVisual(target)
            ?? throw new InvalidOperationException("PresentationSource indisponível no teste STA.");
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
        {
            RoutedEvent = UIElement.PreviewKeyDownEvent
        };
        target.RaiseEvent(args);
    }

    private static async Task PumpDispatcherAsync()
    {
        await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
        await Task.Delay(30);
        await Dispatcher.Yield(DispatcherPriority.Background);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch { }
    }
}
