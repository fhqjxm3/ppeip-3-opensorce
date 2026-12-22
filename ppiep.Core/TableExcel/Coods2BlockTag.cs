using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum C2tNormalization { NONE, TRIM_UPPER }

public sealed record C2tHeader(string Column, string RawHeader);
public sealed record C2tHeaderMap(string RawHeader, string AttributeTag);
public sealed record C2tValue(string Header, string? Value);
public sealed record C2tRow(int RowIndex, string Key, double X, double Y, double? Z, double? RotationDeg, IReadOnlyList<C2tValue> Values);
public sealed record C2tDefinition(string BlockName, IReadOnlyList<string> AttributeTags, double Scale, string Layer);
public sealed record C2tPlacement(
    string EntityId, int RowIndex, string Key, string BlockName, double X, double Y, double? Z,
    double RotationDeg, double Scale, string Layer, IReadOnlyList<E2bAttribute> Attributes);
public sealed record C2tConflict(string Kind, string Reference, string Detail);

public sealed record C2tResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<C2tPlacement> Placements,
    IReadOnlyList<C2tConflict> Conflicts, int BoundAttributeCount,
    bool NewInstancesOnly, bool SourceRowsUnchanged, bool RawHeaderPreserved, bool DuplicateNormalizedRejected,
    string Manifest, string ResultRevision, string Provenance, string Receipt);

public static class Coods2BlockTagEngine
{
    public static C2tResult Run(
        string expectedRevision, string actualRevision, C2tNormalization normalization,
        IReadOnlyList<C2tHeader> headers, IReadOnlyList<C2tHeaderMap> map, C2tDefinition definition,
        IReadOnlyList<C2tRow> rows)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var placements = new List<C2tPlacement>();
        var conflicts = new List<C2tConflict>();

        var hdrs = headers ?? new List<C2tHeader>();
        var maps = map ?? new List<C2tHeaderMap>();
        var rs = rows ?? new List<C2tRow>();
        var def = definition ?? new C2tDefinition("", new List<string>(), 0, "");

        if (string.IsNullOrWhiteSpace(expectedRevision) || expectedRevision != actualRevision)
            errors.Add($"STALE_REVISION: expected '{expectedRevision}' actual '{actualRevision}' — 재대조.");
        if (hdrs.Count == 0) errors.Add("UNSUPPORTED: 헤더 스냅샷 없음 — TAG-HEADER-MAP 불가.");
        if (maps.Count == 0) errors.Add("UNSUPPORTED: 헤더→속성(TAG) 맵 없음.");
        if (definition == null || string.IsNullOrWhiteSpace(def.BlockName))
            errors.Add("UNSUPPORTED: 블록 정의(이름) 없음 — INSERT 불가.");
        if (def.Scale <= 0 || string.IsNullOrWhiteSpace(def.Layer))
            errors.Add("UNSUPPORTED: 블록 축척/레이어 명시 필요.");
        if (rs.Count == 0) errors.Add("INCOMPLETE_INPUT: 좌표 행 없음.");

        foreach (var r in rs)
        {
            if (double.IsNaN(r.X) || double.IsNaN(r.Y) || double.IsInfinity(r.X) || double.IsInfinity(r.Y)
                || (r.Z.HasValue && (double.IsNaN(r.Z.Value) || double.IsInfinity(r.Z.Value)))
                || (r.RotationDeg.HasValue && (double.IsNaN(r.RotationDeg.Value) || double.IsInfinity(r.RotationDeg.Value))))
                errors.Add("INCOMPLETE_INPUT: row " + r.RowIndex + " 좌표/회전 비유한값 — 계획 불가.");
        }

        string CompareKey(string raw)
        {
            if (normalization == C2tNormalization.TRIM_UPPER) return (raw ?? "").Trim().ToUpperInvariant();
            return raw ?? "";
        }
        var groups = hdrs.GroupBy(h => CompareKey(h.RawHeader)).Where(g => g.Count() > 1).ToList();
        if (groups.Count > 0)
        {
            foreach (var g in groups)
                conflicts.Add(new C2tConflict("DUPLICATE_NORMALIZED_HEADER", g.Key,
                    "정규화 비교키 중복 " + g.Count() + "건(원시: " + string.Join("/", g.Select(x => x.RawHeader)) + ")"));
            errors.Add("UNSUPPORTED: 중복 정규화 태그 " + groups.Count + "건 — 임의 병합 금지(헤더 재확인).");
        }
        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(revision·헤더/맵·정의·좌표 유한성·중복 태그 확인).");
            return new C2tResult(steps, errors, placements, conflicts, 0,
                true, true, true, groups.Count > 0, "", actualRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        int bound = 0;
        foreach (var r in rs)
        {
            var attrs = new List<E2bAttribute>();
            foreach (var m in maps)
            {
                var cell = r.Values?.FirstOrDefault(v => string.Equals(v.Header, m.RawHeader, StringComparison.Ordinal));
                if (cell == null)
                {
                    conflicts.Add(new C2tConflict("MISSING_HEADER_CELL", "row " + r.RowIndex + " [" + m.RawHeader + "]",
                        "행에 해당 헤더 셀 없음 — 빈 값 대체 금지"));
                    continue;
                }
                if (def.AttributeTags == null || !def.AttributeTags.Contains(m.AttributeTag))
                {
                    conflicts.Add(new C2tConflict("UNMATCHED_TAG", def.BlockName + " [" + m.AttributeTag + "]",
                        "블록 정의에 해당 속성 없음 — 속성 생성 금지"));
                    continue;
                }
                attrs.Add(new E2bAttribute(m.AttributeTag, cell.Value ?? ""));
                bound++;
            }
            placements.Add(new C2tPlacement(
                "INS:" + def.BlockName + ":" + r.RowIndex.ToString("D4", CultureInfo.InvariantCulture),
                r.RowIndex, r.Key, def.BlockName, r.X, r.Y, r.Z,
                r.RotationDeg ?? 0.0, def.Scale, def.Layer, attrs));
        }

        steps.Add($"Coods2BlockTag(INSERT) · 정의 '{def.BlockName}' · 좌표 {rs.Count}행 · 배치 {placements.Count} · 바인딩 {bound} · 충돌 {conflicts.Count}.");
        steps.Add($"헤더 {hdrs.Count} · 맵 {maps.Count} · 정규화 {normalization} — 원시 헤더 보존, 비교키는 중복 판정에만 사용.");
        steps.Add("new instances with mapped tags only · source rows unchanged(Excel read-only) · 정의에 없는 속성 생성 금지.");
        steps.Add("계약 본문(TAG-HEADER-MAP-001) 필드 미기재·호스트별 Unicode 정규화·중복 TAG 처리 미확정 → UNKNOWN(추정 금지).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-194 Coods2BlockTag PROVENANCE]");
        sb.AppendLine("raw_header_and_compare_key_separated=TRUE");
        sb.AppendLine("duplicate_normalized_tag_rejected=TRUE");
        sb.AppendLine("new_instances_with_mapped_tags_only=TRUE");
        sb.AppendLine("source_rows_unchanged=TRUE");
        sb.AppendLine("attribute_creation_prohibited=TRUE");
        sb.AppendLine("reuse=TECH-TAG-HEADER-MAP-001");

        var manifest = "[COODS2BLOCKTAG MANIFEST]\nrevision=" + expectedRevision + "\nblock=" + def.BlockName +
            "\nnormalization=" + normalization + "\nrows=" + rs.Count + "\nplacements=" + placements.Count +
            "\nbound_attributes=" + bound + "\nconflicts=" + conflicts.Count +
            "\nscale=" + def.Scale.ToString("F3", CultureInfo.InvariantCulture) + "\nlayer=" + def.Layer;

        var receipt = "[G-194 Coods2BlockTag RECEIPT]\nplanned_instances=" + placements.Count +
            "\nwrite_scope=NEW_INSTANCES_ONLY\nexcel_unchanged=TRUE\nsource_rows_unchanged=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nundo_scope=CREATED_INSTANCES_ONLY\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new C2tResult(steps, errors, placements, conflicts, bound, true, true, true, true,
            manifest, actualRevision, sb.ToString(), receipt);
    }
}