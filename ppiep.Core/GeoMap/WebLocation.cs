using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ppiep.Core;

public enum AxisOrder { LonLat, LatLon }

public sealed record WebProviderProfile(
    string Name, string UrlTemplate, IReadOnlyList<string> AllowedHosts, string Crs);

public sealed record WebLocationPlan(
    string Uri, IReadOnlyList<string> Errors, string GenerationReceipt);

public sealed record WebLaunchReceipt(
    string Uri, string Status, string At, string Detail);

public static class WebLocationEngine
{
        public static WebLocationPlan Plan(
        double x, double y, string pointCrs, AxisOrder axisOrder, WebProviderProfile profile)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(pointCrs))
            errors.Add("UNKNOWN_CRS: 점 CRS 명시 필수.");
        if (profile == null || string.IsNullOrWhiteSpace(profile.UrlTemplate))
            errors.Add("UNSUPPORTED_PROVIDER: 공급자 URL 템플릿 명시 필수(기본값 없음).");
        if (profile != null && !string.Equals(profile.Crs, pointCrs, StringComparison.Ordinal))
            errors.Add($"CRS_MISMATCH: 점 CRS '{pointCrs}' ≠ 프로필 CRS '{profile.Crs}' — 자동 변환 금지(변환 계약 미확정).");
        double lon = axisOrder == AxisOrder.LonLat ? x : y;
        double lat = axisOrder == AxisOrder.LonLat ? y : x;
        if (lat < -90 || lat > 90)
            errors.Add($"AXIS_INVALID: 위도 범위 초과 {lat} (축 순서 {axisOrder} 확인).");
        if (lon < -180 || lon > 180)
            errors.Add($"AXIS_INVALID: 경도 범위 초과 {lon} (축 순서 {axisOrder} 확인).");
        string uri = "";
        if (errors.Count == 0)
        {
            string template = profile!.UrlTemplate;
            if (!template.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                errors.Add("NON_HTTPS: HTTPS 스킴만 허용(http/file/javascript 등 거절).");
            else
            {
                string host;
                try { host = new Uri(template.Replace("{x}", "0").Replace("{y}", "0")).Host; }
                catch (Exception) { errors.Add("UNSUPPORTED_PROVIDER: URL 템플릿 파싱 불가."); host = ""; }
                if (host.Length > 0 && !profile.AllowedHosts.Contains(host, StringComparer.OrdinalIgnoreCase))
                    errors.Add($"HOST_NOT_ALLOWED: '{host}' 화이트리스트 부재 — 명시 추가 전 거절.");
                if (!template.Contains("{x}") || !template.Contains("{y}"))
                    errors.Add("UNSUPPORTED_PROVIDER: 템플릿에 {x}/{y} 좌표 자리 필수.");
                if (errors.Count == 0)
                {
                    uri = template
                        .Replace("{x}", lon.ToString("F6", CultureInfo.InvariantCulture))
                        .Replace("{y}", lat.ToString("F6", CultureInfo.InvariantCulture));
                }
            }
        }
        string receipt = $"PLAN|provider={profile?.Name}|uri={(uri.Length > 0 ? "generated" : "none")}|errors={errors.Count}|좌표만·자동실행없음";
        return new WebLocationPlan(uri, errors, receipt);
    }

        public static WebLaunchReceipt LaunchReceipt(string uri, bool processStartReturned)
        => new(uri,
            processStartReturned ? "LAUNCH_STARTED" : "LAUNCH_FAILED",
            DateTimeOffset.UtcNow.ToString("O"),
            processStartReturned
                ? "브라우저 호출 시작 — 웹페이지 표시 성공은 미확정(외부 상태, 단정 금지). 생성 receipt와 별도."
                : "브라우저 호출 실패 — 진단 후 명시 재시도만(자동 재시도 없음).");
}