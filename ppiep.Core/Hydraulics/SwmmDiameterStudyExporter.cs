using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ClosedXML.Excel;
using PPAP.Swmm;

namespace ppiep.Core;

public static class SwmmDiameterStudyExporter
{
    public static void ExportXlsx(string path, SwmmDiameterStudyResult study) =>
        WBlockBatchEngine.AtomicWrite(path, BuildWorkbook(study, portable: false));

    internal static byte[] BuildWorkbook(SwmmDiameterStudyResult study, bool portable)
    {
        var result = study.Comparison ?? throw new InvalidDataException("검증을 통과한 대안 해석이 필요합니다.");
        var baseEvidence = study.Baseline.VerifiedEvidence ?? throw new InvalidDataException("기준 실행 증거가 없습니다.");
        var altEvidence = study.Alternative.VerifiedEvidence ?? throw new InvalidDataException("대안 실행 증거가 없습니다.");
        var baseline = study.Baseline.ParsedReport!;
        var alternative = study.Alternative.ParsedReport!;
        var model = new InpDocument(study.Plan.BaselineInput).ValidateForRun();
        string flow = result.FlowUnits;
        string volume = result.VolumeUnit;
        using var workbook = new XLWorkbook();

        Sheet(workbook, "검토 요약", new[] { "항목", "기준", "대안", "증감 (대안 − 기준)" },
            new object?[][]
            {
                new object?[] { "SWMM 엔진", baseline.Version, alternative.Version },
                new object?[] { "추적 방식", result.RoutingMethod },
                new object?[] { "해석 시작", model.Start.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) },
                new object?[] { "해석 종료", model.End.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) },
                new object?[] { "보고 간격 (초)", model.StepSeconds },
                new object?[] { "범람 절점 수", baseline.NodeFloodings.Count, alternative.NodeFloodings.Count,
                    alternative.NodeFloodings.Count - baseline.NodeFloodings.Count },
                new object?[] { $"범람 체적 합계 ({volume}, RPT 반올림 합계)", result.BaselineFloodVolume,
                    result.AlternativeFloodVolume, result.AlternativeFloodVolume - result.BaselineFloodVolume },
                new object?[] { "신규 범람 절점 수", null, result.NewFlooded.Count },
                new object?[] { "범람 해소 절점 수", null, result.ResolvedFlooded.Count },
                new object?[] { "관망 연속성 오차 (%)", baseline.RoutingContinuityErrorPct, alternative.RoutingContinuityErrorPct },
                new object?[] { "강우 유출 연속성 오차 (%)", baseline.RunoffContinuityErrorPct, alternative.RunoffContinuityErrorPct },
                new object?[] { "연속성 한도 (%)", baseEvidence.ContinuityLimit, altEvidence.ContinuityLimit },
                new object?[] { "실행 ID", baseEvidence.RunId, altEvidence.RunId },
                portable ? new object?[] { "실행 자료", "baseline/", "alternative/" } :
                    new object?[] { "실행 폴더", study.Baseline.RunResult.RunDir, study.Alternative.RunResult.RunDir },
                new object?[] { "INP SHA-256", baseEvidence.InputSha256, altEvidence.InputSha256 },
                new object?[] { "RPT SHA-256", baseEvidence.ReportSha256, altEvidence.ReportSha256 },
                new object?[] { "OUT SHA-256", baseEvidence.OutputSha256, altEvidence.OutputSha256 },
                new object?[] { "엔진 SHA-256", baseEvidence.EngineSha256, altEvidence.EngineSha256 },
            });
        Sheet(workbook, "관경 변경", new[] { "관로", $"기준 관경 ({result.DiameterUnit})", $"대안 관경 ({result.DiameterUnit})" },
            study.Plan.Changes.Select(row => new object?[] { row.Id, row.Baseline, row.Alternative }));
        Sheet(workbook, "절점 범람", new[] { "절점", "상태", "기준 지속시간 (hr)", "대안 지속시간 (hr)",
                $"기준 첨두 ({flow})", $"대안 첨두 ({flow})", $"기준 체적 ({volume})", $"대안 체적 ({volume})", $"체적 증감 ({volume})" },
            result.Floods.Select(row => new object?[] { row.Id, row.Status, row.BaselineHours, row.AlternativeHours,
                row.BaselinePeak, row.AlternativePeak, row.BaselineVolume, row.AlternativeVolume, row.VolumeDelta }));
        Sheet(workbook, "관로 수리", new[] { "관로", $"기준 최대유량 ({flow})", $"대안 최대유량 ({flow})",
                "기준 Q/Qfull", "대안 Q/Qfull", "기준 d/D", "대안 d/D" },
            result.Links.Select(row => new object?[] { row.Id, row.BaselinePeak, row.AlternativePeak,
                row.BaselineFlowRatio, row.AlternativeFlowRatio, row.BaselineDepthRatio, row.AlternativeDepthRatio }));
        Sheet(workbook, "방류구 영향", new[] { "방류구", $"기준 첨두 ({flow})", $"대안 첨두 ({flow})",
                $"첨두 증감 ({flow})", $"기준 체적 ({volume})", $"대안 체적 ({volume})" },
            result.Outfalls.Select(row => new object?[] { row.Id, row.BaselinePeak, row.AlternativePeak,
                row.PeakDelta, row.BaselineVolume, row.AlternativeVolume }));

        using var stream = new MemoryStream();
        workbook.SaveAs(stream);
        return stream.ToArray();
    }

    private static void Sheet(XLWorkbook workbook, string name, string[] headers, IEnumerable<object?[]> rows)
    {
        var sheet = workbook.Worksheets.Add(name);
        for (int i = 0; i < headers.Length; i++) sheet.Cell(1, i + 1).Value = headers[i];
        var data = rows.ToArray();
        if (data.Length != 0) sheet.Cell(2, 1).InsertData(data);
        var header = sheet.Range(1, 1, 1, headers.Length);
        header.Style.Font.Bold = true;
        header.Style.Fill.BackgroundColor = XLColor.AliceBlue;
        sheet.SheetView.FreezeRows(1);
        sheet.Columns().AdjustToContents(1, Math.Min(sheet.LastRowUsed()?.RowNumber() ?? 1, 50), 12, 75);
        if (name != "검토 요약" && sheet.LastRowUsed()?.RowNumber() > 1)
            sheet.RangeUsed()!.SetAutoFilter();
    }
}
