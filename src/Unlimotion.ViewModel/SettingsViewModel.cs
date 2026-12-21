using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Microsoft.Extensions.Configuration;
using PropertyChanged;
using Unlimotion.ViewModel.Localization;
using L10n = Unlimotion.ViewModel.Localization.Localization;

namespace Unlimotion.ViewModel;

[AddINotifyPropertyChangedInterface]
public partial class SettingsViewModel : IDisposable
{
    private const string ClientSettingsSectionName = "ClientSettings";
    private const string ClientLoginKey = "Login";
    private const string DefaultTaskStoragePath = "Tasks";
    private const string TaskOutlineClipboardSectionName = "TaskOutlineClipboard";
    private const string TaskOutlineCopyAsMarkdownKey = "CopyAsMarkdown";
    private const string TaskOutlineCopyDescriptionKey = "CopyDescription";
    private const string TaskTreeExpansionStateSectionName = "TaskTreeExpansionState";
    private const string TaskTreeExpansionStateEnabledKey = "Enabled";

    private readonly IConfiguration _configuration;
    private readonly IConfiguration _taskStorageSettings;
    private readonly IConfiguration _gitSettings;
    private readonly IConfiguration _appearanceSettings;
    private readonly IConfiguration _taskOutlineClipboardSettings;
    private readonly IConfiguration _taskTreeExpansionStateSettings;
    private readonly IConfiguration _updateSettings;
    private readonly IRemoteBackupService? _backupService;
    private readonly ILocalizationService _localization;
    private readonly bool _defaultIsDarkTheme;
    private readonly Func<string?>? _defaultTaskStoragePathProvider;
    private bool _deferTaskSpaceSettingsPersistence;
    private IApplicationUpdateService? _applicationUpdateService;
    private ApplicationUpdateInfo? _availableUpdate;
    private string? _updateStatusOverride;

    private ThemeMode _themeMode;
    private string? _taskStoragePath;
    private string? _taskStorageUrl;
    private string? _login;
    private string? _password;
    private bool _isServerMode;
    private bool _gitBackupEnabled;
    private bool _gitShowStatusToasts;
    private string? _gitRemoteUrl;
    private string? _gitBranch;
    private string? _gitUserName;
    private string? _gitPassword;
    private int _gitPullIntervalSeconds;
    private int _gitPushIntervalSeconds;
    private string? _gitRemoteName;
    private string _gitPushRefSpec = string.Empty;
    private string? _gitCommitterName;
    private string? _gitCommitterEmail;
    private string? _gitSshPrivateKeyPath;
    private string? _gitSshPublicKeyPath;
    private string? _sshKeyStoragePath;
    private bool _isTaskSpaceSwitching;
    private readonly SshDirectoryResetCommand _resetSshKeyStoragePathCommand;
    private bool _copyTaskOutlineAsMarkdown;
    private bool _copyTaskOutlineDescription;
    private bool _wrapTaskTitles;
    private bool _persistTaskTreeExpansionState;
    private bool _updateAutoCheckEnabled;
    private int _updateCheckIntervalValue;
    private ApplicationUpdateCheckIntervalUnit _updateCheckIntervalUnit;
    private BackupConflictFile? _selectedBackupConflict;
    // Drafts belong to one snapshot. A path can describe different content after refresh.
    private readonly Dictionary<BackupConflictFile, List<BackupConflictFieldDecision>> _conflictDrafts =
        new(ReferenceEqualityComparer.Instance);
    private TaskSpaceOptionViewModel? _selectedTaskSpace;
    private TaskSpaceOptionViewModel? _headerTaskSpace;
    private Func<GitSettingsProjection?>? _gitProjectionProvider;

    public GitStatusViewModel? GitStatus { get; set; }
    public GitSettingsProjection? GitProjection { get; private set; }

    public void ConfigureGitProjection(Func<GitSettingsProjection?> provider)
    {
        _gitProjectionProvider = provider;
        ReloadActiveTaskSpaceSettings();
    }

    public void ClearGitProjection(Func<GitSettingsProjection?> provider)
    {
        if (!ReferenceEquals(_gitProjectionProvider, provider)) return;
        _gitProjectionProvider = null;
        GitProjection = null;
    }

    public SettingsViewModel(
        IConfiguration configuration,
        IRemoteBackupService? backupService = null,
        bool defaultIsDarkTheme = false,
        Func<string?>? defaultTaskStoragePathProvider = null,
        ILocalizationService? localizationService = null)
    {
        _configuration = configuration;
        _resetSshKeyStoragePathCommand = new SshDirectoryResetCommand(this);
        _taskStorageSettings = configuration.GetSection("TaskStorage");
        _gitSettings = configuration.GetSection("Git");
        _appearanceSettings = configuration.GetSection(AppearanceSettings.SectionName);
        _taskOutlineClipboardSettings = configuration.GetSection(TaskOutlineClipboardSectionName);
        _taskTreeExpansionStateSettings = configuration.GetSection(TaskTreeExpansionStateSectionName);
        _updateSettings = configuration.GetSection(ApplicationUpdateSettings.SectionName);
        _backupService = backupService;
        _localization = localizationService ?? LocalizationService.Current;
        _defaultIsDarkTheme = defaultIsDarkTheme;
        _defaultTaskStoragePathProvider = defaultTaskStoragePathProvider;

        _localization.SetLanguage(_appearanceSettings.GetSection(AppearanceSettings.LanguageKey).Get<string>());
        NewTaskSpaceName = _localization.Get("TaskSpacesDefaultName");
        _localization.CultureChanged += OnCultureChanged;

        _themeMode = AppearanceSettings.ParseThemeMode(
            _appearanceSettings.GetSection(AppearanceSettings.ThemeKey).Get<string>());
        _taskStoragePath = _taskStorageSettings.GetSection(nameof(TaskStorageSettings.Path)).Get<string>();
        _taskStorageUrl = _taskStorageSettings.GetSection(nameof(TaskStorageSettings.URL)).Get<string>();
        _login = _taskStorageSettings.GetSection(nameof(TaskStorageSettings.Login)).Get<string>();
        _password = _taskStorageSettings.GetSection(nameof(TaskStorageSettings.Password)).Get<string>();
        _isServerMode = _taskStorageSettings.GetSection(nameof(TaskStorageSettings.IsServerMode)).Get<bool>();

        _gitBackupEnabled = _gitSettings.GetSection(nameof(GitSettings.BackupEnabled)).Get<bool>();
        _gitShowStatusToasts = _gitSettings.GetSection(nameof(GitSettings.ShowStatusToasts)).Get<bool>();
        _gitRemoteUrl = _gitSettings.GetSection(nameof(GitSettings.RemoteUrl)).Get<string>();
        _gitBranch = _gitSettings.GetSection(nameof(GitSettings.Branch)).Get<string>();
        _gitUserName = _gitSettings.GetSection(nameof(GitSettings.UserName)).Get<string>();
        _gitPassword = _gitSettings.GetSection(nameof(GitSettings.Password)).Get<string>();
        _gitPullIntervalSeconds = _gitSettings.GetSection(nameof(GitSettings.PullIntervalSeconds)).Get<int>();
        _gitPushIntervalSeconds = _gitSettings.GetSection(nameof(GitSettings.PushIntervalSeconds)).Get<int>();
        _gitRemoteName = _gitSettings.GetSection(nameof(GitSettings.RemoteName)).Get<string>();
        _gitPushRefSpec = _gitSettings.GetSection(nameof(GitSettings.PushRefSpec)).Get<string>() ?? string.Empty;
        EnsureGitPushRefSpecFallback();
        _gitCommitterName = _gitSettings.GetSection(nameof(GitSettings.CommitterName)).Get<string>();
        _gitCommitterEmail = _gitSettings.GetSection(nameof(GitSettings.CommitterEmail)).Get<string>();
        _gitSshPrivateKeyPath = _gitSettings.GetSection(nameof(GitSettings.SshPrivateKeyPath)).Get<string>();
        _gitSshPublicKeyPath = _gitSettings.GetSection(nameof(GitSettings.SshPublicKeyPath)).Get<string>();
        _sshKeyStoragePath = _gitSettings.GetSection(nameof(GitSettings.SshKeyStoragePath)).Get<string>();
        _copyTaskOutlineAsMarkdown = _taskOutlineClipboardSettings.GetSection(TaskOutlineCopyAsMarkdownKey).Get<bool>();
        _copyTaskOutlineDescription = _taskOutlineClipboardSettings.GetSection(TaskOutlineCopyDescriptionKey).Get<bool>();
        _wrapTaskTitles = _appearanceSettings.GetSection(AppearanceSettings.WrapTaskTitlesKey).Get<bool>();
        _persistTaskTreeExpansionState = _taskTreeExpansionStateSettings
            .GetSection(TaskTreeExpansionStateEnabledKey)
            .Get<bool>();
        _updateAutoCheckEnabled = _updateSettings
            .GetSection(ApplicationUpdateSettings.AutoCheckEnabledKey)
            .Get<bool?>() ?? ApplicationUpdateSettings.DefaultAutoCheckEnabled;
        _updateCheckIntervalValue = ApplicationUpdateSettings.NormalizeCheckIntervalValue(
            _updateSettings
                .GetSection(ApplicationUpdateSettings.CheckIntervalValueKey)
                .Get<int?>() ?? ApplicationUpdateSettings.DefaultCheckIntervalValue);
        _updateCheckIntervalUnit = ApplicationUpdateSettings.ParseCheckIntervalUnit(
            _updateSettings
                .GetSection(ApplicationUpdateSettings.CheckIntervalUnitKey)
                .Get<string>());

        ConnectedServerLogin = GetStoredClientLogin();
        StorageConnectionState = IsServerMode ? SettingsConnectionState.Disconnected : SettingsConnectionState.Connected;
        BackupConnectionState = BackupStatusState.NotConfigured;

        ReloadSshPublicKeys();
        ReloadGitMetadata();
        RefreshStorageSelectionState();
        RefreshLocalizedText();
    }

    private void OnCultureChanged(object? sender, EventArgs args) => RefreshLocalizedText();

    public void Dispose() => _localization.CultureChanged -= OnCultureChanged;

    // Commands - set externally from App.axaml.cs
    public ICommand? ConnectCommand { get; set; }
    public ICommand? SignOutCommand { get; set; }
    public ICommand? SyncNowCommand { get; set; }
    public ICommand? MigrateCommand { get; set; }
    public ICommand? BackupCommand { get; set; }
    public ICommand? ResaveCommand { get; set; }
    public ICommand? BrowseTaskStoragePathCommand { get; set; }
    public ICommand? CloneCommand { get; set; }
    public ICommand? PullCommand { get; set; }
    public ICommand? PushCommand { get; set; }
    public ICommand? ResolveConflictUseCurrentCommand { get; set; }
    public ICommand? ResolveConflictUseIncomingCommand { get; set; }
    public ICommand? ResolveConflictUseFieldSelectionCommand { get; set; }
    public ICommand? RefreshBackupConflictsCommand { get; set; }
    public ICommand? CommitConflictResolutionCommand { get; set; }
    internal Action<BackupConflictStatus>? OpenObservedConflicts { get; set; }
    public ICommand? OpenConflictResolutionWindowCommand { get; set; }
    public ICommand? GenerateSshKeyCommand { get; set; }
    public ICommand? RefreshSshKeysCommand { get; set; }
    public ICommand? BrowseSshKeyStoragePathCommand { get; set; }
    public ICommand ResetSshKeyStoragePathCommand => _resetSshKeyStoragePathCommand;
    public ICommand? RefreshGitMetadataCommand { get; set; }
    public ICommand? SwitchRemoteConnectionTypeCommand { get; set; }
    public ICommand? SwitchRemoteToHttpCommand { get; set; }
    public ICommand? SwitchRemoteToSshCommand { get; set; }
    public ICommand? CopySelectedSshKeyCommand { get; set; }
    public ICommand? CheckForUpdatesCommand { get; set; }
    public ICommand? DownloadUpdateCommand { get; set; }
    public ICommand? ApplyUpdateCommand { get; set; }
    public ICommand? AddTaskSpaceCommand { get; set; }
    public ICommand? SwitchTaskSpaceCommand { get; set; }
    public ICommand? RenameTaskSpaceCommand { get; set; }
    public ICommand? RemoveTaskSpaceCommand { get; set; }
    public ICommand? RetryTaskSpaceSettingsPersistenceCommand { get; set; }

    public ObservableCollection<TaskSpaceOptionViewModel> TaskSpaces { get; } = new();

    public TaskSpaceOptionViewModel? SelectedTaskSpace
    {
        get => _selectedTaskSpace;
        set
        {
            if (ReferenceEquals(_selectedTaskSpace, value))
            {
                return;
            }

            _selectedTaskSpace = value;
            RefreshTaskSpaceActionAvailability();
        }
    }

    public TaskSpaceOptionViewModel? HeaderTaskSpace
    {
        get => _headerTaskSpace;
        set
        {
            if (ReferenceEquals(_headerTaskSpace, value))
            {
                return;
            }

            _headerTaskSpace = value;
            if (value != null && !value.IsActive && SwitchTaskSpaceCommand?.CanExecute(value) == true)
            {
                SwitchTaskSpaceCommand.Execute(value);
            }
        }
    }

    public string NewTaskSpaceName { get; set; } = "New space";

    [AlsoNotifyFor(nameof(IsSourceMutationBlocked), nameof(CanEditSourceSettings), nameof(SourceBusyStatusText))]
    public bool IsTaskSpaceSwitching
    {
        get => _isTaskSpaceSwitching;
        set
        {
            if (_isTaskSpaceSwitching == value) return;
            _isTaskSpaceSwitching = value;
        }
    }
    [AlsoNotifyFor(nameof(IsSourceMutationBlocked), nameof(CanEditSourceSettings), nameof(SourceBusyStatusText))]
    public bool IsTaskSpaceRecoveryRequired { get; set; }
    public string TaskSpaceRecoveryMessage { get; set; } = string.Empty;
    public bool CanRemoveTaskSpace { get; private set; }
    public bool IsTaskSpaceSettingsPersistenceStatusVisible { get; set; }
    public bool IsTaskSpaceSettingsPersistenceError { get; set; }
    public string TaskSpaceSettingsPersistenceStatus { get; set; } = string.Empty;

    public void ReloadTaskSpaces(IEnumerable<TaskSourceDescriptor> sources, string activeSourceId)
    {
        TaskSpaces.Clear();
        foreach (var source in sources)
        {
            TaskSpaces.Add(new TaskSpaceOptionViewModel
            {
                SourceId = source.Id,
                DisplayName = string.IsNullOrWhiteSpace(source.DisplayName) ? source.Id : source.DisplayName,
                Kind = source.Kind,
                SourceSummary = source.Kind == TaskSourceKind.Server ? source.Url : source.Path,
                IsActive = string.Equals(source.Id, activeSourceId, StringComparison.Ordinal)
            });
        }

        var active = TaskSpaces.FirstOrDefault(space => space.IsActive) ?? TaskSpaces.FirstOrDefault();
        SelectedTaskSpace = active;
        HeaderTaskSpace = active;
        RefreshTaskSpaceActionAvailability();
    }

    public bool IsTaskSpaceRemovalBlockedByConflict(string sourceId) =>
        IsConflictResolutionMode &&
        TaskSpaces.Any(space =>
            space.IsActive && string.Equals(space.SourceId, sourceId, StringComparison.Ordinal));

    public void ReloadActiveTaskSpaceSettings()
    {
        var projection = _gitProjectionProvider?.Invoke();
        GitProjection = null;
        var storage = _configuration.Get<TaskStorageSettings>("TaskStorage") ?? new TaskStorageSettings();
        TaskStoragePath = storage.Path;
        TaskStorageURL = storage.URL;
        Login = storage.Login;
        Password = storage.Password;
        IsServerMode = storage.IsServerMode;

        var git = _configuration.Get<GitSettings>("Git") ?? new GitSettings();
        GitBackupEnabled = git.BackupEnabled;
        GitShowStatusToasts = git.ShowStatusToasts;
        GitRemoteUrl = git.RemoteUrl;
        GitBranch = git.Branch;
        GitUserName = git.UserName;
        GitPassword = git.Password;
        GitPullIntervalSeconds = git.PullIntervalSeconds;
        GitPushIntervalSeconds = git.PushIntervalSeconds;
        GitRemoteName = git.RemoteName;
        GitPushRefSpec = git.PushRefSpec;
        GitCommitterName = git.CommitterName;
        GitCommitterEmail = git.CommitterEmail;
        GitSshPrivateKeyPath = git.SshPrivateKeyPath;
        GitSshPublicKeyPath = git.SshPublicKeyPath;
        SshKeyStoragePath = git.SshKeyStoragePath;
        ReloadSshPublicKeys();
        ReloadGitMetadata();
        RefreshStorageSelectionState();
        RefreshStorageStatusText();
        if (projection != null && projection == _gitProjectionProvider?.Invoke())
            GitProjection = projection;
    }

    public void UseDeferredTaskSpaceSettingsPersistence() =>
        _deferTaskSpaceSettingsPersistence = true;

    public TaskSpaceSettingsDraft CreateTaskSpaceSettingsDraft(string sourceId) =>
        new()
        {
            SourceId = sourceId,
            Storage = new TaskStorageSettings
            {
                Path = TaskStoragePath ?? string.Empty,
                URL = TaskStorageURL ?? string.Empty,
                Login = Login ?? string.Empty,
                Password = Password ?? string.Empty,
                IsServerMode = IsServerMode,
                IsFuzzySearch = IsFuzzySearch
            },
            Git = new GitSettings
            {
                BackupEnabled = GitBackupEnabled,
                ShowStatusToasts = GitShowStatusToasts,
                RemoteUrl = GitRemoteUrl ?? string.Empty,
                Branch = GitBranch ?? string.Empty,
                UserName = GitUserName ?? string.Empty,
                Password = GitPassword ?? string.Empty,
                SshPrivateKeyPath = GitSshPrivateKeyPath,
                SshPublicKeyPath = GitSshPublicKeyPath,
                SshKeyStoragePath = SshKeyStoragePath,
                PullIntervalSeconds = GitPullIntervalSeconds,
                PushIntervalSeconds = GitPushIntervalSeconds,
                RemoteName = GitRemoteName ?? string.Empty,
                PushRefSpec = GitPushRefSpec,
                CommitterName = GitCommitterName ?? string.Empty,
                CommitterEmail = GitCommitterEmail ?? string.Empty
            }
        };

    private void SetTaskSpaceSetting(IConfiguration section, string key, object? value)
    {
        if (!_deferTaskSpaceSettingsPersistence)
        {
            section.GetSection(key).Set(value);
        }
    }

    public ThemeMode ThemeMode
    {
        get => _themeMode;
        set
        {
            if (_themeMode == value)
            {
                return;
            }

            _themeMode = value;
            _appearanceSettings.GetSection(AppearanceSettings.ThemeKey)
                .Set(AppearanceSettings.ToStoredTheme(value));
        }
    }

    public int ThemeModeIndex
    {
        get => (int)ThemeMode;
        set => ThemeMode = value switch
        {
            1 => ThemeMode.Light,
            2 => ThemeMode.Dark,
            _ => ThemeMode.System
        };
    }

    public ObservableCollection<LanguageOption> LanguageOptions { get; } = new();

    [AlsoNotifyFor(nameof(LanguageModeIndex), nameof(ConnectRepositoryLabel), nameof(SourceBusyStatusText))]
    public string LanguageMode
    {
        get => _localization.LanguageMode;
        set
        {
            var normalizedValue = L10n.NormalizeLanguageMode(value);
            _appearanceSettings.GetSection(AppearanceSettings.LanguageKey).Set(normalizedValue);
            _localization.SetLanguage(normalizedValue);
            RefreshLocalizedText();
        }
    }

    [AlsoNotifyFor(nameof(LanguageModeIndex), nameof(SshKeyStorageEffectivePathText), nameof(SshKeyStorageDefaultPathText))]
    public int LanguageOptionsVersion { get; private set; }

    public int LanguageModeIndex
    {
        get
        {
            var index = FindLanguageOptionIndex(LanguageMode);
            return index >= 0 ? index : 0;
        }
        set
        {
            if (value < 0 || value >= LanguageOptions.Count)
            {
                return;
            }

            LanguageMode = LanguageOptions[value].Value;
        }
    }

    // Compatibility shim for older callers/tests.
    public bool IsDarkTheme
    {
        get => ThemeMode switch
        {
            ThemeMode.Dark => true,
            ThemeMode.Light => false,
            _ => _defaultIsDarkTheme
        };
        set => ThemeMode = value ? ThemeMode.Dark : ThemeMode.Light;
    }

    [AlsoNotifyFor(nameof(TaskStoragePathTooltip))]
    public string? TaskStoragePath
    {
        get => _taskStoragePath;
        set
        {
            _taskStoragePath = value;
            SetTaskSpaceSetting(_taskStorageSettings, nameof(TaskStorageSettings.Path), value);
            RefreshStorageStatusText();
        }
    }

    public string TaskStoragePathTooltip => ResolveTaskStoragePathTooltip();

    public string? TaskStorageURL
    {
        get => _taskStorageUrl;
        set
        {
            _taskStorageUrl = value;
            SetTaskSpaceSetting(_taskStorageSettings, nameof(TaskStorageSettings.URL), value);
        }
    }

    // Alias for XAML binding compatibility
    public string? ServerStorageUrl
    {
        get => TaskStorageURL;
        set
        {
            TaskStorageURL = value;
            RefreshStorageStatusText();
        }
    }

    public string? Login
    {
        get => _login;
        set
        {
            _login = value;
            SetTaskSpaceSetting(_taskStorageSettings, nameof(TaskStorageSettings.Login), value);
            RefreshStorageStatusText();
        }
    }

    public string? Password
    {
        get => _password;
        set
        {
            _password = value;
            SetTaskSpaceSetting(_taskStorageSettings, nameof(TaskStorageSettings.Password), value);
            RefreshStorageStatusText();
        }
    }

    public bool IsServerMode
    {
        get => _isServerMode;
        set
        {
            _isServerMode = value;
            SetTaskSpaceSetting(_taskStorageSettings, nameof(TaskStorageSettings.IsServerMode), value);
            RefreshStorageSelectionState();
            RefreshStorageStatusText();
        }
    }

    public int StorageModeIndex
    {
        get => IsServerMode ? 1 : 0;
        set => IsServerMode = value == 1;
    }

    public bool IsLocalStorageSelected { get; private set; }

    public bool IsServerStorageSelected { get; private set; }

    public bool IsFuzzySearch
    {
        get => _configuration.GetSection(nameof(IsFuzzySearch)).Get<bool>();
        set => _configuration.GetSection(nameof(IsFuzzySearch)).Set(value);
    }

    public bool CopyTaskOutlineAsMarkdown
    {
        get => _copyTaskOutlineAsMarkdown;
        set
        {
            _copyTaskOutlineAsMarkdown = value;
            _taskOutlineClipboardSettings.GetSection(TaskOutlineCopyAsMarkdownKey).Set(value);
        }
    }

    public bool CopyTaskOutlineDescription
    {
        get => _copyTaskOutlineDescription;
        set
        {
            _copyTaskOutlineDescription = value;
            _taskOutlineClipboardSettings.GetSection(TaskOutlineCopyDescriptionKey).Set(value);
        }
    }

    public bool WrapTaskTitles
    {
        get => _wrapTaskTitles;
        set
        {
            _wrapTaskTitles = value;
            _appearanceSettings.GetSection(AppearanceSettings.WrapTaskTitlesKey).Set(value);
        }
    }

    public bool PersistTaskTreeExpansionState
    {
        get => _persistTaskTreeExpansionState;
        set
        {
            _persistTaskTreeExpansionState = value;
            _taskTreeExpansionStateSettings.GetSection(TaskTreeExpansionStateEnabledKey).Set(value);
        }
    }

    [AlsoNotifyFor(nameof(CanEditUpdateCheckInterval))]
    public bool UpdateAutoCheckEnabled
    {
        get => _updateAutoCheckEnabled;
        set
        {
            _updateAutoCheckEnabled = value;
            _updateSettings.GetSection(ApplicationUpdateSettings.AutoCheckEnabledKey).Set(value);
        }
    }

    public bool CanEditUpdateCheckInterval => UpdateAutoCheckEnabled;

    [AlsoNotifyFor(nameof(UpdateCheckInterval))]
    public int UpdateCheckIntervalValue
    {
        get => _updateCheckIntervalValue;
        set
        {
            _updateCheckIntervalValue = ApplicationUpdateSettings.NormalizeCheckIntervalValue(value);
            _updateSettings
                .GetSection(ApplicationUpdateSettings.CheckIntervalValueKey)
                .Set(_updateCheckIntervalValue);
        }
    }

    [AlsoNotifyFor(nameof(UpdateCheckInterval), nameof(UpdateCheckIntervalUnitIndex))]
    public ApplicationUpdateCheckIntervalUnit UpdateCheckIntervalUnit
    {
        get => _updateCheckIntervalUnit;
        set
        {
            _updateCheckIntervalUnit = Enum.IsDefined(value)
                ? value
                : ApplicationUpdateSettings.DefaultCheckIntervalUnit;
            _updateSettings
                .GetSection(ApplicationUpdateSettings.CheckIntervalUnitKey)
                .Set(ApplicationUpdateSettings.ToStoredCheckIntervalUnit(_updateCheckIntervalUnit));
        }
    }

    public int UpdateCheckIntervalUnitIndex
    {
        get => (int)UpdateCheckIntervalUnit;
        set
        {
            if (!Enum.IsDefined(typeof(ApplicationUpdateCheckIntervalUnit), value))
            {
                return;
            }

            UpdateCheckIntervalUnit = (ApplicationUpdateCheckIntervalUnit)value;
        }
    }

    public TimeSpan UpdateCheckInterval =>
        ApplicationUpdateSettings.ToInterval(UpdateCheckIntervalValue, UpdateCheckIntervalUnit);

    public double FontSize
    {
        get => AppearanceSettings.NormalizeFontSize(ReadInvariantDouble(
            _appearanceSettings.GetSection(AppearanceSettings.FontSizeKey)));
        set => _appearanceSettings.GetSection(AppearanceSettings.FontSizeKey)
            .Set(AppearanceSettings.NormalizeFontSize(value).ToString(CultureInfo.InvariantCulture));
    }

    public bool GitBackupEnabled
    {
        get => _gitBackupEnabled;
        set
        {
            _gitBackupEnabled = value;
            SetTaskSpaceSetting(_gitSettings, nameof(GitSettings.BackupEnabled), value);
            RefreshBackupState();
        }
    }

    public bool GitShowStatusToasts
    {
        get => _gitShowStatusToasts;
        set
        {
            _gitShowStatusToasts = value;
            SetTaskSpaceSetting(_gitSettings, nameof(GitSettings.ShowStatusToasts), value);
        }
    }

    public string? GitRemoteUrl
    {
        get => _gitRemoteUrl;
        set
        {
            _gitRemoteUrl = value;
            SetTaskSpaceSetting(_gitSettings, nameof(GitSettings.RemoteUrl), value);
            RefreshBackupAuthMode();
            RefreshBackupState();
        }
    }

    public string? GitBranch
    {
        get => _gitBranch;
        set
        {
            _gitBranch = value;
            SetTaskSpaceSetting(_gitSettings, nameof(GitSettings.Branch), value);
            EnsureGitPushRefSpecFallback();
            RefreshBackupActionAvailability();
        }
    }

    public string? GitUserName
    {
        get => _gitUserName;
        set
        {
            _gitUserName = value;
            SetTaskSpaceSetting(_gitSettings, nameof(GitSettings.UserName), value);
            RefreshBackupState();
        }
    }

    public string? GitPassword
    {
        get => _gitPassword;
        set
        {
            _gitPassword = value;
            SetTaskSpaceSetting(_gitSettings, nameof(GitSettings.Password), value);
            RefreshBackupState();
        }
    }

    public int GitPullIntervalSeconds
    {
        get => _gitPullIntervalSeconds;
        set
        {
            _gitPullIntervalSeconds = value;
            SetTaskSpaceSetting(_gitSettings, nameof(GitSettings.PullIntervalSeconds), value);
        }
    }

    public int GitPushIntervalSeconds
    {
        get => _gitPushIntervalSeconds;
        set
        {
            _gitPushIntervalSeconds = value;
            SetTaskSpaceSetting(_gitSettings, nameof(GitSettings.PushIntervalSeconds), value);
        }
    }

    public string? GitRemoteName
    {
        get => _gitRemoteName;
        set
        {
            _gitRemoteName = value;
            SetTaskSpaceSetting(_gitSettings, nameof(GitSettings.RemoteName), value);
            SyncGitRemoteUrlFromSelectedRemote(forceKnownRemoteUrl: true);
            RefreshBackupAuthMode();
            RefreshBackupState();
        }
    }

    public List<string> Remotes { get; private set; } = new();

    public List<string> RemotesWithAuthType { get; private set; } = new();

    public bool HasMultipleRemotes { get; private set; }

    public bool CanSwitchRemoteConnectionType { get; private set; }

    public string? GitRemoteNameDisplay
    {
        get
        {
            var remoteName = GitRemoteName;
            if (string.IsNullOrWhiteSpace(remoteName))
            {
                return null;
            }

            return $"{remoteName} ({_backupService?.GetRemoteAuthType(remoteName) ?? "Unknown"})";
        }
        set
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                GitRemoteName = null;
                return;
            }

            var markerIndex = value.LastIndexOf(" (", StringComparison.Ordinal);
            GitRemoteName = markerIndex > 0 ? value[..markerIndex] : value;
        }
    }

    public string GitPushRefSpec
    {
        get => _gitPushRefSpec;
        set
        {
            _gitPushRefSpec = value;
            SetTaskSpaceSetting(_gitSettings, nameof(GitSettings.PushRefSpec), value);
            RefreshBackupActionAvailability();
        }
    }

    public List<string> Refs { get; private set; } = new();

    public string? GitCommitterName
    {
        get => _gitCommitterName;
        set
        {
            _gitCommitterName = value;
            SetTaskSpaceSetting(_gitSettings, nameof(GitSettings.CommitterName), value);
        }
    }

    public string? GitCommitterEmail
    {
        get => _gitCommitterEmail;
        set
        {
            _gitCommitterEmail = value;
            SetTaskSpaceSetting(_gitSettings, nameof(GitSettings.CommitterEmail), value);
        }
    }

    public string? GitSshPrivateKeyPath
    {
        get => _gitSshPrivateKeyPath;
        set
        {
            _gitSshPrivateKeyPath = value;
            SetTaskSpaceSetting(_gitSettings, nameof(GitSettings.SshPrivateKeyPath), value);
        }
    }

    public string? GitSshPublicKeyPath
    {
        get => _gitSshPublicKeyPath;
        set
        {
            _gitSshPublicKeyPath = value;
            SetTaskSpaceSetting(_gitSettings, nameof(GitSettings.SshPublicKeyPath), value);
        }
    }

    [AlsoNotifyFor(nameof(EffectiveSshKeyStoragePath), nameof(SshKeyStorageEffectivePathText))]
    public string? SshKeyStoragePath
    {
        get => _sshKeyStoragePath;
        set
        {
            if (string.Equals(_sshKeyStoragePath, value, StringComparison.Ordinal))
            {
                return;
            }

            _sshKeyStoragePath = value;
            SetTaskSpaceSetting(_gitSettings, nameof(GitSettings.SshKeyStoragePath), value);
            ReloadSshPublicKeys();
            _resetSshKeyStoragePathCommand.NotifyAvailabilityChanged();
        }
    }

    public string EffectiveSshKeyStoragePath => ResolveEffectiveSshKeyStoragePath();

    public string DefaultSshKeyStoragePath => SshKeyStoragePathResolver.GetDefaultSshDirectory();

    public string SshKeyStorageDefaultPathText =>
        string.Format(CultureInfo.CurrentCulture,
            _localization.Get("SshKeyStorageDefaultPath"), DefaultSshKeyStoragePath);

    // No subscriptions or external command lifetime. Execute also guards direct callers.
    private sealed class SshDirectoryResetCommand(SettingsViewModel owner) : ICommand
    {
        public event EventHandler? CanExecuteChanged;
        public bool CanExecute(object? parameter) =>
            !owner.IsSourceMutationBlocked && !string.IsNullOrWhiteSpace(owner.SshKeyStoragePath);
        public void Execute(object? parameter)
        {
            if (CanExecute(parameter)) owner.SshKeyStoragePath = string.Empty;
        }
        public void NotifyAvailabilityChanged() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
    }

    public string SshKeyStorageEffectivePathText =>
        string.Format(
            CultureInfo.CurrentCulture,
            _localization.Get("SshKeyStorageEffectivePath"),
            EffectiveSshKeyStoragePath);

    public string? NewSshKeyName { get; set; } = "id_ed25519_unlimotion";

    public List<string> SshPublicKeys { get; private set; } = new();

    public string? SelectedSshPublicKeyPath
    {
        get => GitSshPublicKeyPath;
        set
        {
            GitSshPublicKeyPath = value;
            if (string.IsNullOrWhiteSpace(value))
            {
                GitSshPrivateKeyPath = null;
            }
            else if (value.EndsWith(".pub", StringComparison.OrdinalIgnoreCase))
            {
                GitSshPrivateKeyPath = value[..^4];
            }

            RefreshBackupState();
        }
    }

    public BackupAuthMode BackupAuthMode { get; private set; } = BackupAuthMode.Token;

    public string BackupAuthModeText { get; private set; } = string.Empty;

    [AlsoNotifyFor(nameof(IsHttpRemoteConnectionTypeSelected))]
    public bool IsTokenAuthSelected { get; private set; } = true;

    [AlsoNotifyFor(nameof(IsSshRemoteConnectionTypeSelected))]
    public bool IsSshAuthSelected { get; private set; }

    public bool IsHttpRemoteConnectionTypeSelected => IsTokenAuthSelected;

    public bool IsSshRemoteConnectionTypeSelected => IsSshAuthSelected;

    public SettingsConnectionState StorageConnectionState { get; private set; }

    public BackupStatusState BackupConnectionState { get; private set; }
    public string ConnectRepositoryLabel => _localization.Get(RepositoryRetryLabel ?? "ConnectRepository");
    [AlsoNotifyFor(nameof(ConnectRepositoryLabel))]
    private string? RepositoryRetryLabel { get; set; }
    internal bool CanRetryRepositoryList => RepositoryRetryLabel == "RetryRepositoryList";

    internal void SetRepositoryConnectionError(string message, bool reloadOnly)
    {
        SetBackupConnectionState(BackupStatusState.Error, message);
        RepositoryRetryLabel = reloadOnly ? "RetryRepositoryList" : "RetryRepositoryConnection";
    }

    public string StorageStatusText { get; private set; } = string.Empty;

    public string BackupStatusText { get; private set; } = string.Empty;

    public string? ConnectedServerLogin { get; private set; }

    public bool CanSignOut { get; private set; }

    [AlsoNotifyFor(nameof(IsSourceMutationBlocked), nameof(CanEditSourceSettings), nameof(SourceBusyStatusText))]
    public bool IsStorageBusy { get; private set; }

    [AlsoNotifyFor(nameof(IsSourceMutationBlocked), nameof(CanEditSourceSettings), nameof(SourceBusyStatusText))]
    public bool IsBackupBusy { get; private set; }

    public bool CanConnectStorage { get; private set; }

    public bool CanConnectRepository { get; private set; }

    public bool CanSyncRepository { get; private set; }

    public bool IsConflictResolutionMode { get; private set; }

    public bool HasBackupConflictFiles { get; private set; }

    public bool CanCommitConflictResolution { get; private set; }

    public List<BackupConflictFile> BackupConflicts { get; private set; } = new();

    public List<BackupConflictFieldDecision> SelectedBackupConflictFields { get; private set; } = new();

    public BackupConflictFile? SelectedBackupConflict
    {
        get => _selectedBackupConflict;
        set
        {
            _selectedBackupConflict = value;
            if (value == null)
                SelectedBackupConflictFields = new();
            else
            {
                if (!_conflictDrafts.TryGetValue(value, out var fields))
                {
                    fields = value.Fields.Select(conflictField => new BackupConflictFieldDecision(conflictField)).ToList();
                    _conflictDrafts.Add(value, fields);
                }

                SelectedBackupConflictFields = fields;
            }
            RefreshBackupActionAvailability();
        }
    }

    public bool CanResolveSelectedConflictUseCurrent { get; private set; }

    public bool CanResolveSelectedConflictUseIncoming { get; private set; }

    public bool CanResolveSelectedConflictByFields { get; private set; }

    public IReadOnlyList<BackupConflictFieldSelection> GetSelectedBackupConflictFieldSelections()
    {
        return SelectedBackupConflictFields
            .Select(field => new BackupConflictFieldSelection(
                field.FieldPath,
                field.SelectedSource,
                field.SelectedSource == BackupConflictFieldSource.Merge && field.CanEditMergedValue
                    ? field.EditedMergedValue
                    : null))
            .ToList();
    }

    public bool CanRunServerMaintenance { get; private set; }

    public bool CanRunResave { get; private set; }

    public bool ShowAdvancedBackupSettings { get; set; }

    public bool ShowServiceActions { get; set; }

    public ApplicationUpdateState UpdateState { get; private set; } = ApplicationUpdateState.Unsupported;

    public string CurrentApplicationVersion { get; private set; } = string.Empty;

    public string? AvailableUpdateVersion { get; private set; }

    public string UpdateStatusText { get; private set; } = string.Empty;

    public bool IsUpdateBusy { get; private set; }

    public bool HasAvailableUpdate { get; private set; }

    public bool CanCheckForUpdates { get; private set; }

    public bool CanDownloadUpdate { get; private set; }

    public bool CanApplyUpdate { get; private set; }

    public string GitBackupOnboardingHint =>
        _localization.Get("BackupOnboardingHint");

    public bool IsBackupConfigured =>
        GitBackupEnabled &&
        !string.IsNullOrWhiteSpace(GitRemoteUrl) &&
        (!IsTokenAuthSelected || !string.IsNullOrWhiteSpace(GitUserName));

    public void ReloadSshPublicKeys(string? preferredSelection = null)
    {
        try
        {
            SshPublicKeys = _backupService is ISshPublicKeyDirectoryReader directoryReader
                ? directoryReader.GetSshPublicKeysForDirectory(SshKeyStoragePath)
                : _backupService?.GetSshPublicKeys() ?? new List<string>();
        }
        catch (Exception ex) when (IsInvalidSshKeyStoragePathException(ex))
        {
            SshPublicKeys = new List<string>();
        }

        var matchedSelection = MatchSshPublicKeyPath(preferredSelection)
                               ?? MatchSshPublicKeyPath(GitSshPublicKeyPath);
        if (!string.IsNullOrWhiteSpace(matchedSelection))
        {
            SelectedSshPublicKeyPath = matchedSelection;
            return;
        }

        SelectedSshPublicKeyPath = null;

        RefreshBackupState();
    }

    public void ReloadGitMetadata()
    {
        Remotes = _backupService?.Remotes() ?? new List<string>();
        RemotesWithAuthType = Remotes
            .Select(remote => $"{remote} ({_backupService?.GetRemoteAuthType(remote) ?? _localization.Get("Unknown")})")
            .ToList();
        Refs = _backupService?.Refs() ?? new List<string>();
        HasMultipleRemotes = RemotesWithAuthType.Count > 1;
        EnsureRemoteSelection();
        SyncGitRemoteUrlFromSelectedRemote(forceKnownRemoteUrl: true);
        EnsureGitPushRefSpecSelection();
        ReloadBackupConflictStatus();
        RefreshBackupAuthMode();
        RefreshBackupState();
    }

    public void ApplyRemoteConnectionTypeSwitch(RemoteConnectionTypeSwitchResult result)
    {
        if (string.IsNullOrWhiteSpace(result.RemoteName) || string.IsNullOrWhiteSpace(result.RemoteUrl))
        {
            return;
        }

        ReloadGitMetadata();
        GitRemoteName = result.RemoteName;
        GitRemoteUrl = result.RemoteUrl;
    }

    public void ReloadBackupConflictStatus() =>
        ApplyBackupConflictStatus(_backupService?.GetConflictStatus() ?? BackupConflictStatus.None);

    internal void ApplyBackupConflictStatus(BackupConflictStatus conflictStatus)
    {
        var selectedPath = SelectedBackupConflict?.Path;
        _conflictDrafts.Clear();
        SelectedBackupConflict = null;
        BackupConflicts = conflictStatus.Conflicts.ToList();
        SelectedBackupConflict = BackupConflicts.FirstOrDefault(conflict =>
                                     string.Equals(conflict.Path, selectedPath, StringComparison.Ordinal))
                                 ?? BackupConflicts.FirstOrDefault();
        IsConflictResolutionMode = conflictStatus.IsInProgress || BackupConflicts.Count > 0;
        HasBackupConflictFiles = BackupConflicts.Count > 0;
        RefreshBackupActionAvailability();
    }

    public void MarkConflictResolutionPendingCommit()
    {
        _conflictDrafts.Clear();
        BackupConflicts = new List<BackupConflictFile>();
        SelectedBackupConflict = null;
        HasBackupConflictFiles = false;
        IsConflictResolutionMode = true;
        RefreshBackupState();
    }

    public void CompleteConflictResolution()
    {
        _conflictDrafts.Clear();
        BackupConflicts = new List<BackupConflictFile>();
        SelectedBackupConflict = null;
        HasBackupConflictFiles = false;
        IsConflictResolutionMode = false;
        RefreshBackupState();
    }

    public void SetStorageConnectionState(
        SettingsConnectionState state,
        string? statusText = null,
        string? connectedLogin = null)
    {
        StorageConnectionState = state;
        IsStorageBusy = state == SettingsConnectionState.Connecting;

        if (state == SettingsConnectionState.Connected)
        {
            ConnectedServerLogin = connectedLogin ?? GetStoredClientLogin() ?? Login;
        }
        else if (!IsServerMode)
        {
            ConnectedServerLogin = null;
        }

        if (state == SettingsConnectionState.Disconnected && IsServerMode)
        {
            ConnectedServerLogin = null;
        }

        RefreshStorageStatusText(statusText);
    }

    public void SetBackupConnectionState(BackupStatusState state, string? statusText = null)
    {
        RepositoryRetryLabel = null;
        BackupConnectionState = state;
        IsBackupBusy = state is BackupStatusState.Connecting or BackupStatusState.Syncing;
        RefreshBackupStatusText(statusText);
        RefreshBackupActionAvailability();
    }

    public void ConfigureUpdateService(IApplicationUpdateService? updateService)
    {
        _applicationUpdateService = updateService;
        CurrentApplicationVersion = updateService?.CurrentVersion ?? _localization.Get("Unknown");

        if (updateService?.IsSupported != true)
        {
            _availableUpdate = null;
            AvailableUpdateVersion = null;
            SetUpdateState(ApplicationUpdateState.Unsupported);
            return;
        }

        _availableUpdate = updateService.PendingUpdate;
        AvailableUpdateVersion = _availableUpdate?.Version;
        SetUpdateState(_availableUpdate == null
            ? ApplicationUpdateState.Idle
            : ApplicationUpdateState.ReadyToApply);
    }

    public void NormalizeUpdateCheckSettings()
    {
        _updateCheckIntervalValue = ApplicationUpdateSettings.NormalizeCheckIntervalValue(_updateCheckIntervalValue);
        _updateCheckIntervalUnit = Enum.IsDefined(_updateCheckIntervalUnit)
            ? _updateCheckIntervalUnit
            : ApplicationUpdateSettings.DefaultCheckIntervalUnit;
        _updateSettings
            .GetSection(ApplicationUpdateSettings.CheckIntervalValueKey)
            .Set(_updateCheckIntervalValue);
        _updateSettings
            .GetSection(ApplicationUpdateSettings.CheckIntervalUnitKey)
            .Set(ApplicationUpdateSettings.ToStoredCheckIntervalUnit(_updateCheckIntervalUnit));
    }

    public async Task CheckForUpdatesAsync(
        bool silent = false,
        CancellationToken cancellationToken = default)
    {
        if (!CanCheckForUpdates && UpdateState != ApplicationUpdateState.Error)
        {
            return;
        }

        var updateService = _applicationUpdateService;
        if (updateService?.IsSupported != true)
        {
            SetUpdateState(ApplicationUpdateState.Unsupported);
            return;
        }

        var pendingUpdate = updateService.PendingUpdate;
        if (pendingUpdate != null)
        {
            _availableUpdate = pendingUpdate;
            AvailableUpdateVersion = pendingUpdate.Version;
            SetUpdateState(ApplicationUpdateState.ReadyToApply);
            return;
        }

        SetUpdateState(ApplicationUpdateState.Checking);

        try
        {
            _availableUpdate = await updateService.CheckForUpdatesAsync(cancellationToken);
            AvailableUpdateVersion = _availableUpdate?.Version;
            SetUpdateState(_availableUpdate == null
                ? ApplicationUpdateState.NoUpdates
                : ApplicationUpdateState.UpdateAvailable);
        }
        catch (OperationCanceledException)
        {
            SetUpdateState(ApplicationUpdateState.Idle);
        }
        catch (Exception ex)
        {
            var status = silent
                ? _localization.Get("UpdateCheckFailed")
                : _localization.Format("UpdateCheckFailedWithError", ex.Message);
            SetUpdateState(ApplicationUpdateState.Error, status);
        }
    }

    public async Task DownloadUpdateAsync(CancellationToken cancellationToken = default)
    {
        if (!CanDownloadUpdate)
        {
            return;
        }

        var updateService = _applicationUpdateService;
        if (updateService?.IsSupported != true)
        {
            SetUpdateState(ApplicationUpdateState.Unsupported);
            return;
        }

        SetUpdateState(ApplicationUpdateState.Downloading);

        try
        {
            await updateService.DownloadUpdateAsync(cancellationToken);
            SetUpdateState(ApplicationUpdateState.ReadyToApply);
        }
        catch (OperationCanceledException)
        {
            SetUpdateState(_availableUpdate == null
                ? ApplicationUpdateState.Idle
                : ApplicationUpdateState.UpdateAvailable);
        }
        catch (Exception ex)
        {
            SetUpdateState(
                ApplicationUpdateState.Error,
                _localization.Format("UpdateDownloadFailedWithError", ex.Message));
        }
    }

    public Task ApplyUpdateAsync()
    {
        if (!CanApplyUpdate)
        {
            return Task.CompletedTask;
        }

        var updateService = _applicationUpdateService;
        if (updateService?.IsSupported != true)
        {
            SetUpdateState(ApplicationUpdateState.Unsupported);
            return Task.CompletedTask;
        }

        SetUpdateState(ApplicationUpdateState.Applying);

        try
        {
            updateService.ApplyUpdateAndRestart();
        }
        catch (ApplicationUpdateUserActionRequiredException ex)
        {
            SetUpdateState(ApplicationUpdateState.ReadyToApply, ex.Message);
        }
        catch (Exception ex)
        {
            SetUpdateState(
                ApplicationUpdateState.Error,
                _localization.Format("UpdateApplyFailedWithError", ex.Message));
        }

        return Task.CompletedTask;
    }

    public void MarkSignedOut()
    {
        ConnectedServerLogin = null;
        SetStorageConnectionState(SettingsConnectionState.Disconnected, _localization.Get("SignedOut"));
    }

    private void RefreshLocalizedText()
    {
        RefreshLanguageOptions();
        RefreshBackupAuthMode();
        RefreshStorageStatusText();
        if (IsBackupBusy) RefreshBackupStatusText();
        else RefreshBackupState();
        RefreshUpdateStatusText();
    }

    private void RefreshLanguageOptions()
    {
        var supportedLanguages = _localization.SupportedLanguages.ToList();

        for (var index = 0; index < supportedLanguages.Count; index++)
        {
            var option = supportedLanguages[index];
            var existingIndex = FindLanguageOptionIndex(option.Value);

            if (existingIndex < 0)
            {
                LanguageOptions.Insert(index, option);
                continue;
            }

            if (existingIndex != index)
            {
                LanguageOptions.Move(existingIndex, index);
            }

            LanguageOptions[index].DisplayName = option.DisplayName;
        }

        for (var index = LanguageOptions.Count - 1; index >= 0; index--)
        {
            var option = LanguageOptions[index];
            if (supportedLanguages.All(supported =>
                    !string.Equals(supported.Value, option.Value, StringComparison.OrdinalIgnoreCase)))
            {
                LanguageOptions.RemoveAt(index);
            }
        }

        LanguageOptionsVersion++;
    }

    private int FindLanguageOptionIndex(string? languageMode)
    {
        for (var index = 0; index < LanguageOptions.Count; index++)
        {
            if (string.Equals(LanguageOptions[index].Value, languageMode, StringComparison.OrdinalIgnoreCase))
            {
                return index;
            }
        }

        return -1;
    }

    private string ResolveTaskStoragePathTooltip()
    {
        var effectivePath = string.IsNullOrWhiteSpace(TaskStoragePath)
            ? _defaultTaskStoragePathProvider?.Invoke()
            : TaskStoragePath;

        if (string.IsNullOrWhiteSpace(effectivePath))
        {
            effectivePath = DefaultTaskStoragePath;
        }

        try
        {
            return Path.GetFullPath(effectivePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return effectivePath;
        }
    }

    private string ResolveEffectiveSshKeyStoragePath()
    {
        try
        {
            return SshKeyStoragePathResolver.ResolveSshDirectory(SshKeyStoragePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return SshKeyStoragePath ?? string.Empty;
        }
    }

    private static bool IsInvalidSshKeyStoragePathException(Exception ex) =>
        ex is ArgumentException or NotSupportedException or PathTooLongException or IOException or UnauthorizedAccessException;

    private void EnsureRemoteSelection()
    {
        if (Remotes.Count == 0)
        {
            return;
        }

        var selectedRemote = GitRemoteName;
        if (!string.IsNullOrWhiteSpace(selectedRemote) &&
            Remotes.Any(remote => string.Equals(remote, selectedRemote, StringComparison.Ordinal)))
        {
            return;
        }

        GitRemoteName = Remotes.FirstOrDefault(remote =>
                            string.Equals(remote, "origin", StringComparison.OrdinalIgnoreCase))
                        ?? Remotes[0];
    }

    private void SyncGitRemoteUrlFromSelectedRemote(bool forceKnownRemoteUrl)
    {
        if (string.IsNullOrWhiteSpace(GitRemoteName))
        {
            return;
        }

        var remoteUrl = _backupService?.GetRemoteUrl(GitRemoteName);
        if (!string.IsNullOrWhiteSpace(remoteUrl))
        {
            if (!string.IsNullOrWhiteSpace(GitRemoteUrl) &&
                !string.Equals(GitRemoteUrl, remoteUrl, StringComparison.Ordinal) &&
                (!forceKnownRemoteUrl || !IsKnownRemoteUrl(GitRemoteUrl)))
            {
                return;
            }

            GitRemoteUrl = remoteUrl;
        }
    }

    private bool IsKnownRemoteUrl(string? remoteUrl)
    {
        if (string.IsNullOrWhiteSpace(remoteUrl))
        {
            return false;
        }

        return Remotes.Any(remote =>
        {
            var existingRemoteUrl = _backupService?.GetRemoteUrl(remote);
            return !string.IsNullOrWhiteSpace(existingRemoteUrl) &&
                   string.Equals(existingRemoteUrl, remoteUrl, StringComparison.Ordinal);
        });
    }

    private void EnsureGitPushRefSpecFallback()
    {
        if (!string.IsNullOrWhiteSpace(GitPushRefSpec))
        {
            return;
        }

        var fallback = ToCanonicalBranchRef(GitBranch);
        if (!string.IsNullOrWhiteSpace(fallback))
        {
            GitPushRefSpec = fallback;
        }
    }

    private void EnsureGitPushRefSpecSelection()
    {
        if (Refs.Count == 0)
        {
            EnsureGitPushRefSpecFallback();
            return;
        }

        if (!string.IsNullOrWhiteSpace(GitPushRefSpec) &&
            Refs.Any(reference => string.Equals(reference, GitPushRefSpec, StringComparison.Ordinal)))
        {
            return;
        }

        var branchFallback = ToCanonicalBranchRef(GitBranch);
        GitPushRefSpec = ChoosePreferredRef(Refs, branchFallback);
    }

    private static string ChoosePreferredRef(IReadOnlyList<string> refs, string? configuredBranchRef)
    {
        if (!string.IsNullOrWhiteSpace(configuredBranchRef))
        {
            var configuredRef = refs.FirstOrDefault(reference =>
                string.Equals(reference, configuredBranchRef, StringComparison.Ordinal));
            if (!string.IsNullOrWhiteSpace(configuredRef))
            {
                return configuredRef;
            }
        }

        return refs.FirstOrDefault(reference =>
                   string.Equals(reference, "refs/heads/main", StringComparison.Ordinal))
               ?? refs.FirstOrDefault(reference =>
                   string.Equals(reference, "refs/heads/master", StringComparison.Ordinal))
               ?? refs[0];
    }

    private static string? ToCanonicalBranchRef(string? branch)
    {
        if (string.IsNullOrWhiteSpace(branch))
        {
            return null;
        }

        var trimmedBranch = branch.Trim();
        return trimmedBranch.StartsWith("refs/", StringComparison.Ordinal)
            ? trimmedBranch
            : $"refs/heads/{trimmedBranch}";
    }

    private static double? ReadInvariantDouble(IConfigurationSection section)
    {
        var rawValue = section.Value;
        if (string.IsNullOrWhiteSpace(rawValue))
        {
            return section.Get<double?>();
        }

        var normalizedValue = rawValue.Contains(',') && !rawValue.Contains('.')
            ? rawValue.Replace(',', '.')
            : rawValue;

        if (double.TryParse(normalizedValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var parsedValue))
        {
            return parsedValue;
        }

        return section.Get<double?>();
    }

    private void RefreshStorageSelectionState()
    {
        IsLocalStorageSelected = !IsServerMode;
        IsServerStorageSelected = IsServerMode;
        CanSignOut = !IsSourceMutationBlocked && IsServerMode && StorageConnectionState == SettingsConnectionState.Connected;
        CanRunServerMaintenance = CanSignOut;
        CanRunResave = !IsSourceMutationBlocked && !string.IsNullOrWhiteSpace(TaskStoragePath);
        CanConnectStorage = !IsSourceMutationBlocked && (IsServerMode
            ? !string.IsNullOrWhiteSpace(ServerStorageUrl) &&
              !string.IsNullOrWhiteSpace(Login) &&
              !string.IsNullOrWhiteSpace(Password)
            : !string.IsNullOrWhiteSpace(TaskStoragePath));
    }

    private void RefreshStorageStatusText(string? explicitStatus = null)
    {
        RefreshStorageSelectionState();

        if (!string.IsNullOrWhiteSpace(explicitStatus))
        {
            StorageStatusText = explicitStatus;
            return;
        }

        if (!IsServerMode)
        {
            StorageStatusText = StorageConnectionState switch
            {
                SettingsConnectionState.Connecting => _localization.Get("LocalStorageConnecting"),
                SettingsConnectionState.Error => _localization.Get("LocalStorageError"),
                SettingsConnectionState.Connected => _localization.Get("LocalStorageConnected"),
                _ => string.IsNullOrWhiteSpace(TaskStoragePath)
                    ? _localization.Get("SelectDataFolder")
                    : _localization.Get("LocalReady")
            };
            return;
        }

        StorageStatusText = StorageConnectionState switch
        {
            SettingsConnectionState.Connecting => _localization.Get("ServerConnecting"),
            SettingsConnectionState.Connected when !string.IsNullOrWhiteSpace(ConnectedServerLogin) =>
                _localization.Format("ServerConnectedAs", ConnectedServerLogin),
            SettingsConnectionState.Connected => _localization.Get("ServerConnected"),
            SettingsConnectionState.Error => _localization.Get("ServerConnectionError"),
            _ => _localization.Get("ConnectHint")
        };
    }

    private void RefreshBackupState()
    {
        if (!GitBackupEnabled)
        {
            SetBackupConnectionState(BackupStatusState.NotConfigured, _localization.Get("BackupDisabled"));
            return;
        }

        if (IsConflictResolutionMode)
        {
            SetBackupConnectionState(BackupStatusState.ConflictResolution);
            return;
        }

        if (string.IsNullOrWhiteSpace(GitRemoteUrl))
        {
            SetBackupConnectionState(BackupStatusState.NotConfigured, _localization.Get("SpecifyRepositoryUrl"));
            return;
        }

        var hasReadyTokenAuth = IsTokenAuthSelected &&
                                !string.IsNullOrWhiteSpace(GitUserName) &&
                                !string.IsNullOrWhiteSpace(GitPassword);
        var hasReadySshAuth = IsSshAuthSelected &&
                              !string.IsNullOrWhiteSpace(SelectedSshPublicKeyPath);

        if (hasReadyTokenAuth || hasReadySshAuth)
        {
            if (RemotesWithAuthType.Count > 0)
            {
                SetBackupConnectionState(BackupStatusState.Connected, _localization.Get("RepositoryConnected"));
            }
            else
            {
                SetBackupConnectionState(BackupStatusState.NotConfigured, _localization.Get("ParamsSavedConnectRepository"));
            }

            return;
        }

        SetBackupConnectionState(BackupStatusState.NotConfigured, IsTokenAuthSelected
            ? _localization.Get("EnterLoginAndToken")
            : _localization.Get("SelectSshKey"));
    }

    private void RefreshBackupStatusText(string? explicitStatus = null)
    {
        if (!string.IsNullOrWhiteSpace(explicitStatus))
        {
            BackupStatusText = explicitStatus;
            return;
        }

        BackupStatusText = BackupConnectionState switch
        {
            BackupStatusState.Connecting => _localization.Get("BackupConnecting"),
            BackupStatusState.Syncing => _localization.Get("BackupSyncing"),
            BackupStatusState.ConflictResolution => HasBackupConflictFiles
                ? _localization.Format("SyncConflictsStatus", BackupConflicts.Count)
                : _localization.Get("SyncConflictsReadyToCommit"),
            BackupStatusState.Connected => _localization.Get("BackupStatusConnected"),
            BackupStatusState.Error => _localization.Get("BackupError"),
            _ => _localization.Get("BackupNotConfigured")
        };
    }

    private void RefreshBackupAuthMode()
    {
        BackupAuthMode = ResolveBackupAuthMode();
        IsTokenAuthSelected = BackupAuthMode == BackupAuthMode.Token;
        IsSshAuthSelected = BackupAuthMode == BackupAuthMode.Ssh;
        BackupAuthModeText = IsSshAuthSelected ? "SSH" : _localization.Get("Token");
    }

    private void RefreshBackupActionAvailability()
    {
        var hasRemoteUrl = GitBackupEnabled && !string.IsNullOrWhiteSpace(GitRemoteUrl);
        var hasReadySyncTarget = GitBackupEnabled &&
                                 !string.IsNullOrWhiteSpace(GitRemoteName) &&
                                 !string.IsNullOrWhiteSpace(GitPushRefSpec);
        var hasReadyTokenAuth = IsTokenAuthSelected &&
                                !string.IsNullOrWhiteSpace(GitUserName) &&
                                !string.IsNullOrWhiteSpace(GitPassword);
        var hasReadySshAuth = IsSshAuthSelected &&
                              !string.IsNullOrWhiteSpace(SelectedSshPublicKeyPath);

        CanConnectRepository = !IsSourceMutationBlocked &&
                               !IsConflictResolutionMode &&
                               hasRemoteUrl &&
                               (hasReadyTokenAuth || hasReadySshAuth);
        CanSyncRepository = !IsSourceMutationBlocked &&
                            !IsConflictResolutionMode &&
                            hasReadySyncTarget;
        CanSwitchRemoteConnectionType = !IsSourceMutationBlocked &&
                                        !IsConflictResolutionMode &&
                                        !string.IsNullOrWhiteSpace(GitRemoteName) &&
                                        Remotes.Any(remote => string.Equals(remote, GitRemoteName, StringComparison.Ordinal));
        CanCommitConflictResolution = !IsBackupBusy &&
                                      IsConflictResolutionMode &&
                                      !HasBackupConflictFiles;
        CanResolveSelectedConflictUseCurrent = !IsBackupBusy &&
                                               IsConflictResolutionMode &&
                                               SelectedBackupConflict != null;
        CanResolveSelectedConflictUseIncoming = !IsBackupBusy &&
                                                IsConflictResolutionMode &&
                                                SelectedBackupConflict != null;
        CanResolveSelectedConflictByFields = !IsBackupBusy &&
                                             IsConflictResolutionMode &&
                                             SelectedBackupConflict?.CanResolveByFields == true;
        RefreshTaskSpaceActionAvailability();
    }

    private void RefreshTaskSpaceActionAvailability()
    {
        CanRemoveTaskSpace = !IsSourceMutationBlocked && SelectedTaskSpace != null &&
                             TaskSpaces.Count > 1 &&
                             !IsTaskSpaceRemovalBlockedByConflict(SelectedTaskSpace.SourceId);
    }

    private void SetUpdateState(ApplicationUpdateState state, string? statusText = null)
    {
        UpdateState = state;
        _updateStatusOverride = statusText;
        IsUpdateBusy = state is ApplicationUpdateState.Checking
            or ApplicationUpdateState.Downloading
            or ApplicationUpdateState.Applying;
        HasAvailableUpdate = _availableUpdate != null;
        RefreshUpdateStatusText();
        RefreshUpdateActionAvailability();
    }

    private void RefreshUpdateStatusText()
    {
        if (!string.IsNullOrWhiteSpace(_updateStatusOverride))
        {
            UpdateStatusText = _updateStatusOverride;
            return;
        }

        UpdateStatusText = UpdateState switch
        {
            ApplicationUpdateState.Idle => _localization.Get("UpdateStatusIdle"),
            ApplicationUpdateState.Checking => _localization.Get("UpdateStatusChecking"),
            ApplicationUpdateState.NoUpdates => _localization.Get("UpdateStatusNoUpdates"),
            ApplicationUpdateState.UpdateAvailable => _localization.Format(
                "UpdateStatusAvailable",
                AvailableUpdateVersion ?? _localization.Get("Unknown")),
            ApplicationUpdateState.Downloading => _localization.Format(
                "UpdateStatusDownloading",
                AvailableUpdateVersion ?? _localization.Get("Unknown")),
            ApplicationUpdateState.ReadyToApply => _localization.Format(
                "UpdateStatusReadyToApply",
                AvailableUpdateVersion ?? _localization.Get("Unknown")),
            ApplicationUpdateState.Applying => _localization.Get("UpdateStatusApplying"),
            ApplicationUpdateState.Error => _localization.Get("UpdateStatusError"),
            _ => _localization.Get("UpdateStatusUnsupported")
        };
    }

    private void RefreshUpdateActionAvailability()
    {
        var isSupported = _applicationUpdateService?.IsSupported == true;
        CanCheckForUpdates = isSupported &&
                             !IsUpdateBusy &&
                             UpdateState != ApplicationUpdateState.ReadyToApply;
        CanDownloadUpdate = isSupported &&
                            !IsUpdateBusy &&
                            UpdateState == ApplicationUpdateState.UpdateAvailable &&
                            _availableUpdate != null;
        CanApplyUpdate = isSupported &&
                         !IsUpdateBusy &&
                         UpdateState == ApplicationUpdateState.ReadyToApply &&
                         _availableUpdate != null;
    }

    private BackupAuthMode ResolveBackupAuthMode()
    {
        var remoteName = GitRemoteName;
        if (!string.IsNullOrWhiteSpace(remoteName))
        {
            var authType = _backupService?.GetRemoteAuthType(remoteName);
            if (!string.IsNullOrWhiteSpace(authType))
            {
                return ParseBackupAuthMode(authType);
            }
        }

        return ParseBackupAuthMode(GitRemoteUrl);
    }

    private static BackupAuthMode ParseBackupAuthMode(string? authSource)
    {
        if (string.IsNullOrWhiteSpace(authSource))
        {
            return BackupAuthMode.Token;
        }

        return authSource.Contains("SSH", StringComparison.OrdinalIgnoreCase) ||
               authSource.StartsWith("git@", StringComparison.OrdinalIgnoreCase) ||
               authSource.StartsWith("ssh://", StringComparison.OrdinalIgnoreCase)
            ? BackupAuthMode.Ssh
            : BackupAuthMode.Token;
    }

    private string? MatchSshPublicKeyPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        return SshPublicKeys.FirstOrDefault(existingPath =>
            string.Equals(existingPath, path, StringComparison.OrdinalIgnoreCase));
    }

    private string? GetStoredClientLogin()
    {
        return _configuration
            .GetSection(ClientSettingsSectionName)
            .GetSection(ClientLoginKey)
            .Get<string>();
    }
}
