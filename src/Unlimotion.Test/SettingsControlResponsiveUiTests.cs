using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Microsoft.Extensions.Configuration;
using Unlimotion;
using Unlimotion.ViewModel;
using Unlimotion.Views;
using WritableJsonConfiguration;

namespace Unlimotion.Test;

[NotInParallel("AvaloniaHeadless")]
[ParallelLimiter<SharedUiStateParallelLimit>]
public class SettingsControlResponsiveUiTests
{
    [Test]
    public async Task TaskSpaceSwitching_ShowsMainOverlayAndDisablesSpaceScopedSettings()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? mainWindow = null;
            Window? settingsWindow = null;

            try
            {
                var vm = fixture.MainWindowViewModelTest;
                vm.Settings.ReloadTaskSpaces(
                [
                    new TaskSourceDescriptor
                    {
                        Id = "personal",
                        DisplayName = "Personal",
                        Kind = TaskSourceKind.File,
                        Path = "personal"
                    },
                    new TaskSourceDescriptor
                    {
                        Id = "work",
                        DisplayName = "Work",
                        Kind = TaskSourceKind.File,
                        Path = "work"
                    }
                ],
                "personal");
                var mainView = new MainControl { DataContext = vm };
                var settingsView = new SettingsControl { DataContext = vm.Settings };
                mainWindow = CreateWindow(mainView, 900, 700);
                settingsWindow = CreateWindow(settingsView, 720, 800);
                mainWindow.Show();
                settingsWindow.Show();

                vm.Settings.IsTaskSpaceSwitching = true;
                Dispatcher.UIThread.RunJobs();

                var overlay = FindControlByAutomationId<Grid>(mainView, "TaskSpaceSwitchOverlay");
                var progress = FindControlByAutomationId<Control>(mainView, "TaskSpaceSwitchProgress");
                var selector = FindControlByAutomationId<ComboBox>(mainView, "TaskSpaceSelector");
                var addButton = FindControlByAutomationId<Button>(settingsView, "AddTaskSpaceButton");
                var pathInput = FindControlByAutomationId<TextBox>(settingsView, "TaskStoragePathTextBox");
                await Assert.That(overlay.IsVisible).IsTrue();
                await Assert.That(progress.GetType().Name).IsEqualTo("SeamlessLoadingIndicator");
                await Assert.That(selector.IsEffectivelyEnabled).IsFalse();
                await Assert.That(addButton.IsEffectivelyEnabled).IsFalse();
                await Assert.That(pathInput.IsEffectivelyEnabled).IsFalse();
            }
            finally
            {
                settingsWindow?.Close();
                mainWindow?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task SettingsControl_TaskSpacesSection_ShowsConfiguredSpacesAndSwitchesFromHeader()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var settings = fixture.MainWindowViewModelTest.Settings;
                settings.ReloadTaskSpaces(
                [
                    new TaskSourceDescriptor { Id = "personal", DisplayName = "Personal", Kind = TaskSourceKind.File },
                    new TaskSourceDescriptor { Id = "work", DisplayName = "Work", Kind = TaskSourceKind.File }
                ],
                "personal");
                TaskSpaceOptionViewModel? switchedTo = null;
                settings.SwitchTaskSpaceCommand = new TestParameterCommand(parameter =>
                    switchedTo = parameter as TaskSpaceOptionViewModel);

                var view = new SettingsControl { DataContext = settings };
                window = CreateWindow(view, 720, 800);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var section = FindControlByAutomationId<Control>(view, "TaskSpacesSection");
                var spaces = FindControlByAutomationId<ComboBox>(view, "TaskSpacesList");
                await Assert.That(section.IsVisible).IsTrue();
                await Assert.That(spaces.ItemCount).IsEqualTo(2);
                await Assert.That(settings.SelectedTaskSpace?.SourceId).IsEqualTo("personal");

                settings.ReloadTaskSpaces(
                [
                    new TaskSourceDescriptor { Id = "personal", DisplayName = "Personal", Kind = TaskSourceKind.File },
                    new TaskSourceDescriptor { Id = "work", DisplayName = "Work", Kind = TaskSourceKind.File },
                    new TaskSourceDescriptor { Id = "team", DisplayName = "Team", Kind = TaskSourceKind.File }
                ],
                "work");
                Dispatcher.UIThread.RunJobs();

                await Assert.That(spaces.ItemCount).IsEqualTo(3);
                await Assert.That((spaces.SelectedItem as TaskSpaceOptionViewModel)?.SourceId).IsEqualTo("work");

                settings.HeaderTaskSpace = settings.TaskSpaces.Single(space => space.SourceId == "team");
                await Assert.That(switchedTo?.SourceId).IsEqualTo("team");
            }
            finally
            {
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task SettingsControl_TaskSpacePersistenceFailure_ShowsRetryableStatus()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var settings = fixture.MainWindowViewModelTest.Settings;
                var retryRequested = false;
                settings.TaskSpaceSettingsPersistenceStatus = "Could not save task-space settings.";
                settings.IsTaskSpaceSettingsPersistenceStatusVisible = true;
                settings.IsTaskSpaceSettingsPersistenceError = true;
                settings.RetryTaskSpaceSettingsPersistenceCommand =
                    new TestParameterCommand(_ => retryRequested = true);

                var view = new SettingsControl { DataContext = settings };
                window = CreateWindow(view, 720, 800);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var status = FindControlByAutomationId<Border>(
                    view,
                    "TaskSpaceSettingsPersistenceStatus");
                var statusText = FindControlByAutomationId<TextBlock>(
                    view,
                    "TaskSpaceSettingsPersistenceStatusText");
                var retryButton = FindControlByAutomationId<Button>(
                    view,
                    "RetryTaskSpaceSettingsPersistenceButton");

                await Assert.That(status.IsVisible).IsTrue();
                await Assert.That(statusText.Text).IsEqualTo("Could not save task-space settings.");
                await Assert.That(retryButton.IsVisible).IsTrue();
                await Assert.That(retryButton.IsEffectivelyEnabled).IsTrue();

                retryButton.Command?.Execute(retryButton.CommandParameter);
                await Assert.That(retryRequested).IsTrue();
            }
            finally
            {
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task SettingsControl_TaskOutlineClipboardCheckBoxes_PersistSettings()
    {
        var session = HeadlessUnitTestSession.StartNew(typeof(App));
        try
        {
            await session.DispatchAsync(async () =>
            {
                var fixture = new MainWindowViewModelFixture();
                Window? window = null;

                try
                {
                    var settings = fixture.MainWindowViewModelTest.Settings;
                    var view = new SettingsControl
                    {
                        DataContext = settings
                    };

                    window = CreateWindow(view, 720, 800);
                    window.Show();
                    Dispatcher.UIThread.RunJobs();

                    var markdownCheckBox = FindControlByAutomationId<CheckBox>(view, "CopyTaskOutlineAsMarkdownCheckBox");
                    var descriptionCheckBox = FindControlByAutomationId<CheckBox>(view, "CopyTaskOutlineDescriptionCheckBox");

                    await Assert.That(markdownCheckBox.IsChecked).IsFalse();
                    await Assert.That(descriptionCheckBox.IsChecked).IsFalse();

                    await ClickControlAsync(window, markdownCheckBox);
                    await ClickControlAsync(window, descriptionCheckBox);

                    await Assert.That(settings.CopyTaskOutlineAsMarkdown).IsTrue();
                    await Assert.That(settings.CopyTaskOutlineDescription).IsTrue();
                }
                finally
                {
                    window?.Close();
                    await fixture.CleanTasksAsync();
                }
            }, CancellationToken.None);
        }
        finally
        {
            await session.DisposeIgnoringHeadlessTeardownNullReferenceAsync();
        }
    }

    [Test]
    public async Task SettingsControl_TaskTreeExpansionStateCheckBox_PersistsSetting()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var settings = fixture.MainWindowViewModelTest.Settings;
                var view = new SettingsControl
                {
                    DataContext = settings
                };

                window = CreateWindow(view, 720, 800);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var checkBox = FindControlByAutomationId<CheckBox>(
                    view,
                    "PersistTaskTreeExpansionStateCheckBox");

                await Assert.That(checkBox.IsChecked).IsFalse();

                await ClickControlAsync(window, checkBox);

                await Assert.That(settings.PersistTaskTreeExpansionState).IsTrue();
                var wrap = FindControlByAutomationId<CheckBox>(view, "WrapTaskTitlesCheckBox");
                await Assert.That(wrap.IsChecked).IsFalse();
                await ClickControlAsync(window, wrap);
                await Assert.That(settings.WrapTaskTitles).IsTrue();
                await ClickControlAsync(window, wrap);
                await Assert.That(settings.WrapTaskTitles).IsFalse();
                await Assert.That(checkBox.IsChecked).IsTrue();
            }
            finally
            {
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task SettingsControl_UpdateSection_ShowsVersionAndDownloadsAvailableUpdate()
    {
        var session = HeadlessUnitTestSession.StartNew(typeof(App));
        try
        {
            await session.DispatchAsync(async () =>
            {
                var fixture = new MainWindowViewModelFixture();
                Window? window = null;

                try
                {
                    var settings = fixture.MainWindowViewModelTest.Settings;
                    var updateService = new FakeApplicationUpdateService
                    {
                        CurrentVersion = "1.2.3",
                        NextUpdate = new ApplicationUpdateInfo("1.2.4")
                    };
                    settings.ConfigureUpdateService(updateService);
                    settings.CheckForUpdatesCommand = new TestAsyncCommand(() => settings.CheckForUpdatesAsync());
                    settings.DownloadUpdateCommand = new TestAsyncCommand(() => settings.DownloadUpdateAsync());
                    settings.ApplyUpdateCommand = new TestAsyncCommand(settings.ApplyUpdateAsync);

                    var view = new SettingsControl
                    {
                        DataContext = settings
                    };

                    window = CreateWindow(view, 720, 800);
                    window.Show();
                    Dispatcher.UIThread.RunJobs();

                    var currentVersionText = FindControlByAutomationId<TextBlock>(view, "CurrentApplicationVersionText");
                    var availableVersionText = FindControlByAutomationId<TextBlock>(view, "AvailableUpdateVersionText");
                    var checkButton = FindControlByAutomationId<Button>(view, "CheckForUpdatesButton");
                    var downloadButton = FindControlByAutomationId<Button>(view, "DownloadUpdateButton");
                    var applyButton = FindControlByAutomationId<Button>(view, "ApplyUpdateButton");

                    await Assert.That(currentVersionText.Text).IsEqualTo("1.2.3");
                    await Assert.That(checkButton.IsEnabled).IsTrue();
                    await Assert.That(downloadButton.IsEnabled).IsFalse();

                    await ClickControlAsync(window, checkButton);
                    await WaitForConditionAsync(
                        () => settings.UpdateState == ApplicationUpdateState.UpdateAvailable,
                        "Settings update section did not show an available update.");

                    await Assert.That(availableVersionText.Text).IsEqualTo("1.2.4");
                    await Assert.That(downloadButton.IsEnabled).IsTrue();

                    await ClickControlAsync(window, downloadButton);
                    await WaitForConditionAsync(
                        () => settings.UpdateState == ApplicationUpdateState.ReadyToApply,
                        "Settings update section did not switch to ready-to-apply after download.");

                    await Assert.That(updateService.DownloadCalls).IsEqualTo(1);
                    await Assert.That(applyButton.IsEnabled).IsTrue();

                    const string permissionStatus = "Grant install permission, then tap Install update again.";
                    updateService.ApplyException = new ApplicationUpdateUserActionRequiredException(permissionStatus);

                    await ClickControlAsync(window, applyButton);
                    await WaitForConditionAsync(
                        () => settings.UpdateState == ApplicationUpdateState.ReadyToApply &&
                              settings.UpdateStatusText == permissionStatus,
                        "Settings update section did not remain ready after Android install permission redirect.");

                    var statusText = FindControlByAutomationId<TextBlock>(view, "UpdateStatusText");
                    await Assert.That(updateService.ApplyCalls).IsEqualTo(1);
                    await Assert.That(statusText.Text).IsEqualTo(permissionStatus);
                    await Assert.That(applyButton.IsEnabled).IsTrue();
                }
                finally
                {
                    window?.Close();
                    await fixture.CleanTasksAsync();
                }
            }, CancellationToken.None);
        }
        finally
        {
            await session.DisposeIgnoringHeadlessTeardownNullReferenceAsync();
        }
    }

    [Test]
    public async Task SettingsControl_UpdateSection_DisablesActions_WhenUpdateServiceIsUnavailable()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var settings = fixture.MainWindowViewModelTest.Settings;
                settings.ConfigureUpdateService(null);
                var view = new SettingsControl
                {
                    DataContext = settings
                };

                window = CreateWindow(view, 720, 800);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var statusText = FindControlByAutomationId<TextBlock>(view, "UpdateStatusText");
                var checkButton = FindControlByAutomationId<Button>(view, "CheckForUpdatesButton");
                var downloadButton = FindControlByAutomationId<Button>(view, "DownloadUpdateButton");
                var applyButton = FindControlByAutomationId<Button>(view, "ApplyUpdateButton");

                await Assert.That(settings.UpdateState).IsEqualTo(ApplicationUpdateState.Unsupported);
                await Assert.That(statusText.Text).IsEqualTo(settings.UpdateStatusText);
                await Assert.That(checkButton.IsEnabled).IsFalse();
                await Assert.That(downloadButton.IsEnabled).IsFalse();
                await Assert.That(applyButton.IsEnabled).IsFalse();
            }
            finally
            {
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task SettingsControl_UpdateAutoCheckSettings_UpdateViewModelFromControls()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var settings = fixture.MainWindowViewModelTest.Settings;
                var view = new SettingsControl
                {
                    DataContext = settings
                };

                window = CreateWindow(view, 720, 1000);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var autoCheckBox = FindControlByAutomationId<CheckBox>(view, "UpdateAutoCheckEnabledCheckBox");
                var intervalInput = FindControlByAutomationId<NumericUpDown>(view, "UpdateCheckIntervalValueInput");
                var unitComboBox = FindControlByAutomationId<ComboBox>(view, "UpdateCheckIntervalUnitComboBox");

                await Assert.That(autoCheckBox.IsChecked).IsTrue();
                await Assert.That(settings.UpdateCheckIntervalValue).IsEqualTo(1);
                await Assert.That(unitComboBox.SelectedIndex).IsEqualTo(1);

                await ClickControlAsync(window, autoCheckBox);

                await Assert.That(settings.UpdateAutoCheckEnabled).IsFalse();
                await Assert.That(settings.CanEditUpdateCheckInterval).IsFalse();

                await ClickControlAsync(window, autoCheckBox);

                intervalInput.Value = 3;
                unitComboBox.SelectedIndex = 2;
                Dispatcher.UIThread.RunJobs();

                await Assert.That(settings.UpdateAutoCheckEnabled).IsTrue();
                await Assert.That(settings.UpdateCheckIntervalValue).IsEqualTo(3);
                await Assert.That(settings.UpdateCheckIntervalUnit)
                    .IsEqualTo(ApplicationUpdateCheckIntervalUnit.Minutes);
                await Assert.That(settings.UpdateCheckInterval).IsEqualTo(TimeSpan.FromMinutes(3));
            }
            finally
            {
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task SettingsControl_NarrowViewport_DoesNotOverflowHorizontally()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var settings = fixture.MainWindowViewModelTest.Settings;
                settings.StorageModeIndex = 1;
                settings.ServerStorageUrl = "https://server.example.com";
                settings.Login = "user@example.com";
                settings.Password = "super-secret-password";
                settings.GitBackupEnabled = true;
                settings.GitRemoteUrl = "git@github.com:unlimotion/unlimotion-backup.git";
                settings.ShowAdvancedBackupSettings = true;
                settings.ShowServiceActions = true;
                settings.GitCommitterName = "Unlimotion Backup Bot";
                settings.GitCommitterEmail = "backup@example.com";

                var view = new SettingsControl
                {
                    DataContext = settings
                };

                window = CreateWindow(view, 360, 800);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var overflowingControls = view.GetVisualDescendants()
                    .OfType<Control>()
                    .Where(IsVisibleAndArranged)
                    .Where(control => !IsTemplatePartInsideInputControl(control))
                    .Select(control => new
                    {
                        Control = control,
                        RightEdge = GetRightEdge(view, control)
                    })
                    .Where(item => item.RightEdge > view.Bounds.Width + 1)
                    .Select(item => $"{item.Control.GetType().Name}:{item.Control.Name} right={item.RightEdge:F1} width={item.Control.Bounds.Width:F1}")
                    .ToList();

                if (overflowingControls.Count > 0)
                {
                    throw new InvalidOperationException(
                        "Visible settings controls overflow the narrow viewport: " +
                        string.Join("; ", overflowingControls));
                }

                var narrowInputs = view.GetVisualDescendants()
                    .OfType<InputElement>()
                    .Where(control => control is TextBox or ComboBox or NumericUpDown)
                    .Cast<Control>()
                    .Where(IsVisibleAndArranged)
                    .ToList();
                var tooNarrowInputs = narrowInputs
                    .Where(control => control.Bounds.Width < 140)
                    .Select(DescribeInput)
                    .ToList();

                await Assert.That(narrowInputs.Count).IsGreaterThan(0);
                if (tooNarrowInputs.Count > 0)
                {
                    throw new InvalidOperationException(
                        "Visible settings inputs are too narrow: " +
                        string.Join("; ", tooNarrowInputs));
                }
            }
            finally
            {
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task SettingsControl_BrowseTaskStoragePath_UpdatesPathFromFolderPicker()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            var previousPlatformPicker = Dialogs.PlatformOpenFolderDialogAsync;
            Window? window = null;

            try
            {
                var settings = fixture.MainWindowViewModelTest.Settings;
                var initialPath = Path.Combine(fixture.DefaultTasksFolderPath, "Current");
                var selectedPath = Path.Combine(fixture.DefaultTasksFolderPath, "Selected");
                string? capturedDirectory = null;
                settings.TaskStoragePath = initialPath;
                Dialogs.PlatformOpenFolderDialogAsync = (_, directory) =>
                {
                    capturedDirectory = directory;
                    return Task.FromResult<string?>(selectedPath);
                };
                var browseCommandStub = new TestAsyncCommand(async () =>
                {
                    var path = await new Dialogs().ShowOpenFolderDialogAsync("Data folder", settings.TaskStoragePath);
                    if (!string.IsNullOrWhiteSpace(path))
                    {
                        settings.TaskStoragePath = path;
                    }
                });
                settings.BrowseTaskStoragePathCommand = browseCommandStub;

                var view = new SettingsControl
                {
                    DataContext = settings
                };

                window = CreateWindow(view, 720, 1000);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var pathInput = FindControlByAutomationId<TextBox>(view, "TaskStoragePathTextBox");
                var browseButton = FindControlByAutomationId<Button>(view, "BrowseTaskStoragePathButton");
                var browseCommand = browseButton.Command ??
                                    throw new InvalidOperationException("Browse button command is not bound.");

                await Assert.That(pathInput.Text).IsEqualTo(initialPath);
                await Assert.That(browseCommand.CanExecute(null)).IsTrue();

                browseCommand.Execute(null);
                if (browseCommandStub.LastExecution != null)
                {
                    await browseCommandStub.LastExecution;
                }

                Dispatcher.UIThread.RunJobs();

                await TestHelpers.WaitUntilAsync(
                    () => settings.TaskStoragePath == selectedPath,
                    TimeSpan.FromSeconds(2));
                await Assert.That(capturedDirectory).IsEqualTo(initialPath);
                await Assert.That(settings.TaskStoragePath).IsEqualTo(selectedPath);
                await Assert.That(pathInput.Text).IsEqualTo(selectedPath);
            }
            finally
            {
                Dialogs.PlatformOpenFolderDialogAsync = previousPlatformPicker;
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task SettingsControl_LocalStorageConnect_UsesEditedTaskStoragePath()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var settings = fixture.MainWindowViewModelTest.Settings;
                var initialPath = Path.Combine(fixture.DefaultTasksFolderPath, "Current");
                var selectedPath = Path.Combine(fixture.DefaultTasksFolderPath, "Selected");
                string? connectedPath = null;
                settings.TaskStoragePath = initialPath;
                settings.ConnectCommand = new TestParameterCommand(_ => connectedPath = settings.TaskStoragePath);

                var view = new SettingsControl
                {
                    DataContext = settings
                };

                window = CreateWindow(view, 720, 800);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var pathInput = FindControlByAutomationId<TextBox>(view, "TaskStoragePathTextBox");
                var connectButton = FindControlByAutomationId<Button>(view, "ConnectLocalStorageButton");

                pathInput.Text = selectedPath;
                Dispatcher.UIThread.RunJobs();

                await WaitForConditionAsync(
                    () => settings.TaskStoragePath == selectedPath,
                    "Task storage path input did not update the SettingsViewModel.");
                await Assert.That(connectButton.IsEnabled).IsTrue();

                connectButton.Command?.Execute(connectButton.CommandParameter);

                await Assert.That(connectedPath).IsEqualTo(selectedPath);
            }
            finally
            {
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task SettingsControl_SyncConflictResolutionMode_ShowsOpenResolverAction()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var configPath = Path.Combine(Environment.CurrentDirectory, $"SyncConflictSettings_{Guid.NewGuid():N}.json");
            File.WriteAllText(configPath, "{}");
            IDisposable? configurationDisposable = null;
            Window? window = null;

            try
            {
                var configuration = WritableJsonConfigurationFabric.Create(configPath, reloadOnChange: false);
                configurationDisposable = configuration as IDisposable;
                configuration.GetSection("Git").GetSection(nameof(GitSettings.BackupEnabled)).Set(true);
                configuration.GetSection("Git").GetSection(nameof(GitSettings.RemoteUrl)).Set("https://example.com/repo.git");

                var backupService = new FakeRemoteBackupService
                {
                    ConflictStatus = new BackupConflictStatus(
                        true,
                        new List<BackupConflictFile>
                        {
                            new(
                                "Tasks/conflicted-task.json",
                                true,
                                true,
                                new List<BackupConflictField>
                                {
                                    new(
                                        "Title",
                                        "Title",
                                        "Current title",
                                        "Incoming title",
                                        "Current title\nIncoming title",
                                        true,
                                        BackupConflictFieldSource.UseCurrent,
                                        BackupConflictFieldChangeKind.BothDifferent)
                                }),
                            new("Tasks/deleted-task.json", true, false)
                        })
                };
                var settings = new SettingsViewModel(configuration, backupService);
                var resolverOpened = false;
                settings.OpenConflictResolutionWindowCommand = new TestParameterCommand(_ => resolverOpened = true);
                settings.RefreshBackupConflictsCommand = new TestParameterCommand(_ => settings.ReloadGitMetadata());

                var view = new SettingsControl
                {
                    DataContext = settings
                };

                window = CreateWindow(view, 720, 800);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var panel = FindControlByAutomationId<Border>(view, "SyncConflictResolutionPanel");
                var openResolverButton = FindControlByAutomationId<Button>(view, "OpenConflictResolutionWindowButton");
                var syncButton = FindControlByAutomationId<Button>(view, "SyncNowButton");

                await Assert.That(panel.IsVisible).IsTrue();
                await Assert.That(syncButton.IsEnabled).IsFalse();
                await Assert.That(openResolverButton.IsEnabled).IsTrue();

                openResolverButton.Command?.Execute(openResolverButton.CommandParameter);

                await Assert.That(resolverOpened).IsTrue();
            }
            finally
            {
                window?.Close();
                configurationDisposable?.Dispose();
                if (File.Exists(configPath))
                {
                    File.Delete(configPath);
                }
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task SettingsControl_ConflictResolutionMode_DisablesActiveTaskSpaceRemovalOnly()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var configPath = Path.Combine(
                Environment.CurrentDirectory,
                $"TaskSpaceConflictSettings_{Guid.NewGuid():N}.json");
            File.WriteAllText(configPath, "{}");
            IDisposable? configurationDisposable = null;
            Window? window = null;

            try
            {
                var configuration = WritableJsonConfigurationFabric.Create(configPath, reloadOnChange: false);
                configurationDisposable = configuration as IDisposable;
                var backupService = new FakeRemoteBackupService
                {
                    ConflictStatus = new BackupConflictStatus(true, new List<BackupConflictFile>())
                };
                var settings = new SettingsViewModel(configuration, backupService);
                settings.RemoveTaskSpaceCommand = new TestParameterCommand(_ => { });
                settings.ReloadTaskSpaces(
                [
                    new TaskSourceDescriptor
                    {
                        Id = "personal",
                        DisplayName = "Personal",
                        Kind = TaskSourceKind.File
                    },
                    new TaskSourceDescriptor
                    {
                        Id = "work",
                        DisplayName = "Work",
                        Kind = TaskSourceKind.File
                    }
                ],
                "personal");

                var view = new SettingsControl { DataContext = settings };
                window = CreateWindow(view, 720, 800);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var removeButton = FindControlByAutomationId<Button>(view, "RemoveTaskSpaceButton");
                await Assert.That(removeButton.IsEffectivelyEnabled).IsFalse();

                settings.SelectedTaskSpace = settings.TaskSpaces.Single(space => space.SourceId == "work");
                Dispatcher.UIThread.RunJobs();

                await Assert.That(removeButton.IsEffectivelyEnabled).IsTrue();
            }
            finally
            {
                window?.Close();
                configurationDisposable?.Dispose();
                if (File.Exists(configPath))
                {
                    File.Delete(configPath);
                }
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task ConflictResolutionControl_ShowsFieldDecisionsAndDeleteSideAction()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var configPath = Path.Combine(Environment.CurrentDirectory, $"ConflictResolver_{Guid.NewGuid():N}.json");
            File.WriteAllText(configPath, "{}");
            IDisposable? configurationDisposable = null;
            Window? window = null;

            try
            {
                var configuration = WritableJsonConfigurationFabric.Create(configPath, reloadOnChange: false);
                configurationDisposable = configuration as IDisposable;
                var backupService = new FakeRemoteBackupService
                {
                    ConflictStatus = CreateDemoConflictStatus()
                };
                var settings = new SettingsViewModel(configuration, backupService);
                BackupConflictFile? incomingResolvedConflict = null;
                List<BackupConflictFieldSelection>? appliedFieldSelections = null;
                settings.ResolveConflictUseIncomingCommand = new TestParameterCommand(parameter =>
                    incomingResolvedConflict = (BackupConflictFile?)parameter ?? settings.SelectedBackupConflict);
                settings.ResolveConflictUseFieldSelectionCommand = new TestParameterCommand(_ =>
                    appliedFieldSelections = settings.GetSelectedBackupConflictFieldSelections().ToList());
                settings.RefreshBackupConflictsCommand = new TestParameterCommand(_ => settings.ReloadGitMetadata());
                settings.CommitConflictResolutionCommand = new TestParameterCommand(_ => { });

                var view = new ConflictResolutionControl
                {
                    DataContext = settings
                };

                window = CreateWindow(view, 920, 720);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var conflictList = FindControlByAutomationId<ListBox>(view, "ConflictResolutionFileList");
                var fieldPanel = FindControlByAutomationId<StackPanel>(view, "ConflictResolutionFieldPanel");
                var realConflictBadge = FindControlsByAutomationId<TextBlock>(view, "ConflictResolutionRealConflictBadge")
                    .Single(IsVisibleAndArranged);
                var mergeFieldRadio = FindControlsByAutomationId<RadioButton>(view, "ConflictResolutionMergeRadioButton")
                    .Single(IsVisibleAndArranged);
                var selectedValue = FindControlsByAutomationId<TextBlock>(view, "ConflictResolutionSelectedValueTextBlock")
                    .Single(IsVisibleAndArranged);
                var compactValue = FindControlByAutomationId<TextBlock>(view, "ConflictResolutionCompactValueTextBlock");
                var useIncomingButton = FindControlByAutomationId<Button>(view, "ConflictResolutionUseIncomingButton");
                var applyFieldsButton = FindControlByAutomationId<Button>(view, "ConflictResolutionApplyFieldsButton");
                var commitButton = FindControlByAutomationId<Button>(view, "ConflictResolutionCommitButton");

                await Assert.That(conflictList.ItemCount).IsEqualTo(2);
                await Assert.That(fieldPanel.IsVisible).IsTrue();
                await Assert.That(realConflictBadge.IsVisible).IsTrue();
                await Assert.That(view.GetVisualDescendants().OfType<TextBlock>().Any(text => text.Text == "Base title")).IsTrue();
                await Assert.That(compactValue.Text).IsEqualTo("task-main");
                await Assert.That(FindControlsByAutomationId<RadioButton>(view, "ConflictResolutionMergeRadioButton")
                    .Count(IsVisibleAndArranged)).IsEqualTo(1);
                await Assert.That(FindControlsByAutomationId<TextBox>(view, "ConflictResolutionEditedMergeTextBox")
                    .Count(IsVisibleAndArranged)).IsEqualTo(0);
                await Assert.That(selectedValue.Text).IsEqualTo("Current title");
                await Assert.That(applyFieldsButton.IsEnabled).IsTrue();
                await Assert.That(commitButton.IsEnabled).IsFalse();
                await Assert.That(commitButton.Classes.Contains("PrimaryConflictAction")).IsTrue();

                mergeFieldRadio.IsChecked = true;
                Dispatcher.UIThread.RunJobs();

                await Assert.That(selectedValue.IsVisible).IsFalse();
                var editedMergeTextBox = FindControlsByAutomationId<TextBox>(view, "ConflictResolutionEditedMergeTextBox")
                    .Single(IsVisibleAndArranged);
                await Assert.That(editedMergeTextBox.Text).IsEqualTo("Current title\nIncoming title");
                editedMergeTextBox.Text = "Edited merged title";
                Dispatcher.UIThread.RunJobs();

                await Assert.That(editedMergeTextBox.Text).IsEqualTo("Edited merged title");

                applyFieldsButton.Command?.Execute(applyFieldsButton.CommandParameter);

                var titleSelection = appliedFieldSelections?.Single(selection => selection.FieldPath == "Title");
                await Assert.That(titleSelection?.Source).IsEqualTo(BackupConflictFieldSource.Merge);
                await Assert.That(titleSelection?.CustomValue).IsEqualTo("Edited merged title");

                conflictList.SelectedIndex = 1;
                Dispatcher.UIThread.RunJobs();

                await Assert.That(settings.SelectedBackupConflict?.Path).IsEqualTo("Tasks/deleted-task.json");
                await Assert.That(settings.SelectedBackupConflict?.HasIncomingVersion).IsFalse();
                await Assert.That(useIncomingButton.IsEnabled).IsTrue();

                useIncomingButton.Command?.Execute(useIncomingButton.CommandParameter);

                await Assert.That(incomingResolvedConflict?.Path).IsEqualTo("Tasks/deleted-task.json");
            }
            finally
            {
                window?.Close();
                configurationDisposable?.Dispose();
                if (File.Exists(configPath))
                {
                    File.Delete(configPath);
                }
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task ConflictResolutionControl_Phone_SwitchesFilesAndKeepsDraftAcrossResize()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var configPath = Path.Combine(Environment.CurrentDirectory, $"ConflictResolverPhone_{Guid.NewGuid():N}.json");
            File.WriteAllText(configPath, "{}");
            IDisposable? configurationDisposable = null;
            Window? window = null;

            try
            {
                var configuration = WritableJsonConfigurationFabric.Create(configPath, reloadOnChange: false);
                configurationDisposable = configuration as IDisposable;
                var settings = new SettingsViewModel(
                    configuration,
                    new FakeRemoteBackupService { ConflictStatus = CreateDemoConflictStatus() });
                var view = new ConflictResolutionControl
                {
                    DataContext = settings
                };

                window = CreateWindow(view, 390, 760);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var filePane = FindControlByAutomationId<Border>(view, "ConflictResolutionFilePane");
                var detailsPane = FindControlByAutomationId<Border>(view, "ConflictResolutionDetailPanel");

                var chooser = FindControlByAutomationId<Button>(view, "ConflictResolutionChooseFile");
                var list = FindControlByAutomationId<ListBox>(view, "ConflictResolutionFileList");
                await Assert.That(filePane.IsVisible).IsFalse();
                await Assert.That(detailsPane.IsVisible).IsTrue();
                settings.SelectedBackupConflictFields[1].IsMergeSelected = true;
                settings.SelectedBackupConflictFields[1].EditedMergedValue = "Draft before resizing";
                await ClickControlAsync(window, chooser);
                await Assert.That(filePane.IsVisible).IsTrue();
                await Assert.That(detailsPane.IsVisible).IsFalse();
                await ClickControlAsync(window, (ListBoxItem)list.ContainerFromIndex(1)!);
                await Assert.That(detailsPane.IsVisible).IsTrue();
                await Assert.That(settings.SelectedBackupConflict?.Path).IsEqualTo("Tasks/deleted-task.json");
                await ClickControlAsync(window, chooser);
                await ClickControlAsync(window, (ListBoxItem)list.ContainerFromIndex(0)!);
                await Assert.That(settings.SelectedBackupConflictFields[1].EditedMergedValue)
                    .IsEqualTo("Draft before resizing");

                window.Width = 900;
                Dispatcher.UIThread.RunJobs();
                await Assert.That(Grid.GetColumn(detailsPane)).IsEqualTo(1);
                await Assert.That(filePane.IsVisible && detailsPane.IsVisible).IsTrue();
                window.Width = 360;
                Dispatcher.UIThread.RunJobs();
                await Assert.That(filePane.IsVisible).IsFalse();
                await Assert.That(settings.SelectedBackupConflictFields[1].IsMergeSelected).IsTrue();
                await Assert.That(settings.SelectedBackupConflictFields[1].EditedMergedValue)
                    .IsEqualTo("Draft before resizing");
                settings.ReloadBackupConflictStatus();
                Dispatcher.UIThread.RunJobs();
                await Assert.That(settings.SelectedBackupConflictFields[1].IsMergeSelected).IsFalse();
            }
            finally
            {
                window?.Close();
                configurationDisposable?.Dispose();
                if (File.Exists(configPath))
                {
                    File.Delete(configPath);
                }
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task ConflictResolutionControl_PhoneWidth_WithManyConflicts_KeepsDetailsAndActionsVisible()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var configPath = Path.Combine(Environment.CurrentDirectory, $"ConflictResolverMany_{Guid.NewGuid():N}.json");
            File.WriteAllText(configPath, "{}");
            IDisposable? configurationDisposable = null;
            Window? window = null;

            try
            {
                var configuration = WritableJsonConfigurationFabric.Create(configPath, reloadOnChange: false);
                configurationDisposable = configuration as IDisposable;
                var settings = new SettingsViewModel(
                    configuration,
                    new FakeRemoteBackupService { ConflictStatus = CreateManyConflictStatus(24) });
                var view = new ConflictResolutionControl
                {
                    DataContext = settings
                };

                window = CreateWindow(view, 390, 760);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var filePane = FindControlByAutomationId<Border>(view, "ConflictResolutionFilePane");
                var conflictList = FindControlByAutomationId<ListBox>(view, "ConflictResolutionFileList");
                var detailsPane = FindControlByAutomationId<Border>(view, "ConflictResolutionDetailPanel");
                var chooser = FindControlByAutomationId<Button>(view, "ConflictResolutionChooseFile");
                var apply = FindControlByAutomationId<Button>(view, "ConflictResolutionApplyFieldsButton");
                var scroll = view.FindControl<ScrollViewer>("ComparisonScroll")!;
                await Assert.That(conflictList.ItemCount).IsEqualTo(24);
                await Assert.That(filePane.IsVisible).IsFalse();
                await Assert.That(scroll.Bounds.Height).IsGreaterThan(view.Bounds.Height * 0.55);
                await Assert.That(GetBoundsRelativeTo(view, apply).Bottom).IsLessThanOrEqualTo(view.Bounds.Height + 1);
                await ClickControlAsync(window, chooser);
                await Assert.That(detailsPane.IsVisible).IsFalse();
                await Assert.That(conflictList.Bounds.Height).IsGreaterThan(view.Bounds.Height * 0.65);
                await ClickControlAsync(window, (ListBoxItem)conflictList.ContainerFromIndex(0)!);
                await Assert.That(detailsPane.IsVisible).IsTrue();
                await ClickControlAsync(window, chooser);
                settings.MarkConflictResolutionPendingCommit();
                Dispatcher.UIThread.RunJobs();
                await Assert.That(filePane.IsVisible).IsFalse();
                await Assert.That(detailsPane.IsVisible).IsTrue();
                await Assert.That(chooser.IsVisible).IsFalse();
            }
            finally
            {
                window?.Close();
                configurationDisposable?.Dispose();
                if (File.Exists(configPath))
                {
                    File.Delete(configPath);
                }
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task ConflictResolutionControl_PhoneWidth_WhenAllConflictsResolved_HidesFilePane()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var configPath = Path.Combine(Environment.CurrentDirectory, $"ConflictResolverResolved_{Guid.NewGuid():N}.json");
            File.WriteAllText(configPath, "{}");
            IDisposable? configurationDisposable = null;
            Window? window = null;

            try
            {
                var configuration = WritableJsonConfigurationFabric.Create(configPath, reloadOnChange: false);
                configurationDisposable = configuration as IDisposable;
                var settings = new SettingsViewModel(
                    configuration,
                    new FakeRemoteBackupService
                    {
                        ConflictStatus = new BackupConflictStatus(true, new List<BackupConflictFile>())
                    });
                settings.CommitConflictResolutionCommand = new TestParameterCommand(_ => { });
                var view = new ConflictResolutionControl
                {
                    DataContext = settings
                };

                window = CreateWindow(view, 390, 760);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var filePane = FindControlByAutomationId<Border>(view, "ConflictResolutionFilePane");
                var resolverGrid = view.FindControl<Grid>("ResolverGrid")!;
                var detailsPane = FindControlByAutomationId<Border>(view, "ConflictResolutionDetailPanel");
                var commitButton = FindControlByAutomationId<Button>(view, "ConflictResolutionCommitButton");

                var detailsPaneBounds = GetBoundsRelativeTo(view, detailsPane);
                var commitButtonBounds = GetBoundsRelativeTo(view, commitButton);

                await Assert.That(settings.IsConflictResolutionMode).IsTrue();
                await Assert.That(settings.HasBackupConflictFiles).IsFalse();
                await Assert.That(filePane.IsVisible).IsFalse();
                await Assert.That(resolverGrid.RowDefinitions.Count).IsEqualTo(1);
                await Assert.That(resolverGrid.ColumnDefinitions.Count).IsEqualTo(1);
                await Assert.That(Grid.GetColumn(detailsPane)).IsEqualTo(0);
                await Assert.That(Grid.GetRow(detailsPane)).IsEqualTo(0);
                await Assert.That(commitButton.IsEnabled).IsTrue();
                await Assert.That(detailsPaneBounds.Height).IsGreaterThan(view.Bounds.Height * 0.65);
                await Assert.That(detailsPaneBounds.Bottom).IsLessThanOrEqualTo(view.Bounds.Height + 1);
                await Assert.That(commitButtonBounds.Bottom).IsLessThanOrEqualTo(view.Bounds.Height + 1);
            }
            finally
            {
                window?.Close();
                configurationDisposable?.Dispose();
                if (File.Exists(configPath))
                {
                    File.Delete(configPath);
                }
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task ConflictResolutionControl_RenderedNavigation()
    {
        if (await ImportanceRenderedProcess.RunIfNeededAsync(
                nameof(ConflictResolutionControl_RenderedNavigation),
                nameof(SettingsControlResponsiveUiTests))) return;

        const string language = "ru";
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(ImportanceRenderedAppBuilder));
        await session.DispatchAsync(async () =>
        {
            var previousLocalization = Unlimotion.ViewModel.Localization.LocalizationService.Current;
            var previousTheme = Application.Current!.RequestedThemeVariant;
            var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
            var previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
            var previousDefaultCulture = System.Globalization.CultureInfo.DefaultThreadCurrentCulture;
            var previousDefaultUiCulture = System.Globalization.CultureInfo.DefaultThreadCurrentUICulture;
            Window? window = null;
            try
            {
                Unlimotion.ViewModel.Localization.LocalizationService.Current =
                    new Unlimotion.ViewModel.Localization.LocalizationService();
                Unlimotion.ViewModel.Localization.Localization.SetLanguage(language);
                foreach (var key in Unlimotion.ViewModel.Localization.LocalizationService.Current
                    .GetResourceKeys(System.Globalization.CultureInfo.InvariantCulture))
                    Application.Current!.Resources[key] = Unlimotion.ViewModel.Localization.LocalizationService.Current.Get(key);
                Application.Current.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Light;
                var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
                var settings = new SettingsViewModel(config,
                    new FakeRemoteBackupService { ConflictStatus = CreateManyConflictStatus(24) });
                settings.SetBackupConnectionState(BackupStatusState.ConflictResolution);
                settings.ResolveConflictUseFieldSelectionCommand = new TestParameterCommand(_ => { });
                settings.RefreshBackupConflictsCommand = new TestParameterCommand(_ => { });
                var view = new ConflictResolutionControl { DataContext = settings };
                window = CreateWindow(view, 360, 760);
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var chooser = FindControlByAutomationId<Button>(view, "ConflictResolutionChooseFile");
                var list = FindControlByAutomationId<ListBox>(view, "ConflictResolutionFileList");
                var scroll = view.FindControl<ScrollViewer>("ComparisonScroll")!;
                var apply = FindControlByAutomationId<Button>(view, "ConflictResolutionApplyFieldsButton");
                void SaveFrame(string name)
                {
                    var path = Path.GetFullPath(Path.Combine("artifacts", "git-conflicts", name + ".png"));
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    using var frame = window.CaptureRenderedFrame()
                        ?? throw new InvalidOperationException("No conflict comparison frame.");
                    frame.Save(path);
                }

                SaveFrame("phone");
                await Assert.That(chooser.Bounds.Height).IsGreaterThanOrEqualTo(40);
                await Assert.That(GetBoundsRelativeTo(view, apply).Right).IsLessThanOrEqualTo(view.Bounds.Width + 1);
                var useIncoming = FindControlByAutomationId<Button>(view, "ConflictResolutionUseIncomingButton");
                useIncoming.BringIntoView();
                Dispatcher.UIThread.RunJobs();
                await Assert.That(GetBoundsRelativeTo(view, useIncoming).Bottom)
                    .IsLessThanOrEqualTo(GetBoundsRelativeTo(view, scroll).Bottom + 1);
                scroll.Offset = default;
                Dispatcher.UIThread.RunJobs();
                await Assert.That(scroll.Bounds.Height).IsGreaterThan(400);
                await ClickControlAsync(window, chooser);
                SaveFrame("files");
                await Assert.That(list.IsEffectivelyVisible).IsTrue();
                list.SelectedIndex = 1;
                list.Focus();
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
                window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
                Dispatcher.UIThread.RunJobs();
                await Assert.That(scroll.IsEffectivelyVisible).IsTrue();
                await Assert.That(settings.SelectedBackupConflict).IsEqualTo(settings.BackupConflicts[1]);
                window.Width = 680;
                window.Height = 360;
                Dispatcher.UIThread.RunJobs();
                SaveFrame("landscape");
                await Assert.That(scroll.Bounds.Height).IsGreaterThan(100);
                await Assert.That(GetBoundsRelativeTo(view, apply).Bottom).IsLessThanOrEqualTo(view.Bounds.Height + 1);
                Application.Current.RequestedThemeVariant = Avalonia.Styling.ThemeVariant.Dark;
                window.Width = 920;
                window.Height = 720;
                Dispatcher.UIThread.RunJobs();
                SaveFrame("wide");
                await Assert.That(list.IsEffectivelyVisible && scroll.IsEffectivelyVisible).IsTrue();
                await Assert.That(settings.SelectedBackupConflict).IsEqualTo(settings.BackupConflicts[1]);
            }
            finally
            {
                if (window != null) { window.Content = null; window.Close(); }
                Unlimotion.ViewModel.Localization.LocalizationService.Current = previousLocalization;
                foreach (var key in previousLocalization.GetResourceKeys(System.Globalization.CultureInfo.InvariantCulture))
                    Application.Current!.Resources[key] = previousLocalization.Get(key);
                Application.Current!.RequestedThemeVariant = previousTheme;
                System.Globalization.CultureInfo.CurrentCulture = previousCulture;
                System.Globalization.CultureInfo.CurrentUICulture = previousUiCulture;
                System.Globalization.CultureInfo.DefaultThreadCurrentCulture = previousDefaultCulture;
                System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = previousDefaultUiCulture;
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task SettingsControl_ResetSshDirectory_ClickKeyboardGuardAndRenderedState()
    {
        if (await ImportanceRenderedProcess.RunIfNeededAsync(
                nameof(SettingsControl_ResetSshDirectory_ClickKeyboardGuardAndRenderedState),
                nameof(SettingsControlResponsiveUiTests))) return;
        var errors = new List<Exception>();
        foreach (var width in new[] { 360, 720 })
        foreach (var language in new[] { "ru", "en" })
        foreach (var dark in new[] { true, false })
        {
            try { await VerifySshResetRenderedStateAsync(width, language, dark); }
            catch (Exception error)
            {
                errors.Add(new InvalidOperationException($"SSH reset {width}/{language}/dark={dark}: {error.Message}", error));
            }
        }
        if (errors.Count != 0) throw new AggregateException("SSH reset rendered matrix failed", errors);
    }

    private static async Task VerifySshResetRenderedStateAsync(int width, string language, bool dark)
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(ImportanceRenderedAppBuilder));
        await session.DispatchAsync(async () =>
        {
            var previousLocalization = Unlimotion.ViewModel.Localization.LocalizationService.Current;
            var previousTheme = Application.Current!.RequestedThemeVariant;
            var previousCulture = System.Globalization.CultureInfo.CurrentCulture;
            var previousUiCulture = System.Globalization.CultureInfo.CurrentUICulture;
            var previousDefaultCulture = System.Globalization.CultureInfo.DefaultThreadCurrentCulture;
            var previousDefaultUiCulture = System.Globalization.CultureInfo.DefaultThreadCurrentUICulture;
            Window? window = null;
            try
            {
                Unlimotion.ViewModel.Localization.LocalizationService.Current =
                    new Unlimotion.ViewModel.Localization.LocalizationService();
                Unlimotion.ViewModel.Localization.Localization.SetLanguage(language);
                foreach (var key in Unlimotion.ViewModel.Localization.LocalizationService.Current
                    .GetResourceKeys(System.Globalization.CultureInfo.InvariantCulture))
                    Application.Current!.Resources[key] = Unlimotion.ViewModel.Localization.LocalizationService.Current.Get(key);
                Application.Current.RequestedThemeVariant = dark
                    ? Avalonia.Styling.ThemeVariant.Dark : Avalonia.Styling.ThemeVariant.Light;
                var config = new ConfigurationBuilder().AddInMemoryCollection(
                    new Dictionary<string, string?> { ["Appearance:Language"] = language }).Build();
                var settings = new SettingsViewModel(config)
                {
                    GitBackupEnabled = true,
                    GitRemoteUrl = "git@example.test:fixture.git",
                    SshKeyStoragePath = Path.Combine("fixture", "custom-keys")
                };
                var view = new SettingsControl { DataContext = settings };
                window = CreateWindow(view, width, 900);
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var section = FindControlByAutomationId<Border>(view, "SshKeysSection");
                var button = FindControlByAutomationId<Button>(view, "ResetSshKeyStoragePathButton");
                var defaultText = FindControlByAutomationId<TextBlock>(view, "SshKeyStorageDefaultPathTextBlock");
                var input = FindControlByAutomationId<TextBox>(view, "SshKeyStoragePathTextBox");
                section.BringIntoView();
                button.BringIntoView();
                Dispatcher.UIThread.RunJobs();
                var scrollState = view.GetVisualDescendants().OfType<ScrollViewer>().First();
                // BringIntoView can align a wrapped RU row at the very top edge.
                // Start the normal click scenario with the whole action inside the viewport.
                var inScroll = button.TranslatePoint(default, scrollState)!.Value;
                scrollState.Offset = new Vector(scrollState.Offset.X,
                    Math.Clamp(scrollState.Offset.Y + inScroll.Y - 200, 0,
                        Math.Max(0, scrollState.Extent.Height - scrollState.Viewport.Height)));
                Dispatcher.UIThread.RunJobs();
                Console.WriteLine($"SSH geometry language={language} width={width}: window={window.Bounds}, view={view.Bounds}, button={button.Bounds}, position={button.TranslatePoint(default, window)}, scroll={scrollState.Offset}, viewport={scrollState.Viewport}, extent={scrollState.Extent}");
                var geometryDirectory = Path.GetFullPath(Path.Combine("artifacts", "reset-ssh", "geometry"));
                Directory.CreateDirectory(geometryDirectory);
                File.WriteAllText(Path.Combine(geometryDirectory, $"{language}-{width}-{dark}.json"),
                    System.Text.Json.JsonSerializer.Serialize(new
                    {
                        window = window.Bounds.ToString(), view = view.Bounds.ToString(), button = button.Bounds.ToString(),
                        position = button.TranslatePoint(default, window)?.ToString(), scroll = scrollState.Offset.ToString(),
                        viewport = scrollState.Viewport.ToString(), extent = scrollState.Extent.ToString(),
                        fontSize = Application.Current.Resources["AppFontSize"], visible = window.IsVisible
                    }));
                await WaitForConditionAsync(() =>
                {
                    var center = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window);
                    if (center == null || window.InputHitTest(center.Value) is not Control hit) return false;
                    return ReferenceEquals(hit, button) || hit.GetVisualAncestors().Contains(button);
                }, "Rendered SSH reset button is not hit-testable in the settings viewport.");
                await Assert.That(button.IsEffectivelyVisible).IsTrue();
                await Assert.That(button.IsEffectivelyEnabled).IsTrue();
                await Assert.That(defaultText.Text).Contains(settings.DefaultSshKeyStoragePath);
                await Assert.That(defaultText.Text).Contains(language == "ru" ? "Стандартный:" : "Default:");
                foreach (var control in new Control[] { button, defaultText, input })
                {
                    var point = control.TranslatePoint(default, view)!.Value;
                    await Assert.That(point.X).IsGreaterThanOrEqualTo(-1);
                    await Assert.That(point.X + control.Bounds.Width).IsLessThanOrEqualTo(view.Bounds.Width + 1);
                }
                var prefix = Path.GetFullPath(Path.Combine("artifacts", "reset-ssh", "screenshots",
                    $"{language}-{width}-{(dark ? "dark" : "light")}"));
                Directory.CreateDirectory(Path.GetDirectoryName(prefix)!);
                using (var frame = window.CaptureRenderedFrame()
                    ?? throw new InvalidOperationException("No rendered SSH settings frame."))
                    frame.Save(prefix + "-before-action.png");
                if (width == 720)
                {
                    button.Focus();
                    window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
                    window.KeyRelease(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, "\r");
                    Dispatcher.UIThread.RunJobs();
                }
                else
                {
                    window.Activate();
                    button.Focus();
                    Dispatcher.UIThread.RunJobs();
                    var pointer = button.TranslatePoint(new Point(button.Bounds.Width / 2, button.Bounds.Height / 2), window)!.Value;
                    window.MouseMove(pointer, RawInputModifiers.None);
                    await ClickControlAsync(window, button);
                }
                await Assert.That(settings.SshKeyStoragePath).IsEqualTo(string.Empty);
                await Assert.That(input.Text).IsEqualTo(string.Empty);
                await Assert.That(button.IsEffectivelyEnabled).IsFalse();
                await Assert.That(settings.EffectiveSshKeyStoragePath).IsEqualTo(settings.DefaultSshKeyStoragePath);
                using (var frame = window.CaptureRenderedFrame()
                    ?? throw new InvalidOperationException("No rendered SSH reset frame."))
                    frame.Save(prefix + "-after-action.png");
                Console.WriteLine("SSH reset screenshots: " + prefix);
                settings.SshKeyStoragePath = "guarded-custom-keys";
                settings.IsTaskSpaceSwitching = true;
                Dispatcher.UIThread.RunJobs();
                await Assert.That(button.IsEffectivelyEnabled).IsFalse();
                settings.ResetSshKeyStoragePathCommand.Execute(null);
                await Assert.That(settings.SshKeyStoragePath).IsEqualTo("guarded-custom-keys");
                settings.IsTaskSpaceSwitching = false;
                Dispatcher.UIThread.RunJobs();
                await Assert.That(button.IsEffectivelyEnabled).IsTrue();
            }
            finally
            {
                if (window != null) { window.Content = null; window.Close(); }
                Unlimotion.ViewModel.Localization.LocalizationService.Current = previousLocalization;
                foreach (var key in previousLocalization.GetResourceKeys(System.Globalization.CultureInfo.InvariantCulture))
                    Application.Current!.Resources[key] = previousLocalization.Get(key);
                Application.Current!.RequestedThemeVariant = previousTheme;
                System.Globalization.CultureInfo.CurrentCulture = previousCulture;
                System.Globalization.CultureInfo.CurrentUICulture = previousUiCulture;
                System.Globalization.CultureInfo.DefaultThreadCurrentCulture = previousDefaultCulture;
                System.Globalization.CultureInfo.DefaultThreadCurrentUICulture = previousDefaultUiCulture;
            }
        }, CancellationToken.None);
    }

    private static Window CreateWindow(Control content, double width, double height)
    {
        return new Window
        {
            Width = width,
            Height = height,
            Content = content
        };
    }

    private static BackupConflictStatus CreateDemoConflictStatus()
    {
        return new BackupConflictStatus(
            true,
            new List<BackupConflictFile>
            {
                new(
                    "Tasks/conflicted-task.json",
                    true,
                    true,
                    new List<BackupConflictField>
                    {
                        new(
                            "Id",
                            "Id",
                            "task-main",
                            "task-main",
                            "task-main",
                            string.Empty,
                            false,
                            BackupConflictFieldSource.UseCurrent,
                            BackupConflictFieldChangeKind.Unchanged),
                        new(
                            "Title",
                            "Title",
                            "Base title",
                            "Current title",
                            "Incoming title",
                            "Current title\nIncoming title",
                            true,
                            BackupConflictFieldSource.UseCurrent,
                            BackupConflictFieldChangeKind.BothDifferent,
                            true)
                    }),
                new("Tasks/deleted-task.json", true, false)
            });
    }

    private static BackupConflictStatus CreateManyConflictStatus(int conflictCount)
    {
        var fields = new List<BackupConflictField>
        {
            new(
                "Title",
                "Title",
                "Old task title",
                "Current task title with enough words to wrap on a phone width",
                "Incoming task title with another long value to compare",
                "Current task title\nIncoming task title",
                true,
                BackupConflictFieldSource.UseCurrent,
                BackupConflictFieldChangeKind.BothDifferent,
                true),
            new(
                "Description",
                "Description",
                "Short previous description",
                "Local description with several lines and details that must remain available inside the detail scroll area.",
                "Remote description with alternative text for conflict resolution.",
                "Local description\nRemote description",
                true,
                BackupConflictFieldSource.Merge,
                BackupConflictFieldChangeKind.BothDifferent,
                true)
        };

        var conflicts = Enumerable.Range(1, conflictCount)
            .Select(index => new BackupConflictFile(
                $"Tasks/2026/very-long-conflicting-task-file-name-{index:00}.json",
                true,
                true,
                fields))
            .ToList();

        return new BackupConflictStatus(true, conflicts);
    }

    private static async Task ClickControlAsync(Window window, Control control)
    {
        control.BringIntoView();
        Dispatcher.UIThread.RunJobs();
        var point = control.TranslatePoint(
            new Point(control.Bounds.Width / 2, control.Bounds.Height / 2),
            window);

        if (!point.HasValue)
        {
            throw new InvalidOperationException($"Cannot translate point for control {control.GetType().Name}.");
        }

        if (!window.Bounds.Contains(point.Value))
        {
            throw new InvalidOperationException($"Control {control.GetType().Name} is outside the test window viewport.");
        }

        window.MouseDown(point.Value, MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        window.MouseUp(point.Value, MouseButton.Left, RawInputModifiers.None);
        Dispatcher.UIThread.RunJobs();
        await Task.CompletedTask;
    }

    private static async Task WaitForConditionAsync(Func<bool> condition, string failureMessage)
    {
        for (var attempt = 0; attempt < 40; attempt++)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new InvalidOperationException(failureMessage);
    }

    private static T FindControlByAutomationId<T>(Control root, string automationId)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .First(control => AutomationProperties.GetAutomationId(control) == automationId);
    }

    private static List<T> FindControlsByAutomationId<T>(Control root, string automationId)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .Where(control => AutomationProperties.GetAutomationId(control) == automationId)
            .ToList();
    }

    private static bool IsVisibleAndArranged(Control control)
    {
        return control.IsVisible &&
               control.Bounds.Width > 0 &&
               control.Bounds.Height > 0;
    }

    private static bool IsTemplatePartInsideInputControl(Control control)
    {
        if (control is TextBox or ComboBox or NumericUpDown)
        {
            return false;
        }

        return control.GetVisualAncestors()
            .Any(ancestor => ancestor is TextBox or ComboBox or NumericUpDown);
    }

    private static string DescribeInput(Control control)
    {
        var ancestors = string.Join(">",
            control.GetVisualAncestors()
                .OfType<Control>()
                .Select(ancestor => ancestor.GetType().Name)
                .Take(6));

        return $"{control.GetType().Name}:{control.Name} " +
               $"width={control.Bounds.Width:F1} minWidth={control.MinWidth:F1} ancestors={ancestors}";
    }

    private sealed class TestAsyncCommand(Func<Task> execute) : ICommand
    {
        public event EventHandler? CanExecuteChanged;

        public Task? LastExecution { get; private set; }

        public bool CanExecute(object? parameter)
        {
            return true;
        }

        public void Execute(object? parameter)
        {
            LastExecution = execute();
        }
    }

    private sealed class TestParameterCommand(Action<object?> execute) : ICommand
    {
        public event EventHandler? CanExecuteChanged;

        public bool CanExecute(object? parameter)
        {
            return true;
        }

        public void Execute(object? parameter)
        {
            execute(parameter);
        }
    }

    private static double GetRightEdge(Visual relativeTo, Control control)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width, 0), relativeTo);
        if (!point.HasValue)
        {
            throw new InvalidOperationException($"Cannot translate point for control {control.GetType().Name}.");
        }

        return point.Value.X;
    }

    private static Rect GetBoundsRelativeTo(Visual relativeTo, Control control)
    {
        var topLeft = control.TranslatePoint(new Point(0, 0), relativeTo);
        if (!topLeft.HasValue)
        {
            throw new InvalidOperationException($"Cannot translate bounds for control {control.GetType().Name}.");
        }

        return new Rect(topLeft.Value, control.Bounds.Size);
    }

    private sealed class FakeApplicationUpdateService : IApplicationUpdateService
    {
        public bool IsSupported { get; set; } = true;
        public string CurrentVersion { get; set; } = "1.0.0";
        public ApplicationUpdateInfo? PendingUpdate { get; set; }
        public ApplicationUpdateInfo? NextUpdate { get; set; }
        public Exception? ApplyException { get; set; }
        public int DownloadCalls { get; private set; }
        public int ApplyCalls { get; private set; }

        public Task<ApplicationUpdateInfo?> CheckForUpdatesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult(NextUpdate);

        public Task DownloadUpdateAsync(CancellationToken cancellationToken = default)
        {
            DownloadCalls++;
            return Task.CompletedTask;
        }

        public void ApplyUpdateAndRestart()
        {
            ApplyCalls++;

            if (ApplyException != null)
            {
                throw ApplyException;
            }
        }
    }

    private sealed class FakeRemoteBackupService : IRemoteBackupService
    {
        public BackupConflictStatus ConflictStatus { get; set; } = BackupConflictStatus.None;

        public List<string> Remotes() => new();
        public string? GetRemoteAuthType(string remoteName) => null;
        public string? GetRemoteUrl(string remoteName) => null;
        public RemoteConnectionTypeSwitchResult SwitchRemoteConnectionType(string remoteName, BackupAuthMode targetMode) =>
            throw new NotSupportedException();
        public List<string> Refs() => new();
        public List<string> GetSshPublicKeys() => new();
        public string GenerateSshKey(string keyName) => throw new NotSupportedException();
        public string? ReadPublicKey(string publicKeyPath) => throw new NotSupportedException();
        public BackupConflictStatus GetConflictStatus() => ConflictStatus;
        public void ResolveConflict(string path, BackupConflictResolution resolution) => throw new NotSupportedException();
        public void ResolveConflictFields(string path, IReadOnlyList<BackupConflictFieldSelection> fieldSelections) => throw new NotSupportedException();
        public void CommitResolvedConflicts(string message) => throw new NotSupportedException();
        public void Push(string msg) => throw new NotSupportedException();
        public void Pull() => throw new NotSupportedException();
        public void PullExistingRepository() => throw new NotSupportedException();
        public BackupRepositoryConnectPreview PreviewConnectRepository() => throw new NotSupportedException();
        public void ConnectRepository(bool allowMergeWithNonEmptyRemote) => throw new NotSupportedException();
        public void CloneOrUpdateRepo() => throw new NotSupportedException();
    }

}
