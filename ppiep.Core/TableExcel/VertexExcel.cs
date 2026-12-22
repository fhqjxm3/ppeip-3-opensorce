using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum VertexExportDirection { AsOriginal, Reversed }

public enum VertexOutputSchema { Full, CoordinatesOnly }

public enum EditCommitPolicy { AllOrNothing, PartialPreserve }

public sealed record VertexPoint(
    int Occurrence, double X, double Y, double Bulge,
    double? StartWidth, double? EndWidth, string? OriginalId);

public sealed record VertexPolyline(
    string Handle, string Revision, string FrameToken, bool Closed,
    IReadOnlyList<VertexPoint> Vertices, IReadOnlyList<string> LinkRefs,
    string OriginalDirection, string? FlowSign);

public sealed record VertexRowBinding(int Occurrence, int Row, string? ExpectedX, string? ExpectedY);

public sealed record VertexExcelRequest(
    VertexPolyline Polyline, VertexExportDirection Direction, VertexOutputSchema Schema,
    bool IsEdit, IReadOnlyList<VertexRowBinding>? RowBindings, EditCommitPolicy? CommitPolicy,
    IReadOnlyDictionary<string, string>? DirectionMapping,
    string TargetPath, TargetConflictPolicy? ConflictPolicy);

public sealed record VertexRow(
    int Occurrence, int Row, string X, string Y, string? Bulge,
    string? StartWidth, string? EndWidth, string? OriginalId,
    string FrameToken, string FlowSignToken, IReadOnlyList<string> LinkRefs);

public sealed record VertexExcelResult(
    IReadOnlyList<VertexRow> Rows, IReadOnlyList<string> Warnings,
    IReadOnlyList<string> Errors, IReadOnlyList<int> AppliedRows,
    string TargetPath, string Receipt);

public static class VertexExcelEngine
{
    private static string Num(double v) => v.ToString("R", CultureInfo.InvariantCulture);

        public static IReadOnlyList<VertexPoint> Reverse(IReadOnlyList<VertexPoint> src, bool closed)
    {
        int n = src.Count;
        var result = new VertexPoint[n];
        for (int k = 0; k < n; k++)
        {
            var old = src[n - 1 - k];
            double bulge; double? sw, ew;
            if (closed)
            {
                int s = (n - 1 - k) % n;
                bulge = -src[s].Bulge;
                sw = src[s].EndWidth;
                ew = src[s].StartWidth;
            }
            else if (k < n - 1)
            {
                int s = n - 2 - k;
                bulge = -src[s].Bulge;
                sw = src[s].EndWidth;
                ew = src[s].StartWidth;
            }
            else
            {
                bulge = 0; sw = null; ew = null;
            }
            result[k] = new VertexPoint(k, old.X, old.Y, bulge, sw, ew, old.OriginalId);
        }
        return result;
    }

        public static VertexExcelResult Run(VertexExcelRequest req)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var pl = req.Polyline;
        if (string.IsNullOrWhiteSpace(pl.Revision))
            errors.Add("STALE_ROW: 객체 revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(pl.FrameToken))
            errors.Add("UNKNOWN_DIRECTION_FIELD: 평면 프레임 토큰 명시 필수(추론 금지).");
        if (string.IsNullOrWhiteSpace(pl.OriginalDirection))
            errors.Add("UNKNOWN_DIRECTION_FIELD: 원본 방향 토큰 명시 필수.");
        else if (req.DirectionMapping != null && !req.DirectionMapping.ContainsKey(pl.OriginalDirection))
            errors.Add($"UNMAPPED_DIRECTION: 방향 토큰 '{pl.OriginalDirection}' 매핑 부재 — 거절(보수적).");
        if (pl.Vertices.Count < 2)
            errors.Add("STALE_ROW: vertex 2개 미만 — 폴리선 아님.");
        if (string.IsNullOrWhiteSpace(req.TargetPath))
            errors.Add("TARGET_CONFLICT: 대상 경로 명시 필수.");
        if (req.IsEdit && (req.RowBindings == null || req.RowBindings.Count == 0))
            errors.Add("STALE_ROW: EDIT은 행 바인딩 명시 필수.");
        if (req.IsEdit && req.CommitPolicy == null)
            errors.Add("UNKNOWN_DIRECTION_FIELD: EDIT 커밋 정책 명시 필수(AllOrNothing/PartialPreserve).");
        var vertices = req.Direction == VertexExportDirection.Reversed
            ? Reverse(pl.Vertices, pl.Closed) : pl.Vertices;
        bool hasCurve = vertices.Any(v => Math.Abs(v.Bulge) > 1e-12);
        if (req.Schema == VertexOutputSchema.CoordinatesOnly && hasCurve)
            warnings.Add("LOSSY_CURVE: 곡선 segment 존재 — 단순 좌표표는 bulge/width 손실(원본 CAD 불변, Full 스키마 선택 가능).");
        string flowToken = pl.FlowSign ?? "UNKNOWN";
        var rows = new List<VertexRow>();
        var bindings = req.RowBindings?.ToDictionary(b => b.Occurrence) ?? new Dictionary<int, VertexRowBinding>();
        for (int i = 0; i < vertices.Count; i++)
        {
            var v = vertices[i];
            int row = req.IsEdit ? (bindings.TryGetValue(v.Occurrence, out var b) ? b.Row : -1) : i + 2;
            if (req.IsEdit && row < 2) continue;
            rows.Add(new VertexRow(v.Occurrence, row, Num(v.X), Num(v.Y),
                req.Schema == VertexOutputSchema.Full ? Num(v.Bulge) : null,
                req.Schema == VertexOutputSchema.Full && v.StartWidth.HasValue ? Num(v.StartWidth.Value) : null,
                req.Schema == VertexOutputSchema.Full && v.EndWidth.HasValue ? Num(v.EndWidth.Value) : null,
                v.OriginalId, pl.FrameToken, flowToken, pl.LinkRefs));
        }
        if (errors.Count > 0)
            return new VertexExcelResult(rows, warnings, errors, Array.Empty<int>(), "", "");
        string target = req.TargetPath;
        if (!req.IsEdit && File.Exists(target))
        {
            if (req.ConflictPolicy == null)
            {
                errors.Add("TARGET_CONFLICT: 기존 대상 존재 — SeparateName/Replace 명시 선택 필수.");
                return new VertexExcelResult(rows, warnings, errors, Array.Empty<int>(), "", "");
            }
            if (req.ConflictPolicy == TargetConflictPolicy.SeparateName)
            {
                string dir = Path.GetDirectoryName(target) ?? ".";
                string name = Path.GetFileNameWithoutExtension(target);
                int n = 1;
                do { target = Path.Combine(dir, $"{name}-{n}.xlsx"); n++; } while (File.Exists(target));
            }
        }
        if (req.IsEdit && !File.Exists(target))
        {
            errors.Add("STALE_ROW: EDIT 대상 워크북 부재.");
            return new VertexExcelResult(rows, warnings, errors, Array.Empty<int>(), "", "");
        }
        var headers = new List<string> { "Occurrence", "X", "Y" };
        if (req.Schema == VertexOutputSchema.Full) headers.AddRange(new[] { "Bulge", "StartWidth", "EndWidth" });
        headers.AddRange(new[] { "OriginalId", "Frame", "FlowSign", "LinkRefs" });
        string staging = target + ".staging-" + Guid.NewGuid().ToString("N") + ".xlsx";
        var applied = new List<int>();
        if (!req.IsEdit)
        {
            using (var wb = new XLWorkbook())
            {
                var ws = wb.AddWorksheet("Vertex");
                for (int c = 0; c < headers.Count; c++) ws.Cell(1, c + 1).Value = headers[c];
                int r = 2;
                foreach (var row in rows) { WriteRow(ws, r, row, req.Schema); r++; }
                ExcelTableDefaults.ApplyCenterAlignment(wb);
                wb.SaveAs(staging);
            }
            applied.AddRange(rows.Select(r => r.Row));
        }
        else
        {
            File.Copy(target, staging);
            var stale = new List<string>();
            using (var wb = new XLWorkbook(staging))
            {
                var ws = wb.Worksheets.FirstOrDefault() ?? wb.AddWorksheet("Vertex");
                foreach (var row in rows)
                {
                    var b = bindings[row.Occurrence];
                    string curX = ws.Cell(row.Row, 2).IsEmpty() ? "" : ws.Cell(row.Row, 2).GetString();
                    string curY = ws.Cell(row.Row, 3).IsEmpty() ? "" : ws.Cell(row.Row, 3).GetString();
                    bool okX = b.ExpectedX == null || b.ExpectedX == curX;
                    bool okY = b.ExpectedY == null || b.ExpectedY == curY;
                    if (!okX || !okY)
                        stale.Add($"STALE_ROW: 행 {row.Row} 기존 값 불일치(X:{curX}≠{b.ExpectedX ?? "(무검사)"} Y:{curY}≠{b.ExpectedY ?? "(무검사)"}) — 해당 행 미적용.");
                }
                if (stale.Count > 0 && req.CommitPolicy == EditCommitPolicy.AllOrNothing)
                {
                    errors.AddRange(stale);
                }
                else
                {
                    foreach (var row in rows)
                    {
                        var b = bindings[row.Occurrence];
                        string curX = ws.Cell(row.Row, 2).IsEmpty() ? "" : ws.Cell(row.Row, 2).GetString();
                        string curY = ws.Cell(row.Row, 3).IsEmpty() ? "" : ws.Cell(row.Row, 3).GetString();
                        bool okX = b.ExpectedX == null || b.ExpectedX == curX;
                        bool okY = b.ExpectedY == null || b.ExpectedY == curY;
                        if (!okX || !okY) continue;
                        WriteRow(ws, row.Row, row, req.Schema);
                        applied.Add(row.Row);
                    }
                    if (stale.Count > 0)
                    {
                        errors.AddRange(stale);
                        warnings.Add("PARTIAL_COMMIT: 일부 행 미적용 — 적용분 보존, 자동 파괴적 rollback 없음.");
                    }
                    wb.Save();
                }
            }
            if (errors.Count > 0 && req.CommitPolicy == EditCommitPolicy.AllOrNothing)
            {
                File.Delete(staging);
                return new VertexExcelResult(rows, warnings, errors, Array.Empty<int>(), "", "");
            }
        }
        bool readOk = true;
        using (var wb = new XLWorkbook(staging))
        {
            var ws = wb.Worksheet("Vertex") ?? wb.Worksheets.First();
            foreach (var row in rows.Where(r => applied.Contains(r.Row)))
            {
                if (ws.Cell(row.Row, 2).GetString() != row.X || ws.Cell(row.Row, 3).GetString() != row.Y)
                { readOk = false; break; }
            }
        }
        if (!readOk)
        {
            File.Delete(staging);
            errors.Add("STAGING_MISMATCH: readback 대조 실패 — staging 폐기, 대상 무변경.");
            return new VertexExcelResult(rows, warnings, errors, Array.Empty<int>(), "", "");
        }
        if (File.Exists(target)) File.Replace(staging, target, null);
        else File.Move(staging, target);
        string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target));
        string receipt = $"{(req.IsEdit ? "EDIT" : "CREATE")}|direction={req.Direction}|schema={req.Schema}|rows={rows.Count}|applied={applied.Count}|flowSign={flowToken}(방향독립)|lossy={(warnings.Any(w => w.StartsWith("LOSSY_CURVE")) ? "Y" : "N")}|CAD불변|sha256={hash.Substring(0, 16)}";
        return new VertexExcelResult(rows, warnings, errors, applied, target, receipt);
    }

    private static void WriteRow(IXLWorksheet ws, int r, VertexRow row, VertexOutputSchema schema)
    {
        ws.Cell(r, 1).Value = row.Occurrence;
        ws.Cell(r, 2).Value = row.X;
        ws.Cell(r, 3).Value = row.Y;
        int c = 4;
        if (schema == VertexOutputSchema.Full)
        {
            if (row.Bulge != null) ws.Cell(r, c).Value = row.Bulge; c++;
            if (row.StartWidth != null) ws.Cell(r, c).Value = row.StartWidth; c++;
            if (row.EndWidth != null) ws.Cell(r, c).Value = row.EndWidth; c++;
        }
        if (row.OriginalId != null) ws.Cell(r, c).Value = row.OriginalId; c++;
        ws.Cell(r, c).Value = row.FrameToken; c++;
        ws.Cell(r, c).Value = row.FlowSignToken; c++;
        ws.Cell(r, c).Value = string.Join(";", row.LinkRefs);
    }
}