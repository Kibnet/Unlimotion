using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text;
using Newtonsoft.Json;
using Newtonsoft.Json.Converters;
using Newtonsoft.Json.Linq;
using Newtonsoft.Json.Serialization;
using Unlimotion.Domain;

namespace Unlimotion.Storage.Checkpoints;

// Private derived checkpoint encoding. Authoritative task-file JSON uses the ordinary reader.
internal static class CacheCodec
{
    public const int MaxBytes = 32 * 1024 * 1024;
    public const int MaxNodes = 1_000_000;
    public const int MaxDepth = 64;
    static JsonSerializerSettings Settings(bool writing)
    {
        return new JsonSerializerSettings {
            ContractResolver = new CacheContractResolver(),
            DateParseHandling = DateParseHandling.None,
            MissingMemberHandling = MissingMemberHandling.Error,
            StringEscapeHandling = StringEscapeHandling.EscapeNonAscii,
            Converters = [new IsoDateTimeConverter { DateTimeFormat = writing ? "o" : null,
                Culture = CultureInfo.InvariantCulture, DateTimeStyles = DateTimeStyles.None },
                new StringEnumConverter(), new CacheTokenConverter()]
        };
    }
    public static byte[] Encode(TaskItem[] tasks)
    {
        var bytes = new UTF8Encoding(false, true).GetBytes(JsonConvert.SerializeObject(tasks, Formatting.None, Settings(true)));
        Check(bytes.Length <= MaxBytes, "Blob size");
        return bytes;
    }
    public static TaskItem[] Decode(byte[] bytes)
    {
        Check(bytes.Length <= MaxBytes, "Blob size");
        try
        {
            using var text = new StringReader(new UTF8Encoding(false, true).GetString(bytes));
            using var reader = new StrictSnapshotReader(text);
            Check(reader.Read() && reader.TokenType == JsonToken.StartArray, "Expected task array root");
            var result = JsonSerializer.Create(Settings(false)).Deserialize<TaskItem[]>(reader);
            Check(result != null, "Null tasks");
            Check(!reader.Read(), "Trailing content");
            reader.RequireComplete();
            return result!;
        }
        catch (CodecRejected) { throw; }
        catch (Exception e) when (e is JsonException or ArgumentException or FormatException or OverflowException or DecoderFallbackException)
        { throw new CodecRejected("Malformed snapshot", e); }
    }
    public static void Check(bool ok, string message) { if (!ok) throw new CodecRejected(message); }

    sealed class CacheContractResolver : DefaultContractResolver
    {
        protected override IList<JsonProperty> CreateProperties(Type type, MemberSerialization memberSerialization)
        {
            var properties = base.CreateProperties(type, memberSerialization);
            if (type.Namespace != "Unlimotion.Domain") return properties;
            var member = type.GetProperty("ExtensionData", BindingFlags.Instance | BindingFlags.Public);
            if (member == null) return properties;
            var property = properties.SingleOrDefault(p => p.UnderlyingName == member.Name);
            if (property == null) { property = base.CreateProperty(member, memberSerialization); properties.Add(property); }
            property.PropertyName = "__TypedExtensions";
            property.Ignored = false;
            property.Readable = true;
            property.Writable = true;
            property.NullValueHandling = NullValueHandling.Include;
            return properties;
        }
        protected override JsonObjectContract CreateObjectContract(Type type)
        {
            var contract = base.CreateObjectContract(type);
            if (type.Namespace == "Unlimotion.Domain")
            { contract.ExtensionDataGetter = null; contract.ExtensionDataSetter = null; }
            return contract;
        }
    }
    public sealed class CacheTokenConverter : JsonConverter
    {
        int nodes;
        public override bool CanConvert(Type type) => typeof(JToken).IsAssignableFrom(type);
        public override void WriteJson(JsonWriter writer, object? value, JsonSerializer serializer) => Pack((JToken?)value, 0).WriteTo(writer);
        public override object? ReadJson(JsonReader reader, Type type, object? existing, JsonSerializer serializer) =>
            reader.TokenType == JsonToken.Null ? null : Unpack(JToken.Load(reader), 0);
        void Tick(int depth) { Check(depth <= MaxDepth && ++nodes <= MaxNodes, "Tagged tree bounds"); }
        JToken Pack(JToken? token, int depth)
        {
            Tick(depth);
            if (token == null) return new JArray("null-ref");
            if (token is JRaw raw) return new JArray("raw", (string?)raw.Value);
            if (token is JObject obj) return new JArray("object", new JArray(obj.Properties().Select(p => new JArray(p.Name, Pack(p.Value, depth + 1)))));
            if (token is JArray array) return new JArray("array", new JArray(array.Select(v => Pack(v, depth + 1))));
            Check(token is JValue, "Unsupported token: " + token.Type);
            var scalar = (JValue)token;
            string tag;
            JToken payload;
            var value = scalar.Value;
            if (value == null) { tag = "null"; payload = JValue.CreateNull(); }
            else if (value is DateTime d) { tag = "datetime"; payload = new JArray(S(d.Ticks), ((int)d.Kind).ToString(CultureInfo.InvariantCulture)); }
            else if (value is DateTimeOffset dto) { tag = "offset"; payload = new JArray(S(dto.Ticks), S(dto.Offset.Ticks)); }
            else if (value is decimal dec) { tag = "decimal"; payload = new JArray(decimal.GetBits(dec).Select(b => S(b))); }
            else if (value is double dbl) { tag = "double"; payload = new JValue(S(BitConverter.DoubleToInt64Bits(dbl))); }
            else if (value is float flt) { tag = "single"; payload = new JValue(S(BitConverter.SingleToInt32Bits(flt))); }
            else if (value is byte[] bytes) { tag = "bytes"; payload = new JValue(Convert.ToBase64String(bytes)); }
            else if (value is string str) { tag = "string"; payload = new JValue(str); }
            else if (value is bool boolean) { tag = "bool"; payload = new JValue(boolean ? "1" : "0"); }
            else if (value is Guid guid) { tag = "guid"; payload = new JValue(guid.ToString("D")); }
            else if (value is TimeSpan span) { tag = "span"; payload = new JValue(S(span.Ticks)); }
            else if (value is Uri uri) { tag = "uri"; payload = new JValue(uri.OriginalString); }
            else if (value is BigInteger big) { tag = "big"; payload = new JValue(big.ToString(CultureInfo.InvariantCulture)); }
            else if (value is sbyte or byte or short or ushort or int or uint or long or ulong)
            { tag = value.GetType().Name; payload = new JValue(Convert.ToString(value, CultureInfo.InvariantCulture)); }
            else throw new CodecRejected("Unsupported CLR token type: " + value.GetType().FullName);
            return new JArray("value", scalar.Type.ToString(), tag, payload);
        }
        JToken? Unpack(JToken token, int depth)
        {
            Tick(depth);
            Check(token is JArray { Count: > 0 }, "Expected tag array");
            var array = (JArray)token;
            var tag = Text(array[0]);
            if (tag == "null-ref") { Check(array.Count == 1, "Null arity"); return null; }
            if (tag == "raw") { Check(array.Count == 2 && array[1].Type == JTokenType.String, "Raw arity/type"); return new JRaw(Text(array[1])); }
            if (tag == "array" || tag == "object")
            {
                Check(array.Count == 2 && array[1] is JArray, "Container arity/type");
                var entries = (JArray)array[1];
                if (tag == "array") return new JArray(entries.Select(v => Unpack(v, depth + 1)));
                var obj = new JObject(); var names = new HashSet<string>(StringComparer.Ordinal);
                foreach (var item in entries)
                {
                    Check(item is JArray { Count: 2 }, "Property arity");
                    var name = Text(item[0]!); Check(names.Add(name), "Duplicate object name");
                    obj.Add(name, Unpack(item[1]!, depth + 1));
                }
                return obj;
            }
            Check(tag == "value" && array.Count == 4, "Scalar arity/tag");
            var kindText = Text(array[1]);
            Check(Enum.TryParse<JTokenType>(kindText, out var kind) && kind.ToString() == kindText, "Token kind");
            var scalar = Text(array[2]); var payload = array[3];
            object? value = scalar switch {
                "null" when payload.Type == JTokenType.Null => null,
                "datetime" => Date(payload), "offset" => Offset(payload), "decimal" => Decimal(payload),
                "double" => BitConverter.Int64BitsToDouble(Long(payload)), "single" => BitConverter.Int32BitsToSingle(Int(payload)),
                "bytes" => Convert.FromBase64String(Text(payload)), "string" => Text(payload),
                "bool" => Text(payload) switch { "1" => true, "0" => false, _ => throw new CodecRejected("Boolean") },
                "guid" => Guid.ParseExact(Text(payload), "D"), "span" => TimeSpan.FromTicks(Long(payload)),
                "uri" => new Uri(Text(payload), UriKind.RelativeOrAbsolute), "big" => BigInteger.Parse(Text(payload), CultureInfo.InvariantCulture),
                "SByte" => sbyte.Parse(Text(payload), CultureInfo.InvariantCulture), "Byte" => byte.Parse(Text(payload), CultureInfo.InvariantCulture),
                "Int16" => short.Parse(Text(payload), CultureInfo.InvariantCulture), "UInt16" => ushort.Parse(Text(payload), CultureInfo.InvariantCulture),
                "Int32" => Int(payload), "UInt32" => uint.Parse(Text(payload), CultureInfo.InvariantCulture),
                "Int64" => Long(payload), "UInt64" => ulong.Parse(Text(payload), CultureInfo.InvariantCulture),
                _ => throw new CodecRejected("Unknown scalar tag")
            };
            var result = kind == JTokenType.Undefined && value == null ? JValue.CreateUndefined() : new JValue(value);
            Check(result.Type == kind, "Token kind/value mismatch");
            return result;
        }
        static string S(long value) => value.ToString(CultureInfo.InvariantCulture);
        static string Text(JToken token) { Check(token.Type == JTokenType.String, "Expected text"); return token.Value<string>()!; }
        static long Long(JToken token) => long.Parse(Text(token), CultureInfo.InvariantCulture);
        static int Int(JToken token) => int.Parse(Text(token), CultureInfo.InvariantCulture);
        static DateTime Date(JToken token)
        {
            Check(token is JArray { Count: 2 }, "Date tuple"); var kind = Int(token[1]!);
            Check(kind is >= 0 and <= 2, "Date kind"); return new DateTime(Long(token[0]!), (DateTimeKind)kind);
        }
        static DateTimeOffset Offset(JToken token)
        { Check(token is JArray { Count: 2 }, "Offset tuple"); return new DateTimeOffset(Long(token[0]!), TimeSpan.FromTicks(Long(token[1]!))); }
        static decimal Decimal(JToken token)
        { Check(token is JArray { Count: 4 }, "Decimal tuple"); return new decimal(((JArray)token).Select(Int).ToArray()); }
    }
}

sealed class CodecRejected(string message, Exception? inner = null) : Exception(message, inner);
