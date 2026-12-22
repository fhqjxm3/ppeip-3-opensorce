using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum TwdSlopeConvention { FORWARD_RISE, DOWNSTREAM_FALL }
public enum TwdAnomalyPolicy { INCLUDE_AND_FLAG, EXCLUDE_FROM_OUTPUT }
public enum TwdSeverity { INFO, WARN, ERROR }

public sealed record TwdRow(double Station, double? Ground, double? Invert, bool ManualEdited, string Provenance);

public sealed record TwdFinding(string Code, TwdSeverity Severity, string Reference, string Message, string EvidenceKind, bool DiagnosticOnly);

public sealed record TwdFrame(
    double OriginX, double OriginY, double PaperUnitMm, double HorizontalScale, double VerticalScale,
    int Direction, double RefStation, double RefElevation);

public sealed record TwdRequest(
    string SheetRevision, string ExpectedRevision, string Unit, string Datum, string Crs, string StyleName,
    IReadOnlyList<TwdRow> Rows, TwdFrame Frame, TwdSlopeConvention Convention, double MaxAbsGrade, TwdAnomalyPolicy Policy);

public sealed record TwdPoint(double Station, double? Ground, double? Invert, double X, double? YGround, double? YInvert);

public sealed record TwdSpan(int FromRow, int ToRow, IReadOnlyList<TwdPoint> Points, double SignedGrade, string GradePercent, string Kind);

public sealed record TwdResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<TwdFinding> Findings,
    IReadOnlyList<TwdSpan> Spans, int GradeCount, int AnomalyCount, int ExcludedRows,
    bool MissingNotZero, bool GapBlocksGeometry, bool DiagnosticNotCorrection, bool SourceImmutable,
    bool NoStructuralApproval, bool ManualEditsPreserved,
    string Manifest, string ResultRevision, string Provenance, string Receipt);

public static class TempWorksDevEngine
{
    public static TwdResult Run(TwdRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var findings = new List<TwdFinding>();
        var spans = new List<TwdSpan>();

        var frameIn = req.Frame;
        var fr = frameIn ?? new TwdFrame(0, 0, 0, 0, 0, 1, 0, 0);
        var rows = req.Rows ?? new List<TwdRow>();

        if (string.IsNullOrWhiteSpace(req.SheetRevision) || req.SheetRevision != req.ExpectedRevision)
            errors.Add($"STALE_REVISION: sheet '{req.SheetRevision}' expected '{req.ExpectedRevision}' — revision 고정 실패.");
        if (string.IsNullOrWhiteSpace(req.Unit)) errors.Add("UNKNOWN_UNIT: 단위 명시 없이는 구배·표고 계산 금지.");
        if (string.IsNullOrWhiteSpace(req.Datum)) errors.Add("DATUM_UNKNOWN: 기준면 명시 없이는 delta 계산 금지.");
        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("UNKNOWN_CRS: 좌표계 명시 없이는 표시 좌표 생성 금지.");
        if (string.IsNullOrWhiteSpace(req.StyleName)) errors.Add("STYLE_REQUIRED: 출력 스타일 명시.");
        if (rows.Count < 2) errors.Add("INCOMPLETE_INPUT: 행 2개 미만 — 구배·전개도 산출 불가.");
        if (req.MaxAbsGrade <= 0) errors.Add("POLICY_UNSET: 허용 구배 기준(프로젝트별) 명시 없이는 이상치 판정 금지.");
        if (frameIn == null) errors.Add("SETTINGS_REQUIRED: 표시 frame 없음.");
        if (fr.HorizontalScale <= 0 || fr.VerticalScale <= 0) errors.Add("INVALID_SCALE: H/V 분모는 양수.");
        if (fr.PaperUnitMm <= 0) errors.Add("INVALID_SCALE: paper-unit factor q 양수 필요.");
        if (fr.Direction != 1 && fr.Direction != -1) errors.Add("INVALID_SCALE: 방향은 +1/-1만.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(revision·단위·기준면·허용구배·frame 확인).");
            return new TwdResult(steps, errors, findings, spans, 0, 0, 0,
                true, true, true, true, true, true, "", req.ExpectedRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        var sorted = rows.OrderBy(r => r.Station).ToList();
        var validFlags = new List<bool>();
        int anomalyCount = 0;
        foreach (var r in sorted)
        {
            bool both = r.Ground.HasValue && r.Invert.HasValue;
            validFlags.Add(both);
            if (both && r.Invert!.Value > r.Ground!.Value)
            {
                anomalyCount++;
                findings.Add(new TwdFinding("ANOMALY_INVERT_ABOVE_GROUND", TwdSeverity.WARN,
                    "station " + r.Station.ToString("F3", CultureInfo.InvariantCulture),
                    "관저고가 지반고보다 높음 — 진단만(자동 보정 금지)", "OBSERVED", true));
            }
            if (!both)
                findings.Add(new TwdFinding("MISSING_BOUNDARY", TwdSeverity.INFO,
                    "station " + r.Station.ToString("F3", CultureInfo.InvariantCulture),
                    "지반 또는 관저 결측 — 0 대체 금지·해당 기하 차단", "OBSERVED", true));
        }

        int gradeCount = 0;
        for (int i = 1; i < sorted.Count; i++)
        {
            double ds = sorted[i].Station - sorted[i - 1].Station;
            if (ds <= 0)
            {
                findings.Add(new TwdFinding("ZERO_INTERVAL", TwdSeverity.ERROR,
                    "rows " + (i - 1) + ".." + i, "station 간격 Δs <= 0 — 구배 미산출", "OBSERVED", true));
                continue;
            }
            if (!sorted[i - 1].Invert.HasValue || !sorted[i].Invert.HasValue) continue;
            double dz = sorted[i].Invert!.Value - sorted[i - 1].Invert!.Value;
            double signed = req.Convention == TwdSlopeConvention.FORWARD_RISE ? dz / ds : -dz / ds;
            gradeCount++;
            if (Math.Abs(signed) > req.MaxAbsGrade)
            {
                anomalyCount++;
                findings.Add(new TwdFinding("ANOMALY_GRADE_EXCEEDED", TwdSeverity.WARN,
                    "station " + sorted[i - 1].Station.ToString("F3", CultureInfo.InvariantCulture) + "→" + sorted[i].Station.ToString("F3", CultureInfo.InvariantCulture),
                    "허용 구배 초과(|" + signed.ToString("F6", CultureInfo.InvariantCulture) + "| > " + req.MaxAbsGrade.ToString("F6", CultureInfo.InvariantCulture) + ") — 진단만",
                    "OBSERVED", true));
            }
        }

        int excluded = 0;
        bool excludedByPolicy = req.Policy == TwdAnomalyPolicy.EXCLUDE_FROM_OUTPUT;
        int start = -1;
        var spanPoints = new List<TwdPoint>();
        double spanGrade = 0; int spanFrom = 0, spanTo = 0;

        void FlushSpan()
        {
            if (spanPoints.Count >= 2)
                spans.Add(new TwdSpan(spanFrom, spanTo, spanPoints, spanGrade,
                    (spanGrade * 100).ToString("F3", CultureInfo.InvariantCulture) + "%", "INVERT"));
            spanPoints = new List<TwdPoint>();
            start = -1;
        }

        for (int i = 0; i < sorted.Count; i++)
        {
            bool anomalyRow = sorted[i].Ground.HasValue && sorted[i].Invert.HasValue && sorted[i].Invert!.Value > sorted[i].Ground!.Value;
            if (!validFlags[i] || (excludedByPolicy && anomalyRow))
            {
                if (excludedByPolicy && anomalyRow) excluded++;
                FlushSpan();
                continue;
            }
            var r = sorted[i];
            double x = fr.OriginX + fr.Direction * fr.PaperUnitMm * (r.Station - fr.RefStation) / fr.HorizontalScale;
            double? yg = r.Ground.HasValue ? fr.OriginY + fr.PaperUnitMm * (r.Ground.Value - fr.RefElevation) / fr.VerticalScale : (double?)null;
            double? yi = r.Invert.HasValue ? fr.OriginY + fr.PaperUnitMm * (r.Invert.Value - fr.RefElevation) / fr.VerticalScale : (double?)null;
            if (start < 0) { start = i; spanFrom = i; }
            spanTo = i;
            if (spanPoints.Count > 0)
            {
                var prev = spanPoints[spanPoints.Count - 1];
                double ds2 = r.Station - prev.Station;
                if (ds2 > 0 && prev.Invert.HasValue && r.Invert.HasValue)
                {
                    double dz2 = r.Invert!.Value - prev.Invert!.Value;
                    spanGrade = req.Convention == TwdSlopeConvention.FORWARD_RISE ? dz2 / ds2 : -dz2 / ds2;
                }
            }
            spanPoints.Add(new TwdPoint(r.Station, r.Ground, r.Invert, x, yg, yi));
        }
        FlushSpan();

        int manualRows = sorted.Count(r => r.ManualEdited);
        bool manualPreserved = true;
        steps.Add($"가시설전개도(CREATE) · sheet '{req.ExpectedRevision}' 고정 · 단위 {req.Unit} · 기준면 {req.Datum} · 구배 기준 {req.Convention} · 수동수정 {manualRows}행 보존.");
        steps.Add($"행 {sorted.Count} · 구배 {gradeCount}건 · 결측 경계 {validFlags.Count(v => !v)} · 유효 span {spans.Count} · 진단 {findings.Count}(자동 보정 0).");
        steps.Add($"이상치 정책 {req.Policy} — 제외 {excluded}행(원본 수치 보존) · 허용구배 {req.MaxAbsGrade:F6} 초과 {anomalyCount}건 플래그.");
        steps.Add("구조 계산·시공 승인 범위 제외(구조안전 판정 없음) · 원시 셀 값/행/단위/기준면/수정 이력 보존 · 실제 오기 여부·관경/기초/파일깊이 단위·허용구배·지반 상부 관로 예외 UNKNOWN.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-103 가시설전개도 PROVENANCE]");
        sb.AppendLine("anomaly_is_diagnostic_not_automatic_correction=TRUE");
        sb.AppendLine("missing_values_not_zero=TRUE");
        sb.AppendLine("gap_blocks_affected_geometry=TRUE");
        sb.AppendLine("no_structural_approval_claim=TRUE");
        sb.AppendLine("derived_expression_only=TRUE");
        sb.AppendLine("source_revision_frozen=TRUE");
        sb.AppendLine("ratio_and_percent_separately_tagged=TRUE");
        sb.AppendLine("reuse=TECH-DATA-001|TECH-PROFILE-006|TECH-QA-001");

        var manifest = "[TEMPWORKDEV MANIFEST]\nsheet_revision=" + req.ExpectedRevision + "\nunit=" + req.Unit +
            "\ndatum=" + req.Datum + "\nrows=" + sorted.Count + "\nspans=" + spans.Count +
            "\ngrades=" + gradeCount + "\nfindings=" + findings.Count + "\nanomalies=" + anomalyCount +
            "\nexcluded=" + excluded + "\npolicy=" + req.Policy + "\nconvention=" + req.Convention;

        var receipt = "[G-103 가시설전개도 RECEIPT]\ncreated_scope=DERIVED_EXPRESSION_ONLY\nstructural_check=OUT_OF_SCOPE" +
            "\nsource_cells_unchanged=TRUE\ncommit_state=NOT_APPLIED(plan only)\nundo_scope=CREATED_EXPRESSION_ONLY" +
            "\nspans=" + spans.Count + "\nfindings=" + findings.Count + "\nauto_retry=FALSE\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new TwdResult(steps, errors, findings, spans, gradeCount, anomalyCount, excluded,
            true, true, true, true, true, manualPreserved, manifest.ToString(), req.ExpectedRevision, sb.ToString(), receipt);
    }
}