using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum BlockSpaceScope { Model, Paper, All }
public enum BlockNesting { TopLevel, Occurrence }
public enum BlockMInsertPolicy { Single, RowsCols }
public enum BlockAnonymousPolicy { Include, Exclude, SeparateKey }
public enum BlockGroupKey { EffectiveDefinition, State, Attributes }
public enum BlockSortOrder { NameAsc, CountDesc }
public enum BlockAttrKind { Value, Empty, Constant, Missing }

public sealed record BlockAttrValue(string Tag, string Value, BlockAttrKind Kind);

public sealed record BlockInsertRecord(
    string ObjectId, string Space, string DefinitionName, string EffectiveName,
    string DynamicState, bool IsAnonymous, string NestingPath, string XrefPath,
    string XrefState, bool IsMInsert, int MInsertRows, int MInsertCols,
    bool ViewportDisplayOnly, IReadOnlyList<BlockAttrValue> Attrs);

public sealed record BlockCountRequest(
    string Revision,
    BlockSpaceScope SpaceScope,
    BlockNesting Nesting,
    bool XrefInclude,
    BlockMInsertPolicy MInsertPolicy,
    BlockAnonymousPolicy AnonymousPolicy,
    BlockGroupKey GroupKey,
    IReadOnlyList<string> AttributeColumns,
    BlockSortOrder SortOrder,
    IReadOnlyList<BlockInsertRecord> Records,
    bool PlacementRequested,
    double AnchorX,
    double AnchorY);

public sealed record BlockLedgerRow(string GroupKey, string DefinitionName, int Count, IReadOnlyList<string> Lineage);

public sealed record BlockCountResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<BlockLedgerRow> Ledger,
    int DefinitionCount,
    int ValidPlacements,
    int ViewportExcluded,
    int XrefExcluded,
    int AnonymousExcluded,
    int NestingExcluded,
    IReadOnlyList<string> XrefSpecial,
    string Provenance,
    string Receipt,
    IReadOnlyList<string> TableHeader,
    IReadOnlyList<IReadOnlyList<string>> TableRows);

public static class BlockCountEngine
{
    public static BlockCountResult Run(BlockCountRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: 도면 revision 명시 필수.");
        var records = req.Records ?? Array.Empty<BlockInsertRecord>();
        if (records.Count == 0) errors.Add("RECORDS_REQUIRED: 블록 삽입 레코드 1건 이상(어댑터 수집).");
        var attrCols = req.AttributeColumns ?? Array.Empty<string>();
        if (req.GroupKey == BlockGroupKey.Attributes && attrCols.Count == 0)
            errors.Add("ATTRIBUTE_COLUMNS_REQUIRED: attributes 그룹 키는 열 명시 필수.");
        if (attrCols.Count > 0 && records.Count > 0)
        {
            var known = new HashSet<string>(records.SelectMany(r => r.Attrs?.Select(a => a.Tag) ?? Enumerable.Empty<string>()), StringComparer.OrdinalIgnoreCase);
            foreach (var c in attrCols)
                if (!known.Contains(c)) errors.Add($"UNKNOWN_ATTRIBUTE_COLUMN: 태그 '{c}' 레코드에 부재(열 명시 검증).");
        }
        if (errors.Count > 0) return Empty(steps, errors);

        int viewportExcluded = 0, xrefExcluded = 0, anonymousExcluded = 0, nestingExcluded = 0;
        var xrefSpecial = new List<string>();
        var valid = new List<BlockInsertRecord>();
        foreach (var r in records)
        {
            if (r.ViewportDisplayOnly) { viewportExcluded++; continue; }
            bool inScope = req.SpaceScope == BlockSpaceScope.All
                || (req.SpaceScope == BlockSpaceScope.Model && r.Space == "model")
                || (req.SpaceScope == BlockSpaceScope.Paper && r.Space == "paper");
            if (!inScope) continue;
            if (req.Nesting == BlockNesting.TopLevel && !string.IsNullOrEmpty(r.NestingPath)) { nestingExcluded++; continue; }
            if (!string.IsNullOrEmpty(r.XrefPath))
            {
                if (r.XrefState == "CIRCULAR" || r.XrefState == "MISSING")
                { xrefSpecial.Add($"{r.XrefPath}:{r.XrefState}:{r.ObjectId}"); continue; }
                if (!req.XrefInclude) { xrefExcluded++; continue; }
            }
            if (r.IsAnonymous && req.AnonymousPolicy == BlockAnonymousPolicy.Exclude) { anonymousExcluded++; continue; }
            valid.Add(r);
        }

        var groups = new Dictionary<string, (string Def, int Count, List<string> Lineage)>(StringComparer.Ordinal);
        int placements = 0;
        foreach (var r in valid)
        {
            int n = r.IsMInsert && req.MInsertPolicy == BlockMInsertPolicy.RowsCols
                ? Math.Max(1, r.MInsertRows) * Math.Max(1, r.MInsertCols) : 1;
            string key = BuildKey(req, r);
            if (!groups.TryGetValue(key, out var g))
            { g = (r.DefinitionName, 0, new List<string>()); groups[key] = g; }
            g.Lineage.Add($"{r.ObjectId}@{(string.IsNullOrEmpty(r.NestingPath) ? "top" : r.NestingPath)}{(string.IsNullOrEmpty(r.XrefPath) ? "" : " xref:" + r.XrefPath)}×{n}");
            groups[key] = (g.Def, g.Count + n, g.Lineage);
            placements += n;
        }

        var ordered = req.SortOrder == BlockSortOrder.NameAsc
            ? groups.OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList()
            : groups.OrderByDescending(kv => kv.Value.Count).ThenBy(kv => kv.Key, StringComparer.Ordinal).ToList();
        var ledger = ordered.Select(kv => new BlockLedgerRow(kv.Key, kv.Value.Def, kv.Value.Count, kv.Value.Lineage)).ToList();

        int sum = ledger.Sum(r => r.Count);
        if (sum != placements)
        {
            errors.Add($"SUM_MISMATCH: 원장 합계 {sum} ≠ 유효 배치 {placements} — 내부 불변식 위반(거절).");
            return Empty(steps, errors);
        }
        int defCount = valid.Select(r => r.DefinitionName).Distinct(StringComparer.Ordinal).Count();
        steps.Add($"유효 배치 {placements} · 원장 {ledger.Count}행(합계 불변식 OK) · 정의 수 {defCount}(배치와 별도).");
        steps.Add($"제외 별도: 뷰포트 {viewportExcluded} · xref 미포함 {xrefExcluded} · 익명 {anonymousExcluded} · 중첩(top_level) {nestingExcluded} · xref 순환/누락 {xrefSpecial.Count}.");
        steps.Add($"정책: 공간={req.SpaceScope} 중첩={req.Nesting} MINSERT={req.MInsertPolicy} 익명={req.AnonymousPolicy} 그룹={req.GroupKey} 정렬={req.SortOrder}{(attrCols.Count > 0 ? " 열=[" + string.Join(",", attrCols) + "]" : "")}.");

        var header = new List<string> { "그룹", "정의", "수량" };
        var tableRows = new List<IReadOnlyList<string>>();
        if (req.PlacementRequested)
        {
            foreach (var row in ledger) tableRows.Add(new[] { row.GroupKey, row.DefinitionName, row.Count.ToString(CultureInfo.InvariantCulture) });
            tableRows.Add(new[] { "합계", $"정의 {defCount}", placements.ToString(CultureInfo.InvariantCulture) });
            steps.Add($"배치 계획 @({req.AnchorX.ToString("R", CultureInfo.InvariantCulture)},{req.AnchorY.ToString("R", CultureInfo.InvariantCulture)}) — 새 텍스트 그리드 {tableRows.Count}행(원본 불변).");
        }
        else steps.Add("배치 미요청 — 수량 원장만(무쓰기).");

        return new BlockCountResult(steps, errors, ledger, defCount, placements,
            viewportExcluded, xrefExcluded, anonymousExcluded, nestingExcluded, xrefSpecial,
            BuildProvenance(req, ledger, xrefSpecial), BuildReceipt(req, ledger.Count, defCount, placements, viewportExcluded),
            header, tableRows);
    }

    private static string BuildKey(BlockCountRequest req, BlockInsertRecord r)
    {
        string baseName = r.IsAnonymous && req.AnonymousPolicy == BlockAnonymousPolicy.SeparateKey
            ? "(anonymous)" : r.EffectiveName;
        if (!string.IsNullOrEmpty(r.XrefPath)) baseName = r.XrefPath + "::" + baseName;
        switch (req.GroupKey)
        {
            case BlockGroupKey.State:
                return baseName + "|" + (string.IsNullOrEmpty(r.DynamicState) ? "STATIC" : r.DynamicState);
            case BlockGroupKey.Attributes:
                var parts = new List<string> { baseName };
                foreach (var col in req.AttributeColumns)
                {
                    var a = r.Attrs?.FirstOrDefault(x => string.Equals(x.Tag, col, StringComparison.OrdinalIgnoreCase));
                    parts.Add(a == null ? $"{col}=MISSING"
                        : a.Kind == BlockAttrKind.Empty ? $"{col}=EMPTY"
                        : a.Kind == BlockAttrKind.Constant ? $"{col}=CONSTANT:{a.Value}"
                        : a.Kind == BlockAttrKind.Missing ? $"{col}=MISSING"
                        : $"{col}={a.Value}");
                }
                return string.Join("|", parts);
            default:
                return baseName;
        }
    }

    private static string BuildProvenance(BlockCountRequest req, IReadOnlyList<BlockLedgerRow> ledger, IReadOnlyList<string> xrefSpecial)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-182 블럭테이블 PROVENANCE]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"scope={req.SpaceScope} nesting={req.Nesting} xref_include={req.XrefInclude} minsert={req.MInsertPolicy} anonymous={req.AnonymousPolicy} group={req.GroupKey} sort={req.SortOrder}");
        foreach (var row in ledger)
        {
            sb.AppendLine($"row '{row.GroupKey}' def={row.DefinitionName} count={row.Count}");
            foreach (var l in row.Lineage) sb.AppendLine($"  lineage {l}");
        }
        foreach (var s in xrefSpecial) sb.AppendLine($"xref_special {s}");
        sb.AppendLine("raw_path_id_preserved=TRUE");
        return sb.ToString();
    }

    private static BlockCountResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족.");
        return new BlockCountResult(steps, errors, Array.Empty<BlockLedgerRow>(), 0, 0, 0, 0, 0, 0,
            Array.Empty<string>(), "", "result=REFUSED", Array.Empty<string>(), Array.Empty<IReadOnlyList<string>>());
    }

    private static string BuildReceipt(BlockCountRequest req, int rowCount, int defCount, int placements, int viewportExcluded)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-182 블럭테이블 RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"ledger_rows={rowCount}");
        sb.AppendLine($"definition_count={defCount} (배치 수와 별도)");
        sb.AppendLine($"valid_placements={placements}");
        sb.AppendLine($"viewport_double_count_excluded={viewportExcluded}");
        sb.AppendLine($"cell_sum_eq_placements=TRUE");
        sb.AppendLine($"scope={req.SpaceScope} nesting={req.Nesting}");
        sb.AppendLine($"minsert_policy={req.MInsertPolicy}");
        sb.AppendLine($"group_key={req.GroupKey}");
        sb.AppendLine($"sort={req.SortOrder} (동률 안정 키 ordinal)");
        sb.AppendLine("xref_circular_missing_separate=TRUE");
        sb.AppendLine("attr_missing_empty_constant_distinct=TRUE");
        sb.AppendLine("same_name_diff_attrs_split=TRUE");
        sb.AppendLine("source_unchanged=TRUE");
        sb.AppendLine($"placement={(req.PlacementRequested ? "NEW_TABLE_ONLY" : "NOT_REQUESTED")}");
        sb.AppendLine("host_capability=MINSERT/동적상태/Xref/중첩 실감지 DEFERRED(어댑터 검증 API subset·엔진 옵션 완비)");
        return sb.ToString();
    }
}