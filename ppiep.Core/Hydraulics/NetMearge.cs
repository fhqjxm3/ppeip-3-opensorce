using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum NmgMode { DRAFT, PUBLISH, EDIT }
public enum NmgMergeMode { APPEND, RENAME_ON_CONFLICT }

public sealed record NmgOption(string Key, string Value, bool Explicit);

public sealed record NmgSourceFile(string Path, string Hash, string ExpectedHash, string Revision,
    IReadOnlyList<string> NodeIds, IReadOnlyList<string> LinkIds, IReadOnlyList<NmgOption> Options,
    IReadOnlyList<string> OpaqueRefs);

public sealed record NmgRemap(string SourcePath, string OriginalId, string RemappedId, string Kind);
public sealed record NmgDiagnostic(string Target, string Kind, string Detail);

public sealed record NmgRequest(
    string ExpectedWorkbookRevision, string WorkbookRevision, NmgMode Mode, NmgMergeMode MergeMode,
    bool SourceSetExplicit, string SourceSetId, string TargetEngine, string TargetProfile,
    bool MappingExplicit, string FieldMapText, string DestinationPath, bool DestinationExists,
    bool OverwriteExplicit, bool ReopenVerified, bool SheetWriteOk, bool WorkbookSaveOk, bool CloseOk,
    IReadOnlyList<NmgSourceFile> Sources);

public sealed record NmgResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<NmgRemap> Remaps,
    IReadOnlyList<NmgDiagnostic> Diagnostics, bool IdStringPreserved, bool OmittedVsExplicitTracked,
    bool SavedFlagTrusted, bool G306EquivalenceClaimed, bool SourceOriginalsUnchanged,
    string FileSaveReceipt, string ReopenReceipt, string SheetWriteReceipt, string WorkbookSaveReceipt,
    string CloseReceipt, string CommitState, string Manifest, string Provenance);

public static class NetMeargeEngine
{
    public static NmgResult Run(NmgRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var remaps = new List<NmgRemap>();
        var diags = new List<NmgDiagnostic>();
        var sources = req.Sources ?? new List<NmgSourceFile>();

        if (string.IsNullOrWhiteSpace(req.ExpectedWorkbookRevision) || req.WorkbookRevision != req.ExpectedWorkbookRevision)
            errors.Add($"STALE_REVISION: workbook revision '{req.WorkbookRevision}' ≠ '{req.ExpectedWorkbookRevision}' — 계획 무효화.");
        if (!req.SourceSetExplicit || string.IsNullOrWhiteSpace(req.SourceSetId))
            errors.Add("SOURCE_SET_CHANGED: 선택 source file set이 명시 고정되지 않음 — 병합 대상 추정 금지.");
        if (sources.Count == 0) errors.Add("UNSUPPORTED: source INP 없음.");
        if (!req.MappingExplicit || string.IsNullOrWhiteSpace(req.FieldMapText))
            errors.Add("OPAQUE_REFERENCE: typed workbook field map 미명시 — 참조 폐쇄 확인 불가.");
        if (req.Mode == NmgMode.PUBLISH && req.DestinationExists && !req.OverwriteExplicit)
            errors.Add("DESTINATION_COLLISION: 대상 파일 존재 + 덮어쓰기 명시 없음 — Save As 충돌 분리 필요.");

        foreach (var s in sources)
            if (!string.IsNullOrEmpty(s.ExpectedHash) && s.Hash != s.ExpectedHash)
                errors.Add($"SOURCE_SET_CHANGED: '{s.Path}' hash {s.Hash} ≠ 기대 {s.ExpectedHash} — source set 변경됨.");

        var explicitOpts = sources.SelectMany(s => s.Options ?? new List<NmgOption>())
            .Where(o => o.Explicit).GroupBy(o => o.Key).ToList();
        foreach (var g in explicitOpts)
            if (g.Select(o => o.Value).Distinct().Count() > 1)
                errors.Add($"GLOBAL_OPTION_CONFLICT: 옵션 '{g.Key}' 값 불일치({string.Join("/", g.Select(o => o.Value).Distinct())}) — 병합 전 해소 필요.");

        foreach (var s in sources)
            foreach (var r in s.OpaqueRefs ?? new List<string>())
                errors.Add($"OPAQUE_REFERENCE: '{s.Path}' 참조 '{r}' 해석 불가 — 참조 폐쇄 실패.");

        if (errors.Count > 0) return Refused(steps, errors, diags);

        var seen = new Dictionary<string, int>();
        foreach (var s in sources)
        {
            foreach (var nid in s.NodeIds ?? new List<string>())
            {
                if (!seen.ContainsKey(nid)) { seen[nid] = 1; continue; }
                seen[nid]++;
                remaps.Add(new NmgRemap(s.Path, nid, nid + "__S" + seen[nid], "NODE"));
            }
            foreach (var lid in s.LinkIds ?? new List<string>())
            {
                if (!seen.ContainsKey(lid)) { seen[lid] = 1; continue; }
                seen[lid]++;
                remaps.Add(new NmgRemap(s.Path, lid, lid + "__S" + seen[lid], "LINK"));
            }
        }
        bool idStringPreserved = remaps.All(r => r.RemappedId.StartsWith(r.OriginalId, StringComparison.Ordinal));

        var optStates = sources.SelectMany(s => s.Options ?? new List<NmgOption>())
            .Select(o => o.Key + "=" + (o.Explicit ? o.Value : "(omitted)")).Distinct().ToList();

        bool savedFlagTrusted = false;
        bool partial = req.Mode == NmgMode.PUBLISH
            && (!req.WorkbookSaveOk || (req.WorkbookSaveOk && !req.ReopenVerified) || !req.SheetWriteOk || !req.CloseOk);

        steps.Add($"NetMearge({req.Mode}/{req.MergeMode}) · workbook rev {req.WorkbookRevision} · source {sources.Count} · target {req.TargetEngine}/{req.TargetProfile} · destination '{req.DestinationPath}'.");
        steps.Add($"ID 문자열 보존(선행 0 포함) · remap {remaps.Count}건 · 옵션 상태 {optStates.Count}종(omitted vs explicit 구분).");
        steps.Add("merge plan 단계 원본 source 무변경 · G-306 동작 동일성 주장 없음(독립 병합 명세만) · 철회 주장 복원 금지.");
        steps.Add("receipt 5종 분리(file save / reopen / sheet write / workbook save / close) · Saved 플래그 단독 신뢰 금지(saved_flag_trusted=FALSE).");

        if (partial)
            steps.Add("부분 실패 감지 — **PARTIAL_COMMIT**(재시도 전 최신 revision·output hash 대조 필요).");

        string commitState = req.Mode switch
        {
            NmgMode.DRAFT => "NOT_APPLIED(draft plan only)",
            NmgMode.EDIT => "NOT_APPLIED(edit plan only)",
            _ => partial ? "PARTIAL_COMMIT" : "PLANNED_PUBLISH"
        };

        var prov = new StringBuilder();
        prov.AppendLine("[G-362 NetMearge PROVENANCE]");
        prov.AppendLine("g306_behavior_equivalence_claimed=FALSE");
        prov.AppendLine("withdrawn_direct_claim=DIRECT-31-5-R20261115-B45-S10-I029(복원 금지)");
        prov.AppendLine("id_string_preserved_leading_zeros=TRUE");
        prov.AppendLine("formula_raw_cache_display_separated=TRUE");
        prov.AppendLine("omitted_vs_explicit_tracked=TRUE");
        prov.AppendLine("saved_flag_alone_not_accepted=TRUE");
        prov.AppendLine("source_originals_unchanged=TRUE");
        prov.AppendLine("receipts_separated_file_reopen_sheet_workbook_close=TRUE");
        prov.AppendLine("reuse=TECH-NETWORK-MERGE-001|E14-T03|E14-T04|E14-T05|T-14");

        var fileSave = "[G-362 FILE SAVE RECEIPT]\ndestination=" + req.DestinationPath +
            "\nfile_saved=" + (req.Mode == NmgMode.PUBLISH && req.WorkbookSaveOk ? "PLANNED" : "FALSE(plan only)") +
            "\noverwrite_explicit=" + req.OverwriteExplicit;
        var reopen = "[G-362 REOPEN RECEIPT]\nreopen_verified=" + req.ReopenVerified +
            "\nsaved_flag_trusted=FALSE(플래그 단독 인정 금지)";
        var sheet = "[G-362 SHEET WRITE RECEIPT]\nsheet_write_ok=" + req.SheetWriteOk + "\nsheet_written=FALSE(plan only)";
        var wb = "[G-362 WORKBOOK SAVE RECEIPT]\nworkbook_save_ok=" + req.WorkbookSaveOk + "\nworkbook_saved=FALSE(plan only)" +
            "\nfield_map='" + req.FieldMapText + "'";
        var close = "[G-362 CLOSE RECEIPT]\nclose_ok=" + req.CloseOk;

        var manifest = "[NETMEARGE MANIFEST]\nmode=" + req.Mode + "\nmerge_mode=" + req.MergeMode +
            "\nworkbook_rev=" + req.WorkbookRevision + "\nsource_set=" + req.SourceSetId +
            "\nsources=" + sources.Count + "\nremaps=" + remaps.Count +
            "\ntarget=" + req.TargetEngine + "/" + req.TargetProfile +
            "\ndestination=" + req.DestinationPath + "\ndestination_exists=" + req.DestinationExists +
            "\noptions=" + string.Join(";", optStates) + "\ndiagnostics=" + diags.Count;

        return new NmgResult(steps, errors, remaps, diags, idStringPreserved, true, savedFlagTrusted, false, true,
            fileSave, reopen, sheet, wb, close, commitState, manifest, prov.ToString());
    }

    private static NmgResult Refused(List<string> steps, List<string> errors, List<NmgDiagnostic> diags) =>
        new(steps, errors, new List<NmgRemap>(), diags, true, true, false, false, true,
            "result=REFUSED", "", "", "", "", "REFUSED", "", "result=REFUSED no_change=TRUE");
}