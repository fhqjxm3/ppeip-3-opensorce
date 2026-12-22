using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum SimRoutingMode { KinematicWave, DynamicWave, UniformGravity }
public enum SimCapPolicy { NoCap, DesignLimit }
public enum SimRunKind { Run, Parse }

public sealed record FlowSample(double TimeSec, double SignedFlow);
public sealed record EngineSummary(double QPeakSigned, double QPeakTimeSec, double ContinuityErrorPct,
    IReadOnlyList<string> Warnings, bool ReportComplete);
public sealed record CircularRef(double DiameterM, double ManningN, double Slope);

public sealed record FastSimRequest(
    string SnapshotHash,
    string ModelId,
    bool ModelValid,
    SimRoutingMode Mode,
    IReadOnlyList<string> AdapterSupportedModes,
    string EngineVersion,
    double ReportStepSec,
    double RoutingStepSec,
    double DurationSec,
    string FlowUnit,
    double FlowUnitFactorToSi,
    string OutputUnit,
    double OutputUnitFactorFromSi,
    SimRunKind Kind,
    bool EngineAvailable,
    bool ProcessExited,
    int ProcessExitCode,
    IReadOnlyList<FlowSample> Series,
    EngineSummary? Summary,
    CircularRef? Circular,
    bool SiUniformGravityDeclared,
    SimCapPolicy CapPolicy,
    double DesignLimit,
    bool ReportRaw,
    bool ReportStats,
    bool ReportRatio,
    bool ReportContinuity,
    bool ReportScenario,
    int DisplayDecimals);

public sealed record SimStats(int SampleCount, double SampleMaxMagnitude, double SampleMaxSigned,
    double SampleMinSigned, double SamplePeakTimeSec, double TimeResolutionSec);
public sealed record ScenarioPoint(double TimeSec, double RawSigned, double CappedSigned, double Residual);

public sealed record FastSimResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    SimStats? Stats,
    double? QFullNormal,
    string QFullStatus,
    double? Ratio,
    string RatioStatus,
    IReadOnlyList<ScenarioPoint> Scenario,
    double ScenarioResidualTotal,
    string Report,
    string Receipt);

public static class FastSimulationEngine
{
    public static string EngineOption(SimRoutingMode m) => m switch
    {
        SimRoutingMode.KinematicWave => "KINEMATIC_WAVE",
        SimRoutingMode.DynamicWave => "DYNAMIC_WAVE",
        _ => "UNIFORM_GRAVITY_REFERENCE",
    };
    public static string UiLabel(SimRoutingMode m) => m switch
    {
        SimRoutingMode.KinematicWave => "부등류(운동파)",
        SimRoutingMode.DynamicWave => "부등류(동역학파)",
        _ => "등류(균일중력류 참조)",
    };

    private static string F(double d) => d.ToString("0.##########", CultureInfo.InvariantCulture);

    public static FastSimResult Run(FastSimRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var partial = new List<string>();

        if (string.IsNullOrWhiteSpace(req.SnapshotHash) || string.IsNullOrWhiteSpace(req.ModelId))
            errors.Add("INVALID_MODEL: frozen snapshot 해시+모델 ID 명시 필수.");
        if (!req.ModelValid) errors.Add("INVALID_MODEL: 그래프 끝점/모델 검증 실패 선언.");
        if (string.IsNullOrWhiteSpace(req.EngineVersion)) errors.Add("INVALID_MODEL: engine version 명시 필수.");
        if (!req.AdapterSupportedModes.Contains(EngineOption(req.Mode)))
            errors.Add($"UNSUPPORTED_MODE: 어댑터 미지원 mode '{EngineOption(req.Mode)}' (지원: {string.Join(",", req.AdapterSupportedModes)}).");
        if (req.ReportStepSec <= 0 || req.RoutingStepSec <= 0 || req.DurationSec <= 0)
            errors.Add("INVALID_MODEL: report/routing step·duration 양수 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.FlowUnit) || req.FlowUnitFactorToSi <= 0)
            errors.Add("UNKNOWN_UNIT: 유량 단위+SI 환산 factor 명시 필수(추측 금지).");
        if (string.IsNullOrWhiteSpace(req.OutputUnit) || req.OutputUnitFactorFromSi <= 0)
            errors.Add("UNKNOWN_UNIT: 출력 단위+SI→출력 factor 명시 필수(추측 금지).");
        if (req.DisplayDecimals < 0 || req.DisplayDecimals > 15)
            errors.Add("INVALID_MODEL: 표시 소수 자리 0~15.");
        if (req.CapPolicy == SimCapPolicy.DesignLimit && req.DesignLimit <= 0)
            errors.Add("INVALID_MODEL: 설계상한 양수 명시 필수.");
        if (req.Kind == SimRunKind.Run && !req.EngineAvailable)
            errors.Add("ENGINE_UNAVAILABLE: 엔진 실행 경로 부재 — 실행 없음(PARSE 경로 유지).");
        if (errors.Count > 0) return Empty(steps, errors, "거절: 게이트 미충족.");

        steps.Add($"run identity: snapshot={req.SnapshotHash.Substring(0, Math.Min(16, req.SnapshotHash.Length))}… model={req.ModelId} mode={EngineOption(req.Mode)}({UiLabel(req.Mode)}) engine={req.EngineVersion}");
        steps.Add($"시간 구성: report {F(req.ReportStepSec)}s · routing {F(req.RoutingStepSec)}s · duration {F(req.DurationSec)}s · 단위 {req.FlowUnit}(factor {F(req.FlowUnitFactorToSi)}) → 출력 {req.OutputUnit}");
        if (req.ReportStepSec < req.RoutingStepSec)
            steps.Add("시간 해상도 주의: report step < routing step — 보고 해상도가 해석 스텝보다 촘촘(보간 아님·원시 보존).");

        if (req.Kind == SimRunKind.Run)
        {
            steps.Add($"process: exited={(req.ProcessExited ? "예" : "아니오")} code={req.ProcessExitCode} — 유체 유효성과 직교(성공 단정 없음).");
            if (!req.ProcessExited) partial.Add("PARTIAL_RESULT: 프로세스 미종료 — 결과 미확정.");
        }
        if (req.Summary == null || !req.Summary.ReportComplete)
            partial.Add("PARTIAL_RESULT: 엔진 보고 불완전/부재 — parse completeness 별도(시료 통계만 가능).");
        if (req.Series.Count == 0)
            partial.Add("PARTIAL_RESULT: signed flow 시계열 부재 — 시료 통계 불가.");

        SimStats? stats = null;
        var si = req.Series.Select(s => new FlowSample(s.TimeSec, s.SignedFlow * req.FlowUnitFactorToSi)).ToList();
        if (si.Count > 0)
        {
            double maxMag = si.Max(s => Math.Abs(s.SignedFlow));
            double maxSigned = si.Max(s => s.SignedFlow);
            double minSigned = si.Min(s => s.SignedFlow);
            var peak = si.First(s => Math.Abs(s.SignedFlow) == maxMag);
            double res = double.MaxValue;
            for (int i = 1; i < si.Count; i++)
            {
                double dt = si[i].TimeSec - si[i - 1].TimeSec;
                if (dt > 0 && dt < res) res = dt;
            }
            if (res == double.MaxValue) res = 0;
            stats = new SimStats(si.Count, maxMag, maxSigned, minSigned, peak.TimeSec, res);
            steps.Add($"시료 통계(SI): n={stats.SampleCount} max|Q|={F(maxMag)} maxQ={F(maxSigned)} minQ={F(minSigned)} peak@{F(peak.TimeSec)}s 해상도 {F(res)}s — 부호/크기 분리.");
        }
        if (req.Summary != null)
            steps.Add($"엔진 보고(별도 보존): summary peak={F(req.Summary.QPeakSigned)} @{F(req.Summary.QPeakTimeSec)}s · continuity={F(req.Summary.ContinuityErrorPct)}% · 경고 {req.Summary.Warnings.Count}건 — 시료 통계와 혼합 금지.");

        double? qFull = null;
        string qFullStatus;
        if (req.Circular == null) qFullStatus = "NO_CIRCULAR_REF (원형관 참조 미선언)";
        else if (!req.SiUniformGravityDeclared) qFullStatus = "NOT_DECLARED (SI 균일중력류 참조 미선언)";
        else if (req.Circular.Slope <= 0) qFullStatus = "ADVERSE_SLOPE (역경사/평경사 — 등류 참조 침묵 적용 금지)";
        else if (req.Circular.DiameterM <= 0 || req.Circular.ManningN <= 0) qFullStatus = "NONPOSITIVE_PARAM (D/n 양수 필수)";
        else
        {
            double d = req.Circular.DiameterM, n = req.Circular.ManningN, s = req.Circular.Slope;
            double a = Math.PI * d * d / 4.0, r = d / 4.0;
            qFull = (1.0 / n) * a * Math.Pow(r, 2.0 / 3.0) * Math.Sqrt(s);
            qFullStatus = "COMPUTED (SI Manning Q=(1/n)A·R^(2/3)·√S, A=πD²/4, R=D/4 — 균일중력류 한정, 압력류 대체식 아님)";
            steps.Add($"만관 등류 참조 Qfull={F(qFull.Value)} m³/s (D={F(d)} n={F(n)} S={F(s)}) — 엔진 보고 normal reference와 별개 정의.");
        }

        double? ratio = null;
        string ratioStatus;
        if (qFull.HasValue && qFull.Value > 0 && stats != null && stats.SampleMaxMagnitude > 0)
        {
            ratio = stats.SampleMaxMagnitude / qFull.Value;
            ratioStatus = "COMPUTED (max|Q|/Qfull, 양의 동일기준 SI)";
        }
        else ratioStatus = "UNDEFINED_RATIO (N/A — 분모 0/부재 또는 시료 부재)";

        var scenario = new List<ScenarioPoint>();
        double residualTotal = 0;
        if (req.CapPolicy == SimCapPolicy.DesignLimit && si.Count > 0)
        {
            double lim = req.DesignLimit * req.FlowUnitFactorToSi;
            foreach (var s in si)
            {
                double mag = Math.Abs(s.SignedFlow);
                double capped = mag > lim ? Math.Sign(s.SignedFlow) * lim : s.SignedFlow;
                double residual = s.SignedFlow - capped;
                scenario.Add(new ScenarioPoint(s.TimeSec, s.SignedFlow, capped, residual));
                residualTotal += Math.Abs(residual);
            }
            steps.Add($"설계상한 scenario: limit={F(req.DesignLimit)} {req.FlowUnit} → SI {F(lim)} · 초과 {scenario.Count(p => p.Residual != 0)}건 · residual 합 {F(residualTotal)} — raw 불변·새 scenario만.");
        }
        else steps.Add("cap 정책: NoCap — 엔진 결과 무cap(설계상한 변환은 별도 scenario 선언 시만).");

        string report = BuildReport(req, stats, qFull, qFullStatus, ratio, ratioStatus, scenario, residualTotal);
        errors.AddRange(partial);
        string status = errors.Count > 0 ? "PARTIAL" : "OK";
        return new FastSimResult(steps, errors, stats, qFull, qFullStatus, ratio, ratioStatus, scenario, residualTotal,
            report, BuildReceipt(req, stats, qFull, ratio, scenario.Count, status));
    }

    private static string D(double v, FastSimRequest req)
    {
        double outv = v * req.OutputUnitFactorFromSi;
        double r = Math.Round(outv, req.DisplayDecimals, MidpointRounding.AwayFromZero);
        if (r == 0) r = 0.0;
        return r.ToString("F" + req.DisplayDecimals.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);
    }

    private static string BuildReport(FastSimRequest req, SimStats? stats, double? qFull, string qFullStatus,
        double? ratio, string ratioStatus, List<ScenarioPoint> scenario, double residualTotal)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[G-326 FastSimulation 보고서] model={req.ModelId} mode={UiLabel(req.Mode)} engine={req.EngineVersion}");
        sb.AppendLine($"단위: 입력 {req.FlowUnit} → SI → 출력 {req.OutputUnit} (표시 반올림 {req.DisplayDecimals}자리, 원값 불변)");
        if (req.ReportStats && stats != null)
        {
            sb.AppendLine($"시료 통계: n={stats.SampleCount} · max|Q|={D(stats.SampleMaxMagnitude, req)} {req.OutputUnit} · maxQ={D(stats.SampleMaxSigned, req)} · minQ={D(stats.SampleMinSigned, req)} · peak@{F(stats.SamplePeakTimeSec)}s · 해상도 {F(stats.TimeResolutionSec)}s");
        }
        if (req.ReportContinuity && req.Summary != null)
        {
            sb.AppendLine($"연속성(엔진 보고 보존): error={F(req.Summary.ContinuityErrorPct)}% · 경고 {string.Join("; ", req.Summary.Warnings)}");
            sb.AppendLine("acceptance 기준: 사용자/도메인 몫(임계값 고정 없음) — QUALITY_UNRESOLVED는 판정 보류 표식.");
        }
        if (req.ReportRatio)
        {
            sb.AppendLine($"만관 등류 참조: {(qFull.HasValue ? D(qFull.Value, req) + " " + req.OutputUnit : "N/A")} — {qFullStatus}");
            sb.AppendLine($"ratio: {(ratio.HasValue ? F(ratio.Value) : "N/A")} — {ratioStatus}");
        }
        if (req.ReportScenario && scenario.Count > 0)
        {
            sb.AppendLine($"설계상한 scenario(raw 불변): residual 합 {D(residualTotal, req)} {req.OutputUnit}");
            foreach (var p in scenario.Where(p => p.Residual != 0))
                sb.AppendLine($"  t={F(p.TimeSec)}s raw={D(p.RawSigned, req)} capped={D(p.CappedSigned, req)} residual={D(p.Residual, req)}");
        }
        if (req.ReportRaw)
        {
            sb.AppendLine("raw signed series(SI 정규화·원시 부호 보존):");
            foreach (var s in req.Series)
                sb.AppendLine($"  t={F(s.TimeSec)}s Q={F(s.SignedFlow * req.FlowUnitFactorToSi)} m³/s (원시 {F(s.SignedFlow)} {req.FlowUnit})");
        }
        return sb.ToString();
    }

    private static FastSimResult Empty(List<string> steps, List<string> errors, string why)
    {
        steps.Add(why);
        return new FastSimResult(steps, errors, null, null, "REFERENCE_ABSENT", null, "UNDEFINED_RATIO",
            Array.Empty<ScenarioPoint>(), 0, "", "result=REFUSED");
    }

    private static string BuildReceipt(FastSimRequest req, SimStats? stats, double? qFull, double? ratio, int scenarioCount, string status)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-326 FastSimulation RUN RECEIPT]");
        sb.AppendLine($"snapshot_hash={req.SnapshotHash}");
        sb.AppendLine($"model_id={req.ModelId}");
        sb.AppendLine($"routing_mode={EngineOption(req.Mode)}");
        sb.AppendLine($"ui_label={UiLabel(req.Mode)}");
        sb.AppendLine($"engine_version={req.EngineVersion}");
        sb.AppendLine($"report_step={F(req.ReportStepSec)} routing_step={F(req.RoutingStepSec)} duration={F(req.DurationSec)}");
        sb.AppendLine($"flow_unit={req.FlowUnit} factor_to_si={F(req.FlowUnitFactorToSi)}");
        sb.AppendLine($"output_unit={req.OutputUnit} factor_from_si={F(req.OutputUnitFactorFromSi)}");
        sb.AppendLine($"kind={req.Kind}");
        sb.AppendLine($"process_exited={(req.ProcessExited ? "TRUE" : "FALSE")} exit_code={req.ProcessExitCode}");
        sb.AppendLine($"report_complete={(req.Summary != null && req.Summary.ReportComplete ? "TRUE" : "FALSE")}");
        sb.AppendLine($"samples={(stats != null ? stats.SampleCount.ToString(CultureInfo.InvariantCulture) : "0")}");
        sb.AppendLine($"q_full_normal={(qFull.HasValue ? F(qFull.Value) : "N/A")}");
        sb.AppendLine($"q_ratio={(ratio.HasValue ? F(ratio.Value) : "N/A")}");
        sb.AppendLine($"scenario_points={scenarioCount}");
        sb.AppendLine($"result={status}");
        sb.AppendLine("raw_signed_flow=PRESERVED");
        sb.AppendLine("peak_summary_sample_sign=SEPARATE");
        sb.AppendLine("ratio_positive_same_basis_only=TRUE");
        sb.AppendLine("engine_result_cap=FORBIDDEN (design limit=NEW_SCENARIO+RESIDUAL)");
        sb.AppendLine("process_exit_alone_success=FORBIDDEN");
        sb.AppendLine("unit_guessing=FORBIDDEN");
        sb.AppendLine("acceptance_thresholds=USER_DOMAIN (고정 없음)");
        return sb.ToString();
    }
}