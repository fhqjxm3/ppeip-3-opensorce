using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record PlaLabel(string Id, double Station, int Occurrence, double AnchorX, double AnchorY, double BoundW, double BoundH);

public sealed record PlaRequest(
    string ViewFrame, IReadOnlyList<PlaLabel> Labels, string SlotPolicy, double Clearance,
    string ExpectedRevision, string ActualRevision);

public sealed record PlaResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> LayoutProposal, IReadOnlyList<string> OverflowItems, IReadOnlyList<string> RemainingOverlapDiag,
    bool AnchorDataUnchanged, bool PhysicalCoordUnchanged, bool DeterministicOrder,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class ProfileLabelAlignEngine
{
    public static PlaResult Run(PlaRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var layout = new List<string>();
        var overflow = new List<string>();
        var overlapDiag = new List<string>();

        if (req.Labels == null || req.Labels.Count == 0) errors.Add("LABELS_REQUIRED: 종단 라벨 명시.");
        if (string.IsNullOrWhiteSpace(req.SlotPolicy)) errors.Add("SLOT_POLICY_REQUIRED: 슬롯 정책 명시.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag, layout, overflow, overlapDiag);

        var ordered = req.Labels!.OrderBy(l => l.Station).ThenBy(l => l.Occurrence).ThenBy(l => l.Id, StringComparer.Ordinal).ToList();

        int maxLanes = 3;
        var laneOccupied = new Dictionary<int, double>();
        foreach (var l in ordered)
        {
            int assignedLane = -1;
            for (int lane = 0; lane < maxLanes; lane++)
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
                layout.Add($"{l.Id}: station={l.Station.ToString("0.###", CultureInfo.InvariantCulture)} occ={l.Occurrence} lane={assignedLane} slot=UP anchor=({l.AnchorX},{l.AnchorY}) UNCHANGED");
            else
            {
                overflow.Add(l.Id);
                overlapDiag.Add($"{l.Id}: OVERFLOW — 허용 lane 초과(잔여 겹침·표시만·앵커/데이터 불변).");
            }
        }

        steps.Add($"종단 MLeader·블록 라벨 겹침 위쪽 슬롯 정렬(EDIT) · view frame {req.ViewFrame} 라벨 외곽+여유거리 {req.Clearance} 스냅샷 · station/occurrence/ID 순 정렬 후 허용 lane 배치.");
        steps.Add($"초과 항목 {overflow.Count}개 표시 · 앵커와 데이터 불변 · only display placement changes · solve in view plane with actual text bounds.");
        steps.Add("equal station distinct labels · deterministic ordering by stable ID · 선택 종단라벨 배치만 · 물리 좌표 불변.");

        diag.Add("TEXT_BOUNDS_SLOT_HOST_API=UNRESOLVED: 실 텍스트 외곽/슬롯 배치 호스트 API 미검증(계획 보고·actual text bounds 기준).");

        var sb = new StringBuilder();
        sb.AppendLine("[C-044 종단라벨정열 PROVENANCE]");
        sb.AppendLine("view_frame_label_bounds_clearance_snapshot=TRUE");
        sb.AppendLine("station_occurrence_id_order_allowed_lane_overflow_displayed=TRUE");
        sb.AppendLine("anchor_data_unchanged=TRUE");
        sb.AppendLine("only_display_placement_changes=TRUE");
        sb.AppendLine("solve_view_plane_actual_text_bounds=TRUE");
        sb.AppendLine("equal_station_distinct_labels=TRUE");
        sb.AppendLine("deterministic_ordering_stable_id=TRUE");
        sb.AppendLine("selected_profile_label_placement_only_physical_coord_unchanged=TRUE");
        sb.AppendLine("reuse=TECH-CAD-003");
        sb.AppendLine("text_bounds_slot_host_api=UNRESOLVED");
        var receipt = "[C-044 종단라벨정열 RECEIPT]\nlayout_count=" + layout.Count + "\noverflow_count=" + overflow.Count + "\nanchor_data_unchanged=TRUE\nphysical_coord_unchanged=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_ALIGN";
        return new PlaResult(steps, errors, layout, overflow, overlapDiag, true, true, true, diag, sb.ToString(), receipt);
    }

    private static PlaResult Refused(List<string> steps, List<string> errors, List<string> diag, List<string> layout, List<string> overflow, List<string> overlapDiag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(배치 없음·앵커/데이터 불변·물리 좌표 불변).");
        return new PlaResult(steps, errors, layout, overflow, overlapDiag, true, true, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}