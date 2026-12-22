using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum DiMode { Unset, Aligned, Horizontal, Vertical, Rotated }
public enum DiPlane { Unset, WCS, UCS }

public sealed record DiRequest(
    double P1X, double P1Y, double P2X, double P2Y, double P3X, double P3Y,
    DiMode Mode, DiPlane Plane,
    double DimScale, double UnitFactor, double RotationDeg,
    string StyleOverride,
    double UcsOriginX, double UcsOriginY, double UcsAngleDeg);

public sealed record DiPlacement(double DimLineX, double DimLineY, double Offset, string AssociationState);

public sealed record DiResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    double RawLength,
    double Measurement,
    string DisplayText,
    double DrawingScale,
    DiPlacement? Placement,
    string ProjectionState,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class DimInputEngine
{
    public static DiResult Run(DiRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Mode == DiMode.Unset) errors.Add("MODE_REQUIRED: ALIGNED/HORIZONTAL/VERTICAL/ROTATED 명시.");
        if (req.Plane == DiPlane.Unset) errors.Add("PLANE_REQUIRED: WCS/UCS 명시.");
        if (req.UnitFactor <= 0) errors.Add("UNIT_FACTOR_INVALID: 양수 필수.");
        if (req.DimScale <= 0) errors.Add("DIM_SCALE_INVALID: 양수 필수.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        double x1 = req.P1X, y1 = req.P1Y, x2 = req.P2X, y2 = req.P2Y, x3 = req.P3X, y3 = req.P3Y;
        if (req.Plane == DiPlane.UCS)
        {
            (x1, y1) = ToUcs(x1, y1, req);
            (x2, y2) = ToUcs(x2, y2, req);
            (x3, y3) = ToUcs(x3, y3, req);
        }
        double dx = x2 - x1, dy = y2 - y1;
        double rawLen = Math.Sqrt(dx * dx + dy * dy);
        if (rawLen == 0)
        {
            errors.Add("ZERO_LENGTH: p1==p2 — 0길이 치수 거절(0투영과 구분).");
            return Refused(steps, errors, diag);
        }

        double projected;
        string projState = "OK";
        switch (req.Mode)
        {
            case DiMode.Horizontal: projected = Math.Abs(dx); break;
            case DiMode.Vertical: projected = Math.Abs(dy); break;
            case DiMode.Rotated:
                double a = req.RotationDeg * Math.PI / 180.0;
                projected = Math.Abs(dx * Math.Cos(a) + dy * Math.Sin(a));
                break;
            default: projected = rawLen; break;
        }
        if (Math.Abs(projected) < 1e-9 && rawLen > 0)
        {
            projState = "ZERO_PROJECTION";
            projected = 0;
            diag.Add("ZERO_PROJECTION: 투영 0·길이>0 — 0길이와 별도 상태(업무 정책 UNRESOLVED·측정 0 보고).");
        }

        double measurement = projected * req.UnitFactor;
        string display = measurement.ToString("0.####", CultureInfo.InvariantCulture);
        double drawingScale = req.DimScale;

        double nx = -dy / rawLen, ny = dx / rawLen;
        double offset = (x3 - x1) * nx + (y3 - y1) * ny;
        double scaledOffset = offset * drawingScale;
        double midX = (x1 + x2) / 2, midY = (y1 + y2) / 2;
        double dimLineX = midX + nx * scaledOffset;
        double dimLineY = midY + ny * scaledOffset;
        string assoc = "P3_PLACEMENT_ONLY";
        var placement = new DiPlacement(dimLineX, dimLineY, scaledOffset, assoc);

        steps.Add($"측정 {req.Mode}/{req.Plane}: raw {rawLen:0.####} → 투영 {projected:0.####} × 단위 {req.UnitFactor} = {measurement:0.####}");
        steps.Add($"배치 p3 오프셋 {offset:0.####} × 그림배율 {drawingScale} = {scaledOffset:0.####} (측정값 불변·{assoc})");
        if (!string.IsNullOrEmpty(req.StyleOverride))
            steps.Add($"스타일 override '{req.StyleOverride}' — 로컬 후보만(전역/원본 변경 금지).");
        diag.Add("ZWCAD_DIM_CREATION_ASSOCIATION_ZERO_PROJECTION_POLICY=UNRESOLVED: 치수 생성/연관·0투영 업무 정책 미확정(한계).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-221 치수입력 PROVENANCE]");
        sb.AppendLine($"mode={req.Mode} plane={req.Plane} raw_length={rawLen.ToString("0.####", CultureInfo.InvariantCulture)} measurement={measurement.ToString("0.####", CultureInfo.InvariantCulture)} display={display} drawing_scale={drawingScale}");
        sb.AppendLine($"projection_state={projState} association={assoc}");
        sb.AppendLine("projection_formula_preserved=TRUE");
        sb.AppendLine("measurement_display_scale_separated=TRUE");
        sb.AppendLine("p3_no_measurement_change=TRUE");
        sb.AppendLine("zero_length_vs_zero_projection_distinct=TRUE");
        sb.AppendLine("style_override_local_only=TRUE");
        sb.AppendLine("original_geometry_unchanged=TRUE");
        sb.AppendLine("zwcad_dim_creation_association=UNRESOLVED");
        var receipt = $"[G-221 치수입력 RECEIPT]\nmeasurement={measurement.ToString("0.####", CultureInfo.InvariantCulture)}\nprojection_state={projState}\nnew_dimension_only=TRUE\nundo=SINGLE\ncommit_gate=POLICY_CONSENT_THEN_CREATE";
        return new DiResult(steps, errors, rawLen, measurement, display, drawingScale, placement, projState, diag, sb.ToString(), receipt);
    }

    private static (double, double) ToUcs(double x, double y, DiRequest req)
    {
        double dx = x - req.UcsOriginX, dy = y - req.UcsOriginY;
        double a = -req.UcsAngleDeg * Math.PI / 180.0;
        return (dx * Math.Cos(a) - dy * Math.Sin(a), dx * Math.Sin(a) + dy * Math.Cos(a));
    }

    private static DiResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(치수 미생성).");
        return new DiResult(steps, errors, 0, 0, "", 0, null, "REFUSED", diag, "", "result=REFUSED no_change=TRUE");
    }
}