using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum CsvDelimiter { Comma, Semicolon, Tab }
public enum CsvLineEnding { Lf, CrLf }
public enum CsvEncoding { Utf8, Utf8Bom }
public enum CsvQuotePolicy { Minimal, Always }
public enum CsvSafetyProfile { Raw, SpreadsheetSafe }
public enum CsvMergePolicy { TopLeftOnly, RepeatAll }

public sealed record Table2CsvRequest(
    TableSnapshot Snapshot, TableCellValuePolicy ValuePolicy,
    CsvDelimiter Delimiter, CsvLineEnding LineEnding, CsvEncoding Encoding,
    CsvQuotePolicy QuotePolicy, CsvSafetyProfile Safety, CsvMergePolicy MergePolicy,
    string SourceRevision, string TargetPath, TargetConflictPolicy? ConflictPolicy);

public sealed record CsvLossEntry(int Row, int Col, string Kind, string Detail);

public sealed record Table2CsvResult(
    IReadOnlyList<string> Errors, IReadOnlyList<CsvLossEntry> Losses,
    string MainPath, string MainReceipt, string SidecarPath, string SidecarReceipt, string Preview);

public static class Table2CsvEngine
{
    public static Table2CsvResult Plan(Table2CsvRequest req) => Run(req, export: false);
    public static Table2CsvResult Export(Table2CsvRequest req) => Run(req, export: true);

    private static char Delim(CsvDelimiter d) => d switch { CsvDelimiter.Comma => ',', CsvDelimiter.Semicolon => ';', _ => '\t' };
    private static string Eol(CsvLineEnding e) => e == CsvLineEnding.CrLf ? "\r\n" : "\n";

    private static Table2CsvResult Run(Table2CsvRequest req, bool export)
    {
        var errors = new List<string>();
        var losses = new List<CsvLossEntry>();
        string empty = "";
        if (string.IsNullOrWhiteSpace(req.SourceRevision)) errors.Add("STALE: source revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.TargetPath)) errors.Add("대상 경로 명시 필수.");
        if (!req.TargetPath.EndsWith(".csv", StringComparison.OrdinalIgnoreCase)) errors.Add("오도 확장자 금지 — .csv 필수.");
        if (req.Snapshot.Cells.Count == 0) errors.Add("테이블 셀 0건 — NOT_APPLIED.");
        if (req.Snapshot.NumRows <= 0 || req.Snapshot.NumColumns <= 0) errors.Add("테이블 크기 명시 필수(양수).");
        if (errors.Count > 0) return new Table2CsvResult(errors, losses, empty, empty, empty, empty, empty);

        var grid = new string?[req.Snapshot.NumRows, req.Snapshot.NumColumns];
        foreach (var cell in req.Snapshot.Cells)
        {
            if (cell.Row < 0 || cell.Row >= req.Snapshot.NumRows || cell.Col < 0 || cell.Col >= req.Snapshot.NumColumns)
            { errors.Add($"셀 좌표 범위 밖({cell.Row},{cell.Col})."); continue; }
            string? v = req.ValuePolicy switch
            {
                TableCellValuePolicy.Display => cell.DisplayText,
                TableCellValuePolicy.CachedValue => cell.CachedValue,
                TableCellValuePolicy.FormulaText => cell.HasFormula ? cell.FormulaText : null,
                _ => null,
            };
            if (v == null)
            {
                errors.Add($"값 부재({cell.Row},{cell.Col}) — {req.ValuePolicy} 추론 대체 금지 거절.");
                continue;
            }
            if (cell.IsMerged)
            {
                bool isTopLeft = cell.Row == cell.MergeTopRow && cell.Col == cell.MergeLeftCol;
                if (req.MergePolicy == CsvMergePolicy.TopLeftOnly)
                {
                    if (isTopLeft) grid[cell.Row, cell.Col] = v;
                    losses.Add(new CsvLossEntry(cell.Row, cell.Col, "MERGE_FLATTENED", $"TopLeftOnly — ({cell.MergeTopRow},{cell.MergeLeftCol}) 값만 보존."));
                }
                else
                {
                    if (isTopLeft)
                        for (int r = cell.MergeTopRow; r <= cell.MergeBottomRow; r++)
                            for (int c = cell.MergeLeftCol; c <= cell.MergeRightCol; c++)
                                if (r >= 0 && r < req.Snapshot.NumRows && c >= 0 && c < req.Snapshot.NumColumns)
                                    grid[r, c] = v;
                    losses.Add(new CsvLossEntry(cell.Row, cell.Col, "MERGE_FLATTENED", "RepeatAll — 좌상단 값 영역 전체 반복(구조 손실)."));
                }
            }
            else grid[cell.Row, cell.Col] = v;
        }
        if (errors.Count > 0) return new Table2CsvResult(errors, losses, empty, empty, empty, empty, empty);

        char[] danger = { '=', '+', '-', '@', '\t', '\r' };
        for (int r = 0; r < req.Snapshot.NumRows; r++)
            for (int c = 0; c < req.Snapshot.NumColumns; c++)
            {
                string v = grid[r, c] ?? "";
                if (v.Length > 0 && Array.IndexOf(danger, v[0]) >= 0)
                {
                    if (req.Safety == CsvSafetyProfile.SpreadsheetSafe)
                    {
                        grid[r, c] = "'" + v;
                        losses.Add(new CsvLossEntry(r, c, "FORMULA_NEUTRALIZED", $"위험 접두 '{v[0]}' — apostrophe 중화(수치 음수 포함·변환 사실 기록)."));
                    }
                    else
                        losses.Add(new CsvLossEntry(r, c, "FORMULA_INJECTION_RISK", $"Raw — 위험 접두 '{v[0]}' 미중화(인용만으로 수식 실행 방지 불가·뷰어 책임)."));
                }
            }

        string csv = Serialize(grid, req);
        string preview = csv.Length > 800 ? csv.Substring(0, 800) : csv;
        if (!export) return new Table2CsvResult(errors, losses, empty, empty, empty, empty, preview);

        string mainPath = req.TargetPath;
        string sidecarPath = mainPath + ".loss.csv";
        foreach (string t in new[] { mainPath, sidecarPath })
            if (File.Exists(t) && req.ConflictPolicy == null)
                return new Table2CsvResult(new[] { $"STALE: 기존 대상 '{Path.GetFileName(t)}' 존재 — SeparateName/Replace 명시 선택 필수." }, losses, empty, empty, empty, empty, empty);
        if (req.ConflictPolicy == TargetConflictPolicy.SeparateName)
        {
            mainPath = Separate(mainPath);
            sidecarPath = Separate(sidecarPath);
        }

        var staging = mainPath + ".staging-" + Guid.NewGuid().ToString("N");
        try
        {
            var enc = req.Encoding == CsvEncoding.Utf8Bom ? new UTF8Encoding(true) : new UTF8Encoding(false);
            var csvBytes = enc.GetPreamble().Concat(enc.GetBytes(csv)).ToArray();
            File.WriteAllBytes(staging, csvBytes);
            var readback = Parse(File.ReadAllText(staging, enc), req);
            for (int r = 0; r < req.Snapshot.NumRows; r++)
                for (int c = 0; c < req.Snapshot.NumColumns; c++)
                {
                    string expected = grid[r, c] ?? "";
                    string actual = r < readback.Count && c < readback[r].Count ? readback[r][c] : "";
                    if (expected != actual)
                    {
                        File.Delete(staging);
                        return new Table2CsvResult(new[] { $"재파싱 대조 실패({r},{c}): 기대 '{expected}'·실제 '{actual}' — staging 폐기·대상 무변경." }, losses, empty, empty, empty, empty, empty);
                    }
                }
            string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(staging));
            if (File.Exists(mainPath)) File.Replace(staging, mainPath, null);
            else File.Move(staging, mainPath);
            if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(mainPath)) != hash)
                return new Table2CsvResult(new[] { "UNKNOWN_EFFECT: 재읽기 해시 불일치 — 부분 효과 가능·자동 재시도 금지." }, losses, empty, empty, empty, empty, empty);
            var sb = new StringBuilder();
            sb.Append("Row,Col,Kind,Detail").Append(Eol(req.LineEnding));
            foreach (var l in losses)
                sb.Append(l.Row).Append(',').Append(l.Col).Append(',').Append(l.Kind).Append(',').Append('"').Append(l.Detail.Replace("\"", "\"\"")).Append('"').Append(Eol(req.LineEnding));
            string sidecarHash = WriteAtomic(sidecarPath, enc.GetBytes(sb.ToString()));
            string receipt = $"CSV VERIFIED SHA256={hash} cells={req.Snapshot.NumRows * req.Snapshot.NumColumns} dialect={req.Delimiter}/{req.LineEnding}/{req.Encoding}/{req.QuotePolicy} safety={req.Safety} 재파싱대조일치 원본CAD불변";
            return new Table2CsvResult(Array.Empty<string>(), losses, mainPath, receipt, sidecarPath, $"SIDECAR VERIFIED SHA256={sidecarHash} losses={losses.Count}", empty);
        }
        catch (Exception e)
        {
            if (File.Exists(staging)) File.Delete(staging);
            return new Table2CsvResult(new[] { "UNKNOWN_EFFECT: " + e.Message + " — staging 폐기·자동 재시도 금지." }, losses, empty, empty, empty, empty, empty);
        }
    }

    private static string Serialize(string?[,] grid, Table2CsvRequest req)
    {
        char d = Delim(req.Delimiter);
        string eol = Eol(req.LineEnding);
        var sb = new StringBuilder();
        for (int r = 0; r < req.Snapshot.NumRows; r++)
        {
            for (int c = 0; c < req.Snapshot.NumColumns; c++)
            {
                if (c > 0) sb.Append(d);
                string v = grid[r, c] ?? "";
                bool needQuote = req.QuotePolicy == CsvQuotePolicy.Always
                    || v.IndexOf(d) >= 0 || v.Contains('"') || v.Contains('\n') || v.Contains('\r');
                if (needQuote) sb.Append('"').Append(v.Replace("\"", "\"\"")).Append('"');
                else sb.Append(v);
            }
            sb.Append(eol);
        }
        return sb.ToString();
    }

        private static List<List<string>> Parse(string text, Table2CsvRequest req)
    {
        char d = Delim(req.Delimiter);
        var rows = new List<List<string>>();
        var row = new List<string>();
        var field = new StringBuilder();
        bool inQuotes = false;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"') { field.Append('"'); i++; }
                    else inQuotes = false;
                }
                else field.Append(ch);
            }
            else if (ch == '"') inQuotes = true;
            else if (ch == d) { row.Add(field.ToString()); field.Clear(); }
            else if (ch == '\r')
            {
                if (req.LineEnding == CsvLineEnding.CrLf && i + 1 < text.Length && text[i + 1] == '\n') i++;
                row.Add(field.ToString()); field.Clear();
                rows.Add(row); row = new List<string>();
            }
            else if (ch == '\n')
            {
                row.Add(field.ToString()); field.Clear();
                rows.Add(row); row = new List<string>();
            }
            else field.Append(ch);
        }
        if (field.Length > 0 || row.Count > 0) { row.Add(field.ToString()); rows.Add(row); }
        return rows;
    }

    private static string Separate(string path)
    {
        string dir = Path.GetDirectoryName(path) ?? ".";
        string name = Path.GetFileNameWithoutExtension(path);
        string ext = Path.GetExtension(path);
        int n = 1;
        string candidate;
        do { candidate = Path.Combine(dir, $"{name}-{n}{ext}"); n++; } while (File.Exists(candidate));
        return candidate;
    }

    private static string WriteAtomic(string target, byte[] bytes)
    {
        string staging = target + ".staging-" + Guid.NewGuid().ToString("N");
        File.WriteAllBytes(staging, bytes);
        string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(staging));
        if (hash != SwmmSnapshotParser.Sha256Hex(bytes))
        {
            File.Delete(staging);
            throw new IOException("스테이징 다시 읽기 해시 불일치 — 폐기.");
        }
        if (File.Exists(target)) File.Replace(staging, target, null);
        else File.Move(staging, target);
        return SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target));
    }
}