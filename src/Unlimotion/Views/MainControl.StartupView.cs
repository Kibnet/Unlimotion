using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using DynamicData;
using Unlimotion.ViewModel;

namespace Unlimotion.Views;

public partial class MainControl
{
    private double? _savedTabWidth;

    private SavedTabLayout? CaptureTabLayout()
    {
        if (MainNavigationSplitView.IsPaneOpen || MainTabsHost.Bounds.Width <= 0) return null;
        var tabs = MainTabs.Items.OfType<TabItem>().ToArray();
        return new SavedTabLayout(tabs.Select(tab => tab.IsVisible).ToArray(),
            MainTabsOverflowButton.Margin.Left, MainTabsHost.Bounds.Width);
    }

    private void ApplySavedTabLayout(SavedTabLayout? layout, Grid grid, int selected)
    {
        var tabs = MainTabs.Items.OfType<TabItem>().ToArray();
        if (layout?.Visible is not { } visible || visible.Length != tabs.Length || !visible[selected] ||
            layout.Width is <= 0 or > 16384 || layout.MenuLeft < 0 || layout.MenuLeft > layout.Width) return;

        // Only seed the first frame. The normal layout pass still handles rotation,
        // folding, font changes and localization using the current viewport.
        for (var i = 0; i < tabs.Length; i++)
            tabs[i].IsVisible = visible[i];
        _savedTabWidth = layout.Width;
        ApplyMainTabsHostWidth(layout.Width);
        ApplyMainTabsWidth(layout.Width);
        MainTabsOverflowButton.Margin = new Thickness(layout.MenuLeft, 0, 0, 0);
        MainTabsOverflowButton.IsVisible = visible.Contains(false);
        if (layout.Width <= NarrowFilterToolbarMaxWidth)
        {
            foreach (var toolbar in grid.Children.OfType<Grid>().Where(g => g.Classes.Contains("FilterToolbar")))
                foreach (var bar in toolbar.Children.OfType<SearchControl.SearchBar>())
                    if (bar.Content is SearchControl.SearchControl editor) editor.MinWidth = 0;
        }
    }

    internal static bool IsTaskList(string tab) => KnownMainTaskTreeNames.Contains(tab + "Tree");

    private static TaskTabEmojiFilterState? EmojiState(MainWindowViewModel vm, string tab) => tab switch
    {
        "LastCreated" => vm.LastCreatedEmoji,
        "LastUpdated" => vm.LastUpdatedEmoji,
        "Unlocked" => vm.UnlockedEmoji,
        "InProgress" => vm.InProgressEmoji,
        "Completed" => vm.CompletedEmoji,
        "Archived" => vm.ArchivedEmoji,
        "LastOpened" => vm.LastOpenedEmoji,
        _ => null
    };

    private static DateFilter? Dates(MainWindowViewModel vm, string tab) => tab switch
    {
        "LastCreated" => vm.LastCreatedDateFilter,
        "LastUpdated" => vm.LastUpdatedDateFilter,
        "Completed" => vm.CompletedDateFilter,
        "Archived" => vm.ArchivedDateFilter,
        _ => null
    };

    private static SavedTaskRow? CaptureRow(TaskItemViewModel task, TaskWrapperViewModel? wrapper)
    {
        if (task.IsMissingFromStorage || task.HasPendingEditableChanges) return null;
        var path = new Stack<string>();
        for (var parent = wrapper?.Parent; parent != null; parent = parent.Parent)
        {
            if (path.Count == 32) return null;
            path.Push(parent.Id);
        }
        var description = task.Description ?? "";
        if (description.Length > StartupViewCache.DescriptionLimit)
            description = description[..(StartupViewCache.DescriptionLimit - 1)] + "…";
        return new(task.Id, task.Title, description, task.Status, path.ToArray(), wrapper?.IsExpanded == true);
    }

    internal SavedTaskView? CaptureStartupView(MainWindowViewModel vm)
    {
        var index = MainTabs.SelectedIndex;
        if (index < 0 || index >= KnownMainTaskTreeNames.Length) return null;
        var name = KnownMainTaskTreeNames[index];
        var tree = this.FindControl<TreeView>(name);
        if (tree == null) return null;
        var tab = name[..^4];
        var visible = tree.GetVisualDescendants().OfType<TreeViewItem>()
            .Where(item => item.IsEffectivelyVisible && item.DataContext is TaskWrapperViewModel)
            .Select(item => (Y: item.TranslatePoint(default, tree)?.Y, Row: (TaskWrapperViewModel)item.DataContext!))
            .Where(item => item.Y >= -12 && item.Y < tree.Bounds.Height)
            .OrderBy(item => item.Y).Select(item => item.Row).Take(StartupViewCache.Limit).ToList();
        var last = visible.LastOrDefault();
        while (last?.Parent != null) last = last.Parent;
        var start = last == null ? 0 : tree.Items.IndexOf(last) + 1;
        for (var i = start; i < tree.Items.Count && visible.Count < StartupViewCache.Limit; i++)
            if (tree.Items[i] is TaskWrapperViewModel item) visible.Add(item);
        var rows = visible.Select(w => CaptureRow(w.TaskItem, w)).OfType<SavedTaskRow>().ToArray();
        if (rows.Length == 0) return null;
        var selected = vm.CurrentTaskItem == null ? null :
            CaptureRow(vm.CurrentTaskItem, tree.SelectedItem is TaskWrapperViewModel w && w.TaskItem == vm.CurrentTaskItem ? w : null);
        var emoji = EmojiState(vm, tab);
        var date = Dates(vm, tab);
        var filters = new SavedViewFilters(
            (emoji?.IncludeFilters ?? vm.EmojiFilters).Where(f => f.ShowTasks).Select(f => f.Emoji).ToArray(),
            (emoji?.ExcludeFilters ?? vm.EmojiExcludeFilters).Where(f => f.ShowTasks).Select(f => f.Emoji).ToArray(),
            vm.UnlockedTimeFilters.Where(f => f.ShowTasks).Select(f => f.ResourceKey).ToArray(),
            vm.DurationFilters.Where(f => f.ShowTasks).Select(f => f.ResourceKey).ToArray(),
            date?.CurrentOption?.Id, date?.IsCustom == true, date?.From, date?.To);
        return new(tab, vm.Search.SearchText ?? "", StartupViewCache.Preferences(vm), filters,
            rows, selected, selected != null && vm.DetailsAreOpen,
            vm.LastOpenedSource.Items.Where(w => w.SpecialDateTime.HasValue).TakeLast(StartupViewCache.Limit)
                .Select(w => new SavedVisit(w.Id, w.SpecialDateTime!.Value)).ToArray(), CaptureTabLayout());
    }

    internal StartupTaskList ShowStartupView(MainWindowViewModel vm, SavedTaskView view)
    {
        var index = Array.IndexOf(KnownMainTaskTreeNames, view.Tab + "Tree");
        if (index < 0 || this.FindControl<TreeView>(view.Tab + "Tree") is not { Parent: Grid grid } tree)
            throw new InvalidOperationException("The saved task tab is unavailable.");

        vm.Search.SearchText = view.Search;
        var preview = new StartupTaskList(view, vm);
        vm.IsShowingSavedView = true;
        try
        {
            SelectMainTabFromOverflow(MainTabs.Items.OfType<TabItem>().ElementAt(index));
            foreach (var tab in MainTabs.Items.OfType<TabItem>()) tab.IsEnabled = tab.IsSelected;
            MainTabsOverflowButton.IsEnabled = false;
            Grid.SetRow(preview, Grid.GetRow(tree));
            EnsureTaskFilters(grid);
            ApplySavedTabLayout(view.Layout, grid, index);
            grid.Children.Add(preview);
            tree.IsVisible = false;
            TaskDetailsPanelRoot.Children.Add(preview.Card);
            return preview;
        }
        catch
        {
            HideStartupView(vm, preview);
            throw;
        }
    }

    internal void HideStartupView(MainWindowViewModel vm, StartupTaskList preview)
    {
        preview.StopObservingSearch();
        if (preview.Parent is Grid grid) grid.Children.Remove(preview);
        if (this.FindControl<TreeView>(preview.View.Tab + "Tree") is { } tree) tree.IsVisible = true;
        TaskDetailsPanelRoot.Children.Remove(preview.Card);
        foreach (var tab in MainTabs.Items.OfType<TabItem>()) tab.IsEnabled = true;
        MainTabsOverflowButton.IsEnabled = true;
        _savedTabWidth = null;
        QueueMainTabsOverflowUpdate();
        vm.IsShowingSavedView = false;
        if (vm.CurrentTaskItem == null) vm.DetailsAreOpen = false;
    }

    internal void RestoreStartupView(MainWindowViewModel vm, StartupTaskList preview)
    {
        if (!ReferenceEquals(DataContext, vm)) return;
        try { RestoreAfterLayout(vm, preview); }
        catch (Exception ex) { Debug.WriteLine(ex); }
    }

    private void RestoreAfterLayout(MainWindowViewModel vm, StartupTaskList preview)
    {
        var view = preview.View;
        var index = Array.IndexOf(KnownMainTaskTreeNames, view.Tab + "Tree");
        if (index < 0 || vm.taskRepository == null) return;
        // Opening the live detail panel records its own visit.
        var history = preview.Details && view.History.LastOrDefault()?.Id == preview.Selection?.Id
            ? view.History.SkipLast(1) : view.History;
        vm.RestoreOpenedTasks(history.Select(visit => (visit.Id, visit.Opened)));
        var filters = view.Filters;
        var emoji = EmojiState(vm, view.Tab);
        foreach (var f in emoji?.IncludeFilters ?? vm.EmojiFilters) f.ShowTasks = filters.Include.Contains(f.Emoji);
        foreach (var f in emoji?.ExcludeFilters ?? vm.EmojiExcludeFilters) f.ShowTasks = filters.Exclude.Contains(f.Emoji);
        foreach (var f in vm.UnlockedTimeFilters) f.ShowTasks = filters.Times.Contains(f.ResourceKey);
        foreach (var f in vm.DurationFilters) f.ShowTasks = filters.Durations.Contains(f.ResourceKey);
        if (Dates(vm, view.Tab) is { } date)
        {
            if (filters.Custom)
            {
                date.IsCustom = true;
                date.From = filters.From;
                date.To = filters.To;
            }
            else if (vm.DateFilterDefinitions.FirstOrDefault(o => o.Id == filters.DateOption) is { } option)
                date.SetDateTimes(option);
        }
        SelectMainTabFromOverflow(MainTabs.Items.OfType<TabItem>().ElementAt(index));
        var selected = preview.Selection;
        var anchor = preview.Anchor;
        var repository = vm.taskRepository;
        var details = preview.Details;
        if (selected != null)
        {
            var match = vm.taskRepository.Tasks.Lookup(selected.Id);
            vm.CurrentTaskItem = match.HasValue && !match.Value.IsMissingFromStorage ? match.Value : null;
            vm.DetailsAreOpen = vm.CurrentTaskItem != null && details;
        }
        var query = vm.Search.SearchText;
        Dispatcher.UIThread.Post(() =>
        {
            if (vm.Search.SearchText != query || !ReferenceEquals(repository, vm.taskRepository) || !ReferenceEquals(DataContext, vm) || MainTabs.SelectedIndex != index || this.FindControl<TreeView>(view.Tab + "Tree") is not { } tree) return;
            var expand = vm.Settings.PersistTaskTreeExpansionState;
            TaskWrapperViewModel? Find(SavedTaskRow row)
            {
                var items = tree.Items.OfType<TaskWrapperViewModel>();
                foreach (var id in row.Ancestors)
                {
                    var parent = items.FirstOrDefault(w => w.Id == id);
                    if (parent == null || !expand) return parent;
                    parent.IsExpanded = true;
                    items = parent.SubTasks;
                }
                return items.FirstOrDefault(w => w.Id == row.Id);
            }
            if (expand)
                foreach (var row in view.Rows.Where(r => r.Expanded))
                    if (Find(row) is { } wrapper) wrapper.IsExpanded = true;
            if (selected != null && vm.CurrentTaskItem?.Id == selected.Id &&
                Find(selected) is { } choice && choice.Id == selected.Id)
            {
                var auto = tree.AutoScrollToSelectedItem;
                tree.AutoScrollToSelectedItem = false;
                tree.SelectedItem = choice;
                tree.AutoScrollToSelectedItem = auto;
            }
            if (Find(anchor) is not { } target) return;
            var root = target;
            while (root.Parent != null) root = root.Parent;
            tree.ScrollIntoView(root);
            Dispatcher.UIThread.Post(() =>
            {
                if (MainTabs.SelectedIndex == index && tree.TreeContainerFromItem(target) is TreeViewItem item &&
                    tree.GetVisualDescendants().OfType<ScrollViewer>().FirstOrDefault() is { } scroll &&
                    item.TranslatePoint(default, tree) is { } point)
                    scroll.Offset = new Vector(scroll.Offset.X, scroll.Offset.Y + point.Y);
            }, DispatcherPriority.Loaded);
        }, DispatcherPriority.Loaded);
    }
}
