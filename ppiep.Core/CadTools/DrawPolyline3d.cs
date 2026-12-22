using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum D3dZSource { UNSPECIFIED, EXPLICIT_PER_POINT, CONSTANT_ELEVATION }
public enum D3dSegmentMode { LINE, ARC }
public enum D3dArcAlternative { NONE, SEPARATE_OBJECT, SPLIT_CHAIN_WITH_TOLERANCE }
public enum D3dCommandKind { ADD, UNDO, FINISH, CANCEL }

public sealed record D3dCommand(D3dCommandKind Kind, OdrPoint Point, D3dSegmentMode Mode);
public sealed record D3dVertex(OdrPoint Point, D3dSegmentMode Mode);
public sealed record D3dNote(string Kind, string Detail);

public sealed record D3dRequest(
    string ExpectedRevision, string ActualRevision, D3dZSource ZSource, double ConstantElevation,
    D3dArcAlternative ArcAlternative, double ArcSplitTolerance,
    IReadOnlyList<D3dCommand> Commands, string FinishPolicy);

public sealed record D3dResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<D3dVertex> Draft,
    IReadOnlyList<D3dVertex> Committed, int ObjectsCreated, IReadOnlyList<D3dNote> Notes,
    bool ArcSplitCandidate, bool HorizontalOnly, string Lineage,
    string Manifest, string Provenance, string Receipt);

public static class DrawPolyline3dEngine
{
    public static D3dResult Run(D3dRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var notes = new List<D3dNote>();
        var draft = new List<D3dVertex>();
        var committed = new List<D3dVertex>();
        int objects = 0;
        bool splitCandidate = false, horizontalOnly = false;

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (req.ZSource == D3dZSource.UNSPECIFIED)
            errors.Add("Z_SOURCE_UNSPECIFIED: Z 공급원 미지정 — 명시(점별/상수 고도) 필요(추정 금지).");
        if ((req.Commands?.Count ?? 0) == 0) errors.Add("UNSUPPORTED: 입력 명령 없음.");

        if (errors.Count > 0) return Refused(steps, errors, notes);

        foreach (var c in req.Commands!)
        {
            switch (c.Kind)
            {
                case D3dCommandKind.ADD:
                {
                    var p = c.Point;
                    if (req.ZSource == D3dZSource.CONSTANT_ELEVATION)
                        p = new OdrPoint(p.X, p.Y, req.ConstantElevation);
                    if (p.Z == 0 && req.ZSource == D3dZSource.EXPLICIT_PER_POINT && draft.Count > 0 && draft.All(v => v.Point.Z == 0))
                        horizontalOnly = true;
                    if (c.Mode == D3dSegmentMode.ARC)
                    {
                        if (req.ArcAlternative == D3dArcAlternative.NONE)
                        {
                            errors.Add("UNSUPPORTED: ARC 세그먼트에 대안 미지정 — 3D 호 의미 미확정이므로 직선 치환 금지(별도 객체 또는 오차 분할 필요).");
                            continue;
                        }
                        if (req.ArcAlternative == D3dArcAlternative.SPLIT_CHAIN_WITH_TOLERANCE && req.ArcSplitTolerance <= 0)
                        {
                            errors.Add("UNSUPPORTED: SPLIT_CHAIN 대안인데 오차 미지정 — 분할 체인 후보 생성 불가.");
                            continue;
                        }
                        if (req.ArcAlternative == D3dArcAlternative.SEPARATE_OBJECT)
                            notes.Add(new D3dNote("ARC_SEPARATE_OBJECT_CANDIDATE", "호는 별도 객체 대안으로 분리 기록(3D 폴리선에는 직선 체인만)"));
                        if (req.ArcAlternative == D3dArcAlternative.SPLIT_CHAIN_WITH_TOLERANCE)
                        {
                            splitCandidate = true;
                            notes.Add(new D3dNote("ARC_SPLIT_CHAIN_CANDIDATE", $"호를 오차 {req.ArcSplitTolerance:G4} 분할 체인 후보로 기록(자동 생성 아님)"));
                        }
                    }
                    draft.Add(new D3dVertex(p, c.Mode));
                    break;
                }
                case D3dCommandKind.UNDO:
                {
                    if (draft.Count == 0) { notes.Add(new D3dNote("UNDO_NOOP", "드래프트 비어 있음 — Undo 무효")); break; }
                    draft.RemoveAt(draft.Count - 1);
                    notes.Add(new D3dNote("UNDO_LAST_SEGMENT", $"마지막 세그먼트(정점) 제거 → {draft.Count}개"));
                    break;
                }
                case D3dCommandKind.FINISH:
                {
                    if (draft.Count < 2)
                    {
                        errors.Add($"UNSUPPORTED: FINISH 조건 미충족(정점 {draft.Count}) — 미완성 객체 생성 금지.");
                        break;
                    }
                    committed = new List<D3dVertex>(draft);
                    objects = 1;
                    notes.Add(new D3dNote("COMMITTED", $"FINISH({req.FinishPolicy}) — 3D 체인 정점 {committed.Count}"));
                    draft.Clear();
                    break;
                }
                case D3dCommandKind.CANCEL:
                {
                    notes.Add(new D3dNote("CANCELLED", $"CANCEL — 드래프트 {draft.Count}개 폐기 · 객체 0"));
                    draft.Clear();
                    break;
                }
            }
        }

        if (errors.Count > 0)
        {
            steps.Add("일부 거절: 호 대안/조건 문제 — 미완성 객체 생성 없이 중단.");
            return new D3dResult(steps, errors, draft, committed, objects, notes, splitCandidate, horizontalOnly,
                "", "", "result=REFUSED_OR_PARTIAL no_partial_object=TRUE", "");
        }

        steps.Add($"3D 폴리선 그리기: Z 공급원 {req.ZSource} · 명령 {req.Commands.Count}건 · 확정 {committed.Count}정점(객체 {objects}).");
        steps.Add($"호 대안 {req.ArcAlternative}(오차 {req.ArcSplitTolerance:G4}) · 분할 후보={splitCandidate} · 직선 연쇄만 기본 후보(호 직선 치환 금지).");
        steps.Add("Undo=마지막 세그먼트 · Cancel=미확정 폐기 · FINISH 전 객체 0 · 3D WCS 좌표 그대로 사용.");

        string lineage = committed.Count > 0
            ? "DRAW3D:FINISH@" + req.ExpectedRevision + ":v" + committed.Count + (splitCandidate ? ":arcsplit" : "")
            : "DRAW3D:DRAFT_ONLY@" + req.ExpectedRevision;

        var prov = new StringBuilder();
        prov.AppendLine("[G-156 3DPolyLine Drawing PROVENANCE]");
        prov.AppendLine("z_source_explicit=TRUE");
        prov.AppendLine("arc_alternative_required_no_silent_straightening=TRUE");
        prov.AppendLine("undo_last_segment_cancel_discards=TRUE");
        prov.AppendLine("no_object_before_finish=TRUE");
        prov.AppendLine("direct_contract_blank_kept=TRUE");
        prov.AppendLine("reuse=TECH-GEO-002|TECH-HOST-001");

        var manifest = "[DRAW3D MANIFEST]\nz_source=" + req.ZSource +
            "\nconstant_elev=" + req.ConstantElevation.ToString("F3", CultureInfo.InvariantCulture) +
            "\narc_alternative=" + req.ArcAlternative +
            "\narc_tol=" + req.ArcSplitTolerance.ToString("G4", CultureInfo.InvariantCulture) +
            "\ncommands=" + req.Commands.Count + "\ndraft=" + draft.Count + "\ncommitted=" + committed.Count +
            "\nobjects=" + objects + "\narc_split_candidate=" + splitCandidate +
            "\nhorizontal_only=" + horizontalOnly + "\nnotes=" + notes.Count + "\nlineage=" + lineage;

        var receipt = "[G-156 3DPolyLine Drawing RECEIPT]\nobjects_created=" + objects +
            "\nwrite_scope=NEW_3D_CHAIN_OR_EXPLICIT_ARC_ALTERNATIVE\ndiscard_preview_only=TRUE" +
            "\npartial_object_created=FALSE\narc_represented_as=LINE_CHAIN_ONLY(호는 대안 별도 기록)" +
            "\ncommit_state=" + (committed.Count > 0 ? "PLANNED_COMMIT" : "DRAFT_ONLY") +
            "\nhost_effect=UNKNOWN\nauto_retry=FALSE\nrecovery=REMOVE_CREATED_BY_RECEIPT_ONLY" +
            "\ncommit_gate=FINISH_THEN_COMMIT";

        return new D3dResult(steps, errors, draft, committed, objects, notes, splitCandidate, horizontalOnly,
            lineage, manifest, prov.ToString(), receipt);
    }

    private static D3dResult Refused(List<string> steps, List<string> errors, List<D3dNote> notes) =>
        new(steps, errors, new List<D3dVertex>(), new List<D3dVertex>(), 0, notes, false, false,
            "", "", "result=REFUSED no_change=TRUE", "");
}