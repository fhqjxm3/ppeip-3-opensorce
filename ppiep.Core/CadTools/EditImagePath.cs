using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum ImMode { PLAN, RELINK_DEFINITION, COPY_ON_WRITE_INSTANCE, EXPLICIT_FILE_MOVE }
public enum ImScope { ALL_INSTANCES, SELECTED_INSTANCES }

public sealed record ImFileFacts(string Path, bool Exists, string Hash, int WidthPx, int HeightPx, bool GeorefCompatible);
public sealed record ImInstance(string InstanceId, string DefinitionId, string LiteralPath);
public sealed record ImDefinition(string DefinitionId, string ImageName, string LiteralPath);

public sealed record ImChange(string Kind, string Target, string LiteralBefore, string LiteralAfter,
    string ResolvedBefore, string ResolvedAfter, string Lineage);
public sealed record ImFileOp(string Kind, string FromPath, string ToPath, bool RequiresSeparateTask, string Detail);
public sealed record ImDiagnostic(string Target, string Kind, string Detail);

public sealed record ImRequest(
    string ExpectedRevision, string ActualRevision, string DrawingBasePath,
    IReadOnlyList<ImDefinition> Definitions, IReadOnlyList<ImInstance> Instances,
    string TargetDefinitionId, ImMode Mode, ImScope Scope, IReadOnlyList<string> SelectedInstanceIds,
    string TargetPath, IReadOnlyList<ImFileFacts> TargetFacts, bool AllowPhysicalMove, bool TargetExplicit);

public sealed record ImResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<ImChange> Changes,
    IReadOnlyList<ImFileOp> FileOps, IReadOnlyList<ImDiagnostic> Diagnostics,
    IReadOnlyList<string> Inventory, bool RelativeBaseRecorded, bool FileMoveImplicit, bool UnknownRefZeroAssumed,
    string Manifest, string Provenance, string Receipt);

public static class EditImagePathEngine
{
    public static ImResult Run(ImRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var changes = new List<ImChange>();
        var fileOps = new List<ImFileOp>();
        var diags = new List<ImDiagnostic>();
        var inventory = new List<string>();
        var defs = req.Definitions ?? new List<ImDefinition>();
        var insts = req.Instances ?? new List<ImInstance>();
        var selected = new HashSet<string>(req.SelectedInstanceIds ?? new List<string>());

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재대조.");
        if (defs.Count == 0) errors.Add("UNSUPPORTED: 이미지 정의 없음 — 인벤토리 동결 불가.");
        if (!req.TargetExplicit || string.IsNullOrWhiteSpace(req.TargetPath))
            errors.Add("UNSUPPORTED: 대상 경로 미명시 — 신규 기본값 채택 금지.");
        if (req.Mode != ImMode.PLAN && req.Mode != ImMode.EXPLICIT_FILE_MOVE
            && !(req.TargetFacts ?? new List<ImFileFacts>()).Any(f => f.Path == req.TargetPath && f.Exists))
            errors.Add("TARGET_FILE_UNVERIFIED: 대상 파일 사실(hash/치수) 미확인 — 검증 없이 경로 변경 금지.");
        if (req.Mode == ImMode.RELINK_DEFINITION && string.IsNullOrWhiteSpace(req.TargetDefinitionId))
            errors.Add("UNSUPPORTED: 대상 정의 ID 미지정 — RELINK는 특정 정의를 지정해야 함.");
        if (req.Mode == ImMode.RELINK_DEFINITION && req.Scope == ImScope.SELECTED_INSTANCES)
            errors.Add("SCOPE_REQUIRES_COPY_ON_WRITE: 선택 인스턴스만 변경하려면 별도 정의 후보(COPY_ON_WRITE_INSTANCE) 필요.");
        if (req.Mode == ImMode.EXPLICIT_FILE_MOVE && !req.AllowPhysicalMove)
            errors.Add("FILE_MOVE_NOT_IMPLICIT: 물리 파일 이동/이름변경은 명시 허용된 별도 FILE 작업으로만 수행.");

        var facts = (req.TargetFacts ?? new List<ImFileFacts>()).FirstOrDefault(f => f.Path == req.TargetPath);
        if (req.Mode != ImMode.PLAN && req.Mode != ImMode.EXPLICIT_FILE_MOVE && facts != null)
        {
            if (facts.WidthPx <= 0 || facts.HeightPx <= 0)
                errors.Add("TARGET_GEOMETRY_UNKNOWN: 대상 이미지 치수 미확인 — 호환성 검증 불가.");
            if (!facts.GeorefCompatible)
                errors.Add("TARGET_GEOREF_INCOMPATIBLE: georef 호환 불가 — RELINK 금지.");
            string hashOfTarget = facts.Hash ?? "";
            foreach (var d in defs)
                if (string.Equals(Normalize(d.LiteralPath), Normalize(req.TargetPath), StringComparison.Ordinal)
                    && !string.IsNullOrEmpty(hashOfTarget) && d.DefinitionId != defs[0].DefinitionId)
                    diags.Add(new ImDiagnostic(d.DefinitionId, "TARGET_COLLISION",
                        "대상 경로가 다른 정의와 동일 — 정의별 경로 충돌 기록"));
        }

        if (errors.Count > 0) return Refused(steps, errors, diags);

        foreach (var d in defs)
        {
            string resolved = Resolve(req.DrawingBasePath, d.LiteralPath);
            inventory.Add("DEF:" + d.DefinitionId + " name='" + d.ImageName + "' literal='" + d.LiteralPath + "' resolved='" + resolved + "'");
        }
        foreach (var i in insts)
        {
            string resolved = Resolve(req.DrawingBasePath, i.LiteralPath);
            inventory.Add("INST:" + i.InstanceId + " def=" + i.DefinitionId + " literal='" + i.LiteralPath + "' resolved='" + resolved + "'");
            if (!defs.Any(d => d.DefinitionId == i.DefinitionId))
                diags.Add(new ImDiagnostic(i.InstanceId, "UNKNOWN_REFERENCE",
                    $"정의 '{i.DefinitionId}' 인벤토리에 없음 — 0/기본값 가정 금지, 해당 인스턴스 무변경"));
        }

        steps.Add($"EditImagePath({req.Mode}) · 정의 {defs.Count} · 인스턴스 {insts.Count} · 저장기준 '{req.DrawingBasePath}' · 대상 '{req.TargetPath}' · 정의ID '{req.TargetDefinitionId}' · 범위 {req.Scope}.");
        steps.Add($"인벤토리 동결 {inventory.Count}건(정의+참조) · literal·resolved 동시 기록 · unknown ref는 변경 제외(0 가정 금지).");

        switch (req.Mode)
        {
            case ImMode.PLAN:
                steps.Add("PLAN 모드 — 경로/파일 변경 없음(조회·검증만).");
                break;

            case ImMode.RELINK_DEFINITION:
                foreach (var d in defs.Where(x => x.DefinitionId == req.TargetDefinitionId))
                {
                    if (string.Equals(Normalize(d.LiteralPath), Normalize(req.TargetPath), StringComparison.Ordinal)) continue;
                    var targets = insts.Where(i => i.DefinitionId == d.DefinitionId).ToList();
                    if (targets.Count == 0) continue;
                    changes.Add(new ImChange("RELINK_DEFINITION", d.DefinitionId, d.LiteralPath, req.TargetPath,
                        Resolve(req.DrawingBasePath, d.LiteralPath), Resolve(req.DrawingBasePath, req.TargetPath),
                        "DEF:" + d.DefinitionId + "@" + req.ExpectedRevision + "->" + req.TargetPath + " (instances=" + targets.Count + ")"));
                    steps.Add($"RELINK '{d.DefinitionId}' → '{req.TargetPath}' (영향 인스턴스 {targets.Count}개, 파일 이동 없음).");
                }
                break;

            case ImMode.COPY_ON_WRITE_INSTANCE:
                foreach (var i in insts)
                {
                    if (!selected.Contains(i.InstanceId))
                    {
                        diags.Add(new ImDiagnostic(i.InstanceId, "NOT_SELECTED", "선택 밖 인스턴스 — 원본 정의 유지"));
                        continue;
                    }
                    if (!defs.Any(d => d.DefinitionId == i.DefinitionId)) continue;
                    string newDef = i.DefinitionId + "__COW_" + i.InstanceId;
                    changes.Add(new ImChange("COPY_ON_WRITE_INSTANCE", i.InstanceId, i.LiteralPath, req.TargetPath,
                        Resolve(req.DrawingBasePath, i.LiteralPath), Resolve(req.DrawingBasePath, req.TargetPath),
                        "INST:" + i.InstanceId + "@" + req.ExpectedRevision + "->DEF(" + newDef + ")->" + req.TargetPath));
                    steps.Add($"COPY_ON_WRITE '{i.InstanceId}' → 새 정의 '{newDef}'(원본 정의 '{i.DefinitionId}' 불변).");
                }
                if (changes.Count == 0) errors.Add("UNSUPPORTED: 선택된 인스턴스 없음 — COPY_ON_WRITE 대상 없음.");
                break;

            case ImMode.EXPLICIT_FILE_MOVE:
                var movers = new List<ImFileFacts>();
                foreach (var d in defs)
                {
                    var from = Resolve(req.DrawingBasePath, d.LiteralPath);
                    fileOps.Add(new ImFileOp("PHYSICAL_MOVE", from, req.TargetPath, true,
                        "물리 이동/이름변경 — TECH-FILE-001 계획으로 별도 수행·덮어쓰기 금지·사후 readback 필요"));
                    changes.Add(new ImChange("RELINK_AFTER_MOVE", d.DefinitionId, d.LiteralPath, req.TargetPath,
                        from, Resolve(req.DrawingBasePath, req.TargetPath),
                        "MOVE+RELINK:" + d.DefinitionId + "@" + req.ExpectedRevision));
                }
                steps.Add($"EXPLICIT_FILE_MOVE — 물리 이동 {fileOps.Count}건은 **별도 FILE 작업** + 경로 갱신 계획. (묵시 이동 금지)");
                break;
        }

        var prov = new StringBuilder();
        prov.AppendLine("[G-246 EditImagePath PROVENANCE]");
        prov.AppendLine("relink_is_not_file_move=" + (req.Mode != ImMode.EXPLICIT_FILE_MOVE ? "TRUE" : "FALSE_EXPLICIT_MOVE"));
        prov.AppendLine("physical_move_requires_separate_file_task=TRUE");
        prov.AppendLine("instance_only_change_requires_separate_definition=TRUE");
        prov.AppendLine("relative_base_recorded=" + (!string.IsNullOrWhiteSpace(req.DrawingBasePath) ? "TRUE" : "FALSE"));
        prov.AppendLine("literal_and_resolved_uri_recorded=TRUE");
        prov.AppendLine("unknown_ref_zero_assumed=FALSE");
        prov.AppendLine("target_hash_dims_georef_verified=" + (req.Mode == ImMode.PLAN ? "NOT_REQUIRED" : "REQUIRED"));
        prov.AppendLine("reuse=TECH-FILE-001|IMAGEPATH-P01(후보)|G06-T01|G06-T02");

        var manifest = "[EDITIMAGEPATH MANIFEST]\nmode=" + req.Mode + "\nscope=" + req.Scope +
            "\nbase='" + req.DrawingBasePath + "'\ntarget='" + req.TargetPath + "'" +
            "\ndefinitions=" + defs.Count + "\ninstances=" + insts.Count +
            "\nselected=" + selected.Count + "\nchanges=" + changes.Count +
            "\nfile_ops=" + fileOps.Count + "\ndiagnostics=" + diags.Count +
            "\nallow_physical_move=" + req.AllowPhysicalMove;

        var receipt = "[G-246 EditImagePath RECEIPT]\nplanned_changes=" + changes.Count +
            "\nphysical_file_ops=" + fileOps.Count +
            "\nfile_moved_by_this_feature=" + (req.Mode == ImMode.EXPLICIT_FILE_MOVE ? "PLANNED_SEPARATE_TASK" : "FALSE") +
            "\nwrite_scope=IMAGE_DEFINITION_OR_INSTANCE_PATH_ONLY" +
            "\noverwrite_disallowed=TRUE\nreadback_required=TRUE" +
            "\ncommit_state=" + (req.Mode == ImMode.PLAN ? "READ_ONLY" : "NOT_APPLIED(plan only)") +
            "\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=RESTORE_PREVIOUS_LITERAL_PATH_FROM_RECEIPT";

        return new ImResult(steps, errors, changes, fileOps, diags, inventory,
            !string.IsNullOrWhiteSpace(req.DrawingBasePath), req.Mode == ImMode.EXPLICIT_FILE_MOVE, false,
            manifest, prov.ToString(), receipt);
    }

    private static string Normalize(string? p) => (p ?? "").Replace('/', '\\').Trim().TrimEnd('\\');

    private static string Resolve(string basePath, string literal)
    {
        var lit = literal ?? "";
        bool absolute = lit.StartsWith("\\\\", StringComparison.Ordinal)
            || (lit.Length > 1 && lit[1] == ':') || lit.StartsWith("/", StringComparison.Ordinal);
        if (absolute || string.IsNullOrWhiteSpace(basePath)) return lit;
        return basePath.TrimEnd('\\', '/') + "\\" + lit.TrimStart('\\', '/');
    }

    private static ImResult Refused(List<string> steps, List<string> errors, List<ImDiagnostic> diags) =>
        new(steps, errors, new List<ImChange>(), new List<ImFileOp>(), diags, new List<string>() ,
            true, false, false, "", "result=REFUSED no_change=TRUE", "");
}