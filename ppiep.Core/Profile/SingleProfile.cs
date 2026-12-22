using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SpfMode { QUICK, STANDARD }

public sealed record SpfSheet(string SheetId, string SchemaId, string Revision);
public sealed record SpfSample(double Station, double? Elevation, string Provenance);

public sealed record SpfSettings(
    SpfMode Mode, double HorizontalScale, double VerticalScale, double PaperUnitMm,
    double OriginX, double OriginY, int Direction, double RefStation, double RefElevation,
    string OutputNamespace);

public sealed record SpfRequest(
    string WorkbookId, IReadOnlyList<SpfSheet> Sheets, string SettingsSnapshot, SpfSettings Settings,
    IReadOnlyList<SpfSample> Samples, string ChainId, string Datum, string Unit,
    string ExpectedRevision, string ActualRevision,
    double? ClipMinStation = null, double? ClipMaxStation = null);

public sealed record SpfPoint(
    double Station, double Elevation, double X, double Y, double DisplayX, double DisplayY,
    bool Clipped, bool GapBefore, string EntityId, string Provenance);

public sealed record SpfResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<SpfPoint> Points,
    bool SingleCardinalityEnforced, bool OutputTransformNotDataTransform, bool NoImplicitWriteback,
    bool PhysicalSamplesPreserved, bool InverseMapAvailable, bool ClippedView,
    int PhysicalSampleCount, int GapCount, IReadOnlyList<string> EntityIds,
    string BatchStatus, string Manifest, string ResultRevision,
    IReadOnlyList<string> Diagnostics, string Provenance, string Receipt);

public static class SingleProfileEngine
{
    public static SpfResult Run(SpfRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var pts = new List<SpfPoint>();
        var ids = new List<string>();

        var sIn = req.Settings;
        var st = sIn ?? new SpfSettings(SpfMode.QUICK, 0, 0, 0, 0, 0, 1, 0, 0, "");
        var sheets = req.Sheets ?? new List<SpfSheet>();
        var samples = req.Samples ?? new List<SpfSample>();

        if (string.IsNullOrWhiteSpace(req.WorkbookId)) errors.Add("WORKBOOK_ID_REQUIRED: 활성 통합문서 명시.");
        if (string.IsNullOrWhiteSpace(req.SettingsSnapshot)) errors.Add("SETTINGS_SNAPSHOT_REQUIRED: 설정 스냅샷 명시.");
        if (string.IsNullOrWhiteSpace(req.ChainId)) errors.Add("CHAIN_REQUIRED: 노선 binding 명시.");
        if (string.IsNullOrWhiteSpace(req.Datum)) errors.Add("DATUM_UNKNOWN: 표고 기준면 명시 없이는 계산 경로 없음.");
        if (string.IsNullOrWhiteSpace(req.Unit)) errors.Add("UNIT_UNKNOWN: 단위 명시 없이는 계산 경로 없음.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_INPUT: expected '{req.ExpectedRevision}' actual '{req.ActualRevision}' — 재대조.");
        if (sIn == null) errors.Add("SETTINGS_REQUIRED: 설정 객체 없음(축척·삽입점·방향·기준점 명시).");

        int sheetCount = sheets.Count;
        if (sheetCount != 1)
            errors.Add($"WRONG_CARDINALITY: SINGLE은 정확히 1개 시트 binding 필요(현재 {sheetCount}). MULTI는 별도 정책.");
        else if (string.IsNullOrWhiteSpace(sheets[0].SchemaId) || string.IsNullOrWhiteSpace(sheets[0].SheetId))
            errors.Add("SCHEMA_MISMATCH: 시트 schema/ID 미확정 — 시트별 schema 검증 실패.");

        if (st.HorizontalScale <= 0 || st.VerticalScale <= 0)
            errors.Add("INVALID_SCALE: 수평·수직 축척 분모는 양수(0/음수 거부·독립 축척).");
        if (st.Direction != 1 && st.Direction != -1)
            errors.Add("INVALID_DIRECTION: 삽입 방향은 +1/-1만(추정 금지).");
        if (st.PaperUnitMm <= 0)
            errors.Add("PAPER_UNIT_REQUIRED: 용지 단위 환산계수 q(mm/physical unit) 양수 명시.");
        if (samples.Count == 0)
            errors.Add("MISSING_SAMPLE: 종단 측점 없음 — 종단 계획 불가.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(SINGLE cardinality·축척·datum/unit·revision 확인).");
            return new SpfResult(steps, errors, pts, sheetCount == 1, true, true, true, false, false,
                0, 0, ids, "FAILED", "", req.ActualRevision ?? "", diag, "", "result=REFUSED no_change=TRUE");
        }

        double q = st.PaperUnitMm;
        double d0 = st.RefStation, z0 = st.RefElevation;
        double x0 = st.OriginX, y0 = st.OriginY;
        double hDen = st.HorizontalScale, vDen = st.VerticalScale;
        int dir = st.Direction;
        var sheet = sheets[0];
        string ns = string.IsNullOrWhiteSpace(st.OutputNamespace) ? req.WorkbookId + "/" + sheet.SheetId : st.OutputNamespace;

        int physical = 0;
        int gaps = 0;
        bool clippedView = false;
        double? lastValid = null;
        foreach (var smp in samples)
        {
            physical++;
            bool gapBefore = smp.Elevation.HasValue && lastValid.HasValue && smp.Station > lastValid.Value
                && samples.Any(o => o.Station > lastValid.Value && o.Station < smp.Station && !o.Elevation.HasValue);
            if (!smp.Elevation.HasValue)
            {
                gaps++;
                diag.Add($"GAP_NOT_DRAWN: station {smp.Station:F3} 표고 결측 — 선으로 연결하지 않음(렌더 보간 금지).");
                continue;
            }
            double x = x0 + dir * q * (smp.Station - d0) / hDen;
            double y = y0 + q * (smp.Elevation.Value - z0) / vDen;
            bool clipped = (req.ClipMinStation.HasValue && smp.Station < req.ClipMinStation.Value)
                        || (req.ClipMaxStation.HasValue && smp.Station > req.ClipMaxStation.Value);
            if (clipped) { clippedView = true; continue; }
            string id = ns + ":SPF:" + pts.Count.ToString("D4", CultureInfo.InvariantCulture);
            ids.Add(id);
            pts.Add(new SpfPoint(smp.Station, smp.Elevation.Value, x, y,
                Math.Round(x, 3), Math.Round(y, 3), false, gapBefore, id, smp.Provenance ?? ""));
            lastValid = smp.Station;
        }
        if (clippedView)
            diag.Add("CLIPPED_VIEW: 표시 구간 밖 표본은 뷰에서 제외 — 원본 profile/물리값 수정 금지.");
        if (gaps > 0) diag.Add($"MISSING_VS_CLIPPING: 결측 {gaps}건과 clipping은 별개로 보고(혼합 금지).");

        bool inverse = hDen > 0 && vDen > 0 && q > 0;
        string batch = pts.Count == 0 ? "PARTIAL" : (gaps > 0 ? "PARTIAL" : "ALL_SUCCESS");

        steps.Add($"단일종단(CREATE·{st.Mode}) · 통합문서 '{req.WorkbookId}' · 시트 '{sheet.SheetId}' · 노선 '{req.ChainId}' — SINGLE cardinality 1 강제.");
        steps.Add($"표시 변환만 적용: q={q:F3}mm/unit · H1:{hDen:F3} · V1:{vDen:F3} · 방향 {dir:+0;-0} · 기준점(d0={d0:F3},z0={z0:F3}) → 삽입점({x0:F3},{y0:F3}).");
        steps.Add($"물리 표본 {physical}건 보존(변환은 출력 전용) · 표시 정점 {pts.Count} · 결측 {gaps}건 미연결 · clipping {(clippedView ? "있음(원본 불변)" : "없음")}.");
        steps.Add($"단일 종단 그룹 '{ns}' 소유 표현만 생성 · 물리 노선 불변 · 암묵 writeback 금지 · 원제품 VS/VSF 출력 차이 UNKNOWN(추정 금지).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-075 단일종단 PROVENANCE]");
        sb.AppendLine("single_cardinality_enforced=TRUE");
        sb.AppendLine("output_transform_is_not_data_transformation=TRUE");
        sb.AppendLine("no_implicit_writeback=TRUE");
        sb.AppendLine("physical_station_elevation_preserved=TRUE");
        sb.AppendLine("horizontal_vertical_scale_independent=TRUE");
        sb.AppendLine("reference_level_changes_presentation_only=TRUE");
        sb.AppendLine("gap_not_drawn_missing_vs_clipping_separated=TRUE");
        sb.AppendLine("single_owned_profile_group_only=TRUE");
        sb.AppendLine("mode_independent=QUICK|STANDARD");
        sb.AppendLine("reuse=TECH-PROFILE-002|TECH-PROFILE-005|TECH-PROFILE-008");

        var manifest = "[SINGLEPROFILE MANIFEST]\nworkbook=" + req.WorkbookId + "\nsheet=" + sheet.SheetId +
            "\nchain=" + req.ChainId + "\nmode=" + st.Mode + "\nphysical_samples=" + physical +
            "\ndisplay_points=" + pts.Count + "\ngaps=" + gaps + "\nhscale=" + hDen.ToString("F3", CultureInfo.InvariantCulture) +
            "\nvscale=" + vDen.ToString("F3", CultureInfo.InvariantCulture) + "\nnamespace=" + ns + "\nbatch=" + batch;

        var receipt = "[G-075 단일종단 RECEIPT]\ncardinality=1\nphysical_sample_count=" + physical +
            "\ndisplay_point_count=" + pts.Count + "\ngap_count=" + gaps + "\nbatch_status=" + batch +
            "\nwrite_scope=SINGLE_OWNED_GROUP_ONLY\nphysical_route_unchanged=TRUE\nimplicit_writeback=FALSE" +
            "\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new SpfResult(steps, errors, pts, true, true, true, true, inverse, clippedView,
            physical, gaps, ids, batch, manifest, req.ActualRevision, diag, sb.ToString(), receipt);
    }

    public static (double Station, double Elevation) Reverse(SpfSettings s, double x, double y)
    {
        if (s == null || s.HorizontalScale <= 0 || s.VerticalScale <= 0 || s.PaperUnitMm <= 0 || (s.Direction != 1 && s.Direction != -1))
            throw new InvalidOperationException("NONINVERTIBLE_MAP: 축척·용지단위·방향이 유효하지 않아 역변환 불가.");
        double q = s.PaperUnitMm;
        double d = s.RefStation + (x - s.OriginX) * s.HorizontalScale / (s.Direction * q);
        double z = s.RefElevation + (y - s.OriginY) * s.VerticalScale / q;
        return (d, z);
    }
}
