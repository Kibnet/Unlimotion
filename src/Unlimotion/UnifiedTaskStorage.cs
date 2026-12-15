using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using DynamicData;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unlimotion.Domain;
using Unlimotion.Storage;
using Unlimotion.TaskTree;
using Unlimotion.ViewModel;
using DomainTaskStatus = Unlimotion.Domain.TaskStatus;
using L10n = Unlimotion.ViewModel.Localization.Localization;

namespace Unlimotion;

public class UnifiedTaskStorage : ITaskStorage, IDisposable
{
    private const int AvailabilityMigrationVersion = 2;
    private const int StatusModelMigrationVersion = 1;
    private const int InitialLoadBatchSize = StartupTaskPage.BatchSize;
    private const string StatusModelMigrationBackupDirectoryName = "status-model.migration.backup";
    private readonly bool isFileStorage;
    private readonly TaskItemViewModelContext? taskContext;
    private readonly SemaphoreSlim statusCommandGate = new(1, 1);
    private readonly CancellationTokenSource cacheLifetime = new();
    private readonly ConcurrentDictionary<string, long> appliedStorageRevisions =
        new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, long> reloadEpochs = new(StringComparer.Ordinal);
    private readonly object reloadEpochSync = new();
    private SynchronizationContext? cacheSynchronizationContext;
    private volatile bool disposed;
    private readonly object initializationLock = new();
    private TaskCompletionSource? activeInitialization;
    private volatile bool reconcilingProvisionalTasks;

    public UnifiedTaskStorage(TaskTreeManager taskTreeManager, TaskItemViewModelContext? taskContext = null)
    {
        TaskTreeManager = taskTreeManager;
        this.taskContext = taskContext;
        cacheSynchronizationContext = SynchronizationContext.Current;
        isFileStorage = taskTreeManager.Storage is FileStorage;
        Tasks = new SourceCache<TaskItemViewModel, string>(item => item.Id);
        Relations = new TaskRelationsIndex();
    }

    public SourceCache<TaskItemViewModel, string> Tasks { get; private set; }
    public ITaskRelationsIndex Relations { get; }

    public TaskTreeManager TaskTreeManager { get; }
    public bool StatusModelMigrationWasApplied { get; private set; }
    internal CancellationToken LifetimeToken => cacheLifetime.Token;

    public event EventHandler<EventArgs>? Initiated;

    public void BindToCurrentSynchronizationContext() =>
        CaptureCacheSynchronizationContext(replaceExisting: true);

    public Task Init() => InitCore(publicationReady: null, CancellationToken.None);

    internal Task InitBeforePublication(Task publicationReady, CancellationToken cancellationToken) =>
        InitCore(publicationReady, cancellationToken);

    internal Task InitFromProvisionalCheckpoint(Task publicationReady, Func<Task> showProvisionalTasks,
        CancellationToken cancellationToken, bool overlapVerification = false, StartupTaskPage? firstPage = null) =>
        InitCore(publicationReady, cancellationToken, showProvisionalTasks: showProvisionalTasks,
            overlapVerification: overlapVerification, firstPage: firstPage);

    private async Task InitCore(Task? publicationReady, CancellationToken cancellationToken,
        Func<Task>? showProvisionalTasks = null,
        bool overlapVerification = false, StartupTaskPage? firstPage = null)
    {
        TaskCompletionSource initialization;
        lock (initializationLock)
        {
            ObjectDisposedException.ThrowIf(disposed, this);
            if (activeInitialization != null)
                throw new InvalidOperationException("The task storage is already being initialized.");

            initialization = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            activeInitialization = initialization;
            reconcilingProvisionalTasks = showProvisionalTasks != null;
        }

        try
        {
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, cacheLifetime.Token);
            await InitializeAsync(publicationReady, lifetime.Token, showProvisionalTasks, overlapVerification, firstPage);
        }
        finally
        {
            lock (initializationLock)
            {
                reconcilingProvisionalTasks = false;
                activeInitialization = null;
                initialization.SetResult();
            }
        }
    }

    private async Task InitializeAsync(Task? publicationReady, CancellationToken cancellationToken,
        Func<Task>? showProvisionalTasks, bool overlapVerification, StartupTaskPage? firstPage)
    {
        cancellationToken.ThrowIfCancellationRequested();
        CaptureCacheSynchronizationContext(replaceExisting: true);
        StatusModelMigrationWasApplied = false;
        (TaskTreeManager.Storage as FileStorage)?.BeginStartupCheckpointInitialization();
        Tasks.Edit(operations => operations.Clear());
        TaskTreeManager.Storage.Updating -= TaskStorageOnUpdating;
        if (TaskTreeManager.Storage is FileStorage initializingFileStorage &&
            initializingFileStorage.Watcher is IRawDatabaseWatcher)
        {
            initializingFileStorage.Watcher?.SetEnable(false);
        }

        List<TaskItemViewModel>? initialTaskViews = null;
        var publishedCount = 0;
        var initialized = false;
        try
        {
            if (showProvisionalTasks != null && TaskTreeManager.Storage is FileStorage { Watcher: IRawDatabaseWatcher } files)
            {
                var provisional = await Task.Run(() => PrepareProvisionalTasks(files, firstPage, cancellationToken), cancellationToken);
                if (provisional is { } preview)
                {
                    initialTaskViews = preview.Views;
                    await ShowAndReconcileProvisionalTasksAsync(files, preview.Graph, initialTaskViews,
                        publicationReady!, showProvisionalTasks, overlapVerification, cancellationToken,
                        count => publishedCount += count);
                    initialized = true;
                    return;
                }
            }

            long initialRevision;
            (initialTaskViews, initialRevision) = await BuildInitialTaskViewsAsync(cancellationToken);
            if (publicationReady != null)
            {
                await publicationReady.WaitAsync(cancellationToken);
            }
            cancellationToken.ThrowIfCancellationRequested();
            Console.WriteLine($"Unlimotion191 publish-start ticks={Stopwatch.GetTimestamp()}");
            await PublishInitialTasksAsync(initialTaskViews, initialRevision, cancellationToken, batchCount => publishedCount += batchCount);
            initialized = true;
            Console.WriteLine($"UnlimotionCompat187 published={publishedCount} ticks={System.Diagnostics.Stopwatch.GetTimestamp()}");
        }
        finally
        {
            // Published tasks belong to the cache. Unpublished candidates still
            // hold subscriptions even when the initial projection was cancelled.
            if (initialTaskViews != null)
            {
                for (var index = publishedCount; index < initialTaskViews.Count; index++)
                    RunStartupCleanup(initialTaskViews[index].Dispose);
            }

            if (!initialized && !disposed)
            {
                foreach (var task in Tasks.Items.ToArray())
                    RunStartupCleanup(task.Dispose);
                RunStartupCleanup(Tasks.Clear);
                Relations.Rebuild(Array.Empty<TaskItemViewModel>());
                TaskTreeManager.Storage.Updating -= TaskStorageOnUpdating;
                if (TaskTreeManager.Storage is FileStorage { Watcher: IRawDatabaseWatcher } fileStorage)
                    RunStartupCleanup(() => fileStorage.Watcher.SetEnable(true));
            }
        }
    }

    private async Task ShowAndReconcileProvisionalTasksAsync(FileStorage files, TaskGraphReadResult preview,
        List<TaskItemViewModel> views, Task publicationReady, Func<Task> showProvisionalTasks,
        bool overlapVerification, CancellationToken cancellationToken, Action<int> onBatchPublished)
    {
        using var verificationLifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var hasMore = views.Count < preview.Tasks.Count;
        var verification = overlapVerification && !hasMore ? StartVerification() : null;
        try
        {
            await publicationReady.WaitAsync(cancellationToken);
            // Give the native window a turn to present its first surface before
            // attaching the tree. A dispatcher continuation alone can run inline.
            if (hasMore && OperatingSystem.IsAndroid() && Dispatcher.UIThread.CheckAccess())
                await YieldForStartupInputAsync();
            Console.WriteLine($"Unlimotion278 provisional-publication-start ticks={Stopwatch.GetTimestamp()}");
            if (hasMore)
            {
                cancellationToken.ThrowIfCancellationRequested();
                onBatchPublished(views.Count);
                Tasks.Edit(cache => cache.AddOrUpdate(views));
            }
            else
            {
                await AddInitialTasksToCacheAsync(views, SynchronizationContext.Current != null,
                    cancellationToken, onBatchPublished);
            }
            await showProvisionalTasks();
            cancellationToken.ThrowIfCancellationRequested();

            verification ??= StartVerification();
            if (hasMore)
                await PublishRemainingTasksAsync(preview, views, cancellationToken, onBatchPublished);
            var current = await verification ??
                throw new InvalidOperationException("The startup file graph could not be reconciled.");
            await FinishFileStartupAsync(files, views, 0, cancellationToken, preview, current);
            CompleteInitialPublication(cancellationToken);
        }
        catch
        {
            // The worker still owns the file source until it exits. Join it before
            // the initialization failure path retires the projection or watcher.
            verificationLifetime.Cancel();
            if (verification != null)
            {
                try { await verification; }
                catch (Exception error) { Debug.WriteLine(error); }
            }
            throw;
        }

        Task<TaskGraphReadResult?> StartVerification() => Task.Run(async () =>
        {
            Console.WriteLine($"Unlimotion276 verification-start overlap={overlapVerification} ticks={Stopwatch.GetTimestamp()}");
            var authoritative = await LoadInitialFileGraphAsync(files, verificationLifetime.Token);
            Console.WriteLine($"Unlimotion276 verification-ready ticks={Stopwatch.GetTimestamp()}");
            return authoritative;
        }, verificationLifetime.Token);
    }

    private async Task PublishRemainingTasksAsync(TaskGraphReadResult preview, List<TaskItemViewModel> views,
        CancellationToken cancellationToken, Action<int> onBatchPublished)
    {
        // Overlap creation of one batch with UI delivery of the preceding one.
        // Keep ownership of pending VMs explicit if a subscriber throws or startup is cancelled.
        var visible = views.Select(view => view.Id).ToHashSet(StringComparer.Ordinal);
        using var chunks = preview.Tasks.Where(task => !visible.Contains(task.Id))
            .Chunk(InitialLoadBatchSize).GetEnumerator();
        Task<List<TaskItemViewModel>>? NextBatch()
        {
            if (!chunks.MoveNext()) return null;
            var chunk = chunks.Current;
            return Task.Run(() => BuildPrivateStartupModels(chunk, cancellationToken), cancellationToken);
        }

        var pending = NextBatch();
        try
        {
            while (pending != null)
            {
                var batch = await pending;
                pending = null;
                views.AddRange(batch);
                cancellationToken.ThrowIfCancellationRequested();
                pending = NextBatch();
                onBatchPublished(batch.Count);
                Tasks.Edit(cache => cache.AddOrUpdate(batch));
                if (OperatingSystem.IsAndroid() && Dispatcher.UIThread.CheckAccess())
                    await YieldForStartupInputAsync();
            }
        }
        finally
        {
            if (pending != null)
            {
                try
                {
                    foreach (var task in await pending)
                        RunStartupCleanup(task.Dispose);
                }
                catch (Exception error) { Debug.WriteLine(error); }
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        // Published VMs may already be selected or expanded. Resolve their
        // edges in place on the owner thread, before enabling any writes.
        Relations.Rebuild(views);
        Console.WriteLine($"Unlimotion startup-models-ready count={views.Count} ticks={Stopwatch.GetTimestamp()}");
    }

    private async Task PublishInitialTasksAsync(List<TaskItemViewModel> initialTaskViews, long initialRevision,
        CancellationToken cancellationToken, Action<int> onBatchPublished)
    {
        if (initialRevision > 0)
        {
            foreach (var task in initialTaskViews)
            {
                TryAcceptStorageRevision(task.Id, initialRevision);
                task.TryAcceptStorageRevision(initialRevision);
            }
        }

        var shouldYieldBetweenBatches = SynchronizationContext.Current != null;
        await AddInitialTasksToCacheAsync(initialTaskViews, shouldYieldBetweenBatches, cancellationToken, onBatchPublished);

        cancellationToken.ThrowIfCancellationRequested();
        if (TaskTreeManager.Storage is FileStorage { Watcher: IRawDatabaseWatcher } files)
            await FinishFileStartupAsync(files, initialTaskViews, initialRevision, cancellationToken);
        else
            TaskTreeManager.Storage.Updating += TaskStorageOnUpdating;

        CompleteInitialPublication(cancellationToken);
    }

    private async Task FinishFileStartupAsync(FileStorage files, IReadOnlyList<TaskItemViewModel> views,
        long revision, CancellationToken cancellationToken, TaskGraphReadResult? provisional = null,
        TaskGraphReadResult? authoritative = null)
    {
        if (provisional != null)
            await ReconcileFileStorageSnapshotAsync(files, views, revision, provisional, authoritative);

        cancellationToken.ThrowIfCancellationRequested();
        TaskTreeManager.Storage.Updating += TaskStorageOnUpdating;
        // The cutoff and enable transition share the watcher's raw-event lock.
        var disabledGeneration = files.EnableWatcherAndCaptureDisabledGeneration();
        await ReconcileFileStorageSnapshotAsync(files, views, authoritative?.Revision ?? revision);
        cancellationToken.ThrowIfCancellationRequested();
        files.DiscardPendingWatcherUpdatesThrough(disabledGeneration);
    }

    private void CompleteInitialPublication(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        OnInited();
        cancellationToken.ThrowIfCancellationRequested();
        (TaskTreeManager.Storage as FileStorage)?.CompleteStartupCheckpointInitialization();
    }

    private (TaskGraphReadResult Graph, List<TaskItemViewModel> Views)? PrepareProvisionalTasks(
        FileStorage files, StartupTaskPage? firstPage, CancellationToken cancellationToken)
    {
        var graph = files.ReadProvisionalStartupCheckpoint(cancellationToken);
        if (graph == null || graph.Tasks.Count == 0)
            return null;

        var views = BuildPrivateStartupModels(firstPage?.Select(graph) ?? graph.Tasks.ToArray(), cancellationToken);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            Relations.Rebuild(views);
            return (graph, views);
        }
        catch
        {
            foreach (var view in views)
                RunStartupCleanup(view.Dispose);
            throw;
        }
    }

    public void Dispose()
    {
        Task? pendingInitialization;
        lock (initializationLock)
        {
            if (disposed)
                return;

            disposed = true;
            pendingInitialization = activeInitialization?.Task;
        }

        cacheLifetime.Cancel();
        if (pendingInitialization == null)
            DisposeStorage();
        else
            _ = DisposeAfterInitializationAsync(pendingInitialization);
    }

    private async Task DisposeAfterInitializationAsync(Task pendingInitialization)
    {
        await pendingInitialization;
        RunStartupCleanup(DisposeStorage);
    }

    internal static void RunStartupCleanup(Action cleanup)
    {
        try { cleanup(); }
        catch (Exception error) { Debug.WriteLine(error); }
    }

    private void DisposeStorage()
    {
        if (TaskTreeManager.Storage is FileStorage fileStorage)
            RunStartupCleanup(fileStorage.Dispose);

        RunStartupCleanup(() => TaskTreeManager.Storage.Updating -= TaskStorageOnUpdating);
        foreach (var task in Tasks.Items.ToArray())
            RunStartupCleanup(task.Dispose);

        RunStartupCleanup(Tasks.Dispose);
    }

    private List<TaskItemViewModel> BuildPrivateStartupModels(TaskItem[] tasks, CancellationToken cancellationToken)
    {
        var views = new List<TaskItemViewModel>(tasks.Length);
        try
        {
            foreach (var task in tasks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                views.Add(CreateTaskViewModel(task, () => false));
            }
            return views;
        }
        catch
        {
            foreach (var view in views)
                RunStartupCleanup(view.Dispose);
            throw;
        }
    }

    private Task<(List<TaskItemViewModel> Tasks, long Revision)> BuildInitialTaskViewsAsync(
        CancellationToken cancellationToken)
    {
        return Task.Run(async () =>
        {
            TaskGraphReadResult? initialGraph = null;
            if (isFileStorage && TaskTreeManager.Storage is FileStorage fileStorage)
            {
                initialGraph = await LoadInitialFileGraphAsync(fileStorage, cancellationToken);
            }

            Console.WriteLine($"Unlimotion191 models-start ticks={Stopwatch.GetTimestamp()}");
            var initialTaskViews = new List<TaskItemViewModel>();
            try
            {
                // Initial view models subscribe immediately; keep startup hydration from saving tasks.
                if (initialGraph is { Revision: > 0 })
                {
                    foreach (var task in initialGraph.Tasks)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        initialTaskViews.Add(CreateTaskViewModel(task, () => false));
                    }
                }
                else
                {
                    await foreach (var task in TaskTreeManager.Storage.GetAll().WithCancellation(cancellationToken))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        initialTaskViews.Add(CreateTaskViewModel(task, () => false));
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                Relations.Rebuild(initialTaskViews);
                Console.WriteLine($"Unlimotion191 models-ready ticks={Stopwatch.GetTimestamp()}");
                return (initialTaskViews, initialGraph?.Revision ?? 0L);
            }
            catch
            {
                foreach (var task in initialTaskViews)
                    RunStartupCleanup(task.Dispose);
                throw;
            }
        }, cancellationToken);
    }

    private async Task<TaskGraphReadResult?> LoadInitialFileGraphAsync(
        FileStorage fileStorage, CancellationToken cancellationToken)
    {
        var restored = fileStorage.Watcher is IRawDatabaseWatcher &&
            await fileStorage.TryRestoreStartupCheckpointAsync(cancellationToken);
        Console.WriteLine($"UnlimotionCompat187 checkpoint-hit={restored} ticks={System.Diagnostics.Stopwatch.GetTimestamp()}");
        cancellationToken.ThrowIfCancellationRequested();
        StatusModelMigrationWasApplied = !restored && await MigrateTaskStatusModel(fileStorage, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();
        if (!restored && fileStorage.Watcher is IRawDatabaseWatcher)
        {
            // Build the typed snapshot once after the raw JSON status migration. The
            // following migrations read defensive clones and successful saves update the
            // live graph, avoiding two more complete directory deserializations.
            await fileStorage.EnableLiveGraphAsync();
        }
        cancellationToken.ThrowIfCancellationRequested();
        var forceReverseLinksRecheck = ShouldForceReverseLinkRecheck(fileStorage);
        if (fileStorage.Watcher is IRawDatabaseWatcher)
        {
            // Raw watcher events remain active while projection publication is paused.
            // Consume them before the first migration reads the shared snapshot.
            await fileStorage.RefreshPendingFileChangesAsync();
        }
        cancellationToken.ThrowIfCancellationRequested();
        var reverseLinksResult = fileStorage.Watcher is IRawDatabaseWatcher
            ? await RunStableLiveGraphMigrationAsync(
                fileStorage,
                guard => MigrateReverseLinks(
                    TaskTreeManager,
                    forceReverseLinksRecheck,
                    () => guard.Generation))
            : await MigrateReverseLinks(TaskTreeManager, forceReverseLinksRecheck);
        cancellationToken.ThrowIfCancellationRequested();
        if (fileStorage.Watcher is IRawDatabaseWatcher)
        {
            // A save cannot update a duplicate-bearing live graph incrementally because
            // the canonical source depends on the complete per-file ordering. Refresh an
            // invalidated graph before the availability migration consumes reverse links.
            await fileStorage.RefreshPendingFileChangesAsync();
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (fileStorage.Watcher is IRawDatabaseWatcher)
        {
            await RunStableLiveGraphMigrationAsync(fileStorage, async guard =>
            {
                await MigrateIsCanBeCompleted(
                    TaskTreeManager,
                    forceRecheck: reverseLinksResult.AnyChanges,
                    () => guard.Generation);
                return true;
            });
        }
        else
        {
            await MigrateIsCanBeCompleted(
                TaskTreeManager,
                forceRecheck: reverseLinksResult.AnyChanges);
        }
        cancellationToken.ThrowIfCancellationRequested();
        if (fileStorage.Watcher is IRawDatabaseWatcher)
        {
            return await fileStorage.SynchronizePendingFileChangesAsync();
        }
        return null;
    }

    private async Task ReconcileFileStorageSnapshotAsync(
        FileStorage fileStorage, IReadOnlyList<TaskItemViewModel> initialTaskViews, long initialRevision,
        TaskGraphReadResult? previous = null, TaskGraphReadResult? current = null)
    {
        // Keep the last valid projection for files that became unreadable while startup
        // publication was paused. Ordinary reads intentionally reject invalidated graphs.
        var previousGraph = previous ?? fileStorage.ReadLastPublishedGraph() ?? await fileStorage.ReadGraphAsync();
        var graph = current ?? await fileStorage.SynchronizePendingFileChangesAsync();
        await RunOnCacheSynchronizationContextAsync(() =>
        {
            var taskIds = graph.TasksById.Keys.ToHashSet(StringComparer.Ordinal);
            var changed = false;
            var canReuseInitialProjection = initialRevision > 0 && graph.Revision == initialRevision &&
                initialTaskViews.All(IsInitialTaskStillPublished);
            if (!canReuseInitialProjection)
            {
                foreach (var task in graph.TasksById.Values)
                {
                    var existing = previous == null ? default : Tasks.Lookup(task.Id);
                    var projected = existing.HasValue ? existing.Value : null;
                    var searchChanged = projected != null &&
                        (projected.Title != task.Title || projected.Description != task.Description);
                    changed |= HydrateCache(task, create: true, graph.Revision);
                    if (searchChanged)
                        Tasks.Refresh(projected!);
                }
            }

            // A load error means the physical file still exists but cannot be projected safely.
            // Preserve its last visible VM; write commands remain blocked by the graph diagnostic.
            var errorFiles = graph.LoadErrors
                .Select(static error => error.File)
                .ToHashSet(FileStorage.SourcePathComparer);
            var idsWithUnreadableSources = previousGraph.FilesByTaskId
                .Where(pair => errorFiles.Contains(pair.Value))
                .Select(static pair => pair.Key)
                .ToHashSet(StringComparer.Ordinal);
            var removedIds = Tasks.Keys
                .Where(id => !taskIds.Contains(id) && (previous != null || !idsWithUnreadableSources.Contains(id)))
                .ToArray();
            var acceptedRemovedIds = removedIds
                .Where(id => TryAcceptStorageRevision(id, graph.Revision))
                .ToArray();
            if (acceptedRemovedIds.Length > 0)
            {
                RemoveTasksFromCache(acceptedRemovedIds);
                changed = true;
            }

            if (changed)
            {
                RefreshRelations();
            }
            else if (canReuseInitialProjection)
            {
                // Initial relation wiring can visit a child before its parents. Re-evaluate the
                // action hints after all edges exist and against the current planned-start time.
                foreach (var task in initialTaskViews)
                {
                    task.RefreshStatusOptions();
                }
            }
        }).ConfigureAwait(false);

        bool IsInitialTaskStillPublished(TaskItemViewModel initialTask)
        {
            var current = Tasks.Lookup(initialTask.Id);
            return current.HasValue && ReferenceEquals(current.Value, initialTask);
        }
    }

    private async Task AddInitialTasksToCacheAsync(
        IEnumerable<TaskItemViewModel> initialTaskViews,
        bool shouldYieldBetweenBatches,
        CancellationToken cancellationToken,
        Action<int> onBatchPublished)
    {
        var batch = new List<TaskItemViewModel>(InitialLoadBatchSize);
        var yieldForAndroidInput = isFileStorage && shouldYieldBetweenBatches && OperatingSystem.IsAndroid() &&
            Dispatcher.UIThread.CheckAccess();
        if (yieldForAndroidInput)
        {
            await YieldForStartupInputAsync();
        }

        foreach (var taskView in initialTaskViews)
        {
            batch.Add(taskView);

            if (batch.Count < InitialLoadBatchSize)
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            onBatchPublished(batch.Count);
            Tasks.Edit(operations => operations.AddOrUpdate(batch));
            batch = new List<TaskItemViewModel>(InitialLoadBatchSize);

            // Yield only when a UI synchronization context is present, so the app stays responsive
            // without making plain test runs depend on thread-pool rescheduling between batches.
            if (yieldForAndroidInput)
            {
                await YieldForStartupInputAsync();
            }
            else if (shouldYieldBetweenBatches)
            {
                await Task.Yield();
            }
        }

        if (batch.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            onBatchPublished(batch.Count);
            Tasks.Edit(operations => operations.AddOrUpdate(batch));
            if (yieldForAndroidInput)
            {
                await YieldForStartupInputAsync();
            }
        }
    }

    private static async Task YieldForStartupInputAsync()
    {
        // Let the Android message loop receive motion events before posting the next UI batch.
        await Task.Delay(1);
        await Dispatcher.Yield(DispatcherPriority.Background);
    }

    public async Task<TaskItemViewModel> Add(TaskItemViewModel? currentTask = null, bool isBlocked = false)
    {
        EnsureTasksBelongToActiveSpace(currentTask);
        var createdTask = new TaskItem();
        var taskItemList = (await TaskTreeManager.AddTask(
            createdTask,
            currentTask?.Model,
            isBlocked)).ToList();

        var newTask = taskItemList.First(t => t.Id == createdTask.Id);
        var vm = CreateTaskViewModel(newTask);
        Tasks.AddOrUpdate(vm);

        foreach (var task in taskItemList.Where(t => t.Id != createdTask.Id)) UpdateCache(task);
        RefreshRelations();
        
        return vm;
    }

    public async Task<TaskItemViewModel> AddChild(TaskItemViewModel currentTask)
    {
        EnsureTasksBelongToActiveSpace(currentTask);
        var createdTask = new TaskItem();
        var taskItemList = (await TaskTreeManager.AddChildTask(
                createdTask,
                currentTask.Model))
            .ToList();

        var newTask = taskItemList.First(t => t.Id == createdTask.Id);
        var vm = CreateTaskViewModel(newTask);
        Tasks.AddOrUpdate(vm);

        foreach (var task in taskItemList.Where(t => t.Id != createdTask.Id)) UpdateCache(task);
        RefreshRelations();
        
        return vm;
    }

    public async Task<bool> Delete(TaskItemViewModel change, bool deleteInStorage = true)
    {
        EnsureTasksBelongToActiveSpace(change);
        var deletedTaskIds = deleteInStorage
            ? GetTaskAndContainedTaskIds(change)
            : new List<string> { change.Id };
        var connectedItemList = await TaskTreeManager.DeleteTask(change.Model, deleteInStorage);

        foreach (var task in connectedItemList) UpdateCache(task);
        RemoveTasksFromCache(deletedTaskIds);
        RefreshRelations();

        return true;
    }

    private static List<string> GetTaskAndContainedTaskIds(TaskItemViewModel change)
    {
        var result = new List<string>();
        var visitedTaskIds = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<TaskItemViewModel>();
        queue.Enqueue(change);

        while (queue.TryDequeue(out var current))
        {
            if (current == null || string.IsNullOrWhiteSpace(current.Id) || !visitedTaskIds.Add(current.Id))
            {
                continue;
            }

            result.Add(current.Id);

            foreach (var child in current.ContainsTasks)
            {
                queue.Enqueue(child);
            }
        }

        return result;
    }

    private void RemoveTasksFromCache(IEnumerable<string> taskIds)
    {
        foreach (var taskId in taskIds.Distinct(StringComparer.Ordinal))
        {
            var cachedTask = Tasks.Lookup(taskId);
            if (cachedTask.HasValue)
            {
                Tasks.Remove(cachedTask.Value);
                cachedTask.Value.Dispose();
            }
        }
    }

    public async Task<bool> Delete(TaskItemViewModel change, TaskItemViewModel parent)
    {
        EnsureTasksBelongToActiveSpace(change, parent);
        var connItemList = await TaskTreeManager.DeleteParentChildRelation(parent.Model, change.Model);

        foreach (var task in connItemList) UpdateCache(task);
        RefreshRelations();
        return true;
    }

    public async Task<TaskItemViewModel> Update(TaskItemViewModel change)
    { 
        EnsureTasksBelongToActiveSpace(change);
        return await Update(change.Model);
    }

    public async Task<TaskItemViewModel> Update(TaskItem change)
    {
        EnsureAuthoritativeTasks();
        var connItemList = (await TaskTreeManager.UpdateTask(change)).OrderBy(t => t.CreatedDateTime).ToList();
        var last = connItemList.Last();
        TaskItemViewModel? lastViewModel = null;

        foreach (var task in connItemList)
        {
            var cached = Tasks.Lookup(task.Id);
            if (cached.HasValue)
            {
                lock (reloadEpochSync)
                {
                    AdvanceReloadEpoch(task.Id);
                    cached.Value.Update(task);
                }
                if (task.Id == last.Id)
                {
                    lastViewModel = cached.Value;
                }

                continue;
            }

            var created = CreateTaskViewModel(task);
            Tasks.AddOrUpdate(created);
            if (task.Id == last.Id)
            {
                lastViewModel = created;
            }
        }

        RefreshRelations();
        return lastViewModel!;
    }

    public Task<TaskOperationResult> TrySetStatusAsync(
        string taskId,
        DomainTaskStatus requestedStatus,
        string? author = null) =>
        ExecuteStatusCommandAsync(
            taskId,
            commandService => commandService.TrySetStatusAsync(taskId, requestedStatus, author));

    public async Task<TaskReloadResult> ReloadTaskAsync(string taskId)
    {
        if (disposed || reconcilingProvisionalTasks) return TaskReloadResult.Failed(TaskReloadFailure.SourceUnavailable);
        if (TaskTreeManager.Storage is not ITaskReloadReader reader)
            return TaskReloadResult.Failed(TaskReloadFailure.Unsupported);
        CaptureCacheSynchronizationContext();
        await statusCommandGate.WaitAsync().ConfigureAwait(false);
        try
        {
            for (var attempt = 0; attempt < 3; attempt++)
            {
                if (disposed) return TaskReloadResult.Failed(TaskReloadFailure.SourceUnavailable);
                long epoch;
                lock (reloadEpochSync) epoch = reloadEpochs.GetValueOrDefault(taskId);
                var result = await reader.ReloadTaskAsync(taskId).ConfigureAwait(false);
                if (result.Outcome == TaskReloadOutcome.Failed) return result;
                var applied = false;
                await RunOnCacheSynchronizationContextAsync(() =>
                {
                    lock (reloadEpochSync)
                    {
                        if (disposed || reloadEpochs.GetValueOrDefault(taskId) != epoch) return;
                        if (result.Outcome == TaskReloadOutcome.Loaded && result.Snapshot is { } snapshot)
                        {
                            applied = HydrateCache(snapshot, create: false, result.StorageRevision);
                            if (applied) RefreshRelations();
                        }
                        else if (result.Outcome == TaskReloadOutcome.Missing &&
                                 TryAcceptStorageRevision(taskId, result.StorageRevision))
                        {
                            // Retain the card's editor text, but prevent autosave/final-save resurrection.
                            var cached = Tasks.Lookup(taskId);
                            if (cached.HasValue) cached.Value.MarkMissingFromStorage();
                            RemoveTasksFromCache([taskId]);
                            RefreshRelations();
                            AdvanceReloadEpoch(taskId);
                            applied = true;
                        }
                    }
                }).ConfigureAwait(false);
                if (disposed) return TaskReloadResult.Failed(TaskReloadFailure.SourceUnavailable);
                if (applied) return result with { AppliedToCache = true };
            }
            return TaskReloadResult.Failed(TaskReloadFailure.ChangedDuringRead);
        }
        catch (Exception) { return TaskReloadResult.Failed(); }
        finally { statusCommandGate.Release(); }
    }

    private long AdvanceReloadEpoch(string taskId)
    {
        lock (reloadEpochSync)
            return reloadEpochs.AddOrUpdate(taskId, 1, static (_, epoch) => epoch + 1);
    }

    public Task<TaskOperationResult> TryUnarchiveAsync(
        string taskId,
        string? author = null) =>
        ExecuteStatusCommandAsync(
            taskId,
            commandService => commandService.TryUnarchiveAsync(taskId, author));

    private async Task<TaskOperationResult> ExecuteStatusCommandAsync(
        string taskId,
        Func<TaskGraphCommandService, Task<TaskOperationResult>> execute)
    {
        ThrowIfDisposed();
        EnsureAuthoritativeTasks();
        CaptureCacheSynchronizationContext();
        await statusCommandGate.WaitAsync().ConfigureAwait(false);
        try
        {
            ThrowIfDisposed();
            EnsureAuthoritativeTasks();
            var result = await execute(new TaskGraphCommandService(TaskTreeManager.Storage))
                .ConfigureAwait(false);
            await ReconcileStatusCommandResultAsync(taskId, result).ConfigureAwait(false);
            return result;
        }
        finally
        {
            statusCommandGate.Release();
        }
    }

    private async Task ReconcileStatusCommandResultAsync(
        string taskId,
        TaskOperationResult result)
    {
        if (disposed)
        {
            return;
        }

        if (result.DeniedReason?.Kind == TaskOperationDeniedKind.OutcomeUnknown)
        {
            if (result.ChangedTasks.Count > 0)
            {
                await RunOnCacheSynchronizationContextAsync(() =>
                {
                    var hydrated = false;
                    foreach (var task in result.ChangedTasks)
                    {
                        hydrated |= HydrateCache(task, create: true, result.StorageRevision);
                    }

                    if (hydrated)
                    {
                        RefreshRelations();
                    }
                }).ConfigureAwait(false);
                return;
            }

            TaskItem? reloadedTask = null;
            try
            {
                reloadedTask = await TaskTreeManager.Storage.Load(taskId).ConfigureAwait(false);
            }
            catch
            {
                // The command result already reports OutcomeUnknown. A failed authoritative reload
                // must leave the existing cache untouched rather than inventing a rollback snapshot.
            }

            if (reloadedTask is not null)
            {
                await RunOnCacheSynchronizationContextAsync(() =>
                {
                    if (HydrateCache(reloadedTask, create: false, result.StorageRevision))
                    {
                        RefreshRelations();
                    }
                })
                    .ConfigureAwait(false);
            }

            return;
        }

        var tasksToHydrate = result.ChangedTasks
            .Where(static task => !string.IsNullOrWhiteSpace(task.Id))
            .GroupBy(static task => task.Id, StringComparer.Ordinal)
            .ToDictionary(
                static group => group.Key,
                static group => (Task: group.Last(), Create: true),
                StringComparer.Ordinal);
        if (result.AuthoritativeTask is { Id: not null } authoritativeTask)
        {
            var create = tasksToHydrate.TryGetValue(authoritativeTask.Id, out var existing)
                && existing.Create;
            tasksToHydrate[authoritativeTask.Id] = (authoritativeTask, create);
        }

        if (tasksToHydrate.Count == 0)
        {
            return;
        }

        await RunOnCacheSynchronizationContextAsync(() =>
        {
            var hydrated = false;
            foreach (var (task, create) in tasksToHydrate.Values)
            {
                hydrated |= HydrateCache(task, create, result.StorageRevision);
            }

            if (hydrated)
            {
                RefreshRelations();
            }
        }).ConfigureAwait(false);
    }

    private void CaptureCacheSynchronizationContext(bool replaceExisting = false)
    {
        var current = SynchronizationContext.Current;
        if (current is not null)
        {
            if (replaceExisting)
            {
                Volatile.Write(ref cacheSynchronizationContext, current);
            }
            else
            {
                Interlocked.CompareExchange(ref cacheSynchronizationContext, current, null);
            }
        }
    }

    private async Task RunOnCacheSynchronizationContextAsync(Action action)
    {
        if (disposed)
        {
            return;
        }

        var context = cacheSynchronizationContext;
        if (context is null || ReferenceEquals(context, SynchronizationContext.Current))
        {
            if (!disposed)
            {
                action();
            }

            return;
        }

        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var cancellationRegistration = cacheLifetime.Token.Register(
            static state => ((TaskCompletionSource)state!).TrySetResult(),
            completion);
        try
        {
            context.Post(_ =>
            {
                try
                {
                    if (!disposed)
                    {
                        action();
                    }

                    completion.TrySetResult();
                }
                catch (Exception exception)
                {
                    completion.TrySetException(exception);
                }
            }, null);
        }
        catch (Exception exception)
        {
            completion.TrySetException(exception);
        }

        await completion.Task.ConfigureAwait(false);
    }

    private void ThrowIfDisposed()
    {
        if (disposed)
        {
            throw new ObjectDisposedException(nameof(UnifiedTaskStorage));
        }
    }

    public async Task<TaskItemViewModel> Clone(TaskItemViewModel change, params TaskItemViewModel[]? additionalParents)
    {
        EnsureTasksBelongToActiveSpace([change, .. additionalParents ?? []]);
        var additionalItemParents = new List<TaskItem>();
        foreach (var newParent in additionalParents ?? []) additionalItemParents.Add(newParent.Model);

        var taskItemList = (await TaskTreeManager.CloneTask(change.Model, additionalItemParents)).OrderBy(t => t.CreatedDateTime).ToList();

        var clone = taskItemList.Last();
        var vm = CreateTaskViewModel(clone);
        Tasks.AddOrUpdate(vm);

        foreach (var task in taskItemList.SkipLast(1)) UpdateCache(task);
        RefreshRelations();

        return vm;
    }

    public async Task<bool> CopyInto(TaskItemViewModel change, TaskItemViewModel[]? additionalParents)
    {
        EnsureTasksBelongToActiveSpace([change, .. additionalParents ?? []]);
        var additionalParent = additionalParents?.FirstOrDefault()
            ?? throw new ArgumentException("At least one additional parent is required.", nameof(additionalParents));

        var taskItemList = await TaskTreeManager.AddNewParentToTask(
            change.Model,
            additionalParent.Model);

        taskItemList.ForEach(UpdateCache);
        RefreshRelations();

        return true;
    }

    public async Task<bool> MoveInto(TaskItemViewModel change, TaskItemViewModel[] additionalParents,
        TaskItemViewModel? currentTask)
    {
        EnsureTasksBelongToActiveSpace([change, currentTask, .. additionalParents]);
        var newParent = additionalParents.FirstOrDefault()
            ?? throw new ArgumentException("At least one new parent is required.", nameof(additionalParents));

        var taskItemList = await TaskTreeManager.MoveTaskToNewParent(
            change.Model,
            newParent.Model,
            currentTask?.Model);

        taskItemList.ForEach(UpdateCache);
        RefreshRelations();

        return true;
    }

    public async Task<bool> Unblock(TaskItemViewModel taskToUnblock, TaskItemViewModel blockingTask)
    {
        EnsureTasksBelongToActiveSpace(taskToUnblock, blockingTask);
        var taskItemList = await TaskTreeManager.UnblockTask(
            taskToUnblock.Model,
            blockingTask.Model);

        taskItemList.ForEach(UpdateCache);
        RefreshRelations();

        return true;
    }

    public async Task<bool> Block(TaskItemViewModel change, TaskItemViewModel currentTask)
    {
        EnsureTasksBelongToActiveSpace(change, currentTask);
        var taskItemList = await TaskTreeManager.BlockTask(
            change.Model,
            currentTask.Model);

        taskItemList.ForEach(UpdateCache);
        RefreshRelations();

        return true;
    }

    public async Task RemoveParentChildConnection(TaskItemViewModel parent, TaskItemViewModel child)
    {
        EnsureTasksBelongToActiveSpace(parent, child);
        var taskItemList = await TaskTreeManager.DeleteParentChildRelation(
            parent.Model,
            child.Model);

        taskItemList.ForEach(UpdateCache);
        RefreshRelations();
    }

    private void EnsureAuthoritativeTasks()
    {
        if (reconcilingProvisionalTasks)
            throw new InvalidOperationException(L10n.Get("CheckingCachedTasks"));
    }

    private void EnsureTasksBelongToActiveSpace(params TaskItemViewModel?[] tasks)
    {
        EnsureAuthoritativeTasks();
        if (taskContext == null)
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(taskContext.SourceId))
        {
            throw new InvalidOperationException(
                "The executing task storage does not identify its task space.");
        }

        foreach (var task in tasks)
        {
            if (task != null &&
                (string.IsNullOrWhiteSpace(task.SourceId) ||
                 !string.Equals(task.SourceId, taskContext.SourceId, StringComparison.Ordinal)))
            {
                throw new InvalidOperationException("Tasks from different task spaces cannot be related or changed together.");
            }
        }
    }

    private static async Task<bool> MigrateTaskStatusModel(FileStorage fileStorage, CancellationToken cancellationToken)
    {
        var migrationTime = DateTimeOffset.UtcNow;
        var gitWorkTreePath = FindGitWorkTreePath(fileStorage.Path);
        string? backupPath = null;
        var changed = 0;
        var processed = 0;

        foreach (var filePath in TaskStatusFileContract.EnumerateTaskFilePaths(fileStorage.Path))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string rawJson;
            JObject taskJson;
            try
            {
                rawJson = await File.ReadAllTextAsync(filePath);
                taskJson = JObject.Parse(rawJson);
            }
            catch
            {
                continue;
            }

            processed++;
            if (!TryMigrateTaskStatusJson(taskJson, migrationTime))
            {
                continue;
            }

            if (gitWorkTreePath == null)
            {
                backupPath ??= Path.Combine(fileStorage.Path, StatusModelMigrationBackupDirectoryName);
                Directory.CreateDirectory(backupPath);
                await File.WriteAllTextAsync(
                    Path.Combine(backupPath, Path.GetFileName(filePath)),
                    rawJson);
            }

            await fileStorage.WriteOwnedMigrationFileAsync(
                filePath,
                JsonConvert.SerializeObject(taskJson, Formatting.Indented));
            changed++;
        }

        if (changed == 0)
        {
            return false;
        }

        var report = new
        {
            Version = StatusModelMigrationVersion,
            Timestamp = DateTimeOffset.UtcNow,
            TasksProcessed = processed,
            ChangedTasks = changed,
            Message = "Task status model migrated from IsCompleted to Status/StatusHistory",
            RollbackPath = gitWorkTreePath == null
                ? $"Restore original task files from {backupPath}"
                : $"Use Git revert/checkout for migrated task files under {fileStorage.Path}",
            GitWorkTreePath = gitWorkTreePath,
            BackupPath = backupPath
        };

        await File.WriteAllTextAsync(
            Path.Combine(fileStorage.Path, "status-model.migration.report"),
            JsonConvert.SerializeObject(report, Formatting.Indented));

        return true;
    }

    private static string? FindGitWorkTreePath(string path)
    {
        var directory = new DirectoryInfo(path);
        while (directory != null)
        {
            var gitPath = Path.Combine(directory.FullName, ".git");
            if (Directory.Exists(gitPath) || File.Exists(gitPath))
            {
                return directory.FullName;
            }

            directory = directory.Parent;
        }

        return null;
    }

    private static bool TryMigrateTaskStatusJson(JObject taskJson, DateTimeOffset migrationTime)
    {
        var hasOldStatus = TryGetProperty(taskJson, nameof(TaskItem.IsCompleted), out var isCompletedProperty);
        var hasOldCompletedDate = TryGetProperty(taskJson, nameof(TaskItem.CompletedDateTime), out var completedDateProperty);
        var hasOldArchiveDate = TryGetProperty(taskJson, nameof(TaskItem.ArchiveDateTime), out var archiveDateProperty);
        var hasStatus = TryGetProperty(taskJson, nameof(TaskItem.Status), out var statusProperty);
        var hasHistory = TryGetProperty(taskJson, nameof(TaskItem.StatusHistory), out var historyProperty) &&
                         historyProperty?.Value is JArray { Count: > 0 };

        if (!hasOldStatus && !hasOldCompletedDate && !hasOldArchiveDate && hasStatus && hasHistory)
        {
            return false;
        }

        var status = hasOldStatus
            ? ReadLegacyStatus(isCompletedProperty?.Value)
            : ReadTaskStatus(statusProperty?.Value) ?? DomainTaskStatus.NotReady;
        var createdAt = ReadDateTimeOffset(taskJson[nameof(TaskItem.CreatedDateTime)]) ?? migrationTime;
        var updatedAt = ReadDateTimeOffset(taskJson[nameof(TaskItem.UpdatedDateTime)]);
        var completedAt = ReadDateTimeOffset(completedDateProperty?.Value) ?? updatedAt ?? createdAt;
        var archivedAt = ReadDateTimeOffset(archiveDateProperty?.Value) ?? updatedAt ?? createdAt;

        var history = new JArray
        {
            CreateHistoryEntry(DomainTaskStatus.NotReady, createdAt, "System")
        };

        if (status == DomainTaskStatus.Completed)
        {
            history.Add(CreateHistoryEntry(DomainTaskStatus.Completed, completedAt, "System"));
        }
        else if (status == DomainTaskStatus.Archived)
        {
            history.Add(CreateHistoryEntry(DomainTaskStatus.Archived, archivedAt, "System"));
        }
        else if (status != DomainTaskStatus.NotReady)
        {
            history.Add(CreateHistoryEntry(status, updatedAt ?? createdAt, "System"));
        }

        taskJson[nameof(TaskItem.Status)] = status.ToString();
        taskJson[nameof(TaskItem.StatusHistory)] = history;
        taskJson[nameof(TaskItem.CompletionCriteria)] ??= new JArray();

        isCompletedProperty?.Remove();
        completedDateProperty?.Remove();
        archiveDateProperty?.Remove();

        return true;
    }

    private static JToken CreateHistoryEntry(DomainTaskStatus status, DateTimeOffset changedAt, string author) =>
        new JObject
        {
            [nameof(TaskStatusHistoryEntry.Status)] = status.ToString(),
            [nameof(TaskStatusHistoryEntry.ChangedAt)] = JToken.FromObject(changedAt),
            [nameof(TaskStatusHistoryEntry.Author)] = author
        };

    private static DomainTaskStatus ReadLegacyStatus(JToken? token)
    {
        if (token == null || token.Type == JTokenType.Null)
        {
            return DomainTaskStatus.Archived;
        }

        return token.Value<bool?>() == true
            ? DomainTaskStatus.Completed
            : DomainTaskStatus.NotReady;
    }

    private static DomainTaskStatus? ReadTaskStatus(JToken? token)
    {
        if (token == null || token.Type == JTokenType.Null)
        {
            return null;
        }

        if (token.Type == JTokenType.Integer)
        {
            var value = token.Value<int>();
            return Enum.IsDefined(typeof(DomainTaskStatus), value) ? (DomainTaskStatus)value : null;
        }

        var text = token.Value<string>();
        return Enum.TryParse<DomainTaskStatus>(text, ignoreCase: true, out var status)
            ? status
            : null;
    }

    private static DateTimeOffset? ReadDateTimeOffset(JToken? token)
    {
        if (token == null || token.Type == JTokenType.Null)
        {
            return null;
        }

        if (token is JValue { Value: DateTimeOffset timestampOffset })
        {
            return timestampOffset;
        }

        if (token is JValue { Value: DateTime timestampDateTime })
        {
            return timestampDateTime.Kind == DateTimeKind.Unspecified
                ? new DateTimeOffset(DateTime.SpecifyKind(timestampDateTime, DateTimeKind.Utc))
                : new DateTimeOffset(timestampDateTime);
        }

        var timestampText = token.Type == JTokenType.String
            ? token.Value<string>()
            : token.ToString();

        return DateTimeOffset.TryParse(
            timestampText,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsedTimestamp)
            ? parsedTimestamp
            : null;
    }

    private static bool TryGetProperty(JObject obj, string propertyName, out JProperty? property)
    {
        property = obj
            .Properties()
            .FirstOrDefault(candidate => string.Equals(
                candidate.Name,
                propertyName,
                StringComparison.OrdinalIgnoreCase));
        return property != null;
    }

    private static async Task<T> RunStableLiveGraphMigrationAsync<T>(
        FileStorage fileStorage,
        Func<ILiveGraphGenerationGuard, Task<T>> migration)
    {
        for (var attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                return await fileStorage.WithWriteLockAsync(async () =>
                {
                    var generation = fileStorage.CaptureLiveGraphGeneration();
                    using var guard = fileStorage.GuardLiveGraphGeneration(generation);
                    var result = await migration(guard);
                    fileStorage.EnsureLiveGraphGenerationCurrent(guard.Generation);
                    return result;
                });
            }
            catch (LiveGraphInvalidatedException) when (attempt < 4)
            {
                // Let an already queued FileSystemWatcher burst finish before the next locked
                // refresh. Any later edit still advances the generation and aborts that attempt.
                await fileStorage.WaitForRawWatcherQuiescenceAsync();
            }
        }

        throw new IOException("Task files keep changing while running startup migrations.");
    }

    private static async Task<FileTaskMigrator.MigrationResult> MigrateReverseLinks(TaskTreeManager taskTreeManager,
        bool forceRecheck = false,
        Func<long>? sourceGeneration = null)
    {
        if (taskTreeManager.Storage is FileStorage fileStorage)
            return await FileTaskMigrator.Migrate(taskTreeManager.Storage.GetAll(),
                new Dictionary<string, (string getChild, string getParent)>
                {
                    { "Contain", (nameof(TaskItem.ContainsTasks), nameof(TaskItem.ParentTasks)) },
                    { "Block", (nameof(TaskItem.BlocksTasks), nameof(TaskItem.BlockedByTasks)) }
                }, taskTreeManager.Storage.Save, fileStorage.Path, forceRecheck: forceRecheck,
                validateSource: sourceGeneration != null
                    ? () =>
                    {
                        fileStorage.EnsureLiveGraphGenerationCurrent(sourceGeneration());
                        return Task.CompletedTask;
                    }
                    : null);

        return new FileTaskMigrator.MigrationResult(SkippedByReport: false, AnyChanges: false, UpdatedItems: 0);
    }

    private static async Task MigrateIsCanBeCompleted(
        TaskTreeManager taskTreeManager,
        bool forceRecheck = false,
        Func<long>? sourceGeneration = null)
    {
        if (taskTreeManager.Storage is not FileStorage fileStorage) return;
        var migrationReportPath = Path.Combine(fileStorage.Path, "availability.migration.report");

        if (!forceRecheck && ShouldSkipCanBeCompletedRecheck(fileStorage, migrationReportPath))
            return;

        var tasksToMigrate = new List<TaskItem>();
        await foreach (var task in taskTreeManager.Storage.GetAll()) tasksToMigrate.Add(task);

        var taskById = new Dictionary<string, TaskItem>(tasksToMigrate.Count, StringComparer.Ordinal);
        foreach (var task in tasksToMigrate)
        {
            if (task?.Id is not null)
                taskById[task.Id] = task;
        }

        var now = DateTimeOffset.UtcNow;
        var changedTasks = new List<TaskItem>();
        foreach (var task in tasksToMigrate)
        {
            if (task?.Id is null)
                continue;

            var newIsCanBeCompleted = IsCanBeCompletedForTask(task, taskById);
            var newUnlockedDateTime = task.UnlockedDateTime;

            if (newIsCanBeCompleted && task.UnlockedDateTime == null)
                newUnlockedDateTime = now;
            else if (!newIsCanBeCompleted)
                newUnlockedDateTime = null;

            if (task.IsCanBeCompleted == newIsCanBeCompleted && task.UnlockedDateTime == newUnlockedDateTime)
                continue;

            task.IsCanBeCompleted = newIsCanBeCompleted;
            task.UnlockedDateTime = newUnlockedDateTime;
            changedTasks.Add(task);
        }

        foreach (var changedTask in changedTasks)
            await taskTreeManager.Storage.Save(changedTask);

        if (sourceGeneration != null)
        {
            fileStorage.EnsureLiveGraphGenerationCurrent(sourceGeneration());
        }

        // Create migration report
        var report = new
        {
            Version = AvailabilityMigrationVersion,
            Timestamp = DateTimeOffset.UtcNow,
            ForceRecheck = forceRecheck,
            TasksProcessed = tasksToMigrate.Count,
            ChangedTasks = changedTasks.Count,
            Message = "IsCanBeCompleted field calculated for all tasks"
        };

        await File.WriteAllTextAsync(migrationReportPath,
            JsonConvert.SerializeObject(report, Formatting.Indented));

        if (sourceGeneration != null)
        {
            try
            {
                fileStorage.EnsureLiveGraphGenerationCurrent(sourceGeneration());
            }
            catch
            {
                File.Delete(migrationReportPath);
                throw;
            }
        }
    }

    private static bool IsCanBeCompletedForTask(TaskItem task, IReadOnlyDictionary<string, TaskItem> taskById)
    {
        return AreContainedTasksCompleted(task, taskById) &&
               !HasIncompleteBlockerInTaskOrAncestors(task, taskById, new HashSet<string>(StringComparer.Ordinal));
    }

    private static bool ShouldSkipCanBeCompletedRecheck(FileStorage fileStorage, string migrationReportPath)
    {
        if (!File.Exists(migrationReportPath))
            return false;

        var (tasksProcessed, latestTaskWriteUtc) = GetTaskFilesMetadata(fileStorage.Path);
        if (latestTaskWriteUtc is null)
            return false;

        try
        {
            var reportJson = JObject.Parse(File.ReadAllText(migrationReportPath));
            var reportVersion = reportJson["Version"]?.Value<int>() ?? 0;
            if (reportVersion < AvailabilityMigrationVersion)
                return false;

            var reportTaskCount = reportJson["TasksProcessed"]?.Value<int>() ?? -1;
            if (reportTaskCount != tasksProcessed)
                return false;

            var reportTimestamp = ReadReportTimestamp(reportJson["Timestamp"]);
            if (reportTimestamp is null)
                return false;

            return reportTimestamp.Value.UtcDateTime >= latestTaskWriteUtc.Value;
        }
        catch
        {
            return false;
        }
    }

    private static DateTimeOffset? ReadReportTimestamp(JToken? timestampToken)
    {
        if (timestampToken is null || timestampToken.Type == JTokenType.Null)
            return null;

        if (timestampToken is JValue { Value: DateTimeOffset timestampOffset })
            return timestampOffset;

        if (timestampToken is JValue { Value: DateTime timestampDateTime })
        {
            return timestampDateTime.Kind == DateTimeKind.Unspecified
                ? new DateTimeOffset(DateTime.SpecifyKind(timestampDateTime, DateTimeKind.Utc))
                : new DateTimeOffset(timestampDateTime);
        }

        var timestampText = timestampToken.Type == JTokenType.String
            ? timestampToken.Value<string>()
            : timestampToken.ToString();

        return DateTimeOffset.TryParse(
            timestampText,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsedTimestamp)
            ? parsedTimestamp
            : null;
    }

    private static (int Count, DateTime? LatestWriteUtc) GetTaskFilesMetadata(string tasksPath)
    {
        var count = 0;
        DateTime? latestWriteUtc = null;

        foreach (var filePath in Directory.EnumerateFiles(tasksPath))
        {
            var fileName = Path.GetFileName(filePath);
            if (fileName == "migration.report" || fileName == "availability.migration.report" ||
                fileName.EndsWith(".migration.report", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var extension = Path.GetExtension(filePath);
            if (!string.IsNullOrEmpty(extension) && !string.Equals(extension, ".json", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            count++;
            var writeTimeUtc = File.GetLastWriteTimeUtc(filePath);
            if (latestWriteUtc is null || writeTimeUtc > latestWriteUtc.Value)
                latestWriteUtc = writeTimeUtc;
        }

        return (count, latestWriteUtc);
    }

    private static bool AreContainedTasksCompleted(
        TaskItem task,
        IReadOnlyDictionary<string, TaskItem> taskById)
    {
        if (task.ContainsTasks?.Any() != true)
            return true;

        foreach (var childId in task.ContainsTasks)
        {
            if (taskById.TryGetValue(childId, out var childTask) &&
                childTask?.Status.IsIncompleteForAvailability() == true)
                return false;
        }

        return true;
    }

    private static bool HasIncompleteBlockerInTaskOrAncestors(
        TaskItem task,
        IReadOnlyDictionary<string, TaskItem> taskById,
        ISet<string> visitedTaskIds)
    {
        if (task?.Id is null || !visitedTaskIds.Add(task.Id))
            return false;

        if (HasIncompleteDirectBlocker(task, taskById))
            return true;

        if (task.ParentTasks?.Any() != true)
            return false;

        foreach (var parentId in task.ParentTasks)
        {
            if (taskById.TryGetValue(parentId, out var parentTask) &&
                parentTask != null &&
                HasIncompleteBlockerInTaskOrAncestors(parentTask, taskById, visitedTaskIds))
            {
                return true;
            }
        }

        return false;
    }

    private static bool HasIncompleteDirectBlocker(
        TaskItem task,
        IReadOnlyDictionary<string, TaskItem> taskById)
    {
        if (task.BlockedByTasks?.Any() != true)
            return false;

        foreach (var blockerId in task.BlockedByTasks)
        {
            if (taskById.TryGetValue(blockerId, out var blockerTask) &&
                blockerTask?.Status.IsIncompleteForAvailability() == true)
                return true;
        }

        return false;
    }

    private async void TaskStorageOnUpdating(object? sender, TaskStorageUpdateEventArgs e)
    {
        try
        {
            var taskId = isFileStorage ? new FileInfo(e.Id).Name : e.Id;
            var updateEpoch = AdvanceReloadEpoch(taskId);
            switch (e.Type)
            {
                case UpdateType.Saved:
                    var taskItem = (e as FileStorageUpdateEventArgs)?.Snapshot ??
                        await TaskTreeManager.Storage.Load(e.Id).ConfigureAwait(false);
                    if (taskItem?.Id != null)
                    {
                        await RunOnCacheSynchronizationContextAsync(() =>
                        {
                            lock (reloadEpochSync)
                            {
                                if (disposed || reloadEpochs.GetValueOrDefault(taskId) != updateEpoch) return;
                                if (HydrateCache(taskItem, create: true, e.StorageRevision)) RefreshRelations();
                            }
                        }).ConfigureAwait(false);
                    }
                    break;
                case UpdateType.Removed:
                    await RunOnCacheSynchronizationContextAsync(() => RemoveTaskFromCache(e)).ConfigureAwait(false);
                    break;
                default:
                    throw new ArgumentOutOfRangeException();
            }
        }
        catch (Exception exception)
        {
            Debug.WriteLine($"Failed to apply task storage update for '{e.Id}': {exception}");
        }
    }

    private void RemoveTaskFromCache(TaskStorageUpdateEventArgs e)
    {
        // Handle file storage ID mapping
        var taskId = isFileStorage ? new FileInfo(e.Id).Name : e.Id;
        var deletedItem = Tasks.Lookup(taskId);
        if (TryAcceptStorageRevision(taskId, e.StorageRevision) && deletedItem.HasValue)
        {
            deletedItem.Value.MarkMissingFromStorage();
            RemoveTasksFromCache([taskId]);
            RefreshRelations();
        }
    }

    protected virtual void OnInited()
    {
        Initiated?.Invoke(this, EventArgs.Empty);
    }

    private void UpdateCache(TaskItem task)
    {
        UpdateCache(task, false);
    }

    private void RefreshRelations()
    {
        Relations.Rebuild(Tasks.Items);
    }

    private void UpdateCache(TaskItem task, bool create)
    {
        HydrateCache(task, create);
    }

    private bool HydrateCache(TaskItem task, bool create, long storageRevision = 0)
    {
        if (!TryAcceptStorageRevision(task.Id, storageRevision))
        {
            return false;
        }

        AdvanceReloadEpoch(task.Id);

        var vm = Tasks.Lookup(task.Id);

        if (vm.HasValue)
        {
            return vm.Value.Update(task, storageRevision);
        }
        else if (create)
        {
            vm = CreateTaskViewModel(task);
            vm.Value.TryAcceptStorageRevision(storageRevision);
            Tasks.AddOrUpdate(vm.Value);
            return true;
        }

        return false;
    }

    private bool TryAcceptStorageRevision(string taskId, long storageRevision)
    {
        if (storageRevision <= 0)
        {
            return true;
        }

        while (true)
        {
            if (!appliedStorageRevisions.TryGetValue(taskId, out var current))
            {
                if (appliedStorageRevisions.TryAdd(taskId, storageRevision))
                {
                    return true;
                }

                continue;
            }

            if (storageRevision < current)
            {
                return false;
            }

            if (appliedStorageRevisions.TryUpdate(taskId, storageRevision, current))
            {
                return true;
            }
        }
    }

    private TaskItemViewModel CreateTaskViewModel(
        TaskItem task,
        Func<bool>? isInitializedProvider = null) =>
        new(task, this, isInitializedProvider, taskContext);

    private static bool ShouldForceReverseLinkRecheck(FileStorage fileStorage)
    {
        var migrationReportPath = Path.Combine(fileStorage.Path, "migration.report");
        if (!File.Exists(migrationReportPath))
            return true;

        try
        {
            var reportJson = JObject.Parse(File.ReadAllText(migrationReportPath));
            var reportVersion = reportJson["Version"]?.Value<int>() ?? 0;
            if (reportVersion < FileTaskMigrator.Version)
                return true;

            var forceRecheck = reportJson["ForceRecheck"]?.Value<bool>() ?? false;
            if (forceRecheck)
                return true;

            var issuesToken = reportJson["Issues"];
            if (issuesToken == null)
                return true;

            if (issuesToken.Type == JTokenType.Array)
            {
                var issues = issuesToken.ToObject<string[]>() ?? Array.Empty<string>();
                return issues.Length > 0;
            }

            return true;
        }
        catch
        {
            return true;
        }
    }
}
