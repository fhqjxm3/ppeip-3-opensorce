using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record F3dPoint(double X, double Y, double Z);
public sealed record F3dAdjacentDemand(int CornerIndex, double TrimLength);

public enum F3dIssue
{
    INVALID_CORNER, ZERO_LENGTH_SEGMENT, COLLINEAR_CORNER, REVERSED_RAYS,
    RADIUS_NOT_POSITIVE, ARC_EXCEEDS_SEGMENT, ADJACENT_TRIM_COLLISION,
    TANGENT_PLANE_MISMATCH, APPROXIMATION_COARSE
}

public sealed record F3dIssueEntry(F3dIssue Kind, string Detail);

public sealed record F3dRequest(
    IReadOnlyList<F3dPoint> Vertices, int CornerIndex, double Radius, int ArcSegments,
    F3dPoint TangentPlaneNormal, double PlaneAngleToleranceDeg, double ChordTolerance,
    IReadOnlyList<F3dAdjacentDemand> OtherDemands, string ExpectedRevision, string ActualRevision);

public sealed record F3dResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<F3dIssueEntry> Issues,
    F3dPoint TangentPoint1, F3dPoint TangentPoint2, F3dPoint Center,
    double ThetaDeg, double TangentDistance, double ArcSweepDeg, double MaxChordError, double TangencyResidual,
    IReadOnlyList<F3dPoint> ArcPoints, bool RadiusReduced, bool OriginalUnchanged,
    string Manifest, string Provenance, string Receipt);

public static class PolyFillet3dEngine
{
    private static readonly F3dPoint EmptyPoint = new(0, 0, 0);

    public static F3dResult Run(F3dRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var issues = new List<F3dIssueEntry>();
        var arc = new List<F3dPoint>();
        var verts = req.Vertices ?? new List<F3dPoint>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_GEOMETRY: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (req.CornerIndex <= 0 || req.CornerIndex >= verts.Count - 1)
            errors.Add($"INVALID_CORNER: 코너 index {req.CornerIndex} — 인접 세그먼트 2개를 가진 내부 정점만 가능.");
        if (req.Radius <= 0) errors.Add("RADIUS_NOT_POSITIVE: 반경은 양수여야 함(자동 축소·임의 보정 금지).");
        if (req.ArcSegments < 2) errors.Add("UNSUPPORTED: 호 근사 세그먼트 2 미만 — 형상 표현 불가.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(revision·코너·반경 확인).");
            return Refused(steps, errors, issues);
        }

        var prev = verts[req.CornerIndex - 1];
        var corner = verts[req.CornerIndex];
        var next = verts[req.CornerIndex + 1];

        var r1 = Sub(prev, corner);
        var r2 = Sub(next, corner);
        double l1 = Norm(r1), l2 = Norm(r2);
        if (l1 <= 1e-12 || l2 <= 1e-12)
        {
            issues.Add(new F3dIssueEntry(F3dIssue.ZERO_LENGTH_SEGMENT, $"코너 {req.CornerIndex} 인접 세그먼트 길이 0 (l1={l1:F6}, l2={l2:F6})"));
            return Refused(steps, new List<string> { "ZERO_LENGTH_SEGMENT: 인접 세그먼트 길이 0 — ray 방향 정의 불가." }, issues);
        }

        var d1 = Scale(r1, 1.0 / l1);
        var d2 = Scale(r2, 1.0 / l2);
        double cosTheta = Math.Max(-1.0, Math.Min(1.0, Dot(d1, d2)));
        double theta = Math.Acos(cosTheta);
        double thetaDeg = theta * 180.0 / Math.PI;

        if (Math.Abs(thetaDeg - 180.0) <= req.PlaneAngleToleranceDeg)
        {
            issues.Add(new F3dIssueEntry(F3dIssue.COLLINEAR_CORNER, $"끼인각 {thetaDeg:F3}도 ≈ 180도 — 일직선 코너(필렛 대상 아님)"));
            return Refused(steps, new List<string> { "COLLINEAR_CORNER: 일직선 코너 — 필렛 기하 없음(원본 유지)." }, issues);
        }
        if (thetaDeg <= req.PlaneAngleToleranceDeg)
        {
            issues.Add(new F3dIssueEntry(F3dIssue.REVERSED_RAYS, $"끼인각 {thetaDeg:F3}도 ≈ 0도 — 두 ray가 같은 방향(되돌아오는 구간)"));
            return Refused(steps, new List<string> { "REVERSED_RAYS: 두 ray 동일 방향 — 접선·중심 정의 불가." }, issues);
        }

        var localN = Cross(d1, d2);
        double localNLen = Norm(localN);
        if (localNLen <= 1e-12)
        {
            issues.Add(new F3dIssueEntry(F3dIssue.COLLINEAR_CORNER, "두 ray가 평행 — 국소 평면 불명"));
            return Refused(steps, new List<string> { "COLLINEAR_CORNER: ray 평행 — 호 평면 불명." }, issues);
        }
        localN = Scale(localN, 1.0 / localNLen);
        if (Norm(req.TangentPlaneNormal) > 1e-12)
        {
            var expN = Scale(req.TangentPlaneNormal, 1.0 / Norm(req.TangentPlaneNormal));
            double angle = Math.Acos(Math.Max(-1.0, Math.Min(1.0, Math.Abs(Dot(expN, localN))))) * 180.0 / Math.PI;
            if (angle > req.PlaneAngleToleranceDeg)
                issues.Add(new F3dIssueEntry(F3dIssue.TANGENT_PLANE_MISMATCH,
                    $"명시 tangent plane과 ray 평면 법선 각차 {angle:F3}도 > 공차 {req.PlaneAngleToleranceDeg:F3}도 — 불일치 기록(자동 채택 없음)"));
        }

        double t = req.Radius / Math.Tan(theta / 2.0);
        bool exceeds = t > l1 + 1e-9 || t > l2 + 1e-9;
        if (exceeds)
        {
            issues.Add(new F3dIssueEntry(F3dIssue.ARC_EXCEEDS_SEGMENT,
                $"접점거리 {t:F3} > 세그먼트 길이(l1={l1:F3}, l2={l2:F3}) — 반경 축소 없이 거절"));
            return Refused(steps, new List<string>
            {
                $"ARC_EXCEEDS_SEGMENT: 접점거리 {t:F3}가 인접 세그먼트를 초과 — 임의 반경 축소 금지."
            }, issues);
        }

        var tan1 = Add(corner, Scale(d1, t));
        var tan2 = Add(corner, Scale(d2, t));
        var bis = Normalize(Add(d1, d2));
        var center = Add(corner, Scale(bis, req.Radius / Math.Sin(theta / 2.0)));

        var demands = req.OtherDemands ?? new List<F3dAdjacentDemand>();
        foreach (var dmd in demands.Where(x => x.CornerIndex == req.CornerIndex - 1 || x.CornerIndex == req.CornerIndex + 1))
        {
            bool sharedWithPrev = dmd.CornerIndex == req.CornerIndex - 1;
            double segLen = sharedWithPrev
                ? Dist(verts[req.CornerIndex - 1], corner)
                : Dist(corner, verts[req.CornerIndex + 1]);
            if (t + dmd.TrimLength > segLen + 1e-9)
                issues.Add(new F3dIssueEntry(F3dIssue.ADJACENT_TRIM_COLLISION,
                    $"코너 {dmd.CornerIndex} 절단 {dmd.TrimLength:F3} + 이번 {t:F3} > 공유 세그먼트 {segLen:F3} — 인접 필렛 독립 충돌(자동 조정 없음)"));
        }

        double sweep = Math.PI - theta;
        double maxChord = 0;
        var rad1 = Sub(tan1, center);
        var rad2 = Sub(tan2, center);
        var rotAxis = Cross(rad1, rad2);
        rotAxis = Norm(rotAxis) > 1e-12 ? Scale(rotAxis, 1.0 / Norm(rotAxis)) : localN;
        for (int i = 0; i <= req.ArcSegments; i++)
        {
            double a = (double)i / req.ArcSegments;
            double ang = sweep * a;
            var rot = RotateAround(rad1, rotAxis, ang);
            arc.Add(Add(center, rot));
            if (i > 0)
            {
                var p0 = arc[i - 1]; var p1 = arc[i];
                double chord = Dist(p0, p1);
                double half = sweep / (2.0 * req.ArcSegments);
                double err = req.Radius * (1.0 - Math.Cos(half));
                if (err > maxChord) maxChord = err;
                if (chord <= 1e-12) issues.Add(new F3dIssueEntry(F3dIssue.APPROXIMATION_COARSE, "호 근사 세그먼트 길이 0 — 근사 계수 확인"));
            }
        }

        double res1 = Math.Abs(Dot(Sub(tan1, center), d1));
        double res2 = Math.Abs(Dot(Sub(tan2, center), d2));
        double tangency = Math.Max(res1, res2);
        if (tangency > 1e-6)
            issues.Add(new F3dIssueEntry(F3dIssue.APPROXIMATION_COARSE, $"접선 잔차 {tangency:F9} — 수치 확인 필요"));
        if (maxChord > req.ChordTolerance)
            issues.Add(new F3dIssueEntry(F3dIssue.APPROXIMATION_COARSE,
                $"최대 chord 오차 {maxChord:F9} > 공차 {req.ChordTolerance:F9} — 호 근사 세그먼트 증가 필요(자동 변경 없음)"));

        steps.Add($"3dPolyFillet(PLAN;APPLY) · 코너 {req.CornerIndex} · 반경 {req.Radius:F3} · 끼인각 {thetaDeg:F3}도(바깥 ray 기준) · 접점거리 r*cot(θ/2)={t:F3}.");
        steps.Add($"국소 평면 법선 {Fmt(localN)} · tangent point1 {Fmt(tan1)} · point2 {Fmt(tan2)} · 중심 {Fmt(center)}.");
        steps.Add($"호 sweep {sweep * 180.0 / Math.PI:F3}도 · 근사 {req.ArcSegments}분할 · 최대 chord 오차 {maxChord:G6} · 접선 잔차 {tangency:G6}.");
        steps.Add($"절단 예산: l1={l1:F3}, l2={l2:F3} ≥ t={t:F3} · 인접 충돌 진단 {issues.Count(i => i.Kind == F3dIssue.ADJACENT_TRIM_COLLISION)}건 · 반경 자동 축소 없음.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-036 3dPolyFillet PROVENANCE]");
        prov.AppendLine("theta_measured_between_outward_rays=TRUE");
        prov.AppendLine("tangent_distance_r_cot_half_theta=TRUE");
        prov.AppendLine("collinear_reversed_zero_length_separate=TRUE");
        prov.AppendLine("adjacent_trim_sum_checked_against_shared_segment=TRUE");
        prov.AppendLine("no_radius_autoreduce=TRUE");
        prov.AppendLine("reuse=TECH-OFFSETFILLET-001(본문 부재 → SPEC/DETAIL)");

        var manifest = "[3DPOLYFILLET MANIFEST]\ncorner=" + req.CornerIndex + "\nradius=" + req.Radius.ToString("F3", CultureInfo.InvariantCulture) +
            "\ntheta_deg=" + thetaDeg.ToString("F3", CultureInfo.InvariantCulture) +
            "\ntangent_distance=" + t.ToString("F3", CultureInfo.InvariantCulture) +
            "\narc_sweep_deg=" + (sweep * 180.0 / Math.PI).ToString("F3", CultureInfo.InvariantCulture) +
            "\narc_segments=" + req.ArcSegments + "\nmax_chord_error=" + maxChord.ToString("G6", CultureInfo.InvariantCulture) +
            "\nissues=" + issues.Count;

        var receipt = "[G-036 3dPolyFillet RECEIPT]\nplanned_corners=1" +
            "\nwrite_scope=SELECTED_CORNER_FILLET_ONLY\nradius_autoreduce=FALSE\noriginal_vertices_unchanged=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_APPLY";

        return new F3dResult(steps, errors, issues, tan1, tan2, center, thetaDeg, t,
            sweep * 180.0 / Math.PI, maxChord, tangency, arc, false, true, manifest, prov.ToString(), receipt);
    }

    private static F3dResult Refused(List<string> steps, List<string> errors, List<F3dIssueEntry> issues) =>
        new(steps, errors, issues, EmptyPoint, EmptyPoint, EmptyPoint, 0, 0, 0, 0, 0,
            new List<F3dPoint>(), false, true, "", "result=REFUSED no_change=TRUE", "");

    private static F3dPoint RotateAround(F3dPoint v, F3dPoint axis, double ang)
    {
        double c = Math.Cos(ang), s = Math.Sin(ang);
        var term1 = Scale(v, c);
        var term2 = Scale(Cross(axis, v), s);
        var term3 = Scale(axis, Dot(axis, v) * (1 - c));
        return Add(Add(term1, term2), term3);
    }

    private static F3dPoint Normalize(F3dPoint a)
    {
        double n = Norm(a);
        return n <= 1e-12 ? new F3dPoint(0, 0, 0) : Scale(a, 1.0 / n);
    }

    private static F3dPoint Sub(F3dPoint a, F3dPoint b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    private static F3dPoint Add(F3dPoint a, F3dPoint b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    private static F3dPoint Scale(F3dPoint a, double k) => new(a.X * k, a.Y * k, a.Z * k);
    private static double Dot(F3dPoint a, F3dPoint b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    private static F3dPoint Cross(F3dPoint a, F3dPoint b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    private static double Norm(F3dPoint a) => Math.Sqrt(Dot(a, a));
    private static double Dist(F3dPoint a, F3dPoint b) => Norm(Sub(a, b));
    private static string Fmt(F3dPoint a) =>
        "(" + a.X.ToString("F3", CultureInfo.InvariantCulture) + "," + a.Y.ToString("F3", CultureInfo.InvariantCulture) + "," + a.Z.ToString("F3", CultureInfo.InvariantCulture) + ")";
}