using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum CvlMode { Unset, Plan, Create }

public sealed record CvlRequest(
    TinDataset Existing, TinDataset Planned, string Crs, string Datum, string Unit,
    double RoiMinX, double RoiMinY, double RoiMaxX, double RoiMaxY, string DomainPolicy, double GridStep,
    string ToleranceProfile, bool SolidCapability, CvlMode Mode, string ExpectedRevision, string ActualRevision);

public sealed record CvlResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    double CutVolume, double UnavailableArea, double ValidDomainArea,
    IReadOnlyList<CfvSolidCandidate> SolidCandidates, string ResultRevision, string OutputFilter,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class CutVolumeEngine
{
    public static CvlResult Run(CvlRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var solids = new List<CfvSolidCandidate>();

        if (req.Mode == CvlMode.Unset) errors.Add("MODE_REQUIRED: PLAN/CREATE 명시 선택.");
        var cfvReq = new CfvRequest(req.Existing!, req.Planned!, req.Crs, req.Datum, req.Unit,
            req.RoiMinX, req.RoiMinY, req.RoiMaxX, req.RoiMaxY, req.DomainPolicy, req.GridStep,
            req.ToleranceProfile, req.SolidCapability, CfvMode.Plan, req.ExpectedRevision, req.ActualRevision);
        var cfv = CutFillVolumeEngine.Run(cfvReq);
        if (cfv.Errors.Count > 0)
        {
            errors.AddRange(cfv.Errors);
            steps.Add("거절: 게이트 미충족 — 무변경(절토 물량 없음·원본 지형 불변·입력 두 표면 불변).");
            return new CvlResult(steps, errors, 0, 0, 0, solids, "", "", diag, "", "result=REFUSED no_change=TRUE");
        }

        double cut = cfv.CutVolume;
        foreach (var sc in cfv.SolidCandidates)
            if (sc.Region == "CUT") solids.Add(sc);

        steps.Add($"절토량({req.Mode}) · 현황 TIN {req.Existing!.Triangles.Count}면 · 계획 TIN {req.Planned!.Triangles.Count}면 · 공통 CRS {req.Crs}·datum {req.Datum}·unit {req.Unit} · mode CUT_ONLY.");
        steps.Add($"CutFillVolumeEngine(G-050) 재사용 적분 → 계산 후 output filter CUT_ONLY · 절토 cut={cut:F3}(비음수) · 유효 영역 {cfv.ValidDomainArea:F3} · unavailable {cfv.UnavailableArea:F3}.");
        steps.Add($"절토 분석 layer/solid만 · solid 후보 CUT {solids.Count}건 · 원본 지형 불변 · 입력 두 표면 불변 · unsupported solid success 금지.");
        steps.Add("Source preservation · output/commit status 분리 · 국내 체적 환산 미가정 · source revision·typed result·resource receipt로 변경 범위 대조.");
        diag.AddRange(cfv.Diagnostics);

        var sb = new StringBuilder();
        sb.AppendLine("[G-052 절토량 PROVENANCE]");
        sb.AppendLine("mode_cut_only=TRUE");
        sb.AppendLine("reuse_cut_fill_volume_engine_G050=TRUE");
        sb.AppendLine("output_filter_after_calculation=CUT_ONLY");
        sb.AppendLine("cut_nonnegative=TRUE");
        sb.AppendLine("cut_analysis_layer_solid_only=TRUE");
        sb.AppendLine("original_terrain_unchanged=TRUE");
        sb.AppendLine("input_two_surfaces_unchanged=TRUE");
        sb.AppendLine("no_unsupported_solid_success=TRUE");
        sb.AppendLine("domestic_volume_conversion_not_assumed=TRUE");
        sb.AppendLine("reuse=TECH-QTY-002|TECH-SOLID-001|TECH-TIN-001|TECH-UNIT-001");
        var receipt = "[G-052 절토량 RECEIPT]\ncut_volume=" + cut.ToString("F6", CultureInfo.InvariantCulture) + "\nunavailable_area=" + cfv.UnavailableArea.ToString("F6", CultureInfo.InvariantCulture) + "\nvalid_domain_area=" + cfv.ValidDomainArea.ToString("F6", CultureInfo.InvariantCulture) + "\ncut_solid_candidates=" + solids.Count + "\noutput_filter=CUT_ONLY\noriginal_terrain_unchanged=TRUE\noutput_commit_status_separate=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_ANALYSIS";
        return new CvlResult(steps, errors, cut, cfv.UnavailableArea, cfv.ValidDomainArea, solids, cfv.ResultRevision, "CUT_ONLY", diag, sb.ToString(), receipt);
    }
}