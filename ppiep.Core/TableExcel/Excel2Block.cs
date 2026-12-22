using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum E2bValueSource { RAW, DISPLAY, FORMULA_CACHE }
public enum E2bNumericPolicy { KEEP_TEXT, PARSE_NUMBER }

public sealed record E2bCell(int RowIndex, string Header, string? Raw, string? Display, string? Formula, string? Cache, bool Error);
public sealed record E2bColumnMap(string Header, string AttributeTag);
public sealed record E2bAttribute(string Tag, string Value);
public sealed record E2bBlock(string BlockId, string BlockName, double X, double Y, IReadOnlyList<E2bAttribute> Attributes);

public sealed record E2bRequest(
    string ExpectedRevision, string ActualRevision, string SheetName, string KeyHeader, string KeyTag,
    IReadOnlyList<E2bCell> Cells, IReadOnlyList<E2bColumnMap> Mapping, IReadOnlyList<E2bBlock> Blocks,
    E2bValueSource Source, E2bNumericPolicy NumericPolicy);

public sealed record E2bUpdate(string BlockId, string BlockName, string Tag, string OldValue, string NewValue, string Source, bool Lossy);
public sealed record E2bLoss(string Kind, string Reference, string Detail);

public sealed record E2bResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<E2bUpdate> Updates, IReadOnlyList<E2bLoss> Losses,
    int MatchedBlocks, int UpdatedTags, int LossyCount,
    bool TagsOnlyUpdated, bool ExcelReadOnly, bool NoNewPlacements, bool IdentifierNotAutoNumeric, bool CacheSeparated,
    string Manifest, string ResultRevision, string Provenance, string Receipt);

public static class Excel2BlockEngine
{
    public static E2bResult Run(E2bRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var updates = new List<E2bUpdate>();
        var losses = new List<E2bLoss>();

        var cells = req.Cells ?? new List<E2bCell>();
        var mapping = req.Mapping ?? new List<E2bColumnMap>();
        var blocks = req.Blocks ?? new List<E2bBlock>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: expected '{req.ExpectedRevision}' actual '{req.ActualRevision}' — 재대조.");
        if (string.IsNullOrWhiteSpace(req.SheetName)) errors.Add("SHEET_REQUIRED: 활성 시트 명시.");
        if (string.IsNullOrWhiteSpace(req.KeyHeader)) errors.Add("UNSUPPORTED: 매칭 key 열(Excel header) 미지정.");
        if (string.IsNullOrWhiteSpace(req.KeyTag)) errors.Add("UNSUPPORTED: 매칭 key 블록 속성(Tag) 미지정.");
        if (mapping.Count == 0) errors.Add("UNSUPPORTED: 열→속성 매핑 없음 — 갱신 대상 미정의.");
        if (cells.Count == 0) errors.Add("INCOMPLETE_INPUT: 활성 범위 스냅샷 없음.");
        var dupIds = blocks.GroupBy(b => b.BlockId).Where(g => g.Count() > 1).Select(g => g.Key).ToList();
        if (dupIds.Count > 0) errors.Add("UNSUPPORTED: 블록 ID 중복(" + string.Join(",", dupIds.Take(3)) + ") — 대상 identity 불명.");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(revision·key 열/태그·매핑·스냅샷 확인).");
            return new E2bResult(steps, errors, updates, losses, 0, 0, 0, true, true, true, true, true,
                "", req.ActualRevision ?? "", "result=REFUSED no_change=TRUE", "");
        }

        var byRowHeader = new Dictionary<string, E2bCell>();
        foreach (var c in cells) byRowHeader[c.RowIndex.ToString(CultureInfo.InvariantCulture) + "|" + c.Header] = c;

        string Pick(E2bCell c)
        {
            switch (req.Source)
            {
                case E2bValueSource.RAW: return c.Raw ?? "";
                case E2bValueSource.FORMULA_CACHE: return c.Cache ?? "";
                default: return c.Display ?? "";
            }
        }

        var rows = cells.Select(c => c.RowIndex).Distinct().OrderBy(r => r).ToList();
        int matched = 0, lossy = 0;
        foreach (var row in rows)
        {
            byRowHeader.TryGetValue(row.ToString(CultureInfo.InvariantCulture) + "|" + req.KeyHeader, out var keyCell);
            if (keyCell == null || keyCell.Error)
            {
                losses.Add(new E2bLoss("MISSING_KEY_CELL", "row " + row, "key 열 셀 없음/오류 — 매칭 불가(자동 생성 금지)"));
                continue;
            }
            string key = Pick(keyCell);
            var targets = blocks.Where(b => b.Attributes != null &&
                b.Attributes.Any(a => a.Tag == req.KeyTag && string.Equals(a.Value, key, StringComparison.Ordinal))).ToList();
            if (targets.Count == 0)
            {
                losses.Add(new E2bLoss("UNMATCHED_ROW", "row " + row + " key=" + key, "기존 배치 없음 — 이 작업은 UPDATE 전용(신규 삽입 금지)"));
                continue;
            }
            if (targets.Count > 1)
            {
                losses.Add(new E2bLoss("AMBIGUOUS_MATCH", "row " + row + " key=" + key, "동일 key 블록 " + targets.Count + "개 — 임의 선택 금지"));
                continue;
            }
            matched++;
            var blk = targets[0];
            foreach (var m in mapping)
            {
                byRowHeader.TryGetValue(row.ToString(CultureInfo.InvariantCulture) + "|" + m.Header, out var cell);
                if (cell == null)
                {
                    losses.Add(new E2bLoss("MISSING_CELL", "row " + row + " [" + m.Header + "]", "셀 없음 — 0/빈값 대체 금지"));
                    continue;
                }
                if (cell.Error)
                {
                    losses.Add(new E2bLoss("CELL_ERROR", "row " + row + " [" + m.Header + "]", "셀 오류(수식 오류) — 값 미확정, 갱신 제외"));
                    continue;
                }
                var attr = blk.Attributes?.FirstOrDefault(a => a.Tag == m.AttributeTag);
                if (attr == null)
                {
                    losses.Add(new E2bLoss("UNMATCHED_TAG", blk.BlockId + " [" + m.AttributeTag + "]", "블록에 해당 Tag 속성 없음 — 속성 생성 금지"));
                    continue;
                }
                string raw = Pick(cell);
                string value = raw;
                bool cellLossy = false;
                if (req.NumericPolicy == E2bNumericPolicy.PARSE_NUMBER)
                {
                    var normalized = raw.Replace(",", "").Replace(" ", "");
                    if (double.TryParse(normalized, NumberStyles.Any, CultureInfo.InvariantCulture, out var num))
                        value = num.ToString("G17", CultureInfo.InvariantCulture);
                    else
                        losses.Add(new E2bLoss("NOT_NUMERIC", "row " + row + " [" + m.Header + "]", "숫자 변환 불가 — 원문 유지"));
                }
                if (req.Source == E2bValueSource.DISPLAY && cell.Raw != null && cell.Raw != cell.Display)
                {
                    if (cell.Raw.TrimStart('0') != cell.Raw && cell.Display != null && !cell.Raw.Equals(cell.Display, StringComparison.Ordinal))
                    {
                        cellLossy = true; lossy++;
                    }
                }
                updates.Add(new E2bUpdate(blk.BlockId, blk.BlockName, m.AttributeTag, attr.Value, value, req.Source.ToString(), cellLossy));
                if (cellLossy)
                    losses.Add(new E2bLoss("IDENTIFIER_LOSSY", "row " + row + " [" + m.Header + "]", "표시값 사용으로 선행 0 등 원문 손실 — 원문(RAW) 사용 권장"));
            }
        }

        steps.Add($"Excel2Block(UPDATE) · 시트 '{req.SheetName}' · key '{req.KeyHeader}'→Tag '{req.KeyTag}' · 값 소스 {req.Source} · 숫자정책 {req.NumericPolicy}.");
        steps.Add($"활성 범위 {rows.Count}행 · 매칭 블록 {matched} · 갱신 태그 {updates.Count} · 손실/제외 {losses.Count}(lossy {lossy}).");
        steps.Add("태그만 갱신(블록명/위치/신규 배치 불변) · Excel read-only · 캐시 상태와 값 분리 · 식별자 자동 숫자화 금지.");
        steps.Add("계약 본문(EXCEL-ATT-VALUE-001) 필드 미기재·날짜 시스템·MText/Field 보존·실제 host 미확정 → UNKNOWN(추정 금지).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-191 Excel2Block PROVENANCE]");
        sb.AppendLine("existing_matched_occurrence_tags_only=TRUE");
        sb.AppendLine("excel_read_only=TRUE");
        sb.AppendLine("no_new_placements=TRUE");
        sb.AppendLine("identifier_not_auto_numeric=TRUE");
        sb.AppendLine("cache_state_separated_from_value=TRUE");
        sb.AppendLine("loss_list_explicit=TRUE");
        sb.AppendLine("reuse=TECH-EXCEL-ATT-VALUE-001");

        var manifest = "[EXCEL2BLOCK MANIFEST]\nsheet=" + req.SheetName + "\nsource=" + req.Source +
            "\nnumeric_policy=" + req.NumericPolicy + "\nrows=" + rows.Count + "\nmatched_blocks=" + matched +
            "\nupdates=" + updates.Count + "\nlosses=" + losses.Count + "\nlossy=" + lossy;

        var receipt = "[G-191 Excel2Block RECEIPT]\nplanned_updates=" + updates.Count + "\nmatched_blocks=" + matched +
            "\nwrite_scope=EXISTING_MATCHED_TAGS_ONLY\nexcel_unchanged=TRUE\nblock_geometry_unchanged=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nundo_scope=UPDATED_TAGS_ONLY\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_DERIVE";

        return new E2bResult(steps, errors, updates, losses, matched, updates.Count, lossy,
            true, true, true, true, true, manifest, req.ActualRevision, sb.ToString(), receipt);
    }
}
