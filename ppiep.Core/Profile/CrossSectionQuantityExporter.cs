using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;

namespace ppiep.Core;

public sealed record CrossSectionExportReceipt(
    string OutputPath,
    string ReceiptPath,
    string Sha256,
    int SheetCount,
    int StationRows,
    int IntervalRows);

public static class CrossSectionQuantityExporter
{
    public static CrossSectionExportReceipt ExportXlsx(
        EngineeringCrossSectionResult result,
        string targetPath,
        TargetConflictPolicy? conflictPolicy = TargetConflictPolicy.SeparateName)
    {
        if (result == null) throw new ArgumentNullException(nameof(result));
        if (result.Errors.Count > 0)
            throw new InvalidOperationException("오류가 포함된 횡단 설계 결과는 수량산출서로 내보낼 수 없습니다: " + string.Join("; ", result.Errors));
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new ArgumentException("출력 Excel 경로를 지정하세요.", nameof(targetPath));

        string resolvedPath = ResolveTargetPath(targetPath, conflictPolicy);
        string dir = Path.GetDirectoryName(Path.GetFullPath(resolvedPath)) ?? ".";
        Directory.CreateDirectory(dir);
        string tempPath = Path.Combine(dir, $".tmp_{Guid.NewGuid():N}_{Path.GetFileName(resolvedPath)}");

        try
        {
            using (var wb = new XLWorkbook())
            {
                BuildSummarySheet(wb.AddWorksheet("01_총괄수량표"), result);
                BuildStationSheet(wb.AddWorksheet("02_측점별_단면적"), result);
                BuildIntervalSheet(wb.AddWorksheet("03_구간별_토적표"), result);
                BuildMetadataSheet(wb.AddWorksheet("04_기준및검증메타"), result);

                ExcelTableDefaults.ApplyCenterAlignment(wb);
                wb.SaveAs(tempPath);
            }

            if (conflictPolicy == TargetConflictPolicy.Replace && File.Exists(resolvedPath))
                File.Replace(tempPath, resolvedPath, null);
            else
                File.Move(tempPath, resolvedPath);
        }
        catch
        {
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            throw;
        }

        int sheetCount;
        using (var fs = new FileStream(resolvedPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        using (var verifyWb = new XLWorkbook(fs))
        {
            sheetCount = verifyWb.Worksheets.Count;
            if (sheetCount != 4)
                throw new InvalidOperationException($"수량산출서 시트 수 검증 실패: {sheetCount} != 4");
        }

        byte[] bytes = File.ReadAllBytes(resolvedPath);
        string sha = Sha256Hex(bytes);

        string receiptPath = Path.Combine(
            dir,
            Path.GetFileNameWithoutExtension(resolvedPath) + ".receipt.json");
        var receiptObj = new Dictionary<string, object?>
        {
            ["schema"] = "ppiep.engineering-cross-section-export.v1",
            ["routeId"] = result.RouteId,
            ["revision"] = result.Revision,
            ["unit"] = result.Unit,
            ["datum"] = result.Datum,
            ["integration"] = result.Integration.ToString(),
            ["outputFile"] = Path.GetFileName(resolvedPath),
            ["outputSha256"] = sha,
            ["sheetCount"] = sheetCount,
            ["stationCount"] = result.Stations.Count,
            ["intervalCount"] = result.Intervals.Count,
            ["totalExcavationM3"] = result.Summary.TotalExcavationM3,
            ["spoilBankM3"] = result.Summary.SpoilBankM3,
            ["spoilLooseM3"] = result.Summary.SpoilLooseM3,
            ["pavementRestoreAreaM2"] = result.Summary.PavementRestoreAreaM2
        };
        string receiptJson = JsonSerializer.Serialize(receiptObj, new JsonSerializerOptions { WriteIndented = true });
        WBlockBatchEngine.AtomicWrite(receiptPath, Encoding.UTF8.GetBytes(receiptJson));

        return new CrossSectionExportReceipt(
            resolvedPath,
            receiptPath,
            sha,
            sheetCount,
            result.Stations.Count,
            result.Intervals.Count);
    }

    private static string ResolveTargetPath(string targetPath, TargetConflictPolicy? conflictPolicy)
    {
        if (!File.Exists(targetPath))
            return targetPath;

        if (conflictPolicy == null)
            throw new InvalidOperationException($"TARGET_CONFLICT: 기존 파일이 이미 존재합니다 — '{targetPath}'.");

        if (conflictPolicy == TargetConflictPolicy.Replace)
            return targetPath;

        string dir = Path.GetDirectoryName(targetPath) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(targetPath);
        string ext = Path.GetExtension(targetPath);
        if (string.IsNullOrEmpty(ext)) ext = ".xlsx";
        int idx = 1;
        string candidate;
        do
        {
            candidate = Path.Combine(dir, $"{stem}-{idx}{ext}");
            idx++;
        } while (File.Exists(candidate));
        return candidate;
    }

    private static void BuildSummarySheet(IXLWorksheet ws, EngineeringCrossSectionResult res)
    {
        var s = res.Summary;
        ws.Cell(1, 1).Value = "항목";
        ws.Cell(1, 2).Value = "값";
        ws.Cell(1, 3).Value = "단위";
        ws.Cell(1, 4).Value = "비고";

        var rows = new (string Item, object Value, string Unit, string Note)[]
        {
            ("노선명", res.RouteId, "-", $"Rev {res.Revision}"),
            ("총 연 장", s.TotalLengthM, "m", $"측점 {s.StationCount}개 / 구간 {s.IntervalCount}개"),
            ("총 굴착량(포장+토공)", s.TotalExcavationM3, "m³", res.Integration.ToString()),
            ("사질토 굴착", SoilSum(s.ExcavationBySoilM3, SoilLayerKind.SandySoil), "m³", "자연상태(Bank)"),
            ("점성토 굴착", SoilSum(s.ExcavationBySoilM3, SoilLayerKind.CohesiveSoil), "m³", "자연상태(Bank)"),
            ("풍화암 굴착", SoilSum(s.ExcavationBySoilM3, SoilLayerKind.WeatheredRock), "m³", "자연상태(Bank)"),
            ("연암 굴착", SoilSum(s.ExcavationBySoilM3, SoilLayerKind.SoftRock), "m³", "자연상태(Bank)"),
            ("경암 굴착", SoilSum(s.ExcavationBySoilM3, SoilLayerKind.HardRock), "m³", "자연상태(Bank)"),
            ("포장 깨기", s.PavementExcavationM3, "m³", "굴착상단폭 기준"),
            ("관기초 수량", s.BeddingM3, "m³", $"{res.Bedding.Kind} (하중계수 {res.Bedding.LoadFactor:0.0})"),
            ("관주위 보호토", s.CushionBackfillM3, "m³", "양질토/모래 부설"),
            ("일반 되메우기", s.GeneralBackfillM3, "m³", "다짐상태(Compacted)"),
            ("부족(차용)토", s.BorrowCompactedM3, "m³", "다짐상태(Compacted)"),
            ("잔토량(자연상태)", s.SpoilBankM3, "m³", "부적합토+잉여토 자연상태"),
            ("잔토량(운반 느슨)", s.SpoilLooseM3, "m³", "토질별 L계수 적용"),
            ("포장 복구 면적", s.PavementRestoreAreaM2, "m²", $"양측 절단여유 {res.Pavement.CutAllowancePerSideM:0.00}m 포함"),
            ("포장 복구 체적", s.PavementRestoreVolumeM3, "m³", $"두께 {res.Pavement.TotalThicknessM:0.00}m"),
            ("KDS 최소토피 미달", s.CoverFailCount, "개소", "도로 1.2m / 보도 1.0m"),
            ("가시설 적용 측점", s.ShoringStationCount, "개소", "구조안전 검토 별도")
        };

        for (int i = 0; i < rows.Length; i++)
        {
            int r = i + 2;
            ws.Cell(r, 1).Value = rows[i].Item;
            SetCellValue(ws.Cell(r, 2), rows[i].Value);
            ws.Cell(r, 3).Value = rows[i].Unit;
            ws.Cell(r, 4).Value = rows[i].Note;
        }
        ws.Columns(1, 4).AdjustToContents();
    }

    private static void BuildStationSheet(IXLWorksheet ws, EngineeringCrossSectionResult res)
    {
        string[] headers =
        {
            "측점", "누가거리(m)", "지반고(m)", "외관저(m)", "내관저(m)", "관정(m)", "토피고(m)", "KDS토피",
            "굴착방식", "저폭(m)", "상단폭(m)", "굴착심도(m)", "포장굴착(m²)",
            "사질토(m²)", "점성토(m²)", "풍화암(m²)", "연암(m²)", "경암(m²)",
            "관공제(m²)", "관기초(m²)", "보호토(m²)", "일반되메우기(m²)", "차용다짐(m²)",
            "잔토자연(m²)", "잔토느슨(m²)", "포장복구폭(m)"
        };
        for (int c = 0; c < headers.Length; c++)
            ws.Cell(1, c + 1).Value = headers[c];

        for (int i = 0; i < res.Stations.Count; i++)
        {
            StationQuantityResult st = res.Stations[i];
            int r = i + 2;
            ws.Cell(r, 1).Value = st.StationId;
            SetNum(ws.Cell(r, 2), st.ChainageM);
            SetNum(ws.Cell(r, 3), st.Pipe.GroundElevM);
            SetNum(ws.Cell(r, 4), st.Pipe.OuterInvertElevM);
            SetNum(ws.Cell(r, 5), st.Pipe.InnerInvertElevM);
            SetNum(ws.Cell(r, 6), st.Pipe.CrownElevM);
            SetNum(ws.Cell(r, 7), st.Pipe.CoverDepthM);
            ws.Cell(r, 8).Value = st.Pipe.CoverPass ? "PASS" : "FAIL";
            ws.Cell(r, 9).Value = st.Shoring.ResolvedMethod.ToString();
            SetNum(ws.Cell(r, 10), st.Shoring.BottomWidthM);
            SetNum(ws.Cell(r, 11), st.Shoring.TopWidthM);
            SetNum(ws.Cell(r, 12), st.Shoring.ExcavationDepthM);
            SetNum(ws.Cell(r, 13), st.PavementExcavationAreaM2);
            SetNum(ws.Cell(r, 14), LayerSum(st.Layers, SoilLayerKind.SandySoil));
            SetNum(ws.Cell(r, 15), LayerSum(st.Layers, SoilLayerKind.CohesiveSoil));
            SetNum(ws.Cell(r, 16), LayerSum(st.Layers, SoilLayerKind.WeatheredRock));
            SetNum(ws.Cell(r, 17), LayerSum(st.Layers, SoilLayerKind.SoftRock));
            SetNum(ws.Cell(r, 18), LayerSum(st.Layers, SoilLayerKind.HardRock));
            SetNum(ws.Cell(r, 19), st.PipeAreaM2);
            SetNum(ws.Cell(r, 20), st.BeddingAreaM2);
            SetNum(ws.Cell(r, 21), st.CushionAreaM2);
            SetNum(ws.Cell(r, 22), st.GeneralBackfillAreaM2);
            SetNum(ws.Cell(r, 23), st.BorrowCompactedAreaM2);
            SetNum(ws.Cell(r, 24), st.SpoilBankAreaM2);
            SetNum(ws.Cell(r, 25), st.SpoilLooseAreaM2);
            SetNum(ws.Cell(r, 26), st.PavementRestoreWidthM);
        }
        ws.Columns(1, headers.Length).AdjustToContents();
    }

    private static void BuildIntervalSheet(IXLWorksheet ws, EngineeringCrossSectionResult res)
    {
        string[] headers =
        {
            "시점", "종점", "연장(m)", "적분법", "총굴착(m³)",
            "사질토(m³)", "점성토(m³)", "풍화암(m³)", "연암(m³)", "경암(m³)",
            "포장깨기(m³)", "관기초(m³)", "보호토(m³)", "일반되메우기(m³)",
            "차용다짐(m³)", "잔토자연(m³)", "잔토느슨(m³)", "포장복구면적(m²)", "포장복구체적(m³)"
        };
        for (int c = 0; c < headers.Length; c++)
            ws.Cell(1, c + 1).Value = headers[c];

        for (int i = 0; i < res.Intervals.Count; i++)
        {
            IntervalQuantityResult iv = res.Intervals[i];
            int r = i + 2;
            ws.Cell(r, 1).Value = iv.FromStationId;
            ws.Cell(r, 2).Value = iv.ToStationId;
            SetNum(ws.Cell(r, 3), iv.LengthM);
            ws.Cell(r, 4).Value = iv.IntegrationMode.ToString();
            SetNum(ws.Cell(r, 5), iv.TotalExcavationM3);
            SetNum(ws.Cell(r, 6), SoilSum(iv.ExcavationBySoilM3, SoilLayerKind.SandySoil));
            SetNum(ws.Cell(r, 7), SoilSum(iv.ExcavationBySoilM3, SoilLayerKind.CohesiveSoil));
            SetNum(ws.Cell(r, 8), SoilSum(iv.ExcavationBySoilM3, SoilLayerKind.WeatheredRock));
            SetNum(ws.Cell(r, 9), SoilSum(iv.ExcavationBySoilM3, SoilLayerKind.SoftRock));
            SetNum(ws.Cell(r, 10), SoilSum(iv.ExcavationBySoilM3, SoilLayerKind.HardRock));
            SetNum(ws.Cell(r, 11), iv.PavementExcavationM3);
            SetNum(ws.Cell(r, 12), iv.BeddingM3);
            SetNum(ws.Cell(r, 13), iv.CushionBackfillM3);
            SetNum(ws.Cell(r, 14), iv.GeneralBackfillM3);
            SetNum(ws.Cell(r, 15), iv.BorrowCompactedM3);
            SetNum(ws.Cell(r, 16), iv.SpoilBankM3);
            SetNum(ws.Cell(r, 17), iv.SpoilLooseM3);
            SetNum(ws.Cell(r, 18), iv.PavementRestoreAreaM2);
            SetNum(ws.Cell(r, 19), iv.PavementRestoreVolumeM3);
        }
        ws.Columns(1, headers.Length).AdjustToContents();
    }

    private static void BuildMetadataSheet(IXLWorksheet ws, EngineeringCrossSectionResult res)
    {
        ws.Cell(1, 1).Value = "키";
        ws.Cell(1, 2).Value = "값";
        var meta = new (string K, string V)[]
        {
            ("RouteId", res.RouteId),
            ("Revision", res.Revision),
            ("Unit", res.Unit),
            ("Datum", res.Datum),
            ("BeddingKind", res.Bedding.Kind.ToString()),
            ("BeddingLoadFactor", res.Bedding.LoadFactor.ToString("0.0", CultureInfo.InvariantCulture)),
            ("PavementThicknessM", res.Pavement.TotalThicknessM.ToString("0.000", CultureInfo.InvariantCulture)),
            ("PavementCutAllowanceM", res.Pavement.CutAllowancePerSideM.ToString("0.000", CultureInfo.InvariantCulture)),
            ("IntegrationMode", res.Integration.ToString()),
            ("KdsMinCoverRoadM", KdsPeStandards.MinCoverRoadM.ToString("0.00", CultureInfo.InvariantCulture)),
            ("KdsMinCoverSidewalkM", KdsPeStandards.MinCoverSidewalkM.ToString("0.00", CultureInfo.InvariantCulture)),
            ("GeneratedAtKst", DateTimeOffset.UtcNow.ToOffset(TimeSpan.FromHours(9)).ToString("yyyy-MM-ddTHH:mm:ss+09:00"))
        };
        for (int i = 0; i < meta.Length; i++)
        {
            ws.Cell(i + 2, 1).Value = meta[i].K;
            ws.Cell(i + 2, 2).Value = meta[i].V;
        }
        ws.Columns(1, 2).AdjustToContents();
    }

    private static double LayerSum(IReadOnlyList<LayerAreaBreakdown> layers, SoilLayerKind kind)
    {
        double sum = 0.0;
        foreach (LayerAreaBreakdown l in layers)
            if (l.Kind == kind) sum += l.AreaM2;
        return sum;
    }

    private static double SoilSum(IReadOnlyDictionary<SoilLayerKind, double> dict, SoilLayerKind kind)
        => dict != null && dict.TryGetValue(kind, out double val) ? val : 0.0;

    private static void SetNum(IXLCell cell, double val)
    {
        cell.Value = val;
        cell.Style.NumberFormat.Format = "0.000";
    }

    private static void SetCellValue(IXLCell cell, object value)
    {
        if (value is double d)
            SetNum(cell, d);
        else if (value is int n)
            cell.Value = n;
        else
            cell.Value = value?.ToString() ?? string.Empty;
    }

    private static string Sha256Hex(byte[] data)
    {
        using var sha = SHA256.Create();
        byte[] hash = sha.ComputeHash(data);
        var sb = new StringBuilder(hash.Length * 2);
        foreach (byte b in hash)
            sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
        return sb.ToString();
    }
}
