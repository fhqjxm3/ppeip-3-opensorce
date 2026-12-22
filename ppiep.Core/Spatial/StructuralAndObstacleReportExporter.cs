using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using ClosedXML.Excel;

namespace ppiep.Core;

public static class StructuralAndObstacleReportExporter
{
    public static StructuralAndObstacleExportReceipt Export(
        string outputPath,
        StructuralAndObstacleReportData data,
        bool allowOverwrite = false)
    {
        if (data == null)
            throw new ArgumentNullException(nameof(data));
        if (string.IsNullOrWhiteSpace(outputPath) ||
            !string.Equals(Path.GetExtension(outputPath), ".xlsx", StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException("INVALID_EXPORT_PATH: 출력 파일은 비어 있을 수 없으며 .xlsx 확장자여야 합니다.", nameof(outputPath));
        }

        string fullPath = Path.GetFullPath(outputPath);
        if (File.Exists(fullPath) && !allowOverwrite)
        {
            throw new InvalidOperationException($"TARGET_CONFLICT: 대상 파일이 이미 존재합니다 — '{fullPath}'.");
        }

        string dir = Path.GetDirectoryName(fullPath) ?? ".";
        Directory.CreateDirectory(dir);
        string tempPath = Path.Combine(dir, $".tmp_{Guid.NewGuid():N}_{Path.GetFileName(fullPath)}");

        try
        {
            using (var wb = new XLWorkbook())
            {
                BuildStructuralSheet(wb.AddWorksheet("01_구조지반_검토요약"), data);
                BuildObstacleSheet(wb.AddWorksheet("02_지장물_3D이격검토"), data.ClearanceSummary);
                BuildEarthworkSheet(wb.AddWorksheet("03_토적표_연동집계"), data.EarthworkResult);
                ExcelTableDefaults.ApplyCenterAlignment(wb);
                wb.SaveAs(tempPath);
            }

            if (File.Exists(fullPath))
                File.Delete(fullPath);
            File.Move(tempPath, fullPath);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }

        int sheetCount;
        using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var verifyWb = new XLWorkbook(fs))
        {
            sheetCount = verifyWb.Worksheets.Count;
            if (sheetCount != 3)
                throw new InvalidOperationException($"구조/지장물 보고서 시트 수 검증 실패: {sheetCount} != 3");
        }

        byte[] xlsxBytes = File.ReadAllBytes(fullPath);
        string sha256 = SwmmSnapshotParser.Sha256Hex(xlsxBytes);
        string receiptPath = Path.Combine(dir, Path.GetFileNameWithoutExtension(fullPath) + ".receipt.json");
        byte[] receiptBytes = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object?>
        {
            ["schema"] = "ppiep.structural-obstacle-report.v1",
            ["projectName"] = data.ProjectName,
            ["outputPath"] = fullPath,
            ["outputSha256"] = sha256,
            ["sheetCount"] = sheetCount,
            ["clearanceCount"] = data.ClearanceSummary?.Verdicts.Count ?? 0,
            ["earthworkRowCount"] = data.EarthworkResult?.ExportRows.Count ?? 0,
        }, new JsonSerializerOptions { WriteIndented = true });
        WBlockBatchEngine.AtomicWrite(receiptPath, receiptBytes);

        return new StructuralAndObstacleExportReceipt(
            fullPath,
            receiptPath,
            sha256,
            sheetCount,
            data.ClearanceSummary?.Verdicts.Count ?? 0,
            data.EarthworkResult?.ExportRows.Count ?? 0);
    }

    private static void BuildStructuralSheet(IXLWorksheet ws, StructuralAndObstacleReportData data)
    {
        WriteHeader(ws, "구분", "검토 항목", "산정치", "허용기준 / 한계", "판정", "비고");
        int row = 2;

        ws.Cell(row, 1).Value = "프로젝트";
        ws.Cell(row, 2).Value = data.ProjectName;
        ws.Cell(row, 3).Value = data.RouteOrStationId;
        ws.Cell(row, 4).Value = "KDS 57 / KDS 61 / PhD Oracle";
        ws.Cell(row, 5).Value = "INFO";
        ws.Cell(row, 6).Value = "Phase C 구조·지장물 통합검토";
        row++;

        if (data.FlexibleResult is FlexiblePipeStructureResult flex)
        {
            ws.Cell(row, 1).Value = "연성관";
            ws.Cell(row, 2).Value = "Marston 토압계수 Cd / 토압 Wc (kN/m)";
            ws.Cell(row, 3).Value = $"{flex.MarstonCd:0.####} / {flex.EarthLoadKnPerM:0.###}";
            ws.Cell(row, 4).Value = $"최소토피 {flex.MinCoverRequiredM:0.##} m";
            ws.Cell(row, 5).Value = flex.Passed ? "PASS" : "FAIL";
            ws.Cell(row, 6).Value = string.Join("; ", flex.Violations);
            row++;

            ws.Cell(row, 1).Value = "연성관";
            ws.Cell(row, 2).Value = "Modified Spangler Iowa 관변형률 (%)";
            ws.Cell(row, 3).Value = flex.DeflectionPct;
            ws.Cell(row, 4).Value = flex.LimitPct;
            ws.Cell(row, 5).Value = flex.DeflectionPct <= flex.LimitPct ? "PASS" : "FAIL";
            ws.Cell(row, 6).Value = $"Wc 압력={flex.EarthPressureKpa:0.###} kPa";
            row++;
        }

        if (data.RigidResult is RigidPipeBearingResult rigid)
        {
            ws.Cell(row, 1).Value = "강성관";
            ws.Cell(row, 2).Value = "3-Edge 지지력 요구강도 vs 허용 (kN/m)";
            ws.Cell(row, 3).Value = $"{rigid.RequiredKnPerM:0.###}";
            ws.Cell(row, 4).Value = $"{rigid.AllowableKnPerM:0.###} (Bf={rigid.LoadFactor:0.#})";
            ws.Cell(row, 5).Value = rigid.Passed ? "PASS" : "FAIL";
            ws.Cell(row, 6).Value = rigid.BeddingType.ToString();
            row++;
        }

        if (data.BuoyancyResult is BuoyancyResult buoy)
        {
            ws.Cell(row, 1).Value = "부력";
            ws.Cell(row, 2).Value = "빈관 부상 안전율 FS / 필요 콘크리트(m³/m)";
            ws.Cell(row, 3).Value = buoy.IsSubmerged ? $"{buoy.SafetyFactor:0.###} / {buoy.RequiredConcreteVolumeM3PerM:0.###}" : "비침수(DRY)";
            ws.Cell(row, 4).Value = $"FS >= {buoy.MinSafetyFactorRequired:0.##}";
            ws.Cell(row, 5).Value = buoy.Passed ? "PASS" : "FAIL";
            ws.Cell(row, 6).Value = $"부력={buoy.BuoyantForceKnPerM:0.###} kN/m, 저항={buoy.ResistingWeightKnPerM:0.###} kN/m";
            row++;
        }

        if (data.ThrustResult is WaterHammerThrustResult thrust)
        {
            ws.Cell(row, 1).Value = "수격/추력";
            ws.Cell(row, 2).Value = "Joukowsky 서지수두(m) / 설계수압(kPa)";
            ws.Cell(row, 3).Value = $"{thrust.JoukowskySurgeHeadM:0.##} / {thrust.DesignPressureKpa:0.##}";
            ws.Cell(row, 4).Value = $"정수압 <= {BuriedPipeStructuralEngine.MaxStaticPressureKpa:0.#} kPa";
            ws.Cell(row, 5).Value = thrust.Passed ? "PASS" : "FAIL";
            ws.Cell(row, 6).Value = $"정수압={thrust.StaticPressureKpa:0.##} kPa";
            row++;

            ws.Cell(row, 1).Value = "스러스트";
            ws.Cell(row, 2).Value = "굴곡부 추력(kN) / Rankine Kp / 필요 지압면적(m2)";
            ws.Cell(row, 3).Value = $"{thrust.BendThrustKn:0.##} / {thrust.RankineKp:0.###} / {thrust.RequiredThrustBlockAreaM2:0.###}";
            ws.Cell(row, 4).Value = $"수동토압 {thrust.PassivePressureKpa:0.##} kPa";
            ws.Cell(row, 5).Value = "DESIGN";
            ws.Cell(row, 6).Value = string.Join("; ", thrust.Violations);
            row++;
        }

        if (data.EarthworkLcResult is EarthworkLcResult lc)
        {
            ws.Cell(row, 1).Value = "토량환산";
            ws.Cell(row, 2).Value = $"표준품셈 L / C ({lc.SoilType})";
            ws.Cell(row, 3).Value = $"{lc.ActualL:0.###} / {lc.ActualC:0.###}";
            ws.Cell(row, 4).Value = $"L[{lc.MinL:0.##}..{lc.MaxL:0.##}], C[{lc.MinC:0.##}..{lc.MaxC:0.##}]";
            ws.Cell(row, 5).Value = lc.Passed ? "PASS" : "FAIL";
            ws.Cell(row, 6).Value = string.Join("; ", lc.Violations);
        }

        FinalizeSheet(ws, 6);
    }

    private static void BuildObstacleSheet(IXLWorksheet ws, ObstacleClearanceSummary? summary)
    {
        WriteHeader(ws, "지장물 ID", "구분", "측점/오프셋(m)", "교차유형", "Z확보", "이격거리(m)", "최소기준(m)", "판정", "상세");
        if (summary != null)
        {
            int row = 2;
            foreach (ObstacleClearanceVerdict v in summary.Verdicts)
            {
                ws.Cell(row, 1).Value = v.EntityKey;
                ws.Cell(row, 2).Value = v.SourceKind;
                ws.Cell(row, 3).Value = v.StationOrOffset;
                ws.Cell(row, 4).Value = v.Classification;
                ws.Cell(row, 5).Value = v.HasZ ? "Y" : "N";
                ws.Cell(row, 6).Value = v.ClearanceM.HasValue ? v.ClearanceM.Value : "미확정";
                ws.Cell(row, 7).Value = v.MinRequiredM;
                ws.Cell(row, 8).Value = v.Status;
                ws.Cell(row, 9).Value = v.Detail;
                row++;
            }
        }
        FinalizeSheet(ws, 9);
    }

    private static void BuildEarthworkSheet(IXLWorksheet ws, EtResult? etResult)
    {
        WriteHeader(ws, "구분", "행 키 / 그룹", "거리(m)", "수량 / 소계", "단위", "상태");
        if (etResult != null)
        {
            int row = 2;
            foreach (EtExportRow item in etResult.ExportRows)
            {
                ws.Cell(row, 1).Value = "항목";
                ws.Cell(row, 2).Value = item.RowKey;
                ws.Cell(row, 3).Value = item.Distance;
                ws.Cell(row, 4).Value = item.Quantity;
                ws.Cell(row, 5).Value = item.Unit;
                ws.Cell(row, 6).Value = item.Outcome;
                row++;
            }
            foreach (EtTotal total in etResult.Totals)
            {
                ws.Cell(row, 1).Value = "소계";
                ws.Cell(row, 2).Value = total.ParentKey;
                ws.Cell(row, 3).Value = "-";
                ws.Cell(row, 4).Value = total.Total.HasValue ? total.Total.Value : "미충족";
                ws.Cell(row, 5).Value = "-";
                ws.Cell(row, 6).Value = total.Outcome;
                row++;
            }
            foreach (EtLoss loss in etResult.LossManifest)
            {
                ws.Cell(row, 1).Value = "제외";
                ws.Cell(row, 2).Value = loss.RowKey;
                ws.Cell(row, 3).Value = "-";
                ws.Cell(row, 4).Value = 0;
                ws.Cell(row, 5).Value = "-";
                ws.Cell(row, 6).Value = loss.Reason;
                row++;
            }
        }
        FinalizeSheet(ws, 6);
    }

    private static void WriteHeader(IXLWorksheet ws, params string[] headers)
    {
        for (int i = 0; i < headers.Length; i++)
            ws.Cell(1, i + 1).Value = headers[i];
        ws.Row(1).Style.Font.Bold = true;
        ws.SheetView.FreezeRows(1);
    }

    private static void FinalizeSheet(IXLWorksheet ws, int columnCount)
    {
        IXLRange? used = ws.RangeUsed();
        if (used != null)
        {
            used.Style.Border.OutsideBorder = XLBorderStyleValues.Thin;
            used.Style.Border.InsideBorder = XLBorderStyleValues.Thin;
        }
        ws.Columns(1, columnCount).Width = 22;
    }
}

public sealed record StructuralAndObstacleReportData(
    string ProjectName,
    string RouteOrStationId,
    FlexiblePipeStructureResult? FlexibleResult = null,
    RigidPipeBearingResult? RigidResult = null,
    BuoyancyResult? BuoyancyResult = null,
    WaterHammerThrustResult? ThrustResult = null,
    EarthworkLcResult? EarthworkLcResult = null,
    ObstacleClearanceSummary? ClearanceSummary = null,
    EtResult? EarthworkResult = null);

public sealed record StructuralAndObstacleExportReceipt(
    string OutputPath,
    string ReceiptPath,
    string Sha256,
    int SheetCount,
    int ClearanceCount,
    int EarthworkRowCount);
