using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum RoadViewCoverage { Unknown, NoResponse, NoCoverage, Available }
public enum RoadViewHeadingConvention { DegreesFromNorthClockwise, DegreesFromEastCounterclockwise, RadiansFromNorthClockwise }
public enum RoadViewFetchStatus { NotAttempted, AttemptedUnknown, Refused }

public sealed record RoadViewPoint(double X, double Y, string Crs, GeoMapAxisOrder Axis);

public sealed record RoadViewRequest(
    GeoMapProvider Provider, string Version, RoadViewPoint Point, string QueryCrs,
    double SelectionRadiusM, double? Heading, RoadViewHeadingConvention? HeadingConvention,
    string QueryId, string PermissionContext, string ApiKeyRef, string SourceRevision);

public sealed record RoadViewCapturePoint(
    string Status, double? Lon, double? Lat, double? DistanceM, string CapturedAt);

public sealed record RoadViewPlan(
    IReadOnlyList<string> Errors, IReadOnlyList<string> Steps,
    string RequestLon, string RequestLat, RoadViewCapturePoint Capture,
    string Coverage, string FetchStatus, string ViewerUrl, string Receipt, string QueryId);

public static class GeoMapRoadViewEngine
{
    private static readonly HashSet<GeoMapProvider> RoadViewProviders = new()
    {
        GeoMapProvider.Kakao, GeoMapProvider.Naver, GeoMapProvider.Google,
    };

    public static bool SupportsRoadView(GeoMapProvider p) => RoadViewProviders.Contains(p);

    private static string Fmt(double v) => v.ToString("R", CultureInfo.InvariantCulture);

    private static string BuildViewerUrl(GeoMapProvider p, double lon, double lat, double? heading)
    {
        string lonS = Fmt(lon), latS = Fmt(lat);
        string h = heading.HasValue ? Fmt(heading.Value) : "";
        return p switch
        {
            GeoMapProvider.Kakao => $"https://map.kakao.com/link/roadview/{latS},{lonS}",
            GeoMapProvider.Naver => $"https://map.naver.com/p/entry/place?c={lonS},{latS}&style=roadview",
            GeoMapProvider.Google => $"https://www.google.com/maps/@?api=1&map_action=pano&viewpoint={latS},{lonS}" + (h.Length > 0 ? $"&heading={h}" : ""),
            _ => "",
        };
    }

    public static RoadViewPlan PlanRequest(RoadViewRequest req)
    {
        var errors = new List<string>();
        var steps = new List<string>();
        var capture = new RoadViewCapturePoint("UNKNOWN", null, null, null, "UNKNOWN");

        RoadViewPlan Fail() => new RoadViewPlan(errors, steps, "", "", capture,
            RoadViewCoverage.Unknown.ToString(), RoadViewFetchStatus.NotAttempted.ToString(), "", "", req.QueryId ?? "");

        if (string.IsNullOrWhiteSpace(req.Version)) errors.Add("PROVIDER_VERSION: 공급자 버전 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.QueryId)) errors.Add("QUERY_ID: 요청 ID 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("SOURCE_REVISION: 원본 revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.QueryCrs)) errors.Add("CRS_UNKNOWN: 질의 CRS 명시 필수.");
        if (req.Point == null) errors.Add("POINT_MISSING: 선택점 부재.");
        else
        {
            if (string.IsNullOrWhiteSpace(req.Point.Crs)) errors.Add("CRS_UNKNOWN: 선택점 원천 CRS 명시 필수.");
        }
        bool permissionUnknown = string.IsNullOrWhiteSpace(req.PermissionContext)
            || req.PermissionContext.Trim().Equals("unknown", StringComparison.OrdinalIgnoreCase);
        if (permissionUnknown) errors.Add("PERMISSION_UNKNOWN: 권한 컨텍스트 미상 — 전송/저장 금지.");
        if (req.SelectionRadiusM <= 0) errors.Add("SELECTION_RADIUS: 위치 선택 반경 양수 명시(기본값 금지).");
        if (req.Heading.HasValue && req.HeadingConvention == null)
            errors.Add("HEADING_CONVENTION: heading 제공 시 convention 명시 필수(미상 적용 금지).");
        if (req.Heading.HasValue && (req.Heading.Value < 0 || req.Heading.Value >= 360)
            && req.HeadingConvention != RoadViewHeadingConvention.RadiansFromNorthClockwise)
            errors.Add("HEADING_RANGE: 도 단위 heading 0~360 범위.");

        bool queryCrsOk = req.QueryCrs != null
            && req.QueryCrs.Trim().Equals("EPSG:4326", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(req.QueryCrs) && !queryCrsOk)
            errors.Add("CRS_UNKNOWN: 질의 CRS는 EPSG:4326(lon/lat)만 허용.");

        bool pointIdentity = req.Point != null
            && req.Point.Crs.Trim().Equals("EPSG:4326", StringComparison.OrdinalIgnoreCase);
        if (req.Point != null && !string.IsNullOrWhiteSpace(req.Point.Crs) && !pointIdentity)
            errors.Add("CRS_UNKNOWN: 선택점 CRS 변환 경로 부재 — EPSG:4326 원천만 identity 허용.");

        if (errors.Count > 0) return Fail();
        var pt = req.Point!;
        steps.Add("입력 게이트 통과(버전·queryId·revision·CRS·반경·heading convention·권한).");

        if (!SupportsRoadView(req.Provider))
        {
            errors.Add($"ROADVIEW_UNSUPPORTED: {req.Provider}는 제안 로드뷰 카탈로그에 없음(실지원 미확정).");
            return Fail();
        }
        steps.Add($"로드뷰 capability: {req.Provider} — 제안(실지원 미검증).");

        double lon = pt.Axis == GeoMapAxisOrder.LatLon ? pt.Y : pt.X;
        double lat = pt.Axis == GeoMapAxisOrder.LatLon ? pt.X : pt.Y;
        string reqLon = Fmt(lon), reqLat = Fmt(lat);
        steps.Add($"요청점 WCS→질의 CRS identity: lon={reqLon} lat={reqLat} axis={pt.Axis}.");
        steps.Add("실 촬영점=UNKNOWN(라이브 응답 부재) — 거리·촬영시각 UNKNOWN, 요청점으로 대체 표시 금지.");
        steps.Add($"선택 반경={Fmt(req.SelectionRadiusM)}m(서비스 단위 프로필). heading=" +
            (req.Heading.HasValue ? $"{Fmt(req.Heading.Value)}({req.HeadingConvention})" : "없음(선택적 방향)"));

        string viewerUrl = BuildViewerUrl(req.Provider, lon, lat, req.Heading);
        steps.Add("로드뷰 뷰어 URL 생성(요청점 기준·촬영점 아님·제안 템플릿). 실행은 어댑터 별도 단계.");

        var rc = new StringBuilder();
        rc.AppendLine("# GeoMapRoadView 계획 receipt (G-256 · ROADVIEW-P01)");
        rc.AppendLine("query_id=" + req.QueryId);
        rc.AppendLine("provider=" + req.Provider + " version=" + req.Version);
        rc.AppendLine("source_revision=" + req.SourceRevision);
        rc.AppendLine("request_point_lon=" + reqLon + " request_point_lat=" + reqLat + " query_crs=" + req.QueryCrs + " axis=" + pt.Axis);
        rc.AppendLine("capture_point=UNKNOWN (실 촬영 위치 미상·요청점 대체 금지)");
        rc.AppendLine("capture_distance_m=UNKNOWN");
        rc.AppendLine("captured_at=UNKNOWN");
        rc.AppendLine("heading=" + (req.Heading.HasValue ? Fmt(req.Heading.Value) : "NONE") +
            " convention=" + (req.HeadingConvention?.ToString() ?? "NONE"));
        rc.AppendLine("selection_radius_m=" + Fmt(req.SelectionRadiusM));
        rc.AppendLine("coverage=" + RoadViewCoverage.Unknown + " (무응답/커버리지 없음 별개·단정 금지)");
        rc.AppendLine("fetch_status=" + RoadViewFetchStatus.NotAttempted + " (Core 네트워크 호출 없음·성공 단정 금지)");
        rc.AppendLine("api_key_ref=REDACTED");
        rc.AppendLine("capability_status=PROPOSED_UNVERIFIED");
        rc.AppendLine("persistence=NONE (로드뷰 결과 세션만·영속 저장 없음)");
        rc.AppendLine("no_substitute_origin=TRUE (자동 대체 위치를 원점으로 표시 금지)");
        string receipt = rc.ToString();

        return new RoadViewPlan(errors, steps, reqLon, reqLat, capture,
            RoadViewCoverage.Unknown.ToString(), RoadViewFetchStatus.NotAttempted.ToString(),
            viewerUrl, receipt, req.QueryId);
    }
}
