using Newtonsoft.Json;

namespace Unlimotion.Storage.Checkpoints;

// Only the synchronous serializer surface used by this private snapshot decoder.
internal sealed class StrictSnapshotReader : JsonTextReader
{
    readonly Stack<HashSet<string>?> frames = new();
    readonly int nodeLimit;
    long sequence;
    public long Tokens => sequence;
    public int OpenFrames => frames.Count;
    public StrictSnapshotReader(TextReader text, int nodeLimit = CacheCodec.MaxNodes) : base(text)
    {
        this.nodeLimit = nodeLimit;
        DateParseHandling = DateParseHandling.None;
        MaxDepth = CacheCodec.MaxDepth;
    }
    void Advanced(long before)
    {
        // Some base typed operations invoke virtual Read; don't count that advance twice.
        if (sequence != before || TokenType == JsonToken.None) return;
        CacheCodec.Check(++sequence <= nodeLimit, "Token limit");
        switch (TokenType)
        {
            case JsonToken.StartObject: frames.Push(new HashSet<string>(StringComparer.Ordinal)); break;
            case JsonToken.StartArray: frames.Push(null); break;
            case JsonToken.PropertyName:
                CacheCodec.Check(frames.Count > 0 && frames.Peek() != null, "Property outside object");
                CacheCodec.Check(frames.Peek()!.Add((string)Value!), "Duplicate object name"); break;
            case JsonToken.EndObject:
                CacheCodec.Check(frames.Count > 0 && frames.Pop() != null, "Object frame"); break;
            case JsonToken.EndArray:
                CacheCodec.Check(frames.Count > 0 && frames.Pop() == null, "Array frame"); break;
            case JsonToken.Integer: case JsonToken.Float: case JsonToken.String:
            case JsonToken.Boolean: case JsonToken.Null: case JsonToken.Date: break;
            default: throw new CodecRejected("Unsupported lexical token: " + TokenType);
        }
    }
    public void RequireComplete() => CacheCodec.Check(sequence > 0 && frames.Count == 0, "Incomplete snapshot");
    public override bool Read() { var n = sequence; var v = base.Read(); if (v) Advanced(n); return v; }
    public override int? ReadAsInt32() { var n = sequence; var v = base.ReadAsInt32(); Advanced(n); return v; }
    public override string? ReadAsString() { var n = sequence; var v = base.ReadAsString(); Advanced(n); return v; }
    public override decimal? ReadAsDecimal() { var n = sequence; var v = base.ReadAsDecimal(); Advanced(n); return v; }
    public override double? ReadAsDouble() { var n = sequence; var v = base.ReadAsDouble(); Advanced(n); return v; }
    public override bool? ReadAsBoolean() { var n = sequence; var v = base.ReadAsBoolean(); Advanced(n); return v; }
    public override DateTime? ReadAsDateTime() { var n = sequence; var v = base.ReadAsDateTime(); Advanced(n); return v; }
    public override DateTimeOffset? ReadAsDateTimeOffset() { var n = sequence; var v = base.ReadAsDateTimeOffset(); Advanced(n); return v; }
    public override byte[]? ReadAsBytes() => throw new CodecRejected("Typed byte reader is not admitted");
}
