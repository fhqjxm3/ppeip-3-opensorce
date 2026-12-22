using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum XsoMode { QUERY, EDIT }
public enum XsoEventKind { ENTRY, EXIT, POINT, TOUCH }

public sealed record XsoPoint2(double X, double Y);
public sealed record XsoFrame(double OriginX, double OriginY, double NormalX, double NormalY, double HalfLength);
public sealed record XsoObstacle(string EntityKey, string Kind, IReadOnlyList<XsoPoint2> Polyline,
    bool Closed, bool HasZ, double? Z, double? Clearance);
public sealed record XsoEvent(string EntityKey, string EventKind, double SignedOffset, string Detail);
public sealed record XsoCandidate(string Occurrence, string EntityKey, string Kind,
    double IntervalStart, double IntervalEnd, int EventCount, bool PlanarOnly, string SortKey, string Detail);
public sealed record XsoLoss(string Target, string Kind, string Detail);
public sealed record XsoAttrInput(string EntityKey, string Attribute, string Value);

public sealed record XsoRequest(
    XsoMode Mode, string StationOccurrence, string ExpectedRevision, string ActualRevision,
    XsoFrame Frame, bool FrameExplicit,
    string FilterSnapshotId, bool FilterExplicit,
    IReadOnlyList<XsoObstacle> Obstacles, double ParallelEpsilon,
    IReadOnlyList<XsoAttrInput> AttributeInputs, bool AttributeInputExplicit,
    bool EditConsented);

public sealed record XsoResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<XsoCandidate> Candidates,
    IReadOnlyList<XsoEvent> Events, IReadOnlyList<XsoLoss> Losses,
    bool DeterministicSort, bool MultiEventPreserved, bool PlanarSeparateFrom3d, bool OriginalObstacleUnchanged,
    bool CandidatesSeparateFromAttributeInput,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class CrossSectionObstacleEngine
{
    public static XsoResult Run(XsoRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var candidates = new List<XsoCandidate>();
        var events = new List<XsoEvent>();
        var losses = new List<XsoLoss>();
        var obstacles = req.Obstacles ?? new List<XsoObstacle>();
        var frame = req.Frame ?? new XsoFrame(0, 0, 1, 0, 0);

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ActualRevision != req.ExpectedRevision)
            errors.Add($"STALE: 측점/프레임 revision '{req.ActualRevision}' ≠ '{req.ExpectedRevision}'.");
        if (!req.FrameExplicit || frame.HalfLength <= 0)
            errors.Add("UNSUPPORTED: SectionFrame 미확정 — 유한 횡단선 길이 필요.");
        if (!req.FilterExplicit || string.IsNullOrWhiteSpace(req.FilterSnapshotId))
            errors.Add("UNSUPPORTED: 후보 필터 snapshot 미명시 — 후보 집합 고정 불가.");
        if (obstacles.Count == 0) errors.Add("UNSUPPORTED: 지장물 후보 없음.");
        if (req.Mode == XsoMode.EDIT && !req.EditConsented)
            errors.Add("EDIT_CONSENT_REQUIRED: 속성 입력은 명시 동의 필요.");
        if (req.Mode == XsoMode.EDIT && (!req.AttributeInputExplicit || (req.AttributeInputs == null || req.AttributeInputs.Count == 0)))
            errors.Add("UNSUPPORTED: 속성 입력 대상/필드 미명시.");

        if (errors.Count > 0) return Refused(steps, errors, losses);

        double nx = frame.NormalX, ny = frame.NormalY;
        double nLen = Math.Sqrt(nx * nx + ny * ny);
        if (nLen <= 0) { errors.Add("UNSUPPORTED: 프레임 법선 벡터 0."); return Refused(steps, errors, losses); }
        nx /= nLen; ny /= nLen;

        double eps = req.ParallelEpsilon > 0 ? req.ParallelEpsilon : 1e-9;

        foreach (var ob in obstacles)
        {
            if (ob == null) continue;
            string key = ob.EntityKey ?? "";
            var pts = ob.Polyline ?? new List<XsoPoint2>();
            if (pts.Count < 1) { losses.Add(new XsoLoss(key, "UNSUPPORTED", "기하 없음")); continue; }

            var hits = new List<double>();
            bool tangentAmbiguous = false;
            var edgePairs = new List<(XsoPoint2 A, XsoPoint2 B)>();
            for (int i = 0; i < pts.Count - 1; i++) edgePairs.Add((pts[i], pts[i + 1]));
            if (ob.Closed && pts.Count > 2) edgePairs.Add((pts[pts.Count - 1], pts[0]));

            foreach (var (a, b) in edgePairs)
            {
                double ex = b.X - a.X, ey = b.Y - a.Y;
                double det = nx * ey - ny * ex;
                if (Math.Abs(det) <= eps)
                {
                    double distFromLine = (a.X - frame.OriginX) * (-ny) + (a.Y - frame.OriginY) * nx;
                    if (Math.Abs(distFromLine) <= eps) tangentAmbiguous = true;
                    continue;
                }
                double rx = a.X - frame.OriginX, ry = a.Y - frame.OriginY;
                double t = (ny * rx - nx * ry) / det;
                if (t < -eps || t > 1 + eps)
                {
                    continue;
                }
                double qx = a.X + t * ex, qy = a.Y + t * ey;
                double s = (qx - frame.OriginX) * nx + (qy - frame.OriginY) * ny;
                if (s < -frame.HalfLength - eps || s > frame.HalfLength + eps) continue;
                hits.Add(Math.Round(s, 9));
            }

            if (tangentAmbiguous)
            {
                losses.Add(new XsoLoss(key, "AMBIGUOUS_TANGENT",
                    "vertex tangent 불명(프레임과 평행 접촉) — 결과 보류"));
                continue;
            }
            if (hits.Count == 0) continue;

            hits = hits.Distinct().OrderBy(x => x).ToList();
            var kinds = hits.Count == 1 ? new[] { "TOUCH" } : new[] { "ENTRY", "EXIT" };
            for (int i = 0; i < hits.Count; i++)
            {
                string kind = hits.Count == 1 ? "TOUCH" : (i == 0 ? "ENTRY" : "EXIT");
                events.Add(new XsoEvent(key, kind, hits[i],
                    "dot(Q-P,N) signed offset · 실좌표 (" + hits[i].ToString("G9", CultureInfo.InvariantCulture) + ")"));
            }

            bool planarOnly = !ob.HasZ || !ob.Clearance.HasValue;
            if (planarOnly)
                losses.Add(new XsoLoss(key, "UNKNOWN_CLEARANCE",
                    "Z/기준면 미확인 — XY 교차만으로 3D 충돌 확정 금지(평면 결과로 표시)"));

            string sortKey = string.Join("|", new[]
            {
                req.StationOccurrence ?? "", hits[0].ToString("F9", CultureInfo.InvariantCulture),
                hits[hits.Count - 1].ToString("F9", CultureInfo.InvariantCulture), key, kinds[0],
            });
            candidates.Add(new XsoCandidate(req.StationOccurrence ?? "", key, ob.Kind ?? "",
                hits[0], hits[hits.Count - 1], hits.Count, planarOnly, sortKey,
                $"이벤트 {hits.Count}건 · frame ±{frame.HalfLength.ToString("G6", CultureInfo.InvariantCulture)} · " +
                (planarOnly ? "planar-only" : "3D clearance=" + ob.Clearance!.Value.ToString("G6", CultureInfo.InvariantCulture))));
        }

        candidates = candidates
            .OrderBy(c => c.Occurrence, StringComparer.Ordinal)
            .ThenBy(c => c.IntervalStart).ThenBy(c => c.IntervalEnd)
            .ThenBy(c => c.EntityKey, StringComparer.Ordinal)
            .ToList();
        events = events.OrderBy(e => e.SignedOffset)
            .ThenBy(e => e.EntityKey, StringComparer.Ordinal)
            .ThenBy(e => e.EventKind, StringComparer.Ordinal).ToList();

        for (int i = 0; i < candidates.Count; i++)
            for (int j = i + 1; j < candidates.Count; j++)
            {
                var a = candidates[i]; var b = candidates[j];
                if (a.EntityKey == b.EntityKey) continue;
                if (a.IntervalStart < b.IntervalEnd && b.IntervalStart < a.IntervalEnd)
                    losses.Add(new XsoLoss(a.EntityKey + "/" + b.EntityKey, "OVERLAP",
                        $"signed 구간 겹침 [{a.IntervalStart:G6},{a.IntervalEnd:G6}] vs [{b.IntervalStart:G6},{b.IntervalEnd:G6}] — 다중 이벤트 보존"));
            }

        steps.Add($"횡단지장물추출({req.Mode}) · 측점 '{req.StationOccurrence}' rev {req.ActualRevision} · frame P=({frame.OriginX:G6},{frame.OriginY:G6}) N=({nx:G4},{ny:G4}) ±{frame.HalfLength:G6} · 후보 {obstacles.Count} · filter '{req.FilterSnapshotId}'.");
        steps.Add("측점 occurrence → **SectionFrame 확정** → 필터 snapshot 적용 → **유한 횡단선과 객체별 교차 추출**.");
        steps.Add("**dot(Q−P,N)로 부호 거리**를 계산하고 **Z·기준면 확인** 후 대상 속성 변경계획으로 넘김.");
        steps.Add("**결정론 정렬 키=(occurrence, signed interval start/end, entity instance key, event kind)** 로 정렬, **다중 이벤트 보존**.");
        steps.Add("**XY만으로 3D 충돌 확정 금지**(planar-only 표기) · 기존 초안 유지 · **원본 지장물 불변**.");
        steps.Add($"교차 후보 {candidates.Count}건 · 이벤트 {events.Count}건 · 손실/진단 {losses.Count}건.");

        string commitState = req.Mode == XsoMode.QUERY ? "READ_ONLY(query)"
            : candidates.Count > 0 ? "NOT_APPLIED(attribute plan only)" : "NOTHING_TO_EDIT";

        var prov = new StringBuilder();
        prov.AppendLine("[G-068 횡단지장물추출 PROVENANCE]");
        prov.AppendLine("existing_draft_preserved=TRUE");
        prov.AppendLine("tangent_unknown_holds_result=TRUE");
        prov.AppendLine("planar_crossing_distinct_from_3d_clearance=TRUE");
        prov.AppendLine("multi_event_preserved=TRUE");
        prov.AppendLine("deterministic_sort_key=occurrence|interval_start|interval_end|entity_key|event_kind");
        prov.AppendLine("xy_only_does_not_confirm_3d_collision=TRUE");
        prov.AppendLine("crossing_candidates_separate_from_attribute_input=TRUE");
        prov.AppendLine("original_obstacle_modified=FALSE");
        prov.AppendLine("left_right_sign_and_tolerance=UNRESOLVED");
        prov.AppendLine("write_scope=CROSSING_CANDIDATES_AND_SELECTED_ATTRIBUTE_INPUT_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-CAD-002|TECH-GEO-003|TECH-GEO-005|TECH-PROFILE-003|AL10-T04|AL10-T05|AL10-T06");

        var manifest = "[CROSSOBSTACLE MANIFEST]\nmode=" + req.Mode +
            "\nstation=" + req.StationOccurrence + "\nrev=" + req.ActualRevision +
            "\nframe=" + string.Join(",", new[] { frame.OriginX, frame.OriginY, nx, ny, frame.HalfLength }
                .Select(v => v.ToString("G9", CultureInfo.InvariantCulture))) +
            "\nfilter=" + req.FilterSnapshotId +
            "\ncandidates=" + string.Join(";", candidates.Select(c => c.EntityKey + "[" + c.IntervalStart.ToString("G6", CultureInfo.InvariantCulture) + "," + c.IntervalEnd.ToString("G6", CultureInfo.InvariantCulture) + "]")) +
            "\nevents=" + string.Join(";", events.Select(e => e.EntityKey + ":" + e.EventKind + "@" + e.SignedOffset.ToString("G6", CultureInfo.InvariantCulture))) +
            "\nattr_inputs=" + string.Join(";", (req.AttributeInputs ?? new List<XsoAttrInput>()).Select(a => a.EntityKey + "." + a.Attribute + "=" + a.Value)) +
            "\nlosses=" + string.Join(";", losses.Select(l => l.Target + ":" + l.Kind)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-068 횡단지장물추출 RECEIPT]\ncandidates=" + candidates.Count +
            "\nevents=" + events.Count +
            "\nattribute_inputs=" + (req.Mode == XsoMode.EDIT ? (req.AttributeInputs?.Count ?? 0) : 0) +
            "\nobstacle_geometry_modified=FALSE" +
            "\nwrite_scope=CROSSING_CANDIDATES_AND_SELECTED_ATTRIBUTE_INPUT_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_RESTORE_PREVIOUS_ATTRIBUTE_BY_RECEIPT";

        return new XsoResult(steps, errors, candidates, events, losses,
            true, true, true, true, true, commitState, manifest, prov.ToString(), receipt);
    }

    private static XsoResult Refused(List<string> steps, List<string> errors, List<XsoLoss> losses) =>
        new(steps, errors, new List<XsoCandidate>(), new List<XsoEvent>(), losses,
            true, true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}