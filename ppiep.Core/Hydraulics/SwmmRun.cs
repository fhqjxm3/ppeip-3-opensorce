using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SwmmExecPolicy { RunAndCollect, OpenGuiOnly, CollectOnly }
public enum SwmmProcessState { NotStarted, Exited, Cancelled, TimedOut }

public sealed record SwmmAuxFile(string Path, string FrozenHash, string? CurrentHash, bool Exists);
public sealed record SwmmArtifact(string Path, string RunId, string Hash, long SizeBytes);

public sealed record SwmmRunRequest(
    string EngineRelease,
    string EnginePath,
    bool EngineExists,
    string InputPath,
    string InputFrozenHash,
    string? InputCurrentHash,
    IReadOnlyList<SwmmAuxFile> AuxFiles,
    string JobDir,
    string NewRunId,
    SwmmExecPolicy Policy,
    double TimeoutSec,
    SwmmProcessState ProcessState,
    int ExitCode,
    IReadOnlyList<SwmmArtifact> CollectedArtifacts,
    IReadOnlyList<string> ExistingOldOutputs,
    IReadOnlyList<string> AllowedExtensions,
    IReadOnlyList<string> RequiredArtifactExtensions);

public sealed record SwmmRunResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    string RunDir,
    string ComputationStatus,
    string CompletenessStatus,
    string ParserStatus,
    string Receipt);

public static class SwmmRunEngine
{
    public const string ProfileRelease = "5.2";

    public static SwmmRunResult Run(SwmmRunRequest req) => Run(req, null);

    public static SwmmRunResult Run(SwmmRunRequest req, SwmmReportParseResult? parsedReport)
    {
        var steps = new List<string>();
        var errors = new List<string>();

        if (req.EngineRelease != ProfileRelease)
            errors.Add($"ENGINE_UNAVAILABLE: adapter profile은 SWMM {ProfileRelease} 고정 — '{req.EngineRelease}' 거절(타 release 침묵 적용 금지).");
        if (string.IsNullOrWhiteSpace(req.EnginePath) || !req.EngineExists)
            errors.Add("ENGINE_UNAVAILABLE: 엔진 실행 파일 부재 — 가용성은 실행 성공과 별개(실행 없음).");
        if (string.IsNullOrWhiteSpace(req.InputPath) || string.IsNullOrWhiteSpace(req.InputFrozenHash))
            errors.Add("INPUT_CHANGED: 입력 snapshot 경로+동결 해시 필수.");
        else if (req.InputCurrentHash != null && req.InputCurrentHash != req.InputFrozenHash)
            errors.Add("INPUT_CHANGED: 입력 해시 동결 이후 변경 — 재동결 필요(실행 금지).");
        foreach (var aux in req.AuxFiles)
        {
            if (!aux.Exists) errors.Add($"DEPENDENCY_MISSING: 보조 파일 부재 '{aux.Path}' (상대경로 의존 동결 목록).");
            else if (aux.CurrentHash != null && aux.CurrentHash != aux.FrozenHash)
                errors.Add($"INPUT_CHANGED: 보조 파일 해시 변경 '{aux.Path}' — 재동결 필요.");
        }
        if (string.IsNullOrWhiteSpace(req.JobDir) || string.IsNullOrWhiteSpace(req.NewRunId))
            errors.Add("INPUT_CHANGED: job 디렉터리+새 run ID 명시 필수.");
        if (req.TimeoutSec <= 0) errors.Add("INPUT_CHANGED: timeout 양수 명시 필수.");
        if (req.AllowedExtensions.Count == 0) errors.Add("INPUT_CHANGED: 허용 확장자 profile 명시 필수.");
        if (errors.Count > 0) return Empty(steps, errors, "거절: 게이트 미충족.");

        string runDir = req.JobDir.TrimEnd('/') + "/run-" + req.NewRunId;
        steps.Add($"profile SWMM {ProfileRelease} · 엔진 {req.EnginePath} · 정책 {req.Policy} · timeout {req.TimeoutSec.ToString("0.###", CultureInfo.InvariantCulture)}s");
        steps.Add($"새 run 경로 {runDir} (기존 출력 재사용 금지) · 입력 동결 {req.InputFrozenHash.Substring(0, Math.Min(16, req.InputFrozenHash.Length))}… · 보조 {req.AuxFiles.Count}건 동결.");

        string computation;
        string completeness = "NOT_COLLECTED";
        if (req.Policy == SwmmExecPolicy.OpenGuiOnly)
        {
            computation = "NOT_CLAIMED (GUI 열기만 — 계산 완료 상태 금지)";
            steps.Add("GUI 열기만 모드: 계산 완료 상태 금지(NOT_CLAIMED).");
        }
        else
        {
            switch (req.ProcessState)
            {
                case SwmmProcessState.NotStarted:
                    computation = "REQUESTED (실행 요청 단계 — 결과 수집 별도)";
                    steps.Add("실행 요청만 기록 — 결과 수집은 별개 단계.");
                    break;
                case SwmmProcessState.Exited:
                    computation = $"PROCESS_EXITED code={req.ExitCode} (사실만 — 유체/계산 성공 단정 없음)";
                    steps.Add($"프로세스 종료 사실: exit={req.ExitCode} — engine availability≠run success·성공 단정 금지.");
                    break;
                case SwmmProcessState.Cancelled:
                    computation = "CANCELLED (사용자 취소 — timeout과 별개)";
                    errors.Add("CANCELLED: 사용자 취소 — 부분 산출물만 보존(성공 단정 없음).");
                    break;
                default:
                    computation = "TIMEOUT (시간 초과 — 취소와 별개)";
                    errors.Add("TIMEOUT: 시간 초과 — 부분 산출물만 보존(자동 재시도 없음).");
                    break;
            }
        }

        if (req.CollectedArtifacts.Count > 0 && req.Policy != SwmmExecPolicy.OpenGuiOnly)
        {
            int attributed = 0;
            foreach (var art in req.CollectedArtifacts)
            {
                if (art.RunId != req.NewRunId)
                {
                    errors.Add($"STALE_ARTIFACT: '{art.Path}' run 귀속 불일치({art.RunId} ≠ {req.NewRunId}) — 수용 금지.");
                    continue;
                }
                string ext = System.IO.Path.GetExtension(art.Path).ToLowerInvariant();
                if (!req.AllowedExtensions.Contains(ext))
                {
                    errors.Add($"STALE_ARTIFACT: '{art.Path}' 허용 확장자 외({ext}) — profile 거절.");
                    continue;
                }
                if (req.ExistingOldOutputs.Contains(art.Path))
                {
                    errors.Add($"STALE_OUTPUT: '{art.Path}' 기존 출력 경로 — old output 수용 금지.");
                    continue;
                }
                attributed++;
                steps.Add($"artifact 귀속 OK: {art.Path} (run {art.RunId}, 해시 {art.Hash.Substring(0, Math.Min(16, art.Hash.Length))}…, {art.SizeBytes}B)");
            }
            var missing = req.RequiredArtifactExtensions
                .Where(ext => !req.CollectedArtifacts.Any(a => a.RunId == req.NewRunId && System.IO.Path.GetExtension(a.Path).ToLowerInvariant() == ext))
                .ToList();
            completeness = missing.Count == 0
                ? $"COMPLETE (필수 {string.Join(",", req.RequiredArtifactExtensions)} 전부 귀속)"
                : $"INCOMPLETE (필수 누락: {string.Join(",", missing)})";
            steps.Add($"완결성: {completeness} · 귀속 {attributed}/{req.CollectedArtifacts.Count}.");
        }
        if (req.ExistingOldOutputs.Count > 0)
            steps.Add($"기존 출력 {req.ExistingOldOutputs.Count}건 무시(never accept old output — 새 run만).");

        string parser;
        if (parsedReport == null)
        {
            parser = "PARSER_PROFILE_UNVERIFIED (raw 보존·parse 별도 — report parser profile 미확정)";
        }
        else if (parsedReport.IsValidResult)
        {
            parser = $"PARSED_OK (SWMM {parsedReport.Version}, nodes={parsedReport.NodeDepths.Count}, flooded={parsedReport.NodeFloodings.Count}, links={parsedReport.LinkFlows.Count}, warnings={parsedReport.Warnings.Count})";
        }
        else if (parsedReport.ReportErrors.Count > 0)
        {
            parser = $"PARSED_WITH_ERRORS (errors={parsedReport.ReportErrors.Count}, warnings={parsedReport.Warnings.Count})";
        }
        else
        {
            parser = $"PARSER_ERROR ({string.Join("; ", parsedReport.Errors)})";
        }
        return new SwmmRunResult(steps, errors, runDir, computation, completeness, parser,
            BuildReceipt(req, runDir, computation, completeness, parser));
    }

    private static SwmmRunResult Empty(List<string> steps, List<string> errors, string why)
    {
        steps.Add(why);
        return new SwmmRunResult(steps, errors, "", "REFUSED", "NOT_COLLECTED", "PARSER_PROFILE_UNVERIFIED", "result=REFUSED");
    }

    private static string BuildReceipt(SwmmRunRequest req, string runDir, string computation, string completeness, string parser)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-324 Swmm5.2 RUN RECEIPT]");
        sb.AppendLine($"engine_release={req.EngineRelease} (profile {ProfileRelease})");
        sb.AppendLine($"engine_path={req.EnginePath}");
        sb.AppendLine($"engine_exists={(req.EngineExists ? "TRUE" : "FALSE")}");
        sb.AppendLine($"input={req.InputPath}");
        sb.AppendLine($"input_frozen_hash={req.InputFrozenHash}");
        sb.AppendLine($"aux_frozen={req.AuxFiles.Count}");
        sb.AppendLine($"run_dir={runDir}");
        sb.AppendLine($"run_id={req.NewRunId}");
        sb.AppendLine($"policy={req.Policy}");
        sb.AppendLine($"timeout_sec={req.TimeoutSec.ToString("0.###", CultureInfo.InvariantCulture)}");
        sb.AppendLine($"process_state={req.ProcessState}");
        sb.AppendLine($"exit_code={req.ExitCode}");
        sb.AppendLine($"computation_status={computation}");
        sb.AppendLine($"completeness={completeness}");
        sb.AppendLine($"parser_status={parser}");
        sb.AppendLine($"artifacts_collected={req.CollectedArtifacts.Count}");
        sb.AppendLine($"old_outputs_ignored={req.ExistingOldOutputs.Count}");
        sb.AppendLine("engine_availability_neq_success=TRUE");
        sb.AppendLine("run_request_neq_collection=TRUE");
        sb.AppendLine("cancel_neq_timeout=TRUE");
        sb.AppendLine("old_output_accept=FORBIDDEN");
        sb.AppendLine("gui_only_computation_claim=FORBIDDEN");
        sb.AppendLine("auto_retry=NONE");
        sb.AppendLine("rollback_guarantee=NONE (외부 부작용)");
        return sb.ToString();
    }
}