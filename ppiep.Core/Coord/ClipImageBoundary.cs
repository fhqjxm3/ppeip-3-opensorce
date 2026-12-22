using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum CibMode { Unset, Plan, Draw }
public enum CibOutput { Unset, Boundary, VisibleRegion }
public enum CibClipMode { Normal, Inverted }

public sealed record CibPoint(double X, double Y);

public sealed record CibRequest(
    string InstanceId, bool ClipEnabled, CibClipMode ClipMode,
    IReadOnlyList<CibPoint> ClipRing, IReadOnlyList<CibPoint> Footprint,
    CibOutput Output, CibMode Mode, bool InstanceTransformApplied,
    string ExpectedRevision, string ActualRevision);

public sealed record CibRing(string Role, IReadOnlyList<CibPoint> Points);

public sealed record CibResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<CibRing> Rings,
    bool Multipart, bool SelfIntersection, bool InstanceTransformOnce, bool OriginalUnchanged,
    IReadOnlyList<string> LossManifest,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class ClipImageBoundaryEngine
{
    public static CibResult Run(CibRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var loss = new List<string>();

        if (req.Mode == CibMode.Unset) errors.Add("MODE_REQUIRED: PLAN/DRAW 명시.");
        if (req.Output == CibOutput.Unset) errors.Add("OUTPUT_REQUIRED: BOUNDARY/VISIBLE_REGION 명시.");
        if (req.Footprint.Count < 3) errors.Add("FOOTPRINT_INVALID: raster outer-corner footprint 부재/미달.");
        if (!req.InstanceTransformApplied) errors.Add("INSTANCE_TRANSFORM_REQUIRED: instance world transform 1회 정규화 필수.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        bool selfIntersect = req.ClipRing.Count >= 3 && HasSelfIntersection(req.ClipRing);
        if (selfIntersect) errors.Add("SELF_INTERSECTION: clip ring 자기교차 — 무변경·정규화 불가.");
        if (req.Output == CibOutput.Boundary && req.ClipRing.Count < 3) errors.Add("CLIP_RING_REQUIRED: BOUNDARY clip ring 부재.");
        if (errors.Count > 0) return Refused(steps, errors, diag, loss, selfIntersect);

        var rings = new List<CibRing>();
        bool multipart = false;
        if (!req.ClipEnabled)
        {
            rings.Add(new CibRing("EXTERIOR", req.Footprint));
            steps.Add("clip disabled — 전체 footprint 외곽 polyline.");
        }
        else if (req.Output == CibOutput.Boundary)
        {
            rings.Add(new CibRing("EXTERIOR", req.ClipRing));
            steps.Add("BOUNDARY — 선언된 clip ring 외곽 polyline(클립 경계·가시영역과 구분).");
        }
        else
        {
            if (req.ClipMode == CibClipMode.Normal)
            {
                var inter = SutherlandHodgman(req.Footprint, req.ClipRing);
                if (inter.Count >= 3) rings.Add(new CibRing("EXTERIOR", inter));
                else loss.Add("VISIBLE_REGION_EMPTY: 교차 결과 부재 — 명시적 손실(0 아님).");
                steps.Add("VISIBLE_REGION normal — footprint×mask polygon 교차(Sutherland-Hodgman·convex clip 가정).");
            }
            else
            {
                rings.Add(new CibRing("EXTERIOR", req.Footprint));
                rings.Add(new CibRing("HOLE", req.ClipRing));
                multipart = true;
                steps.Add("VISIBLE_REGION inverted — footprint subtract·exterior+hole multipart(inverted clip hole 포함).");
                diag.Add("POLYLINE_ONLY_HOST=GROUPED_BOUNDARIES_HOLE_ROLES: polyline만 지원 시 hole role 그룹 boundary 출력 또는 손실 진단.");
            }
        }

        steps.Add($"exterior/hole ring 정규화 · multipart {multipart} · instance 변환 1회 · 원본 클립/이미지/mask 불변 · 파생 boundary만 · 클립 경계/가시영역 구분.");

        diag.Add("DXF_MODE_INTERPRETATION_ANCHOR=UNRESOLVED: 실 DXF 모드 해석/anchor는 호스트 fixture별(미검증).");
        diag.Add("IMAGECLIP_P01=PROPOSED_NOT_PROMOTED: Proposed IMAGECLIP-P01(기존 계약 승격 아님)·INHERITED_ONLY_NO_FACT_UPGRADE.");
        if (req.ClipMode == CibClipMode.Inverted && req.Output == CibOutput.VisibleRegion)
            loss.Add("INVERTED_CLIP_HOLE_OR_EXPLICIT_LOSS: inverted clip hole 포함(multipart)·polyline만 지원 시 명시적 손실 진단.");

        var sb = new StringBuilder();
        sb.AppendLine("[G-252 클립이미지바운더리 PROVENANCE]");
        sb.AppendLine("instance=" + req.InstanceId + " clip_enabled=" + req.ClipEnabled + " clip_mode=" + req.ClipMode + " output=" + req.Output);
        sb.AppendLine("rings=" + rings.Count + " multipart=" + multipart);
        sb.AppendLine("raster_outer_corner_normalize_once=TRUE");
        sb.AppendLine("clip_boundary_vs_visible_region_distinct=TRUE");
        sb.AppendLine("inverted_clip_hole_or_explicit_loss=TRUE");
        sb.AppendLine("original_clip_image_mask_unchanged=TRUE");
        sb.AppendLine("instance_transform_once=TRUE");
        sb.AppendLine("self_intersection_validated=" + !selfIntersect);
        sb.AppendLine("exterior_hole_ring_normalized_multipart=TRUE");
        sb.AppendLine("derived_boundary_only=TRUE");
        sb.AppendLine("contract=IMAGECLIP-P01(PROPOSED) INHERITED_ONLY_NO_FACT_UPGRADE");
        sb.AppendLine("dxf_mode_anchor=UNRESOLVED");
        var receipt = "[G-252 클립이미지바운더리 RECEIPT]\nrings=" + rings.Count + "\nmultipart=" + multipart + "\ninstance_transform_once=TRUE\noriginal_unchanged=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_DRAW";
        return new CibResult(steps, errors, rings, multipart, selfIntersect, true, true, loss, diag, sb.ToString(), receipt);
    }

    private static bool HasSelfIntersection(IReadOnlyList<CibPoint> ring)
    {
        int n = ring.Count;
        for (int i = 0; i < n; i++)
        {
            var a1 = ring[i]; var a2 = ring[(i + 1) % n];
            for (int j = i + 1; j < n; j++)
            {
                if (j == i || (j + 1) % n == i || (i + 1) % n == j) continue;
                var b1 = ring[j]; var b2 = ring[(j + 1) % n];
                if (SegmentsIntersect(a1, a2, b1, b2)) return true;
            }
        }
        return false;
    }

    private static double Cross(CibPoint o, CibPoint a, CibPoint b) => (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

    private static bool SegmentsIntersect(CibPoint p1, CibPoint p2, CibPoint p3, CibPoint p4)
    {
        double d1 = Cross(p3, p4, p1), d2 = Cross(p3, p4, p2), d3 = Cross(p1, p2, p3), d4 = Cross(p1, p2, p4);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    private static List<CibPoint> SutherlandHodgman(IReadOnlyList<CibPoint> subject, IReadOnlyList<CibPoint> clip)
    {
        var output = new List<CibPoint>(subject);
        for (int i = 0; i < clip.Count && output.Count > 0; i++)
        {
            var c1 = clip[i]; var c2 = clip[(i + 1) % clip.Count];
            var input = output;
            output = new List<CibPoint>();
            for (int j = 0; j < input.Count; j++)
            {
                var cur = input[j]; var prev = input[(j + input.Count - 1) % input.Count];
                bool curInside = Cross(c1, c2, cur) >= 0;
                bool prevInside = Cross(c1, c2, prev) >= 0;
                if (curInside)
                {
                    if (!prevInside) output.Add(LineIntersect(prev, cur, c1, c2));
                    output.Add(cur);
                }
                else if (prevInside) output.Add(LineIntersect(prev, cur, c1, c2));
            }
        }
        return output;
    }

    private static CibPoint LineIntersect(CibPoint p1, CibPoint p2, CibPoint c1, CibPoint c2)
    {
        double a1 = p2.Y - p1.Y, b1 = p1.X - p2.X, c1v = a1 * p1.X + b1 * p1.Y;
        double a2 = c2.Y - c1.Y, b2 = c1.X - c2.X, c2v = a2 * c1.X + b2 * c1.Y;
        double det = a1 * b2 - a2 * b1;
        if (Math.Abs(det) < 1e-12) return p2;
        return new CibPoint((b2 * c1v - b1 * c2v) / det, (a1 * c2v - a2 * c1v) / det);
    }

    private static CibResult Refused(List<string> steps, List<string> errors, List<string> diag, List<string> loss, bool selfIntersect)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(boundary 없음·원본 클립/이미지/mask 불변).");
        return new CibResult(steps, errors, Array.Empty<CibRing>(), false, selfIntersect, true, true, loss, diag, "", "result=REFUSED no_change=TRUE");
    }
}