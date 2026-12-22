using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum TaMode { Unset, CreateAttdef, CreateAttrib }
public enum TaSourcePolicy { Unset, KeepSource, RemoveSource }

public sealed record TaText(string Id, string Content, double Height, double RotationDeg, double PosX, double PosY, bool IsMText, bool HasField);

public sealed record TaOwner(string BlockId, bool IsShared, bool HasNonUniformTransform, IReadOnlyList<string> ExistingTags);

public sealed record TaRequest(
    string Revision,
    IReadOnlyList<TaText> Texts,
    TaMode Mode,
    TaOwner? Owner,
    string Tag,
    string DefaultValue,
    TaSourcePolicy SourcePolicy,
    bool SharedConsent);

public sealed record TaCandidate(string SourceTextId, string Kind, string Tag, string Value, string OwnerBlockId, IReadOnlyList<string> Losses);

public sealed record TaResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<TaCandidate> Candidates,
    IReadOnlyList<string> LossLedger,
    IReadOnlyList<string> SourceRemovals,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class Text2AttributeEngine
{
    public static TaResult Run(TaRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var losses = new List<string>();

        if (string.IsNullOrWhiteSpace(req.Revision)) errors.Add("STALE: revision 동결 필수.");
        if (req.Mode == TaMode.Unset) errors.Add("MODE_REQUIRED: CREATE_ATTDEF(정의)/CREATE_ATTRIB(명시 참조) 경로 분리 명시.");
        if (string.IsNullOrWhiteSpace(req.Tag)) errors.Add("TAG_REQUIRED: 속성 TAG 비공백 명시.");
        if (req.Owner == null) errors.Add("OWNER_REQUIRED: 대상 소유자 블록 명시.");
        if (req.SourcePolicy == TaSourcePolicy.Unset) errors.Add("SOURCE_POLICY_REQUIRED: KEEP_SOURCE/REMOVE_SOURCE 명시.");
        if (req.Texts == null || req.Texts.Count == 0) errors.Add("TEXT_REQUIRED: 선택 TEXT 스냅샷 필수.");
        if (errors.Count > 0) return Refused(steps, errors, diag, losses);

        var owner = req.Owner!;
        if (owner.HasNonUniformTransform)
            errors.Add("NON_UNIFORM_TRANSFORM: 비균일 transform 소유자 역변환 불능 — 원본 보존·거절.");
        if (owner.ExistingTags.Contains(req.Tag))
            errors.Add($"TAG_DUPLICATE: 소유자 '{owner.BlockId}' 기존 TAG '{req.Tag}' 충돌 — 원본 유지·거절.");
        if (owner.IsShared)
        {
            diag.Add($"SHARED_BLOCK_REVIEW: 공유 블록 '{owner.BlockId}' 정의 편집은 전 참조 영향 — 명시 동의 필요.");
            if (req.Mode == TaMode.CreateAttdef && !req.SharedConsent)
                errors.Add("SHARED_CONSENT_REQUIRED: 공유 블록 정의 추가 명시 동의 필수.");
        }
        if (errors.Count > 0) return Refused(steps, errors, diag, losses);

        var candidates = new List<TaCandidate>();
        var removals = new List<string>();
        string kind = req.Mode == TaMode.CreateAttdef ? "ATTDEF" : "ATTRIB";
        foreach (var t in req.Texts!)
        {
            if (string.IsNullOrEmpty(t.Content)) { errors.Add($"{t.Id}: EMPTY_TEXT — 원본 보존."); continue; }
            var tl = new List<string>();
            if (t.IsMText) { tl.Add("MTEXT_FORMAT_LOSS"); losses.Add($"{t.Id}: MTEXT_FORMAT_LOSS — 서식 평문 변환(round-trip UNRESOLVED)."); }
            if (t.HasField) { tl.Add("FIELD_LOSS"); losses.Add($"{t.Id}: FIELD_LOSS — 필드 표현 소실(round-trip UNRESOLVED)."); }
            string value = req.DefaultValue != "" ? req.DefaultValue : t.Content;
            candidates.Add(new TaCandidate(t.Id, kind, req.Tag!, value, owner.BlockId, tl));
            steps.Add($"{t.Id}: {kind} 후보 생성(TAG '{req.Tag}' · 소유자 '{owner.BlockId}' · 값 '{value}')");
        }
        if (errors.Count > 0) return Refused(steps, errors, diag, losses);

        if (req.SourcePolicy == TaSourcePolicy.RemoveSource && candidates.Count > 0)
        {
            foreach (var c in candidates) removals.Add(c.SourceTextId);
            steps.Add($"REMOVE_AFTER_SUCCESS_ONLY: 원본 삭제 {removals.Count}건(생성 성공 후 명시 정책).");
        }
        else
            steps.Add("KEEP_SOURCE: 원본 보존(명시).");
        diag.Add("ATTRIB_CREATION_FIELD_MTEXT_ROUNDTRIP=UNRESOLVED: ATTRIB 생성/필드/MTEXT 왕복 정확성 호스트 미검증(한계).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-213 Text2Attribute PROVENANCE]");
        sb.AppendLine($"mode={req.Mode} tag={req.Tag} owner={owner.BlockId} candidates={candidates.Count} removals={removals.Count}");
        sb.AppendLine("definition_vs_reference_path_separated=TRUE");
        sb.AppendLine("tag_duplicate_check=TRUE");
        sb.AppendLine("non_uniform_or_irreversible_preserves_source=TRUE");
        sb.AppendLine("shared_block_impact_reviewed=TRUE");
        sb.AppendLine("source_removal_only_explicit_after_success=TRUE");
        sb.AppendLine("loss_ledger_recorded=TRUE");
        sb.AppendLine("attrib_field_mtext_roundtrip=UNRESOLVED");
        var receipt = $"[G-213 Text2Attribute RECEIPT]\ncandidates={candidates.Count}\nkind={kind}\nremovals={removals.Count}\nlosses={losses.Count}\nundo=SINGLE\ncommit_gate=TAG_OWNER_CONSENT_THEN_CREATE";
        return new TaResult(steps, errors, candidates, losses, removals, diag, sb.ToString(), receipt);
    }

    private static TaResult Refused(List<string> steps, List<string> errors, List<string> diag, List<string> losses)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(원본 보존).");
        return new TaResult(steps, errors, Array.Empty<TaCandidate>(), losses, Array.Empty<string>(), diag, "", "result=REFUSED source_preserved=TRUE");
    }
}