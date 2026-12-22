using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum TrsClass { CROSS, TOUCH, COPLANAR, DISJOINT }
public enum TrsRetain { KEEP_POSITIVE, KEEP_NEGATIVE }
public enum TrsMode { CLIP, SPLIT }

public sealed record TrsVertex(string VertexId, double X, double Y, double Z);
public sealed record TrsFace(string FaceId, int A, int B, int C);
public sealed record TrsPoint(double X, double Y, double Z);
public sealed record TrsSegment(string SegmentId, TrsPoint A, TrsPoint B, double Length, string FaceId);
public sealed record TrsOutFace(string FaceId, int A, int B, int C, string SourceFace, string Side);
public sealed record TrsClassCount(TrsClass Class, int Count);
public sealed record TrsLoss(string Target, string Kind, string Detail);
public sealed record TrsResidual(string Kind, string Target, string Detail);
public sealed record TrsMap(string SourceFace, string OutputFaces, string Detail);

public sealed record TrsRequest(
    string TargetId, string ExpectedTargetRevision, string ActualTargetRevision,
    string CutterId, string ExpectedCutterRevision, string ActualCutterRevision,
    IReadOnlyList<TrsVertex> Vertices, IReadOnlyList<TrsFace> Faces,
    TrsPoint PlanePoint, TrsPoint PlaneNormal,
    TrsRetain? Retain, TrsMode? Mode, double Tolerance, bool ApplyConsented, double Epsilon);

public sealed record TrsResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, TrsClass Classification,
    int CrossingFaces, int CoplanarFaces, int TouchFaces, int DisjointFaces,
    IReadOnlyList<TrsSegment> Trace, int NewBoundaries, int HolesCreated,
    IReadOnlyList<TrsOutFace> Output, double AreaBefore, double AreaAfter,
    IReadOnlyList<TrsMap> FaceMap, IReadOnlyList<TrsLoss> Losses, IReadOnlyList<TrsResidual> Residuals,
    bool IntersectionSeparateFromRetain, bool NoAutoDelete, bool ClosedSolidSeparated,
    bool SourcePreserved, string CommitState, string Manifest, string Provenance, string Receipt);

public static class SurfaceTrimEngine
{
    public static TrsResult Run(TrsRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var trace = new List<TrsSegment>();
        var output = new List<TrsOutFace>();
        var map = new List<TrsMap>();
        var losses = new List<TrsLoss>();
        var residuals = new List<TrsResidual>();
        var verts = req.Vertices ?? new List<TrsVertex>();
        var faces = req.Faces ?? new List<TrsFace>();

        if (string.IsNullOrWhiteSpace(req.ExpectedTargetRevision) || req.ActualTargetRevision != req.ExpectedTargetRevision)
            errors.Add($"STALE: target revision '{req.ActualTargetRevision}' ≠ '{req.ExpectedTargetRevision}'.");
        if (string.IsNullOrWhiteSpace(req.ExpectedCutterRevision) || req.ActualCutterRevision != req.ExpectedCutterRevision)
            errors.Add($"STALE_CUTTER: cutter revision '{req.ActualCutterRevision}' ≠ '{req.ExpectedCutterRevision}'.");
        if (req.Retain == null) errors.Add("RETAIN_SIDE_UNSPECIFIED: 어느 쪽을 남길지 명시 필요(교차선과 분리).");
        if (req.Mode == null) errors.Add("CLIP_SPLIT_MODE_UNSPECIFIED: clip/split 모드 미명시.");
        if (!(req.Tolerance > 0)) errors.Add("TOLERANCE_UNSPECIFIED: 공차 미명시.");
        if (verts.Count < 3 || faces.Count == 0) errors.Add("UNSUPPORTED: target vertex/face 없음.");

        double nl = Math.Sqrt(req.PlaneNormal.X * req.PlaneNormal.X + req.PlaneNormal.Y * req.PlaneNormal.Y
            + req.PlaneNormal.Z * req.PlaneNormal.Z);
        if (nl <= 1e-12) errors.Add("INVALID_CUTTER: cutter 법선이 0.");
        if (errors.Count > 0) return Refused(errors);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        double nx = req.PlaneNormal.X / nl, ny = req.PlaneNormal.Y / nl, nz = req.PlaneNormal.Z / nl;

        double Dist(TrsVertex v) => (v.X - req.PlanePoint.X) * nx + (v.Y - req.PlanePoint.Y) * ny
                                    + (v.Z - req.PlanePoint.Z) * nz;

        var edgeUse = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var f in faces)
        {
            if (f.A >= verts.Count || f.B >= verts.Count || f.C >= verts.Count)
            {
                errors.Add($"INVALID_GEOMETRY: face '{f.FaceId}' vertex index 범위 초과.");
                continue;
            }
            foreach (var (u, v) in new[] { (f.A, f.B), (f.B, f.C), (f.C, f.A) })
            {
                string k = u < v ? u + "|" + v : v + "|" + u;
                edgeUse[k] = edgeUse.TryGetValue(k, out var n) ? n + 1 : 1;
            }
        }
        if (errors.Count > 0) return Refused(errors);
        bool closedSolid = edgeUse.Count > 0 && edgeUse.All(kv => kv.Value == 2);
        if (closedSolid)
            errors.Add("CLOSED_SOLID_BOOLEAN_SEPARATE: 폐합체는 Boolean 경로 — 열린 surface trim과 분리(이 기능 범위 밖).");
        if (errors.Count > 0) return Refused(errors);

        steps.Add($"지표면트림 · target '{req.TargetId}' rev {req.ActualTargetRevision} · cutter '{req.CutterId}' rev {req.ActualCutterRevision} · 법선 ({nx:G4},{ny:G4},{nz:G4}) · retain {req.Retain} · mode {req.Mode} · tolerance {req.Tolerance:G6}.");
        steps.Add("**surface/cutter revision 고정 후 교차 분류** — CROSS/TOUCH/COPLANAR/DISJOINT.");
        steps.Add("**교차선 계산과 retain side 결정을 분리** — 분류는 기하만, 남길 쪽은 명시 선택.");

        int cross = 0, coplanar = 0, touch = 0, disjoint = 0;
        foreach (var f in faces)
        {
            var a = verts[f.A]; var b = verts[f.B]; var c = verts[f.C];
            double da = Dist(a), db = Dist(b), dc = Dist(c);
            bool allOn = Math.Abs(da) <= req.Tolerance && Math.Abs(db) <= req.Tolerance && Math.Abs(dc) <= req.Tolerance;
            bool allPos = da > req.Tolerance && db > req.Tolerance && dc > req.Tolerance;
            bool allNeg = da < -req.Tolerance && db < -req.Tolerance && dc < -req.Tolerance;
            if (allOn) { coplanar++; continue; }

            bool hasPos = da > req.Tolerance || db > req.Tolerance || dc > req.Tolerance;
            bool hasNeg = da < -req.Tolerance || db < -req.Tolerance || dc < -req.Tolerance;
            bool anyNear = Math.Abs(da) <= req.Tolerance || Math.Abs(db) <= req.Tolerance || Math.Abs(dc) <= req.Tolerance;

            if (hasPos && hasNeg)
            {
                var seg = PlaneCut(a, b, c, da, db, dc, req.Tolerance);
                if (seg == null || seg.Value.Length <= req.Tolerance) { touch++; continue; }
                cross++;
                trace.Add(new TrsSegment("T" + trace.Count.ToString(CultureInfo.InvariantCulture),
                    new TrsPoint(seg.Value.P0.X, seg.Value.P0.Y, seg.Value.P0.Z),
                    new TrsPoint(seg.Value.P1.X, seg.Value.P1.Y, seg.Value.P1.Z),
                    Math.Round(seg.Value.Length, 9), f.FaceId));
                continue;
            }
            if (anyNear) { touch++; continue; }
            if (allPos || allNeg) { disjoint++; continue; }
            disjoint++;
        }

        TrsClass cls = cross > 0 ? TrsClass.CROSS
            : coplanar > 0 ? TrsClass.COPLANAR
            : touch > 0 ? TrsClass.TOUCH : TrsClass.DISJOINT;

        if (cls == TrsClass.COPLANAR)
        {
            errors.Add("COPLANAR_AUTO_DELETE_FORBIDDEN: 공면 중첩은 자동 삭제 금지 — 별도 판단 필요.");
            return Refused(errors, TrsClass.COPLANAR);
        }
        if (cls == TrsClass.TOUCH)
        {
            errors.Add("TOUCH_AUTO_DELETE_FORBIDDEN: 접촉만 있는 경우 자동 삭제 금지 — 별도 판단 필요.");
            return Refused(errors, TrsClass.TOUCH);
        }

        double areaBefore = Area(faces, verts);

        double sign = req.Retain == TrsRetain.KEEP_POSITIVE ? 1.0 : -1.0;
        var kept = new List<(int A, int B, string Side, string Src)>();
        double areaAfter = 0;
        int holes = 0;
        var keys = new Dictionary<string, int>(StringComparer.Ordinal);

        double Sd(TrsVertex v) => sign * Dist(v);

        foreach (var f in faces)
        {
            var poly = new List<TrsVertex> { verts[f.A], verts[f.B], verts[f.C] };
            var signs = poly.Select(Sd).ToList();
            List<TrsVertex> clipped;
            string side;
            if (signs.All(d2 => d2 >= -req.Tolerance)) { clipped = new List<TrsVertex>(poly); side = "KEPT_FULL"; }
            else if (signs.All(d2 => d2 <= req.Tolerance)) { clipped = new List<TrsVertex>(); side = "REMOVED"; }
            else
            {
                clipped = ClipHalfSpace(poly, req.Tolerance, sign, Dist);
                side = "CLIPPED";
            }
            if (clipped.Count < 3)
            {
                holes++;
                map.Add(new TrsMap(f.FaceId, "", "retain 쪽에 면이 남지 않음(제거)"));
                continue;
            }
            var newIds = new List<string>();
            for (int i = 1; i + 1 < clipped.Count; i++)
            {
                var p0 = clipped[0]; var p1 = clipped[i]; var p2 = clipped[i + 1];
                string k0 = KeyOf(p0), k1 = KeyOf(p1), k2 = KeyOf(p2);
                int i0 = Idx(k0), i1 = Idx(k1), i2 = Idx(k2);
                string oid = "F" + (output.Count + 1).ToString(CultureInfo.InvariantCulture);
                output.Add(new TrsOutFace(oid, i0, i1, i2, f.FaceId, side));
                newIds.Add(oid);
                areaAfter += Math.Abs((p1.X - p0.X) * (p2.Y - p0.Y) - (p2.X - p0.X) * (p1.Y - p0.Y)) / 2.0;
            }
            map.Add(new TrsMap(f.FaceId, string.Join(",", newIds),
                clipped.Count == 3 ? "그대로 유지" : $"clip 후 {clipped.Count}정점 → {newIds.Count}삼각형"));

            int Idx(string key)
            {
                if (keys.TryGetValue(key, out var idx)) return idx;
                idx = keys.Count;
                keys[key] = idx;
                return idx;
            }
            string KeyOf(TrsVertex v) =>
                Math.Round(v.X, 6).ToString("F6", CultureInfo.InvariantCulture) + "|" +
                Math.Round(v.Y, 6).ToString("F6", CultureInfo.InvariantCulture) + "|" +
                Math.Round(v.Z, 6).ToString("F6", CultureInfo.InvariantCulture);
        }

        int newBoundaries = trace.Count;
        if (req.Mode == TrsMode.SPLIT)
        {
            residuals.Add(new TrsResidual("SPLIT_BOTH_SIDES", "TARGET",
                "split 모드 — 양쪽 결과를 각각 산출해야 하며 이 계획은 retain 쪽만 계산"));
            losses.Add(new TrsLoss("MODE", "SPLIT_SECOND_SIDE_PENDING",
                "split 반대편은 별도 산출 대상(자동 확정 금지)"));
        }
        if (holes > 0)
            losses.Add(new TrsLoss("TOPOLOGY", "FACES_REMOVED_BY_TRIM",
                $"trim으로 제거된 면 {holes}건 — hole/face 변경으로 기록"));
        losses.Add(new TrsLoss("CUTTER", "CUTTER_UNMODIFIED",
            "cutter는 읽기 전용 — 자동 삭제·변경 없음"));
        losses.Add(new TrsLoss("SOURCE", "SOURCE_REFERENCE_MAINTAINED",
            "원본 surface 참조 유지 — derived face에 source face 매핑 기록"));

        steps.Add($"분류 {cls} (cross {cross} · coplanar {coplanar} · touch {touch} · disjoint {disjoint}) · trace {trace.Count} · 신규 경계 {newBoundaries}.");
        steps.Add($"clip 결과 face {output.Count} · 면적 {areaBefore.ToString("G6", CultureInfo.InvariantCulture)} → {areaAfter.ToString("G6", CultureInfo.InvariantCulture)} · 제거 {holes}.");
        steps.Add("**staged change** — APPLY 모드여도 원본 참조 유지, cutter 불변.");

        string commitState = req.ApplyConsented && output.Count > 0
            ? "NOT_APPLIED(trim staged; host apply pending)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-034 지표면트림 PROVENANCE]");
        prov.AppendLine("intersection_trace_separate_from_retain_decision=TRUE");
        prov.AppendLine("touch_and_coplanar_never_auto_deleted=TRUE");
        prov.AppendLine("hole_and_face_changes_recorded=TRUE");
        prov.AppendLine("original_reference_maintained=TRUE");
        prov.AppendLine("closed_solid_boolean_separated_from_open_surface_trim=TRUE");
        prov.AppendLine("cutter_read_only=TRUE");
        prov.AppendLine("write_scope=SELECTED_TRIM_RESULT_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-MESH-001|TECH-TIN-001|A05-T05|CAD-T05|G03-T04");

        var manifest = "[SURFACETRIM MANIFEST]\ntarget=" + req.TargetId + "@" + req.ActualTargetRevision +
            "\ncutter=" + req.CutterId + "@" + req.ActualCutterRevision +
            "\nplane_point=(" + req.PlanePoint.X.ToString("G9", CultureInfo.InvariantCulture) + "," +
            req.PlanePoint.Y.ToString("G9", CultureInfo.InvariantCulture) + "," +
            req.PlanePoint.Z.ToString("G9", CultureInfo.InvariantCulture) + ")" +
            "\nplane_normal=(" + nx.ToString("G9", CultureInfo.InvariantCulture) + "," +
            ny.ToString("G9", CultureInfo.InvariantCulture) + "," + nz.ToString("G9", CultureInfo.InvariantCulture) + ")" +
            "\nclassification=" + cls + "\nretain=" + req.Retain + "\nmode=" + req.Mode +
            "\ntolerance=" + req.Tolerance.ToString("G9", CultureInfo.InvariantCulture) +
            "\ntrace_segments=" + trace.Count + "\nnew_boundaries=" + newBoundaries +
            "\nout_faces=" + output.Count + "\nholes_removed=" + holes +
            "\narea_before=" + areaBefore.ToString("G9", CultureInfo.InvariantCulture) +
            "\narea_after=" + areaAfter.ToString("G9", CultureInfo.InvariantCulture) +
            "\nmap=" + string.Join(";", map.Select(m => m.SourceFace + "->" + m.OutputFaces)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-034 지표면트림 RECEIPT]\nclassification=" + cls +
            "\ntrace_segments=" + trace.Count + "\nout_faces=" + output.Count +
            "\narea_before=" + areaBefore.ToString("G9", CultureInfo.InvariantCulture) +
            "\narea_after=" + areaAfter.ToString("G9", CultureInfo.InvariantCulture) +
            "\nsource_modified=FALSE\ncutter_modified=FALSE" +
            "\nwrite_scope=SELECTED_TRIM_RESULT_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_TRIMMED_SURFACE_AND_REMOVE_BY_RECEIPT";

        return new TrsResult(steps, errors, cls, cross, coplanar, touch, disjoint, trace, newBoundaries,
            holes, output, Math.Round(areaBefore, 9), Math.Round(areaAfter, 9), map, losses, residuals,
            true, true, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static (TrsPoint P0, TrsPoint P1, double Length)? PlaneCut(
        TrsVertex a, TrsVertex b, TrsVertex c, double da, double db, double dc, double tol)
    {
        var pts = new List<(double X, double Y, double Z)>();
        void Edge(TrsVertex p, TrsVertex q, double dp, double dq)
        {
            if (Math.Abs(dp) <= tol) { pts.Add((p.X, p.Y, p.Z)); return; }
            if (Math.Abs(dq) <= tol) { pts.Add((q.X, q.Y, q.Z)); return; }
            if (dp * dq > 0) return;
            double t = dp / (dp - dq);
            pts.Add((p.X + (q.X - p.X) * t, p.Y + (q.Y - p.Y) * t, p.Z + (q.Z - p.Z) * t));
        }
        Edge(a, b, da, db); Edge(b, c, db, dc); Edge(c, a, dc, da);
        if (pts.Count < 2) return null;
        var p0 = pts[0]; var p1 = pts[pts.Count - 1];
        double len = Math.Sqrt((p1.X - p0.X) * (p1.X - p0.X) + (p1.Y - p0.Y) * (p1.Y - p0.Y)
                             + (p1.Z - p0.Z) * (p1.Z - p0.Z));
        return (new TrsPoint(p0.X, p0.Y, p0.Z), new TrsPoint(p1.X, p1.Y, p1.Z), len);
    }

    private static List<TrsVertex> ClipHalfSpace(List<TrsVertex> poly, double tol, double sign,
        Func<TrsVertex, double> dist)
    {
        var outp = new List<TrsVertex>();
        for (int i = 0; i < poly.Count; i++)
        {
            var cur = poly[i];
            var nxt = poly[(i + 1) % poly.Count];
            double dc = sign * dist(cur), dn = sign * dist(nxt);
            bool inCur = dc >= -tol, inNxt = dn >= -tol;
            if (inCur) outp.Add(cur);
            if (inCur != inNxt && Math.Abs(dc - dn) > 1e-15)
            {
                double t = dc / (dc - dn);
                outp.Add(new TrsVertex("C" + outp.Count.ToString(CultureInfo.InvariantCulture),
                    cur.X + (nxt.X - cur.X) * t, cur.Y + (nxt.Y - cur.Y) * t, cur.Z + (nxt.Z - cur.Z) * t));
            }
        }
        var clean = new List<TrsVertex>();
        foreach (var p in outp)
        {
            if (clean.Count > 0 && Math.Abs(clean[clean.Count - 1].X - p.X) <= 1e-9
                && Math.Abs(clean[clean.Count - 1].Y - p.Y) <= 1e-9
                && Math.Abs(clean[clean.Count - 1].Z - p.Z) <= 1e-9) continue;
            clean.Add(p);
        }
        return clean;
    }

    private static double Area(IReadOnlyList<TrsFace> faces, IReadOnlyList<TrsVertex> verts)
    {
        double s = 0;
        foreach (var f in faces)
        {
            var a = verts[f.A]; var b = verts[f.B]; var c = verts[f.C];
            s += Math.Abs((b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y)) / 2.0;
        }
        return s;
    }

    private static TrsResult Refused(List<string> errors, TrsClass cls = TrsClass.DISJOINT) =>
        new(new List<string>(), errors, cls, 0, 0, 0, 0, new List<TrsSegment>(), 0, 0,
            new List<TrsOutFace>(), 0, 0, new List<TrsMap>(), new List<TrsLoss>(), new List<TrsResidual>(),
            true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}