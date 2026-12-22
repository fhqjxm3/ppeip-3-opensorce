using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum StlMode { EDIT }
public sealed record StlPoint(double X, double Y);
public sealed record StlLine(string LineId, StlPoint A, StlPoint B);

public sealed record StlLoss(string Target, string Kind, string Detail);
public sealed record StlExtension(string LineId, string AxisStatus, double ComponentStart, double ComponentEnd,
    StlPoint NewA, StlPoint NewB, bool AExtended, bool BExtended, string Detail);

public sealed record StlRequest(
    StlMode Mode, string BoundaryId, bool BoundaryValid, IReadOnlyList<StlPoint> OuterBoundary,
    IReadOnlyList<IReadOnlyList<StlPoint>> Holes,
    StlPoint P, bool PointExplicit, double Nx, double Ny, bool DirectionExplicit,
    StlLine ExistingLine, bool LineExplicit, double AxisTolerance, double Epsilon,
    bool EditConsented);

public sealed record StlResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<StlLoss> Losses,
    StlExtension? Plan, string Status, bool ExtendOnlyEnforced, bool ShrinkForbidden,
    bool BoundaryAndHoleSeparateStates, bool InternalComponentPreserved, bool SourceUnchanged,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class StationLineExtendEngine
{
    public static StlResult Run(StlRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var losses = new List<StlLoss>();
        var outer = req.OuterBoundary ?? new List<StlPoint>();
        var holes = req.Holes ?? new List<IReadOnlyList<StlPoint>>();

        if (!req.BoundaryValid || outer.Count < 3)
        {
            errors.Add("INVALID_BOUNDARY: 유효 폐합 경계 미확인 — 무변경.");
            return Refused(steps, errors, losses);
        }
        double nLen = Math.Sqrt(req.Nx * req.Nx + req.Ny * req.Ny);
        if (!req.DirectionExplicit || nLen <= 1e-12)
        {
            errors.Add("NO_DIRECTION: 측점 방향 N 미검증 — 연장 방향 확정 불가.");
            return Refused(steps, errors, losses);
        }
        if (!req.PointExplicit) { errors.Add("UNSUPPORTED: 측점 P 미명시."); return Refused(steps, errors, losses); }
        if (!req.LineExplicit) { errors.Add("UNSUPPORTED: 기존 측점선 미명시."); return Refused(steps, errors, losses); }
        if (!req.EditConsented) { errors.Add("EDIT_CONSENT_REQUIRED: 측점선 연장은 명시 동의 필요."); return Refused(steps, errors, losses); }

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        double nx = req.Nx / nLen, ny = req.Ny / nLen;

        foreach (var h in holes)
            if (h != null && h.Count >= 3 && PointInPolygon(req.P, h))
            {
                losses.Add(new StlLoss("HOLE", "HOLE_NO_CHANGE", "P가 hole 내부 — 경계 밖과 동일하게 무변경"));
                return NoChange(steps, losses, "HOLE_NO_CHANGE");
            }

        if (!PointInPolygon(req.P, outer))
        {
            losses.Add(new StlLoss("BOUNDARY", "OUTSIDE_NO_CHANGE", "P가 유효 경계 밖 — 무변경"));
            return NoChange(steps, losses, "OUTSIDE_NO_CHANGE");
        }

        var ts = new List<double>();
        for (int i = 0; i < outer.Count; i++)
        {
            var a = outer[i];
            var b = outer[(i + 1) % outer.Count];
            double ex = b.X - a.X, ey = b.Y - a.Y;
            double denom = nx * ey - ny * ex;
            if (Math.Abs(denom) <= eps) continue;
            double rx = a.X - req.P.X, ry = a.Y - req.P.Y;
            double t = (rx * ey - ry * ex) / denom;
            double u = (rx * ny - ry * nx) / denom;
            if (u < -eps || u > 1 + eps) continue;
            ts.Add(Math.Round(t, 9));
        }
        if (ts.Count == 0)
        {
            errors.Add("INVALID_BOUNDARY: 방향 직선이 경계와 교차하지 않음 — 내부 연결구간 산출 불가.");
            return Refused(steps, errors, losses);
        }
        ts = ts.Distinct().OrderBy(x => x).ToList();

        if (ts.Any(t => Math.Abs(t) <= eps))
        {
            losses.Add(new StlLoss("BOUNDARY", "BOUNDARY_POINT", "P가 경계 위 — 경계점 상태로 무변경"));
            return NoChange(steps, losses, "BOUNDARY_POINT");
        }

        var components = new List<(double Lo, double Hi)>();
        for (int i = 0; i + 1 < ts.Count; i += 2)
        {
            double lo = ts[i], hi = ts[i + 1];
            if (hi - lo <= eps) continue;
            double mid = (lo + hi) / 2.0;
            var midPt = new StlPoint(req.P.X + mid * nx, req.P.Y + mid * ny);
            if (PointInPolygon(midPt, outer)) components.Add((lo, hi));
        }
        var containing = components.Where(c => c.Lo < -eps && c.Hi > eps).ToList();
        if (containing.Count == 0)
        {
            errors.Add("INVALID_BOUNDARY: P를 포함하는 내부 연결구간 없음.");
            return Refused(steps, errors, losses);
        }
        if (containing.Count > 1)
        {
            errors.Add("AMBIGUOUS_COMPONENT: P를 포함하는 내부 연결구간이 복수 — 임의 선택 금지.");
            return Refused(steps, errors, losses);
        }
        var comp = containing[0];

        var line = req.ExistingLine;
        double ldx = line.B.X - line.A.X, ldy = line.B.Y - line.A.Y;
        double lLen = Math.Sqrt(ldx * ldx + ldy * ldy);
        if (lLen <= eps)
        {
            errors.Add("UNSUPPORTED: 기존 측점선 길이 0.");
            return Refused(steps, errors, losses);
        }
        double cross = Math.Abs((ldx / lLen) * ny - (ldy / lLen) * nx);
        if (cross > req.AxisTolerance)
        {
            losses.Add(new StlLoss(line.LineId ?? "", "AXIS_MISMATCH",
                "기존 선과 측점 방향이 같은 축이 아님 — 비교 불가(무변경)"));
            return NoChange(steps, losses, "AXIS_MISMATCH");
        }
        double distP = Math.Abs((req.P.X - line.A.X) * (ldy / lLen) - (req.P.Y - line.A.Y) * (ldx / lLen));
        double tA = (line.A.X - req.P.X) * nx + (line.A.Y - req.P.Y) * ny;
        double tB = (line.B.X - req.P.X) * nx + (line.B.Y - req.P.Y) * ny;
        if (distP > req.AxisTolerance || Math.Min(tA, tB) > eps || Math.Max(tA, tB) < -eps)
        {
            losses.Add(new StlLoss(line.LineId ?? "", "LINE_NOT_COVERING_P",
                "기존 선이 P를 포함하지 않음 — 비교 불가(무변경)"));
            return NoChange(steps, losses, "LINE_NOT_COVERING_P");
        }

        double loA = Math.Min(tA, tB), hiA = Math.Max(tA, tB);
        if (loA < comp.Lo - eps || hiA > comp.Hi + eps)
        {
            losses.Add(new StlLoss(line.LineId ?? "", "SHRINK_FORBIDDEN",
                $"기존 선 [{loA:G6},{hiA:G6}]이 내부 연결구간 [{comp.Lo:G6},{comp.Hi:G6}]보다 길다 — 축소 금지"));
        }

        bool aOutside = loA <= comp.Lo + eps;
        bool bOutside = hiA >= comp.Hi - eps;
        bool aExtend = !aOutside && loA > comp.Lo + eps;
        bool bExtend = !bOutside && hiA < comp.Hi - eps;

        if (!aExtend && !bExtend)
        {
            losses.Add(new StlLoss(line.LineId ?? "", "NO_EXTENSION",
                "양 끝이 이미 내부 연결구간 양끝에 도달 — 연장 없음"));
            return NoChange(steps, losses, "NO_EXTENSION");
        }

        if (loA < comp.Lo - eps)
            losses.Add(new StlLoss(line.LineId ?? "", "OUTSIDE_END_DIAGNOSIS",
                "기존 한쪽 끝이 내부 연결구간 밖 — 축소 금지, 진단만 기록"));

        var newA = aExtend ? new StlPoint(req.P.X + comp.Lo * nx, req.P.Y + comp.Lo * ny) : line.A;
        var newB = bExtend ? new StlPoint(req.P.X + comp.Hi * nx, req.P.Y + comp.Hi * ny) : line.B;

        steps.Add($"측점선연장({req.Mode}) · 경계 '{req.BoundaryId}' · P({req.P.X:G6},{req.P.Y:G6}) · N({nx:G4},{ny:G4}) · 성분 [{comp.Lo:G6},{comp.Hi:G6}].");
        steps.Add("**P와 방향 N을 검증**하고 유효 영역과 직선의 교차 성분을 정렬해 **P가 속한 유일 내부 연결 구간**을 선택.");
        steps.Add("**기존 선의 두 끝과 비교**해 **연장만** 수행 — 축소가 필요한 경우 금지하고 진단만 남김.");
        steps.Add("**홀·경계점·경계 밖은 별도 상태로 무변경** · 기존 선이 P를 포함하고 같은 축일 때만 비교.");
        steps.Add($"계획: A {line.A.X:G6},{line.A.Y:G6}→{newA.X:G6},{newA.Y:G6} · B {line.B.X:G6},{line.B.Y:G6}→{newB.X:G6},{newB.Y:G6} (연장 A={aExtend} B={bExtend}).");

        string commitState = "NOT_APPLIED(extension plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-070 측점선연장 PROVENANCE]");
        prov.AppendLine("extend_only_enforced=TRUE");
        prov.AppendLine("shrink_forbidden=TRUE");
        prov.AppendLine("boundary_and_hole_separate_states=TRUE");
        prov.AppendLine("internal_component_preserved=TRUE");
        prov.AppendLine("compare_requires_same_axis_and_p_containment=TRUE");
        prov.AppendLine("outside_or_hole_no_change=TRUE");
        prov.AppendLine("outside_end_diagnosis_recorded_without_shrink=TRUE");
        prov.AppendLine("source_line_modified=FALSE");
        prov.AppendLine("host_direction_and_multi_crossing_policy=UNKNOWN");
        prov.AppendLine("write_scope=SELECTED_STATION_LINE_EXTENSION_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-GEO-003|TECH-GEO-004|AL10-T04|AL10-T05");

        var manifest = "[STATIONLINEEXTEND MANIFEST]\nmode=" + req.Mode +
            "\nboundary=" + req.BoundaryId + "\nouter_pts=" + outer.Count + "\nholes=" + holes.Count +
            "\nP=(" + req.P.X.ToString("G9", CultureInfo.InvariantCulture) + "," + req.P.Y.ToString("G9", CultureInfo.InvariantCulture) + ")" +
            "\nN=(" + nx.ToString("G9", CultureInfo.InvariantCulture) + "," + ny.ToString("G9", CultureInfo.InvariantCulture) + ")" +
            "\ncomponent=[" + comp.Lo.ToString("G9", CultureInfo.InvariantCulture) + "," + comp.Hi.ToString("G9", CultureInfo.InvariantCulture) + "]" +
            "\nexisting=" + (line.LineId ?? "") + "[" + loA.ToString("G9", CultureInfo.InvariantCulture) + "," + hiA.ToString("G9", CultureInfo.InvariantCulture) + "]" +
            "\nplan_A=" + newA.X.ToString("G9", CultureInfo.InvariantCulture) + "," + newA.Y.ToString("G9", CultureInfo.InvariantCulture) +
            "\nplan_B=" + newB.X.ToString("G9", CultureInfo.InvariantCulture) + "," + newB.Y.ToString("G9", CultureInfo.InvariantCulture) +
            "\nlosses=" + string.Join(";", losses.Select(l => l.Target + ":" + l.Kind)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-070 측점선연장 RECEIPT]\na_extended=" + aExtend + "\nb_extended=" + bExtend +
            "\nsource_line_modified=FALSE" +
            "\nwrite_scope=SELECTED_STATION_LINE_EXTENSION_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_RESTORE_PREVIOUS_ENDPOINTS_BY_RECEIPT";

        var plan = new StlExtension(line.LineId ?? "", "SAME_AXIS", comp.Lo, comp.Hi, newA, newB,
            aExtend, bExtend, $"연장 전용 · 축소 금지 · 성분 [{comp.Lo:G6},{comp.Hi:G6}]");

        return new StlResult(steps, errors, losses, plan, "PLANNED", true, true, true, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static StlResult NoChange(List<string> steps, List<StlLoss> losses, string status)
    {
        steps.Add($"무변경: {status}");
        return new StlResult(steps, new List<string>(), losses, null, status, true, true, true, true, true,
            "NO_CHANGE(" + status + ")", "", "result=NO_CHANGE", "");
    }

    private static StlResult Refused(List<string> steps, List<string> errors, List<StlLoss> losses) =>
        new(steps, errors, losses, null, "REFUSED", true, true, true, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");

    private static bool PointInPolygon(StlPoint p, IReadOnlyList<StlPoint> poly)
    {
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var pi = poly[i]; var pj = poly[j];
            if (((pi.Y > p.Y) != (pj.Y > p.Y)) &&
                (p.X < (pj.X - pi.X) * (p.Y - pi.Y) / (pj.Y - pi.Y) + pi.X))
                inside = !inside;
        }
        return inside;
    }
}