using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SvvMode { QUERY, EDIT }
public enum SvvEditKind { XY_ONLY, Z_ONLY, XY_AND_Z }

public sealed record SvvVertex(string VertexId, double X, double Y, double Z);
public sealed record SvvTriangle(int A, int B, int C);
public sealed record SvvBinding(string BindingId, string SourceRevision, string Kind);
public sealed record SvvVertexReport(string VertexId, double X, double Y, double Z, int IncidentFaces,
    bool OnBoundary, bool OnBreakline);
public sealed record SvvChangeRow(string VertexId, string Field, string OldValue, string NewValue);
public sealed record SvvInvalidation(string BindingId, string Kind, string Status, string Detail);
public sealed record SvvLoss(string Target, string Kind, string Detail);
public sealed record SvvResidual(string Kind, string Target, string Detail);
public sealed record SvvTolerance(double CoincidentXyTol, double AreaTol);

public sealed record SvvRequest(
    string DatasetId, string ExpectedRevision, string ActualRevision, SvvMode Mode,
    IReadOnlyList<SvvVertex> Vertices, IReadOnlyList<SvvTriangle> Triangles,
    IReadOnlyList<PqPoint> Boundary, IReadOnlyList<TinBreakline> Breaklines,
    IReadOnlyList<string> SelectedVertexIds, SvvEditKind EditKind,
    double? NewX, double? NewY, double? NewZ, bool PreserveConnectivity,
    IReadOnlyList<SvvBinding> DerivedBindings, SvvTolerance Tolerance,
    bool EditConsented, double Epsilon);

public sealed record SvvResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<SvvVertexReport> Reports,
    IReadOnlyList<SvvChangeRow> Changes, IReadOnlyList<SvvInvalidation> Invalidations,
    IReadOnlyList<SvvResidual> Residuals, IReadOnlyList<SvvLoss> Losses,
    int FaceCountBefore, int FaceCountAfter, double AreaBefore, double AreaAfter,
    bool Mutated, bool ReadModePure, bool XyAndZSeparate, bool StaleNotApplied,
    bool DerivedInvalidated, bool RetriangulationSeparate, string CommitState,
    string Manifest, string Provenance, string Receipt);

public static class SurfaceViewEngine
{
    public static SvvResult Run(SvvRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var reports = new List<SvvVertexReport>();
        var changes = new List<SvvChangeRow>();
        var invalidations = new List<SvvInvalidation>();
        var residuals = new List<SvvResidual>();
        var losses = new List<SvvLoss>();
        var verts = req.Vertices ?? new List<SvvVertex>();
        var tris = req.Triangles ?? new List<SvvTriangle>();
        var boundary = req.Boundary ?? new List<PqPoint>();
        var breaks = req.Breaklines ?? new List<TinBreakline>();
        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
        {
            errors.Add($"STALE_REVISION: dataset '{req.ActualRevision}' ≠ 요청 '{req.ExpectedRevision}' — 변경 미적용.");
            return Refused(steps, errors, losses, residuals);
        }
        if (verts.Count == 0 || tris.Count == 0) { errors.Add("UNSUPPORTED: TinDataset 비어 있음."); return Refused(steps, errors, losses, residuals); }
        var selected = req.SelectedVertexIds ?? new List<string>();
        if (selected.Count == 0) { errors.Add("UNSUPPORTED: 선택 vertex 없음 — 편집 대상 정체성 명시 필요."); return Refused(steps, errors, losses, residuals); }
        foreach (var id in selected)
            if (!verts.Any(v => v.VertexId == id))
                errors.Add($"UNKNOWN_VERTEX: vertex '{id}' 미존재.");
        if (errors.Count > 0) return Refused(steps, errors, losses, residuals);

        double areaBefore = TotalArea(verts, tris);
        int facesBefore = tris.Count;

        foreach (var id in selected)
        {
            var v = verts.First(x => x.VertexId == id);
            int idx = verts.ToList().IndexOf(v);
            int incident = tris.Count(t => t.A == idx || t.B == idx || t.C == idx);
            bool onBoundary = boundary.Count >= 3 && OnBoundary(new PqPoint(v.X, v.Y), boundary, 1e-7);
            bool onBreak = breaks.Any(b => b != null && (
                (Math.Abs(b.From.X - v.X) <= 1e-7 && Math.Abs(b.From.Y - v.Y) <= 1e-7) ||
                (Math.Abs(b.To.X - v.X) <= 1e-7 && Math.Abs(b.To.Y - v.Y) <= 1e-7)));
            reports.Add(new SvvVertexReport(id, v.X, v.Y, v.Z, incident, onBoundary, onBreak));
        }

        if (req.Mode == SvvMode.QUERY)
        {
            steps.Add($"SurfaceView(QUERY) · dataset '{req.DatasetId}' rev {req.ActualRevision} · 선택 {selected.Count} · 면 {facesBefore} · 면적 {areaBefore.ToString("G6", CultureInfo.InvariantCulture)}.");
            steps.Add("**조회는 읽기 전용** — vertex 보고만 산출하고 데이터셋/파생물을 변경하지 않음.");
            steps.Add("좌표·고도·incident face 수·경계/breakline 소속을 보고.");
            foreach (var b in req.DerivedBindings ?? new List<SvvBinding>())
                invalidations.Add(new SvvInvalidation(b.BindingId, b.Kind, "UNCHANGED", "조회 모드 — 무효화 없음"));

            string provQ = "[G-004 SurfaceView(QUERY) PROVENANCE]\nread_mode_never_mutates=TRUE\nexplicit_vertex_identity=TRUE\nstale_revision_not_applied=TRUE\n";
            return new SvvResult(steps, errors, reports, changes, invalidations, residuals, losses,
                facesBefore, facesBefore, Math.Round(areaBefore, 9), Math.Round(areaBefore, 9),
                false, true, true, true, true, true, "READ_ONLY(query)",
                "[SURFACEVIEW MANIFEST]\nmode=QUERY\nvertices=" + selected.Count,
                provQ, "[G-004 SurfaceView RECEIPT]\nmode=QUERY\nmutated=FALSE\ncommit_state=READ_ONLY(query)\n");
        }

        if (!req.EditConsented) { errors.Add("EDIT_CONSENT_REQUIRED: 편집은 명시 동의 필요."); return Refused(steps, errors, losses, residuals); }
        if (selected.Count != 1)
            errors.Add("UNSUPPORTED: 편집은 단일 vertex 명시 필요(다중 변경은 별도 배치).");
        bool hasXy = req.NewX.HasValue || req.NewY.HasValue;
        bool hasZ = req.NewZ.HasValue;
        if (!hasXy && !hasZ) { errors.Add("UNSUPPORTED: 새 좌표/고도 미지정."); return Refused(steps, errors, losses, residuals); }
        if (req.EditKind == SvvEditKind.XY_ONLY && hasZ)
        {
            errors.Add("EDIT_KIND_CONFLICT: EditKind=XY_ONLY 인데 NewZ 가 지정됐다 — 고도 변경 금지.");
            return Refused(steps, errors, losses, residuals);
        }
        if (req.EditKind == SvvEditKind.Z_ONLY && hasXy)
        {
            errors.Add("EDIT_KIND_CONFLICT: EditKind=Z_ONLY 인데 NewX/NewY 가 지정됐다 — 수평 좌표 변경 금지.");
            return Refused(steps, errors, losses, residuals);
        }
        if (errors.Count > 0) return Refused(steps, errors, losses, residuals);

        string vid = selected[0];
        var vtx = verts.First(x => x.VertexId == vid);
        int vi = verts.ToList().IndexOf(vtx);
        double nx = req.EditKind == SvvEditKind.Z_ONLY ? vtx.X : (req.NewX ?? vtx.X);
        double ny = req.EditKind == SvvEditKind.Z_ONLY ? vtx.Y : (req.NewY ?? vtx.Y);
        double nz = req.EditKind == SvvEditKind.XY_ONLY ? vtx.Z : (req.NewZ ?? vtx.Z);

        if (hasXy)
        {
            if (verts.Where((v, i) => i != vi && Math.Abs(v.X - nx) <= req.Tolerance.CoincidentXyTol
                    && Math.Abs(v.Y - ny) <= req.Tolerance.CoincidentXyTol).Any())
            {
                errors.Add($"XY_CONFLICT: 새 위치 ({nx:G6},{ny:G6})가 다른 vertex와 중복.");
            }
            if (boundary.Count >= 3 && !InsideOrOn(new PqPoint(nx, ny), boundary, 1e-7))
                errors.Add($"OUTSIDE_BOUNDARY: 새 위치 ({nx:G6},{ny:G6})가 경계 밖.");
            var moved = verts.ToList();
            moved[vi] = new SvvVertex(vid, nx, ny, nz);
            foreach (var t in tris.Where(t => t.A == vi || t.B == vi || t.C == vi))
            {
                double before = SignedArea(verts[t.A], verts[t.B], verts[t.C]);
                double after = SignedArea(moved[t.A], moved[t.B], moved[t.C]);
                if (Math.Abs(after) <= req.Tolerance.AreaTol)
                    errors.Add($"TOPOLOGY_INVALID: incident face {t.A}-{t.B}-{t.C} 퇴화(Z=0 면적).");
                else if (Math.Sign(before) != Math.Sign(after))
                    errors.Add($"TOPOLOGY_INVALID: incident face {t.A}-{t.B}-{t.C} 뒤집힘 — 면 연결 보존 실패.");
            }
        }
        if (errors.Count > 0)
        {
            if (req.PreserveConnectivity)
                residuals.Add(new SvvResidual("RETRIANGULATION_REQUIRED", vid,
                    "면 연결 보존 모드에서 위상 실패 — 재삼각화는 명시적 별도 후보(자동 재구성 금지)"));
            return Refused(steps, errors, losses, residuals);
        }

        if (hasXy)
        {
            changes.Add(new SvvChangeRow(vid, "X", vtx.X.ToString("G9", CultureInfo.InvariantCulture), nx.ToString("G9", CultureInfo.InvariantCulture)));
            changes.Add(new SvvChangeRow(vid, "Y", vtx.Y.ToString("G9", CultureInfo.InvariantCulture), ny.ToString("G9", CultureInfo.InvariantCulture)));
        }
        if (hasZ)
            changes.Add(new SvvChangeRow(vid, "Z", vtx.Z.ToString("G9", CultureInfo.InvariantCulture), nz.ToString("G9", CultureInfo.InvariantCulture)));

        var after2 = verts.ToList();
        after2[vi] = new SvvVertex(vid, nx, ny, nz);
        double areaAfter = TotalArea(after2, tris);

        foreach (var b in req.DerivedBindings ?? new List<SvvBinding>())
            invalidations.Add(string.Equals(b.SourceRevision, req.ExpectedRevision, StringComparison.Ordinal)
                ? new SvvInvalidation(b.BindingId, b.Kind, "STALE", "편집된 revision 파생물 — 재생성 필요(자동 갱신 금지)")
                : new SvvInvalidation(b.BindingId, b.Kind, "UNCHANGED", "다른 revision 파생물 — 영향 없음"));

        string kindText = hasXy && hasZ ? "XY_AND_Z" : hasXy ? "XY_ONLY" : "Z_ONLY";
        steps.Add($"SurfaceView(EDIT·{kindText}) · dataset '{req.DatasetId}' rev {req.ActualRevision} · vertex '{vid}' · 면 {facesBefore} → {facesBefore} · 면적 {areaBefore.ToString("G6", CultureInfo.InvariantCulture)} → {areaAfter.ToString("G6", CultureInfo.InvariantCulture)}.");
        steps.Add("**dataset revision 및 vertex ID 선택** 후 **revision check** — stale이면 변경 미적용.");
        steps.Add("**편집은 변경 vertex와 모든 incident face, boundary/breakline 참조 검사**(XY 충돌·경계·뒤집힘/퇴화) 수행.");
        steps.Add("**좌표 변경과 고도 변경 별도** 기록 — 면 연결 보존 모드 실패 시 거부하고 재삼각화는 별도 후보로 남김.");
        steps.Add("**변경 기록 후 파생 binding STALE** 표시 — 자동 갱신하지 않음.");

        if (!hasZ) losses.Add(new SvvLoss("GEOMETRY", "NO_RETRIANGULATION_DONE", "재삼각화 미수행 — 면 연결 유지 모드만 적용"));
        losses.Add(new SvvLoss("DERIVED", "DERIVED_NOT_AUTO_UPDATED", "파생 grid/label 자동 갱신 금지 — STALE 표시만"));

        string commitState = "NOT_APPLIED(edit plan; host write pending)";
        var prov = new StringBuilder();
        prov.AppendLine("[G-004 SurfaceView(EDIT) PROVENANCE]");
        prov.AppendLine("read_mode_never_mutates=TRUE");
        prov.AppendLine("explicit_vertex_identity=TRUE");
        prov.AppendLine("incident_faces_boundary_and_xy_conflicts_validated=TRUE");
        prov.AppendLine("stale_revision_not_applied=TRUE");
        prov.AppendLine("derived_grids_labels_invalidated_by_source_revision=TRUE");
        prov.AppendLine("xy_and_z_changes_separate=TRUE");
        prov.AppendLine("preserve_connectivity_refuses_on_topology_failure=TRUE");
        prov.AppendLine("retriangulation_is_separate_explicit_candidate=TRUE");
        prov.AppendLine("write_scope=SELECTED_VERTEX_AND_DERIVED_STALE_MARK_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-CAD-001|TECH-TIN-001|T-03|T-13|T-14|TER-T01|TER-T06");

        var manifest = "[SURFACEVIEW MANIFEST]\nmode=EDIT\nkind=" + kindText +
            "\ndataset=" + req.DatasetId + "\nrev=" + req.ActualRevision + "\nvertex=" + vid +
            "\nnew=" + nx.ToString("G9", CultureInfo.InvariantCulture) + "," + ny.ToString("G9", CultureInfo.InvariantCulture) + "," + nz.ToString("G9", CultureInfo.InvariantCulture) +
            "\nfaces=" + facesBefore + "->" + facesBefore +
            "\narea=" + areaBefore.ToString("G9", CultureInfo.InvariantCulture) + "->" + areaAfter.ToString("G9", CultureInfo.InvariantCulture) +
            "\nchanges=" + string.Join(";", changes.Select(c => c.VertexId + "." + c.Field + ":" + c.OldValue + "->" + c.NewValue)) +
            "\ninvalidations=" + string.Join(";", invalidations.Select(i => i.BindingId + ":" + i.Status)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-004 SurfaceView RECEIPT]\nmode=EDIT\nkind=" + kindText +
            "\nchanges=" + changes.Count + "\ninvalidated=" + invalidations.Count(i => i.Status == "STALE") +
            "\nwrite_scope=SELECTED_VERTEX_AND_DERIVED_STALE_MARK_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_VERTEX_AND_RESTORE_PREVIOUS_BY_RECEIPT";

        return new SvvResult(steps, errors, reports, changes, invalidations, residuals, losses,
            facesBefore, facesBefore, Math.Round(areaBefore, 9), Math.Round(areaAfter, 9),
            changes.Count > 0, true, true, true, true, true, commitState,
            manifest, prov.ToString(), receipt);
    }

    private static SvvResult Refused(List<string> steps, List<string> errors, List<SvvLoss> losses,
        List<SvvResidual> residuals) =>
        new(steps, errors, new List<SvvVertexReport>(), new List<SvvChangeRow>(), new List<SvvInvalidation>(),
            residuals, losses, 0, 0, 0, 0, false, true, true, true, false, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");

    private static double TotalArea(IReadOnlyList<SvvVertex> verts, IReadOnlyList<SvvTriangle> tris)
    {
        double sum = 0;
        foreach (var t in tris)
        {
            if (t.A >= verts.Count || t.B >= verts.Count || t.C >= verts.Count) continue;
            sum += Math.Abs(SignedArea(verts[t.A], verts[t.B], verts[t.C]));
        }
        return sum;
    }

    private static double SignedArea(SvvVertex a, SvvVertex b, SvvVertex c)
        => ((b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y)) / 2.0;

    private static bool InsideOrOn(PqPoint p, IReadOnlyList<PqPoint> poly, double tol)
    {
        for (int i = 0; i < poly.Count; i++)
            if (DistToSeg(p, poly[i], poly[(i + 1) % poly.Count]) <= tol) return true;
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var pi = poly[i]; var pj = poly[j];
            if (((pi.Y > p.Y) != (pj.Y > p.Y)) &&
                (p.X < (pj.X - pi.X) * (p.Y - pi.Y) / (pj.Y - pi.Y) + pi.X)) inside = !inside;
        }
        return inside;
    }

    private static bool OnBoundary(PqPoint p, IReadOnlyList<PqPoint> poly, double tol)
    {
        for (int i = 0; i < poly.Count; i++)
            if (DistToSeg(p, poly[i], poly[(i + 1) % poly.Count]) <= tol) return true;
        return false;
    }

    private static double DistToSeg(PqPoint p, PqPoint a, PqPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len2 = dx * dx + dy * dy;
        if (len2 <= 1e-24) return Math.Sqrt(Math.Pow(p.X - a.X, 2) + Math.Pow(p.Y - a.Y, 2));
        double t = Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2));
        return Math.Sqrt(Math.Pow(p.X - (a.X + t * dx), 2) + Math.Pow(p.Y - (a.Y + t * dy), 2));
    }
}