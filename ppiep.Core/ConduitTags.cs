using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public sealed record CnxToken(int Code, string? Text);
public sealed record CnxTag(int Index, string Role, string Value);
public sealed record CnxIdentity(IReadOnlyList<CnxTag> Fields)
{
    public string? LinkId => Get("LINK");
    public string? Label => Get("LABEL");
    public string? Network => Get("NETWORK");
    public string? InpPath => Get("INP_PATH");
    private string? Get(string role) => Fields.FirstOrDefault(field => field.Role == role)?.Value;
}

public static class ConduitTags
{
    public const string App = SwmmNextPipeQuery.TypedNamespace;
    public const string Version = "ppiep.xdata.v1";
    public static CnxSchema Schema { get; } = new CnxSchema(App,
        new CnxField(1000, "LABEL"), new CnxField(1000, "LINK"), new CnxField(1000, "NETWORK"), TagBased: true);

    private static readonly (string Prefix, string Role)[] Tags =
        { ("label:", "LABEL"), ("link:", "LINK"), ("network:", "NETWORK"), ("inp:", "INP_PATH") };

    public static int HeaderIndex(IReadOnlyList<CnxToken> tokens)
    {
        if (tokens.Count == 0 || tokens[0] != new CnxToken(1001, App)) return -1;
        int depth = 0;
        for (int i = 1; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Code == 1002) depth += token.Text == "{" ? 1 : token.Text == "}" ? -1 : 0;
            if (depth < 0 || token.Code == 1001) return -1;
            if (token.Code == 1000 && depth == 0) return token.Text == Version ? i : -1;
        }
        return -1;
    }

    public static CnxIdentity Read(IReadOnlyList<CnxToken> tokens)
    {
        if (tokens.Count == 0) return new CnxIdentity(Array.Empty<CnxTag>());
        int header = HeaderIndex(tokens);
        if (header < 0) throw new ArgumentException("UNKNOWN_SCHEMA: 지원하는 PPiep 관로 XData 형식을 확인할 수 없습니다.");

        var fields = new List<CnxTag>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        int depth = 0;
        for (int i = 1; i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Code == 1001)
                throw new ArgumentException("PPiep XData에 다른 앱 헤더가 포함돼 있습니다.");
            if (token.Code == 1002)
            {
                if (token.Text == "{") depth++;
                else if (token.Text != "}" || --depth < 0)
                    throw new ArgumentException("PPiep XData의 그룹 순서를 확인하세요.");
                continue;
            }
            if (i <= header || depth != 0 || token.Code != 1000 || token.Text == null) continue;
            foreach (var (prefix, role) in Tags)
            {
                if (!token.Text.StartsWith(prefix, StringComparison.Ordinal)) continue;
                string value = token.Text.Substring(prefix.Length);
                if (!seen.Add(role) || string.IsNullOrWhiteSpace(value))
                    throw new ArgumentException("PPiep XData의 관로 연결 항목이 비어 있거나 중복됩니다.");
                fields.Add(new CnxTag(i, role, value));
                break;
            }
        }
        if (depth != 0) throw new ArgumentException("PPiep XData의 그룹이 닫혀 있지 않습니다.");
        return new CnxIdentity(fields.AsReadOnly());
    }

    public static CnxToken[] Change(IReadOnlyList<CnxToken> tokens, string label, string linkId, string network)
    {
        if (linkId.Any(char.IsWhiteSpace))
            throw new ArgumentException("고정 링크 ID에 공백을 넣을 수 없습니다.");
        var identity = Read(tokens);
        var changed = tokens.Count == 0
            ? new List<CnxToken> { new CnxToken(1001, App), new CnxToken(1000, Version) }
            : tokens.ToList();
        var values = new[] { label, linkId, network };
        for (int i = 0; i < values.Length; i++)
        {
            var (prefix, role) = Tags[i];
            string value = values[i];
            string payload = prefix + value;
            if (string.IsNullOrWhiteSpace(value) || value.Any(char.IsControl) || Encoding.UTF8.GetByteCount(payload) > 255)
                throw new ArgumentException("관로 정보에는 제어 문자를 쓰지 마세요. 각 XData 문자열 한도는 255바이트입니다.");
            var prior = identity.Fields.FirstOrDefault(f => f.Role == role);
            var token = new CnxToken(1000, payload);
            if (prior == null) changed.Add(token);
            else changed[prior.Index] = token;
        }
        return changed.ToArray();
    }
}
