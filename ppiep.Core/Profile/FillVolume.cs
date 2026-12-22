using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum FvlMode { Unset, Plan, Create }

public sealed record FvlRequest(
    TinDataset Existing, TinDataset Planned, string Crs, string Datum, string Unit,
    double RoiMinX, double RoiMinY, double RoiMaxX, double RoiMaxY, string DomainPolicy, double GridStep,
    string ToleranceProfile, bool SolidCapability, FvlMode Mode, string ExpectedRevision, string ActualRevision);

public sealed record FvlResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    double FillVolume, double UnavailableArea, double ValidDomainArea,
    IReadOnlyList<CfvSolidCandidate> SolidCandidates, string ResultRevision, string OutputFilter,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class FillVolumeEngine
{
    public static FvlResult Run(FvlRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var solids = new List<CfvSolidCandidate>();

        if (req.Mode == FvlMode.Unset) errors.Add("MODE_REQUIRED: PLAN/CREATE 명시 선택.");
        var cfvReq = new CfvRequest(req.Existing!, req.Planned!, req.Crs, req.Datum, req.Unit,
            req.RoiMinX, req.RoiMinY, req.RoiMaxX, req.RoiMaxY, req.DomainPolicy, req.GridStep,
            req.ToleranceProfile, req.SolidCapability, CfvMode.Plan, req.ExpectedRevision, req.ActualRevision);
        var cfv = CutFillVolumeEngine.Run(cfvReq);
        if (cfv.Errors.Count > 0)
        {
            errors.AddRange(cfv.Errors);
            steps.Add("거절: 게이트 미충족 — 무변경(성토 물량 없음·입력 두 표면 불변·음수 합산 혼동 금지).");
            return new FvlResult(steps, errors, 0, 0, 0, solids, "", "", diag, "", "result=REFUSED no_change=TRUE");
        }

        double fill = cfv.FillVolume;
        foreach (var sc in cfv.SolidCandidates)
            if (sc.Region == "FILL") solids.Add(sc);

        steps.Add($"성토량({req.Mode}) · 현황 TIN {req.Existing!.Triangles.Count}면 · 계획 TIN {req.Planned!.Triangles.Count}면 · 공통 CRS {req.Crs}·datum {req.Datum}·unit {req.Unit} · mode FILL_ONLY.");
        steps.Add($"CutFillVolumeEngine(G-050) 재사용 적분 → 계산 후 output filter FILL_ONLY · 성토 fill={fill:F3}(비음수·음수 합산 혼동 금지) · 유효 영역 {cfv.ValidDomainArea:F3} · unavailable {cfv.UnavailableArea:F3}.");
        steps.Add($"성토 분석 layer/solid만 · solid 후보 FILL {solids.Count}건 · 입력 두 표면 불변 · unsupported solid success 금지.");
        steps.Add("Source preservation · output/commit status 분리 · 국내 체적 환산 미가정 · source revision·typed result·resource receipt로 변경 범위 대조.");
        diag.AddRange(cfv.Diagnostics);

        var sb = new StringBuilder();
        sb.AppendLine("[G-051 성토량 PROVENANCE]");
        sb.AppendLine("mode_fill_only=TRUE");
        sb.AppendLine("reuse_cut_fill_volume_engine_G050=TRUE");
        sb.AppendLine("output_filter_after_calculation=FILL_ONLY");
        sb.AppendLine("fill_nonnegative_no_negative_sum_confusion=TRUE");
        sb.AppendLine("fill_analysis_layer_solid_only=TRUE");
        sb.AppendLine("input_two_surfaces_unchanged=TRUE");
        sb.AppendLine("no_unsupported_solid_success=TRUE");
        sb.AppendLine("domestic_volume_conversion_not_assumed=TRUE");
        sb.AppendLine("reuse=TECH-QTY-002|TECH-SOLID-001|TECH-TIN-001|TECH-UNIT-001");
        var receipt = "[G-051 성토량 RECEIPT]\nfill_volume=" + fill.ToString("F6", CultureInfo.InvariantCulture) + "\nunavailable_area=" + cfv.UnavailableArea.ToString("F6", CultureInfo.InvariantCulture) + "\nvalid_domain_area=" + cfv.ValidDomainArea.ToString("F6", CultureInfo.InvariantCulture) + "\nfill_solid_candidates=" + solids.Count + "\noutput_filter=FILL_ONLY\ninput_surfaces_unchanged=TRUE\noutput_commit_status_separate=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_ANALYSIS";
        return new FvlResult(steps, errors, fill, cfv.UnavailableArea, cfv.ValidDomainArea, solids, cfv.ResultRevision, "FILL_ONLY", diag, sb.ToString(), receipt);
    }
}