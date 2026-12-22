using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace ppiep.Core;

public enum KmlEntityKind { Point, Polyline, Arc, Circle }
public enum PolygonOption { AsLine, AsPolygon }
public enum DwgKmlAltitudeMode { TwoD, ClampToGround, Absolute }
public enum RingRole { None, Outer, Hole }

public sealed record KmlPt(double X, double Y, double? Z);

public sealed record DwgKmlEntity(
    string Id, string Owner, KmlEntityKind Kind, IReadOnlyList<KmlPt> Vertices, bool Closed,
    double CenterX, double CenterY, double Radius, double StartAngleDeg, double EndAngleDeg, RingRole Role);

public sealed record Dwg2KmlRequest(
    IReadOnlyList<DwgKmlEntity> Entities, string SourceCrs, GeodeticAxisOrder AxisOrder, string UnitToken,
    PolygonOption Polygon, double ChordError, int MaxSegments, int PrecisionDigits,
    DwgKmlAltitudeMode AltMode, string Datum, string SourceRevision,
    string TargetPath, TargetConflictPolicy? Conflict, ViewerPolicy Viewer, string ViewerUrl);

public sealed record D2KLoss(string Kind, string Detail);

public sealed record Dwg2KmlResult(
    IReadOnlyList<string> Errors, IReadOnlyList<D2KLoss> Losses,
    string MainPath, string MainReceipt, string ManifestPath, string ManifestReceipt,
    string ViewerReceipt, string Preview);

public static class Dwg2KmlEngine
{
    private static readonly XNamespace Kml = "http://www.opengis.net/kml/2.2";

    public static Dwg2KmlResult Plan(Dwg2KmlRequest req) => Run(req, export: false, viewerLauncher: null);
    public static Dwg2KmlResult Export(Dwg2KmlRequest req, Action<string>? viewerLauncher) => Run(req, export: true, viewerLauncher);

    private static Dwg2KmlResult Run(Dwg2KmlRequest req, bool export, Action<string>? viewerLauncher)
    {
        req = req with { Entities = req.Entities ?? Array.Empty<DwgKmlEntity>() };
        var errors = new List<string>();
        var losses = new List<D2KLoss>
        {
            new D2KLoss("XDATA_NOT_EXPORTED", "XData 미전송 — 지원 불가 손실 표기(명세)."),
            new D2KLoss("STYLE_NOT_EXPORTED", "CAD 스타일(색/선형/두께) 미전송 — 손실 표기."),
            new D2KLoss("NO_MANUFACTURER_EQUIVALENCE", "원본 제조사 동등성 주장 없음."),
            new D2KLoss("SELECTION_SCOPE_ONLY", "선택 밖 자료 전송 없음 — 파일만(외부 전송 경로 부재)."),
            new D2KLoss("CRS_IDENTITY_ONLY", "LC310606-CRS 부재 — EPSG:4326 항등만(투영 경로 부재)."),
            new D2KLoss("CLIENT_VISUAL_NOT_GUARANTEED", "Google Earth 실제 재열기 미검증 — 구조 검증까지."),
        };
        string empty = "";
        if (req.Entities.Count == 0) errors.Add("선택 객체 0건 — NOT_APPLIED.");
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("SourceRevision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.SourceCrs)) errors.Add("CRS_UNKNOWN: CRS 미선언 — 거절.");
        else if (req.SourceCrs.Trim() != "EPSG:4326") errors.Add("CRS_UNKNOWN: EPSG:4326 항등만 — 좌표 변환 위임 계약 부재(보수적 거절).");
        if (string.IsNullOrWhiteSpace(req.UnitToken)) errors.Add("단위 토큰 명시 필수.");
        if (req.PrecisionDigits < 0 || req.PrecisionDigits > 15) errors.Add("정밀도 0–15 명시.");
        if (req.ChordError <= 0) errors.Add("곡선 chord error 양수 명시.");
        if (req.MaxSegments < 2) errors.Add("분할 상한 2 이상 명시.");
        if (req.AltMode == DwgKmlAltitudeMode.Absolute && string.IsNullOrWhiteSpace(req.Datum))
            errors.Add("DATUM_UNKNOWN: 고도 기준 불명 — absolute 금지(명시 2D/clamp 또는 거부).");
        if (string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("대상 경로 명시 필수.");
        else if (!req.TargetPath.EndsWith(".kml", StringComparison.OrdinalIgnoreCase)) errors.Add("오도 확장자 금지 — .kml 필수.");
        if (errors.Count > 0) return new Dwg2KmlResult(errors, losses, empty, empty, empty, empty, empty, empty);
        if (req.AxisOrder == GeodeticAxisOrder.LatLon)
            losses.Add(new D2KLoss("AXIS_SWAP", "LatLon 선언 — X=lat,Y=lon → lon,lat 교환(직렬화 축 구별)."));

        double Q(double v) => Math.Round(v, req.PrecisionDigits);
        List<KmlPt> MapPts(IReadOnlyList<KmlPt> pts, string id)
        {
            var outp = new List<KmlPt>();
            foreach (var p in pts)
            {
                double lon = Q(req.AxisOrder == GeodeticAxisOrder.LonLat ? p.X : p.Y);
                double lat = Q(req.AxisOrder == GeodeticAxisOrder.LonLat ? p.Y : p.X);
                if (lon < -180 || lon > 180 || lat < -90 || lat > 90)
                    errors.Add($"좌표 범위 초과({id}: lon±180·lat±90) — 거절.");
                if (outp.Count > 0 && Math.Abs(lon - outp[outp.Count - 1].X) > 180)
                    errors.Add($"ANTIMERIDIAN_PROFILE_REQUIRED: {id} 경도 점프>180 — 처리 profile 부재·보류.");
                double? z = req.AltMode == DwgKmlAltitudeMode.TwoD ? null : p.Z;
                if (req.AltMode == DwgKmlAltitudeMode.TwoD && p.Z.HasValue)
                    losses.Add(new D2KLoss("ALTITUDE_OMITTED", $"{id}: 명시 2D — Z 생략."));
                if (req.AltMode == DwgKmlAltitudeMode.Absolute && !p.Z.HasValue)
                    errors.Add($"DATUM_UNKNOWN: {id} absolute 고도 값 부재 — 거절.");
                outp.Add(new KmlPt(lon, lat, z));
            }
            return outp;
        }

        List<KmlPt> Tessellate(DwgKmlEntity e, double spanDeg)
        {
            double r = e.Radius;
            if (r <= 0) { errors.Add($"UNSUPPORTED_GEOMETRY: {e.Id} 반지름 0 이하."); return new List<KmlPt>(); }
            double thetaMax = req.ChordError >= r ? Math.PI : 2 * Math.Acos(1 - req.ChordError / r);
            double spanRad = spanDeg * Math.PI / 180.0;
            int n = (int)Math.Ceiling(spanRad / thetaMax);
            if (n < 2) n = 2;
            if (n > req.MaxSegments)
            { errors.Add($"UNSUPPORTED_GEOMETRY: {e.Id} 곡선 분할 {n} > 상한 {req.MaxSegments} — 오차·상한 동시 만족 불가·보수적 거절(자동 완화 금지)."); return new List<KmlPt>(); }
            losses.Add(new D2KLoss("CURVE_APPROXIMATED", $"{e.Id}: {n}분할 · chord error ≤ {req.ChordError.ToString("R", CultureInfo.InvariantCulture)}{req.UnitToken}(근사 손실)."));
            var pts = new List<KmlPt>();
            double start = e.StartAngleDeg * Math.PI / 180.0;
            for (int i = 0; i <= n; i++)
            {
                double ang = start + spanRad * i / n;
                pts.Add(new KmlPt(e.CenterX + r * Math.Cos(ang), e.CenterY + r * Math.Sin(ang), e.Vertices.Count > 0 ? e.Vertices[0].Z : null));
            }
            return pts;
        }

        var features = new List<(string Id, string Owner, string Kind, List<KmlPt> Pts, bool CloseRing)>();
        var polygons = new List<(string Id, string Owner, List<KmlPt> Outer, List<(string Id, List<KmlPt> Pts)> Holes)>();
        (string Id, string Owner, List<KmlPt> Outer, List<(string, List<KmlPt>)> Holes)? currentPoly = null;

        void FlushPoly()
        {
            if (currentPoly.HasValue) polygons.Add(currentPoly.Value);
            currentPoly = null;
        }

        foreach (var e in req.Entities)
        {
            List<KmlPt> raw;
            switch (e.Kind)
            {
                case KmlEntityKind.Point:
                    if (e.Vertices.Count != 1) { errors.Add($"UNSUPPORTED_GEOMETRY: {e.Id} Point 정점 1개 필수."); continue; }
                    raw = e.Vertices.ToList(); break;
                case KmlEntityKind.Polyline:
                    if (e.Vertices.Count < 2) { errors.Add($"UNSUPPORTED_GEOMETRY: {e.Id} Polyline 정점 2개 이상."); continue; }
                    raw = e.Vertices.ToList(); break;
                case KmlEntityKind.Arc:
                    double span = e.EndAngleDeg - e.StartAngleDeg;
                    if (span <= 0) span += 360;
                    raw = Tessellate(e, span); break;
                case KmlEntityKind.Circle:
                    raw = Tessellate(e, 360); break;
                default: errors.Add($"UNSUPPORTED_GEOMETRY: {e.Id} 미지원 종류."); continue;
            }
            if (errors.Count > 0) continue;
            var pts = MapPts(raw, e.Id);
            if (errors.Count > 0) continue;
            bool isClosedShape = e.Closed || e.Kind == KmlEntityKind.Circle;
            if (e.Role == RingRole.Hole)
            {
                if (!isClosedShape || req.Polygon != PolygonOption.AsPolygon)
                { errors.Add($"INVALID_RING: {e.Id} Hole role — 닫힌 형상+AsPolygon 시만 유효."); continue; }
                if (!currentPoly.HasValue)
                { errors.Add($"INVALID_RING: {e.Id} Hole — 직전 Outer 부재(hole role 순서 위반)."); continue; }
                var ring = CloseRing(pts, e.Id);
                if (ring == null) continue;
                if (!PointInPolygon(ring[0], currentPoly.Value.Outer))
                { errors.Add($"INVALID_RING: {e.Id} Hole이 Outer 외부 — 거절."); continue; }
                var cp = currentPoly.Value;
                cp.Holes.Add((e.Id, ring));
                currentPoly = cp;
                continue;
            }
            if (e.Role == RingRole.Outer && req.Polygon == PolygonOption.AsPolygon && !isClosedShape)
            { errors.Add($"INVALID_RING: {e.Id} 열린선 AsPolygon 명시 — 자동 폐합 금지·거절."); continue; }
            if (isClosedShape && req.Polygon == PolygonOption.AsPolygon && (e.Role == RingRole.Outer || e.Kind == KmlEntityKind.Circle))
            {
                FlushPoly();
                var ring = CloseRing(pts, e.Id);
                if (ring == null) continue;
                currentPoly = (e.Id, e.Owner, ring, new List<(string, List<KmlPt>)>());
                continue;
            }
            FlushPoly();
            if (isClosedShape && req.Polygon == PolygonOption.AsLine)
                losses.Add(new D2KLoss("CLOSED_AS_LINE", $"{e.Id}: 닫힌 형상 AsLine — 자동 폐합 금지(정점 그대로 LineString)."));
            if (e.Kind == KmlEntityKind.Point) features.Add((e.Id, e.Owner, "Point", pts, false));
            else features.Add((e.Id, e.Owner, "LineString", pts, false));
        }
        FlushPoly();
        if (errors.Count > 0) return new Dwg2KmlResult(errors, losses, empty, empty, empty, empty, empty, empty);
        if (features.Count == 0 && polygons.Count == 0)
            return new Dwg2KmlResult(new[] { "유효 feature 0건 — NOT_APPLIED." }, losses, empty, empty, empty, empty, empty, empty);

        string CoordStr(List<KmlPt> pts) => string.Join(" ", pts.Select(p =>
            p.X.ToString("R", CultureInfo.InvariantCulture) + "," + p.Y.ToString("R", CultureInfo.InvariantCulture)
            + (p.Z.HasValue ? "," + p.Z.Value.ToString("R", CultureInfo.InvariantCulture) : "")));
        XElement AltElem() => req.AltMode == DwgKmlAltitudeMode.ClampToGround ? new XElement(Kml + "altitudeMode", "clampToGround")
            : req.AltMode == DwgKmlAltitudeMode.Absolute ? new XElement(Kml + "altitudeMode", "absolute") : null!;
        var placemarks = new List<XElement>();
        var mapLines = new List<string> { "FeatureId,Owner,Geometry,Parts,Rings" };
        foreach (var f in features)
        {
            XElement geom = f.Kind == "Point"
                ? new XElement(Kml + "Point", AltElem()!, new XElement(Kml + "coordinates", CoordStr(f.Pts)))
                : new XElement(Kml + "LineString", AltElem()!, new XElement(Kml + "coordinates", CoordStr(f.Pts)));
            placemarks.Add(new XElement(Kml + "Placemark",
                new XElement(Kml + "name", f.Id), new XElement(Kml + "description", f.Owner), geom));
            mapLines.Add($"{f.Id},{f.Owner},{f.Kind},1,0");
        }
        foreach (var pg in polygons)
        {
            var poly = new XElement(Kml + "Polygon", AltElem()!,
                new XElement(Kml + "outerBoundaryIs", new XElement(Kml + "LinearRing", new XElement(Kml + "coordinates", CoordStr(pg.Outer)))));
            foreach (var h in pg.Holes)
                poly.Add(new XElement(Kml + "innerBoundaryIs", new XElement(Kml + "LinearRing", new XElement(Kml + "coordinates", CoordStr(h.Pts)))));
            placemarks.Add(new XElement(Kml + "Placemark",
                new XElement(Kml + "name", pg.Id), new XElement(Kml + "description", pg.Owner), poly));
            mapLines.Add($"{pg.Id},{pg.Owner},Polygon,1,{1 + pg.Holes.Count}");
            foreach (var h in pg.Holes) mapLines.Add($"{h.Id},{pg.Owner},HoleRing,0,1");
        }
        var doc = new XDocument(new XElement(Kml + "kml", new XElement(Kml + "Document",
            new XElement(Kml + "name", "DWG2Kml"), placemarks)));
        string xml = doc.Declaration + "\n" + doc.ToString();
        string preview = $"features {features.Count} · polygons {polygons.Count} · holes {polygons.Sum(p => p.Holes.Count)}\n"
            + (xml.Length > 600 ? xml.Substring(0, 600) : xml);
        if (!export) return new Dwg2KmlResult(errors, losses, empty, empty, empty, empty, empty, preview);

        string mainPath = req.TargetPath;
        string manifestPath = mainPath + ".manifest.csv";
        foreach (string t in new[] { mainPath, manifestPath })
            if (File.Exists(t) && req.Conflict == null)
                return new Dwg2KmlResult(new[] { $"OUTPUT_COLLISION: 기존 대상 '{Path.GetFileName(t)}' 존재 — SeparateName/Replace 명시 선택 필수." }, losses, empty, empty, empty, empty, empty, preview);
        if (req.Conflict == TargetConflictPolicy.SeparateName)
        {
            mainPath = Separate(mainPath);
            manifestPath = Separate(manifestPath);
        }
        var staging = mainPath + ".staging-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(staging, xml, new UTF8Encoding(false));
            var read = XDocument.Load(staging);
            int pmCount = read.Descendants(Kml + "Placemark").Count();
            int expectedPm = features.Count + polygons.Count;
            if (pmCount != expectedPm)
            {
                File.Delete(staging);
                return new Dwg2KmlResult(new[] { $"ROUNDTRIP_ERROR: Placemark 수 불일치(예상 {expectedPm}·실제 {pmCount}) — staging 폐기." }, losses, empty, empty, empty, empty, empty, preview);
            }
            int ringCount = read.Descendants(Kml + "LinearRing").Count();
            int expectedRings = polygons.Count + polygons.Sum(p => p.Holes.Count);
            if (ringCount != expectedRings)
            {
                File.Delete(staging);
                return new Dwg2KmlResult(new[] { $"ROUNDTRIP_ERROR: LinearRing 수 불일치 — staging 폐기." }, losses, empty, empty, empty, empty, empty, preview);
            }
            string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(staging));
            if (File.Exists(mainPath)) File.Replace(staging, mainPath, null);
            else File.Move(staging, mainPath);
            if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(mainPath)) != hash)
                return new Dwg2KmlResult(new[] { "ROUNDTRIP_ERROR: 재읽기 해시 불일치 — 부분 효과 보존·자동 재시도 금지." }, losses, empty, empty, empty, empty, empty, preview);
            string manifestText = string.Join("\n", mapLines) + $"\n#revision={req.SourceRevision}\n#crs={req.SourceCrs}\n#DWG불변\n#검증=좌표범위·양자화·ring폐합·hole내부·항자오선\n";
            string manifestHash = WriteAtomic(manifestPath, Encoding.UTF8.GetBytes(manifestText));
            string receipt = $"KML VERIFIED SHA256={hash} placemarks={pmCount} rings={ringCount} 정밀도={req.PrecisionDigits} 재파싱대조일치 DWG불변";
            string viewerReceipt = ViewerStep(req, viewerLauncher);
            return new Dwg2KmlResult(Array.Empty<string>(), losses, mainPath, receipt, manifestPath, $"MANIFEST VERIFIED SHA256={manifestHash}", viewerReceipt, empty);
        }
        catch (Exception e)
        {
            if (File.Exists(staging)) File.Delete(staging);
            return new Dwg2KmlResult(new[] { "ROUNDTRIP_ERROR: " + e.Message + " — staging 폐기·자동 재시도 금지." }, losses, empty, empty, empty, empty, empty, preview);
        }
    }

    private static List<KmlPt>? CloseRing(List<KmlPt> pts, string id)
    {
        var ring = pts.ToList();
        if (ring.Count < 3) return null;
        if (ring[0].X != ring[ring.Count - 1].X || ring[0].Y != ring[ring.Count - 1].Y)
            ring.Add(ring[0]);
        if (ring.Count < 4) return null;
        double area = 0;
        for (int i = 0; i < ring.Count - 1; i++)
            area += ring[i].X * ring[i + 1].Y - ring[i + 1].X * ring[i].Y;
        if (Math.Abs(area) < 1e-12) return null;
        return ring;
    }

    private static bool PointInPolygon(KmlPt p, List<KmlPt> ring)
    {
        bool inside = false;
        for (int i = 0, j = ring.Count - 1; i < ring.Count; j = i++)
        {
            if ((ring[i].Y > p.Y) != (ring[j].Y > p.Y)
                && p.X < (ring[j].X - ring[i].X) * (p.Y - ring[i].Y) / (ring[j].Y - ring[i].Y) + ring[i].X)
                inside = !inside;
        }
        return inside;
    }

    private static string ViewerStep(Dwg2KmlRequest req, Action<string>? launcher)
    {
        if (req.Viewer == ViewerPolicy.None) return "VIEWER_NOT_REQUESTED: 정책 None — 외부 앱 호출 없음(분리 원칙).";
        if (string.IsNullOrWhiteSpace(req.ViewerUrl)) return "VIEWER_URL_MISSING: 명시 URL 부재 — 추측 금지·의도 기록만.";
        if (launcher == null) return "VIEWER_LAUNCHER_ABSENT: 콜백 부재 — 실행 불가 기록.";
        try
        {
            launcher(req.ViewerUrl);
            return $"VIEWER_LAUNCH_ATTEMPTED: 공개 후 별도 시도 url={req.ViewerUrl} — 성공 단정 금지(외부 상태).";
        }
        catch (Exception e)
        {
            return $"VIEWER_LAUNCH_FAILED: {e.Message} — 정직 기록·자동 재시도 금지(정상 파일 미삭제).";
        }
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
}