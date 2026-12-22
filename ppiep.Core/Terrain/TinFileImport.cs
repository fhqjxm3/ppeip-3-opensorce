using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum TifPolicy { STRICT, REPORT_INCOMPLETE }
public enum TifFormat { TIN_V1 }

public sealed record TifFile(string FileRef, long SizeBytes, TifFormat? DeclaredFormat,
    string Crs, string Units, IReadOnlyList<string> Content);
public sealed record TifVertex(string VertexId, double X, double Y, double Z, int LineNumber);
public sealed record TifFace(string FaceId, string V1, string V2, string V3, int LineNumber);
public sealed record TifReject(int LineNumber, string Kind, string Detail);
public sealed record TifTolerance(double DegenerateAreaTol, double CoordinateTol);
public sealed record TifLoss(string Target, string Kind, string Detail);

public sealed record TifRequest(
    TifFile File, bool HostSupportsTin, TifPolicy? IncompletePolicy,
    IReadOnlyList<PqPoint> Boundary, TifTolerance Tolerance, bool CreateConsented, double Epsilon);

public sealed record TifResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<TifVertex> Vertices,
    IReadOnlyList<TifFace> Faces, IReadOnlyList<TifReject> Rejected, IReadOnlyList<TifLoss> Losses,
    double SurfaceArea, int EdgeCount, int NonManifoldEdges, bool Staged, bool FileUnchanged,
    bool DeclaredConnectivityPreserved, bool ParseBeforeMutation, bool NoSilentRetriangulation,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class TinFileImportEngine
{
    public static TifResult Run(TifRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var verts = new List<TifVertex>();
        var faces = new List<TifFace>();
        var rejects = new List<TifReject>();
        var losses = new List<TifLoss>();
        var file = req.File;
        var content = file?.Content ?? new List<string>();
        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;

        if (file == null || string.IsNullOrWhiteSpace(file.FileRef))
        { errors.Add("UNSUPPORTED: FileRef 없음."); return Refused(steps, errors, losses, rejects); }
        if (string.IsNullOrWhiteSpace(file.Crs) || string.IsNullOrWhiteSpace(file.Units))
            errors.Add("CRS_UNRESOLVED: 파일 CRS/단위 미확인.");
        if (req.IncompletePolicy == null)
            errors.Add("UNSUPPORTED: 불완전 데이터셋 정책(STRICT/REPORT_INCOMPLETE) 미명시.");
        if (!req.HostSupportsTin)
            errors.Add("HOST_CAPABILITY_UNSUPPORTED: 호스트 TIN capability 미확인 — staged import 불가.");

        if (errors.Count > 0) return Refused(steps, errors, losses, rejects);

        if (file.DeclaredFormat == null)
        { errors.Add("UNKNOWN_FORMAT: 선언 format 없음 — 형식 추측 금지."); return Refused(steps, errors, losses, rejects); }
        if (content.Count == 0)
        { errors.Add("UNSUPPORTED: 파일 내용 없음."); return Refused(steps, errors, losses, rejects); }
        string header = content[0].Trim();
        if (!header.Equals("TIN 1", StringComparison.Ordinal))
        {
            errors.Add($"UNKNOWN_FORMAT: 헤더 '{header}' 미지원 — 추측 파싱 금지.");
            return Refused(steps, errors, losses, rejects);
        }
        long declaredBytes = file.SizeBytes;
        long actualBytes = content.Sum(l => (long)l.Length + 1);
        if (declaredBytes > 0 && declaredBytes != actualBytes)
            rejects.Add(new TifReject(1, "FILE_IDENTITY_MISMATCH",
                $"선언 크기 {declaredBytes} ≠ 실제 {actualBytes} 바이트 — 파일 identity 불일치"));

        for (int i = 1; i < content.Count; i++)
        {
            var line = content[i].Trim();
            int ln = i + 1;
            if (line.Length == 0) continue;
            var tok = line.Split(new[] { ' ', '\t' }, StringSplitOptions.RemoveEmptyEntries);
            if (tok.Length == 0) continue;
            if (tok[0].Equals("VERTEX", StringComparison.OrdinalIgnoreCase))
            {
                if (tok.Length < 5 || !double.TryParse(tok[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var x)
                    || !double.TryParse(tok[3], NumberStyles.Float, CultureInfo.InvariantCulture, out var y)
                    || !double.TryParse(tok[4], NumberStyles.Float, CultureInfo.InvariantCulture, out var z))
                {
                    rejects.Add(new TifReject(ln, "MALFORMED_VERTEX", "정점 필드 해석 실패"));
                    continue;
                }
                if (verts.Any(v => v.VertexId == tok[1]))
                {
                    rejects.Add(new TifReject(ln, "DUPLICATE_VERTEX_ID", $"정점 ID '{tok[1]}' 중복"));
                    continue;
                }
                verts.Add(new TifVertex(tok[1], x, y, z, ln));
            }
            else if (tok[0].Equals("FACE", StringComparison.OrdinalIgnoreCase))
            {
                if (tok.Length < 5)
                {
                    rejects.Add(new TifReject(ln, "MALFORMED_FACE", "face 필드 부족"));
                    continue;
                }
                faces.Add(new TifFace(tok[1], tok[2], tok[3], tok[4], ln));
            }
            else rejects.Add(new TifReject(ln, "UNKNOWN_RECORD", $"레코드 '{tok[0]}' 미지원"));
        }

        if (faces.Count == 0)
        {
            errors.Add("POINTS_ONLY_NOT_SURFACE: face 레코드 없음 — points-only를 면으로 간주 금지.");
            return Refused(steps, errors, losses, rejects);
        }

        var vertMap = verts.ToDictionary(v => v.VertexId, v => v, StringComparer.Ordinal);
        var validFaces = new List<TifFace>();
        var seenFaceKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var f in faces)
        {
            if (!vertMap.ContainsKey(f.V1) || !vertMap.ContainsKey(f.V2) || !vertMap.ContainsKey(f.V3))
            {
                rejects.Add(new TifReject(f.LineNumber, "INVALID_FACE_REF", $"face '{f.FaceId}' 정점 참조 미존재"));
                continue;
            }
            var a = vertMap[f.V1]; var b = vertMap[f.V2]; var c = vertMap[f.V3];
            double area = Math.Abs((b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y)) / 2.0;
            if (area <= req.Tolerance.DegenerateAreaTol)
            {
                rejects.Add(new TifReject(f.LineNumber, "DEGENERATE_FACE", $"face '{f.FaceId}' 면적 {area:G6} ≤ 공차"));
                continue;
            }
            string key = string.Join("|", new[] { f.V1, f.V2, f.V3 }.OrderBy(x => x, StringComparer.Ordinal));
            if (!seenFaceKeys.Add(key))
            {
                rejects.Add(new TifReject(f.LineNumber, "DUPLICATE_FACE", $"face '{f.FaceId}' 동일 정점 집합 중복"));
                continue;
            }
            if (req.Boundary != null && req.Boundary.Count >= 3)
            {
                var cen = new PqPoint((a.X + b.X + c.X) / 3, (a.Y + b.Y + c.Y) / 3);
                if (!InsideOrOn(cen, req.Boundary, req.Tolerance.CoordinateTol))
                {
                    rejects.Add(new TifReject(f.LineNumber, "FACE_OUTSIDE_BOUNDARY", $"face '{f.FaceId}' 중심이 경계 밖"));
                    continue;
                }
            }
            validFaces.Add(f);
        }

        var edgeUse = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var f in validFaces)
            foreach (var e in new[] { f.V1 + "|" + f.V2, f.V2 + "|" + f.V3, f.V3 + "|" + f.V1 })
            {
                var parts = e.Split('|');
                string k = string.CompareOrdinal(parts[0], parts[1]) <= 0 ? parts[0] + "|" + parts[1] : parts[1] + "|" + parts[0];
                edgeUse[k] = edgeUse.TryGetValue(k, out var n) ? n + 1 : 1;
            }
        var nonManifold = edgeUse.Where(kv => kv.Value > 2).ToList();
        foreach (var kv in nonManifold)
            rejects.Add(new TifReject(0, "NONMANIFOLD_EDGE", $"모서리 {kv.Key} 사용 {kv.Value}회 > 2"));

        double area2 = validFaces.Sum(f =>
        {
            var a = vertMap[f.V1]; var b = vertMap[f.V2]; var c = vertMap[f.V3];
            return Math.Abs((b.X - a.X) * (c.Y - a.Y) - (c.X - a.X) * (b.Y - a.Y)) / 2.0;
        });

        bool incomplete = rejects.Count > 0;
        if (incomplete && req.IncompletePolicy == TifPolicy.STRICT)
        {
            errors.Add("INCOMPLETE_DATASET: 무효 레코드 " + rejects.Count + "건 — STRICT 정책으로 import 거부.");
            return Refused(steps, errors, losses, rejects);
        }
        if (validFaces.Count == 0)
        {
            errors.Add("POINTS_ONLY_NOT_SURFACE: 유효 face 0건 — 면으로 간주 금지.");
            return Refused(steps, errors, losses, rejects);
        }

        steps.Add($"TinFile2Surface({req.File.FileRef}) · format {req.File.DeclaredFormat} · CRS {req.File.Crs} · 단위 {req.File.Units} · 정점 {verts.Count} · 선언 face {faces.Count} · 유효 face {validFaces.Count} · 거부 {rejects.Count}.");
        steps.Add("**파일 identity/format/size 확인** 후 헤더 검증 — 미지원 형식은 추측하지 않음.");
        steps.Add("**정점과 face refs parse** 후 **중복 ID/퇴화/겹침/경계/nonmanifold 검사** 수행.");
        steps.Add("**선언 topology 유지** — 유효 face 연결을 그대로 보존하고 **무단 재삼각화 없음**(점만 있는 입력은 면으로 보지 않음).");
        steps.Add($"**호스트 capability 확인 후 staged import** — 면적 {area2.ToString("G6", CultureInfo.InvariantCulture)} · 모서리 {edgeUse.Count} · nonmanifold {nonManifold.Count}.");
        if (incomplete)
            losses.Add(new TifLoss("IMPORT", "INCOMPLETE_DATASET_REPORTED",
                $"무효 레코드 {rejects.Count}건 — REPORT_INCOMPLETE 정책으로 부분 데이터셋 보고"));

        string commitState = req.CreateConsented
            ? "NOT_APPLIED(staged import plan; host write pending)" : "NOT_APPLIED(staged import plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-011 TinFile2Surface PROVENANCE]");
        prov.AppendLine("parse_and_validate_before_mutation=TRUE");
        prov.AppendLine("declared_face_connectivity_preserved=TRUE");
        prov.AppendLine("no_silent_retriangulation=TRUE");
        prov.AppendLine("unknown_format_not_guessed=TRUE");
        prov.AppendLine("points_only_not_treated_as_surface=TRUE");
        prov.AppendLine("input_file_unmodified=TRUE");
        prov.AppendLine("invalid_records_reported=TRUE");
        prov.AppendLine("host_capability_checked_before_staging=TRUE");
        prov.AppendLine("write_scope=NEW_SURFACE_FROM_DECLARED_TOPOLOGY_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-FILE-001|TECH-HOST-001|TECH-TIN-001|T-13|TER-T01|TER-T07");

        var manifest = "[TINFILE MANIFEST]\nfile=" + req.File.FileRef +
            "\nsize_declared=" + req.File.SizeBytes + "\nsize_actual=" + actualBytes +
            "\nformat=" + req.File.DeclaredFormat + "\ncrs=" + req.File.Crs + "\nunits=" + req.File.Units +
            "\nvertices=" + verts.Count + "\ndeclared_faces=" + faces.Count + "\nvalid_faces=" + validFaces.Count +
            "\nrejects=" + string.Join(";", rejects.Select(r => r.Kind + "@" + r.LineNumber)) +
            "\narea=" + area2.ToString("G9", CultureInfo.InvariantCulture) +
            "\nedges=" + edgeUse.Count + "\nnonmanifold=" + nonManifold.Count +
            "\nfaces=" + string.Join(";", validFaces.Select(f => f.FaceId + ":" + f.V1 + "," + f.V2 + "," + f.V3)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-011 TinFile2Surface RECEIPT]\nvertices=" + verts.Count +
            "\nfaces=" + validFaces.Count + "\nrejected=" + rejects.Count +
            "\narea=" + area2.ToString("G9", CultureInfo.InvariantCulture) +
            "\ninput_file_modified=FALSE" +
            "\nwrite_scope=NEW_SURFACE_FROM_DECLARED_TOPOLOGY_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_CREATED_SURFACE_AND_REMOVE_BY_RECEIPT";

        return new TifResult(steps, errors, verts, validFaces, rejects, losses,
            Math.Round(area2, 9), edgeUse.Count, nonManifold.Count, true, true, true, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static TifResult Refused(List<string> steps, List<string> errors, List<TifLoss> losses,
        List<TifReject> rejects) =>
        new(steps, errors, new List<TifVertex>(), new List<TifFace>(), rejects, losses, 0, 0, 0,
            false, true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");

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

    private static double DistToSeg(PqPoint p, PqPoint a, PqPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len2 = dx * dx + dy * dy;
        if (len2 <= 1e-24) return Math.Sqrt(Math.Pow(p.X - a.X, 2) + Math.Pow(p.Y - a.Y, 2));
        double t = Math.Max(0, Math.Min(1, ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2));
        return Math.Sqrt(Math.Pow(p.X - (a.X + t * dx), 2) + Math.Pow(p.Y - (a.Y + t * dy), 2));
    }
}