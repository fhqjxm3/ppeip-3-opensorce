using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum AipMode { QUERY, CREATE }
public enum AipSegKind { LINEAR, CURVE }
public enum AipDupPolicy { UNSPECIFIED, REJECT_DUPLICATE, ALLOW_WITH_KEY }

public sealed record AipPoint(double X, double Y);
public sealed record AipSegment(string SegmentId, AipSegKind Kind, AipPoint A, AipPoint B,
    bool CurveEvaluatorSupported);
public sealed record AipExistingStation(string StationId, string SegmentId, double T, string Label);

public sealed record AipCandidate(string SegmentId, double T, double FootX, double FootY,
    double Residual, bool WithinTolerance, string Detail);

public sealed record AipRequest(
    string ExpectedRevision, string LineRevision, string LineId,
    AipPoint Pick, double Tolerance, double TieEpsilon, double DuplicateTolerance,
    IReadOnlyList<AipSegment> Segments, IReadOnlyList<AipExistingStation> Existing,
    AipDupPolicy DupPolicy, bool DupPolicyExplicit,
    AipMode Mode, bool CreateConsented);

public sealed record AipResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<AipCandidate> Candidates,
    string Status, string StationId, string SegmentId, double? T, bool ReusedExisting, int CreatedOccurrences,
    bool NoArbitraryTieBreak, bool ExistingLabelsRenumbered,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class AddStationEngine
{
    public static AipResult Run(AipRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var candidates = new List<AipCandidate>();
        var segs = req.Segments ?? new List<AipSegment>();
        var existing = req.Existing ?? new List<AipExistingStation>();
        var pick = req.Pick ?? new AipPoint(0, 0);

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.LineRevision != req.ExpectedRevision)
            errors.Add($"STALE_REVISION: 선형 revision '{req.LineRevision}' ≠ '{req.ExpectedRevision}' — 재선택 필요.");
        if (string.IsNullOrWhiteSpace(req.LineId)) errors.Add("UNSUPPORTED: 선형 ID 미지정.");
        if (segs.Count == 0) errors.Add("UNSUPPORTED: 유효 구간 없음.");
        if (req.Tolerance <= 0) errors.Add("UNSUPPORTED: 허용거리 미명시.");
        if (!req.DupPolicyExplicit || req.DupPolicy == AipDupPolicy.UNSPECIFIED)
            errors.Add("UNSUPPORTED: 중복 삽입 정책 미명시 — 임의 채택 금지.");
        if (req.Mode == AipMode.CREATE && !req.CreateConsented)
            errors.Add("CREATE_CONSENT_REQUIRED: 신규 측점 생성은 명시 동의 필요.");

        if (errors.Count > 0)
            return Refused(steps, errors, candidates);

        bool anyUnsupportedCurve = false;

        foreach (var s in segs)
        {
            if (s == null) continue;
            if (s.Kind == AipSegKind.CURVE)
            {
                if (!s.CurveEvaluatorSupported)
                {
                    anyUnsupportedCurve = true;
                    steps.Add($"구간 '{s.SegmentId}'은 곡선 evaluator 미지원 — **명시적으로 제외**(근사 투영 금지).");
                }
                continue;
            }
            double ax = s.A.X, ay = s.A.Y, bx = s.B.X, by = s.B.Y;
            double dx = bx - ax, dy = by - ay;
            double len2 = dx * dx + dy * dy;
            if (len2 <= 0) continue;
            double tRaw = ((pick.X - ax) * dx + (pick.Y - ay) * dy) / len2;
            double t = Math.Max(0.0, Math.Min(1.0, tRaw));
            double fx = ax + t * dx, fy = ay + t * dy;
            double residual = Math.Sqrt((pick.X - fx) * (pick.X - fx) + (pick.Y - fy) * (pick.Y - fy));
            candidates.Add(new AipCandidate(s.SegmentId, Math.Round(t, 9), Math.Round(fx, 9), Math.Round(fy, 9),
                Math.Round(residual, 9), residual <= req.Tolerance,
                tRaw < 0 || tRaw > 1 ? "clamp(구간 밖 → 끝점)" : "직선 투영"));
        }

        var within = candidates.Where(c => c.WithinTolerance).OrderBy(c => c.Residual).ToList();

        string status;
        string stationId = "";
        string segmentId = "";
        double? tOut = null;
        bool reused = false;
        int created = 0;

        if (within.Count == 0)
        {
            status = "OUTSIDE_TOLERANCE";
            errors.Add("OUTSIDE_TOLERANCE: 허용거리 내 투영 후보 없음 — 신규 발생 없음(외삽 금지).");
            steps.Add($"후보 {candidates.Count}건 모두 허용거리 {req.Tolerance.ToString("G6", CultureInfo.InvariantCulture)} 초과.");
        }
        else if (within.Count > 1 && (within[1].Residual - within[0].Residual) <= req.TieEpsilon)
        {
            status = "AMBIGUOUS_PROJECTION";
            errors.Add("AMBIGUOUS_PROJECTION: 동률 후보가 있어 임의 최근접 선택 금지 — 후보 전부 보고.");
            steps.Add("동률 후보: " + string.Join(";", within.Select(c =>
                c.SegmentId + "@t=" + c.T.ToString("G6", CultureInfo.InvariantCulture) +
                " residual=" + c.Residual.ToString("G6", CultureInfo.InvariantCulture))));
        }
        else
        {
            var best = within[0];
            var sameStation = existing.FirstOrDefault(e => e != null && e.SegmentId == best.SegmentId &&
                Math.Abs(e.T - best.T) <= req.TieEpsilon);
            if (sameStation != null)
            {
                status = "REUSED_EXISTING";
                stationId = sameStation.StationId ?? "";
                segmentId = best.SegmentId;
                tOut = best.T;
                reused = true;
                steps.Add($"기존 측점 '{stationId}' 재사용(동일 구간 t={best.T.ToString("G6", CultureInfo.InvariantCulture)}) — 신규 occurrence 0.");
            }
            else
            {
                bool dupish = existing.Any(e => e != null && e.SegmentId == best.SegmentId &&
                    Math.Abs(e.T - best.T) <= req.DuplicateTolerance);
                if (dupish && req.DupPolicy == AipDupPolicy.REJECT_DUPLICATE)
                {
                    status = "DUPLICATE_STATION";
                    errors.Add("DUPLICATE_STATION: 중복 삽입 정책 REJECT_DUPLICATE — 기존 측점과 중복.");
                }
                else
                {
                    status = req.Mode == AipMode.CREATE ? "CREATED" : "PLANNED";
                    stationId = req.Mode == AipMode.CREATE
                        ? "STN-NEW-" + best.SegmentId + "-" + best.T.ToString("F3", CultureInfo.InvariantCulture)
                        : "STN-PLAN-" + best.SegmentId;
                    segmentId = best.SegmentId;
                    tOut = best.T;
                    created = req.Mode == AipMode.CREATE ? 1 : 0;
                    string action = req.Mode == AipMode.CREATE ? "신규 occurrence 생성" : "신규 occurrence 계획";
                    steps.Add($"구간 '{best.SegmentId}' t={best.T.ToString("G6", CultureInfo.InvariantCulture)} 지점에 {action} (residual {best.Residual.ToString("G6", CultureInfo.InvariantCulture)}).");
                }
            }
        }

        steps.Add($"추가측점생성({req.Mode}) · 선형 '{req.LineId}' rev {req.LineRevision} · pick ({pick.X.ToString("G6", CultureInfo.InvariantCulture)},{pick.Y.ToString("G6", CultureInfo.InvariantCulture)}) · 허용거리 {req.Tolerance.ToString("G6", CultureInfo.InvariantCulture)}.");
        steps.Add("직선 구간은 t=dot(P−A,B−A)/|B−A|² + clamp, 곡선은 evaluator 계약(미지원은 명시) — **근사 투영 금지**.");
        steps.Add("여러 후보의 동률에서는 **임의 최근접 선택 없이 후보만 반환** · 기존 측점 ID/표시 라벨 **재번호 자동 금지**.");
        steps.Add(req.Mode == AipMode.CREATE
            ? "신규 occurrence만 생성하고 기존 후보는 무변경."
            : "QUERY — 생성 없이 후보/계획만 보고.");

        string commitState = status switch
        {
            "CREATED" => "NOT_APPLIED(create plan only)",
            "PLANNED" => "READ_ONLY(query)",
            "REUSED_EXISTING" => "NO_CHANGE(reuse existing)",
            "AMBIGUOUS_PROJECTION" => "REFUSED_AMBIGUOUS",
            "DUPLICATE_STATION" => "REFUSED_DUPLICATE",
            _ => "REFUSED_OUTSIDE_TOLERANCE"
        };

        var prov = new StringBuilder();
        prov.AppendLine("[G-059 추가측점생성 PROVENANCE]");
        prov.AppendLine("no_arbitrary_nearest_selection_among_candidates=TRUE");
        prov.AppendLine("duplicate_insert_policy_explicit=TRUE");
        prov.AppendLine("existing_station_ids_and_labels_not_renumbered=TRUE");
        prov.AppendLine("existing_candidate_reuse_is_no_change=TRUE");
        prov.AppendLine("curve_segments_require_evaluator_contract=TRUE");
        prov.AppendLine("unsupported_curve_explicitly_excluded=TRUE");
        prov.AppendLine("write_scope=NEW_OCCURRENCE_ONLY_OR_EXISTING_REFERENCE");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-GEO-005|TECH-PROFILE-003");

        var manifest = "[ADDSTATION MANIFEST]\nmode=" + req.Mode + "\nline=" + req.LineId +
            "\nline_rev=" + req.LineRevision +
            "\npick=(" + pick.X.ToString("G6", CultureInfo.InvariantCulture) + "," + pick.Y.ToString("G6", CultureInfo.InvariantCulture) + ")" +
            "\ntolerance=" + req.Tolerance.ToString("G6", CultureInfo.InvariantCulture) +
            "\ntie_epsilon=" + req.TieEpsilon.ToString("G6", CultureInfo.InvariantCulture) +
            "\ndup_policy=" + req.DupPolicy +
            "\nsegments=" + segs.Count + "\nunsupported_curve=" + anyUnsupportedCurve +
            "\ncandidates=" + string.Join(";", candidates.Select(c => c.SegmentId + "@" +
                c.T.ToString("G6", CultureInfo.InvariantCulture) + " r=" + c.Residual.ToString("G6", CultureInfo.InvariantCulture))) +
            "\nstatus=" + status + "\nstation=" + stationId + "\nsegment=" + segmentId +
            "\nt=" + (tOut.HasValue ? tOut.Value.ToString("G6", CultureInfo.InvariantCulture) : "NONE") +
            "\ncommit_state=" + commitState;

        var receipt = "[G-059 추가측점생성 RECEIPT]\nstatus=" + status +
            "\ncreated_occurrences=" + created +
            "\nreused_existing=" + reused +
            "\nexisting_station_ids_modified=0\nexisting_labels_renumbered=FALSE" +
            "\nwrite_scope=NEW_OCCURRENCE_ONLY_OR_EXISTING_REFERENCE" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_REMOVE_NEW_OCCURRENCE_BY_RECEIPT";

        return new AipResult(steps, errors, candidates, status, stationId, segmentId, tOut, reused, created,
            true, false, commitState, manifest, prov.ToString(), receipt);
    }

    private static AipResult Refused(List<string> steps, List<string> errors, List<AipCandidate> candidates) =>
        new(steps, errors, candidates, "REFUSED", "", "", null, false, 0, true, false,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}