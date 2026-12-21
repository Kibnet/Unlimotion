using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using System.Threading.Tasks;
using Unlimotion.Services;
using L10n = Unlimotion.ViewModel.Localization.Localization;

namespace Unlimotion.Views
{
    public partial class SettingsControl : UserControl
    {
        private const double ContentHorizontalMargin = 32d;

        public SettingsControl()
        {
            InitializeComponent();
            DiagnosticSection.IsVisible = !OperatingSystem.IsBrowser();
            DiagnosticSection.AttachedToVisualTree += (_, _) => RefreshDiagnosticFolder();
            DiagnosticSection.DetachedFromVisualTree += (_, _) => HideReport();
        }

        internal LocalDiagnostics? Diagnostics { get; set; } = LocalDiagnostics.Current;

        internal Func<Task<string?>> PickFolder { get; set; } = LocalDiagnostics.Pick;
        internal Func<string, Task<bool>> OpenFolder { get; set; } = LocalDiagnostics.Open;
        internal Func<string, Task<bool>> ShareReport { get; set; } = LocalDiagnostics.Share;

        private void RefreshDiagnosticFolder()
        {
            if (Diagnostics is not { } journal)
            {
                DiagnosticSection.IsVisible = false;
                return;
            }
            DiagnosticReset.IsVisible = !journal.IsDefault;
            DiagnosticOpen.IsVisible = !OperatingSystem.IsAndroid() || !journal.IsDefault;
            DiagnosticLocation.Text = OperatingSystem.IsAndroid()
                ? journal.IsDefault ? L10n.Get("DiagnosticsPrivate") : Uri.UnescapeDataString(journal.Folder.Split('/')[^1])
                : journal.Folder;
            DiagnosticStatus.Text = journal.Failed ? L10n.Get("DiagnosticsFailed") : "";
        }

        private void HideReport()
        {
            DiagnosticPreview.IsVisible = false;
            DiagnosticReport.Text = "";
        }

        private async Task RunDiagnosticAction(Func<LocalDiagnostics, Task> action)
        {
            if (Diagnostics is not { } journal || !DiagnosticSection.IsEnabled) return;
            DiagnosticSection.IsEnabled = false;
            DiagnosticStatus.Text = "";
            try { await action(journal); }
            catch { DiagnosticStatus.Text = L10n.Get("DiagnosticsFailed"); }
            finally { DiagnosticSection.IsEnabled = true; }
        }

        private async void PickDiagnosticFolder(object? sender, RoutedEventArgs e) =>
            await RunDiagnosticAction(async journal =>
            {
                HideReport();
                using var ownership = (this.FindParent<MainScreen>()?.DataContext as ViewModel.MainWindowViewModel)?.BeginSettingsPicker();
                var folder = await PickFolder();
                if (string.IsNullOrWhiteSpace(folder)) return;
                await Task.Run(() => journal.Select(folder));
                RefreshDiagnosticFolder();
            });

        private async void ResetDiagnosticFolder(object? sender, RoutedEventArgs e) =>
            await RunDiagnosticAction(async journal =>
            {
                HideReport();
                await Task.Run(() => journal.Select(null));
                RefreshDiagnosticFolder();
            });

        private async void OpenDiagnosticFolder(object? sender, RoutedEventArgs e) =>
            await RunDiagnosticAction(async journal =>
            {
                if (!await OpenFolder(journal.Folder))
                    DiagnosticStatus.Text = L10n.Get("SettingsRecoveryOpenFolderFailed");
            });

        private async void PreviewDiagnosticReport(object? sender, RoutedEventArgs e) =>
            await RunDiagnosticAction(async journal =>
            {
                HideReport();
                var report = await Task.Run(journal.Preview);
                if (TopLevel.GetTopLevel(this) == null) return;
                if (string.IsNullOrEmpty(report))
                {
                    DiagnosticStatus.Text = L10n.Get(journal.Failed ? "DiagnosticsFailed" : "DiagnosticsEmpty");
                    return;
                }
                DiagnosticReport.Text = report;
                DiagnosticPreview.IsVisible = true;
                Avalonia.Threading.Dispatcher.UIThread.Post(() => DiagnosticPreview.BringIntoView(), Avalonia.Threading.DispatcherPriority.Loaded);
            });

        private async void ShareDiagnosticReport(object? sender, RoutedEventArgs e) =>
            await RunDiagnosticAction(async _ =>
            {
                if (!DiagnosticPreview.IsVisible || string.IsNullOrEmpty(DiagnosticReport.Text)) return;
                try
                {
                    if (await ShareReport(DiagnosticReport.Text)) return;
                }
                catch { /* No sharing application is installed. */ }
                DiagnosticStatus.Text = L10n.Get("DiagnosticsShareFailed");
            });

        private void CancelDiagnosticReport(object? sender, RoutedEventArgs e) => HideReport();

        protected override Size MeasureOverride(Size availableSize)
        {
            UpdateContentMaxWidth(availableSize.Width);
            return base.MeasureOverride(availableSize);
        }

        protected override Size ArrangeOverride(Size finalSize)
        {
            UpdateContentMaxWidth(finalSize.Width);
            return base.ArrangeOverride(finalSize);
        }

        private void UpdateContentMaxWidth(double width)
        {
            var maxWidth = width - ContentHorizontalMargin;
            if (double.IsNaN(maxWidth) || maxWidth <= 0)
            {
                return;
            }

            SettingsContent.MaxWidth = Math.Max(0, maxWidth);
        }

        private void ShowHotkeysButton_OnClick(object? sender, RoutedEventArgs e)
        {
            var screen = this.FindParent<MainScreen>();
            if (screen != null) screen.ShowSettingsHotkeyHelp();
            else this.FindParent<MainControl>()?.ShowHotkeyHelp();
            e.Handled = true;
        }
    }
}
