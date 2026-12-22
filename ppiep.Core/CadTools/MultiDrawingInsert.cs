using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum MdiFormat { DWG, DXF }
public enum MdiMode { INSERT, XREF }
public enum MdiDuplicatePolicy { REJECT, SKIP, ALLOW_RENAMED }
public enum MdiUnitPolicy { ASSUME_SAME_UNIT, EXPLICIT_SCALE }

public sealed record MdiFile(
    string Path, MdiFormat Format, string UnitText, MdiMode Mode,
    OdrPoint BasePoint, string Checksum, double ScaleToTarget,
    IReadOnlyList<string> BlockDefinitions, IReadOnlyList<string> XrefDependencies);

public sealed record MdiConflict(string Kind, string Detail, bool Resolved);

public sealed record MdiFilePlan(
    string Path, MdiFormat Format, MdiMode Mode, string DefinitionName, double AppliedScale,
    string Status, string Note);

public sealed record MdiRequest(
    string ExpectedTargetRevision, string ActualTargetRevision, string TargetDrawingRef,
    IReadOnlyList<MdiFile> Files, OdrPoint InsertionOffset, double InsertionRotationDeg,
    MdiUnitPolicy UnitPolicy, MdiDuplicatePolicy DuplicatePolicy);

public sealed record MdiResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<MdiFilePlan> FilePlans,
    IReadOnlyList<MdiConflict> Conflicts, int InsertCount, int XrefCount, int SkippedCount,
    bool SourceFilesReadOnly, bool XrefSeparatedFromInsert, bool DuplicatePolicyExplicit, bool TargetOnlyWrites,
    string Manifest, string Provenance, string Receipt);

public static class MultiDrawingInsertEngine
{
    private static readonly HashSet<string> KnownUnits = new(StringComparer.OrdinalIgnoreCase) { "mm", "m", "cm", "inch", "ft" };

    public static MdiResult Run(MdiRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var plans = new List<MdiFilePlan>();
        var conflicts = new List<MdiConflict>();
        var files = req.Files ?? new List<MdiFile>();

        if (string.IsNullOrWhiteSpace(req.ExpectedTargetRevision) || req.ExpectedTargetRevision != req.ActualTargetRevision)
            errors.Add($"STALE_REVISION: target drawing revision '{req.ActualTargetRevision}' ≠ expected '{req.ExpectedTargetRevision}' — 재선택.");
        if (string.IsNullOrWhiteSpace(req.TargetDrawingRef)) errors.Add("STALE_REVISION: 대상 도면 참조 없음.");
        if (files.Count == 0) errors.Add("UNSUPPORTED: 삽입 대상 파일 없음.");

        foreach (var f in files)
        {
            if (string.IsNullOrWhiteSpace(f.Path)) errors.Add("UNSUPPORTED: 파일 경로 없는 항목 — 대상 특정 불가.");
            if (f.Mode == MdiMode.XREF && f.Format == MdiFormat.DXF)
                errors.Add($"UNSUPPORTED: '{f.Path}' DXF는 Xref 모드 미지원 — 삽입(INSERT)으로만 가능(추정 금지).");
            if (string.IsNullOrWhiteSpace(f.UnitText) || !KnownUnits.Contains(f.UnitText.Trim()))
                errors.Add($"UNSUPPORTED_UNIT: '{f.Path}' 단위 '{f.UnitText}' 미지원(mm/m/cm/inch/ft만).");
            if (req.UnitPolicy == MdiUnitPolicy.EXPLICIT_SCALE && (f.ScaleToTarget <= 0 || double.IsNaN(f.ScaleToTarget)))
                errors.Add($"UNSUPPORTED: EXPLICIT_SCALE 정책인데 '{f.Path}' 배율 미지정/비양수.");
        }

        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var seenChecks = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var duplicates = new List<MdiFile>();
        foreach (var f in files)
        {
            bool dup = !seenPaths.Add(f.Path ?? "") || (!string.IsNullOrWhiteSpace(f.Checksum) && !seenChecks.Add(f.Checksum));
            if (dup) duplicates.Add(f);
        }
        if (duplicates.Count > 0 && req.DuplicatePolicy == MdiDuplicatePolicy.REJECT)
            errors.Add($"DUPLICATE_FILE: 동일 파일 {duplicates.Count}건 반복 — 명시 정책 REJECT(중복 삽입 금지).");

        var defGroups = files.Where(f => f.BlockDefinitions != null)
            .SelectMany(f => f.BlockDefinitions!.Select(d => new { Name = d, File = f }))
            .GroupBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Select(x => x.File.Checksum).Distinct(StringComparer.OrdinalIgnoreCase).Count() > 1)
            .ToList();
        foreach (var g in defGroups)
        {
            bool resolvable = req.DuplicatePolicy == MdiDuplicatePolicy.ALLOW_RENAMED;
            conflicts.Add(new MdiConflict("DEFINITION_NAME_CONFLICT",
                $"정의 '{g.Key}'가 서로 다른 checksum 파일 {g.Count()}건에서 정의됨", resolvable));
            if (!resolvable)
                errors.Add($"CONFLICT_UNRESOLVED: 정의 '{g.Key}' 이름 충돌 — ALLOW_RENAMED 정책 필요(조용한 덮어쓰기 금지).");
        }

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(revision·형식/모드·단위/배율·중복/충돌 정책 확인).");
            return Refused(steps, errors, plans, conflicts);
        }

        int insert = 0, xref = 0, skipped = 0;
        var seenForPlan = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var f in files)
        {
            string path = f.Path ?? "";
            bool dup = !seenForPlan.Add(path + "#" + (f.Checksum ?? ""));
            if (dup && req.DuplicatePolicy == MdiDuplicatePolicy.SKIP)
            {
                plans.Add(new MdiFilePlan(path, f.Format, f.Mode, "", 1, "SKIPPED", "중복(SKIP 정책) — 삽입하지 않음"));
                skipped++;
                continue;
            }
            string defName = path;
            if (dup && req.DuplicatePolicy == MdiDuplicatePolicy.ALLOW_RENAMED)
                defName = path + "_R" + plans.Count.ToString(CultureInfo.InvariantCulture);
            double scale = req.UnitPolicy == MdiUnitPolicy.EXPLICIT_SCALE ? f.ScaleToTarget : 1.0;
            string modeLabel = f.Mode == MdiMode.XREF ? "XREF" : "INSERT";
            plans.Add(new MdiFilePlan(path, f.Format, f.Mode, defName, scale, "PLANNED",
                $"모드 {modeLabel} · 단위 {f.UnitText} · 배율 {scale:G4} · 기준점 ({f.BasePoint.X:F3},{f.BasePoint.Y:F3})"));
            if (f.Mode == MdiMode.XREF) xref++; else insert++;
        }

        steps.Add($"멀티도면삽입(INSERT) · 대상 '{req.TargetDrawingRef}' · 파일 {files.Count} · INSERT {insert} / XREF {xref} / SKIP {skipped}.");
        steps.Add($"변환: 오프셋 ({req.InsertionOffset.X:F3},{req.InsertionOffset.Y:F3},{req.InsertionOffset.Z:F3}) · 회전 {req.InsertionRotationDeg:F3}도 · 단위 정책 {req.UnitPolicy} · 중복 정책 {req.DuplicatePolicy}.");
        steps.Add($"정의/ID map {plans.Count(p => p.Status == "PLANNED")}건 · 충돌 {conflicts.Count}건(해결 {conflicts.Count(c => c.Resolved)}).");
        steps.Add("Xref와 삽입 모드 분리 기록 · 원본 파일 read-only · 대상 도면에는 import 정의/인스턴스만 기록.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-129 멀티도면삽입 PROVENANCE]");
        prov.AppendLine("duplicate_policy_explicit=TRUE");
        prov.AppendLine("xref_and_insert_distinguished=TRUE");
        prov.AppendLine("source_files_read_only=TRUE");
        prov.AppendLine("target_drawing_only_writes=TRUE");
        prov.AppendLine("conflict_resolution_not_silent=TRUE");
        prov.AppendLine("reuse=TECH-DWGIMPORT-001|TECH-FILE-001|TECH-GEO-002|TECH-HOST-001|TECH-UNIT-001");
        prov.AppendLine("contract_body=ABSENT(02_CONTRACTS_349/G-129.md 로컬 미존재)");

        var manifest = "[MULTIDRAWINGINSERT MANIFEST]\ntarget=" + req.TargetDrawingRef +
            "\nfiles=" + files.Count + "\ninsert=" + insert + "\nxref=" + xref + "\nskipped=" + skipped +
            "\nunit_policy=" + req.UnitPolicy + "\nduplicate_policy=" + req.DuplicatePolicy +
            "\noffset=(" + req.InsertionOffset.X.ToString("F3", CultureInfo.InvariantCulture) + "," +
            req.InsertionOffset.Y.ToString("F3", CultureInfo.InvariantCulture) + "," +
            req.InsertionOffset.Z.ToString("F3", CultureInfo.InvariantCulture) + ")" +
            "\nrotation=" + req.InsertionRotationDeg.ToString("F3", CultureInfo.InvariantCulture) +
            "\nconflicts=" + conflicts.Count;

        var receipt = "[G-129 멀티도면삽입 RECEIPT]\nplanned_files=" + plans.Count(p => p.Status == "PLANNED") +
            "\nwrite_scope=TARGET_IMPORTED_DEFINITIONS_AND_INSTANCES_ONLY\nsource_files_readonly=TRUE" +
            "\nxref_separated=TRUE\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_INSERT";

        return new MdiResult(steps, errors, plans, conflicts, insert, xref, skipped, true, true, true, true,
            manifest, prov.ToString(), receipt);
    }

    private static MdiResult Refused(List<string> steps, List<string> errors, List<MdiFilePlan> plans, List<MdiConflict> conflicts) =>
        new(steps, errors, plans, conflicts, 0, 0, 0, true, true, true, true,
            "", "result=REFUSED no_change=TRUE", "");
}