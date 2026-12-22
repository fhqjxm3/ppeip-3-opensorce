using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Security.Cryptography;
using System.Text;

namespace ppiep.Core;


public enum ScDirection { Forward, Reverse }
public enum ScRounding { AwayFromZero, ToEven }
public enum ScDuplicatePolicy { Skip, ReportOnly }
public enum ScElevSource { None, LinearAnchors }

public sealed record ScVertex(double X, double Y);
public sealed record ScElevAnchor(decimal Distance, decimal Value);
public sealed record ScExistingOccurrence(string RefId, decimal PhysicalDistance, string SegmentId);

public sealed record ScRequest(
    string Revision,
    IReadOnlyList<ScVertex> Vertices,
    ScDirection Direction,
    decimal StartStation,
    decimal Interval,
    decimal BaseB,
    int DisplayDigits,
    ScRounding Rounding,
    bool IncludeStart,
    bool IncludeEnd,
    bool NormalizeNegativeZero,
    decimal DuplicateTolerance,
    bool Legacy05mOption,
    ScDuplicatePolicy DuplicatePolicy,
    ScElevSource ElevSource,
    IReadOnlyList<ScElevAnchor> ElevAnchors,
    IReadOnlyList<ScExistingOccurrence> Existing);

public sealed record ScOccurrence(
    int Index,
    decimal PhysicalDistance,
    decimal Chainage,
    string DisplayStation,
    double X,
    double Y,
    double AngleDeg,
    decimal? Elevation,
    bool IsEndpoint,
    string DuplicateOf,
    bool Ambiguous,
    string SegmentId);

public sealed record ScRepresentationCandidate(int OccurrenceIndex, double X, double Y, double AngleDeg, string Label, string Kind);

public sealed record ScResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<ScOccurrence> Occurrences,
    IReadOnlyList<ScRepresentationCandidate> Candidates,
    int TruncatedCount,
    decimal TotalLength,
    string Provenance,
    string Receipt);

public static class StationCreateEngine
{
    private static string F(decimal v) => v.ToString("0.##########", CultureInfo.InvariantCulture);

    public static ScResult Run(ScRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: route revision 명시 필수.");
        var verts = req.Vertices ?? Array.Empty<ScVertex>();
        if (verts.Count < 2) errors.Add("ROUTE_REQUIRED: 폴리라인 꼭짓점 2개 이상.");
        if (req.Interval <= 0) errors.Add("INTERVAL_INVALID: 간격 Δ>0 명시.");
        if (req.BaseB <= 0) errors.Add("BASE_INVALID: base B>0 명시(1000/20 별도 프로파일·기본값 추정 금지).");
        if (req.DisplayDigits < 0 || req.DisplayDigits > 10) errors.Add("DIGITS_INVALID: 표시 자릿수 0~10 명시.");
        if (req.DuplicateTolerance < 0) errors.Add("TOLERANCE_INVALID: 근접 중복 공차 0 이상 명시(임의 기본값 없음).");
        if (req.ElevSource == ScElevSource.LinearAnchors)
        {
            var anchors = req.ElevAnchors ?? Array.Empty<ScElevAnchor>();
            if (anchors.Count < 2) errors.Add("MISSING_ANCHOR: 표고 앵커 2개 이상.");
            else if (anchors.Select(a => a.Distance).Distinct().Count() != anchors.Count)
                errors.Add("DUPLICATE_DISTANCE: 표고 앵커 동일 물리거리 중복(명시 검증 정책 부재).");
        }
        if (errors.Count > 0) return Empty(steps, errors);

        var segLen = new List<decimal>();
        decimal total = 0m;
        for (int i = 1; i < verts.Count; i++)
        {
            double dx = verts[i].X - verts[i - 1].X, dy = verts[i].Y - verts[i - 1].Y;
            decimal len = (decimal)Math.Sqrt(dx * dx + dy * dy);
            segLen.Add(len);
            total += len;
        }
        if (total <= 0) { errors.Add("ZERO_LENGTH: 폴리라인 전체장 0 이하."); return Empty(steps, errors); }

        var rawStations = new List<(decimal s, decimal d, bool endpoint)>();
        int truncated = 0;
        if (req.IncludeStart) rawStations.Add((req.StartStation, 0m, false));
        int k = 1;
        while (true)
        {
            decimal s = req.StartStation + k * req.Interval;
            decimal d = s - req.StartStation;
            if (d > total) { truncated++; break; }
            if (d > 0) rawStations.Add((s, d, false));
            k++;
            if (k > 1000000) { errors.Add("INTERVAL_INVALID: 간격 과소(occurrence 100만 초과) — 거절."); return Empty(steps, errors); }
        }
        if (req.IncludeEnd)
        {
            decimal sEnd = req.StartStation + total;
            if (!rawStations.Any(x => x.d == total)) rawStations.Add((sEnd, total, true));
            else rawStations = rawStations.Select(x => x.d == total ? (x.s, x.d, true) : x).ToList();
        }
        rawStations = rawStations.OrderBy(x => x.d).ToList();

        var existing = req.Existing ?? Array.Empty<ScExistingOccurrence>();
        var anchors2 = (req.ElevAnchors ?? Array.Empty<ScElevAnchor>()).OrderBy(a => a.Distance).ToList();
        var occs = new List<ScOccurrence>();
        var displayCount = new Dictionary<string, int>(StringComparer.Ordinal);
        int idx = 0;
        foreach (var (s, d0, endpoint) in rawStations)
        {
            decimal d = req.Direction == ScDirection.Reverse ? total - d0 : d0;
            double px = verts[0].X, py = verts[0].Y, ang = 0;
            decimal acc = 0;
            for (int i = 0; i < segLen.Count; i++)
            {
                if (d <= acc + segLen[i] || i == segLen.Count - 1)
                {
                    decimal r = segLen[i] > 0 ? (d - acc) / segLen[i] : 0m;
                    if (r < 0) r = 0; if (r > 1) r = 1;
                    px = verts[i].X + (double)r * (verts[i + 1].X - verts[i].X);
                    py = verts[i].Y + (double)r * (verts[i + 1].Y - verts[i].Y);
                    ang = Math.Atan2(verts[i + 1].Y - verts[i].Y, verts[i + 1].X - verts[i].X) * 180.0 / Math.PI;
                    break;
                }
                acc += segLen[i];
            }
            if (req.Direction == ScDirection.Reverse) ang += 180.0;

            string display = FormatStation(s, req.BaseB, req.DisplayDigits, req.Rounding, req.NormalizeNegativeZero);

            string dupOf = "";
            var near = existing.FirstOrDefault(e => Math.Abs(e.PhysicalDistance - d) <= req.DuplicateTolerance);
            if (near != null) dupOf = near.RefId;
            if (dupOf != "" && req.DuplicatePolicy == ScDuplicatePolicy.Skip) continue;

            decimal? elev = null;
            if (req.ElevSource == ScElevSource.LinearAnchors && anchors2.Count >= 2)
            {
                if (d >= anchors2[0].Distance && d <= anchors2[anchors2.Count - 1].Distance)
                {
                    var hit = anchors2.FirstOrDefault(a => a.Distance == d);
                    if (hit != null) elev = hit.Value;
                    else
                    {
                        for (int i = 1; i < anchors2.Count; i++)
                            if (d <= anchors2[i].Distance)
                            {
                                var a0 = anchors2[i - 1]; var a1 = anchors2[i];
                                decimal r = (d - a0.Distance) / (a1.Distance - a0.Distance);
                                elev = a0.Value + r * (a1.Value - a0.Value);
                                break;
                            }
                    }
                }
            }

            occs.Add(new ScOccurrence(idx++, d, s, display, px, py, ang, elev, endpoint, dupOf, false, ""));
            displayCount.TryGetValue(display, out int dc);
            displayCount[display] = dc + 1;
        }
        occs = occs.Select(o => o with { Ambiguous = displayCount[o.DisplayStation] > 1 }).ToList();
        int ambiguous = occs.Count(o => o.Ambiguous);

        var candidates = occs.SelectMany(o => new[]
        {
            new ScRepresentationCandidate(o.Index, o.X, o.Y, o.AngleDeg, o.DisplayStation, "STATION_TEXT"),
            new ScRepresentationCandidate(o.Index, o.X, o.Y, o.AngleDeg + 90.0, "", "STATION_TICK"),
        }).ToList();

        steps.Add($"전체장 L={F(total)} · 방향={req.Direction} · s_start={F(req.StartStation)} Δ={F(req.Interval)} B={F(req.BaseB)} digits={req.DisplayDigits}.");
        steps.Add($"occurrence {occs.Count}(끝점 포함={req.IncludeEnd}) · 절단 {truncated} · 근접 중복 {occs.Count(o => o.DuplicateOf != "")} · AMBIGUOUS {ambiguous} · 표현 후보 {candidates.Count}.");
        if (req.Legacy05mOption) steps.Add("LEGACY_05M_OPTION: 독립 플래그 활성 — 정확한 올림/반올림·지원 객체 범위 외부 UNKNOWN(임의 공차 전용 아님).");
        steps.Add("표시 station mapping 후 단 1회 양자화·원시 chainage/물리거리 별도 보존·표시 문자열 고유키 사용 금지.");

        return new ScResult(steps, errors, occs, candidates, truncated, total,
            BuildProvenance(req, occs, total, truncated, ambiguous), BuildReceipt(req, occs, total, truncated, ambiguous));
    }

        public static string FormatStation(decimal s, decimal baseB, int digits, ScRounding rounding, bool normalizeNegZero)
    {
        decimal a = Math.Abs(s);
        decimal q = Math.Floor(a / baseB);
        decimal r = a - q * baseB;
        var mode = rounding == ScRounding.ToEven ? MidpointRounding.ToEven : MidpointRounding.AwayFromZero;
        r = Math.Round(r, digits, mode);
        if (r >= baseB) { q += 1; r -= baseB; }
        bool neg = s < 0;
        if (neg && q == 0 && r == 0 && normalizeNegZero) neg = false;
        string rs = digits == 0
            ? r.ToString("0", CultureInfo.InvariantCulture)
            : r.ToString("0." + new string('0', digits), CultureInfo.InvariantCulture);
        return (neg ? "-" : "") + q.ToString("0", CultureInfo.InvariantCulture) + "+" + rs;
    }

    private static string BuildProvenance(ScRequest req, IReadOnlyList<ScOccurrence> occs, decimal total, int truncated, int ambiguous)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-058 측점생성 PROVENANCE]");
        sb.AppendLine($"revision={req.Revision} direction={req.Direction} total_length={F(total)}");
        sb.AppendLine($"s_start={F(req.StartStation)} interval={F(req.Interval)} base={F(req.BaseB)} digits={req.DisplayDigits} rounding={req.Rounding}");
        sb.AppendLine($"include_start={req.IncludeStart} include_end={req.IncludeEnd} neg_zero_normalize={req.NormalizeNegativeZero}");
        sb.AppendLine($"duplicate_tolerance={F(req.DuplicateTolerance)} duplicate_policy={req.DuplicatePolicy} legacy_05m={req.Legacy05mOption}");
        sb.AppendLine($"truncated={truncated} ambiguous={ambiguous}");
        foreach (var o in occs)
            sb.AppendLine($"occ {o.Index}: d={F(o.PhysicalDistance)} s={F(o.Chainage)} display={o.DisplayStation} elev={(o.Elevation.HasValue ? F(o.Elevation.Value) : "NULL")} endpoint={o.IsEndpoint} dup={o.DuplicateOf} ambiguous={o.Ambiguous}");
        sb.AppendLine("raw_distance_display_separate=TRUE");
        sb.AppendLine("display_quantize_once=TRUE");
        sb.AppendLine("display_string_unique_key=FORBIDDEN");
        sb.AppendLine("self_intersection_occurrence_unit=KEEP (기하 검출 DEFERRED)");
        sb.AppendLine("new_owned_objects_only=TRUE");
        return sb.ToString();
    }

    private static ScResult Empty(List<string> steps, List<string> errors)
    {
        steps.Add("거절: 게이트 미충족.");
        return new ScResult(steps, errors, Array.Empty<ScOccurrence>(), Array.Empty<ScRepresentationCandidate>(), 0, 0, "", "result=REFUSED");
    }

    private static string BuildReceipt(ScRequest req, IReadOnlyList<ScOccurrence> occs, decimal total, int truncated, int ambiguous)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-058 측점생성 RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"total_length={F(total)}");
        sb.AppendLine($"direction={req.Direction}");
        sb.AppendLine($"occurrences={occs.Count}");
        sb.AppendLine($"truncated={truncated}");
        sb.AppendLine($"ambiguous_occurrences={ambiguous}");
        sb.AppendLine($"endpoint_included={req.IncludeEnd}");
        sb.AppendLine($"start_included={req.IncludeStart}");
        sb.AppendLine($"base={F(req.BaseB)} (명시 프로파일·기본값 추정 금지)");
        sb.AppendLine($"display_digits={req.DisplayDigits} rounding={req.Rounding}");
        sb.AppendLine("display_quantize_once=TRUE");
        sb.AppendLine("raw_chainage_preserved=TRUE");
        sb.AppendLine("negative_zero_normalize=" + req.NormalizeNegativeZero);
        sb.AppendLine($"duplicate_tolerance={F(req.DuplicateTolerance)} (명시·0.5m 임의 전용 금지)");
        sb.AppendLine($"legacy_05m_option={req.Legacy05mOption} (정확 동작 UNKNOWN·독립 플래그)");
        sb.AppendLine($"elev_source={req.ElevSource}");
        sb.AppendLine("elev_outside_range=REJECT_PER_OCC (외삽 금지·관측값 불변)");
        sb.AppendLine("self_intersection_detect=SELF_INTERSECTION_DETECT_DEFERRED");
        sb.AppendLine("existing_collection=EXISTING_COLLECTION_DEFERRED (어댑터 기존 측점 수집 미검증·엔진 옵션 합성 검증)");
        sb.AppendLine("new_owned_objects_only=TRUE");
        sb.AppendLine("source_objects_immutable=TRUE");
        return sb.ToString();
    }
}