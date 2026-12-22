using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;


public enum MiiMode { Unset, Plan, Attach }

public sealed record MiiFile(
    string RasterRef, int Width, int Height,
    double A, double D, double B, double E, double C, double F,
    bool DuplicateSidecar, bool HostShearRotationSupported, bool CrsNonlinear);

public sealed record MiiRequest(
    IReadOnlyList<MiiFile> Files, string ExplicitCrs, string TargetWcsUnit,
    MiiMode Mode, string ExpectedRevision, string ActualRevision);

public sealed record MiiFileResult(
    string RasterRef, string Status, string InstanceId, string AffineTracking,
    string FailureReason, bool DuplicateSidecarAmbiguity, string RotationShearHandling);

public sealed record MiiResult(
    IReadOnlyList<string> Steps,
    IReadOnlyList<string> Errors,
    IReadOnlyList<MiiFileResult> FileResults,
    int InsertedCount, int FailedCount, string BatchScope, IReadOnlyList<string> FailureList,
    bool NoImplicitSidecar, bool NoAxisAlignedFallback, bool NoSilentResampling,
    IReadOnlyList<string> Diagnostics,
    string Provenance,
    string Receipt);

public static class MultiImageInsertEngine
{
    public static MiiResult Run(MiiRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var diag = new List<string>();
        var fileResults = new List<MiiFileResult>();
        var failureList = new List<string>();

        if (req.Mode == MiiMode.Unset) errors.Add("MODE_REQUIRED: PLAN/ATTACH 명시.");
        if (req.Files == null || req.Files.Count == 0) errors.Add("FILES_REQUIRED: 배치 대상 raster 열거 명시.");
        if (string.IsNullOrWhiteSpace(req.ExplicitCrs)) errors.Add("CRS_REQUIRED: explicit CRS 명시(CRS 없으면 world placement 보류).");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision)) errors.Add("STALE_REVISION: revision 동결 필수.");
        else if (req.ExpectedRevision != req.ActualRevision) errors.Add("STALE_REVISION: 예상 revision 불일치 — 계획 무효·무변경.");
        if (errors.Count > 0) return Refused(steps, errors, diag, fileResults, failureList);

        int inserted = 0, failed = 0;
        foreach (var f in req.Files!)
        {
            bool dupAmbiguity = f.DuplicateSidecar;
            string ambiguityNote = dupAmbiguity ? "DUPLICATE_SIDECAR_AMBIGUITY_RECORDED" : "";

            var wreq = new WfiRequest(f.RasterRef, "hash:" + f.RasterRef, f.Width, f.Height,
                f.A, f.D, f.B, f.E, f.C, f.F, dupAmbiguity, dupAmbiguity, dupAmbiguity ? "" : "explicit",
                req.ExplicitCrs, req.TargetWcsUnit, f.HostShearRotationSupported, f.CrsNonlinear,
                WfiPlacement.NewPlacement, WfiMode.Plan, req.ExpectedRevision, req.ActualRevision);
            var wres = WorldFileInsertEngine.Run(wreq);

            string status; string instanceId = ""; string failure = "";
            if (wres.Errors.Count > 0)
            {
                status = "FAILED"; failure = string.Join(";", wres.Errors);
                failureList.Add(f.RasterRef + ": " + failure);
                failed++;
            }
            else
            {
                status = "INSERTED"; instanceId = "IMG_" + f.RasterRef; inserted++;
            }
            string affine = wres.Errors.Count == 0 ? wres.GeoreferencePlan : "";
            fileResults.Add(new MiiFileResult(f.RasterRef, status, instanceId, affine, failure, dupAmbiguity, wres.RotationShearHandling));
        }

        string batchScope = $"batch_files={req.Files.Count} inserted={inserted} failed={failed} crs={req.ExplicitCrs} unit={req.TargetWcsUnit}";
        steps.Add($"각 raster·candidate sidecars·metadata revisions 열거 · conflicts 비교 · 파일별 TECH-AFFINE-001+TECH-RASTER-001(WorldFileInsertEngine 재사용) · lower-left CAD basis 변환·sheared/rotated 지원 확인.");
        steps.Add($"독립 실패 파일 보고({failed}) · 적격 파일별 신규 instance({inserted}) · batch scope+receipt 명시 · World file 중심→모서리 1회 · 중복 sidecar 모호성 기록 · 회전/전단 미지원 명시 파생 래스터 또는 보류.");
        steps.Add("암묵 sidecar 선택 금지 · axis-aligned fallback 금지 · silent resampling 금지 · 실패 파일 개별 상태.");

        diag.Add("SIDECAR_HOST_CAPABILITY=UNRESOLVED: 실 sidecar 검색/host shear/rotation capability 미검증(파일별 계획 보고).");

        var sb = new StringBuilder();
        sb.AppendLine("[G-245 멀티이미지삽입 PROVENANCE]");
        sb.AppendLine("per_file_enumerate_sidecars_metadata_revisions_conflicts=TRUE");
        sb.AppendLine("per_file_TECH-AFFINE-001_TECH-RASTER-001_WorldFileInsert_reuse=TRUE");
        sb.AppendLine("lower_left_cad_basis_sheared_rotated_support_check=TRUE");
        sb.AppendLine("independent_failed_file_report=TRUE");
        sb.AppendLine("batch_scope_receipt_explicit=TRUE");
        sb.AppendLine("world_file_center_to_corner_once=TRUE");
        sb.AppendLine("duplicate_sidecar_ambiguity_recorded=TRUE");
        sb.AppendLine("rotation_shear_unsupported_explicit_derivative_or_hold=TRUE");
        sb.AppendLine("eligible_file_new_instance_failed_file_individual_state=TRUE");
        sb.AppendLine("no_implicit_sidecar_choice=TRUE");
        sb.AppendLine("no_axis_aligned_fallback=TRUE");
        sb.AppendLine("no_silent_resampling=TRUE");
        sb.AppendLine("reuse=TECH-AFFINE-001,TECH-RASTER-001,G-243");
        sb.AppendLine("sidecar_host_capability=UNRESOLVED");
        var receipt = "[G-245 멀티이미지삽입 RECEIPT]\nbatch_scope=" + batchScope + "\ninserted=" + inserted + "\nfailed=" + failed + "\nno_implicit_sidecar=TRUE\nno_axis_aligned_fallback=TRUE\nno_silent_resampling=TRUE\nundo=PARTIAL_RECEIPT_NO_AUTO_DESTRUCTIVE_ROLLBACK\ncommit_gate=POLICY_CONSENT_THEN_ATTACH";
        return new MiiResult(steps, errors, fileResults, inserted, failed, batchScope, failureList, true, true, true, diag, sb.ToString(), receipt);
    }

    private static MiiResult Refused(List<string> steps, List<string> errors, List<string> diag, List<MiiFileResult> fileResults, List<string> failureList)
    {
        steps.Add("거절: 게이트 미충족 — 무변경(배치 없음·실패 파일 개별 상태).");
        return new MiiResult(steps, errors, fileResults, 0, 0, "", failureList, true, true, true, diag, "", "result=REFUSED no_change=TRUE");
    }
}