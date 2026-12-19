using System;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.LogicalTree;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DynamicData;
using Newtonsoft.Json.Linq;
using Unlimotion.ViewModel;
using Unlimotion.Views;
using Unlimotion.Views.SearchControl;
using L10n = Unlimotion.ViewModel.Localization.Localization;

namespace Unlimotion.Test;

[NotInParallel("AvaloniaHeadless")]
[ParallelLimiter<SharedUiStateParallelLimit>]
public class MainControlFilterToolbarResponsiveUiTests
{
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Toolbar_EmojiInputMethod_FollowsEditingAndPreservesQuery(bool exclude)
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            await using var fixture = new MainWindowViewModelFixture();
            var vm = fixture.MainWindowViewModelTest;
            await vm.Connect();
            vm.AllTasksMode = true;
            vm.DetailsAreOpen = false;
            await PrepareEmojiFilterData(vm);
            var view = new MainControl { DataContext = vm };
            var window = CreateWindow(view, 390, 760);
            try
            {
                window.Show();
                RunLayoutJobs();
                SelectTab(view, 0);
                var (include, excluded) = FindVisibleToolbarEmojiFilterControls(FindVisibleFilterToolbar(view));
                var control = exclude ? excluded : include;
                var input = GetEmojiFilterInput(control);
                await ClickControlAsync(window, input);
                RunLayoutJobs();
                await Assert.That(input.IsReadOnly).IsTrue();
                await Assert.That(InputMethod.GetIsInputMethodEnabled(input)).IsFalse();

                await ClickControlAsync(window, input);
                RunLayoutJobs();
                await Assert.That(input.IsFocused).IsTrue();
                await Assert.That(input.IsReadOnly).IsFalse();
                await Assert.That(InputMethod.GetIsInputMethodEnabled(input)).IsTrue();
                TypeText(window, "library");
                RunLayoutJobs();
                await ClickControlAsync(window, input);
                RunLayoutJobs();
                await Assert.That(input.Text).IsEqualTo("library");
                await Assert.That(GetEmojiFilterListItems(GetEmojiFilterList(control)).Count).IsEqualTo(1);

                PressKey(window, Key.Escape, PhysicalKey.Escape);
                PressKey(window, Key.Escape, PhysicalKey.Escape);
                RunLayoutJobs();
                await Assert.That(input.IsReadOnly).IsTrue();
                await Assert.That(InputMethod.GetIsInputMethodEnabled(input)).IsFalse();
            }
            finally { window.Close(); }
        }, CancellationToken.None);
    }

    [Test]
    [Unlimotion.Testing.FreshTestProcess]
    [Arguments(false)]
    [Arguments(true)]
    public Task Toolbar_EmojiFilters_TitleInputCreatesNewFilterAndPreservesOtherSelections(bool exclude) =>
        AssertEmojiTitleInputUpdatesFiltersAsync(exclude, "🧭", "🫶", "title");

    [Test]
    [Unlimotion.Testing.FreshTestProcess]
    [Arguments(false)]
    [Arguments(true)]
    public Task Toolbar_EmojiFilters_ExistingTaskWizardToJellyfish_RemainsSelectable(bool exclude) =>
        AssertEmojiTitleInputUpdatesFiltersAsync(exclude, "🧙‍♂️", "🪼", "jellyfish");

    private static async Task AssertEmojiTitleInputUpdatesFiltersAsync(
        bool exclude, string originalEmoji, string replacementEmoji, string capturePrefix)
    {
        if (await RenderedTestProcess.RunIfNeededAsync()) return;
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(EmojiTitleTestAppBuilder));
        await session.DispatchAsync(async () =>
        {
            ApplyApplicationFontResources(AppearanceSettings.DefaultFontSize);
            await using var fixture = new MainWindowViewModelFixture();
            Window? window = null;
            try
            {
                var vm = fixture.MainWindowViewModelTest;
                // Seed before Connect so readiness does not depend on several unrelated live edits.
                foreach (var (id, initialTitle) in new[]
                {
                    (MainWindowViewModelFixture.RootTask2Id, $"{originalEmoji} Проект"),
                    (MainWindowViewModelFixture.RootTask3Id, $"{originalEmoji} Другой проект"),
                    (MainWindowViewModelFixture.RootTask4Id, "🧪 Независимый проект")
                })
                {
                    var path = System.IO.Path.Combine(fixture.DefaultTasksFolderPath, id);
                    var json = JObject.Parse(System.IO.File.ReadAllText(path));
                    json["Title"] = initialTitle;
                    System.IO.File.WriteAllText(path, json.ToString());
                }
                await vm.Connect();
                await SealControlledSourceSaves(vm);
                vm.AllTasksMode = true;
                vm.DetailsAreOpen = true;
                var parent = TestHelpers.SetCurrentTask(vm, MainWindowViewModelFixture.RootTask2Id);
                var diskBefore = System.IO.File.ReadAllText(System.IO.Path.Combine(fixture.DefaultTasksFolderPath, parent.Id));
                var view = new MainControl { DataContext = vm };
                window = CreateWindow(view, 1400, 900);
                window.Show();
                ArrangeEmojiTitleWindow(window, view);
                SelectTab(view, 0);
                var controls = FindVisibleToolbarEmojiFilterControls(FindVisibleFilterToolbar(view));
                var control = exclude ? controls.ExcludeControl : controls.IncludeControl;
                var filters = exclude ? vm.EmojiExcludeFilters : vm.EmojiFilters;
                if (!WaitFor(() => filters.Any(filter => filter.Emoji == "🧪") &&
                    filters.Any(filter => filter.Emoji == originalEmoji)))
                    throw new InvalidOperationException("Emoji fixture filters: " + string.Join(", ", filters.Select(filter => $"{filter.Emoji}:{filter.Title}")));
                var independent = filters.Single(filter => filter.Emoji == "🧪");
                independent.ShowTasks = true;
                await OpenEmojiTitlePopupAsync(window, view, control);
                SaveEmojiDiagnosticFrame(window, $"{capturePrefix}-{exclude}-before");
                var child = TestHelpers.GetTask(vm, MainWindowViewModelFixture.SubTask22Id);
                var previousEmoji = originalEmoji;
                var changeIndex = 0;
                foreach (var emoji in new[] { replacementEmoji, "🐦‍🔥", "", originalEmoji })
                {
                    changeIndex++;
                    if (IsEmojiDropDownOpen(control))
                    {
                        await Assert.That(GetEmojiFilterInput(control).Focus()).IsTrue();
                        PressKey(window, Key.Escape, PhysicalKey.Escape);
                        await Assert.That(await WaitForEmojiTitleRenderAsync(window, view,
                            () => !IsEmojiDropDownOpen(control))).IsTrue();
                    }
                    var title = view.GetVisualDescendants().OfType<TextBox>()
                        .Single(candidate => AutomationProperties.GetAutomationId(candidate) == "CurrentTaskTitleTextBox");
                    await Assert.That(title.Focus()).IsTrue();
                    title.SelectAll();
                    TypeText(window, $"{emoji} Проект");
                    await Assert.That(parent.Title).IsEqualTo($"{emoji} Проект");
                    await OpenEmojiTitlePopupAsync(window, view, control);
                    ArrangeEmojiTitleWindow(window, view);
                    var list = GetEmojiFilterList(control);
                    if (emoji.Length > 0)
                    {
                        await Assert.That(WaitFor(() => GetEmojiFilterListItems(list).Any(filter => filter.Emoji == emoji))).IsTrue();
                        await Assert.That(await WaitForEmojiTitleRenderAsync(window, view,
                                () => GetVisibleEmojiItemTexts(list).Contains(emoji)))
                            .IsTrue().Because($"Transition {changeIndex}, exclude={exclude}, emoji='{emoji}', " +
                                $"popup={IsEmojiDropDownOpen(control)}, list={list.Bounds}, " +
                                $"visible=[{string.Join(", ", GetVisibleEmojiItemTexts(list))}]");
                    }
                    if (previousEmoji.Length > 0 && previousEmoji != originalEmoji)
                        await Assert.That(GetEmojiFilterListItems(list).Any(filter => filter.Emoji == previousEmoji)).IsFalse();
                    await Assert.That(GetEmojiFilterListItems(list).Any(filter => filter.Emoji == originalEmoji)).IsTrue();
                    SaveEmojiDiagnosticFrame(window, $"{capturePrefix}-{exclude}-{changeIndex}-after");
                    if (emoji.Length > 0)
                    {
                        var updated = filters.Single(filter => filter.Emoji == emoji);
                        list.SelectedItem = updated;
                        list.Focus();
                        PressKey(window, Key.Space, PhysicalKey.Space);
                        await Assert.That(updated.ShowTasks).IsTrue();
                        await Assert.That(child.GetAllEmoji).Contains(emoji);
                    }
                    await Assert.That(independent.ShowTasks).IsTrue();
                    var expectedVisible = emoji.Length > 0 ? !exclude : exclude;
                    var visibleIds = GetEmojiTitleProjectedIds(vm.CurrentAllTasksItems);
                    await Assert.That(visibleIds.Contains(parent.Id)).IsEqualTo(expectedVisible);
                    await Assert.That(visibleIds.Contains(child.Id)).IsEqualTo(expectedVisible);
                    await Assert.That(IsEmojiDropDownOpen(control)).IsTrue();
                    list.Focus();
                    PressKey(window, Key.Escape, PhysicalKey.Escape);
                    await Assert.That(WaitFor(() => !IsEmojiDropDownOpen(control))).IsTrue();
                    foreach (var root in vm.CurrentAllTasksItems) root.IsExpanded = true;
                    await Task.Yield();
                    ArrangeEmojiTitleWindow(window, view);
                    var tree = view.FindControl<TreeView>("AllTasksTree")!;
                    bool IsRendered(string id) => tree.GetVisualDescendants().OfType<TreeViewItem>()
                        .Any(item => item.IsVisible && item.DataContext is TaskWrapperViewModel wrapper && wrapper.Id == id);
                    await Assert.That(await WaitForEmojiTitleRenderAsync(window, view,
                        () => IsRendered(parent.Id) == expectedVisible &&
                            IsRendered(child.Id) == expectedVisible)).IsTrue();
                    SaveEmojiDiagnosticFrame(window, $"{capturePrefix}-{exclude}-{changeIndex}-selected");
                    await Assert.That(System.IO.File.ReadAllText(System.IO.Path.Combine(fixture.DefaultTasksFolderPath, parent.Id)))
                        .IsEqualTo(diskBefore);
                    previousEmoji = emoji;
                }
            }
            finally
            {
                window?.Close();
            }
        }, CancellationToken.None);
    }

    private static HashSet<string> GetEmojiTitleProjectedIds(IEnumerable<TaskWrapperViewModel> roots)
    {
        var ids = new HashSet<string>();
        var pending = new Stack<TaskWrapperViewModel>(roots);
        while (pending.TryPop(out var task))
        {
            if (!ids.Add(task.Id)) continue;
            foreach (var child in task.SubTasks) pending.Push(child);
        }
        return ids;
    }

    private static void ArrangeEmojiTitleWindow(Window window, MainControl view)
    {
        var size = new Size(1400, 900);
        window.Measure(size);
        window.Arrange(new Rect(size));
        view.Measure(size);
        view.Arrange(new Rect(size));
        // Render can enqueue layout work (including the popup's virtualized rows).
        // Stabilize both queues as HeadlessWindowExtensions does for input/frame capture.
        for (var i = 0; i < 10; i++)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
            if (!Dispatcher.UIThread.HasJobsWithPriority(DispatcherPriority.SystemIdle)) break;
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static Task<bool> WaitForEmojiTitleRenderAsync(Window window, MainControl view, Func<bool> predicate) =>
        TestHelpers.WaitUntilAsync(() =>
        {
            ArrangeEmojiTitleWindow(window, view);
            return predicate();
        }, TimeSpan.FromSeconds(2));

    private static async Task OpenEmojiTitlePopupAsync(
        Window window, MainControl view, EmojiFilterMultiSelectSearchBox control)
    {
        // Use the normal keyboard route after editing; a popup must be open before
        // checking its rows, independent of pointer coordinates from prior UI tests.
        ArrangeEmojiTitleWindow(window, view);
        await Assert.That(IsEmojiDropDownOpen(control)).IsFalse();
        await Assert.That(GetEmojiFilterInput(control).Focus()).IsTrue();
        PressKey(window, Key.Enter, PhysicalKey.Enter);
        await Assert.That(await WaitForEmojiTitleRenderAsync(window, view,
            () => IsEmojiDropDownOpen(control))).IsTrue();
    }

    [Test]
    [Unlimotion.Testing.FreshTestProcess]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Toolbar_EmojiFilters_AllToggle_WithReentrantSourceUpdate_KeepsCollectionConsistent(bool exclude)
    {
        if (await RenderedTestProcess.RunIfNeededAsync()) return;
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(EmojiTitleTestAppBuilder));
        await session.DispatchAsync(async () =>
        {
            ApplyApplicationFontResources(AppearanceSettings.DefaultFontSize);
            var fixture = CreateControlledEmojiFixture();
            Window? window = null;
            INotifyCollectionChanged? collection = null;
            NotifyCollectionChangedEventHandler? onChanged = null;
            var armed = false;
            var injected = false;
            try
            {
                var vm = fixture.MainWindowViewModelTest;
                var probe = new RootNotificationProbe();
                vm.RootCollectionFactory = () => probe;
                vm.RootDeliveryTrace = probe.TraceBatch;
                await vm.Connect();
                await SealControlledSourceSaves(vm);
                vm.AllTasksMode = true;
                vm.DetailsAreOpen = false;
                await PrepareEmojiFilterData(vm);
                var controlledSources = ControlledEmojiTitles.Select(row => TestHelpers.GetTask(vm, row.TaskId)).ToArray();
                var sourceTask = TestHelpers.GetTask(vm, MainWindowViewModelFixture.RootTask6Id);
                collection = vm.CurrentAllTasksItems;
                onChanged = (_, change) =>
                {
                    TestExecutionTrace.Write("emoji-collection", "CurrentAllTasksItems", change.Action.ToString(),
                        details: new { change.NewStartingIndex, change.OldStartingIndex, uiThread = Dispatcher.UIThread.CheckAccess() });
                    if (!armed || injected) return;
                    injected = true;
                    // Deliver an upstream task update at the collection notification boundary.
                    // The test never changes the bound collection directly.
                    sourceTask.Title = "🧪 Controlled source update";
                };
                collection.CollectionChanged += onChanged;
                var view = new MainControl { DataContext = vm };
                window = CreateWindow(view, 390, 760);
                window.Show();
                RunLayoutJobs();
                SelectTab(view, 0);
                var controls = FindVisibleToolbarEmojiFilterControls(FindVisibleFilterToolbar(view));
                var control = exclude ? controls.ExcludeControl : controls.IncludeControl;
                // Establish the actual input target after layout, independent of pointer
                // state left by earlier sessions in the full suite.
                RenderEmojiToggleWindow(window, view);
                await Assert.That(GetEmojiFilterInput(control).Focus()).IsTrue();
                PressKey(window, Key.Enter, PhysicalKey.Enter);
                await Assert.That(await TestHelpers.WaitUntilAsync(() =>
                {
                    RenderEmojiToggleWindow(window, view);
                    var popupList = GetEmojiFilterList(control);
                    return IsEmojiDropDownOpen(control) && popupList.IsVisible &&
                        popupList.Bounds.Width > 0 && popupList.Bounds.Height > 0;
                }, TimeSpan.FromSeconds(2))).IsTrue();
                var list = GetEmojiFilterList(control);
                var all = GetEmojiFilterListItems(list)[0];
                list.SelectedItem = all;
                RenderEmojiToggleWindow(window, view);
                SaveEmojiDiagnosticFrame(window, $"{exclude}-before");
                await Assert.That(list.Focus()).IsTrue();
                await Assert.That(ReferenceEquals(list.SelectedItem, all)).IsTrue();
                var filtersAtToggle = (exclude ? vm.EmojiExcludeFilters : vm.EmojiFilters).ToArray();
                await AssertControlledEmojiSourceAsync(vm, controlledSources, changed: false);
                await Assert.That(filtersAtToggle.Select(filter => filter.Emoji).SequenceEqual(
                    new[] { "", "🚀", "🧰", "🧪", "📚", "❌", "🔧", "✅" })).IsTrue();
                TestExecutionTrace.Write("emoji-state", "before-toggle", "observed", details: new
                {
                    all.ShowTasks,
                    popupOpen = IsEmojiDropDownOpen(control),
                    list.IsFocused,
                    listBounds = list.Bounds.ToString(),
                    filters = filtersAtToggle.Select(filter => new { filter.Emoji, filter.ShowTasks }).ToArray()
                });
                armed = true;
                PressKey(window, Key.Space, PhysicalKey.Space);
                RunLayoutJobs();
                await Assert.That(injected).IsTrue();
                TestExecutionTrace.Write("emoji-state", "after-toggle", "observed", details: new { all.ShowTasks, originalFilters = filtersAtToggle.Select(filter => new { filter.Emoji, filter.ShowTasks }).ToArray(), currentFilters = (exclude ? vm.EmojiExcludeFilters : vm.EmojiFilters).Select(filter => new { filter.Emoji, filter.ShowTasks }).ToArray() });
                // The removed group may disappear before the All handler takes its snapshot.
                // The user-visible contract applies to every surviving filter, not the retired object.
                await Assert.That((exclude ? vm.EmojiExcludeFilters : vm.EmojiFilters).All(filter => filter.ShowTasks)).IsTrue();
                await Assert.That((exclude ? vm.EmojiExcludeFilters : vm.EmojiFilters).Any(filter => filter.Emoji == "❌")).IsFalse();
                await AssertControlledEmojiSourceAsync(vm, controlledSources, changed: true);
                await Assert.That((exclude ? vm.EmojiExcludeFilters : vm.EmojiFilters)
                    .Select(filter => filter.Emoji).SequenceEqual(
                        new[] { "", "🚀", "🧰", "🧪", "📚", "🔧", "✅" })).IsTrue();
                RenderEmojiToggleWindow(window, view);
                SaveEmojiDiagnosticFrame(window, $"{exclude}-after");
                await Assert.That(IsEmojiDropDownOpen(control)).IsTrue();
                await Assert.That(vm.CurrentAllTasksItems.Select(item => item.TaskItem.Id).Distinct().Count())
                    .IsEqualTo(vm.CurrentAllTasksItems.Count);
                await Assert.That(ReferenceEquals(list.SelectedItem, all)).IsTrue();
                var tree = view.FindControl<TreeView>("AllTasksTree")!;
                await Assert.That(tree.Items.Count).IsEqualTo(vm.CurrentAllTasksItems.Count);
                TestExecutionTrace.Write("emoji-reference", "after-toggle", "observed", details: new
                {
                    exclude,
                    ids = vm.CurrentAllTasksItems.Select(item => item.TaskItem.Id).ToArray(),
                    sources = vm.EmojiFilters.Select(filter => new { filter.Emoji, filter.ShowTasks, id = filter.Source?.Id }).ToArray()
                });
                if (!exclude)
                {
                    await Assert.That(vm.CurrentAllTasksItems.Any(item => item.TaskItem.Id == MainWindowViewModelFixture.RootTask2Id)).IsTrue();
                    await Assert.That(vm.CurrentAllTasksItems.Select(item => item.TaskItem.Id).OrderBy(id => id)
                        .SequenceEqual(ControlledEmojiTitles.Where(row => row.TaskId != MainWindowViewModelFixture.RootTask6Id)
                            .Select(row => row.TaskId).OrderBy(id => id))).IsTrue();
                    await Assert.That(tree.ContainerFromIndex(0)).IsNotNull();
                }
                else
                {
                    await Assert.That(vm.CurrentAllTasksItems.Any(item =>
                        ControlledEmojiTitles.Take(6).Any(row => row.TaskId == item.TaskItem.Id))).IsFalse();
                }
                for (var index = 0; index < vm.CurrentAllTasksItems.Count; ++index)
                {
                    if (tree.ContainerFromIndex(index) is TreeViewItem container)
                        await Assert.That(ReferenceEquals(container.DataContext, vm.CurrentAllTasksItems[index])).IsTrue();
                }
                PressKey(window, Key.Space, PhysicalKey.Space);
                RunLayoutJobs();
                await Assert.That((exclude ? vm.EmojiExcludeFilters : vm.EmojiFilters).All(filter => !filter.ShowTasks)).IsTrue();
                await AssertControlledEmojiSourceAsync(vm, controlledSources, changed: true);
                PressKey(window, Key.Escape, PhysicalKey.Escape);
                RunLayoutJobs();
                await Assert.That(IsEmojiDropDownOpen(control)).IsFalse();
                probe.RecordQuiescentSnapshot(vm.CurrentAllTasksItems);
                await probe.AssertUiDeliveryAsync();
            }
            finally
            {
                if (collection != null && onChanged != null) collection.CollectionChanged -= onChanged;
                try { window?.Close(); }
                finally { await fixture.CleanTasksAsync(); }
            }
        }, CancellationToken.None);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Toolbar_EmojiFilters_SourceAddsRemovesAndEmpties_KeepPopupUsable(bool exclude)
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;
            TaskItemViewModel[]? sourceItems = null;
            Exception? scenarioFailure = null;
            try
            {
                var vm = fixture.MainWindowViewModelTest;
                await vm.Connect();
                await SealControlledSourceSaves(vm);
                vm.AllTasksMode = true;
                vm.DetailsAreOpen = false;
                await PrepareEmojiFilterData(vm);
                var view = new MainControl { DataContext = vm };
                window = CreateWindow(view, 390, 760);
                window.Show();
                RunLayoutJobs();
                SelectTab(view, 0);
                var controls = FindVisibleToolbarEmojiFilterControls(FindVisibleFilterToolbar(view));
                var control = exclude ? controls.ExcludeControl : controls.IncludeControl;
                await ClickControlAsync(window, GetEmojiFilterInput(control));
                var list = GetEmojiFilterList(control);
                var all = GetEmojiFilterListItems(list)[0];
                list.SelectedItem = all;
                list.Focus();
                TestHelpers.GetTask(vm, MainWindowViewModelFixture.RootTask6Id).Title = "🧬 New source group";
                await Assert.That(WaitFor(() => GetEmojiFilterListItems(list).Any(filter => filter.Emoji == "🧬"))).IsTrue();
                await Assert.That(GetEmojiFilterListItems(list).Any(filter => filter.Emoji == "❌")).IsFalse();
                await Assert.That(ReferenceEquals(list.SelectedItem, all)).IsTrue();
                await Assert.That(IsEmojiDropDownOpen(control)).IsTrue();

                // Simulate an empty upstream snapshot, without directly editing the bound UI list.
                // Restore the objects before fixture cleanup so it retains ownership of all tasks.
                sourceItems = vm.taskRepository!.Tasks.Items.ToArray();
                vm.taskRepository.Tasks.Clear();
                await Assert.That(WaitFor(() => GetEmojiFilterListItems(list).Count == 0 && vm.CurrentAllTasksItems.Count == 0)).IsTrue();
                PressKey(window, Key.Space, PhysicalKey.Space);
                RunLayoutJobs();
                await Assert.That(IsEmojiDropDownOpen(control)).IsTrue();
                vm.taskRepository.Tasks.AddOrUpdate(sourceItems);
                sourceItems = null; // Successfully restored; cleanup must not insert a second batch.
                await Assert.That(WaitFor(() => GetEmojiFilterListItems(list).Any(filter => filter.Emoji == "🧬"))).IsTrue();
                list.SelectedItem = GetEmojiFilterListItems(list)[0];
                list.Focus();
                PressKey(window, Key.Space, PhysicalKey.Space);
                RunLayoutJobs();
                await Assert.That((exclude ? vm.EmojiExcludeFilters : vm.EmojiFilters).All(filter => filter.ShowTasks)).IsTrue();
                PressKey(window, Key.Escape, PhysicalKey.Escape);
                RunLayoutJobs();
                await Assert.That(IsEmojiDropDownOpen(control)).IsFalse();
            }
            catch (Exception error)
            {
                scenarioFailure = error;
                throw;
            }
            finally
            {
                var cleanupFailures = new List<Exception>();
                if (sourceItems != null)
                {
                    try
                    {
                        var repository = fixture.MainWindowViewModelTest.taskRepository!;
                        // After a failed restore, detach projections before returning fixture-owned
                        // objects for disposal. Never replay the failing batch through live UI.
                        fixture.MainWindowViewModelTest.Dispose();
                        repository.Tasks.AddOrUpdate(sourceItems);
                    }
                    catch (Exception error) { cleanupFailures.Add(error); }
                }
                try { window?.Close(); }
                catch (Exception error) { cleanupFailures.Add(error); }
                try { await fixture.CleanTasksAsync(); }
                catch (Exception error) { cleanupFailures.Add(error); }
                if (cleanupFailures.Count != 0)
                {
                    if (scenarioFailure != null) cleanupFailures.Insert(0, scenarioFailure);
                    throw new AggregateException("Controlled emoji scenario cleanup failed.", cleanupFailures);
                }
            }
        }, CancellationToken.None);
    }

    internal static MainWindowViewModelFixture CreateControlledEmojiFixture() => new(path =>
        new UnifiedTaskStorage(new global::Unlimotion.TaskTree.TaskTreeManager(new FileStorage(path, watcher: false))));

    private static async Task AssertControlledEmojiSourceAsync(
        MainWindowViewModel vm, TaskItemViewModel[] originals, bool changed)
    {
        var current = ControlledEmojiTitles.Select(row => TestHelpers.GetTask(vm, row.TaskId)).ToArray();
        TestExecutionTrace.Write("emoji-data", changed ? "after-controlled-update" : "before-controlled-update",
            "observed", details: current.Select((task, index) => new
            {
                task.Id, task.Title, task.Emoji,
                identity = System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(task),
                sameIdentity = ReferenceEquals(task, originals[index])
            }).ToArray());
        for (var index = 0; index < current.Length; ++index)
        {
            var expected = ControlledEmojiTitles[index];
            var regrouped = changed && expected.TaskId == MainWindowViewModelFixture.RootTask6Id;
            await Assert.That(ReferenceEquals(current[index], originals[index])).IsTrue();
            await Assert.That(current[index].Title).IsEqualTo(regrouped ? "🧪 Controlled source update" : expected.Title);
            await Assert.That(current[index].Emoji).IsEqualTo(regrouped ? "🧪" : expected.Emoji);
        }
    }

    private static async Task SealControlledSourceSaves(MainWindowViewModel vm)
    {
        // These controlled scenarios own the upstream delivery schedule, not disk persistence.
        // Drain/close autosave producers before changing any title. PropertyChanged,
        // emoji grouping and bound UI collections remain live; integration BDD cases
        // continue to exercise the normal persistence lifecycle without this seam.
        await Task.WhenAll(vm.taskRepository!.Tasks.Items.Select(item => item.SealPendingSaves()));
    }

    private static void RenderEmojiToggleWindow(Window window, MainControl view)
    {
        var size = new Size(390, 760);
        window.Measure(size);
        window.Arrange(new Rect(size));
        view.Measure(size);
        view.Arrange(new Rect(size));
        for (var index = 0; index < 10; ++index)
        {
            Dispatcher.UIThread.RunJobs();
            AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static void SaveEmojiDiagnosticFrame(Window window, string state)
    {
        if (Environment.GetEnvironmentVariable("UNLIMOTION_TEST_CAPTURE_FRAMES") != "1") return;
        var directory = Environment.GetEnvironmentVariable("UNLIMOTION_TEST_TRACE_DIRECTORY");
        if (string.IsNullOrEmpty(directory)) return;
        try
        {
            using var frame = window.CaptureRenderedFrame();
            if (frame == null) { TestExecutionTrace.Write("visual", state, "frame-unavailable"); return; }
            System.IO.Directory.CreateDirectory(directory);
            frame.Save(System.IO.Path.Combine(directory, $"diagnostics-emoji-{state}.png"));
        }
        catch (InvalidOperationException error)
        {
            TestExecutionTrace.Write("visual", state, "unsupported", details: new { error = error.Message });
        }
    }

    private static readonly (int TabIndex, string ResetButtonAutomationId, string FiltersButtonAutomationId, string FilterPanelAutomationId, bool ExpectsSortControl, bool ExpectsEmojiFilters)[] TaskTabs =
    [
        (0, "AllTasksResetFiltersButton", "AllTasksFiltersButton", "AllTasksFilterPanel", false, true),
        (1, "LastCreatedResetFiltersButton", "LastCreatedFiltersButton", "LastCreatedFilterPanel", false, true),
        (2, "LastUpdatedResetFiltersButton", "LastUpdatedFiltersButton", "LastUpdatedFilterPanel", false, true),
        (3, "UnlockedResetFiltersButton", "UnlockedFiltersButton", "UnlockedFilterPanel", false, true),
        (4, "InProgressResetFiltersButton", "InProgressFiltersButton", "InProgressFilterPanel", false, true),
        (5, "CompletedResetFiltersButton", "CompletedFiltersButton", "CompletedFilterPanel", false, true),
        (6, "ArchivedResetFiltersButton", "ArchivedFiltersButton", "ArchivedFilterPanel", false, true),
        (7, "LastOpenedResetFiltersButton", "LastOpenedFiltersButton", "LastOpenedFilterPanel", false, true)
    ];

    [Test]
    public async Task MainControlFilterToolbar_NarrowViewport_UsesCompactPrimaryActions()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var vm = fixture.MainWindowViewModelTest;
                await vm.Connect();
                vm.AllTasksMode = true;
                vm.DetailsAreOpen = false;

                var view = new MainControl { DataContext = vm };
                window = CreateWindow(view, 390, 760);
                window.Show();
                RunLayoutJobs();

                foreach (var tab in TaskTabs)
                {
                    SelectTab(view, tab.TabIndex);

                    var toolbar = FindVisibleFilterToolbar(view);
                    var searchBar = FindVisibleToolbarChild<SearchBar>(toolbar);
                    var primaryActions = FindVisibleToolbarChild<WrapPanel>(toolbar);
                    var filtersButton = FindVisibleControlByAutomationId<DropDownButton>(view, tab.FiltersButtonAutomationId);

                    await AssertCompactPrimaryActions(primaryActions, tab.ExpectsSortControl);
                    await AssertPrimaryActionsUseSingleLine(primaryActions);
                    await AssertActionsPrecedeSearchInLogicalOrder(toolbar, searchBar, primaryActions);
                    await AssertEmojiFilterToolbarPlacement(primaryActions, filtersButton, tab.ExpectsEmojiFilters);
                    await AssertSearchAndActionsShareToolbarRow(toolbar, searchBar, primaryActions);
                    await AssertNestedSearchControlShrinksWithToolbar(toolbar, searchBar);
                    AssertFilterFlyoutPanel(filtersButton, tab.FilterPanelAutomationId, tab.ResetButtonAutomationId);
                    await AssertFilterButtonMatchesSearchHeight(filtersButton, searchBar);
                    await AssertAutomationName(filtersButton, "Filters");
                    await AssertResetButtonIsInsideFlyout(view, filtersButton, tab.ResetButtonAutomationId);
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
    public async Task MainControlFilterToolbar_NarrowWindow_KeepsEmojiSummariesInsideWindow()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var vm = fixture.MainWindowViewModelTest;
                await vm.Connect();
                vm.AllTasksMode = true;
                vm.DetailsAreOpen = false;
                await PrepareEmojiFilterData(vm);

                var view = new MainControl { DataContext = vm };
                window = CreateWindow(view, 500, 760);
                window.Show();
                RunLayoutJobs();
                SelectTab(view, 0);

                foreach (var filter in vm.EmojiFilters
                             .Where(static filter => !string.IsNullOrWhiteSpace(filter.Emoji))
                             .Take(6))
                {
                    filter.ShowTasks = true;
                }

                var toolbar = FindVisibleFilterToolbar(view);
                var searchBar = FindVisibleToolbarChild<SearchBar>(toolbar);
                var (includeControl, excludeControl) = FindVisibleToolbarEmojiFilterControls(toolbar);
                var filtersButton = FindVisibleControlByAutomationId<DropDownButton>(view, "AllTasksFiltersButton");

                await Assert.That(GetEmojiFilterInput(includeControl).Text).Contains("+");
                await Assert.That(GetEmojiFilterInput(includeControl).Bounds.Width).IsLessThanOrEqualTo(includeControl.SummaryWidth + 1);
                await Assert.That(GetEmojiFilterInput(excludeControl).Bounds.Width).IsLessThanOrEqualTo(excludeControl.SummaryWidth + 1);
                await AssertControlStaysInsideWindow(window, filtersButton);
                await AssertControlStaysInsideWindow(window, searchBar);

                foreach (var width in new[] { 508d, 516d, 508d, 500d })
                {
                    window.Width = width;
                    RunLayoutJobs();

                    toolbar = FindVisibleFilterToolbar(view);
                    searchBar = FindVisibleToolbarChild<SearchBar>(toolbar);
                    (includeControl, excludeControl) = FindVisibleToolbarEmojiFilterControls(toolbar);
                    filtersButton = FindVisibleControlByAutomationId<DropDownButton>(view, "AllTasksFiltersButton");

                    await Assert.That(GetEmojiFilterInput(includeControl).Bounds.Width).IsLessThanOrEqualTo(includeControl.SummaryWidth + 1);
                    await Assert.That(GetEmojiFilterInput(excludeControl).Bounds.Width).IsLessThanOrEqualTo(excludeControl.SummaryWidth + 1);
                    await AssertControlStaysInsideWindow(window, filtersButton);
                    await AssertControlStaysInsideWindow(window, searchBar);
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
    public async Task RoadmapFilterToolbar_NarrowViewport_UsesCompactPrimaryActions()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var vm = fixture.MainWindowViewModelTest;
                await vm.Connect();
                vm.AllTasksMode = true;
                vm.DetailsAreOpen = false;

                var view = new MainControl { DataContext = vm };
                window = CreateWindow(view, 390, 760);
                window.Show();
                RunLayoutJobs();

                SelectTab(view, 8);

                var toolbar = FindVisibleRoadmapFilterToolbar(view);
                var searchBar = FindVisibleToolbarChild<SearchBar>(toolbar);
                var primaryActions = FindVisibleToolbarChild<WrapPanel>(toolbar);
                var filtersButton = FindVisibleControlByAutomationId<DropDownButton>(view, "RoadmapFiltersButton");

                await AssertCompactPrimaryActions(primaryActions, expectsSortControl: false);
                await AssertPrimaryActionsUseSingleLine(primaryActions);
                await AssertActionsPrecedeSearchInLogicalOrder(toolbar, searchBar, primaryActions);
                await AssertEmojiFilterToolbarPlacement(primaryActions, filtersButton, expectsEmojiFilters: true);
                AssertFilterFlyoutPanel(filtersButton, "RoadmapFilterPanel", "RoadmapResetFiltersButton");
                await AssertSearchAndActionsShareToolbarRow(toolbar, searchBar, primaryActions);
                await AssertNestedSearchControlShrinksWithToolbar(toolbar, searchBar);
                await AssertFilterButtonMatchesSearchHeight(filtersButton, searchBar);
                await AssertAutomationName(filtersButton, "Filters");
                await AssertResetButtonIsInsideFlyout(view, filtersButton, "RoadmapResetFiltersButton");
            }
            finally
            {
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task RoadmapFilterToolbar_StandaloneNarrowViewport_ShrinksNestedSearchControl()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            Window? window = null;

            try
            {
                var view = new GraphControl
                {
                    DataContext = new GraphViewModel()
                };
                window = CreateWindow(view, 320, 360);
                window.Show();
                RunLayoutJobs();

                var toolbar = FindVisibleRoadmapFilterToolbar(view);
                var searchBar = FindVisibleToolbarChild<SearchBar>(toolbar);
                var primaryActions = FindVisibleToolbarChild<WrapPanel>(toolbar);

                await AssertSearchAndActionsShareToolbarRow(toolbar, searchBar, primaryActions);
                await AssertNestedSearchControlShrinksWithToolbar(toolbar, searchBar);
            }
            finally
            {
                window?.Close();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task Toolbar_EmojiFilters_SummaryChromeDoesNotCoverOrShiftTokens()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var vm = fixture.MainWindowViewModelTest;
                await vm.Connect();
                vm.AllTasksMode = true;
                vm.DetailsAreOpen = false;
                await PrepareEmojiFilterData(vm);

                var view = new MainControl { DataContext = vm };
                window = CreateWindow(view, 390, 760);
                window.Show();
                RunLayoutJobs();
                SelectTab(view, 0);

                var toolbar = FindVisibleFilterToolbar(view);
                var (includeControl, excludeControl) = FindVisibleToolbarEmojiFilterControls(toolbar);
                var includeInput = GetEmojiFilterInput(includeControl);
                var excludeInput = GetEmojiFilterInput(excludeControl);
                var excludeMarker = GetEmojiFilterExcludeMarker(excludeControl);

                await Assert.That(FindEmojiFilterDropDownGlyph(includeControl)).IsNull();
                await Assert.That(FindEmojiFilterDropDownGlyph(excludeControl)).IsNull();
                await Assert.That(GetEmojiFilterExcludeMarker(includeControl).IsVisible).IsFalse();
                await Assert.That(excludeMarker.IsVisible).IsTrue();
                await AssertEmojiFilterInputIsMutedEmptySummary(includeInput);
                await AssertEmojiFilterInputIsMutedEmptySummary(excludeInput);
                await AssertExcludeMarkerDoesNotShiftInputText(includeInput, excludeInput, excludeMarker);
                await AssertEmojiFilterSummaryUsesCompactInsets(includeInput, excludeInput);

                vm.EmojiFilters.First(static filter => !string.IsNullOrWhiteSpace(filter.Emoji)).ShowTasks = true;
                vm.EmojiExcludeFilters.First(static filter => !string.IsNullOrWhiteSpace(filter.Emoji)).ShowTasks = true;
                RunLayoutJobs();

                await Assert.That(includeInput.Text).IsNotNull();
                await Assert.That(excludeInput.Text).IsNotNull();
                await Assert.That(includeInput.Padding.Left).IsEqualTo(excludeInput.Padding.Left);
                await Assert.That(includeInput.Padding.Right).IsEqualTo(excludeInput.Padding.Right);
                await AssertEmojiFilterInputCentersSingleToken(includeInput);
                await AssertEmojiFilterInputCentersSingleToken(excludeInput);
                await AssertExcludeMarkerDoesNotShiftInputText(includeInput, excludeInput, excludeMarker);
                await AssertEmojiFilterSummaryUsesCompactInsets(includeInput, excludeInput);
            }
            finally
            {
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }





    [Test]
    public async Task Toolbar_EmojiFilters_SummaryShowsSelectedEmojiAndOverflowInListOrder()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var vm = fixture.MainWindowViewModelTest;
                await vm.Connect();
                vm.AllTasksMode = true;
                vm.DetailsAreOpen = false;
                await PrepareEmojiFilterData(vm);

                var view = new MainControl { DataContext = vm };
                window = CreateWindow(view, 390, 760);
                window.Show();
                RunLayoutJobs();
                SelectTab(view, 0);

                var toolbar = FindVisibleFilterToolbar(view);
                var (includeControl, _) = FindVisibleToolbarEmojiFilterControls(toolbar);
                var includeInput = GetEmojiFilterInput(includeControl);

                var selectedFilters = vm.EmojiFilters
                    .Where(static filter => !string.IsNullOrWhiteSpace(filter.Emoji))
                    .Take(6)
                    .ToArray();

                foreach (var filter in selectedFilters)
                {
                    filter.ShowTasks = true;
                }

                RunLayoutJobs();

                var summaryParts = includeInput.Text!.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                await Assert.That(summaryParts[0]).IsEqualTo(selectedFilters[0].Emoji);
                await Assert.That(summaryParts[^1]).StartsWith("+");
                await Assert.That(summaryParts.Length).IsLessThan(selectedFilters.Length);
                await Assert.That(includeInput.Bounds.Width).IsLessThanOrEqualTo(includeControl.SummaryWidth + 1);
            }
            finally
            {
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }



    [Test]
    public async Task Toolbar_EmojiFilters_RespondsToLargeFontResources()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                ApplyApplicationFontResources(24d);

                var vm = fixture.MainWindowViewModelTest;
                await vm.Connect();
                vm.AllTasksMode = true;
                vm.DetailsAreOpen = false;
                await PrepareEmojiFilterData(vm);

                var view = new MainControl { DataContext = vm };
                window = CreateWindow(view, 390, 760);
                window.Show();
                RunLayoutJobs();
                SelectTab(view, 0);

                var toolbar = FindVisibleFilterToolbar(view);
                var (includeControl, _) = FindVisibleToolbarEmojiFilterControls(toolbar);
                var includeInput = GetEmojiFilterInput(includeControl);

                await ClickControlAsync(window, includeInput);
                RunLayoutJobs();

                var includeList = GetEmojiFilterList(includeControl);
                await Assert.That(includeInput.FontSize).IsEqualTo(24d);
                await Assert.That(includeList.FontSize).IsEqualTo(24d);
                await Assert.That(includeInput.Bounds.Height).IsGreaterThan(AppearanceSettings.DefaultSearchControlHeight);
            }
            finally
            {
                try
                {
                    window?.Close();
                    await fixture.CleanTasksAsync();
                }
                finally
                {
                    ApplyApplicationFontResources(AppearanceSettings.DefaultFontSize);
                }
            }
        }, CancellationToken.None);
    }



    [Test]
    public async Task Toolbar_EmojiFilters_PopupStaysVisibleInNarrowViewport()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var vm = fixture.MainWindowViewModelTest;
                await vm.Connect();
                vm.AllTasksMode = true;
                vm.DetailsAreOpen = false;
                await PrepareEmojiFilterData(vm);

                var view = new MainControl { DataContext = vm };
                window = CreateWindow(view, 320, 360);
                window.Show();
                RunLayoutJobs();
                SelectTab(view, 0);

                var toolbar = FindVisibleFilterToolbar(view);
                var (includeControl, _) = FindVisibleToolbarEmojiFilterControls(toolbar);
                var includeInput = GetEmojiFilterInput(includeControl);
                await ClickControlAsync(window, includeInput);
                RunLayoutJobs();

                var dropDown = GetEmojiFilterDropDown(includeControl);
                var inputBounds = GetBoundsRelativeTo(window, includeInput);
                var dropDownBounds = GetBoundsRelativeTo(window, dropDown);

                await Assert.That(dropDownBounds.Left).IsGreaterThanOrEqualTo(-1);
                await Assert.That(dropDownBounds.Top).IsGreaterThanOrEqualTo(-1);
                await Assert.That(dropDownBounds.Right).IsLessThanOrEqualTo(window.Bounds.Width + 1);
                await Assert.That(dropDownBounds.Bottom).IsLessThanOrEqualTo(window.Bounds.Height + 1);
                await Assert.That(dropDownBounds.Left).IsLessThanOrEqualTo(inputBounds.Right);
                await Assert.That(dropDownBounds.Right).IsGreaterThanOrEqualTo(inputBounds.Left);
                await Assert.That(dropDown.MaxHeight).IsLessThanOrEqualTo(260);
                await Assert.That(GetEmojiFilterList(includeControl).MaxHeight).IsLessThanOrEqualTo(dropDown.MaxHeight);
                AssertVisibleItemsStayInsideDropDown(dropDown, GetEmojiFilterList(includeControl));
            }
            finally
            {
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task Toolbar_EmojiFilterPopup_UsesFilterFlyoutChrome(bool darkTheme)
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            var app = Application.Current ?? throw new InvalidOperationException("Application was not initialized.");
            var previousTheme = app.RequestedThemeVariant;
            Window? window = null;

            try
            {
                app.RequestedThemeVariant = darkTheme ? ThemeVariant.Dark : ThemeVariant.Light;

                var vm = fixture.MainWindowViewModelTest;
                await vm.Connect();
                vm.AllTasksMode = true;
                vm.DetailsAreOpen = false;
                await PrepareEmojiFilterData(vm);

                var view = new MainControl { DataContext = vm };
                window = CreateWindow(view, 390, 760);
                window.Show();
                RunLayoutJobs();
                SelectTab(view, 0);

                var filtersButton = FindVisibleControlByAutomationId<DropDownButton>(view, "AllTasksFiltersButton");
                if (filtersButton.Flyout is not Flyout filterFlyout)
                {
                    throw new InvalidOperationException("Filter button must use a Flyout.");
                }

                filterFlyout.ShowAt(filtersButton);
                RunLayoutJobs();

                if (filterFlyout.Content is not Control filterFlyoutContent)
                {
                    throw new InvalidOperationException("Filter flyout content was not found.");
                }

                var filterPanel = FindControlInDetachedContent<Border>(filterFlyoutContent, "AllTasksFilterPanel")
                                  ?? throw new InvalidOperationException("All Tasks filter panel was not found.");
                var filterPresenter = filterPanel.GetVisualAncestors().OfType<FlyoutPresenter>().FirstOrDefault()
                                      ?? throw new InvalidOperationException("All Tasks flyout presenter was not found.");
                var referenceBackground = filterPresenter.Background;
                var referenceBorderBrush = filterPresenter.BorderBrush;
                var referenceBorderThickness = filterPresenter.BorderThickness;
                var referenceCornerRadius = filterPresenter.CornerRadius;

                filterFlyout.Hide();
                RunLayoutJobs();

                var toolbar = FindVisibleFilterToolbar(view);
                var (includeControl, _) = FindVisibleToolbarEmojiFilterControls(toolbar);
                await ClickControlAsync(window, GetEmojiFilterInput(includeControl));
                RunLayoutJobs();

                var emojiDropDown = GetEmojiFilterDropDown(includeControl);
                var emojiList = GetEmojiFilterList(includeControl);
                await Assert.That(emojiDropDown.Background).IsEqualTo(referenceBackground);
                await Assert.That(emojiDropDown.BorderBrush).IsEqualTo(referenceBorderBrush);
                await Assert.That(emojiDropDown.BorderThickness).IsEqualTo(referenceBorderThickness);
                await Assert.That(emojiDropDown.CornerRadius).IsEqualTo(referenceCornerRadius);
                await Assert.That(emojiDropDown.ClipToBounds).IsTrue();
                await Assert.That(emojiDropDown.Background).IsAssignableTo<ISolidColorBrush>();
                await Assert.That(((ISolidColorBrush)emojiDropDown.Background!).Color.A).IsEqualTo(byte.MaxValue);
                await Assert.That(emojiList.Background).IsEqualTo(referenceBackground);
                await Assert.That(emojiList.Background).IsAssignableTo<ISolidColorBrush>();
                await Assert.That(((ISolidColorBrush)emojiList.Background!).Color.A).IsEqualTo(byte.MaxValue);
                SaveEmojiDiagnosticFrame(window, $"popup-chrome-window-{(darkTheme ? "dark" : "light")}");
            }
            finally
            {
                app.RequestedThemeVariant = previousTheme;
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }



    [Test]
    public async Task MainControlFilterToolbar_WideViewport_KeepsSearchBesideFilters()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var vm = fixture.MainWindowViewModelTest;
                await vm.Connect();
                vm.AllTasksMode = true;
                vm.DetailsAreOpen = false;

                var view = new MainControl { DataContext = vm };
                window = CreateWindow(view, 1000, 760);
                window.Show();
                RunLayoutJobs();

                var toolbar = FindVisibleFilterToolbar(view);
                var searchBar = FindVisibleToolbarChild<SearchBar>(toolbar);
                var primaryActions = FindVisibleToolbarChild<WrapPanel>(toolbar);

                await AssertCompactPrimaryActions(primaryActions, expectsSortControl: false);
                await AssertPrimaryActionsUseSingleLine(primaryActions);
                await AssertActionsPrecedeSearchInLogicalOrder(toolbar, searchBar, primaryActions);
                await AssertSearchAndActionsShareToolbarRow(toolbar, searchBar, primaryActions);
            }
            finally
            {
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task MainControlFilterToolbar_DetailsPaneShrink_ReflowsToNarrowLayout()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var vm = fixture.MainWindowViewModelTest;
                await vm.Connect();
                vm.AllTasksMode = true;
                vm.DetailsAreOpen = false;
                TestHelpers.SetCurrentTask(vm, MainWindowViewModelFixture.RootTask2Id);

                var view = new MainControl { DataContext = vm };
                window = CreateWindow(view, 760, 760);
                window.Show();
                RunLayoutJobs();

                var wideToolbar = FindVisibleFilterToolbar(view);
                var wideSearchBar = FindVisibleToolbarChild<SearchBar>(wideToolbar);
                var widePrimaryActions = FindVisibleToolbarChild<WrapPanel>(wideToolbar);

                await AssertCompactPrimaryActions(widePrimaryActions, expectsSortControl: false);
                await AssertPrimaryActionsUseSingleLine(widePrimaryActions);
                await AssertActionsPrecedeSearchInLogicalOrder(wideToolbar, wideSearchBar, widePrimaryActions);
                await AssertSearchAndActionsShareToolbarRow(wideToolbar, wideSearchBar, widePrimaryActions);

                vm.DetailsAreOpen = true;
                RunLayoutJobs();

                var narrowToolbar = FindVisibleFilterToolbar(view);
                var narrowSearchBar = FindVisibleToolbarChild<SearchBar>(narrowToolbar);
                var narrowPrimaryActions = FindVisibleToolbarChild<WrapPanel>(narrowToolbar);

                await AssertCompactPrimaryActions(narrowPrimaryActions, expectsSortControl: false);
                await AssertPrimaryActionsUseSingleLine(narrowPrimaryActions);
                await Assert.That(narrowToolbar.Bounds.Width).IsLessThanOrEqualTo(520);
                await AssertActionsPrecedeSearchInLogicalOrder(narrowToolbar, narrowSearchBar, narrowPrimaryActions);
                await AssertSearchAndActionsShareToolbarRow(narrowToolbar, narrowSearchBar, narrowPrimaryActions);
            }
            finally
            {
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task MainControlFilterToolbar_DetailsPaneMediumNarrow_KeepsEmptyEmojiSummariesSquare()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var vm = fixture.MainWindowViewModelTest;
                await vm.Connect();
                vm.AllTasksMode = true;
                vm.DetailsAreOpen = false;
                TestHelpers.SetCurrentTask(vm, MainWindowViewModelFixture.RootTask2Id);

                var view = new MainControl { DataContext = vm };
                window = CreateWindow(view, 810, 760);
                window.Show();
                RunLayoutJobs();

                var wideToolbar = FindVisibleFilterToolbar(view);
                var (wideIncludeControl, wideExcludeControl) = FindVisibleToolbarEmojiFilterControls(wideToolbar);
                var wideFiltersButton = FindVisibleControlByAutomationId<DropDownButton>(view, "AllTasksFiltersButton");

                await AssertEmojiFilterInputIsEmptySquare(wideIncludeControl);
                await AssertEmojiFilterInputIsEmptySquare(wideExcludeControl);
                await Assert.That(GetEmojiFilterInput(wideIncludeControl).Bounds.Width)
                    .IsLessThanOrEqualTo(wideFiltersButton.Bounds.Width + 1);

                vm.DetailsAreOpen = true;
                RunLayoutJobs();

                var toolbar = FindVisibleFilterToolbar(view);
                var searchBar = FindVisibleToolbarChild<SearchBar>(toolbar);
                var primaryActions = FindVisibleToolbarChild<WrapPanel>(toolbar);
                var (includeControl, excludeControl) = FindVisibleToolbarEmojiFilterControls(toolbar);

                await AssertEmojiFilterInputIsEmptySquare(includeControl);
                await AssertEmojiFilterInputIsEmptySquare(excludeControl);
                await AssertPrimaryActionsUseSingleLine(primaryActions);
                await AssertActionsPrecedeSearchInLogicalOrder(toolbar, searchBar, primaryActions);
                await AssertSearchAndActionsShareToolbarRow(toolbar, searchBar, primaryActions);
            }
            finally
            {
                window?.Close();
                await fixture.CleanTasksAsync();
            }
        }, CancellationToken.None);
    }

    [Test]
    public async Task FilterFlyouts_CompactViewport_ConstrainPopupSizeAndScrollVertically()
    {
        await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
        await session.DispatchAsync(async () =>
        {
            var fixture = new MainWindowViewModelFixture();
            Window? window = null;

            try
            {
                var vm = fixture.MainWindowViewModelTest;
                await vm.Connect();
                vm.AllTasksMode = true;
                vm.DetailsAreOpen = false;

                var view = new MainControl { DataContext = vm };
                window = CreateWindow(view, 320, 360);
                window.Show();
                RunLayoutJobs();

                foreach (var tab in TaskTabs)
                {
                    SelectTab(view, tab.TabIndex);

                    var filtersButton = FindVisibleControlByAutomationId<DropDownButton>(view, tab.FiltersButtonAutomationId);
                    await AssertFilterFlyoutViewportContract(window, filtersButton, tab.FilterPanelAutomationId);
                }

                SelectTab(view, 8);

                var roadmapFiltersButton = FindVisibleControlByAutomationId<DropDownButton>(view, "RoadmapFiltersButton");
                await AssertFilterFlyoutViewportContract(window, roadmapFiltersButton, "RoadmapFilterPanel");
            }
            finally
            {
                window?.Close();
                await fixture.CleanTasksAsync();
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

    private static void RunLayoutJobs()
    {
        for (var i = 0; i < 5; i++)
        {
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void ApplyApplicationFontResources(double fontSize)
    {
        if (Application.Current is not { } application)
        {
            return;
        }

        var normalized = AppearanceSettings.NormalizeFontSize(fontSize);
        application.Resources["AppFontSize"] = normalized;
        application.Resources["AppSmallFontSize"] = AppearanceSettings.GetFloatingWatermarkFontSize(normalized);
        application.Resources["AppTabFontSize"] = AppearanceSettings.GetTabFontSize(normalized);
        application.Resources["AppTabMinHeight"] = AppearanceSettings.GetTabMinHeight(normalized);
        application.Resources["AppSearchControlHeight"] = AppearanceSettings.GetSearchControlHeight(normalized);
        application.Resources["AppSearchClearButtonSize"] = AppearanceSettings.GetSearchClearButtonSize(normalized);
        application.Resources["AppSearchClearIconFontSize"] = AppearanceSettings.GetSearchClearIconFontSize(normalized);
        application.Resources["AppSearchBarMinWidth"] = AppearanceSettings.GetSearchBarMinWidth(normalized);
        application.Resources["AppFloatingControlMinHeight"] = AppearanceSettings.GetFloatingControlMinHeight(normalized);
    }

    private static Grid FindVisibleFilterToolbar(MainControl view)
    {
        return view.GetVisualDescendants()
            .OfType<Grid>()
            .First(control => control.Classes.Contains("FilterToolbar") && IsVisibleAndArranged(control));
    }

    private static Grid FindVisibleRoadmapFilterToolbar(Control view)
    {
        return view.GetVisualDescendants()
            .OfType<Grid>()
            .First(control => control.Classes.Contains("RoadmapFilterToolbar") && IsVisibleAndArranged(control));
    }

    private static T FindVisibleToolbarChild<T>(Grid toolbar)
        where T : Control
    {
        var child = toolbar.GetVisualDescendants()
            .OfType<T>()
            .FirstOrDefault(IsVisibleAndArranged);

        if (child != null)
        {
            return child;
        }

        var descendants = toolbar.GetVisualDescendants()
            .OfType<Control>()
            .Select(control =>
                $"{control.GetType().Name} visible={control.IsVisible} bounds={control.Bounds.Width:0.##}x{control.Bounds.Height:0.##} classes={string.Join(",", control.Classes)}")
            .Take(40);

        throw new InvalidOperationException(
            $"Visible arranged toolbar child '{typeof(T).Name}' was not found. Toolbar bounds={toolbar.Bounds.Width:0.##}x{toolbar.Bounds.Height:0.##}. Descendants: {string.Join(" | ", descendants)}");
    }

    private static (EmojiFilterMultiSelectSearchBox IncludeControl, EmojiFilterMultiSelectSearchBox ExcludeControl)
        FindVisibleToolbarEmojiFilterControls(Grid toolbar)
    {
        var controls = toolbar.GetVisualDescendants()
            .OfType<EmojiFilterMultiSelectSearchBox>()
            .Where(IsVisibleAndArranged)
            .ToArray();

        if (controls.Length != 2)
        {
            throw new InvalidOperationException($"Expected exactly 2 visible toolbar emoji filters, found {controls.Length}.");
        }

        return (
            controls.Single(static control => !control.IsExclude),
            controls.Single(static control => control.IsExclude));
    }

    private static void SelectTab(MainControl view, int index)
    {
        var tabControl = view.GetVisualDescendants().OfType<TabControl>().First();
        tabControl.SelectedIndex = index;
        RunLayoutJobs();
    }

    private static T FindVisibleControlByAutomationId<T>(Control root, string automationId)
        where T : Control
    {
        return root.GetVisualDescendants()
            .OfType<T>()
            .First(control =>
                AutomationProperties.GetAutomationId(control) == automationId &&
                IsVisibleAndArranged(control));
    }

    private static async Task AssertCompactPrimaryActions(WrapPanel primaryActions, bool expectsSortControl)
    {
        var visibleComboBoxCount = primaryActions.GetVisualDescendants()
            .OfType<ComboBox>()
            .Count(IsVisibleAndArranged);
        var hasVisibleCheckBox = primaryActions.GetVisualDescendants()
            .OfType<CheckBox>()
            .Any(IsVisibleAndArranged);

        await Assert.That(visibleComboBoxCount).IsLessThanOrEqualTo(expectsSortControl ? 1 : 0);
        await Assert.That(hasVisibleCheckBox).IsFalse();
    }

    private static async Task AssertEmojiFilterToolbarPlacement(
        WrapPanel primaryActions,
        DropDownButton filtersButton,
        bool expectsEmojiFilters)
    {
        var visibleChildren = primaryActions.Children
            .OfType<Control>()
            .Where(IsVisibleAndArranged)
            .ToArray();
        var emojiControls = visibleChildren
            .OfType<EmojiFilterMultiSelectSearchBox>()
            .ToArray();

        if (!expectsEmojiFilters)
        {
            await Assert.That(emojiControls).IsEmpty();
            return;
        }

        await Assert.That(emojiControls.Length).IsEqualTo(2);

        var includeControl = emojiControls.Single(static control => !control.IsExclude);
        var excludeControl = emojiControls.Single(static control => control.IsExclude);
        var includeIndex = Array.IndexOf(visibleChildren, includeControl);
        var excludeIndex = Array.IndexOf(visibleChildren, excludeControl);
        var filtersButtonIndex = Array.IndexOf(visibleChildren, filtersButton);

        await Assert.That(includeIndex).IsGreaterThanOrEqualTo(0);
        await Assert.That(excludeIndex).IsEqualTo(includeIndex + 1);
        await Assert.That(filtersButtonIndex).IsEqualTo(excludeIndex + 1);
        await Assert.That(GetEmojiFilterInput(includeControl).Bounds.Width)
            .IsLessThanOrEqualTo(includeControl.SummaryWidth + 1);
        await Assert.That(GetEmojiFilterInput(excludeControl).Bounds.Width)
            .IsLessThanOrEqualTo(excludeControl.SummaryWidth + 1);
    }

    private static async Task AssertEmojiFilterInputIsEmptySquare(EmojiFilterMultiSelectSearchBox control)
    {
        var input = GetEmojiFilterInput(control);

        await Assert.That(input.Text).IsEqualTo("🙂");
        await Assert.That(Math.Abs(input.Bounds.Width - input.Bounds.Height)).IsLessThanOrEqualTo(1);
        await Assert.That(input.Bounds.Width).IsLessThanOrEqualTo(input.Bounds.Height + 1);
        await AssertEmojiFilterInputIsMutedEmptySummary(input);
    }

    private static async Task AssertEmojiFilterInputIsMutedEmptySummary(TextBox input)
    {
        await Assert.That(input.Classes.Contains("EmptySummary")).IsTrue();
        await Assert.That(input.Foreground).IsAssignableTo<ISolidColorBrush>();
        await Assert.That(((ISolidColorBrush)input.Foreground!).Color.A).IsLessThan(byte.MaxValue);
    }

    private static async Task AssertEmojiFilterInputCentersSingleToken(TextBox input)
    {
        await Assert.That(input.Classes.Contains("EmptySummary")).IsFalse();
        await Assert.That(input.TextAlignment).IsEqualTo(TextAlignment.Center);
        await Assert.That(Math.Abs(input.Bounds.Width - input.Bounds.Height)).IsLessThanOrEqualTo(1);
    }

    private static async Task AssertExcludeMarkerDoesNotShiftInputText(
        TextBox includeInput,
        TextBox excludeInput,
        TextBlock excludeMarker)
    {
        await Assert.That(excludeInput.Padding.Left).IsEqualTo(includeInput.Padding.Left);
        await Assert.That(excludeInput.Padding.Right).IsEqualTo(includeInput.Padding.Right);

        var parent = excludeInput.GetVisualParent() ??
                     throw new InvalidOperationException("Emoji filter input visual parent was not found.");
        var inputBounds = GetBoundsRelativeTo(parent, excludeInput);
        var markerBounds = GetBoundsRelativeTo(parent, excludeMarker);
        await Assert.That(markerBounds.Right).IsLessThanOrEqualTo(inputBounds.Left + 2);
    }

    private static async Task AssertEmojiFilterSummaryUsesCompactInsets(TextBox includeInput, TextBox excludeInput)
    {
        await Assert.That(includeInput.Padding.Left).IsEqualTo(excludeInput.Padding.Left);
        await Assert.That(includeInput.Padding.Right).IsEqualTo(excludeInput.Padding.Right);
        await Assert.That(includeInput.Padding.Left).IsLessThanOrEqualTo(6);
        await Assert.That(includeInput.Padding.Right).IsLessThanOrEqualTo(6);
    }

    private static async Task AssertControlStaysInsideWindow(Window window, Control control)
    {
        var bounds = GetBoundsRelativeTo(window, control);
        await Assert.That(bounds.Left).IsGreaterThanOrEqualTo(-1);
        await Assert.That(bounds.Right).IsLessThanOrEqualTo(window.Bounds.Width + 1);
    }

    private static async Task AssertPrimaryActionsUseSingleLine(WrapPanel primaryActions)
    {
        var visibleChildTops = primaryActions.Children
            .OfType<Control>()
            .Where(IsVisibleAndArranged)
            .Select(child => GetBoundsRelativeTo(primaryActions, child).Top)
            .ToArray();

        if (visibleChildTops.Length < 2)
        {
            return;
        }

        await Assert.That(visibleChildTops.Max() - visibleChildTops.Min()).IsLessThanOrEqualTo(8);
    }

    private static async Task AssertSearchAndActionsShareToolbarRow(Grid toolbar, SearchBar searchBar, WrapPanel primaryActions)
    {
        var searchBounds = GetBoundsRelativeTo(toolbar, searchBar);
        var primaryBounds = GetBoundsRelativeTo(toolbar, primaryActions);

        await Assert.That(primaryBounds.Right).IsLessThanOrEqualTo(searchBounds.Left + 1);
        await Assert.That(searchBounds.Width).IsGreaterThan(0);
        await Assert.That(searchBounds.Right).IsLessThanOrEqualTo(toolbar.Bounds.Width + 1);
        await Assert.That(primaryBounds.Height).IsLessThanOrEqualTo(searchBounds.Height + 2);
        await Assert.That(Math.Abs(GetCenterY(searchBounds) - GetCenterY(primaryBounds))).IsLessThanOrEqualTo(2);
        await Assert.That(primaryBounds.Left).IsGreaterThanOrEqualTo(-1);
    }

    private static async Task AssertActionsPrecedeSearchInLogicalOrder(
        Grid toolbar,
        SearchBar searchBar,
        WrapPanel primaryActions)
    {
        var children = toolbar.Children.ToArray();
        await Assert.That(Array.IndexOf(children, searchBar)).IsGreaterThanOrEqualTo(0);
        await Assert.That(Array.IndexOf(children, primaryActions)).IsLessThan(Array.IndexOf(children, searchBar));
    }

    private static async Task AssertNestedSearchControlShrinksWithToolbar(Grid toolbar, SearchBar searchBar)
    {
        var searchControl = searchBar.GetVisualDescendants()
            .OfType<SearchControl>()
            .First(IsVisibleAndArranged);
        var searchControlBounds = GetBoundsRelativeTo(toolbar, searchControl);

        await Assert.That(searchControl.MinWidth).IsEqualTo(0);
        await Assert.That(searchControl.Bounds.Width).IsLessThanOrEqualTo(searchBar.Bounds.Width + 1);
        await Assert.That(searchControlBounds.Right).IsLessThanOrEqualTo(toolbar.Bounds.Width + 1);
    }

    private static async Task AssertFilterButtonMatchesSearchHeight(DropDownButton button, SearchBar searchBar)
    {
        await Assert.That(button.Bounds.Width).IsGreaterThan(searchBar.Bounds.Height);
        await Assert.That(button.Bounds.Width).IsLessThanOrEqualTo(searchBar.Bounds.Height + 16);
        await Assert.That(Math.Abs(button.Bounds.Height - searchBar.Bounds.Height)).IsLessThanOrEqualTo(2);
        await Assert.That(button.Content).IsAssignableTo<PathIcon>();
        var icon = (PathIcon)button.Content!;
        await Assert.That(icon.Classes.Contains("FilterToolbarFiltersIcon")).IsTrue();
        await Assert.That(icon.Margin.Left).IsGreaterThanOrEqualTo(2);
        await Assert.That(icon.Margin.Right).IsGreaterThanOrEqualTo(2);
    }

    private static async Task AssertAutomationName(Control control, string resourceKey)
    {
        await Assert.That(AutomationProperties.GetName(control)).IsEqualTo(L10n.Get(resourceKey));
    }

    private static void AssertFilterFlyoutPanel(
        DropDownButton filtersButton,
        string filterPanelAutomationId,
        string resetButtonAutomationId)
    {
        if (filtersButton.Flyout is not Flyout flyout)
        {
            throw new InvalidOperationException("Filter button must use a Flyout.");
        }

        if (flyout.Placement != PlacementMode.BottomEdgeAlignedLeft)
        {
            throw new InvalidOperationException("Filter flyout must stay aligned to the left edge of the filter button.");
        }

        if (flyout.Content is not Control flyoutContent)
        {
            throw new InvalidOperationException("Filter flyout content was not found.");
        }

        var panel = FindControlInDetachedContent<Control>(flyoutContent, filterPanelAutomationId);
        if (panel == null)
        {
            throw new InvalidOperationException($"Filter panel '{filterPanelAutomationId}' was not found.");
        }

        if (FindControlInDetachedContent<Button>(flyoutContent, resetButtonAutomationId) == null)
        {
            throw new InvalidOperationException($"Reset button '{resetButtonAutomationId}' was not found in the filter flyout.");
        }

        if (flyoutContent.GetVisualDescendants().OfType<EmojiFilterMultiSelectSearchBox>().Any() ||
            flyoutContent.GetLogicalDescendants().OfType<EmojiFilterMultiSelectSearchBox>().Any())
        {
            throw new InvalidOperationException("Emoji filter controls must stay outside the filter flyout.");
        }
    }

    private static async Task AssertResetButtonIsInsideFlyout(
        Control root,
        DropDownButton filtersButton,
        string resetButtonAutomationId)
    {
        var visibleToolbarResetButtons = root.GetVisualDescendants()
            .OfType<Button>()
            .Where(control =>
                AutomationProperties.GetAutomationId(control) == resetButtonAutomationId &&
                IsVisibleAndArranged(control))
            .ToArray();

        await Assert.That(visibleToolbarResetButtons).IsEmpty();

        if (filtersButton.Flyout is not Flyout flyout)
        {
            throw new InvalidOperationException("Filter flyout content was not found.");
        }

        flyout.ShowAt(filtersButton);
        RunLayoutJobs();

        try
        {
            if (flyout.Content is not Control flyoutContent)
            {
                throw new InvalidOperationException("Filter flyout content was not found.");
            }

            var resetButton = FindControlInDetachedContent<Button>(flyoutContent, resetButtonAutomationId);
            if (resetButton == null)
            {
                throw new InvalidOperationException($"Reset button '{resetButtonAutomationId}' was not found in the filter flyout.");
            }

            await Assert.That(resetButton.Classes.Contains("FilterPanelResetButton")).IsTrue();
            await AssertAutomationName(resetButton, "ResetFilters");
            await Assert.That(resetButton.Content).IsAssignableTo<StackPanel>();

            var content = (StackPanel)resetButton.Content!;
            await Assert.That(content.Children.OfType<PathIcon>().Any()).IsTrue();
            await Assert.That(content.Children.OfType<TextBlock>().Any(textBlock =>
                string.Equals(textBlock.Text, L10n.Get("ResetFilters"), StringComparison.Ordinal))).IsTrue();
            await AssertFilterButtonIconStyleDoesNotLeakToFlyout(flyoutContent);
        }
        finally
        {
            flyout.Hide();
            RunLayoutJobs();
        }
    }

    private static async Task AssertFilterButtonIconStyleDoesNotLeakToFlyout(Control flyoutContent)
    {
        var leakedIcons = flyoutContent.GetVisualDescendants()
            .OfType<PathIcon>()
            .Where(static icon =>
                !icon.Classes.Contains("FilterToolbarFiltersIcon") &&
                !icon.Classes.Contains("FilterPanelResetIcon") &&
                icon.Margin.Left == 2 &&
                icon.Margin.Top == 0 &&
                icon.Margin.Right == 2 &&
                icon.Margin.Bottom == 0)
            .ToArray();

        await Assert.That(leakedIcons).IsEmpty();
    }

    private static async Task AssertFilterFlyoutViewportContract(
        Window window,
        DropDownButton filtersButton,
        string filterPanelAutomationId)
    {
        if (filtersButton.Flyout is not Flyout flyout)
        {
            throw new InvalidOperationException("Filter button must use a Flyout.");
        }

        flyout.ShowAt(filtersButton);
        RunLayoutJobs();

        try
        {
            if (flyout.Content is not Control flyoutContent)
            {
                throw new InvalidOperationException("Filter flyout content was not found.");
            }

            var panel = FindControlInDetachedContent<Border>(flyoutContent, filterPanelAutomationId);
            if (panel == null)
            {
                throw new InvalidOperationException($"Filter panel '{filterPanelAutomationId}' was not found.");
            }

            var scrollViewer = panel.GetVisualDescendants()
                .OfType<ScrollViewer>()
                .FirstOrDefault(static control => control.Classes.Contains("FilterPanelScrollViewer"));
            if (scrollViewer == null)
            {
                throw new InvalidOperationException($"Filter panel '{filterPanelAutomationId}' must use a scroll viewer.");
            }

            var buttonLeft = filtersButton.TranslatePoint(new Point(0, 0), window)?.X ?? 0;
            var buttonBottom = filtersButton.TranslatePoint(new Point(0, filtersButton.Bounds.Height), window)?.Y ?? filtersButton.Bounds.Height;
            var availableWidth = Math.Max(0, window.Bounds.Width - buttonLeft - 8);
            var availableHeight = Math.Max(0, window.Bounds.Height - buttonBottom - 8);

            await Assert.That(panel.MinWidth).IsEqualTo(0);
            await Assert.That(panel.MaxWidth).IsLessThanOrEqualTo(availableWidth + 1);
            await Assert.That(panel.Bounds.Width).IsLessThanOrEqualTo(panel.MaxWidth + 1);
            await Assert.That(panel.MaxHeight).IsLessThanOrEqualTo(availableHeight + 1);
            await Assert.That(panel.Bounds.Height).IsLessThanOrEqualTo(panel.MaxHeight + 1);
            await Assert.That(scrollViewer.VerticalScrollBarVisibility).IsEqualTo(ScrollBarVisibility.Auto);
            await Assert.That(scrollViewer.HorizontalScrollBarVisibility).IsEqualTo(ScrollBarVisibility.Disabled);
            await Assert.That(scrollViewer.MaxHeight).IsLessThanOrEqualTo(panel.MaxHeight + 1);
        }
        finally
        {
            flyout.Hide();
            RunLayoutJobs();
        }
    }

    internal static async Task PrepareEmojiFilterData(MainWindowViewModel vm)
    {
        foreach (var (taskId, title, _) in ControlledEmojiTitles)
        {
            TestHelpers.GetTask(vm, taskId).Title = title;
        }

        var filtersReady = WaitFor(() =>
            vm.EmojiFilters.Count(static filter => !string.IsNullOrWhiteSpace(filter.Emoji)) >= ControlledEmojiTitles.Length &&
            vm.EmojiExcludeFilters.Count(static filter => !string.IsNullOrWhiteSpace(filter.Emoji)) >= ControlledEmojiTitles.Length &&
            vm.EmojiFilters.Any(static filter => filter.SearchText.Contains("library", StringComparison.OrdinalIgnoreCase)) &&
            vm.EmojiFilters.Any(static filter => filter.SearchText.Contains("launch", StringComparison.OrdinalIgnoreCase)));

        await Assert.That(filtersReady).IsTrue();
    }

    private static readonly (string TaskId, string Title, string Emoji)[] ControlledEmojiTitles =
    [
        (MainWindowViewModelFixture.RootTask2Id, "🚀 Alpha launch target", "🚀"),
        (MainWindowViewModelFixture.RootTask3Id, "🧰 Beta tools target", "🧰"),
        (MainWindowViewModelFixture.RootTask4Id, "🧪 Delta assay target", "🧪"),
        (MainWindowViewModelFixture.RootTask5Id, "📚 Epsilon library target", "📚"),
        (MainWindowViewModelFixture.RootTask6Id, "❌ Gamma blocked target", "❌"),
        (MainWindowViewModelFixture.RootTask7Id, "✅ Zeta done target", "✅"),
        (MainWindowViewModelFixture.SubTask41Id, "🔧 Nested repair target", "🔧")
    ];

    private static TextBox GetEmojiFilterInput(EmojiFilterMultiSelectSearchBox control)
    {
        return control.FindControl<TextBox>("PART_Input") ??
               throw new InvalidOperationException("Emoji filter input was not found.");
    }

    private static PathIcon? FindEmojiFilterDropDownGlyph(EmojiFilterMultiSelectSearchBox control)
    {
        return control.FindControl<PathIcon>("PART_DropDownGlyph");
    }

    private static TextBlock GetEmojiFilterExcludeMarker(EmojiFilterMultiSelectSearchBox control)
    {
        return control.FindControl<TextBlock>("PART_ExcludeMarker") ??
               throw new InvalidOperationException("Emoji filter exclude marker was not found.");
    }

    private static Border GetEmojiFilterDropDown(EmojiFilterMultiSelectSearchBox control)
    {
        return control.FindControl<Border>("PART_DropDown") ??
               throw new InvalidOperationException("Emoji filter dropdown was not found.");
    }

    private static ListBox GetEmojiFilterList(EmojiFilterMultiSelectSearchBox control)
    {
        return control.FindControl<ListBox>("PART_List") ??
               throw new InvalidOperationException("Emoji filter list was not found.");
    }

    private static TextBlock GetEmojiFilterNoMatches(EmojiFilterMultiSelectSearchBox control)
    {
        return control.FindControl<TextBlock>("PART_NoMatches") ??
               throw new InvalidOperationException("Emoji filter no-matches text was not found.");
    }

    private static Border GetEmojiFilterNoMatchesPanel(EmojiFilterMultiSelectSearchBox control)
    {
        return control.FindControl<Border>("PART_NoMatchesPanel") ??
               throw new InvalidOperationException("Emoji filter no-matches panel was not found.");
    }

    private static IReadOnlyList<EmojiFilter> GetEmojiFilterListItems(ListBox list)
    {
        return ((IEnumerable?)list.ItemsSource ?? list.Items)
            .OfType<EmojiFilter>()
            .ToArray();
    }

    private static IReadOnlyList<ListBoxItem> GetVisibleEmojiListBoxItems(ListBox list)
    {
        return list.GetVisualDescendants()
            .OfType<ListBoxItem>()
            .Where(IsVisibleAndArranged)
            .ToArray();
    }

    private static void AssertVisibleItemsStayInsideDropDown(Border dropDown, ListBox list)
    {
        var visibleItems = GetVisibleEmojiListBoxItems(list);
        if (visibleItems.Count == 0)
        {
            throw new InvalidOperationException("Expected visible emoji filter rows.");
        }

        var listBounds = GetBoundsRelativeTo(dropDown, list);
        foreach (var item in visibleItems)
        {
            var itemBounds = GetBoundsRelativeTo(dropDown, item);
            if (itemBounds.Bottom <= listBounds.Top + 1 ||
                itemBounds.Top >= listBounds.Bottom - 1)
            {
                continue;
            }

            if (itemBounds.Top < listBounds.Top - 1 ||
                itemBounds.Bottom > listBounds.Bottom + 1 ||
                itemBounds.Top < -1 ||
                itemBounds.Bottom > dropDown.Bounds.Height + 1)
            {
                throw new InvalidOperationException(
                    $"Emoji filter row is clipped by dropdown bounds: " +
                    $"itemTop={itemBounds.Top:F1}; itemBottom={itemBounds.Bottom:F1}; " +
                    $"listTop={listBounds.Top:F1}; listBottom={listBounds.Bottom:F1}; dropdownHeight={dropDown.Bounds.Height:F1}.");
            }
        }
    }

    private static async Task AssertEmojiRowsMeasureContentAndCenterVertically(ListBox list)
    {
        var visibleItems = GetVisibleEmojiListBoxItems(list);
        await Assert.That(visibleItems).IsNotEmpty();

        foreach (var item in visibleItems)
        {
            var rowControls = item.GetVisualDescendants()
                .OfType<Control>()
                .Where(static control =>
                    control is CheckBox ||
                    control.Classes.Contains("EmojiFilterItemEmoji") ||
                    control.Classes.Contains("EmojiFilterItemTitle"))
                .Where(IsVisibleAndArranged)
                .ToArray();
            await Assert.That(rowControls).IsNotEmpty();

            var rowCenterY = item.Bounds.Height / 2d;
            var tallestContentHeight = rowControls.Max(static control => control.Bounds.Height);
            await Assert.That(item.Bounds.Height).IsGreaterThanOrEqualTo(tallestContentHeight);

            foreach (var control in rowControls)
            {
                var bounds = GetBoundsRelativeTo(item, control);
                await Assert.That(bounds.Top).IsGreaterThanOrEqualTo(-1);
                await Assert.That(bounds.Bottom).IsLessThanOrEqualTo(item.Bounds.Height + 1);
                await Assert.That(Math.Abs(GetCenterY(bounds) - rowCenterY)).IsLessThanOrEqualTo(2);
            }
        }
    }

    private static async Task AssertEmojiRowsReserveToggleSlotAndIndentByDepth(ListBox list)
    {
        var rows = GetVisibleEmojiListBoxItems(list)
            .Select(item => new
            {
                Item = item,
                Filter = item.DataContext as EmojiFilter,
                CheckBox = item.GetVisualDescendants()
                    .OfType<CheckBox>()
                    .FirstOrDefault(IsVisibleAndArranged)
            })
            .Where(static row => row.Filter != null && row.CheckBox != null)
            .ToArray();
        await Assert.That(rows).IsNotEmpty();

        var rootRows = rows.Where(static row => row.Filter!.HierarchyDepth == 0).ToArray();
        await Assert.That(rootRows).IsNotEmpty();
        var rootCheckBoxLeft = GetBoundsRelativeTo(list, rootRows[0].CheckBox!).Left;

        foreach (var row in rows)
        {
            var checkBoxLeft = GetBoundsRelativeTo(list, row.CheckBox!).Left;
            var expectedLeft = rootCheckBoxLeft + row.Filter!.HierarchyIndentWidth;
            await Assert.That(Math.Abs(checkBoxLeft - expectedLeft)).IsLessThanOrEqualTo(1);
        }

        var rootWithChildren = rootRows.FirstOrDefault(static row => row.Filter!.HasHierarchyChildren);
        var rootWithoutChildren = rootRows.FirstOrDefault(static row => !row.Filter!.HasHierarchyChildren);
        await Assert.That(rootWithChildren).IsNotNull();
        await Assert.That(rootWithoutChildren).IsNotNull();
        var rootWithChildrenLeft = GetBoundsRelativeTo(list, rootWithChildren!.CheckBox!).Left;
        var rootWithoutChildrenLeft = GetBoundsRelativeTo(list, rootWithoutChildren!.CheckBox!).Left;
        await Assert.That(Math.Abs(rootWithChildrenLeft - rootWithoutChildrenLeft)).IsLessThanOrEqualTo(1);
    }

    private static IReadOnlyList<string?> GetVisibleEmojiItemTexts(ListBox list)
    {
        return list.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(textBlock => textBlock.Classes.Contains("EmojiFilterItemEmoji") && IsVisibleAndArranged(textBlock))
            .Select(textBlock => textBlock.Text)
            .ToArray();
    }

    private static IReadOnlyList<string> GetVisibleEmojiItemTitleTexts(ListBox list)
    {
        return list.GetVisualDescendants()
            .OfType<TextBlock>()
            .Where(textBlock => textBlock.Classes.Contains("EmojiFilterItemTitle") && IsVisibleAndArranged(textBlock))
            .Select(textBlock => textBlock.Text ?? string.Empty)
            .ToArray();
    }

    private static CheckBox FindVisibleCheckBox(Control root)
    {
        return root.GetVisualDescendants()
            .OfType<CheckBox>()
            .First(IsVisibleAndArranged);
    }

    private static bool IsEmojiDropDownOpen(EmojiFilterMultiSelectSearchBox control)
    {
        return GetEmojiFilterPopup(control).IsOpen;
    }

    private static Popup GetEmojiFilterPopup(EmojiFilterMultiSelectSearchBox control)
    {
        return control.FindControl<Popup>("PART_DropDownPopup") ??
               throw new InvalidOperationException("Emoji filter dropdown popup was not found.");
    }

    private static async Task ClickControlAsync(
        Window window,
        Control control,
        MouseButton button = MouseButton.Left,
        RawInputModifiers modifiers = RawInputModifiers.None)
    {
        var point = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window);
        if (!point.HasValue)
        {
            throw new InvalidOperationException($"Cannot translate click point for {control.GetType().Name}.");
        }

        window.MouseDown(point.Value, button, modifiers);
        RunLayoutJobs();
        window.MouseUp(point.Value, button, modifiers);
        RunLayoutJobs();
        await Task.Yield();
    }

    private static void PressKey(
        Window window,
        Key key,
        PhysicalKey physicalKey,
        RawInputModifiers modifiers = RawInputModifiers.None)
    {
        window.KeyPress(key, modifiers, physicalKey, null);
        RunLayoutJobs();
    }

    private static void TypeText(Window window, string text)
    {
        window.KeyTextInput(text);
        RunLayoutJobs();
    }

    private static T? FindControlInDetachedContent<T>(Control root, string automationId)
        where T : Control
    {
        if (root is T typedRoot && AutomationProperties.GetAutomationId(root) == automationId)
        {
            return typedRoot;
        }

        return root.GetVisualDescendants()
            .OfType<T>()
            .FirstOrDefault(control => AutomationProperties.GetAutomationId(control) == automationId) ??
            root.GetLogicalDescendants()
                .OfType<T>()
                .FirstOrDefault(control => AutomationProperties.GetAutomationId(control) == automationId);
    }

    private static bool IsVisibleAndArranged(Control control)
    {
        return control.IsVisible &&
               control.Bounds.Width > 0 &&
               control.Bounds.Height > 0;
    }

    private static bool WaitFor(Func<bool> predicate, int timeoutMilliseconds = 2000)
    {
        var start = DateTime.UtcNow;

        while ((DateTime.UtcNow - start).TotalMilliseconds < timeoutMilliseconds)
        {
            if (predicate())
            {
                return true;
            }

            RunLayoutJobs();
            Thread.Sleep(10);
        }

        return predicate();
    }

    private static Rect GetBoundsRelativeTo(Visual relativeTo, Control control)
    {
        var topLeft = control.TranslatePoint(new Point(0, 0), relativeTo);
        if (!topLeft.HasValue)
        {
            throw new InvalidOperationException($"Cannot translate point for control {control.GetType().Name}.");
        }

        return new Rect(topLeft.Value, control.Bounds.Size);
    }

    private static double GetCenterY(Rect bounds)
    {
        return bounds.Top + bounds.Height / 2d;
    }
    internal static class EmojiScenarios
    {
        public static async Task Toolbar_EmojiFilters_OpenFullListThenSearchAndToggleWithoutClosing()
        {
            await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
            await session.DispatchAsync(async () =>
            {
                var fixture = new MainWindowViewModelFixture();
                Window? window = null;

                try
                {
                    var vm = fixture.MainWindowViewModelTest;
                    await vm.Connect();
                    vm.AllTasksMode = true;
                    vm.DetailsAreOpen = false;
                    await PrepareEmojiFilterData(vm);

                    var view = new MainControl { DataContext = vm };
                    window = CreateWindow(view, 390, 760);
                    window.Show();
                    RunLayoutJobs();
                    SelectTab(view, 0);

                    var toolbar = FindVisibleFilterToolbar(view);
                    var (includeControl, excludeControl) = FindVisibleToolbarEmojiFilterControls(toolbar);
                    var includeInput = GetEmojiFilterInput(includeControl);
                    var excludeInput = GetEmojiFilterInput(excludeControl);

                    await Assert.That(GetEmojiFilterExcludeMarker(includeControl).IsVisible).IsFalse();
                    await Assert.That(GetEmojiFilterExcludeMarker(excludeControl).IsVisible).IsTrue();
                    await Assert.That(excludeInput.Classes.Contains("Exclude")).IsTrue();
                    await Assert.That(includeInput.VerticalContentAlignment).IsEqualTo(VerticalAlignment.Center);
                    await Assert.That(GetEmojiFilterPopup(includeControl).ShouldUseOverlayLayer).IsFalse();

                    await ClickControlAsync(window, includeInput);
                    RunLayoutJobs();

                    var includeList = GetEmojiFilterList(includeControl);
                    var includeListItems = GetEmojiFilterListItems(includeList);
                    await Assert.That(includeListItems.Count).IsEqualTo(vm.EmojiFilters.Count);
                    await Assert.That(includeListItems[0].Title).IsEqualTo("All");
                    await Assert.That(includeListItems[0].Emoji).IsEqualTo(string.Empty);
                    await Assert.That(includeListItems.Any(static item => item.HierarchyDepth > 0)).IsTrue();
                    await Assert.That(includeListItems.First(static item => item.HierarchyDepth > 0).DisplayTitle)
                        .IsEqualTo("Nested repair target");
                    await Assert.That(includeListItems.Skip(1).All(static item =>
                        item.HierarchyDepth >= 0 &&
                        item.HierarchyIndentWidth == item.HierarchyDepth * 16d &&
                        item.HierarchyToggleGlyph == (item.HasHierarchyChildren
                            ? item.IsHierarchyExpanded ? "▾" : "▸"
                            : string.Empty))).IsTrue();
                    await AssertEmojiRowsMeasureContentAndCenterVertically(includeList);
                    await AssertEmojiRowsReserveToggleSlotAndIndentByDepth(includeList);

                    var inputBounds = GetBoundsRelativeTo(window, includeInput);
                    var dropDown = GetEmojiFilterDropDown(includeControl);
                    var dropDownBounds = GetBoundsRelativeTo(window, dropDown);
                    await Assert.That(Math.Abs(dropDownBounds.Left - inputBounds.Left)).IsLessThanOrEqualTo(2);
                    await Assert.That(Math.Abs(dropDownBounds.Top - inputBounds.Bottom)).IsLessThanOrEqualTo(2);
                    AssertVisibleItemsStayInsideDropDown(dropDown, includeList);

                    await ClickControlAsync(window, includeInput);
                    RunLayoutJobs();

                    await Assert.That(AutomationProperties.GetAutomationId(includeInput)).IsEqualTo("IncludeEmojiFilterSearchBox");
                    await Assert.That(includeInput.Text).IsEqualTo(string.Empty);
                    await Assert.That(includeInput.PlaceholderText).IsEqualTo(L10n.Get("EmojiFilterSearchWatermark"));

                    var libraryFilter = vm.EmojiFilters.First(filter =>
                        filter.SearchText.Contains("library", StringComparison.OrdinalIgnoreCase));
                    TypeText(window, "library");
                    RunLayoutJobs();

                    await Assert.That(includeInput.Text).IsEqualTo("library");
                    var filteredItems = GetEmojiFilterListItems(includeList);
                    await Assert.That(filteredItems.Count).IsEqualTo(1);
                    await Assert.That(filteredItems[0].SearchText).IsEqualTo(libraryFilter.SearchText);
                    await Assert.That(GetVisibleEmojiItemTexts(includeList).Any(text => text == libraryFilter.Emoji)).IsTrue();
                    await Assert.That(GetVisibleEmojiItemTitleTexts(includeList)).IsEquivalentTo([libraryFilter.DisplayTitle]);
                    await Assert.That(libraryFilter.ShowTasks).IsFalse();

                    var libraryCheckBox = FindVisibleCheckBox(includeList);
                    await ClickControlAsync(window, libraryCheckBox);
                    RunLayoutJobs();

                    await Assert.That(libraryFilter.ShowTasks).IsTrue();
                    await Assert.That(IsEmojiDropDownOpen(includeControl)).IsTrue();

                    var currentInputBounds = GetBoundsRelativeTo(window, includeInput);
                    var sideDismissPoint = new Point(
                        Math.Min(window.Bounds.Width - 6, currentInputBounds.Right + 24),
                        GetCenterY(currentInputBounds));
                    window.MouseDown(sideDismissPoint, MouseButton.Left);
                    RunLayoutJobs();
                    window.MouseUp(sideDismissPoint, MouseButton.Left);
                    RunLayoutJobs();

                    await Assert.That(IsEmojiDropDownOpen(includeControl)).IsFalse();

                    await ClickControlAsync(window, excludeInput);
                    RunLayoutJobs();

                    await Assert.That(IsEmojiDropDownOpen(excludeControl)).IsTrue();
                    var excludeList = GetEmojiFilterList(excludeControl);
                    await Assert.That(GetEmojiFilterListItems(excludeList).Count).IsEqualTo(vm.EmojiExcludeFilters.Count);
                }
                finally
                {
                    window?.Close();
                    await fixture.CleanTasksAsync();
                }
            }, CancellationToken.None);
        }

        public static async Task Toolbar_EmojiFilters_AllItemTogglesEveryEmojiFilter()
        {
            await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
            await session.DispatchAsync(async () =>
            {
                var fixture = new MainWindowViewModelFixture();
                Window? window = null;

                try
                {
                    var vm = fixture.MainWindowViewModelTest;
                    await vm.Connect();
                    vm.AllTasksMode = true;
                    vm.DetailsAreOpen = false;
                    await PrepareEmojiFilterData(vm);

                    var view = new MainControl { DataContext = vm };
                    window = CreateWindow(view, 390, 760);
                    window.Show();
                    RunLayoutJobs();
                    SelectTab(view, 0);

                    var toolbar = FindVisibleFilterToolbar(view);
                    var (includeControl, _) = FindVisibleToolbarEmojiFilterControls(toolbar);
                    await ClickControlAsync(window, GetEmojiFilterInput(includeControl));
                    RunLayoutJobs();

                    var includeList = GetEmojiFilterList(includeControl);
                    var allFilter = GetEmojiFilterListItems(includeList)[0];
                    await Assert.That(allFilter.Title).IsEqualTo("All");

                    includeList.SelectedItem = allFilter;
                    includeList.Focus();
                    RunLayoutJobs();
                    await Assert.That(includeList.SelectedItem).IsEqualTo(allFilter);

                    PressKey(window, Key.Space, PhysicalKey.Space);
                    RunLayoutJobs();

                    await Assert.That(vm.EmojiFilters.Where(static filter => !string.IsNullOrWhiteSpace(filter.Emoji)).All(static filter => filter.ShowTasks)).IsTrue();

                    includeList.SelectedItem = allFilter;
                    includeList.Focus();
                    RunLayoutJobs();

                    PressKey(window, Key.Space, PhysicalKey.Space);
                    RunLayoutJobs();

                    await Assert.That(vm.EmojiFilters.All(static filter => !filter.ShowTasks)).IsTrue();
                    await Assert.That(IsEmojiDropDownOpen(includeControl)).IsTrue();
                }
                finally
                {
                    window?.Close();
                    await fixture.CleanTasksAsync();
                }
            }, CancellationToken.None);
        }

        public static async Task Toolbar_EmojiFilters_NoMatchesShowsWarningAndKeepsFullList()
        {
            await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
            await session.DispatchAsync(async () =>
            {
                var fixture = new MainWindowViewModelFixture();
                Window? window = null;

                try
                {
                    var vm = fixture.MainWindowViewModelTest;
                    await vm.Connect();
                    vm.AllTasksMode = true;
                    vm.DetailsAreOpen = false;
                    await PrepareEmojiFilterData(vm);

                    var view = new MainControl { DataContext = vm };
                    window = CreateWindow(view, 390, 760);
                    window.Show();
                    RunLayoutJobs();
                    SelectTab(view, 0);

                    var toolbar = FindVisibleFilterToolbar(view);
                    var (includeControl, _) = FindVisibleToolbarEmojiFilterControls(toolbar);
                    var includeInput = GetEmojiFilterInput(includeControl);
                    await ClickControlAsync(window, includeInput);
                    await ClickControlAsync(window, includeInput);
                    RunLayoutJobs();

                    includeInput.Text = "zzzz-no-tag";
                    RunLayoutJobs();

                    var includeList = GetEmojiFilterList(includeControl);
                    var noMatchesPanel = GetEmojiFilterNoMatchesPanel(includeControl);
                    var noMatches = GetEmojiFilterNoMatches(includeControl);

                    await Assert.That(noMatchesPanel.IsVisible).IsTrue();
                    await Assert.That(noMatchesPanel.Background).IsNotNull();
                    await Assert.That(noMatchesPanel.Background).IsAssignableTo<ISolidColorBrush>();
                    await Assert.That(((ISolidColorBrush)noMatchesPanel.Background!).Color.A).IsEqualTo(byte.MaxValue);
                    await Assert.That(noMatches.Text).IsEqualTo(L10n.Get("EmojiFilterNoMatches"));
                    await Assert.That(includeList.IsVisible).IsTrue();
                    await Assert.That(GetEmojiFilterListItems(includeList).Count).IsEqualTo(vm.EmojiFilters.Count);
                    await Assert.That(vm.EmojiFilters.Any(static filter => filter.ShowTasks)).IsFalse();
                }
                finally
                {
                    window?.Close();
                    await fixture.CleanTasksAsync();
                }
            }, CancellationToken.None);
        }

        public static async Task Toolbar_EmojiFilters_KeyboardFlowOpensSearchTogglesAndClosesPopup()
        {
            await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
            await session.DispatchAsync(async () =>
            {
                var fixture = new MainWindowViewModelFixture();
                Window? window = null;

                try
                {
                    var vm = fixture.MainWindowViewModelTest;
                    await vm.Connect();
                    vm.AllTasksMode = true;
                    vm.DetailsAreOpen = false;
                    await PrepareEmojiFilterData(vm);

                    var view = new MainControl { DataContext = vm };
                    window = CreateWindow(view, 390, 760);
                    window.Show();
                    RunLayoutJobs();
                    SelectTab(view, 0);

                    var toolbar = FindVisibleFilterToolbar(view);
                    var (includeControl, _) = FindVisibleToolbarEmojiFilterControls(toolbar);
                    var includeInput = GetEmojiFilterInput(includeControl);
                    includeInput.Focus();
                    PressKey(window, Key.Enter, PhysicalKey.Enter);
                    RunLayoutJobs();

                    await Assert.That(IsEmojiDropDownOpen(includeControl)).IsTrue();

                    PressKey(window, Key.F2, PhysicalKey.F2);
                    RunLayoutJobs();

                    await Assert.That(AutomationProperties.GetAutomationId(includeInput)).IsEqualTo("IncludeEmojiFilterSearchBox");
                    includeInput.Text = "launch";
                    RunLayoutJobs();

                    var includeList = GetEmojiFilterList(includeControl);
                    includeList.Focus();
                    includeList.SelectedIndex = 0;
                    var launchFilter = GetEmojiFilterListItems(includeList).Single();
                    PressKey(window, Key.Space, PhysicalKey.Space);
                    RunLayoutJobs();

                    await Assert.That(launchFilter.ShowTasks).IsTrue();
                    await Assert.That(IsEmojiDropDownOpen(includeControl)).IsTrue();

                    includeInput.Focus();
                    PressKey(window, Key.Escape, PhysicalKey.Escape);
                    RunLayoutJobs();

                    await Assert.That(includeInput.Text).IsEqualTo(string.Empty);
                    await Assert.That(IsEmojiDropDownOpen(includeControl)).IsTrue();

                    PressKey(window, Key.Escape, PhysicalKey.Escape);
                    RunLayoutJobs();

                    await Assert.That(IsEmojiDropDownOpen(includeControl)).IsFalse();
                    await Assert.That(AutomationProperties.GetAutomationId(includeInput)).IsEqualTo("IncludeEmojiFilterSummaryBox");
                }
                finally
                {
                    window?.Close();
                    await fixture.CleanTasksAsync();
                }
            }, CancellationToken.None);
        }

        public static async Task RoadmapToolbar_EmojiFilters_UsesSearchableMultiSelectDropdown()
        {
            await using var session = SafeHeadlessUnitTestSession.StartNew(typeof(App));
            await session.DispatchAsync(async () =>
            {
                var fixture = new MainWindowViewModelFixture();
                Window? window = null;

                try
                {
                    var vm = fixture.MainWindowViewModelTest;
                    await vm.Connect();
                    vm.AllTasksMode = true;
                    vm.DetailsAreOpen = false;
                    await PrepareEmojiFilterData(vm);

                    var view = new MainControl { DataContext = vm };
                    window = CreateWindow(view, 390, 760);
                    window.Show();
                    RunLayoutJobs();
                    SelectTab(view, 8);

                    var toolbar = FindVisibleRoadmapFilterToolbar(view);
                    var (includeControl, excludeControl) = FindVisibleToolbarEmojiFilterControls(toolbar);
                    await ClickControlAsync(window, GetEmojiFilterInput(includeControl));
                    RunLayoutJobs();

                    await Assert.That(GetEmojiFilterListItems(GetEmojiFilterList(includeControl))).IsNotEmpty();
                    await Assert.That(GetEmojiFilterInput(excludeControl).Classes.Contains("Exclude")).IsTrue();
                }
                finally
                {
                    window?.Close();
                    await fixture.CleanTasksAsync();
                }
            }, CancellationToken.None);
        }
    }
}
