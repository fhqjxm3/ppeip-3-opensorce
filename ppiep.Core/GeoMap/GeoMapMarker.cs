using System;
using System.Collections.Generic;
using System.Linq;

namespace ppiep.Core;

public sealed record GeoMarker(
    string MarkerId, double X, double Y, string Crs, string StyleId,
    string? SourceObjectId, bool SourceLost, DateTimeOffset CreatedAt);

public sealed record GeoMarkerReceipt(
    string Operation, string MarkerId, string Effect, string Diagnostic);

public sealed class GeoMapMarkerEngine
{
    private readonly Dictionary<string, GeoMarker> _markers = new(StringComparer.Ordinal);

        public string? SessionId { get; private set; }

        public string? SessionCrs { get; private set; }

        public IReadOnlyList<GeoMarker> Markers => _markers.Values.OrderBy(m => m.CreatedAt).ThenBy(m => m.MarkerId, StringComparer.Ordinal).ToList();

        public string OpenSession(string crs)
    {
        if (string.IsNullOrWhiteSpace(crs))
            throw new InvalidOperationException("UNKNOWN_CRS: 지도 세션 CRS를 명시하세요.");
        _markers.Clear();
        SessionId = Guid.NewGuid().ToString("N");
        SessionCrs = crs;
        return SessionId;
    }

        public GeoMarkerReceipt AddMarker(double x, double y, string styleId, string? sourceObjectId = null)
    {
        if (SessionId == null)
            throw new InvalidOperationException("NO_SESSION: 먼저 지도 세션을 개시하세요.");
        if (double.IsNaN(x) || double.IsNaN(y) || double.IsInfinity(x) || double.IsInfinity(y))
            throw new ArgumentException("비유한 좌표 — 마커 생성 미적용.");
        if (string.IsNullOrWhiteSpace(styleId))
            throw new ArgumentException("마커 스타일 ID 명시 필수.");
        var marker = new GeoMarker(Guid.NewGuid().ToString("N"), x, y, SessionCrs!, styleId,
            string.IsNullOrWhiteSpace(sourceObjectId) ? null : sourceObjectId, false, DateTimeOffset.UtcNow);
        _markers[marker.MarkerId] = marker;
        return new GeoMarkerReceipt("ADD", marker.MarkerId, "VIEW", $"마커 생성({x}, {y}) 스타일 {styleId}" +
            (marker.SourceObjectId != null ? " · 원본 연결 " + marker.SourceObjectId : " · 원본 연결 없음"));
    }

        public GeoMarkerReceipt RemoveMarker(string markerId)
    {
        if (!_markers.Remove(markerId))
            throw new ArgumentException("미지 마커 ID: " + markerId);
        return new GeoMarkerReceipt("REMOVE", markerId, "VIEW", "마커 삭제(CAD 원본 무관)");
    }

        public IReadOnlyList<GeoMarkerReceipt> NotifySourceDeleted(string sourceObjectId)
    {
        var affected = new List<GeoMarkerReceipt>();
        foreach (var kv in _markers.ToList())
        {
            if (kv.Value.SourceObjectId == sourceObjectId)
            {
                var lost = kv.Value with { SourceLost = true };
                _markers[kv.Key] = lost;
                affected.Add(new GeoMarkerReceipt("SOURCE_LOST", kv.Key, "VIEW",
                    "CAD 원본 삭제 통지 — 마커 존속(수명 분리), SourceLost 표기"));
            }
        }
        return affected;
    }

        public GeoMarkerReceipt EndSession()
    {
        if (SessionId == null) throw new InvalidOperationException("NO_SESSION: 종료할 세션 없음.");
        string id = SessionId;
        int count = _markers.Count;
        _markers.Clear();
        SessionId = null;
        SessionCrs = null;
        return new GeoMarkerReceipt("END_SESSION", id, "VIEW", $"세션 종료 — 마커 {count}개 폐기(CAD 원본 무관)");
    }
}