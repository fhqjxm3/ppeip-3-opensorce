using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum DlaMode { PLAN, DRAW }
public enum DlaSlot { UNSET, UPPER, LOWER }
public enum DlaRetention { UNSPECIFIED, KEEP_ORIGINAL, CONSUME_ORIGINAL }

public sealed record DlaText(string Ref, string Revision, string Raw, string Display);
public sealed record DlaSlotAssignment(string SlotKey, DlaSlot Slot, string TextRef);
public sealed record DlaStyle(string Layer, double TextHeight, string ArrowType);

public sealed record DlaLeaderSlot(string SlotKey, DlaSlot Slot, string TextRef, string RenderText, string RawText,
    OdrPoint Anchor, string Lineage);
public sealed record DlaDiagnostic(string SlotKey, string Kind, string Detail);

public sealed record DlaRequest(
    string ExpectedRevision, DlaText TextA, DlaText TextB, IReadOnlyList<DlaSlotAssignment> Slots,
    bool SlotsExplicit, IReadOnlyList<OdrPoint> Vertices, bool VerticesExplicit,
    bool PlaneExplicit, string PlaneText, DlaStyle Style, bool StyleExplicit,
    DlaRetention Retention, bool InvertDisplayOrder, DlaMode Mode, bool DrawApproved);

public sealed record DlaResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<DlaLeaderSlot> Slots,
    IReadOnlyList<DlaDiagnostic> Diagnostics, bool RawDisplaySeparated, bool SlotPreservedOnInvert,
    bool OriginalTextKept, bool GeometryTextSeparated, bool LegacySpellingPreserved,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class DualLabelLeaderEngine
{
    public static DlaResult Run(DlaRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var slots = new List<DlaLeaderSlot>();
        var diags = new List<DlaDiagnostic>();
        var verts = req.Vertices ?? new List<OdrPoint>();
        var assigns = req.Slots ?? new List<DlaSlotAssignment>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision))
            errors.Add("STALE_REVISION: 기대 revision 미지정 — 원본 TEXT revision 대조 불가.");
        if (req.TextA == null || req.TextB == null)
            errors.Add("UNSUPPORTED: TEXT 2개 입력 필요.");
        else
        {
            if (req.TextA.Revision != req.ExpectedRevision || req.TextB.Revision != req.ExpectedRevision)
                errors.Add($"STALE_REVISION: TEXT revision 불일치(A '{req.TextA.Revision}', B '{req.TextB.Revision}' ≠ '{req.ExpectedRevision}') — 재대조.");
            if (!string.IsNullOrWhiteSpace(req.TextA.Ref) && req.TextA.Ref == req.TextB.Ref)
                errors.Add("DUPLICATE_REF_UNRESOLVED: 두 TEXT가 동일 참조 — 중복 원본 참조 처리 미확정으로 진행 불가.");
        }
        if (verts.Count < 2) errors.Add($"ZERO_LEADER: 꼭짓점 {verts.Count}개 — 리더 형상 최소 2점 필요.");
        if (!req.PlaneExplicit || string.IsNullOrWhiteSpace(req.PlaneText))
            errors.Add("FRAME_UNKNOWN: 좌표 프레임(평면/고도) 미명시 — 스냅/투영 추정 금지.");
        if (!req.SlotsExplicit || assigns.Count != 2)
            errors.Add("SLOT_UNRESOLVED: upper/lower slot 지정 미명시 또는 2개 아님 — slot 추정 금지.");
        else
        {
            var distinct = assigns.Select(a => a.Slot).Distinct().ToList();
            if (distinct.Count != 2 || distinct.Contains(DlaSlot.UNSET))
                errors.Add("SLOT_UNRESOLVED: upper/lower가 명시적으로 1:1 배정되지 않음.");
            var refsUsed = assigns.Select(a => a.TextRef).Distinct().ToList();
            if (refsUsed.Count != 2)
                errors.Add("DUPLICATE_REF_UNRESOLVED: 동일 TEXT 참조가 두 slot에 배정 — 처리 미확정.");
        }
        if (!req.StyleExplicit || req.Style == null || req.Style.TextHeight <= 0 || string.IsNullOrWhiteSpace(req.Style.Layer))
            errors.Add("UNSUPPORTED: 스타일(레이어/문자높이) 미지정.");
        if (req.Retention == DlaRetention.CONSUME_ORIGINAL)
            errors.Add("RETENTION_UNSUPPORTED: 원본 소비 여부 미확정 — 원본 TEXT 보존(KEEP_ORIGINAL)만 허용.");
        if (req.Retention == DlaRetention.UNSPECIFIED)
            errors.Add("RETENTION_UNSPECIFIED: 보존 모드 미명시 — 신규 기본값 채택 금지.");
        if (req.Mode == DlaMode.DRAW && !req.DrawApproved)
            errors.Add("DRAW_CONSENT_REQUIRED: DRAW는 명시 동의 없이 실행 불가.");

        if (req.VerticesExplicit && (req.Vertices == null || req.Vertices.Count == 0))
            errors.Add("VERTICES_EXPLICIT_CONFLICT: VerticesExplicit=true 인데 정점 목록이 비었다.");
        if (errors.Count > 0) return Refused(steps, errors, diags);

        steps.Add($"관로라벨수정({req.Mode}) · TEXT A('{req.TextA!.Ref}') B('{req.TextB!.Ref}') · 꼭짓점 {verts.Count} · 프레임 {req.PlaneText} · 스타일 {req.Style!.Layer}/{req.Style.TextHeight:G4} · 보존 {req.Retention}.");

        var ordered = req.InvertDisplayOrder
            ? assigns.OrderByDescending(a => a.Slot == DlaSlot.LOWER).ToList()
            : assigns.OrderByDescending(a => a.Slot == DlaSlot.UPPER).ToList();

        foreach (var a in ordered)
        {
            var t = a.TextRef == req.TextA.Ref ? req.TextA : req.TextB;
            string render = string.IsNullOrWhiteSpace(t.Display) ? t.Raw : t.Display;
            if (string.IsNullOrWhiteSpace(t.Display))
                diags.Add(new DlaDiagnostic(a.SlotKey, "DISPLAY_MISSING", "표시 문자열 비어 있음 — raw를 표시에 사용(raw/display 분리 유지)"));
            var anchor = verts[0];
            slots.Add(new DlaLeaderSlot(a.SlotKey, a.Slot, a.TextRef, render, t.Raw, anchor,
                "TEXT:" + t.Ref + "@" + req.ExpectedRevision + "->SLOT(" + a.Slot + "/" + a.SlotKey + ")"));
        }

        steps.Add($"멀티리더 slot {slots.Count}건 · raw/display 분리(표시 '{slots[0].RenderText}' / raw '{slots[0].RawText}') · **반전 시 slot 유지**(표시 순서만 변경) · 원본 TEXT 보존.");
        steps.Add("생성 형상(리더 선/화살촉)과 텍스트(속성 binding)를 분리 생성 — 형상만/텍스트만 제거 가능(receipt 기반).");

        string commitState = req.Mode == DlaMode.DRAW ? "PLANNED_DRAW(new leader/binding only)" : "NOT_APPLIED(plan only)";

        var prov = new StringBuilder();
        prov.AppendLine("[G-297 관로라벨수정 PROVENANCE]");
        prov.AppendLine("raw_display_separated=TRUE");
        prov.AppendLine("upper_lower_slot_explicit=TRUE");
        prov.AppendLine("slot_preserved_on_invert=TRUE");
        prov.AppendLine("duplicate_ref_requires_explicit_resolution=TRUE");
        prov.AppendLine("original_text_kept_by_default=TRUE");
        prov.AppendLine("geometry_and_text_separated=TRUE");
        prov.AppendLine("legacy_command_spelling=UISLABLE(보존)");
        prov.AppendLine("unknowns=ORIGINAL_CONSUMPTION|HOST_REPRESENTATION|FONT");
        prov.AppendLine("candidate_contract=34-CAND-02B-LABEL(미확정)");

        var manifest = "[DUALLABEL MANIFEST]\nmode=" + req.Mode + "\nslots=" + slots.Count +
            "\nvertices=" + verts.Count + "\nplane=" + req.PlaneText +
            "\nstyle=" + req.Style.Layer + "/" + req.Style.TextHeight.ToString("G4", CultureInfo.InvariantCulture) +
            "\narrow=" + req.Style.ArrowType + "\nretention=" + req.Retention +
            "\ninvert_display_order=" + req.InvertDisplayOrder + "\ndiagnostics=" + diags.Count +
            "\nsource_a=" + req.TextA.Ref + "\nsource_b=" + req.TextB.Ref;

        var receipt = "[G-297 관로라벨수정 RECEIPT]\nplanned_leaders=" + slots.Count +
            "\nwrite_scope=NEW_LEADER_AND_BINDING_ONLY" +
            "\noriginal_text_deleted=0\noriginal_text_kept=2" +
            "\nphysical_connection_asserted=FALSE\nbim_asserted=FALSE" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=REMOVE_NEW_LEADERS_BY_RECEIPT(원본 TEXT 유지)";

        return new DlaResult(steps, errors, slots, diags, true, true, true, true, true,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static DlaResult Refused(List<string> steps, List<string> errors, List<DlaDiagnostic> diags) =>
        new(steps, errors, new List<DlaLeaderSlot>(), diags, true, true, true, true, true,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}