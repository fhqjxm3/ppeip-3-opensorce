using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum GeoMapProvider { VWorld, Kakao, Naver, Google }
public enum GeoMapOperation { MapDisplay, MapCapture, TileMerge, FeatureQuery, ElevationQuery, AddressQuery, KmlDisplay, InpDisplay }
public enum GeoMapRights { DisplayOnly, Capture, OfflineMerge }
public enum GeoMapAxisOrder { LonLat, LatLon }
public enum GeoMapSampleStatus { Valid, Missing, Error }
public enum GeoMapFetchStatus { NotAttempted, AttemptedUnknown, Refused }

public sealed record GeoMapCrsContext(
    string ScreenCrs, string QueryCrs, GeoMapAxisOrder AxisOrder,
    string VerticalDatum, string DrawingUnit);

public sealed record GeoMapExtent(double MinLon, double MinLat, double MaxLon, double MaxLat);

public sealed record GeoMapTile(int Z, int X, int Y);

public sealed record GeoMapTileGrid(
    int Zoom, int MinX, int MinY, int MaxX, int MaxY,
    IReadOnlyList<GeoMapTile> Tiles, int TileSizePx, int WidthPx, int HeightPx);

public sealed record GeoMapRequest(
    GeoMapProvider Provider, string Version, GeoMapOperation Operation, string QueryId,
    GeoMapExtent Extent, int Zoom, GeoMapCrsContext Crs, GeoMapRights Rights,
    string PermissionContext, string ApiKeyRef, int MaxRetry, int RateLimitPerSec);

public sealed record GeoMapSample(
    string Status, string Value, string Unit, string Datum,
    string Resolution, string AcquiredAt, string SourceRef);

public sealed record GeoMapPlan(
    IReadOnlyList<string> Errors, IReadOnlyList<string> Steps,
    GeoMapTileGrid Grid, string ViewerUrl, string FetchStatus,
    IReadOnlyList<GeoMapSample> Samples, string CapabilityNote, string RightsNote,
    string Receipt, string QueryId);

public static class GeoMapEngine
{
    public const double MercatorLatLimit = 85.05112878;
    public const int DefaultTileSizePx = 256;

    private static readonly Dictionary<GeoMapProvider, HashSet<GeoMapOperation>> ProposedCapabilities = new()
    {
        [GeoMapProvider.VWorld] = new() { GeoMapOperation.MapDisplay, GeoMapOperation.MapCapture, GeoMapOperation.TileMerge, GeoMapOperation.FeatureQuery, GeoMapOperation.ElevationQuery, GeoMapOperation.AddressQuery, GeoMapOperation.KmlDisplay },
        [GeoMapProvider.Kakao] = new() { GeoMapOperation.MapDisplay, GeoMapOperation.MapCapture, GeoMapOperation.AddressQuery, GeoMapOperation.KmlDisplay },
        [GeoMapProvider.Naver] = new() { GeoMapOperation.MapDisplay, GeoMapOperation.MapCapture, GeoMapOperation.AddressQuery, GeoMapOperation.KmlDisplay },
        [GeoMapProvider.Google] = new() { GeoMapOperation.MapDisplay, GeoMapOperation.MapCapture, GeoMapOperation.FeatureQuery, GeoMapOperation.ElevationQuery, GeoMapOperation.AddressQuery, GeoMapOperation.KmlDisplay },
    };

    private static readonly IReadOnlyList<GeoMapOperation> NoOperations = Array.Empty<GeoMapOperation>();

    public static IReadOnlyList<GeoMapOperation> ProposedOperations(GeoMapProvider p)
        => ProposedCapabilities.TryGetValue(p, out var set) ? set.OrderBy(o => o).ToList() : NoOperations;

    private static GeoMapRights RequiredRights(GeoMapOperation op)
        => op == GeoMapOperation.MapCapture || op == GeoMapOperation.TileMerge
            ? GeoMapRights.Capture : GeoMapRights.DisplayOnly;

    public static (int X, int Y) LonLatToTileXY(double lon, double lat, int z)
    {
        double n = Math.Pow(2, z);
        double latRad = lat * Math.PI / 180.0;
        int x = (int)Math.Floor((lon + 180.0) / 360.0 * n);
        int y = (int)Math.Floor((1.0 - Math.Log(Math.Tan(latRad) + 1.0 / Math.Cos(latRad)) / Math.PI) / 2.0 * n);
        int max = (int)n - 1;
        return (Clamp(x, 0, max), Clamp(y, 0, max));
    }

    public static (double MinLon, double MinLat, double MaxLon, double MaxLat) TileToLonLatBounds(int x, int y, int z)
    {
        double n = Math.Pow(2, z);
        double minLon = x / n * 360.0 - 180.0;
        double maxLon = (x + 1) / n * 360.0 - 180.0;
        double maxLat = Math.Atan(Math.Sinh(Math.PI * (1.0 - 2.0 * y / n))) * 180.0 / Math.PI;
        double minLat = Math.Atan(Math.Sinh(Math.PI * (1.0 - 2.0 * (y + 1) / n))) * 180.0 / Math.PI;
        return (minLon, minLat, maxLon, maxLat);
    }

    public static GeoMapTileGrid ExtentToGrid(GeoMapExtent ext, int zoom, int tileSizePx = DefaultTileSizePx)
    {
        var (minX, minY) = LonLatToTileXY(ext.MinLon, ext.MaxLat, zoom);
        var (maxX, maxY) = LonLatToTileXY(ext.MaxLon, ext.MinLat, zoom);
        if (maxX < minX) maxX = minX;
        if (maxY < minY) maxY = minY;
        var tiles = new List<GeoMapTile>();
        for (int ty = minY; ty <= maxY; ty++)
            for (int tx = minX; tx <= maxX; tx++)
                tiles.Add(new GeoMapTile(zoom, tx, ty));
        int w = (maxX - minX + 1) * tileSizePx;
        int h = (maxY - minY + 1) * tileSizePx;
        return new GeoMapTileGrid(zoom, minX, minY, maxX, maxY, tiles, tileSizePx, w, h);
    }

    public static IReadOnlyList<(GeoMapTile Tile, int OffsetXPx, int OffsetYPx)> MergeLayout(GeoMapTileGrid grid)
    {
        var list = new List<(GeoMapTile, int, int)>();
        foreach (var t in grid.Tiles)
            list.Add((t, (t.X - grid.MinX) * grid.TileSizePx, (t.Y - grid.MinY) * grid.TileSizePx));
        return list;
    }

    private static int Clamp(int v, int lo, int hi) => v < lo ? lo : (v > hi ? hi : v);

    private static string Fmt(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    private static string BuildViewerUrl(GeoMapProvider p, GeoMapExtent ext, int zoom)
    {
        double cLon = (ext.MinLon + ext.MaxLon) / 2.0;
        double cLat = (ext.MinLat + ext.MaxLat) / 2.0;
        string lon = Fmt(cLon), lat = Fmt(cLat);
        return p switch
        {
            GeoMapProvider.VWorld => $"https://map.vworld.kr/map/ws.do?center={lon},{lat}&level={zoom}",
            GeoMapProvider.Kakao => $"https://map.kakao.com/?center={lon},{lat}&level={zoom}",
            GeoMapProvider.Naver => $"https://map.naver.com/?center={lon},{lat}&level={zoom}",
            GeoMapProvider.Google => $"https://www.google.com/maps/@{lat},{lon},{zoom}z",
            _ => "",
        };
    }

    private static bool IsDisplayOp(GeoMapOperation op)
        => op == GeoMapOperation.MapDisplay || op == GeoMapOperation.KmlDisplay || op == GeoMapOperation.InpDisplay;

    private static bool IsQueryOp(GeoMapOperation op)
        => op == GeoMapOperation.FeatureQuery || op == GeoMapOperation.ElevationQuery || op == GeoMapOperation.AddressQuery;

    public static GeoMapPlan PlanRequest(GeoMapRequest req)
    {
        var errors = new List<string>();
        var steps = new List<string>();
        var samples = new List<GeoMapSample>();
        var emptyGrid = new GeoMapTileGrid(req.Zoom, 0, 0, 0, 0, Array.Empty<GeoMapTile>(), DefaultTileSizePx, 0, 0);

        GeoMapPlan Fail() => new GeoMapPlan(errors, steps, emptyGrid, "",
            GeoMapFetchStatus.NotAttempted.ToString(), samples, "", "", "", req.QueryId ?? "");

        if (string.IsNullOrWhiteSpace(req.Version)) errors.Add("PROVIDER_VERSION: 공급자 버전 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.QueryId)) errors.Add("QUERY_ID: 요청 ID 명시 필수.");
        if (req.Crs == null) errors.Add("CRS_UNKNOWN: CRS 컨텍스트 부재.");
        else
        {
            if (string.IsNullOrWhiteSpace(req.Crs.ScreenCrs)) errors.Add("CRS_UNKNOWN: 화면 투영 CRS 명시 필수.");
            if (string.IsNullOrWhiteSpace(req.Crs.QueryCrs)) errors.Add("CRS_UNKNOWN: 질의 CRS 명시 필수.");
            if (string.IsNullOrWhiteSpace(req.Crs.VerticalDatum)) errors.Add("DATUM_UNKNOWN: 표고 기준 명시 필수.");
            if (string.IsNullOrWhiteSpace(req.Crs.DrawingUnit)) errors.Add("UNIT_UNKNOWN: 도면 단위 명시 필수.");
        }
        bool permissionUnknown = string.IsNullOrWhiteSpace(req.PermissionContext)
            || req.PermissionContext.Trim().Equals("unknown", StringComparison.OrdinalIgnoreCase);
        if (permissionUnknown) errors.Add("PERMISSION_UNKNOWN: 권한 컨텍스트 미상 — 저장/전송 금지.");
        if (req.MaxRetry < 0 || req.MaxRetry > 5) errors.Add("RETRY_POLICY: 재시도 0~5 명시(자동 무한 재시도 금지).");
        if (req.RateLimitPerSec <= 0) errors.Add("RATE_LIMIT: 초당 요청 한도 양수 명시.");

        var ext = req.Extent;
        bool extentOk = ext != null
            && ext.MinLon < ext.MaxLon && ext.MinLat < ext.MaxLat
            && ext.MinLon >= -180 && ext.MaxLon <= 180
            && ext.MinLat >= -MercatorLatLimit && ext.MaxLat <= MercatorLatLimit;
        if (!extentOk) errors.Add("EXTENT_INVALID: 경계(min<max·lon±180·lat±85.05) 위반.");
        if (req.Zoom < 0 || req.Zoom > 23) errors.Add("ZOOM_INVALID: 줌 0~23 범위.");

        bool queryCrsOk = req.Crs != null
            && req.Crs.QueryCrs.Trim().Equals("EPSG:4326", StringComparison.OrdinalIgnoreCase);
        if (req.Crs != null && !string.IsNullOrWhiteSpace(req.Crs.QueryCrs) && !queryCrsOk)
            errors.Add("CRS_UNKNOWN: 질의 CRS는 EPSG:4326(lon/lat)만 허용 — 투영 변환 경로 부재.");

        if (errors.Count > 0) return Fail();
        var extN = ext!;
        var crsN = req.Crs!;
        steps.Add("입력 게이트 통과(버전·queryId·CRS 3축·권한·재시도/한도).");

        if (req.Provider == GeoMapProvider.Google && req.Operation == GeoMapOperation.TileMerge)
        {
            errors.Add("RIGHTS_INSUFFICIENT: Google 표시 권한만으로 오프라인 CAD 타일병합 금지.");
            return Fail();
        }

        var ops = ProposedOperations(req.Provider);
        if (!ops.Contains(req.Operation))
        {
            errors.Add($"OPERATION_UNSUPPORTED: {req.Provider}의 제안 카탈로그에 {req.Operation} 없음(실지원 미확정).");
            return Fail();
        }
        steps.Add($"capability 확인: {req.Provider}/{req.Operation} — 제안 카탈로그(실지원 미검증).");

        string rightsNote;
        GeoMapRights need = RequiredRights(req.Operation);
        if ((int)req.Rights < (int)need)
        {
            errors.Add($"RIGHTS_INSUFFICIENT: {req.Operation}은 {need} 권리 필요(현재 {req.Rights}).");
            return Fail();
        }
        rightsNote = $"권리 충족: {req.Operation} 요구={need}, 부여={req.Rights}(명시 선택).";
        steps.Add(rightsNote);

        var grid = ExtentToGrid(extN, req.Zoom);
        steps.Add($"타일 그리드: zoom={req.Zoom} x[{grid.MinX}..{grid.MaxX}] y[{grid.MinY}..{grid.MaxY}] {grid.Tiles.Count} tiles {grid.WidthPx}x{grid.HeightPx}px.");

        string viewerUrl = IsDisplayOp(req.Operation) ? BuildViewerUrl(req.Provider, extN, req.Zoom) : "";
        if (viewerUrl.Length > 0) steps.Add("뷰어 URL 생성(표시 전용·비밀값 미포함·제안 템플릿). 브라우저 실행은 어댑터 별도 단계.");

        if (IsQueryOp(req.Operation))
        {
            string unit = req.Operation == GeoMapOperation.ElevationQuery ? "metre" : "";
            samples.Add(new GeoMapSample(
                GeoMapSampleStatus.Missing.ToString(), "", unit, crsN.VerticalDatum,
                "", "", $"{req.Provider}:{req.Version}"));
            steps.Add("질의 샘플: 라이브 질의 부재 → Missing(값 빈·0 변환 금지). 획득은 어댑터 콜백(키 필요).");
        }

        var rc = new StringBuilder();
        rc.AppendLine("# GeoMap 계획 receipt (G-254 · TECH-EXT-001)");
        rc.AppendLine("query_id=" + req.QueryId);
        rc.AppendLine("provider=" + req.Provider + " version=" + req.Version);
        rc.AppendLine("operation=" + req.Operation);
        rc.AppendLine("rights=" + req.Rights + " required=" + need);
        rc.AppendLine("screen_crs=" + crsN.ScreenCrs + " query_crs=" + crsN.QueryCrs + " axis=" + crsN.AxisOrder);
        rc.AppendLine("vertical_datum=" + crsN.VerticalDatum + " drawing_unit=" + crsN.DrawingUnit);
        rc.AppendLine("zoom=" + req.Zoom + " tile_count=" + grid.Tiles.Count + " pixels=" + grid.WidthPx + "x" + grid.HeightPx);
        rc.AppendLine("retry_max=" + req.MaxRetry + " rate_limit_per_sec=" + req.RateLimitPerSec);
        rc.AppendLine("permission_context=" + req.PermissionContext);
        rc.AppendLine("api_key_ref=REDACTED");
        rc.AppendLine("capability_status=PROPOSED_UNVERIFIED");
        rc.AppendLine("fetch_status=" + GeoMapFetchStatus.NotAttempted + " (Core 네트워크 호출 없음·성공 단정 금지)");
        rc.AppendLine("persistence=NONE (권한 미상 저장 금지·오프라인 저장/CAD 생성 별도 기능)");
        foreach (var s in samples)
            rc.AppendLine($"표고점 status={s.Status} value='{s.Value}' datum={s.Datum} source={s.SourceRef}");
        string receipt = rc.ToString();

        return new GeoMapPlan(errors, steps, grid, viewerUrl,
            GeoMapFetchStatus.NotAttempted.ToString(), samples,
            "제안 카탈로그(실지원 미검증)", rightsNote, receipt, req.QueryId);
    }
}
