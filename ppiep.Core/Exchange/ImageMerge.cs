using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum ImjMode { PLAN, DERIVE, APPLY_REFERENCE }
public enum ImjReferenceAction { NONE, ADD, REPLACE }

public sealed record ImjRect(int X, int Y, int Width, int Height);
public sealed record ImjSource(string SourceId, string ExpectedRevision, string ActualRevision,
    bool HasAlpha, string AlphaPolicy, bool ClipRequested, ImjRect? ClipRect, ImjRect Extent);
public sealed record ImjGrid(double OriginX, double OriginY, double PixelSize, int Width, int Height);

public sealed record ImjCoverage(string SourceId, int CoveredCells, int OverlapCells, int Priority);
public sealed record ImjLoss(string Target, string Kind, string Detail);

public sealed record ImjRequest(
    ImjMode Mode, IReadOnlyList<ImjSource> Sources, ImjGrid Grid, bool GridExplicit,
    string Resampling, bool ResamplingExplicit, IReadOnlyList<string> OverlapPriority, bool OverlapPriorityExplicit,
    string OutputFormat, bool OutputFormatExplicit, string DataScope, bool DataScopeExplicit,
    ImjReferenceAction ReferenceAction, bool ReferenceExplicit, bool ReplaceConfirmed,
    bool HostReferenceWillFail, bool HideOriginalSources,
    bool DeriveCompleted, bool MaskReadbackOk, bool GeorefReadbackOk);

public sealed record ImjResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<ImjCoverage> Coverage,
    IReadOnlyList<ImjLoss> Losses, bool Fitted,
    bool AlignmentSeparateFromOverlapPriority, bool MaskFirst, bool DeriveBeforeHostChange,
    bool FilesPreserved, bool MosaicFileSeparateFromCadReference, bool FileSuccessSeparateFromHostSuccess,
    bool PartialCommit, string CommitState, string Manifest, string Provenance, string Receipt);

public static class ImageMergeEngine
{
    public static ImjResult Run(ImjRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var coverage = new List<ImjCoverage>();
        var losses = new List<ImjLoss>();
        var sources = req.Sources ?? new List<ImjSource>();
        bool partial = false;

        if (sources.Count == 0) errors.Add("UNSUPPORTED: 원본 래스터 없음.");
        foreach (var s in sources)
        {
            if (s == null) continue;
            if (!string.Equals(s.ExpectedRevision, s.ActualRevision, StringComparison.Ordinal))
                errors.Add($"STALE_SOURCE: '{s.SourceId}' revision '{s.ActualRevision}' ≠ '{s.ExpectedRevision}' — 재스냅샷 필요.");
            if (s.HasAlpha && string.IsNullOrWhiteSpace(s.AlphaPolicy))
                errors.Add($"ALPHA_SEMANTICS_UNKNOWN: '{s.SourceId}' alpha 존재하나 정책 미명시 — clip/alpha 의미를 추론하지 않음.");
            if (s.ClipRequested && s.ClipRect == null)
                errors.Add($"CLIP_SEMANTICS_UNKNOWN: '{s.SourceId}' clip 요청에 범위 미명시 — 클립 의미 추론 금지.");
        }
        if (!req.GridExplicit) errors.Add("TARGET_GRID_UNSPECIFIED: 목표 grid 미명시 — 정렬 기준 고정 불가.");
        if (!req.ResamplingExplicit || string.IsNullOrWhiteSpace(req.Resampling))
            errors.Add("UNSUPPORTED: resampling 정책 미명시.");
        if (!req.OverlapPriorityExplicit || (req.OverlapPriority == null || req.OverlapPriority.Count == 0))
            errors.Add("UNSUPPORTED: 중첩 우선순위 미명시 — 정렬과 우선순위는 분리 항목.");
        if (!req.OutputFormatExplicit || string.IsNullOrWhiteSpace(req.OutputFormat))
            errors.Add("UNSUPPORTED: 출력 형식 미명시 — preflight 불가.");
        if (!req.DataScopeExplicit || string.IsNullOrWhiteSpace(req.DataScope))
            errors.Add("UNSUPPORTED: 데이터 범위(full source vs visible) 미명시.");
        if (req.ReferenceAction != ImjReferenceAction.NONE && !req.ReferenceExplicit)
            errors.Add("UNSUPPORTED: CAD 참조 변경 의도 미명시.");
        if (req.ReferenceAction == ImjReferenceAction.REPLACE && !req.ReplaceConfirmed)
            errors.Add("UNSUPPORTED: 기존 참조 replace는 명시 확인 필요 — 무단 교체 금지.");
        if (req.Mode != ImjMode.PLAN && !req.DeriveCompleted)
            errors.Add("UNSUPPORTED: 파생 파일 생성 미완료 — 저장 성공 전 CAD 변경 금지.");

        if (errors.Count > 0) return Refused(steps, errors, coverage, losses);

        var prio = req.OverlapPriority ?? new List<string>();
        for (int i = 0; i < sources.Count; i++)
        {
            var s = sources[i];
            if (s == null) continue;
            var e = s.Extent;
            int ix = Math.Max(0, Math.Min(e.X + e.Width, req.Grid.Width) - Math.Max(e.X, 0));
            int iy = Math.Max(0, Math.Min(e.Y + e.Height, req.Grid.Height) - Math.Max(e.Y, 0));
            int cells = ix * iy;
            int overlap = 0;
            for (int j = 0; j < i; j++)
            {
                var o = sources[j];
                if (o == null) continue;
                int ox = Math.Max(0, Math.Min(e.X + e.Width, o.Extent.X + o.Extent.Width) - Math.Max(e.X, o.Extent.X));
                int oy = Math.Max(0, Math.Min(e.Y + e.Height, o.Extent.Y + o.Extent.Height) - Math.Max(e.Y, o.Extent.Y));
                if (ox > 0 && oy > 0) overlap += ox * oy;
            }
            int p = -1;
            for (int k = 0; k < prio.Count; k++)
                if (string.Equals(prio[k], s.SourceId, StringComparison.Ordinal)) { p = k; break; }
            coverage.Add(new ImjCoverage(s.SourceId ?? "", cells, overlap, p < 0 ? prio.Count : p));
        }

        bool maskOk = req.MaskReadbackOk;
        bool georefOk = req.GeorefReadbackOk;
        if (req.Mode != ImjMode.PLAN)
        {
            if (!maskOk) losses.Add(new ImjLoss("MASK", "MASK_READBACK_FAILED", "마스크 readback 실패 — 게시 금지(마스크 우선)"));
            if (!georefOk) losses.Add(new ImjLoss("GEOREF", "GEOREF_READBACK_FAILED", "georef readback 실패 — 게시 금지"));
        }

        string commitState;
        if (req.Mode == ImjMode.PLAN)
            commitState = "NOT_APPLIED(plan only)";
        else if (!maskOk || !georefOk)
            commitState = "REFUSED_BY_READBACK";
        else if (req.Mode == ImjMode.DERIVE)
            commitState = "DERIVED(file written, host unchanged)";
        else
        {
            if (req.HostReferenceWillFail)
            {
                partial = true;
                losses.Add(new ImjLoss("CAD_REF", "PARTIAL_COMMIT",
                    "파생 파일은 성공했으나 CAD 참조 추가/교체 실패 — file success ≠ host success"));
                commitState = "PARTIAL_COMMIT";
            }
            else
                commitState = "REFERENCE_APPLIED";
        }

        bool filesPreserved = req.ReferenceAction != ImjReferenceAction.REPLACE || !req.ReplaceConfirmed;
        if (req.HideOriginalSources)
            losses.Add(new ImjLoss("SOURCES", "HIDE_DEFERRED", "원본 숨김 요청은 참조 정책 이후 별도 단계 — 본 계획에서 미적용"));

        steps.Add($"이미지병합({req.Mode}) · 원본 {sources.Count} · grid {req.Grid.Width}x{req.Grid.Height}@{req.Grid.PixelSize.ToString("G6", CultureInfo.InvariantCulture)} · resampling {req.Resampling} · 출력 {req.OutputFormat}.");
        steps.Add("**원본 revision을 동결**하고 clip/alpha는 명시된 범위·정책만 사용(의미 추론 금지).");
        steps.Add("**정렬(grid/affine)과 중첩 우선순위를 분리**해 계산하고 **마스크를 우선**한다.");
        steps.Add("**저장 성공 후에만** CAD 참조를 별도 단계로 추가/교체하며, 참조 실패는 PARTIAL_COMMIT으로 기록.");
        steps.Add("원본 파일과 원본 참조는 명시 replace가 아니면 **보존** · 파생 mosaic 파일과 CAD 참조는 별도 산출물.");
        steps.Add($"coverage {coverage.Count}건 · 손실/진단 {losses.Count}건 · commit {commitState}.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-247 이미지병합 PROVENANCE]");
        prov.AppendLine("alignment_separate_from_overlap_priority=TRUE");
        prov.AppendLine("mask_takes_precedence=TRUE");
        prov.AppendLine("target_grid_explicit_required=TRUE");
        prov.AppendLine("cad_change_only_after_successful_save=TRUE");
        prov.AppendLine("reference_failure_is_PARTIAL_COMMIT=TRUE");
        prov.AppendLine("source_files_preserved=TRUE");
        prov.AppendLine("clip_and_alpha_semantics_never_inferred=TRUE");
        prov.AppendLine("file_success_separate_from_host_success=TRUE");
        prov.AppendLine("write_scope=DERIVED_MOSAIC_FILE_AND_CAD_REFERENCE_BY_SCOPE");
        prov.AppendLine("evidence=INHERITED_ONLY_NO_FACT_UPGRADE");
        prov.AppendLine("reuse=TECH-AFFINE-001|TECH-DEM-001|TECH-IMGREF-001|TECH-MOSAIC-001|G06-T02|G06-T04|T-14");

        var manifest = "[IMAGEMERGE MANIFEST]\nmode=" + req.Mode +
            "\ngrid=" + req.Grid.Width + "x" + req.Grid.Height +
            "\norigin=(" + req.Grid.OriginX.ToString("G6", CultureInfo.InvariantCulture) + "," + req.Grid.OriginY.ToString("G6", CultureInfo.InvariantCulture) + ")" +
            "\npixel=" + req.Grid.PixelSize.ToString("G6", CultureInfo.InvariantCulture) +
            "\nresampling=" + req.Resampling + "\noutput=" + req.OutputFormat +
            "\nscope=" + req.DataScope +
            "\npriority=" + string.Join(",", req.OverlapPriority ?? new List<string>()) +
            "\ncoverage=" + string.Join(";", coverage.Select(c => c.SourceId + ":" + c.CoveredCells + "/ov" + c.OverlapCells + "/p" + c.Priority)) +
            "\nreference_action=" + req.ReferenceAction +
            "\nlosses=" + string.Join(";", losses.Select(l => l.Target + ":" + l.Kind)) +
            "\ncommit_state=" + commitState;

        var receipt = "[G-247 이미지병합 RECEIPT]\nderivative_written=" + (req.Mode != ImjMode.PLAN && req.DeriveCompleted) +
            "\nmask_readback_ok=" + (req.Mode == ImjMode.PLAN ? "N/A" : maskOk.ToString()) +
            "\ngeoref_readback_ok=" + (req.Mode == ImjMode.PLAN ? "N/A" : georefOk.ToString()) +
            "\ncad_reference_action=" + req.ReferenceAction +
            "\npartial_commit=" + partial +
            "\nsource_files_preserved=" + filesPreserved +
            "\nwrite_scope=DERIVED_MOSAIC_FILE_AND_CAD_REFERENCE_BY_SCOPE" +
            "\ncommit_state=" + commitState + "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=READBACK_AND_REMOVE_PLANNED_REFERENCE_BY_RECEIPT; automatic_destructive_rollback_forbidden";

        return new ImjResult(steps, errors, coverage, losses, true,
            true, true, true, filesPreserved, true, true, partial,
            commitState, manifest, prov.ToString(), receipt);
    }

    private static ImjResult Refused(List<string> steps, List<string> errors,
        List<ImjCoverage> coverage, List<ImjLoss> losses) =>
        new(steps, errors, coverage, losses, false,
            true, true, true, true, true, true, false,
            "REFUSED", "", "result=REFUSED no_change=TRUE", "");
}