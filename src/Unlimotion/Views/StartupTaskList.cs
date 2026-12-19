using System;
using System.Diagnostics;
using System.ComponentModel;
using System.Linq;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.VisualTree;
using Unlimotion.ViewModel;

namespace Unlimotion.Views;

// A read-only data source for the selected tab. No second application shell or writable task models.
internal sealed class StartupTaskList : TreeView
{
    protected override Type StyleKeyOverride => typeof(TreeView);
    private readonly MainWindowViewModel vm;
    private readonly bool wrapTitles;
    internal SavedTaskView View { get; }
    internal SavedTaskRow? Selection { get; private set; }
    internal bool Details => vm.DetailsAreOpen && Selection != null;
    internal Border Card { get; } = new() { Classes = { "CurrentTaskCard" } };

    internal SavedTaskRow Anchor => GetRealizedContainers().OfType<TreeViewItem>()
        .Where(c => c.DataContext is SavedTaskRow && c.TranslatePoint(default, this)?.Y >= -12)
        .OrderBy(c => c.TranslatePoint(default, this)?.Y).FirstOrDefault()?.DataContext as SavedTaskRow
        ?? View.Rows[0];

    internal StartupTaskList(SavedTaskView view, MainWindowViewModel vm)
    {
        View = view;
        wrapTitles = vm.Settings.WrapTaskTitles;
        if (wrapTitles)
            ScrollViewer.SetHorizontalScrollBarVisibility(this, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        this.vm = vm;
        Selection = view.Selection is { } saved
            ? view.Rows.FirstOrDefault(row => row.Id == saved.Id && row.Ancestors.SequenceEqual(saved.Ancestors)) ?? saved
            : null;
        AutomationProperties.SetAutomationId(this, "CachedTaskRows");
        ItemsPanel = new FuncTemplate<Panel?>(() => new VirtualizingStackPanel { CacheLength = 0 });
        ItemTemplate = new FuncDataTemplate<SavedTaskRow>((row, _) => row == null ? null : Row(row));
        AutoScrollToSelectedItem = false;
        ItemsSource = view.Rows;
        if (Selection != null && view.Rows.Contains(Selection)) SelectedItem = Selection;
        if (vm.Search is INotifyPropertyChanged search) search.PropertyChanged += SearchChanged;
        if (view.Details && Selection != null) Open(Selection);
        else vm.DetailsAreOpen = false;
    }

    internal void StopObservingSearch()
    {
        if (vm.Search is INotifyPropertyChanged search) search.PropertyChanged -= SearchChanged;
    }

    private void SearchChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (args.PropertyName is not (nameof(SearchDefinition.SearchText) or nameof(SearchDefinition.IsFuzzySearch))) return;
        // The snapshot only contains the visible page. The live search covers the entire repository.
        var matches = SearchDefinition.CreateMatcher(vm.Search.SearchText, vm.Search.IsFuzzySearch);
        ItemsSource = matches == null || vm.Search.SearchText == View.Search
            ? View.Rows
            : View.Rows.Where(row => matches($"{row.Title} {row.Description} {row.Id}")).ToArray();
    }

    private Button Row(SavedTaskRow row)
    {
        var line = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto"),
            Margin = new Thickness(Math.Min(row.Ancestors.Length, 8) * 16, 0, 0, 0) };
        line.Children.Add(new TaskStatusIcon { Status = row.Status, Width = 20, Height = 20,
            Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center });
        var title = new EmojiTextBlock { EmojiText = row.Title,
            TextWrapping = wrapTitles ? TextWrapping.Wrap : TextWrapping.NoWrap,
            TextTrimming = wrapTitles ? TextTrimming.None : TextTrimming.CharacterEllipsis,
            VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(title, 1);
        line.Children.Add(title);
        var remove = new PathIcon { Classes = { "RemoveButtonIcon" }, IsEnabled = false,
            Margin = new Thickness(8), Opacity = 0.4 };
        Grid.SetColumn(remove, 2);
        line.Children.Add(remove);
        var button = new Button
        {
            Content = line, MinHeight = 28, Padding = default, BorderThickness = default,
            HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Stretch,
            Background = Brushes.Transparent
        };
        AutomationProperties.SetAutomationId(button, "StartupRow" + Array.IndexOf(View.Rows, row));
        button.Click += (_, _) => Open(row);
        return button;
    }

    private void Open(SavedTaskRow row)
    {
        Selection = row;
        SelectedItem = row;
        var title = new TextBox { Classes = { "CurrentTaskTitleEditor", "BorderlessTextBoxChrome" },
            IsReadOnly = true, Text = row.Title, TextWrapping = TextWrapping.Wrap, VerticalAlignment = VerticalAlignment.Center };
        Grid.SetColumn(title, 1);
        var header = new Grid { Classes = { "TaskCardHeader" }, ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Children = { new TaskStatusIcon { Status = row.Status, Width = 20, Height = 20,
                Margin = new Thickness(0, 0, 8, 0), VerticalAlignment = VerticalAlignment.Center }, title } };
        Card.Child = new ScrollViewer
        {
            Content = new StackPanel
            {
                Classes = { "CurrentTaskCardContent" },
                Children =
                {
                    header,
                    new TextBlock { Classes = { "TaskHeaderIdMeta" }, Text = row.Id, TextWrapping = TextWrapping.Wrap },
                    new Border { Classes = { "TaskCardSection" }, Child = new TextBox
                    {
                        Classes = { "TaskDescriptionEditor" }, IsReadOnly = true, Text = row.Description,
                        TextWrapping = TextWrapping.Wrap, AcceptsReturn = true
                    }}
                }
            }
        };
        vm.DetailsAreOpen = true;
        Console.WriteLine($"Unlimotion301 preview-card ticks={Stopwatch.GetTimestamp()}");
    }

    internal bool TryBack()
    {
        if (!Details || vm.IsSettingsOpen || vm.IsSettingsDialogOpen) return false;
        vm.DetailsAreOpen = false;
        return true;
    }
}
