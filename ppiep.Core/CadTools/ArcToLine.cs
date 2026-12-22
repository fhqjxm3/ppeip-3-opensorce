using System;
using System.Collections.Generic;
using System.Text;

namespace ppiep.Core;


public enum AlMode { Chord, Segments }
public enum AlSourcePolicy { Keep, Replace }

public sealed record AlRequest(
    string ArcId,
    string Revision,
    string ScopeRevision,
    (double X, double Y, double Z) Center,
    double Radius,
    double StartAngle,
    double Sweep,
    (double X, double Y, double Z) PlaneNormal,
    AlMode Mode,
    double ErrorBudget,
    int MaxSegments,
    AlSourcePolicy SourcePolicy);

public sealed record AlResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<(double X, double Y, double Z)> Vertices,
    int SegmentCount,
    double ActualMaxSagitta,
    bool ErrorBoundVerified,
    string ApproximationReport,
    string GeometryLineage,
    string Provenance,
    string Receipt);

public static class ArcToLineEngine
{
    public static AlResult Run(AlRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.ScopeRevision)) errors.Add("STALE: 범위 revision 동결 필수.");
        if (req.Revision != req.ScopeRevision) errors.Add("STALE: 원호 revision 불일치.");
        if (req.Radius <= 0 || double.IsNaN(req.Radius) || double.IsInfinity(req.Radius))
            errors.Add("RADIUS_INVALID: 반경 양수 유한 명시.");
        if (req.ErrorBudget <= 0 || double.IsNaN(req.ErrorBudget) || double.IsInfinity(req.ErrorBudget))
            errors.Add("EPSILON_INVALID: 오차 예산 양수 유한 명시(기본값 없음).");
        if (req.MaxSegments < 1) errors.Add("SEGMENT_LIMIT_INVALID: 최대 세그먼트 1 이상 명시.");
        if (Math.Abs(req.Sweep) < 1e-12) errors.Add("ZERO_SWEEP: 스윕 0 — 변환 불필요(원본 보존).");
        var n = req.PlaneNormal;
        double nn = Math.Sqrt(n.X * n.X + n.Y * n.Y + n.Z * n.Z);
        if (nn < 1e-12 || double.IsNaN(nn) || double.IsInfinity(nn)) errors.Add("PLANE_INVALID: 평면 법선 유한 비영 필수.");
        if (errors.Count > 0) return Refused(steps, errors);

        double R = req.Radius, theta = req.Sweep, absTheta = Math.Abs(theta), eps = req.ErrorBudget;
        var un = (X: n.X / nn, Y: n.Y / nn, Z: n.Z / nn);
        var refv = Math.Abs(un.Z) < 0.9 ? (X: 0.0, Y: 0.0, Z: 1.0) : (X: 1.0, Y: 0.0, Z: 0.0);
        double rd = refv.X * un.X + refv.Y * un.Y + refv.Z * un.Z;
        var bu = (X: refv.X - rd * un.X, Y: refv.Y - rd * un.Y, Z: refv.Z - rd * un.Z);
        double bl = Len(bu); bu = (bu.X / bl, bu.Y / bl, bu.Z / bl);
        var bv = Cross(un, bu);
        double ca = Math.Cos(req.StartAngle), sa = Math.Sin(req.StartAngle);
        var rad0 = (X: R * (ca * bu.X + sa * bv.X), Y: R * (ca * bu.Y + sa * bv.Y), Z: R * (ca * bu.Z + sa * bv.Z));

        var verts = new List<(double X, double Y, double Z)>();
        int segCount;
        double actualSagitta;
        bool verified;

        if (req.Mode == AlMode.Chord)
        {
            if (absTheta >= Math.PI - 1e-12)
            { errors.Add($"LARGE_SWEEP_CHORD_RISK: |θ|={absTheta:G9}≥π — 단일 현 퇴화/축약 위험(분리 거절·SEGMENTS 명시 필요)."); return Refused(steps, errors); }
            actualSagitta = R * (1 - Math.Cos(absTheta / 2));
            if (actualSagitta > eps + 1e-12)
            { errors.Add($"CHORD_ERROR_EXCEEDED: 실제 sagitta {actualSagitta:G9} > 예산 {eps:G9} — 암묵 분할 금지(SEGMENTS 모드 명시)."); return Refused(steps, errors); }
            segCount = 1;
            verified = true;
            verts.Add(Add(req.Center, rad0));
            verts.Add(Add(req.Center, Rotate(un, rad0, theta)));
            steps.Add($"CHORD 단일 현: 실제 sagitta {actualSagitta:G9} ≤ 예산 {eps:G9} 검증됨.");
        }
        else
        {
            if (eps >= R)
            { errors.Add($"EPSILON_INVALID: ε={eps:G9}≥R={R:G9} — acos 공식 무효(각도 제한만으로는 오차 미검증·채택 금지)."); return Refused(steps, errors); }
            double stepMax = 2 * Math.Acos(1 - eps / R);
            int nErr = (int)Math.Ceiling(absTheta / stepMax);
            int nAngle = (int)Math.Ceiling(absTheta / Math.PI);
            segCount = Math.Max(1, Math.Max(nErr, nAngle));
            if (segCount > req.MaxSegments)
            { errors.Add($"SEGMENT_LIMIT_CONFLICT: 필요 세그먼트 {segCount} > 한도 {req.MaxSegments} — 공차 임의 완화 금지(한도/예산 재선택)."); return Refused(steps, errors); }
            double step = theta / segCount;
            actualSagitta = R * (1 - Math.Cos(Math.Abs(step) / 2));
            verified = actualSagitta <= eps + 1e-12;
            if (!verified)
            { errors.Add($"ERROR_BOUND_UNVERIFIED: 실제 sagitta {actualSagitta:G9} > 예산 {eps:G9} — 수치 불안정(거절)."); return Refused(steps, errors); }
            for (int k = 0; k <= segCount; k++)
                verts.Add(Add(req.Center, Rotate(un, rad0, step * k)));
            verts[segCount] = Add(req.Center, Rotate(un, rad0, theta));
            steps.Add($"SEGMENTS 근사: n={segCount}(오차식 {nErr}·각도제한 {nAngle}) · 스텝 {step:G9} · 실제 sagitta {actualSagitta:G9} ≤ {eps:G9}.");
        }

        steps.Add("끝점 정확 보존·방향(스윕 부호) 보존·평면 법선 회전.");
        var report = $"[ApproximationReport] mode={req.Mode} R={R:G9} sweep={theta:G9} segments={segCount} epsilon={eps:G9} actual_max_sagitta={actualSagitta:G9} error_bound_verified={verified}";
        var lineage = $"[GeometryLineage] source_arc={req.ArcId}@{req.Revision} → segments[0..{segCount - 1}] · endpoints_exact=TRUE · direction_preserved=TRUE · plane_preserved=TRUE";
        var prov = BuildProvenance(req, segCount, actualSagitta, verified);
        var receipt = BuildReceipt(req, segCount, verified);
        return new AlResult(steps, errors, verts, segCount, actualSagitta, verified, report, lineage, prov, receipt);
    }

    private static (double X, double Y, double Z) Cross((double X, double Y, double Z) a, (double X, double Y, double Z) b)
        => (a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    private static double Len((double X, double Y, double Z) a) => Math.Sqrt(a.X * a.X + a.Y * a.Y + a.Z * a.Z);
    private static (double X, double Y, double Z) Add((double X, double Y, double Z) a, (double X, double Y, double Z) b)
        => (a.X + b.X, a.Y + b.Y, a.Z + b.Z);

    private static (double X, double Y, double Z) Rotate((double X, double Y, double Z) un, (double X, double Y, double Z) v, double ang)
    {
        double c = Math.Cos(ang), s = Math.Sin(ang);
        double dot = un.X * v.X + un.Y * v.Y + un.Z * v.Z;
        return (
            v.X * c + (un.Y * v.Z - un.Z * v.Y) * s + un.X * dot * (1 - c),
            v.Y * c + (un.Z * v.X - un.X * v.Z) * s + un.Y * dot * (1 - c),
            v.Z * c + (un.X * v.Y - un.Y * v.X) * s + un.Z * dot * (1 - c));
    }

    private static AlResult Refused(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족 — 원본 보존(근사 출력 없음).");
        return new AlResult(steps, errors, Array.Empty<(double, double, double)>(), 0, 0, false, "", "", "",
            "result=REFUSED source_preserved=TRUE no_output=TRUE error_bound_relaxed=FALSE");
    }

    private static string BuildProvenance(AlRequest req, int segs, double sagitta, bool verified)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-161 ConvertArcToLine PROVENANCE]");
        sb.AppendLine($"arc={req.ArcId}@{req.Revision} mode={req.Mode} source={req.SourcePolicy}");
        sb.AppendLine($"segments={segs} actual_max_sagitta={sagitta:G9} error_bound_verified={verified}");
        sb.AppendLine("title_body_mismatch_preserved=TRUE");
        sb.AppendLine("endpoints_exact_direction_plane_preserved=TRUE");
        sb.AppendLine("tolerance_never_relaxed_on_limit_conflict=TRUE");
        sb.AppendLine("large_sweep_single_chord_risk_separated=TRUE");
        sb.AppendLine("source_retention_or_explicit_replacement=TRUE");
        return sb.ToString();
    }

    private static string BuildReceipt(AlRequest req, int segs, bool verified)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-161 ConvertArcToLine RECEIPT]");
        sb.AppendLine($"mode={req.Mode}");
        sb.AppendLine($"new_segments={segs}");
        sb.AppendLine($"error_bound_verified={verified}");
        sb.AppendLine($"source_policy={req.SourcePolicy}");
        sb.AppendLine("host_roundtrip=HOST_PENDING");
        sb.AppendLine("commit_gate=NEW_SEGMENTS_READBACK_THEN_OPTIONAL_REPLACE");
        return sb.ToString();
    }
}