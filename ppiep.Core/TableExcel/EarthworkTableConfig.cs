using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ppiep.Core;

public sealed record QuantityFieldDef(
    string FieldId, string SourceTag, string DisplayName,
    string Dimension, string Unit, string Material, string Condition,
    string AggregationGroup, string FormulaBasisId, string SchemaVersion, int Ordinal);

public sealed record TemplateNode(string NodeId, string? ParentId);

public enum AggregationPolicy { LeafOnly, ParentOnly }

public sealed record EarthworkMappingResult(
    string Revision,
    IReadOnlyList<string> MappedTags,
    IReadOnlyList<string> UnmappedFields,
    IReadOnlyList<string> Warnings,
    int DisplayDecimals,
    AggregationPolicy Policy,
    bool AggregationComplete);

public static class EarthworkTableConfigEngine
{
    private static readonly HashSet<string> Dimensions = new(StringComparer.Ordinal)
        { "m", "m²", "m³", "m" + (char)('0' + 2), "m" + (char)('0' + 3) };

        public static EarthworkMappingResult Validate(
        IReadOnlyList<QuantityFieldDef> fields,
        IReadOnlyList<TemplateNode> template,
        IReadOnlyDictionary<string, string> tagToFieldId,
        AggregationPolicy policy,
        IReadOnlyList<string> aggregationNodes,
        int displayDecimals)
    {
        if (fields.Count == 0) throw new ArgumentException("수량 필드 정의가 비었습니다.");
        if (displayDecimals < 0 || displayDecimals > 12)
            throw new ArgumentException("표시 소수 자릿수는 0~12(물리값 무변경 — 표시 메타데이터).");
        var warnings = new List<string>();

        var byTag = new Dictionary<string, QuantityFieldDef>(StringComparer.Ordinal);
        var byId = new Dictionary<string, QuantityFieldDef>(StringComparer.Ordinal);
        foreach (var f in fields)
        {
            if (string.IsNullOrWhiteSpace(f.FieldId) || string.IsNullOrWhiteSpace(f.SourceTag))
                throw new ArgumentException("field_id/source_tag 필수(안정 키).");
            if (byTag.ContainsKey(f.SourceTag))
                throw new InvalidOperationException("DUPLICATE_TAG: 필드 source_tag 중복 — " + f.SourceTag);
            if (byId.ContainsKey(f.FieldId))
                throw new InvalidOperationException("DUPLICATE_TAG: field_id 중복 — " + f.FieldId);
            if (!Dimensions.Contains(f.Dimension))
                throw new ArgumentException("미지원 dimension: " + f.Dimension + " (m/m²/m³)");
            byTag[f.SourceTag] = f;
            byId[f.FieldId] = f;
            if (string.IsNullOrWhiteSpace(f.Unit) || f.Unit == "UNKNOWN")
                warnings.Add("UNKNOWN_UNIT: " + f.SourceTag + " — 단위 미명시(집계 포함 시 합계 불가).");
        }

        var mappedTags = new List<string>();
        foreach (var kv in tagToFieldId)
        {
            if (!byTag.TryGetValue(kv.Key, out var field))
                throw new InvalidOperationException("DUPLICATE_TAG/미지 키: 매핑 태그가 필드에 없음 — " + kv.Key);
            if (!byId.TryGetValue(kv.Value, out var target) || target.SourceTag != kv.Key)
                throw new InvalidOperationException("매핑 대상 불일치: " + kv.Key + " → " + kv.Value);
            mappedTags.Add(kv.Key);
        }
        var unmapped = fields.Where(f => !tagToFieldId.ContainsKey(f.SourceTag))
            .Select(f => f.FieldId).ToList();
        foreach (var u in unmapped) warnings.Add("UNMAPPED_FIELD 보존: " + u);

        var children = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var nodeIds = new HashSet<string>(StringComparer.Ordinal);
        foreach (var n in template)
        {
            if (!nodeIds.Add(n.NodeId))
                throw new ArgumentException("템플릿 노드 중복: " + n.NodeId);
            if (n.ParentId != null && !children.ContainsKey(n.ParentId))
                children[n.ParentId] = new List<string>();
            if (n.ParentId != null) children[n.ParentId].Add(n.NodeId);
        }
        foreach (var n in template)
            if (n.ParentId != null && !nodeIds.Contains(n.ParentId))
                throw new ArgumentException("템플릿 부모 미존재: " + n.ParentId);
        var leaves = nodeIds.Where(id => !children.ContainsKey(id) || children[id].Count == 0).ToList();

        var selectedLeaves = new List<string>();
        var selectedSet = new HashSet<string>(aggregationNodes, StringComparer.Ordinal);
        foreach (var sel in aggregationNodes)
        {
            if (!nodeIds.Contains(sel))
                throw new InvalidOperationException("OVERLAPPING_AGGREGATION: 미존재 집계 노드 — " + sel);
            foreach (var other in aggregationNodes)
            {
                if (other == sel) continue;
                if (IsAncestor(sel, other, template))
                    throw new InvalidOperationException($"OVERLAPPING_AGGREGATION: 부모+자식 동시 선택 — {sel} ⊃ {other}");
            }
            selectedLeaves.AddRange(LeavesUnder(sel, children));
        }
        if (policy == AggregationPolicy.LeafOnly && aggregationNodes.Any(n => children.ContainsKey(n) && children[n].Count > 0))
            throw new InvalidOperationException("LEAF_ONLY 정책: 부모 노드 선택 불가 — leaf만 선택하세요.");
        if (policy == AggregationPolicy.ParentOnly && aggregationNodes.Count > 0 && aggregationNodes.All(n => leaves.Contains(n)) && template.Any(t => t.ParentId != null))
            warnings.Add("PARENT_ONLY 정책: leaf만 선택됨 — 상위 노드 선택 권장(정책 위반 아님, 보고).");
        var dupLeaves = selectedLeaves.GroupBy(x => x, StringComparer.Ordinal).Where(g => g.Count() > 1).ToList();
        if (dupLeaves.Count > 0)
            throw new InvalidOperationException("OVERLAPPING_AGGREGATION: leaf 중복覆蓋 — " + dupLeaves[0].Key);
        bool complete = selectedLeaves.Count == leaves.Count && leaves.All(l => selectedLeaves.Contains(l));
        if (aggregationNodes.Count > 0 && !complete)
            warnings.Add("INCOMPLETE_PARTITION: 불완전 커버 — 완전 합계 불가(선택 " + selectedLeaves.Count + "/" + leaves.Count + " leaf).");

        if (aggregationNodes.Count > 0)
        {
            var leafSet = new HashSet<string>(selectedLeaves, StringComparer.Ordinal);
            var scopedFields = mappedTags.Select(t => byTag[t])
                .Where(f => leafSet.Contains(f.SourceTag)).ToList();
            var dims = scopedFields.Select(f => f.Dimension).Distinct(StringComparer.Ordinal).ToList();
            var conds = scopedFields.Select(f => f.Condition).Distinct(StringComparer.Ordinal).ToList();
            if (dims.Count > 1)
                throw new InvalidOperationException("OVERLAPPING_AGGREGATION: dimension 혼재 — " + string.Join(",", dims));
            if (conds.Count > 1)
                throw new InvalidOperationException("OVERLAPPING_AGGREGATION: condition(state) 혼재 — " + string.Join(",", conds));
            if (scopedFields.Any(f => string.IsNullOrWhiteSpace(f.Unit) || f.Unit == "UNKNOWN"))
                throw new InvalidOperationException("UNKNOWN_UNIT: 집계 범위에 단위 미명시 필드 — 합계 불가.");
        }

        var canonical = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["fields"] = fields.OrderBy(f => f.FieldId, StringComparer.Ordinal).Select(f => new Dictionary<string, object?>
            {
                ["fieldId"] = f.FieldId, ["tag"] = f.SourceTag, ["dimension"] = f.Dimension,
                ["unit"] = f.Unit, ["material"] = f.Material, ["condition"] = f.Condition,
                ["group"] = f.AggregationGroup, ["ordinal"] = f.Ordinal,
            }).ToList(),
            ["mapping"] = tagToFieldId.OrderBy(kv => kv.Key, StringComparer.Ordinal)
                .ToDictionary(kv => kv.Key, kv => kv.Value),
            ["policy"] = policy.ToString(),
            ["aggregationNodes"] = aggregationNodes.OrderBy(x => x, StringComparer.Ordinal).ToList(),
            ["displayDecimals"] = displayDecimals,
        });
        string revision = SwmmSnapshotParser.Sha256Hex(Encoding.UTF8.GetBytes(canonical));
        return new EarthworkMappingResult(revision, mappedTags, unmapped, warnings, displayDecimals, policy, complete);
    }

    private static bool IsAncestor(string ancestor, string node, IReadOnlyList<TemplateNode> template)
    {
        var parentOf = template.Where(t => t.ParentId != null)
            .ToDictionary(t => t.NodeId, t => t.ParentId!, StringComparer.Ordinal);
        string? cur = parentOf.TryGetValue(node, out var p) ? p : null;
        var guard = new HashSet<string>(StringComparer.Ordinal);
        while (cur != null && guard.Add(cur))
        {
            if (cur == ancestor) return true;
            cur = parentOf.TryGetValue(cur, out var pp) ? pp : null;
        }
        return false;
    }

    private static List<string> LeavesUnder(string node, Dictionary<string, List<string>> children)
    {
        var result = new List<string>();
        var stack = new Stack<string>();
        stack.Push(node);
        while (stack.Count > 0)
        {
            string cur = stack.Pop();
            if (!children.TryGetValue(cur, out var kids) || kids.Count == 0) result.Add(cur);
            else foreach (var k in kids) stack.Push(k);
        }
        return result;
    }
}

public sealed class EarthworkConfigStore
{
    private const string Schema = "ppiep.earthwork.v1";
    private readonly string _path;
    public EarthworkConfigStore(string path) { _path = path; }

    public string Save(EarthworkMappingResult result, IReadOnlyList<QuantityFieldDef> fields,
        IReadOnlyDictionary<string, string> mapping)
    {
        string json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["revision"] = result.Revision,
            ["policy"] = result.Policy.ToString(),
            ["displayDecimals"] = result.DisplayDecimals,
            ["aggregationComplete"] = result.AggregationComplete,
            ["mappedTags"] = result.MappedTags.ToList(),
            ["unmappedFields"] = result.UnmappedFields.ToList(),
            ["warnings"] = result.Warnings.ToList(),
            ["mapping"] = mapping.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToDictionary(kv => kv.Key, kv => kv.Value),
            ["savedAt"] = DateTimeOffset.UtcNow.ToString("O"),
        }, new JsonSerializerOptions { WriteIndented = true });
        byte[] bytes = Encoding.UTF8.GetBytes(json);
        string expected = SwmmSnapshotParser.Sha256Hex(bytes);
        string? dir = Path.GetDirectoryName(_path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        string tmp = _path + ".tmp-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(tmp, bytes);
        try
        {
            if (File.Exists(_path)) File.Replace(tmp, _path, null);
            else File.Move(tmp, _path);
        }
        catch { try { File.Delete(tmp); } catch { } throw; }
        string actual = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(_path));
        if (actual != expected) throw new IOException("저장한 내용을 다시 읽어 보니 달랐습니다. 이 저장은 무효입니다.");
        return expected;
    }

    public string? LoadRevision()
    {
        if (!File.Exists(_path)) return null;
        using var doc = JsonDocument.Parse(File.ReadAllText(_path));
        if (doc.RootElement.GetProperty("schema").GetString() != Schema)
            throw new InvalidDataException("설정 스키마 불일치: " + _path);
        return doc.RootElement.GetProperty("revision").GetString();
    }
}
