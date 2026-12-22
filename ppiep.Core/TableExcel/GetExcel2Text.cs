using System;
using System.Collections.Generic;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace ppiep.Core;


public enum G2tDirection { Down, Right }
public enum G2tValuePolicy { Display, Raw, Cache }
public enum G2tMergePolicy { AnchorOnly, NonAnchorReject }
public enum G2tRangeEndPolicy { StopAtEnd, ContinueBeyond }
public enum G2tEmptyPolicy { Skip, PlaceEmpty }

public sealed record G2tCellSnapshot(
    int Row, int Col, string RawValue, string Kind, string Formula, bool HasCache,
    string CacheValue, string DisplayValue, bool IsMergeAnchor, string MergeSpan, bool IsEmpty);

public sealed record G2tRequest(
    string Revision,
    string WorkbookId,
    string SheetName,
    int CursorRow,
    int CursorCol,
    G2tCellSnapshot? Cell,
    G2tDirection Direction,
    G2tValuePolicy ValuePolicy,
    G2tMergePolicy MergePolicy,
    G2tRangeEndPolicy RangeEndPolicy,
    G2tEmptyPolicy EmptyPolicy,
    double InsertX,
    double InsertY,
    double FontSize,
    int UsedMaxRow,
    int UsedMaxCol,
    string LastAttemptKey);

public sealed record G2tTextPlan(string Value, double X, double Y, double FontSize, string SourceCellRef, string ValuePolicyUsed);

public sealed record G2tPlanResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    G2tTextPlan? Plan,
    IReadOnlyList<string> CellStates,
    string AttemptKey,
    string Provenance,
    string Receipt);

public sealed record G2tAdvanceResult(
    bool Attempted,
    bool Moved,
    int NextRow,
    int NextCol,
    string Status,
    string Detail,
    string Receipt);

public static class GetExcel2TextEngine
{
    private static string Sha(string s)
    {
        using var h = SHA256.Create();
        return BitConverter.ToString(h.ComputeHash(Encoding.UTF8.GetBytes(s))).Replace("-", "").ToLowerInvariant();
    }

    public static string CellRef(int row, int col)
    {
        var sb = new StringBuilder();
        int c = col;
        while (c > 0) { c--; sb.Insert(0, (char)('A' + c % 26)); c /= 26; }
        return sb.Append(row.ToString(CultureInfo.InvariantCulture)).ToString();
    }

    public static G2tPlanResult Plan(G2tRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var states = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: workbook revision 명시 필수.");
        if (string.IsNullOrWhiteSpace(req.WorkbookId) || string.IsNullOrWhiteSpace(req.SheetName)) errors.Add("WORKBOOK_REQUIRED: workbook/sheet 명시.");
        if (req.CursorRow < 1 || req.CursorCol < 1) errors.Add("CELL_UNAVAILABLE: cursor 1-based 양수 명시.");
        if (req.FontSize <= 0) errors.Add("STYLE_INVALID: 글꼴 크기 양수 명시.");
        var cell = req.Cell;
        if (cell == null) errors.Add("CELL_UNAVAILABLE: 셀 스냅샷 부재(활성 셀 고정 실패).");
        else if (cell.Row != req.CursorRow || cell.Col != req.CursorCol)
            errors.Add("CELL_UNAVAILABLE: 스냅샷 좌표와 cursor 불일치(고정 위반).");
        if (errors.Count > 0) return EmptyPlan(steps, errors, states);
        var c2 = cell!;

        if (c2.IsEmpty) states.Add("EMPTY_CELL: 빈값 기록(치환 없음).");
        if (!string.IsNullOrEmpty(c2.MergeSpan))
            states.Add($"MERGE_STATE: span '{c2.MergeSpan}' anchor={c2.IsMergeAnchor} 기록.");
        if (!string.IsNullOrEmpty(c2.Formula))
            states.Add($"FORMULA_CACHE: 수식 '{c2.Formula}' cache_present={c2.HasCache} 기록.");

        if (!string.IsNullOrEmpty(c2.MergeSpan) && !c2.IsMergeAnchor && req.MergePolicy == G2tMergePolicy.NonAnchorReject)
            errors.Add("CELL_UNAVAILABLE: 병합 비앵커 셀 — NonAnchorReject 정책 거절(앵커 값 추정 금지).");
        bool skipEmpty = c2.IsEmpty && req.EmptyPolicy == G2tEmptyPolicy.Skip;
        if (skipEmpty) states.Add("EMPTY_SKIP: 빈값 Skip 정책 — 문자 생성 없음(명시).");

        string value = req.ValuePolicy switch
        {
            G2tValuePolicy.Raw => c2.RawValue,
            G2tValuePolicy.Cache => c2.HasCache ? c2.CacheValue : "",
            _ => c2.DisplayValue,
        };
        if (req.ValuePolicy == G2tValuePolicy.Cache && !string.IsNullOrEmpty(c2.Formula) && !c2.HasCache)
            errors.Add("CACHE_UNKNOWN: 수식 캐시 부재 — Cache 정책 거절(추정 금지).");
        if (errors.Count > 0) return EmptyPlan(steps, errors, states);

        string attemptKey = Sha($"{req.WorkbookId}|{req.SheetName}|{req.Revision}|{req.CursorRow},{req.CursorCol}|{value}|{req.InsertX},{req.InsertY}");
        if (!string.IsNullOrEmpty(req.LastAttemptKey) && req.LastAttemptKey == attemptKey)
            errors.Add("DUPLICATE_RETRY: 동일 cursor/revision/값 재시도 — 중복 생성 금지(기존 생성 유지).");
        if (errors.Count > 0) return EmptyPlan(steps, errors, states, attemptKey);

        G2tTextPlan? plan = skipEmpty ? null : new G2tTextPlan(value, req.InsertX, req.InsertY, req.FontSize, CellRef(c2.Row, c2.Col), req.ValuePolicy.ToString());
        steps.Add($"cursor={CellRef(req.CursorRow, req.CursorCol)} · 방향={req.Direction} · 값정책={req.ValuePolicy} · 병합={req.MergePolicy} · 범위끝={req.RangeEndPolicy} · 빈값={req.EmptyPolicy}.");
        steps.Add(plan == null ? "문자 계획 없음(빈값 Skip)." : $"문자 계획: '{plan.Value}' @ ({plan.X.ToString("0.###", CultureInfo.InvariantCulture)},{plan.Y.ToString("0.###", CultureInfo.InvariantCulture)}) h={plan.FontSize.ToString("0.###", CultureInfo.InvariantCulture)}.");
        steps.Add("CAD 커밋 receipt 성공+동일 cursor/revision 확인 후에만 Advance 호출(별도 단계).");

        return new G2tPlanResult(steps, errors, plan, states, attemptKey,
            BuildProvenance(req, plan, states, attemptKey), BuildPlanReceipt(req, plan, states, attemptKey));
    }

        public static G2tAdvanceResult Advance(G2tRequest req, bool cadCommitProven, string cadReceiptCursorRef, string cadReceiptRevision, string createdTextId)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-217 GetExcel2Text CURSOR RECEIPT]");
        sb.AppendLine($"cad_commit_proven={cadCommitProven}");
        sb.AppendLine($"created_text_id={createdTextId}");
        sb.AppendLine("cad_success_cursor_failure_independent=TRUE");
        sb.AppendLine("workbook_read_only=TRUE (셀값/수식 수정 없음)");
        sb.AppendLine("cursor_ui_move=CURSOR_UI_DEFERRED (실 Excel UI 선택 COM 미검증·계산 receipt만)");

        if (!cadCommitProven)
            return new G2tAdvanceResult(false, false, req.CursorRow, req.CursorCol, "CAD_NOT_COMMITTED",
                "CAD 커밋 미입증 — cursor 이동 시도 금지(원 cursor 유지).", sb.ToString());
        if (cadReceiptCursorRef != CellRef(req.CursorRow, req.CursorCol) || cadReceiptRevision != req.Revision)
            return new G2tAdvanceResult(false, false, req.CursorRow, req.CursorCol, "CURSOR_MOVE_FAILED",
                "CAD receipt cursor/revision 불일치 — 이동 시도 금지(STALE 분리 보고·CAD 성공은 유지).", sb.ToString());

        int nr = req.CursorRow, nc = req.CursorCol;
        if (req.Direction == G2tDirection.Down) nr++; else nc++;
        bool beyond = nr > req.UsedMaxRow || nc > req.UsedMaxCol;
        if (beyond && req.RangeEndPolicy == G2tRangeEndPolicy.StopAtEnd)
        {
            sb.AppendLine($"range_end=STOP (used {req.UsedMaxRow}x{req.UsedMaxCol})");
            return new G2tAdvanceResult(true, false, req.CursorRow, req.CursorCol, "RANGE_END_STOP",
                $"범위끝 도달({CellRef(req.CursorRow, req.CursorCol)}) — StopAtEnd 정책 이동 없음(명시).", sb.ToString());
        }
        sb.AppendLine($"moved={CellRef(req.CursorRow, req.CursorCol)} -> {CellRef(nr, nc)} direction={req.Direction}");
        if (beyond) sb.AppendLine("range_end=CONTINUE_BEYOND (명시 정책·used 범위 밖 이동 기록)");
        return new G2tAdvanceResult(true, true, nr, nc, "MOVED",
            $"다음 셀 {CellRef(nr, nc)}({req.Direction}) — CAD 커밋+동일 cursor/revision 확인 후 이동.", sb.ToString());
    }

    private static string BuildProvenance(G2tRequest req, G2tTextPlan? plan, IReadOnlyList<string> states, string attemptKey)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-217 GetExcel2Text PROVENANCE]");
        sb.AppendLine($"workbook={req.WorkbookId} sheet={req.SheetName} revision={req.Revision}");
        sb.AppendLine($"cursor={CellRef(req.CursorRow, req.CursorCol)} direction={req.Direction}");
        sb.AppendLine($"attempt_key={attemptKey}");
        foreach (var s in states) sb.AppendLine($"state {s}");
        if (plan != null) sb.AppendLine($"text '{plan.Value}' from {plan.SourceCellRef} policy={plan.ValuePolicyUsed}");
        sb.AppendLine("cell_value_formula_edit=FORBIDDEN");
        sb.AppendLine("retry_duplicate_create=FORBIDDEN");
        return sb.ToString();
    }

    private static G2tPlanResult EmptyPlan(List<string> steps, List<string> errors, List<string> states, string attemptKey = "")
    {
        steps.Add("거절: 게이트 미충족.");
        return new G2tPlanResult(steps, errors, null, states, attemptKey, "", "result=REFUSED");
    }

    private static string BuildPlanReceipt(G2tRequest req, G2tTextPlan? plan, IReadOnlyList<string> states, string attemptKey)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[G-217 GetExcel2Text PLAN RECEIPT]");
        sb.AppendLine($"revision={req.Revision}");
        sb.AppendLine($"cursor={CellRef(req.CursorRow, req.CursorCol)}");
        sb.AppendLine($"direction={req.Direction}");
        sb.AppendLine($"value_policy={req.ValuePolicy}");
        sb.AppendLine($"merge_policy={req.MergePolicy}");
        sb.AppendLine($"range_end_policy={req.RangeEndPolicy}");
        sb.AppendLine($"empty_policy={req.EmptyPolicy}");
        sb.AppendLine($"attempt_key={attemptKey}");
        sb.AppendLine($"text_planned={(plan != null ? "TRUE" : "FALSE")}");
        foreach (var s in states) sb.AppendLine($"cell_state: {s}");
        sb.AppendLine("advance_gate=CAD_COMMIT_PROVEN_AND_SAME_CURSOR_REVISION");
        sb.AppendLine("workbook_read_only=TRUE");
        sb.AppendLine("cell_value_formula_edit=FORBIDDEN");
        sb.AppendLine("retry_duplicate_create=FORBIDDEN");
        return sb.ToString();
    }
}