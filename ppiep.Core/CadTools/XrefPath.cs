using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum XpPathProfile { UNSPECIFIED, ABSOLUTE_ONLY, ALLOW_RELATIVE }
public enum XpRuleTarget { UNSPECIFIED, SAVED_PATH, REFERENCE_NAME }

public sealed record XpXref(string ReferenceId, string OwnerChain, string ReferenceName, string SavedPath, string ResolvedPath);
public sealed record XpHostDwg(string FileRef, string Revision, bool BackupTaken, IReadOnlyList<XpXref> Xrefs);

public sealed record XpChange(string FileRef, string ReferenceId, string SavedPathBefore, string SavedPathAfter,
    string ResolvedPathBefore, string ResolvedPathState, string Lineage);
public sealed record XpHostOutcome(string FileRef, string Status, int Changes, int NoMatch, IReadOnlyList<string> Blockers);
public sealed record XpDiagnostic(string FileRef, string ReferenceId, string Kind, string Detail);

public sealed record XpRequest(
    string ExpectedRevision, XpHostDwgList Hosts, XpRuleTarget RuleTarget, string FindText, string ReplaceText,
    XpPathProfile PathProfile, bool RuleExplicit);

public sealed record XpHostDwgList(IReadOnlyList<XpHostDwg> Dwgs);

public sealed record XpResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<XpChange> Changes,
    IReadOnlyList<XpHostOutcome> Hosts, IReadOnlyList<XpDiagnostic> Diagnostics,
    bool ReferenceNameSeparate, bool FileMoved, bool ExternalFileUnchanged, bool HostPartitioned,
    string Manifest, string Provenance, string Receipt);

public static class XrefPathEngine
{
    public static XpResult Run(XpRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var changes = new List<XpChange>();
        var hosts = new List<XpHostOutcome>();
        var diags = new List<XpDiagnostic>();
        var dwgs = req.Hosts?.Dwgs ?? new List<XpHostDwg>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision))
            errors.Add("STALE_REVISION: 기대 revision 미지정 — 호스트별 revision 대조 불가.");
        if (!req.RuleExplicit || string.IsNullOrEmpty(req.FindText))
            errors.Add("UNSUPPORTED: 교체 규칙(찾기 문자열) 미명시 — 새 기본값 자동 채택 금지.");
        if (req.RuleTarget == XpRuleTarget.REFERENCE_NAME)
            errors.Add("REF_NAME_CHANGE_SEPARATE: 참조명 변경은 경로 변경과 분리된 별도 작업 — 이 도구는 저장 경로만.");
        if (req.RuleTarget == XpRuleTarget.UNSPECIFIED)
            errors.Add("UNSUPPORTED: 규칙 대상(저장 경로/참조명) 미지정.");
        if (req.PathProfile == XpPathProfile.UNSPECIFIED)
            errors.Add("UNSUPPORTED: 경로 프로파일(절대/상대 허용) 미지정.");
        if (dwgs.Count == 0) errors.Add("UNSUPPORTED: DWG 목록 없음.");

        if (errors.Count > 0) return Refused(steps, errors, diags);

        steps.Add($"XrefPath · DWG {dwgs.Count}개 · 규칙 '{req.FindText}'→'{req.ReplaceText}'(저장 경로만) · 프로파일 {req.PathProfile}.");

        foreach (var dwg in dwgs)
        {
            var blockers = new List<string>();
            int changed = 0, noMatch = 0;
            if (string.IsNullOrWhiteSpace(dwg.FileRef)) blockers.Add("HOST_IDENTITY_MISSING");
            if (!string.IsNullOrWhiteSpace(req.ExpectedRevision) && dwg.Revision != req.ExpectedRevision)
                blockers.Add($"STALE_HOST_REVISION({dwg.Revision}≠{req.ExpectedRevision})");
            if (!dwg.BackupTaken) blockers.Add("BACKUP_MISSING");

            var thisDwg = new List<XpChange>();
            foreach (var x in dwg.Xrefs ?? new List<XpXref>())
            {
                string before = x.SavedPath ?? "";
                if (before.IndexOf(req.FindText, StringComparison.Ordinal) < 0)
                {
                    noMatch++;
                    diags.Add(new XpDiagnostic(dwg.FileRef, x.ReferenceId, "RULE_NO_MATCH", $"'{req.FindText}' 미포함 — 무변경"));
                    continue;
                }
                string after = before.Replace(req.FindText, req.ReplaceText ?? "");
                if (string.IsNullOrWhiteSpace(after))
                {
                    diags.Add(new XpDiagnostic(dwg.FileRef, x.ReferenceId, "EMPTY_PATH_RESULT", "교체 결과 빈 경로 — 무변경 유지"));
                    continue;
                }
                if (req.PathProfile == XpPathProfile.ABSOLUTE_ONLY && !IsAbsolute(after))
                {
                    diags.Add(new XpDiagnostic(dwg.FileRef, x.ReferenceId, "PATH_PROFILE_VIOLATION",
                        $"'{after}' 상대 경로 — 절대 전용 프로파일 위반으로 무변경"));
                    continue;
                }
                thisDwg.Add(new XpChange(dwg.FileRef, x.ReferenceId, before, after, x.ResolvedPath,
                    "RESOLVED_UNTIL_RELOAD(재적재 전 해석경로 불변)", "XREF:" + x.ReferenceId + "@" + dwg.Revision + "->" + after));
                changed++;
            }

            if (blockers.Count > 0)
            {
                changed = 0;
                thisDwg.Clear();
            }
            string status = blockers.Count > 0 ? "NOT_APPLIED"
                : (changed > 0 ? "PLANNED_CHANGE" : "NO_CHANGE");
            changes.AddRange(thisDwg);
            hosts.Add(new XpHostOutcome(dwg.FileRef, status, changed, noMatch, blockers));
        }

        steps.Add($"호스트 분할 결과: 변경 {changes.Count}건 · 대상 DWG {hosts.Count}개 · 진단 {diags.Count}건.");
        steps.Add("경로 변경만 수행(참조명 변경 분리) · 파일 자체 이동 없음 · 외부 참조 파일 불변 · 백업 없으면 해당 DWG 미적용.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-239 XrefPath PROVENANCE]");
        prov.AppendLine("path_change_and_ref_name_change_separated=TRUE");
        prov.AppendLine("file_moved=FALSE");
        prov.AppendLine("external_referenced_file_unchanged=TRUE");
        prov.AppendLine("host_partitioned_changeset=TRUE");
        prov.AppendLine("backup_required_per_owner_dwg=TRUE");
        prov.AppendLine("resolved_and_raw_paths_reported=TRUE");
        prov.AppendLine("reuse=TECH-XREF-HOST-PATH-001|TECH-FILE-001|TECH-HOST-001");

        var manifest = "[XREFPATH MANIFEST]\ndwgs=" + dwgs.Count + "\nchanges=" + changes.Count +
            "\nfind='" + req.FindText + "'\nreplace='" + (req.ReplaceText ?? "") + "'" +
            "\nprofile=" + req.PathProfile +
            "\nhosts=" + string.Join(";", hosts.Select(h => h.FileRef + ":" + h.Status + ":" + h.Changes)) +
            "\ndiagnostics=" + diags.Count;

        int blockedHosts = hosts.Count(h => h.Status != "PLANNED_CHANGE" && h.Status != "NO_CHANGE");
        var receipt = "[G-239 XrefPath RECEIPT]\nplanned_changes=" + changes.Count +
            "\nwrite_scope=SAVED_XREF_PATH_IN_OWNING_DWG_ONLY" +
            "\nreference_names_changed=0\nfile_moved=FALSE\nexternal_file_write=NONE" +
            "\nblocked_hosts=" + blockedHosts + "\nsave_requires_backup=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=RESTORE_BACKUP_PER_OWNING_DWG\ncommit_gate=BACKUP_THEN_SAVE_PER_HOST";

        return new XpResult(steps, errors, changes, hosts, diags, true, false, true, true,
            manifest, prov.ToString(), receipt);
    }

    private static bool IsAbsolute(string path) =>
        path.StartsWith("\\\\", StringComparison.Ordinal) || (path.Length > 1 && path[1] == ':')
        || path.StartsWith("/", StringComparison.Ordinal);

    private static XpResult Refused(List<string> steps, List<string> errors, List<XpDiagnostic> diags) =>
        new(steps, errors, new List<XpChange>(), new List<XpHostOutcome>(), diags, true, false, true, true,
            "", "result=REFUSED no_change=TRUE", "");
}
