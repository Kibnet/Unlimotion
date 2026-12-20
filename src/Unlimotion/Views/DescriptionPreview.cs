using System;
using System.Threading.Tasks;
using DynamicData;
using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input.Platform;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using Avalonia.Threading;
using Unlimotion.Services;
using Unlimotion.ViewModel;
using L10n = Unlimotion.ViewModel.Localization.Localization;

namespace Unlimotion.Views;

public sealed class DescriptionPreview : StackPanel
{
    public static readonly StyledProperty<string?> SourceProperty =
        AvaloniaProperty.Register<DescriptionPreview, string?>(nameof(Source));
    public static readonly StyledProperty<bool> BlockedProperty =
        AvaloniaProperty.Register<DescriptionPreview, bool>(nameof(Blocked));

    public string? Source
    {
        get => GetValue(SourceProperty);
        set => SetValue(SourceProperty, value);
    }

    public bool Blocked
    {
        get => GetValue(BlockedProperty);
        set => SetValue(BlockedProperty, value);
    }

    internal ILauncher? LauncherOverride { get; set; }
    private readonly StackPanel document = new();
    private readonly ToggleButton toggle = new() { HorizontalAlignment = HorizontalAlignment.Right };
    private readonly StackPanel confirmation = new() { IsVisible = false, Spacing = 4, Margin = new Thickness(0, 6) };
    private readonly TextBlock address = new() { TextWrapping = TextWrapping.Wrap };
    private readonly TextBlock feedback = new() { TextWrapping = TextWrapping.Wrap };
    private readonly Button open = new();
    private readonly Button copy = new();
    private sealed record Confirmation(DescriptionLink Link, TaskItemViewModel Task,
        MainWindowViewModel Window, ITaskStorage Storage, SourceAdmissionContext Admission);
    private Confirmation? pending;

    public DescriptionPreview()
    {
        var cancel = new Button();
        AutomationProperties.SetAutomationId(toggle, "DescriptionMode");
        AutomationProperties.SetAutomationId(document, "DescriptionMarkdown");
        AutomationProperties.SetAutomationId(open, "DescriptionOpen");
        AutomationProperties.SetAutomationId(copy, "DescriptionCopy");
        AutomationProperties.SetAutomationId(cancel, "DescriptionCancel");
        AutomationProperties.SetAutomationId(feedback, "DescriptionFeedback");
        toggle.IsCheckedChanged += (_, _) => Render();
        open.Click += async (_, _) => await ConfirmAsync();
        copy.Click += async (_, _) => await CopyAsync();
        cancel.Click += (_, _) => Dismiss();
        var editLabel = new TextBlock();
        var previewLabel = new TextBlock();
        editLabel.Bind(TextBlock.TextProperty, this.GetResourceObservable("DescriptionEdit"));
        previewLabel.Bind(TextBlock.TextProperty, this.GetResourceObservable("DescriptionPreview"));
        toggle.Content = previewLabel;
        toggle.IsCheckedChanged += (_, _) => toggle.Content = toggle.IsChecked == true ? editLabel : previewLabel;
        open.Bind(ContentControl.ContentProperty, this.GetResourceObservable("DescriptionOpen"));
        copy.Bind(ContentControl.ContentProperty, this.GetResourceObservable("DescriptionCopy"));
        cancel.Bind(ContentControl.ContentProperty, this.GetResourceObservable("Cancel"));
        Children.Add(toggle);
        Children.Add(confirmation);
        confirmation.Children.Add(address);
        confirmation.Children.Add(new WrapPanel { ItemSpacing = 4, LineSpacing = 4, Children = { open, copy, cancel } });
        confirmation.Children.Add(feedback);
        Children.Add(document);
        DataContextChanged += (_, _) =>
        {
            toggle.IsChecked = false;
            Dismiss();
        };
        DetachedFromVisualTree += (_, _) => Dismiss();
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == SourceProperty && toggle.IsChecked == true) Render();
        if (change.Property == BlockedProperty) Dismiss();
    }

    internal void AttachEditor(TextBox editor)
    {
        toggle.IsCheckedChanged += (_, _) => editor.IsVisible = toggle.IsChecked != true;
    }

    private void Dismiss()
    {
        pending = null;
        confirmation.IsVisible = false;
        feedback.Text = "";
        address.Text = "";
    }

    private void Render()
    {
        Dismiss();
        document.Children.Clear();
        var preview = toggle.IsChecked == true;
        if (!preview) return;
        try
        {
            if (string.IsNullOrEmpty(Source))
                document.Children.Add(new TextBlock { Text = L10n.Get("DescriptionEmpty") });
            else
                new DescriptionRenderer(document, MakeLink).Render(Source);
        }
        catch (Exception)
        {
            document.Children.Clear();
            document.Children.Add(new TextBlock { Text = L10n.Get("DescriptionTooLarge"), TextWrapping = TextWrapping.Wrap });
        }
    }

    private Button MakeLink(string label, DescriptionLink target)
    {
        var caption = new TextBlock
        {
            Text = label,
            Foreground = ActualThemeVariant == Avalonia.Styling.ThemeVariant.Dark
                ? Brushes.LightSkyBlue : Brushes.SteelBlue,
            TextDecorations = TextDecorations.Underline,
            TextWrapping = TextWrapping.Wrap,
            MaxWidth = 210
        };
        var button = new Button { Content = caption, Padding = new Thickness(3, 1), Background = Brushes.Transparent };
        ToolTip.SetTip(button, target.Address);
        AutomationProperties.SetAutomationId(button, "DescriptionLink");
        AutomationProperties.SetName(button, label);
        button.Click += (_, _) =>
        {
            if (!button.IsAttachedToVisualTree() || !button.IsEffectivelyVisible ||
                DataContext is not TaskItemViewModel { MainWindow: { } vm } task ||
                vm.taskRepository is not { } storage) return;
            Dismiss();
            var confirmationRequest = new Confirmation(target, task, vm, storage, vm.Settings.CaptureSourceAdmission());
            pending = confirmationRequest;
            address.Text = target.Address;
            open.IsEnabled = target.Uri != null || OperatingSystem.IsWindows();
            if (!open.IsEnabled) feedback.Text = L10n.Get("DescriptionWindowsOnly");
            confirmation.IsVisible = true;
            Dispatcher.UIThread.Post(() =>
            {
                if (!ReferenceEquals(pending, confirmationRequest)) return;
                if (open.IsEnabled) open.Focus();
                else copy.Focus();
                confirmation.BringIntoView();
            }, DispatcherPriority.Loaded);
        };
        return button;
    }

    private bool Current(Confirmation request) =>
        ReferenceEquals(request, pending) && IsEffectivelyVisible && this.IsAttachedToVisualTree() && !Blocked &&
        ReferenceEquals(DataContext, request.Task) && !request.Task.IsMissingFromStorage &&
        ReferenceEquals(request.Task.MainWindow, request.Window) &&
        ReferenceEquals(request.Window.CurrentTaskItem, request.Task) && request.Task.Description == Source &&
        !request.Window.IsCheckingCachedTasks && request.Window.Settings.IsSourceAdmissionCurrent(request.Admission) &&
        ReferenceEquals(request.Window.taskRepository, request.Storage) &&
        request.Storage.Tasks.Lookup(request.Task.Id) is { HasValue: true } item &&
        ReferenceEquals(item.Value, request.Task);

    private async Task ConfirmAsync()
    {
        if (!open.IsEnabled || pending is not { } target) return;
        open.IsEnabled = false;
        try
        {
            var launcher = LauncherOverride ?? TopLevel.GetTopLevel(this)?.Launcher;
            if (launcher != null && await target.Link.OpenAsync(launcher, () => Current(target)))
            {
                if (ReferenceEquals(target, pending)) Dismiss();
                return;
            }
        }
        catch (Exception) { /* Report a missing file, permission or handler below. */ }

        if (ReferenceEquals(target, pending))
        {
            feedback.Text = L10n.Get("DescriptionOpenError");
            open.IsEnabled = true;
        }
    }

    private async Task CopyAsync()
    {
        if (pending is not { } link || !Current(link)) return;
        try
        {
            if (TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            {
                await clipboard.SetTextAsync(link.Link.Address);
                if (ReferenceEquals(link, pending)) Dismiss();
                return;
            }
        }
        catch (Exception) { /* Report clipboard failure below. */ }
        if (ReferenceEquals(link, pending)) feedback.Text = L10n.Get("ClipboardUnavailable");
    }
}
