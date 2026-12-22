using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ppiep.Core;


public enum TuMode { Exact, Partial, Resize }
public enum TuValuePolicy { CachedValue, FormulaText, DisplayText }
public enum TuLinkPolicy { Keep, Detach }
public enum TuStylePolicy { Preserve, ApplySource }

public static class TuAnchor
{
    public static bool TryParseRow(string? s, out int row)
    {
        row = 0;
        return int.TryParse(s?.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out row) && row >= 1;
    }

    public static bool TryParseCol(string? s, out int col)
    {
        col = 0;
        var t = s?.Trim() ?? "";
        if (t.Length == 0) return false;
        if (int.TryParse(t, NumberStyles.Integer, CultureInfo.InvariantCulture, out col)) return col >= 1;
        foreach (var ch in t)
        {
            if (!char.IsLetter(ch)) return false;
            col = col * 26 + (char.ToUpperInvariant(ch) - 'A' + 1);
        }
        return col >= 1;
    }
}

public sealed record TuSourceCell(int Row, int Col, string Value, string Formula, bool HasCache, string CacheValue, string Display);
public sealed record TuTargetCell(int Row, int Col, string RefId, string OldValue, bool IsLocked, bool HasLink, string MergeSpan);

public sealed record TuRequest(
    string Revision,
    string TableId,
    string TableRevision,
    int AnchorRow,
    int AnchorCol,
    TuMode Mode,
    TuValuePolicy ValuePolicy,
    TuLinkPolicy LinkPolicy,
    TuStylePolicy StylePolicy,
    bool RemoveExtra,
    IReadOnlyList<TuSourceCell> Source,
    IReadOnlyList<TuTargetCell> Target);

public sealed record TuWrite(string RefId, int Row, int Col, string OldValue, string NewValue, bool DetachLink);
public sealed record TuAddition(int Row, int Col, string Value);
public sealed record TuRemoval(string RefId, int Row, int Col);
public sealed record TuConflict(string CellRef, string Detail);

public sealed record TuResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<TuWrite> Writes,
    IReadOnlyList<TuAddition> Additions,
    IReadOnlyList<TuRemoval> Removals,
    IReadOnlyList<TuConflict> Conflicts,
    IReadOnlyList<string> Impacts,
    string PreSnapshot,
    string PostSnapshot,
    string Provenance,
    string Receipt);

public static class TableUpdateEngine
{
    private static string Sha(string s)
    {
        using var h = SHA256.Create();
        return BitConverter.ToString(h.ComputeHash(Encoding.UTF8.GetBytes(s))).Replace("-", "").ToLowerInvariant();
    }

    public static TuResult Run(TuRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: 도면 revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.TableId)) errors.Add("TABLE_REQUIRED: 대상 표 ID 명시.");
        if (string.IsNullOrWhiteSpace(req.TableRevision)) errors.Add("STALE: 대상 표 revision(해시) 명시 필수.");
        var source = req.Source ?? Array.Empty<TuSourceCell>();
        var target = req.Target ?? Array.Empty<TuTargetCell>();
        if (source.Count == 0) errors.Add("SOURCE_REQUIRED: Excel 범위 스냅샷 1셀 이상.");
        if (target.Count == 0) errors.Add("TABLE_REQUIRED: 대상 표 셀 1건 이상(어댑터 수집).");
        if (req.AnchorRow < 1 || req.AnchorCol < 1) errors.Add("ANCHOR_INVALID: anchor 1-based 양수 명시.");
        if (target.Select(c => (c.Row, c.Col)).Distinct().Count() != target.Count)
            errors.Add("DUPLICATE_TARGET_CELL: 대상 표 셀 좌표 중복 — 매핑 모호(거절).");
        if (errors.Count > 0) return Empty(steps, errors);

        int sMinR = source.Min(c => c.Row), sMaxR = source.Max(c => c.Row);
        int sMinC = source.Min(c => c.Col), sMaxC = source.Max(c => c.Col);
        int tMinR = target.Min(c => c.Row), tMaxR = target.Max(c => c.Row);
        int tMinC = target.Min(c => c.Col), tMaxC = target.Max(c => c.Col);
        int sRows = sMaxR - sMinR + 1, sCols = sMaxC - sMinC + 1;
        int tRows = tMaxR - tMinR + 1, tCols = tMaxC - tMinC + 1;

        if (req.Mode == TuMode.Exact && (sRows != tRows || sCols != tCols))
            errors.Add($"SIZE_MISMATCH: exact 모드 동일 크기만(원본 {sRows}x{sCols} ≠ 대상 {tRows}x{tCols}).");
        int endR = req.AnchorRow + sRows - 1, endC = req.AnchorCol + sCols - 1;
        if (req.Mode == TuMode.Partial && (endR > tMaxR || endC > tMaxC || req.AnchorRow < tMinR || req.AnchorCol < tMinC))
            errors.Add($"OUT_OF_BOUNDS: partial anchor+범위가 대상 표 밖(anchor {req.AnchorRow},{req.AnchorCol} → {endR},{endC} / 표 {tMinR},{tMinC}~{tMaxR},{tMaxC}).");
        if (errors.Count > 0) return Empty(steps, errors);

        string pre = Sha(string.Join("|", target.OrderBy(c => c.Row).ThenBy(c => c.Col).Select(c => $"{c.Row},{c.Col},{c.RefId},{c.OldValue},{c.IsLocked},{c.HasLink},{c.MergeSpan}")));
        var writes = new List<TuWrite>();
        var additions = new List<TuAddition>();
        var removals = new List<TuRemoval>();
        var conflicts = new List<TuConflict>();
        var impacts = new List<string>();
        var byPos = target.ToDictionary(c => (c.Row, c.Col));
        var updated = new HashSet<(int, int)>();

        foreach (var sc in source)
        {
            int tr = req.AnchorRow + (sc.Row - sMinR), tc = req.AnchorCol + (sc.Col - sMinC);
            string cellRef = $"R{tr}C{tc}";
            string newValue = req.ValuePolicy switch
            {
                TuValuePolicy.FormulaText => sc.Formula,
                TuValuePolicy.DisplayText => sc.Display,
                _ => sc.HasCache ? sc.CacheValue : sc.Value,
            };
            if (req.ValuePolicy == TuValuePolicy.CachedValue && !string.IsNullOrEmpty(sc.Formula) && !sc.HasCache)
            { conflicts.Add(new TuConflict(cellRef, "CACHE_UNKNOWN: 수식 캐시 부재 — 쓰기 제외(추정 금지).")); continue; }

            if (!byPos.TryGetValue((tr, tc), out var tcell))
            {
                if (req.Mode == TuMode.Resize)
                {
                    additions.Add(new TuAddition(tr, tc, newValue));
                    impacts.Add($"RESIZE_ADD: {cellRef} 행열 추가(명시 resize 모드).");
                    updated.Add((tr, tc));
                }
                else conflicts.Add(new TuConflict(cellRef, "TARGET_CELL_MISSING: 대상 셀 부재 — exact/partial 쓰기 제외(resize만 추가)."));
                continue;
            }
            if (!string.IsNullOrEmpty(tcell.MergeSpan))
            {
                conflicts.Add(new TuConflict(cellRef, $"MERGE_INTERSECT: 병합 span '{tcell.MergeSpan}' 교차 — 쓰기 제외(병합 보존)."));
                impacts.Add($"MERGE_IMPACT: {cellRef} span '{tcell.MergeSpan}' 기록.");
                continue;
            }
            if (tcell.IsLocked) { conflicts.Add(new TuConflict(cellRef, "LOCKED: 셀 잠금 — 쓰기 제외.")); continue; }
            bool detach = false;
            if (tcell.HasLink)
            {
                if (req.LinkPolicy == TuLinkPolicy.Keep)
                { conflicts.Add(new TuConflict(cellRef, "LINK_CONFLICT: 외부 링크 보존(Keep) — 값 쓰기 제외(명시 Detach만 분리).")); continue; }
                detach = true;
                impacts.Add($"LINK_DETACH: {cellRef} 링크 명시 분리(기록).");
            }
            writes.Add(new TuWrite(tcell.RefId, tr, tc, tcell.OldValue, newValue, detach));
            updated.Add((tr, tc));
        }

        if (req.Mode == TuMode.Resize)
        {
            foreach (var tcell in target)
            {
                bool inSourceRegion = tcell.Row >= req.AnchorRow && tcell.Row <= endR && tcell.Col >= req.AnchorCol && tcell.Col <= endC;
                if (!inSourceRegion)
                {
                    if (req.RemoveExtra)
                    {
                        removals.Add(new TuRemoval(tcell.RefId, tcell.Row, tcell.Col));
                        impacts.Add($"RESIZE_REMOVE: R{tcell.Row}C{tcell.Col} 명시 삭제(RemoveExtra).");
                    }
                    else impacts.Add($"RESIZE_PRESERVE: R{tcell.Row}C{tcell.Col} 범위 밖 보존(삭제 미명시).");
                }
            }
        }
        int preserved = target.Count(c => !updated.Contains((c.Row, c.Col)) && !removals.Any(r => r.RefId == c.RefId));
        steps.Add($"모드={req.Mode} · 쓰기 {writes.Count} · 추가 {additions.Count} · 삭제 {removals.Count} · 충돌 {conflicts.Count} · 비대상 보존 {preserved}.");
        steps.Add($"정책: 값={req.ValuePolicy} 링크={req.LinkPolicy} 스타일={req.StylePolicy}(렌더링 DEFERRED) · 전후 스냅샷 해시 기록·stale 어댑터 재대조·실패 전체 원복(트랜잭션).");

        var postCells = target
            .Where(c => !removals.Any(r => r.RefId == c.RefId))
            .Select(c =>
            {
                var w = writes.FirstOrDefault(x => x.RefId == c.RefId);
                return $"{c.Row},{c.Col},{c.RefId},{(w != null ? w.NewValue : c.OldValue)},{c.IsLocked},{(w != null && w.DetachLink ? false : c.HasLink)},{c.MergeSpan}";
            })
            .Concat(additions.Select(a => $"{a.Row},{a.Col},NEW,{a.Value},false,false,"))
            .OrderBy(s => s, StringComparer.Ordinal);
        string post = Sha(string.Join("|", postCells));

        return new TuResult(steps, errors, writes, additions, removals, conflicts, impacts, pre, post,
            BuildProvenance(req, writes, conflicts, impacts), BuildReceipt(req, writes.Count, additions.Count, removals.Count, conflicts.Count, preserved));
    }

    private static string BuildProvenance(TuRequest req, IReadOnlyList<TuWrite> writes, IReadOnlyList<TuConflict> conflicts, IReadOnlyList<string> impacts)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-206 TableUpdate PROVENANCE]");
        sb.AppendLine($"revision={req.Revision} table_id={req.TableId} table_revision={req.TableRevision}");
        sb.AppendLine($"anchor=({req.AnchorRow},{req.AnchorCol}) mode={req.Mode} value={req.ValuePolicy} link={req.LinkPolicy} style={req.StylePolicy} remove_extra={req.RemoveExtra}");
        foreach (var w in writes) sb.AppendLine($"write {w.RefId} R{w.Row}C{w.Col}: '{w.OldValue}' → '{w.NewValue}' detach={w.DetachLink}");
        foreach (var c in conflicts) sb.AppendLine($"conflict {c.CellRef}: {c.Detail}");
        foreach (var i in impacts) sb.AppendLine($"impact {i}");
        sb.AppendLine("workbook_read_only=TRUE");
        sb.AppendLine("pre_post_snapshot=TRUE");
        return sb.ToString();
    }

    private static TuResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족.");
        return new TuResult(steps, errors, Array.Empty<TuWrite>(), Array.Empty<TuAddition>(), Array.Empty<TuRemoval>(),
            Array.Empty<TuConflict>(), Array.Empty<string>(), "", "", "", "result=REFUSED");
    }

    private static string BuildReceipt(TuRequest req, int writes, int adds, int removes, int conflicts, int preserved)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-206 TableUpdate RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"table_id={req.TableId}");
        sb.AppendLine($"mode={req.Mode}");
        sb.AppendLine($"writes={writes} additions={adds} removals={removes} conflicts={conflicts}");
        sb.AppendLine($"nontarget_preserved={preserved}");
        sb.AppendLine($"value_policy={req.ValuePolicy}");
        sb.AppendLine($"link_policy={req.LinkPolicy}");
        sb.AppendLine($"style_policy={req.StylePolicy} (rendering DEFERRED)");
        sb.AppendLine("merge_intersect_precheck=TRUE");
        sb.AppendLine("locked_precheck=TRUE");
        sb.AppendLine("link_conflict_precheck=TRUE");
        sb.AppendLine("stale_revision_rejected=ADAPTER_REHASH");
        sb.AppendLine("atomic_undo=HOST_TRANSACTION (실패 시 전체 원복·성공 단정 없음)");
        sb.AppendLine("workbook_read_only=TRUE");
        sb.AppendLine("table_model=TEXT_GRID (TABLE_ENTITY_DEFERRED·검증 DBText API)");
        sb.AppendLine("link_model=LINK_MODEL_DEFERRED (텍스트 그리드 실링크 부재·엔진 옵션 합성 검증)");
        return sb.ToString();
    }
}