using System;
using System.Collections.Generic;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Input.Raw;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DynamicData;
using DynamicData.Binding;
using Microsoft.Extensions.Configuration;
using Unlimotion;
using Unlimotion.Domain;
using Unlimotion.Services;
using Unlimotion.TaskTree;
using Unlimotion.ViewModel;
using Unlimotion.Views;
using WritableJsonConfiguration;

namespace Unlimotion.Test;

[NotInParallel("AvaloniaHeadless")]
[ParallelLimiter<SharedUiStateParallelLimit>]
public class MainScreenLoadingUiTests
{
    [Test]
    public async Task InitialRootBinding_WaitsForStorageAndKeepsSettingsUsable_AfterFailedAttempt()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            using var context = TestMainWindowContext.Create(TimeSpan.Zero);
            var vm = context.MainWindowViewModel;
            vm.DeferInitialRootBinding = true;
            context.Storage.WaitForInitialRead = true;
            var firstProjection = new ObservableCollectionExtended<TaskWrapperViewModel>();
            var currentProjection = firstProjection;
            vm.RootCollectionFactory = () => currentProjection;
            var view = new MainScreen { DataContext = vm };
            var window = CreateWindow(view);
            window.Show();
            try
            {
                var tree = FindControlByAutomationId<TreeView>(view, "AllTasksTree");
                var settings = FindControlByAutomationId<Grid>(view, "GlobalSettingsOverlay");
                var loading = FindControlByAutomationId<Grid>(view, "TasksLoadingOverlay");
                var initialItems = tree.ItemsSource;
                var firstLoad = vm.Connect();
                await context.Storage.InitialReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
                // Publish a root into the same storage cache and projection before Init resolves.
                var repository = vm.taskRepository!;
                var pending = new TaskItemViewModel(new TaskItem { Id = "pending-root", Title = "Pending root" },
                    repository, () => false);
                repository.Tasks.AddOrUpdate(pending);
                await Assert.That(firstProjection.Any(item => item.Id == pending.Id)).IsTrue();
                await Assert.That(ReferenceEquals(tree.ItemsSource, initialItems)).IsTrue();
                Click(window, FindControlByAutomationId<Button>(view, "GlobalSettingsButton"));
                await Assert.That(settings.IsEffectivelyVisible).IsTrue();
                Click(window, FindControlByAutomationId<Button>(view, "GlobalSettingsCloseButton"));
                await Assert.That(loading.IsEffectivelyVisible).IsTrue();

                context.Storage.InitialReadGate.SetException(new IOException("Test startup failure"));
                IOException? failure = null;
                try { await firstLoad; }
                catch (IOException error) { failure = error; }
                await Assert.That(failure?.Message).IsEqualTo("Test startup failure");
                await Assert.That(vm.IsInitialized).IsFalse();
                await Assert.That(ReferenceEquals(tree.ItemsSource, initialItems)).IsTrue();
                await pending.SealPendingSaves();
                pending.Dispose();

                currentProjection = new ObservableCollectionExtended<TaskWrapperViewModel>();
                await vm.Connect();
                Dispatcher.UIThread.RunJobs();
                await Assert.That(vm.IsInitialized).IsTrue();
                await Assert.That(tree.Items.OfType<TaskWrapperViewModel>().Single().Id).IsEqualTo("task-1");
                var task = vm.taskRepository!.Tasks.Lookup("task-1").Value;
                await task.SealPendingSaves();
                task.Parents.Add("new-parent");
                Dispatcher.UIThread.RunJobs();
                await Assert.That(tree.Items.Count).IsEqualTo(0);
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task EarlyFileStartup_AllowsSettingsAndPublishesTheReconciledCard(bool compactObservers)
    {
        var previousMode = TaskItemViewModel.ProbeCompactStartupObservers;
        TaskItemViewModel.ProbeCompactStartupObservers = compactObservers;
        try
        {
            await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
            await session.DispatchAsync(async () =>
            {
                using var fixture = new FileTaskStorageCheckpointTests.Fixture();
                using var backing = new FileStorage(fixture.Tasks, watcher: true,
                    startupCheckpointDirectory: fixture.Cache);
                await Assert.That(await backing.WriteStartupCheckpointAsync()).IsTrue();

                using var context = TestMainWindowContext.Create(TimeSpan.Zero, backing);
                var vm = context.MainWindowViewModel;
                vm.DeferInitialRootBinding = true;
                var storage = context.TaskStorage;
                var preparationStarted = false;
                var resumePreparation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var startup = vm.ConnectWithEarlyStorageInitialization(storage, async (publish, token) =>
                {
                    preparationStarted = true;
                    await resumePreparation.Task.WaitAsync(token);
                    await storage.InitBeforePublication(publish, token);
                }, CancellationToken.None);

                await Assert.That(preparationStarted).IsTrue();
                await Assert.That(vm.IsTasksLoading).IsTrue();
                var view = new MainScreen { DataContext = vm };
                var window = CreateWindow(view);
                window.Show();
                try
                {
                    await Assert.That(async () => await vm.Connect()).Throws<InvalidOperationException>();
                    await Assert.That(storage.Tasks.Count).IsEqualTo(0);
                    var overlay = FindControlByAutomationId<Grid>(view, "GlobalSettingsOverlay");
                    Click(window, FindControlByAutomationId<Button>(view, "GlobalSettingsButton"));
                    await Assert.That(overlay.IsEffectivelyVisible).IsTrue();
                    await Assert.That(vm.Settings.IsSourceMutationBlocked).IsTrue();
                    Click(window, FindControlByAutomationId<Button>(view, "GlobalSettingsCloseButton"));

                    resumePreparation.SetResult();
                    await startup.WaitAsync(TimeSpan.FromSeconds(10));
                    await Assert.That(backing.StartupCheckpointWasRestored).IsTrue();
                    await Assert.That(storage.Tasks.Count).IsEqualTo(1);
                    await Assert.That(vm.IsTasksLoading).IsFalse();
                    await Assert.That(vm.Settings.IsSourceMutationBlocked).IsFalse();
                    var tree = FindControlByAutomationId<TreeView>(view, "AllTasksTree");
                    var wrapper = tree.Items.OfType<TaskWrapperViewModel>().Single();
                    await Assert.That(wrapper.Id).IsEqualTo("task");
                    await Assert.That(vm.TryOpenTaskById(wrapper.Id)).IsTrue();
                    await Assert.That(vm.CurrentTaskItem).IsSameReferenceAs(storage.Tasks.Lookup(wrapper.Id).Value);
                    await Assert.That(WaitFor(() => view.GetVisualDescendants().OfType<TextBox>().Any(title =>
                        AutomationProperties.GetAutomationId(title) == "CurrentTaskTitleTextBox" &&
                        title.IsEffectivelyVisible && title.Text == "Original"))).IsTrue();
                }
                finally
                {
                    resumePreparation.TrySetResult();
                    try { await startup.WaitAsync(TimeSpan.FromSeconds(10)); }
                    finally
                    {
                        window.Close();
                    }
                }
            }, CancellationToken.None);
        }
        finally { TaskItemViewModel.ProbeCompactStartupObservers = previousMode; }
    }

    [Test]
    [Arguments(true, false, false)]
    [Arguments(false, false, false)]
    [Arguments(true, true, false)]
    [Arguments(true, true, true)]
    public async Task ProvisionalStartup_OpensCachedCardAndAppliesDiskChangesBeforeEnablingEdits(
        bool useCheckpoint, bool overlapVerification, bool compactRoot)
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            using var fixture = new FileTaskStorageCheckpointTests.Fixture();
            var deletedPath = Path.Combine(fixture.Tasks, "deleted");
            File.WriteAllText(deletedPath, FileTaskStorageCheckpointTests.Json("deleted"));
            using var backing = new ProvisionalStartupFileStorage(fixture.Tasks, fixture.Cache);
            var restoreEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var allowRestore = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (overlapVerification)
            {
                backing.BeforeCommit = async token =>
                {
                    restoreEntered.TrySetResult();
                    await allowRestore.Task.WaitAsync(token);
                };
            }
            if (useCheckpoint)
                await Assert.That(await backing.WriteStartupCheckpointAsync()).IsTrue();

            using var context = TestMainWindowContext.Create(TimeSpan.Zero, backing);
            var vm = context.MainWindowViewModel;
            vm.DeferInitialRootBinding = true;
            vm.UseProvisionalStartupProjection = true;
            vm.CompactStartupRootProjection = compactRoot;
            var storage = context.TaskStorage;
            var visible = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var reconcile = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var startup = vm.ConnectWithEarlyStorageInitialization(storage,
                (publication, token) => storage.InitFromProvisionalCheckpoint(publication, async () =>
                {
                    await vm.PublishProvisionalStartupProjection!();
                    visible.SetResult();
                    await reconcile.Task.WaitAsync(token);
                }, token, overlapVerification), CancellationToken.None);

            var view = new MainScreen { DataContext = vm };
            var window = CreateWindow(view);
            window.Show();
            try
            {
                var tree = FindControlByAutomationId<TreeView>(view, "AllTasksTree");
                var loading = FindControlByAutomationId<Grid>(view, "TasksLoadingOverlay");
                TaskItemViewModel? original = null;
                if (useCheckpoint)
                {
                    await visible.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    if (overlapVerification)
                        await restoreEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));
                    await Assert.That(vm.IsShowingProvisionalTasks).IsTrue();
                    await Assert.That(loading.IsEffectivelyVisible).IsFalse();
                    await Assert.That(vm.Settings.IsSourceMutationBlocked).IsTrue();
                    await Assert.That(backing.LiveGraphRevision).IsEqualTo(0L);
                    await Assert.That(tree.Items.Count).IsEqualTo(2);
                    await Assert.That(vm.TryOpenTaskById("task")).IsTrue();
                    original = vm.CurrentTaskItem!;
                    await Assert.That(WaitFor(() => view.GetVisualDescendants().OfType<TextBox>().Any(title =>
                        AutomationProperties.GetAutomationId(title) == "CurrentTaskTitleTextBox" &&
                        title.IsEffectivelyVisible && title.Text == "Original" && title.IsReadOnly))).IsTrue();
                    await Assert.That(async () => await storage.Update(original.Model)).Throws<InvalidOperationException>();
                    await Assert.That(async () => await storage.Add()).Throws<InvalidOperationException>();
                    await Assert.That((await storage.ReloadTaskAsync("task")).Failure).IsEqualTo(TaskReloadFailure.SourceUnavailable);
                    Click(window, FindControlByAutomationId<Button>(view, "GlobalSettingsButton"));
                    await Assert.That(FindControlByAutomationId<Grid>(view, "GlobalSettingsOverlay").IsEffectivelyVisible).IsTrue();
                    Click(window, FindControlByAutomationId<Button>(view, "GlobalSettingsCloseButton"));

                    var updated = Newtonsoft.Json.Linq.JObject.Parse(File.ReadAllText(fixture.TaskPath));
                    updated["Title"] = "Updated on disk";
                    File.WriteAllText(fixture.TaskPath, updated.ToString());
                    File.Delete(deletedPath);
                    File.WriteAllText(Path.Combine(fixture.Tasks, "new-task"), FileTaskStorageCheckpointTests.Json("new-task"));
                }

                allowRestore.TrySetResult();
                reconcile.TrySetResult();
                await startup.WaitAsync(TimeSpan.FromSeconds(10));
                await Assert.That(vm.IsShowingProvisionalTasks).IsFalse();
                await Assert.That(vm.Settings.IsSourceMutationBlocked).IsFalse();
                if (original != null)
                {
                    await Assert.That(vm.CurrentTaskItem).IsSameReferenceAs(original);
                    await Assert.That(original.Title).IsEqualTo("Updated on disk");
                    await Assert.That(FindControlByAutomationId<TextBox>(view, "CurrentTaskTitleTextBox").IsReadOnly).IsFalse();
                    await Assert.That(tree.Items.OfType<TaskWrapperViewModel>().Any(wrapper => wrapper.Id == "new-task")).IsTrue();
                    await Assert.That(tree.Items.OfType<TaskWrapperViewModel>().Any(wrapper => wrapper.Id == "deleted")).IsFalse();
                    if (!overlapVerification)
                        await Assert.That(backing.StartupCheckpointWasRestored).IsFalse();
                    if (compactRoot)
                    {
                        var wrapper = tree.Items.OfType<TaskWrapperViewModel>().Single(item => item.Id == "new-task");
                        var remove = wrapper.RemoveCommand;
                        await Assert.That(wrapper.RemoveCommand).IsSameReferenceAs(remove);
                        ((NotificationManagerWrapperMock)vm.ManagerWrapper).AskResult = true;
                        remove.Execute(null);
                        await Assert.That(await TestHelpers.WaitUntilAsync(
                            () => !storage.Tasks.Lookup(wrapper.Id).HasValue &&
                                !File.Exists(Path.Combine(fixture.Tasks, wrapper.Id)) &&
                                tree.Items.OfType<TaskWrapperViewModel>().All(item => item.Id != wrapper.Id),
                            TimeSpan.FromSeconds(5))).IsTrue();
                    }
                }
                else
                {
                    await Assert.That(visible.Task.IsCompleted).IsFalse();
                    await Assert.That(tree.Items.Count).IsEqualTo(2);
                }
            }
            finally
            {
                allowRestore.TrySetResult();
                reconcile.TrySetResult();
                try { await startup.WaitAsync(TimeSpan.FromSeconds(10)); }
                finally
                {
                    window.Close();
                    await backing.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task LazyStartup_OpensSortedFirstPageAndKeepsSelectionWhileSearchFills()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            using var fixture = new FileTaskStorageCheckpointTests.Fixture();
            for (var i = 0; i < 140; i++)
            {
                var id = $"lazy-{i:000}";
                var item = Newtonsoft.Json.Linq.JObject.Parse(FileTaskStorageCheckpointTests.Json(id));
                item["Title"] = $"Row {i:000}";
                if (i == 139) item["ContainsTasks"] = new Newtonsoft.Json.Linq.JArray("lazy-000");
                if (i == 0) item["ParentTasks"] = new Newtonsoft.Json.Linq.JArray("lazy-139");
                File.WriteAllText(Path.Combine(fixture.Tasks, id), item.ToString());
            }

            using var backing = new ProvisionalStartupFileStorage(fixture.Tasks, fixture.Cache);
            await Assert.That(await backing.WriteStartupCheckpointAsync()).IsTrue();
            using var context = TestMainWindowContext.Create(TimeSpan.Zero, backing);
            var vm = context.MainWindowViewModel;
            vm.DeferInitialRootBinding = true;
            vm.UseProvisionalStartupProjection = true;
            vm.CompactStartupRootProjection = true;
            vm.CurrentSortDefinition = vm.SortDefinitions.Single(sort => sort.Id == "title-descending");
            var storage = context.TaskStorage;
            // The first page is checked with publication paused. Full UI hydration is
            // a functional assertion, with a separate deadlock guard for slower CI hosts.
            var hydrationTimeout = TimeSpan.FromMinutes(1);
            var visible = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var startup = vm.ConnectWithEarlyStorageInitialization(storage,
                (publication, token) => storage.InitFromProvisionalCheckpoint(publication, async () =>
                {
                    await vm.PublishProvisionalStartupProjection!();
                    visible.SetResult();
                    await resume.Task.WaitAsync(token);
                }, token, overlapVerification: true, firstPage: vm.CaptureStartupPage()), CancellationToken.None);

            var view = new MainScreen { DataContext = vm };
            view.FindControl<MainControl>("MainControl")!.EnableRootTaskVirtualization();
            var window = CreateWindow(view);
            window.Show();
            try
            {
                await visible.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var tree = FindControlByAutomationId<TreeView>(view, "AllTasksTree");
                await Assert.That(tree.Items.Count).IsEqualTo(StartupTaskPage.Size);
                await Assert.That(storage.Tasks.Count).IsEqualTo(StartupTaskPage.Size + 1);
                await Assert.That(storage.Tasks.Lookup("lazy-001").HasValue).IsFalse();
                var first = tree.Items.OfType<TaskWrapperViewModel>().First();
                await Assert.That(first.Id).IsEqualTo("lazy-139");
                await Assert.That(first.SubTasks.Single().Id).IsEqualTo("lazy-000");
                tree.SelectedItem = first;
                vm.DetailsAreOpen = true;
                await Assert.That(WaitFor(() => ReferenceEquals(vm.CurrentTaskItem, first.TaskItem))).IsTrue();
                await Assert.That(vm.Settings.IsSourceMutationBlocked).IsTrue();
                await Assert.That(FindControlByAutomationId<TextBox>(view, "CurrentTaskTitleTextBox").IsReadOnly).IsTrue();

                resume.TrySetResult();
                await startup.WaitAsync(hydrationTimeout);
                await Assert.That(storage.Tasks.Count).IsEqualTo(141);
                await Assert.That(tree.Items.Count).IsEqualTo(140);
                await Assert.That(tree.SelectedItem).IsSameReferenceAs(first);
                await Assert.That(vm.CurrentTaskItem).IsSameReferenceAs(first.TaskItem);
                await Assert.That(vm.Settings.IsSourceMutationBlocked).IsFalse();
                vm.Search.SearchText = "Row 001";
                await Assert.That(await TestHelpers.WaitUntilAsync(() => tree.Items.Count == 1 &&
                    tree.Items.OfType<TaskWrapperViewModel>().First().Id == "lazy-001", TimeSpan.FromSeconds(5))).IsTrue();
            }
            finally
            {
                resume.TrySetResult();
                try { await startup.WaitAsync(hydrationTimeout); }
                finally
                {
                    window.Close();
                    await backing.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
                }
            }
        }, CancellationToken.None);
    }

    [Test]
    [Arguments("{}", "comfort", true, false, null)]
    [Arguments("""{"AllTasks":{"ShowWanted":""}}""", "comfort", true, false, null)]
    [Arguments("""{"AllTasks":{"ShowWanted":null}}""", "comfort", true, false, null)]
    [Arguments("""{"AllTasks":{"ShowWanted":false}}""", "comfort", true, false, false)]
    [Arguments("""{"AllTasks":{"ShowWanted":"True","CurrentSortDefinition":"Created Descending","StatusFilters":{"Prepared":"False","Completed":"True"}},"Unlocked":{"StatusFilters":{"InProgress":"False"}},"Unrelated":{"Keep":"value"}}""", "created-descending", false, true, true)]
    public async Task InitialStatusFilters_PersistAndRemainEditableOnTaskScreen(
        string initialSettings, string expectedSort, bool initiallyPrepared, bool initiallyCompleted, bool? initiallyWanted)
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            using var context = TestMainWindowContext.Create(TimeSpan.Zero, initialSettings: initialSettings);
            var vm = context.MainWindowViewModel;
            var view = new MainScreen { DataContext = vm };
            var window = CreateWindow(view);
            window.Show();
            try
            {
                var initial = context.ReadSavedSettings();
                using var initialLifetime = (IDisposable)initial;
                await Assert.That(initial["AllTasks:CurrentSortDefinition"]).IsEqualTo(expectedSort);
                await Assert.That(vm.ShowWanted).IsEqualTo(initiallyWanted);
                await Assert.That(vm.StatusFilters.Single(filter => filter.Status == Unlimotion.Domain.TaskStatus.Prepared).ShowTasks).IsEqualTo(initiallyPrepared);
                await Assert.That(vm.StatusFilters.Single(filter => filter.Status == Unlimotion.Domain.TaskStatus.Completed).ShowTasks).IsEqualTo(initiallyCompleted);
                await Assert.That(initial.GetValue<bool>("AllTasks:ShowCompleted")).IsEqualTo(initiallyCompleted);
                await Assert.That(vm.UnlockedStatusFilters.Single(filter => filter.Status == Unlimotion.Domain.TaskStatus.InProgress).ShowTasks).IsEqualTo(initiallyPrepared);
                await Assert.That(initial["Unrelated:Keep"]).IsEqualTo(initiallyPrepared ? null : "value");

                Click(window, FindControlByAutomationId<Button>(view, "GlobalSettingsButton"));
                await Assert.That(FindControlByAutomationId<Grid>(view, "GlobalSettingsOverlay").IsEffectivelyVisible).IsTrue();
                Click(window, FindControlByAutomationId<Button>(view, "GlobalSettingsCloseButton"));
                await vm.Connect();
                await Assert.That(vm.TryOpenTaskById("task-1")).IsTrue();
                await Assert.That(vm.CurrentTaskItem!.Id).IsEqualTo("task-1");

                var completed = vm.StatusFilters.Single(filter => filter.Status == Unlimotion.Domain.TaskStatus.Completed);
                completed.ShowTasks = !initiallyCompleted;
                await Assert.That(vm.ShowCompleted).IsEqualTo(!initiallyCompleted);
                var unlocked = vm.UnlockedStatusFilters.Single(filter => filter.Status == Unlimotion.Domain.TaskStatus.InProgress);
                unlocked.ShowTasks = !initiallyPrepared;
                vm.ShowArchived = true;
                await Assert.That(vm.StatusFilters.Single(filter => filter.Status == Unlimotion.Domain.TaskStatus.Archived).ShowTasks)
                    .IsTrue();

                var updated = context.ReadSavedSettings();
                using var updatedLifetime = (IDisposable)updated;
                await Assert.That(updated.GetValue<bool>("AllTasks:ShowCompleted")).IsEqualTo(!initiallyCompleted);
                await Assert.That(updated.GetValue<bool>("AllTasks:StatusFilters:Archived")).IsTrue();
                await Assert.That(context.Configuration.GetValue<bool>("Unlocked:StatusFilters:InProgress")).IsEqualTo(!initiallyPrepared);
                await Assert.That(context.Configuration.GetValue<bool>("AllTasks:StatusFilters:InProgress")).IsTrue();
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task InitialRootBinding_FromLiveFileGraph_OpensReadyCard()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            using var fixture = new FileTaskStorageCheckpointTests.Fixture();
            using var backing = new FileStorage(fixture.Tasks, watcher: true,
                startupCheckpointDirectory: fixture.Cache);
            using var context = TestMainWindowContext.Create(TimeSpan.Zero, backing);
            var vm = context.MainWindowViewModel;
            vm.DeferInitialRootBinding = true;
            var view = new MainScreen { DataContext = vm };
            var window = CreateWindow(view);
            window.Show();
            try
            {
                await vm.Connect();
                var tree = FindControlByAutomationId<TreeView>(view, "AllTasksTree");
                var wrapper = tree.Items.OfType<TaskWrapperViewModel>().Single();
                await Assert.That(wrapper.Id).IsEqualTo("task");
                var selected = TestHelpers.SetCurrentTask(vm, wrapper.Id);
                vm.DetailsAreOpen = true;
                await Assert.That(WaitFor(() => view.GetVisualDescendants().OfType<TextBox>().Any(title =>
                    AutomationProperties.GetAutomationId(title) == "CurrentTaskTitleTextBox" &&
                    title.IsEffectivelyVisible && title.Text == "Original"))).IsTrue();
                await Assert.That(vm.CurrentTaskItem).IsSameReferenceAs(selected);
                await Assert.That(FindControlByAutomationId<Grid>(view, "TasksLoadingOverlay").IsVisible).IsFalse();
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task VirtualRootTree_OpensDistantChild_AndSelectsExpandedChildrenOutsideViewport()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            using var context = TestMainWindowContext.Create(TimeSpan.Zero);
            var roots = Enumerable.Range(0, 300).Select(index => new TaskItem
            {
                Id = $"virtual-root-{index:000}",
                Title = $"Virtual root {index:000}",
                CreatedDateTime = DateTimeOffset.UnixEpoch.AddDays(index + 1),
                IsCanBeCompleted = true
            }).ToArray();
            var distantRoot = roots[^1];
            var descendant = new TaskItem
            {
                Id = "virtual-child",
                Title = "Virtual child",
                ParentTasks = [distantRoot.Id],
                IsCanBeCompleted = true
            };
            distantRoot.ContainsTasks.Add(descendant.Id);
            await context.Storage.BulkInsert(roots.Append(descendant));

            var vm = context.MainWindowViewModel;
            var view = new MainScreen { DataContext = vm };
            view.FindControl<MainControl>("MainControl")!.EnableRootTaskVirtualization();
            var window = CreateWindow(view);
            window.Show();
            try
            {
                await vm.Connect();
                var tree = FindControlByAutomationId<TreeView>(view, "AllTasksTree");
                await Assert.That(WaitFor(() => tree.GetRealizedContainers().Any())).IsTrue();
                var root = tree.Items.OfType<TaskWrapperViewModel>().Single(item => item.Id == distantRoot.Id);
                // The default sort can place newest tasks first; choose the opposite end of the viewport.
                var first = tree.Items.OfType<TaskWrapperViewModel>()
                    .First(item => !ReferenceEquals(item, root) && tree.TreeContainerFromItem(item) is not null);
                tree.ScrollIntoView(first);
                await Assert.That(WaitFor(() => tree.TreeContainerFromItem(root) is null)).IsTrue();
                await Assert.That(tree.GetRealizedContainers().Count()).IsLessThan(tree.ItemCount);

                await Assert.That(vm.TryOpenTaskById(descendant.Id)).IsTrue();
                var child = root.SubTasks.Single(item => item.Id == descendant.Id);
                vm.DetailsAreOpen = false;
                await Assert.That(WaitFor(() => tree.TreeContainerFromItem(child) is TreeViewItem { IsSelected: true })).IsTrue();
                await Assert.That(vm.CurrentTaskItem!.Id).IsEqualTo(descendant.Id);
                await Assert.That(root.IsExpanded).IsTrue();

                tree.ScrollIntoView(first);
                await Assert.That(WaitFor(() => tree.TreeContainerFromItem(root) is null)).IsTrue();
                await Assert.That(root.IsExpanded).IsTrue();
                tree.Focus();
                await Assert.That(tree.IsKeyboardFocusWithin).IsTrue();
                window.KeyPress(Key.A, RawInputModifiers.Control, PhysicalKey.A, "a");
                Dispatcher.UIThread.RunJobs();
                var selection = tree.SelectedItems.OfType<TaskWrapperViewModel>().ToArray();
                await Assert.That(selection.Length).IsEqualTo(tree.ItemCount + 1);
                await Assert.That(selection.Count(item => ReferenceEquals(item, child))).IsEqualTo(1);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task MainScreen_HideAndShow_PreservesLoadedTaskAndUsableDetails()
    {
        // Keep the rendered backend in a fresh process, like the existing visual tests.
        if (await ImportanceRenderedProcess.RunIfNeededAsync(
                nameof(MainScreen_HideAndShow_PreservesLoadedTaskAndUsableDetails),
                nameof(MainScreenLoadingUiTests))) return;
        // Compatibility coverage; Android EGL recreation is checked by native lifecycle runs.
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(EmojiTitleTestAppBuilder));
        await session.DispatchAsync(async () =>
        {
            using var context = TestMainWindowContext.Create(TimeSpan.Zero);
            var vm = context.MainWindowViewModel;
            await vm.Connect();
            var selected = TestHelpers.SetCurrentTask(vm, "task-1");
            vm.DetailsAreOpen = true;
            var repository = vm.taskRepository;
            var view = new MainScreen { DataContext = vm };
            var window = CreateWindow(view);
            try
            {
                window.Show();
                await Assert.That(WaitFor(() =>
                    FindControlByAutomationId<TextBox>(view, "CurrentTaskTitleTextBox").IsEffectivelyVisible))
                    .IsTrue();
                var title = FindControlByAutomationId<TextBox>(view, "CurrentTaskTitleTextBox");
                var overlay = FindControlByAutomationId<Grid>(view, "TasksLoadingOverlay");
                await Assert.That(title.Text).IsEqualTo("Loaded task");
                await Assert.That(overlay.IsVisible).IsFalse();
                SaveConnectFrame(window, "before-hide");

                for (var iteration = 0; iteration < 3; iteration++)
                {
                    window.Hide();
                    Dispatcher.UIThread.RunJobs();
                    await Assert.That(window.IsVisible).IsFalse();
                    window.Show();
                    Dispatcher.UIThread.RunJobs();
                    await Assert.That(title.IsEffectivelyVisible).IsTrue();
                    await Assert.That(title.Text).IsEqualTo("Loaded task");
                    await Assert.That(overlay.IsVisible).IsFalse();
                    await Assert.That(vm.CurrentTaskItem).IsSameReferenceAs(selected);
                    await Assert.That(vm.taskRepository).IsSameReferenceAs(repository);
                    await Assert.That(vm.CurrentAllTasksItems.Count).IsEqualTo(1);
                }

                vm.DetailsAreOpen = false;
                Dispatcher.UIThread.RunJobs();
                await Assert.That(title.IsEffectivelyVisible).IsFalse();
                vm.DetailsAreOpen = true;
                Dispatcher.UIThread.RunJobs();
                await Assert.That(title.IsEffectivelyVisible).IsTrue();
                await Assert.That(title.Text).IsEqualTo("Loaded task");
                await Assert.That(context.Storage.ConnectCallCount).IsEqualTo(1);
                await Assert.That(context.Storage.GetAllCallCount).IsEqualTo(1);
                SaveConnectFrame(window, "after-show");
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SourceCommands_RejectDirectExecutionWhileLoadingOrSwitching(bool switching)
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            using var context = TestMainWindowContext.Create(TimeSpan.Zero);
            var settings = context.MainWindowViewModel.Settings;
            var events = new ConcurrentQueue<string>();
            using var factory = new SettingsViewModelTests.RecordingTaskStorageFactory(
                Path.Combine(Path.GetTempPath(), $"source-guard-{Guid.NewGuid():N}"), events);
            using var commands = SettingsViewModelTests.ConfigureAppSettingsCommands(settings,
                context.Configuration, new SettingsViewModelTests.FakeRemoteBackupService(), factory);
            if (switching) settings.IsTaskSpaceSwitching = true;
            else SetTasksLoading(context.MainWindowViewModel, true);
            try
            {
                foreach (var command in new ICommand?[]
                {
                    settings.AddTaskSpaceCommand, settings.SwitchTaskSpaceCommand,
                    settings.RenameTaskSpaceCommand, settings.RemoveTaskSpaceCommand,
                    settings.ConnectCommand, settings.SignOutCommand, settings.CloneCommand,
                    settings.PullCommand, settings.PushCommand, settings.SyncNowCommand,
                    settings.MigrateCommand, settings.BackupCommand, settings.ResaveCommand,
                    settings.BrowseTaskStoragePathCommand, settings.BrowseSshKeyStoragePathCommand,
                    settings.ResetSshKeyStoragePathCommand, settings.GenerateSshKeyCommand,
                    settings.RefreshGitMetadataCommand, settings.RefreshSshKeysCommand,
                    settings.SwitchRemoteToHttpCommand, settings.SwitchRemoteToSshCommand
                })
                {
                    await Assert.That(command).IsNotNull();
                    await Assert.That(command!.CanExecute(null)).IsFalse();
                    command.Execute(null);
                }
                Dispatcher.UIThread.RunJobs();
                await Assert.That(events.Count).IsEqualTo(0);
            }
            finally
            {
                settings.IsTaskSpaceSwitching = false;
                SetTasksLoading(context.MainWindowViewModel, false);
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task SettingsButton_OpensSeparateScreenDuringLoading_AndCloseReturnsToLoading()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            using var context = TestMainWindowContext.Create(TimeSpan.Zero);
            var vm = context.MainWindowViewModel;
            var view = new MainScreen { DataContext = vm };
            var window = CreateWindow(view);
            window.Show();
            try
            {
                SetTasksLoading(vm, true);
                Dispatcher.UIThread.RunJobs();
                var settingsButton = FindControlByAutomationId<Button>(view, "GlobalSettingsButton");
                await Assert.That(settingsButton.Content is PathIcon).IsTrue();
                await Assert.That(settingsButton.IsEffectivelyEnabled).IsTrue();
                Click(window, settingsButton);
                var settingsOverlay = FindControlByAutomationId<Grid>(view, "GlobalSettingsOverlay");
                await Assert.That(settingsOverlay.IsEffectivelyVisible).IsTrue();
                await Assert.That(FindControlByAutomationId<Border>(view, "SettingsBusyStatus").IsEffectivelyVisible).IsTrue();
                await Assert.That(FindControlByAutomationId<Border>(view, "SettingsStorageSection").IsEffectivelyEnabled).IsFalse();
                await Assert.That(FindControlByAutomationId<Border>(view, "SettingsAppearanceSection").IsEffectivelyEnabled).IsTrue();
                window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, null);
                await Assert.That(FindControlByAutomationId<Grid>(view, "SettingsHotkeyHelpOverlayHost").IsVisible).IsTrue();
                vm.Settings.IsTaskSpaceRecoveryRequired = true;
                Dispatcher.UIThread.RunJobs();
                await Assert.That(settingsOverlay.IsEffectivelyVisible).IsFalse();
                await Assert.That(FindControlByAutomationId<Grid>(view, "SettingsHotkeyHelpOverlayHost").IsVisible).IsFalse();
                window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, null);
                await Assert.That(FindControlByAutomationId<Grid>(view, "HotkeyHelpOverlayHost").IsVisible).IsFalse();
                vm.Settings.IsTaskSpaceRecoveryRequired = false;
                Click(window, settingsButton);
                window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, null);
                window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
                await Assert.That(settingsOverlay.IsEffectivelyVisible).IsTrue();
                await Assert.That(FindControlByAutomationId<Grid>(view, "SettingsHotkeyHelpOverlayHost").IsVisible).IsFalse();
                Click(window, FindControlByAutomationId<Button>(view, "GlobalSettingsCloseButton"));
                await Assert.That(settingsOverlay.IsEffectivelyVisible).IsFalse();
                await Assert.That(FindControlByAutomationId<Grid>(view, "TasksLoadingOverlay").IsEffectivelyVisible).IsTrue();
            }
            finally
            {
                vm.Settings.IsTaskSpaceRecoveryRequired = false;
                SetTasksLoading(vm, false);
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task SettingsLanguageChange_DuringSync_KeepsSourceControlsDisabled()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            using var context = TestMainWindowContext.Create(TimeSpan.Zero);
            var vm = context.MainWindowViewModel;
            var screen = new MainScreen { DataContext = vm };
            var window = CreateWindow(screen);
            var language = vm.Settings.LanguageMode;
            window.Show();
            try
            {
                Click(window, FindControlByAutomationId<Button>(screen, "GlobalSettingsButton"));
                vm.Settings.SetBackupConnectionState(BackupStatusState.Syncing);
                Dispatcher.UIThread.RunJobs();
                var selector = FindControlByAutomationId<ComboBox>(screen, "SettingsLanguageSelector");
                await Assert.That(selector.IsEffectivelyEnabled).IsTrue();
                var previous = selector.SelectedIndex;
                selector.SelectedIndex = previous == 1 ? 2 : 1;
                Dispatcher.UIThread.RunJobs();
                await Assert.That(selector.SelectedIndex).IsNotEqualTo(previous);
                await Assert.That(vm.Settings.IsBackupBusy).IsTrue();
                await Assert.That(FindControlByAutomationId<Border>(screen, "SettingsStorageSection").IsEffectivelyEnabled).IsFalse();
                await Assert.That(FindControlByAutomationId<Border>(screen, "SettingsBusyStatus").IsEffectivelyVisible).IsTrue();
            }
            finally
            {
                vm.Settings.SetBackupConnectionState(BackupStatusState.NotConfigured);
                vm.Settings.LanguageMode = language;
                window.Close();
            }
        }, CancellationToken.None);
    }

    private static void Click(Window window, Control control)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)
            ?? throw new InvalidOperationException("Control is not in the window.");
        window.MouseDown(point, MouseButton.Left);
        window.MouseUp(point, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    [Test]
    public async Task ExistingHelp_IsDismissedWhenRecoveryOrPickerTakesInput()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            using var context = TestMainWindowContext.Create(TimeSpan.Zero);
            var vm = context.MainWindowViewModel;
            var screen = new MainScreen { DataContext = vm };
            var window = CreateWindow(screen);
            window.Show();
            try
            {
                FindControlByAutomationId<Button>(screen, "GlobalSettingsButton").Focus();
                window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, null);
                var help = FindControlByAutomationId<Grid>(screen, "HotkeyHelpOverlayHost");
                await Assert.That(help.IsVisible).IsTrue();
                vm.Settings.IsTaskSpaceRecoveryRequired = true;
                Dispatcher.UIThread.RunJobs();
                await Assert.That(help.IsVisible).IsFalse();
                vm.Settings.IsTaskSpaceRecoveryRequired = false;
                FindControlByAutomationId<Button>(screen, "GlobalSettingsButton").Focus();
                window.KeyPress(Key.F1, RawInputModifiers.None, PhysicalKey.F1, null);
                await Assert.That(help.IsVisible).IsTrue();
                using (vm.BeginSettingsPicker())
                {
                    Dispatcher.UIThread.RunJobs();
                    await Assert.That(help.IsVisible).IsFalse();
                    vm.OpenSettings();
                    await Assert.That(vm.IsSettingsOpen).IsFalse();
                }
            }
            finally { vm.Settings.IsTaskSpaceRecoveryRequired = false; window.Close(); }
        }, CancellationToken.None);
    }

    [Test]
    [Arguments(360)]
    [Arguments(1000)]
    public async Task Diagnostics_OnlySharesReviewedTextAndSupportsFolderChanges(int width)
    {
        var builder = Environment.GetEnvironmentVariable("UNLIMOTION_RENDER_SETTINGS_ICON") == "1"
            ? typeof(EmojiTitleTestAppBuilder) : typeof(App);
        await using var session = SafeHeadlessUnitTestSession.StartNew(builder);
        await session.DispatchAsync(async () =>
        {
            using var context = TestMainWindowContext.Create(TimeSpan.Zero);
            var root = Directory.CreateTempSubdirectory();
            var folder = Path.Combine(root.FullName, "selected");
            string? picked = null, saved = null, opened = null, shared = null;
            var journal = new LocalDiagnostics(root.FullName, value => saved = value);
            var view = new SettingsControl
            {
                Diagnostics = journal,
                DataContext = context.MainWindowViewModel.Settings,
                PickFolder = () => Task.FromResult(picked),
                OpenFolder = value => { opened = value; return Task.FromResult(true); },
                ShareReport = value => { shared = value; return Task.FromResult(true); }
            };
            var window = CreateWindow(view);
            window.Width = width;
            window.Show();
            try
            {
                var report = FindControlByAutomationId<TextBox>(view, "DiagnosticsReport");
                await Press("Preview");
                await Assert.That(report.IsEffectivelyVisible).IsFalse();
                await Press("Pick");
                await Assert.That(saved).IsNull();
                picked = folder;
                await Press("Pick");
                await Assert.That(saved).IsEqualTo(folder);
                await Press("Open");
                await Assert.That(opened).IsEqualTo(folder);
                journal.Append(LocalDiagnostics.Format(ErrorArea.Connect, new TimeoutException("secret")));
                await Press("Preview");
                await Assert.That(report.IsEffectivelyVisible).IsTrue();
                await Assert.That(report.IsReadOnly).IsTrue();
                await Assert.That(report.Text!).Contains("Connect Timeout");
                await Press("Cancel");
                await Assert.That(report.IsEffectivelyVisible).IsFalse();
                await Assert.That(shared).IsNull();
                await Press("Preview");
                var original = report.Text;
                journal.Append(LocalDiagnostics.Format(ErrorArea.Storage, new IOException("private")));
                await Press("Share");
                await Assert.That(shared).IsEqualTo(original);
                await Press("Reset");
                await Assert.That(saved).IsEqualTo("");
                await Assert.That(report.IsEffectivelyVisible).IsFalse();
                await Assert.That(journal.Folder).IsEqualTo(root.FullName);
                await Assert.That(new LocalDiagnostics(root.FullName, _ => { }, folder).Preview()).Contains("Storage Storage");
            }
            finally { window.Close(); root.Delete(true); }

            async Task Press(string action)
            {
                var button = FindControlByAutomationId<Button>(view, "Diagnostics" + action);
                window.UpdateLayout();
                button.BringIntoView();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                await Assert.That(button.IsEffectivelyVisible && button.IsEffectivelyEnabled).IsTrue();
                if (action == "Share") SaveConnectFrame(window, $"diagnostics-{width}");
                Click(window, button);
                await Assert.That(await TestHelpers.WaitUntilAsync(
                    () => button.IsEffectivelyEnabled, TimeSpan.FromSeconds(5))).IsTrue();
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
            }
        }, CancellationToken.None);
    }

    [Test]
    [Arguments(360)]
    [Arguments(1000)]
    public async Task RepositoryConnectionProgress_StaysVisibleUntilLocalListAndRetriesOnlyFailedStage(int width)
    {
        var builder = Environment.GetEnvironmentVariable("UNLIMOTION_RENDER_SETTINGS_ICON") == "1"
            ? typeof(EmojiTitleTestAppBuilder) : typeof(App);
        await using var session = SafeHeadlessUnitTestSession.StartNew(builder);
        await session.DispatchAsync(async () =>
        {
            using var context = TestMainWindowContext.Create(TimeSpan.Zero);
            var vm = context.MainWindowViewModel;
            var settings = vm.Settings;
            var screen = new MainScreen { DataContext = vm };
            var window = CreateWindow(screen);
            window.Width = width;
            window.Show();
            try
            {
                settings.GitBackupEnabled = true;
                settings.GitRemoteUrl = "https://example.invalid/test.git";
                settings.GitUserName = "fixture";
                settings.GitPassword = "fixture";
                var initial = new TaskCompletionSource<BackupRepositoryConnectPreview>();
                var transfer = new TaskCompletionSource();
                var load = new TaskCompletionSource();
                var attempts = 0;
                var transfers = 0;
                var loads = 0;
                var connection = new RepositoryConnection(settings,
                    () => { attempts++; return initial.Task; },
                    _ => { transfers++; return transfer.Task; },
                    () => { loads++; return loads == 1 ? load.Task : Task.CompletedTask; },
                    (_, _) => throw new InvalidOperationException(), () => throw new InvalidOperationException(),
                    _ => { }, _ => { });
                Task? pending = null;
                settings.CloneCommand = settings.GuardSourceCommand(
                    ReactiveUI.ReactiveCommand.Create(() => { pending = connection.StartAsync(); }),
                    () => settings.CanConnectRepository);
                vm.OpenSettings();
                Dispatcher.UIThread.RunJobs();
                var bar = FindControlByAutomationId<ProgressBar>(screen, "RepositoryConnectionProgress");
                var panel = FindControlByAutomationId<Border>(screen, "SettingsBusyStatus");
                var button = FindControlByAutomationId<Button>(screen, "ConnectRepositoryButton");
                var originalLabel = button.Content?.ToString();
                await PressConnect();
                var first = pending!;
                await CheckStage(RepositoryConnectionStage.Checking);
                await connection.StartAsync();
                await Assert.That(attempts).IsEqualTo(1);
                initial.SetException(new IOException("Offline"));
                await first;
                Dispatcher.UIThread.RunJobs();
                await Assert.That(settings.BackupConnectionState).IsEqualTo(BackupStatusState.Error);
                await Assert.That(bar.IsEffectivelyVisible).IsFalse();
                await Assert.That(settings.IsSourceMutationBlocked).IsFalse();
                await Assert.That(settings.CanConnectRepository).IsTrue();
                await Assert.That(button.IsEffectivelyEnabled).IsTrue();
                await Assert.That(button.Content?.ToString()).IsNotEqualTo(originalLabel);
                initial = new();
                await PressConnect();
                var retry = pending!;
                initial.SetResult(new(BackupRepositoryConnectAction.PullExistingRepository, false, true, true, "local", "remote"));
                await CheckStage(RepositoryConnectionStage.Receiving);
                transfer.SetResult();
                await CheckStage(RepositoryConnectionStage.Loading);
                load.SetException(new IOException("Read failed"));
                await retry;
                Dispatcher.UIThread.RunJobs();
                await Assert.That(settings.BackupConnectionState).IsEqualTo(BackupStatusState.Error);
                await Assert.That(button.Content?.ToString()).IsEqualTo(
                    Unlimotion.ViewModel.Localization.Localization.Get("RetryRepositoryList"));
                await PressConnect();
                await pending!;
                Dispatcher.UIThread.RunJobs();
                await Assert.That(attempts).IsEqualTo(2);
                await Assert.That(transfers).IsEqualTo(1);
                await Assert.That(loads).IsEqualTo(2);
                await Assert.That(settings.BackupConnectionState).IsEqualTo(BackupStatusState.Connected);
                await Assert.That(bar.IsEffectivelyVisible).IsFalse();
                await Assert.That(settings.IsSourceMutationBlocked).IsFalse();

                async Task PressConnect()
                {
                    window.UpdateLayout();
                    button.BringIntoView();
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    await Assert.That(button.IsEffectivelyEnabled).IsTrue();
                    var previous = pending;
                    SaveConnectFrame(window, $"repository-{width}-{attempts}");
                    Click(window, button);
                    await Assert.That(ReferenceEquals(previous, pending)).IsFalse();
                }

                async Task CheckStage(RepositoryConnectionStage stage)
                {
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    await Assert.That(settings.ConnectionStage).IsEqualTo(stage);
                    await Assert.That(panel.IsEffectivelyVisible && bar.IsEffectivelyVisible && bar.IsIndeterminate).IsTrue();
                    await Assert.That(button.IsEffectivelyEnabled).IsFalse();
                    await Assert.That(FindControlByAutomationId<TextBlock>(screen, "BackupStatusText").IsVisible).IsFalse();
                    await Assert.That(AutomationProperties.GetName(panel)).IsEqualTo(settings.SourceBusyStatusText);
                    await Assert.That(bar.Bounds.Width > 0 && bar.Bounds.Width <= width).IsTrue();
                    SaveConnectFrame(window, $"repository-{width}-{stage}");
                }
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Test]
    [Arguments(320, false, 1d)]
    [Arguments(680, true, 1.5d)]
    [Arguments(1440, true, 1d)]
    public async Task SettingsDuringLoading_FitsWindowAndKeepsCloseReachable(int width, bool dark, double scale)
    {
        var builder = Environment.GetEnvironmentVariable("UNLIMOTION_RENDER_SETTINGS_ICON") == "1"
            ? typeof(EmojiTitleTestAppBuilder) : typeof(App);
        await using var session = SafeHeadlessUnitTestSession.StartNew(builder);
        await session.DispatchAsync(async () =>
        {
            using var context = TestMainWindowContext.Create(TimeSpan.Zero);
            var vm = context.MainWindowViewModel;
            var previousTheme = Application.Current!.RequestedThemeVariant;
            var previousFontSize = Application.Current.Resources["AppFontSize"];
            Application.Current.RequestedThemeVariant = dark ? ThemeVariant.Dark : ThemeVariant.Light;
            Application.Current.Resources["AppFontSize"] = 12d * scale;
            var screen = new MainScreen { DataContext = vm };
            var window = CreateWindow(screen);
            window.Width = width;
            window.Show();
            try
            {
                SetTasksLoading(vm, true);
                Dispatcher.UIThread.RunJobs();
                var settingsButton = FindControlByAutomationId<Button>(screen, "GlobalSettingsButton");
                var buttonPoint = settingsButton.TranslatePoint(default, window)!.Value;
                await Assert.That(buttonPoint.X >= 0 && buttonPoint.X + settingsButton.Bounds.Width <= width).IsTrue();
                SaveConnectFrame(window, $"settings-{width}-before-click");
                Click(window, settingsButton);
                SaveConnectFrame(window, $"settings-{width}-after-click");
                await Assert.That(vm.IsSettingsOpen).IsTrue();
                var close = FindControlByAutomationId<Button>(screen, "GlobalSettingsCloseButton");
                var closePoint = close.TranslatePoint(default, window)!.Value;
                await Assert.That(closePoint.X >= 0 && closePoint.X + close.Bounds.Width <= width).IsTrue();
                await Assert.That(FindControlByAutomationId<Border>(screen, "SettingsBusyStatus").IsEffectivelyVisible).IsTrue();
                SaveConnectFrame(window, $"settings-{width}-{(dark ? "dark" : "light")}-{scale * 100:0}");
                Click(window, close);
                await Assert.That(FindControlByAutomationId<Grid>(screen, "TasksLoadingOverlay").IsEffectivelyVisible).IsTrue();
            }
            finally
            {
                SetTasksLoading(vm, false);
                window.Close();
                Application.Current.RequestedThemeVariant = previousTheme;
                Application.Current.Resources["AppFontSize"] = previousFontSize;
            }
        }, CancellationToken.None);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SettingsConnectCommand_ShowsOverlayUntilCompletion(bool fail)
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            using var context = TestMainWindowContext.Create(TimeSpan.Zero);
            var vm = context.MainWindowViewModel;
            var settings = vm.Settings;
            var path = Path.Combine(Path.GetTempPath(), $"connect-overlay-{Guid.NewGuid():N}");
            using var factory = new SettingsViewModelTests.RecordingTaskStorageFactory(
                path, new System.Collections.Concurrent.ConcurrentQueue<string>());
            var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            var entered = false;
            factory.BeforeSwitchAsync = async () =>
            {
                entered = true;
                await release.Task;
                if (fail) throw new InvalidOperationException("Simulated connection failure");
            };
            settings.TaskStoragePath = path;
            using var commands = SettingsViewModelTests.ConfigureAppSettingsCommands(
                settings, context.Configuration, new SettingsViewModelTests.FakeRemoteBackupService(), factory);
            var view = new MainScreen { DataContext = vm };
            var window = CreateWindow(view);
            window.Show();
            Dispatcher.UIThread.RunJobs();
            Click(window, FindControlByAutomationId<Button>(view, "GlobalSettingsButton"));
            Dispatcher.UIThread.RunJobs();
            var connectButton = FindControlByAutomationId<Button>(view, "ConnectLocalStorageButton");
            var overlay = FindControlByAutomationId<Grid>(view, "TaskSpaceSwitchOverlay");
            var spinner = FindControlByAutomationId<SeamlessLoadingIndicator>(view, "TaskSpaceSwitchProgress");
            try
            {
                settings.IsTaskSpaceSwitching = true;
                settings.ConnectCommand!.Execute(null);
                Dispatcher.UIThread.RunJobs();
                await Assert.That(entered).IsFalse();
                await Assert.That(settings.IsTaskSpaceSwitching).IsTrue();
                settings.IsTaskSpaceSwitching = false;
                Dispatcher.UIThread.RunJobs();
                await Assert.That(connectButton.Command == settings.ConnectCommand).IsTrue();
                connectButton.Command!.Execute(connectButton.CommandParameter);
                await Assert.That(WaitFor(() => entered)).IsTrue();
                await Assert.That(overlay.IsEffectivelyVisible).IsTrue();
                await Assert.That(spinner.IsEffectivelyVisible).IsTrue();
                SaveConnectFrame(window, fail ? "error-pending" : "loading");
                var callbackRan = false;
                Dispatcher.UIThread.Post(() => callbackRan = true);
                await Assert.That(WaitFor(() => callbackRan)).IsTrue();
                release.TrySetResult();
                await Assert.That(WaitFor(() => settings.StorageConnectionState != SettingsConnectionState.Connecting &&
                    !overlay.IsVisible)).IsTrue();
                await Assert.That(settings.StorageConnectionState).IsEqualTo(
                    fail ? SettingsConnectionState.Error : SettingsConnectionState.Connected);
                await Assert.That(spinner.IsEffectivelyVisible).IsFalse();
                SaveConnectFrame(window, fail ? "error" : "connected");
            }
            finally
            {
                release.TrySetResult();
                WaitFor(() => settings.StorageConnectionState != SettingsConnectionState.Connecting);
                window.Close();
            }
        }, CancellationToken.None);
    }

    private static void SaveConnectFrame(Window window, string state)
    {
        var directory = Environment.GetEnvironmentVariable("UNLIMOTION_CONNECT_EVIDENCE");
        if (string.IsNullOrEmpty(directory)) return;
        using var frame = window.CaptureRenderedFrame();
        if (frame == null) { Console.WriteLine("Connect screenshot unavailable in headless renderer."); return; }
        Directory.CreateDirectory(directory);
        frame.Save(Path.Combine(directory, $"connect-{state}.png"));
    }

    [Test]
    public async Task MainScreen_ShowsOneFullWidthLoadingStatus_ThroughCacheAndSpaceSwitch()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            var vm = fixture.MainWindowViewModelTest;
            var view = new MainScreen { DataContext = vm };
            var window = CreateWindow(view);
            try
            {
                window.Width = 390;
                window.RequestedThemeVariant = ThemeVariant.Dark;
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var statuses = view.GetVisualDescendants().OfType<TaskLoadingStatus>().ToArray();
                var cached = FindControlByAutomationId<TaskLoadingStatus>(view, "ProvisionalTaskStatus");
                var layout = (Grid)cached.Parent!;
                var initialHeight = layout.RowDefinitions[1].ActualHeight;

                async Task<double> CheckStatus(string expected)
                {
                    Dispatcher.UIThread.RunJobs();
                    window.UpdateLayout();
                    var status = statuses.Single(x => x.IsEffectivelyVisible);
                    var animation = status.Children.OfType<SeamlessLoadingIndicator>().Single();
                    await Assert.That(AutomationProperties.GetAutomationId(animation)).IsEqualTo(expected);
                    await Assert.That(animation.IsEffectivelyVisible).IsTrue();
                    await Assert.That(status.Background).IsNull();
                    await Assert.That(status.IsHitTestVisible).IsFalse();
                    await Assert.That(animation.Bounds.Width).IsEqualTo(layout.Bounds.Width);
                    await Assert.That(animation.Bounds.Width > 0).IsTrue();
                    return animation.Bounds.Height;
                }

                SetTasksLoading(vm, true);
                var height = await CheckStatus("TasksLoadingSpinner");
                vm.IsShowingSavedView = true;
                await Assert.That(await CheckStatus("CachedTaskProgress")).IsEqualTo(height);
                await Assert.That(layout.RowDefinitions[1].ActualHeight < initialHeight).IsTrue();
                await Assert.That(string.IsNullOrWhiteSpace(cached.Message)).IsFalse();
                vm.Settings.IsTaskSpaceSwitching = true;
                await Assert.That(await CheckStatus("TaskSpaceSwitchProgress")).IsEqualTo(height);
                vm.IsShowingSavedView = false;
                await Assert.That(await CheckStatus("TaskSpaceSwitchProgress")).IsEqualTo(height);
                vm.Settings.IsTaskSpaceSwitching = false;
                SetTasksLoading(vm, false);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                await Assert.That(statuses.Any(x => x.IsEffectivelyVisible)).IsFalse();
                await Assert.That(layout.RowDefinitions[1].ActualHeight).IsEqualTo(initialHeight);
            }
            finally
            {
                window.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task MainScreen_TogglesTasksLoadingOverlay_WithLoadingState()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var vm = fixture.MainWindowViewModelTest;
                var view = new MainScreen { DataContext = vm };
                window = CreateWindow(view);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var overlay = FindControlByAutomationId<Grid>(view, "TasksLoadingOverlay");
                var spinner = FindControlByAutomationId<SeamlessLoadingIndicator>(
                    view,
                    "TasksLoadingSpinner");

                await Assert.That(overlay.IsVisible).IsFalse();
                await Assert.That(spinner.GetType().Name).IsEqualTo("SeamlessLoadingIndicator");

                SetTasksLoading(vm, true);
                var becameVisible = WaitFor(() => overlay.IsVisible && spinner.IsVisible);
                await Assert.That(becameVisible).IsTrue();

                SetTasksLoading(vm, false);
                var becameHidden = WaitFor(() => !overlay.IsVisible);
                await Assert.That(becameHidden).IsTrue();
                Dispatcher.UIThread.RunJobs();
                await Assert.That(spinner.CurrentPhase).IsEqualTo(0d);
            }
            finally
            {
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task MainScreen_Connect_KeepsUiResponsive_DuringBlockingInitialLoad()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            using var context = TestMainWindowContext.Create(TimeSpan.FromSeconds(5));
            Window? window = null;

            try
            {
                var vm = context.MainWindowViewModel;
                var view = new MainScreen { DataContext = vm };
                window = CreateWindow(view);
                window.Show();
                Dispatcher.UIThread.RunJobs();

                var overlay = FindControlByAutomationId<Grid>(view, "TasksLoadingOverlay");
                var spinner = FindControlByAutomationId<SeamlessLoadingIndicator>(
                    view,
                    "TasksLoadingSpinner");
                var connectTask = vm.Connect();

                var loadStarted = WaitFor(
                    () => overlay.IsVisible &&
                          spinner.IsVisible &&
                          !connectTask.IsCompleted,
                    timeoutMilliseconds: 2000);
                await Assert.That(loadStarted).IsTrue();

                var postedCallbackRan = false;
                Dispatcher.UIThread.Post(() => postedCallbackRan = true);

                var stayedResponsive = WaitFor(
                    () => postedCallbackRan &&
                          overlay.IsVisible &&
                          !connectTask.IsCompleted,
                    timeoutMilliseconds: 2000);
                await Assert.That(stayedResponsive).IsTrue();

                Click(window, FindControlByAutomationId<Button>(view, "GlobalSettingsButton"));
                await Assert.That(FindControlByAutomationId<Grid>(view, "GlobalSettingsOverlay").IsEffectivelyVisible).IsTrue();
                await Assert.That(connectTask.IsCompleted).IsFalse();
                Click(window, FindControlByAutomationId<Button>(view, "GlobalSettingsCloseButton"));
                await Assert.That(overlay.IsEffectivelyVisible).IsTrue();

                await connectTask;

                var finishedLoading = WaitFor(
                    () => !overlay.IsVisible && vm.taskRepository?.Tasks.Count == 1,
                    timeoutMilliseconds: 2000);
                await Assert.That(finishedLoading).IsTrue();
            }
            finally
            {
                window?.Close();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task CachedView_OpensBeforeModelsAndTransfersOnlyTheLiveSelection()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            using var fixture = new FileTaskStorageCheckpointTests.Fixture();
            using var context = TestMainWindowContext.Create(TimeSpan.Zero);
            await context.Storage.BulkInsert(Enumerable.Range(0, 80).Select(i => new TaskItem
            {
                Id = $"view-{i:000}", Title = $"Live {i:000}", IsCanBeCompleted = true,
                CreatedDateTime = DateTimeOffset.UnixEpoch.AddDays(i + 1)
            }));
            var vm = context.MainWindowViewModel;
            var preferences = StartupViewCache.Preferences(vm);
            var view = new MainScreen { DataContext = vm };
            var control = view.FindControl<MainControl>("MainControl")!;
            control.EnableRootTaskVirtualization();
            var host = new Panel { Children = { view } };
            var window = CreateWindow(host);
            window.Show();
            try
            {
                await vm.Connect();
                var tree = control.FindControl<TreeView>("AllTasksTree")!;
                await Assert.That(WaitFor(() => tree.Items.Count >= 80 && tree.GetRealizedContainers().Any(), 6000)).IsTrue();
                var scroll = tree.GetVisualDescendants().OfType<ScrollViewer>().First();
                scroll.Offset = new Vector(0, 480);
                await Assert.That(WaitFor(() => scroll.Offset.Y > 0)).IsTrue();
                Dispatcher.UIThread.RunJobs();
                var saved = control.CaptureStartupView(vm)!;
                await Assert.That(saved.Rows.Length).IsEqualTo(StartupViewCache.Limit);
                await Assert.That(saved.Rows[0].Id == ((TaskWrapperViewModel)tree.Items[0]!).Id).IsFalse();
                await Assert.That(saved.Preferences).IsEqualTo(preferences);
                var checkpoint = Path.Combine(fixture.Cache, "graph");
                var cache = new StartupViewCache(checkpoint, "A");
                saved.Rows[1] = saved.Rows[1] with { Title = "Old title" };
                cache.Write(saved with { Details = false, Selection = saved.Rows[1] });
                var copy = cache.Read(preferences)!;
                await Assert.That(copy.Layout).IsNotNull();
                await Assert.That(copy.Layout!.Visible.Length).IsEqualTo(9);
                await Assert.That(new StartupViewCache(checkpoint, "B").Read(preferences)).IsNull();
                await Assert.That(cache.Read("changed")).IsNull();
                var preview = control.ShowStartupView(vm, copy);
                await Assert.That(preview.SelectedItem).IsSameReferenceAs(copy.Rows[1]);
                Dispatcher.UIThread.RunJobs();
                window.UpdateLayout();
                var row = FindControlByAutomationId<Button>(preview, "StartupRow1");
                Click(window, row);
                await Assert.That(preview.Selection?.Id).IsEqualTo(copy.Rows[1].Id);
                await Assert.That(preview.Details).IsTrue();
                await Assert.That(preview.Card.GetVisualDescendants().OfType<TextBox>()
                    .Any(text => text.Text == "Old title" && text.IsEffectivelyVisible)).IsTrue();
                scroll.Offset = default;
                control.RestoreStartupView(vm, preview);
                control.HideStartupView(vm, preview);
                await Assert.That(WaitFor(() => scroll.Offset.Y > 0 && vm.DetailsAreOpen)).IsTrue();
                await Assert.That(vm.CurrentTaskItem?.Id).IsEqualTo(copy.Rows[1].Id);
                await Assert.That(vm.CurrentTaskItem?.Title == "Old title").IsFalse();
                await Assert.That(vm.DetailsAreOpen).IsTrue();
                var stale = control.ShowStartupView(vm, copy with { Details = true,
                    Selection = copy.Rows[1] with { Id = "missing" } });
                control.RestoreStartupView(vm, stale);
                Dispatcher.UIThread.RunJobs();
                await Assert.That(vm.DetailsAreOpen).IsFalse();
                control.HideStartupView(vm, stale);
                var file = Directory.GetFiles(fixture.Cache, "*.view2").Single();
                var bytes = File.ReadAllBytes(file);
                bytes[^1] ^= 1;
                File.WriteAllBytes(file, bytes);
                await Assert.That(cache.Read(preferences)).IsNull();
                cache.Write(copy);
                File.SetLastWriteTimeUtc(file, DateTime.UtcNow.AddDays(-8));
                await Assert.That(cache.Read(preferences)).IsNull();
                cache.Write(null);
                await Assert.That(File.Exists(file)).IsFalse();
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task CachedView_WrapsLongTitlesWhenEnabled()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var row = new SavedTaskRow("task-1", new string('W', 94), "", Unlimotion.Domain.TaskStatus.Prepared, [], false);
            var view = new SavedTaskView("AllTasks", "", "",
                new SavedViewFilters([], [], [], [], null, false, null, null), [row], row, false, []);
            using var context = TestMainWindowContext.Create(TimeSpan.Zero);
            var vm = context.MainWindowViewModel;
            vm.Settings.WrapTaskTitles = true;
            var preview = new StartupTaskList(view, vm);
            var window = CreateWindow(preview);
            window.Width = 360;
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                var title = preview.GetVisualDescendants().OfType<EmojiTextBlock>().First(t => t.EmojiText == row.Title);
                await Assert.That(title.Bounds.Height).IsGreaterThan(32d);
                await Assert.That(title.Bounds.Width).IsLessThan(360d);
                await Assert.That(preview.SelectedItem).IsEqualTo(row);
            }
            finally
            {
                preview.StopObservingSearch();
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task CachedView_TracksWindowThemeAfterAttachmentForListAndCard()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var row = new SavedTaskRow("task-1", "Cached task", "", Unlimotion.Domain.TaskStatus.Prepared, [], false);
            var view = new SavedTaskView("AllTasks", "", "",
                new SavedViewFilters([], [], [], [], null, false, null, null), [row], null, false, []);
            using var context = TestMainWindowContext.Create(TimeSpan.Zero);
            var vm = context.MainWindowViewModel;
            var screen = new MainScreen { DataContext = vm, Padding = new Thickness(0, 40, 0, 12) };
            var control = screen.FindControl<MainControl>("MainControl")!;
            var layout = new SavedTabLayout([true, true, true, false, false, false, false, false, false], 254, 360);
            var preview = control.ShowStartupView(vm, view with { Layout = layout });
            var overflow = control.FindControl<Button>("MainTabsOverflowButton")!;
            await Assert.That(overflow.IsVisible).IsTrue();
            await Assert.That(overflow.Margin.Left).IsEqualTo(layout.MenuLeft);
            await Assert.That(control.FindControl<TabControl>("MainTabs")!.Width).IsEqualTo(layout.Width);
            var window = CreateWindow(screen);
            window.Width = 390;
            window.RequestedThemeVariant = ThemeVariant.Dark;
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                var button = FindControlByAutomationId<Button>(preview, "StartupRow0");
                var settings = FindControlByAutomationId<Button>(screen, "GlobalSettingsButton");
                var tabs = control.FindControl<TabControl>("MainTabs")!;
                var search = screen.GetVisualDescendants().OfType<Unlimotion.Views.SearchControl.SearchBar>().First();
                await Assert.That(settings.TranslatePoint(default, window)!.Value.Y >= 40).IsTrue();
                await Assert.That(preview.TranslatePoint(default, window)!.Value.Y >
                    search.TranslatePoint(default, window)!.Value.Y).IsTrue();
                await Assert.That(preview.ActualThemeVariant).IsEqualTo(ThemeVariant.Dark);
                await Assert.That(vm.Settings.IsSourceMutationBlocked).IsTrue();
                await Assert.That(vm.IsInitialTaskLoadingOverlayVisible).IsFalse();
                await Assert.That(settings.IsEffectivelyEnabled).IsTrue();
                Click(window, button);
                await Assert.That(preview.Details).IsTrue();
                var editors = preview.Card.GetVisualDescendants().OfType<TextBox>().ToList();
                await Assert.That(editors.Count).IsEqualTo(2);
                await Assert.That(editors.All(editor => editor.IsReadOnly)).IsTrue();
                window.RequestedThemeVariant = ThemeVariant.Light;
                Dispatcher.UIThread.RunJobs();
                await Assert.That(preview.Card.ActualThemeVariant).IsEqualTo(ThemeVariant.Light);
                await Assert.That(vm.CanToggleDetails).IsTrue();
                await Assert.That(preview.TryBack()).IsTrue();
                await Assert.That(vm.CanToggleDetails).IsFalse();
                var host = screen.FindControl<Grid>("SettingsHost")!;
                await Assert.That(host.Children.Count).IsEqualTo(0);
                Click(window, settings);
                await Assert.That(vm.IsSettingsOpen).IsTrue();
                var panel = host.Children.OfType<SettingsControl>().Single();
                await Assert.That(panel.DataContext).IsSameReferenceAs(vm.Settings);
                vm.CloseSettings();
                vm.Search.SearchText = "task-1";
                await Assert.That(preview.Items.Count).IsEqualTo(1);
                vm.Search.SearchText = "Loaded";
                await Assert.That(preview.Items.Count).IsEqualTo(0);
                vm.OpenSettings();
                await vm.Connect();
                control.RestoreStartupView(vm, preview);
                control.HideStartupView(vm, preview);
                Dispatcher.UIThread.RunJobs();
                await Assert.That(vm.Search.SearchText).IsEqualTo("Loaded");
                await Assert.That(vm.IsSettingsOpen).IsTrue();
                await Assert.That(host.Children.Single()).IsSameReferenceAs(panel);
                vm.CloseSettings();
                await Assert.That(vm.Settings.IsSourceMutationBlocked).IsFalse();
                await Assert.That(window.Content).IsSameReferenceAs(screen);
                await Assert.That(control.FindControl<TabControl>("MainTabs")).IsSameReferenceAs(tabs);
                await Assert.That(FindControlByAutomationId<Button>(screen, "GlobalSettingsButton")).IsSameReferenceAs(settings);
                await Assert.That(search.IsEffectivelyVisible).IsTrue();
                await Assert.That(control.FindControl<TreeView>("AllTasksTree")!.IsEffectivelyVisible).IsTrue();
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task CachedView_RestoresLastOpenedTabAndVisitDateOnTheSameScreen()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            using var context = TestMainWindowContext.Create(TimeSpan.Zero);
            var vm = context.MainWindowViewModel;
            var date = DateTimeOffset.UtcNow.AddDays(-3);
            var item = new SavedTaskRow("task-1", "Cached task", "", Unlimotion.Domain.TaskStatus.Prepared, [], false);
            var saved = new SavedTaskView("LastOpened", "Loaded", StartupViewCache.Preferences(vm),
                new SavedViewFilters([], [], [], [], null, false, null, null), [item], item, false,
                [new SavedVisit("task-1", date), new SavedVisit("deleted", date)]);
            var screen = new MainScreen { DataContext = vm };
            var control = screen.FindControl<MainControl>("MainControl")!;
            var preview = control.ShowStartupView(vm, saved);
            var window = CreateWindow(screen);
            window.Show();
            try
            {
                Dispatcher.UIThread.RunJobs();
                Click(window, FindControlByAutomationId<Button>(preview, "StartupRow0"));
                await Assert.That(preview.Details).IsTrue();
                await Assert.That(vm.IsInitialized).IsFalse();
                await Assert.That(preview.TryBack()).IsTrue();
                await Assert.That(vm.Search.SearchText).IsEqualTo(saved.Search);
                await Assert.That(vm.LastOpenedMode).IsTrue();

                // The selected saved tab can be any list, even before the first attachment.
                var tabs = control.FindControl<TabControl>("MainTabs")!;
                var pages = tabs.Items.OfType<TabItem>().Take(8).Select(tab => (Grid)tab.Content!).ToArray();
                static Grid? Filters(Grid page) => page.Children.OfType<Grid>()
                    .SingleOrDefault(grid => grid.Classes.Contains("FilterToolbar"));
                var savedFilters = Filters(pages[7]);
                await Assert.That(savedFilters).IsNotNull();
                await Assert.That(pages.Count(page => Filters(page) != null)).IsEqualTo(1);
                await vm.Connect();
                control.RestoreStartupView(vm, preview);
                control.HideStartupView(vm, preview);
                await Assert.That(WaitFor(() => vm.LastOpenedMode && vm.LastOpenedItems.Count == 1)).IsTrue();
                await Assert.That(vm.LastOpenedItems.Single().SpecialDateTime).IsEqualTo((DateTimeOffset?)date);
                var again = control.CaptureStartupView(vm)!;
                await Assert.That(again.Tab).IsEqualTo("LastOpened");
                await Assert.That(again.Search).IsEqualTo("Loaded");
                await Assert.That(again.Rows[0].Title).IsEqualTo("Loaded task");
                await Assert.That(again.Details).IsFalse();

                tabs.SelectedIndex = 0;
                window.UpdateLayout();
                await Assert.That(WaitFor(() => Filters(pages[0]) != null)).IsTrue();
                tabs.SelectedIndex = 7;
                window.UpdateLayout();
                await Assert.That(WaitFor(() => vm.LastOpenedMode)).IsTrue();
                await Assert.That(Filters(pages[7])).IsSameReferenceAs(savedFilters);
                await Assert.That(pages.Count(page => Filters(page) != null)).IsEqualTo(2);
                await Assert.That(vm.Search.SearchText).IsEqualTo(saved.Search);
            }
            finally
            {
                window.Close();
            }
        }, CancellationToken.None);
    }

    private static Window CreateWindow(Control content)
    {
        return new Window
        {
            Width = 1200,
            Height = 800,
            Content = content
        };
    }

    private static T FindControlByAutomationId<T>(Control root, string automationId)
        where T : Control
    {
        var control = root.GetVisualDescendants()
            .OfType<T>()
            .FirstOrDefault(candidate =>
                string.Equals(
                    AutomationProperties.GetAutomationId(candidate),
                    automationId,
                    StringComparison.Ordinal));

        return control ?? throw new InvalidOperationException(
            $"Control with AutomationId '{automationId}' was not found.");
    }

    private static void SetTasksLoading(MainWindowViewModel vm, bool value)
    {
        var property = typeof(MainWindowViewModel).GetProperty(
            nameof(MainWindowViewModel.IsTasksLoading),
            BindingFlags.Instance | BindingFlags.Public);
        var setter = property?.GetSetMethod(nonPublic: true);

        if (setter == null)
        {
            throw new InvalidOperationException("Could not access MainWindowViewModel.IsTasksLoading setter.");
        }

        setter.Invoke(vm, [value]);
    }

    private static bool WaitFor(Func<bool> predicate, int timeoutMilliseconds = 2000)
    {
        return SpinWait.SpinUntil(() =>
        {
            Dispatcher.UIThread.RunJobs();
            return predicate();
        }, TimeSpan.FromMilliseconds(timeoutMilliseconds));
    }

    private sealed class ProvisionalStartupFileStorage(string tasks, string cache)
        : FileStorage(tasks, watcher: true, startupCheckpointDirectory: cache)
    {
        public Func<CancellationToken, Task>? BeforeCommit { get; set; }
        protected override Task OnCheckpointPhaseAsync(string phase, CancellationToken token) =>
            phase == "restore-before-commit" ? BeforeCommit?.Invoke(token) ?? Task.CompletedTask : Task.CompletedTask;
    }

    private sealed class TestMainWindowContext : IDisposable
    {
        private readonly string _configPath;
        private readonly IDisposable? _configurationDisposable;

        private TestMainWindowContext(
            string configPath,
            MainWindowViewModel mainWindowViewModel,
            IDisposable? configurationDisposable)
        {
            _configPath = configPath;
            MainWindowViewModel = mainWindowViewModel;
            _configurationDisposable = configurationDisposable;
        }

        public MainWindowViewModel MainWindowViewModel { get; }
        public IConfiguration Configuration { get; private init; } = null!;
        public BlockingInitialLoadStorage Storage { get; private init; } = null!;
        public UnifiedTaskStorage TaskStorage { get; private init; } = null!;

        public IConfigurationRoot ReadSavedSettings() =>
            WritableJsonConfigurationFabric.Create(_configPath, reloadOnChange: false);

        public static TestMainWindowContext Create(TimeSpan loadDelay, IStorage? fileStorage = null,
            string initialSettings = "{}")
        {
            var configPath = Path.Combine(
                Environment.CurrentDirectory,
                $"LoadingUiTests_{Guid.NewGuid():N}.json");
            File.WriteAllText(configPath, initialSettings);

            IConfigurationRoot configuration = WritableJsonConfigurationFabric.Create(configPath, reloadOnChange: false);
            var notificationManager = new NotificationManagerWrapperMock();
            var taskContext = new TaskItemViewModelContext
            {
                NotificationManager = notificationManager
            };
            var backingStorage = new BlockingInitialLoadStorage(loadDelay);
            var storage = new UnifiedTaskStorage(new TaskTreeManager(fileStorage ?? backingStorage), taskContext);
            var settings = new SettingsViewModel(configuration);
            var mainWindowViewModel = new MainWindowViewModel(
                new AppNameDefinitionService(),
                notificationManager,
                configuration,
                () => storage,
                settings);

            taskContext.MainWindow = mainWindowViewModel;

            return new TestMainWindowContext(
                configPath,
                mainWindowViewModel,
                configuration as IDisposable)
                { Configuration = configuration, Storage = backingStorage, TaskStorage = storage };
        }

        public void Dispose()
        {
            MainWindowViewModel.Dispose();
            TaskStorage.Dispose();
            _configurationDisposable?.Dispose();

            if (File.Exists(_configPath))
            {
                File.Delete(_configPath);
            }
        }
    }

    private sealed class BlockingInitialLoadStorage : IStorage
    {
        private readonly Dictionary<string, TaskItem> _tasks;
        private readonly TimeSpan _loadDelay;
        public int ConnectCallCount { get; private set; }
        public int GetAllCallCount { get; private set; }
        public TaskCompletionSource InitialReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource InitialReadGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool WaitForInitialRead { get; set; }

        public BlockingInitialLoadStorage(TimeSpan loadDelay)
        {
            _loadDelay = loadDelay;
            _tasks = new Dictionary<string, TaskItem>(StringComparer.Ordinal)
            {
                ["task-1"] = CreateTask("task-1", "Loaded task")
            };
        }

        public event EventHandler<TaskStorageUpdateEventArgs> Updating
        {
            add { }
            remove { }
        }

        public event Action<Exception?>? OnConnectionError
        {
            add { }
            remove { }
        }

        public Task<bool> Connect()
        {
            ConnectCallCount++;
            return Task.FromResult(true);
        }

        public Task Disconnect()
        {
            return Task.CompletedTask;
        }

        public async IAsyncEnumerable<TaskItem> GetAll()
        {
            GetAllCallCount++;
            if (WaitForInitialRead && GetAllCallCount == 1)
            {
                InitialReadStarted.TrySetResult();
                await InitialReadGate.Task;
            }
            Thread.Sleep(_loadDelay);

            foreach (var task in _tasks.Values)
            {
                yield return Clone(task);
            }
        }

        public Task BulkInsert(IEnumerable<TaskItem> taskItems)
        {
            foreach (var taskItem in taskItems)
            {
                _tasks[taskItem.Id ?? Guid.NewGuid().ToString("N")] = Clone(taskItem);
            }

            return Task.CompletedTask;
        }

        public Task<TaskItem?> Load(string itemId)
        {
            return Task.FromResult(
                _tasks.TryGetValue(itemId, out var task)
                    ? Clone(task)
                    : null);
        }

        public Task<bool> Remove(string itemId)
        {
            return Task.FromResult(_tasks.Remove(itemId));
        }

        public Task<TaskItem> Save(TaskItem item)
        {
            var clone = Clone(item);
            clone.Id ??= Guid.NewGuid().ToString("N");
            item.Id = clone.Id;
            _tasks[clone.Id] = clone;
            return Task.FromResult(item);
        }

        private static TaskItem CreateTask(string id, string title)
        {
            return new TaskItem
            {
                Id = id,
                Title = title,
                CreatedDateTime = DateTimeOffset.UtcNow,
                UpdatedDateTime = DateTimeOffset.UtcNow,
                ContainsTasks = new List<string>(),
                ParentTasks = new List<string>(),
                BlocksTasks = new List<string>(),
                BlockedByTasks = new List<string>(),
                IsCompleted = false,
                IsCanBeCompleted = true,
            };
        }

        private static TaskItem Clone(TaskItem task)
        {
            return new TaskItem
            {
                Id = task.Id,
                Title = task.Title,
                Description = task.Description,
                CreatedDateTime = task.CreatedDateTime,
                UpdatedDateTime = task.UpdatedDateTime,
                CompletedDateTime = task.CompletedDateTime,
                ArchiveDateTime = task.ArchiveDateTime,
                PlannedBeginDateTime = task.PlannedBeginDateTime,
                PlannedEndDateTime = task.PlannedEndDateTime,
                PlannedDuration = task.PlannedDuration,
                UnlockedDateTime = task.UnlockedDateTime,
                Repeater = task.Repeater,
                Importance = task.Importance,
                Wanted = task.Wanted,
                Version = task.Version,
                IsCompleted = task.IsCompleted,
                IsCanBeCompleted = task.IsCanBeCompleted,
                ContainsTasks = task.ContainsTasks?.ToList() ?? new List<string>(),
                ParentTasks = task.ParentTasks?.ToList() ?? new List<string>(),
                BlocksTasks = task.BlocksTasks?.ToList() ?? new List<string>(),
                BlockedByTasks = task.BlockedByTasks?.ToList() ?? new List<string>(),
            };
        }
    }
}
