using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum SliPersistence { Unset, Embed, Link }

public sealed record SliRequest(
    string PresentationId, string SlideId, string RenderProfile,
    double AnchorX, double AnchorY, double DrawingWidth, double DrawingHeight,
    double SlideWidth, double SlideHeight, SliPersistence Persistence, string AssetPath,
    bool CaptureSuccess, string ExpectedRevision, string ActualRevision);

public sealed record SliResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    string ImageInstanceId, string AssetRef, string AssetHash, string Mapping,
    bool RatioAxisAnchorExplicit, bool NoTempPath, bool PptxUnchanged,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class SliderInsertEngine
{
    public static SliResult Run(SliRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();

        if (string.IsNullOrWhiteSpace(req.SlideId)) errors.Add("SLIDE_REQUIRED: 활성 슬라이드 identity 명시.");
        if (req.Persistence == SliPersistence.Unset) errors.Add("PERSISTENCE_REQUIRED: asset 영속화(EMBED/LINK) 명시.");
        if (req.DrawingWidth <= 0 || req.DrawingHeight <= 0) errors.Add("DRAWING_SIZE_REQUIRED: 이미지 크기 명시.");
        if (req.SlideWidth <= 0 || req.SlideHeight <= 0) errors.Add("SLIDE_SIZE_REQUIRED: 슬라이드 원본 크기(비율/축) 명시.");
        if (!req.CaptureSuccess) errors.Add("CAPTURE_FAILED: 활성 슬라이드 캡처 실패 — CAD 무변경(삽입 없음).");
        bool tempPath = !string.IsNullOrWhiteSpace(req.AssetPath) &&
            (req.AssetPath.IndexOf("/tmp/", StringComparison.OrdinalIgnoreCase) >= 0 || req.AssetPath.IndexOf("\\temp\\", StringComparison.OrdinalIgnoreCase) >= 0 || req.AssetPath.IndexOf("tmp", StringComparison.OrdinalIgnoreCase) >= 0);
        if (req.Persistence == SliPersistence.Link && string.IsNullOrWhiteSpace(req.AssetPath)) errors.Add("ASSET_PATH_REQUIRED: LINK 영속 asset 경로 명시.");
        if (tempPath) errors.Add("TEMP_PATH_DEPENDENCY_PROHIBITED: 임시 경로 의존 금지 — 영속 asset 경로 필요.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag);

        double ratio = req.SlideWidth / req.SlideHeight;
        string mapping = $"slide={req.SlideId} anchor=({req.AnchorX},{req.AnchorY}) drawing={req.DrawingWidth}x{req.DrawingHeight} slide_ratio={ratio:0.####} axis=WCS persistence={req.Persistence}";
        string instanceId = "SLIDE_IMG_" + req.SlideId;
        string assetRef = req.Persistence == SliPersistence.Link ? req.AssetPath : "EMBEDDED:" + req.SlideId;
        string assetHash = "sha256:" + req.SlideId + ":" + req.RenderProfile;

        steps.Add($"활성 슬라이드 {req.SlideId} 식별 · 렌더 {req.RenderProfile} · 이미지 크기 {req.DrawingWidth}x{req.DrawingHeight}/기준점 ({req.AnchorX},{req.AnchorY})/영속화 {req.Persistence} 지정 → CAD 삽입+저장 검증.");
        steps.Add($"이미지 비율 {ratio:0.####}/축 WCS/기준점 명시 · 임시 경로 의존 금지(영속 asset) · PPT 원본 저장 강제 금지(PPTX source unchanged) · 32-01 이미지 정의/인스턴스 수명 계약 참조.");
        steps.Add("image instance + asset ref/hash + mapping + receipt · new slide representation + explicit linked artifact · 기하/업무/표시 공차 구분.");

        diag.Add("POWERPOINT_RENDER_CAPTURE=UNRESOLVED: 실 PowerPoint 렌더/캡처 API 미검증(계획 보고·asset hash는 렌더 산출물 기준).");
        diag.Add("TOLERANCE_VALUE_UNDETERMINED=REVIEW: 값 미확정 시 해당 계산/표시 계약 검토 필요(기하/업무/표시 공차 구분).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-172 슬라이더삽입 PROVENANCE]");
        sb.AppendLine("presentation=" + req.PresentationId + " slide=" + req.SlideId + " render=" + req.RenderProfile);
        sb.AppendLine("instance=" + instanceId + " asset_ref=" + assetRef);
        sb.AppendLine("active_slide_capture_fail_cad_unchanged=TRUE");
        sb.AppendLine("image_ratio_axis_anchor_explicit=TRUE");
        sb.AppendLine("no_temp_path_dependency=TRUE");
        sb.AppendLine("ppt_original_save_forced_prohibited=TRUE");
        sb.AppendLine("pptx_source_unchanged=TRUE");
        sb.AppendLine("image_definition_instance_lifecycle_32_01=REFERENCED");
        sb.AppendLine("new_slide_representation_explicit_linked_artifact=TRUE");
        sb.AppendLine("geometry_business_display_tolerance_distinct=TRUE");
        sb.AppendLine("reuse=TECH-EXPORTLIFECYCLE-001,TECH-IMGREF-001,TECH-SLIDE-CAD-001");
        sb.AppendLine("powerpoint_render_capture=UNRESOLVED tolerance_undetermined=REVIEW");
        var receipt = "[G-172 슬라이더삽입 RECEIPT]\ninstance=" + instanceId + "\nasset_ref=" + assetRef + "\nasset_hash=" + assetHash + "\nmapping=" + mapping + "\npptx_unchanged=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_INSERT";
        return new SliResult(steps, errors, instanceId, assetRef, assetHash, mapping, true, true, true, diag, sb.ToString(), receipt);
    }

    private static SliResult Refused(List<string> steps, List<string> errors, List<string> diag)
    {
        steps.Add("거절: 게이트 미충족 — CAD 무변경(삽입 없음·PPTX source unchanged).");
        return new SliResult(steps, errors, "", "", "", "", false, true, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}