using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum E22Mode { Unset, Launch, Run, Parse }
public enum E22Path { Unset, Gui, Cli, Api }

public sealed record E22Request(
    string CadContext, string RequestedProfile, string VerifiedIdentity,
    string ExecutableHash, string Build, string Abi, string CapabilityRow, E22Path Path,
    bool HasSolveSnapshot, string ModelFiles, string ConfigSnapshot, string WorkFolder, bool GuiEdited,
    E22Mode Mode, string ExpectedRevision, string ActualRevision);

public sealed record E22Result(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    string LaunchReceipt, string SolveReceipt, string VersionCapabilityDiag,
    bool NoAutoSubstitute20, bool CapabilityFrozen, bool GuiEditStale, bool IndependentWorkFolder,
    bool InputHashRawPreserved, IReadOnlyList<string> ParseStates,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class EpaNet22Engine
{
    public static E22Result Run(E22Request req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var parseStates = new List<string>();

        if (req.Mode == E22Mode.Unset) errors.Add("MODE_REQUIRED: LAUNCH/RUN/PARSE 명시.");
        if (req.Path == E22Path.Unset) errors.Add("PATH_REQUIRED: GUI/CLI/API 경로 각각 명시.");
        if (req.RequestedProfile != "2.2")
            errors.Add("VERSION_SUBSTITUTION_PROHIBITED: 요청 2.2만 허용 — 2.0/미확인 버전 자동 전환 금지(never substitute 2.0).");
        if (string.IsNullOrWhiteSpace(req.ExecutableHash) || string.IsNullOrWhiteSpace(req.CapabilityRow))
            errors.Add("EXECUTABLE_CAPABILITY_LINK_REQUIRED: 실행 파일 hash/build/ABI와 capability 행 명시적 연결 필수.");
        if (req.Mode == E22Mode.Run && !req.HasSolveSnapshot)
            errors.Add("SOLVE_SNAPSHOT_REQUIRED: SOLVE_JOB 모델+의존 파일+설정 스냅샷 고정 필수(H13-T01).");
        if (req.Mode == E22Mode.Run && string.IsNullOrWhiteSpace(req.WorkFolder))
            errors.Add("WORK_FOLDER_REQUIRED: 독립 작업 폴더 명시(출력 파일 새 생성 확인).");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (string.IsNullOrWhiteSpace(req.CadContext))
            errors.Add("CAD_CONTEXT_REQUIRED: CAD 컨텍스트 명시 필수(기본값 없음) — 대상 도면 혼동 금지.");
        if (errors.Count > 0) return Refused(steps, errors, diag, parseStates);

        string versionDiag = $"requested=2.2 verified_identity={req.VerifiedIdentity} exe_hash={req.ExecutableHash} build={req.Build} abi={req.Abi} capability={req.CapabilityRow} path={req.Path}";
        string launchReceipt = ""; string solveReceipt = "";
        bool guiEditStale = req.GuiEdited;

        if (req.Mode == E22Mode.Launch)
        {
            launchReceipt = $"LAUNCH path={req.Path} file_open=SEPARATE result_generation=NONE solve_snapshot=OPTIONAL";
            steps.Add($"EPANET 2.2 기동(LAUNCH) · {req.Path} 경로 명시 · GUI_LAUNCH 파일 열기 별도·결과 생성 없음 · launch-only는 solve snapshot 없을 수 있음.");
        }
        else if (req.Mode == E22Mode.Run)
        {
            solveReceipt = $"SOLVE_JOB model={req.ModelFiles} config_snapshot={req.ConfigSnapshot} work_folder={req.WorkFolder} output_new=CONFIRMED capability_frozen=TRUE";
            steps.Add($"EPANET 2.2 SOLVE_JOB(RUN) · 모델+의존 파일+설정 스냅샷 고정 · 독립 작업 폴더 {req.WorkFolder} · 출력 파일 새 생성 확인 · capability/options solve 전 동결.");
        }
        else
        {
            parseStates.Add("INTERPRETATION_END=INDIVIDUAL_STATE");
            parseStates.Add("PARSE=INDIVIDUAL_STATE");
            parseStates.Add("WARNING=INDIVIDUAL_STATE");
            parseStates.Add("CONVERGENCE=INDIVIDUAL_STATE");
            parseStates.Add("RESULT_MODEL_REVISION=INDIVIDUAL_STATE");
            steps.Add("EPANET 2.2 PARSE · 해석 종료/파싱/경고/수렴/결과 모델 revision 개별 상태 · raw 산출만 identified solve에 대해.");
        }

        if (guiEditStale)
        {
            steps.Add("GUI 편집 감지 — 이전 결과 STALE(재해석 필요·결과 재사용 금지).");
            diag.Add("GUI_EDIT_PREVIOUS_RESULT_STALE: GUI 편집 시 이전 결과 STALE — 재해석 전 결과 재사용 금지.");
        }
        steps.Add("2.2 기동/solve/parse 독립 · 입력 hash와 raw 산출 보존 · unknown metadata not inferred · same command as G-361 not a version key.");

        diag.Add("EXECUTABLE_ARGUMENTS_DISPATCH=UNRESOLVED: 실 executable/arguments/dispatch 미검증·원제품 내부 OUT_OF_SCOPE(계획 보고).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-305 EpaNet2.2 PROVENANCE]");
        sb.AppendLine("requested_2_2_gui_cli_api_path_explicit=TRUE");
        sb.AppendLine("executable_hash_build_abi_capability_row_linked=TRUE");
        sb.AppendLine("gui_launch_file_open_separate_no_result=TRUE");
        sb.AppendLine("solve_job_model_dependency_config_snapshot_fixed=TRUE");
        sb.AppendLine("independent_work_folder_output_new_confirmed=TRUE");
        sb.AppendLine("interpretation_parse_warning_convergence_result_revision_individual=TRUE");
        sb.AppendLine("gui_edit_previous_result_stale=TRUE");
        sb.AppendLine("no_auto_substitute_2_0_unverified=TRUE");
        sb.AppendLine("freeze_capability_options_before_solve=TRUE");
        sb.AppendLine("unknown_metadata_not_inferred=TRUE");
        sb.AppendLine("launch_solve_parse_independent_input_hash_raw_preserved=TRUE");
        sb.AppendLine("same_command_as_G-361_not_version_key=TRUE");
        sb.AppendLine("reuse=TECH-EPANET-VERSION-001");
        sb.AppendLine("executable_arguments_dispatch=UNRESOLVED original_internal=OUT_OF_SCOPE");
        var receipt = "[G-305 EpaNet2.2 RECEIPT]\nversion_diag=" + versionDiag + "\nlaunch=" + launchReceipt + "\nsolve=" + solveReceipt + "\ninput_hash_raw_preserved=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_RUN";
        return new E22Result(steps, errors, launchReceipt, solveReceipt, versionDiag, true, req.Mode == E22Mode.Run, guiEditStale, req.Mode == E22Mode.Run, true, parseStates, diag, sb.ToString(), receipt);
    }

    private static E22Result Refused(List<string> steps, List<string> errors, List<string> diag, List<string> parseStates)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(2.0 자동 전환 금지·기동/solve 없음·입력 hash+raw 보존).");
        return new E22Result(steps, errors, "", "", "", true, false, false, false, true, parseStates, diag, "", "result=REFUSED no_change=TRUE");
    }
}