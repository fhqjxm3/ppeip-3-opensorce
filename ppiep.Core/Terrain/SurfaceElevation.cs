using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SfeMode { QUERY, LABEL }
public enum SfeSurfaceKind { SURFACE_2_5D, SUBDMESH_2_5D, MESH_3D }

public sealed record SfePlane(double A, double B, double C);
public sealed record SfeDomain(double MinX, double MinY, double MaxX, double MaxY);
public sealed record SfeFace(string FaceId, double Elevation);
public sealed record SfeQuery(string QueryId, double X, double Y, string RequestedFaceId);
public sealed record SfeTextStyle(string Layer, double Height, string StyleName);

public sealed record SfeSample(string QueryId, string Status, double? RawZ, double? RoundedZ,
    int RoundingDigits, string DisplayText, string FaceReference, string Detail);
public sealed record SfeDiagnostic(string Target, string Kind, string Detail);

public sealed record SfeRequest(
    string ExpectedRevision, string SurfaceRevision, string SurfaceName, SfeSurfaceKind SurfaceKind,
    bool DomainVerified, SfeDomain Domain, SfePlane Plane, IReadOnlyList<SfeFace> Faces,
    IReadOnlyList<SfeQuery> Queries, bool DatumUnitExplicit, string Datum, string Unit,
    SfeMode Mode, bool TextStyleExplicit, SfeTextStyle TextStyle, int RoundingDigits, bool RoundingExplicit);

public sealed record SfeResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<SfeSample> Samples,
    IReadOnlyList<SfeDiagnostic> Diagnostics, bool NoSingleZAssumption, bool RoundingSeparatedFromRaw,
    bool FaceReferencePreserved, bool LabelsLinkedToRevision, bool G006IdSeparate,
    int LabelsPlanned, string CommitState, string Manifest, string Provenance, string Receipt);

public static class SurfaceElevationEngine
{
    public static SfeResult Run(SfeRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var samples = new List<SfeSample>();
        var diags = new List<SfeDiagnostic>();
        var queries = req.Queries ?? new List<SfeQuery>();
        var faces = req.Faces ?? new List<SfeFace>();
        var dom = req.Domain ?? new SfeDomain(0, 0, 0, 0);
        var plane = req.Plane ?? new SfePlane(0, 0, 0);
        var ts = req.TextStyle ?? new SfeTextStyle("", 0, "");

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.SurfaceRevision != req.ExpectedRevision)
            errors.Add($"STALE: surface revision '{req.SurfaceRevision}' ≠ '{req.ExpectedRevision}' — 라벨은 revision에 링크, 재선택 필요.");
        if (string.IsNullOrWhiteSpace(req.SurfaceName)) errors.Add("UNSUPPORTED: Surface/SubdMesh 미지정.");
        if (!req.DatumUnitExplicit || string.IsNullOrWhiteSpace(req.Datum) || string.IsNullOrWhiteSpace(req.Unit))
            errors.Add("UNSUPPORTED: datum/단위 미명시 — 표고 validity 판정 불가(기본값 채택 금지).");
        if (!req.RoundingExplicit) errors.Add("UNSUPPORTED: 표기 반올림 자리수 미명시 — 원시값과 분리 원칙상 기본 반올림 금지.");
        else if (req.RoundingDigits < 0 || req.RoundingDigits > 15)
            errors.Add($"ROUNDING_DIGITS_RANGE: 반올림 자리수는 0~15 여야 합니다(입력 {req.RoundingDigits}).");
        if (queries.Count == 0) errors.Add("UNSUPPORTED: 표기/조회 위치 없음.");
        if (req.SurfaceKind != SfeSurfaceKind.MESH_3D && !req.DomainVerified)
            errors.Add("UNSUPPORTED: 2.5D 도메인 미검증 — XY 투영 대상 확정 불가.");
        if (req.Mode == SfeMode.LABEL && (!req.TextStyleExplicit || ts.Height <= 0 || string.IsNullOrWhiteSpace(ts.Layer)))
            errors.Add("UNSUPPORTED: 텍스트 스타일(레이어/높이) 미명시 — 기본값 채택 금지.");

        if (errors.Count > 0) return Refused(steps, errors, diags);

        foreach (var q in queries)
        {
            double? z = null;
            string faceRef = "";
            string status;

            if (req.SurfaceKind == SfeSurfaceKind.MESH_3D)
            {
                var face = string.IsNullOrWhiteSpace(q.RequestedFaceId)
                    ? null : faces.FirstOrDefault(f => f.FaceId == q.RequestedFaceId);
                if (face == null)
                {
                    status = "AMBIGUOUS_3D_LOCATION";
                    samples.Add(new SfeSample(q.QueryId, status, null, null, req.RoundingDigits, "", "",
                        "일반 3D mesh의 복수 Z — 단일 표고 추정 금지(face 명시 필요)"));
                    diags.Add(new SfeDiagnostic(q.QueryId, "AMBIGUOUS_3D_LOCATION", "선택 face 미지정"));
                    continue;
                }
                z = face.Elevation;
                faceRef = face.FaceId;
            }
            else
            {
                if (q.X < dom.MinX || q.X > dom.MaxX || q.Y < dom.MinY || q.Y > dom.MaxY)
                {
                    status = "OUTSIDE_DOMAIN";
                    samples.Add(new SfeSample(q.QueryId, status, null, null, req.RoundingDigits, "", "",
                        "검증된 2.5D 도메인 밖 — 외삽/투영 금지"));
                    diags.Add(new SfeDiagnostic(q.QueryId, "OUTSIDE_DOMAIN", "검증 도메인 밖"));
                    continue;
                }
                z = plane.A * q.X + plane.B * q.Y + plane.C;
                faceRef = string.IsNullOrWhiteSpace(q.RequestedFaceId) ? "" : q.RequestedFaceId;
            }

            double raw = z.Value;
            double rounded = Math.Round(raw, req.RoundingDigits, MidpointRounding.AwayFromZero);
            string display = rounded.ToString("F" + req.RoundingDigits.ToString(CultureInfo.InvariantCulture),
                CultureInfo.InvariantCulture) + " " + req.Unit;
            string st = req.SurfaceKind == SfeSurfaceKind.MESH_3D ? "FACE_SAMPLE" : "INTERPOLATED_2_5D";
            samples.Add(new SfeSample(q.QueryId, st, Math.Round(raw, 9), rounded, req.RoundingDigits, display,
                faceRef, $"datum={req.Datum} · 원시값 보존(raw={Math.Round(raw, 9).ToString(CultureInfo.InvariantCulture)})"));
        }

        int labels = req.Mode == SfeMode.LABEL
            ? samples.Count(s => s.RawZ.HasValue) : 0;

        steps.Add($"Surface Elev({req.Mode}) · '{req.SurfaceName}' rev {req.SurfaceRevision} · kind {req.SurfaceKind} · 조회 {queries.Count} · datum {req.Datum}/{req.Unit} · 반올림 {req.RoundingDigits}자리.");
        steps.Add("**검증 2.5D 도메인** 안의 XY만 투영해 Z 보간 · 일반 3D mesh는 **명시 선택 face 없이는 단일 표고 추정 금지**.");
        steps.Add("라벨은 **원시 수치와 face reference를 보존**하고 표기 반올림은 별도 필드로 분리(rounding_separated_from_raw).");
        steps.Add($"G-006 표고 조회와 **의미만 공유**, 표기 위치·배치 정책은 독립 · G-006 ID와 별도 식별자 사용.");
        steps.Add(req.Mode == SfeMode.LABEL
            ? $"표고 라벨 계획 {labels}건(스타일 {ts.Layer}/{ts.Height:G4}/{ts.StyleName}) · 기존 지형·도면은 수정되지 않음."
            : "조회 전용 — 라벨/도면 변경 없음.");

        string commitState = req.Mode == SfeMode.QUERY ? "READ_ONLY(query)" : "NOT_APPLIED(label plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-043 Surface Elev PROVENANCE]");
        prov.AppendLine("no_single_z_assumption_for_3d_mesh=TRUE");
        prov.AppendLine("rounding_separated_from_raw=TRUE");
        prov.AppendLine("face_reference_preserved=TRUE");
        prov.AppendLine("labels_linked_to_surface_revision=TRUE");
        prov.AppendLine("g006_id_separate_from_g043_label=TRUE");
        prov.AppendLine("shares_elevation_query_semantics_with_32-04_G-006_ONLY=TRUE");
        prov.AppendLine("write_scope=ELEVATION_LABELS_ONLY");
        prov.AppendLine("reuse=TECH-TIN-001|A05-T08|G03-T06|T-11|TER-T03|TER-T06");

        var manifest = "[SURFACEELEV MANIFEST]\nmode=" + req.Mode + "\nsurface=" + req.SurfaceName +
            "\nsurface_rev=" + req.SurfaceRevision + "\nkind=" + req.SurfaceKind +
            "\ndomain_verified=" + req.DomainVerified +
            "\ndomain=[" + dom.MinX.ToString("G6", CultureInfo.InvariantCulture) + "," + dom.MinY.ToString("G6", CultureInfo.InvariantCulture) +
            "]-[" + dom.MaxX.ToString("G6", CultureInfo.InvariantCulture) + "," + dom.MaxY.ToString("G6", CultureInfo.InvariantCulture) + "]" +
            "\ndatum=" + req.Datum + "\nunit=" + req.Unit + "\nrounding_digits=" + req.RoundingDigits +
            "\nresults=" + string.Join(";", samples.Select(s => s.QueryId + ":" + s.Status +
                (s.RawZ.HasValue ? "=" + s.RawZ.Value.ToString("G9", CultureInfo.InvariantCulture) : ""))) +
            "\ndiagnostics=" + diags.Count + "\nlabels_planned=" + labels;

        var receipt = "[G-043 Surface Elev RECEIPT]\nsamples=" + samples.Count +
            "\nlabels=" + labels +
            "\ng006_ids_touched=FALSE\nsource_surface_modified=FALSE\ndrawing_geometry_modified=FALSE" +
            "\nwrite_scope=ELEVATION_LABELS_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_REMOVE_PLANNED_LABELS_BY_RECEIPT";

        return new SfeResult(steps, errors, samples, diags, true, true, true, true, true,
            labels, commitState, manifest, prov.ToString(), receipt);
    }

    private static SfeResult Refused(List<string> steps, List<string> errors, List<SfeDiagnostic> diags) =>
        new(steps, errors, new List<SfeSample>(), diags, true, true, true, true, true, 0,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}
