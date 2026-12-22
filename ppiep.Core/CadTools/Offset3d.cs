using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum Off3dMode { SIGNED_DISTANCE, THROUGH_POINT }
public enum Off3dSign { LEFT, RIGHT }
public enum Off3dLoss { NON_PLANAR_REQUIRES_FRAME, MODE_UNSET, MODE_AMBIGUOUS, INCOMPLETE_INPUT, DEGENERATE_SEGMENT, MITER_LIMIT_EXCEEDED, SELF_INTERSECTION_SUSPECT, SIGN_POLICY_UNSET, THROUGH_POINT_ON_CURVE }

public sealed record Off3dPoint(double X, double Y, double Z);
public sealed record Off3dLossEntry(Off3dLoss Kind, string Detail, int SegmentIndex);

public sealed record Off3dRequest(
    IReadOnlyList<Off3dPoint> Vertices, bool Closed,
    Off3dMode Mode, double SignedDistance, Off3dSign Sign, Off3dPoint ThroughPoint,
    Off3dPoint FrameNormal, double PlanarityTolerance, double MiterLimitDeg);

public sealed record Off3dResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<Off3dPoint> Offset,
    IReadOnlyList<int> SegmentSourceIndex, double PlanarityResidual, double AppliedDistance,
    bool Planar, bool FrameRequired, bool OriginalUnchanged,
    string FrameTrace, IReadOnlyList<Off3dLossEntry> Loss,
    string Manifest, string Provenance, string Receipt);

public static class Offset3dEngine
{
    public static Off3dResult Run(Off3dRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var loss = new List<Off3dLossEntry>();
        var verts = req.Vertices ?? new List<Off3dPoint>();
        var empty = Array.Empty<Off3dPoint>();

        if (verts.Count < 2) errors.Add("INCOMPLETE_INPUT: 정점 2개 미만 — 오프셋 정의 불가.");

        double residual = 0;
        var normal = new Off3dPoint(0, 0, 0);
        bool planar = false;
        if (verts.Count >= 3)
        {
            normal = PlaneNormal(verts);
            if (Norm(normal) > 1e-12)
            {
                normal = Scale(normal, 1.0 / Norm(normal));
                residual = verts.Max(v => Math.Abs(Dot(Sub(v, verts[0]), normal)));
                planar = residual <= req.PlanarityTolerance;
            }
        }
        else planar = true;

        bool frameRequired = !planar && Norm(req.FrameNormal) <= 1e-12;
        if (!frameRequired && !planar)
        {
            normal = Scale(req.FrameNormal, 1.0 / Norm(req.FrameNormal));
            steps.Add($"비평면 명시 프레임 채택: {Fmt(normal)} (자동 법선 폐기).");
        }
        if (frameRequired)
        {
            loss.Add(new Off3dLossEntry(Off3dLoss.NON_PLANAR_REQUIRES_FRAME,
                $"평면성 잔차 {residual:F6} > 공차 {req.PlanarityTolerance:F6} · 명시 프레임 없음 — 거리만으로 오프셋 정의 불충분", -1));
            errors.Add("NON_PLANAR_REQUIRES_FRAME: 비평면 3D는 명시 frame 없이 오프셋 정의 불가(추정 금지).");
        }

        if (req.Mode != Off3dMode.SIGNED_DISTANCE && req.Mode != Off3dMode.THROUGH_POINT)
            errors.Add($"MODE_UNKNOWN: 알 수 없는 모드 '{req.Mode}' — SIGNED_DISTANCE/THROUGH_POINT 중 선택.");
        double distance = req.SignedDistance;
        if (req.Mode == Off3dMode.SIGNED_DISTANCE)
        {
            if (Math.Abs(req.SignedDistance) <= 1e-12 && req.ThroughPoint == null)
                errors.Add("MODE_UNSET: signed distance 0/미지정 — 유효 거리 필요.");
        }
        else
        {
            if (req.ThroughPoint == null) errors.Add("MODE_UNSET: through point 미지정.");
            else
            {
                var a = verts[0]; var b = verts[1];
                var d = Sub(b, a); var segLen = Norm(d);
                if (segLen <= 1e-12) errors.Add("INCOMPLETE_INPUT: 첫 세그먼트 길이 0 — through point 거리 산출 불가.");
                else
                {
                    var t = Scale(d, 1.0 / segLen);
                    var cross = Cross(Sub(req.ThroughPoint, a), t);
                    distance = Dot(cross, normal);
                    if (Math.Abs(distance) <= 1e-12)
                    {
                        errors.Add("THROUGH_POINT_ON_CURVE: through point가 원곡선 위 — 오프셋 방향 불명.");
                    }
                }
            }
        }

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(입력·평면성·프레임·모드 확인).");
            return new Off3dResult(steps, errors, empty, new List<int>(), residual, 0, planar, frameRequired, true,
                FrameTrace(planar, residual, req, normal, false), loss, "", "result=REFUSED no_change=TRUE", "");
        }

        double signed = req.Mode == Off3dMode.SIGNED_DISTANCE
            ? (req.Sign == Off3dSign.LEFT ? Math.Abs(distance) : -Math.Abs(distance))
            : distance;

        var offset = new List<Off3dPoint>();
        var segSource = new List<int>();
        int n = verts.Count;

        for (int i = 0; i < n; i++)
        {
            var prev = i > 0 ? verts[i - 1] : (req.Closed ? verts[n - 1] : null);
            var cur = verts[i];
            var next = i < n - 1 ? verts[i + 1] : (req.Closed ? verts[0] : null);

            Off3dPoint nPrev = new(0, 0, 0), nNext = new(0, 0, 0);
            double lenPrev = 0, lenNext = 0;
            if (prev != null) { var d = Sub(cur, prev); lenPrev = Norm(d); if (lenPrev > 1e-12) nPrev = Scale(Cross(normal, d), 1.0 / lenPrev); }
            if (next != null) { var d = Sub(next, cur); lenNext = Norm(d); if (lenNext > 1e-12) nNext = Scale(Cross(normal, d), 1.0 / lenNext); }

            Off3dPoint dir;
            double scale = 1.0;
            if (lenPrev > 1e-12 && lenNext > 1e-12)
            {
                var avg = Scale(Add(nPrev, nNext), 1.0);
                double an = Norm(avg);
                if (an <= 1e-12)
                {
                    dir = nNext;
                    loss.Add(new Off3dLossEntry(Off3dLoss.MITER_LIMIT_EXCEEDED, $"정점 {i}에서 입사/출사 법선이 반대 — miter 불가(마지막 법선 사용)", i));
                }
                else
                {
                    avg = Scale(avg, 1.0 / an);
                    double cosHalf = Dot(avg, nNext);
                    if (Math.Abs(cosHalf) < 1e-9)
                    {
                        dir = nNext;
                        loss.Add(new Off3dLossEntry(Off3dLoss.MITER_LIMIT_EXCEEDED, $"정점 {i} miter cos≈0 — 한계 초과", i));
                    }
                    else
                    {
                        double half = Math.Acos(Math.Max(-1, Math.Min(1, cosHalf))) * 180.0 / Math.PI;
                        if (half > req.MiterLimitDeg / 2.0)
                        {
                            loss.Add(new Off3dLossEntry(Off3dLoss.MITER_LIMIT_EXCEEDED,
                                $"정점 {i} 절반각 {half:F3}도 > 한계 {req.MiterLimitDeg / 2.0:F3}도 — miter 축소 없이 기록(진단)", i));
                        }
                        dir = avg;
                        scale = 1.0 / cosHalf;
                    }
                }
            }
            else if (lenPrev > 1e-12) dir = nPrev;
            else if (lenNext > 1e-12) dir = nNext;
            else
            {
                loss.Add(new Off3dLossEntry(Off3dLoss.DEGENERATE_SEGMENT, $"정점 {i} 인접 세그먼트 길이 0 — 법선 불명(원점 유지)", i));
                offset.Add(cur);
                segSource.Add(i);
                continue;
            }

            offset.Add(Add(cur, Scale(dir, signed * scale)));
            segSource.Add(i);
        }

        int m = offset.Count;
        int pairs = req.Closed ? m : m - 1;
        for (int i = 0; i < pairs; i++)
        {
            for (int j = i + 2; j < pairs; j++)
            {
                if (req.Closed && i == 0 && j == pairs - 1) continue;
                if (SegmentsIntersect2D(offset[i], offset[(i + 1) % m], offset[j], offset[(j + 1) % m]))
                {
                    if (!loss.Any(l => l.Kind == Off3dLoss.SELF_INTERSECTION_SUSPECT))
                        loss.Add(new Off3dLossEntry(Off3dLoss.SELF_INTERSECTION_SUSPECT,
                            $"오프셋 세그먼트 {i}×{j} 교차 의심 — 진단만(자동 트림/보정 없음)", i));
                }
            }
        }

        foreach (var src in segSource.Distinct())
        {
            int idx = segSource.IndexOf(src);
            if (idx < 0 || idx + 1 >= offset.Count) continue;
            var srcNext = req.Closed ? src + 1 : src + 1;
            if (srcNext >= verts.Count) { if (!req.Closed) continue; srcNext = 0; }
            var dOff = Sub(offset[idx + 1], offset[idx]);
            var dSrc = Sub(verts[srcNext], verts[src]);
            if (Norm(dOff) > 1e-12 && Norm(dSrc) > 1e-12 && Dot(dOff, dSrc) < 0)
                loss.Add(new Off3dLossEntry(Off3dLoss.SELF_INTERSECTION_SUSPECT,
                    $"세그먼트 {src} 방향 반전(fold) — 오프셋 과대/자기교차 위험(자동 트림·보정 없음)", src));
        }

        if (req.Closed && offset.Count >= 3)
        {
            double areaOrig = SignedArea(verts, normal);
            double areaOff = SignedArea(offset, normal);
            if (areaOrig * areaOff < 0)
                loss.Add(new Off3dLossEntry(Off3dLoss.SELF_INTERSECTION_SUSPECT,
                    $"면적 부호 반전(원 {areaOrig:F3} → 오프셋 {areaOff:F3}) — 오프셋 과대/뒤집힘 의심(자동 트림 없음)", -1));
        }

        steps.Add($"OFFSET3D(PLAN;CREATE) · 정점 {n} · {(req.Closed ? "closed" : "open")} · 모드 {req.Mode} · 거리 {signed:F3}.");
        steps.Add($"평면성: residual {residual:F6} ≤ 공차 {req.PlanarityTolerance:F6} → {(planar ? "평면(자동 프레임)" : "명시 프레임")} · 프레임 {Fmt(normal)}.");
        steps.Add($"오프셋 형상 {m}점 생성 계획 · 진단 {loss.Count}건(급각 miter·자기교차·퇴화 세그먼트).");
        steps.Add("원본 유지 · 파생 형상만 생성 · n×t 방향 계약 준수 · 자기교차는 진단만(자동 보정 금지).");

        var prov = new StringBuilder();
        prov.AppendLine("[G-035 OFFSET3D PROVENANCE]");
        prov.AppendLine("plane_frame_contract_normal_x_tangent=TRUE");
        prov.AppendLine("non_planar_requires_explicit_frame=TRUE");
        prov.AppendLine("through_point_and_signed_offset_separate=TRUE");
        prov.AppendLine("miter_limit_and_self_intersection_diagnostic_only=TRUE");
        prov.AppendLine("original_curve_preserved=TRUE");
        prov.AppendLine("reuse=TECH-OFFSETFILLET-001(본문 부재 → SPEC/DETAIL)");

        var manifest = "[OFFSET3D MANIFEST]\nvertices=" + n + "\nclosed=" + req.Closed +
            "\nmode=" + req.Mode + "\nsigned_distance=" + signed.ToString("F3", CultureInfo.InvariantCulture) +
            "\nplanar_residual=" + residual.ToString("F6", CultureInfo.InvariantCulture) +
            "\nframe_normal=" + Fmt(normal) + "\noffset_points=" + m + "\nloss=" + loss.Count;

        var receipt = "[G-035 OFFSET3D RECEIPT]\nplanned_derived_curves=1" +
            "\nwrite_scope=DERIVED_GEOMETRY_ONLY\noriginal_unchanged=TRUE\nself_intersection_autotrim=FALSE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new Off3dResult(steps, errors, offset, segSource, residual, signed, planar, frameRequired, true,
            FrameTrace(planar, residual, req, normal, true), loss, manifest, prov.ToString(), receipt);
    }

    private static string FrameTrace(bool planar, double residual, Off3dRequest req, Off3dPoint normal, bool computed)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[OFFSET3D FRAME TRACE]");
        sb.AppendLine("planar=" + planar + " residual=" + residual.ToString("F6", CultureInfo.InvariantCulture));
        sb.AppendLine("explicit_frame_normal=" + Fmt(req.FrameNormal));
        sb.AppendLine("effective_normal=" + Fmt(normal) + " computed=" + computed);
        return sb.ToString();
    }

    private static Off3dPoint PlaneNormal(IReadOnlyList<Off3dPoint> vs)
    {
        for (int i = 1; i < vs.Count; i++)
        {
            var a = Sub(vs[i], vs[0]);
            if (Norm(a) <= 1e-12) continue;
            for (int j = i + 1; j < vs.Count; j++)
            {
                var b = Sub(vs[j], vs[0]);
                if (Norm(b) <= 1e-12) continue;
                var c = Cross(a, b);
                if (Norm(c) > 1e-12) return c;
            }
        }
        return new Off3dPoint(0, 0, 0);
    }

    private static double SignedArea(IReadOnlyList<Off3dPoint> vs, Off3dPoint normal)
    {
        double s = 0;
        for (int i = 0; i < vs.Count; i++)
        {
            var a = vs[i]; var b = vs[(i + 1) % vs.Count];
            s += a.X * b.Y - b.X * a.Y;
        }
        return normal.Z >= 0 ? s / 2.0 : -s / 2.0;
    }

    private static bool SegmentsIntersect2D(Off3dPoint p1, Off3dPoint p2, Off3dPoint p3, Off3dPoint p4)
    {
        double d1 = CrossZ(p3, p4, p1), d2 = CrossZ(p3, p4, p2), d3 = CrossZ(p1, p2, p3), d4 = CrossZ(p1, p2, p4);
        bool Has(double a, double b) => (a > 1e-12 && b < -1e-12) || (a < -1e-12 && b > 1e-12);
        return Has(d1, d2) && Has(d3, d4);
    }

    private static double CrossZ(Off3dPoint a, Off3dPoint b, Off3dPoint c) =>
        (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);

    private static Off3dPoint Sub(Off3dPoint a, Off3dPoint b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    private static Off3dPoint Add(Off3dPoint a, Off3dPoint b) => new(a.X + b.X, a.Y + b.Y, a.Z + b.Z);
    private static Off3dPoint Scale(Off3dPoint a, double k) => new(a.X * k, a.Y * k, a.Z * k);
    private static double Dot(Off3dPoint a, Off3dPoint b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    private static Off3dPoint Cross(Off3dPoint a, Off3dPoint b) =>
        new(a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);
    private static double Norm(Off3dPoint a) => Math.Sqrt(Dot(a, a));
    private static string Fmt(Off3dPoint a) =>
        "(" + a.X.ToString("F3", CultureInfo.InvariantCulture) + "," + a.Y.ToString("F3", CultureInfo.InvariantCulture) + "," + a.Z.ToString("F3", CultureInfo.InvariantCulture) + ")";
}