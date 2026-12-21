using System;
using System.Threading.Tasks;
using Unlimotion.ViewModel;
using L10n = Unlimotion.ViewModel.Localization.Localization;

namespace Unlimotion.Services;

internal sealed class RepositoryConnection(
    SettingsViewModel settings,
    Func<Task<BackupRepositoryConnectPreview>> preview,
    Func<bool, Task> connect,
    Func<Task> reload,
    Action<Action, Action> confirm,
    Action conflicts,
    Action<string> success,
    Action<string> error)
{
    private SourceAdmissionContext? _reloadOnly;
    private long _attempt;

    public async Task StartAsync()
    {
        if (settings.IsSourceMutationBlocked) return;
        var attempt = ++_attempt;
        if (_reloadOnly is { } retry && settings.CanRetryRepositoryList && settings.IsSourceAdmissionCurrent(retry))
        {
            await LoadAsync();
            return;
        }

        _reloadOnly = null;
        settings.ConnectionStage = RepositoryConnectionStage.Checking;
        var admission = settings.CaptureSourceAdmission();
        BackupRepositoryConnectPreview plan;
        try
        {
            plan = await preview();
        }
        catch (Exception ex)
        {
            LocalDiagnostics.Record(ErrorArea.Connect, ex);
            if (settings.CaptureSourceAdmission() == admission) Fail();
            return;
        }
        finally
        {
            settings.ConnectionStage = RepositoryConnectionStage.None;
        }

        if (!settings.IsSourceAdmissionCurrent(admission)) return;
        if (!plan.RequiresConfirmation)
        {
            await TransferAsync(plan);
            return;
        }

        settings.SetBackupConnectionState(BackupStatusState.NotConfigured, L10n.Get("BackupMergeConfirmStatus"));
        bool TakeConfirmation()
        {
            if (attempt != _attempt || !settings.IsSourceAdmissionCurrent(admission)) return false;
            ++_attempt;
            return true;
        }

        confirm(
            () => { if (TakeConfirmation()) _ = TransferAsync(plan); },
            () =>
            {
                if (TakeConfirmation())
                    settings.SetBackupConnectionState(BackupStatusState.NotConfigured, L10n.Get("RepositoryConnectCanceled"));
            });
    }

    private async Task TransferAsync(BackupRepositoryConnectPreview plan)
    {
        settings.ConnectionStage = plan.Action == BackupRepositoryConnectAction.InitializeLocalAndPush
            ? RepositoryConnectionStage.Sending : RepositoryConnectionStage.Receiving;
        settings.SetBackupConnectionState(BackupStatusState.Connecting, settings.SourceBusyStatusText);
        try
        {
            await connect(plan.RequiresConfirmation);
            settings.ReloadGitMetadata();
            if (settings.IsConflictResolutionMode)
            {
                conflicts();
                return;
            }
        }
        catch (Exception ex)
        {
            LocalDiagnostics.Record(ErrorArea.Connect, ex);
            Fail();
            return;
        }
        finally
        {
            settings.ConnectionStage = RepositoryConnectionStage.None;
        }

        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        settings.ConnectionStage = RepositoryConnectionStage.Loading;
        _reloadOnly = null;
        try
        {
            await reload();
        }
        catch (Exception ex)
        {
            LocalDiagnostics.Record(ErrorArea.Storage, ex);
            var message = L10n.Get("RepositoryListLoadFailed");
            settings.SetRepositoryConnectionError(message, reloadOnly: true);
            _reloadOnly = settings.CaptureSourceAdmission();
            error(message);
            return;
        }
        finally
        {
            settings.ConnectionStage = RepositoryConnectionStage.None;
        }

        settings.SetBackupConnectionState(BackupStatusState.Connected, L10n.Get("RepositoryConnected"));
        success(L10n.Get("RepositoryConnected"));
    }

    private void Fail()
    {
        settings.ReloadGitMetadata();
        if (settings.IsConflictResolutionMode)
        {
            conflicts();
            return;
        }

        var message = L10n.Get("RepositoryConnectionFailed");
        settings.SetRepositoryConnectionError(message, reloadOnly: false);
        error(message);
    }
}
