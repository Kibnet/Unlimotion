using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Input;
using Avalonia.Layout;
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
        ContentControl? host = null;
        var settingsRequested = false;
        MainScreen? screen = null;
        void EnsureScreen()
        {
            if (screen != null) return;
            screen = CreateSingleViewMainView(vm);
            if (host == null) lifetime.MainView = screen;
            else host.Content = screen;
        }

        void OpenSettings()
        {
            settingsRequested = true;
            EnsureScreen();
            startupList = null;
            vm.OpenSettings();
        }

        if (view != null)
        {
            try { startupList = new StartupTaskList(view, OpenSettings); }
            catch (Exception ex) { Debug.WriteLine(ex); }
        }
        if (startupList != null && view != null)
        {
            // The Android TopLevel applies system insets to the root control's Padding.
            host = new ContentControl
            {
                Content = startupList,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch
            };
            lifetime.MainView = host;
            Console.WriteLine($"Unlimotion301 preview-list ticks={Stopwatch.GetTimestamp()}");
            // The first Android layout can still be behind the system splash screen.
            // Yield through a render cycle, but never block startup on a hidden surface.
            var painted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void AfterLayout()
            {
                if (TopLevel.GetTopLevel(host) is { } top)
                    top.RequestAnimationFrame(_ => top.RequestAnimationFrame(_ => painted.TrySetResult()));
            }
            if (TopLevel.GetTopLevel(host) == null) host.AttachedToVisualTree += OnAttached;
            else AfterLayout();
            void OnAttached(object? sender, Avalonia.VisualTreeAttachmentEventArgs args)
            {
                host.AttachedToVisualTree -= OnAttached;
                AfterLayout();
            }
            await Task.WhenAny(painted.Task, Task.Delay(1400, token));
            host.AttachedToVisualTree -= OnAttached;
            if (token.IsCancellationRequested)
            {
                startupList = null;
                return;
            }
            Console.WriteLine($"Unlimotion301 preview-layout ticks={Stopwatch.GetTimestamp()}");
            if (_taskDeepLinkCoordinator?.HasPending != true) vm.Search.SearchText = view.Search;
        }
        var startup = InitializeStartupViewModelAsync(vm, storage, token);
        try
        {
            if (host == null) EnsureScreen();
            await startup;
            if (token.IsCancellationRequested) return;
            EnsureScreen();
            var control = screen!.FindControl<MainControl>("MainControl");
            if (control == null) return;
            if (startupList != null && !settingsRequested && !_startupHadLink &&
                vm.IsInitialized && !vm.Settings.IsConflictResolutionMode &&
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
