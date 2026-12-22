using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SeMode { VertexPick, XyQuery }

public sealed record SeSampleRequest(string Key, double X, double Y, int VertexIndex);

public sealed record SeRequest(
    string Revision,
    SurfaceDataset Dataset,
    bool IsSubdMesh,
    bool SubdCapabilityVerified,
    SeMode Mode,
    IReadOnlyList<SeSampleRequest> Samples,
    decimal UnitFactor,
    int DisplayDigits,
    string Datum,
    double LabelHeight,
    string LabelLayer);

public sealed record SeElevationSample(
    string Key, double X, double Y, double? RawZ, string DisplayValue,
    IReadOnlyList<int> FaceRefs, string Status, string Detail);

public sealed record SeLabelCandidate(string Key, double X, double Y, string Text, double Height, string Layer);

public sealed record SeResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<SeElevationSample> Samples,
    IReadOnlyList<SeLabelCandidate> Labels,
    string Provenance,
    string Receipt);

public static class SurfaceElevEngine
{
    private static string F(double v) => v.ToString("0.##########", CultureInfo.InvariantCulture);

    public static SeResult Run(SeRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 명시 필수.");
        var ds = req.Dataset;
        if (ds == null) errors.Add("SURFACE_REQUIRED: Surface 데이터셋 명시.");
        if (string.IsNullOrWhiteSpace(req.Datum)) errors.Add("DATUM_UNKNOWN: 수직 datum 명시 필수.");
        if (req.UnitFactor <= 0) errors.Add("UNIT_INVALID: 단위 인자 양수 명시.");
        if (req.DisplayDigits < 0 || req.DisplayDigits > 10) errors.Add("DIGITS_INVALID: 표시 자릿수 0~10.");
        if (req.LabelHeight <= 0) errors.Add("STYLE_INVALID: label 높이 양수 명시.");
        if (req.IsSubdMesh && !req.SubdCapabilityVerified)
            errors.Add("UNSUPPORTED_MESH: SubdMesh 능력 미검증 — 단일값 지형 간주 금지(거절).");
        if (errors.Count > 0) return Empty(steps, errors);
        var data = ds!;
        if (data.Revision != req.Revision)
            errors.Add($"REVISION_CONFLICT: 요청 revision '{req.Revision}' ≠ 데이터셋 '{data.Revision}'(동시 변경 쓰기 미적용).");
        if (errors.Count > 0) return Empty(steps, errors);

        var verts = data.Vertices ?? Array.Empty<TinVertex>();
        var faces = data.Faces ?? Array.Empty<TinTriangle>();
        var samplesIn = req.Samples ?? Array.Empty<SeSampleRequest>();
        if (verts.Count < 3) errors.Add("INVALID_TOPOLOGY: 정점 3개 미만.");
        if (samplesIn.Count == 0) errors.Add("SAMPLE_REQUIRED: 표본 위치 1건 이상 명시.");

        for (int i = 0; i < verts.Count; i++)
            if (!Finite(verts[i].X) || !Finite(verts[i].Y) || !Finite(verts[i].Z))
                errors.Add($"INVALID_TOPOLOGY: 정점 {i} 비유한 좌표.");
        for (int fi = 0; fi < faces.Count; fi++)
        {
            var f = faces[fi];
            if (f.A < 0 || f.B < 0 || f.C < 0 || f.A >= verts.Count || f.B >= verts.Count || f.C >= verts.Count)
                errors.Add($"INVALID_TOPOLOGY: 면 {fi} 인덱스 범위 위반.");
            else if (f.A == f.B || f.B == f.C || f.A == f.C)
                errors.Add($"INVALID_TOPOLOGY: 면 {fi} 반복 인덱스.");
            else
            {
                double area2 = Cross2(verts[f.A], verts[f.B], verts[f.C]);
                if (Math.Abs(area2) < 1e-12) errors.Add($"INVALID_TOPOLOGY: 면 {fi} 영投影 면적(퇴화 — 재삼각화 금지).");
            }
        }
        if (errors.Count > 0) return Empty(steps, errors);

        var results = new List<SeElevationSample>();
        var labels = new List<SeLabelCandidate>();
        foreach (var s in samplesIn)
        {
            if (req.Mode == SeMode.VertexPick)
            {
                if (s.VertexIndex < 0 || s.VertexIndex >= verts.Count)
                { results.Add(new SeElevationSample(s.Key, s.X, s.Y, null, "", Array.Empty<int>(), "INVALID_TOPOLOGY", "vertex 인덱스 범위 위반(실제 선택 vertex만).")); continue; }
                var v = verts[s.VertexIndex];
                if (!Finite(v.Z)) { results.Add(new SeElevationSample(s.Key, v.X, v.Y, null, "", Array.Empty<int>(), "NODATA", "vertex Z 비유한.")); continue; }
                string disp = Display(v.Z, req.UnitFactor, req.DisplayDigits);
                results.Add(new SeElevationSample(s.Key, v.X, v.Y, v.Z, disp, new[] { s.VertexIndex }, "OK", $"실제 선택 vertex {s.VertexIndex} Z(보간 없음)."));
                labels.Add(new SeLabelCandidate(s.Key, v.X, v.Y, disp, req.LabelHeight, req.LabelLayer));
            }
            else
            {
                bool inHole = false;
                foreach (var hole in data.Holes ?? Array.Empty<TinRing>())
                {
                    var ring = hole.VertexIndices;
                    if (ring.Count < 3) continue;
                    bool inside = false;
                    for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
                    {
                        var vi = verts[ring[i]]; var vj = verts[ring[j]];
                        if ((vi.Y > s.Y) != (vj.Y > s.Y)
                            && s.X < (vj.X - vi.X) * (s.Y - vi.Y) / (vj.Y - vi.Y) + vi.X)
                            inside = !inside;
                    }
                    if (inside) { inHole = true; break; }
                }
                if (inHole)
                { results.Add(new SeElevationSample(s.Key, s.X, s.Y, null, "", Array.Empty<int>(), "OUTSIDE", "명시 홀 내부 — 무표본(외삽/nearest 금지).")); continue; }
                var candidates = new List<(int fi, double z, double w0, double w1, double w2)>();
                for (int fi = 0; fi < faces.Count; fi++)
                {
                    var f = faces[fi];
                    var a = verts[f.A]; var b = verts[f.B]; var c = verts[f.C];
                    double d = Cross2(a, b, c);
                    if (Math.Abs(d) < 1e-12) continue;
                    double w0 = Cross2Pt(a, b, s.X, s.Y) / d;
                    double w1 = Cross2Pt(b, c, s.X, s.Y) / d;
                    double w2 = Cross2Pt(c, a, s.X, s.Y) / d;
                    const double eps = 1e-9;
                    if (w0 >= -eps && w1 >= -eps && w2 >= -eps)
                    {
                        double z = w0 * c.Z + w1 * a.Z + w2 * b.Z;
                        candidates.Add((fi, z, w0, w1, w2));
                    }
                }
                if (candidates.Count == 0)
                { results.Add(new SeElevationSample(s.Key, s.X, s.Y, null, "", Array.Empty<int>(), "OUTSIDE", "후보 면 없음 — 밖/홀 무표본(외삽/nearest 금지).")); continue; }
                var distinctZ = candidates.Select(c => Math.Round(c.z, 9)).Distinct().ToList();
                if (distinctZ.Count > 1)
                {
                    results.Add(new SeElevationSample(s.Key, s.X, s.Y, null, "",
                        candidates.Select(c => c.fi).ToArray(), "AMBIGUOUS_FACE",
                        $"수직/겹침 면 상이 z {distinctZ.Count}종 — 단일값 간주 금지(임의 선택/nearest 금지)."));
                    continue;
                }
                double zVal = candidates[0].z;
                string disp = Display(zVal, req.UnitFactor, req.DisplayDigits);
                results.Add(new SeElevationSample(s.Key, s.X, s.Y, zVal, disp,
                    candidates.Select(c => c.fi).Distinct().ToArray(), "OK",
                    $"barycentric 보간 · 후보 면 {candidates.Count}(동일 z 중복 제거)."));
                labels.Add(new SeLabelCandidate(s.Key, s.X, s.Y, disp, req.LabelHeight, req.LabelLayer));
            }
        }

        int okCount = results.Count(r => r.Status == "OK");
        steps.Add($"모드={req.Mode} · 표본 {results.Count}(OK {okCount}) · label 후보 {labels.Count} · 단위×{req.UnitFactor} digits={req.DisplayDigits} datum={req.Datum}.");
        steps.Add("검증: 유한 좌표·면 인덱스/반복·영投影 면적 거절·재삼각화 금지·정점/면 ID 보존.");
        steps.Add("label만 신규 후보·표면 불변·G-043 별도 ID(기본 바인딩 주장 없음).");

        return new SeResult(steps, errors, results, labels,
            BuildProvenance(req, data, results), BuildReceipt(req, data, results, labels.Count));
    }

    private static bool Finite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    private static double Cross2(TinVertex a, TinVertex b, TinVertex c)
        => (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
    private static double Cross2Pt(TinVertex a, TinVertex b, double px, double py)
        => (b.X - a.X) * (py - a.Y) - (b.Y - a.Y) * (px - a.X);

    private static string Display(double z, decimal unitFactor, int digits)
    {
        decimal v = (decimal)z * unitFactor;
        v = Math.Round(v, digits, MidpointRounding.AwayFromZero);
        return v.ToString("0." + new string('0', digits), CultureInfo.InvariantCulture);
    }

    private static string BuildProvenance(SeRequest req, SurfaceDataset ds, IReadOnlyList<SeElevationSample> results)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-006 SurfaceElev PROVENANCE]");
        sb.AppendLine($"revision={req.Revision} dataset_id={ds.Id} dataset_revision={ds.Revision}");
        sb.AppendLine($"mode={req.Mode} datum={req.Datum} unit_factor={req.UnitFactor} digits={req.DisplayDigits}");
        sb.AppendLine($"is_subd={req.IsSubdMesh} subd_verified={req.SubdCapabilityVerified}");
        sb.AppendLine($"vertices={ds.Vertices.Count} faces={ds.Faces.Count} (ID/인덱스 보존)");
        foreach (var r in results)
            sb.AppendLine($"표고점 {r.Key}: ({F(r.X)},{F(r.Y)}) raw_z={(r.RawZ.HasValue ? F(r.RawZ.Value) : "NULL")} display={r.DisplayValue} faces=[{string.Join(",", r.FaceRefs)}] {r.Status} {r.Detail}");
        sb.AppendLine("raw_z_preserved=TRUE");
        sb.AppendLine("surface_immutable=TRUE");
        sb.AppendLine("labels_only_new=TRUE");
        sb.AppendLine("retriangulation=FORBIDDEN");
        sb.AppendLine("nearest_substitute=FORBIDDEN");
        sb.AppendLine("vertical_overlap_single_value=FORBIDDEN");
        sb.AppendLine("g043_relation=SEPARATE_ID_NO_DEFAULT_BINDING");
        return sb.ToString();
    }

    private static SeResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족.");
        return new SeResult(steps, errors, Array.Empty<SeElevationSample>(), Array.Empty<SeLabelCandidate>(), "", "result=REFUSED");
    }

    private static string BuildReceipt(SeRequest req, SurfaceDataset ds, IReadOnlyList<SeElevationSample> results, int labels)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-006 SurfaceElev RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"dataset_id={ds.Id}");
        sb.AppendLine($"mode={req.Mode}");
        sb.AppendLine($"samples={results.Count}");
        sb.AppendLine($"ok={results.Count(r => r.Status == "OK")}");
        sb.AppendLine($"outside={results.Count(r => r.Status == "OUTSIDE")}");
        sb.AppendLine($"ambiguous={results.Count(r => r.Status == "AMBIGUOUS_FACE")}");
        sb.AppendLine($"labels={labels}");
        sb.AppendLine($"datum={req.Datum}");
        sb.AppendLine($"unit_factor={req.UnitFactor}");
        sb.AppendLine($"display_digits={req.DisplayDigits}");
        sb.AppendLine($"label_height={F(req.LabelHeight)} layer={req.LabelLayer}");
        sb.AppendLine("label_value_source=EXPLICIT_MODE (vertex=실제 선택/xy=barycentric)");
        sb.AppendLine("raw_z_preserved=TRUE");
        sb.AppendLine("surface_immutable=TRUE");
        sb.AppendLine("no_extrapolation=TRUE");
        sb.AppendLine("nearest_substitute=FORBIDDEN");
        sb.AppendLine("retriangulation=FORBIDDEN");
        sb.AppendLine("subd_single_value_terrain=FORBIDDEN");
        sb.AppendLine("g043_relation=SEPARATE_ID_NO_DEFAULT_BINDING");
        sb.AppendLine("surface_entity_query=SURFACE_ENTITY_DEFERRED (호스트 API 미검증·독립 CSV 경로)");
        return sb.ToString();
    }
}
