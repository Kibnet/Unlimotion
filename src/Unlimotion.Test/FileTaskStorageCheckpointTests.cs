using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Unlimotion.Domain;
using Unlimotion.Storage;
using Unlimotion.Storage.Checkpoints;
using Unlimotion.TaskTree;
using DomainTaskStatus = Unlimotion.Domain.TaskStatus;

namespace Unlimotion.Test;

[NotInParallel]
public sealed class FileTaskStorageCheckpointTests
{
    [Test]
    public async Task CurrentPersistedDomainSchema_IsAudited() =>
        await Assert.That(CheckpointModel.Context(typeof(TestStorage))).IsNotEmpty();

    [Test]
    public async Task PersistedReaderCheckpoint_RestoresAliasAndAllRuntimeMaps_ThenSaveReloadRemoveWork()
    {
        using var f = new Fixture();
        var producer = f.Storage();
        var before = State(producer);
        await Assert.That(await producer.WriteStartupCheckpointAsync()).IsTrue();
        await Assert.That(State(producer)).IsEqualTo(before); // detached producer is pure
        var storage = f.Storage();
        await Assert.That(await storage.TryRestoreStartupCheckpointAsync()).IsTrue();
        var graph = await storage.ReadGraphAsync();
        await Assert.That(graph.FilesByTaskId["task"]).IsEqualTo(f.TaskPath);
        await Assert.That((await storage.Load("task"))!.Title).IsEqualTo("Original");
        foreach (var field in new[] { "_tasks", "_taskFilePaths", "_reloadTaskFilePaths" })
            await Assert.That(((IDictionary)Get(storage, field)).Contains("task")).IsTrue();
        var edited = await storage.Load("task") ?? throw new InvalidOperationException();
        edited.Title = "Edited";
        await storage.Save(edited);
        await Assert.That(JObject.Parse(File.ReadAllText(f.TaskPath))["Title"]!.Value<string>()).IsEqualTo("Edited");
        await Assert.That(File.Exists(Path.Combine(f.Tasks, "task"))).IsFalse();
        var raw = JObject.Parse(File.ReadAllText(f.TaskPath)); raw["Title"] = "External";
        File.WriteAllText(f.TaskPath, raw.ToString());
        await storage.ReloadTaskAsync("task");
        await Assert.That((await storage.ReadGraphAsync()).TasksById["task"].Title).IsEqualTo("External");
        await storage.Remove("task");
        await Assert.That(File.Exists(f.TaskPath)).IsFalse();
    }

    [Test]
    public async Task ProvisionalCheckpoint_IsDetachedAndCanDisplayLastSavedTitleWhileSourceDiffers()
    {
        using var fixture = new Fixture();
        await Assert.That(await fixture.Storage().WriteStartupCheckpointAsync()).IsTrue();
        var source = JObject.Parse(File.ReadAllText(fixture.TaskPath));
        source["Title"] = "Updated on disk";
        File.WriteAllText(fixture.TaskPath, source.ToString());

        var reader = fixture.Storage();
        var before = State(reader);
        reader.OnInventory = () => throw new InvalidOperationException("The provisional reader must not scan the source.");
        var provisional = reader.ReadProvisionalStartupCheckpoint() ?? throw new InvalidOperationException("Missing provisional graph");
        await Assert.That(provisional.Revision).IsEqualTo(0L);
        await Assert.That(provisional.TasksById["task"].Title).IsEqualTo("Original");
        await Assert.That(provisional.FilesByTaskId["task"]).IsEqualTo(fixture.TaskPath);
        provisional.TasksById["task"].Title = "Local preview copy";

        var another = reader.ReadProvisionalStartupCheckpoint();
        await Assert.That(another!.TasksById["task"].Title).IsEqualTo("Original");
        reader.OnInventory = null;
        await Assert.That(await reader.TryRestoreStartupCheckpointAsync()).IsFalse();
        await Assert.That(reader.StartupCheckpointWasRestored).IsFalse();
        await Assert.That(State(reader)).IsEqualTo(before);
        await Assert.That((await reader.ReadGraphAsync()).TasksById["task"].Title).IsEqualTo("Updated on disk");
    }

    [Test]
    [Arguments("missing")]
    [Arguments("checksum")]
    [Arguments("source")]
    [Arguments("map")]
    [Arguments("journal")]
    public async Task ProvisionalCheckpoint_RejectsUnsafeInputWithoutInstallingAGraph(string reason)
    {
        using var fixture = new Fixture();
        var reader = fixture.Storage();
        if (reason != "missing")
        {
            await Assert.That(await fixture.Storage().WriteStartupCheckpointAsync()).IsTrue();
            var file = Directory.GetFiles(fixture.Cache, "*.checkpoint").Single();
            if (reason == "checksum")
            {
                var bytes = File.ReadAllBytes(file);
                bytes[^1] ^= 0x40;
                File.WriteAllBytes(file, bytes);
            }
            else if (reason is "source" or "map")
            {
                var (manifest, payload) = CheckpointContainer.Read(file);
                if (reason == "source")
                {
                    manifest = manifest with { SourcePath = fixture.Cache };
                }
                else
                {
                    manifest.FilesById["task"] = "..";
                    manifest.Source.TypedNames[0] = "..";
                }
                File.WriteAllBytes(file, CheckpointContainer.Encode(manifest, payload));
            }
            else
            {
                var journal = Path.Combine(fixture.Tasks, ".unlimotion.transactions");
                Directory.CreateDirectory(journal);
                File.WriteAllText(Path.Combine(journal, "pending.json"), "{}");
            }
        }

        var before = State(reader);
        await Assert.That(reader.ReadProvisionalStartupCheckpoint()).IsNull();
        await Assert.That(reader.StartupCheckpointWasRestored).IsFalse();
        await Assert.That(State(reader)).IsEqualTo(before);
    }

    [Test]
    public async Task ProvisionalCheckpoint_ObservesCancellationBeforeReading()
    {
        using var fixture = new Fixture();
        var reader = fixture.Storage();
        var before = State(reader);
        var token = new CancellationToken(canceled: true);
        await Assert.That(() => reader.ReadProvisionalStartupCheckpoint(token))
            .Throws<OperationCanceledException>();
        await Assert.That(State(reader)).IsEqualTo(before);
    }

    [Test]
    [Arguments("restore-after-decode")]
    [Arguments("restore-before-commit")]
    public async Task RestoreFault_LeavesEveryRuntimeFieldUnchanged(string phase)
    {
        using var f = new Fixture();
        await Assert.That(await f.Storage().WriteStartupCheckpointAsync()).IsTrue();
        var storage = f.Storage();
        // A preexisting read cache is legal while the first live graph remains unpublished.
        await storage.ReadDirectoryAsync();
        var before = State(storage);
        storage.Phase = (p, _) => p == phase ? Task.FromException(new IOException("injected")) : Task.CompletedTask;
        await Assert.That(await storage.TryRestoreStartupCheckpointAsync()).IsFalse();
        await Assert.That(State(storage)).IsEqualTo(before);
    }

    [Test]
    public async Task GenerationRace_RejectsWholeStagingWithoutPartialHydration()
    {
        using var f = new Fixture();
        await Assert.That(await f.Storage().WriteStartupCheckpointAsync()).IsTrue();
        var storage = f.Storage(); string? invalidatedState = null;
        storage.Phase = (p, _) =>
        {
            if (p == "restore-before-commit") { storage.InvalidateLiveGraph(); invalidatedState = State(storage); }
            return Task.CompletedTask;
        };
        await Assert.That(await storage.TryRestoreStartupCheckpointAsync()).IsFalse();
        await Assert.That(State(storage)).IsEqualTo(invalidatedState);
    }

    [Test]
    [Arguments("same-size-mtime")]
    [Arguments("rename")]
    [Arguments("add")]
    [Arguments("delete")]
    [Arguments("hidden-status")]
    [Arguments("empty")]
    [Arguments("corrupt-cache")]
    [Arguments("different-context")]
    public async Task StaleOrCorruptSnapshot_IsMissWithoutRuntimeMutation(string change)
    {
        using var f = new Fixture();
        await Assert.That(await f.Storage().WriteStartupCheckpointAsync()).IsTrue();
        switch (change)
        {
            case "same-size-mtime":
                var stamp = File.GetLastWriteTimeUtc(f.TaskPath);
                File.WriteAllText(f.TaskPath, File.ReadAllText(f.TaskPath).Replace("Original", "Modified"));
                File.SetLastWriteTimeUtc(f.TaskPath, stamp); break;
            case "rename": File.Move(f.TaskPath, Path.Combine(f.Tasks, "other.json")); break;
            case "add": File.WriteAllText(Path.Combine(f.Tasks, "another"), Json("another")); break;
            case "delete": File.Delete(f.TaskPath); break;
            case "hidden-status": File.WriteAllText(Path.Combine(f.Tasks, ".hidden.json"), "{}"); break;
            case "empty": File.WriteAllText(f.TaskPath, ""); break;
            case "corrupt-cache":
                var cache = Directory.GetFiles(f.Cache, "*.checkpoint").Single();
                var bytes = File.ReadAllBytes(cache); bytes[^35] ^= 0x40; File.WriteAllBytes(cache, bytes); break;
            case "different-context":
                var file = Directory.GetFiles(f.Cache, "*.checkpoint").Single();
                var (manifest, payload) = CheckpointContainer.Read(file);
                File.WriteAllBytes(file, CheckpointContainer.Encode(manifest with { Context = "different" }, payload)); break;
        }
        var reader = f.Storage(); var before = State(reader);
        await Assert.That(await reader.TryRestoreStartupCheckpointAsync()).IsFalse();
        await Assert.That(State(reader)).IsEqualTo(before);
    }

    [Test]
    [Arguments("created")]
    [Arguments("criterion-id")]
    [Arguments("duplicate-case")]
    [Arguments("duplicate-exact")]
    [Arguments("legacy")]
    [Arguments("duplicate-task")]
    public async Task IneligibleSources_NeverCreateCheckpoint(string reason)
    {
        using var f = new Fixture();
        var root = JObject.Parse(File.ReadAllText(f.TaskPath));
        if (reason == "created") root.Remove("CreatedDateTime");
        if (reason == "criterion-id") root["CompletionCriteria"] = new JArray(new JObject { ["Text"] = "No id" });
        if (reason == "duplicate-case") root["createdDateTime"] = root["CreatedDateTime"]!.DeepClone();
        if (reason == "legacy") { root.Remove("Status"); root["IsCompleted"] = false; }
        File.WriteAllText(f.TaskPath, root.ToString());
        if (reason == "duplicate-exact") File.WriteAllText(f.TaskPath, root.ToString().Replace("{", "{\"Title\":\"Duplicate\",", StringComparison.Ordinal));
        if (reason == "duplicate-task") File.WriteAllText(Path.Combine(f.Tasks, "duplicate.json"), root.ToString());
        await Assert.That(await f.Storage().WriteStartupCheckpointAsync()).IsFalse();
        await Assert.That(Directory.Exists(f.Cache)).IsFalse();
    }

    [Test]
    public async Task AuditedDefaults_AllowSerializerCaseAndDeterministicAbsentLists()
    {
        using var f = new Fixture();
        var raw = JObject.Parse(File.ReadAllText(f.TaskPath));
        raw["createdDateTime"] = raw["CreatedDateTime"]!.DeepClone(); raw.Remove("CreatedDateTime");
        raw.Remove("CompletionCriteria"); raw["ContainsTasks"] = null;
        File.WriteAllText(f.TaskPath, raw.ToString());
        await Assert.That(await f.Storage().WriteStartupCheckpointAsync()).IsTrue();
        var storage = f.Storage();
        await Assert.That(await storage.TryRestoreStartupCheckpointAsync()).IsTrue();
        await Assert.That((await storage.Load("task"))!.CreatedDateTime).IsEqualTo(new DateTimeOffset(2020, 2, 3, 4, 5, 6, TimeSpan.Zero));
        await Assert.That((await storage.Load("task"))!.ContainsTasks).IsEmpty();
    }

    [Test]
    public async Task ParallelSourceCapture_PreservesBothInventoriesAndRejectsUnreadableFile()
    {
        using var fixture = new Fixture();
        var typedFiles = AddParallelFixtureTasks(fixture);
        var statusOnly = Path.Combine(fixture.Tasks, ".status-only.json");
        File.WriteAllText(statusOnly, Json("status-only"));
        var storage = fixture.Storage();

        foreach (var (index, length) in new[] { (0, 0), (1, 8191), (2, 8192), (3, 8193), (4, 16389) })
        {
            var bytes = new byte[length];
            new Random(length).NextBytes(bytes);
            File.WriteAllBytes(typedFiles[index], bytes);
        }
        var sequential = CheckpointSource.Capture(storage, typedFiles, false, CancellationToken.None);
        var parallel = CheckpointSource.Capture(storage, typedFiles, false, CancellationToken.None, 3);

        await Assert.That(parallel.Matches(sequential)).IsTrue();
        await Assert.That(parallel.TypedNames).IsEquivalentTo(typedFiles.Select(Path.GetFileName));
        await Assert.That(parallel.StatusNames).Contains(Path.GetFileName(statusOnly));
        await Assert.That(parallel.Hashes.Keys).Contains(Path.GetFileName(statusOnly));
        await Assert.That(parallel.Hashes.Keys.SequenceEqual(sequential.Hashes.Keys)).IsTrue();
        File.Delete(typedFiles[0]);
        await Assert.That(() => CheckpointSource.Capture(storage, typedFiles, false, CancellationToken.None, 3))
            .Throws<FileNotFoundException>();
    }

    [Test]
    public async Task ParallelSourceCapture_HonorsSharedByteBudgetAndCancellation()
    {
        using var fixture = new Fixture();
        var typedFiles = AddParallelFixtureTasks(fixture);
        foreach (var path in typedFiles.Take(2))
        {
            using var stream = File.OpenWrite(path);
            stream.SetLength(CacheCodec.MaxBytes / 2);
        }

        var storage = fixture.Storage();
        await Assert.That(() => CheckpointSource.Capture(storage, typedFiles, false, CancellationToken.None, 3))
            .Throws<CodecRejected>();

        using var cancel = new CancellationTokenSource();
        cancel.Cancel();
        await Assert.That(() => CheckpointSource.Capture(storage, typedFiles, false, cancel.Token, 3))
            .Throws<OperationCanceledException>();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ParallelCheckpointRestore_RejectsSourceChangesWithoutPublishing(bool changeDuringRestore)
    {
        using var fixture = new Fixture();
        AddParallelFixtureTasks(fixture);
        await Assert.That(await fixture.Storage().WriteStartupCheckpointAsync()).IsTrue();
        var storage = fixture.Storage();
        var before = State(storage);
        if (changeDuringRestore)
        {
            storage.Phase = (phase, _) =>
            {
                if (phase == "restore-before-commit")
                {
                    EditWithSameSizeAndTimestamp(fixture.TaskPath);
                    storage.InvalidateLiveGraph();
                    before = State(storage);
                }
                return Task.CompletedTask;
            };
        }
        else
        {
            EditWithSameSizeAndTimestamp(fixture.TaskPath);
        }

        await Assert.That(await storage.TryRestoreStartupCheckpointAsync(maxHashConcurrency: 3)).IsFalse();
        await Assert.That(State(storage)).IsEqualTo(before);
        await Assert.That((await storage.ReadGraphAsync()).TasksById["task"].Title).IsEqualTo("Modified");
    }

    private static void EditWithSameSizeAndTimestamp(string path)
    {
        var stamp = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, File.ReadAllText(path).Replace("Original", "Modified", StringComparison.Ordinal));
        File.SetLastWriteTimeUtc(path, stamp);
    }

    private static string[] AddParallelFixtureTasks(Fixture fixture)
    {
        return Enumerable.Range(0, 130).Reverse().Select(index =>
        {
            var id = $"parallel-{index:D3}";
            var path = Path.Combine(fixture.Tasks, id + ".json");
            File.WriteAllText(path, Json(id));
            return path;
        }).ToArray();
    }

    internal static object? Get(FileTaskStorage storage, string field) => typeof(FileTaskStorage)
        .GetField(field, BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(storage);

    internal static string State(FileTaskStorage storage) => CheckpointModel.Fingerprint(new object?[]
    {
        Get(storage,"_tasks"),Get(storage,"_taskFilePaths"),Get(storage,"_reloadTaskFilePaths"),
        Get(storage,"_liveGraphSourceHashes"),Get(storage,"_liveGraphRevision"),
        Get(storage,"_liveGraphNeedsReload"),Get(storage,"_liveGraphRequiresFullReload"),
        Get(storage,"_liveGraph") is TaskGraphReadResult graph ? new object[]
        {
            graph.Tasks.ToArray(), graph.FilesByTaskId, graph.Revision,
            JsonConvert.SerializeObject(graph.LoadErrors), JsonConvert.SerializeObject(graph.DuplicateIdIssues)
        } : null
    });

    internal static string Json(string id = "task") => JsonConvert.SerializeObject(new TaskItem
    {
        Id = id, Title = "Original", CreatedDateTime = new DateTimeOffset(2020, 2, 3, 4, 5, 6, TimeSpan.Zero),
        Status = DomainTaskStatus.Prepared,
        StatusHistory = [new() { Status = DomainTaskStatus.Prepared, ChangedAt = new DateTimeOffset(2020, 2, 3, 4, 5, 6, TimeSpan.Zero) }],
        ExtensionData = new Dictionary<string, JToken> { ["Unknown"] = new JArray("kept", 42, true) }
    });

    internal sealed class TestStorage(FileTaskStorageOptions options) : FileTaskStorage(options)
    {
        public Func<string, CancellationToken, Task>? Phase;
        public Action? OnInventory;

        protected override IEnumerable<string> EnumerateTaskFiles()
        {
            OnInventory?.Invoke();
            return base.EnumerateTaskFiles();
        }

        protected override Task OnCheckpointPhaseAsync(string phase, CancellationToken cancellationToken) =>
            Phase?.Invoke(phase, cancellationToken) ?? Task.CompletedTask;
    }

    internal sealed class Fixture : IDisposable
    {
        private readonly string root = Path.Combine(Path.GetTempPath(), "unlimotion-checkpoint-" + Guid.NewGuid().ToString("N"));
        public string Tasks => Path.Combine(root, "Tasks");
        public string Cache => Path.Combine(root, "Cache");
        public string TaskPath => Path.Combine(Tasks, "alias.json");
        public Fixture() { Directory.CreateDirectory(Tasks); File.WriteAllText(TaskPath, Json()); }
        public TestStorage Storage() => new(new FileTaskStorageOptions { Path = Tasks, StartupCheckpointDirectory = Cache });
        public void Dispose() { if (Directory.Exists(root)) Directory.Delete(root, recursive: true); }
    }
}
