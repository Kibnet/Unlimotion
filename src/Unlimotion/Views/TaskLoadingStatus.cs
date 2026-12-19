using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;

namespace Unlimotion.Views;

public sealed class TaskLoadingStatus : Grid
{
    private readonly SeamlessLoadingIndicator animation = new() { Height = 68 };
    private readonly TextBlock caption = new()
    {
        TextAlignment = TextAlignment.Center,
        TextWrapping = TextWrapping.Wrap,
        FontWeight = FontWeight.SemiBold,
        Margin = new Thickness(12, 0, 12, 8)
    };

    public static readonly StyledProperty<string?> MessageProperty =
        AvaloniaProperty.Register<TaskLoadingStatus, string?>(nameof(Message));

    public string? Message
    {
        get => GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    public string? AnimationId
    {
        get => AutomationProperties.GetAutomationId(animation);
        set => AutomationProperties.SetAutomationId(animation, value);
    }

    public TaskLoadingStatus()
    {
        IsHitTestVisible = false;
        VerticalAlignment = VerticalAlignment.Center;
        RowDefinitions = new RowDefinitions("Auto,Auto");
        SetRow(caption, 1);
        Children.Add(animation);
        Children.Add(caption);
        caption[!TextBlock.TextProperty] = this[!MessageProperty];
        animation[!IsVisibleProperty] = this[!IsVisibleProperty];
    }
}
