using System;
using System.ComponentModel;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using DialogHostAvalonia;
using Unlimotion.ViewModel;

namespace Unlimotion.Views;

public partial class ConflictResolutionControl : UserControl
{
    private const double CompactBreakpoint = 720;
    private bool _showFiles;
    private INotifyPropertyChanged? _dataContextNotifier;

    public ConflictResolutionControl()
    {
        InitializeComponent();
        SizeChanged += OnSizeChanged;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdateResponsiveLayout(e.NewSize.Width);
    }

    private void OnDataContextChanged(object? sender, EventArgs e)
    {
        if (_dataContextNotifier != null)
        {
            _dataContextNotifier.PropertyChanged -= OnDataContextPropertyChanged;
        }

        _showFiles = false;
        _dataContextNotifier = DataContext as INotifyPropertyChanged;
        if (_dataContextNotifier != null)
        {
            _dataContextNotifier.PropertyChanged += OnDataContextPropertyChanged;
        }

        UpdateResponsiveLayout(Bounds.Width);
    }

    private void OnDataContextPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is null or nameof(SettingsViewModel.HasBackupConflictFiles)
            or nameof(SettingsViewModel.BackupConnectionState) or nameof(SettingsViewModel.SelectedBackupConflict))
        {
            if (e.PropertyName == nameof(SettingsViewModel.SelectedBackupConflict))
                ComparisonScroll.Offset = default;
            UpdateResponsiveLayout(Bounds.Width);
        }
    }

    private void ChooseFile_OnClick(object? sender, RoutedEventArgs e)
    {
        _showFiles = !_showFiles;
        UpdateResponsiveLayout(Bounds.Width);
        if (_showFiles && Files.SelectedItem != null)
        {
            Files.ScrollIntoView(Files.SelectedItem);
            Files.Focus();
        }
    }

    private void Files_OnTapped(object? sender, TappedEventArgs e)
    {
        // A selected row can be tapped again. Scrolling and selection changes alone
        // must never dismiss the list.
        if (_showFiles && e.Source is Visual source &&
            (source as ListBoxItem ?? source.FindAncestorOfType<ListBoxItem>())?.DataContext is BackupConflictFile file)
            Compare(file);
    }

    private void Files_OnKeyDown(object? sender, KeyEventArgs e)
    {
        if (_showFiles && e.Key == Key.Enter && Files.SelectedItem is BackupConflictFile file)
        {
            Compare(file);
            e.Handled = true;
        }
    }

    private void Compare(BackupConflictFile file)
    {
        if (!_showFiles || DataContext is not SettingsViewModel settings ||
            !settings.BackupConflicts.Exists(candidate => ReferenceEquals(candidate, file)))
            return;

        if (!ReferenceEquals(settings.SelectedBackupConflict, file))
            settings.SelectedBackupConflict = file;
        _showFiles = false;
        UpdateResponsiveLayout(Bounds.Width);
        ChooseFile.Focus();
    }

    private void UpdateResponsiveLayout(double width)
    {
        var settings = DataContext as SettingsViewModel;
        var hasFiles = settings?.HasBackupConflictFiles ?? false;
        var compact = width < CompactBreakpoint;
        if (!compact || !hasFiles)
            _showFiles = false;

        Frame.Classes.Set("compact", compact);
        Frame.Padding = new Thickness(compact ? 8 : 16);
        FullHeading.IsVisible = !compact;
        CompactHeading.IsVisible = compact;
        ChooseFile.IsVisible = compact && hasFiles;
        FilesLabel.IsVisible = FileCount.IsVisible = !_showFiles;
        CompareLabel.IsVisible = _showFiles;
        StatusLine.IsVisible = !compact || !hasFiles || settings?.BackupConnectionState == BackupStatusState.Error;
        FileListPane.IsVisible = hasFiles && (!compact || _showFiles);
        DetailsPane.IsVisible = !_showFiles;
        SelectedPath.IsVisible = hasFiles;
        SelectedHint.IsVisible = !compact && hasFiles;
        SelectedPath.MaxLines = compact ? 2 : 0;
        SelectedPath.TextTrimming = Avalonia.Media.TextTrimming.CharacterEllipsis;
        var split = hasFiles && !compact;
        if (ResolverGrid.ColumnDefinitions.Count != (split ? 2 : 1))
            ResolverGrid.ColumnDefinitions = new ColumnDefinitions(split ? "280,*" : "*");
        Grid.SetColumn(DetailsPane, split ? 1 : 0);
    }

    private void CloseButton_OnClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        DialogHost.GetDialogSession("Ask")?.Close(false);
    }
}
