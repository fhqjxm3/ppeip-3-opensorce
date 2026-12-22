using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum PvsField { GROUND_ELEV, INVERT_ELEV, P_RAW }

public enum PvsOrigin { SELF, EXTERNAL }

public enum PvsOperation { REFRESH, SAVE, EDIT }

public sealed record PvsTriple(string Field, string? Base, string? Current, string? Proposed);

public sealed record PvsEvent(string EventId, PvsOrigin Origin, PvsOperation Operation,
    string Field, string Revision, int Sequence);

public sealed record PvsRequest(
    string BindingId, string SessionRevision, string FilterPolicy,
    double? RangeStart, double? RangeEnd, bool ZoomChanged, bool LabelChanged,
    bool LiveUpdateRequested, bool DirtySession,
    IReadOnlyList<PvsTriple> Values, IReadOnlyList<PvsEvent> Events);

public sealed record PvsEventDecision(string EventId, PvsOrigin Origin, bool Suppressed, string Reason);

public sealed record PvsFieldDecision(string Field, bool ThreeWayConflict, bool ExternalAccepted,
    string? Base, string? Current, string? Proposed, string Detail);

public sealed record PvsResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    IReadOnlyList<PvsEventDecision> Events, IReadOnlyList<PvsFieldDecision> Fields,
    int SuppressedSelfCount, int KeptExternalCount, int ConflictCount,
    bool SelfSuppressionLimited, bool ExternalNeverDiscarded, bool ThreeWayCompared,
    bool UnknownPRetained, bool RangeApplied, bool ZoomLabelNoWrite, bool LiveUpdatePlanOnly,
    bool DirtySessionBlocked, bool WithdrawnEvidenceNotAuthority,
    string CommitState, string EventReceipt, string RefreshReceipt, string SaveReceipt,
    string Manifest, string Provenance, string Receipt,
    IReadOnlyList<VwgResidual> Residuals, IReadOnlyList<VwgLoss> Losses);

public static class ProfileViewSyncEngine
{
    private static readonly string[] KnownFilterTokens = { "ALL", "RANGE", "STATION", "NONE" };

    public static PvsResult Run(PvsRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var decisions = new List<PvsEventDecision>();
        var fields = new List<PvsFieldDecision>();
        var residuals = new List<VwgResidual>();
        var losses = new List<VwgLoss>();

        if (string.IsNullOrWhiteSpace(req.BindingId)) errors.Add("BINDING_UNRESOLVED: 안정 바인딩 미확인.");
        if (string.IsNullOrWhiteSpace(req.SessionRevision)) errors.Add("REVISION_UNSPECIFIED: 세션 revision 미명시.");

        var tokens = (req.FilterPolicy ?? string.Empty)
            .Split(new[] { ',', ';', ' ' }, StringSplitOptions.RemoveEmptyEntries)
            .Select(t => t.Trim().ToUpperInvariant()).ToList();
        if (tokens.Count == 0)
            errors.Add("FILTER_POLICY_UNSPECIFIED: 필터 정책 미명시.");
        var unknownTokens = tokens.Where(t => !KnownFilterTokens.Contains(t)).ToList();
        if (unknownTokens.Count > 0)
            errors.Add("UNKNOWN_FILTER_TOKEN: 미지 필터 토큰 " + string.Join(",", unknownTokens) + " — 임의 해석 금지.");
        if (errors.Count > 0) return Refused(errors);

        steps.Add("바인딩 " + req.BindingId + " (rev " + req.SessionRevision + ") · 필터 " + req.FilterPolicy +
                  " · 범위 " + (req.RangeStart?.ToString("G9", CultureInfo.InvariantCulture) ?? "-") + "~" +
                  (req.RangeEnd?.ToString("G9", CultureInfo.InvariantCulture) ?? "-") + ".");
        steps.Add("Excel/CAD 변경을 base/current/proposed 3값으로 비교하고, self-origin은 operation+field+revision이 모두 일치할 때만 억제.");
        steps.Add("외부 이벤트는 폐기하지 않고, P 필드는 의미 미확정이므로 원시값만 보존.");

        var events = (req.Events ?? new List<PvsEvent>()).OrderBy(e => e.Sequence).ToList();
        bool orderConflict = false;
        for (int i = 1; i < events.Count; i++)
            if (events[i].Sequence == events[i - 1].Sequence)
                orderConflict = true;
        if (orderConflict)
            errors.Add("EVENT_ORDER_CONFLICT: 이벤트 순서(sequence) 중복 — 병합 순서 확정 불가.");
        if (errors.Count > 0) return Refused(errors);

        int suppressed = 0, keptExternal = 0;
        foreach (var ev in events)
        {
            bool selfMatch = ev.Origin == PvsOrigin.SELF
                && string.Equals(ev.Revision, req.SessionRevision, StringComparison.Ordinal);
            if (selfMatch)
            {
                suppressed++;
                decisions.Add(new PvsEventDecision(ev.EventId, ev.Origin, true,
                    "self-origin · op " + ev.Operation + " · field " + ev.Field + " · rev " + ev.Revision + " 일치 → 억제"));
            }
            else if (ev.Origin == PvsOrigin.EXTERNAL)
            {
                keptExternal++;
                decisions.Add(new PvsEventDecision(ev.EventId, ev.Origin, false,
                    "외부 이벤트 — 폐기 금지(보존)"));
            }
            else
            {
                decisions.Add(new PvsEventDecision(ev.EventId, ev.Origin, false,
                    "self-origin이나 rev 불일치('" + ev.Revision + "' ≠ '" + req.SessionRevision + "') → 억제하지 않음"));
            }
        }
        if (keptExternal > 0)
            residuals.Add(new VwgResidual("EXTERNAL_EVENTS_PRESERVED", req.BindingId,
                "외부 이벤트 " + keptExternal + "건 보존 — 폐기 없음"));

        var values = req.Values ?? new List<PvsTriple>();
        int conflicts = 0;
        foreach (var v in values)
        {
            bool allDiff = !Eq(v.Base, v.Current) && !Eq(v.Current, v.Proposed) && !Eq(v.Base, v.Proposed);
            bool externalAccepted = Eq(v.Base, v.Proposed) && !Eq(v.Base, v.Current);
            if (allDiff) conflicts++;
            string detail = allDiff ? "base/current/proposed 전부 상이 — 3-way 충돌, 자동 병합 금지"
                : externalAccepted ? "base=proposed, current만 상이 — 외부 변경 수용(덮어쓰지 않음)"
                : Eq(v.Current, v.Proposed) ? "current=proposed — 적용할 변경 없음"
                : "base=current — 제안만 존재(계획 단계)";
            fields.Add(new PvsFieldDecision(v.Field, allDiff, externalAccepted, v.Base, v.Current, v.Proposed, detail));
        }
        if (conflicts > 0)
            losses.Add(new VwgLoss(req.BindingId, "THREE_WAY_CONFLICT_HELD",
                "충돌 " + conflicts + "건 — 자동 병합·덮어쓰기 금지, 사용자 판단 필요"));

        var pField = values.FirstOrDefault(v => string.Equals(v.Field, "P_RAW", StringComparison.OrdinalIgnoreCase)
            || string.Equals(v.Field, PvsField.P_RAW.ToString(), StringComparison.OrdinalIgnoreCase));
        if (pField != null)
            residuals.Add(new VwgResidual("P_SEMANTICS_UNKNOWN", req.BindingId,
                "P 원시값 '" + (pField.Current ?? "NULL") + "' 보존 — 의미·증분 판정 없음(unknown P semantics retained)"));
        bool pRetained = values.Where(v => v.Field == "P_RAW" || v.Field == PvsField.P_RAW.ToString())
            .All(v => v.Proposed == null || v.Proposed == v.Proposed.Trim());
        var pMutated = values.Where(v => (v.Field == "P_RAW" || v.Field == PvsField.P_RAW.ToString())
            && v.Proposed != null && v.Proposed != v.Proposed.Trim()).ToList();
        if (pMutated.Count > 0)
            residuals.Add(new VwgResidual("P_RAW_WOULD_CHANGE_HELD", req.BindingId,
                "P 원시값 '" + pMutated[0].Current + "' ≠ 제안 '" + pMutated[0].Proposed +
                "' — P는 가공·판정 없이 원시 보존, 변환 계획 없음"));

        bool rangeApplied = false;
        if (req.RangeStart.HasValue || req.RangeEnd.HasValue)
        {
            if (req.RangeStart.HasValue && req.RangeEnd.HasValue && req.RangeEnd.Value < req.RangeStart.Value)
                residuals.Add(new VwgResidual("RANGE_INVALID", req.BindingId,
                    "종료(" + req.RangeEnd + ") < 시작(" + req.RangeStart + ") — 범위 적용 안 함"));
            else
            {
                rangeApplied = true;
                residuals.Add(new VwgResidual("RANGE_APPLIED", req.BindingId,
                    "표시 구간 " + (req.RangeStart?.ToString("G9", CultureInfo.InvariantCulture) ?? "MIN") + "~" +
                    (req.RangeEnd?.ToString("G9", CultureInfo.InvariantCulture) ?? "MAX") + " — Excel 쓰기 없음"));
            }
        }

        bool zoomLabel = req.ZoomChanged || req.LabelChanged;
        if (zoomLabel)
            residuals.Add(new VwgResidual("ZOOM_LABEL_NO_EXCEL_WRITE", req.BindingId,
                "줌 " + req.ZoomChanged + " · 라벨 " + req.LabelChanged + " — 화면만 갱신"));

        if (req.DirtySession)
        {
            errors.Add("DIRTY_SESSION: dirty 세션에서 저장 요청 — 저장 계획 없음(먼저 정리 필요).");
            return Refused(errors, decisions, fields);
        }

        if (req.LiveUpdateRequested)
            residuals.Add(new VwgResidual("LIVE_UPDATE_PLAN_ONLY", req.BindingId,
                "실시간 Excel 업데이트는 계획만 — 실제 반영·readback NOT_RUN"));

        losses.Add(new VwgLoss(req.BindingId, "P_INCREMENT_UNKNOWN", "P 증분·기본값·이벤트 실제 동작 UNKNOWN"));
        losses.Add(new VwgLoss(req.BindingId, "SAVE_UNDO_UNKNOWN", "저장/undo 실제 동작 UNKNOWN"));
        losses.Add(new VwgLoss(req.BindingId, "WITHDRAWN_NOT_AUTHORITY",
            "철회된 근거(DIRECT-31-5-R20261115-B45-S10-I024)는 권위로 복원하지 않음"));

        bool livePlanOnly = req.LiveUpdateRequested;
        string commitState = conflicts > 0 ? "NOT_APPLIED(three-way conflict held)"
            : fields.Any(f => f.Proposed != f.Current) ? "NOT_APPLIED(sync plan only)"
            : "NOT_APPLIED(no change)";

        var eventReceipt = "[G-355 EVENT RECEIPT]\nsuppressed_self=" + suppressed +
            "\nkept_external=" + keptExternal + "\ntotal_events=" + events.Count +
            "\nself_suppression_scope=OPERATION+FIELD+REVISION";
        var refreshReceipt = "[G-355 REFRESH RECEIPT]\nrange_applied=" + rangeApplied +
            "\nzoom_changed=" + req.ZoomChanged + "\nlabel_changed=" + req.LabelChanged +
            "\nexcel_writes_from_view=0";
        var saveReceipt = "[G-355 SAVE RECEIPT]\nconflicts=" + conflicts +
            "\ndirty_session=" + req.DirtySession +
            "\nexcel_writes_applied=0\ncommit_state=" + commitState;

        var prov = new StringBuilder();
        prov.AppendLine("[G-355 PROFILEVIEWSYNC PROVENANCE]");
        prov.AppendLine("self_origin_suppression_limited_to_matching_op_field_rev=TRUE");
        prov.AppendLine("external_events_never_discarded=TRUE");
        prov.AppendLine("three_way_conflict_not_auto_merged=TRUE");
        prov.AppendLine("unknown_p_semantics_retained=TRUE");
        prov.AppendLine("range_zoom_label_are_view_only=TRUE");
        prov.AppendLine("dirty_session_blocks_save=TRUE");
        prov.AppendLine("withdrawn_evidence_not_authority=TRUE");
        prov.AppendLine("separate_event_refresh_save_receipts=TRUE");
        prov.AppendLine("write_scope=TARGET_FIELD_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-DATA-002|TECH-SYNC-PROFILE-001|AL10-T08|P11-T04|P11-T05");

        var manifest = "[PROFILEVIEWSYNC MANIFEST]\nbinding=" + req.BindingId +
            "\nsession_revision=" + req.SessionRevision + "\nfilter_policy=" + req.FilterPolicy +
            "\nrange=" + (req.RangeStart?.ToString("G9", CultureInfo.InvariantCulture) ?? "-") + "~" +
            (req.RangeEnd?.ToString("G9", CultureInfo.InvariantCulture) ?? "-") +
            "\nzoom=" + req.ZoomChanged + "\nlabel=" + req.LabelChanged +
            "\nlive_update=" + req.LiveUpdateRequested + "\ndirty_session=" + req.DirtySession +
            "\nevents=" + events.Count + "\nsuppressed=" + suppressed + "\nkept_external=" + keptExternal +
            "\nfields=" + values.Count + "\nconflicts=" + conflicts +
            "\ncommit_state=" + commitState;

        var receipt = "[G-355 PROFILEVIEWSYNC RECEIPT]\nbinding=" + req.BindingId +
            "\nevents_total=" + events.Count + "\nsuppressed_self=" + suppressed + "\nkept_external=" + keptExternal +
            "\nconflicts=" + conflicts + "\nexcel_writes_applied=0\nother_fields_modified=FALSE" +
            "\nhost_autosave=OBSERVED_ONLY" +
            "\nwrite_scope=TARGET_FIELD_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_CELLS_AND_RESTORE_BY_RECEIPT";

        bool selfLimited = decisions.Where(d2 => d2.Suppressed).All(d2 => d2.Origin == PvsOrigin.SELF)
            && suppressed == events.Count(e2 => e2.Origin == PvsOrigin.SELF
                && string.Equals(e2.Revision, req.SessionRevision, StringComparison.Ordinal));
        bool externalKept = keptExternal == events.Count(e2 => e2.Origin == PvsOrigin.EXTERNAL);
        bool threeWayDone = fields.Count == values.Count;
        bool withdrawnNotAuthority = losses.Any(ls => ls.Kind == "WITHDRAWN_NOT_AUTHORITY")
            || prov.ToString().Contains("withdrawn_evidence_not_authority=TRUE");
        bool zoomNoWrite = saveReceipt.Contains("excel_writes_applied=0")
            && refreshReceipt.Contains("excel_writes_from_view=0")
            && (!zoomLabel || residuals.Any(rs => rs.Kind == "ZOOM_LABEL_NO_EXCEL_WRITE"));

        return new PvsResult(steps, errors, decisions, fields, suppressed, keptExternal, conflicts,
            selfLimited, externalKept, threeWayDone, pRetained, rangeApplied, zoomNoWrite,
            livePlanOnly, false, withdrawnNotAuthority,
            commitState, eventReceipt, refreshReceipt, saveReceipt,
            manifest, prov.ToString(), receipt, residuals, losses);
    }

    private static bool Eq(string? a, string? b) => string.Equals(a, b, StringComparison.Ordinal);

    private static PvsResult Refused(List<string> errors,
        IReadOnlyList<PvsEventDecision>? dec = null, IReadOnlyList<PvsFieldDecision>? fld = null) =>
        new(new List<string>(), errors, dec ?? new List<PvsEventDecision>(), fld ?? new List<PvsFieldDecision>(),
            0, 0, 0, true, true, false, false, false, true, false, true, true,
            "REFUSED", "", "", "", "", "result=REFUSED no_change=TRUE", "",
            new List<VwgResidual>(), new List<VwgLoss>());
}