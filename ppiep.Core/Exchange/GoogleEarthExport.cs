using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml.Linq;

namespace ppiep.Core;

public enum GeodeticAxisOrder { LonLat, LatLon }

public enum KmlAltitudeMode { ClampToGround, RelativeToGround, Absolute }

public enum HeightSemantics { Unspecified, RelativeOffset, AbsoluteEllipsoidal }

public enum TinMeshPolicy { BoundaryOnly, TrianglesToo }

public enum TinExtrusionPolicy { None, PolygonExtrude, ExteriorWallCandidate }

public sealed record TinVertex(double X, double Y, double Z);

public sealed record TinRing(string Name, IReadOnlyList<int> VertexIndices);

public sealed record TinTriangle(int A, int B, int C);

public sealed record TinDataset(string Id, string Revision, IReadOnlyList<TinVertex> Vertices, IReadOnlyList<TinRing> Rings, IReadOnlyList<TinTriangle> Triangles);

public sealed record GoogleEarthRequest(
    TinDataset Dataset, string CrsToken, GeodeticAxisOrder AxisOrder,
    KmlAltitudeMode AltitudeMode, HeightSemantics HeightSemantics,
    string VerticalReference, double? BaseElevation,
    double Opacity, string ColorRgb, TinMeshPolicy MeshPolicy, TinExtrusionPolicy ExtrusionPolicy,
    string TargetPath, TargetConflictPolicy? ConflictPolicy);

public sealed record GeLossEntry(string Kind, string Detail);

public sealed record GoogleEarthPlan(
    IReadOnlyList<string> Errors, IReadOnlyList<GeLossEntry> Losses, string KmlPreview);

public sealed record GoogleEarthResult(
    IReadOnlyList<string> Errors, IReadOnlyList<GeLossEntry> Losses,
    string KmlPath, string ManifestPath, string KmlReceipt, string ManifestReceipt);

public static class GoogleEarthExportEngine
{
    private static string Inv(double v) => v.ToString("R", CultureInfo.InvariantCulture);

        public static GoogleEarthPlan Plan(GoogleEarthRequest req)
    {
        var errors = new List<string>();
        var losses = new List<GeLossEntry>();
        if (string.IsNullOrWhiteSpace(req.Dataset.Revision)) errors.Add("STALE: TIN revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("UNKNOWN_EFFECT: 대상 경로 명시 필수.");
        if (req.Dataset.Vertices.Count == 0 || req.Dataset.Rings.Count == 0)
            errors.Add("UNKNOWN_EFFECT: 꼭짓점/링 0건.");
        if (req.CrsToken != "EPSG:4326")
            errors.Add($"UNKNOWN_CRS: CRS '{req.CrsToken}' — 지리 출력 차단(투영 변환 미확정·계산 경로 부재). EPSG:4326 선언만 항등 통과.");
        if (req.AxisOrder == GeodeticAxisOrder.LatLon)
            losses.Add(new GeLossEntry("AXIS_SWAP", "LatLon 선언 — lon/lat 교환 적용(명시 축 순서)."));
        string altMode = req.AltitudeMode switch
        {
            KmlAltitudeMode.ClampToGround => "clampToGround",
            KmlAltitudeMode.RelativeToGround => "relativeToGround",
            _ => "absolute",
        };
        if (req.AltitudeMode == KmlAltitudeMode.RelativeToGround)
        {
            if (req.HeightSemantics != HeightSemantics.RelativeOffset || req.BaseElevation == null)
                errors.Add("UNSUPPORTED: relativeToGround는 HeightSemantics.RelativeOffset+명시 BaseElevation 필수 — 원래 절대 Z를 상대 오프셋으로 사용 금지.");
        }
        if (req.AltitudeMode == KmlAltitudeMode.Absolute)
        {
            if (req.HeightSemantics != HeightSemantics.AbsoluteEllipsoidal || req.VerticalReference != "WGS84-Ellipsoidal")
                errors.Add("NO_ABSOLUTE_HEIGHT_CLAIM: absolute는 AbsoluteEllipsoidal+WGS84-Ellipsoidal 선언 필수 — 미확정 수직 변환은 절대 고도 주장 차단.");
        }
        if (req.Opacity < 0 || req.Opacity > 1) errors.Add("UNSUPPORTED: opacity 0–1 명시 필수.");
        if (req.ColorRgb.Length != 6 || !req.ColorRgb.All(Uri.IsHexDigit))
            errors.Add("UNSUPPORTED: ColorRgb RRGGBB 6hex 명시 필수.");
        foreach (var ring in req.Dataset.Rings)
        {
            if (ring.VertexIndices.Count < 3)
                errors.Add($"UNSUPPORTED: 링 '{ring.Name}' 꼭짓점 3개 미만.");
            foreach (int idx in ring.VertexIndices)
                if (idx < 0 || idx >= req.Dataset.Vertices.Count)
                    errors.Add($"STALE: 링 '{ring.Name}' 인덱스 {idx} 범위 밖.");
        }
        foreach (var tri in req.Dataset.Triangles)
            if (tri.A < 0 || tri.A >= req.Dataset.Vertices.Count || tri.B < 0 || tri.B >= req.Dataset.Vertices.Count || tri.C < 0 || tri.C >= req.Dataset.Vertices.Count)
                errors.Add("STALE: 삼각형 인덱스 범위 밖.");
        if (errors.Count > 0)
            return new GoogleEarthPlan(errors, losses, "");
        losses.Add(new GeLossEntry("CLIENT_VISUAL_NOT_GUARANTEED", "클라이언트(Google Earth) 시각적 동일성 미보장 — 명세 불변식."));
        losses.Add(new GeLossEntry("CONTRACT_ABSENT", "TECH-KML-001·TECH-TIN-001·LC310606-CRS 원문 부재 — 구조 자체 검증으로 대체(정직 기록)."));
        if (req.MeshPolicy == TinMeshPolicy.BoundaryOnly && req.Dataset.Triangles.Count > 0)
            losses.Add(new GeLossEntry("TRIANGLES_OMITTED", $"BoundaryOnly — 삼각형 {req.Dataset.Triangles.Count}건 생략(명시 정책)."));
        if (req.ExtrusionPolicy == TinExtrusionPolicy.ExteriorWallCandidate)
            losses.Add(new GeLossEntry("CANDIDATE_EXTERIOR_WALL", "외벽은 독립 후보 Placemark — polygon extrusion과 분리(병합 금지)."));
        string kml = BuildKml(req, altMode, losses);
        try
        {
            var doc = XDocument.Parse(kml);
            var ns = XNamespace.Get("http://www.opengis.net/kml/2.2");
            foreach (var ring in doc.Descendants(ns + "LinearRing"))
            {
                var coords = ring.Element(ns + "coordinates")?.Value.Trim() ?? "";
                int count = coords.Split(new[] { ' ', '\n', '\r', '\t' }, StringSplitOptions.RemoveEmptyEntries).Length;
                if (count < 4) errors.Add($"UNKNOWN_EFFECT: 링 좌표 {count}개(폐쇄 링 4개 미만) — 구조 검증 실패.");
            }
        }
        catch (Exception ex) { errors.Add("UNKNOWN_EFFECT: KML 파싱 왕복 실패 — " + ex.Message); }
        return new GoogleEarthPlan(errors, losses, kml);
    }

        public static GoogleEarthResult Export(GoogleEarthRequest req)
    {
        var plan = Plan(req);
        if (plan.Errors.Count > 0)
            return new GoogleEarthResult(plan.Errors, plan.Losses, "", "", "", "");
        string kmlTarget = req.TargetPath;
        string manifestTarget = req.TargetPath + ".manifest.txt";
        foreach (string t in new[] { kmlTarget, manifestTarget })
        {
            if (File.Exists(t) && req.ConflictPolicy == null)
            {
                var errs = new List<string>(plan.Errors) { $"STALE: 기존 대상 '{Path.GetFileName(t)}' 존재 — SeparateName/Replace 명시 선택 필수." };
                return new GoogleEarthResult(errs, plan.Losses, "", "", "", "");
            }
        }
        if (req.ConflictPolicy == TargetConflictPolicy.SeparateName)
        {
            kmlTarget = Separate(kmlTarget);
            manifestTarget = kmlTarget + ".manifest.txt";
            if (File.Exists(manifestTarget)) manifestTarget = Separate(manifestTarget);
        }
        string manifestText = string.Join("\n", plan.Losses.Select(l => $"{l.Kind}|{l.Detail}")) +
            $"\nREVISION|{req.Dataset.Revision}\nTIN불변|원본 지형 보존\n";
        string kmlHash = WriteAtomic(kmlTarget, System.Text.Encoding.UTF8.GetBytes(plan.KmlPreview));
        string manifestHash = WriteAtomic(manifestTarget, System.Text.Encoding.UTF8.GetBytes(manifestText));
        string kmlReceipt = $"FILE|kml| rings={req.Dataset.Rings.Count}|altMode={req.AltitudeMode}|crs={req.CrsToken}|axis={req.AxisOrder}|돌출={req.ExtrusionPolicy}|readback해시일치|sha256={kmlHash.Substring(0, 16)}|TIN불변";
        string manifestReceipt = $"FILE|manifest|손실={plan.Losses.Count}|readback해시일치|sha256={manifestHash.Substring(0, 16)}";
        return new GoogleEarthResult(plan.Errors, plan.Losses, kmlTarget, manifestTarget, kmlReceipt, manifestReceipt);
    }

    private static string Separate(string path)
    {
        string dir = Path.GetDirectoryName(path) ?? ".";
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        int n = 1;
        string candidate;
        do { candidate = Path.Combine(dir, $"{name}-{n}{ext}"); n++; } while (File.Exists(candidate));
        return candidate;
    }

    private static string WriteAtomic(string target, byte[] bytes)
    {
        string staging = target + ".staging-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(staging, bytes);
        string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(staging));
        if (hash != SwmmSnapshotParser.Sha256Hex(bytes))
        {
            File.Delete(staging);
            throw new IOException("스테이징 다시 읽기 해시 불일치 — 폐기.");
        }
        if (File.Exists(target)) File.Replace(staging, target, null);
        else File.Move(staging, target);
        return SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target));
    }

    private static string BuildKml(GoogleEarthRequest req, string altMode, List<GeLossEntry> losses)
    {
        var ns = XNamespace.Get("http://www.opengis.net/kml/2.2");
        int alpha = (int)Math.Round(req.Opacity * 255);
        string r = req.ColorRgb.Substring(0, 2), g = req.ColorRgb.Substring(2, 2), b = req.ColorRgb.Substring(4, 2);
        string kmlColor = $"{alpha:X2}{b}{g}{r}";
        int extrude = req.ExtrusionPolicy == TinExtrusionPolicy.PolygonExtrude ? 1 : 0;
        var doc = new XElement(ns + "kml",
            new XElement(ns + "Document",
                new XElement(ns + "name", req.Dataset.Id),
                new XElement(ns + "Style", new XAttribute("id", "terrainStyle"),
                    new XElement(ns + "LineStyle", new XElement(ns + "color", kmlColor)),
                    new XElement(ns + "PolyStyle",
                        new XElement(ns + "color", kmlColor),
                        new XElement(ns + "extrude", extrude)))));
        var document = doc.Element(ns + "Document")!;
        foreach (var ring in req.Dataset.Rings)
        {
            var indices = ring.VertexIndices.ToList();
            if (indices[0] != indices[indices.Count - 1])
            {
                indices.Add(indices[0]);
                losses.Add(new GeLossEntry("RING_CLOSED", $"링 '{ring.Name}' 미폐쇄 — 첫 꼭짓점 추가 폐쇄."));
            }
            var coords = string.Join(" ", indices.Select(i => Coord(req, req.Dataset.Vertices[i])));
            document.Add(new XElement(ns + "Placemark",
                new XElement(ns + "name", ring.Name),
                new XElement(ns + "styleUrl", "#terrainStyle"),
                new XElement(ns + "Polygon",
                    new XElement(ns + "altitudeMode", altMode),
                    new XElement(ns + "extrude", extrude),
                    new XElement(ns + "outerBoundaryIs",
                        new XElement(ns + "LinearRing", new XElement(ns + "coordinates", coords))))));
            if (req.ExtrusionPolicy == TinExtrusionPolicy.ExteriorWallCandidate)
            {
                document.Add(new XElement(ns + "Placemark",
                    new XElement(ns + "name", ring.Name + "-외벽후보"),
                    new XElement(ns + "description", "CANDIDATE_EXTERIOR_WALL — 독립 후보, polygon extrusion과 분리."),
                    new XElement(ns + "styleUrl", "#terrainStyle"),
                    new XElement(ns + "Polygon",
                        new XElement(ns + "altitudeMode", altMode),
                        new XElement(ns + "extrude", 1),
                        new XElement(ns + "outerBoundaryIs",
                            new XElement(ns + "LinearRing", new XElement(ns + "coordinates", coords))))));
            }
        }
        if (req.MeshPolicy == TinMeshPolicy.TrianglesToo)
        {
            int ti = 0;
            foreach (var tri in req.Dataset.Triangles)
            {
                var idx = new[] { tri.A, tri.B, tri.C, tri.A };
                var coords = string.Join(" ", idx.Select(i => Coord(req, req.Dataset.Vertices[i])));
                document.Add(new XElement(ns + "Placemark",
                    new XElement(ns + "name", $"tri-{ti++}"),
                    new XElement(ns + "styleUrl", "#terrainStyle"),
                    new XElement(ns + "Polygon",
                        new XElement(ns + "altitudeMode", altMode),
                        new XElement(ns + "outerBoundaryIs",
                            new XElement(ns + "LinearRing", new XElement(ns + "coordinates", coords))))));
            }
        }
        return doc.ToString();
    }

    private static string Coord(GoogleEarthRequest req, TinVertex v)
    {
        double lon = req.AxisOrder == GeodeticAxisOrder.LonLat ? v.X : v.Y;
        double lat = req.AxisOrder == GeodeticAxisOrder.LonLat ? v.Y : v.X;
        if (req.AltitudeMode == KmlAltitudeMode.ClampToGround)
            return $"{Inv(lon)},{Inv(lat)}";
        double alt = req.AltitudeMode == KmlAltitudeMode.RelativeToGround
            ? v.Z - req.BaseElevation!.Value
            : v.Z;
        return $"{Inv(lon)},{Inv(lat)},{Inv(alt)}";
    }

        public static TinDataset ParseCsv(string id, string revision, string csv)
    {
        var vertices = new List<TinVertex>();
        var rings = new List<TinRing>();
        var triangles = new List<TinTriangle>();
        foreach (var raw in csv.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith("#")) continue;
            var parts = line.Split(',');
            if (parts[0] == "V" && parts.Length >= 4)
                vertices.Add(new TinVertex(double.Parse(parts[1], CultureInfo.InvariantCulture), double.Parse(parts[2], CultureInfo.InvariantCulture), double.Parse(parts[3], CultureInfo.InvariantCulture)));
            else if (parts[0] == "R" && parts.Length >= 5)
                rings.Add(new TinRing(parts[1], parts.Skip(2).Select(p => int.Parse(p, CultureInfo.InvariantCulture)).ToList()));
            else if (parts[0] == "T" && parts.Length >= 4)
                triangles.Add(new TinTriangle(int.Parse(parts[1]), int.Parse(parts[2]), int.Parse(parts[3])));
            else throw new FormatException($"CSV 라인 형식 오류(V/R/T): '{line}'");
        }
        return new TinDataset(id, revision, vertices, rings, triangles);
    }
}