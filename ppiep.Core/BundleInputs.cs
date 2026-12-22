using System;
using System.Collections.Generic;
using System.Text.Json;

namespace ppiep.Core;

public static class BundleInputs
{
        public static IReadOnlyList<(string LinkId, string Direction)> ParseSteps(string text)
    {
        var steps = new List<(string, string)>();
        foreach (var raw in SplitLines(text ?? ""))
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var tok = line.Split(new[] { ' ', '\t', ',', '=' }, StringSplitOptions.RemoveEmptyEntries);
            if (tok.Length != 2)
                throw new ArgumentException($"노선 단계 형식 오류(‘링크ID 방향’): {line}");
            steps.Add((tok[0], tok[1].ToUpperInvariant()));
        }
        if (steps.Count == 0)
            throw new ArgumentException("노선 단계(steps)를 1개 이상 입력하세요. 예: P FORWARD");
        return steps;
    }

        public static IReadOnlyDictionary<string, string>? ParseMapping(byte[]? json)
    {
        if (json == null || json.Length == 0) return null;
        var dict = new Dictionary<string, string>();
        using var doc = JsonDocument.Parse(json);
        if (doc.RootElement.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("열 매핑 JSON 은 객체여야 합니다.");
        foreach (var kv in doc.RootElement.EnumerateObject())
            dict[kv.Name] = kv.Value.GetString() ?? "";
        return dict;
    }

        public static (int Number, string Label)[] ParseStationLabels(string text)
    {
        var result = new List<(int, string)>();
        var seen = new HashSet<int>();
        int lineNo = 0;
        foreach (var raw in SplitLines(text ?? ""))
        {
            lineNo++;
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var fields = SplitMax1(line);
            if (fields.Length != 2 || !IsAsciiDecimal(fields[0]) || fields[1].Trim().Length == 0)
                throw new ArgumentException($"{lineNo}번째 줄에 방문 번호와 측점 표기를 입력하세요.");
            if (!int.TryParse(fields[0], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out int number))
                throw new ArgumentException($"{lineNo}번째 줄의 방문 번호가 너무 큽니다.");
            if (!seen.Add(number))
                throw new ArgumentException($"방문 번호 {number}이 중복되었습니다.");
            result.Add((number, fields[1]));
        }
        return result.ToArray();
    }

        private static IEnumerable<string> SplitLines(string text)
    {
        var list = new List<string>();
        int start = 0, i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (IsLineBreak(c))
            {
                list.Add(text.Substring(start, i - start));
                if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
                i++; start = i;
            }
            else i++;
        }
        if (start < text.Length) list.Add(text.Substring(start));
        return list;
    }

    private static bool IsLineBreak(char c) =>
        c is '\n' or '\r' or '\v' or '\f' or '\u0085' or '\u2028' or '\u2029'
        or '\u001c' or '\u001d' or '\u001e';

        private static string[] SplitMax1(string line)
    {
        int i = 0;
        while (i < line.Length && !char.IsWhiteSpace(line[i])) i++;
        if (i == line.Length) return new[] { line };
        string first = line.Substring(0, i);
        int j = i;
        while (j < line.Length && char.IsWhiteSpace(line[j])) j++;
        return new[] { first, line.Substring(j) };
    }

        private static bool IsAsciiDecimal(string s)
    {
        if (s.Length == 0) return false;
        foreach (var c in s) if (c < '0' || c > '9') return false;
        return true;
    }
}
