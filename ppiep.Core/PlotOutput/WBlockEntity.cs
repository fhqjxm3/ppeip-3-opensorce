using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum WbeMode { Unset, Export, SourceEffect }

public sealed record WbeObject(string Id, string Kind, bool Selected);

public sealed record WbeRequest(
    IReadOnlyList<WbeObject> Objects, double BasePointX, double BasePointY, string BaseFrame, string Unit,
    string DwgProfile, string SourcePolicy, string OutputPath,
    WbeMode Mode, string ExpectedRevision, string ActualRevision);

public sealed record WbeResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    string OutputFilePlan, IReadOnlyList<string> DependencyInfo, string ReinsertionInfo,
    bool FileCommitSeparate, bool FileSuccessDrawingFailPreserved, bool OutputDwgFirst, bool SourceEffectExplicit,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class WBlockEntityEngine
{
    public static WbeResult Run(WbeRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var deps = new List<string>();

        if (req.Mode == WbeMode.Unset) errors.Add("MODE_REQUIRED: EXPORT/SOURCE_EFFECT 명시.");
        if (req.Objects == null || req.Objects.Count == 0) errors.Add("OBJECTS_REQUIRED: 객체 선택 명시.");
        if (string.IsNullOrWhiteSpace(req.BaseFrame)) errors.Add("BASE_FRAME_REQUIRED: 기준점 프레임 명시.");
        if (string.IsNullOrWhiteSpace(req.Unit)) errors.Add("UNIT_REQUIRED: 단위 명시.");
        if (string.IsNullOrWhiteSpace(req.OutputPath)) errors.Add("OUTPUT_PATH_REQUIRED: 출력 DWG 경로 명시.");
        if (req.Mode == WbeMode.SourceEffect && string.IsNullOrWhiteSpace(req.SourcePolicy))
            errors.Add("SOURCE_POLICY_REQUIRED: SOURCE_EFFECT 원본 정책 명시(separate explicit source-side effect only).");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag, deps);

        var selected = new List<WbeObject>();
        foreach (var o in req.Objects!) if (o.Selected) selected.Add(o);
        if (selected.Count == 0) errors.Add("NO_SELECTED_OBJECT: 선택 객체 없음 — 무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag, deps);

        string outputFilePlan = $"WBLOCK_ENTITY output={req.OutputPath} profile={req.DwgProfile} base=({req.BasePointX},{req.BasePointY}) frame={req.BaseFrame} unit={req.Unit} objects={selected.Count}";
        foreach (var o in selected)
            deps.Add($"DEPENDENCY {o.Id}({o.Kind}): layer/block/style/text-style/dim-style 참조 수집(재삽입 시 복원 필요).");
        string reinsertion = $"REINSERTION base=({req.BasePointX},{req.BasePointY}) frame={req.BaseFrame} unit={req.Unit} — 재삽입 기준점/프레임/단위 명시·의존성 복원.";

        bool sourceEffect = req.Mode == WbeMode.SourceEffect;
        steps.Add($"선택 객체 {selected.Count}개 → 기준점 ({req.BasePointX},{req.BasePointY}) 프레임 {req.BaseFrame}/단위 {req.Unit} → WBLOCK-ENTITY 파일 계획(output DWG first) → 별도 CAD effect.");
        steps.Add("파일 커밋과 CAD 변경 별개 · 파일 성공 후 도면 실패 상태 보존(파일 OK·도면 FAIL 별도 receipt) · output DWG first.");
        if (sourceEffect)
            steps.Add($"SOURCE_EFFECT 별도 명시 원본 정책 {req.SourcePolicy} — separate explicit source-side effect only(암묵 원본 변경 금지).");
        else
            steps.Add("EXPORT 모드 — output DWG만·source-side effect 없음(별도 SOURCE_EFFECT 명시 시에만).");
        steps.Add("출력 파일 계획 · 의존성+재삽입 정보 · 기하/업무/표시 공차 구분 · 값 미확정 계약 검토.");

        diag.Add("WBLOCK_ENTITY_HOST_TRANSACTION=UNRESOLVED: 실 WBLOCK-ENTITY 호스트 transaction/의존성 해석 미검증(계획 보고).");
        diag.Add("TOLERANCE_VALUE_UNDETERMINED=REVIEW: 값 미확정 시 해당 계산/표시 계약 검토 필요(기하/업무/표시 공차 구분).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-183 wBlockEntity PROVENANCE]");
        sb.AppendLine("selected_objects=" + selected.Count);
        sb.AppendLine("base_point_frame_unit_explicit=TRUE");
        sb.AppendLine("wblock_entity_file_plan=TRUE");
        sb.AppendLine("separate_cad_effect=TRUE");
        sb.AppendLine("file_commit_and_cad_change_separate=TRUE");
        sb.AppendLine("file_success_then_drawing_fail_state_preserved=TRUE");
        sb.AppendLine("output_dwg_first=TRUE");
        sb.AppendLine("separate_explicit_source_side_effect_only=TRUE");
        sb.AppendLine("output_file_plan_dependency_reinsertion_info=TRUE");
        sb.AppendLine("geometry_business_display_tolerance_distinct=TRUE");
        sb.AppendLine("reuse=TECH-WBLOCK-ENTITY-001");
        sb.AppendLine("wblock_entity_host_transaction_dependency=UNRESOLVED tolerance_undetermined=REVIEW");
        var receipt = "[G-183 wBlockEntity RECEIPT]\noutput_file_plan=" + outputFilePlan + "\nfile_commit=SEPARATE\ncad_change=SEPARATE\nfile_success_drawing_fail=PRESERVED\nsource_effect=" + (sourceEffect ? req.SourcePolicy : "NONE") + "\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_EXPORT";
        return new WbeResult(steps, errors, outputFilePlan, deps, reinsertion, true, true, true, sourceEffect, diag, sb.ToString(), receipt);
    }

    private static WbeResult Refused(List<string> steps, List<string> errors, List<string> diag, List<string> deps)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(output DWG 없음·source-side effect 없음).");
        return new WbeResult(steps, errors, "", deps, "", true, true, true, false, diag, "", "result=REFUSED no_change=TRUE");
    }
}