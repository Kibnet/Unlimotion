using System;
using System.Diagnostics;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Styling;
using L10n = Unlimotion.ViewModel.Localization.Localization;

namespace Unlimotion.Views;

internal sealed class StartupTaskList : Border
{
    private const int RowHeight = 42;
    private readonly ScrollViewer list = new();
    private readonly Border card = new();
    internal SavedTaskView View { get; }
    internal SavedTaskRow? Selection { get; private set; }
    internal bool Details => card.IsVisible;
    internal SavedTaskRow Anchor => View.Rows[Math.Clamp((int)(list.Offset.Y / RowHeight), 0, View.Rows.Length - 1)];

    internal StartupTaskList(SavedTaskView view, Action openSettings)
    {
        View = view;
        Selection = view.Selection;
        // Android can resolve the system theme only after the control joins the visual tree.
        ActualThemeVariantChanged += (_, _) => UpdateBackground();
        UpdateBackground();
        var body = new Grid { RowDefinitions = new RowDefinitions("64,*") };
        var settings = new Button { Content = L10n.Get("Settings"), VerticalAlignment = VerticalAlignment.Center };
        settings.Click += (_, _) => openSettings();
        var header = new DockPanel { Margin = new Thickness(12, 0) };
        DockPanel.SetDock(settings, Dock.Right);
        header.Children.Add(settings);
        header.Children.Add(new StackPanel
        {
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock { Text = L10n.Get(view.Tab) + "  " + view.Search, FontSize = 17,
                    FontWeight = FontWeight.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis },
                new TextBlock { Text = L10n.Get("CheckingCachedTasks"), FontSize = 12, Opacity = 0.75 }
            }
        });
        body.Children.Add(header);
        var rows = new StackPanel();
        foreach (var row in view.Rows)
        {
            var content = new DockPanel();
            content.Children.Add(new TaskStatusIcon { Status = row.Status, Width = 18, Height = 18,
                Margin = new Thickness(0, 0, 10, 0) });
            content.Children.Add(new TextBlock { Text = row.Title, TextTrimming = TextTrimming.CharacterEllipsis,
                VerticalAlignment = VerticalAlignment.Center });
            var button = new Button
            {
                Content = content, Height = RowHeight, HorizontalAlignment = HorizontalAlignment.Stretch,
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                Padding = new Thickness(12 + Math.Min(row.Ancestors.Length, 8) * 12, 0, 12, 0),
                Background = row.Id == Selection?.Id ? new SolidColorBrush(Color.FromArgb(42, 48, 132, 220)) : Brushes.Transparent
            };
            AutomationProperties.SetAutomationId(button, "StartupRow" + rows.Children.Count);
            button.Click += (_, _) => Open(row);
            rows.Children.Add(button);
        }
        list.Content = rows;
        Grid.SetRow(list, 1);
        body.Children.Add(list);
        card.IsVisible = false;
        Grid.SetRow(card, 1);
        body.Children.Add(card);
        Child = body;
        if (view.Details && Selection != null) Open(Selection);
    }

    private void UpdateBackground()
    {
        Background = ActualThemeVariant == ThemeVariant.Dark ? Brushes.Black : Brushes.White;
        card.Background = Background;
    }

    private void Open(SavedTaskRow row)
    {
        Selection = row;
        var close = new Button { Content = L10n.Get("Close") };
        close.Click += (_, _) => TryBack();
        card.Child = new ScrollViewer
        {
            Content = new StackPanel
            {
                Margin = new Thickness(14), Spacing = 12,
                Children =
                {
                    close,
                    new TextBlock { Text = row.Title, FontSize = 19, FontWeight = FontWeight.SemiBold,
                        TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = row.Id, FontSize = 12, Opacity = 0.7, TextWrapping = TextWrapping.Wrap },
                    new TextBlock { Text = row.Description, TextWrapping = TextWrapping.Wrap }
                }
            }
        };
        card.IsVisible = true;
        list.IsHitTestVisible = false;
        Console.WriteLine($"Unlimotion301 preview-card ticks={Stopwatch.GetTimestamp()}");
    }

    internal bool TryBack()
    {
        if (!Details) return false;
        card.IsVisible = false;
        list.IsHitTestVisible = true;
        return true;
    }
}
