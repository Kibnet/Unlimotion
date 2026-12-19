using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Unlimotion.ViewModel;

namespace Unlimotion.Views;

public sealed class ParentEmojiButtons : WrapPanel
{
    internal const int ButtonSize = 32;
    public const double GraphViewport = ButtonSize * 3;

    public static readonly StyledProperty<IReadOnlyList<ParentEmoji>> EntriesProperty =
        AvaloniaProperty.Register<ParentEmojiButtons, IReadOnlyList<ParentEmoji>>(nameof(Entries), []);

    public static readonly StyledProperty<string?> FallbackTextProperty =
        AvaloniaProperty.Register<ParentEmojiButtons, string?>(nameof(FallbackText));

    public IReadOnlyList<ParentEmoji> Entries
    {
        get => GetValue(EntriesProperty) ?? [];
        set => SetValue(EntriesProperty, value);
    }

    // Only the list and the graph also show a root's own emoji.
    public string? FallbackText
    {
        get => GetValue(FallbackTextProperty);
        set => SetValue(FallbackTextProperty, value);
    }

    private static readonly FuncTemplate<Control> ButtonFocus = new(() => new Border
    {
        BorderThickness = new Thickness(2),
        BorderBrush = Brushes.DodgerBlue,
        CornerRadius = new CornerRadius(4),
        IsHitTestVisible = false
    });

    public ParentEmojiButtons()
    {
        VerticalAlignment = VerticalAlignment.Center;
        DoubleTapped += (_, e) => e.Handled = true;
        KeyboardNavigation.SetTabNavigation(this, KeyboardNavigationMode.Continue);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property != EntriesProperty &&
            (change.Property != FallbackTextProperty || Entries.Count != 0)) return;

        Children.Clear();
        foreach (var entry in Entries)
        {
            var button = new Button
            {
                Content = new EmojiTextBlock { EmojiText = entry.Emoji, IsHitTestVisible = false },
                FocusAdorner = ButtonFocus,
                Width = ButtonSize,
                Height = ButtonSize,
                Padding = new Thickness(0),
                Background = Brushes.Transparent,
                HorizontalContentAlignment = HorizontalAlignment.Center,
                VerticalContentAlignment = VerticalAlignment.Center
            };
            AutomationProperties.SetName(button, entry.Title);
            AutomationProperties.SetAutomationId(button, "OpenParent-" + entry.ParentId);
            ToolTip.SetTip(button, entry.Title);
            button.Click += (_, e) =>
            {
                e.Handled = true;
                if (ReferenceEquals(button.Parent, this)) OpenParent(entry);
            };
            Children.Add(button);
        }

        if (Entries.Count == 0 && !string.IsNullOrEmpty(FallbackText))
            Children.Add(new EmojiTextBlock { EmojiText = FallbackText, TextWrapping = TextWrapping.Wrap });
    }

    private void OpenParent(ParentEmoji entry)
    {
        var task = DataContext switch
        {
            TaskItemViewModel item => item,
            TaskWrapperViewModel wrapper => wrapper.TaskItem,
            _ => null
        };
        if (task?.MainWindow is not { } vm || vm.IsCheckingCachedTasks ||
            vm.Settings.IsSourceMutationBlocked || vm.taskRepository is not { } repository ||
            task.IsMissingFromStorage || !task.ParentEmojis.Contains(entry) ||
            repository.Tasks.Lookup(task.Id) is not { HasValue: true } current ||
            !ReferenceEquals(current.Value, task) ||
            repository.Tasks.Lookup(entry.ParentId) is not { HasValue: true } parent ||
            parent.Value.IsMissingFromStorage || parent.Value.SourceId != task.SourceId)
            return;

        vm.TryOpenTaskById(entry.ParentId);
    }
}
