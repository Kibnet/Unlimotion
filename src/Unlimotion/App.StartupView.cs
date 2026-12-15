using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Unlimotion.ViewModel;
using Unlimotion.Views;

namespace Unlimotion;

public partial class App
{
    private StartupTaskList? startupList;
    private Action? saveView;

    public static void SaveAndroidView()
    {
        if (Dispatcher.UIThread.CheckAccess()) (Current as App)?.saveView?.Invoke();
        else Dispatcher.UIThread.Post(SaveAndroidView);
    }

    private StartupViewCache? ViewCache(MainWindowViewModel vm)
    {
        var manager = _storageFactory?.SourceManager;
        if (!useCachedAndroidStartup || vm.Settings.IsConflictResolutionMode || vm.Settings.IsTaskSpaceRecoveryRequired ||
            manager?.ActiveSource?.Descriptor.Id is not { Length: > 0 } id ||
            manager.ActiveStorage?.TaskTreeManager.Storage is not FileStorage storage ||
            storage.GetViewCacheSource() is not { } checkpoint) return null;
        return new StartupViewCache(checkpoint, id);
    }

    private async Task ShowAndroidViewAsync(ISingleViewApplicationLifetime lifetime, MainWindowViewModel vm,
        UnifiedTaskStorage storage, CancellationTokenSource cancellation)
    {
        var token = cancellation.Token;
        SavedTaskView? view = null;
        if (_taskDeepLinkCoordinator?.HasPending != true && _startupTaskSpaceCatalogError == null)
        {
            try { view = ViewCache(vm)?.Read(StartupViewCache.Preferences(vm)); }
            catch (Exception ex) { Debug.WriteLine(ex); }
        }
        var screen = CreateSingleViewMainView(vm);
        var control = screen.FindControl<MainControl>("MainControl")!;
        if (view != null)
        {
            try { startupList = control.ShowStartupView(vm, view); }
            catch (Exception ex) { Debug.WriteLine(ex); }
        }
        try
        {
            lifetime.MainView = screen;
            if (startupList != null)
            {
                Console.WriteLine($"Unlimotion301 preview-list ticks={Stopwatch.GetTimestamp()}");
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (token.IsCancellationRequested) return;
                Console.WriteLine($"Unlimotion301 preview-layout ticks={Stopwatch.GetTimestamp()}");
            }
            await InitializeStartupViewModelAsync(vm, storage, token);
            if (token.IsCancellationRequested) return;
            if (startupList != null && !_startupHadLink && vm.IsInitialized &&
                !vm.Settings.IsConflictResolutionMode && !vm.Settings.IsTaskSpaceRecoveryRequired &&
                ReferenceEquals(storage, vm.taskRepository))
            {
                control.RestoreStartupView(vm, startupList);
            }
            if (useCachedAndroidStartup) ObserveViewChanges(control, vm);
        }
        catch
        {
            cancellation.Cancel();
            throw;
        }
        finally
        {
            if (startupList != null) control.HideStartupView(vm, startupList);
            startupList = null;
        }
    }

    private bool _startupHadLink;

    private void ObserveViewChanges(MainControl control, MainWindowViewModel vm)
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(650) };
        void Schedule()
        {
            timer.Stop();
            timer.Start();
        }
        saveView = () =>
        {
            timer.Stop();
            if (!vm.IsInitialized || vm.IsTasksLoading || vm.Settings.IsSourceMutationBlocked ||
                !ReferenceEquals(vm.taskRepository, _storageFactory?.SourceManager.ActiveStorage)) return;
            try { ViewCache(vm)?.Write(control.CaptureStartupView(vm)); }
            catch (Exception ex) { Debug.WriteLine(ex); }
        };
        timer.Tick += (_, _) => SaveAndroidView();
        if (vm.Search is System.ComponentModel.INotifyPropertyChanged search) search.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(vm.Search.SearchText)) Dispatcher.UIThread.Post(Schedule);
        };
        control.AddHandler(ScrollViewer.ScrollChangedEvent, (_, _) => Schedule());
        control.AddHandler(InputElement.PointerReleasedEvent, (_, _) => Schedule(), RoutingStrategies.Tunnel, true);
        vm.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName is nameof(vm.DetailsAreOpen) or nameof(vm.CurrentTaskItem) or nameof(vm.IsTasksLoading))
                Dispatcher.UIThread.Post(Schedule);
        };
        Schedule();
    }
}
