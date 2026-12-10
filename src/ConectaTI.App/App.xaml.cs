using System.Windows;
using ConectaTI.App.Data;
using ConectaTI.App.Security;
using ConectaTI.App.Services;
using ConectaTI.App.Services.Diagnostics;
using ConectaTI.App.Services.ImportExport;
using ConectaTI.App.Services.Launchers;
using ConectaTI.App.Services.Updates;
using ConectaTI.App.ViewModels;

namespace ConectaTI.App;

public partial class App : Application
{
    private CredentialVaultService? _sessionVault;
    public bool IsIsolatedHost { get; set; }
    public string? ExplicitDataDirectory { get; private set; }

    protected override async void OnStartup(StartupEventArgs e)
    {
        if (IsIsolatedHost) return;
        base.OnStartup(e);

        if (WindowsStartupPriorityService.TryHandleHelperCommand(e.Args, out var startupHelperExitCode))
        {
            Shutdown(startupHelperExitCode);
            return;
        }

        // Modo auxiliar elevado efêmero para automação UIA de janelas VPN que rodam como Administrador (ex.: FortiClient)
        if (await VpnElevationBridge.TryExecuteHelperModeAsync(e.Args))
        {
            Shutdown(0);
            return;
        }

        if (Array.IndexOf(e.Args, "--rollback-update") >= 0)
        {
            var ok = AppUpdateService.RestorePreviousInstallation(AppContext.BaseDirectory, string.Empty, out var err);
            if (!ok)
            {
                MessageBox.Show(err ?? "Não foi possível restaurar a versão anterior.", "ConectaTI — Recuperação", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown(1);
                return;
            }
            Shutdown(0);
            return;
        }

        string? explicitDataDirectory = null;
        var directoryIndex = Array.IndexOf(e.Args, "--data-dir");
        if (directoryIndex >= 0)
        {
            if (directoryIndex + 1 >= e.Args.Length || string.IsNullOrWhiteSpace(e.Args[directoryIndex + 1]))
            {
                MessageBox.Show(L.Text("Informe uma pasta após --data-dir."), "ConectaTI", MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown(1);
                return;
            }
            explicitDataDirectory = Path.GetFullPath(e.Args[directoryIndex + 1]);
        }
        ExplicitDataDirectory = explicitDataDirectory;
        var paths = new AppPaths(explicitDataDirectory);
        if (!paths.IsDataDirectoryWritable)
        {
            var res = MessageBox.Show(
                L.Format("A pasta do aplicativo ('{0}') não possui permissão de gravação de arquivos.\n\nDeseja selecionar uma pasta com permissão de escrita para armazenar o banco de dados e as configurações?", (paths.RootDirectory)),
                L.Text("ConectaTI — Permissão de Pasta"),
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);

            if (res == MessageBoxResult.Yes)
            {
                var dialog = new Microsoft.Win32.OpenFolderDialog
                {
                    Title = L.Text("Selecione a pasta de dados do ConectaTI")
                };
                if (dialog.ShowDialog() == true && !string.IsNullOrWhiteSpace(dialog.FolderName))
                {
                    AppPaths.SaveDataLocationPointer(dialog.FolderName);
                    paths = new AppPaths(dialog.FolderName);
                }
            }
        }

        var logger = new AppLogger(paths);
        logger.Info("Startup", $"Iniciando ConectaTI v{typeof(App).Assembly.GetName().Version}...");

        // Migração segura e consistente de bases legadas (%LOCALAPPDATA%\ConectaTI\conectati.db)
        if (explicitDataDirectory == null)
            await Task.Run(() => DatabaseMigrationManager.EnsureDatabaseMigrated(paths, logger));

        DispatcherUnhandledException += (_, args) =>
        {
            logger.Error("Unhandled", "Exceção não tratada na interface WPF.", args.Exception);
            MessageBox.Show(
                L.Format("Ocorreu um erro inesperado:\n{0}", (args.Exception.Message)),
                L.Text("ConectaTI — Erro"),
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            args.Handled = true;
        };

        var settingsService = new SettingsService(paths, logger);
        var settings = settingsService.Load();
        if (ExternalClientDetector.EnsureDefaultMstscPath(settings))
            settingsService.Save();

        LocalizationService.Current.SetLanguage(settings.Language);
        ViewPreferencesService.Apply(settings);
        ThemeService.ApplyTheme(settings.Theme);

        var repository = new SqliteRepository(paths, logger);
        var vaultService = new CredentialVaultService(settingsService, repository, logger);
        _sessionVault = vaultService;
        var clipboardService = new ClipboardService(logger);
        var launcherService = new ConnectionLauncherService(paths, settingsService, repository, vaultService, logger);
        var importExportService = new ImportExportService(repository, vaultService, logger);
        var diagnosticService = new NetworkDiagnosticService();

        var mainVm = new MainViewModel(
            paths,
            logger,
            settingsService,
            repository,
            vaultService,
            clipboardService,
            launcherService,
            importExportService,
            diagnosticService);

        // Preserva integralmente a base de dados existente do usuário sem recarregar exemplos fictícios
        await mainVm.InitializeAsync(seedDemoIfEmpty: false);

        var mainWindow = new MainWindow(mainVm);
        MainWindow = mainWindow;
        RdpSessionWindowTracker.Shared.Configure(mainWindow.Dispatcher, () => settingsService.Current.ShowRdpSessionOverlayBadge);

        var isWindowsStartup = StartupWebsitesService.IsWindowsStartupInvocation(e.Args);
        if (isWindowsStartup && settings.MinimizeToSystemTray && settings.StartMinimizedToTrayOnWindowsStartup)
        {
            mainWindow.StartMinimizedToTray();
        }
        else
        {
            mainWindow.Show();
        }

        // Tarefas pós-abertura fora do caminho crítico da interface
        _ = Task.Run(() =>
        {
            try
            {
                if (ExternalClientDetector.AutoPopulateMissingPaths(settings))
                    settingsService.Save();
            }
            catch { }

            if (explicitDataDirectory == null)
            {
                HotKeyTextService.UpgradeStartupCommandIfPresent();
                if (isWindowsStartup && settings.OpenStartupWebsites)
                {
                    StartupWebsitesService.LaunchConfiguredWebsites(settings, logger);
                }
            }
        });

        if (Array.IndexOf(e.Args, "--check-updates") >= 0)
        {
            _ = mainWindow.Dispatcher.BeginInvoke(new Action(mainWindow.OpenUpdatesCheckFromExternalTrigger));
        }
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _sessionVault?.Lock();
        try
        {
            RdpSessionWindowTracker.Shared.Dispose();
        }
        catch { }
        try
        {
            WindowsCredentialVaultInterop.CleanupAllManagedRdpCredentials();
        }
        catch
        {
        }
        base.OnExit(e);
    }
}
