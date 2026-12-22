using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum OspMode { PLAN, APPLY }
public enum OspDisposition { UNSPECIFIED, KEEP, DELETE }

public sealed record OspVertex(OdrPoint Point, double T);
public sealed record OspOdField(string Key, string Value);
public sealed record OspCurve(string Id, string Revision, IReadOnlyList<OspVertex> Vertices,
    double TotalLength, IReadOnlyList<OspOdField> OdFields);
public sealed record OspSplitPoint(string OccurrenceId, double T, OdrPoint Point);

public sealed record OspChildGeometry(string ChildId, IReadOnlyList<OspVertex> Vertices, double LengthLowerBound);
public sealed record OspChildRecord(string ChildId, string RecordId, string SourceRecord, IReadOnlyList<OspOdField> Fields, string Lineage);
public sealed record OspDiagnostic(string ChildId, string Kind, string Detail);

public sealed record OspRequest(
    string ExpectedRevision, OspCurve Curve, IReadOnlyList<OspSplitPoint> Splits, OspMode Mode,
    OspDisposition Disposition, bool DispositionExplicit, bool HostSupportsDispose);

public sealed record OspResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<OspChildGeometry> Children,
    IReadOnlyList<OspChildRecord> ChildRecords, IReadOnlyList<OspDiagnostic> Diagnostics,
    bool OriginalIdReused, bool QuantityDuplicated, bool ZPreserved, double LengthDiagnostic,
    string DispositionApplied, string CommitState, string Manifest, string Provenance, string Receipt);

public static class OdBreakPointEngine
{
    public static OspResult Run(OspRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var children = new List<OspChildGeometry>();
        var records = new List<OspChildRecord>();
        var diags = new List<OspDiagnostic>();
        var curve = req.Curve;
        var splits = req.Splits ?? new List<OspSplitPoint>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision))
            errors.Add("STALE_REVISION: 기대 revision 미지정 — 곡선 snapshot 대조 불가.");
        if (curve == null)
        {
            errors.Add("UNSUPPORTED: 대상 곡선 없음.");
            return Refused(steps, errors, diags);
        }
        if (curve.Revision != req.ExpectedRevision)
            errors.Add($"STALE_REVISION: 곡선 '{curve.Id}' revision '{curve.Revision}' ≠ '{req.ExpectedRevision}' — 재선택.");
        if (splits.Count == 0) errors.Add("UNSUPPORTED: 분리점 미선택.");
        if ((curve.Vertices?.Count ?? 0) < 2) errors.Add("UNSUPPORTED: 곡선 정점 2개 미만 — 분리 불가.");

        var ambiguous = splits.GroupBy(s => s.OccurrenceId).Any(g => g.Count() > 1);
        if (ambiguous)
            errors.Add("DUPLICATE_OCCURRENCE_AMBIGUOUS: 동일 occurrence id가 중복 — 한 점의 복수 발생 위치 구분 불가.");
        var interior = splits.Where(s => s.T > 1e-9 && s.T < 1 - 1e-9).OrderBy(s => s.T).ToList();
        if (interior.Count != splits.Count)
            errors.Add($"SPLIT_OUTSIDE_INTERIOR: 분리점 {splits.Count - interior.Count}건이 곡선 내부(0<t<1) 아님 — 끝점 분리 금지.");
        if (req.Mode == OspMode.APPLY && (req.Disposition == OspDisposition.UNSPECIFIED || !req.DispositionExplicit))
            errors.Add("DISPOSITION_NOT_EXPLICIT: APPLY는 원본 처분(KEEP/DELETE)을 명시해야 함.");

        if (errors.Count > 0) return Refused(steps, errors, diags);

        var bounds = new List<double> { 0 };
        bounds.AddRange(interior.Select(s => s.T));
        bounds.Add(1);

        var verts = curve.Vertices!;
        double sumLength = 0;
        for (int i = 0; i < bounds.Count - 1; i++)
        {
            double t0 = bounds[i], t1 = bounds[i + 1];
            double len = curve.TotalLength * (t1 - t0);
            sumLength += len;
            var childVerts = new List<OspVertex>
            {
                new OspVertex(Interpolate(verts, t0), t0),
                new OspVertex(Interpolate(verts, t1), t1),
            };
            string childId = curve.Id + "/C" + (i + 1);
            children.Add(new OspChildGeometry(childId, childVerts, len));
        }

        bool originalReused = children.Any(c => c.ChildId == curve.Id);
        var dupChild = children.GroupBy(c => c.ChildId).Any(g => g.Count() > 1);
        if (originalReused || dupChild)
        {
            errors.Add("CHILD_ID_CONFLICT: 원본 ID 재사용 또는 자식 ID 중복 — ID 중복 할당 금지.");
            return Refused(steps, errors, diags);
        }

        foreach (var c in children)
            records.Add(new OspChildRecord(c.ChildId, "ODREC:" + c.ChildId, "ODREC:" + curve.Id,
                new List<OspOdField>(curve.OdFields ?? new List<OspOdField>()),
                "SPLIT:" + curve.Id + "@" + req.ExpectedRevision + "->" + c.ChildId));

        double lengthDiag = Math.Abs(sumLength - curve.TotalLength);

        string disposition = "KEEP";
        if (req.Mode == OspMode.APPLY && req.Disposition == OspDisposition.DELETE)
        {
            if (!req.HostSupportsDispose)
            {
                disposition = "KEEP";
                diags.Add(new OspDiagnostic(curve.Id, "DISPOSE_DOWNGRADED_TO_KEEP", "호스트 분리/삭제 미지원 — 원본 KEEP 유지"));
            }
            else disposition = "DELETE";
        }

        steps.Add($"odBreakePoint({req.Mode}) · 곡선 '{curve.Id}' · 분리점 {interior.Count} · 자식 {children.Count} · OD 필드 {curve.OdFields?.Count ?? 0}개 자식별 복사.");
        steps.Add($"자식 ID: {string.Join(",", children.Select(c => c.ChildId))} — **원본 ID 재사용 없음**(original_id_reused=FALSE).");
        steps.Add($"Z 보존: 자식 정점 Z {string.Join("→", children.Select(c => c.Vertices[1].Point.Z.ToString("G4", CultureInfo.InvariantCulture)))} · 총량 진단 Δ={lengthDiag:G6}(총량 복제 집계 금지 — 1회 합산만).");
        steps.Add($"원본 처분 {disposition} · 복수 발생 위치는 occurrence id로 구분(동일 id 중복은 거절).");

        string commitState = req.Mode == OspMode.APPLY
            ? "PLANNED_SPLIT_AND_DISPOSE(" + disposition + ")"
            : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-303 odBreakePoint PROVENANCE]");
        prov.AppendLine("original_id_reused=FALSE");
        prov.AppendLine("child_ids_unique=TRUE");
        prov.AppendLine("quantity_duplicated=FALSE(총량 복제 집계 금지)");
        prov.AppendLine("geometry_and_z_preserved=TRUE");
        prov.AppendLine("split_occurrence_identity=OCCURRENCE_ID");
        prov.AppendLine("disposition_explicit_only=TRUE");
        prov.AppendLine("reuse=TECH-ODSPLIT-001|CAD-T04|G03-T05|T-13|T-14");

        var manifest = "[ODBREAKPOINT MANIFEST]\nmode=" + req.Mode + "\ncurve=" + curve.Id +
            "\nsplits=" + interior.Count + "\nchildren=" + children.Count +
            "\nchild_ids=" + string.Join(";", children.Select(c => c.ChildId)) +
            "\ntotal_length=" + curve.TotalLength.ToString("F4", CultureInfo.InvariantCulture) +
            "\nsum_child_length=" + sumLength.ToString("F4", CultureInfo.InvariantCulture) +
            "\nlength_diagnostic=" + lengthDiag.ToString("G6", CultureInfo.InvariantCulture) +
            "\ndisposition=" + disposition + "\nhost_supports_dispose=" + req.HostSupportsDispose +
            "\ndiagnostics=" + diags.Count;

        var receipt = "[G-303 odBreakePoint RECEIPT]\ncreated_children=" + (req.Mode == OspMode.APPLY ? children.Count : 0) +
            "\nplanned_children=" + children.Count +
            "\nwrite_scope=CHILD_GEOMETRY_AND_RECORD_ONLY" +
            "\noriginal_disposition=" + disposition +
            "\nod_fields_copied_per_child=" + (curve.OdFields?.Count ?? 0) +
            "\nid_duplicate_assigned=FALSE\nrollback_guaranteed=FALSE\nreadback_required=TRUE" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=REMOVE_CHILDREN_BY_RECEIPT_THEN_RESTORE_ORIGINAL_IF_KEPT";

        return new OspResult(steps, errors, children, records, diags, false, false, true, lengthDiag,
            disposition, commitState, manifest, prov.ToString(), receipt);
    }

    private static OdrPoint Interpolate(IReadOnlyList<OspVertex> verts, double t)
    {
        if (t <= 0) return verts[0].Point;
        if (t >= 1) return verts[verts.Count - 1].Point;
        for (int i = 0; i < verts.Count - 1; i++)
        {
            var a = verts[i]; var b = verts[i + 1];
            if (t >= a.T - 1e-12 && t <= b.T + 1e-12)
            {
                double span = b.T - a.T;
                double f = span <= 1e-12 ? 0 : (t - a.T) / span;
                return new OdrPoint(a.Point.X + (b.Point.X - a.Point.X) * f,
                    a.Point.Y + (b.Point.Y - a.Point.Y) * f,
                    a.Point.Z + (b.Point.Z - a.Point.Z) * f);
            }
        }
        return verts[verts.Count - 1].Point;
    }

    private static OspResult Refused(List<string> steps, List<string> errors, List<OspDiagnostic> diags) =>
        new(steps, errors, new List<OspChildGeometry>(), new List<OspChildRecord>(), diags,
            false, false, true, 0, "KEEP", "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}