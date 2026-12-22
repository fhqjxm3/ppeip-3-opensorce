using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Xml.Linq;

namespace ppiep.Core;

public enum RoadViewMode { RoutePoint, ExportKml }
public enum ViewerPolicy { None, LaunchAfterVerify }
public enum KmlPointProfile { PlacemarkOnly, WithDescription }

public sealed record RoadPoint(string Id, double X, double Y, string? Description);

public sealed record WebRoadViewRequest(
    RoadViewMode Mode, IReadOnlyList<RoadPoint> Points, string Crs, GeodeticAxisOrder AxisOrder,
    string SourceRevision, string TargetPath, TargetConflictPolicy? Conflict,
    KmlPointProfile Profile, ViewerPolicy Viewer, string ViewerUrl);

public sealed record WrvLossEntry(string Kind, string Detail);

public sealed record WebRoadViewResult(
    IReadOnlyList<string> Errors, IReadOnlyList<WrvLossEntry> Losses,
    string MainPath, string MainReceipt, string ViewerReceipt, string Preview);

public static class WebRoadViewEngine
{
    private static readonly XNamespace Kml = "http://www.opengis.net/kml/2.2";

    public static WebRoadViewResult Plan(WebRoadViewRequest req) => Run(req, export: false, viewerLauncher: null);

        public static WebRoadViewResult Export(WebRoadViewRequest req, Action<string>? viewerLauncher) => Run(req, export: true, viewerLauncher);

    private static WebRoadViewResult Run(WebRoadViewRequest req, bool export, Action<string>? viewerLauncher)
    {
        req = req with { Points = req.Points ?? Array.Empty<RoadPoint>() };
        var errors = new List<string>();
        var losses = new List<WrvLossEntry>
        {
            new WrvLossEntry("MODE_ATTRIBUTION_UNCONFIRMED", "모드 귀속 원문 미확정 — 독립 모드 양립 구현(명세 한계 정직 기록)."),
            new WrvLossEntry("NO_AUTO_CONCURRENT", "동일 명령 자동 동시 실행 경로 부재 — 1회 호출 1모드(명세 불변식)."),
        };
        string empty = "";
        if (req.Points.Count == 0) errors.Add("선택 지점 0건 — NOT_APPLIED.");
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("SourceRevision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.Crs)) errors.Add("CRS_UNKNOWN: CRS 미선언 — 거절.");
        else if (req.Crs.Trim() != "EPSG:4326")
            errors.Add("CRS_UNVERIFIED: EPSG:4326 선언 항등만 지원 — 투영 계산 경로 부재(보수적 거절).");
        if (req.Points.Any(p => double.IsNaN(p.X) || double.IsNaN(p.Y) || double.IsInfinity(p.X) || double.IsInfinity(p.Y)))
            errors.Add("유한 좌표 필수 — NaN/Infinity 거절.");
        if (req.Mode == RoadViewMode.ExportKml)
        {
            if (string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("ExportKml — 대상 경로 명시 필수.");
            else if (!req.TargetPath.EndsWith(".kml", StringComparison.OrdinalIgnoreCase)) errors.Add("오도 확장자 금지 — .kml 필수.");
        }
        if (errors.Count > 0) return new WebRoadViewResult(errors, losses, empty, empty, empty, empty);

        if (req.AxisOrder == GeodeticAxisOrder.LatLon)
            losses.Add(new WrvLossEntry("AXIS_SWAP", "LatLon 선언 — 입력 X=lat,Y=lon → 출력 lon,lat 교환(명시 축 순서)."));
        losses.Add(new WrvLossEntry("CLIENT_VISUAL_NOT_GUARANTEED", "클라이언트(Google Earth/로드뷰) 시각적 동일성 미보장."));
        losses.Add(new WrvLossEntry("CRS_IDENTITY_ONLY", "EPSG:4326 항등만 — 좌표는 이미 출력 CRS(변환 경로 부재)."));

        string Coord(RoadPoint p)
        {
            double lon = req.AxisOrder == GeodeticAxisOrder.LonLat ? p.X : p.Y;
            double lat = req.AxisOrder == GeodeticAxisOrder.LonLat ? p.Y : p.X;
            return lon.ToString("R", CultureInfo.InvariantCulture) + "," + lat.ToString("R", CultureInfo.InvariantCulture);
        }

        if (req.Mode == RoadViewMode.RoutePoint)
        {
            string intent = $"ROUTE_POINT INTENT — 지점 {req.Points.Count}건 CRS={req.Crs} 축={req.AxisOrder} revision={req.SourceRevision} (웹 위치 표시 요청·외부 상태 미단정·원본불변)";
            string preview = string.Join("\n", req.Points.Take(10).Select(p => $"{p.Id}: {Coord(p)}"));
            if (!export) return new WebRoadViewResult(errors, losses, empty, empty, empty, preview);
            string viewerReceipt = ViewerStep(req, viewerLauncher, "ROUTE_POINT 의도 기록 완료");
            return new WebRoadViewResult(Array.Empty<string>(), losses, empty, intent, viewerReceipt, preview);
        }

        var doc = new XDocument(
            new XElement(Kml + "kml",
                new XElement(Kml + "Document",
                    new XElement(Kml + "name", "WebRoadView"),
                    req.Points.Select(p =>
                    {
                        var pm = new XElement(Kml + "Placemark",
                            new XElement(Kml + "name", p.Id),
                            new XElement(Kml + "Point", new XElement(Kml + "coordinates", Coord(p))));
                        if (req.Profile == KmlPointProfile.WithDescription)
                            pm.Add(new XElement(Kml + "description", p.Description ?? ""));
                        return pm;
                    }))));
        string xml = doc.Declaration + "\n" + doc.ToString();
        string kmlPreview = xml.Length > 800 ? xml.Substring(0, 800) : xml;
        if (!export) return new WebRoadViewResult(errors, losses, empty, empty, empty, kmlPreview);

        string mainPath = req.TargetPath;
        if (File.Exists(mainPath) && req.Conflict == null)
            return new WebRoadViewResult(new[] { $"STALE: 기존 대상 '{Path.GetFileName(mainPath)}' 존재 — SeparateName/Replace 명시 선택 필수." }, losses, empty, empty, empty, kmlPreview);
        if (req.Conflict == TargetConflictPolicy.SeparateName) mainPath = Separate(mainPath);

        var staging = mainPath + ".staging-" + Guid.NewGuid().ToString("N");
        try
        {
            File.WriteAllText(staging, xml, new UTF8Encoding(false));
            var read = XDocument.Load(staging);
            var pms = read.Descendants(Kml + "Placemark").ToList();
            if (pms.Count != req.Points.Count)
            {
                File.Delete(staging);
                return new WebRoadViewResult(new[] { $"재파싱 Placemark 수 불일치(예상 {req.Points.Count}·실제 {pms.Count}) — staging 폐기." }, losses, empty, empty, empty, kmlPreview);
            }
            for (int i = 0; i < pms.Count; i++)
            {
                string expected = Coord(req.Points[i]);
                string actual = pms[i].Element(Kml + "Point")?.Element(Kml + "coordinates")?.Value ?? "";
                if (actual != expected)
                {
                    File.Delete(staging);
                    return new WebRoadViewResult(new[] { $"재파싱 좌표 불일치({req.Points[i].Id}) — staging 폐기·대상 무변경." }, losses, empty, empty, empty, kmlPreview);
                }
            }
            string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(staging));
            if (File.Exists(mainPath)) File.Replace(staging, mainPath, null);
            else File.Move(staging, mainPath);
            if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(mainPath)) != hash)
                return new WebRoadViewResult(new[] { "UNKNOWN_EFFECT: 재읽기 해시 불일치 — 부분 효과 가능·자동 재시도 금지." }, losses, empty, empty, empty, kmlPreview);
        string receipt = $"KML VERIFIED SHA256={hash} placemarks={pms.Count} profile={req.Profile} 축={req.AxisOrder} 재파싱대조일치 원본 도면 유지";
            string viewerReceipt = ViewerStep(req, viewerLauncher, "KML 검산 완료");
            return new WebRoadViewResult(Array.Empty<string>(), losses, mainPath, receipt, viewerReceipt, empty);
        }
        catch (Exception e)
        {
            if (File.Exists(staging)) File.Delete(staging);
            return new WebRoadViewResult(new[] { "UNKNOWN_EFFECT: " + e.Message + " — staging 폐기·자동 재시도 금지." }, losses, empty, empty, empty, kmlPreview);
        }
    }

    private static string ViewerStep(WebRoadViewRequest req, Action<string>? launcher, string priorStage)
    {
        if (req.Viewer == ViewerPolicy.None)
            return "VIEWER_NOT_REQUESTED: 정책 None — 외부 앱 호출 없음(분리 원칙).";
        if (string.IsNullOrWhiteSpace(req.ViewerUrl))
            return "VIEWER_URL_MISSING: 명시 URL 부재 — 추측 URL 금지·의도 기록만(외부 상태 미단정).";
        if (launcher == null)
            return "VIEWER_LAUNCHER_ABSENT: 콜백 부재 — 실행 불가 기록(자동 재시도 금지).";
        try
        {
            launcher(req.ViewerUrl);
            return $"VIEWER_LAUNCH_ATTEMPTED: {priorStage} 후 별도 실행 시도 url={req.ViewerUrl} — 성공 단정 금지(외부 상태 미확인).";
        }
        catch (Exception e)
        {
            return $"VIEWER_LAUNCH_FAILED: {e.Message} — 실패 정직 기록·자동 재시도 금지(파일 효과는 보존).";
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
}
