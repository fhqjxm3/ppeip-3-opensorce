using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum T2bNumberPolicy { REQUIRE_NUMERIC, ALLOW_TEXT }
public enum T2bSourcePolicy { KEEP, DELETE }

public sealed record T2bText(string Handle, OdrPoint Anchor, string RawValue, double Height, double RotationDeg);
public sealed record T2bDefinition(string BlockName, string AttributeTag, string Layer);

public sealed record T2bPlacement(string Handle, OdrPoint AttributePoint, string RawValue, string NormalizedValue,
    double Size, double RotationDeg, string Lineage);
public sealed record T2bDiagnostic(string Handle, string Kind, string Detail);

public sealed record T2bRequest(
    string ExpectedRevision, string ActualRevision, IReadOnlyList<T2bText> Texts, T2bDefinition Definition,
    double OffsetX, double OffsetY, bool OffsetsExplicit, double Size, bool SizeExplicit,
    double FrameRotationDeg, bool FrameRotationExplicit, T2bNumberPolicy NumberPolicy, T2bSourcePolicy SourcePolicy,
    string SelectionModeRef);

public sealed record T2bResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<T2bPlacement> Placements,
    IReadOnlyList<T2bDiagnostic> Diagnostics, int OriginalTextsKept, bool SourcePreserved,
    bool DeleteUnconfirmed, bool DefaultsNotAdopted,
    string Manifest, string Provenance, string Receipt);

public static class Text2BlockNumEngine
{
    public static T2bResult Run(T2bRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var placements = new List<T2bPlacement>();
        var diags = new List<T2bDiagnostic>();
        var texts = req.Texts ?? new List<T2bText>();
        var def = req.Definition ?? new T2bDefinition("", "", "");

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");
        if (string.IsNullOrWhiteSpace(def.BlockName) || string.IsNullOrWhiteSpace(def.AttributeTag))
            errors.Add("UNSUPPORTED: 목표 정의/속성 TAG 미지정.");
        if (!req.SizeExplicit || req.Size <= 0)
            errors.Add("SIZE_UNSPECIFIED: 글자크기 미명시/비양수 — 새 기본값 자동 채택 금지.");
        if (!req.OffsetsExplicit)
            errors.Add("OFFSET_UNSPECIFIED: 오프셋 거리 미명시 — 자동 기본값 채택 금지.");
        if (!req.FrameRotationExplicit)
            errors.Add("FRAME_UNSPECIFIED: 좌표 프레임(회전) 미명시 — 프레임 명시 필요.");
        if (req.SourcePolicy == T2bSourcePolicy.DELETE)
            errors.Add("TEXT_DELETE_UNCONFIRMED: 문자 삭제 기본 미확정 — 원본 보존(KEEP)만 허용.");
        if (texts.Count == 0) errors.Add("UNSUPPORTED: 선택 문자 없음.");

        bool deleteUnconfirmed = req.SourcePolicy == T2bSourcePolicy.DELETE;
        if (errors.Count > 0) return Refused(steps, errors, diags, deleteUnconfirmed);

        double rad = req.FrameRotationDeg * Math.PI / 180.0;
        double ox = req.OffsetX * Math.Cos(rad) - req.OffsetY * Math.Sin(rad);
        double oy = req.OffsetX * Math.Sin(rad) + req.OffsetY * Math.Cos(rad);

        steps.Add($"Text2BlockNUM · 선택 문자 {texts.Count} · 정의 '{def.BlockName}' TAG '{def.AttributeTag}' · 크기 {req.Size:G4} · 오프셋 ({req.OffsetX:G4},{req.OffsetY:G4}) · 프레임 {req.FrameRotationDeg:F3}도 · 숫자정책 {req.NumberPolicy} · 선택모드 '{req.SelectionModeRef}'.");

        foreach (var t in texts)
        {
            if (string.IsNullOrWhiteSpace(t.Handle))
            {
                diags.Add(new T2bDiagnostic("", "MISSING_HANDLE", "문자 핸들 없음 — 대응 추적 불가로 제외"));
                continue;
            }
            string normalized = (t.RawValue ?? "").Trim();
            if (req.NumberPolicy == T2bNumberPolicy.REQUIRE_NUMERIC
                && !double.TryParse(normalized, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
            {
                diags.Add(new T2bDiagnostic(t.Handle, "UNPARSEABLE_NUMBER", $"'{normalized}' 숫자 아님 — 변환 제외(원본 보존)"));
                continue;
            }
            var at = new OdrPoint(t.Anchor.X + ox, t.Anchor.Y + oy, t.Anchor.Z);
            string lineage = "TEXT:" + t.Handle + "@" + req.ExpectedRevision + "->ATTR(" +
                at.X.ToString("F3", CultureInfo.InvariantCulture) + "," + at.Y.ToString("F3", CultureInfo.InvariantCulture) + ")";
            placements.Add(new T2bPlacement(t.Handle, at, t.RawValue ?? "", normalized, req.Size, req.FrameRotationDeg, lineage));
        }

        steps.Add($"속성 블록 배치 계획 {placements.Count}건 · 진단 {diags.Count}건 · **원본 문자 {texts.Count}개 전부 KEEP**(삭제 미확정).");
        steps.Add("크기·오프셋·프레임은 모두 명시값만 사용(자동 기본값 채택 없음) · raw 값은 정규화 후에도 별도 보존.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-195 Text2BlockNUM PROVENANCE]");
        prov.AppendLine("original_texts_kept_by_default=TRUE");
        prov.AppendLine("text_deletion_unconfirmed=TRUE");
        prov.AppendLine("frame_offset_size_explicit_only=TRUE");
        prov.AppendLine("no_implicit_defaults_adopted=TRUE");
        prov.AppendLine("raw_value_preserved_with_normalized=TRUE");
        prov.AppendLine("candidate_contract=CAND-33-08A-02(본문 미확정)");
        prov.AppendLine("reuse=B08-T01|B08-T03|B08-T06|T-05");

        var manifest = "[TEXT2BLOCKNUM MANIFEST]\ntexts_in=" + texts.Count + "\nplacements=" + placements.Count +
            "\nskipped=" + diags.Count +
            "\nsize=" + req.Size.ToString("G6", CultureInfo.InvariantCulture) +
            "\noffset=(" + req.OffsetX.ToString("G4", CultureInfo.InvariantCulture) + "," + req.OffsetY.ToString("G4", CultureInfo.InvariantCulture) + ")" +
            "\nframe_rotation=" + req.FrameRotationDeg.ToString("F3", CultureInfo.InvariantCulture) +
            "\ndefinition=" + def.BlockName + "/" + def.AttributeTag +
            "\nnumber_policy=" + req.NumberPolicy + "\nsource_policy=" + req.SourcePolicy +
            "\nselection_mode=" + req.SelectionModeRef;

        var receipt = "[G-195 Text2BlockNUM RECEIPT]\nplanned_attribute_blocks=" + placements.Count +
            "\nwrite_scope=NEW_ATTRIBUTE_BLOCK_INSTANCES_ONLY" +
            "\noriginal_text_kept=" + texts.Count + "\ntext_deleted=0" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=REMOVE_CREATED_BY_RECEIPT_ONLY\ncommit_gate=CONSENT_THEN_INSERT";

        return new T2bResult(steps, errors, placements, diags, texts.Count, true, deleteUnconfirmed, true,
            manifest, prov.ToString(), receipt);
    }

    private static T2bResult Refused(List<string> steps, List<string> errors, List<T2bDiagnostic> diags, bool deleteUnconfirmed) =>
        new(steps, errors, new List<T2bPlacement>(), diags, 0, true, deleteUnconfirmed, true,
            "", "result=REFUSED no_change=TRUE", "");
}