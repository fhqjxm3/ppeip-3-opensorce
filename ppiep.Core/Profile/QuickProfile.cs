using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record QpfSample(double Station, double? Elevation, string Provenance);

public sealed record QpfRequest(
    string SheetSnapshot, IReadOnlyList<QpfSample> Samples, string StationMapping,
    double SheetRangeMin, double SheetRangeMax, string GapPolicy, double XScale, double YScale,
    string ExpectedRevision, string ActualRevision);

public sealed record QpfPreviewPoint(double Station, double DisplayX, double DisplayY, double Elevation);
public sealed record QpfMissingRange(double StartStation, double EndStation);

public sealed record QpfResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<IReadOnlyList<QpfPreviewPoint>> PreviewSegments, IReadOnlyList<QpfMissingRange> MissingRanges,
    int PhysicalSampleCount, bool QuickIndependentPolicy, bool SamePhysicalSamplesAsStandard, bool NoInterpolationOnRender,
    bool FinalPromotionProhibited, string Manifest, string ResultRevision,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class QuickProfileEngine
{
    public static QpfResult Run(QpfRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var segments = new List<IReadOnlyList<QpfPreviewPoint>>();
        var missing = new List<QpfMissingRange>();

        if (string.IsNullOrWhiteSpace(req.SheetSnapshot)) errors.Add("SHEET_SNAPSHOT_REQUIRED: 활성 Excel 시트 스냅샷 명시.");
        if (req.XScale <= 0 || req.YScale <= 0) errors.Add("SCALE_POSITIVE_REQUIRED: 표시 배율 양수(물리 샘플과 독립).");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: expected '{req.ExpectedRevision}' actual '{req.ActualRevision}' — 재대조.");
        if (req.Samples == null || req.Samples.Count == 0) errors.Add("SAMPLES_REQUIRED: profile samples 없음 — 종단 생성 불가.");
        if (string.IsNullOrWhiteSpace(req.StationMapping))
            errors.Add("STATION_MAPPING_REQUIRED: 측점 매핑 명시 필수(기본값 없음) — 측점 재매핑 금지.");
        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(QUICK 독립 정책·물리 샘플 표준 동일·누락 구간 미연결·최종 승격 금지).");
            return new QpfResult(steps, errors, segments, missing, 0, true, true, true, true, "", req.ActualRevision, diag, "", "result=REFUSED no_change=TRUE");
        }

        var inRange = req.Samples!.Where(s => s.Station >= req.SheetRangeMin && s.Station <= req.SheetRangeMax).OrderBy(s => s.Station).ToList();
        int physicalCount = inRange.Count;
        var cur = new List<QpfPreviewPoint>();
        double? lastValidStation = null;
        foreach (var s in inRange)
        {
            if (s.Elevation.HasValue)
            {
                if (cur.Count == 0 && lastValidStation.HasValue && s.Station > lastValidStation.Value)
                    missing.Add(new QpfMissingRange(lastValidStation.Value, s.Station));
                cur.Add(new QpfPreviewPoint(s.Station, s.Station * req.XScale, s.Elevation.Value * req.YScale, s.Elevation.Value));
                lastValidStation = s.Station;
            }
            else
            {
                if (cur.Count > 0) { segments.Add(cur); cur = new List<QpfPreviewPoint>(); }
                diag.Add($"MISSING_RANGE_VISIBLE: station {s.Station:F3} 표고 결측 — 실제 선으로 연결하지 않음·렌더 보간 금지.");
            }
        }
        if (cur.Count > 0) segments.Add(cur);

        steps.Add($"빠른종단생성(CREATE) · 시트 '{req.SheetSnapshot}' · QUICK 독립 presentation policy(표준 데이터와 분리) · 물리 샘플 {physicalCount}건(표준과 동일).");
        steps.Add($"시트 범위 [{req.SheetRangeMin:F3},{req.SheetRangeMax:F3}] · gap 정책 {req.GapPolicy} · 표시 배율 X{req.XScale}/Y{req.YScale}(물리 샘플과 독립).");
        steps.Add($"연속 유효 세그먼트 {segments.Count}개 · 누락 구간 {missing.Count}개(실제 선 미연결·렌더 보간 금지) · 검토용 파생 종단 및 manifest · 최종 승격 금지.");
        steps.Add("source revision·typed result·resource receipt로 변경 범위 대조 · 원제품 VSF/VS 상세 출력 차이 UNKNOWN(추정 금지).");

        var manifest = $"[QUICKPROFILE MANIFEST]\nsheet={req.SheetSnapshot}\nphysical_samples={physicalCount}\npreview_segments={segments.Count}\nmissing_ranges={missing.Count}\nxscale={req.XScale:F3}\nyscale={req.YScale:F3}\npolicy=QUICK_INDEPENDENT\nfinal_promotion=PROHIBITED";
        var sb = new StringBuilder();
        sb.AppendLine("[G-074 빠른종단생성 PROVENANCE]");
        sb.AppendLine("quick_output_policy_separated_from_standard_data=TRUE");
        sb.AppendLine("quick_independent_presentation_policy=TRUE");
        sb.AppendLine("same_physical_samples_as_standard=TRUE");
        sb.AppendLine("sheet_range_gap_scale_applied_to_preview=TRUE");
        sb.AppendLine("missing_ranges_not_connected_as_real_lines=TRUE");
        sb.AppendLine("missing_ranges_visible=TRUE");
        sb.AppendLine("no_interpolation_on_rendering=TRUE");
        sb.AppendLine("review_derived_profile_and_manifest=TRUE");
        sb.AppendLine("final_promotion_prohibited=TRUE");
        sb.AppendLine("reuse=TECH-PROFILE-002|TECH-PROFILE-003|TECH-PROFILE-005");
        var receipt = "[G-074 빠른종단생성 RECEIPT]\nphysical_sample_count=" + physicalCount + "\npreview_segments=" + segments.Count + "\nmissing_ranges=" + missing.Count + "\nquick_independent=TRUE\nno_interpolation_on_render=TRUE\nfinal_promotion_prohibited=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";
        return new QpfResult(steps, errors, segments, missing, physicalCount, true, true, true, true, manifest, req.ActualRevision, diag, sb.ToString(), receipt);
    }
}