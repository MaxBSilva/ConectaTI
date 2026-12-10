using System.Collections.ObjectModel;
using System.ComponentModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ConectaTI.App.Data;
using ConectaTI.App.Editing;
using ConectaTI.App.Helpers;
using ConectaTI.App.Models;
using ConectaTI.App.Security;
using ConectaTI.App.Services;
using ConectaTI.App.Services.Connections;
using ConectaTI.App.Services.Diagnostics;
using ConectaTI.App.Services.ImportExport;
using ConectaTI.App.Services.Launchers;

namespace ConectaTI.App.ViewModels;

public partial class MainViewModel : ObservableObject
{
    public const string AllClientsFilterLabel = "Todos os Clientes";
    public const string AllEnvironmentsFilterLabel = "Todos os Ambientes";
    public const string AllProtocolsFilterLabel = "Todos os Tipos";

    private readonly AppPaths _paths;
    private readonly AppLogger _logger;
    private readonly SettingsService _settingsService;
    private readonly SqliteRepository _repository;
    private readonly CredentialVaultService _vaultService;
    private readonly ITextClipboard _clipboardService;
    private readonly ConnectionCredentialService _credentials;
    private readonly ConnectionLauncherService _launcherService;
    private readonly VpnClientLauncherService _vpnLauncherService;
    private readonly ImportExportService _importExportService;
    private readonly INetworkConnectivityProbe _diagnosticService;
    private readonly AppDiagnosticService _appDiagnosticService;

    private List<ConnectionEntry> _connectionsOutsideTrash = new();
    private List<ConnectionEntry> _connectionsInTrash = new();
    private readonly PasswordRevealLease _passwordReveal = new();
    private readonly PasswordRevealLease _vpnPasswordReveal = new();
    private CancellationTokenSource? _diagnosticCts;
    private bool _suppressSelectionGuard;
    private bool _updatingInlineFields;
    private readonly ConnectionEditWorkspace _workspace = new();
    private IReadOnlyDictionary<string, ConnectionEditSession> EditSessions => _workspace.Sessions;
    private ConnectionEditSession? ActiveEditSession => _workspace.Active;
    private long EditorGeneration => _workspace.Generation;
    private long _reloadGeneration;
    private long _dataRevision;
    private readonly ConnectionPersistenceService _persistence;
    private readonly System.Windows.Threading.Dispatcher? _uiDispatcher =
        SynchronizationContext.Current is System.Windows.Threading.DispatcherSynchronizationContext
            ? System.Windows.Threading.Dispatcher.CurrentDispatcher : null;
    public ObservableCollection<ConnectionEntry> NewDrafts => _workspace.NewDrafts;
    [ObservableProperty] private ConnectionEntry? _selectedNewDraft;
    partial void OnSelectedNewDraftChanged(ConnectionEntry? value)
    {
        if (!_suppressSelectionGuard && value != null && EditSessions.TryGetValue(value.Id, out var session))
        {
            CaptureSession();
            var previous = _suppressSelectionGuard;
            _suppressSelectionGuard = true;
            try { SelectedConnection = null; LoadSession(session); }
            finally { _suppressSelectionGuard = previous; }
        }
    }
    public bool HasPendingChanges => HasUnsavedChanges();
    public bool HasAnyUnsavedDrafts => HasPendingChanges || EditSessions.Values.Any(d => d.IsDirty) || NewDrafts.Count > 0;
    public bool CanSave => !IsSaving && HasPendingChanges && !IsTrashMode;
    public bool CanDiscardChanges => !IsSaving && (HasPendingChanges || IsNewRecord);
    public string SaveButtonText => IsSaving ? L.Text("Salvando...") : HasPendingChanges ? L.Text("Salvar alterações") : L.Text("Salvar");
    public string PendingChangesText => HasPendingChanges
        ? L.Text("Alterações não salvas. Salve antes de fechar.")
        : EditSessions.Values.Any(d => d.IsDirty) ? L.Text("Há rascunhos não salvos. Salve antes de fechar.") : string.Empty;

    private void NotifyEditState()
    {
        OnPropertyChanged(nameof(HasPendingChanges));
        OnPropertyChanged(nameof(CanSave));
        OnPropertyChanged(nameof(CanDiscardChanges));
        OnPropertyChanged(nameof(SaveButtonText));
        OnPropertyChanged(nameof(PendingChangesText));
    }
    partial void OnIsSavingChanged(bool value) { NotifyEditState(); OnPropertyChanged(nameof(CanBatchEdit)); }
    private void EditingEntryChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (_suppressSelectionGuard) return;
        if (ActiveEditSession != null) ActiveEditSession.RecordFieldEdit();
        if (!_updatingInlineFields)
        {
            var previous = _suppressSelectionGuard;
            _suppressSelectionGuard = true;
            try
            {
                if (e.PropertyName is nameof(ConnectionEntry.Host) or nameof(ConnectionEntry.Port))
                    InlineHostAndPort = HostPortParser.FormatDisplay(EditingEntry.Host, EditingEntry.Port, EditingEntry.Protocol);
                if (e.PropertyName is nameof(ConnectionEntry.Username) or nameof(ConnectionEntry.Domain))
                    InlineUserWithDomain = UserIdentityFormatter.FormatDisplay(EditingEntry.Username, EditingEntry.Domain);
            }
            finally { _suppressSelectionGuard = previous; }
        }
        CaptureSession();
        NotifyEditState();
        if (e.PropertyName == nameof(ConnectionEntry.CredentialId)) NotifyPasswordStatusProperties();
        if (e.PropertyName == nameof(ConnectionEntry.VpnCredentialId)) NotifyVpnPasswordStatusProperties();
        if (e.PropertyName is nameof(ConnectionEntry.VpnName) or nameof(ConnectionEntry.VpnApp) or nameof(ConnectionEntry.VpnServer) or nameof(ConnectionEntry.VpnUsername) or nameof(ConnectionEntry.VpnNotes) or nameof(ConnectionEntry.VpnCredentialId) or nameof(ConnectionEntry.HasVpnConfigured))
        {
            OnPropertyChanged(nameof(CanCopyVpnName));
            OnPropertyChanged(nameof(CanCopyVpnServer));
            OnPropertyChanged(nameof(CanCopyVpnUsername));
            OnPropertyChanged(nameof(CanCopyVpnPassword));
            OnPropertyChanged(nameof(CanOpenVpnClient));
        }
    }
    private void CaptureSession()
    {
        if (ActiveEditSession == null) return;
        ActiveEditSession.CaptureForm(InlineHostAndPort, InlineUserWithDomain, InlinePasswordInput, InlineCredentialName, InlineVpnPasswordInput);
    }
    partial void OnEditingEntryChanged(ConnectionEntry? oldValue, ConnectionEntry newValue)
    {
        if (_suppressSelectionGuard || ActiveEditSession == null) return;
        if (newValue.Id != ActiveEditSession.Entry.Id)
            throw new InvalidOperationException(L.Text("Troque de acesso pela seleção, usando seu ID."));
        if (oldValue != null) oldValue.PropertyChanged -= EditingEntryChanged;
        ActiveEditSession.Entry = newValue;
        ActiveEditSession.RecordFieldEdit();
        newValue.PropertyChanged += EditingEntryChanged;
        NotifyEditState();
    }
    partial void OnInlinePasswordInputChanged(string value)
    {
        if (!_suppressSelectionGuard && ActiveEditSession != null)
        {
            ActiveEditSession.UpdatePassword(value);
            var previous = _suppressSelectionGuard;
            _suppressSelectionGuard = true;
            try { IsPasswordMarkedForRemoval = ActiveEditSession.PasswordIntent == PasswordEditIntent.Remove; }
            finally { _suppressSelectionGuard = previous; }
        }
        NotifyPasswordStatusProperties();
    }
    // Called only for intentional edits, including erasing an actually revealed password.
    public void UpdatePasswordFromUser(string value)
    {
        if (value == InlinePasswordInput && value.Length == 0 && ActiveEditSession?.LoadedPassword != null)
            MarkPasswordForRemoval();
        else InlinePasswordInput = value;
    }
    partial void OnInlineVpnPasswordInputChanged(string value)
    {
        if (!_suppressSelectionGuard && ActiveEditSession != null)
        {
            ActiveEditSession.UpdateVpnPassword(value);
            var previous = _suppressSelectionGuard;
            _suppressSelectionGuard = true;
            try { IsVpnPasswordMarkedForRemoval = ActiveEditSession.VpnPasswordIntent == PasswordEditIntent.Remove; }
            finally { _suppressSelectionGuard = previous; }
        }
        NotifyVpnPasswordStatusProperties();
    }
    public void UpdateVpnPasswordFromUser(string value)
    {
        if (value == InlineVpnPasswordInput && value.Length == 0 && ActiveEditSession?.LoadedVpnPassword != null)
            MarkVpnPasswordForRemoval();
        else InlineVpnPasswordInput = value;
    }
    public void ClearSessionDrafts()
    {
        HideRevealedPassword();
        HideRevealedVpnPassword();
        if (ActiveEditSession != null) EditingEntry.PropertyChanged -= EditingEntryChanged;
        _workspace.Clear();
        InlinePasswordInput = string.Empty;
        InlineVpnPasswordInput = string.Empty;
    }

    public Func<string, UnsavedChangesChoice>? ConfirmUnsavedChangesCallback { get; set; }
    public Func<string, bool>? ConfirmDiscardUnsavedChangesCallback { get; set; }
    public Func<string, string, bool>? ConfirmDeleteCallback { get; set; }
    public Func<ConnectionEntry, NetworkDiagnosticResult, string, VpnUnreachableDecision>? PromptUnreachableVpnCallback { get; set; }
    public Action<string, string>? ShowErrorDialogCallback { get; set; }
    public Action? OpenExecutableSettingsCallback { get; set; }
    public event Action? FilteredListUpdated;

    public ObservableCollection<NavigationNodeViewModel> NavigationNodes { get; } = new();
    [ObservableProperty]
    private ObservableCollection<ConnectionEntry> _filteredConnections = new();
    public ObservableCollection<SavedCredential> AvailableCredentials { get; } = new();
    public ObservableCollection<string> ClientFilterOptions { get; } = new() { AllClientsFilterLabel };

    public IReadOnlyList<SelectableOption<ConnectionTypeOption>> ConnectionTypeOptions { get; } =
    [
        new(ConnectionTypeOption.Mstsc, "Área de Trabalho Remota (MSTSC)"),
        new(ConnectionTypeOption.SshPutty, "SSH — PuTTY"),
        new(ConnectionTypeOption.SshOpenSsh, "SSH — OpenSSH"),
        new(ConnectionTypeOption.Vnc, "VNC"),
        new(ConnectionTypeOption.WinScpSftp, "WinSCP — SFTP"),
        new(ConnectionTypeOption.WinScpScp, "WinSCP — SCP")
    ];

    [ObservableProperty]
    private ConnectionTypeOption _selectedConnectionType = ConnectionTypeOption.Mstsc;

    public IReadOnlyList<string> EnvironmentFilterOptions { get; } =
    [
        AllEnvironmentsFilterLabel,
        "Produção",
        "Homologação",
        "Teste",
        "Não informado"
    ];

    public IReadOnlyList<string> ProtocolFilterOptions { get; } =
    [
        AllProtocolsFilterLabel,
        "Área de Trabalho Remota (MSTSC)",
        "SSH",
        "SFTP (WinSCP)",
        "SCP (WinSCP)",
        "VNC"
    ];

    public IReadOnlyList<SelectableOption<EnvironmentType>> EnvironmentSelectorOptions { get; } =
    [
        new(EnvironmentType.Production, "Produção"),
        new(EnvironmentType.Staging, "Homologação"),
        new(EnvironmentType.Testing, "Teste"),
        new(EnvironmentType.Unspecified, "Não informado")
    ];

    public IReadOnlyList<SelectableOption<ConnectionProtocol>> ProtocolSelectorOptions { get; } =
    [
        new(ConnectionProtocol.Rdp, "Área de Trabalho Remota (MSTSC)"),
        new(ConnectionProtocol.Ssh, "SSH"),
        new(ConnectionProtocol.Sftp, "SFTP (WinSCP)"),
        new(ConnectionProtocol.Scp, "SCP (WinSCP)"),
        new(ConnectionProtocol.Vnc, "VNC")
    ];

    public IReadOnlyList<SelectableOption<SshClientPreference>> SshClientSelectorOptions { get; } =
    [
        new(SshClientPreference.Default, "Padrão configurado"),
        new(SshClientPreference.Putty, "PuTTY"),
        new(SshClientPreference.OpenSsh, "OpenSSH do Windows")
    ];

    // Mantidos para compatibilidade de testes
    public IReadOnlyList<EnvironmentType> AllEnvironmentTypes { get; } = Enum.GetValues<EnvironmentType>();
    public IReadOnlyList<ConnectionProtocol> AllProtocolTypes { get; } = Enum.GetValues<ConnectionProtocol>();
    public IReadOnlyList<SshClientPreference> AllSshClientPreferences { get; } = Enum.GetValues<SshClientPreference>();

    [ObservableProperty]
    private NavigationNodeViewModel? _selectedNavigationNode;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string _selectedClientFilter = AllClientsFilterLabel;

    [ObservableProperty]
    private string _selectedEnvironmentFilter = AllEnvironmentsFilterLabel;

    [ObservableProperty]
    private string _selectedProtocolFilter = AllProtocolsFilterLabel;

    [ObservableProperty]
    private ConnectionSortOption _selectedSortOption = ConnectionSortOption.NameAsc;

    [ObservableProperty]
    private ConnectionEntry? _selectedConnection;

    [ObservableProperty]
    private ConnectionEntry _editingEntry = new();

    [ObservableProperty]
    private bool _isEditing;

    [ObservableProperty]
    private bool _isNewRecord;

    [ObservableProperty]
    private string _inlinePasswordInput = string.Empty;

    [ObservableProperty]
    private string _inlineCredentialName = string.Empty;

    [ObservableProperty]
    private bool _isPasswordMarkedForRemoval;

    [ObservableProperty]
    private bool _isPasswordRevealed;

    [ObservableProperty]
    private string _revealedPasswordText = "••••••••••••";

    [ObservableProperty]
    private string _inlineVpnPasswordInput = string.Empty;

    [ObservableProperty]
    private bool _isVpnPasswordMarkedForRemoval;

    [ObservableProperty]
    private bool _isVpnPasswordRevealed;

    [ObservableProperty]
    private string _revealedVpnPasswordText = string.Empty;

    [ObservableProperty]
    private string _inlineHostAndPort = string.Empty;

    [ObservableProperty]
    private string _inlineUserWithDomain = string.Empty;

    public bool IsLocked => false;


    [ObservableProperty]
    private string _statusMessage = L.Text("Pronto.");

    [ObservableProperty]
    private string _securityBannerMessage = string.Empty;

    [ObservableProperty]
    private bool _isRunningDiagnostic;

    [ObservableProperty]
    private string _diagnosticResultTitle = string.Empty;

    [ObservableProperty]
    private string _diagnosticResultDetails = string.Empty;

    [ObservableProperty]
    private int _totalConnectionsCount;

    [ObservableProperty]
    private int _filteredConnectionsCount;

    [ObservableProperty]
    private bool _isSaving;

    [ObservableProperty]
    private ConnectionViewMode _currentViewMode = ConnectionViewMode.All;

    [ObservableProperty]
    private ConnectionActivityFilter _currentActivityFilter = ConnectionActivityFilter.All;

    [ObservableProperty]
    private int _trashCount;

    [ObservableProperty]
    private int _favoritesCount;

    [ObservableProperty]
    private string _incrementalSearchStatus = string.Empty;

    public bool IsTrashMode => CurrentViewMode == ConnectionViewMode.Trash;
    public bool IsNotTrashMode => CurrentViewMode != ConnectionViewMode.Trash;

    public string FavoritesButtonLabel => L.Format("★ Favoritos ({0})", FavoritesCount);
    public string TrashButtonLabel => L.Format("🗑️ Lixeira ({0})", TrashCount);

    public AppPaths Paths => _paths;
    public SettingsService SettingsService => _settingsService;
    public SqliteRepository Repository => _repository;
    public CredentialVaultService VaultService => _vaultService;
    public ITextClipboard ClipboardService => _clipboardService;
    public ImportExportService ImportExportService => _importExportService;
    public AppDiagnosticService AppDiagnosticService => _appDiagnosticService;

    public bool HasSelectedOrNew => SelectedConnection != null || IsEditing;
    public bool IsViewMode => !IsEditing && SelectedConnection != null;
    public bool IsRdpSelected => EditingEntry.Protocol == ConnectionProtocol.Rdp;
    public bool IsSshSelected => EditingEntry.Protocol == ConnectionProtocol.Ssh;
    public bool IsWinScpSelected => EditingEntry.Protocol is ConnectionProtocol.Sftp or ConnectionProtocol.Scp;
    public bool IsVncSelected => EditingEntry.Protocol == ConnectionProtocol.Vnc;
    public bool SupportsPrivateKey => EditingEntry.Protocol is ConnectionProtocol.Ssh or ConnectionProtocol.Sftp or ConnectionProtocol.Scp;
    public bool IsDomainApplicable => EditingEntry.Protocol == ConnectionProtocol.Rdp || !string.IsNullOrWhiteSpace(EditingEntry.Domain);

    public bool HasSavedPassword => !string.IsNullOrWhiteSpace(EditingEntry.CredentialId) && !IsPasswordMarkedForRemoval;
    public bool CanRemoveSavedPassword => HasSavedPassword;
    public bool HasSavedPasswordOrRemoval => HasSavedPassword || IsPasswordMarkedForRemoval;

    private string? PasswordAvailabilityMessage => HasSavedPassword ? AvailableCredentials.FirstOrDefault(c=>c.Id==EditingEntry.CredentialId) is {} c
        ? _vaultService.AvailabilityMessage(c) : null : null;
    public bool PasswordRecoveryFailed => ActiveEditSession?.CredentialRecoveryFailed == true || PasswordAvailabilityMessage != null;
    public bool HasPendingPasswordChange => IsPasswordMarkedForRemoval || ActiveEditSession?.PasswordIntent == PasswordEditIntent.Replace;
    public System.Windows.Media.Brush PasswordStateBrush => HasPendingPasswordChange ? System.Windows.Media.Brushes.DarkGoldenrod
        : HasSavedPassword && !PasswordRecoveryFailed ? System.Windows.Media.Brushes.SeaGreen : System.Windows.Media.Brushes.IndianRed;
    public string SavedPasswordBadgeText => IsPasswordMarkedForRemoval ? L.Text("Remoção pendente — salvar")
        : ActiveEditSession?.PasswordIntent == PasswordEditIntent.Replace ? L.Text("Senha alterada — salvar")
        : PasswordRecoveryFailed ? L.Refresh(ActiveEditSession?.CredentialRecoveryMessage ?? PasswordAvailabilityMessage ?? L.Text("Falha ao recuperar credencial"))
        : HasSavedPassword ? L.Text("Senha salva") : L.Text("Sem senha salva");

    public string PasswordStatusIcon => IsPasswordMarkedForRemoval ? "⊘"
        : ActiveEditSession?.PasswordIntent == PasswordEditIntent.Replace ? "●"
        : PasswordRecoveryFailed ? "⚠"
        : HasSavedPassword ? "✓" : "○";

    public string ThemeToggleIcon => ThemeService.ResolveIsDark(_settingsService.Current.Theme) ? "☀️" : "🌙";
    public string ThemeToggleToolTip => ThemeService.ResolveIsDark(_settingsService.Current.Theme) ? L.Text("Mudar para tema claro") : L.Text("Mudar para tema escuro");

    public void RefreshThemeProperties()
    {
        OnPropertyChanged(nameof(ThemeToggleIcon));
        OnPropertyChanged(nameof(ThemeToggleToolTip));
    }

    [RelayCommand]
    public void ToggleTheme()
    {
        var currentDark = ThemeService.ResolveIsDark(_settingsService.Current.Theme);
        var newMode = currentDark ? AppThemeMode.Light : AppThemeMode.Dark;
        _settingsService.Current.Theme = newMode;
        _settingsService.Save();
        ThemeService.ApplyTheme(newMode);
        RefreshThemeProperties();
    }

    // Propriedades diretas de leitura para o painel direito de resumo da conexão selecionada
    public bool HasSelectedConnection => SelectedConnection != null;
    public string SelectedName => SelectedConnection?.Name ?? string.Empty;
    public string SelectedClientName => SelectedConnection?.ClientName ?? string.Empty;
    public string SelectedProtocolDisplay => SelectedConnection?.ProtocolDisplay ?? string.Empty;
    public string SelectedEndpointDisplay => SelectedConnection?.EndpointDisplay ?? string.Empty;
    public string SelectedHost => SelectedConnection?.Host ?? string.Empty;
    public string SelectedUserDisplay => SelectedConnection?.EffectiveUserDisplay ?? L.Text("Não informado");
    public bool SelectedHasUser => SelectedConnection?.HasEffectiveUser == true;
    public bool SelectedHasSavedPassword => (SelectedConnection != null && !string.IsNullOrWhiteSpace(SelectedConnection.CredentialId)) || HasSavedPassword;
    public string SelectedPasswordStateText => SelectedHasSavedPassword ? L.Text("Senha salva") : L.Text("Sem senha salva");
    public bool SelectedShowNoPasswordNote => SelectedConnection != null && !SelectedHasSavedPassword;
    public string SelectedNotes => SelectedConnection?.Notes ?? string.Empty;
    public bool SelectedHasNotes => SelectedConnection != null && !string.IsNullOrWhiteSpace(SelectedConnection.Notes);

    public bool CanCopySelectedName => !string.IsNullOrWhiteSpace(EditingEntry?.Name) || (SelectedConnection != null && !string.IsNullOrWhiteSpace(SelectedConnection.Name));
    public bool CanCopySelectedHost => !string.IsNullOrWhiteSpace(InlineHostAndPort) || !string.IsNullOrWhiteSpace(EditingEntry?.Host) || (SelectedConnection != null && !string.IsNullOrWhiteSpace(SelectedConnection.Host));
    public bool CanCopySelectedUser => !string.IsNullOrWhiteSpace(InlineUserWithDomain) || !string.IsNullOrWhiteSpace(EditingEntry?.Username) || (SelectedConnection != null && SelectedConnection.HasEffectiveUser);
    public bool CanCopySelectedPassword => HasSavedPassword || !string.IsNullOrEmpty(InlinePasswordInput);
    public bool ShowCopyPasswordOption => SelectedHasSavedPassword;
    public bool CanCopyVpnName => !string.IsNullOrWhiteSpace(EditingEntry?.VpnName) || (SelectedConnection != null && !string.IsNullOrWhiteSpace(SelectedConnection.VpnName));
    public bool CanCopyVpnServer => !string.IsNullOrWhiteSpace(EditingEntry?.VpnServer) || (SelectedConnection != null && !string.IsNullOrWhiteSpace(SelectedConnection.VpnServer));
    public bool CanCopyVpnUsername => !string.IsNullOrWhiteSpace(EditingEntry?.VpnUsername) || (SelectedConnection != null && !string.IsNullOrWhiteSpace(SelectedConnection.VpnUsername));
    public bool CanCopyVpnPassword => HasSavedVpnPassword || !string.IsNullOrEmpty(InlineVpnPasswordInput);
    public bool CanOpenVpnClient => (EditingEntry?.HasVpnConfigured == true) || (SelectedConnection?.HasVpnConfigured == true);
    public VpnClientLauncherService VpnLauncherService => _vpnLauncherService;

    public bool HasSavedVpnPassword => !string.IsNullOrWhiteSpace(EditingEntry.VpnCredentialId) && !IsVpnPasswordMarkedForRemoval;
    public bool HasPendingVpnPasswordChange => IsVpnPasswordMarkedForRemoval || ActiveEditSession?.VpnPasswordIntent == PasswordEditIntent.Replace;
    public System.Windows.Media.Brush VpnPasswordStateBrush => HasPendingVpnPasswordChange ? System.Windows.Media.Brushes.DarkGoldenrod
        : HasSavedVpnPassword ? System.Windows.Media.Brushes.SeaGreen : System.Windows.Media.Brushes.Gray;
    public string SavedVpnPasswordBadgeText => IsVpnPasswordMarkedForRemoval ? L.Text("Remoção pendente — salvar")
        : ActiveEditSession?.VpnPasswordIntent == PasswordEditIntent.Replace ? L.Text("Senha alterada — salvar")
        : HasSavedVpnPassword ? L.Text("Senha salva na VPN") : L.Text("Opcional (usa a da VPN se vazio)");
    public string VpnPasswordStatusIcon => IsVpnPasswordMarkedForRemoval ? "⊘"
        : ActiveEditSession?.VpnPasswordIntent == PasswordEditIntent.Replace ? "●"
        : HasSavedVpnPassword ? "✓" : "○";
    public string VpnPasswordFieldLabel => HasSavedVpnPassword
        ? L.Text("Alterar senha da VPN (opcional)")
        : L.Text("Senha da VPN (opcional)");

    public string PasswordStatusText => SavedPasswordBadgeText;

    public string PasswordFieldLabel => HasSavedPassword
        ? L.Text("Alterar senha")
        : L.Text("Senha");

    public MainViewModel(
        AppPaths paths,
        AppLogger logger,
        SettingsService settingsService,
        SqliteRepository repository,
        CredentialVaultService vaultService,
        ITextClipboard clipboardService,
        ConnectionLauncherService launcherService,
        ImportExportService importExportService,
        INetworkConnectivityProbe diagnosticService,
        VpnClientLauncherService? vpnLauncherService = null)
    {
        LocalizationService.Current.Observe(this);
        _statusTranslation = L.Capture(StatusMessage);
        _paths = paths;
        _logger = logger;
        _settingsService = settingsService;
        _repository = repository;
        _vaultService = vaultService;
        _vaultService.LockStateChanged += (_, _) =>
        {
            void RefreshVaultState()
            {
                OnPropertyChanged(nameof(IsLocked));
                NotifyPasswordStatusProperties();
                NotifyVpnPasswordStatusProperties();
            }
            if (_uiDispatcher != null && !_uiDispatcher.CheckAccess()) _uiDispatcher.InvokeAsync(RefreshVaultState);
            else RefreshVaultState();
        };
        _clipboardService = clipboardService;
        _credentials = new ConnectionCredentialService(repository, vaultService, clipboardService);
        _launcherService = launcherService;
        _vpnLauncherService = vpnLauncherService ?? new VpnClientLauncherService(logger);
        _importExportService = importExportService;
        _diagnosticService = diagnosticService;
        _persistence = new ConnectionPersistenceService(repository, vaultService, logger);
        _appDiagnosticService = new AppDiagnosticService(_paths, _repository, _logger);
    }

    /// <summary>
    /// Inicializa o banco de dados e carrega os cadastros existentes.
    /// Por padrão (seedDemoIfEmpty = false), preserva a base existente do usuário sem recarregar exemplos fictícios.
    /// </summary>
    public async Task InitializeAsync(bool seedDemoIfEmpty = false)
    {
        await Task.Run(_repository.InitializeAndMigrate);
        await _persistence.RecoverVaultCleanupAsync();

        var all = await _repository.GetAllConnectionsAsync(includeDeleted: true);
        var outsideCount = all.Count(c => !c.IsDeleted);
        if (outsideCount == 0 && seedDemoIfEmpty)
        {
            var demo = SqliteRepository.CreateFictionalDemoConnections();
            await _repository.SaveConnectionsBatchAsync(demo);
            all = await _repository.GetAllConnectionsAsync(includeDeleted: true);
            StatusMessage = L.Text("Dados fictícios carregados para teste.");
        }

        var credentials = await _repository.GetAllCredentialsAsync();
        var firstActiveId = all.FirstOrDefault(c => !c.IsDeleted)?.Id;
        await PublishLoadedDataAsync(all, credentials, selectConnectionId: firstActiveId);
    }

    public async Task ReloadAllDataAsync(string? selectConnectionId = null)
    {
        var dispatcher = _uiDispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            await dispatcher.InvokeAsync(() => ReloadAllDataAsync(selectConnectionId)).Task.Unwrap();
            return;
        }
        var generation = ++_reloadGeneration;
        var dataRevision = _dataRevision;
        var editorGeneration = EditorGeneration;
        try
        {
            // Do not publish any partial result when one of the reads fails.
            var all = await _repository.GetAllConnectionsAsync(includeDeleted: true);
            var credentials = await _repository.GetAllCredentialsAsync();
            if (generation != _reloadGeneration || dataRevision != _dataRevision) return;
            ApplyLoadedSnapshotOnUiThread(all, credentials, editorGeneration == EditorGeneration ? selectConnectionId : null);
        }
        catch (Exception ex)
        {
            _logger.Warn("Reload", $"Falha de leitura: {ex.GetType().Name}");
            StatusMessage = L.Text("Não foi possível atualizar a lista. Os dados já carregados foram mantidos.");
        }
    }

    private async Task PublishLoadedDataAsync(
        List<ConnectionEntry> all,
        List<SavedCredential> credentials,
        string? selectConnectionId)
    {
        var dispatcher = _uiDispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
        {
            await dispatcher.InvokeAsync(() => ApplyLoadedSnapshotOnUiThread(all, credentials, selectConnectionId));
            return;
        }
        ApplyLoadedSnapshotOnUiThread(all, credentials, selectConnectionId);
    }

    private void ApplyLoadedSnapshotOnUiThread(
        List<ConnectionEntry> all,
        List<SavedCredential> credentials,
        string? selectConnectionId)
    {
        _connectionsOutsideTrash = all.Where(c => !c.IsDeleted).ToList();
        _connectionsInTrash = all.Where(c => c.IsDeleted).ToList();
        var previous = _suppressSelectionGuard;
        _suppressSelectionGuard = true;
        try
        {
            AvailableCredentials.Clear();
            AvailableCredentials.Add(new SavedCredential { Id = string.Empty, Name = L.Text("(Nenhuma senha salva)") });
            foreach (var credential in credentials) AvailableCredentials.Add(credential);
            RefreshCountsAndNavigation();
        }
        finally { _suppressSelectionGuard = previous; }
        ApplyFilterAndSort(selectConnectionId);
        NotifyVpnPasswordStatusProperties();
    }

    private void RefreshCountsAndNavigation()
    {
        TotalConnectionsCount = _connectionsOutsideTrash.Count;
        TrashCount = _connectionsInTrash.Count;
        FavoritesCount = _connectionsOutsideTrash.Count(c => c.IsFavorite);
        OnPropertyChanged(nameof(FavoritesButtonLabel));
        OnPropertyChanged(nameof(TrashButtonLabel));
        RebuildNavigationAndClientFilters();
    }

    public bool HasUnsavedChanges() => ActiveEditSession?.IsDirty == true;

    // Compatibility entry points: navigation only retains the in-memory draft.
    public Task<bool> ConfirmCanLeaveCurrentEditAsync(string actionDescription = "trocar de registro")
        => Task.FromResult(ConfirmCanLeaveCurrentEdit(actionDescription));
    public bool ConfirmCanLeaveCurrentEdit(string actionDescription = "trocar de registro")
    {
        CaptureSession();
        return true;
    }

    public Task<bool> RequestNavigateToConnectionAsync(ConnectionEntry? target)
    {
        if (target?.Id == ActiveEditSession?.Entry.Id) return Task.FromResult(true);
        CaptureSession();
        var previous = _suppressSelectionGuard;
        _suppressSelectionGuard = true;
        try { SelectedConnection = target; LoadSelectedIntoViewer(target); }
        finally { _suppressSelectionGuard = previous; }
        return Task.FromResult(true);
    }

    [RelayCommand]
    public async Task SetViewModeAsync(ConnectionViewMode mode)
    {
        if (CurrentViewMode == mode)
            return;

        if (!await ConfirmCanLeaveCurrentEditAsync(L.Text("trocar o modo de visualização")))
            return;

        var previous = _suppressSelectionGuard;
        _suppressSelectionGuard = true;
        try { SelectedNavigationNode = NavigationNodes.FirstOrDefault(n => n.Kind == NavigationNodeKind.All); }
        finally { _suppressSelectionGuard = previous; }
        CurrentViewMode = mode;
        OnPropertyChanged(nameof(IsTrashMode));
        OnPropertyChanged(nameof(IsNotTrashMode));
        ApplyFilterAndSort();
    }

    [RelayCommand]
    public async Task SetActivityFilterAsync(ConnectionActivityFilter filter)
    {
        if (CurrentActivityFilter == filter)
            return;

        if (!await ConfirmCanLeaveCurrentEditAsync(L.Text("trocar o filtro de situação")))
            return;

        CurrentActivityFilter = filter;
    }

    partial void OnSelectedConnectionTypeChanged(ConnectionTypeOption oldValue, ConnectionTypeOption newValue)
    {
        if (_suppressSelectionGuard)
            return;

        var oldPort = oldValue.GetDefaultPort();
        var newPort = newValue.GetDefaultPort();

        EditingEntry.Protocol = newValue.ToProtocol();
        EditingEntry.SshClient = newValue.ToSshClientPreference();

        if (EditingEntry.Port == oldPort || EditingEntry.Port <= 0)
        {
            EditingEntry.Port = newPort;
        }

        InlineHostAndPort = HostPortParser.FormatDisplay(EditingEntry.Host, EditingEntry.Port, EditingEntry.Protocol);

        OnPropertyChanged(nameof(EditingEntry));
        NotifyProtocolDependentProperties();
    }

    partial void OnInlineHostAndPortChanged(string value)
    {
        if (_suppressSelectionGuard)
            return;

        _updatingInlineFields = true;
        try
        {
        var parsed = HostPortParser.Parse(value, EditingEntry.Protocol);
        if (parsed.IsValid)
        {
            EditingEntry.Host = parsed.CleanHost;
            EditingEntry.Port = parsed.Port;
        }
        else
        {
            EditingEntry.Host = value;
        }
        }
        finally { _updatingInlineFields = false; }
        OnPropertyChanged(nameof(EditingEntry));
        CaptureSession();
        NotifySelectedSummaryProperties();
    }

    partial void OnInlineUserWithDomainChanged(string value)
    {
        if (_suppressSelectionGuard)
            return;

        _updatingInlineFields = true;
        try
        {
            var norm = UserIdentityFormatter.Normalize(value, null);
            EditingEntry.Username = norm.IsUpn ? norm.RawUsername : norm.CleanUsername;
            EditingEntry.Domain = norm.IsUpn ? string.Empty : norm.Domain;
        }
        finally { _updatingInlineFields = false; }
        OnPropertyChanged(nameof(EditingEntry));
        CaptureSession();
        NotifySelectedSummaryProperties();
    }

    partial void OnSearchTextChanged(string value) { if (!_suppressSelectionGuard) ApplyFilterAndSort(); }
    partial void OnCurrentActivityFilterChanged(ConnectionActivityFilter value) { if (!_suppressSelectionGuard) ApplyFilterAndSort(); }
    partial void OnSelectedClientFilterChanged(string value) { if (!_suppressSelectionGuard) ApplyFilterAndSort(); }
    partial void OnSelectedEnvironmentFilterChanged(string value) { if (!_suppressSelectionGuard) ApplyFilterAndSort(); }
    partial void OnSelectedProtocolFilterChanged(string value) { if (!_suppressSelectionGuard) ApplyFilterAndSort(); }
    partial void OnSelectedSortOptionChanged(ConnectionSortOption value) { if (!_suppressSelectionGuard) ApplyFilterAndSort(); }

    partial void OnIsPasswordMarkedForRemovalChanged(bool value)
    {
        if (!_suppressSelectionGuard && ActiveEditSession != null)
        {
            ActiveEditSession.SetPasswordRemovalIntent(value, InlinePasswordInput.Length > 0);
        }
        NotifyPasswordStatusProperties();
    }
    partial void OnIsVpnPasswordMarkedForRemovalChanged(bool value)
    {
        if (!_suppressSelectionGuard && ActiveEditSession != null)
        {
            ActiveEditSession.SetVpnPasswordRemovalIntent(value, InlineVpnPasswordInput.Length > 0);
        }
        NotifyVpnPasswordStatusProperties();
    }
    partial void OnIsEditingChanged(bool value)
    {
        OnPropertyChanged(nameof(HasSelectedOrNew));
        OnPropertyChanged(nameof(IsViewMode));
        NotifyPasswordStatusProperties();
        NotifyVpnPasswordStatusProperties();
    }

    partial void OnSelectedNavigationNodeChanged(NavigationNodeViewModel? oldValue, NavigationNodeViewModel? newValue)
    {
        if (_suppressSelectionGuard || newValue == null) return;
        CaptureSession();
        CurrentViewMode = newValue.Kind switch
        {
            NavigationNodeKind.Favorites => ConnectionViewMode.Favorites,
            NavigationNodeKind.Recent => ConnectionViewMode.Recent,
            _ => ConnectionViewMode.All
        };
        OnPropertyChanged(nameof(IsTrashMode));
        OnPropertyChanged(nameof(IsNotTrashMode));
        ApplyFilterAndSort();
    }

    partial void OnSelectedConnectionChanged(ConnectionEntry? oldValue, ConnectionEntry? newValue)
    {
        if (_suppressSelectionGuard) return;
        if (newValue?.Id == ActiveEditSession?.Entry.Id) { NotifySelectedSummaryProperties(); return; }
        CaptureSession();
        LoadSelectedIntoViewer(newValue);
    }

    private void LoadSelectedIntoViewer(ConnectionEntry? entry)
    {
        if (entry == null) { LoadSession(null); return; }
        var session = _workspace.GetOrCreate(entry, IsSaving);
        LoadSession(session);
    }

    private void LoadSession(ConnectionEditSession? session)
    {
        var previous = _suppressSelectionGuard;
        _suppressSelectionGuard = true;
        try
        {
            EditingEntry.PropertyChanged -= EditingEntryChanged;
            HideRevealedPassword();
            HideRevealedVpnPassword();
            _workspace.Activate(session);
            DiagnosticResultTitle = string.Empty;
            DiagnosticResultDetails = string.Empty;
            EditingEntry = session?.Entry ?? new ConnectionEntry();
            IsNewRecord = session?.IsNew == true;
            IsEditing = IsNewRecord;
            InlinePasswordInput = session?.Password ?? string.Empty;
            InlineCredentialName = session?.CredentialName ?? string.Empty;
            IsPasswordMarkedForRemoval = session?.PasswordIntent == PasswordEditIntent.Remove;
            InlineVpnPasswordInput = session?.VpnPassword ?? string.Empty;
            IsVpnPasswordMarkedForRemoval = session?.VpnPasswordIntent == PasswordEditIntent.Remove;
            SelectedNewDraft = IsNewRecord ? EditingEntry : null;
            SelectedConnectionType = EnumDisplayExtensions.FromProtocolAndSsh(EditingEntry.Protocol, EditingEntry.SshClient);
            InlineHostAndPort = session?.HostText ?? string.Empty;
            InlineUserWithDomain = session?.UserText ?? string.Empty;
            EditingEntry.PropertyChanged += EditingEntryChanged;
        }
        finally { _suppressSelectionGuard = previous; }
        NotifyProtocolDependentProperties();
        NotifyPasswordStatusProperties();
        NotifyVpnPasswordStatusProperties();
        NotifySelectedSummaryProperties();
        NotifyEditState();
    }

    public void NotifySelectedSummaryProperties()
    {
        OnPropertyChanged(nameof(CanCopySelectedAddress));
        OnPropertyChanged(nameof(CanCopyPersistedUser));
        OnPropertyChanged(nameof(HasSelectedConnection));
        OnPropertyChanged(nameof(SelectedName));
        OnPropertyChanged(nameof(SelectedClientName));
        OnPropertyChanged(nameof(SelectedProtocolDisplay));
        OnPropertyChanged(nameof(SelectedEndpointDisplay));
        OnPropertyChanged(nameof(SelectedHost));
        OnPropertyChanged(nameof(SelectedUserDisplay));
        OnPropertyChanged(nameof(SelectedHasUser));
        OnPropertyChanged(nameof(SelectedHasSavedPassword));
        OnPropertyChanged(nameof(SelectedPasswordStateText));
        OnPropertyChanged(nameof(SelectedShowNoPasswordNote));
        OnPropertyChanged(nameof(SelectedNotes));
        OnPropertyChanged(nameof(SelectedHasNotes));
        OnPropertyChanged(nameof(CanCopySelectedName));
        OnPropertyChanged(nameof(CanCopySelectedHost));
        OnPropertyChanged(nameof(CanCopySelectedUser));
        OnPropertyChanged(nameof(CanCopySelectedPassword));
        OnPropertyChanged(nameof(ShowCopyPasswordOption));
        OnPropertyChanged(nameof(CanCopyVpnName));
        OnPropertyChanged(nameof(CanCopyVpnServer));
        OnPropertyChanged(nameof(CanCopyVpnUsername));
        OnPropertyChanged(nameof(CanCopyVpnPassword));
        OnPropertyChanged(nameof(CanOpenVpnClient));
    }

    public void NotifyProtocolChanged(ConnectionProtocol oldProtocol, ConnectionProtocol newProtocol)
    {
        if (EditingEntry.Port == oldProtocol.GetDefaultPort() || EditingEntry.Port <= 0)
        {
            EditingEntry.Port = newProtocol.GetDefaultPort();
        }
        OnPropertyChanged(nameof(EditingEntry));
        NotifyProtocolDependentProperties();
    }

    private void NotifyProtocolDependentProperties()
    {
        OnPropertyChanged(nameof(HasSelectedOrNew));
        OnPropertyChanged(nameof(IsViewMode));
        OnPropertyChanged(nameof(IsRdpSelected));
        OnPropertyChanged(nameof(IsSshSelected));
        OnPropertyChanged(nameof(IsWinScpSelected));
        OnPropertyChanged(nameof(IsVncSelected));
        OnPropertyChanged(nameof(SupportsPrivateKey));
        OnPropertyChanged(nameof(IsDomainApplicable));
    }

    public void NotifyPasswordStatusProperties()
    {
        OnPropertyChanged(nameof(HasSavedPassword));
        OnPropertyChanged(nameof(CanRemoveSavedPassword));
        OnPropertyChanged(nameof(PasswordStatusText));
        OnPropertyChanged(nameof(PasswordFieldLabel));
        OnPropertyChanged(nameof(SavedPasswordBadgeText));
        OnPropertyChanged(nameof(PasswordStatusIcon));
        OnPropertyChanged(nameof(PasswordStateBrush));
        OnPropertyChanged(nameof(PasswordRecoveryFailed));
        OnPropertyChanged(nameof(HasPendingPasswordChange));
        OnPropertyChanged(nameof(HasSavedPasswordOrRemoval));
        OnPropertyChanged(nameof(CanCopySelectedPassword));
        NotifyEditState();
    }

    public void NotifyVpnPasswordStatusProperties()
    {
        OnPropertyChanged(nameof(HasSavedVpnPassword));
        OnPropertyChanged(nameof(HasPendingVpnPasswordChange));
        OnPropertyChanged(nameof(VpnPasswordFieldLabel));
        OnPropertyChanged(nameof(SavedVpnPasswordBadgeText));
        OnPropertyChanged(nameof(VpnPasswordStatusIcon));
        OnPropertyChanged(nameof(VpnPasswordStateBrush));
        OnPropertyChanged(nameof(CanCopyVpnPassword));
        NotifyEditState();
    }

    // =========================================================================
    // Pesquisa, Filtros e Ordenação
    // =========================================================================

    public void ApplyFilterAndSort(string? targetSelectId = null)
    {
        var node = SelectedNavigationNode;
        var criteria = new ConnectionListCriteria(CurrentViewMode,
            CurrentViewMode == ConnectionViewMode.Recent || node?.Kind == NavigationNodeKind.Recent ? ConnectionSortOption.LastOpenedDesc : SelectedSortOption,
            SearchText, SelectedClientFilter == AllClientsFilterLabel ? null : SelectedClientFilter,
            SelectedEnvironmentFilter == AllEnvironmentsFilterLabel ? null : SelectedEnvironmentFilter,
            SelectedProtocolFilter == AllProtocolsFilterLabel ? null : SelectedProtocolFilter,
            node is { Kind: NavigationNodeKind.Client or NavigationNodeKind.Group }
                ? new ConnectionListScope(node.ClientName, node.GroupName, node.Kind == NavigationNodeKind.Group) : null,
            CurrentActivityFilter);
        var results = ConnectionListQuery.Apply(_connectionsOutsideTrash.Concat(_connectionsInTrash), criteria);
        var currentSelectedId = targetSelectId ?? SelectedConnection?.Id;
        CaptureSession();
        var previous = _suppressSelectionGuard;
        _suppressSelectionGuard = true;
        try
        {
            var next = ConnectionListQuery.SelectById(results, currentSelectedId);
            FilteredConnections = new ObservableCollection<ConnectionEntry>(results);
            FilteredConnectionsCount = results.Count;
            if (ActiveEditSession?.IsNew == true) SelectedConnection = null;
            else
            {
                SelectedConnection = next;
                OnPropertyChanged(nameof(SelectedConnection));
                if (next?.Id != ActiveEditSession?.Entry.Id ||
                    (ActiveEditSession != null && !ActiveEditSession.IsDirty && !IsSaving))
                    LoadSelectedIntoViewer(next);
            }
        }
        finally { _suppressSelectionGuard = previous; }
        NotifySelectedSummaryProperties();
        NotifyEditState();
        FilteredListUpdated?.Invoke();
    }

    private void RebuildNavigationAndClientFilters()
    {
        var previousGuard = _suppressSelectionGuard;
        _suppressSelectionGuard = true;
        try
        {
        var previousClientFilter = SelectedClientFilter;
        var previousNode = SelectedNavigationNode;

        var distinctClients = _connectionsOutsideTrash
            .Select(c => c.ClientName.Trim())
            .Where(c => !string.IsNullOrEmpty(c))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(c => c, StringComparer.OrdinalIgnoreCase)
            .ToList();

        ClientFilterOptions.Clear();
        ClientFilterOptions.Add(AllClientsFilterLabel);
        foreach (var cl in distinctClients)
        {
            ClientFilterOptions.Add(cl);
        }

        SelectedClientFilter = ClientFilterOptions.Contains(previousClientFilter)
            ? previousClientFilter
            : AllClientsFilterLabel;

        NavigationNodes.Clear();

        var allNode = new NavigationNodeViewModel
        {
            Kind = NavigationNodeKind.All,
            Title = "Todas as Conexões",
            Count = _connectionsOutsideTrash.Count,
            IconText = "🌐"
        };

        var favNode = new NavigationNodeViewModel
        {
            Kind = NavigationNodeKind.Favorites,
            Title = "Favoritos",
            Count = _connectionsOutsideTrash.Count(c => c.IsFavorite),
            IconText = "★"
        };

        var recentNode = new NavigationNodeViewModel
        {
            Kind = NavigationNodeKind.Recent,
            Title = "Recentes",
            Count = _connectionsOutsideTrash.Count(c => c.LastOpenedAtUtc.HasValue),
            IconText = "🕒"
        };

        NavigationNodes.Add(allNode);
        NavigationNodes.Add(favNode);
        NavigationNodes.Add(recentNode);

        foreach (var client in distinctClients)
        {
            var clientConns = _connectionsOutsideTrash
                .Where(c => string.Equals(c.ClientName.Trim(), client, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var clientNode = new NavigationNodeViewModel
            {
                Kind = NavigationNodeKind.Client,
                Title = client,
                ClientName = client,
                Count = clientConns.Count,
                IconText = "🏢",
                IsExpanded = distinctClients.Count <= 25
            };

            var groups = clientConns
                .Select(c => string.IsNullOrWhiteSpace(c.GroupName) ? "Geral" : c.GroupName.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(g => g, StringComparer.OrdinalIgnoreCase);

            foreach (var grp in groups)
            {
                var grpCount = clientConns.Count(c =>
                    string.Equals(string.IsNullOrWhiteSpace(c.GroupName) ? "Geral" : c.GroupName.Trim(), grp, StringComparison.OrdinalIgnoreCase));

                clientNode.Children.Add(new NavigationNodeViewModel
                {
                    Kind = NavigationNodeKind.Group,
                    Title = grp,
                    ClientName = client,
                    GroupName = grp,
                    Count = grpCount,
                    IconText = "📁"
                });
            }

            NavigationNodes.Add(clientNode);
        }

            if (previousNode != null)
            {
                SelectedNavigationNode = FindMatchingNode(NavigationNodes, previousNode) ?? allNode;
            }
            else
            {
                SelectedNavigationNode = allNode;
            }

            if (SelectedNavigationNode != null)
                SelectedNavigationNode.IsSelected = true;
        }
        finally { _suppressSelectionGuard = previousGuard; }
    }

    private static NavigationNodeViewModel? FindMatchingNode(
        IEnumerable<NavigationNodeViewModel> nodes,
        NavigationNodeViewModel target)
    {
        foreach (var node in nodes)
        {
            if (node.Kind == target.Kind &&
                string.Equals(node.ClientName, target.ClientName, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(node.GroupName, target.GroupName, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }

            var childMatch = FindMatchingNode(node.Children, target);
            if (childMatch != null)
                return childMatch;
        }
        return null;
    }

    // =========================================================================
    // Comandos Principais (Novo, Editar, Salvar, Cancelar, Duplicar, Excluir, Conectar)
    // =========================================================================

    private void NewConnectionInternal()
    {
        CaptureSession();
        var fresh = new ConnectionEntry
        {
            ClientName = SelectedNavigationNode?.ClientName ??
                (SelectedClientFilter != AllClientsFilterLabel ? SelectedClientFilter : string.Empty),
            GroupName = SelectedNavigationNode?.GroupName ?? "Geral"
        };
        OpenNewDraft(new ConnectionEditSession(fresh, isNew: true));
        StatusMessage = L.Text("Novo rascunho. Preencha os campos e clique em Salvar.");
    }

    private void OpenNewDraft(ConnectionEditSession session)
    {
        _workspace.AddDraft(session);
        var previous = _suppressSelectionGuard;
        _suppressSelectionGuard = true;
        try { SelectedConnection = null; LoadSession(session); }
        finally { _suppressSelectionGuard = previous; }
    }

    [RelayCommand]
    public Task NewConnectionAsync() { NewConnectionInternal(); return Task.CompletedTask; }
    public void NewConnection() => NewConnectionInternal();

    [RelayCommand]
    public void BeginEdit() { IsEditing = ActiveEditSession != null; }

    [RelayCommand]
    public void MarkPasswordForRemoval()
    {
        if (ActiveEditSession == null) return;
        var previous = _suppressSelectionGuard;
        _suppressSelectionGuard = true;
        try
        {
            InlinePasswordInput = string.Empty;
            ActiveEditSession.RequestPasswordRemoval();
            IsPasswordMarkedForRemoval = ActiveEditSession.PasswordIntent == PasswordEditIntent.Remove;
            HideRevealedPassword();
        }
        finally { _suppressSelectionGuard = previous; }
        NotifyPasswordStatusProperties();
    }

    [RelayCommand]
    public void MarkVpnPasswordForRemoval()
    {
        if (ActiveEditSession == null) return;
        var previous = _suppressSelectionGuard;
        _suppressSelectionGuard = true;
        try
        {
            InlineVpnPasswordInput = string.Empty;
            ActiveEditSession.RequestVpnPasswordRemoval();
            IsVpnPasswordMarkedForRemoval = ActiveEditSession.VpnPasswordIntent == PasswordEditIntent.Remove;
            HideRevealedVpnPassword();
        }
        finally { _suppressSelectionGuard = previous; }
        NotifyVpnPasswordStatusProperties();
    }

    [RelayCommand]
    public async Task<bool> SaveConnectionAsync()
    {
        var dispatcher = _uiDispatcher;
        if (dispatcher != null && !dispatcher.CheckAccess())
            return await dispatcher.InvokeAsync(SaveConnectionAsync).Task.Unwrap();
        if (IsSaving || ActiveEditSession == null || !HasUnsavedChanges() || IsTrashMode) return false;
        CaptureSession();
        // All inputs and the identity are captured before the first asynchronous operation.
        var session = ActiveEditSession;
        var submitted = session.CaptureSave();
        var snapshot = submitted.Entry;
        var password = submitted.Password;
        var intent = submitted.Intent;
        var credentialName = submitted.CredentialName;
        var vpnPassword = submitted.VpnPassword;
        var vpnIntent = submitted.VpnIntent;
        using var redaction = _logger.Redact([password, vpnPassword]);
        IsSaving = true;
        try
        {
            var parsed = HostPortParser.Parse(InlineHostAndPort, snapshot.Protocol);
            if (!parsed.IsValid) { StatusMessage = L.Format("Corrija o endereço/porta: {0}", (L.AsMessage(parsed.ErrorMessage))); return false; }
            snapshot.Host = parsed.CleanHost;
            snapshot.Port = parsed.Port;
            snapshot.Name = snapshot.Name.Trim();
            snapshot.ClientName = session.IsNew && string.IsNullOrWhiteSpace(snapshot.ClientName) ? "Geral" : snapshot.ClientName.Trim();
            snapshot.GroupName = session.IsNew && string.IsNullOrWhiteSpace(snapshot.GroupName) ? "Geral" : snapshot.GroupName.Trim();
            snapshot.PrivateKeyPath = snapshot.PrivateKeyPath.Trim();
            snapshot.Tags = snapshot.Tags.Trim();
            snapshot.VpnName = snapshot.VpnName.Trim();
            snapshot.VpnApp = snapshot.VpnApp.Trim();
            snapshot.VpnServer = snapshot.VpnServer.Trim();
            snapshot.VpnUsername = snapshot.VpnUsername.Trim();
            var errors = ConnectionValidator.ValidateConnection(snapshot);
            if (errors.Count > 0) { StatusMessage = L.Format("Corrija os campos: {0}", (L.AsMessage(errors[0]))); return false; }
            var result = await _persistence.SaveAsync(snapshot, intent, password, credentialName, vpnIntent, vpnPassword);
            snapshot = result.Entry;
            _dataRevision++;
            CaptureSession();
            var previousGuard = _suppressSelectionGuard;
            _suppressSelectionGuard = true;
            try
            {
                if (session.Revision == submitted.Revision && ReferenceEquals(ActiveEditSession, session))
                    session.Entry.PropertyChanged -= EditingEntryChanged;
                session.AcceptSave(submitted, snapshot);
            }
            finally { _suppressSelectionGuard = previousGuard; }
            NewDrafts.Remove(NewDrafts.FirstOrDefault(c => c.Id == snapshot.Id)!);
            ReplacePersistedEntry(snapshot);
            if (ReferenceEquals(ActiveEditSession, session)) LoadSession(session);
            var previous = _suppressSelectionGuard;
            _suppressSelectionGuard = true;
            try { RefreshCountsAndNavigation(); }
            finally { _suppressSelectionGuard = previous; }
            ApplyFilterAndSort(ReferenceEquals(ActiveEditSession, session) ? snapshot.Id : null);
            StatusMessage = result.CleanupPending
                ? L.Text("Conexão salva. Limpeza do cofre pendente; será tentada novamente.")
                : L.Format("Conexão '{0}' salva.", (snapshot.Name));
            return true;
        }
        catch (Exception ex)
        {
            _logger.RecordFailure("Save", ex);
            StatusMessage = L.Text("Não foi possível salvar. Suas alterações foram mantidas; tente novamente.");
            return false;
        }
        finally { IsSaving = false; NotifyPasswordStatusProperties(); NotifyVpnPasswordStatusProperties(); }
    }

    private void ReplacePersistedEntry(ConnectionEntry entry)
    {
        _connectionsOutsideTrash.RemoveAll(c => c.Id == entry.Id);
        _connectionsInTrash.RemoveAll(c => c.Id == entry.Id);
        (entry.IsDeleted ? _connectionsInTrash : _connectionsOutsideTrash).Add(entry.Clone());
    }

    [RelayCommand]
    public void CancelEdit()
    {
        if (ActiveEditSession == null || IsSaving) return;
        var session = ActiveEditSession;
        _workspace.Forget(session.Entry.Id);
        if (session.IsNew)
        {
            NewDrafts.Remove(session.Entry);
            LoadSession(null);
            ApplyFilterAndSort();
        }
        else
        {
            var persisted = _connectionsOutsideTrash.Concat(_connectionsInTrash).FirstOrDefault(c => c.Id == session.Entry.Id);
            LoadSelectedIntoViewer(persisted);
        }
        StatusMessage = L.Text("Alterações descartadas.");
    }

    [RelayCommand]
    public Task DuplicateConnectionAsync()
    {
        var target = SelectedConnection;
        if (target == null) return Task.CompletedTask;
        CaptureSession();
        var duplicate = target.CreateDuplicate();
        var session = new ConnectionEditSession(duplicate, isNew: true);
        session.Baseline.Name = string.Empty;
        OpenNewDraft(session);
        StatusMessage = L.Text("Cópia criada como rascunho. Clique em Salvar para gravar.");
        return Task.CompletedTask;
    }

    [RelayCommand]
    public Task DeleteConnectionAsync()
    {
        var target = SelectedConnection ?? EditingEntry;
        return target == null || string.IsNullOrWhiteSpace(target.Id)
            ? DeleteConnectionsAsync(Array.Empty<ConnectionEntry>())
            : DeleteConnectionsAsync([target]);
    }

    public async Task DeleteConnectionsAsync(IReadOnlyList<ConnectionEntry> targets)
    {
        var validTargets = (targets ?? Array.Empty<ConnectionEntry>())
            .Where(t => t != null && !string.IsNullOrWhiteSpace(t.Id))
            .GroupBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        if (validTargets.Count == 0)
        {
            StatusMessage = L.Text("Selecione uma conexão para excluir.");
            return;
        }

        // Seleciona o vizinho mais próximo para manter navegação previsível após a remoção
        var removingIds = validTargets.Select(t => t.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var visibleList = FilteredConnections.ToList();
        string? nextSelectionId = null;
        var firstRemovedIndex = visibleList.FindIndex(c => removingIds.Contains(c.Id));
        if (firstRemovedIndex >= 0)
        {
            nextSelectionId = visibleList.Skip(firstRemovedIndex + 1).FirstOrDefault(c => !removingIds.Contains(c.Id))?.Id
                ?? visibleList.Take(firstRemovedIndex).LastOrDefault(c => !removingIds.Contains(c.Id))?.Id;
        }

        var isPermanent = CurrentViewMode == ConnectionViewMode.Trash;
        if (ConfirmDeleteCallback != null)
        {
            string title;
            string message;
            if (validTargets.Count == 1)
            {
                var single = validTargets[0];
                if (isPermanent)
                {
                    title = L.Text("Excluir Definitivamente");
                    message = L.Format("Deseja realmente excluir permanentemente a conexão '{0}'?\nEsta ação não poderá ser desfeita.", single.Name);
                }
                else
                {
                    title = L.Text("Mover para a Lixeira");
                    message = L.Format("Deseja mover a conexão '{0}' para a lixeira?", single.Name);
                }
            }
            else
            {
                const int maxPreviewNames = 5;
                var previewLines = validTargets
                    .Take(maxPreviewNames)
                    .Select(c => $"• {c.Name}")
                    .ToList();
                if (validTargets.Count > maxPreviewNames)
                    previewLines.Add(L.Format("... e mais {0}.", validTargets.Count - maxPreviewNames));
                var listing = string.Join("\n", previewLines);

                if (isPermanent)
                {
                    title = L.Text("Excluir Definitivamente");
                    message = L.Format(
                        "Deseja realmente excluir permanentemente os {0} acessos selecionados?\nEsta ação não poderá ser desfeita.\n\n{1}",
                        validTargets.Count,
                        listing);
                }
                else
                {
                    title = L.Text("Mover para a Lixeira");
                    message = L.Format(
                        "Deseja mover os {0} acessos selecionados para a lixeira?\n\n{1}",
                        validTargets.Count,
                        listing);
                }
            }

            if (!ConfirmDeleteCallback(title, message))
                return;
        }

        IsEditing = false;
        IsNewRecord = false;

        foreach (var item in validTargets)
        {
            if (isPermanent)
                await _repository.PermanentlyDeleteConnectionAsync(item.Id);
            else
                await _repository.SoftDeleteConnectionAsync(item.Id);
        }

        await ReloadAllDataAsync(selectConnectionId: nextSelectionId);

        if (validTargets.Count == 1)
        {
            StatusMessage = isPermanent
                ? L.Format("Conexão '{0}' excluída definitivamente.", validTargets[0].Name)
                : L.Format("Conexão '{0}' movida para a Lixeira.", validTargets[0].Name);
        }
        else
        {
            StatusMessage = isPermanent
                ? L.Format("{0} conexões excluídas definitivamente.", validTargets.Count)
                : L.Format("{0} conexões movidas para a Lixeira.", validTargets.Count);
        }
    }

    [RelayCommand]
    public async Task RestoreSelectedConnectionAsync()
    {
        var target = SelectedConnection ?? EditingEntry;
        if (target == null || string.IsNullOrWhiteSpace(target.Id))
        {
            StatusMessage = L.Text("Selecione uma conexão na lixeira para restaurar.");
            return;
        }

        var conflict = _connectionsOutsideTrash.FirstOrDefault(c => string.Equals(c.Name, target.Name, StringComparison.OrdinalIgnoreCase));
        if (conflict != null)
        {
            if (ConfirmDiscardUnsavedChangesCallback != null)
            {
                var rename = ConfirmDiscardUnsavedChangesCallback(
                    L.Format("Já existe uma conexão ativa com o nome '{0}'.\nDeseja restaurar renomeando automaticamente para '{1} (Restaurada)'?", (target.Name), (target.Name)));
                if (rename)
                {
                    target.Name = $"{target.Name} (Restaurada)";
                    await _repository.SaveConnectionAsync(target);
                }
                else
                {
                    StatusMessage = L.Text("Restauração cancelada.");
                    return;
                }
            }
        }

        await _repository.RestoreConnectionAsync(target.Id);
        await ReloadAllDataAsync(selectConnectionId: target.Id);
        StatusMessage = L.Format("Conexão '{0}' restaurada com sucesso.", (target.Name));
    }

    [RelayCommand]
    public async Task EmptyTrashAsync()
    {
        if (_connectionsInTrash.Count == 0)
        {
            StatusMessage = L.Text("A lixeira já está vazia.");
            return;
        }

        if (ConfirmDeleteCallback != null)
        {
            var confirmed = ConfirmDeleteCallback(
                L.Text("Esvaziar Lixeira"),
                L.Format("Deseja realmente excluir definitivamente todos os {0} itens da lixeira?\nEsta ação não poderá ser desfeita.", (_connectionsInTrash.Count)));
            if (!confirmed)
                return;
        }

        await _repository.EmptyRecycleBinAsync();
        await ReloadAllDataAsync();
        StatusMessage = L.Text("Lixeira esvaziada com sucesso.");
    }

    [RelayCommand]
    public async Task OpenVpnClientAsync()
    {
        var source = EditingEntry?.HasVpnConfigured == true
            ? EditingEntry
            : (SelectedConnection?.HasVpnConfigured == true ? SelectedConnection : EditingEntry);
        await OpenVpnForEntryAsync(source);
    }

    public async Task<VpnLaunchOutcome> OpenVpnForEntryAsync(ConnectionEntry? source)
    {
        if (source == null)
        {
            var msg = L.Text("Selecione um acesso ou preencha o bloco VPN do cliente.");
            StatusMessage = msg;
            return new VpnLaunchOutcome(false, false, string.Empty, msg);
        }

        CaptureSession();
        var snapshot = source.Clone();
        var isActiveEditorEntry = ActiveEditSession?.Entry.Id == snapshot.Id;
        var sessionVpnIntent = isActiveEditorEntry ? ActiveEditSession!.VpnPasswordIntent : PasswordEditIntent.Keep;
        var sessionVpnPassword = isActiveEditorEntry ? ActiveEditSession!.VpnPassword : string.Empty;
        var current = isActiveEditorEntry ? CaptureVpnEditorGuard() : () => true;

        var rawVpnUser = (snapshot.VpnUsername ?? string.Empty).Trim();
        var vpnUser = string.Empty;
        var vpnDomain = string.Empty;
        if (!string.IsNullOrWhiteSpace(rawVpnUser))
        {
            var norm = UserIdentityFormatter.Normalize(rawVpnUser, null);
            vpnUser = norm.IsUpn ? norm.RawUsername : norm.CleanUsername;
            vpnDomain = norm.IsUpn ? string.Empty : norm.Domain;
        }

        string? vpnSecret = null;
        if (sessionVpnIntent == PasswordEditIntent.Remove)
        {
            vpnSecret = string.Empty;
        }
        else if (sessionVpnIntent == PasswordEditIntent.Replace || !string.IsNullOrEmpty(sessionVpnPassword))
        {
            vpnSecret = sessionVpnPassword;
        }
        else if (!string.IsNullOrWhiteSpace(snapshot.VpnCredentialId))
        {
            var read = await _credentials.ReadAsync(snapshot.VpnCredentialId, current);
            if (!current())
                return new VpnLaunchOutcome(false, false, string.Empty, StatusMessage);

            if (read.Status == CredentialReadStatus.Available && read.Credential is not null)
            {
                vpnSecret = read.Secret ?? string.Empty;
                if (string.IsNullOrWhiteSpace(vpnUser) && !string.IsNullOrWhiteSpace(read.Credential.Username))
                {
                    vpnUser = read.Credential.Username;
                    vpnDomain = read.Credential.Domain;
                }
            }
        }

        var candidateLogin = new VpnLoginCredential(vpnUser, vpnDomain, vpnSecret ?? string.Empty);
        // Regra de não interferência: se Usuário da VPN e Senha da VPN estiverem em branco, vpnLogin é null e nada toca em credenciais ou área de transferência
        VpnLoginCredential? vpnLogin = candidateLogin.HasAnyValue ? candidateLogin : null;

        using var redaction = !string.IsNullOrEmpty(vpnSecret) ? _logger.Redact([vpnSecret]) : null;
        var outcome = await _vpnLauncherService.LaunchAsync(snapshot, vpnLogin);

        if (outcome.Started)
        {
            var status = outcome.StatusMessage;
            if (vpnLogin is not null &&
                !outcome.PassedCredentialsDirectly &&
                !outcome.UiAutomationHandled &&
                !string.IsNullOrEmpty(vpnSecret))
            {
                var clearSec = _settingsService.Current.ClipboardClearSeconds > 0 ? _settingsService.Current.ClipboardClearSeconds : 30;
                var copied = await _credentials.CopyPasswordAsync(vpnSecret, current, clearSec);
                if (copied && current())
                {
                    var userDisplay = vpnLogin.FormattedUsername;
                    status = !string.IsNullOrWhiteSpace(userDisplay)
                        ? L.Format("{0} | Usuário VPN: {1} (senha copiada para Ctrl+V)", status, userDisplay)
                        : L.Format("{0} | Senha da VPN copiada para Ctrl+V", status);
                }
            }

            if (current())
                StatusMessage = status;

            return outcome with { StatusMessage = status };
        }

        StatusMessage = outcome.StatusMessage;

        if (ConfirmDeleteCallback != null)
        {
            var openWinVpn = ConfirmDeleteCallback(
                L.Text("Cliente VPN não localizado"),
                L.Format("{0}\n\nDeseja abrir as Configurações de VPN do Windows agora?", outcome.ErrorMessage ?? outcome.StatusMessage));
            if (openWinVpn)
            {
                var fallback = _vpnLauncherService.LaunchWindowsVpnSettingsFallback();
                StatusMessage = fallback.StatusMessage;
                return fallback;
            }
        }
        else
        {
            ShowErrorDialogCallback?.Invoke(L.Text("Cliente VPN"), outcome.ErrorMessage ?? outcome.StatusMessage);
        }

        return outcome;
    }

    [RelayCommand]
    public async Task ConnectAsync()
    {
        var id = SelectedConnection?.Id;
        if (id == null) { StatusMessage = "Salve o novo cadastro antes de conectar."; return; }
        var draftVpnSnapshot = EditingEntry.Id == id && EditingEntry.HasVpnConfigured ? EditingEntry.Clone() : null;
        var target = await _repository.GetConnectionByIdAsync(id);
        if (target == null || target.IsDeleted) return;

        var vpnSource = draftVpnSnapshot ?? (target.HasVpnConfigured ? target : null);
        if (_settingsService.Current.CheckVpnBeforeConnect &&
            vpnSource is { HasVpnConfigured: true } &&
            PromptUnreachableVpnCallback != null)
        {
            var useRdpGatewayAlways = target.Protocol == ConnectionProtocol.Rdp &&
                                      !string.IsNullOrWhiteSpace(target.RdpOptions.GatewayHostname) &&
                                      target.RdpOptions.GatewayUsageMethod == 1;
            var probeHost = useRdpGatewayAlways ? target.RdpOptions.GatewayHostname : target.Host;
            var probePort = useRdpGatewayAlways ? 443 : target.Port;

            StatusMessage = L.Format("Verificando resposta de {0}:{1}...", probeHost, probePort);
            var probe = await _diagnosticService.TestConnectivityAsync(probeHost, probePort, timeoutMs: 1200);
            if (!probe.TcpPortReachable)
            {
                var resolvedVpn = _vpnLauncherService.Resolve(vpnSource);
                var decision = PromptUnreachableVpnCallback(vpnSource, probe, resolvedVpn.DisplayClientName);
                if (decision == VpnUnreachableDecision.Cancel)
                {
                    StatusMessage = L.Text("Conexão cancelada.");
                    return;
                }
                if (decision == VpnUnreachableDecision.OpenVpn)
                {
                    await OpenVpnForEntryAsync(vpnSource);
                    return;
                }
            }
        }

        var result = await _launcherService.LaunchAsync(target);
        StatusMessage = result.StatusMessage;
        SecurityBannerMessage = result.SecurityNotice;

        if (!result.Started)
        {
            if (result.IsMissingExecutable)
            {
                ShowErrorDialogCallback?.Invoke(
                    L.Text("Cliente Externo Ausente"),
                    result.ErrorMessage + L.Text("\n\nUse o botão de Configurações (⚙) na barra superior para localizar o programa."));
                OpenExecutableSettingsCallback?.Invoke();
            }
            else
            {
                ShowErrorDialogCallback?.Invoke(L.Text("Não foi possível iniciar o cliente"), result.ErrorMessage);
            }
            return;
        }

        OnPropertyChanged(nameof(SelectedConnection));
        var listed = _connectionsOutsideTrash.FirstOrDefault(c => c.Id == target.Id);
        if (listed != null) listed.LastOpenedAtUtc = target.LastOpenedAtUtc;
        if (EditingEntry.Id == target.Id) EditingEntry.LastOpenedAtUtc = target.LastOpenedAtUtc;
        OnPropertyChanged(nameof(EditingEntry));
        _dataRevision++;
        RebuildNavigationAndClientFilters();
        ApplyFilterAndSort();
    }

    public async Task ConnectByIdAsync(string connectionId)
    {
        if (string.IsNullOrWhiteSpace(connectionId))
            return;

        var target = await _repository.GetConnectionByIdAsync(connectionId);
        if (target == null || target.IsDeleted)
            return;

        await LaunchPersistedTargetAsync(target, showErrorDialog: true);
    }

    public async Task<int> ConnectMultipleAsync(IReadOnlyList<ConnectionEntry> targets)
    {
        var validTargets = (targets ?? Array.Empty<ConnectionEntry>())
            .Where(t => t != null && !string.IsNullOrWhiteSpace(t.Id))
            .GroupBy(t => t.Id, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.First())
            .ToList();

        if (validTargets.Count == 0)
        {
            StatusMessage = L.Text("Salve o novo cadastro antes de conectar.");
            return 0;
        }

        if (validTargets.Count == 1)
        {
            var single = await _repository.GetConnectionByIdAsync(validTargets[0].Id);
            if (single == null || single.IsDeleted) return 0;
            return await LaunchPersistedTargetAsync(single, showErrorDialog: true) ? 1 : 0;
        }

        if (validTargets.Count > 5 && ConfirmDeleteCallback != null)
        {
            var confirmed = ConfirmDeleteCallback(
                L.Text("Conectar múltiplos acessos"),
                L.Format("Deseja abrir {0} sessões remotas ao mesmo tempo?", validTargets.Count));
            if (!confirmed)
                return 0;
        }

        var startedCount = 0;
        var failedCount = 0;
        foreach (var item in validTargets)
        {
            var persisted = await _repository.GetConnectionByIdAsync(item.Id);
            if (persisted == null || persisted.IsDeleted)
                continue;

            var ok = await LaunchPersistedTargetAsync(persisted, showErrorDialog: false);
            if (ok) startedCount++;
            else failedCount++;
        }

        StatusMessage = failedCount == 0
            ? L.Format("{0} de {1} conexões iniciadas.", startedCount, validTargets.Count)
            : L.Format("{0} de {1} conexões iniciadas ({2} falha(s)).", startedCount, validTargets.Count, failedCount);
        return startedCount;
    }

    /// <summary>
    /// Abre o acesso persistido usando um protocolo/cliente alternativo (ex.: cadastro SSH aberto via WinSCP SFTP),
    /// sem alterar nem salvar o registro original no banco ou no formulário de edição.
    /// </summary>
    public async Task<bool> ConnectWithProtocolOverrideAsync(
        ConnectionEntry? source,
        ConnectionProtocol overrideProtocol,
        SshClientPreference? sshPreferenceOverride = null)
    {
        var id = source?.Id ?? SelectedConnection?.Id;
        if (string.IsNullOrWhiteSpace(id))
        {
            StatusMessage = L.Text("Salve o novo cadastro antes de conectar.");
            return false;
        }

        var persisted = await _repository.GetConnectionByIdAsync(id);
        if (persisted == null || persisted.IsDeleted)
            return false;

        var clone = persisted.Clone();
        var originalProtocol = clone.Protocol;
        clone.Protocol = overrideProtocol;
        if (sshPreferenceOverride.HasValue)
            clone.SshClient = sshPreferenceOverride.Value;

        var isSameTransportFamily =
            (originalProtocol is ConnectionProtocol.Ssh or ConnectionProtocol.Sftp or ConnectionProtocol.Scp) &&
            (overrideProtocol is ConnectionProtocol.Ssh or ConnectionProtocol.Sftp or ConnectionProtocol.Scp);

        if (originalProtocol != overrideProtocol && !isSameTransportFamily)
        {
            clone.Port = GetDefaultPortForProtocol(overrideProtocol);
        }

        return await LaunchPersistedTargetAsync(clone, showErrorDialog: true);
    }

    public IReadOnlyList<ConnectionEntry> GetTrayFavoriteConnections(int maxCount = 10)
        => _connectionsOutsideTrash
            .Where(c => c.IsFavorite && c.IsActive)
            .OrderBy(c => c.Name, StringComparer.CurrentCultureIgnoreCase)
            .Take(Math.Max(1, maxCount))
            .ToList();

    public IReadOnlyList<ConnectionEntry> GetTrayRecentConnections(int maxCount = 5)
        => _connectionsOutsideTrash
            .Where(c => c.LastOpenedAtUtc.HasValue && c.IsActive)
            .OrderByDescending(c => c.LastOpenedAtUtc)
            .Take(Math.Max(1, maxCount))
            .ToList();

    private async Task<bool> LaunchPersistedTargetAsync(ConnectionEntry target, bool showErrorDialog)
    {
        var result = await _launcherService.LaunchAsync(target);
        StatusMessage = result.StatusMessage;
        SecurityBannerMessage = result.SecurityNotice;

        if (!result.Started)
        {
            if (showErrorDialog)
            {
                if (result.IsMissingExecutable)
                {
                    ShowErrorDialogCallback?.Invoke(
                        L.Text("Cliente Externo Ausente"),
                        result.ErrorMessage + L.Text("\n\nUse o botão de Configurações (⚙) na barra superior para localizar o programa."));
                    OpenExecutableSettingsCallback?.Invoke();
                }
                else
                {
                    ShowErrorDialogCallback?.Invoke(L.Text("Não foi possível iniciar o cliente"), result.ErrorMessage);
                }
            }
            return false;
        }

        OnPropertyChanged(nameof(SelectedConnection));
        var listed = _connectionsOutsideTrash.FirstOrDefault(c => c.Id == target.Id);
        if (listed != null) listed.LastOpenedAtUtc = target.LastOpenedAtUtc;
        if (EditingEntry.Id == target.Id) EditingEntry.LastOpenedAtUtc = target.LastOpenedAtUtc;
        OnPropertyChanged(nameof(EditingEntry));
        _dataRevision++;
        RebuildNavigationAndClientFilters();
        ApplyFilterAndSort();
        return true;
    }

    private static int GetDefaultPortForProtocol(ConnectionProtocol protocol) => protocol switch
    {
        ConnectionProtocol.Rdp => 3389,
        ConnectionProtocol.Ssh => 22,
        ConnectionProtocol.Sftp => 22,
        ConnectionProtocol.Scp => 22,
        ConnectionProtocol.Vnc => 5900,
        _ => 3389
    };

    [RelayCommand]
    public async Task ToggleFavoriteAsync(ConnectionEntry? entry)
    {
        var target = entry ?? SelectedConnection;
        if (target == null)
            return;

        if (IsTrashMode) return;
        await RequestNavigateToConnectionAsync(target);
        EditingEntry.IsFavorite = !EditingEntry.IsFavorite;
        StatusMessage = L.Text("Favorito alterado no rascunho. Clique em Salvar para gravar.");
    }

    // =========================================================================
    // Cópia Manual, Revelação Temporária de Senha e Bloqueio (Ctrl+L)
    // =========================================================================

    [RelayCommand]
    public async Task CopyConnectionNameAsync()
    {
        var name = !string.IsNullOrWhiteSpace(EditingEntry?.Name) ? EditingEntry.Name : SelectedConnection?.Name;
        if (string.IsNullOrWhiteSpace(name))
            return;

        if (await _clipboardService.CopyTextWithRetryAsync(name))
            StatusMessage = L.Text("Nome da conexão copiado");
    }

    [RelayCommand]
    public async Task CopyHostAsync()
    {
        var textToCopy = !string.IsNullOrWhiteSpace(InlineHostAndPort)
            ? InlineHostAndPort
            : HostPortParser.FormatDisplay(EditingEntry?.Host ?? SelectedConnection?.Host, EditingEntry?.Port ?? SelectedConnection?.Port ?? 0, EditingEntry?.Protocol ?? SelectedConnection?.Protocol ?? ConnectionProtocol.Rdp);

        if (string.IsNullOrWhiteSpace(textToCopy))
            return;

        if (await _clipboardService.CopyTextWithRetryAsync(textToCopy))
            StatusMessage = L.Text("Endereço copiado");
    }

    [RelayCommand]
    public async Task CopyHostAndPortAsync()
    {
        var textToCopy = !string.IsNullOrWhiteSpace(InlineHostAndPort)
            ? InlineHostAndPort
            : HostPortParser.FormatDisplay(EditingEntry?.Host ?? SelectedConnection?.Host, EditingEntry?.Port ?? SelectedConnection?.Port ?? 0, EditingEntry?.Protocol ?? SelectedConnection?.Protocol ?? ConnectionProtocol.Rdp);

        if (string.IsNullOrWhiteSpace(textToCopy))
            return;

        if (await _clipboardService.CopyTextWithRetryAsync(textToCopy))
            StatusMessage = L.Text("Host:porta copiado");
    }

    [RelayCommand]
    public async Task CopyUsernameAsync()
    {
        var textToCopy = !string.IsNullOrWhiteSpace(InlineUserWithDomain)
            ? InlineUserWithDomain
            : UserIdentityFormatter.FormatDisplay(EditingEntry?.Username ?? SelectedConnection?.Username, EditingEntry?.Domain ?? SelectedConnection?.Domain);

        var credId = EditingEntry?.CredentialId ?? SelectedConnection?.CredentialId;
        if (string.IsNullOrWhiteSpace(textToCopy) && !string.IsNullOrWhiteSpace(credId))
        {
            var cred = await _repository.GetCredentialByIdAsync(credId);
            textToCopy = cred?.EffectiveUserDisplay ?? string.Empty;
        }

        if (string.IsNullOrWhiteSpace(textToCopy))
            return;

        if (await _clipboardService.CopyTextWithRetryAsync(textToCopy))
            StatusMessage = L.Text("Usuário copiado");
    }

    [RelayCommand]
    public async Task CopyVpnNameAsync()
    {
        var text = !string.IsNullOrWhiteSpace(EditingEntry?.VpnName)
            ? EditingEntry.VpnName
            : SelectedConnection?.VpnName;

        if (string.IsNullOrWhiteSpace(text))
            return;

        if (await _clipboardService.CopyTextWithRetryAsync(text))
            StatusMessage = L.Text("Nome da VPN copiado");
    }

    [RelayCommand]
    public async Task CopyVpnServerAsync()
    {
        var text = !string.IsNullOrWhiteSpace(EditingEntry?.VpnServer)
            ? EditingEntry.VpnServer
            : SelectedConnection?.VpnServer;

        if (string.IsNullOrWhiteSpace(text))
            return;

        if (await _clipboardService.CopyTextWithRetryAsync(text))
            StatusMessage = L.Text("Servidor da VPN copiado");
    }

    [RelayCommand]
    public async Task CopyVpnUsernameAsync()
    {
        var userText = !string.IsNullOrWhiteSpace(EditingEntry?.VpnUsername)
            ? EditingEntry.VpnUsername.Trim()
            : SelectedConnection?.VpnUsername?.Trim();

        if (string.IsNullOrWhiteSpace(userText))
        {
            StatusMessage = L.Text("Nenhum usuário de VPN informado.");
            return;
        }

        if (await _clipboardService.CopyTextWithRetryAsync(userText))
            StatusMessage = L.Text("Usuário da VPN copiado");
    }

    [RelayCommand]
    public async Task CopyVpnPasswordAsync()
    {
        var current = ActiveEditSession != null ? CaptureVpnEditorGuard() : () => true;
        if (!current() || IsVpnPasswordMarkedForRemoval)
            return;

        var clearSec = _settingsService.Current.ClipboardClearSeconds > 0 ? _settingsService.Current.ClipboardClearSeconds : 30;
        var secret = InlineVpnPasswordInput;
        var vpnCredId = !string.IsNullOrWhiteSpace(EditingEntry?.VpnCredentialId)
            ? EditingEntry.VpnCredentialId
            : SelectedConnection?.VpnCredentialId;

        if (string.IsNullOrEmpty(secret))
        {
            if (string.IsNullOrWhiteSpace(vpnCredId))
            {
                StatusMessage = L.Text("Nenhuma senha de VPN cadastrada.");
                return;
            }

            var read = await _credentials.ReadAsync(vpnCredId, current);
            if (!current() || read.Status != CredentialReadStatus.Available || string.IsNullOrEmpty(read.Secret))
            {
                if (current())
                    StatusMessage = L.Text("Não foi possível recuperar a senha da VPN.");
                return;
            }
            secret = read.Secret;
        }

        if (!current() || string.IsNullOrEmpty(secret))
            return;

        if (await _credentials.CopyPasswordAsync(secret, current, clearSec) && current())
            StatusMessage = L.Text("Senha da VPN copiada");
    }

    private Func<bool> CaptureEditorGuard()
    {
        var guard = new EditorOperationGuard(() => new EditorOperationState(
            ActiveEditSession, EditingEntry.Id, EditingEntry.CredentialId, EditorGeneration,
            ActiveEditSession?.Revision ?? 0, ActiveEditSession?.PasswordRevision ?? 0));
        return guard.IsCurrent;
    }

    private Func<bool> CaptureVpnEditorGuard()
    {
        var guard = new EditorOperationGuard(() => new EditorOperationState(
            ActiveEditSession, EditingEntry.Id, EditingEntry.VpnCredentialId, EditorGeneration,
            ActiveEditSession?.Revision ?? 0, ActiveEditSession?.VpnPasswordRevision ?? 0));
        return guard.IsCurrent;
    }

    [RelayCommand]
    public async Task CopyPasswordAsync()
    {
        var current = CaptureEditorGuard();
        if (!current() || IsPasswordMarkedForRemoval) return;
        var clearSec = _settingsService.Current.ClipboardClearSeconds > 0 ? _settingsService.Current.ClipboardClearSeconds : 30;
        var secret = InlinePasswordInput;
        var credId = EditingEntry.CredentialId;
        if (string.IsNullOrEmpty(secret))
        {
            if (string.IsNullOrWhiteSpace(credId)) { StatusMessage = L.Text("Nenhuma senha cadastrada."); return; }
            secret = await ReadPasswordForEditorAsync(credId, current);
        }
        if (!current() || string.IsNullOrEmpty(secret)) return;
        var copied = await _credentials.CopyPasswordAsync(secret, current, clearSec);
        if (copied && current()) StatusMessage = L.Text("Senha copiada");
    }

    private async Task<string?> ReadPasswordForEditorAsync(string id, Func<bool> current)
    {
        var session = ActiveEditSession;
        var result = await _credentials.ReadAsync(id, current);
        if (!current() || result.Status is CredentialReadStatus.Obsolete or CredentialReadStatus.Cancelled) return null;
        if (result.Status == CredentialReadStatus.Available && !string.IsNullOrEmpty(result.Secret))
        {
            if (session != null) { session.CredentialRecoveryFailed = false; session.CredentialRecoveryMessage = null; }
            NotifyPasswordStatusProperties();
            return result.Secret;
        }
        if (session != null) session.CredentialRecoveryFailed = true;
        var error = result.Error ?? (result.Status == CredentialReadStatus.Available
            ? new System.Security.Cryptography.CryptographicException(L.Text("Credencial salva ilegível.")) : null);
        if (error != null && result.Credential != null)
        {
            _logger.RecordFailure("Credentials.Read", error);
            if (session != null) session.CredentialRecoveryMessage = CredentialVaultService.RecoveryMessage(error);
            StatusMessage = CredentialVaultService.RecoveryMessage(error);
        }
        else StatusMessage = L.Text("Falha ao recuperar credencial");
        NotifyPasswordStatusProperties();
        return null;
    }
    [RelayCommand]
    public async Task TogglePasswordVisibilityAsync()
    {
        if (IsPasswordRevealed)
        {
            HideRevealedPassword();
            return;
        }

        if (!string.IsNullOrEmpty(InlinePasswordInput))
        {
            RevealedPasswordText = InlinePasswordInput;
            IsPasswordRevealed = true;
            return;
        }

        if (IsPasswordMarkedForRemoval) return;
        var current = _passwordReveal.BeginRequest(CaptureEditorGuard());
        var session = ActiveEditSession;
        var credId = EditingEntry?.CredentialId;
        if (string.IsNullOrWhiteSpace(credId))
        {
            StatusMessage = L.Text("Nenhuma senha cadastrada.");
            return;
        }


        var secret = await ReadPasswordForEditorAsync(credId, current);
        if (!current() || string.IsNullOrEmpty(secret)) return;

        if (session != null) session.LoadedPassword = secret;
        RevealedPasswordText = secret;
        IsPasswordRevealed = true;
        var seconds = Math.Max(5, _settingsService.Current.PasswordRevealSeconds);
        StatusMessage = L.Format("Senha exibida temporariamente por {0} segundos.", (seconds));

        _ = _passwordReveal.ScheduleAutoHideAsync(TimeSpan.FromSeconds(seconds), async token =>
        {
            void HideIfCurrent()
            {
                if (token.IsCancellationRequested) return;
                HideRevealedPassword(); StatusMessage = L.Text("Senha ocultada novamente.");
            }
            if (_uiDispatcher != null && !_uiDispatcher.CheckAccess()) await _uiDispatcher.InvokeAsync(HideIfCurrent);
            else HideIfCurrent();
        });
    }

    [RelayCommand]
    public async Task RevealPasswordTemporarilyAsync()
    {
        await TogglePasswordVisibilityAsync();
    }

    public void HideRevealedPassword()
    {
        _passwordReveal.Cancel();
        RevealedPasswordText = string.Empty;
        IsPasswordRevealed = false;
    }

    [RelayCommand]
    public async Task ToggleVpnPasswordVisibilityAsync()
    {
        if (IsVpnPasswordRevealed)
        {
            HideRevealedVpnPassword();
            return;
        }

        if (!string.IsNullOrEmpty(InlineVpnPasswordInput))
        {
            RevealedVpnPasswordText = InlineVpnPasswordInput;
            IsVpnPasswordRevealed = true;
            return;
        }

        if (IsVpnPasswordMarkedForRemoval)
            return;

        var guardBase = ActiveEditSession != null ? CaptureVpnEditorGuard() : () => true;
        var current = _vpnPasswordReveal.BeginRequest(guardBase);
        var session = ActiveEditSession;
        var vpnCredId = EditingEntry?.VpnCredentialId;
        if (string.IsNullOrWhiteSpace(vpnCredId))
        {
            StatusMessage = L.Text("Nenhuma senha de VPN cadastrada.");
            return;
        }

        var read = await _credentials.ReadAsync(vpnCredId, current);
        if (!current() || read.Status != CredentialReadStatus.Available || string.IsNullOrEmpty(read.Secret))
        {
            if (current())
                StatusMessage = L.Text("Não foi possível recuperar a senha da VPN.");
            return;
        }

        if (session != null)
            session.LoadedVpnPassword = read.Secret;

        RevealedVpnPasswordText = read.Secret;
        IsVpnPasswordRevealed = true;
        var seconds = Math.Max(5, _settingsService.Current.PasswordRevealSeconds);
        StatusMessage = L.Format("Senha da VPN exibida temporariamente por {0} segundos.", seconds);

        _ = _vpnPasswordReveal.ScheduleAutoHideAsync(TimeSpan.FromSeconds(seconds), async token =>
        {
            void HideIfCurrent()
            {
                if (token.IsCancellationRequested) return;
                HideRevealedVpnPassword();
                StatusMessage = L.Text("Senha da VPN ocultada novamente.");
            }
            if (_uiDispatcher != null && !_uiDispatcher.CheckAccess()) await _uiDispatcher.InvokeAsync(HideIfCurrent);
            else HideIfCurrent();
        });
    }

    public void HideRevealedVpnPassword()
    {
        _vpnPasswordReveal.Cancel();
        RevealedVpnPasswordText = string.Empty;
        IsVpnPasswordRevealed = false;
    }

    // =========================================================================
    // Diagnóstico de Rede (DNS + TCP com Timeout e Cancelamento)
    // =========================================================================

    [RelayCommand]
    public async Task RunDiagnosticAsync()
    {
        if (IsRunningDiagnostic)
            return;

        var target = SelectedConnection ?? EditingEntry;
        if (target == null || string.IsNullOrWhiteSpace(target.Host))
            return;

        var current = CaptureEditorGuard();
        _diagnosticCts?.Cancel();
        _diagnosticCts?.Dispose();
        var cts = new CancellationTokenSource();
        _diagnosticCts = cts;

        IsRunningDiagnostic = true;
        DiagnosticResultTitle = L.Text("Testando conexão...");
        DiagnosticResultDetails = L.Format("Verificando {0}:{1} (timeout: 4s)...", target.Host, target.Port);

        try
        {
            var result = await _diagnosticService.TestConnectivityAsync(
                target.Host,
                target.Port,
                timeoutMs: 4000,
                cancellationToken: cts.Token);

            if (!current()) return;
            DiagnosticResultTitle = result.SummaryTitle;
            DiagnosticResultDetails = result.DetailedMessage;
            StatusMessage = L.Format("Teste concluído: {0}", (result.SummaryTitle));
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            if (current())
            {
                DiagnosticResultTitle = L.Text("Teste cancelado");
                DiagnosticResultDetails = L.Text("O diagnóstico de rede foi cancelado pelo usuário.");
                StatusMessage = DiagnosticResultTitle;
            }
        }
        catch (Exception error)
        {
            if (!current()) return;
            _logger.RecordFailure("Diagnostics.Network", error);
            DiagnosticResultTitle = L.Text("Não foi possível testar a conexão.");
            DiagnosticResultDetails = string.Empty;
            StatusMessage = DiagnosticResultTitle;
        }
        finally
        {
            if (ReferenceEquals(_diagnosticCts, cts))
            {
                _diagnosticCts = null; IsRunningDiagnostic = false; cts.Dispose();
            }
        }
    }

    [RelayCommand]
    public void CancelDiagnostic()
    {
        _diagnosticCts?.Cancel();
    }
}

