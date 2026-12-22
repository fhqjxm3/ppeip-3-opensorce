using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum PlbMode { CREATE }

public sealed record PlbRoute(string RouteId, string OccurrenceId, string DisplayName, double X, double Y);
public sealed record PlbStyle(string Layer, double Height, string GrammarFormat);
public sealed record PlbExistingLabel(string LabelId, string RouteId, string Text, bool UserEdited,
    double X, double Y, string Revision);

public sealed record PlbAnchorCandidate(int Index, double X, double Y, double ConflictDistance,
    string ConflictWith, bool Accepted);
public sealed record PlbLabelPlan(string RouteId, string OccurrenceId, string DisplayName, string Lineage,
    string Text, double X, double Y, string AnchorChoice, string Detail);
public sealed record PlbLoss(string Target, string Kind, string Detail);

public sealed record PlbRequest(
    string ExpectedRouteRevision, string RouteRevision,
    string ExpectedLabelSourceRevision, string LabelSourceRevision,
    IReadOnlyList<PlbRoute> Routes, bool StyleExplicit, PlbStyle Style,
    IReadOnlyList<PlbExistingLabel> ExistingLabels, double ConflictTolerance,
    bool OwnershipChecked, PlbMode Mode, bool CreateConsented);

public sealed record PlbResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<PlbLabelPlan> Labels,
    IReadOnlyList<PlbAnchorCandidate> Anchors, IReadOnlyList<PlbLoss> Losses,
    bool DisplayNameNotIdentity, bool RouteUnchanged, bool UserEditNotOverwritten,
    bool PlacementConflictsExplicit, string CommitState, string Manifest, string Provenance, string Receipt);

public static class PlanLabelEngine
{
    public static PlbResult Run(PlbRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var labels = new List<PlbLabelPlan>();
        var anchors = new List<PlbAnchorCandidate>();
        var losses = new List<PlbLoss>();
        var routes = req.Routes ?? new List<PlbRoute>();
        var existing = req.ExistingLabels ?? new List<PlbExistingLabel>();
        var style = req.Style ?? new PlbStyle("", 0, "");

        if (string.IsNullOrWhiteSpace(req.ExpectedRouteRevision) || req.RouteRevision != req.ExpectedRouteRevision)
            errors.Add($"STALE_LABEL: 노선 revision '{req.RouteRevision}' ≠ '{req.ExpectedRouteRevision}' — 재확인 필요.");
        if (string.IsNullOrWhiteSpace(req.ExpectedLabelSourceRevision) ||
            req.LabelSourceRevision != req.ExpectedLabelSourceRevision)
            errors.Add($"STALE_LABEL: label source revision '{req.LabelSourceRevision}' ≠ '{req.ExpectedLabelSourceRevision}' — 라벨 계보 기록 불가.");
        if (!req.StyleExplicit || style.Height <= 0 || string.IsNullOrWhiteSpace(style.Layer) ||
            string.IsNullOrWhiteSpace(style.GrammarFormat))
            errors.Add("UNSUPPORTED: 표기 문법/스타일(레이어·높이·문법) 미명시 — 기본값 채택 금지.");
        if (!req.CreateConsented) errors.Add("CREATE_CONSENT_REQUIRED: 파생 평면 라벨 생성은 명시 동의 필요.");
        if (routes.Count == 0) errors.Add("UNSUPPORTED: 노선/occurrence 대상 없음.");

        if (errors.Count > 0) return Refused(steps, errors, losses);

        double tol = req.ConflictTolerance > 0 ? req.ConflictTolerance : 1e-6;

        var dupOcc = routes.Where(r => r != null)
            .GroupBy(r => r.OccurrenceId ?? "", StringComparer.Ordinal)
            .Where(g => g.Key.Length > 0 && g.Select(x => x.RouteId).Distinct().Count() > 1)
            .Select(g => g.Key).ToList();

        var sameDisplay = routes.Where(r => r != null)
            .GroupBy(r => r.DisplayName ?? "", StringComparer.Ordinal)
            .Count(g => g.Key.Length > 0 && g.Select(x => x.RouteId).Distinct().Count() > 1);

        foreach (var r in routes)
        {
            if (r == null) continue;
            string rId = r.RouteId ?? "";
            string rOcc = r.OccurrenceId ?? "";
            string rName = r.DisplayName ?? "";
            if (dupOcc.Contains(rOcc))
            {
                losses.Add(new PlbLoss(rId, "AMBIGUOUS_ROUTE",
                    $"occurrence '{r.OccurrenceId}'에 복수 노선 — 라벨 대상 확정 불가(임의 선택 금지)"));
                continue;
            }
            var owned = existing.FirstOrDefault(e => e != null && e.RouteId == rId && e.UserEdited);
            if (owned != null)
            {
                losses.Add(new PlbLoss(rId, "USER_EDIT_CONFLICT",
                    $"사용자 편집 라벨 '{owned.LabelId}' 존재 — 소유권 확인 없이 덮어쓰기 금지"));
                continue;
            }

            var cands = new (int Index, double X, double Y, string Kind)[]
            {
                (0, r.X, r.Y, "PRIMARY"),
                (1, r.X + style.Height, r.Y + style.Height, "ALT_RIGHT_UP"),
                (2, r.X, r.Y - style.Height, "ALT_DOWN"),
                (3, r.X - style.Height, r.Y + style.Height, "ALT_LEFT_UP"),
            };

            PlbAnchorCandidate? chosen = null;
            foreach (var c in cands)
            {
                var hit = existing.FirstOrDefault(e => e != null &&
                    Math.Abs(e.X - c.X) <= tol && Math.Abs(e.Y - c.Y) <= tol && e.RouteId != rId);
                var cand = new PlbAnchorCandidate(c.Index, c.X, c.Y,
                    hit == null ? 0.0 : Math.Sqrt((hit.X - c.X) * (hit.X - c.X) + (hit.Y - c.Y) * (hit.Y - c.Y)),
                    hit == null ? "" : hit.LabelId, hit == null);
                anchors.Add(cand);
                if (hit == null && chosen == null) chosen = cand;
                else if (hit != null)
                    losses.Add(new PlbLoss(rId, "PLACEMENT_CONFLICT",
                        $"앵커 후보 {c.Index}({c.X.ToString("G6", CultureInfo.InvariantCulture)},{c.Y.ToString("G6", CultureInfo.InvariantCulture)})가 '{hit.LabelId}'와 충돌 — 후보로만 기록"));
            }

            string text = style.GrammarFormat
                .Replace("{NAME}", r.DisplayName ?? "")
                .Replace("{ID}", r.RouteId ?? "")
                .Replace("{OCC}", r.OccurrenceId ?? "");

            labels.Add(new PlbLabelPlan(rId, rOcc, rName,
                "ROUTE:" + rId + "@" + req.LabelSourceRevision,
                text, chosen?.X ?? r.X, chosen?.Y ?? r.Y,
                chosen == null ? "NO_FREE_ANCHOR" : "CANDIDATE_" + chosen.Index,
                chosen == null ? "모든 앵커 후보 충돌 — 배치 미확정(후보만 보고)" : "앵커 후보 확정"));
        }

        steps.Add($"평면라벨생성({req.Mode}) · 노선 {routes.Count} · 기존 라벨 {existing.Count} · 문법 '{style.GrammarFormat}' · 스타일 {style.Layer}/{style.Height:G4}.");
        steps.Add("노선/occurrence 키로 대상 확정 — **표시명은 identity가 아님**(동일 표시명 " +
            sameDisplay + "그룹도 각각 별도 라벨·lineage).");
        steps.Add("표기 문법과 스타일은 **별도 적용**하고 label source revision을 계보에 기록.");
        steps.Add("앵커 후보와 **배치 충돌을 명시적 후보로 기록**(자동 이동/덮어쓰기 없음) · 관로 원본 불변.");
        steps.Add($"파생 라벨 계획 {labels.Count}건 · 손실/진단 {losses.Count}건.");

        if (!req.OwnershipChecked)
        {
            losses.Add(new PlbLoss("OWNERSHIP", "OWNERSHIP_CHECK_REQUIRED",
                "기존 라벨 소유권 확인(OwnershipChecked) 미완료 — 사용자 편집 라벨 보호 우선(OWNERSHIP_REQUIRED)"));
        }

        string commitState = !req.OwnershipChecked
            ? "NOT_APPLIED(OWNERSHIP_REQUIRED: 소유권 확인 필요)"
            : labels.Count > 0 ? "NOT_APPLIED(create plan only)" : "NOTHING_TO_PLACE";

        var prov = new StringBuilder();
        prov.AppendLine("[C-029 평면라벨생성 PROVENANCE]");
        prov.AppendLine("display_name_distinct_from_route_id=TRUE");
        prov.AppendLine("display_name_not_identity=TRUE");
        prov.AppendLine("label_source_revision_recorded=TRUE");
        prov.AppendLine("placement_conflicts_are_explicit_candidates=TRUE");
        prov.AppendLine("route_original_unmodified=TRUE");
        prov.AppendLine("user_edited_labels_not_overwritten_without_ownership=TRUE");
        prov.AppendLine("write_scope=DERIVED_PLAN_LABELS_AND_LINEAGE_ONLY");
        prov.AppendLine("reuse=TECH-CAD-001|TECH-PROFILE-003|AL10-T09");

        var manifest = "[PLANLABEL MANIFEST]\nmode=" + req.Mode +
            "\nroute_rev=" + req.RouteRevision + "\nlabel_source_rev=" + req.LabelSourceRevision +
            "\nroutes=" + routes.Count + "\nexisting=" + existing.Count +
            "\ngrammar=" + style.GrammarFormat + "\nlayer=" + style.Layer +
            "\nheight=" + style.Height.ToString("G6", CultureInfo.InvariantCulture) +
            "\nlabels=" + string.Join(";", labels.Select(l => l.Lineage + "=>" + l.Text + "@" + l.AnchorChoice)) +
            "\nsame_display_name_groups=" + sameDisplay +
            "\nlosses=" + string.Join(";", losses.Select(l => l.Target + ":" + l.Kind)) +
            "\ncommit_state=" + commitState;

        var receipt = "[C-029 평면라벨생성 RECEIPT]\nlabels_planned=" + labels.Count +
            "\nderived_objects=" + labels.Count +
            "\nroute_modified=FALSE\nroute_geometry_modified=FALSE" +
            "\nuser_edited_labels_overwritten=0" +
            "\nwrite_scope=DERIVED_PLAN_LABELS_AND_LINEAGE_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_REMOVE_PLANNED_LABELS_BY_RECEIPT";

        return new PlbResult(steps, errors, labels, anchors, losses, true, true, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static PlbResult Refused(List<string> steps, List<string> errors, List<PlbLoss> losses) =>
        new(steps, errors, new List<PlbLabelPlan>(), new List<PlbAnchorCandidate>(), losses,
            true, true, true, true, "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}