using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;

namespace ppiep.Core;

public sealed record SwmmReportExportReceipt(
    string OutputPath,
    string Format,
    int RowCount);

public static class SwmmReportExporter
{
    public static SwmmReportExportReceipt ExportXlsx(
        string outputPath,
        SwmmReportParseResult report,
        bool allowOverwrite = false)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("OUTPUT_PATH_REQUIRED: 저장할 Excel 경로를 지정하세요.", nameof(outputPath));
        if (report == null) throw new ArgumentNullException(nameof(report));
        if (File.Exists(outputPath) && !allowOverwrite)
            throw new IOException($"OUTPUT_EXISTS: 이미 존재하는 파일입니다 '{outputPath}'.");

        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        bool isUs = report.FlowUnits is "CFS" or "GPM" or "MGD";
        string lengthUnit = isUs ? "ft" : "m";
        string rainfallUnit = isUs ? "in" : "mm";
        string volumeUnit = isUs ? "10^6 gal" : "10^6 L";
        using var wb = new XLWorkbook();

        var wsSum = wb.Worksheets.Add("요약");
        wsSum.Cell(1, 1).Value = "항목";
        wsSum.Cell(1, 2).Value = "값";
        var summaryRows = new (string K, string V)[]
        {
            ("수리해석 엔진 판본", report.Version),
            ("유량 단위", report.FlowUnits),
            ("추적 방식", report.RoutingMethod),
            ("침투 방식", report.InfiltrationMethod),
            ("해석 완료", report.AnalysisCompleted ? "예" : "아니오"),
            ("유출 연속성 오차(%)", report.RunoffContinuityErrorPct?.ToString("0.###", CultureInfo.InvariantCulture) ?? "N/A"),
            ("관망 추적 연속성 오차(%)", report.RoutingContinuityErrorPct?.ToString("0.###", CultureInfo.InvariantCulture) ?? "N/A"),
            ("절점 수", report.NodeDepths.Count.ToString(CultureInfo.InvariantCulture)),
            ("범람 절점 수", report.NodeFloodings.Count.ToString(CultureInfo.InvariantCulture)),
            ("관로 수", report.LinkFlows.Count.ToString(CultureInfo.InvariantCulture)),
            ("만관/과부하 관로 수", report.ConduitSurcharges.Count.ToString(CultureInfo.InvariantCulture)),
            ("경고 건수", report.Warnings.Count.ToString(CultureInfo.InvariantCulture)),
            ("오류 건수", report.ReportErrors.Count.ToString(CultureInfo.InvariantCulture)),
        };
        for (int i = 0; i < summaryRows.Length; i++)
        {
            wsSum.Cell(i + 2, 1).Value = summaryRows[i].K;
            wsSum.Cell(i + 2, 2).Value = summaryRows[i].V;
        }
        wsSum.Columns().AdjustToContents();

        var floodByNode = report.NodeFloodings.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        var surNodeByNode = report.NodeSurcharges.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        var wsNode = wb.Worksheets.Add("절점_수심_범람");
        string[] nodeHdr = { "절점ID", "유형", $"평균수심({lengthUnit})", $"최대수심({lengthUnit})", $"최대HGL({lengthUnit})", "발생시각", "압력지속(hr)", "범람지속(hr)", $"최대범람량({report.FlowUnits})", $"총범람체적({volumeUnit})" };
        for (int c = 0; c < nodeHdr.Length; c++) wsNode.Cell(1, c + 1).Value = nodeHdr[c];
        for (int i = 0; i < report.NodeDepths.Count; i++)
        {
            var n = report.NodeDepths[i];
            int r = i + 2;
            wsNode.Cell(r, 1).Value = n.Id;
            wsNode.Cell(r, 2).Value = n.NodeType;
            if (n.AverageDepth.HasValue) wsNode.Cell(r, 3).Value = n.AverageDepth.Value;
            if (n.MaximumDepth.HasValue) wsNode.Cell(r, 4).Value = n.MaximumDepth.Value;
            if (n.MaximumHgl.HasValue) wsNode.Cell(r, 5).Value = n.MaximumHgl.Value;
            wsNode.Cell(r, 6).Value = n.TimeOfMax;
            if (surNodeByNode.TryGetValue(n.Id, out var ns) && ns.HoursSurcharged.HasValue)
                wsNode.Cell(r, 7).Value = ns.HoursSurcharged.Value;
            if (floodByNode.TryGetValue(n.Id, out var nf))
            {
                if (nf.HoursFlooded.HasValue) wsNode.Cell(r, 8).Value = nf.HoursFlooded.Value;
                if (nf.MaximumRate.HasValue) wsNode.Cell(r, 9).Value = nf.MaximumRate.Value;
                if (nf.TotalFloodVolumeMl.HasValue) wsNode.Cell(r, 10).Value = nf.TotalFloodVolumeMl.Value;
            }
        }
        wsNode.Columns().AdjustToContents();

        var surLinkById = report.ConduitSurcharges.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        var wsLink = wb.Worksheets.Add("관로_유량_만관");
        string[] linkHdr = { "관로ID", "유형", $"최대유량({report.FlowUnits})", "발생시각", $"최대유속({lengthUnit}/s)", "Q/Qfull", "d/D", "양단만관(hr)", "용량초과(hr)" };
        for (int c = 0; c < linkHdr.Length; c++) wsLink.Cell(1, c + 1).Value = linkHdr[c];
        for (int i = 0; i < report.LinkFlows.Count; i++)
        {
            var l = report.LinkFlows[i];
            int r = i + 2;
            wsLink.Cell(r, 1).Value = l.Id;
            wsLink.Cell(r, 2).Value = l.LinkType;
            if (l.MaxAbsFlow.HasValue) wsLink.Cell(r, 3).Value = l.MaxAbsFlow.Value;
            wsLink.Cell(r, 4).Value = l.TimeOfMax;
            if (l.MaxVelocity.HasValue) wsLink.Cell(r, 5).Value = l.MaxVelocity.Value;
            if (l.MaxOverFullFlow.HasValue) wsLink.Cell(r, 6).Value = l.MaxOverFullFlow.Value;
            if (l.MaxOverFullDepth.HasValue) wsLink.Cell(r, 7).Value = l.MaxOverFullDepth.Value;
            if (surLinkById.TryGetValue(l.Id, out var ls))
            {
                if (ls.HoursBothEndsFull.HasValue) wsLink.Cell(r, 8).Value = ls.HoursBothEndsFull.Value;
                if (ls.HoursCapacityLimited.HasValue) wsLink.Cell(r, 9).Value = ls.HoursCapacityLimited.Value;
            }
        }
        wsLink.Columns().AdjustToContents();

        var wsSub = wb.Worksheets.Add("소유역_유출");
        string[] subHdr = { "소유역ID", $"총강우({rainfallUnit})", $"총유출({rainfallUnit})", $"총유출체적({volumeUnit})", $"첨두유출({report.FlowUnits})", "유출계수" };
        for (int c = 0; c < subHdr.Length; c++) wsSub.Cell(1, c + 1).Value = subHdr[c];
        for (int i = 0; i < report.Subcatchments.Count; i++)
        {
            var s = report.Subcatchments[i];
            int r = i + 2;
            wsSub.Cell(r, 1).Value = s.Id;
            if (s.TotalPrecipMm.HasValue) wsSub.Cell(r, 2).Value = s.TotalPrecipMm.Value;
            if (s.TotalRunoffMm.HasValue) wsSub.Cell(r, 3).Value = s.TotalRunoffMm.Value;
            if (s.TotalRunoffVolumeMl.HasValue) wsSub.Cell(r, 4).Value = s.TotalRunoffVolumeMl.Value;
            if (s.PeakRunoff.HasValue) wsSub.Cell(r, 5).Value = s.PeakRunoff.Value;
            if (s.RunoffCoeff.HasValue) wsSub.Cell(r, 6).Value = s.RunoffCoeff.Value;
        }
        wsSub.Columns().AdjustToContents();

        var wsMsg = wb.Worksheets.Add("경고_오류");
        wsMsg.Cell(1, 1).Value = "구분";
        wsMsg.Cell(1, 2).Value = "내용";
        int mr = 2;
        foreach (string err in report.ReportErrors.Concat(report.Errors))
        {
            wsMsg.Cell(mr, 1).Value = "ERROR";
            wsMsg.Cell(mr, 2).Value = err;
            mr++;
        }
        foreach (string warn in report.Warnings)
        {
            wsMsg.Cell(mr, 1).Value = "WARNING";
            wsMsg.Cell(mr, 2).Value = warn;
            mr++;
        }
        wsMsg.Columns().AdjustToContents();

        wb.SaveAs(outputPath);
        int totalRows = report.NodeDepths.Count + report.LinkFlows.Count + report.Subcatchments.Count;
        return new SwmmReportExportReceipt(outputPath, "XLSX", totalRows);
    }

    public static SwmmReportExportReceipt ExportCsv(
        string outputPath,
        SwmmReportParseResult report,
        bool allowOverwrite = false)
    {
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("OUTPUT_PATH_REQUIRED: 저장할 CSV 경로를 지정하세요.", nameof(outputPath));
        if (report == null) throw new ArgumentNullException(nameof(report));
        if (File.Exists(outputPath) && !allowOverwrite)
            throw new IOException($"OUTPUT_EXISTS: 이미 존재하는 파일입니다 '{outputPath}'.");

        string? dir = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

        var floodByNode = report.NodeFloodings.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);
        var surLinkById = report.ConduitSurcharges.ToDictionary(x => x.Id, StringComparer.OrdinalIgnoreCase);

        var sb = new StringBuilder();
        sb.AppendLine("Category,Id,Type,PrimaryMetric,SecondaryMetric,RatioOrHours,Status");
        foreach (var n in report.NodeDepths)
        {
            bool flooded = floodByNode.TryGetValue(n.Id, out var nf);
            string status = flooded ? "FLOODED" : "OK";
            sb.AppendLine(string.Join(",",
                "NODE",
                CsvEsc(n.Id),
                CsvEsc(n.NodeType),
                Fmt(n.MaximumDepth),
                Fmt(n.MaximumHgl),
                flooded ? Fmt(nf!.MaximumRate) : "0",
                status));
        }
        foreach (var l in report.LinkFlows)
        {
            bool surcharged = surLinkById.ContainsKey(l.Id) || (l.MaxOverFullFlow ?? 0) > 1.0;
            sb.AppendLine(string.Join(",",
                "LINK",
                CsvEsc(l.Id),
                CsvEsc(l.LinkType),
                Fmt(l.MaxAbsFlow),
                Fmt(l.MaxVelocity),
                Fmt(l.MaxOverFullFlow),
                surcharged ? "SURCHARGED" : "OK"));
        }

        File.WriteAllText(outputPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return new SwmmReportExportReceipt(outputPath, "CSV", report.NodeDepths.Count + report.LinkFlows.Count);
    }

    private static string Fmt(double? v) =>
        v.HasValue ? v.Value.ToString("0.###", CultureInfo.InvariantCulture) : "";

    private static string CsvEsc(string s) =>
        s.IndexOfAny(new[] { ',', '"', '\n', '\r' }) >= 0
            ? "\"" + s.Replace("\"", "\"\"") + "\""
            : s;
}
