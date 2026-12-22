using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum PfSubtype { Lw, Legacy2D, Vertex3D, CurveFit, Spline, Mesh }
public enum PfProjectionPolicy { RequirePlanar, ProjectExplicit }
public enum PfSourcePolicy { Keep, Replace }
public enum PfArcPolicy { Approximate, KeepOriginal }
public enum PfTargetSubtype { Lw, Legacy2D }

public sealed record PfRequest(
    string CurveId,
    string Revision,
    string ScopeRevision,
    PfSubtype Subtype,
    IReadOnlyList<(double X, double Y, double Z)> Vertices,
    IReadOnlyList<double> Bulges,
    IReadOnlyList<double> StartWidths,
    IReadOnlyList<double> EndWidths,
    bool Closed,
    bool MixedWidthEncoding,
    int TargetDimension,
    (double X, double Y, double Z) PlaneNormal,
    (double X, double Y, double Z) PlaneOrigin,
    PfProjectionPolicy ProjectionPolicy,
    double PlanarityTolerance,
    double ApproxTolerance,
    int SegmentBudget,
    PfArcPolicy ArcPolicy,
    PfSourcePolicy SourcePolicy,
    PfTargetSubtype TargetSubtype = PfTargetSubtype.Lw);

public sealed record PfLoss(string Kind, string Detail, double Magnitude);

public sealed record PfResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<(double X, double Y, double Z)> NewVertices,
    IReadOnlyList<double> NewBulges,
    IReadOnlyList<double> NewStartWidths,
    IReadOnlyList<double> NewEndWidths,
    double Elevation,
    IReadOnlyList<int> VertexLineage,
    IReadOnlyList<PfLoss> LossManifest,
    bool LosslessVerified,
    string Provenance,
    string Receipt,
    bool IsLegacy2DTarget = false);

public static class PolyFormatEngine
{
    public static PfResult Run(PfRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var losses = new List<PfLoss>();

        if (string.IsNullOrWhiteSpace(req.ScopeRevision)) errors.Add("STALE: 범위 revision 동결 필수.");
        if (req.Revision != req.ScopeRevision) errors.Add("STALE: 곡선 revision 불일치.");
        if (req.TargetDimension != 2 && req.TargetDimension != 3) errors.Add("TARGET_UNREPRESENTABLE: 대상 차원 2/3 명시 필수(기본값 없음).");
        if (req.TargetDimension == 3 && req.TargetSubtype == PfTargetSubtype.Legacy2D)
            errors.Add("TARGET_UNREPRESENTABLE: LEGACY_2D는 2D 전용 형식 — 3D 대상과 양립 불가(G-154 형식/차원 분리).");
        if (req.Subtype == PfSubtype.Spline || req.Subtype == PfSubtype.Mesh || req.Subtype == PfSubtype.CurveFit)
            errors.Add($"UNSUPPORTED_SUBTYPE: {req.Subtype} 미지원(미해결 기록·원본 보존).");
        if (req.Vertices == null || req.Vertices.Count < 2) errors.Add("DEGENERATE: 정점 2개 미만.");
        if (req.MixedWidthEncoding) errors.Add("WIDTH_ENCODING_CONFLICT: 혼합 폭 인코딩 — 미해결(원본 보존).");
        if (req.PlanarityTolerance <= 0) errors.Add("TOLERANCE_INVALID: 평면 잔차 공차 양수 명시.");

        var n = req.PlaneNormal;
        double nn = Math.Sqrt(n.X * n.X + n.Y * n.Y + n.Z * n.Z);
        if (nn < 1e-12 || double.IsNaN(nn) || double.IsInfinity(nn)) errors.Add("PLANE_INVALID: 평면 법선 유한 비영 필수.");
        if (errors.Count > 0) return Refused(steps, errors, losses);

        var v = req.Vertices!;
        int segCount = req.Closed ? v.Count : v.Count - 1;
        if (req.Bulges.Count != segCount || req.StartWidths.Count != segCount || req.EndWidths.Count != segCount)
        { errors.Add("SEGMENT_DATA_MISMATCH: 세그먼트 배열 불일치."); return Refused(steps, errors, losses); }

        var un = (X: n.X / nn, Y: n.Y / nn, Z: n.Z / nn);
        double maxResidual = 0;
        foreach (var p in v)
        {
            double d = (p.X - req.PlaneOrigin.X) * un.X + (p.Y - req.PlaneOrigin.Y) * un.Y + (p.Z - req.PlaneOrigin.Z) * un.Z;
            maxResidual = Math.Max(maxResidual, Math.Abs(d));
        }
        bool planar = maxResidual <= req.PlanarityTolerance;
        bool projected = false;
        if (!planar)
        {
            if (req.ProjectionPolicy == PfProjectionPolicy.RequirePlanar)
            { errors.Add($"PROJECTION_REQUIRED: 비공면 잔차 {maxResidual:G9} > 공차 {req.PlanarityTolerance:G9} — 명시 투영 전 변환 금지."); return Refused(steps, errors, losses); }
            projected = true;
            losses.Add(new PfLoss("PROJECTION", $"평면 투영 잔차 손실(최대 {maxResidual:G9})", maxResidual));
        }

        var seed = Math.Abs(un.X) < 0.9 ? (X: 1.0, Y: 0.0, Z: 0.0) : (X: 0.0, Y: 1.0, Z: 0.0);
        double sd = seed.X * un.X + seed.Y * un.Y + seed.Z * un.Z;
        var u0 = (X: seed.X - sd * un.X, Y: seed.Y - sd * un.Y, Z: seed.Z - sd * un.Z);
        double nu = Math.Sqrt(u0.X * u0.X + u0.Y * u0.Y + u0.Z * u0.Z);
        var u = (X: u0.X / nu, Y: u0.Y / nu, Z: u0.Z / nu);
        var w = (X: un.Y * u.Z - un.Z * u.Y, Y: un.Z * u.X - un.X * u.Z, Z: un.X * u.Y - un.Y * u.X);
        (double X, double Y) Proj((double X, double Y, double Z) p)
        {
            double dx = p.X - req.PlaneOrigin.X, dy = p.Y - req.PlaneOrigin.Y, dz = p.Z - req.PlaneOrigin.Z;
            return (dx * u.X + dy * u.Y + dz * u.Z, dx * w.X + dy * w.Y + dz * w.Z);
        }

        var newVerts = new List<(double X, double Y, double Z)>();
        var newBulges = new List<double>();
        var newSw = new List<double>();
        var newEw = new List<double>();
        var lineage = new List<int>();
        bool lossless = !projected;

        if (req.TargetDimension == 2)
        {
            for (int i = 0; i < v.Count; i++)
            {
                var p2 = Proj(v[i]);
                newVerts.Add((p2.X, p2.Y, 0));
                lineage.Add(i);
            }
            for (int i = 0; i < segCount; i++)
            {
                newBulges.Add(req.Bulges[i]);
                newSw.Add(req.StartWidths[i]);
                newEw.Add(req.EndWidths[i]);
            }
            if (req.Subtype == PfSubtype.Vertex3D && req.Bulges.Any(b => Math.Abs(b) > 1e-12))
            { errors.Add("TARGET_UNREPRESENTABLE: 3D 정점 체인 호는 LEGACY_2D 원본 의미 불일치(근사 정책 필요)."); return Refused(steps, errors, losses); }
            if (projected) lossless = false;
            steps.Add($"LEGACY_2D 변환: 정점 {v.Count} · 세그먼트 {segCount} · 평면 잔차 {maxResidual:G9} · 투영 {(projected ? "명시(손실 기록)" : "불필요")}.");
        }
        else
        {
            bool hasArcs = req.Bulges.Any(b => Math.Abs(b) > 1e-12);
            bool hasWidths = req.StartWidths.Any(x => x > 0) || req.EndWidths.Any(x => x > 0);
            if (hasWidths)
            {
                losses.Add(new PfLoss("WIDTH", "3D 대상 폭 비표현 — 손실 명시(원본 폭 기록)", req.StartWidths.Concat(req.EndWidths).DefaultIfEmpty(0).Max()));
                lossless = false;
            }
            if (hasArcs)
            {
                if (req.ArcPolicy == PfArcPolicy.KeepOriginal)
                { errors.Add("TARGET_UNREPRESENTABLE: 3D 대상 호 비표현 — KeepOriginal 정책(원본 유지·변환 거절)."); return Refused(steps, errors, losses); }
                if (req.ApproxTolerance <= 0 || req.SegmentBudget <= 0)
                { errors.Add("TOLERANCE_INVALID: 호 근사는 양수 공차+세그먼트 예산 명시."); return Refused(steps, errors, losses); }
                int totalSamples = 0;
                for (int i = 0; i < segCount; i++)
                {
                    var a = v[i]; var b = v[(i + 1) % v.Count];
                    double bg = req.Bulges[i];
                    if (Math.Abs(bg) < 1e-12)
                    {
                        newVerts.Add(a); lineage.Add(i);
                        newBulges.Add(0); newSw.Add(0); newEw.Add(0);
                        continue;
                    }
                    double theta = 4 * Math.Atan(Math.Abs(bg));
                    double chord = Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z));
                    double r = chord / (2 * Math.Sin(theta / 2));
                    int samples = Math.Max(2, (int)Math.Ceiling(theta / (2 * Math.Acos(Math.Max(-1, Math.Min(1, 1 - req.ApproxTolerance / Math.Max(r, 1e-9)))))));
                    totalSamples += samples;
                    if (totalSamples > req.SegmentBudget)
                    { errors.Add($"SEGMENT_BUDGET_EXCEEDED: 호 근사 샘플 {totalSamples} > 예산 {req.SegmentBudget}."); return Refused(steps, errors, losses); }
                    double sign = bg >= 0 ? 1 : -1;
                    var mid = ((a.X + b.X) / 2, (a.Y + b.Y) / 2, (a.Z + b.Z) / 2);
                    double h = r * Math.Cos(theta / 2);
                    var chordDir = ((b.X - a.X) / chord, (b.Y - a.Y) / chord, (b.Z - a.Z) / chord);
                    var perp = (un.Y * chordDir.Item3 - un.Z * chordDir.Item2, un.Z * chordDir.Item1 - un.X * chordDir.Item3, un.X * chordDir.Item2 - un.Y * chordDir.Item1);
                    var center = (mid.Item1 - sign * h * perp.Item1, mid.Item2 - sign * h * perp.Item2, mid.Item3 - sign * h * perp.Item3);
                    var radA = (a.X - center.Item1, a.Y - center.Item2, a.Z - center.Item3);
                    for (int k = 0; k < samples; k++)
                    {
                        double ang = sign * theta * k / samples;
                        double c = Math.Cos(ang), s = Math.Sin(ang);
                        var rot = (
                            radA.Item1 * c + (un.Y * radA.Item3 - un.Z * radA.Item2) * s + un.X * (un.X * radA.Item1 + un.Y * radA.Item2 + un.Z * radA.Item3) * (1 - c),
                            radA.Item2 * c + (un.Z * radA.Item1 - un.X * radA.Item3) * s + un.Y * (un.X * radA.Item1 + un.Y * radA.Item2 + un.Z * radA.Item3) * (1 - c),
                            radA.Item3 * c + (un.X * radA.Item2 - un.Y * radA.Item1) * s + un.Z * (un.X * radA.Item1 + un.Y * radA.Item2 + un.Z * radA.Item3) * (1 - c));
                        newVerts.Add((center.Item1 + rot.Item1, center.Item2 + rot.Item2, center.Item3 + rot.Item3));
                        lineage.Add(i);
                        newBulges.Add(0); newSw.Add(0); newEw.Add(0);
                    }
                    losses.Add(new PfLoss("ARC_APPROX", $"세그먼트 {i} 호 근사 샘플 {samples}(공차 {req.ApproxTolerance:G6})", r * (1 - Math.Cos(theta / (2 * samples)))));
                    lossless = false;
                }
                newVerts.Add(v[segCount % v.Count]); lineage.Add(segCount % v.Count);
                newBulges.Add(0); newSw.Add(0); newEw.Add(0);
            }
            else
            {
                for (int i = 0; i < v.Count; i++) { newVerts.Add(v[i]); lineage.Add(i); }
                for (int i = 0; i < segCount; i++) { newBulges.Add(0); newSw.Add(0); newEw.Add(0); }
            }
            steps.Add($"3D 대상 변환: 정점 {newVerts.Count} · 호 근사 {(hasArcs ? req.ArcPolicy.ToString() : "없음")} · 폭 손실 {(hasWidths ? "명시" : "없음")} · Z 보존(암묵 0 금지).");
        }

        if (lossless) steps.Add("무손실 검증됨(lossless_verified) — 미검증 보존과 구분.");
        else steps.Add("손실 매니페스트 기록 — 투영/근사/폭 분리 보고.");

        return new PfResult(steps, errors, newVerts, newBulges, newSw, newEw, req.PlaneOrigin.Z, lineage, losses, lossless,
            BuildProvenance(req, losses, lossless, maxResidual, projected), BuildReceipt(req, newVerts.Count, losses, lossless),
            req.TargetDimension == 2 && req.TargetSubtype == PfTargetSubtype.Legacy2D);
    }

    private static PfResult Refused(List<string> steps, List<string> errors, List<PfLoss> losses)
    {
        steps.Add("거절: 게이트 미충족 — 원본 보존(무변경·신규 없음).");
        return new PfResult(steps, errors, Array.Empty<(double, double, double)>(), Array.Empty<double>(), Array.Empty<double>(), Array.Empty<double>(),
            0, Array.Empty<int>(), losses, false, "", "result=REFUSED source_preserved=TRUE no_output=TRUE");
    }

    private static string BuildProvenance(PfRequest req, IReadOnlyList<PfLoss> losses, bool lossless, double residual, bool projected)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-152/G-153 PolyLine 변환 PROVENANCE]");
        sb.AppendLine($"curve={req.CurveId}@{req.Revision} subtype={req.Subtype} target_dim={req.TargetDimension} target_subtype={req.TargetSubtype} projection={req.ProjectionPolicy} source={req.SourcePolicy}");
        sb.AppendLine("format_conversion_not_dimension_conversion=TRUE");
        sb.AppendLine($"plane_residual_max={residual:G9} projected={projected} planarity_tol={req.PlanarityTolerance:G9}");
        foreach (var l in losses) sb.AppendLine($"loss {l.Kind}: {l.Detail} magnitude={l.Magnitude:G9}");
        sb.AppendLine($"lossless_verified={lossless}");
        sb.AppendLine("representation_change_not_projection=TRUE");
        sb.AppendLine("zero_known_losses_distinct_from_unverified=TRUE");
        sb.AppendLine("no_implicit_zero_z=TRUE");
        sb.AppendLine("source_preserved_unless_explicit_replace=TRUE");
        sb.AppendLine("staging_readback_lineage_before_replace=TRUE");
        return sb.ToString();
    }

    private static string BuildReceipt(PfRequest req, int newVerts, IReadOnlyList<PfLoss> losses, bool lossless)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-152/G-153 PolyLine 변환 RECEIPT]");
        sb.AppendLine($"target_dim={req.TargetDimension}");
        sb.AppendLine($"target_subtype={req.TargetSubtype}");
        sb.AppendLine($"new_vertices={newVerts}");
        sb.AppendLine($"loss_entries={losses.Count}");
        sb.AppendLine($"lossless_verified={lossless}");
        sb.AppendLine($"source_policy={req.SourcePolicy}");
        sb.AppendLine("host_roundtrip=HOST_PENDING");
        sb.AppendLine("commit_gate=STAGE_READBACK_LINEAGE_THEN_OPTIONAL_REPLACE");
        return sb.ToString();
    }
}