using System.Runtime.ExceptionServices;
using System.Diagnostics;
using AppAutomation.Abstractions;
using AppAutomation.Avalonia.Headless.Automation;
using AppAutomation.Avalonia.Headless.Session;
using AppAutomation.TUnit;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Newtonsoft.Json.Linq;
using TUnit.Assertions;
using TUnit.Core;
using Unlimotion.AppAutomation.TestHost;
using Unlimotion.Services;
using Unlimotion.UiTests.Authoring.Pages;
using Unlimotion.ViewModel;

namespace Unlimotion.UiTests.Headless.Tests;

[NotInParallel("DesktopUi")]
public sealed class StartupCheckpointHeadlessTests
{
    private const string ChildFlag = "UNLIMOTION_CHECKPOINT_HEADLESS_CHILD";

    [Test]
    public async Task Checkpoint_RestartEditExternalChildAndCorruptFallback_AreRendered()
    {
        if (await RunRenderedChildIfNeeded(nameof(Checkpoint_RestartEditExternalChildAndCorruptFallback_AreRendered))) return;
        var root = Path.Combine(Path.GetTempPath(), "Unlimotion.CheckpointUi", Guid.NewGuid().ToString("N"));
        var tasks = Path.Combine(root, "Tasks"); var cache = Path.Combine(root, "Cache");
        var screenshots = Path.Combine(Environment.GetEnvironmentVariable("UNLIMOTION_CHECKPOINT_SCREENSHOTS") ??
            Path.Combine(AppContext.BaseDirectory, "artifacts", "checkpoint"), Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        const string taskId = UnlimotionAutomationScenarioData.CliLiveRefreshTaskId;
        const string childId = UnlimotionAutomationScenarioData.CliLiveRefreshParentTaskId;
        var cleanup = new OwnedUiRun(root);
        await cleanup.RunAsync(async () =>
        {
            await cleanup.SessionAsync(Launch, async first =>
            {
                var (vm, storage) = State(first);
                await Assert.That(storage.StartupCheckpointWasRestored).IsFalse();
                await ShowAndAssertTitle(first, "CLI live refresh task");
                Capture(first, "01-before-first-miss");
                await storage.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(15));
                await Assert.That(Directory.GetFiles(cache, "*.checkpoint").Length).IsEqualTo(1);
                HeadlessRuntime.Dispatch(first.MainWindow.Close);
            });

            await cleanup.SessionAsync(Launch, async hit =>
            {
                var (vm, storage) = State(hit);
                await Assert.That(storage.StartupCheckpointWasRestored).IsTrue();
                await ShowAndAssertTitle(hit, "CLI live refresh task");
                BindContext((UnifiedTaskStorage)vm.taskRepository!);
                Capture(hit, "02-after-restart-hit");
                HeadlessRuntime.Dispatch(() =>
                {
                    var title = hit.MainWindow.GetVisualDescendants().OfType<TextBox>().Single(t =>
                        AutomationProperties.GetAutomationId(t) == "CurrentTaskTitleTextBox");
                    title.Focus(); title.SetCurrentValue(TextBox.TextProperty, "First edit after cache hit");
                    Dispatcher.UIThread.RunJobs();
                });
                // A changed editor value can precede the writer releasing the task file.
                // Keep pumping the UI while waiting for the actual persisted version.
                JObject? saved = null;
                await WaitForUi(() =>
                {
                    if (vm.CurrentTaskItem!.Title != "First edit after cache hit") return false;
                    try { saved = JObject.Parse(ReadTaskText(Path.Combine(tasks, taskId))); }
                    catch (IOException ex) when ((ex.HResult & 0xFFFF) is 32 or 33) { return false; }
                    return saved["Title"]?.Value<string>() == "First edit after cache hit";
                }, () => $"VM title={vm.CurrentTaskItem?.Title}; last persisted title={saved?["Title"]}");
                await ShowAndAssertTitle(hit, "First edit after cache hit");
                Capture(hit, "03-first-edit-persisted");

                var parent = saved!;
                var child = JObject.Parse(ReadTaskText(Path.Combine(tasks, childId)));
                parent["Title"] = "External title after cache hit"; parent["ContainsTasks"] = new JArray(childId);
                child["Title"] = "External child after cache hit"; child["ParentTasks"] = new JArray(taskId);
                AtomicReplace(Path.Combine(tasks, childId), child.ToString());
                AtomicReplace(Path.Combine(tasks, taskId), parent.ToString());
                await WaitForUi(() => vm.CurrentTaskItem!.Title == "External title after cache hit" &&
                    hit.MainWindow.GetVisualDescendants().OfType<TreeView>().Any(t =>
                        AutomationProperties.GetAutomationId(t) == "CurrentItemContainsTree" &&
                        t.ItemsSource?.OfType<TaskWrapperViewModel>().Any(item => item.Id == childId &&
                            item.TaskItem.Title == "External child after cache hit") == true));
                await ShowAndAssertTitle(hit, "External title after cache hit");
                Capture(hit, "04-external-title-and-child");
                await storage.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(15));
                HeadlessRuntime.Dispatch(hit.MainWindow.Close);
            });

            File.WriteAllText(Directory.GetFiles(cache, "*.checkpoint").Single(), "broken checkpoint");
            await cleanup.SessionAsync(Launch, async fallback =>
            {
                var (_, storage) = State(fallback);
                await Assert.That(storage.StartupCheckpointWasRestored).IsFalse();
                await ShowAndAssertTitle(fallback, "External title after cache hit");
                Capture(fallback, "05-corrupt-fallback");
                await storage.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(15));
                HeadlessRuntime.Dispatch(fallback.MainWindow.Close);
            });
        });

        DesktopAppSession Launch() => DesktopAppSession.Launch(UnlimotionAppLaunchHost.CreateHeadlessLaunchOptions(
            UnlimotionAutomationScenario.CliLiveRefresh, language: "en", prepareConfiguration: configPath =>
            {
                var configuration = JObject.Parse(File.ReadAllText(configPath));
                if (!Directory.Exists(tasks))
                {
                    Directory.CreateDirectory(tasks);
                    foreach (var path in Directory.GetFiles(configuration["TaskStorage"]!["Path"]!.Value<string>()!))
                        File.Copy(path, Path.Combine(tasks, Path.GetFileName(path)));
                }
                configuration["TaskStorage"]!["Path"] = tasks;
                File.WriteAllText(configPath, configuration.ToString());
            }, createStorageFactory: configuration => new TaskStorageFactory(configuration, AppModelMapping.ConfigureMapping(),
                defaultStoragePathProvider: () => tasks, startupCheckpointDirectoryProvider: () => cache)));

        void Capture(DesktopAppSession session, string label) =>
            Console.WriteLine("AppAutomation checkpoint screenshot: " + session.CaptureScreenshot(Path.Combine(screenshots, label + ".png")));
    }

    private static (MainWindowViewModel Vm, FileStorage Storage) State(DesktopAppSession session) => HeadlessRuntime.Dispatch(() =>
    {
        var vm = (MainWindowViewModel)session.MainWindow.DataContext!;
        return (vm, (FileStorage)((UnifiedTaskStorage)vm.taskRepository!).TaskTreeManager.Storage);
    });

    private static async Task ShowAndAssertTitle(DesktopAppSession session, string expected)
    {
        HeadlessRuntime.Dispatch(() =>
        {
            var vm = (MainWindowViewModel)session.MainWindow.DataContext!;
            if (vm.CurrentTaskItem == null)
            {
                var tree = session.MainWindow.GetVisualDescendants().OfType<TreeView>().Single(t =>
                    AutomationProperties.GetAutomationId(t) == "AllTasksTree");
                tree.SelectedItem = tree.ItemsSource!.OfType<TaskWrapperViewModel>().Single(t => t.TaskItem.Title == expected);
            }
            vm.DetailsAreOpen = true;
            session.MainWindow.Show(); Dispatcher.UIThread.RunJobs();
        });
        var page = new MainWindowPage(new HeadlessControlResolver(session.MainWindow));
        await UiAssert.TextEqualsAsync(() => page.CurrentTaskTitleTextBox.Text, expected);
    }

    private static void BindContext(UnifiedTaskStorage storage) => HeadlessRuntime.Dispatch(() =>
    {
        var previous = SynchronizationContext.Current;
        try
        {
            SynchronizationContext.SetSynchronizationContext(new AvaloniaSynchronizationContext(Dispatcher.UIThread, DispatcherPriority.Normal));
            storage.BindToCurrentSynchronizationContext();
        }
        finally { SynchronizationContext.SetSynchronizationContext(previous); }
    });

    private static async Task WaitForUi(Func<bool> condition, Func<string>? diagnostic = null)
    {
        var start = Stopwatch.GetTimestamp();
        while (Stopwatch.GetElapsedTime(start) < TimeSpan.FromSeconds(15))
        {
            if (HeadlessRuntime.Dispatch(() => { Dispatcher.UIThread.RunJobs(); return condition(); })) return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Checkpoint UI did not show the persisted ordinary task/card/child state. " +
            (diagnostic == null ? "" : HeadlessRuntime.Dispatch(diagnostic)));
    }

    private static void AtomicReplace(string path, string text)
    {
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        File.WriteAllText(temporary, text); File.Move(temporary, path, overwrite: true);
    }

    [Test]
    public async Task Checkpoint_TaskSpaceSelector_SwitchesTwoSourcesAndRestoresFirstWithoutMixingSharedIds()
    {
        if (await RunRenderedChildIfNeeded(nameof(Checkpoint_TaskSpaceSelector_SwitchesTwoSourcesAndRestoresFirstWithoutMixingSharedIds))) return;
        var cache = Path.Combine(Path.GetTempPath(), "Unlimotion.CheckpointUi", Guid.NewGuid().ToString("N"));
        var screenshots = Path.Combine(Environment.GetEnvironmentVariable("UNLIMOTION_CHECKPOINT_SCREENSHOTS") ??
            Path.Combine(AppContext.BaseDirectory, "artifacts", "checkpoint"), Guid.NewGuid().ToString("N"));
        Func<DesktopAppSession> launch = () => DesktopAppSession.Launch(UnlimotionAppLaunchHost.CreateHeadlessLaunchOptions(
            UnlimotionAutomationScenario.TaskSpaces, createStorageFactory: configuration => new TaskStorageFactory(
                configuration, AppModelMapping.ConfigureMapping(), startupCheckpointDirectoryProvider: () => cache)));
        var cleanup = new OwnedUiRun(cache);
        await cleanup.RunAsync(async () =>
        {
            var session = launch();
            cleanup.AddSession(session);
            var (vm, first) = State(session);
            await ShowAndAssertTitle(session, UnlimotionAutomationScenarioData.TaskSpacesSpaceATitle);
            await first.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(15));
            var a = HeadlessRuntime.Dispatch(() => vm.Settings.TaskSpaces.Single(s => s.DisplayName == "Space A"));
            var b = HeadlessRuntime.Dispatch(() => vm.Settings.TaskSpaces.Single(s => s.DisplayName == "Space B"));
            HeadlessRuntime.Dispatch(() => session.MainWindow.GetVisualDescendants().OfType<ComboBox>().Single(c =>
                AutomationProperties.GetAutomationId(c) == "TaskSpaceSelector").SelectedItem = b);
            await WaitForUi(() => !vm.Settings.IsTaskSpaceSwitching && vm.Settings.HeaderTaskSpace?.SourceId == b.SourceId &&
                vm.taskRepository?.Tasks.Items.SingleOrDefault()?.Title == UnlimotionAutomationScenarioData.TaskSpacesSpaceBTitle);
            var (_, second) = State(session); cleanup.Remember(second);
            await Assert.That(ReferenceEquals(first, second)).IsFalse();
            await ShowAndAssertTitle(session, UnlimotionAutomationScenarioData.TaskSpacesSpaceBTitle);
            Console.WriteLine("AppAutomation checkpoint screenshot: " + session.CaptureScreenshot(Path.Combine(screenshots, "space-B.png")));
            await first.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await second.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(15));
            // Settings reload replaces option objects after each actual activation.
            var currentA = HeadlessRuntime.Dispatch(() => vm.Settings.TaskSpaces.Single(s => s.SourceId == a.SourceId));
            HeadlessRuntime.Dispatch(() => session.MainWindow.GetVisualDescendants().OfType<ComboBox>().Single(c =>
                AutomationProperties.GetAutomationId(c) == "TaskSpaceSelector").SelectedItem = currentA);
            await WaitForUi(() => !vm.Settings.IsTaskSpaceSwitching && vm.Settings.HeaderTaskSpace?.SourceId == a.SourceId &&
                vm.taskRepository?.Tasks.Items.SingleOrDefault()?.Title == UnlimotionAutomationScenarioData.TaskSpacesSpaceATitle,
                () => $"active={vm.Settings.HeaderTaskSpace?.SourceId}, switching={vm.Settings.IsTaskSpaceSwitching}, title={vm.taskRepository?.Tasks.Items.SingleOrDefault()?.Title}");
            var (_, restored) = State(session); cleanup.Remember(restored);
            await Assert.That(restored.StartupCheckpointWasRestored).IsTrue();
            await ShowAndAssertTitle(session, UnlimotionAutomationScenarioData.TaskSpacesSpaceATitle);
            Console.WriteLine("AppAutomation checkpoint screenshot: " + session.CaptureScreenshot(Path.Combine(screenshots, "space-A-restored-hit.png")));
            await restored.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(Directory.GetFiles(cache, "*.checkpoint").Length).IsEqualTo(2);
            HeadlessRuntime.Dispatch(session.MainWindow.Close);
        });
    }

    private static string ReadTaskText(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private sealed class OwnedUiRun(string root)
    {
        private readonly List<DesktopAppSession> sessions = [];
        private readonly List<FileStorage> storages = [];
        public void Remember(FileStorage storage) { if (!storages.Contains(storage)) storages.Add(storage); }
        public void AddSession(DesktopAppSession session)
        {
            sessions.Add(session); Remember(State(session).Storage);
        }
        public async Task SessionAsync(Func<DesktopAppSession> launch, Func<DesktopAppSession, Task> body)
        {
            var session = launch(); AddSession(session);
            await body(session);
            session.Dispose(); sessions.Remove(session);
            await StateStorageIdle();
        }
        private async Task StateStorageIdle()
        {
            foreach (var storage in storages)
                await storage.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        }
        public async Task RunAsync(Func<Task> body)
        {
            ExceptionDispatchInfo? primary = null;
            var errors = new List<Exception>();
            try { await body(); }
            catch (Exception error) { primary = ExceptionDispatchInfo.Capture(error); }
            // Every cleanup is attempted even if an earlier one fails. Never hide the observed product/test failure.
            foreach (var session in sessions.AsEnumerable().Reverse())
                try { session.Dispose(); } catch (Exception error) { errors.Add(error); }
            foreach (var storage in storages)
                try { await storage.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(5)); }
                catch (Exception error) { errors.Add(error); }
            try { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
            catch (Exception error) { errors.Add(error); }
            foreach (var error in errors) Console.WriteLine($"Owned UI cleanup error; retained root {root}: {error}");
            primary?.Throw();
            if (errors.Count != 0) throw new AggregateException("Owned UI cleanup failed", errors);
        }
    }

    private static async Task<bool> RunRenderedChildIfNeeded(string testName)
    {
        if (Environment.GetEnvironmentVariable(ChildFlag) == "1") return false;
        var directory = Path.Combine(Environment.GetEnvironmentVariable("UNLIMOTION_CHECKPOINT_SCREENSHOTS") ??
            Path.Combine(AppContext.BaseDirectory, "artifacts", "checkpoint"), "rendered-child", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        var start = new ProcessStartInfo(Environment.ProcessPath ?? "dotnet")
        {
            WorkingDirectory = AppContext.BaseDirectory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true
        };
        // Environment.ProcessPath may be the test apphost; pin the .NET host explicitly for an assembly invocation.
        start.FileName = Path.GetFullPath(Path.Combine(System.Runtime.InteropServices.RuntimeEnvironment.GetRuntimeDirectory(),
            "..", "..", "..", OperatingSystem.IsWindows() ? "dotnet.exe" : "dotnet"));
        foreach (var argument in new[] { typeof(StartupCheckpointHeadlessTests).Assembly.Location,
            "--treenode-filter", "/*/*/StartupCheckpointHeadlessTests/" + testName, "--maximum-parallel-tests", "1",
            "--minimum-expected-tests", "1", "--report-trx", "--output", "Detailed", "--results-directory", Path.Combine(directory, "results") })
            start.ArgumentList.Add(argument);
        start.Environment[ChildFlag] = "1";
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Cannot start checkpoint rendered test.");
        var output = child.StandardOutput.ReadToEndAsync(); var errors = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromMinutes(4)); }
        catch (TimeoutException)
        {
            if (!child.HasExited) child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30)); throw;
        }
        finally
        {
            await File.WriteAllTextAsync(Path.Combine(directory, "stdout.log"), await output.WaitAsync(TimeSpan.FromSeconds(30)));
            await File.WriteAllTextAsync(Path.Combine(directory, "stderr.log"), await errors.WaitAsync(TimeSpan.FromSeconds(30)));
        }
        Console.WriteLine(await output);
        if (child.ExitCode != 0) throw new InvalidOperationException($"Checkpoint rendered UI failed ({child.ExitCode}): {directory}");
        return true;
    }
}
