using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using PPAP.Results;
using PPAP.Swmm;

namespace ppiep.Core;

public sealed record PpapRunEvidence(
    string RunId, string InputSha256, string ReportSha256, string OutputSha256, string EngineSha256,
    double ContinuityLimit);

public static class PpapSwmmPipeline
{
    public const string EngineRelease = "5.2.4";
    private const string ExecutableHash = "0fe187282e8d90318ad029a5b5661143459d3591292995b7c5e3547953797bde";
    private const string SolverHash = "7bac9983ec031415f04e8e6bdafc4878fd17cb7c3460d3323f41cad78f4a7a92";
    private const string PolicySource = "EPA SWMM 5.2 User’s Manual §8.3 (10% screening example), threshold selected in PPiep";

    public static string? FindBundledEngine()
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(typeof(PpapSwmmPipeline).Assembly.Location)!);
        foreach (string? basePath in new[] { directory.FullName, directory.Parent?.FullName })
        {
            if (basePath == null) continue;
            string engine = Path.Combine(basePath, "Engines", "ppap", "runswmm.exe");
            if (File.Exists(engine)) return engine;
        }
        return null;
    }

    public static SwmmRunResult Plan(string inputPath, string workRoot, double timeoutSeconds, double continuityLimit)
    {
        try
        {
            var request = Prepare(inputPath, workRoot, timeoutSeconds, continuityLimit);
            var expected = request.Input!.ValidateForRun();
            var notes = new[]
            {
                $"PPAP F06 · EPA SWMM {EngineRelease} · 연속성 오차 한도 ±{Number(continuityLimit)}%",
                $"입력 확인: 절점 {expected.Nodes.Count}, 관로 {expected.Links.Count}, 유역 {expected.Catchments.Count}, 보고 {expected.Periods}회",
                $"결과 저장 위치: {request.WorkRoot}",
            };
            return new(notes, Array.Empty<string>(), "", "READY", "NOT_COLLECTED", "INPUT_VALIDATED",
                string.Join(Environment.NewLine, notes));
        }
        catch (Exception ex) when (IsInputError(ex))
        {
            return Rejected("INVALID_INPUT", ex.Message).RunResult;
        }
    }

    public static Task<SwmmPipelineResult> RunAsync(
        string inputPath, string workRoot, double timeoutSeconds, double continuityLimit, CancellationToken token = default) =>
        Task.Run(() => Run(() => Prepare(inputPath, workRoot, timeoutSeconds, continuityLimit), token));

    public static Task<SwmmDiameterStudyResult> RunDiameterStudyAsync(
        SwmmPipelineResult baseline, IReadOnlyDictionary<string, double> diameters, double timeoutSeconds,
        CancellationToken token = default)
    {
        var changes = diameters.ToArray();
        return Task.Run(() =>
        {
            if (baseline.VerifiedInputText == null || baseline.VerifiedEvidence == null || baseline.ParsedReport == null)
                throw new InvalidDataException("검증을 통과한 기준 해석이 필요합니다.");
            token.ThrowIfCancellationRequested();
            if (!baseline.ParsedReport.HasCompleteFloodingSummary ||
                SwmmCliRunner.Sha256Bytes(Encoding.ASCII.GetBytes(baseline.VerifiedInputText)) != baseline.VerifiedEvidence.InputSha256)
                throw new InvalidDataException("기준 INP 해시 또는 범람 요약을 확인할 수 없습니다.");
            var plan = SwmmDiameterStudy.Create(baseline.VerifiedInputText,
                changes.ToDictionary(change => change.Key, change => change.Value, StringComparer.Ordinal));
            string root = Path.GetDirectoryName(baseline.RunResult.RunDir)!;
            double limit = baseline.VerifiedEvidence.ContinuityLimit;
            var alternative = Run(() => Prepare(new InpDocument(plan.AlternativeInput), root, timeoutSeconds, limit), token);
            if (alternative.ParsedReport == null)
                return new SwmmDiameterStudyResult(plan, baseline, alternative, null);
            token.ThrowIfCancellationRequested();
            var comparison = SwmmDiameterStudy.CompareReports(baseline.ParsedReport, alternative.ParsedReport);
            return new SwmmDiameterStudyResult(plan, baseline, alternative, comparison);
        }, token);
    }

    private static SwmmPipelineResult Run(Func<RunRequest> prepare, CancellationToken token)
    {
        if (token.IsCancellationRequested) return Rejected("CANCELLED", "사용자가 실행을 취소했습니다.");

        RunRequest request;
        try
        {
            request = prepare();
            request.Input!.ValidateForRun();
        }
        catch (Exception ex) when (IsInputError(ex))
        {
            return Rejected("INVALID_INPUT", ex.Message);
        }

        try
        {
            string engine = FindBundledEngine() ??
                throw new FileNotFoundException("동봉 수리해석 엔진을 찾을 수 없습니다. PPiep 설치를 확인하세요.");
            CheckEngineFile(engine, ExecutableHash);
            CheckEngineFile(Path.Combine(Path.GetDirectoryName(engine)!, "swmm5.dll"), SolverHash);
            Directory.CreateDirectory(request.WorkRoot!);
            request.EnginePath = engine;
            request.ExpectedEngineSha256 = ExecutableHash;
            request.ExpectedEngineVersion = OutFile.Version;
        }
        catch (Exception ex) when (IsInputError(ex))
        {
            return Rejected("BLOCKED_ENVIRONMENT", ex.Message);
        }

        RunResult result = new SwmmRunner().Run(request, token);
        return BuildResult(result, request.Input!.Text, request.QualityPolicy!.RoutingLimitPercent);
    }

    private static RunRequest Prepare(string inputPath, string workRoot, double timeoutSeconds, double continuityLimit)
    {
        return Prepare(new InpDocument(ReadInputText(inputPath)), workRoot, timeoutSeconds, continuityLimit);
    }

    internal static string ReadInputText(string inputPath)
    {
        if (!File.Exists(inputPath) || !Path.GetExtension(inputPath).Equals(".inp", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("편집할 SWMM .inp 파일을 선택하세요.");
        using var file = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (file.Length > InpDocument.MaxChars + 3)
            throw new InvalidDataException("PPAP 입력 크기 한도(8 MiB)를 초과했습니다.");
        using var reader = new StreamReader(file, new UTF8Encoding(false, true), false);
        return reader.ReadToEnd().TrimStart('\uFEFF');
    }

    private static RunRequest Prepare(InpDocument input, string workRoot, double timeoutSeconds, double continuityLimit)
    {
        if (string.IsNullOrWhiteSpace(workRoot))
            throw new InvalidDataException("결과를 저장할 작업 폴더를 선택하세요.");
        if (!(timeoutSeconds >= 0.01 && timeoutSeconds <= 86400))
            throw new InvalidDataException("제한시간은 0.01~86400초 사이여야 합니다.");
        if (!(continuityLimit >= 0 && continuityLimit <= 10))
            throw new InvalidDataException("연속성 오차 한도는 0~10% 사이여야 합니다.");

        if (input.Rows("REPORT").Any(row => row[0].Equals("FLOWSTATS", StringComparison.OrdinalIgnoreCase) &&
            row.Length > 1 && !row[1].Equals("YES", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("[REPORT]의 FLOWSTATS 옵션은 YES여야 합니다.");
        return new RunRequest
        {
            Input = input,
            WorkRoot = Path.GetFullPath(workRoot),
            Timeout = TimeSpan.FromSeconds(timeoutSeconds),
            QualityPolicy = new ContinuityPolicy(continuityLimit, continuityLimit, PolicySource),
        };
    }

    private static void CheckEngineFile(string path, string expected)
    {
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0 ||
            !string.Equals(SwmmCliRunner.Sha256File(path), expected, StringComparison.Ordinal))
            throw new InvalidDataException($"동봉 엔진 파일 검증 실패: {Path.GetFileName(path)}. PPiep 설치를 확인하세요.");
    }

    private static SwmmPipelineResult BuildResult(RunResult result, string inputText, double continuityLimit)
    {
        var notes = new List<string>
        {
            $"PPAP F06 · EPA SWMM {EngineRelease} · {result.State}",
            $"실행 ID: {result.RunId}",
            $"연속성 오차 한도: ±{Number(continuityLimit)}% (관망 및 유출)",
            $"검증 근거: {PolicySource}",
        };
        var errors = new List<string>();
        if (result.DirectoryPath != null) notes.Add($"실행 폴더: {result.DirectoryPath}");
        if (result.ExitCode.HasValue) notes.Add($"프로세스 종료 코드: {result.ExitCode}");
        if (result.Report != null)
        {
            notes.AddRange(result.Report.ContinuityPercent.Select(p => $"{p.Key}: {Number(p.Value)}%"));
            notes.AddRange(result.Report.Warnings.Select(w => "[경고] " + w));
            errors.AddRange(result.Report.Errors);
        }
        SwmmReportParseResult? report = null;
        string status = result.State.ToString();
        if (result.State == RunState.OutputAcceptedCandidate && result.Output != null && result.Report != null)
        {
            var presentation = SwmmReportParser.Parse(result.Report.Raw);
            if (CanPublish(presentation, result.Output))
            {
                report = presentation;
                status = "VALIDATED";
                notes.Add($"RPT 및 OUT 검증 통과: 절점 {report.NodeDepths.Count}, 관로 {report.LinkFlows.Count}, 보고 {result.Output.Periods}회");
            }
            else
            {
                status = "REPORT_SUMMARY_MISMATCH";
                errors.Add("RPT 요약의 단위·객체·필수 값이 검증된 OUT과 일치하지 않습니다.");
            }
        }
        else
        {
            errors.Add(StatusMessage(result));
            notes.Add($"PPAP: {result.Detail}");
        }

        string? rpt = ArtifactPath(result.DirectoryPath, "result.rpt", result.RptSha256);
        string? output = ArtifactPath(result.DirectoryPath, "result.out", result.OutSha256);
        notes.Add($"engine_sha256={result.EngineSha256}\ninput_sha256={result.InputSha256}\nrpt_sha256={result.RptSha256}\nout_sha256={result.OutSha256}");
        string receipt = string.Join(Environment.NewLine, notes.Concat(errors.Select(e => "[오류] " + e)));
        if (result.DirectoryPath != null)
        {
            try
            {
                File.WriteAllText(Path.Combine(result.DirectoryPath, "run-receipt.txt"), receipt, new UTF8Encoding(false));
                WriteRunMetaJson(result.DirectoryPath, result, status);
            }
            catch (Exception ex) when (IsInputError(ex))
            {
                errors.Add("실행 기록 저장 오류: " + ex.Message);
                status = "RECEIPT_WRITE_FAILED";
                report = null;
                receipt = string.Join(Environment.NewLine, notes.Concat(errors.Select(e => "[오류] " + e)));
            }
        }

        var run = new SwmmRunResult(notes, errors, result.DirectoryPath ?? "", status,
            result.StructuralEvidenceAccepted ? "COMPLETE" : "UNVERIFIED",
            report == null ? "NOT_PUBLISHED" : "PARSED_OK", receipt);
        return new SwmmPipelineResult(run, report, result.EngineErrorCode.HasValue ? EngineRelease : null,
            rpt, output, Array.Empty<string>(), Array.Empty<string>())
        {
            VerifiedInputText = report != null ? inputText : null,
            VerifiedEvidence = report == null ? null : new PpapRunEvidence(result.RunId, result.InputSha256!,
                result.RptSha256!, result.OutSha256!, result.EngineSha256!, continuityLimit),
        };
    }

    private static void WriteRunMetaJson(string directoryPath, RunResult result, string status)
    {
        try
        {
            var meta = new Dictionary<string, object?>
            {
                ["runId"] = result.RunId,
                ["status"] = status,
                ["engineSha256"] = result.EngineSha256,
                ["inputSha256"] = result.InputSha256,
                ["rptSha256"] = result.RptSha256,
                ["outSha256"] = result.OutSha256,
                ["timestampUtc"] = DateTimeOffset.UtcNow.ToString("O"),
            };
            string json = JsonSerializer.Serialize(meta, new JsonSerializerOptions { WriteIndented = true });
            File.WriteAllText(Path.Combine(directoryPath, "run_meta.json"), json, new UTF8Encoding(false));
        }
        catch
        {
        }
    }

        public static string FormatPractitionerSummary(SwmmPipelineResult result, string? inputPath = null)
    {
        if (result == null) return "수리해석 실행 결과가 없습니다.";
        var lines = new List<string>();
        bool ok = result.ParsedReport != null && result.RunResult.Errors.Count == 0;
        lines.Add($"실행 시각: {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        lines.Add($"실행 상태: {(ok ? "정상 완료" : "오류 / 검토 필요")}");
        if (!string.IsNullOrWhiteSpace(inputPath))
            lines.Add($"입력 파일: {Path.GetFileName(inputPath)}");

        if (result.ParsedReport is { } rpt)
        {
            string routingKr = FormatRoutingMethod(rpt.RoutingMethod);
            string cont = rpt.RoutingContinuityErrorPct.HasValue
                ? $"{rpt.RoutingContinuityErrorPct.Value.ToString("0.###", CultureInfo.InvariantCulture)}%"
                : "-";
            lines.Add($"해석 방식: {routingKr}  ·  유량 단위: {rpt.FlowUnits}");
            lines.Add($"해석 요약: 절점 {rpt.NodeDepths.Count}개(범람 {rpt.NodeFloodings.Count}개) · 관로 {rpt.LinkFlows.Count}개(만관/과부하 {rpt.ConduitSurcharges.Count}개) · 연속성 오차 {cont}");
        }

        if (!string.IsNullOrWhiteSpace(result.RunResult.RunDir))
        {
            lines.Add($"결과 폴더: {result.RunResult.RunDir}");
            lines.Add("생성 파일: result.rpt, result.out, run_meta.json");
        }

        foreach (string w in result.RunResult.Steps.Where(n => n.StartsWith("[경고]", StringComparison.Ordinal)))
            lines.Add(w);
        foreach (string err in result.RunResult.Errors)
            lines.Add("[오류] " + err);

        return string.Join(Environment.NewLine, lines);
    }

        public static string FormatPractitionerSummary(SwmmRunResult planResult, string? inputPath = null)
    {
        if (planResult == null) return "입력 점검 결과가 없습니다.";
        var lines = new List<string>
        {
            $"점검 시각: {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
            $"점검 상태: {(planResult.Errors.Count == 0 ? "입력 정상 (실행 준비 완료)" : "입력 오류 확인 필요")}",
        };
        if (!string.IsNullOrWhiteSpace(inputPath))
            lines.Add($"입력 파일: {Path.GetFileName(inputPath)}");
        foreach (string note in planResult.Steps)
        {
            if (note.IndexOf("sha256", StringComparison.OrdinalIgnoreCase) >= 0) continue;
            if (note.StartsWith("PPAP F06", StringComparison.OrdinalIgnoreCase)) continue;
            lines.Add(note);
        }
        foreach (string err in planResult.Errors)
            lines.Add("[오류] " + err);
        return string.Join(Environment.NewLine, lines);
    }

    private static string FormatRoutingMethod(string? method)
    {
        if (string.IsNullOrWhiteSpace(method)) return "표준 해석";
        string m = method!.Trim();
        if (m.IndexOf("Dynamic", StringComparison.OrdinalIgnoreCase) >= 0) return "동역학 파동 (Dynamic Wave)";
        if (m.IndexOf("Kinematic", StringComparison.OrdinalIgnoreCase) >= 0) return "운동학 파동 (Kinematic Wave)";
        if (m.IndexOf("Steady", StringComparison.OrdinalIgnoreCase) >= 0) return "정상류 (Steady Flow)";
        return m;
    }

    private static bool CanPublish(SwmmReportParseResult report, OutFile output) =>
        report.IsValidResult && string.Equals(report.FlowUnits, output.FlowUnitName, StringComparison.OrdinalIgnoreCase) &&
        Matches(report.NodeDepths.Select(n => n.Id), output.ObjectIds(OutObjectKind.Node)) &&
        Matches(report.LinkFlows.Select(l => l.Id), output.ObjectIds(OutObjectKind.Link)) &&
        Matches(report.Subcatchments.Select(s => s.Id), output.ObjectIds(OutObjectKind.Catchment)) &&
        report.NodeDepths.All(n => n.AverageDepth.HasValue && n.MaximumDepth.HasValue && n.MaximumHgl.HasValue) &&
        report.LinkFlows.All(l => l.MaxAbsFlow.HasValue && l.MaxVelocity.HasValue);

    private static bool Matches(IEnumerable<string> summaryIds, IReadOnlyList<string> outputIds)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        return summaryIds.All(ids.Add) && ids.SetEquals(outputIds);
    }

    private static string StatusMessage(RunResult result) => result.State switch
    {
        RunState.Cancelled => "사용자가 실행을 취소했습니다.",
        RunState.Timeout => "제한시간을 초과했습니다.",
        RunState.OutputQualityRejected => "연속성 오차가 설정한 한도를 초과했습니다.",
        RunState.OutputWarningReview => "수리해석 경고를 실행 기록에서 확인하세요.",
        RunState.InvalidInput => "입력이 PPAP 실행 프로파일을 충족하지 않습니다.",
        RunState.EngineFailed => "수리해석 엔진이 입력 또는 해석 오류를 보고했습니다.",
        RunState.ProcessFailed => "엔진 실행에 실패했습니다. Microsoft Visual C++ v14 (x64) 설치 및 실행 폴더의 로그를 확인하세요.",
        RunState.ResourceLimitExceeded => "동시 실행 또는 엔진 자원 한도를 초과했습니다.",
        _ => "PPAP 실행 또는 결과 검증에 실패했습니다.",
    };

    private static string? ArtifactPath(string? directory, string name, string? hash) =>
        directory != null && hash != null ? Path.Combine(directory, name) : null;

    private static bool IsInputError(Exception ex) =>
        ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    private static string Number(double number) => number.ToString("0.###", CultureInfo.InvariantCulture);

    private static SwmmPipelineResult Rejected(string status, string message) =>
        new(new SwmmRunResult(Array.Empty<string>(), new[] { message }, "", status, "NOT_COLLECTED", "NOT_PUBLISHED", message),
            null, null, null, null, Array.Empty<string>(), Array.Empty<string>());
}
