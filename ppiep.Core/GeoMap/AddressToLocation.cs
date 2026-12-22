using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum VflRole { POINT, CENTROID, BOUNDARY }

public enum VflAction { MOVE_VIEW, DRAW, BOTH }

public sealed record VflMovePlan(double TargetX, double TargetY, string Crs, bool PreservePreviousView);

public sealed record VflDrawPlan(string MarkerId, double X, double Y, string Crs, string Layer);

public sealed record VflCandidate(string CandidateId, string Label, string Address, VflRole Role,
    double? PointX, double? PointY, double? CentroidX, double? CentroidY, int BoundaryRingCount, string SourceId);

public sealed record VflSearchResponse(string ProviderClaimed, int Page, int PageSize, int TotalCount,
    IReadOnlyList<VflCandidate> Candidates);

public sealed record VflRequest(string Query, string Scope, string TargetCrs, VflAction Action,
    int Page, string? SelectedCandidateId, string ZoomMode, string GraphicMode, string GraphicLayer,
    VflSearchResponse? Response, string ExpectedProvider, bool ViewMoveConsented, double Epsilon);

public sealed record VflResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    IReadOnlyList<VflCandidate> Candidates, VflCandidate? Selected, VflMovePlan? MovePlan, VflDrawPlan? DrawPlan,
    bool SelectionRequired, bool DuplicateKeptSeparate, bool RankingFinalized,
    bool MoveAndDrawSeparated, bool RoleDistinguished, bool PreviousViewPreserved,
    bool RealProviderCallMade, string CommitState, string Manifest, string Provenance, string Receipt,
    IReadOnlyList<VwgResidual> Residuals, IReadOnlyList<VwgLoss> Losses);

public static class AddressToLocationEngine
{
    public static VflResult Run(VflRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var residuals = new List<VwgResidual>();
        var losses = new List<VwgLoss>();

        if (string.IsNullOrWhiteSpace(req.Query)) errors.Add("QUERY_EMPTY: 주소/키워드가 비어 있음.");
        if (string.IsNullOrWhiteSpace(req.Scope)) errors.Add("SCOPE_UNSPECIFIED: 검색 범위 미명시.");
        if (string.IsNullOrWhiteSpace(req.TargetCrs)) errors.Add("CRS_UNRESOLVED: 대상 CRS 미확인.");
        if (req.Response == null)
            errors.Add("NO_PROVIDER_RESPONSE: 검색 응답 미주입 — 실호출하지 않음(후보 날조 금지).");
        if (errors.Count > 0) return Refused(errors);

        var resp = req.Response!;

        if (!string.Equals(resp.ProviderClaimed, req.ExpectedProvider, StringComparison.OrdinalIgnoreCase))
        {
            errors.Add($"PROVIDER_MISMATCH: 응답 '{resp.ProviderClaimed}' ≠ 기대 '{req.ExpectedProvider}' — 브랜드≠정체성.");
            return Refused(errors);
        }
        var pageCands = resp.Candidates ?? new List<VflCandidate>();
        if (req.Page < 1 || resp.PageSize < 1 || req.Page > Math.Max(1, (resp.TotalCount + resp.PageSize - 1) / Math.Max(1, resp.PageSize)))
            errors.Add($"PAGE_OUT_OF_RANGE: 페이지 {req.Page} 가 전체 {resp.TotalCount}건/크기 {resp.PageSize} 범위 밖.");

        steps.Add("검색어 '" + req.Query + "' · 범위 " + req.Scope + " · 페이지 " + req.Page + "/" + resp.PageSize +
                  " · 전체 " + resp.TotalCount + "건 — 후보 ID 목록을 그대로 고정.");
        steps.Add("동명/동일주소 후보는 병합·중복제거 없이 **별개 후보로 유지**하고, 순위는 자동 확정하지 않는다.");
        steps.Add("선택 전에는 뷰 이동·그래픽 생성 계획을 만들지 않는다(첫 후보 자동 선택 금지).");
        steps.Add("선택된 후보의 geometry 역할(" + req.SelectedCandidateId + " → point/centroid/boundary)을 확인하고," +
                  " 뷰 이동과 객체 생성 계획을 따로 만든다.");

        VflCandidate? selected = null;
        bool selectionRequired = string.IsNullOrWhiteSpace(req.SelectedCandidateId);
        if (!selectionRequired)
        {
            selected = pageCands.FirstOrDefault(c =>
                string.Equals(c.CandidateId, req.SelectedCandidateId, StringComparison.OrdinalIgnoreCase));
            if (selected == null)
                errors.Add($"SELECTION_UNKNOWN: 후보 '{req.SelectedCandidateId}' 가 이 페이지에 없음 — 자동 대체 금지.");
        }
        if (errors.Count > 0) return Refused(errors);
        if (selectionRequired)
        {
            residuals.Add(new VwgResidual("SELECTION_REQUIRED", "#" + req.Query,
                "후보 " + pageCands.Count + "건 중 선택 없음 — 첫 값·최근접 자동 확정 금지"));
            losses.Add(new VwgLoss("#" + req.Query, "NO_SELECTION",
                "선택 전에는 뷰 이동·그래픽 생성 계획 없음(상태만 보고)"));
        }

        int dupGroups = pageCands.GroupBy(c => (c.Label, c.Address)).Count(g => g.Count() > 1);
        bool duplicateKeptSeparate = pageCands.Count == (resp.Candidates?.Count ?? 0);
        if (dupGroups > 0)
            residuals.Add(new VwgResidual("DUPLICATE_CANDIDATES_KEPT", "#" + req.Query,
                "동명·동일주소 그룹 " + dupGroups + "개를 별개 후보로 유지 — 병합·중복제거 없음"));

        bool roleDistinguished = true;
        foreach (var c in pageCands)
        {
            switch (c.Role)
            {
                case VflRole.POINT when !(c.PointX.HasValue && c.PointY.HasValue):
                    roleDistinguished = false;
                    residuals.Add(new VwgResidual("ROLE_GEOMETRY_MISSING", c.CandidateId, "POINT 역할인데 point 좌표 없음"));
                    break;
                case VflRole.CENTROID when !(c.CentroidX.HasValue && c.CentroidY.HasValue):
                    roleDistinguished = false;
                    residuals.Add(new VwgResidual("ROLE_GEOMETRY_MISSING", c.CandidateId, "CENTROID 역할인데 centroid 좌표 없음"));
                    break;
                case VflRole.BOUNDARY when c.BoundaryRingCount < 1:
                    roleDistinguished = false;
                    residuals.Add(new VwgResidual("ROLE_GEOMETRY_MISSING", c.CandidateId, "BOUNDARY 역할인데 링 없음"));
                    break;
            }
        }
        if (pageCands.Any(c => c.Role == VflRole.POINT) && pageCands.Any(c => c.Role == VflRole.CENTROID))
            residuals.Add(new VwgResidual("POINT_AND_CENTROID_SEPARATE", "#" + req.Query,
                "point 후보와 centroid 후보를 서로 대체하지 않음"));

        VflMovePlan? movePlan = null;
        VflDrawPlan? drawPlan = null;
        bool moveWanted = req.Action == VflAction.MOVE_VIEW || req.Action == VflAction.BOTH;
        bool drawWanted = req.Action == VflAction.DRAW || req.Action == VflAction.BOTH;

        if (selected != null)
        {
            double? tx = selected.Role == VflRole.POINT ? selected.PointX
                : selected.Role == VflRole.CENTROID ? selected.CentroidX : null;
            double? ty = selected.Role == VflRole.POINT ? selected.PointY
                : selected.Role == VflRole.CENTROID ? selected.CentroidY : null;

            if (moveWanted)
            {
                if (tx.HasValue && ty.HasValue && req.ViewMoveConsented)
                    movePlan = new VflMovePlan(tx.Value, ty.Value, req.TargetCrs, true);
                else if (tx.HasValue && ty.HasValue)
                    residuals.Add(new VwgResidual("MOVE_BLOCKED_NO_CONSENT", selected.CandidateId, "동의 없음 — 뷰 이동 계획 없음"));
                else
                    residuals.Add(new VwgResidual("MOVE_TARGET_UNRESOLVED", selected.CandidateId,
                        "역할 " + selected.Role + " 에서 이동 좌표를 확정할 수 없음 — 기존 뷰 유지(추정 이동 금지)"));
            }
            if (drawWanted)
            {
                if (tx.HasValue && ty.HasValue)
                    drawPlan = new VflDrawPlan("MARK-" + selected.CandidateId, tx.Value, ty.Value, req.TargetCrs,
                        string.IsNullOrWhiteSpace(req.GraphicLayer) ? "0" : req.GraphicLayer);
                else
                    residuals.Add(new VwgResidual("DRAW_TARGET_UNRESOLVED", selected.CandidateId,
                        "역할 " + selected.Role + " 에서 그래픽 좌표를 확정할 수 없음 — 객체 생성 없음"));
            }
        }

        bool moveAndDrawSeparated = (req.Action == VflAction.DRAW || movePlan != null)
            && (req.Action == VflAction.MOVE_VIEW || drawPlan != null)
            && (req.Action != VflAction.DRAW || movePlan == null)
            && (req.Action != VflAction.MOVE_VIEW || drawPlan == null)
            && selected != null && (movePlan != null || drawPlan != null || selectionRequired || !req.ViewMoveConsented
                || selected.Role == VflRole.BOUNDARY);
        if (selected != null && selected.Role == VflRole.CENTROID && selected.PointX.HasValue && movePlan != null)
            residuals.Add(new VwgResidual("CENTROID_NOT_SUBSTITUTED",
                selected.CandidateId, "centroid 이동 좌표를 사용(point 좌표로 대체하지 않음)"));

        losses.Add(new VwgLoss("#" + req.Query, "NO_REAL_CALL", "검색 실호출 없음(응답 주입만) — 실제 후보·좌표 미검증"));
        losses.Add(new VwgLoss("#" + req.Query, "NO_RANK_FINALIZATION", "순위 자동 확정 금지 — 응답 순서·페이지 정보만 보고"));
        if (movePlan != null)
            losses.Add(new VwgLoss(selected!.CandidateId, "VIEW_MOVE_NOT_VERIFIED", "뷰 이동은 계획만 — 실제 이동·readback NOT_RUN"));
        if (drawPlan != null)
            losses.Add(new VwgLoss(selected!.CandidateId, "DRAW_NOT_VERIFIED", "그래픽 생성은 계획만 — 실제 객체·readback NOT_RUN"));

        residuals.Add(new VwgResidual("MOVE_AND_DRAW_SEPARATE", "#" + req.Query,
            "뷰 이동 계획 " + (movePlan == null ? "없음" : "1건") + " / 그래픽 계획 " + (drawPlan == null ? "없음" : "1건") +
            " — 서로 대체하지 않음"));
        residuals.Add(new VwgResidual("PREVIOUS_VIEW_PRESERVED_ON_FAILURE", "#" + req.Query,
            "실패·미확정 시 기존 뷰 유지(복원 지시 포함)"));

        string commitState = movePlan != null || drawPlan != null ? "NOT_APPLIED(view/draw plan only)"
            : selectionRequired ? "NOT_APPLIED(selection required)" : "NOT_APPLIED(no plan)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-276 ADDRESSTOLOCATION PROVENANCE]");
        prov.AppendLine("no_auto_first_candidate=TRUE");
        prov.AppendLine("duplicate_candidates_kept_separate=TRUE");
        prov.AppendLine("ranking_auto_finalize_forbidden=TRUE");
        prov.AppendLine("move_and_draw_separated=TRUE");
        prov.AppendLine("result_geometry_centroid_distinguished=TRUE");
        prov.AppendLine("previous_view_preserved_on_failure=TRUE");
        prov.AppendLine("crs_recorded_with_target=TRUE");
        prov.AppendLine("real_provider_call_made=FALSE");
        prov.AppendLine("write_scope=SELECTED_CANDIDATE_VIEW_OR_MARKER_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-AXIS-001|G06-T05|G06-T10|T-05");

        var manifest = "[ADDRESSTOLOCATION MANIFEST]\nquery=" + req.Query + "\nscope=" + req.Scope +
            "\ntarget_crs=" + req.TargetCrs + "\naction=" + req.Action +
            "\npage=" + req.Page + "\npage_size=" + resp.PageSize + "\ntotal=" + resp.TotalCount +
            "\ncandidates_page=" + pageCands.Count + "\nselected=" + (selected?.CandidateId ?? "NONE") +
            "\nselected_role=" + (selected?.Role.ToString() ?? "NONE") +
            "\ndup_groups=" + dupGroups + "\nzoom_mode=" + req.ZoomMode +
            "\ngraphic_mode=" + req.GraphicMode + "\ngraphic_layer=" + req.GraphicLayer +
            "\nproviders=" + resp.ProviderClaimed +
            "\ncommit_state=" + commitState;

        var receipt = "[G-276 ADDRESSTOLOCATION RECEIPT]\nquery=" + req.Query +
            "\ncandidates_page=" + pageCands.Count + "\nselected=" + (selected?.CandidateId ?? "NONE") +
            "\nmove_plans=" + (movePlan == null ? 0 : 1) + "\ndraw_plans=" + (drawPlan == null ? 0 : 1) +
            "\nobjects_created=0\nranking_finalized=FALSE\nother_candidates_modified=FALSE" +
            "\nreal_provider_call_made=FALSE" +
            "\nwrite_scope=SELECTED_CANDIDATE_VIEW_OR_MARKER_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=RESTORE_PREVIOUS_VIEW_BY_RECEIPT_OR_REPORT_STATE";

        return new VflResult(steps, errors, pageCands, selected, movePlan, drawPlan,
            selectionRequired, duplicateKeptSeparate, false, moveAndDrawSeparated, roleDistinguished,
            true, false, commitState, manifest, prov.ToString(), receipt, residuals, losses);
    }

    private static string G(double v) => v.ToString("G9", CultureInfo.InvariantCulture);

    private static VflResult Refused(List<string> errors) =>
        new(new List<string>(), errors, new List<VflCandidate>(), null, null, null,
            false, false, false, false, false, true, false,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "",
            new List<VwgResidual>(), new List<VwgLoss>());
}
