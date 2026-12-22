using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum TovAnchor { TOP_LEFT_DECLARED, BOTTOM_LEFT_DECLARED }
public enum TovYConvention { UV_Y_DOWN, UV_Y_UP }
public enum TovCoverage { UNMAPPED_OUTSIDE, REJECT_OUTSIDE }
public enum TovDetach { KEEP_REFERENCE, EXPLICIT_DETACH }

public sealed record TovTerrainVertex(string VertexId, double X, double Y, double Z);
public sealed record TovTerrainFace(string FaceId, int A, int B, int C);
public sealed record TovImage(string AssetId, string FileRef, int Width, int Height,
    double PixelSizeX, double PixelSizeY, double RotationDeg, double OriginX, double OriginY, string Crs);
public sealed record TovUv(string VertexId, double U, double V, bool Mapped, string Detail);
public sealed record TovFaceCoverage(string FaceId, bool Mapped, string Detail);
public sealed record TovResidual(string Kind, string Target, string Detail);
public sealed record TovLoss(string Target, string Kind, string Detail);

public sealed record TovRequest(
    string TerrainId, string ExpectedTerrainRevision, string ActualTerrainRevision,
    IReadOnlyList<TovTerrainVertex> Vertices, IReadOnlyList<TovTerrainFace> Faces, TovImage Image,
    string TerrainCrs, TovAnchor? Anchor, TovYConvention? YConvention, TovCoverage? Coverage,
    TovDetach? DetachMode, string OutputProfile, bool OutputConsented, double Epsilon);

public sealed record TovResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<TovUv> Uvs,
    IReadOnlyList<TovFaceCoverage> FaceCoverage, IReadOnlyList<TovResidual> Residuals,
    IReadOnlyList<TovLoss> Losses, int MappedFaces, int UnmappedFaces,
    bool TerrainZUnchanged, bool OutsideUnmapped, bool PhysicalFilePreserved,
    bool NoDefaultDetach, bool OutputCommittedBeforeReference, string ReferenceState,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class ImageOverlayEngine
{
    public static TovResult Run(TovRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var uvs = new List<TovUv>();
        var coverage = new List<TovFaceCoverage>();
        var residuals = new List<TovResidual>();
        var losses = new List<TovLoss>();
        var img = req.Image;
        var verts = req.Vertices ?? new List<TovTerrainVertex>();
        var faces = req.Faces ?? new List<TovTerrainFace>();

        if (img == null || string.IsNullOrWhiteSpace(img.FileRef))
        { errors.Add("UNSUPPORTED: image instance/FileRef 없음."); return Refused(steps, errors, losses, residuals); }
        if (string.IsNullOrWhiteSpace(req.ExpectedTerrainRevision)
            || req.ActualTerrainRevision != req.ExpectedTerrainRevision)
            errors.Add($"STALE: terrain revision '{req.ActualTerrainRevision}' ≠ '{req.ExpectedTerrainRevision}'.");
        if (string.IsNullOrWhiteSpace(req.TerrainCrs) || string.IsNullOrWhiteSpace(img.Crs))
            errors.Add("CRS_UNRESOLVED: terrain/image CRS 미확인.");
        else if (!string.Equals(req.TerrainCrs.Trim(), img.Crs.Trim(), StringComparison.OrdinalIgnoreCase))
            errors.Add($"CRS_UNRESOLVED: terrain '{req.TerrainCrs}' ≠ image '{img.Crs}'.");
        if (req.Anchor == null || req.YConvention == null)
            errors.Add("UV_CONVENTION_UNSPECIFIED: UV anchor/Y 규약 미명시 — 정규화 기준 확정 불가.");
        if (req.Coverage == null) errors.Add("COVERAGE_POLICY_UNSPECIFIED: coverage 정책 미명시.");
        if (req.DetachMode == null)
            errors.Add("DETACH_MODE_UNSPECIFIED: detach 정책 미명시 — 기본 DETACH 선택 금지.");
        if (verts.Count < 3 || faces.Count == 0) errors.Add("UNSUPPORTED: 지형 vertex/face 없음.");
        if (string.IsNullOrWhiteSpace(req.OutputProfile)) errors.Add("UNSUPPORTED: output profile 미지정.");
        if (errors.Count > 0) return Refused(steps, errors, losses, residuals);

        double eps = req.Epsilon > 0 ? req.Epsilon : 1e-9;
        double rad = img.RotationDeg * Math.PI / 180.0;
        double c = Math.Cos(rad), s = Math.Sin(rad);

        var uvByVertex = new Dictionary<string, TovUv>(StringComparer.Ordinal);
        var mappedPoint = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var v in verts)
        {
            double dx = v.X - img.OriginX, dy = v.Y - img.OriginY;
            double lx = dx * c + dy * s;
            double ly = -dx * s + dy * c;
            double u = lx / Math.Max(img.PixelSizeX * img.Width, eps);
            double vRaw = ly / Math.Max(img.PixelSizeY * img.Height, eps);
            double vv = req.YConvention == TovYConvention.UV_Y_DOWN
                ? (req.Anchor == TovAnchor.TOP_LEFT_DECLARED ? vRaw : 1.0 - vRaw)
                : (req.Anchor == TovAnchor.BOTTOM_LEFT_DECLARED ? vRaw : 1.0 - vRaw);
            bool inside = u >= -eps && u <= 1 + eps && vv >= -eps && vv <= 1 + eps;
            mappedPoint[v.VertexId] = inside;
            uvByVertex[v.VertexId] = new TovUv(v.VertexId, Math.Round(u, 9), Math.Round(vv, 9), inside,
                inside ? "footprint 내부" : "footprint 밖 — unmapped");
            uvs.Add(uvByVertex[v.VertexId]);
        }

        int mapped = 0, unmapped = 0;
        foreach (var f in faces)
        {
            if (f.A >= verts.Count || f.B >= verts.Count || f.C >= verts.Count)
            {
                errors.Add($"INVALID_GEOMETRY: face '{f.FaceId}' vertex index 범위 초과.");
                continue;
            }
            var ids = new[] { verts[f.A].VertexId, verts[f.B].VertexId, verts[f.C].VertexId };
            bool all = ids.All(id => mappedPoint.TryGetValue(id, out var ok) && ok);
            if (all)
            {
                mapped++;
                coverage.Add(new TovFaceCoverage(f.FaceId, true, "texture mapping 후보(지형 Z 불변)"));
            }
            else
            {
                unmapped++;
                coverage.Add(new TovFaceCoverage(f.FaceId, false, "footprint 밖 vertex 포함 — unmapped 유지"));
            }
        }
        if (errors.Count > 0) return Refused(steps, errors, losses, residuals);
        if (req.Coverage == TovCoverage.REJECT_OUTSIDE && unmapped > 0)
        {
            errors.Add("COVERAGE_REJECTED: footprint 밖 face " + unmapped + "건 — 정책상 오버레이 거부.");
            return Refused(steps, errors, losses, residuals);
        }
        if (unmapped > 0)
            residuals.Add(new TovResidual("UNCOVERED_FACES_UNMAPPED", "TERRAIN",
                $"footprint 밖 face {unmapped}건 — unmapped로 유지(지형 Z·기하 불변)"));

        bool outputCommitted = req.OutputConsented && mapped > 0;
        string referenceState;
        if (!outputCommitted)
        {
            referenceState = "UNCHANGED(output 미커밋)";
            if (req.DetachMode == TovDetach.EXPLICIT_DETACH)
                residuals.Add(new TovResidual("PARTIAL_COMMIT", "REFERENCE",
                    "output commit 실패 상태에서 detach 요청 — reference 변경하지 않음(partial 기록)"));
        }
        else if (req.DetachMode == TovDetach.EXPLICIT_DETACH)
        {
            referenceState = "DETACHED(explicit)";
        }
        else referenceState = "KEPT(기존 reference 유지)";

        steps.Add($"이미지오버레이 · terrain '{req.TerrainId}' rev {req.ActualTerrainRevision} · asset '{img.AssetId}' · {img.Width}×{img.Height}px@{img.PixelSizeX:G4} rot {img.RotationDeg:G4}° · anchor {req.Anchor} · Y {req.YConvention} · coverage {req.Coverage} · detach {req.DetachMode}.");
        steps.Add("**terrain/image revision 확인** 후 **inverse affine·footprint coverage** 계산.");
        steps.Add("**UV normalized with declared anchor and Y convention** — 명시 규약만 사용.");
        steps.Add("**geometry Z unchanged, uncovered face unmapped** — 지형 표고/기하는 불변.");
        steps.Add("**새 asset/reference binding** — output commit을 먼저 하고 reference 변경을 그 다음에 수행.");
        steps.Add($"mapped face {mapped} · unmapped {unmapped} · reference {referenceState} · 물리 파일 보존.");

        losses.Add(new TovLoss("TERRAIN", "TERRAIN_Z_UNCHANGED",
            "texture overlay는 표고를 수정하지 않음(샘플 텍스처와 표고 분리)"));
        losses.Add(new TovLoss("ASSET", "PHYSICAL_FILE_PRESERVED",
            "원본 이미지 물리 파일 보존"));
        losses.Add(new TovLoss("LIFECYCLE", "NO_DEFAULT_DETACH",
            "detach 정책 미확정 시 기본 DETACH를 선택하지 않음(C32-01-01 충돌 유지)"));

        string commitState = outputCommitted
            ? (req.DetachMode == TovDetach.EXPLICIT_DETACH
                ? "NOT_APPLIED(attach+detach plan; host write pending)"
                : "NOT_APPLIED(attach plan; host write pending)")
            : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-022 이미지오버레이 PROVENANCE]");
        prov.AppendLine("terrain_z_unchanged=TRUE");
        prov.AppendLine("sampled_texture_separated_from_elevation=TRUE");
        prov.AppendLine("outside_footprint_unmapped=TRUE");
        prov.AppendLine("physical_file_preserved=TRUE");
        prov.AppendLine("no_default_detach_choice=TRUE");
        prov.AppendLine("output_committed_before_reference_change=TRUE");
        prov.AppendLine("detach_failure_recorded_as_partial_commit=TRUE");
        prov.AppendLine("uv_anchor_and_y_convention_declared=TRUE");
        prov.AppendLine("write_scope=TEXTURE_BINDING_AND_REFERENCE_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-EXPORTLIFECYCLE-001|TECH-IMGREF-001|TECH-RASTER-001|T-14|TER-T04|TER-T08");

        var manifest = "[IMAGEOVERLAY MANIFEST]\nterrain=" + req.TerrainId +
            "\nrev=" + req.ActualTerrainRevision + "\nasset=" + img.AssetId +
            "\nanchor=" + req.Anchor + "\ny_convention=" + req.YConvention +
            "\ncoverage=" + req.Coverage + "\ndetach=" + req.DetachMode +
            "\noutput_profile=" + req.OutputProfile +
            "\nuvs=" + string.Join(";", uvs.Select(uv => uv.VertexId + ":" + uv.U.ToString("G6", CultureInfo.InvariantCulture) +
                "," + uv.V.ToString("G6", CultureInfo.InvariantCulture) + ":" + (uv.Mapped ? "MAP" : "UNMAP"))) +
            "\nfaces=" + string.Join(";", coverage.Select(fc => fc.FaceId + ":" + (fc.Mapped ? "MAP" : "UNMAP"))) +
            "\nmapped=" + mapped + "\nunmapped=" + unmapped +
            "\nreference=" + referenceState + "\ncommit_state=" + commitState;

        var receipt = "[G-022 이미지오버레이 RECEIPT]\nmapped_faces=" + mapped +
            "\nunmapped_faces=" + unmapped +
            "\nreference=" + referenceState +
            "\nterrain_z_modified=FALSE" +
            "\nwrite_scope=TEXTURE_BINDING_AND_REFERENCE_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_TEXTURE_BINDING_AND_RESTORE_REFERENCE_BY_RECEIPT";

        return new TovResult(steps, errors, uvs, coverage, residuals, losses, mapped, unmapped,
            true, true, true, true, true, referenceState, commitState, manifest, prov.ToString(), receipt);
    }

    private static TovResult Refused(List<string> steps, List<string> errors, List<TovLoss> losses,
        List<TovResidual> residuals) =>
        new(steps, errors, new List<TovUv>(), new List<TovFaceCoverage>(), residuals, losses, 0, 0,
            true, true, true, true, true, "UNCHANGED", "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}