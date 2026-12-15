using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Unlimotion.Domain;
using Unlimotion.Storage.Checkpoints;
using Unlimotion.TaskTree;

namespace Unlimotion.Storage;

public partial class FileTaskStorage
{
    private long _checkpointMutationGeneration;
    private long _checkpointRecoveryGeneration;
    private readonly object _checkpointCommitSync = new();
    private bool _checkpointWritesStopped;
    private sealed class CheckpointReadBudget
    {
        public long Remaining = CacheCodec.MaxBytes;
    }
    internal string? LastStartupCheckpointRejection { get; private set; }
    // This token is private to the validated first-restore path; normal publication still clones.
    private sealed record OwnedCheckpointPublication(TaskGraphReadResult Graph,
        ConcurrentDictionary<string, TaskItem> Tasks, ConcurrentDictionary<string, string> Files,
        ConcurrentDictionary<string, string> ReloadFiles, Dictionary<string, byte[]> Hashes);
    public bool StartupCheckpointWasRestored { get; private set; }

    // Test/diagnostic rendezvous only; ordinary production storage has no observer.
    protected virtual Task OnCheckpointPhaseAsync(string phase, CancellationToken cancellationToken) => Task.CompletedTask;

    internal bool StartupCheckpointEnabled => GetCheckpointPath() != null;

    protected void StopStartupCheckpointWrites()
    {
        lock (_checkpointCommitSync) _checkpointWritesStopped = true;
    }

    internal string? GetViewCacheSource()
    {
        try
        {
            return !Directory.Exists(Path) || HasPendingCheckpointJournal() ? null : GetCheckpointPath();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    private string? GetCheckpointPath()
    {
        if (!_options.UseDirectoryLock || string.IsNullOrWhiteSpace(_options.StartupCheckpointDirectory)) return null;
        try
        {
            var cache = System.IO.Path.GetFullPath(_options.StartupCheckpointDirectory);
            if (FilePathComparer.Equals(cache, Path) || cache.StartsWith(Path.TrimEnd(System.IO.Path.DirectorySeparatorChar) +
                    System.IO.Path.DirectorySeparatorChar, FilePathComparison)) return null;
            var key = OperatingSystem.IsWindows() ? Path.ToUpperInvariant() : Path;
            return System.IO.Path.Combine(cache, Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key))) + ".checkpoint");
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException) { return null; }
    }

    // A provisional graph is detached from the live store. Its revision cannot
    // authorize an edit and it does not assert that the source files still match.
    internal TaskGraphReadResult? ReadProvisionalStartupCheckpoint(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var checkpoint = GetCheckpointPath();
        if (checkpoint == null)
            return null;

        var recovery = Interlocked.Read(ref _checkpointRecoveryGeneration);
        try
        {
            if (HasPendingCheckpointJournal())
                return null;

            var (manifest, payload) = ReadCheckpointForThisSource(checkpoint);
            var decoded = CacheCodec.Decode(payload);
            var paths = ValidateCheckpointMap(decoded, manifest.FilesById, manifest.Source.TypedNames);
            var graph = CheckpointOwnedGraph.BuildOwnedGraph(decoded, paths);
            CacheCodec.Check(CheckpointModel.SameDates(CheckpointModel.LocalDates(decoded), manifest.LocalDates),
                "Public date semantics changed");

            cancellationToken.ThrowIfCancellationRequested();
            return recovery == Interlocked.Read(ref _checkpointRecoveryGeneration) && !HasPendingCheckpointJournal()
                ? graph
                : null;
        }
        catch (Exception error) when (IsOptionalCheckpointError(error))
        {
            Debug.WriteLine($"Provisional startup checkpoint unavailable: {error.Message}");
            return null;
        }
    }

    private (CheckpointManifest Manifest, byte[] Payload) ReadCheckpointForThisSource(string checkpoint)
    {
        var (manifest, payload) = CheckpointContainer.Read(checkpoint);
        RequireManifest(manifest);
        CacheCodec.Check(manifest.SourcePath == Path && manifest.PreserveUnknownJson == _options.PreserveUnknownJson &&
            manifest.Context == CheckpointModel.Context(GetType()), "Checkpoint source/context");
        return (manifest, payload);
    }

    internal async Task<bool> TryRestoreStartupCheckpointAsync(CancellationToken cancellationToken = default,
        int? maxHashConcurrency = null)
    {
        StartupCheckpointWasRestored = false;
        var checkpoint = GetCheckpointPath();
        if (checkpoint == null || !File.Exists(checkpoint)) return false;
        var recovery = Interlocked.Read(ref _checkpointRecoveryGeneration);
        // Recovery exceptions are authoritative and deliberately outside the optional-cache catch.
        return await WithDirectoryLockCoreAsync(async () =>
        {
            if (recovery != Interlocked.Read(ref _checkpointRecoveryGeneration)) return false;
            lock (_liveGraphSync) if (_liveGraph != null) return false;
            var generation = CaptureLiveGraphInvalidationGeneration();
            var mutation = Interlocked.Read(ref _checkpointMutationGeneration);
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var (manifest, payload) = ReadCheckpointForThisSource(checkpoint);
                CacheCodec.Check(!HasPendingCheckpointJournal(), "Pending journal");
                var workers = maxHashConcurrency ?? (OperatingSystem.IsAndroid() ? Math.Min(Environment.ProcessorCount, 3) : 1);
                var source = CheckpointSource.Capture(this, EnumerateTaskFiles(), false, cancellationToken, workers);
                CacheCodec.Check(source.Matches(manifest.Source), "Source bytes/inventory changed");
                var decoded = CacheCodec.Decode(payload);
                var paths = ValidateCheckpointMap(decoded, manifest.FilesById, source.TypedNames);
                var owned = CheckpointOwnedGraph.BuildOwnedGraph(decoded, paths);
                CacheCodec.Check(CheckpointModel.SameDates(CheckpointModel.LocalDates(decoded), manifest.LocalDates), "Public date semantics changed");
                await OnCheckpointPhaseAsync("restore-after-decode", cancellationToken);

                // Stage everything before touching storage. The fresh owning graph may be indexed, never shared with the producer.
                var tasks = new ConcurrentDictionary<string, TaskItem>(owned.TasksById, StringComparer.Ordinal);
                var files = new ConcurrentDictionary<string, string>(paths, StringComparer.Ordinal);
                var reload = new ConcurrentDictionary<string, string>(paths, StringComparer.Ordinal);
                // Runtime graph hashes follow the ordinary typed reader, not the wider status inventory.
                var hashes = source.TypedNames.ToDictionary(n => System.IO.Path.Combine(Path, n),
                    n => Convert.FromHexString(source.Hashes[n]), FilePathComparer);
                var publication = new OwnedCheckpointPublication(owned, tasks, files, reload, hashes);
                RequireCheckpointInventories(source);
                CacheCodec.Check(!HasPendingCheckpointJournal(), "Journal appeared");
                await OnCheckpointPhaseAsync("restore-before-commit", cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                lock (_liveGraphSync)
                {
                    if (_liveGraph != null || generation != _liveGraphInvalidationGeneration ||
                        mutation != Interlocked.Read(ref _checkpointMutationGeneration) ||
                        recovery != Interlocked.Read(ref _checkpointRecoveryGeneration)) return false;
                    // Construct the record/index before assigning any runtime field.
                    var revision = _liveGraphRevision + 1;
                    var published = publication.Graph with { Revision = revision };
                    _tasks = publication.Tasks; _taskFilePaths = publication.Files; _reloadTaskFilePaths = publication.ReloadFiles;
                    _liveGraphSourceHashes = publication.Hashes; Interlocked.Exchange(ref _liveGraphRevision, revision);
                    _liveGraph = published; _liveGraphNeedsReload = false; _liveGraphRequiresFullReload = false;
                    StartupCheckpointWasRestored = true;
                }
                return true;
            }
            catch (Exception e) when (IsOptionalCheckpointError(e))
            {
                LastStartupCheckpointRejection = e.Message;
                Debug.WriteLine($"Startup checkpoint miss: {e.Message}");
                return false;
            }
        }, cancellationToken, recoverPendingTransactions: true, requireDirectoryLock: false);
    }

    internal async Task<bool> WriteStartupCheckpointAsync(CancellationToken cancellationToken = default)
    {
        var checkpoint = GetCheckpointPath();
        if (checkpoint == null) return false;
        var generation = CaptureLiveGraphInvalidationGeneration();
        var mutation = Interlocked.Read(ref _checkpointMutationGeneration);
        var recovery = Interlocked.Read(ref _checkpointRecoveryGeneration);
        string? temporary = null;
        try
        {
            var context = CheckpointModel.Context(GetType());
            CacheCodec.Check(!HasPendingCheckpointJournal(), "Pending journal");
            var source = CheckpointSource.Capture(this, EnumerateTaskFiles(), true, cancellationToken);
            await OnCheckpointPhaseAsync("producer-before-read", cancellationToken);
            // Deliberately no directory/write lock and no runtime map side effects.
            var read = await ReadDirectoryCoreAsync(populateRuntimeCaches: false, cancellationToken);
            CacheCodec.Check(read.LoadErrors.Count == 0 && read.DuplicateIdIssues.Count == 0, "Ineligible task graph");
            CacheCodec.Check(read.Tasks.Select(task => System.IO.Path.GetFileName(read.FilesByTaskId[task.Id]))
                .SequenceEqual(source.TypedNames, StringComparer.Ordinal), "Reader order differs from captured typed inventory");
            CacheCodec.Check(read.SourceHashesByFile.Count == source.TypedNames.Length && read.SourceHashesByFile.All(p =>
                source.Hashes.GetValueOrDefault(System.IO.Path.GetFileName(p.Key)) == Convert.ToHexString(p.Value)), "Reader/source snapshot mismatch");
            var models = read.Tasks.Select(TaskItemSnapshot.Clone).ToArray();
            var payload = CacheCodec.Encode(models);
            var decoded = CacheCodec.Decode(payload);
            var basenames = read.FilesByTaskId.ToDictionary(p => p.Key, p => System.IO.Path.GetFileName(p.Value), StringComparer.Ordinal);
            var owned = CheckpointOwnedGraph.BuildOwnedGraph(decoded, ValidateCheckpointMap(decoded, basenames, source.TypedNames));
            var oracle = CheckpointModel.Fingerprint(models);
            CacheCodec.Check(oracle == CheckpointModel.Fingerprint(owned.Tasks.ToArray()), "Producer typed roundtrip mismatch");
            var dates = CheckpointModel.LocalDates(models);
            CacheCodec.Check(CheckpointModel.SameDates(dates, CheckpointModel.LocalDates(decoded)), "Producer public date mismatch");
            var finalSource = CheckpointSource.Capture(this, EnumerateTaskFiles(), false, cancellationToken);
            CacheCodec.Check(source.Matches(finalSource), "Source changed during producer");
            var manifest = new CheckpointManifest(1, 1, 1, Path, _options.PreserveUnknownJson, context,
                source, basenames, oracle, dates, Convert.ToHexString(SHA256.HashData(payload)));
            var bytes = CheckpointContainer.Encode(manifest, payload);
            await OnCheckpointPhaseAsync("producer-before-commit", cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            CacheCodec.Check(generation == CaptureLiveGraphInvalidationGeneration() &&
                mutation == Interlocked.Read(ref _checkpointMutationGeneration) && recovery == Interlocked.Read(ref _checkpointRecoveryGeneration) &&
                !HasPendingCheckpointJournal(), "Producer invalidated");
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(checkpoint)!);
            temporary = checkpoint + "." + Guid.NewGuid().ToString("N") + ".tmp";
            await File.WriteAllBytesAsync(temporary, bytes, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            lock (_checkpointCommitSync)
            {
                cancellationToken.ThrowIfCancellationRequested();
                CacheCodec.Check(!_checkpointWritesStopped, "Checkpoint owner disposed");
                File.Move(temporary, checkpoint, overwrite: true); temporary = null;
            }
            return true;
        }
        catch (Exception e) when (IsOptionalCheckpointError(e))
        {
            LastStartupCheckpointRejection = e.Message;
            Debug.WriteLine($"Startup checkpoint producer skipped: {e.Message}");
            return false;
        }
        finally
        {
            if (temporary != null) { try { File.Delete(temporary); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
        }
    }

    private Dictionary<string, string> ValidateCheckpointMap(TaskItem[] tasks, Dictionary<string, string> basenames, string[] typedNames)
    {
        CacheCodec.Check(tasks.Length == basenames.Count && tasks.Length == typedNames.Length, "Map/task count");
        var names = typedNames.ToHashSet(FilePathComparer);
        CacheCodec.Check(names.Count == typedNames.Length, "Duplicate typed path");
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var task in tasks)
        {
            CacheCodec.Check(task != null && TryValidateTaskId(task.Id, out _), "Invalid cached task Id");
            CacheCodec.Check(basenames.TryGetValue(task!.Id, out var name) && name != null &&
                TryValidateTaskId(name, out _) && IsTaskFile(name) && names.Remove(name), "Invalid/duplicate source map path");
            paths.Add(task.Id, System.IO.Path.Combine(Path, name!));
        }
        CacheCodec.Check(names.Count == 0, "Unmapped typed source");
        return paths;
    }

    private void RequireCheckpointInventories(CheckpointSource source)
    {
        CacheCodec.Check(EnumerateTaskFiles().Select(System.IO.Path.GetFileName).SequenceEqual(source.TypedNames, StringComparer.Ordinal), "Typed order changed");
        CacheCodec.Check(TaskStatusFileContract.EnumerateTaskFilePaths(Path).Select(System.IO.Path.GetFileName).Order(StringComparer.Ordinal)
            .SequenceEqual(source.StatusNames.Order(StringComparer.Ordinal), StringComparer.Ordinal), "Status inventory changed");
    }

    private bool HasPendingCheckpointJournal() => Directory.Exists(TransactionDirectoryPath) &&
        Directory.EnumerateFiles(TransactionDirectoryPath, "*.json", SearchOption.TopDirectoryOnly).Any();

    private static void RequireManifest(CheckpointManifest m)
    {
        CacheCodec.Check(m.SourcePath != null && m.Context != null && m.FilesById != null && m.ModelOracle != null &&
            m.LocalDates != null && m.LocalDates.All(r => r is { Length: 4 }) && m.Source != null &&
            m.Source.StatusNames != null && m.Source.TypedNames != null && m.Source.Hashes != null &&
            m.Source.StatusNames.All(n => n != null) && m.Source.TypedNames.All(n => n != null), "Incomplete manifest");
    }

    internal static bool IsOptionalCheckpointError(Exception e) => e is CodecRejected or IOException or UnauthorizedAccessException or
        Newtonsoft.Json.JsonException or System.Text.Json.JsonException or ArgumentException or FormatException or OverflowException or NotSupportedException or InvalidOperationException;
}
