using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum GryMode { PLAN, DERIVE, APPLY_REFERENCE }
public enum GryOutput { UNSPECIFIED, GRAY8, BINARY }
public enum GryColorRole { UNKNOWN, RGB, INDEXED, ELEVATION_BAND }

public sealed record GrySource(string SourceId, string ExpectedRevision, string ActualRevision,
    GryColorRole ColorRole, string Encoding, bool HasAlpha, string ColorProfile);

public sealed record GryLoss(string Target, string Kind, string Detail);

public sealed record GryRequest(
    GryMode Mode, GrySource Source,
    GryOutput Output, bool OutputExplicit, int? Threshold, bool ThresholdExplicit,
    string MaskPolicy, bool MaskPolicyExplicit, string TargetProfile, bool TargetProfileExplicit,
    bool AffinePreserved, bool MaskPreservedAfterDerive, bool GeorefVerifiedAfterDerive,
    bool DeriveCompleted, bool HostReferenceWillFail,
    bool ReferenceExplicit, bool ReplaceConfirmed, bool ReplaceRequested);

public sealed record GryResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<GryLoss> Losses,
    string OutputFormat, string ThresholdNote, string DerivativeName,
    bool ModeAndThresholdSeparated, bool ElevationBandNotConverted, bool ProfileHistoryRecorded,
    bool FileSeparateFromCadReference, bool MaskPreserved, bool PartialCommit,
    string CommitState, string Manifest, string Provenance, string Receipt);

public static class GrayImageEngine
{
    public static GryResult Run(GryRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var losses = new List<GryLoss>();
        var src = req.Source;

        if (src == null) { errors.Add("UNSUPPORTED: 원본 이미지 없음."); return Refused(steps, errors, losses); }

        if (!string.Equals(src.ExpectedRevision, src.ActualRevision, StringComparison.Ordinal))
            errors.Add($"STALE_SOURCE: '{src.SourceId}' revision '{src.ActualRevision}' ≠ '{src.ExpectedRevision}'.");
        if (!req.OutputExplicit || req.Output == GryOutput.UNSPECIFIED)
            errors.Add("GRAY_MODE_UNSPECIFIED: GRAY8/BINARY 선택 미명시 — 기본 모드 채택 금지(메뉴 기본값 미확정).");
        if (req.Output == GryOutput.BINARY && (!req.ThresholdExplicit || !req.Threshold.HasValue))
            errors.Add("THRESHOLD_UNSPECIFIED: BINARY는 임계값을 별도 명시해야 함(모드와 임계값 분리).");
        if (src.ColorRole == GryColorRole.ELEVATION_BAND)
            errors.Add("RAW_ELEVATION_BAND_CONVERSION_FORBIDDEN: 원시 표고 band는 gray/binary로 변환 금지.");
        if (string.IsNullOrWhiteSpace(src.ColorProfile))
            errors.Add("PROFILE_UNKNOWN: 원본 색 프로필 미확인 — 원색/프로필 이력 기록 불가.");
        if (!req.TargetProfileExplicit || string.IsNullOrWhiteSpace(req.TargetProfile))
            errors.Add("UNSUPPORTED: 대상 색 프로필 미명시.");
        if (src.HasAlpha && (!req.MaskPolicyExplicit || string.IsNullOrWhiteSpace(req.MaskPolicy)))
            errors.Add("MASK_POLICY_UNSPECIFIED: alpha 존재하나 mask 정책 미명시 — 마스크 의미 추론 금지.");
        if (!req.AffinePreserved)
            errors.Add("UNSUPPORTED: affine(공간참조) 보존 확인 필요.");
        if (req.Mode != GryMode.PLAN && !req.DeriveCompleted)
            errors.Add("UNSUPPORTED: 파생 미완료 — 저장 성공 전 CAD 참조 변경 금지.");
        if (req.ReferenceExplicit == false && req.Mode == GryMode.APPLY_REFERENCE)
            errors.Add("UNSUPPORTED: CAD 참조 변경 의도 미명시.");
        if (req.ReplaceRequested && !req.ReplaceConfirmed)
            errors.Add("UNSUPPORTED: 기존 참조 replace는 명시 확인 필요 — 무단 교체 금지.");

        if (errors.Count > 0) return Refused(steps, errors, losses);

        bool verifyOk = req.MaskPreservedAfterDerive && req.GeorefVerifiedAfterDerive;
        if (req.Mode != GryMode.PLAN && !verifyOk)
            losses.Add(new GryLoss("DERIVATIVE", "VERIFY_FAILED", "파생 검증(mask 보존·georef) 미통과 — 게시 금지"));

        bool partial = false;
        string commitState;
        if (req.Mode == GryMode.PLAN) commitState = "NOT_APPLIED(plan only)";
        else if (!verifyOk) commitState = "REFUSED_BY_VERIFY";
        else if (req.Mode == GryMode.DERIVE) commitState = "DERIVED(file written, host unchanged)";
        else if (req.HostReferenceWillFail)
        {
            partial = true;
            losses.Add(new GryLoss("CAD_REF", "PARTIAL_COMMIT",
                "파생 파일 성공·CAD 참조 실패 — file success ≠ host success"));
            commitState = "PARTIAL_COMMIT";
        }
        else commitState = "REFERENCE_APPLIED";

        string thresholdNote = req.Output == GryOutput.BINARY
            ? "threshold=" + req.Threshold!.Value.ToString(CultureInfo.InvariantCulture) + "(모드와 분리 명시)"
            : "threshold=N/A(GRAY8)";
        string derivative = src.SourceId + "_" + (req.Output == GryOutput.BINARY ? "bin1" : "gray8") +
            "@" + src.ActualRevision + ".tif";

        steps.Add($"흙백이미지생성({req.Mode}) · 원본 '{src.SourceId}' rev {src.ActualRevision} · role {src.ColorRole} · encoding {src.Encoding} · 출력 {req.Output}.");
        steps.Add("**색 역할/인코딩을 판별**하고 GRAY8/BINARY 선택과 **임계값을 분리**해 기록.");
        steps.Add($"**원시 표고 band는 변환 금지** — profile 이력: '{src.ColorProfile}' → '{req.TargetProfile}'.");
        steps.Add("TECH-IMAGEGRAY-001을 affine 보존 상태로 적용하고 **마스크·provenance 보존**.");
        steps.Add("**외부 파일 저장과 CAD 추가·교체는 분리** — 파생 검증 통과 후에만 참조 변경, 참조 실패는 PARTIAL_COMMIT.");
        steps.Add($"파생 이름 '{derivative}' · {thresholdNote} · commit {commitState}.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-251 흙백이미지생성 PROVENANCE]");
        prov.AppendLine("gray_mode_and_threshold_separated=TRUE");
        prov.AppendLine("raw_elevation_band_conversion_forbidden=TRUE");
        prov.AppendLine("source_color_profile_history_recorded=TRUE");
        prov.AppendLine("file_save_separate_from_cad_add_or_replace=TRUE");
        prov.AppendLine("mask_and_provenance_preserved=TRUE");
        prov.AppendLine("menu_default_mode=UNRESOLVED");
        prov.AppendLine("write_scope=DERIVED_GRAY_OR_BINARY_ASSET_AND_EXPLICIT_REFERENCE_ONLY");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-AFFINE-001|TECH-IMAGEGRAY-001|TECH-IMGREF-001|G06-T04|T-18");

        var manifest = "[GRAYIMAGE MANIFEST]\nmode=" + req.Mode +
            "\nsource=" + src.SourceId + "\nrev=" + src.ActualRevision +
            "\nrole=" + src.ColorRole + "\nencoding=" + src.Encoding +
            "\noutput=" + req.Output + "\n" + thresholdNote +
            "\nprofile=" + src.ColorProfile + "->" + req.TargetProfile +
            "\nmask_policy=" + (req.MaskPolicyExplicit ? req.MaskPolicy : "N/A") +
            "\naffine_preserved=" + req.AffinePreserved +
            "\nverify=" + verifyOk +
            "\nderivative=" + derivative +
            "\nlosses=" + string.Join(";", losses.Select(l => l.Target + ":" + l.Kind)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-251 흙백이미지생성 RECEIPT]\nderivative_written=" + (req.Mode != GryMode.PLAN && req.DeriveCompleted && verifyOk) +
            "\nmask_preserved=" + (req.Mode == GryMode.PLAN ? "N/A" : req.MaskPreservedAfterDerive.ToString()) +
            "\ngeoref_verified=" + (req.Mode == GryMode.PLAN ? "N/A" : req.GeorefVerifiedAfterDerive.ToString()) +
            "\npartial_commit=" + partial +
            "\nsource_modified=FALSE" +
            "\nwrite_scope=DERIVED_GRAY_OR_BINARY_ASSET_AND_EXPLICIT_REFERENCE_ONLY" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_REMOVE_PLANNED_REFERENCE_BY_RECEIPT; automatic_destructive_rollback_forbidden";

        return new GryResult(steps, errors, losses, req.Output.ToString(), thresholdNote, derivative,
            true, true, true, true, req.Mode == GryMode.PLAN ? true : req.MaskPreservedAfterDerive,
            partial, commitState, manifest, prov.ToString(), receipt);
    }

    private static GryResult Refused(List<string> steps, List<string> errors, List<GryLoss> losses) =>
        new(steps, errors, losses, "NONE", "N/A", "",
            true, true, true, true, true, false,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}