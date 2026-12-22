using System;
using System.Collections.Generic;
using System.Text;

namespace ppiep.Core;


public enum SldKind { Line, Circle, Arc, Polyline, Other }
public enum SldEndpointMode { Unset, Endpoints }

public sealed record SldSelection(
    string Id, SldKind Kind, string SubentityId, string Revision,
    double X1, double Y1, double X2, double Y2,
    double SelX, double SelY);

public sealed record SldRequest(
    string Revision,
    IReadOnlyList<SldSelection> Selections,
    SldEndpointMode EndpointMode,
    double P3X, double P3Y,
    DiMode DimMode, DiPlane Plane, double DimScale, double UnitFactor);

public sealed record SldExcluded(string Id, SldKind Kind, string Reason);

public sealed record SldResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    DiResult? DimPlan,
    IReadOnlyList<SldExcluded> Excluded,
    string SelectionPointNote,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class SelectDimEngine
{
    public static SldResult Run(SldRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var excluded = new List<SldExcluded>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 동결 필수.");
        if (req.Selections == null || req.Selections.Count == 0) errors.Add("SELECTION_REQUIRED: 선택 객체 필수.");
        if (errors.Count > 0) return Refused(steps, errors, excluded, diag);

        if (req.Selections!.Count > 1)
        {
            errors.Add("MULTIPLE_CANDIDATES: 복수 후보 자동 의미 부여 금지 — 단일 선택만.");
            return Refused(steps, errors, excluded, diag);
        }
        var sel = req.Selections[0];
        if (sel.Revision != req.Revision) errors.Add($"{sel.Id}: STALE_REVISION");
        if (errors.Count > 0) return Refused(steps, errors, excluded, diag);

        if (sel.Kind != SldKind.Line)
        {
            string reason = sel.Kind switch
            {
                SldKind.Circle => "UNSUPPORTED_CIRCLE: 직경 자동 추정 금지",
                SldKind.Arc => "UNSUPPORTED_ARC: 호 길이 자동 추정 금지",
                SldKind.Polyline => "UNSUPPORTED_POLYLINE: 폴리선 길이 자동 추정 금지",
                _ => "UNSUPPORTED_KIND: 지원 외 종류"
            };
            excluded.Add(new SldExcluded(sel.Id, sel.Kind, reason));
            steps.Add($"{sel.Id}({sel.Kind}): {reason} — 미생성(제외 목록).");
            diag.Add("NO_AUTO_ESTIMATION: 원/호/폴리선/복수 후보 자동 의미 부여 금지(요약 기반 후보만).");
            return new SldResult(steps, errors, null, excluded, "", diag,
                BuildProv(req, "NO_CREATE"), "result=NO_CREATE unsupported=TRUE excluded=1");
        }

        if (req.EndpointMode == SldEndpointMode.Unset)
        {
            errors.Add("ENDPOINT_MODE_REQUIRED: 선분 끝점 모드 ENDPOINTS 명시(자동 추정 금지).");
            return Refused(steps, errors, excluded, diag);
        }

        string selNote = $"선택지점 ({sel.SelX:0.###},{sel.SelY:0.###}) ≠ 측정점 ({sel.X1:0.###},{sel.Y1:0.###})-({sel.X2:0.###},{sel.Y2:0.###}) — 선택 위치는 receipt만, 측정값 불변.";
        steps.Add(selNote);

        var dimReq = new DiRequest(sel.X1, sel.Y1, sel.X2, sel.Y2, req.P3X, req.P3Y,
            req.DimMode, req.Plane, req.DimScale, req.UnitFactor, 0, "", 0, 0, 0);
        var dimPlan = DimInputEngine.Run(dimReq);
        if (dimPlan.Errors.Count > 0)
        {
            foreach (var er in dimPlan.Errors) errors.Add("G221: " + er);
            return Refused(steps, errors, excluded, diag);
        }
        steps.Add($"G-221 재사용: 측정 {dimPlan.Measurement:0.####} · 표시 '{dimPlan.DisplayText}' · 배치 ({dimPlan.Placement!.DimLineX:0.###},{dimPlan.Placement.DimLineY:0.###})");
        diag.Add("ZWCAD_DIM_CREATION_ASSOCIATION=UNRESOLVED: 치수 생성/연관 미확정(한계).");

        var receipt = $"[G-222 선택치수입력 RECEIPT]\nselection={sel.Id}/{sel.Kind}\nsubentity={sel.SubentityId}\nmeasurement={dimPlan.Measurement:0.####}\nselection_point=({sel.SelX:0.###},{sel.SelY:0.###})\nassociation={dimPlan.Placement.AssociationState}\nnew_dimension_only=TRUE\nundo=SINGLE";
        return new SldResult(steps, errors, dimPlan, excluded, selNote, diag, BuildProv(req, "CREATE"), receipt);
    }

    private static string BuildProv(SldRequest req, string outcome)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-222 선택치수입력 PROVENANCE]");
        sb.AppendLine($"outcome={outcome} endpoint_mode={req.EndpointMode} dim_mode={req.DimMode} plane={req.Plane}");
        sb.AppendLine("line_only_supported=TRUE");
        sb.AppendLine("no_auto_estimation_circle_arc_polyline=TRUE");
        sb.AppendLine("selection_measurement_separated=TRUE");
        sb.AppendLine("multiple_candidates_rejected=TRUE");
        sb.AppendLine("reuse_g221_placement=TRUE");
        sb.AppendLine("original_object_unchanged=TRUE");
        sb.AppendLine("zwcad_dim_creation_association=UNRESOLVED");
        return sb.ToString();
    }

    private static SldResult Refused(List<string> steps, List<string> errors, List<SldExcluded> excluded, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(치수 미생성).");
        return new SldResult(steps, errors, null, excluded, "", diag, "", "result=REFUSED no_change=TRUE");
    }
}