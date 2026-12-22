using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum D2dCommandKind { ADD, UNDO, CLOSE, FINISH, CANCEL }
public enum D2dSegmentMode { LINE, ARC }

public sealed record D2dCommand(D2dCommandKind Kind, OdrPoint Point, D2dSegmentMode Mode, double Bulge);

public sealed record D2dVertex(OdrPoint Point, D2dSegmentMode Mode, double Bulge, bool Projected);

public sealed record D2dRequest(
    string ExpectedRevision, string ActualRevision,
    OdrPoint PlaneNormal, double PlaneElevation, double PlaneTolerance,
    IReadOnlyList<D2dCommand> Commands, double Width, bool ProjectOffPlanePoints);

public sealed record D2dNote(string Kind, string Detail);

public sealed record D2dResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    IReadOnlyList<D2dVertex> Draft, IReadOnlyList<D2dVertex> Committed,
    bool Closed, bool CommittedFlag, int ObjectsCreated, int ExcludedPoints,
    IReadOnlyList<D2dNote> Notes, string Lineage,
    string Manifest, string Provenance, string Receipt);

public static class DraftPolylineEngine
{
    public static D2dResult Run(D2dRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var notes = new List<D2dNote>();
        var draft = new List<D2dVertex>();
        var committed = new List<D2dVertex>();
        bool closed = false, committedFlag = false;
        int objects = 0, excluded = 0;

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (Norm(req.PlaneNormal) <= 1e-12)
            errors.Add("UNSUPPORTED: 평면 법선 미지정 — 평면/높이 확정 없이 그리기 불가.");
        if ((req.Commands?.Count ?? 0) == 0) errors.Add("UNSUPPORTED: 입력 명령 없음.");

        if (errors.Count > 0) return Refused(steps, errors, notes, draft, committed);

        var n = Normalize(req.PlaneNormal);
        foreach (var c in req.Commands!)
        {
            switch (c.Kind)
            {
                case D2dCommandKind.ADD:
                {
                    double dev = Math.Abs(Dot(Sub(c.Point, new OdrPoint(0, 0, req.PlaneElevation)), n));
                    var p = c.Point;
                    bool projected = false;
                    if (dev > req.PlaneTolerance)
                    {
                        if (!req.ProjectOffPlanePoints)
                        {
                            excluded++;
                            errors.Add($"UNSUPPORTED: 점 ({p.X:F3},{p.Y:F3},{p.Z:F3})가 평면에서 {dev:G4} 벗어남 > 공차 {req.PlaneTolerance:G3} — 명시 투영 또는 제외 필요.");
                            continue;
                        }
                        double signed = Dot(Sub(p, new OdrPoint(0, 0, req.PlaneElevation)), n);
                        p = Sub(p, Scale(n, signed));
                        projected = true;
                        notes.Add(new D2dNote("POINT_PROJECTED", $"평면 이탈 {dev:G4} → 법선 투영({p.X:F3},{p.Y:F3},{p.Z:F3})"));
                    }
                    draft.Add(new D2dVertex(p, c.Mode, c.Bulge, projected));
                    break;
                }
                case D2dCommandKind.UNDO:
                {
                    if (draft.Count == 0) { notes.Add(new D2dNote("UNDO_NOOP", "드래프트가 비어 있어 Undo 무효(독립 op)")); break; }
                    draft.RemoveAt(draft.Count - 1);
                    notes.Add(new D2dNote("UNDO_APPLIED", $"마지막 정점 제거 → {draft.Count}개"));
                    break;
                }
                case D2dCommandKind.CLOSE:
                {
                    if (draft.Count < 3)
                    {
                        errors.Add($"UNSUPPORTED: CLOSE는 정점 3개 이상 필요(현재 {draft.Count}) — 미완성 폐합 금지.");
                        break;
                    }
                    if (Dup(draft[0].Point, draft[draft.Count - 1].Point, req.PlaneTolerance))
                        notes.Add(new D2dNote("DUPLICATE_ENDPOINT", "끝점이 시작점과 중복 — 폐합 flag와 혼동하지 않고 별도 표기"));
                    closed = true;
                    notes.Add(new D2dNote("CLOSED", "폐합 flag 명시 설정(CLOSE op)"));
                    break;
                }
                case D2dCommandKind.FINISH:
                {
                    if (draft.Count < 2 || (closed && draft.Count < 3))
                    {
                        errors.Add($"UNSUPPORTED: FINISH 조건 미충족(정점 {draft.Count}, closed={closed}) — 미완성 객체 생성 금지.");
                        break;
                    }
                    committed = new List<D2dVertex>(draft);
                    committedFlag = true;
                    objects = 1;
                    notes.Add(new D2dNote("COMMITTED", $"FINISH — 정점 {committed.Count} · closed={closed} · 폭 {req.Width:G4}"));
                    draft.Clear();
                    break;
                }
                case D2dCommandKind.CANCEL:
                {
                    notes.Add(new D2dNote("CANCELLED", $"CANCEL — 드래프트 {draft.Count}개 폐기 · 도면 객체 0(취소 receipt)"));
                    draft.Clear();
                    closed = false;
                    break;
                }
            }
        }

        if (errors.Count > 0)
        {
            steps.Add("일부 거절: 유효 명령은 처리했으나 오류 존재 — 커밋된 객체만 유지(미완성 객체 금지).");
            return new D2dResult(steps, errors, draft, committed, closed, committedFlag, objects, excluded,
                notes, "", "", "result=PARTIAL_OR_REFUSED no_partial_object=TRUE", "");
        }

        var sb = new StringBuilder();
        sb.AppendLine($"[G-155 2DPolyLine Drawing] commands={req.Commands.Count} · draft={draft.Count} · committed={committed.Count} · closed={closed} · objects={objects} · excluded={excluded}");
        steps.Add($"2D 폴리선 그리기 세션: 명령 {req.Commands.Count}건 처리 · 확정 {committed.Count}정점(객체 {objects}) · 드래프트 잔여 {draft.Count}.");
        steps.Add("미리보기/확정 분리 — FINISH 전 객체 0 · Undo/Close/Finish/Cancel 독립 · 중복 끝점은 폐합과 별도 표기.");
        if (req.Width > 1e-12) steps.Add($"폭 {req.Width:G4} 적용(확정 시) · 평면 부적합 점 투영={req.ProjectOffPlanePoints}(제외 {excluded}건).");

        string lineage = committedFlag
            ? "DRAW2D:FINISH@" + req.ExpectedRevision + ":v" + committed.Count + (closed ? ":closed" : "")
            : "DRAW2D:DRAFT_ONLY@" + req.ExpectedRevision;

        var prov = new StringBuilder();
        prov.AppendLine("[G-155 2DPolyLine Drawing PROVENANCE]");
        prov.AppendLine("preview_and_commit_separated=TRUE");
        prov.AppendLine("no_object_before_finish=TRUE");
        prov.AppendLine("undo_close_finish_cancel_independent=TRUE");
        prov.AppendLine("duplicate_endpoint_not_confused_with_closed=TRUE");
        prov.AppendLine("off_plane_points_projected_or_excluded=TRUE");
        prov.AppendLine("reuse=TECH-DRAW2D-001|TECH-GEO-002|TECH-HOST-001");
        prov.AppendLine("contract_body=ABSENT(02_CONTRACTS_349/G-155.md 로컬 미존재)");

        var manifest = "[DRAW2D MANIFEST]\ncommands=" + req.Commands.Count + "\ndraft=" + draft.Count +
            "\ncommitted=" + committed.Count + "\nclosed=" + closed + "\nobjects=" + objects +
            "\nexcluded=" + excluded + "\nwidth=" + req.Width.ToString("G4", CultureInfo.InvariantCulture) +
            "\nnotes=" + notes.Count + "\nlineage=" + lineage;

        var receipt = "[G-155 2DPolyLine Drawing RECEIPT]\nobjects_created=" + objects +
            "\nwrite_scope=NEW_CURVE_ON_FINISH_ONLY\ndiscard_preview_only=TRUE\npartial_object_created=FALSE" +
            "\ncommit_state=" + (committedFlag ? "PLANNED_COMMIT" : "DRAFT_ONLY") +
            "\nhost_effect=UNKNOWN\nauto_retry=FALSE\nrecovery=REMOVE_CREATED_BY_RECEIPT_ONLY" +
            "\ncommit_gate=FINISH_THEN_COMMIT";

        return new D2dResult(steps, errors, draft, committed, closed, committedFlag, objects, excluded,
            notes, lineage, manifest, prov.ToString(), receipt);
    }

    private static D2dResult Refused(List<string> steps, List<string> errors, List<D2dNote> notes,
        List<D2dVertex> draft, List<D2dVertex> committed) =>
        new(steps, errors, draft, committed, false, false, 0, 0, notes, "", "", "result=REFUSED no_change=TRUE", "");

    private static bool Dup(OdrPoint a, OdrPoint b, double tol) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z)) <= tol;

    private static OdrPoint Sub(OdrPoint a, OdrPoint b) => new(a.X - b.X, a.Y - b.Y, a.Z - b.Z);
    private static OdrPoint Scale(OdrPoint a, double k) => new(a.X * k, a.Y * k, a.Z * k);
    private static double Dot(OdrPoint a, OdrPoint b) => a.X * b.X + a.Y * b.Y + a.Z * b.Z;
    private static double Norm(OdrPoint a) => Math.Sqrt(Dot(a, a));
    private static OdrPoint Normalize(OdrPoint a)
    {
        var nn = Norm(a);
        return nn <= 1e-12 ? new OdrPoint(0, 0, 0) : Scale(a, 1.0 / nn);
    }
}