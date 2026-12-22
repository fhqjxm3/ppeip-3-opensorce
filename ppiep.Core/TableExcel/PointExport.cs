using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum ZInclusion { Unspecified, Include, Exclude }

public enum PointPrecisionPolicy { NumericOnly, StringParallel }

public sealed record PointPick(int Occurrence, double X, double Y, double Z, string? Label);

public sealed record PointBounds(double MinX, double MaxX, double MinY, double MaxY);

public sealed record PointExportRequest(
    IReadOnlyList<PointPick> Picks, ZInclusion IncludeZ, PointPrecisionPolicy Precision,
    int CoordinateDigits, string FrameToken, string UnitToken, PointBounds? Bounds,
    TextTargetMode TargetMode, string? ExistingSheet, int ExistingStartRow,
    string SourceRevision, string TargetPath, TargetConflictPolicy? ConflictPolicy);

public sealed record PointExportRow(
    int Row, int Occurrence, double X, double Y, double? Z,
    string? XRaw, string? YRaw, string? ZRaw, string? Label);

public sealed record PointExportResult(
    IReadOnlyList<PointExportRow> Rows, IReadOnlyList<string> Losses,
    IReadOnlyList<string> Errors, string TargetPath, string Receipt);

public static class PointExportEngine
{
    private static string Inv(double v) => v.ToString("R", CultureInfo.InvariantCulture);

        public static PointExportResult Run(PointExportRequest req)
    {
        req = req with { Picks = req.Picks ?? Array.Empty<PointPick>() };
        var errors = new List<string>();
        var losses = new List<string>();
        if (req.IncludeZ == ZInclusion.Unspecified)
            errors.Add("UNSUPPORTED: include_z 명시 필수(미선택 거절 — 기본값 금지).");
        if (string.IsNullOrWhiteSpace(req.SourceRevision))
            errors.Add("STALE: source revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.TargetPath))
            errors.Add("UNKNOWN_EFFECT: 대상 경로 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.FrameToken))
            errors.Add("UNSUPPORTED: frame 토큰 명시 필수(추론 금지).");
        if (string.IsNullOrWhiteSpace(req.UnitToken))
            errors.Add("UNSUPPORTED: 좌표 단위 토큰 명시 필수.");
        if (req.CoordinateDigits < 0 || req.CoordinateDigits > 15)
            errors.Add("UNSUPPORTED: 좌표 정밀도 0–15 명시 필수.");
        if (req.Picks.Count == 0)
            errors.Add("UNKNOWN_EFFECT: pick 0건.");
        if (req.TargetMode == TextTargetMode.ExistingRange &&
            (string.IsNullOrWhiteSpace(req.ExistingSheet) || req.ExistingStartRow < 1))
            errors.Add("STALE: 기존 범위는 시트명·시작 행 명시 필수.");
        if (errors.Count > 0)
            return new PointExportResult(Array.Empty<PointExportRow>(), losses, errors, "", "");
        if (req.Bounds != null)
        {
            var b = req.Bounds;
            foreach (var p in req.Picks)
                if (p.X < b.MinX || p.X > b.MaxX || p.Y < b.MinY || p.Y > b.MaxY)
                    errors.Add($"UNSUPPORTED: pick {p.Occurrence} ({Inv(p.X)},{Inv(p.Y)}) 범위 초과 — 전체 거절.");
            if (errors.Count > 0)
                return new PointExportResult(Array.Empty<PointExportRow>(), losses, errors, "", "");
        }
        bool zOut = req.IncludeZ == ZInclusion.Include;
        var rows = new List<PointExportRow>();
        int rowIdx = req.TargetMode == TextTargetMode.ExistingRange ? req.ExistingStartRow : 2;
        foreach (var p in req.Picks)
        {
            double x = p.X, y = p.Y; double? z = zOut ? p.Z : (double?)null;
            if (req.Precision == PointPrecisionPolicy.NumericOnly)
            {
                double rx = Math.Round(x, req.CoordinateDigits), ry = Math.Round(y, req.CoordinateDigits);
                double? rz = z.HasValue ? Math.Round(z.Value, req.CoordinateDigits) : (double?)null;
                if (rx != x || ry != y || (z.HasValue && rz != z))
                    losses.Add($"PRECISION_LOSS: pick {p.Occurrence} 반올림({req.CoordinateDigits}자리) — StringParallel 선택 가능.");
                x = rx; y = ry; z = rz;
                rows.Add(new PointExportRow(rowIdx, p.Occurrence, x, y, z, null, null, null, p.Label));
            }
            else
            {
                rows.Add(new PointExportRow(rowIdx, p.Occurrence, x, y, z, Inv(p.X), Inv(p.Y), zOut ? Inv(p.Z) : null, p.Label));
            }
            rowIdx++;
        }
        string target = req.TargetPath;
        if (req.TargetMode == TextTargetMode.NewWorkbook && File.Exists(target))
        {
            if (req.ConflictPolicy == null)
            {
                errors.Add("STALE: 기존 대상 존재 — SeparateName/Replace 명시 선택 필수(자동 overwrite 금지).");
                return new PointExportResult(rows, losses, errors, "", "");
            }
            if (req.ConflictPolicy == TargetConflictPolicy.SeparateName)
            {
                string dir = Path.GetDirectoryName(target) ?? ".";
                string name = Path.GetFileNameWithoutExtension(target);
                int n = 1;
                do { target = Path.Combine(dir, $"{name}-{n}.xlsx"); n++; } while (File.Exists(target));
            }
        }
        if (req.TargetMode == TextTargetMode.ExistingRange && !File.Exists(target))
        {
            errors.Add("STALE: 기존 범위 대상 워크북 부재.");
            return new PointExportResult(rows, losses, errors, "", "");
        }
        var headers = new List<string> { "Occurrence", "X", "Y" };
        if (zOut) headers.Add("Z");
        if (req.Precision == PointPrecisionPolicy.StringParallel)
        {
            headers.Add("X_raw"); headers.Add("Y_raw");
            if (zOut) headers.Add("Z_raw");
        }
        headers.Add("Label"); headers.Add("Frame"); headers.Add("Unit");
        string staging = target + ".staging-" + Guid.NewGuid().ToString("N") + ".xlsx";
        if (req.TargetMode == TextTargetMode.NewWorkbook)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("PointExport");
            for (int c = 0; c < headers.Count; c++) ws.Cell(1, c + 1).Value = headers[c];
            foreach (var r in rows) WriteRow(ws, r, req, zOut);
            AddMapping(wb, rows);
            ExcelTableDefaults.ApplyCenterAlignment(wb);
            wb.SaveAs(staging);
        }
        else
        {
            File.Copy(target, staging);
            string? rangeError = null;
            using (var wb = new XLWorkbook(staging))
            {
                var ws = wb.Worksheets.FirstOrDefault(w => w.Name == req.ExistingSheet);
                if (ws == null)
                    rangeError = $"STALE: 시트 '{req.ExistingSheet}' 부재.";
                else
                {
                    foreach (var r in rows)
                    {
                        for (int c = 1; c <= headers.Count; c++)
                            if (!ws.Cell(r.Row, c).IsEmpty())
                            { rangeError = $"STALE: 행 {r.Row} 열 {c} 기존 값 존재 — 빈 셀만 가능(overwrite 금지)."; break; }
                        if (rangeError != null) break;
                    }
                    if (rangeError == null)
                    {
                        foreach (var r in rows) WriteRow(ws, r, req, zOut);
                        wb.Save();
                    }
                }
            }
            if (rangeError != null)
            {
                File.Delete(staging);
                errors.Add(rangeError);
                return new PointExportResult(rows, losses, errors, "", "");
            }
        }
        bool ok = true;
        using (var wb = new XLWorkbook(staging))
        {
            var ws = req.TargetMode == TextTargetMode.NewWorkbook ? wb.Worksheet("PointExport") : wb.Worksheets.First(w => w.Name == req.ExistingSheet);
            int xi = headers.IndexOf("X") + 1, yi = headers.IndexOf("Y") + 1;
            int zi = zOut ? headers.IndexOf("Z") + 1 : -1;
            foreach (var r in rows)
            {
                if (ws.Cell(r.Row, xi).GetValue<double>() != r.X || ws.Cell(r.Row, yi).GetValue<double>() != r.Y) { ok = false; break; }
                if (zOut && r.Z.HasValue && ws.Cell(r.Row, zi).GetValue<double>() != r.Z.Value) { ok = false; break; }
                if (r.Label != null)
                {
                    int li = headers.IndexOf("Label") + 1;
                    if (ws.Cell(r.Row, li).HasFormula) { ok = false; break; }
                }
            }
        }
        if (!ok)
        {
            File.Delete(staging);
            errors.Add("UNKNOWN_EFFECT: 재읽기 대조 실패 — staging 폐기, 대상 무변경.");
            return new PointExportResult(rows, losses, errors, "", "");
        }
        if (File.Exists(target)) File.Replace(staging, target, null);
        else File.Move(staging, target);
        string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target));
        string receipt = $"EXPORT|rows={rows.Count}|중복보존|includeZ={req.IncludeZ}|precision={req.Precision}|frame={req.FrameToken}|unit={req.UnitToken}|손실={losses.Count}|수식승격금지|대응표|CAD불변|sha256={hash.Substring(0, 16)}";
        return new PointExportResult(rows, losses, errors, target, receipt);
    }

    private static void WriteRow(IXLWorksheet ws, PointExportRow r, PointExportRequest req, bool zOut)
    {
        int c = 1;
        ws.Cell(r.Row, c++).Value = r.Occurrence;
        ws.Cell(r.Row, c++).Value = r.X;
        ws.Cell(r.Row, c++).Value = r.Y;
        if (zOut) { if (r.Z.HasValue) ws.Cell(r.Row, c).Value = r.Z.Value; c++; }
        if (req.Precision == PointPrecisionPolicy.StringParallel)
        {
            if (r.XRaw != null) ws.Cell(r.Row, c).SetValue(r.XRaw); c++;
            if (r.YRaw != null) ws.Cell(r.Row, c).SetValue(r.YRaw); c++;
            if (zOut) { if (r.ZRaw != null) ws.Cell(r.Row, c).SetValue(r.ZRaw); c++; }
        }
        if (r.Label != null) ws.Cell(r.Row, c).SetValue(r.Label); c++;
        ws.Cell(r.Row, c++).Value = req.FrameToken;
        ws.Cell(r.Row, c).Value = req.UnitToken;
    }

    private static void AddMapping(XLWorkbook wb, IReadOnlyList<PointExportRow> rows)
    {
        var map = wb.AddWorksheet("대응표");
        map.Cell(1, 1).Value = "Row"; map.Cell(1, 2).Value = "Occurrence"; map.Cell(1, 3).Value = "Sheet";
        int mr = 2;
        foreach (var r in rows)
        {
            map.Cell(mr, 1).Value = r.Row;
            map.Cell(mr, 2).Value = r.Occurrence;
            map.Cell(mr, 3).Value = "PointExport";
            mr++;
        }
    }
}