using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum LsgMode { CREATE }
public enum LsgMarkerKind { NORMAL, GRAPHIC, AUXILIARY, UNKNOWN }

public sealed record LsgPoint(double X, double Y);
public sealed record LsgSample(double Distance, LsgMarkerKind Kind, bool Ghost, double GhostDist);

public sealed record LsgPhysicalStation(string StationKey, double Distance, double X, double Y,
    string Representation, string Detail);
public sealed record LsgRepresentationMarker(string MarkerKey, double Distance, double X, double Y,
    string RepresentationId, string Kind, string Detail);
public sealed record LsgLoss(string Target, string Kind, string Detail);

public sealed record LsgRequest(
    string ExpectedRevision, string LineRevision, string LineId,
    IReadOnlyList<LsgPoint> LinePoints, IReadOnlyList<LsgSample> Samples,
    bool DistancesExplicit, double Interval, bool IntervalExplicit,
    bool PromotionAllowed, LsgMode Mode, bool CreateConsented);

public sealed record LsgResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    IReadOnlyList<LsgPhysicalStation> Physical, IReadOnlyList<LsgRepresentationMarker> Markers,
    IReadOnlyList<LsgLoss> Losses, bool SamePositionRepresentationsDistinct,
    bool AuxiliaryNotPromoted, bool GhostSemanticsUnknown, bool PhysicalAndMarkerSeparateIds,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class LineStationGenerateEngine
{
    public static LsgResult Run(LsgRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var physical = new List<LsgPhysicalStation>();
        var markers = new List<LsgRepresentationMarker>();
        var losses = new List<LsgLoss>();
        var pts = req.LinePoints ?? new List<LsgPoint>();
        var samples = req.Samples ?? new List<LsgSample>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.LineRevision != req.ExpectedRevision)
            errors.Add($"STALE_REVISION: 선형 revision '{req.LineRevision}' ≠ '{req.ExpectedRevision}' — 재선택 필요.");
        if (string.IsNullOrWhiteSpace(req.LineId)) errors.Add("UNSUPPORTED: 선형 ID 미지정.");
        if (pts.Count < 2) errors.Add("UNSUPPORTED: Polyline 정점 2개 미만.");
        if (samples.Count == 0 && !req.IntervalExplicit) errors.Add("AMBIGUOUS_DISTANCE: 거리 목록도 간격도 명시되지 않음.");
        if (samples.Count > 0 && !req.DistancesExplicit)
            errors.Add("AMBIGUOUS_DISTANCE: 거리 목록을 사용하면서 명시 플래그가 없음 — 기본 채택 금지.");
        if (!req.CreateConsented) errors.Add("CREATE_CONSENT_REQUIRED: 측점/마커 생성은 명시 동의 필요.");

        if (!req.PromotionAllowed)
            steps.Add("PROMOTION_NOT_ALLOWED: PromotionAllowed=false — 산출물을 측점으로 승격하지 않는다(후보 유지).");
if (errors.Count > 0) return Refused(steps, errors, physical, markers, losses);

        var segLens = new List<double>();
        double total = 0;
        for (int i = 0; i < pts.Count - 1; i++)
        {
            double len = Math.Sqrt(Math.Pow(pts[i + 1].X - pts[i].X, 2) + Math.Pow(pts[i + 1].Y - pts[i].Y, 2));
            segLens.Add(len);
            total += len;
        }

        var work = new List<LsgSample>(samples);
        if (work.Count == 0 && req.IntervalExplicit)
        {
            for (double d = 0; d <= total + 1e-9; d += req.Interval)
                work.Add(new LsgSample(Math.Round(d, 9), LsgMarkerKind.NORMAL, false, 0));
        }

        LsgPoint At(double dist)
        {
            double acc = 0;
            for (int i = 0; i < segLens.Count; i++)
            {
                if (dist <= acc + segLens[i] + 1e-9)
                {
                    double t = segLens[i] <= 0 ? 0 : (dist - acc) / segLens[i];
                    t = Math.Max(0.0, Math.Min(1.0, t));
                    return new LsgPoint(
                        Math.Round(pts[i].X + t * (pts[i + 1].X - pts[i].X), 9),
                        Math.Round(pts[i].Y + t * (pts[i + 1].Y - pts[i].Y), 9));
                }
                acc += segLens[i];
            }
            return new LsgPoint(pts[pts.Count - 1].X, pts[pts.Count - 1].Y);
        }

        bool ghostUsed = false;
        foreach (var s in work)
        {
            if (s == null) continue;
            string target = "D=" + s.Distance.ToString("G9", CultureInfo.InvariantCulture);
            if (s.Kind == LsgMarkerKind.UNKNOWN)
            {
                losses.Add(new LsgLoss(target, "UNKNOWN_MARKER_KIND",
                    "표현 종류 미정 — 유효 측점으로 승격하지 않음(필드 그대로 후보 기록)"));
                continue;
            }
            if (s.Distance < -1e-9 || s.Distance > total + 1e-9)
            {
                losses.Add(new LsgLoss(target, "OUT_OF_RANGE",
                    $"선형 길이 {total.ToString("G6", CultureInfo.InvariantCulture)} 밖 — 외삽 금지"));
                continue;
            }
            var p = At(Math.Max(0, s.Distance));
            if (s.Ghost) ghostUsed = true;
            string ghostNote = s.Ghost
                ? $" · Ghost 필드 그대로 보존(GhostDist={s.GhostDist.ToString("G6", CultureInfo.InvariantCulture)}, **의미 UNKNOWN**)"
                : "";

            if (s.Kind == LsgMarkerKind.AUXILIARY)
            {
                markers.Add(new LsgRepresentationMarker(
                    "REP:" + req.LineId + "@" + s.Distance.ToString("F3", CultureInfo.InvariantCulture) + "/AUX",
                    s.Distance, p.X, p.Y, "AUXILIARY", "AUXILIARY",
                    "보조 객체 — 표현 전용(유효 측점 승격 금지)" + ghostNote));
                continue;
            }
            if (s.Kind == LsgMarkerKind.GRAPHIC)
            {
                markers.Add(new LsgRepresentationMarker(
                    "REP:" + req.LineId + "@" + s.Distance.ToString("F3", CultureInfo.InvariantCulture) + "/GRA",
                    s.Distance, p.X, p.Y, "GRAPHIC", "GRAPHIC",
                    "그래픽 마커 — representation id로 보존(물리 occurrence 아님)" + ghostNote));
                continue;
            }

            string key = "PHYS:" + req.LineId + "@" + s.Distance.ToString("F3", CultureInfo.InvariantCulture);
            if (physical.Any(x => Math.Abs(x.Distance - s.Distance) <= 1e-9))
            {
                losses.Add(new LsgLoss(target, "PHYSICAL_DUPLICATE",
                    "동일 거리의 물리 occurrence 중복 — 표현 중복과 별개로 물리 중복만 차단"));
                continue;
            }
            physical.Add(new LsgPhysicalStation(key, s.Distance, p.X, p.Y, "NORMAL",
                "물리 측점 후보" + ghostNote));
        }

        bool auxPromoted = physical.Any(x => x.Representation == "AUXILIARY");
        int samePosReps = markers.GroupBy(m => (m.X, m.Y)).Count(g => g.Select(m => m.MarkerKey).Distinct().Count() > 1);

        steps.Add($"선형측점생성({req.Mode}) · 선형 '{req.LineId}' rev {req.LineRevision} · 길이 {total.ToString("G6", CultureInfo.InvariantCulture)} · 샘플 {work.Count} · 간격 {(req.IntervalExplicit ? req.Interval.ToString("G6", CultureInfo.InvariantCulture) : "N/A")}.");
        steps.Add("**거리 샘플 occurrence와 표시 마커 유형을 분리** — 일반/그래픽/보조는 representation id로 보존.");
        steps.Add("물리 측점은 `PHYS:` 키, 표현 마커는 `REP:` 키로 **별도 ID** — 동일 위치라도 서로 다른 키.");
        steps.Add("보조 객체는 **표현 전용**이며 종횡단 유효 측점으로 자동 승격하지 않음.");
        steps.Add("Ghost/GhostDist는 외부 의미 확인 전 **필드 그대로** 보존하고 의미는 UNKNOWN으로 표기.");
        steps.Add($"물리 후보 {physical.Count}건 · 표현 마커 {markers.Count}건 · 손실/진단 {losses.Count}건.");

        string commitState = (physical.Count + markers.Count) > 0
            ? "NOT_APPLIED(create plan only)" : "NOTHING_TO_CREATE";

        var prov = new StringBuilder();
        prov.AppendLine("[G-064 선형측점생성 PROVENANCE]");
        prov.AppendLine("ghost_and_ghostdist_semantics=UNKNOWN");
        prov.AppendLine("auxiliary_objects_not_promoted_to_valid_stations=TRUE");
        prov.AppendLine("same_position_representation_objects_have_separate_keys=TRUE");
        prov.AppendLine("representation_markers_and_physical_stations_separated=TRUE");
        prov.AppendLine("physical_and_marker_ids_distinct=TRUE");
        prov.AppendLine("write_scope=SELECTED_REPRESENTATION_MARKERS_AND_EXPLICIT_PHYSICAL_CANDIDATES");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-PROFILE-003|TECH-PROFILE-009");

        var manifest = "[LINESTATIONGEN MANIFEST]\nmode=" + req.Mode + "\nline=" + req.LineId +
            "\nline_rev=" + req.LineRevision +
            "\nlength=" + total.ToString("G6", CultureInfo.InvariantCulture) +
            "\nsamples=" + work.Count +
            "\nphysical=" + string.Join(";", physical.Select(p => p.StationKey)) +
            "\nmarkers=" + string.Join(";", markers.Select(m => m.MarkerKey + ":" + m.Kind)) +
            "\nsame_position_rep_groups=" + samePosReps +
            "\nghost_used=" + ghostUsed +
            "\nlosses=" + string.Join(";", losses.Select(l => l.Target + ":" + l.Kind)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-064 선형측점생성 RECEIPT]\nphysical_candidates=" + physical.Count +
            "\nrepresentation_markers=" + markers.Count +
            "\nauxiliary_promoted_to_valid=" + (auxPromoted ? "TRUE" : "FALSE") +
            "\nphysical_ids_and_marker_ids_separate=TRUE" +
            "\nwrite_scope=SELECTED_REPRESENTATION_MARKERS_AND_EXPLICIT_PHYSICAL_CANDIDATES" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_REMOVE_PLANNED_BY_RECEIPT_KEYS";

        return new LsgResult(steps, errors, physical, markers, losses,
            true, !auxPromoted, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static LsgResult Refused(List<string> steps, List<string> errors,
        List<LsgPhysicalStation> physical, List<LsgRepresentationMarker> markers, List<LsgLoss> losses) =>
        new(steps, errors, physical, markers, losses, true, true, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}