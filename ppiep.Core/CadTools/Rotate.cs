using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum RoMode { Relative, Align }
public enum RoAngleUnit { Degrees, Radians }
public enum RoAxisMode { PlaneNormal, Axis3D }
public enum RoTextPolicy { Follow, KeepWorld, Readable }

public sealed record RoEntity(
    string EntityId,
    string Revision,
    string Kind,
    IReadOnlyList<(double X, double Y, double Z)> Points,
    double TextAngleDeg,
    bool IsText,
    bool Locked,
    bool Dependent);

public sealed record RoRequest(
    IReadOnlyList<RoEntity> Entities,
    string ScopeRevision,
    (double X, double Y, double Z) Pivot,
    RoMode Mode,
    RoAngleUnit Unit,
    double Angle,
    (double X, double Y, double Z) RefP1,
    (double X, double Y, double Z) RefP2,
    double SourceDirectionDeg,
    bool SourceDirectionDeclared,
    RoAxisMode AxisMode,
    (double X, double Y, double Z) PlaneNormal,
    (double X, double Y, double Z) Axis3D,
    RoTextPolicy TextPolicy,
    double Tolerance);

public sealed record RoTransformed(
    string EntityId,
    IReadOnlyList<(double X, double Y, double Z)> Points,
    double TextAngleDeg,
    string TextPolicyResult);

public sealed record RoResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<RoTransformed> Transformed,
    double RotationDeg,
    string Provenance,
    string Receipt);

public static class RotateEngine
{
    private static (double X, double Y, double Z) Sub((double X, double Y, double Z) a, (double X, double Y, double Z) b)
        => (a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    private static (double X, double Y, double Z) Add((double X, double Y, double Z) a, (double X, double Y, double Z) b)
        => (a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    private static (double X, double Y, double Z) Scale((double X, double Y, double Z) a, double s)
        => (a.X * s, a.Y * s, a.Z * s);
    private static double Dot((double X, double Y, double Z) a, (double X, double Y, double Z) b)
        => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    private static (double X, double Y, double Z) Cross((double X, double Y, double Z) a, (double X, double Y, double Z) b)
        => (a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    private static double Norm((double X, double Y, double Z) a) => Math.Sqrt(Dot(a, a));
    private static bool Finite((double X, double Y, double Z) a)
        => !double.IsNaN(a.X) && !double.IsNaN(a.Y) && !double.IsNaN(a.Z)
        && !double.IsInfinity(a.X) && !double.IsInfinity(a.Y) && !double.IsInfinity(a.Z);

    private static (double X, double Y, double Z) RotateVec((double X, double Y, double Z) v, (double X, double Y, double Z) k, double theta)
    {
        double c = Math.Cos(theta), s = Math.Sin(theta);
        var term1 = Scale(v, c);
        var term2 = Scale(Cross(k, v), s);
        var term3 = Scale(k, Dot(k, v) * (1 - c));
        return Add(Add(term1, term2), term3);
    }

    private static double NormalizeDeg(double d)
    {
        d %= 360.0;
        if (d > 180.0) d -= 360.0;
        if (d <= -180.0) d += 360.0;
        return d;
    }

    public static RoResult Run(RoRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        double tol = req.Tolerance > 0 ? req.Tolerance : 1e-9;

        if (req.Entities == null || req.Entities.Count == 0) errors.Add("SELECTION_REQUIRED: 대상 엔티티 1건 이상 명시.");
        if (string.IsNullOrWhiteSpace(req.ScopeRevision)) errors.Add("STALE: 범위 revision 동결 필수.");
        if (!Finite(req.Pivot)) errors.Add("PIVOT_INVALID: 회전 중심 유한 좌표 필수.");

        (double X, double Y, double Z) axis = (0, 0, 1);
        if (req.AxisMode == RoAxisMode.PlaneNormal)
        {
            var n = req.PlaneNormal;
            if (!Finite(n) || Norm(n) < 1e-12) errors.Add("AXIS_INVALID: 평면 법선 영/비유한(평면 미확정).");
            else axis = Scale(n, 1.0 / Norm(n));
        }
        else
        {
            var a3 = req.Axis3D;
            if (!Finite(a3) || Norm(a3) < 1e-12) errors.Add("AXIS_INVALID: 3D 축 영/비유한(정규화 불가).");
            else axis = Scale(a3, 1.0 / Norm(a3));
        }

        double rotDeg = 0;
        if (req.Mode == RoMode.Relative)
        {
            if (double.IsNaN(req.Angle) || double.IsInfinity(req.Angle)) errors.Add("ANGLE_INVALID: 유한 각도 필수.");
            else rotDeg = req.Unit == RoAngleUnit.Degrees ? req.Angle : req.Angle * 180.0 / Math.PI;
        }
        else
        {
            if (!req.SourceDirectionDeclared) errors.Add("UNSET_MODE: ALIGN은 기준 방향(source) 명시 필수(자동 채택 금지).");
            var d = Sub(req.RefP2, req.RefP1);
            var proj = Sub(d, Scale(axis, Dot(d, axis)));
            if (!Finite(proj) || Norm(proj) < 1e-12) errors.Add("ZERO_VECTOR: 두 점 차벡터의 평면 투영이 영(방향각 산출 불가).");
            else
            {
                var seed = Math.Abs(axis.X) < 0.9 ? (1.0, 0.0, 0.0) : (0.0, 1.0, 0.0);
                var u0 = Sub(seed, Scale(axis, Dot(seed, axis)));
                var u = Scale(u0, 1.0 / Norm(u0));
                var v = Cross(axis, u);
                double targetDeg = Math.Atan2(Dot(proj, v), Dot(proj, u)) * 180.0 / Math.PI;
                rotDeg = NormalizeDeg(targetDeg - req.SourceDirectionDeg);
            }
        }

        if (req.Entities != null)
        {
            foreach (var e in req.Entities)
            {
                if (e.Revision != req.ScopeRevision) errors.Add($"STALE: 엔티티 {e.EntityId} revision 불일치.");
                if (e.Locked) errors.Add($"LOCKED_TARGET: 엔티티 {e.EntityId} 잠금(변환 거절).");
                if (e.Dependent) errors.Add($"DEPENDENCY_UNRESOLVED: 엔티티 {e.EntityId} 의존 참조 미해소.");
                if (e.Kind != "LINE" && e.Kind != "POLYLINE" && e.Kind != "TEXT" && e.Kind != "BLOCK" && e.Kind != "ARC" && e.Kind != "CIRCLE")
                    errors.Add($"UNSUPPORTED_ENTITY: 엔티티 {e.EntityId} 종류 '{e.Kind}' 미지원(호스트 변환 capability 미검증).");
                if (e.Points == null || e.Points.Count == 0) errors.Add($"GEOMETRY_MISSING: 엔티티 {e.EntityId} 좌표 결손(0 대체 금지).");
                else if (e.Points.Any(p => !Finite(p))) errors.Add($"GEOMETRY_INVALID: 엔티티 {e.EntityId} 비유한 좌표.");
            }
        }
        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 대상 불변(무변경).");
            return new RoResult(steps, errors, Array.Empty<RoTransformed>(), 0, "", "result=REFUSED targets_immutable=TRUE");
        }

        double theta = rotDeg * Math.PI / 180.0;
        var transformed = new List<RoTransformed>();
        foreach (var e in req.Entities!)
        {
            var pts = e.Points!.Select(p => Add(req.Pivot, RotateVec(Sub(p, req.Pivot), axis, theta))).ToList();
            for (int i = 0; i < e.Points.Count; i++)
                for (int j = i + 1; j < e.Points.Count; j++)
                {
                    double before = Norm(Sub(e.Points[i], e.Points[j]));
                    double after = Norm(Sub(pts[i], pts[j]));
                    if (Math.Abs(before - after) > tol)
                        errors.Add($"RIGIDITY_VIOLATION: 엔티티 {e.EntityId} 거리 비보존({before}→{after}).");
                }
            double newText = e.TextAngleDeg;
            string policyResult = "NOT_TEXT";
            if (e.IsText)
            {
                switch (req.TextPolicy)
                {
                    case RoTextPolicy.Follow:
                        newText = NormalizeDeg(e.TextAngleDeg + rotDeg);
                        policyResult = "FOLLOW_ROTATED";
                        break;
                    case RoTextPolicy.KeepWorld:
                        newText = e.TextAngleDeg;
                        policyResult = "KEEP_WORLD_UNCHANGED";
                        break;
                    case RoTextPolicy.Readable:
                        newText = NormalizeDeg(e.TextAngleDeg + rotDeg);
                        if (newText > 90.0) newText -= 180.0;
                        if (newText <= -90.0) newText += 180.0;
                        policyResult = "READABLE_NORMALIZED_90";
                        break;
                }
            }
            transformed.Add(new RoTransformed(e.EntityId, pts, newText, policyResult));
        }
        if (errors.Count > 0)
        {
            steps.Add("거절: 강체 검증 실패 — 대상 불변(무변경).");
            return new RoResult(steps, errors, Array.Empty<RoTransformed>(), rotDeg, "", "result=REFUSED targets_immutable=TRUE");
        }

        steps.Add($"모드 {req.Mode} · 단위 {req.Unit} · 축 {req.AxisMode} · 회전각 {rotDeg:G17}° · 대상 {req.Entities.Count}건.");
        steps.Add("p′=c+R(p−c) Rodrigues·강체 거리 보존 검증 통과·비대상 불변·텍스트 정책 독립·단일 Undo(트랜잭션).");

        return new RoResult(steps, errors, transformed, rotDeg,
            BuildProvenance(req, transformed, rotDeg), BuildReceipt(req, transformed, rotDeg));
    }

    private static string BuildProvenance(RoRequest req, IReadOnlyList<RoTransformed> tr, double rotDeg)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-142 객체회전 PROVENANCE]");
        sb.AppendLine($"mode={req.Mode} unit={req.Unit} axis_mode={req.AxisMode} text_policy={req.TextPolicy} rotation_deg={rotDeg:G17}");
        sb.AppendLine($"pivot=({req.Pivot.X},{req.Pivot.Y},{req.Pivot.Z}) scope_revision={req.ScopeRevision}");
        if (req.Mode == RoMode.Align)
            sb.AppendLine($"align=target_direction−source_direction(source_declared={req.SourceDirectionDeclared})");
        foreach (var t in tr)
            sb.AppendLine($"entity {t.EntityId}: points={t.Points.Count} text={t.TextAngleDeg:G17} policy={t.TextPolicyResult}");
        sb.AppendLine("rigid_distances_preserved=TRUE");
        sb.AppendLine("nonselected_geometry_unchanged=TRUE");
        sb.AppendLine("text_direction_independent_of_position=TRUE");
        sb.AppendLine("annotation_readability_not_implicit_rotation=TRUE");
        sb.AppendLine("readable_threshold=HOST_PENDING (−90,90] 정규화 기록)");
        sb.AppendLine("single_undo=TX_ABORT_ON_FAILURE");
        return sb.ToString();
    }

    private static string BuildReceipt(RoRequest req, IReadOnlyList<RoTransformed> tr, double rotDeg)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-142 객체회전 RECEIPT]");
        sb.AppendLine($"mode={req.Mode}");
        sb.AppendLine($"targets={req.Entities.Count}");
        sb.AppendLine($"transformed={tr.Count}");
        sb.AppendLine($"rotation_deg={rotDeg:G17}");
        sb.AppendLine($"text_policy={req.TextPolicy}");
        sb.AppendLine("rigid_distances_preserved=TRUE");
        sb.AppendLine("nonselected_unchanged=TRUE");
        sb.AppendLine("commit_gate=SINGLE_TX_TRANSFORM_READBACK");
        return sb.ToString();
    }
}