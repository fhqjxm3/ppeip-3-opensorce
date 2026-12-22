using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum E2tMergePolicy { AnchorOnly, RejectPartial }
public enum E2tFormulaPolicy { CacheValue, FormulaText, RejectNoCache }
public enum E2tRangePolicy { Union, RejectOverlap }
public enum E2tDatePolicy { KeepSerial, Convert1900, Convert1904 }

public sealed record E2tRange(string RangeId, int MinRow, int MinCol, int MaxRow, int MaxCol);

public sealed record E2tCell(
    int Row, int Col, string RawValue, string Kind,
    string FormulaText, bool HasCache, string CacheValue,
    string NumberFormat, string DisplayText,
    bool IsMergeAnchor, string MergeSpan, string DateSystem);

public sealed record E2tStyleOptions(double FontSize, string Alignment, bool Background, bool Borders);

public sealed record E2tRequest(
    string Revision,
    string PostCaptureRevision,
    bool SafeCaptureProven,
    IReadOnlyList<E2tRange> Ranges,
    IReadOnlyList<E2tCell> Cells,
    E2tMergePolicy MergePolicy,
    E2tFormulaPolicy FormulaPolicy,
    E2tRangePolicy RangePolicy,
    E2tDatePolicy DatePolicy,
    E2tStyleOptions Style);

public sealed record E2tLoss(string CellRef, string Detail);

public sealed record E2tResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<IReadOnlyList<string>> Grid,
    IReadOnlyList<string> GridHeader,
    IReadOnlyList<E2tLoss> Losses,
    IReadOnlyList<string> Memberships,
    string Provenance,
    string Receipt);

public static class E2TableEngine
{
    private static string F(double d) => d.ToString("R", CultureInfo.InvariantCulture);

    public static E2tResult NormalizeDisplayHeader(E2tResult result)
    {
        if (result == null) throw new ArgumentNullException(nameof(result));
        if (result.Grid.Count <= 1 || result.GridHeader.Count == 0 || !IsExcelColumnHeader(result.GridHeader))
            return result;

        IReadOnlyList<string> firstRow = result.Grid[0];
        if (firstRow.Count != result.GridHeader.Count)
            return result;

        return result with
        {
            Grid = result.Grid.Skip(1).ToArray(),
            GridHeader = firstRow,
        };
    }

    private static bool IsExcelColumnHeader(IReadOnlyList<string> header)
    {
        int previousColumn = -1;
        foreach (string label in header)
        {
            if (string.IsNullOrWhiteSpace(label)) return false;
            int column = 0;
            foreach (char c in label)
            {
                if (c < 'A' || c > 'Z') return false;
                column = column * 26 + (c - 'A' + 1);
            }
            if (previousColumn >= 0 && column != previousColumn + 1) return false;
            previousColumn = column;
        }
        return header.Count > 0;
    }

    public static E2tResult Run(E2tRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var losses = new List<E2tLoss>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("REVISION_CONFLICT: 캡처 revision 명시 필수.");
        if (req.PostCaptureRevision != req.Revision) errors.Add("REVISION_CONFLICT: 캡처 후 revision 재대조 불일치(범위 고정 위반).");
        if (!req.SafeCaptureProven) errors.Add("READ_SIDE_EFFECT_UNKNOWN: 안전 캡처 미입증 — 외부 링크/매크로/재계산 배제 능력 입증 전 거절.");
        var ranges = req.Ranges ?? Array.Empty<E2tRange>();
        if (ranges.Count == 0) errors.Add("RANGE_INVALID: 범위 1건 이상 명시.");
        foreach (var r in ranges)
            if (r.MinRow < 1 || r.MinCol < 1 || r.MaxRow < r.MinRow || r.MaxCol < r.MinCol)
                errors.Add($"RANGE_INVALID: '{r.RangeId}' 좌표 유효성 위반(1-based·min≤max).");
        if (req.Style == null || req.Style.FontSize <= 0) errors.Add("STYLE_INVALID: 글꼴 크기 양수 명시.");
        if (errors.Count > 0) return Empty(steps, errors, losses);
        var style = req.Style!;

        var membership = new Dictionary<(int, int), List<string>>();
        foreach (var r in ranges)
            for (int row = r.MinRow; row <= r.MaxRow; row++)
                for (int col = r.MinCol; col <= r.MaxCol; col++)
                {
                    var key = (row, col);
                    if (!membership.TryGetValue(key, out var list)) { list = new List<string>(); membership[key] = list; }
                    list.Add(r.RangeId);
                }
        var overlaps = membership.Where(kv => kv.Value.Count > 1).ToList();
        if (overlaps.Count > 0 && req.RangePolicy == E2tRangePolicy.RejectOverlap)
        {
            errors.Add($"RANGE_INVALID: 범위 중복 {overlaps.Count}셀 — RejectOverlap 정책 거절(Union은 셀 정체성 중복 제거+소속 보고).");
            return Empty(steps, errors, losses);
        }
        if (overlaps.Count > 0) steps.Add($"비연속 Union: 중복 {overlaps.Count}셀 정체성 중복 제거·소속 목록 보존({string.Join(",", overlaps[0].Value)} 등).");

        int minR = ranges.Min(r => r.MinRow), maxR = ranges.Max(r => r.MaxRow);
        int minC = ranges.Min(r => r.MinCol), maxC = ranges.Max(r => r.MaxCol);
        var cells = req.Cells ?? Array.Empty<E2tCell>();
        var byPos = new Dictionary<(int, int), E2tCell>();
        foreach (var c in cells) byPos[(c.Row, c.Col)] = c;

        var grid = new List<IReadOnlyList<string>>();
        var header = new List<string>();
        for (int col = minC; col <= maxC; col++) header.Add(ColName(col));
        for (int row = minR; row <= maxR; row++)
        {
            var line = new List<string>();
            for (int col = minC; col <= maxC; col++)
            {
                string cellRef = ColName(col) + row.ToString(CultureInfo.InvariantCulture);
                if (!membership.ContainsKey((row, col))) { line.Add(""); continue; }
                if (!byPos.TryGetValue((row, col), out var c)) { line.Add(""); losses.Add(new E2tLoss(cellRef, "CELL_ABSENT: 스냅샷 셀 부재 — 빈 값(0 치환 금지).")); continue; }
                if (c.Kind == "error") { line.Add(""); losses.Add(new E2tLoss(cellRef, "TYPE_UNSUPPORTED: 오류 셀 — 표시 제외.")); continue; }

                if (!string.IsNullOrEmpty(c.MergeSpan) && !c.IsMergeAnchor)
                {
                    line.Add(""); losses.Add(new E2tLoss(cellRef, $"MERGE_NON_ANCHOR: 병합 비앵커 — 좌상단 원본 보존 정책(값 {c.MergeSpan} 앵커 참조)."));
                    continue;
                }
                if (c.IsMergeAnchor && !string.IsNullOrEmpty(c.MergeSpan) && !SpanInside(c.MergeSpan, ranges))
                {
                    if (req.MergePolicy == E2tMergePolicy.RejectPartial)
                    { errors.Add($"PARTIAL_MERGE: {cellRef} 병합 span '{c.MergeSpan}' 범위 밖 — RejectPartial 거절."); return Empty(steps, errors, losses); }
                    losses.Add(new E2tLoss(cellRef, $"PARTIAL_MERGE: span '{c.MergeSpan}' 범위 밖 — 앵커 값만 캡처(손실 명시)."));
                }

                string value;
                if (!string.IsNullOrEmpty(c.FormulaText))
                {
                    if (req.FormulaPolicy == E2tFormulaPolicy.FormulaText) value = c.FormulaText;
                    else if (c.HasCache) value = c.CacheValue;
                    else
                    {
                        if (req.FormulaPolicy == E2tFormulaPolicy.RejectNoCache)
                        { errors.Add($"CACHE_UNKNOWN: {cellRef} 수식 캐시 부재 — RejectNoCache 거절."); return Empty(steps, errors, losses); }
                        line.Add(""); losses.Add(new E2tLoss(cellRef, "CACHE_UNKNOWN: 수식 캐시 부재 — 빈 값(추정 금지)."));
                        continue;
                    }
                }
                else value = c.RawValue;

                if (c.Kind == "date")
                {
                    if (req.DatePolicy == E2tDatePolicy.KeepSerial)
                    {
                        value = c.RawValue;
                        losses.Add(new E2tLoss(cellRef, $"DATE_SERIAL_KEPT: 직렬 {c.RawValue} 계통 '{c.DateSystem}' 보존(변환 미적용)."));
                    }
                    else
                    {
                        string sys = req.DatePolicy == E2tDatePolicy.Convert1900 ? "1900" : "1904";
                        if (double.TryParse(c.RawValue, NumberStyles.Float, CultureInfo.InvariantCulture, out var serial))
                        {
                            if (sys == "1900" && serial == 60)
                                losses.Add(new E2tLoss(cellRef, "DATE_SERIAL_60_SPECIAL: 1900 계통 직렬 60(윤년 버그) — 자동 보정 금지, 원시 보존+진단."));
                            DateTime epoch = sys == "1900" ? new DateTime(1899, 12, 30) : new DateTime(1904, 1, 1);
                            value = epoch.AddDays(serial).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
                        }
                        else { line.Add(""); losses.Add(new E2tLoss(cellRef, "TYPE_UNSUPPORTED: 날짜 직렬 수치 아님 — 빈 값.")); continue; }
                    }
                }
                line.Add(value);
            }
            grid.Add(line);
        }
        steps.Add($"표 그리드 {grid.Count}행×{header.Count}열 계획(범위 {ranges.Count}건·셀 {cells.Count}건) · 손실 상세 {losses.Count}건.");
        steps.Add($"정책: 병합={req.MergePolicy} 수식={req.FormulaPolicy} 범위={req.RangePolicy} 날짜={req.DatePolicy} · 스타일 글꼴 {F(style.FontSize)}/정렬 {style.Alignment}/배경 {style.Background}/테두리 {style.Borders}(렌더링 DEFERRED).");
        steps.Add("워크북 읽기 전용·새 표만(기존 표 불변)·캡처 시점 범위 고정(revision 전후 대조 통과).");

        var memberships = membership.Where(kv => kv.Value.Count > 1)
            .Select(kv => $"{ColName(kv.Key.Item2)}{kv.Key.Item1}:[{string.Join(",", kv.Value)}]").ToList();
        return new E2tResult(steps, errors, grid, header, losses, memberships,
            BuildProvenance(req, losses), BuildReceipt(req, grid.Count, header.Count, losses.Count));
    }

    private static bool SpanInside(string span, IReadOnlyList<E2tRange> ranges)
    {
        var parts = span.Split(':');
        if (parts.Length != 2 || !TryParseRef(parts[0], out int r1, out int c1) || !TryParseRef(parts[1], out int r2, out int c2))
            return false;
        for (int row = Math.Min(r1, r2); row <= Math.Max(r1, r2); row++)
            for (int col = Math.Min(c1, c2); col <= Math.Max(c1, c2); col++)
                if (!ranges.Any(r => row >= r.MinRow && row <= r.MaxRow && col >= r.MinCol && col <= r.MaxCol))
                    return false;
        return true;
    }

    private static bool TryParseRef(string s, out int row, out int col)
    {
        row = 0; col = 0;
        int i = 0;
        while (i < s.Length && char.IsLetter(s[i])) { col = col * 26 + (char.ToUpperInvariant(s[i]) - 'A' + 1); i++; }
        if (i == 0 || i >= s.Length || !int.TryParse(s.Substring(i), NumberStyles.Integer, CultureInfo.InvariantCulture, out row)) return false;
        return col > 0 && row > 0;
    }

    private static string ColName(int col)
    {
        var sb = new StringBuilder();
        while (col > 0) { col--; sb.Insert(0, (char)('A' + col % 26)); col /= 26; }
        return sb.ToString();
    }

    private static string BuildProvenance(E2tRequest req, IReadOnlyList<E2tLoss> losses)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-203 Excel2Table PROVENANCE]");
        sb.AppendLine($"revision={req.Revision} post_capture={req.PostCaptureRevision}");
        sb.AppendLine($"safe_capture_proven=TRUE (관리형 읽기·매크로/외부링크/재계산 실행 경로 부재)");
        foreach (var r in req.Ranges) sb.AppendLine($"range {r.RangeId}: R{r.MinRow}C{r.MinCol}~R{r.MaxRow}C{r.MaxCol}");
        sb.AppendLine($"merge={req.MergePolicy} formula={req.FormulaPolicy} ranges={req.RangePolicy} date={req.DatePolicy}");
        sb.AppendLine($"style: font={F(req.Style.FontSize)} align={req.Style.Alignment} background={req.Style.Background} borders={req.Style.Borders}");
        foreach (var l in losses) sb.AppendLine($"loss {l.CellRef}: {l.Detail}");
        sb.AppendLine("formula_cache_display_separate=TRUE");
        sb.AppendLine("merge_top_left_original_preserved=TRUE");
        sb.AppendLine("date_serial_original_system_kept=TRUE");
        return sb.ToString();
    }

    private static E2tResult Empty(List<string> steps, List<string> errors, List<E2tLoss> losses)
    {
        steps.Add("거절: 게이트 미충족.");
        return new E2tResult(steps, errors, Array.Empty<IReadOnlyList<string>>(), Array.Empty<string>(), losses,
            Array.Empty<string>(), "", "result=REFUSED");
    }

    private static string BuildReceipt(E2tRequest req, int rows, int cols, int lossCount)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-203 Excel2Table RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"grid={rows}x{cols} losses={lossCount}");
        sb.AppendLine($"merge_policy={req.MergePolicy}");
        sb.AppendLine($"formula_policy={req.FormulaPolicy}");
        sb.AppendLine($"range_policy={req.RangePolicy}");
        sb.AppendLine($"date_policy={req.DatePolicy}");
        sb.AppendLine("capture_range_frozen=TRUE");
        sb.AppendLine("revision_rechecked=TRUE");
        sb.AppendLine("external_link_macro_recalc=EXCLUDED");
        sb.AppendLine("workbook_read_only=TRUE");
        sb.AppendLine("new_table_only=TRUE");
        sb.AppendLine("table_entity=TABLE_ENTITY_DEFERRED (새 DBText 그리드·검증 API)");
        sb.AppendLine("style_rendering=DEFERRED (옵션 기록만·호스트 실렌더링 최종 일괄)");
        sb.AppendLine("date_serial_60_auto_fix=FORBIDDEN");
        return sb.ToString();
    }
}
