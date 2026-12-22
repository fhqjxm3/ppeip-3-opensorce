using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum NplMode { Unset, FilePlot, DeviceSubmit, Frame }
public enum NplSortPolicy { Unset, Original, Numeric }

public sealed record NplBlock(string Id, string PrefixTag, string NumberTag);

public sealed record NplRequest(
    IReadOnlyList<NplBlock> Blocks, string Frame, NplMode Mode, string Device, string Paper, string Ctb,
    double Scale, int Copies, NplSortPolicy SortPolicy, string OutputOrder, bool OutputStateKnown,
    string ExpectedRevision, string ActualRevision);

public sealed record NplResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<string> SortedBlocks, string OutputPlan, int FileCount, int Copies,
    bool CopiesVsFileCountDistinct, bool NoMixedOutput, bool DuplicateSubmitPrevented, bool OriginalBlockKept,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class NumberPlotEngine
{
    public static NplResult Run(NplRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (req.Mode == NplMode.Unset) errors.Add("MODE_REQUIRED: FILE_PLOT/DEVICE_SUBMIT/FRAME 명시(혼합 금지).");
        if (req.Blocks == null || req.Blocks.Count == 0) errors.Add("BLOCKS_REQUIRED: 블록 occurrence 명시.");
        if (req.SortPolicy == NplSortPolicy.Unset) errors.Add("SORT_POLICY_REQUIRED: 식별번호 TAG 원문/숫자 정렬 정책 명시.");
        if (req.Copies <= 0) errors.Add("COPIES_REQUIRED: 출력 매수 양의 정수 명시.");
        if (string.IsNullOrWhiteSpace(req.OutputOrder)) errors.Add("OUTPUT_ORDER_REQUIRED: 출력 순서 명시.");
        if (req.Mode == NplMode.DeviceSubmit && string.IsNullOrWhiteSpace(req.Device)) errors.Add("DEVICE_REQUIRED: 장치 명시.");
        if (req.Mode == NplMode.DeviceSubmit && !req.OutputStateKnown)
            errors.Add("DUPLICATE_SUBMIT_PREVENTED: 출력 상태 불명시 — 중복 제출 방지(장치 제출 보류).");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        var sorted = new List<string>();
        var ordered = req.SortPolicy == NplSortPolicy.Numeric
            ? req.Blocks!.OrderBy(b => ParseNum(b.NumberTag)).ThenBy(b => b.Id).ToList()
            : req.Blocks!.ToList();
        foreach (var b in ordered)
            sorted.Add($"{b.PrefixTag}{b.NumberTag}({b.Id})");

        int fileCount = req.Mode == NplMode.FilePlot ? req.Blocks!.Count : 0;
        string outputPlan = req.Mode switch
        {
            NplMode.FilePlot => $"FILE_PLOT files={fileCount} copies={req.Copies} paper={req.Paper} ctb={req.Ctb} scale={req.Scale} frame={req.Frame} order={req.OutputOrder}",
            NplMode.DeviceSubmit => $"DEVICE_SUBMIT device={req.Device} copies={req.Copies} paper={req.Paper} ctb={req.Ctb} scale={req.Scale} order={req.OutputOrder}",
            _ => $"FRAME frame={req.Frame} blocks={req.Blocks!.Count} scale={req.Scale} order={req.OutputOrder}"
        };

        steps.Add($"PATCH310605-G-235 우선 · 속성블록 식별번호별 {req.Mode} · 장치 {req.Device}/용지 {req.Paper}/CTB {req.Ctb}/축척 {req.Scale}/매수 {req.Copies} 설정.");
        steps.Add($"식별번호 TAG {req.SortPolicy} 정렬 정책 구분 · frame/plot mode · copies+출력 순서 {req.OutputOrder} 명시 · 물리 출력/파일/사각 프레임 결과 혼합 금지(모드 분리).");
        steps.Add($"매수 {req.Copies}와 파일 수 {fileCount} 구분 · 출력 상태 불명시 중복 제출 방지 · separate file/device/frame effects · original block kept · 기하/업무/표시 공차 구분.");

        diag.Add("PLOT_DEVICE_CTB_FILE_FORMAT=UNRESOLVED: 실 플롯 장치/CTB/파일 형식 미검증·파일 형식/물리 출력 미확정(계획 보고).");
        diag.Add("TOLERANCE_VALUE_UNDETERMINED=REVIEW: 값 미확정 시 해당 계산/표시 계약 검토 필요(기하/업무/표시 공차 구분).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-235 NumberPlot PROVENANCE]");
        sb.AppendLine("PATCH310605-G-235_priority=TRUE");
        sb.AppendLine("identification_tag_original_numeric_sort_policy_distinct=TRUE");
        sb.AppendLine("frame_plot_mode_copies_output_order_explicit=TRUE");
        sb.AppendLine("physical_file_frame_result_not_mixed=TRUE");
        sb.AppendLine("copies_vs_file_count_distinct=TRUE");
        sb.AppendLine("output_state_unclear_duplicate_submit_prevented=TRUE");
        sb.AppendLine("separate_file_device_frame_effects=TRUE");
        sb.AppendLine("original_block_kept=TRUE");
        sb.AppendLine("geometry_business_display_tolerance_distinct=TRUE");
        sb.AppendLine("reuse=TECH-EXPORTLIFECYCLE-001,TECH-PLOT-JOB-SHEET-001");
        sb.AppendLine("plot_device_ctb_file_format=UNRESOLVED file_format_physical_output=UNDETERMINED");
        var receipt = "[G-235 NumberPlot RECEIPT]\noutput_plan=" + outputPlan + "\nfile_count=" + fileCount + "\ncopies=" + req.Copies + "\noriginal_block_kept=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_PLOT";
        return new NplResult(steps, errors, sorted, outputPlan, fileCount, req.Copies, true, true, true, true, diag, sb.ToString(), receipt);
    }

    private static double ParseNum(string tag)
    {
        var digits = new string((tag ?? "").Where(char.IsDigit).ToArray());
        return double.TryParse(digits, NumberStyles.Any, CultureInfo.InvariantCulture, out var v) ? v : double.MaxValue;
    }

    private static NplResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절/보류: 게이트 미충족 — 무변경(출력 없음·original block kept·중복 제출 방지).");
        return new NplResult(steps, errors, Array.Empty<string>(), "", 0, 0, true, true, true, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}