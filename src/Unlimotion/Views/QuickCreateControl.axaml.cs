using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Threading;
using Unlimotion.ViewModel;
using L10n = Unlimotion.ViewModel.Localization.Localization;

namespace Unlimotion.Views;

public partial class QuickCreateControl : UserControl
{
    private sealed record Choice(TaskItemViewModel? Parent, string Label)
    {
        public override string ToString() => Label;
    }

    private readonly MainWindowViewModel vm;
    private readonly UnifiedTaskStorage storage;
    private readonly SourceAdmissionContext admission;
    private readonly MainControl owner;
    private bool submitted;
    private bool submitByTouch;
    private bool saving;

    internal QuickCreateControl(MainControl owner, MainWindowViewModel vm, UnifiedTaskStorage storage)
    {
        this.owner = owner;
        this.vm = vm;
        this.storage = storage;
        admission = vm.Settings.CaptureSourceAdmission();
        InitializeComponent();
        ParentChoice.ItemsSource = GetChoices();
        ParentChoice.SelectedIndex = 0;
        SubmitButton.IsEnabled = false;
        TitleInput.TextChanged += (_, _) =>
            SubmitButton.IsEnabled = !submitted && !string.IsNullOrWhiteSpace(TitleInput.Text);
        SubmitButton.AddHandler(PointerPressedEvent, (_, e) => submitByTouch = e.Pointer.Type == PointerType.Touch,
            Avalonia.Interactivity.RoutingStrategies.Tunnel);
        SubmitButton.Click += (_, _) => Submit();
        CancelButton.Click += (_, _) => Cancel();
        Dispatcher.UIThread.Post(() =>
        {
            if (IsVisible && Parent != null) TitleInput.Focus();
        }, DispatcherPriority.Loaded);
    }

    private static bool Active(TaskItemViewModel task) =>
        !task.IsMissingFromStorage && task.IsCompleted == false && task.ArchiveDateTime == null && !string.IsNullOrWhiteSpace(task.Title);

    private List<Choice> GetChoices()
    {
        var lastUse = new Dictionary<string, DateTimeOffset>(StringComparer.Ordinal);
        foreach (var child in storage.Tasks.Items)
        foreach (var id in child.Parents)
        {
            if (!lastUse.TryGetValue(id, out var date) || date < child.CreatedDateTime)
                lastUse[id] = child.CreatedDateTime;
        }

        var parents = lastUse.OrderByDescending(pair => pair.Value).ThenBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => storage.Tasks.Lookup(pair.Key))
            .Where(item => item.HasValue && Active(item.Value))
            .Select(item => item.Value).Take(5).ToList();
        var choices = new List<Choice> { new(null, L10n.Get("QuickCreateRoot")) };
        foreach (var parent in parents)
        {
            var label = parent.Title;
            if (parents.Count(p => p.Title == label) > 1)
            {
                var length = Math.Min(8, parent.Id.Length);
                while (length < parent.Id.Length && parents.Any(p => p != parent &&
                           p.Title == label && p.Id.StartsWith(parent.Id[..length], StringComparison.Ordinal)))
                    length++;
                label = $"{parent.Id[..length]} · {label}";
            }
            choices.Add(new Choice(parent, label));
        }
        return choices;
    }

    private bool IsCurrent() =>
        ReferenceEquals(owner.DataContext, vm) && ReferenceEquals(vm.taskRepository, storage) &&
        vm.Settings.IsSourceAdmissionCurrent(admission) && !vm.IsCheckingCachedTasks && Parent != null;

    internal void Cancel()
    {
        if (saving) return;
        if (ParentChoice.IsDropDownOpen) ParentChoice.IsDropDownOpen = false;
        else owner.CloseQuickCreate(this);
    }

    internal void HandleKey(KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            e.Handled = true;
            Cancel();
        }
        else if (e.Key == Key.Enter && TitleInput.IsFocused)
        {
            e.Handled = true;
            if (e.KeyModifiers == KeyModifiers.None) Submit();
        }
    }

    private async void Submit()
    {
        if (submitted || string.IsNullOrWhiteSpace(TitleInput.Text)) return;
        submitted = true;
        SubmitButton.IsEnabled = false;
        if (!IsCurrent() || ParentChoice.SelectedItem is not Choice choice ||
            choice.Parent is { } parent && (!Active(parent) ||
                storage.Tasks.Lookup(parent.Id) is not { HasValue: true } current ||
                !ReferenceEquals(current.Value, parent)))
        {
            ShowError("QuickCreateStale");
            return;
        }

        saving = true;
        TitleInput.IsReadOnly = true;
        ParentChoice.IsEnabled = CancelButton.IsEnabled = false;
        TaskItemViewModel task;
        try
        {
            task = await storage.AddNamedAsync(TitleInput.Text.Trim(), choice.Parent);
        }
        catch (Exception)
        {
            ShowError("QuickCreateFailed");
            return;
        }
        finally
        {
            saving = false;
            CancelButton.IsEnabled = true;
        }

        var select = IsCurrent();
        if (select && submitByTouch &&
            SubmitButton.TranslatePoint(default, owner) is { } origin &&
            Application.Current?.PlatformSettings is { } settings)
        {
            owner.GuardQuickCreateDoubleTap(new Rect(origin, SubmitButton.Bounds.Size),
                settings.GetDoubleTapTime(PointerType.Touch));
        }
        owner.CloseQuickCreate(this);
        if (!select) return;
        // Preserve the active search even when the new row is filtered out.
        vm.TryOpenTaskById(task.Id);
    }

    private void ShowError(string key)
    {
        ErrorMessage.Text = L10n.Get(key);
        ErrorMessage.IsVisible = true;
    }
}
