using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum DbgEndPolicy { INCLUDE_END, EXCLUDE_END }
public enum DbgStationKind { DISTANCE, FRACTION, VERTEX_INDEX }

public sealed record DbgPoint(double X, double Y, double Z);
public sealed record DbgStation(DbgStationKind Kind, double Value);
public sealed record DbgStationPlacement(DbgStation Station, DbgPoint Point, double DistanceAlong, string Source);

public sealed record DbgRequest(
    string ExpectedRouteRevision, string ActualRouteRevision,
    IReadOnlyList<DbgPoint> Route, double Spacing, string LengthUnit,
    IReadOnlyList<DbgStation> Stations, DbgEndPolicy EndPolicy,
    string DrainKindCode, string PavementCode, string StyleName, IReadOnlyList<string> KnownStyles,
    string BlockName, string AnchorHandle);

public sealed record DbgResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<DbgStationPlacement> Placements,
    double RouteLength, int PlannedCount, string DrainKindRaw, string PavementCodeRaw,
    bool RawPreserved, bool DisplayAndPhysicalSeparate, bool PhysicalConnectionCreated,
    string Manifest, string Provenance, string Receipt);

public static class ExistingDrainPipeEngine
{
    public static DbgResult Run(DbgRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var placements = new List<DbgStationPlacement>();
        var route = req.Route ?? new List<DbgPoint>();
        var stations = req.Stations ?? new List<DbgStation>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRouteRevision) || req.ExpectedRouteRevision != req.ActualRouteRevision)
            errors.Add($"STALE_ROUTE: route revision '{req.ActualRouteRevision}' ≠ expected '{req.ExpectedRouteRevision}' — 재선택.");
        if (double.IsNaN(req.Spacing) || double.IsInfinity(req.Spacing) || req.Spacing <= 0)
            errors.Add($"INVALID_SPACING: 간격 '{req.Spacing}' — 양의 유한값이어야 함(기본값 자동 채택 금지).");
        if (route.Count < 2) errors.Add("INVALID_SPACING: 노선 정점 2개 미만 — 배치 불가.");
        if (string.IsNullOrWhiteSpace(req.StyleName) || (req.KnownStyles != null && req.KnownStyles.Count > 0
            && !req.KnownStyles.Contains(req.StyleName)))
            errors.Add($"UNKNOWN_STYLE: style '{req.StyleName}' 미등록 — 임의 style 생성 금지.");

        double total = 0;
        if (route.Count >= 2)
            for (int i = 1; i < route.Count; i++) total += Dist(route[i - 1], route[i]);

        var dupCheck = new List<double>();
        foreach (var s in stations)
        {
            double d = s.Kind == DbgStationKind.DISTANCE ? s.Value
                : s.Kind == DbgStationKind.FRACTION ? s.Value * total
                : s.Value >= 0 && s.Value < route.Count ? DistanceAtVertex(route, (int)s.Value) : double.NaN;
            if (double.IsNaN(d) || d < 0 || d > total + 1e-9)
            {
                errors.Add($"AMBIGUOUS_STATION: 측점 {s.Kind}:{s.Value}가 노선 범위(0..{total:F3}) 밖/불명.");
                continue;
            }
            if (dupCheck.Any(x => Math.Abs(x - d) <= 1e-9))
                errors.Add($"AMBIGUOUS_STATION: 측점 거리 {d:F3} 중복 — 동일 위치 2건 이상(자동 병합 금지).");
            dupCheck.Add(d);
        }

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(간격·revision·style·측점 확인).");
            return Refused(steps, errors, placements, total, req);
        }

        double cursor = 0;
        int idx = 0;
        while (cursor <= total + 1e-9)
        {
            if (cursor >= total - 1e-9)
            {
                if (req.EndPolicy == DbgEndPolicy.INCLUDE_END)
                {
                    placements.Add(new DbgStationPlacement(new DbgStation(DbgStationKind.DISTANCE, total),
                        PointAt(route, total), total, "SPACING_END_INCLUDED"));
                }
                break;
            }
            placements.Add(new DbgStationPlacement(new DbgStation(DbgStationKind.DISTANCE, cursor),
                PointAt(route, cursor), cursor, "SPACING"));
            cursor += req.Spacing;
            idx++;
            if (idx > 100000) break;
        }

        foreach (var s in stations)
        {
            double d = s.Kind == DbgStationKind.DISTANCE ? s.Value
                : s.Kind == DbgStationKind.FRACTION ? s.Value * total
                : DistanceAtVertex(route, (int)s.Value);
            if (placements.Any(p => Math.Abs(p.DistanceAlong - d) <= 1e-9)) continue;
            placements.Add(new DbgStationPlacement(s, PointAt(route, d), d, "EXPLICIT_" + s.Kind));
        }

        placements.Sort((a, b) => a.DistanceAlong.CompareTo(b.DistanceAlong));

        steps.Add($"기존배수설비배관(CREATE) · 노선 길이 {total:F3}{req.LengthUnit} · 간격 {req.Spacing:F3} · 끝점 정책 {req.EndPolicy} · 측점 {placements.Count}.");
        steps.Add($"배수종류 raw '{req.DrainKindCode}' · 포장 raw '{req.PavementCode}' 보존(표시 문자열과 분리) · style '{req.StyleName}' · 블록 '{req.BlockName}'.");
        steps.Add("2D 표시와 물리 연결 분리: 표시 선/블록 생성 계획만 수립, 물리 연결·수량·BIM 확정 없음.");
        steps.Add("기존 도면 보존 · 생성 receipt 기준 생성분만 제거 후보(파괴적 자동 rollback 없음) · 블록 원점/기존 설비 실측 여부 UNKNOWN.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-116 기존배수설비배관 PROVENANCE]");
        prov.AppendLine("positive_spacing_required=TRUE");
        prov.AppendLine("route_revision_pinned=TRUE");
        prov.AppendLine("raw_code_preserved=TRUE");
        prov.AppendLine("display_and_physical_connection_separated=TRUE");
        prov.AppendLine("physical_connection_created=FALSE");
        prov.AppendLine("reuse=TECH-HOST-001|TECH-PROFILE-003|TECH-UNIT-001|TECH-BIM-001");
        prov.AppendLine("contract_body=ABSENT(02_CONTRACTS_349 미존재 → SPEC/DELTA 기준)");

        var manifest = "[EXISTINGDRAINPIPE MANIFEST]\nroute_len=" + total.ToString("F3", CultureInfo.InvariantCulture) + req.LengthUnit +
            "\nspacing=" + req.Spacing.ToString("F3", CultureInfo.InvariantCulture) +
            "\nend_policy=" + req.EndPolicy + "\nstations=" + placements.Count +
            "\ndrain_kind_raw=" + req.DrainKindCode + "\npavement_raw=" + req.PavementCode +
            "\nstyle=" + req.StyleName + "\nblock=" + req.BlockName + "\nanchor=" + req.AnchorHandle;

        var receipt = "[G-116 기존배수설비배관 RECEIPT]\nplanned_lines=1\nplanned_blocks=" + placements.Count +
            "\nwrite_scope=NEW_DRAIN_LINES_AND_BLOCKS_ONLY\nexisting_drawing_preserved=TRUE\nphysical_connection=FALSE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=REMOVE_CREATED_BY_RECEIPT_ONLY\ncommit_gate=POLICY_CONSENT_THEN_CREATE";

        return new DbgResult(steps, errors, placements, total, placements.Count,
            req.DrainKindCode ?? "", req.PavementCode ?? "", true, true, false,
            manifest, prov.ToString(), receipt);
    }

    private static DbgResult Refused(List<string> steps, List<string> errors, List<DbgStationPlacement> placements,
        double total, DbgRequest req) =>
        new(steps, errors, placements, total, 0, req.DrainKindCode ?? "", req.PavementCode ?? "",
            true, true, false, "", "result=REFUSED no_change=TRUE", "");

    private static double DistanceAtVertex(IReadOnlyList<DbgPoint> route, int vi)
    {
        double d = 0;
        for (int i = 1; i <= vi && i < route.Count; i++) d += Dist(route[i - 1], route[i]);
        return d;
    }

    private static DbgPoint PointAt(IReadOnlyList<DbgPoint> route, double dist)
    {
        double acc = 0;
        for (int i = 1; i < route.Count; i++)
        {
            double seg = Dist(route[i - 1], route[i]);
            if (seg <= 1e-12) continue;
            if (acc + seg >= dist - 1e-9 || i == route.Count - 1)
            {
                double t = Math.Max(0, Math.Min(1, (dist - acc) / seg));
                var a = route[i - 1]; var b = route[i];
                return new DbgPoint(a.X + (b.X - a.X) * t, a.Y + (b.Y - a.Y) * t, a.Z + (b.Z - a.Z) * t);
            }
            acc += seg;
        }
        var lastP = route[route.Count - 1];
        return new DbgPoint(lastP.X, lastP.Y, lastP.Z);
    }

    private static double Dist(DbgPoint a, DbgPoint b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z));
}