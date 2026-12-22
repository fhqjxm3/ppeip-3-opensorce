using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using ClosedXML.Excel;

namespace ppiep.Core;

public sealed record PlanPipeQuantityExportReceipt(
    string OutputPath,
    int SpecRowCount,
    int DetailRowCount,
    double GrandTotalLengthM,
    int GrandTotalManholes);

public static class PlanPipeQuantityExcelExporter
{
    public static PlanPipeQuantityExportReceipt ExportXlsx(
        PlanPipeQuantityTable table,
        string outputPath,
        string? drawingName = null)
    {
        if (table == null) throw new ArgumentNullException(nameof(table));
        if (string.IsNullOrWhiteSpace(outputPath))
            throw new ArgumentException("저장 경로가 비어 있습니다.", nameof(outputPath));

        string fullPath = Path.GetFullPath(outputPath);
        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
            Directory.CreateDirectory(dir!);

        using var wb = new XLWorkbook();

        var ws1 = wb.Worksheets.Add("규격별 집계표");
        ws1.Cell(1, 1).Value = "관로 수량 집계표";
        ws1.Range(1, 1, 1, 7).Merge();
        ws1.Cell(1, 1).Style.Font.Bold = true;
        ws1.Cell(1, 1).Style.Font.FontSize = 14;
        ws1.Cell(1, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        ws1.Row(1).Height = 26;

        string metaLine = string.IsNullOrWhiteSpace(drawingName)
            ? $"작성일시: {DateTime.Now:yyyy-MM-dd HH:mm} · 빠이프(PPiep) 평면 관로"
            : $"도면: {drawingName} · 작성일시: {DateTime.Now:yyyy-MM-dd HH:mm}";
        ws1.Cell(2, 1).Value = metaLine;
        ws1.Range(2, 1, 2, 7).Merge();
        ws1.Cell(2, 1).Style.Font.FontSize = 9.5;
        ws1.Cell(2, 1).Style.Font.FontColor = XLColor.FromHtml("#475569");
        ws1.Cell(2, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Right;

        string[] headers1 = { "용도", "관종", "관경", "노선 수", "연장 (m)", "맨홀 규격", "맨홀 (개소)" };
        int headerRow = 4;
        for (int c = 0; c < headers1.Length; c++)
        {
            var cell = ws1.Cell(headerRow, c + 1);
            cell.Value = headers1[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#E2E8F0");
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        }
        ws1.Row(headerRow).Height = 22;

        int curRow = headerRow + 1;
        foreach (var r in table.Rows)
        {
            string mhSpec = string.IsNullOrWhiteSpace(r.ManholeSpec)
                ? PlanPipeMetadata.ResolveManholeSpec(r.DiameterMm).KoreanName
                : r.ManholeSpec;

            ws1.Cell(curRow, 1).Value = r.ServiceKoreanName;
            ws1.Cell(curRow, 2).Value = r.PipeMaterial;
            ws1.Cell(curRow, 3).Value = $"D{r.DiameterMm}";
            ws1.Cell(curRow, 4).Value = r.PipeCount;
            ws1.Cell(curRow, 5).Value = r.TotalLengthM;
            ws1.Cell(curRow, 6).Value = mhSpec;
            ws1.Cell(curRow, 7).Value = r.ManholeCount;

            ws1.Cell(curRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws1.Cell(curRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws1.Cell(curRow, 4).Style.NumberFormat.Format = "#,##0";
            ws1.Cell(curRow, 5).Style.NumberFormat.Format = "#,##0.0";
            ws1.Cell(curRow, 6).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws1.Cell(curRow, 7).Style.NumberFormat.Format = "#,##0";

            for (int c = 1; c <= 7; c++)
                ws1.Cell(curRow, c).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            curRow++;
        }

        ws1.Cell(curRow, 1).Value = "합계";
        ws1.Cell(curRow, 2).Value = "-";
        ws1.Cell(curRow, 3).Value = "-";
        ws1.Cell(curRow, 4).Value = table.TotalPipeCount;
        ws1.Cell(curRow, 5).Value = table.GrandTotalLengthM;
        ws1.Cell(curRow, 6).Value = "-";
        ws1.Cell(curRow, 7).Value = table.GrandTotalManholes;
        ws1.Cell(curRow, 4).Style.NumberFormat.Format = "#,##0";
        ws1.Cell(curRow, 5).Style.NumberFormat.Format = "#,##0.0";
        ws1.Cell(curRow, 7).Style.NumberFormat.Format = "#,##0";
        for (int c = 1; c <= 7; c++)
        {
            var cell = ws1.Cell(curRow, c);
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#F1F5F9");
            cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            if (c is 1 or 2 or 3 or 6)
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        IReadOnlyList<PlanPipeManholeSummaryRow> mhSummary = table.ManholeSummary
            ?? table.Rows
                .Where(r => r.ManholeCount > 0)
                .GroupBy(r => PlanPipeMetadata.ResolveManholeSpec(r.DiameterMm))
                .OrderBy(g => g.Key.Grade)
                .Select(g => new PlanPipeManholeSummaryRow(g.Key.Grade, g.Key.KoreanName, g.Sum(x => x.ManholeCount)))
                .ToList();

        int mhStartRow = curRow + 2;
        ws1.Cell(mhStartRow, 1).Value = "표준 맨홀 호수별 집계 (KS)";
        ws1.Range(mhStartRow, 1, mhStartRow, 4).Merge();
        ws1.Cell(mhStartRow, 1).Style.Font.Bold = true;
        ws1.Cell(mhStartRow, 1).Style.Font.FontSize = 11;

        int mhHeaderRow = mhStartRow + 1;
        string[] mhHeaders = { "호수", "표준 규격", "개소", "비고" };
        for (int c = 0; c < mhHeaders.Length; c++)
        {
            var cell = ws1.Cell(mhHeaderRow, c + 1);
            cell.Value = mhHeaders[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#E2E8F0");
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        }

        int mhRow = mhHeaderRow + 1;
        foreach (var ms in mhSummary)
        {
            ws1.Cell(mhRow, 1).Value = $"{ms.Grade}호";
            ws1.Cell(mhRow, 2).Value = ms.SpecLabel;
            ws1.Cell(mhRow, 3).Value = ms.Count;
            ws1.Cell(mhRow, 4).Value = "원형 표준맨홀";
            ws1.Cell(mhRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws1.Cell(mhRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws1.Cell(mhRow, 3).Style.NumberFormat.Format = "#,##0";
            for (int c = 1; c <= 4; c++)
                ws1.Cell(mhRow, c).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            mhRow++;
        }

        ws1.Cell(mhRow, 1).Value = "합계";
        ws1.Cell(mhRow, 2).Value = "-";
        ws1.Cell(mhRow, 3).Value = mhSummary.Sum(x => x.Count);
        ws1.Cell(mhRow, 4).Value = string.Empty;
        ws1.Cell(mhRow, 3).Style.NumberFormat.Format = "#,##0";
        for (int c = 1; c <= 4; c++)
        {
            var cell = ws1.Cell(mhRow, c);
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#F1F5F9");
            cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            if (c is 1 or 2)
                cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
        }

        ws1.Column(1).Width = 12;
        ws1.Column(2).Width = 18;
        ws1.Column(3).Width = 11;
        ws1.Column(4).Width = 11;
        ws1.Column(5).Width = 14;
        ws1.Column(6).Width = 14;
        ws1.Column(7).Width = 13;
        ws1.SheetView.FreezeRows(headerRow);

        var ws2 = wb.Worksheets.Add("노선별 상세내역");
        string[] headers2 = { "순번", "Handle", "용도", "관종", "관경", "연장 (m)", "맨홀 규격", "맨홀 (개소)", "레이어" };
        for (int c = 0; c < headers2.Length; c++)
        {
            var cell = ws2.Cell(1, c + 1);
            cell.Value = headers2[c];
            cell.Style.Font.Bold = true;
            cell.Style.Fill.BackgroundColor = XLColor.FromHtml("#E2E8F0");
            cell.Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            cell.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
        }
        ws2.Row(1).Height = 22;

        IReadOnlyList<PlanPipeXDataMeta> details = table.DetailItems != null && table.DetailItems.Count > 0
            ? table.DetailItems
            : table.Rows.Select(r => new PlanPipeXDataMeta(
                r.Service, r.DiameterMm, r.PipeMaterial, r.TotalLengthM, r.ManholeCount, "-")).ToList();

        int dRow = 2;
        for (int i = 0; i < details.Count; i++)
        {
            var item = details[i];
            var style = PlanPipeDrawEngine.GetStyle(item.Service);
            var mhSpec = PlanPipeMetadata.ResolveManholeSpec(item.DiameterMm);
            ws2.Cell(dRow, 1).Value = i + 1;
            ws2.Cell(dRow, 2).Value = string.IsNullOrWhiteSpace(item.SourceHandle) ? "-" : item.SourceHandle;
            ws2.Cell(dRow, 3).Value = style.KoreanName;
            ws2.Cell(dRow, 4).Value = string.IsNullOrWhiteSpace(item.PipeMaterial) ? PlanPipeMetadata.DefaultPipeMaterial : item.PipeMaterial;
            ws2.Cell(dRow, 5).Value = $"D{item.DiameterMm}";
            ws2.Cell(dRow, 6).Value = Math.Round(Math.Max(0.0, item.LengthM), 2);
            ws2.Cell(dRow, 7).Value = mhSpec.KoreanName;
            ws2.Cell(dRow, 8).Value = Math.Max(0, item.ManholeCount);
            ws2.Cell(dRow, 9).Value = style.LayerName;

            ws2.Cell(dRow, 1).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws2.Cell(dRow, 2).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws2.Cell(dRow, 3).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws2.Cell(dRow, 5).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws2.Cell(dRow, 6).Style.NumberFormat.Format = "#,##0.00";
            ws2.Cell(dRow, 7).Style.Alignment.Horizontal = XLAlignmentHorizontalValues.Center;
            ws2.Cell(dRow, 8).Style.NumberFormat.Format = "#,##0";

            for (int c = 1; c <= 9; c++)
                ws2.Cell(dRow, c).Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            dRow++;
        }

        ws2.Column(1).Width = 8;
        ws2.Column(2).Width = 14;
        ws2.Column(3).Width = 12;
        ws2.Column(4).Width = 18;
        ws2.Column(5).Width = 10;
        ws2.Column(6).Width = 13;
        ws2.Column(7).Width = 14;
        ws2.Column(8).Width = 13;
        ws2.Column(9).Width = 22;
        ws2.SheetView.FreezeRows(1);

        wb.SaveAs(fullPath);

        return new PlanPipeQuantityExportReceipt(
            fullPath,
            table.Rows.Count,
            details.Count,
            table.GrandTotalLengthM,
            table.GrandTotalManholes);
    }
}
