using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum R3dMode { CREATE }

public sealed record R3dPoint(double X, double Y);
public sealed record R3dSample(double S, double? PlanZ);
public sealed record R3dSample3d(double S, double? PlanZ, double X, double Y, bool IsBreakpoint, string Status);

public sealed record R3dLoss(string Target, string Kind, string Detail);

public sealed record R3dRequest(
    string ExpectedRouteRevision, string RouteRevision,
    string ExpectedPlanRevision, string PlanRevision,
    string RouteId, IReadOnlyList<R3dPoint> XyPolyline, IReadOnlyList<R3dSample> Samples,
    IReadOnlyList<double> Breakpoints, bool BreakpointsExplicit,
    string Datum, string PlanDatum, bool DatumExplicit,
    bool SamplingPolicyExplicit, bool ApproxDeclared, bool IfcRequested,
    R3dMode Mode, bool CreateConsented);

public sealed record R3dResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<R3dSample3d> Samples3d,
    IReadOnlyList<R3dLoss> Losses, double HorizontalLength, double ThreeDLengthApprox, int ChordSegments,
    bool MissingPlanZNotSubstituted, bool DistanceIsHorizontal, bool ChordSumIsApproximate3d,
    bool SampledPolylineDistinctFromTrueVertical, bool IfcUnresolved,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class Route3dGenerateEngine
{
    public static R3dResult Run(R3dRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var out3d = new List<R3dSample3d>();
        var losses = new List<R3dLoss>();
        var pts = req.XyPolyline ?? new List<R3dPoint>();
        var samples = (req.Samples ?? new List<R3dSample>()).OrderBy(s => s.S).ToList();

        if (string.IsNullOrWhiteSpace(req.ExpectedRouteRevision) || req.RouteRevision != req.ExpectedRouteRevision)
            errors.Add($"STALE_REVISION: 수평 노선 revision '{req.RouteRevision}' ≠ '{req.ExpectedRouteRevision}'.");
        if (string.IsNullOrWhiteSpace(req.ExpectedPlanRevision) || req.PlanRevision != req.ExpectedPlanRevision)
            errors.Add($"STALE_REVISION: 계획고 revision '{req.PlanRevision}' ≠ '{req.ExpectedPlanRevision}'.");
        if (string.IsNullOrWhiteSpace(req.RouteId)) errors.Add("UNSUPPORTED: 노선 ID 미지정.");
        if (pts.Count < 2) errors.Add("UNSUPPORTED: XY 노선 정점 2개 미만.");
        if (samples.Count < 2) errors.Add("UNSUPPORTED: 거리별 계획고 샘플 2건 미만.");
        if (!req.DatumExplicit || string.IsNullOrWhiteSpace(req.Datum) || string.IsNullOrWhiteSpace(req.PlanDatum))
            errors.Add("UNSUPPORTED: datum 미명시.");
        else if (!string.Equals(req.Datum, req.PlanDatum, StringComparison.Ordinal))
            errors.Add($"DATUM_MISMATCH: 노선 datum '{req.Datum}' ≠ 계획고 datum '{req.PlanDatum}' — 변환 없이 결합 금지.");
        if (!req.SamplingPolicyExplicit) errors.Add("UNSUPPORTED: 샘플링 정책 미명시 — 기본 샘플링 채택 금지.");
        if (!req.ApproxDeclared)
            errors.Add("APPROXIMATION_UNKNOWN: sampled polyline이 실제 수직선형의 근사임을 명시하지 않음 — 근사/오차 manifest 불가.");
        if (!req.BreakpointsExplicit) errors.Add("UNSUPPORTED: breakpoint 목록 미명시 — 필수 정점 누락 위험.");
        if (!req.CreateConsented) errors.Add("CREATE_CONSENT_REQUIRED: 3D 노선 생성은 명시 동의 필요.");

        if (errors.Count > 0) return Refused(steps, errors, losses);

        double horizontal = 0;
        for (int i = 0; i < pts.Count - 1; i++)
            horizontal += Math.Sqrt(Math.Pow(pts[i + 1].X - pts[i].X, 2) + Math.Pow(pts[i + 1].Y - pts[i].Y, 2));

        R3dPoint At(double s)
        {
            double acc = 0;
            for (int i = 0; i < pts.Count - 1; i++)
            {
                double segLen = Math.Sqrt(Math.Pow(pts[i + 1].X - pts[i].X, 2) + Math.Pow(pts[i + 1].Y - pts[i].Y, 2));
                if (s <= acc + segLen + 1e-9)
                {
                    double t = segLen <= 0 ? 0 : (s - acc) / segLen;
                    t = Math.Max(0.0, Math.Min(1.0, t));
                    return new R3dPoint(pts[i].X + t * (pts[i + 1].X - pts[i].X),
                        pts[i].Y + t * (pts[i + 1].Y - pts[i].Y));
                }
                acc += segLen;
            }
            return new R3dPoint(pts[pts.Count - 1].X, pts[pts.Count - 1].Y);
        }

        var bps = (req.Breakpoints ?? new List<double>()).ToList();
        int missing = 0;

        foreach (var s in samples)
        {
            bool isBp = bps.Any(b => Math.Abs(b - s.S) <= 1e-9);
            if (s.S < -1e-9 || s.S > horizontal + 1e-9)
            {
                losses.Add(new R3dLoss("s=" + s.S.ToString("G9", CultureInfo.InvariantCulture), "OUT_OF_RANGE",
                    "수평거리 범위 밖 — 외삽 금지"));
                continue;
            }
            var p = At(Math.Max(0, s.S));
            if (!s.PlanZ.HasValue)
            {
                missing++;
                losses.Add(new R3dLoss("s=" + s.S.ToString("G9", CultureInfo.InvariantCulture), "MISSING_PLAN_Z",
                    "계획고 결측 — 지반고/관저고로 대체 금지(해당 표고 미확정)"));
                out3d.Add(new R3dSample3d(Math.Round(s.S, 9), null, Math.Round(p.X, 9), Math.Round(p.Y, 9), isBp, "MISSING_PLAN_Z"));
                continue;
            }
            out3d.Add(new R3dSample3d(Math.Round(s.S, 9), s.PlanZ, Math.Round(p.X, 9), Math.Round(p.Y, 9), isBp, "OK"));
        }

        var missingBps = bps.Where(b => !samples.Any(s => Math.Abs(s.S - b) <= 1e-9)).ToList();

        double chord = 0;
        int chords = 0;
        for (int i = 0; i < out3d.Count - 1; i++)
        {
            if (out3d[i].PlanZ.HasValue && out3d[i + 1].PlanZ.HasValue)
            {
                double dh = Math.Sqrt(Math.Pow(out3d[i + 1].X - out3d[i].X, 2) + Math.Pow(out3d[i + 1].Y - out3d[i].Y, 2));
                double dz = out3d[i + 1].PlanZ!.Value - out3d[i].PlanZ!.Value;
                chord += Math.Sqrt(dh * dh + dz * dz);
                chords++;
            }
        }

        bool ifcUnresolved = req.IfcRequested;
        if (ifcUnresolved)
            losses.Add(new R3dLoss("IFC", "IFC_EXPORT_UNRESOLVED",
                "IFC 수직 세그먼트 역추정 금지 — 별도 확장 미확정으로 계획에서 제외"));

        steps.Add($"3D노선생성({req.Mode}) · 노선 '{req.RouteId}' rev {req.RouteRevision} · 계획고 rev {req.PlanRevision} · 샘플 {samples.Count} · datum {req.Datum}.");
        steps.Add("**거리 s는 수평거리**이며 평면거리/3D 길이/측점 표시는 **별개 값**으로 기록한다.");
        steps.Add("**sampled polyline ≠ 실제 수직선형** — 근사이며 오차/근사 manifest로 분리(none substitution).");
        steps.Add("**계획고 결측은 지반고/관저고로 대체하지 않음** — MISSING_PLAN_Z로 표고 미확정 유지.");
        steps.Add($"수평 길이 {horizontal.ToString("G6", CultureInfo.InvariantCulture)} · chord sum(근사 3D) {chord.ToString("G6", CultureInfo.InvariantCulture)} · chord {chords}구간 · breakpoint 누락 {missingBps.Count}.");
        steps.Add("IFC 출력은 별도 확장 미확정(수직 세그먼트 역추정 금지).");

        string commitState = out3d.Count > 0 ? "NOT_APPLIED(create plan only)" : "NOTHING_TO_CREATE";

        var prov = new StringBuilder();
        prov.AppendLine("[G-081 3D노선생성 PROVENANCE]");
        prov.AppendLine("plan_distance_3d_length_and_station_display_are_separate=TRUE");
        prov.AppendLine("sampled_polyline_distinct_from_true_vertical_alignment=TRUE");
        prov.AppendLine("missing_plan_z_not_replaced_by_ground_or_invert=TRUE");
        prov.AppendLine("distance_s_is_horizontal=TRUE");
        prov.AppendLine("chord_sum_is_approximate_3d_length=TRUE");
        prov.AppendLine("ifc_export=UNRESOLVED(no_vertical_segment_reverse_inference)");
        prov.AppendLine("write_scope=NEW_3D_REPRESENTATION_AND_MANIFEST_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-BIM-002|TECH-PROFILE-001|TECH-PROFILE-003|AL10-T09");

        var manifest = "[ROUTE3D MANIFEST]\nmode=" + req.Mode + "\nroute=" + req.RouteId +
            "\nroute_rev=" + req.RouteRevision + "\nplan_rev=" + req.PlanRevision +
            "\ndatum=" + req.Datum + "\nplan_datum=" + req.PlanDatum +
            "\nhorizontal_length=" + horizontal.ToString("G9", CultureInfo.InvariantCulture) +
            "\n3d_length_approx=" + chord.ToString("G9", CultureInfo.InvariantCulture) +
            "\nchord_segments=" + chords +
            "\nsamples=" + out3d.Count + "\nmissing_plan_z=" + missing +
            "\nbreakpoints=" + string.Join(",", bps.Select(b => b.ToString("G6", CultureInfo.InvariantCulture))) +
            "\nmissing_breakpoints=" + string.Join(",", missingBps.Select(b => b.ToString("G6", CultureInfo.InvariantCulture))) +
            "\nlosses=" + string.Join(";", losses.Select(l => l.Target + ":" + l.Kind)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-081 3D노선생성 RECEIPT]\nsamples3d=" + out3d.Count +
            "\nmissing_plan_z=" + missing +
            "\nhorizontal_length=" + horizontal.ToString("G9", CultureInfo.InvariantCulture) +
            "\n3d_length_approx=" + chord.ToString("G9", CultureInfo.InvariantCulture) +
            "\nsource_route_modified=FALSE\ndrawing_geometry_modified=FALSE\nifc_written=FALSE" +
            "\nwrite_scope=NEW_3D_REPRESENTATION_AND_MANIFEST_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_REMOVE_PLANNED_BY_RECEIPT";

        return new R3dResult(steps, errors, out3d, losses, horizontal, chord, chords,
            true, true, true, true, ifcUnresolved, commitState, manifest, prov.ToString(), receipt);
    }

    private static R3dResult Refused(List<string> steps, List<string> errors, List<R3dLoss> losses) =>
        new(steps, errors, new List<R3dSample3d>(), losses, 0, 0, 0, true, true, true, true, false,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}