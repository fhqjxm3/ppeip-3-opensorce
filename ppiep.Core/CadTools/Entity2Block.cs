using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum EbSourceType { Point, Text, Circle, Insert }
public enum EbTransformMode { Unset, Inherit, Fixed }
public enum EbSourcePolicy { Keep, Delete }
public enum EbMetaPolicy { Preserve, Convert }

public sealed record EbSource(
    string Id,
    EbSourceType Type,
    (double X, double Y, double Z) Position,
    (double X, double Y, double Z)? AlignmentPoint,
    double Radius,
    double ExistingRotation,
    (double X, double Y, double Z) ExistingScale,
    string? ExistingDefinitionId,
    bool Locked,
    bool IsXref,
    IReadOnlyList<string> XdataTags,
    IReadOnlyList<string> OdKeys,
    bool HasExtensionDict,
    bool HasReactor);

public sealed record EbRequest(
    string ScopeRevision,
    IReadOnlyList<EbSource> Sources,
    string TargetDefinitionId,
    EbTransformMode Mode,
    (double X, double Y, double Z) InsertionWcs,
    (double X, double Y, double Z) Normal,
    (double X, double Y, double Z) Scale,
    double Rotation,
    double UnitFactor,
    double? ReferenceRadius,
    bool AllowNonUniform,
    IReadOnlyDictionary<string, string> AttributeMapping,
    IReadOnlyList<string> CompatibleXdataTags,
    IReadOnlyList<string> CompatibleOdKeys,
    EbMetaPolicy MetaPolicy,
    EbSourcePolicy SourcePolicy);

public sealed record EbPlacement(
    string SourceId,
    string NewInstanceId,
    string DefinitionId,
    (double X, double Y, double Z) Anchor,
    (double X, double Y, double Z) Insertion,
    (double X, double Y, double Z) Scale,
    double Rotation,
    IReadOnlyDictionary<string, string> Attributes);

public sealed record EbResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<EbPlacement> Placements,
    IReadOnlyDictionary<string, string> IdMapping,
    IReadOnlyList<string> LossLedger,
    IReadOnlyList<string> KeepReceipts,
    IReadOnlyList<string> DeleteCandidates,
    string Provenance,
    string Receipt);

public static class Entity2BlockEngine
{
    public static EbResult Run(EbRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var loss = new List<string>();

        if (string.IsNullOrWhiteSpace(req.ScopeRevision)) errors.Add("STALE: 범위 revision 동결 필수.");
        if (string.IsNullOrWhiteSpace(req.TargetDefinitionId)) errors.Add("DEFINITION_MISSING: 대상 블록 정의 ID 명시 필수.");
        if (req.Sources == null || req.Sources.Count == 0) errors.Add("NO_SOURCE: 변환 대상 없음.");
        if (req.UnitFactor <= 0) errors.Add("UNIT_FACTOR_INVALID: 단위 계수 양수 명시.");
        if (req.Mode == EbTransformMode.Unset) errors.Add("TRANSFORM_MODE_REQUIRED: INSERT 상속/고정 모드 명시(비INSERT는 Fixed 값 필수).");
        if (errors.Count > 0) return Refused(steps, errors, loss);

        double sx = req.Scale.X, sy = req.Scale.Y, sz = req.Scale.Z;
        if (sx < 0 || sy < 0 || sz < 0) errors.Add("NEGATIVE_SCALE: 음수 축척 거절(검증 실패).");
        bool nonUniform = Math.Abs(sx - sy) > 1e-12 || Math.Abs(sy - sz) > 1e-12;
        if (nonUniform && !req.AllowNonUniform) errors.Add("NONUNIFORM_SCALE: 비균일 축척 — AllowNonUniform 명시 없으면 거절.");
        if (Math.Abs(req.Normal.X) + Math.Abs(req.Normal.Y) + Math.Abs(req.Normal.Z) <= 1e-12) errors.Add("NORMAL_INVALID: 법선 벡터 필수.");
        if (errors.Count > 0) return Refused(steps, errors, loss);

        var placements = new List<EbPlacement>();
        var idMap = new Dictionary<string, string>();
        var keepReceipts = new List<string>();
        var deleteCandidates = new List<string>();
        int seq = 0;

        foreach (var src in req.Sources!)
        {
            string sid = src.Id;
            if (src.Locked || src.IsXref)
            { loss.Add($"{sid}: LOCKED_OR_XREF_EXCLUDED — 잠금/xref 객체 제외(원본 유지)."); continue; }
            if (src.Type == EbSourceType.Insert && src.ExistingDefinitionId == req.TargetDefinitionId)
            { loss.Add($"{sid}: RECURSION_FORBIDDEN — 대상 정의 자기참조(순환) 제외·재귀 확장 기본 금지."); continue; }
            if (src.HasExtensionDict || src.HasReactor)
                loss.Add($"{sid}: 비지원 메타데이터(extension dict/reactor) — 손실 원장 기록·원형 미복제(unresolved).");

            (double X, double Y, double Z) anchor = src.Type switch
            {
                EbSourceType.Point => src.Position,
                EbSourceType.Text => src.AlignmentPoint ?? src.Position,
                EbSourceType.Circle => src.Position,
                EbSourceType.Insert => src.Position,
                _ => src.Position
            };
            steps.Add($"{sid}({src.Type}): anchor=({anchor.X:G6},{anchor.Y:G6},{anchor.Z:G6}) 타입별 규칙.");

            double rx = sx, ry = sy, rz = sz, rot = req.Rotation;
            if (src.Type == EbSourceType.Insert)
            {
                if (req.Mode == EbTransformMode.Inherit)
                {
                    rx = src.ExistingScale.X * req.UnitFactor;
                    ry = src.ExistingScale.Y * req.UnitFactor;
                    rz = src.ExistingScale.Z * req.UnitFactor;
                    rot = src.ExistingRotation + req.Rotation;
                    steps.Add($"{sid}: INHERIT 참조 단위 변환(기존 축척×{req.UnitFactor:G6}·회전 합).");
                }
                else
                {
                    steps.Add($"{sid}: FIXED 템플릿 고정값(상속 없음 — 모드 분리).");
                }
                if (rx < 0 || ry < 0 || rz < 0)
                { loss.Add($"{sid}: NEGATIVE_SCALE 상속 결과 음수 — 미변환(원본 유지)."); continue; }
                bool nu = Math.Abs(rx - ry) > 1e-12 || Math.Abs(ry - rz) > 1e-12;
                if (nu && !req.AllowNonUniform)
                { loss.Add($"{sid}: NONUNIFORM_SCALE 상속 결과 비균일 — 미변환(원본 유지)."); continue; }
            }
            if (src.Type == EbSourceType.Circle)
            {
                if (req.ReferenceRadius == null || req.ReferenceRadius <= 0)
                { loss.Add($"{sid}: REFERENCE_RADIUS_REQUIRED — 반경→축척은 명시 기준 반경 제공 시만(임의 축척 금지·원본 유지)."); continue; }
                double f = src.Radius / req.ReferenceRadius.Value;
                rx *= f; ry *= f; rz *= f;
                steps.Add($"{sid}: 반경 {src.Radius:G6}/기준 {req.ReferenceRadius:G6} → 축척 계수 {f:G6}.");
            }

            var attrs = new Dictionary<string, string>();
            foreach (var kv in req.AttributeMapping) attrs[kv.Key] = kv.Value;
            bool metaIncompatible = false;
            foreach (var tag in src.XdataTags)
            {
                if (req.CompatibleXdataTags.Contains(tag))
                {
                    if (req.MetaPolicy == EbMetaPolicy.Convert) steps.Add($"{sid}: XData '{tag}' 호환 전이(매핑 기록).");
                    else loss.Add($"{sid}: XData '{tag}' Preserve 정책 — 원형 기록만(미변환).");
                }
                else { loss.Add($"{sid}: XData '{tag}' 비호환 — 손실 원장·보존/미변환."); metaIncompatible = true; }
            }
            foreach (var key in src.OdKeys)
            {
                if (req.CompatibleOdKeys.Contains(key))
                {
                    if (req.MetaPolicy == EbMetaPolicy.Convert) steps.Add($"{sid}: OD '{key}' 호환 전이(매핑 기록).");
                    else loss.Add($"{sid}: OD '{key}' Preserve 정책 — 원형 기록만(미변환).");
                }
                else { loss.Add($"{sid}: OD '{key}' 비호환 — 손실 원장·보존/미변환."); metaIncompatible = true; }
            }

            seq++;
            string newId = $"EB-{seq:D4}";
            var insertion = (req.InsertionWcs.X + anchor.X, req.InsertionWcs.Y + anchor.Y, req.InsertionWcs.Z + anchor.Z);
            placements.Add(new EbPlacement(sid, newId, req.TargetDefinitionId!, anchor, insertion, (rx, ry, rz), rot, attrs));
            idMap[sid] = newId;

            if (req.SourcePolicy == EbSourcePolicy.Delete && !metaIncompatible)
            {
                deleteCandidates.Add(sid);
                steps.Add($"{sid}: DELETE 후보 — 스테이징 생성+속성/좌표 readback 확인 후에만 삭제(생성 전 삭제 금지).");
            }
            else
            {
                keepReceipts.Add($"{sid}: KEEP — 원본 유지{(metaIncompatible ? "(비호환 메타데이터 보존)" : "")} · new={newId}");
            }
        }

        if (placements.Count == 0)
        { errors.Add("NO_ELIGIBLE: 적격 변환 0건 — 손실 원장 확인(일괄 실패 원상 복구·ID 매핑 없음)."); return Refused(steps, errors, loss); }

        var sb = new StringBuilder();
        sb.AppendLine("[G-176 Entity2Block PROVENANCE]");
        sb.AppendLine($"target_definition={req.TargetDefinitionId} mode={req.Mode} unit_factor={req.UnitFactor:G9} source_policy={req.SourcePolicy}");
        sb.AppendLine($"placements={placements.Count} loss_ledger={loss.Count} delete_candidates={deleteCandidates.Count}");
        sb.AppendLine("anchor_rule_by_type=TRUE");
        sb.AppendLine("radius_scale_requires_reference_radius=TRUE");
        sb.AppendLine("inherit_vs_fixed_mode_separated=TRUE");
        sb.AppendLine("no_recursive_expansion=TRUE");
        sb.AppendLine("incompatible_metadata_preserved_not_converted=TRUE");
        sb.AppendLine("delete_only_after_creation_readback=TRUE");
        sb.AppendLine("batch_failure_rollback_id_mapping_kept=TRUE");
        var receipt = $"[G-176 Entity2Block RECEIPT]\nplacements={placements.Count}\nkeep={keepReceipts.Count}\ndelete_candidates={deleteCandidates.Count}(readback 전 미삭제)\nloss_ledger={loss.Count}\ncommit_gate=STAGE_READBACK_ATTR_COORD_THEN_DELETE";
        return new EbResult(steps, errors, placements, idMap, loss, keepReceipts, deleteCandidates, sb.ToString(), receipt);
    }

    private static EbResult Refused(List<string> steps, List<string> errors, List<string> loss)
    {
        steps.Add("거절: 게이트 미충족 — 원본 보존(배치 없음).");
        return new EbResult(steps, errors, Array.Empty<EbPlacement>(), new Dictionary<string, string>(), loss,
            Array.Empty<string>(), Array.Empty<string>(), "", "result=REFUSED source_preserved=TRUE no_output=TRUE");
    }
}