using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record EabExcelRow(string RowId, string PrefixRaw, string NumberRaw, IReadOnlyList<EabField> Fields);
public sealed record EabField(string Column, string RawValue);
public sealed record EabBlockRef(string RefId, IReadOnlyList<AttTagValue> Tags);
public sealed record EabFieldMap(string ExcelColumn, string TargetTag);

public sealed record EabRequest(
    string ExcelRevision,
    string BlockRevision,
    IReadOnlyList<EabExcelRow> Rows,
    IReadOnlyList<EabBlockRef> Blocks,
    string PrefixTag,
    string NumberTag,
    IReadOnlyList<EabFieldMap> FieldMap,
    LeadingZeroPolicy ZeroPolicy);

public sealed record EabWrite(string RefId, string Tag, string NewRaw, string ExcelRowId);
public sealed record EabCollision(string Key, string Side, string Detail);

public sealed record EabResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<EabWrite> Writes,
    IReadOnlyList<EabCollision> Collisions,
    IReadOnlyList<string> ZeroLossDiagnostics,
    IReadOnlyList<string> Unmatched,
    IReadOnlyList<string> MissingTags,
    string Provenance,
    string Receipt);

public static class EabEngine
{
    public static EabResult Run(EabRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.ExcelRevision)) errors.Add("STALE: Excel revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.BlockRevision)) errors.Add("STALE: 도면 revision 명시 필수.");
        var rows = req.Rows ?? Array.Empty<EabExcelRow>();
        var blocks = req.Blocks ?? Array.Empty<EabBlockRef>();
        var map = req.FieldMap ?? Array.Empty<EabFieldMap>();
        if (rows.Count == 0) errors.Add("ROWS_REQUIRED: Excel 행 1건 이상.");
        if (blocks.Count == 0) errors.Add("BLOCKS_REQUIRED: 대상 블록 1건 이상.");
        if (map.Count == 0) errors.Add("FIELDMAP_REQUIRED: Excel열→태그 필드 맵 명시.");
        if (string.IsNullOrWhiteSpace(req.PrefixTag) || string.IsNullOrWhiteSpace(req.NumberTag))
            errors.Add("KEY_TAGS_REQUIRED: 블록 Prefix/Number 태그명 명시 필수.");
        if (errors.Count > 0) return Empty(steps, errors);

        string NumKey(string raw) => req.ZeroPolicy == LeadingZeroPolicy.Normalize
            ? NumberFinder.NormalizeValue(raw, LeadingZeroPolicy.Normalize) : raw;
        string Tuple(string prefix, string num) => prefix + "\u0001" + NumKey(num);

        var excelKeys = rows.Select(r => Tuple(r.PrefixRaw, r.NumberRaw)).ToList();
        var blockKeys = blocks.Select(b =>
        {
            string p = b.Tags.FirstOrDefault(t => t.Tag == req.PrefixTag)?.RawValue ?? "";
            string n = b.Tags.FirstOrDefault(t => t.Tag == req.NumberTag)?.RawValue ?? "";
            return Tuple(p, n);
        }).ToList();

        var collisions = new List<EabCollision>();
        var excelDup = new HashSet<string>(excelKeys.GroupBy(k => k, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key), StringComparer.Ordinal);
        var blockDup = new HashSet<string>(blockKeys.GroupBy(k => k, StringComparer.Ordinal).Where(g => g.Count() > 1).Select(g => g.Key), StringComparer.Ordinal);
        foreach (var k in excelDup) collisions.Add(new EabCollision(k.Replace('\u0001', '+'), "EXCEL", "복수 행 동일 복합키 — 매칭 제외(자동 첫 매칭 금지)."));
        foreach (var k in blockDup) collisions.Add(new EabCollision(k.Replace('\u0001', '+'), "BLOCK", "복수 블록 동일 복합키 — 매칭 제외(유일 매칭만)."));

        var writes = new List<EabWrite>();
        var unmatched = new List<string>();
        var missingTags = new List<string>();
        var zeroLoss = new List<string>();
        int matched = 0;
        for (int i = 0; i < rows.Count; i++)
        {
            string ek = excelKeys[i];
            if (excelDup.Contains(ek)) continue;
            var hits = new List<int>();
            for (int j = 0; j < blocks.Count; j++)
                if (blockKeys[j] == ek && !blockDup.Contains(ek)) hits.Add(j);
            if (hits.Count == 0)
            {
                unmatched.Add($"{rows[i].RowId}({rows[i].PrefixRaw}+{rows[i].NumberRaw})");
                if (req.ZeroPolicy == LeadingZeroPolicy.Preserve)
                {
                    string norm = Tuple(rows[i].PrefixRaw, NumberFinder.NormalizeValue(rows[i].NumberRaw, LeadingZeroPolicy.Normalize));
                    for (int j = 0; j < blocks.Count; j++)
                    {
                        string braw = blockKeys[j];
                        string bnorm = Tuple(blocks[j].Tags.FirstOrDefault(t => t.Tag == req.PrefixTag)?.RawValue ?? "",
                            NumberFinder.NormalizeValue(blocks[j].Tags.FirstOrDefault(t => t.Tag == req.NumberTag)?.RawValue ?? "", LeadingZeroPolicy.Normalize));
                        if (bnorm == norm && braw != ek)
                            zeroLoss.Add($"LEADING_ZERO_SUSPECT: Excel '{rows[i].NumberRaw}' ↔ 블록 '{blocks[j].Tags.FirstOrDefault(t => t.Tag == req.NumberTag)?.RawValue}' (정규화 동치·원시 불일치 — 정책 선택 필요, 자동 채택 없음).");
                    }
                }
                continue;
            }
            if (hits.Count > 1) { collisions.Add(new EabCollision(ek.Replace('\u0001', '+'), "BLOCK", "유일 매칭 아님(복수 적중) — 쓰기 제외.")); continue; }
            var b = blocks[hits[0]];
            matched++;
            foreach (var m in map)
            {
                var field = rows[i].Fields.FirstOrDefault(f => f.Column == m.ExcelColumn);
                if (field == null) { missingTags.Add($"{rows[i].RowId}: Excel열 '{m.ExcelColumn}' 부재."); continue; }
                if (!b.Tags.Any(t => t.Tag == m.TargetTag)) { missingTags.Add($"{b.RefId}: 태그 '{m.TargetTag}' 부재 — 쓰기 제외."); continue; }
                writes.Add(new EabWrite(b.RefId, m.TargetTag, field.RawValue, rows[i].RowId));
            }
        }
        steps.Add($"유일 매칭 {matched}행 · 쓰기 계획 {writes.Count}건 · 충돌 {collisions.Count} · 미매칭 {unmatched.Count} · 태그/열 부재 {missingTags.Count} · 선행0 의심 {zeroLoss.Count}.");
        steps.Add($"정책: ZeroPolicy={req.ZeroPolicy} · 문자열 튜플 비교(숫자 강제 변환 없음) · 키 태그 {req.PrefixTag}/{req.NumberTag}.");
        steps.Add("워크북 읽기 전용(저장 경로 부재)·쓰기는 어댑터 명시 동의+전건 성공 트랜잭션만.");

        return new EabResult(steps, errors, writes, collisions, zeroLoss, unmatched, missingTags,
            BuildProvenance(req, writes, collisions), BuildReceipt(req, matched, writes.Count, collisions.Count));
    }

    private static string BuildProvenance(EabRequest req, IReadOnlyList<EabWrite> writes, IReadOnlyList<EabCollision> collisions)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-190 Excel2AttBlock PROVENANCE]");
        sb.AppendLine($"excel_revision={req.ExcelRevision}");
        sb.AppendLine($"block_revision={req.BlockRevision}");
        sb.AppendLine($"zero_policy={req.ZeroPolicy}");
        foreach (var r in req.Rows) sb.AppendLine($"excel_row {r.RowId}: prefix='{r.PrefixRaw}' number='{r.NumberRaw}'");
        foreach (var m in req.FieldMap) sb.AppendLine($"map {m.ExcelColumn} -> {m.TargetTag}");
        foreach (var w in writes) sb.AppendLine($"write {w.RefId}.{w.Tag}='{w.NewRaw}' from={w.ExcelRowId}");
        foreach (var c in collisions) sb.AppendLine($"collision [{c.Side}] {c.Key}: {c.Detail}");
        sb.AppendLine("string_tuple_compare=TRUE");
        sb.AppendLine("retained_raw=TRUE");
        return sb.ToString();
    }

    private static EabResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족.");
        return new EabResult(steps, errors, Array.Empty<EabWrite>(), Array.Empty<EabCollision>(),
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), "", "result=REFUSED");
    }

    private static string BuildReceipt(EabRequest req, int matched, int writeCount, int collisionCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-190 Excel2AttBlock RECEIPT]");
        sb.AppendLine($"excel_revision={req.ExcelRevision}");
        sb.AppendLine($"block_revision={req.BlockRevision}");
        sb.AppendLine($"unique_matched={matched} writes={writeCount} collisions={collisionCount}");
        sb.AppendLine($"zero_policy={req.ZeroPolicy}");
        sb.AppendLine("workbook_read_only=TRUE");
        sb.AppendLine("string_tuple_compare=TRUE");
        sb.AppendLine("both_sides_duplicate_reported=TRUE");
        sb.AppendLine("leading_zero_loss_diagnostic=TRUE");
        sb.AppendLine("unique_match_write_only=TRUE");
        sb.AppendLine("auto_first_match=FORBIDDEN");
        sb.AppendLine("failure_restore=HOST_TRANSACTION_ABORT (성공 단정 없음)");
        return sb.ToString();
    }
}