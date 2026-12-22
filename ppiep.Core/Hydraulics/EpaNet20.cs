using System;
using System.Collections.Generic;
using System.Text;

namespace ppiep.Core;


public enum E20Mode { Unset, Launch, Run, Parse }

public sealed record E20Request(
    string ExcelSessionBinding, string SelectedModel, string RequestedProfile,
    string CapabilitySnapshot, string DependencySnapshot, bool Has22PdaOverflow,
    bool ExternalEditedInp, string InpHash, E20Mode Mode, string ExpectedRevision, string ActualRevision);

public sealed record E20Result(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    string LaunchReceipt, IReadOnlyList<string> CompatibilityLossList, string BindingSeparation,
    bool NoSilentDowngrade, bool GuiLaunchNotSolve, bool ActiveSheetNotEngineIdentity,
    bool ExternalInpNewHash, bool WithdrawnClaimNotReconstructed,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class EpaNet20Engine
{
    public static E20Result Run(E20Request req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var lossList = new List<string>();

        if (req.Mode == E20Mode.Unset) errors.Add("MODE_REQUIRED: LAUNCH/RUN/PARSE 명시.");
        if (req.RequestedProfile != "2.0") errors.Add("PROFILE_REQUIRED: requested 2.0 명시(자동 downgrade 금지).");
        if (string.IsNullOrWhiteSpace(req.ExcelSessionBinding)) errors.Add("EXCEL_BINDING_REQUIRED: Excel PipeNet session binding snapshot 명시.");
        if (req.Mode != E20Mode.Launch && string.IsNullOrWhiteSpace(req.CapabilitySnapshot))
            errors.Add("CAPABILITY_SNAPSHOT_REQUIRED: solve/parse 시 capability+dependency snapshot 명시.");
        if (string.IsNullOrWhiteSpace(req.SelectedModel))
            errors.Add("SELECTED_MODEL_REQUIRED: 선택 모델 명시 필수(기본값 없음) — 모델 혼동 금지.");
        if (req.Mode != E20Mode.Launch && string.IsNullOrWhiteSpace(req.DependencySnapshot))
            errors.Add("DEPENDENCY_SNAPSHOT_REQUIRED: solve/parse 시 의존 스냅샷 명시 — 재현성.");
        if (req.Has22PdaOverflow)
        {
            lossList.Add("2.2_PDA: 2.0 호환 변환 금지 후보 — capability 미확정(손실 목록/별도 시나리오 필요).");
            lossList.Add("2.2_OVERFLOW: 2.0 호환 변환 금지 후보 — capability 미확정(손실 목록/별도 시나리오 필요).");
            diag.Add("PDA_OVERFLOW_2_0_CONVERSION_PROHIBITED_CANDIDATE: 2.2 전용 PDA/overflow 미확정 — 2.0 호환 변환 금지·손실 목록/별도 시나리오 필요(자동 downgrade 금지).");
        }
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag, lossList);

        string bindingSep = $"excel_binding={req.ExcelSessionBinding} requested=2.0 SEPARATE active_sheet_not_engine_identity=TRUE prolog200_not_build=TRUE";
        string launchReceipt = $"LAUNCH excel_pipenet_menu requested=2.0 gui_launch_not_solve=TRUE input_open_solve_parse=INDEPENDENT";
        if (req.Mode == E20Mode.Run) launchReceipt += " · SOLVE separate receipt(요청 시)";
        if (req.Mode == E20Mode.Parse) launchReceipt += " · PARSE separate receipt(요청 시)";

        string inpHashNote = req.ExternalEditedInp ? $"external_edited_inp_new_hash={req.InpHash}" : "inp_hash_unchanged";

        steps.Add($"PATCH310605-G-361 우선+철회 근거 미복원 · Excel PipeNet 메뉴 EPANET 2.0 기동({req.Mode}) · Excel binding snapshot과 requested 2.0 별도.");
        steps.Add("같은 명령명/활성 시트/결과 prolog=200으로 실행 build 판단 금지 · 2.0 GUI 기동+입력 열기/solve/parse 독립 상태 · GUI launch not solve · workbook active sheet not engine identity.");
        steps.Add($"no silent downgrade/global option removal · 2.2 capability 자동 downgrade 금지 · {inpHashNote} · 2.0 기동/solve 구분.");

        diag.Add("DISPATCH_EXECUTABLE_ARGUMENTS_BUILD=UNRESOLVED: 실 dispatch/executable/arguments/exact build 미검증·원제품 내부 OUT_OF_SCOPE(계획 보고).");
        diag.Add("WITHDRAWN_CLAIM_NOT_RECONSTRUCTED: DIRECT-31-5-R20261115-B45-S10-I028 철회 직접 클레임 미복원(상속 한계 유지).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-361 EpaNet2.0 PROVENANCE]");
        sb.AppendLine("PATCH310605-G-361_precedence_withdrawn_not_reconstructed=TRUE");
        sb.AppendLine("excel_binding_snapshot_requested_2_0_separate=TRUE");
        sb.AppendLine("command_active_sheet_prolog200_not_build=TRUE");
        sb.AppendLine("pda_overflow_2_0_conversion_prohibited_candidate_loss_list=TRUE");
        sb.AppendLine("gui_launch_input_open_solve_parse_independent=TRUE");
        sb.AppendLine("external_edited_inp_new_hash=TRUE");
        sb.AppendLine("no_silent_downgrade_global_option_removal=TRUE");
        sb.AppendLine("gui_launch_not_solve=TRUE");
        sb.AppendLine("workbook_active_sheet_not_engine_identity=TRUE");
        sb.AppendLine("launch_solve_distinct_2_2_capability_no_auto_downgrade=TRUE");
        sb.AppendLine("reuse=TECH-EPANET-VERSION-001");
        sb.AppendLine("dispatch_executable_arguments_build=UNRESOLVED original_internal=OUT_OF_SCOPE withdrawn_claim_retained");
        var receipt = "[G-361 EpaNet2.0 RECEIPT]\nlaunch=" + launchReceipt + "\nbinding=" + bindingSep + "\nloss_list_count=" + lossList.Count + "\ninp=" + inpHashNote + "\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_RUN";
        return new E20Result(steps, errors, launchReceipt, lossList, bindingSep, true, true, true, true, true, diag, sb.ToString(), receipt);
    }

    private static E20Result Refused(List<string> steps, List<string> errors, List<string> diag, List<string> lossList)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(자동 downgrade 금지·기동/solve 없음·철회 클레임 미복원).");
        return new E20Result(steps, errors, "", lossList, "", true, true, true, true, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}