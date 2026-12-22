using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum Vp2mProjection { PARALLEL, PERSPECTIVE, UNKNOWN }
public enum Vp2mClipKind { RECTANGLE, POLYGON, NONE }
public enum Vp2mUnit { MM, M, CM }

public sealed record Vp2mViewport(
    string ViewportId, OdrPoint Center, double Width, double Height, double ViewScale,
    double RotationDeg, Vp2mProjection Projection, Vp2mClipKind ClipKind,
    IReadOnlyList<OdrPoint> ClipPolygon, bool ClipIsActual);

public sealed record Vp2mApproxEntry(string Kind, string Detail);

public sealed record Vp2mRequest(
    string ExpectedRevision, string ActualRevision, Vp2mViewport Viewport,
    string BoundaryKind, OdrPoint ModelPlaneNormal, double ModelPlaneElevation,
    string UnitText, double Tolerance);

public sealed record Vp2mResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<OdrPoint> BoundaryPoints,
    IReadOnlyList<Vp2mApproxEntry> Approximation, string Lineage,
    bool UsedActualClip, bool ViewportUnchanged, bool ModelSpaceOnly,
    double AppliedScale, string Manifest, string Provenance, string Receipt);

public static class VportToModelBoundaryEngine
{
    private static readonly HashSet<string> Units = new(StringComparer.OrdinalIgnoreCase) { "mm", "m", "cm" };

    public static Vp2mResult Run(Vp2mRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var approx = new List<Vp2mApproxEntry>();
        var pts = new List<OdrPoint>();
        var vp = req.Viewport;

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (vp == null) errors.Add("UNSUPPORTED: 뷰포트 snapshot 없음.");
        if (string.IsNullOrWhiteSpace(req.UnitText) || !Units.Contains(req.UnitText.Trim()))
            errors.Add($"UNSUPPORTED_UNIT: 단위 '{req.UnitText}' 미지원(mm/m/cm만).");
        if (Norm(req.ModelPlaneNormal) <= 1e-12)
            errors.Add("UNSUPPORTED: 모델 평면 법선 미지정 — 평면 확인 없이 변환 금지.");
        else if (Math.Abs(req.ModelPlaneNormal.Z) <= 1e-12)
            errors.Add("UNSUPPORTED: 평면 법선 Z성분 0 — 2D 경계 투영 불가(추정 금지).");
        if (vp != null && vp.ViewScale <= 0) errors.Add("UNSUPPORTED: 뷰포트 스케일 비양수 — 변환 불가.");

        if (vp != null)
        {
            if (vp.Projection == Vp2mProjection.PERSPECTIVE)
                errors.Add("UNSUPPORTED: 원근 투영 뷰포트 — 모델 공간 경계 생성 불가(평행 투영만).");
            if (vp.Projection == Vp2mProjection.UNKNOWN)
                errors.Add("UNSUPPORTED: 투영 방식 미정(원근 여부 불명) — 생성 불가(추정 금지).");
            if (vp.ClipKind != Vp2mClipKind.NONE && !vp.ClipIsActual)
                errors.Add("UNSUPPORTED: 클립이 선언되었으나 실제 클립 지오메트리 없음 — 명목 뷰포트 사각형으로 대체 금지.");
            if (vp.ClipKind == Vp2mClipKind.POLYGON && (vp.ClipPolygon == null || vp.ClipPolygon.Count < 3))
                errors.Add("UNSUPPORTED: POLYGON 클립인데 정점 3개 미만 — 실제 클립 필요.");
        }

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(투영·클립 실제성·평면/단위 확인).");
            return Refused(steps, errors, approx);
        }

        double scale = 1.0 / vp!.ViewScale;
        double rad = vp.RotationDeg * Math.PI / 180.0;

        List<OdrPoint> source;
        bool usedClip = vp.ClipKind != Vp2mClipKind.NONE;
        if (vp.ClipKind == Vp2mClipKind.POLYGON)
        {
            source = vp.ClipPolygon!.ToList();
            approx.Add(new Vp2mApproxEntry("CLIP_POLYGON_USED", $"실제 클립 폴리곤 {source.Count}점 사용"));
        }
        else
        {
            double hw = vp.Width / 2.0, hh = vp.Height / 2.0;
            source = new List<OdrPoint>
            {
                new OdrPoint(-hw, -hh, 0), new OdrPoint(hw, -hh, 0),
                new OdrPoint(hw, hh, 0), new OdrPoint(-hw, hh, 0),
            };
            approx.Add(new Vp2mApproxEntry("VIEWPORT_RECT_USED", "클립 없음 — 뷰포트 프레임 사각형 사용(4모서리)"));
        }

        foreach (var p in source)
        {
            double sx = p.X * scale, sy = p.Y * scale;
            double rx = sx * Math.Cos(rad) - sy * Math.Sin(rad);
            double ry = sx * Math.Sin(rad) + sy * Math.Cos(rad);
            pts.Add(new OdrPoint(vp.Center.X + rx, vp.Center.Y + ry, req.ModelPlaneElevation));
        }

        if (Math.Abs(vp.RotationDeg) > 1e-9)
            approx.Add(new Vp2mApproxEntry("ROTATION_APPLIED", $"뷰포트 회전 {vp.RotationDeg:F3}도를 모델 좌표에 반영(직교 아님)"));
        if (vp.ClipKind != Vp2mClipKind.NONE && vp.ClipPolygon != null && vp.ClipPolygon.Count > 4)
            approx.Add(new Vp2mApproxEntry("MANY_VERTICES", $"클립 정점 {vp.ClipPolygon.Count}개 — 단순화 없이 그대로 변환(공차 {req.Tolerance:G3})"));
        approx.Add(new Vp2mApproxEntry("PLANE_PROJECTION", "모델 평면 고도로 수직 투영(법선 " + Fmt(req.ModelPlaneNormal) + ")"));

        string lineage = "VPORT:" + (vp.ViewportId ?? "") + "->MS:BOUNDARY@" + req.ExpectedRevision +
            (usedClip ? "#clip=" + vp.ClipKind : "#frame");

        steps.Add($"Vport2ModleBoundary(CREATE) · 뷰포트 '{vp.ViewportId}' · 클립 {vp.ClipKind}(실제={vp.ClipIsActual}) · 투영 {vp.Projection} · 스케일 1/{vp.ViewScale:G4}={scale:G4}.");
        steps.Add($"경계 {pts.Count}점 · 평면 고도 {req.ModelPlaneElevation:F3}{req.UnitText} · 회전 {vp.RotationDeg:F3}도 · boundary_kind '{req.BoundaryKind}'.");
        steps.Add($"approximation report {approx.Count}건 · lineage '{lineage}'.");
        steps.Add("실제 클립만 사용 · 원근/미정 투영은 생성 불가 · 새 model-space 경계만 생성(선택 뷰포트 불변).");

        var prov = new StringBuilder();
        prov.AppendLine("[G-134 Vport2ModleBoundary PROVENANCE]");
        prov.AppendLine("actual_clip_required=TRUE");
        prov.AppendLine("perspective_or_undecided_projection_blocked=TRUE");
        prov.AppendLine("new_model_space_boundary_only=TRUE");
        prov.AppendLine("selected_viewport_unchanged=TRUE");
        prov.AppendLine("approximation_report_emitted=TRUE");
        prov.AppendLine("reuse=TECH-GEO-002|TECH-HOST-001|TECH-UNIT-001|TECH-VIEWPORTBOUNDARY-001");
        prov.AppendLine("contract_body=ABSENT(02_CONTRACTS_349/G-134.md 로컬 미존재)");

        var manifest = "[VPORT2MODEL MANIFEST]\nviewport=" + vp.ViewportId + "\nclip=" + vp.ClipKind +
            "\nclip_actual=" + vp.ClipIsActual + "\nprojection=" + vp.Projection +
            "\nview_scale=" + vp.ViewScale.ToString("G6", CultureInfo.InvariantCulture) +
            "\napplied_scale=" + scale.ToString("G6", CultureInfo.InvariantCulture) +
            "\nrotation=" + vp.RotationDeg.ToString("F3", CultureInfo.InvariantCulture) +
            "\npoints=" + pts.Count + "\nunit=" + req.UnitText +
            "\nplane_elev=" + req.ModelPlaneElevation.ToString("F3", CultureInfo.InvariantCulture) +
            "\nplane_normal=" + Fmt(req.ModelPlaneNormal) + "\napprox=" + approx.Count;

        var receipt = "[G-134 Vport2ModleBoundary RECEIPT]\nplanned_boundaries=1\npoints=" + pts.Count +
            "\nwrite_scope=NEW_MODEL_SPACE_BOUNDARY_ONLY\nviewport_unchanged=TRUE\nused_actual_clip=" + (usedClip ? "TRUE" : "FALSE") +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=REMOVE_CREATED_BY_RECEIPT_ONLY\ncommit_gate=POLICY_CONSENT_THEN_CREATE";

        return new Vp2mResult(steps, errors, pts, approx, lineage, usedClip, true, true, scale,
            manifest, prov.ToString(), receipt);
    }

    private static Vp2mResult Refused(List<string> steps, List<string> errors, List<Vp2mApproxEntry> approx) =>
        new(steps, errors, new List<OdrPoint>(), approx, "", false, true, true, 0,
            "", "result=REFUSED no_change=TRUE", "");

    private static double Norm(OdrPoint a) => Math.Sqrt(a.X * a.X + a.Y * a.Y + a.Z * a.Z);
    private static string Fmt(OdrPoint a) =>
        "(" + a.X.ToString("F3", CultureInfo.InvariantCulture) + "," + a.Y.ToString("F3", CultureInfo.InvariantCulture) + "," + a.Z.ToString("F3", CultureInfo.InvariantCulture) + ")";
}