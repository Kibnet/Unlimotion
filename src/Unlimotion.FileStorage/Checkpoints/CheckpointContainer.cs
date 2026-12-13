using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Unlimotion.Storage.Checkpoints;

internal sealed record CheckpointManifest(int Layout, int Eligibility, int ProducerValidation,
    string SourcePath, bool PreserveUnknownJson, string Context, CheckpointSource Source,
    Dictionary<string, string> FilesById, string ModelOracle, long[][] LocalDates, string PayloadSha256);

internal static class CheckpointContainer
{
    private static readonly byte[] Magic = "ULCHECKPOINT1\0"u8.ToArray();
    private const int ManifestLimit = 4 * 1024 * 1024;
    private const int Limit = ManifestLimit + CacheCodec.MaxBytes;
    private static readonly JsonSerializerOptions JsonOptions = new() { UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow };

    public static byte[] Encode(CheckpointManifest manifest, byte[] payload)
    {
        var metadata = JsonSerializer.SerializeToUtf8Bytes(manifest, JsonOptions);
        CacheCodec.Check(metadata.Length <= ManifestLimit && payload.Length <= CacheCodec.MaxBytes, "Container bounds");
        using var stream = new MemoryStream();
        stream.Write(Magic);
        Span<byte> size = stackalloc byte[4]; BinaryPrimitives.WriteInt32LittleEndian(size, metadata.Length); stream.Write(size);
        stream.Write(metadata); stream.Write(payload);
        CacheCodec.Check(stream.Length + 32 <= Limit, "Container total bounds");
        var bytes = stream.ToArray(); stream.Write(SHA256.HashData(bytes));
        return stream.ToArray();
    }

    public static (CheckpointManifest Manifest, byte[] Payload) Read(string path)
    {
        // Check before allocating, and bound the actual open stream even if a file is replaced concurrently.
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        CacheCodec.Check(stream.Length <= Limit && stream.Length >= Magic.Length + 4 + 32, "Container size");
        var bytes = new byte[(int)stream.Length]; stream.ReadExactly(bytes);
        CacheCodec.Check(stream.ReadByte() == -1, "Container grew");
        var content = bytes.AsSpan(0, bytes.Length - 32);
        CacheCodec.Check(CryptographicOperations.FixedTimeEquals(SHA256.HashData(content), bytes.AsSpan(bytes.Length - 32)), "Container checksum");
        CacheCodec.Check(content.StartsWith(Magic), "Container magic/layout");
        var length = BinaryPrimitives.ReadInt32LittleEndian(content.Slice(Magic.Length, 4));
        CacheCodec.Check(length > 0 && length <= ManifestLimit && length <= content.Length - Magic.Length - 4, "Manifest bounds");
        var metadata = content.Slice(Magic.Length + 4, length);
        using var doc = JsonDocument.Parse(metadata.ToArray(), new JsonDocumentOptions { MaxDepth = 64 });
        CheckpointSource.ValidateObjectNames(doc.RootElement, ignoreCase: false);
        var manifest = JsonSerializer.Deserialize<CheckpointManifest>(metadata, JsonOptions);
        CacheCodec.Check(manifest is { Layout: 1, Eligibility: 1, ProducerValidation: 1 }, "Validation version");
        var payload = content[(Magic.Length + 4 + length)..].ToArray();
        CacheCodec.Check(payload.Length <= CacheCodec.MaxBytes && Convert.ToHexString(SHA256.HashData(payload)) == manifest!.PayloadSha256, "Payload checksum");
        return (manifest!, payload);
    }
}
