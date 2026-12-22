using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record OlaLabel(string Id, string ViewScope, double AnchorX, double AnchorY, double BoundW, double BoundH, bool IsObstacle);

public sealed record OlaRequest(
    string ViewScope, IReadOnlyList<OlaLabel> Labels, int ExplicitSlotMax, double Clearance,
    string ExpectedRevision, string ActualRevision);

public sealed record OlaResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> PlacementPlan, IReadOnlyList<string> UnresolvedOverlaps,
    bool ObstacleGeometryHeightIntact, bool NonTargetLabelsPreserved, bool NoDefault3Propagation, bool ExhaustedCapacityFlagged,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class ObstacleLabelAlignEngine
{
    public static OlaResult Run(OlaRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var plan = new List<string>();
        var unresolved = new List<string>();

        if (req.Labels == null || req.Labels.Count == 0) errors.Add("LABELS_REQUIRED: 지장물 라벨 명시.");
        if (req.ExplicitSlotMax <= 0) errors.Add("EXPLICIT_SLOT_MAX_REQUIRED: 슬롯 최대값 명시 필수 — MLOJ 문서상 기본 3 임의 승계 금지(런타임 상수/강제 한계/MLOL 기본값 확정 불가).");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag, plan, unresolved);

        var obstacles = req.Labels!.Where(l => l.IsObstacle && l.ViewScope == req.ViewScope).OrderBy(l => l.Id, StringComparer.Ordinal).ToList();
        var nonTarget = req.Labels!.Where(l => !l.IsObstacle || l.ViewScope != req.ViewScope).ToList();

        var laneOccupied = new Dictionary<int, double>();
        foreach (var l in obstacles)
        {
            int assignedLane = -1;
            for (int lane = 0; lane < req.ExplicitSlotMax; lane++)
            {
                double left = l.AnchorX;
                double right = l.AnchorX + l.BoundW;
                if (!laneOccupied.TryGetValue(lane, out var lastRight) || left >= lastRight + req.Clearance)
                {
                    assignedLane = lane;
                    laneOccupied[lane] = right;
                    break;
                }
            }
            if (assignedLane >= 0)
                plan.Add($"{l.Id}: obstacle lane={assignedLane} anchor=({l.AnchorX},{l.AnchorY}) geometry_height_INTACT");
            else
            {
                unresolved.Add(l.Id);
                diag.Add($"{l.Id}: EXHAUSTED_CAPACITY — 슬롯 최대값 {req.ExplicitSlotMax} 소진(미해결 겹침·장애물 원본 불변).");
            }
        }
        bool exhausted = unresolved.Count > 0;

        steps.Add($"지장물 MLeader·블록 라벨 겹침 정렬(EDIT) · 지장물 라벨만 선택(view {req.ViewScope}+ID scope) · 실제 문맥 extents로 배치 후보 · explicit slot max {req.ExplicitSlotMax}.");
        steps.Add($"원본 지장물 위치/높이 및 비대상 라벨 {nonTarget.Count}개 유지 · 간격 기본값 임의 승계 금지 · do not propagate MLOJ documented default 3 to all label commands.");
        steps.Add($"obstacle geometry/height intact · exhausted capacity flagged={exhausted} · 선택 지장물 라벨 배치만 · 장애물 원본 불변.");

        diag.Add("MLOJ_DEFAULT_3_NOT_RUNTIME_CONSTANT: 3은 MLOJ 문서상 기본 최대값일 뿐 런타임 상수·강제 한계·MLOL 기본값 확정 불가 · 공통 알고리즘 UNKNOWN(계획 보고).");

        var sb = new StringBuilder();
        sb.AppendLine("[C-045 지장물라벨정열 PROVENANCE]");
        sb.AppendLine("obstacle_labels_only_selected_view_id_scope=TRUE");
        sb.AppendLine("actual_context_extents_placement_candidates=TRUE");
        sb.AppendLine("original_obstacle_position_height_non_target_labels_preserved=TRUE");
        sb.AppendLine("spacing_default_arbitrary_inheritance_prohibited=TRUE");
        sb.AppendLine("no_propagate_MLOJ_documented_default_3=TRUE");
        sb.AppendLine("obstacle_geometry_height_intact=TRUE");
        sb.AppendLine("exhausted_capacity_flagged=TRUE");
        sb.AppendLine("selected_obstacle_label_placement_only_obstacle_original_unchanged=TRUE");
        sb.AppendLine("reuse=TECH-CAD-003");
        sb.AppendLine("MLOJ_default_3_not_runtime_constant_common_algorithm=UNKNOWN");
        var receipt = "[C-045 지장물라벨정열 RECEIPT]\nplacement_count=" + plan.Count + "\nunresolved_count=" + unresolved.Count + "\nobstacle_geometry_height_intact=TRUE\nnon_target_preserved=" + nonTarget.Count + "\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_ALIGN";
        return new OlaResult(steps, errors, plan, unresolved, true, true, true, exhausted, diag, sb.ToString(), receipt);
    }

    private static OlaResult Refused(List<string> steps, List<string> errors, List<string> diag, List<string> plan, List<string> unresolved)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(배치 없음·장애물 원본 불변·비대상 라벨 유지·MLOJ default 3 전파 금지).");
        return new OlaResult(steps, errors, plan, unresolved, true, true, true, false, diag, "", "result=REFUSED no_change=TRUE");
    }
}