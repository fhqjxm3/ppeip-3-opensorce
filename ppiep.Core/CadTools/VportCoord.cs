using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum VcPlane { XY, XZ, YZ }
public enum VcClip { Rectangle, TrueClip }
public enum VcCoordMode { DcsWcs, UcsExplicit }
public enum VcProjection { Orthographic, Perspective }

public sealed record VcViewport(
    string ViewportId,
    string LayoutId,
    string Revision,
    double CenterPaperX,
    double CenterPaperY,
    double PaperWidth,
    double PaperHeight,
    double ViewCenterX,
    double ViewCenterY,
    double ViewCenterZ,
    double Twist,
    double Scale,
    double ViewDirX,
    double ViewDirY,
    double ViewDirZ,
    bool Locked,
    IReadOnlyList<(double X, double Y)>? ClipRing);

public sealed record VcRequest(
    VcViewport Viewport,
    VcProjection Projection,
    VcPlane Plane,
    VcClip Clip,
    VcCoordMode CoordMode,
    (double X, double Y)? UcsOrigin,
    (double X, double Y)? UcsBasisX,
    (double X, double Y)? UcsBasisY,
    int DisplayDigits,
    double TextHeight,
    bool AnnotationRequested);

public sealed record VcPoint(string Label, double RawA, double RawB, string Display, double PaperX, double PaperY, double Residual);

public sealed record VcResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<VcPoint> Points,
    double MaxResidual,
    IReadOnlyList<string> AnnotationTexts,
    string Provenance,
    string Receipt);

public static class VportCoordEngine
{
    private static string F(double v) => v.ToString("0.##########", CultureInfo.InvariantCulture);

    public static VcResult Run(VcRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var vp = req.Viewport;

        if (vp == null || string.IsNullOrWhiteSpace(vp.ViewportId) || string.IsNullOrWhiteSpace(vp.LayoutId))
            errors.Add("SNAPSHOT_STALE: 뷰포트 ID/레이아웃 명시 필수.");
        else if (string.IsNullOrWhiteSpace(vp.Revision))
            errors.Add("SNAPSHOT_STALE: revision 동결 필수.");
        if (vp != null)
        {
            if (vp.Scale <= 0) errors.Add("INVALID_SCALE: DCS/paper scale 양수 명시.");
            if (vp.PaperWidth <= 0 || vp.PaperHeight <= 0) errors.Add("SNAPSHOT_INVALID: paper 크기 양수.");
            if (!Fin(vp.CenterPaperX) || !Fin(vp.CenterPaperY) || !Fin(vp.ViewCenterX) || !Fin(vp.ViewCenterY) || !Fin(vp.ViewCenterZ) || !Fin(vp.Twist))
                errors.Add("NONFINITE: 비유한 스냅샷 값(0 치환 금지).");
        }
        if (req.DisplayDigits < 0 || req.DisplayDigits > 10) errors.Add("DIGITS_INVALID: 표시 자릿수 0~10.");
        if (req.TextHeight <= 0) errors.Add("STYLE_INVALID: 문자 높이 양수(표시만).");
        if (req.Projection == VcProjection.Perspective)
            errors.Add("PERSPECTIVE_UNSUPPORTED: 보정 역투영+평면 교차 미구현 — 정직 거절(근사 대체 금지).");
        if (errors.Count > 0 || vp == null) return Empty(steps, errors);

        (double, double, double) normal = req.Plane switch
        {
            VcPlane.XY => (0, 0, 1),
            VcPlane.XZ => (0, 1, 0),
            _ => (1, 0, 0),
        };
        double dirLen = Math.Sqrt(vp.ViewDirX * vp.ViewDirX + vp.ViewDirY * vp.ViewDirY + vp.ViewDirZ * vp.ViewDirZ);
        if (dirLen < 1e-12)
        { errors.Add("PROJECTION_UNDEFINED: 시선 방향 벡터 없음."); return Empty(steps, errors); }
        double dot = (vp.ViewDirX * normal.Item1 + vp.ViewDirY * normal.Item2 + vp.ViewDirZ * normal.Item3) / dirLen;
        if (Math.Abs(Math.Abs(dot) - 1) > 1e-9)
        { errors.Add("PROJECTION_UNDEFINED: 비직교 시선 — 명시 평면 교차 미구현(임의 투영 금지)."); return Empty(steps, errors); }

        double uox = 0, uoy = 0, bxx = 1, bxy = 0, byx = 0, byy = 1;
        if (req.CoordMode == VcCoordMode.UcsExplicit)
        {
            if (req.UcsOrigin == null || req.UcsBasisX == null || req.UcsBasisY == null)
            { errors.Add("PROJECTION_UNDEFINED: UCS 명시 원점/기저 필수(기본값 없음)."); return Empty(steps, errors); }
            uox = req.UcsOrigin.Value.X; uoy = req.UcsOrigin.Value.Y;
            bxx = req.UcsBasisX.Value.X; bxy = req.UcsBasisX.Value.Y;
            byx = req.UcsBasisY.Value.X; byy = req.UcsBasisY.Value.Y;
            double det = bxx * byy - bxy * byx;
            if (Math.Abs(det) < 1e-12)
            { errors.Add("PROJECTION_UNDEFINED: UCS 기저 특이(역변환 불가)."); return Empty(steps, errors); }
        }

        var paperPts = new List<(string label, double x, double y)>();
        double hw = vp.PaperWidth / 2, hh = vp.PaperHeight / 2;
        if (req.Clip == VcClip.Rectangle)
        {
            paperPts.Add(("BL", vp.CenterPaperX - hw, vp.CenterPaperY - hh));
            paperPts.Add(("BR", vp.CenterPaperX + hw, vp.CenterPaperY - hh));
            paperPts.Add(("TR", vp.CenterPaperX + hw, vp.CenterPaperY + hh));
            paperPts.Add(("TL", vp.CenterPaperX - hw, vp.CenterPaperY + hh));
        }
        else
        {
            if (vp.ClipRing == null || vp.ClipRing.Count < 3)
            { errors.Add("CLIP_RING_REQUIRED: TrueClip은 링 3점 이상 명시(사각형 대체 금지)."); return Empty(steps, errors); }
            for (int i = 0; i < vp.ClipRing.Count; i++)
                paperPts.Add(($"C{i + 1}", vp.ClipRing[i].X, vp.ClipRing[i].Y));
        }

        double cos = Math.Cos(vp.Twist), sin = Math.Sin(vp.Twist);
        var points = new List<VcPoint>();
        var anns = new List<string>();
        double maxResidual = 0;
        string fmt = "0." + new string('0', req.DisplayDigits);

        foreach (var (label, px, py) in paperPts)
        {
            double dx = px - vp.CenterPaperX, dy = py - vp.CenterPaperY;
            double rx = dx * cos - dy * sin, ry = dx * sin + dy * cos;
            (double cU, double cV) = req.Plane switch
            {
                VcPlane.XY => (vp.ViewCenterX, vp.ViewCenterY),
                VcPlane.XZ => (vp.ViewCenterX, vp.ViewCenterZ),
                _ => (vp.ViewCenterY, vp.ViewCenterZ),
            };
            double a = cU + rx * vp.Scale;
            double b = cV + ry * vp.Scale;
            if (req.CoordMode == VcCoordMode.UcsExplicit)
            {
                double det = bxx * byy - bxy * byx;
                double ex = a - uox, ey = b - uoy;
                a = (ex * byy - ey * byx) / det;
                b = (bxx * ey - bxy * ex) / det;
            }
            double ia = a, ib = b;
            if (req.CoordMode == VcCoordMode.UcsExplicit)
            {
                ia = uox + bxx * a + byx * b;
                ib = uoy + bxy * a + byy * b;
            }
            double ox = (ia - cU) / vp.Scale;
            double oy = (ib - cV) / vp.Scale;
            double bx = ox * cos + oy * sin + vp.CenterPaperX;
            double by = -ox * sin + oy * cos + vp.CenterPaperY;
            double residual = Math.Sqrt((bx - px) * (bx - px) + (by - py) * (by - py));
            maxResidual = Math.Max(maxResidual, residual);
            string disp = $"({Math.Round(a, req.DisplayDigits, MidpointRounding.AwayFromZero).ToString(fmt, CultureInfo.InvariantCulture)}, {Math.Round(b, req.DisplayDigits, MidpointRounding.AwayFromZero).ToString(fmt, CultureInfo.InvariantCulture)})";
            points.Add(new VcPoint(label, a, b, disp, px, py, residual));
            if (req.AnnotationRequested) anns.Add($"{label}: {disp}");
        }

        if (maxResidual > 1e-6 * Math.Max(1, vp.PaperWidth))
        { errors.Add($"RESIDUAL_EXCEEDED: 재투영 잔차 {F(maxResidual)} 초과 — 결과 거절."); return Empty(steps, errors); }

        steps.Add($"뷰포트 {vp.ViewportId}@{vp.LayoutId} · 점 {points.Count}건({req.Clip}) · 평면 {req.Plane} · 좌표계 {req.CoordMode}.");
        steps.Add($"twist={F(vp.Twist)}(명시 부호) · scale={F(vp.Scale)} DCS/paper · 최대 재투영 잔차={F(maxResidual)}.");
        steps.Add("표시만 반올림(원시값 보존)·뷰포트 잠금/뷰 불변·임의 Z 생성 금지·어댑터는 호스트 API 속성(raw code 미사용).");

        return new VcResult(steps, errors, points, maxResidual, anns,
            BuildProvenance(req, points, maxResidual), BuildReceipt(req, points, maxResidual));
    }

    private static bool Fin(double v) => !double.IsNaN(v) && !double.IsInfinity(v);

    private static string BuildProvenance(VcRequest req, IReadOnlyList<VcPoint> points, double maxResidual)
    {
        var sb = new StringBuilder();
        var vp = req.Viewport;
        sb.AppendLine("[G-133 Vport도곽좌표 PROVENANCE]");
        sb.AppendLine($"viewport={vp.ViewportId} layout={vp.LayoutId} revision={vp.Revision} locked={vp.Locked}");
        sb.AppendLine($"paper_center=({F(vp.CenterPaperX)},{F(vp.CenterPaperY)}) paper_size={F(vp.PaperWidth)}x{F(vp.PaperHeight)}");
        sb.AppendLine($"dcs_center=({F(vp.ViewCenterX)},{F(vp.ViewCenterY)},{F(vp.ViewCenterZ)}) twist={F(vp.Twist)} scale={F(vp.Scale)}");
        sb.AppendLine($"projection={req.Projection} plane={req.Plane} clip={req.Clip} coord_mode={req.CoordMode} digits={req.DisplayDigits}");
        foreach (var p in points)
            sb.AppendLine($"point {p.Label}: paper=({F(p.PaperX)},{F(p.PaperY)}) raw=({F(p.RawA)},{F(p.RawB)}) display={p.Display} residual={F(p.Residual)}");
        sb.AppendLine($"max_residual={F(maxResidual)}");
        sb.AppendLine("twist_sign=EXPLICIT_INPUT_NO_GUESS");
        sb.AppendLine("display_round_only=TRUE");
        sb.AppendLine("raw_values_preserved=TRUE");
        sb.AppendLine("arbitrary_z=FORBIDDEN");
        sb.AppendLine("reprojection_residual_verified=TRUE");
        sb.AppendLine("viewport_lock_view_immutable=TRUE");
        sb.AppendLine("adapter_code_policy=HOST_API_NOT_RAW_CODES (code 2/3 불일치 경로 미사용)");
        sb.AppendLine("perspective=PERSPECTIVE_UNSUPPORTED");
        return sb.ToString();
    }

    private static VcResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족 — 뷰포트 불변(무변경).");
        return new VcResult(steps, errors, Array.Empty<VcPoint>(), 0, Array.Empty<string>(), "", "result=REFUSED viewport_immutable=TRUE");
    }

    private static string BuildReceipt(VcRequest req, IReadOnlyList<VcPoint> points, double maxResidual)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-133 Vport도곽좌표 RECEIPT]");
        sb.AppendLine($"viewport={req.Viewport.ViewportId}");
        sb.AppendLine($"layout={req.Viewport.LayoutId}");
        sb.AppendLine($"revision={req.Viewport.Revision}");
        sb.AppendLine($"points={points.Count}");
        sb.AppendLine($"clip_mode={req.Clip}");
        sb.AppendLine($"plane={req.Plane}");
        sb.AppendLine($"coord_mode={req.CoordMode}");
        sb.AppendLine($"max_residual={F(maxResidual)}");
        sb.AppendLine($"display_digits={req.DisplayDigits}");
        sb.AppendLine("display_round_only=TRUE");
        sb.AppendLine("viewport_unlock=FORBIDDEN");
        sb.AppendLine("viewport_pan=FORBIDDEN");
        sb.AppendLine("annotation_new_objects_only=TRUE");
        sb.AppendLine($"annotation_requested={req.AnnotationRequested}");
        sb.AppendLine("ADAPTER_CODE_UNVERIFIED=raw_code_path_not_used");
        return sb.ToString();
    }
}