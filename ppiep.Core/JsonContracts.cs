using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ppiep.Core;

internal static class JsonContracts
{
    public static JsonDocument Parse(byte[] raw)
    {
        var span = raw.AsSpan();
        if (span.Length >= 3 && span[0] == 0xEF && span[1] == 0xBB && span[2] == 0xBF) span = span.Slice(3);
        return JsonDocument.Parse(span.ToArray());
    }

    public static string Sha256Hex(byte[] raw)
    {
        using var sha = SHA256.Create();
        var hash = sha.ComputeHash(raw);
        var sb = new StringBuilder(hash.Length * 2);
        foreach (var b in hash) sb.Append(b.ToString("x2"));
        return sb.ToString();
    }

    public static bool IsSha256(string s) => Regex.IsMatch(s, "^[0-9a-fA-F]{64}$");

    public static JsonElement Object(JsonElement value, string[] fields, string[]? optional = null)
    {
        if (value.ValueKind != JsonValueKind.Object) throw new ArgumentException("expected JSON object");
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var p in value.EnumerateObject()) keys.Add(p.Name);
        var missing = fields.Where(f => !keys.Contains(f)).OrderBy(f => f, StringComparer.Ordinal).ToList();
        if (missing.Count > 0) throw new ArgumentException("missing fields: " + string.Join(", ", missing));
        var allowed = new HashSet<string>(fields, StringComparer.Ordinal);
        if (optional != null) foreach (var o in optional) allowed.Add(o);
        var unknown = keys.Where(k => !allowed.Contains(k)).OrderBy(k => k, StringComparer.Ordinal).ToList();
        if (unknown.Count > 0) throw new ArgumentException("unknown fields: " + string.Join(", ", unknown));
        return value;
    }

    public static JsonElement Array(JsonElement value, string label)
    {
        if (value.ValueKind != JsonValueKind.Array) throw new ArgumentException($"{label}: array required");
        return value;
    }

    public static string Id(JsonElement value, string label)
    {
        if (value.ValueKind != JsonValueKind.String) throw new ArgumentException($"{label}: identifier string required");
        var s = value.GetString()!;
        if (s.Trim().Length == 0) throw new ArgumentException($"{label}: identifier string required");
        return s;
    }

    public static string Text(JsonElement value, string label)
    {
        if (value.ValueKind != JsonValueKind.String) throw new ArgumentException($"{label}: string required");
        return value.GetString()!;
    }

    public static BigDecimal Number(string value, string label)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new ArgumentException($"{label}: decimal string required");
        try { return BigDecimal.Parse(value); }
        catch (FormatException) { throw new ArgumentException($"{label}: invalid or excessive decimal"); }
    }

    public static BigDecimal NumberElement(JsonElement value, string label)
    {
        if (value.ValueKind != JsonValueKind.String) throw new ArgumentException($"{label}: decimal string required");
        return Number(value.GetString()!, label);
    }
}
