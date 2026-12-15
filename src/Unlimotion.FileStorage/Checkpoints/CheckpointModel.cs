using System.Collections;
using System.Globalization;
using System.Numerics;
using System.Reflection;
using System.Text;
using Newtonsoft.Json.Linq;

namespace Unlimotion.Storage.Checkpoints;

// Independent typed oracle; producer only, never repeated in cache-hit hot path.
internal static partial class CheckpointModel
{
    internal static string Fingerprint(object? value)
    {
        var text = new StringBuilder();
        Walk(value, text);
        return Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())));
    }
    static void Atom(StringBuilder text, string value) => text.Append(value.Length).Append(':').Append(value);
    static void Walk(object? value, StringBuilder text)
    {
        if (value is null) { Atom(text, "null"); return; }
        var type = value.GetType();
        Atom(text, type.FullName!);
        switch (value)
        {
            case JValue j: Atom(text, j.Type.ToString()); Walk(j.Value, text); return;
            case JProperty p: Atom(text, p.Name); Walk(p.Value, text); return;
            case JContainer j: Atom(text, j.Type.ToString()); foreach (var child in j.Children()) Walk(child, text); Atom(text, "end"); return;
            case DateTime d: Atom(text, d.Ticks.ToString(CultureInfo.InvariantCulture)); Atom(text, d.Kind.ToString()); return;
            case DateTimeOffset d: Atom(text, d.Ticks.ToString(CultureInfo.InvariantCulture)); Atom(text, d.Offset.Ticks.ToString(CultureInfo.InvariantCulture)); return;
            case decimal d: foreach (var bits in decimal.GetBits(d)) Atom(text, bits.ToString(CultureInfo.InvariantCulture)); return;
            case double d: Atom(text, BitConverter.DoubleToInt64Bits(d).ToString(CultureInfo.InvariantCulture)); return;
            case float f: Atom(text, BitConverter.SingleToInt32Bits(f).ToString(CultureInfo.InvariantCulture)); return;
            case string s: Atom(text, s); return;
            case Uri uri: Atom(text, uri.OriginalString); Atom(text, uri.IsAbsoluteUri.ToString()); return;
            case IDictionary dict:
                foreach (var key in dict.Keys.Cast<object>().OrderBy(k => Convert.ToString(k, CultureInfo.InvariantCulture), StringComparer.Ordinal)) { Walk(key, text); Walk(dict[key], text); }
                Atom(text, "end"); return;
            case IEnumerable sequence: foreach (var item in sequence) Walk(item, text); Atom(text, "end"); return;
        }
        if (type.IsPrimitive || type.IsEnum || value is BigInteger or TimeSpan or Guid)
        { Atom(text, Convert.ToString(value, CultureInfo.InvariantCulture)!); return; }
        CacheCodec.Check(type.Namespace == "Unlimotion.Domain", "Unsupported oracle type: " + type.FullName);
        foreach (var property in type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0).OrderBy(p => p.Name, StringComparer.Ordinal))
        { Atom(text, property.Name); Walk(property.GetValue(value), text); }
        foreach (var field in type.GetFields(BindingFlags.Public | BindingFlags.Instance).OrderBy(f => f.Name, StringComparer.Ordinal))
        { Atom(text, field.Name); Walk(field.GetValue(value), text); }
        Atom(text, "end");
    }
}
