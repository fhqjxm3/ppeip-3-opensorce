using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum TextAnchorKind { Insertion, Alignment }

public enum TextFrameKind { WCS, UCS }

public enum TextStringPolicy { Raw, Display }

public enum TextOrderPolicy { InputOrder, HandleAscending }

public enum TextTargetMode { NewWorkbook, ExistingRange }

public sealed record TextSnapshot(
    string Handle, string RawText, string? DisplayText, bool IsText,
    double InsX, double InsY, double InsZ,
    double? AlignX, double? AlignY, double? AlignZ);

public sealed record UcsTransform(double M00, double M01, double M02,
    double M10, double M11, double M12, double M20, double M21, double M22,
    double OX, double OY, double OZ);

public sealed record TextExportRequest(
    IReadOnlyList<TextSnapshot> Items, TextAnchorKind Anchor, TextFrameKind Frame,
    UcsTransform? Ucs, TextStringPolicy StringPolicy, TextOrderPolicy Order,
    int CoordinateDigits, int MaxTextLength, TextTargetMode TargetMode,
    string? ExistingSheet, int ExistingStartRow, string SourceRevision,
    string TargetPath, TargetConflictPolicy? ConflictPolicy);

public sealed record TextExportRow(
    int Row, string Handle, string Text, double X, double Y, double Z, string AnchorUsed);

public sealed record TextExportResult(
    IReadOnlyList<TextExportRow> Rows, IReadOnlyList<string> NonTextScope,
    IReadOnlyList<string> Losses, IReadOnlyList<string> Errors,
    string TargetPath, string Receipt);

public static class TextExportEngine
{
    private const int ExcelCellLimit = 32767;

        public static TextExportResult Run(TextExportRequest req)
    {
        req = req with { Items = req.Items ?? Array.Empty<TextSnapshot>() };
        var errors = new List<string>();
        var nonText = new List<string>();
        var losses = new List<string>();
        if (string.IsNullOrWhiteSpace(req.SourceRevision))
            errors.Add("STALE: source revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.TargetPath))
            errors.Add("UNKNOWN_EFFECT: 대상 경로 명시 필수.");
        if (req.CoordinateDigits < 0 || req.CoordinateDigits > 15)
            errors.Add("UNSUPPORTED: 좌표 정밀도 0–15 명시 필수.");
        if (req.MaxTextLength < 0)
            errors.Add("UNSUPPORTED: 최대 문자 길이 음수 불가.");
        if (req.Frame == TextFrameKind.UCS && req.Ucs == null)
            errors.Add("UNSUPPORTED: UCS 프레임은 명시 변환 행렬 필수(추론 금지).");
        if (req.TargetMode == TextTargetMode.ExistingRange &&
            (string.IsNullOrWhiteSpace(req.ExistingSheet) || req.ExistingStartRow < 1))
            errors.Add("STALE: 기존 범위는 시트명·시작 행 명시 필수.");
        if (errors.Count > 0)
            return new TextExportResult(Array.Empty<TextExportRow>(), nonText, losses, errors, "", "");
        var texts = new List<TextSnapshot>();
        foreach (var it in req.Items)
        {
            if (!it.IsText) { nonText.Add($"NON_TEXT_SCOPE: {it.Handle} TEXT 외 객체 — 별도 범위(출력 제외)."); continue; }
            texts.Add(it);
        }
        var ordered = req.Order == TextOrderPolicy.HandleAscending
            ? texts.OrderBy(t => t.Handle, StringComparer.Ordinal).ToList() : texts.ToList();
        var rows = new List<TextExportRow>();
        int rowIdx = req.TargetMode == TextTargetMode.ExistingRange ? req.ExistingStartRow : 2;
        foreach (var t in ordered)
        {
            double x, y, z; string anchorUsed;
            if (req.Anchor == TextAnchorKind.Alignment)
            {
                if (t.AlignX == null || t.AlignY == null || t.AlignZ == null)
                { errors.Add($"UNSUPPORTED: {t.Handle} 정렬점 부재 — anchor Alignment 거절(추론 금지)."); continue; }
                x = t.AlignX.Value; y = t.AlignY.Value; z = t.AlignZ.Value; anchorUsed = "ALIGNMENT";
            }
            else { x = t.InsX; y = t.InsY; z = t.InsZ; anchorUsed = "INSERTION"; }
            if (req.Frame == TextFrameKind.UCS && req.Ucs != null)
            {
                var u = req.Ucs;
                double nx = u.M00 * x + u.M01 * y + u.M02 * z + u.OX;
                double ny = u.M10 * x + u.M11 * y + u.M12 * z + u.OY;
                double nz = u.M20 * x + u.M21 * y + u.M22 * z + u.OZ;
                x = nx; y = ny; z = nz;
            }
            double rx = Math.Round(x, req.CoordinateDigits), ry = Math.Round(y, req.CoordinateDigits), rz = Math.Round(z, req.CoordinateDigits);
            if (rx != x || ry != y || rz != z)
                losses.Add($"PRECISION_LOSS: {t.Handle} 좌표 반올림({req.CoordinateDigits}자리) — 원값 보존 아님(기록).");
            string text = req.StringPolicy == TextStringPolicy.Display ? (t.DisplayText ?? t.RawText) : t.RawText;
            int limit = req.MaxTextLength > 0 ? Math.Min(req.MaxTextLength, ExcelCellLimit) : ExcelCellLimit;
            if (text.Length > limit)
            {
                losses.Add($"LENGTH_LOSS: {t.Handle} 문자 {text.Length}→{limit} 절단(원문 CAD 불변).");
                text = text.Substring(0, limit);
            }
            rows.Add(new TextExportRow(rowIdx, t.Handle, text, rx, ry, rz, anchorUsed));
            rowIdx++;
        }
        if (errors.Count > 0)
            return new TextExportResult(rows, nonText, losses, errors, "", "");
        if (rows.Count == 0)
        {
            errors.Add("UNKNOWN_EFFECT: 출력 행 0건 — TEXT 없음.");
            return new TextExportResult(rows, nonText, losses, errors, "", "");
        }
        string target = req.TargetPath;
        if (req.TargetMode == TextTargetMode.NewWorkbook && File.Exists(target))
        {
            if (req.ConflictPolicy == null)
            {
                errors.Add("STALE: 기존 대상 존재 — SeparateName/Replace 명시 선택 필수(자동 overwrite 금지).");
                return new TextExportResult(rows, nonText, losses, errors, "", "");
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
            return new TextExportResult(rows, nonText, losses, errors, "", "");
        }
        string staging = target + ".staging-" + Guid.NewGuid().ToString("N") + ".xlsx";
        var headers = new[] { "Handle", "Text", "X", "Y", "Z", "Anchor" };
        if (req.TargetMode == TextTargetMode.NewWorkbook)
        {
            using var wb = new XLWorkbook();
            var ws = wb.AddWorksheet("TextExport");
            for (int c = 0; c < headers.Length; c++) ws.Cell(1, c + 1).Value = headers[c];
            foreach (var r in rows) WriteRow(ws, r);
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
                        for (int c = 1; c <= headers.Length; c++)
                            if (!ws.Cell(r.Row, c).IsEmpty())
                            {
                                rangeError = $"STALE: 행 {r.Row} 열 {c} 기존 값 존재 — 빈 셀만 가능(overwrite 금지).";
                                break;
                            }
                        if (rangeError != null) break;
                    }
                    if (rangeError == null)
                    {
                        foreach (var r in rows) WriteRow(ws, r);
                        wb.Save();
                    }
                }
            }
            if (rangeError != null)
            {
                File.Delete(staging);
                errors.Add(rangeError);
                return new TextExportResult(rows, nonText, losses, errors, "", "");
            }
        }
        bool ok = true;
        using (var wb = new XLWorkbook(staging))
        {
            var ws = req.TargetMode == TextTargetMode.NewWorkbook ? wb.Worksheet("TextExport") : wb.Worksheet(req.ExistingSheet!);
            foreach (var r in rows)
            {
                var cell = ws.Cell(r.Row, 2);
                if (cell.GetString() != r.Text || cell.HasFormula) { ok = false; break; }
                if (ws.Cell(r.Row, 3).GetValue<double>() != r.X) { ok = false; break; }
            }
        }
        if (!ok)
        {
            File.Delete(staging);
            errors.Add("UNKNOWN_EFFECT: 재읽기 대조 실패 — staging 폐기, 대상 무변경.");
            return new TextExportResult(rows, nonText, losses, errors, "", "");
        }
        if (File.Exists(target)) File.Replace(staging, target, null);
        else File.Move(staging, target);
        string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target));
        string receipt = $"EXPORT|rows={rows.Count}|anchor={req.Anchor}|frame={req.Frame}|policy={req.StringPolicy}|수식승격금지|손실={losses.Count}|nonText={nonText.Count}|대응표|CAD불변|sha256={hash.Substring(0, 16)}";
        return new TextExportResult(rows, nonText, losses, errors, target, receipt);
    }

    private static void WriteRow(IXLWorksheet ws, TextExportRow r)
    {
        ws.Cell(r.Row, 1).Value = r.Handle;
        var cell = ws.Cell(r.Row, 2);
        cell.SetValue(r.Text);
        ws.Cell(r.Row, 3).Value = r.X;
        ws.Cell(r.Row, 4).Value = r.Y;
        ws.Cell(r.Row, 5).Value = r.Z;
        ws.Cell(r.Row, 6).Value = r.AnchorUsed;
    }

    private static void AddMapping(XLWorkbook wb, IReadOnlyList<TextExportRow> rows)
    {
        var map = wb.AddWorksheet("대응표");
        map.Cell(1, 1).Value = "Row"; map.Cell(1, 2).Value = "Handle"; map.Cell(1, 3).Value = "Sheet";
        int mr = 2;
        foreach (var r in rows)
        {
            map.Cell(mr, 1).Value = r.Row;
            map.Cell(mr, 2).Value = r.Handle;
            map.Cell(mr, 3).Value = "TextExport";
            mr++;
        }
    }
}