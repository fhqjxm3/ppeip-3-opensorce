using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum BfSourceType { Line, Boundary, FilledPolygon }
public enum BfSide { Both, Left, Right }
public enum BfUnit { Planar, Geographic }
public enum BfZeroPolicy { Empty, Reject }
public enum BfRingRole { Outer, Hole, Stroke }

public sealed record BfRing(PoLoop Loop, BfRingRole Role);

public sealed record BfRequest(
    string SourceId,
    string Revision,
    string ScopeRevision,
    BfSourceType SourceType,
    IReadOnlyList<PoSegment> Segments,
    bool Closed,
    double Distance,
    BfSide Side,
    BfUnit Unit,
    PoCap Cap,
    PoJoin Join,
    double MiterLimit,
    double Tolerance,
    int MaxVertices,
    BfZeroPolicy ZeroPolicy);

public sealed record BfResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<BfRing> Rings,
    bool IsEmpty,
    string Lineage,
    string Provenance,
    string Receipt);

public static class PolyBufferEngine
{
    public static BfResult Run(BfRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.ScopeRevision)) errors.Add("STALE: 범위 revision 동결 필수.");
        if (req.Revision != req.ScopeRevision) errors.Add("STALE: 소스 revision 불일치.");
        if (req.Unit == BfUnit.Geographic) errors.Add("GEOGRAPHIC_UNIT: 지리 degree 입력 — 투영/왜곡 예산 명시 전 거부(각도를 거리로 오인 금지).");
        if (req.Tolerance <= 0) errors.Add("TOLERANCE_INVALID: 공차 양수 명시.");
        if (req.MaxVertices < 3) errors.Add("RESOURCE_LIMIT: 정점 한도 3 이상 명시.");
        if (req.Segments == null || req.Segments.Count == 0) errors.Add("DEGENERATE: 세그먼트 없음.");
        if (req.SourceType == BfSourceType.Line && req.Closed) errors.Add("SOURCE_TYPE_MISMATCH: LINE은 개방 체인(폐합은 BOUNDARY).");
        if (req.SourceType != BfSourceType.Line && !req.Closed) errors.Add("SOURCE_TYPE_MISMATCH: BOUNDARY/FILLED_POLYGON은 폐합 링 필수.");
        if (errors.Count > 0) return Refused(steps, errors);

        var segs = req.Segments!;
        if (req.Closed)
        {
            var pts = segs.Select(s => s.A).ToList();
            pts.Add(pts[0]);
            if (CalcEngine.SelfIntersects(pts))
            { errors.Add("INVALID_RING: 소스 링 자기교차 — validity 실패(repair 금지·거리 오차와 별도)."); return Refused(steps, errors); }
        }

        double d = req.Distance;
        if (req.SourceType != BfSourceType.FilledPolygon && d < 0)
        { errors.Add("NEGATIVE_LINE_DISTANCE: 선/경계 거리는 부호 없는 크기 — 음수 거부(면 음수 침식과 구분)."); return Refused(steps, errors); }
        if (req.SourceType == BfSourceType.FilledPolygon && req.Side != BfSide.Both)
        { errors.Add("SIDE_NOT_APPLICABLE: 채워진 면은 좌우 옵션 비적용(부호 있는 팽창/침식만)."); return Refused(steps, errors); }
        if (req.Side != BfSide.Both && req.Cap == PoCap.Square)
        { errors.Add("CAP_UNSUPPORTED: 편측 cap은 호스트별 확인 — Square 요청과 flat 강제 불일치(명시 거절)."); return Refused(steps, errors); }

        if (Math.Abs(d) <= 1e-12)
        {
            if (req.SourceType == BfSourceType.FilledPolygon)
            {
                var identity = segs.Select(s => new PoVertex(s.A.X, s.A.Y, s.Bulge)).ToList();
                double area = Math.Abs(Shoelace(identity));
                steps.Add("0 면 거리: 유효성 확인 후 identity 후보(repair 금지).");
                var rings0 = new List<BfRing> { new(new PoLoop(identity, false, area), BfRingRole.Outer) };
                return Done(steps, errors, rings0, false, req, "identity_zero_distance");
            }
            if (req.ZeroPolicy == BfZeroPolicy.Empty)
            {
                steps.Add("0 선 거리: EMPTY 정책 — 빈 결과(실패 아님).");
                return Done(steps, errors, Array.Empty<BfRing>(), true, req, "zero_line_empty");
            }
            errors.Add("ZERO_DISTANCE_REJECTED: 0 선 거리 명시 거부 정책.");
            return Refused(steps, errors);
        }

        var rings = new List<BfRing>();
        if (req.SourceType == BfSourceType.FilledPolygon)
        {
            double signedArea = Shoelace(segs.Select(s => s.A).ToList());
            bool ccw = signedArea > 0;
            if (d > 0)
            {
                var outSide = ccw ? PoSide.Right : PoSide.Left;
                var po = RunPo(req, PoWidthMode.ExplicitOneSide, d, outSide);
                if (po.Errors.Count > 0)
                {
                    if (po.Errors.Any(er => er.Contains("INVALID_TOPOLOGY")))
                    { errors.Add("OVERLAP_UNION_DEFERRED: 팽창 외곽 자기교차 — 스트로크 union 필요(단일 링 범위·부분 출력 금지)."); return Refused(steps, errors); }
                    errors.AddRange(po.Errors); return Refused(steps, errors);
                }
                var outer = po.Loops.OrderByDescending(l => l.ChordArea).First();
                rings.Add(new BfRing(outer, BfRingRole.Outer));
                steps.Add($"팽창 +{d:G6}: 외곽 링 면적 {outer.ChordArea:G6}(원 {Math.Abs(signedArea):G6}).");
            }
            else
            {
                double ed = -d;
                var po = RunPo(req, PoWidthMode.ConstantTotal, 2 * ed, PoSide.Left);
                if (po.Errors.Count > 0)
                {
                    if (po.Errors.Any(er => er.Contains("COLLAPSED_INNER_OFFSET") || er.Contains("INVALID_TOPOLOGY")))
                    {
                        steps.Add($"침식 {d:G6}: 내곽 소실/위상 붕괴 — EMPTY_RESULT(collapse empty·실패 아님).");
                        return Done(steps, errors, Array.Empty<BfRing>(), true, req, "erosion_collapse_empty");
                    }
                    errors.AddRange(po.Errors); return Refused(steps, errors);
                }
                var inner = po.Loops.OrderBy(l => l.ChordArea).FirstOrDefault();
                double innerSigned = Shoelace(inner?.Vertices ?? new List<PoVertex>());
                bool orientationFlipped = inner != null && (innerSigned > 0) != (signedArea > 0);
                bool halfplaneViolation = false;
                if (inner != null)
                {
                    double sign = ccw ? 1 : -1;
                    foreach (var s in segs)
                    {
                        double dx = s.B.X - s.A.X, dy = s.B.Y - s.A.Y;
                        double len = Math.Sqrt(dx * dx + dy * dy);
                        if (len <= 1e-12) continue;
                        dx /= len; dy /= len;
                        foreach (var v in inner.Vertices)
                        {
                            double cross = dx * (v.Y - s.A.Y) - dy * (v.X - s.A.X);
                            if (sign * cross < ed - req.Tolerance) { halfplaneViolation = true; break; }
                        }
                        if (halfplaneViolation) break;
                    }
                }
                if (inner == null || inner.ChordArea <= req.Tolerance || orientationFlipped || halfplaneViolation
                    || CalcEngine.SelfIntersects(inner.Vertices.Select(v => (v.X, v.Y)).Concat(new[] { (inner.Vertices[0].X, inner.Vertices[0].Y) }).ToList()))
                {
                    steps.Add($"침식 {d:G6}: 내곽 붕괴/반전/반평면 위반 — EMPTY_RESULT(실패와 구분·naive miter 무효 링 차단).");
                    return Done(steps, errors, Array.Empty<BfRing>(), true, req, "erosion_collapse_empty");
                }
                rings.Add(new BfRing(new PoLoop(inner.Vertices, false, inner.ChordArea), BfRingRole.Outer));
                steps.Add($"침식 {d:G6}: 축소 링 면적 {inner.ChordArea:G6}(원 {Math.Abs(signedArea):G6}).");
            }
        }
        else
        {
            var mode = req.Side == BfSide.Both ? PoWidthMode.ConstantTotal : PoWidthMode.ExplicitOneSide;
            double w = req.Side == BfSide.Both ? 2 * d : d;
            var po = RunPo(req, mode, w, req.Side == BfSide.Right ? PoSide.Right : PoSide.Left);
            if (po.Errors.Count > 0) { errors.AddRange(po.Errors); return Refused(steps, errors); }
            foreach (var lp in po.Loops)
            {
                var role = req.Closed ? (lp.IsHole ? BfRingRole.Hole : BfRingRole.Outer) : BfRingRole.Stroke;
                rings.Add(new BfRing(lp, role));
            }
            steps.Add($"{req.SourceType} 버퍼 {d:G6} side={req.Side}: 링 {rings.Count}건(role 분리).");
        }

        int totalVerts = rings.Sum(r => r.Loop.Vertices.Count);
        if (totalVerts > req.MaxVertices)
        { errors.Add($"RESOURCE_LIMIT: 결과 정점 {totalVerts} > 한도 {req.MaxVertices} — 부분 출력 금지."); return Refused(steps, errors); }

        return Done(steps, errors, rings, false, req, "buffer_ok");
    }

    private static PoResult RunPo(BfRequest req, PoWidthMode mode, double w, PoSide side)
        => PolyOutlineWidthEngine.Run(new PoRequest(req.SourceId, req.Revision, req.ScopeRevision, req.Segments, req.Closed,
            mode, w, w, side, req.Cap, req.Join, req.MiterLimit, req.Tolerance, false, "PT_BUFFER", "BYLAYER"));

    private static double Shoelace(IReadOnlyList<(double X, double Y)> pts)
    {
        double a = 0;
        for (int i = 0; i < pts.Count; i++)
        {
            var p = pts[i]; var q = pts[(i + 1) % pts.Count];
            a += p.X * q.Y - q.X * p.Y;
        }
        return a / 2;
    }

    private static double Shoelace(IReadOnlyList<PoVertex> pts)
        => Shoelace(pts.Select(p => (p.X, p.Y)).ToList());

    private static BfResult Done(List<string> steps, List<string> errors, IReadOnlyList<BfRing> rings, bool empty, BfRequest req, string tag)
    {
        var lineage = $"[SourceLineage] source={req.SourceId}@{req.Revision} type={req.SourceType} → rings={rings.Count} roles={string.Join("/", rings.Select(r => r.Role))} tag={tag} · hole_parent=component_0 · left_right_swap_on_reverse=TRUE";
        var sb = new StringBuilder();
        sb.AppendLine("[G-163 PolyBuffer PROVENANCE]");
        sb.AppendLine($"source_type={req.SourceType} distance={req.Distance:G9} side={req.Side} unit={req.Unit} cap={req.Cap} join={req.Join}");
        sb.AppendLine($"rings={rings.Count} empty={empty}");
        sb.AppendLine("shared_geometry_with_G162_semantics_separate=TRUE");
        sb.AppendLine("signed_polygon_distance_vs_unsigned_line=TRUE");
        sb.AppendLine("collapse_empty_distinct_from_failure=TRUE");
        sb.AppendLine("no_source_edit=TRUE");
        sb.AppendLine("no_partial_output_on_resource_limit=TRUE");
        sb.AppendLine("arc_joins_exact_bulge_no_sampling=TRUE");
        var receipt = $"[G-163 PolyBuffer RECEIPT]\nrings={rings.Count}\nempty={empty}\nsource_preserved=TRUE\nhost_roundtrip=HOST_PENDING\ncommit_gate=NEW_RINGS_READBACK_LINEAGE";
        return new BfResult(steps, errors, rings, empty, lineage, sb.ToString(), receipt);
    }

    private static BfResult Refused(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족 — 소스 보존(결과 없음).");
        return new BfResult(steps, errors, Array.Empty<BfRing>(), false, "", "",
            "result=REFUSED source_preserved=TRUE no_output=TRUE");
    }
}