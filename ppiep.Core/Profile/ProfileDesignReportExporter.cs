using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;

namespace ppiep.Core;

public sealed record ProfileDesignExportReceipt(
    string OutputPath,
    string ReceiptPath,
    string Sha256,
    int SheetCount,
    int NodeCount,
    int SegmentCount);

public static class ProfileDesignReportExporter
{
    public static ProfileDesignExportReceipt ExportXlsx(
        LongitudinalAutoDesignResult design,
        string targetPath,
        TargetConflictPolicy? conflictPolicy = TargetConflictPolicy.SeparateName)
    {
        if (design == null) throw new ArgumentNullException(nameof(design));
        if (design.Errors.Count > 0)
            throw new InvalidOperationException("오류가 포함된 종단 설계 결과는 내보낼 수 없습니다.");
        if (string.IsNullOrWhiteSpace(targetPath))
            throw new ArgumentException("출력 경로를 지정하세요.", nameof(targetPath));

        string resolvedPath = ResolveTargetPath(targetPath, conflictPolicy);
        string dir = Path.GetDirectoryName(Path.GetFullPath(resolvedPath)) ?? ".";
        Directory.CreateDirectory(dir);
        string tempPath = Path.Combine(dir, $".tmp_{Guid.NewGuid():N}_{Path.GetFileName(resolvedPath)}");

        try
        {
            using (var wb = new XLWorkbook())
            {
                BuildSummarySheet(wb.AddWorksheet("01_종단설계_요약"), design);
                BuildNodeSheet(wb.AddWorksheet("02_측점별_종단및수두"), design);
                BuildSegmentSheet(wb.AddWorksheet("03_관로구간_수리검토"), design);
                ExcelTableDefaults.ApplyCenterAlignment(wb);
                wb.SaveAs(tempPath);
            }

            if (File.Exists(resolvedPath))
                File.Delete(resolvedPath);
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
            if (sheetCount != 3)
                throw new InvalidOperationException($"수리설계서 시트 수 검증 실패: {sheetCount} != 3");
        }

        string sha = Sha256Hex(File.ReadAllBytes(resolvedPath));
        string receiptPath = Path.Combine(dir, Path.GetFileNameWithoutExtension(resolvedPath) + ".receipt.json");
        string json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = "ppiep.profile-design-report.v1",
            ["routeId"] = design.RouteId,
            ["serviceType"] = design.ServiceType.ToString(),
            ["outputSha256"] = sha,
            ["sheetCount"] = sheetCount,
            ["nodeCount"] = design.Nodes.Count,
            ["segmentCount"] = design.Segments.Count,
            ["totalLengthM"] = design.TotalLengthM
        }, new JsonSerializerOptions { WriteIndented = true });
        WBlockBatchEngine.AtomicWrite(receiptPath, Encoding.UTF8.GetBytes(json));

        return new ProfileDesignExportReceipt(
            resolvedPath, receiptPath, sha, sheetCount, design.Nodes.Count, design.Segments.Count);
    }

    private static string ResolveTargetPath(string targetPath, TargetConflictPolicy? conflictPolicy)
    {
        if (!File.Exists(targetPath)) return targetPath;
        if (conflictPolicy == null)
            throw new InvalidOperationException($"TARGET_CONFLICT: 기존 파일이 이미 존재합니다 — '{targetPath}'.");
        if (conflictPolicy == TargetConflictPolicy.Replace) return targetPath;

        string dir = Path.GetDirectoryName(targetPath) ?? ".";
        string stem = Path.GetFileNameWithoutExtension(targetPath);
        string ext = Path.GetExtension(targetPath);
        if (string.IsNullOrEmpty(ext)) ext = ".xlsx";
        int idx = 1;
        string cand;
        do
        {
            cand = Path.Combine(dir, $"{stem}-{idx}{ext}");
            idx++;
        } while (File.Exists(cand));
        return cand;
    }

    private static void BuildSummarySheet(IXLWorksheet ws, LongitudinalAutoDesignResult d)
    {
        ws.Cell(1, 1).Value = "항목";
        ws.Cell(1, 2).Value = "값";
        ws.Cell(1, 3).Value = "비고";
        var rows = new (string K, object V, string Note)[]
        {
            ("노선명", d.RouteId, $"Rev {d.Revision}"),
            ("관로용도", d.ServiceType.ToString(), d.PipeMaterial),
            ("접합방식", d.JointAlignment.ToString(), "KDS 61 40 00"),
            ("총 연장(m)", d.TotalLengthM, $"측점 {d.Nodes.Count}개 / 구간 {d.Segments.Count}개"),
            ("토피 미달", d.CoverFailCount, "개소"),
            ("유속 이탈", d.VelocityFailCount, "구간"),
            ("부관(Drop)", d.DropManholeCount, "개소"),
            ("월류 위험", d.FloodedNodeCount, "개소"),
            ("보조맨홀 후보", d.AuxiliaryManholes.Count, "개소"),
            ("부속시설 후보", d.Appurtenances.Count, "공기변/이토변")
        };
        for (int i = 0; i < rows.Length; i++)
        {
            int r = i + 2;
            ws.Cell(r, 1).Value = rows[i].K;
            if (rows[i].V is double dv) { ws.Cell(r, 2).Value = dv; ws.Cell(r, 2).Style.NumberFormat.Format = "0.000"; }
            else if (rows[i].V is int iv) ws.Cell(r, 2).Value = iv;
            else ws.Cell(r, 2).Value = rows[i].V?.ToString() ?? string.Empty;
            ws.Cell(r, 3).Value = rows[i].Note;
        }
        ws.Columns(1, 3).AdjustToContents();
    }

    private static void BuildNodeSheet(IXLWorksheet ws, LongitudinalAutoDesignResult d)
    {
        string[] h =
        {
            "측점", "누가거리(m)", "지반고(m)", "유입관저(m)", "유출관저(m)", "관정고(m)",
            "관경(mm)", "토피(m)", "토피판정", "굴착심도(m)", "낙차(m)", "부관",
            "HGL(m)", "EGL(m)", "수압(kPa)", "월류위험"
        };
        for (int c = 0; c < h.Length; c++) ws.Cell(1, c + 1).Value = h[c];
        for (int i = 0; i < d.Nodes.Count; i++)
        {
            DesignedStationNode nd = d.Nodes[i];
            int r = i + 2;
            ws.Cell(r, 1).Value = nd.StationId;
            ws.Cell(r, 2).Value = nd.ChainageM;
            ws.Cell(r, 3).Value = nd.GroundElevM;
            ws.Cell(r, 4).Value = nd.IncomingInvertM;
            ws.Cell(r, 5).Value = nd.OutgoingInvertM;
            ws.Cell(r, 6).Value = nd.CrownElevM;
            ws.Cell(r, 7).Value = nd.DiameterMm;
            ws.Cell(r, 8).Value = nd.CoverDepthM;
            ws.Cell(r, 9).Value = nd.CoverPass ? "PASS" : "FAIL";
            ws.Cell(r, 10).Value = nd.ExcavationDepthM;
            ws.Cell(r, 11).Value = nd.DropHeightM;
            ws.Cell(r, 12).Value = nd.DropManholeRequired ? "필요" : "-";
            ws.Cell(r, 13).Value = nd.HglElevM;
            ws.Cell(r, 14).Value = nd.EglElevM;
            if (nd.PressureKpa.HasValue) ws.Cell(r, 15).Value = nd.PressureKpa.Value;
            else ws.Cell(r, 15).Value = "-";
            ws.Cell(r, 16).Value = nd.IsFlooded ? "위험" : "안전";
        }
        ws.Columns(1, h.Length).AdjustToContents();
    }

    private static void BuildSegmentSheet(IXLWorksheet ws, LongitudinalAutoDesignResult d)
    {
        string[] h =
        {
            "시점", "종점", "연장(m)", "관경(mm)", "구배(%)", "유량(m³/s)",
            "유속(m/s)", "충수율", "Froude", "소류력(Pa)", "마찰손실(m)", "국부손실(m)", "판정/비고"
        };
        for (int c = 0; c < h.Length; c++) ws.Cell(1, c + 1).Value = h[c];
        for (int i = 0; i < d.Segments.Count; i++)
        {
            DesignedPipeSegment sg = d.Segments[i];
            int r = i + 2;
            ws.Cell(r, 1).Value = sg.FromStationId;
            ws.Cell(r, 2).Value = sg.ToStationId;
            ws.Cell(r, 3).Value = sg.LengthM;
            ws.Cell(r, 4).Value = sg.DiameterMm;
            ws.Cell(r, 5).Value = sg.SlopePct;
            ws.Cell(r, 6).Value = sg.DesignFlowM3s;
            ws.Cell(r, 7).Value = sg.VelocityMps;
            ws.Cell(r, 8).Value = sg.FillingRatio;
            ws.Cell(r, 9).Value = sg.FroudeNumber;
            ws.Cell(r, 10).Value = sg.ShearStressPa;
            ws.Cell(r, 11).Value = sg.HeadLossM;
            ws.Cell(r, 12).Value = sg.LocalLossM;
            ws.Cell(r, 13).Value = sg.Note;
        }
        ws.Columns(1, h.Length).AdjustToContents();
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
