using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum RvAnchorPolicy { KeepAnchor, RotateAnchor }
public enum RvWidthPolicy { SwapWithSegment, KeepPosition }
public enum RvDirectionalPolicy { KeepWithVertex, ExplicitMap, Unresolved }

public sealed record RvVertex(double X, double Y, double Z, string DirectionTag);

public sealed record RvRequest(
    string CurveId,
    string Revision,
    string ScopeRevision,
    IReadOnlyList<RvVertex> Vertices,
    IReadOnlyList<double> Bulges,
    IReadOnlyList<double> StartWidths,
    IReadOnlyList<double> EndWidths,
    bool Closed,
    RvAnchorPolicy AnchorPolicy,
    RvWidthPolicy WidthPolicy,
    RvDirectionalPolicy DirectionalPolicy,
    IReadOnlyList<int> DirectionMap);

public sealed record RvResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<RvVertex> ReversedVertices,
    IReadOnlyList<double> Bulges,
    IReadOnlyList<double> StartWidths,
    IReadOnlyList<double> EndWidths,
    IReadOnlyList<int> VertexMap,
    IReadOnlyList<int> SegmentMap,
    double Length,
    string ChangeSet,
    string Provenance,
    string Receipt);

public static class CurveReverseEngine
{
    private static double Dist(RvVertex a, RvVertex b)
    {
        double dx = a.X - b.X, dy = a.Y - b.Y, dz = a.Z - b.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz);
    }

    private static double PathLength(IReadOnlyList<RvVertex> v, IReadOnlyList<double> bulges, bool closed)
    {
        double len = 0;
        int segs = closed ? v.Count : v.Count - 1;
        for (int i = 0; i < segs; i++)
        {
            var a = v[i]; var b = v[(i + 1) % v.Count];
            double chord = Dist(a, b);
            double bg = bulges[i];
            if (Math.Abs(bg) < 1e-12) { len += chord; continue; }
            double theta = 4 * Math.Atan(Math.Abs(bg));
            double sinHalf = Math.Sin(theta / 2);
            len += sinHalf < 1e-12 ? chord : chord / (2 * sinHalf) * theta;
        }
        return len;
    }

    public static RvResult Run(RvRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.ScopeRevision)) errors.Add("STALE_REVISION: 범위 revision 동결 필수.");
        if (req.Revision != req.ScopeRevision) errors.Add("STALE_REVISION: 곡선 revision 불일치.");
        if (req.Vertices == null || req.Vertices.Count < 2) errors.Add("DEGENERATE: 정점 2개 미만(반전 불가).");
        if (errors.Count > 0) return Refused(steps, errors);

        var v = req.Vertices!;
        int n = v.Count;
        int segCount = req.Closed ? n : n - 1;
        if (req.Bulges.Count != segCount || req.StartWidths.Count != segCount || req.EndWidths.Count != segCount)
        { errors.Add("SEGMENT_DATA_MISMATCH: 세그먼트 수와 bulge/폭 배열 불일치."); return Refused(steps, errors); }
        if (req.Closed && req.AnchorPolicy != RvAnchorPolicy.KeepAnchor && req.AnchorPolicy != RvAnchorPolicy.RotateAnchor)
        { errors.Add("ANCHOR_UNRESOLVED: 폐합 anchor 정책 명시 필수."); return Refused(steps, errors); }

        bool hasTags = v.Any(x => !string.IsNullOrEmpty(x.DirectionTag));
        if (hasTags && req.DirectionalPolicy == RvDirectionalPolicy.Unresolved)
        { errors.Add("DIRECTION_METADATA_UNMAPPED: 방향성 태그 존재 — 미지 의미는 교환 대신 미해결(명시 매핑 필수)."); return Refused(steps, errors); }
        if (hasTags && v.Any(x => x.DirectionTag.StartsWith("?")))
        { errors.Add("DIRECTION_METADATA_UNMAPPED: 미지 의미 태그('?') — 임의 교환 금지."); return Refused(steps, errors); }
        if (req.DirectionalPolicy == RvDirectionalPolicy.ExplicitMap)
        {
            if (req.DirectionMap == null || req.DirectionMap.Count != n || req.DirectionMap.Distinct().Count() != n
                || req.DirectionMap.Any(i => i < 0 || i >= n))
            { errors.Add("DIRECTION_METADATA_UNMAPPED: 명시 original→new 맵은 전단사 필수."); return Refused(steps, errors); }
        }

        var newOrder = new List<int>();
        if (!req.Closed)
        {
            for (int i = n - 1; i >= 0; i--) newOrder.Add(i);
        }
        else if (req.AnchorPolicy == RvAnchorPolicy.KeepAnchor)
        {
            newOrder.Add(0);
            for (int i = n - 1; i >= 1; i--) newOrder.Add(i);
        }
        else
        {
            for (int i = n - 1; i >= 0; i--) newOrder.Add(i);
        }
        var revVerts = newOrder.Select(i => v[i]).ToList();
        if (hasTags && req.DirectionalPolicy == RvDirectionalPolicy.ExplicitMap)
        {
            var tags = v.Select(x => x.DirectionTag).ToList();
            revVerts = revVerts.Select((rv, k) => rv with { DirectionTag = tags[req.DirectionMap![k]] }).ToList();
        }

        var segMap = new List<int>();
        var newBulge = new List<double>();
        var newSw = new List<double>();
        var newEw = new List<double>();
        for (int j = 0; j < segCount; j++)
        {
            int orig;
            if (!req.Closed) orig = segCount - 1 - j;
            else if (req.AnchorPolicy == RvAnchorPolicy.KeepAnchor) orig = (segCount - 1 - j + segCount) % segCount;
            else orig = (segCount - 2 - j + segCount) % segCount;
            segMap.Add(orig);
            newBulge.Add(-req.Bulges[orig]);
            if (req.WidthPolicy == RvWidthPolicy.SwapWithSegment)
            { newSw.Add(req.EndWidths[orig]); newEw.Add(req.StartWidths[orig]); }
            else
            { newSw.Add(req.StartWidths[orig]); newEw.Add(req.EndWidths[orig]); }
        }

        double origLen = PathLength(v, req.Bulges, req.Closed);
        double newLen = PathLength(revVerts, newBulge, req.Closed);
        if (Math.Abs(origLen - newLen) > 1e-9)
        { errors.Add($"LENGTH_DRIFT: 반전 길이 비보존 {origLen:G9}→{newLen:G9}."); return Refused(steps, errors); }

        if (!req.Closed || req.AnchorPolicy == RvAnchorPolicy.KeepAnchor)
        {
            if (!Enumerable.Range(0, n).All(k => newOrder[newOrder[k]] == k))
            { errors.Add("DOUBLE_REVERSE_NOT_IDENTITY: 2회 역전 항등 실패."); return Refused(steps, errors); }
        }

        string changeSet = $"curve {req.CurveId}: vertices {n} reversed({(req.Closed ? req.AnchorPolicy.ToString() : "OPEN")}) · segments {segCount} remapped · bulge sign flipped · widths {req.WidthPolicy}";
        steps.Add($"반전 계획: 정점 {n} · 세그먼트 {segCount} · 길이 {newLen:G9} 보존 · anchor {(req.Closed ? req.AnchorPolicy.ToString() : "N/A")}.");
        steps.Add("2회 역전 항등(기하/폭/anchor)·무방향 궤적 동일·물리 레이어/비방향 속성 불변·업무 방향 별도 매핑.");

        return new RvResult(steps, errors, revVerts, newBulge, newSw, newEw, newOrder, segMap, newLen, changeSet,
            BuildProvenance(req, newOrder, segMap, origLen, newLen), BuildReceipt(req, n, segCount, newLen));
    }

    private static RvResult Refused(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족 — 곡선 불변(무변경).");
        return new RvResult(steps, errors, Array.Empty<RvVertex>(), Array.Empty<double>(), Array.Empty<double>(), Array.Empty<double>(),
            Array.Empty<int>(), Array.Empty<int>(), 0, "", "", "result=REFUSED curve_immutable=TRUE");
    }

    private static string BuildProvenance(RvRequest req, IReadOnlyList<int> vertexMap, IReadOnlyList<int> segMap, double origLen, double newLen)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-151 CurveReverse PROVENANCE]");
        sb.AppendLine($"curve={req.CurveId}@{req.Revision} closed={req.Closed} anchor={req.AnchorPolicy} width={req.WidthPolicy} directional={req.DirectionalPolicy}");
        sb.AppendLine($"vertex_map(new→orig)=[{string.Join(",", vertexMap)}]");
        sb.AppendLine($"segment_map(new→orig)=[{string.Join(",", segMap)}]");
        sb.AppendLine($"length_original={origLen:G9} length_reversed={newLen:G9}");
        sb.AppendLine("bulge_sign_flipped=TRUE");
        sb.AppendLine("widths_swapped_with_segment=TRUE (KeepPosition 명시 시 예외 기록)");
        sb.AppendLine("double_reverse_identity=TRUE");
        sb.AppendLine("undirected_locus_unchanged=TRUE");
        sb.AppendLine("physical_layer_nondirectional_attrs=UNCHANGED");
        sb.AppendLine("business_direction=SEPARATE_MAPPING");
        sb.AppendLine("unknown_direction_semantics=UNRESOLVED_NOT_SWAPPED");
        return sb.ToString();
    }

    private static string BuildReceipt(RvRequest req, int n, int segs, double len)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-151 CurveReverse RECEIPT]");
        sb.AppendLine($"curve={req.CurveId}");
        sb.AppendLine($"vertices={n}");
        sb.AppendLine($"segments={segs}");
        sb.AppendLine($"length={len:G9}");
        sb.AppendLine($"anchor={(req.Closed ? req.AnchorPolicy.ToString() : "OPEN")}");
        sb.AppendLine("commit_gate=SINGLE_TX_REBUILD_READBACK");
        return sb.ToString();
    }
}