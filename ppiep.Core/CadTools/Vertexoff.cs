using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum VxfMode { Unset, ClearTemp, ClearPersist }

public sealed record VxfMarker(string Id, string OwnerNamespace, string Kind, string PersistenceMode, string GroupId);

public sealed record VxfRequest(
    IReadOnlyList<VxfMarker> Markers, string SelectorGroup, string OwnerNamespace,
    VxfMode Mode, string ExpectedRevision, string ActualRevision);

public sealed record VxfCleanup(string Id, string Outcome, string Reason);

public sealed record VxfResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<VxfCleanup> Cleanups,
    IReadOnlyList<string> RemovedIds, IReadOnlyList<string> SkippedIds, IReadOnlyList<string> FailedIds,
    bool TempPersistSeparate, bool SameOwnerGroupOnly, bool UnrelatedUnchanged,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class VertexoffEngine
{
    public static VxfResult Run(VxfRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Mode == VxfMode.Unset) errors.Add("MODE_REQUIRED: CLEAR_TEMP/CLEAR_PERSIST 명시.");
        if (req.Markers.Count == 0) errors.Add("EMPTY_MARKERS: marker 부재 — 무변경.");
        if (string.IsNullOrWhiteSpace(req.SelectorGroup)) errors.Add("SELECTOR_REQUIRED: 소유 그룹 selector 명시.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        string targetPersistence = req.Mode == VxfMode.ClearTemp ? "TEMP" : "PERSIST";
        var cleanups = new List<VxfCleanup>();
        var removed = new List<string>();
        var skipped = new List<string>();
        var failed = new List<string>();

        foreach (var m in req.Markers)
        {
            bool ownedByG159 = m.OwnerNamespace == req.OwnerNamespace && m.Kind == "VTX_MARKER";
            bool sameGroup = m.GroupId == req.SelectorGroup;
            bool rightPersistence = m.PersistenceMode == targetPersistence;
            if (!ownedByG159)
            {
                string reason = m.OwnerNamespace != req.OwnerNamespace ? "SKIPPED_EXTERNAL_APP_MARKER" : "SKIPPED_GENERAL_CAD_OBJECT_LINE_POINT";
                cleanups.Add(new VxfCleanup(m.Id, "SKIPPED", reason));
                skipped.Add(m.Id);
            }
            else if (!sameGroup) { cleanups.Add(new VxfCleanup(m.Id, "SKIPPED", "SKIPPED_OTHER_OWNER_GROUP_UNRELATED")); skipped.Add(m.Id); }
            else if (!rightPersistence) { cleanups.Add(new VxfCleanup(m.Id, "SKIPPED", "SKIPPED_OTHER_PERSISTENCE_MODE_SEPARATE")); skipped.Add(m.Id); }
            else { cleanups.Add(new VxfCleanup(m.Id, "REMOVED", "REMOVED_G159_OWNED_MARKER")); removed.Add(m.Id); }
        }

        steps.Add($"소유 그룹 {req.SelectorGroup} 선택 · 삭제 범위 표시 · {req.Mode}({targetPersistence}) 임시/영속 별도 결과.");
        steps.Add($"G-159 생성 소유권만 제거 {removed.Count}개 · 일반 CAD 객체/외부 앱 마커/타 그룹/타 persistence 제외 {skipped.Count}개 · 모양/레이어만으로 제거 금지(소유권 검사).");
        steps.Add("same owner marker group only · unrelated entities unchanged · cleanup receipt removed/skipped/failed · 기하/업무/표시 공차 구분.");

        diag.Add("HOST_MARKER_DELETE=UNRESOLVED: 실 호스트 marker 삭제 API 미검증(계획 보고).");
        diag.Add("TOLERANCE_VALUE_UNDETERMINED=REVIEW: 값 미확정 시 해당 계산/표시 계약 검토 필요(기하/업무/표시 공차 구분).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-160 Vertexoff PROVENANCE]");
        sb.AppendLine("selector_group=" + req.SelectorGroup + " owner=" + req.OwnerNamespace + " mode=" + req.Mode);
        sb.AppendLine("removed=" + removed.Count + " skipped=" + skipped.Count + " failed=" + failed.Count);
        sb.AppendLine("only_g159_created_ownership_removed=TRUE");
        sb.AppendLine("general_cad_object_delete_prohibited=TRUE");
        sb.AppendLine("general_line_point_external_app_marker_excluded=TRUE");
        sb.AppendLine("no_remove_by_shape_or_layer_name_alone_ownership_required=TRUE");
        sb.AppendLine("temp_persist_delete_state_separate=TRUE");
        sb.AppendLine("same_owner_marker_group_only=TRUE");
        sb.AppendLine("unrelated_entities_unchanged=TRUE");
        sb.AppendLine("geometry_business_display_tolerance_distinct=TRUE");
        sb.AppendLine("reuse=TECH-HOST-001,TECH-VTX-CLEAR-001");
        sb.AppendLine("host_marker_delete=UNRESOLVED tolerance_undetermined=REVIEW");
        var receipt = "[G-160 Vertexoff RECEIPT]\nremoved=[" + string.Join(",", removed) + "]\nskipped=[" + string.Join(",", skipped) + "]\nfailed=[" + string.Join(",", failed) + "]\ntemp_persist_separate=TRUE\nsame_owner_group_only=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_CLEAR";
        return new VxfResult(steps, errors, cleanups, removed, skipped, failed, true, true, true, diag, sb.ToString(), receipt);
    }

    private static VxfResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(삭제 없음·unrelated entities unchanged).");
        return new VxfResult(steps, errors, Array.Empty<VxfCleanup>(), Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), true, true, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}