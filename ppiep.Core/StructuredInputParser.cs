using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace ppiep.Core;

public static class StructuredInputParser
{
    public static bool LooksLikeJson(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return false;
        string trimmed = raw!.TrimStart();
        return trimmed.StartsWith("[", StringComparison.Ordinal) || trimmed.StartsWith("{", StringComparison.Ordinal);
    }

    public static IReadOnlyList<string[]> ParseCsvLines(string? raw)
    {
        var result = new List<string[]>();
        if (string.IsNullOrWhiteSpace(raw)) return result;

        foreach (string rawLine in raw!.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                continue;
            string[] cols = line.Split(',').Select(c => c.Trim()).ToArray();
            result.Add(cols);
        }
        return result;
    }

    public static Dictionary<string, string> ParseKeyValueLines(string? raw)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(raw)) return map;

        if (LooksLikeJson(raw))
        {
            try
            {
                var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(raw!);
                if (parsed != null) return new Dictionary<string, string>(parsed, StringComparer.Ordinal);
            }
            catch
            {
            }
        }

        foreach (string rawLine in raw!.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith("#", StringComparison.Ordinal))
                continue;

            int eq = line.IndexOf('=');
            int sep = eq >= 0 ? eq : line.IndexOf(':');
            if (sep > 0)
            {
                string key = line.Substring(0, sep).Trim();
                string val = line.Substring(sep + 1).Trim();
                if (key.Length > 0) map[key] = val;
            }
            else if (line.Length > 0)
            {
                map[line] = line;
            }
        }
        return map;
    }

    public static Dictionary<string, string> ParseInlinePairs(string? raw)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(raw)) return map;

        foreach (string part in raw!.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
        {
            string token = part.Trim();
            if (token.Length == 0) continue;
            int eq = token.IndexOf('=');
            int sep = eq >= 0 ? eq : token.IndexOf(':');
            if (sep > 0)
            {
                string key = token.Substring(0, sep).Trim();
                string val = token.Substring(sep + 1).Trim();
                if (key.Length > 0) map[key] = val;
            }
        }
        return map;
    }

    public static string FormatInlinePairs(IReadOnlyDictionary<string, string>? map)
    {
        if (map == null || map.Count == 0) return string.Empty;
        return string.Join(";", map.Select(kv => $"{kv.Key}={kv.Value}"));
    }
}
