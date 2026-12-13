using System.Buffers;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace Unlimotion.Storage.Checkpoints;

internal sealed record CheckpointSource(string[] StatusNames, string[] TypedNames, Dictionary<string, string> Hashes)
{
    private const int MinimumParallelFileCount = 128;

    public static CheckpointSource Capture(FileTaskStorage storage, IEnumerable<string> typedFiles,
        bool requireEligibility, CancellationToken cancellationToken, int maxHashConcurrency = 1)
    {
        var status = TaskStatusFileContract.EnumerateTaskFilePaths(storage.Path).ToArray();
        var typed = typedFiles.ToArray();
        var paths = status.Union(typed, FileTaskStorage.FilePathComparer).ToArray();
        var hashes = !requireEligibility && maxHashConcurrency > 1 && paths.Length >= MinimumParallelFileCount
            ? CaptureParallelHashes(paths, maxHashConcurrency, cancellationToken)
            : CaptureSequentialHashes(paths, typed, requireEligibility, cancellationToken);
        return new(status.Select(System.IO.Path.GetFileName).ToArray()!,
            typed.Select(System.IO.Path.GetFileName).ToArray()!, hashes);
    }

    private static Dictionary<string, string> CaptureSequentialHashes(string[] paths,
        string[] typed, bool requireEligibility, CancellationToken cancellationToken)
    {
        var hashes = new Dictionary<string, string>(paths.Length, FileTaskStorage.FilePathComparer);
        var typedSet = typed.ToHashSet(FileTaskStorage.FilePathComparer);
        long totalBytes = 0;
        var hashBuffer = requireEligibility ? null : new byte[8192];
        foreach (var path in paths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            CacheCodec.Check(stream.Length <= CacheCodec.MaxBytes - totalBytes, "Source byte budget");
            byte[] hash;
            if (requireEligibility)
            {
                using var buffer = new MemoryStream();
                CopyBounded(stream, buffer, CacheCodec.MaxBytes - totalBytes, cancellationToken);
                var bytes = buffer.ToArray();
                totalBytes += bytes.Length;
                CacheCodec.Check(TaskStatusFileContract.HasModernTaskStatusJson(bytes), "Nonmodern status source");
                if (typedSet.Contains(path)) RequireDeterministicDefaults(bytes);
                hash = SHA256.HashData(bytes);
            }
            else
            {
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                var buffer = hashBuffer!; int count;
                while ((count = stream.Read(buffer)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    totalBytes += count;
                    CacheCodec.Check(totalBytes <= CacheCodec.MaxBytes, "Source grew beyond byte budget");
                    sha.AppendData(buffer, 0, count);
                }
                hash = sha.GetHashAndReset();
            }
            hashes.Add(System.IO.Path.GetFileName(path), Convert.ToHexString(hash));
        }
        return hashes;
    }

    private static Dictionary<string, string> CaptureParallelHashes(
        string[] paths, int maxHashConcurrency, CancellationToken cancellationToken)
    {
        long totalBytes = 0;
        ExceptionDispatchInfo? rejection = null;
        var values = new string[paths.Length];
        Parallel.For(0, paths.Length, new ParallelOptions
        {
            MaxDegreeOfParallelism = maxHashConcurrency,
            CancellationToken = cancellationToken
        },
        () => new byte[8192],
        (index, loop, buffer) =>
        {
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var stream = new FileStream(paths[index], FileMode.Open, FileAccess.Read,
                    FileShare.ReadWrite | FileShare.Delete);
                CacheCodec.Check(stream.Length <= CacheCodec.MaxBytes, "Source byte budget");
                using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                int count;
                while ((count = stream.Read(buffer)) > 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    CacheCodec.Check(Interlocked.Add(ref totalBytes, count) <= CacheCodec.MaxBytes,
                        "Source grew beyond byte budget");
                    sha.AppendData(buffer, 0, count);
                }
                values[index] = Convert.ToHexString(sha.GetHashAndReset());
            }
            catch (Exception ex) when (FileTaskStorage.IsOptionalCheckpointError(ex))
            {
                // Preserve the restore's ordinary miss path without hiding unrelated Parallel.For errors.
                Interlocked.CompareExchange(ref rejection, ExceptionDispatchInfo.Capture(ex), null);
                loop.Stop();
            }
            return buffer;
        },
        _ => { });

        rejection?.Throw();
        cancellationToken.ThrowIfCancellationRequested();
        var hashes = new Dictionary<string, string>(paths.Length, FileTaskStorage.FilePathComparer);
        for (var index = 0; index < paths.Length; index++)
        {
            hashes.Add(System.IO.Path.GetFileName(paths[index]), values[index]);
        }
        return hashes;
    }

    internal static void CopyBounded(Stream source, Stream destination, long maxBytes, CancellationToken cancellationToken)
    {
        var bytes = ArrayPool<byte>.Shared.Rent(8192);
        try
        {
            long total = 0; int count;
            while ((count = source.Read(bytes)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested(); total += count;
                CacheCodec.Check(total <= maxBytes, "Source grew beyond byte budget");
                destination.Write(bytes, 0, count);
            }
        }
        finally { ArrayPool<byte>.Shared.Return(bytes); }
    }

    public bool Matches(CheckpointSource other) =>
        StatusNames.Order(StringComparer.Ordinal).SequenceEqual(other.StatusNames.Order(StringComparer.Ordinal), StringComparer.Ordinal) &&
        TypedNames.SequenceEqual(other.TypedNames, StringComparer.Ordinal) &&
        Hashes.Count == other.Hashes.Count && Hashes.All(p => other.Hashes.GetValueOrDefault(p.Key) == p.Value);

    internal static void RequireDeterministicDefaults(byte[] bytes)
    {
        var memory = bytes.AsMemory();
        if (bytes.AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) memory = memory[3..];
        using var doc = JsonDocument.Parse(memory, new JsonDocumentOptions { MaxDepth = 64 });
        var root = doc.RootElement;
        CacheCodec.Check(root.ValueKind == JsonValueKind.Object, "Task object required");
        ValidateObjectNames(root, ignoreCase: true);
        CacheCodec.Check(TryProperty(root, "CreatedDateTime", out var created) &&
            created.ValueKind == JsonValueKind.String && created.TryGetDateTimeOffset(out _), "Missing/nondeterministic CreatedDateTime");
        if (!TryProperty(root, "CompletionCriteria", out var criteria) || criteria.ValueKind == JsonValueKind.Null) return;
        CacheCodec.Check(criteria.ValueKind == JsonValueKind.Array, "Criterion array required");
        foreach (var criterion in criteria.EnumerateArray())
        {
            CacheCodec.Check(criterion.ValueKind == JsonValueKind.Object && TryProperty(criterion, "Id", out var id) &&
                id.ValueKind == JsonValueKind.String, "Missing/nondeterministic criterion Id");
        }
    }

    private static bool TryProperty(JsonElement obj, string name, out JsonElement value)
    {
        foreach (var p in obj.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase)) { value = p.Value; return true; }
        value = default; return false;
    }

    internal static void ValidateObjectNames(JsonElement value, bool ignoreCase)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            var names = new HashSet<string>(ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            foreach (var p in value.EnumerateObject())
            {
                CacheCodec.Check(names.Add(p.Name), "Duplicate/ambiguous JSON property");
                ValidateObjectNames(p.Value, ignoreCase);
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
            foreach (var item in value.EnumerateArray()) ValidateObjectNames(item, ignoreCase);
    }
}
