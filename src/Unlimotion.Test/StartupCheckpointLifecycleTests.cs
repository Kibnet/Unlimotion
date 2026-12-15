using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Unlimotion.Domain;
using Unlimotion.Storage;
using Unlimotion.Storage.Checkpoints;
using Unlimotion.TaskTree;
using Unlimotion.ViewModel;
using static Unlimotion.Test.FileTaskStorageCheckpointTests;
using DomainTaskStatus = Unlimotion.Domain.TaskStatus;
using L10n = Unlimotion.ViewModel.Localization.Localization;

namespace Unlimotion.Test;

[NotInParallel]
public sealed class StartupCheckpointLifecycleTests
{
    [Test]
    public async Task EarlyInitialization_WaitsForPublicationAndRejectsCompetingInitialization()
    {
        using var f = new Fixture();
        using var backing = new RuntimeStorage(f.Tasks, f.Cache);
        await Assert.That(await backing.WriteStartupCheckpointAsync()).IsTrue();
        using var storage = new UnifiedTaskStorage(new TaskTreeManager(backing));
        var entered = Gate();
        var allowRestore = Gate();
        var publish = Gate();
        backing.Phase = async (phase, token) =>
        {
            if (phase != "restore-before-commit") return;
            entered.TrySetResult(true);
            await allowRestore.Task.WaitAsync(token);
        };

        using var cancellation = new CancellationTokenSource();
        var loading = storage.InitBeforePublication(publish.Task, cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(async () => await storage.Init()).Throws<InvalidOperationException>();
            await Assert.That(storage.Tasks.Count).IsEqualTo(0);
            allowRestore.SetResult(true);

            await backing.WithDirectoryLockAsync(() => Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(loading.IsCompleted).IsFalse();
            await Assert.That(storage.Tasks.Count).IsEqualTo(0);
            publish.SetResult(true);
            await loading.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(storage.Tasks.Items.Single().Title).IsEqualTo("Original");
        }
        finally
        {
            cancellation.Cancel();
            allowRestore.TrySetResult(true);
            publish.TrySetResult(true);
        }
    }

    [Test]
    public async Task EarlyInitialization_DisposeCancelsRestoreBeforePublication()
    {
        using var f = new Fixture();
        using var backing = new RuntimeStorage(f.Tasks, f.Cache);
        await Assert.That(await backing.WriteStartupCheckpointAsync()).IsTrue();
        using var storage = new UnifiedTaskStorage(new TaskTreeManager(backing));
        var entered = Gate();
        var allowRestore = Gate();
        var publish = Gate();
        backing.Phase = async (phase, token) =>
        {
            if (phase != "restore-before-commit") return;
            entered.TrySetResult(true);
            await allowRestore.Task.WaitAsync(token);
        };
        var initiated = false;
        storage.Initiated += (_, _) => initiated = true;
        var loading = storage.InitBeforePublication(publish.Task, CancellationToken.None);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            storage.Dispose();
            await Assert.That(async () => await loading.WaitAsync(TimeSpan.FromSeconds(10)))
                .Throws<OperationCanceledException>();
            await Assert.That(initiated).IsFalse();
            await Assert.That(backing.StartupCheckpointWasRestored).IsFalse();
            await Assert.That(async () => await storage.Init()).Throws<ObjectDisposedException>();
        }
        finally
        {
            allowRestore.TrySetResult(true);
            publish.TrySetResult(true);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task LazyStartup_CancelClearsPublishedAndPrefetchedModels(bool duringFill)
    {
        using var fixture = new Fixture();
        for (var index = 0; index < 130; index++)
        {
            var id = $"deferred-{index}";
            File.WriteAllText(Path.Combine(fixture.Tasks, id), Json(id));
        }
        using var backing = new RuntimeStorage(fixture.Tasks, fixture.Cache);
        await Assert.That(await backing.WriteStartupCheckpointAsync()).IsTrue();
        using var storage = new UnifiedTaskStorage(new TaskTreeManager(backing));
        using var cancellation = new CancellationTokenSource();
        var initialized = false;
        storage.Initiated += (_, _) => initialized = true;
        // Hold the independent file scan before commit so the assertion below
        // does not depend on which worker wins the race against cancellation.
        backing.Phase = (phase, token) => phase == "restore-before-commit"
            ? Task.Delay(Timeout.Infinite, token) : Task.CompletedTask;
        var count = 0;
        var published = 0;
        using var subscription = storage.Tasks.Connect().Subscribe(changes =>
        {
            published += changes.Adds;
            if (duringFill && published > StartupTaskPage.Size) cancellation.Cancel();
        });
        var startup = storage.InitFromProvisionalCheckpoint(Task.CompletedTask, () =>
        {
            count = storage.Tasks.Count;
            if (!duringFill) cancellation.Cancel();
            return Task.CompletedTask;
        }, cancellation.Token, overlapVerification: true,
            firstPage: new StartupTaskPage("comfort", [DomainTaskStatus.Prepared]));

        await Assert.That(async () => await startup.WaitAsync(TimeSpan.FromSeconds(10)))
            .Throws<OperationCanceledException>();
        await Assert.That(count).IsEqualTo(StartupTaskPage.Size);
        await Assert.That(published).IsEqualTo(StartupTaskPage.Size + (duringFill ? StartupTaskPage.BatchSize : 0));
        await Assert.That(storage.Tasks.Count).IsEqualTo(0);
        await Assert.That(backing.StartupCheckpointWasRestored).IsFalse();
        await Assert.That(initialized).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ProvisionalVerification_LeavesTaskPublicationAndMutationBehindTheirGates(bool cancel)
    {
        using var fixture = new Fixture();
        using var backing = new RuntimeStorage(fixture.Tasks, fixture.Cache);
        await Assert.That(await backing.WriteStartupCheckpointAsync()).IsTrue();
        using var storage = new UnifiedTaskStorage(new TaskTreeManager(backing));
        using var cancellation = new CancellationTokenSource();
        var entered = Gate();
        var left = Gate();
        var allowRestore = Gate();
        var publish = Gate();
        var shown = Gate();
        backing.Phase = async (phase, token) =>
        {
            if (phase != "restore-before-commit") return;
            entered.TrySetResult(true);
            try { await allowRestore.Task.WaitAsync(token); }
            finally { left.TrySetResult(true); }
        };
        var initialized = false;
        storage.Initiated += (_, _) => initialized = true;
        var startup = storage.InitFromProvisionalCheckpoint(publish.Task, () =>
        {
            shown.TrySetResult(true);
            return Task.CompletedTask;
        }, cancellation.Token, overlapVerification: true);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(shown.Task.IsCompleted).IsFalse();
            await Assert.That(storage.Tasks.Count).IsEqualTo(0);
            publish.TrySetResult(true);
            await shown.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var preview = storage.Tasks.Lookup("task").Value;
            await Assert.That(preview.Title).IsEqualTo("Original");
            await Assert.That(async () => await storage.Update(preview.Model)).Throws<InvalidOperationException>();
            await Assert.That(initialized).IsFalse();

            if (cancel)
            {
                cancellation.Cancel();
                await Assert.That(async () => await startup.WaitAsync(TimeSpan.FromSeconds(10)))
                    .Throws<OperationCanceledException>();
                await Assert.That(left.Task.IsCompletedSuccessfully).IsTrue();
                await Assert.That(storage.Tasks.Count).IsEqualTo(0);
                await Assert.That(backing.StartupCheckpointWasRestored).IsFalse();
                await Assert.That(initialized).IsFalse();
            }
            else
            {
                allowRestore.TrySetResult(true);
                await startup.WaitAsync(TimeSpan.FromSeconds(10));
                await Assert.That(backing.StartupCheckpointWasRestored).IsTrue();
                await Assert.That(storage.Tasks.Lookup("task").Value).IsSameReferenceAs(preview);
                await Assert.That(initialized).IsTrue();
                await backing.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            cancellation.Cancel();
            publish.TrySetResult(true);
            allowRestore.TrySetResult(true);
            try { await startup.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { }
        }
    }

    [Test]
    public async Task EarlyInitialization_DisposeFromInitiatedPreventsCheckpointReady()
    {
        using var f = new Fixture();
        using var backing = new RuntimeStorage(f.Tasks, f.Cache);
        using var storage = new UnifiedTaskStorage(new TaskTreeManager(backing));
        storage.Initiated += (_, _) => storage.Dispose();

        await Assert.That(async () => await storage.InitBeforePublication(Task.CompletedTask, CancellationToken.None))
            .Throws<OperationCanceledException>();
        await Assert.That(backing.ProducerReads).IsEqualTo(0);
        await Assert.That(async () => await storage.Init()).Throws<ObjectDisposedException>();
    }

    [Test]
    public async Task EarlyInitialization_CancelBeforePublication_AllowsAnExplicitRetry()
    {
        using var f = new Fixture();
        using var backing = new RuntimeStorage(f.Tasks, f.Cache);
        await Assert.That(await backing.WriteStartupCheckpointAsync()).IsTrue();
        using var storage = new UnifiedTaskStorage(new TaskTreeManager(backing));
        var entered = Gate();
        backing.Phase = (phase, _) =>
        {
            if (phase == "restore-before-commit") entered.TrySetResult(true);
            return Task.CompletedTask;
        };
        var publish = Gate();
        using var cancellation = new CancellationTokenSource();
        var loading = storage.InitBeforePublication(publish.Task, cancellation.Token);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            await backing.WithDirectoryLockAsync(() => Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(10));
            cancellation.Cancel();
            await Assert.That(async () => await loading.WaitAsync(TimeSpan.FromSeconds(10)))
                .Throws<OperationCanceledException>();
            await Assert.That(storage.Tasks.Count).IsEqualTo(0);

            await storage.Init().WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(storage.Tasks.Items.Single().Title).IsEqualTo("Original");
        }
        finally
        {
            cancellation.Cancel();
            publish.TrySetResult(true);
        }
    }

    [Test]
    public async Task DetachedProducer_DoesNotBlockSave_AndDiscardsRacedCapture()
    {
        using var f = new Fixture();
        var storage = f.Storage(); await storage.EnableLiveGraphAsync();
        var entered = Gate(); var release = Gate();
        storage.Phase = async (phase, token) =>
        {
            if (phase == "producer-before-read") { entered.TrySetResult(true); await release.Task.WaitAsync(token); }
        };
        var producing = Task.Run(() => storage.WriteStartupCheckpointAsync());
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            var item = await storage.Load("task") ?? throw new InvalidOperationException();
            item.Title = "Saved while producer paused";
            await storage.Save(item).WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(producing.IsCompleted).IsFalse();
            await Assert.That((await storage.ReadGraphAsync()).TasksById["task"].Title).IsEqualTo(item.Title);
        }
        finally { release.TrySetResult(true); }
        await Assert.That(await producing.WaitAsync(TimeSpan.FromSeconds(5))).IsFalse();
        await Assert.That(Directory.Exists(f.Cache)).IsFalse();
    }

    [Test]
    public async Task Producer_CancelledAtCommit_NeverPublishesSnapshot()
    {
        using var f = new Fixture(); using var cancellation = new CancellationTokenSource();
        var storage = f.Storage();
        storage.Phase = (phase, _) => { if (phase == "producer-before-commit") cancellation.Cancel(); return Task.CompletedTask; };
        await Assert.That(async () => await storage.WriteStartupCheckpointAsync(cancellation.Token)).Throws<OperationCanceledException>();
        await Assert.That(Directory.Exists(f.Cache)).IsFalse();
    }

    [Test]
    public async Task PendingRecovery_IsPerformedBeforeHit_AndForcesNormalFallback()
    {
        using var f = new Fixture();
        await Assert.That(await f.Storage().WriteStartupCheckpointAsync()).IsTrue();
        var journals = Path.Combine(f.Tasks, ".unlimotion.transactions"); Directory.CreateDirectory(journals);
        File.WriteAllText(Path.Combine(journals, "committed.json"), JsonConvert.SerializeObject(new
        {
            Id = "committed", Committed = true,
            Entries = new[] { new { TaskId = "task", FilePath = f.TaskPath, BeforeExists = true,
                BeforeBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Json())), AfterExists = true,
                AfterBase64 = Convert.ToBase64String(Encoding.UTF8.GetBytes(Json().Replace("Original", "Recovered"))) } }
        }));
        var reader = f.Storage();
        await Assert.That(await reader.TryRestoreStartupCheckpointAsync()).IsFalse();
        await Assert.That(Directory.GetFiles(journals, "*.json")).IsEmpty();
        await reader.EnableLiveGraphAsync();
        await Assert.That((await reader.ReadGraphAsync()).TasksById["task"].Title).IsEqualTo("Recovered");
    }

    [Test]
    public async Task AuthoritativeRecoveryFailure_IsNotSwallowedAsCacheMiss()
    {
        using var f = new Fixture();
        await Assert.That(await f.Storage().WriteStartupCheckpointAsync()).IsTrue();
        var journals = Path.Combine(f.Tasks, ".unlimotion.transactions"); Directory.CreateDirectory(journals);
        File.WriteAllText(Path.Combine(journals, "bad.json"), "bad");
        await Assert.That(async () => await f.Storage().TryRestoreStartupCheckpointAsync()).Throws<InvalidDataException>();
        await Assert.That(File.Exists(Path.Combine(journals, "bad.json"))).IsTrue();
    }

    [Test]
    public async Task MissingCheckpoint_DoesNotAcquireOptionalLockOrReplayJournal()
    {
        using var f = new Fixture();
        var locked = Gate(); var release = Gate();
        var holder = f.Storage().WithDirectoryLockAsync(async () =>
        {
            locked.TrySetResult(true); await release.Task; return true;
        });
        await locked.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var journals = Path.Combine(f.Tasks, ".unlimotion.transactions"); Directory.CreateDirectory(journals);
        var journal = Path.Combine(journals, "bad.json"); File.WriteAllText(journal, "bad");
        try
        {
            var probe = new FileTaskStorage(new FileTaskStorageOptions { Path = f.Tasks, StartupCheckpointDirectory = f.Cache,
                DirectoryLockTimeout = TimeSpan.FromMilliseconds(50) });
            await Assert.That(await probe.TryRestoreStartupCheckpointAsync().WaitAsync(TimeSpan.FromSeconds(1))).IsFalse();
            await Assert.That(File.ReadAllText(journal)).IsEqualTo("bad");
        }
        finally { release.TrySetResult(true); await holder.WaitAsync(TimeSpan.FromSeconds(5)); }
    }

    [Test]
    public async Task Producer_RejectsA_B_AOrderedReaderCapture()
    {
        using var f = new Fixture(); File.WriteAllText(Path.Combine(f.Tasks, "second.json"), Json("second"));
        var storage = new ReorderedStorage(new FileTaskStorageOptions { Path = f.Tasks, StartupCheckpointDirectory = f.Cache });
        await Assert.That(await storage.WriteStartupCheckpointAsync()).IsFalse();
        await Assert.That(Directory.Exists(f.Cache)).IsFalse();
        await Assert.That(storage.Enumerations).IsEqualTo(2); // reject actual B before the final A can hide it
    }

    [Test]
    public async Task CheckpointInsideTasks_IsDisabled_AndWritesNothing()
    {
        using var f = new Fixture();
        var reader = new FileTaskStorage(new FileTaskStorageOptions { Path = f.Tasks, StartupCheckpointDirectory = Path.Combine(f.Tasks, "nested") });
        await Assert.That(await reader.WriteStartupCheckpointAsync()).IsFalse();
        await Assert.That(await reader.TryRestoreStartupCheckpointAsync()).IsFalse();
        await Assert.That(Directory.Exists(Path.Combine(f.Tasks, "nested"))).IsFalse();
    }

    private static TaskCompletionSource<bool> Gate() => new(TaskCreationOptions.RunContinuationsAsynchronously);

    [Test]
    public async Task OversizeSource_IsOptionalMissAndSkipBeforeLargeAllocation()
    {
        using var f = new Fixture();
        await Assert.That(await f.Storage().WriteStartupCheckpointAsync()).IsTrue();
        using (var stream = File.OpenWrite(f.TaskPath)) stream.SetLength(CacheCodec.MaxBytes + 1L);
        var reader = f.Storage(); var before = State(reader);
        await Assert.That(await reader.TryRestoreStartupCheckpointAsync()).IsFalse();
        await Assert.That(State(reader)).IsEqualTo(before);
        var snapshot = Directory.GetFiles(f.Cache, "*.checkpoint").Single();
        var previous = File.ReadAllBytes(snapshot);
        await Assert.That(await reader.WriteStartupCheckpointAsync()).IsFalse();
        await Assert.That(File.ReadAllBytes(snapshot).SequenceEqual(previous)).IsTrue();
    }

    [Test]
    public async Task CacheCopy_CountsActualGrowthInsteadOfReportedLength()
    {
        using var source = new MisreportedStream(new byte[201]);
        using var output = new MemoryStream();
        await Assert.That(() => CheckpointSource.CopyBounded(source, output, 100, CancellationToken.None)).Throws<CodecRejected>();
        await Assert.That(output.Length <= 100).IsTrue();
    }

    private sealed class MisreportedStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override long Length => 1;
    }

    [Test]
    public async Task DetachedPass_EnforcesUnionBudgetWhenSeveralFilesGrowAfterInitialCapture()
    {
        using var f = new Fixture();
        var other = Path.Combine(f.Tasks, "second.json"); File.WriteAllText(other, Json("second"));
        var storage = f.Storage(); var before = State(storage);
        storage.Phase = (phase, _) =>
        {
            if (phase == "producer-before-read")
            {
                Grow(f.TaskPath, Json("task")); Grow(other, Json("second"));
                if (new FileInfo(f.TaskPath).Length >= CacheCodec.MaxBytes || new FileInfo(other).Length >= CacheCodec.MaxBytes)
                    throw new InvalidOperationException("Each fixture must individually remain below the budget.");
            }
            return Task.CompletedTask;
        };
        await Assert.That(await storage.WriteStartupCheckpointAsync()).IsFalse();
        await Assert.That(storage.LastStartupCheckpointRejection).IsEqualTo("Detached source byte budget");
        await Assert.That(State(storage)).IsEqualTo(before);
        await Assert.That(Directory.Exists(f.Cache)).IsFalse();

        static void Grow(string path, string json)
        {
            using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            using var writer = new StreamWriter(stream, new UTF8Encoding(false));
            writer.Write(json[..^1]); writer.Write(",\"LargePad\":\"");
            var block = new string('x', 16 * 1024);
            for (var i = 0; i < 1024; i++) writer.Write(block);
            writer.Write("\"}");
        }
    }

    [Test]
    public async Task RuntimeInit_CreatesSnapshotInBackground_ThenRestartHitsAndPreservesFirstSave()
    {
        using var f = new Fixture();
        using (var first = new RuntimeStorage(f.Tasks, f.Cache))
        using (var unified = new UnifiedTaskStorage(new TaskTreeManager(first)))
        {
            await unified.Init();
            await first.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await Assert.That(first.StartupCheckpointWasRestored).IsFalse();
            await Assert.That(first.ProducerReads).IsEqualTo(1);
        }
        using var second = new RuntimeStorage(f.Tasks, f.Cache);
        using var restarted = new UnifiedTaskStorage(new TaskTreeManager(second));
        await restarted.Init();
        await Assert.That(second.StartupCheckpointWasRestored).IsTrue();
        await Assert.That(restarted.StatusModelMigrationWasApplied).IsFalse();
        await second.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(second.ProducerReads).IsEqualTo(0);
        await Assert.That(restarted.Tasks.Lookup("task").Value.Title).IsEqualTo("Original");
        var changed = await second.Load("task") ?? throw new InvalidOperationException(); changed.Title = "First action";
        await second.Save(changed).WaitAsync(TimeSpan.FromSeconds(5));
        await Assert.That(File.ReadAllText(f.TaskPath).Contains("First action", StringComparison.Ordinal)).IsTrue();
    }

    [Test]
    public async Task RuntimeDispose_CancelsBlockedProducer_AndPreventsLatePublication()
    {
        using var f = new Fixture();
        using var runtime = new RuntimeStorage(f.Tasks, f.Cache);
        using var unified = new UnifiedTaskStorage(new TaskTreeManager(runtime));
        var entered = Gate(); var release = Gate();
        runtime.Phase = async (phase, token) =>
        {
            if (phase == "producer-before-read") { entered.TrySetResult(true); await release.Task.WaitAsync(token); }
        };
        await unified.Init();
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
            unified.Dispose();
            await runtime.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await Assert.That(Directory.Exists(f.Cache)).IsFalse();
        }
        finally { release.TrySetResult(true); }
    }

    [Test]
    public async Task RuntimeExternalInvalidation_RefreshesNextProcessSnapshot()
    {
        using var f = new Fixture();
        using (var runtime = new RuntimeStorage(f.Tasks, f.Cache))
        using (var unified = new UnifiedTaskStorage(new TaskTreeManager(runtime)))
        {
            await unified.Init(); await runtime.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
            File.WriteAllText(f.TaskPath, File.ReadAllText(f.TaskPath).Replace("Original", "External"));
            runtime.Raw.Emit("alias.json");
            await runtime.RefreshPendingFileChangesAsync();
            await runtime.WaitForStartupCheckpointIdleAsync().WaitAsync(TimeSpan.FromSeconds(10));
        }
        using var next = new RuntimeStorage(f.Tasks, f.Cache);
        using var restarted = new UnifiedTaskStorage(new TaskTreeManager(next));
        await restarted.Init();
        await Assert.That(next.StartupCheckpointWasRestored).IsTrue();
        await Assert.That(restarted.Tasks.Lookup("task").Value.Title).IsEqualTo("External");
    }

    [Test]
    public async Task RuntimeInit_StablePublishedRevision_KeepsVmRelationsAndRejectsLateOlderUpdates()
    {
        using var f = new Fixture();
        var parent = JsonConvert.DeserializeObject<TaskItem>(Json())!;
        parent.ContainsTasks.Add("child");
        parent.BlockedByTasks.Add("blocker");
        var child = JsonConvert.DeserializeObject<TaskItem>(Json("child"))!;
        child.ParentTasks.Add(parent.Id);
        var blocker = JsonConvert.DeserializeObject<TaskItem>(Json("blocker"))!;
        blocker.BlocksTasks.Add(parent.Id);
        File.WriteAllText(f.TaskPath, JsonConvert.SerializeObject(parent));
        File.WriteAllText(Path.Combine(f.Tasks, "00-child.json"), JsonConvert.SerializeObject(child));
        File.WriteAllText(Path.Combine(f.Tasks, "blocker.json"), JsonConvert.SerializeObject(blocker));

        using var runtime = new RuntimeStorage(f.Tasks, f.Cache);
        using var unified = new UnifiedTaskStorage(new TaskTreeManager(runtime));
        TaskItemViewModel? published = null;
        var transitionRefreshes = 0;
        runtime.Raw.BeforeEnable = () =>
        {
            var task = unified.Tasks.Lookup(parent.Id).Value;
            published = task;
            ((INotifyPropertyChanged)task).PropertyChanged += (_, args) =>
            {
                if (args.PropertyName == nameof(TaskItemViewModel.AvailableStatusTransitionOptions))
                {
                    transitionRefreshes++;
                }
            };
        };

        await unified.Init();
        var parentView = unified.Tasks.Lookup(parent.Id).Value;
        var childView = unified.Tasks.Lookup(child.Id).Value;
        await Assert.That(parentView).IsSameReferenceAs(published);
        await Assert.That(parentView.ContainsTasks.Single()).IsSameReferenceAs(childView);
        await Assert.That(childView.ParentsTasks.Single()).IsSameReferenceAs(parentView);
        await Assert.That(transitionRefreshes).IsEqualTo(1);
        var startOption = childView.StatusOptions.Single(option => option.Status == DomainTaskStatus.InProgress);
        await Assert.That(startOption.IsEnabled).IsFalse();
        await Assert.That(startOption.ToolTip).IsEqualTo(L10n.Get("TaskStatusInheritedBlockersBlocked"));

        var revision = (await runtime.ReadGraphAsync()).Revision;
        await Assert.That(revision).IsGreaterThan(1);
        parent.Title = "Delayed old update";
        runtime.EmitStorageUpdate(parent, revision - 1, UpdateType.Saved);
        runtime.EmitStorageUpdate(parent, revision - 1, UpdateType.Removed);
        await Assert.That(unified.Tasks.Lookup(parent.Id).Value).IsSameReferenceAs(parentView);
        await Assert.That(parentView.Title).IsEqualTo("Original");
        await Assert.That(parentView.TryAcceptStorageRevision(revision - 1)).IsFalse();
    }

    [Test]
    public async Task RuntimeInit_ExternalEditBetweenProjectionAndReconcile_UpdatesPublishedVm()
    {
        using var f = new Fixture();
        using var runtime = new RuntimeStorage(f.Tasks, f.Cache);
        using var unified = new UnifiedTaskStorage(new TaskTreeManager(runtime));
        TaskItemViewModel? published = null;
        runtime.Raw.BeforeEnable = () =>
        {
            var task = unified.Tasks.Lookup("task").Value;
            published = task;
            var changed = JsonConvert.DeserializeObject<TaskItem>(Json())!;
            changed.Title = "Changed during publication";
            File.WriteAllText(f.TaskPath, JsonConvert.SerializeObject(changed));
            runtime.Raw.Emit("alias.json");
        };

        await unified.Init();
        var taskView = unified.Tasks.Lookup("task").Value;
        await Assert.That(taskView).IsSameReferenceAs(published);
        await Assert.That(taskView.Title).IsEqualTo("Changed during publication");
    }

    private sealed class RuntimeStorage : FileStorage
    {
        public RawWatcher Raw { get; }
        public int ProducerReads;
        public Func<string, CancellationToken, Task>? Phase;
        public RuntimeStorage(string path, string cache) : this(path, cache, new RawWatcher()) { }
        private RuntimeStorage(string path, string cache, RawWatcher raw) : base(path, raw, cache) => Raw = raw;
        public void EmitStorageUpdate(TaskItem task, long revision, UpdateType type) =>
            RaiseUpdating(new FileStorageUpdateEventArgs
            {
                Id = task.Id,
                Type = type,
                StorageRevision = revision,
                Snapshot = task
            });

        protected override Task OnCheckpointPhaseAsync(string phase, CancellationToken token)
        {
            if (phase == "producer-before-read") Interlocked.Increment(ref ProducerReads);
            return Phase?.Invoke(phase, token) ?? Task.CompletedTask;
        }
    }

    private sealed class RawWatcher : IDatabaseWatcher, IRawDatabaseWatcher
    {
        public event EventHandler<DbUpdatedEventArgs>? OnUpdated;
        public event EventHandler<DbUpdatedEventArgs>? OnRawUpdated;
        public event EventHandler? OnInvalidated;
        public void AddIgnoredTask(string taskId) { }
        public Action? BeforeEnable { get; set; }
        public void SetEnable(bool enabled, Action? beforeStateChange = null)
        {
            if (enabled)
            {
                BeforeEnable?.Invoke();
            }

            beforeStateChange?.Invoke();
        }
        public void ForceUpdateFile(string filename, UpdateType type) { }
        public void Emit(string name) => OnRawUpdated?.Invoke(this, new DbUpdatedEventArgs { Id = name, Type = UpdateType.Saved });
    }

    private sealed class ReorderedStorage(FileTaskStorageOptions options) : FileTaskStorage(options)
    {
        public int Enumerations;
        protected override IEnumerable<string> EnumerateTaskFiles()
        {
            var paths = base.EnumerateTaskFiles().ToArray();
            return ++Enumerations == 2 ? paths.Reverse() : paths;
        }
    }
}
