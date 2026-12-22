using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record RwdRow(double Station, double? Ground, double? Planned, double? Foundation, bool SegmentBreak, string Provenance);

public sealed record RwdFrame(
    double OriginX, double OriginY, double PaperUnitMm, double HorizontalScale, double VerticalScale,
    int Direction, double RefStation, double RefElevation);

public sealed record RwdRequest(
    string ExpectedRevision, string ActualRevision, string Unit, string Crs, string Datum, string StyleName,
    IReadOnlyList<RwdRow> Rows, RwdFrame Frame);

public sealed record RwdPoint(double Station, double X, double? Ground, double? Planned, double? Foundation);
public sealed record RwdSegment(string Level, int FromRow, int ToRow, IReadOnlyList<RwdPoint> Points);
public sealed record RwdMapping(string Level, double Station, double Value, double X, double Y);
public sealed record RwdFinding(string Code, string Severity, string Reference, string Message, bool DiagnosticOnly);

public sealed record RwdResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<RwdFinding> Findings,
    IReadOnlyList<RwdSegment> Segments, IReadOnlyList<RwdMapping> Mappings,
    int GroundPoints, int PlannedPoints, int FoundationPoints, int StepBreakCount, int GapCount,
    bool SourceReadOnly, bool NoStructuralAssertion, bool LevelsMeaningSeparated, bool RawRenderMappingKept,
    string Manifest, string ResultRevision, string Provenance, string Receipt);

public static class RetWallDevEngine
{
    public static RwdResult Run(RwdRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var findings = new List<RwdFinding>();
        var segments = new List<RwdSegment>();
        var mappings = new List<RwdMapping>();

        var frameIn = req.Frame;
        var fr = frameIn ?? new RwdFrame(0, 0, 0, 0, 0, 1, 0, 0);
        var rows = req.Rows ?? new List<RwdRow>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: expected '{req.ExpectedRevision}' actual '{req.ActualRevision}' — 재대조.");
        if (string.IsNullOrWhiteSpace(req.Unit)) errors.Add("UNKNOWN_UNIT: 단위 명시 없이는 level 해석 금지.");
        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("UNKNOWN_CRS: 좌표계 명시 없이는 view 변환 금지.");
        if (string.IsNullOrWhiteSpace(req.Datum)) errors.Add("DATUM_UNKNOWN: 기준면 명시 없이는 level 변환 금지.");
        if (string.IsNullOrWhiteSpace(req.StyleName)) errors.Add("STYLE_REQUIRED: 출력 스타일 명시.");
        if (rows.Count < 2) errors.Add("INCOMPLETE_INPUT: 행 2개 미만 — 전개도 불가.");
        if (frameIn == null) errors.Add("SETTINGS_REQUIRED: view frame 없음.");
        if (fr.HorizontalScale <= 0 || fr.VerticalScale <= 0) errors.Add("INVALID_SCALE: H/V 분모는 양수.");
        if (fr.PaperUnitMm <= 0) errors.Add("INVALID_SCALE: paper-unit factor q 양수 필요.");
        if (fr.Direction != 1 && fr.Direction != -1) errors.Add("INVALID_SCALE: 방향은 +1/-1만.");

        for (int i = 1; i < rows.Count; i++)
        {
            if (rows[i].Station < rows[i - 1].Station)
            {
                errors.Add("NONMONOTONIC_STATION: station " + rows[i].Station.ToString("F3", CultureInfo.InvariantCulture) +
                    " < 이전 " + rows[i - 1].Station.ToString("F3", CultureInfo.InvariantCulture) + " — 순서 재확인.");
                break;
            }
            if (Math.Abs(rows[i].Station - rows[i - 1].Station) < 1e-12)
            {
                errors.Add("DUPLICATE_CONFLICT: station " + rows[i].Station.ToString("F3", CultureInfo.InvariantCulture) + " 중복 — 임의 병합 금지.");
                break;
            }
        }
        foreach (var r in rows)
        {
            if (!r.Ground.HasValue && !r.Planned.HasValue && !r.Foundation.HasValue)
                errors.Add("MISSING_LEVEL: station " + r.Station.ToString("F3", CultureInfo.InvariantCulture) + "에 지반/계획/기초 level이 모두 없음 — 수치 생성 금지.");
        }

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(순서·단위·기준면·level 존재·frame 확인).");
            return new RwdResult(steps, errors, findings, segments, mappings, 0, 0, 0, 0, 0,
                true, true, true, true, "", req.ActualRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        double q = fr.PaperUnitMm;
        int gCount = 0, pCount = 0, fCount = 0, gaps = 0;
        int stepBreaks = rows.Count(r => r.SegmentBreak);
        foreach (var r in rows.Where(r => r.SegmentBreak))
            findings.Add(new RwdFinding("STEP_BREAK", "INFO", "station " + r.Station.ToString("F3", CultureInfo.InvariantCulture),
                "명시 단절 지점 — level별 trace를 분리(누락·보간 금지)", true));

        foreach (var level in new[] { "GROUND", "PLANNED", "FOUNDATION" })
        {
            var cur = new List<RwdPoint>();
            int curFrom = 0, curTo = 0;
            for (int i = 0; i < rows.Count; i++)
            {
                var r = rows[i];
                double? v = level == "GROUND" ? r.Ground : (level == "PLANNED" ? r.Planned : r.Foundation);
                if (!v.HasValue)
                {
                    if (cur.Count >= 2) segments.Add(new RwdSegment(level, curFrom, curTo, cur));
                    cur = new List<RwdPoint>();
                    gaps++;
                    findings.Add(new RwdFinding("LEVEL_GAP", "INFO", level + "@" + r.Station.ToString("F3", CultureInfo.InvariantCulture),
                        "level 결측 — 0 대체 없이 trace 단절", true));
                    continue;
                }
                if (r.SegmentBreak && cur.Count > 0)
                {
                    if (cur.Count >= 2) segments.Add(new RwdSegment(level, curFrom, curTo, cur));
                    cur = new List<RwdPoint>();
                }
                double x = fr.OriginX + fr.Direction * q * (r.Station - fr.RefStation) / fr.HorizontalScale;
                double y = fr.OriginY + q * (v.Value - fr.RefElevation) / fr.VerticalScale;
                if (cur.Count == 0) curFrom = i;
                curTo = i;
                cur.Add(new RwdPoint(r.Station, x, r.Ground, r.Planned, r.Foundation));
                mappings.Add(new RwdMapping(level, r.Station, v.Value, x, y));
                if (level == "GROUND") gCount++; else if (level == "PLANNED") pCount++; else fCount++;
            }
            if (cur.Count >= 2) segments.Add(new RwdSegment(level, curFrom, curTo, cur));
        }

        steps.Add($"옹벽전개도(CREATE) · sheet '{req.ExpectedRevision}' · 단위 {req.Unit} · 기준면 {req.Datum} · 스타일 {req.StyleName}.");
        steps.Add($"(s,z) view 변환: x=x0+dir*q*(s-s0)/H, y=y0+q*(z-z0)/V (q={q:F3}, H1:{fr.HorizontalScale:F3}, V1:{fr.VerticalScale:F3}).");
        steps.Add($"level trace 독립: GROUND {gCount}·PLANNED {pCount}·FOUNDATION {fCount} · segment {segments.Count} · 단절 {stepBreaks} · level gap {gaps}.");
        steps.Add("지반고/계획고/기초 의미 분리 · raw-to-render mapping 보존 · 구조 성능/수량 주장 없음 · 기초 level 의미·코너 전개 정책·실제 치수 UNKNOWN.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-104 옹벽전개도 PROVENANCE]");
        sb.AppendLine("levels_meaning_separated=TRUE");
        sb.AppendLine("independent_level_traces=TRUE");
        sb.AppendLine("gap_step_diagnostics_only=TRUE");
        sb.AppendLine("raw_to_render_mapping_kept=TRUE");
        sb.AppendLine("source_read_only=TRUE");
        sb.AppendLine("no_structural_capacity_or_volume_assertion=TRUE");
        sb.AppendLine("reuse=TECH-HOST-001|TECH-PROFILE-003|TECH-PROFILE-008|TECH-QA-001|TECH-UNIT-001");

        var manifest = "[WALLDEV MANIFEST]\nrevision=" + req.ExpectedRevision + "\nunit=" + req.Unit + "\ndatum=" + req.Datum +
            "\nrows=" + rows.Count + "\nsegments=" + segments.Count + "\nground=" + gCount + "\nplanned=" + pCount +
            "\nfoundation=" + fCount + "\nstep_breaks=" + stepBreaks + "\ngaps=" + gaps + "\nmappings=" + mappings.Count;

        var receipt = "[G-104 옹벽전개도 RECEIPT]\ncreated_scope=VIEW_OBJECTS_AND_LABELS_ONLY" +
            "\nstructural_capacity=NOT_ASSERTED\nvolume=NOT_ASSERTED\nsource_read_only=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nundo_scope=CREATED_VIEW_ONLY\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new RwdResult(steps, errors, findings, segments, mappings, gCount, pCount, fCount, stepBreaks, gaps,
            true, true, true, true, manifest, req.ActualRevision, sb.ToString(), receipt);
    }
}