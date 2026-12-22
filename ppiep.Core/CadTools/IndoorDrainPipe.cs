using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public sealed record IdrKey(string Number, string ReceivingCode, string PavementCode)
{
    public string Composite => (Number ?? "") + "|" + (ReceivingCode ?? "") + "|" + (PavementCode ?? "");
}

public sealed record IdrRequest(
    string ExpectedRevision, string ActualRevision, IReadOnlyList<OdrPoint> Path,
    OdrDiameter MainDiameter, OdrDiameter BranchDiameter, string NumberText,
    string ReceivingCode, string PavementCode, string PlacementOption, string StyleName,
    IReadOnlyList<string> KnownStyles, IReadOnlyList<IdrKey> ExistingKeysInScope,
    bool DeclareAsSeparateAsset, IReadOnlyList<string> ObservedCommandAliases);

public sealed record IdrPathPlan(IReadOnlyList<OdrPoint> Points, double Length, string PlacementOption);
public sealed record IdrLabelPlan(string Text, string Style, bool SeparateFromPath);

public sealed record IdrResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IdrPathPlan? Path,
    IdrLabelPlan? Label, string CompositeKey, bool KeyRegistered, bool DuplicateDeclaredAsSeparate,
    bool PathAndLabelSeparated, bool AliasesRecordedAsCandidatesOnly,
    string Manifest, string Provenance, string Receipt);

public static class IndoorDrainPipeEngine
{
    public static IdrResult Run(IdrRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var path = req.Path ?? new List<OdrPoint>();
        var existing = req.ExistingKeysInScope ?? new List<IdrKey>();
        var aliases = req.ObservedCommandAliases ?? new List<string>();

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_ROUTE: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");

        if (path.Count < 2) errors.Add("MISSING_PATH: 명시 경로 정점 2개 미만 — 옥내 배관선 생성 불가(추정 경로 금지).");
        double length = 0;
        if (path.Count >= 2)
            for (int i = 1; i < path.Count; i++) length += Dist(path[i - 1], path[i]);
        if (path.Count >= 2 && length <= 1e-9) errors.Add("MISSING_PATH: 경로 길이 0 — 시작/끝이 동일.");

        var mainD = req.MainDiameter ?? new OdrDiameter(double.NaN, OdrDiameterKind.UNKNOWN, "");
        var branchD = req.BranchDiameter ?? new OdrDiameter(double.NaN, OdrDiameterKind.UNKNOWN, "");
        if (mainD.Kind == OdrDiameterKind.UNKNOWN || branchD.Kind == OdrDiameterKind.UNKNOWN)
            errors.Add("UNKNOWN_KIND: 구경 kind(DN/ID/OD) 미확정 — 옥내 배관은 kind 확정 필요(raw 전용 경로 없음).");

        if (string.IsNullOrWhiteSpace(req.StyleName) || (req.KnownStyles != null && req.KnownStyles.Count > 0
            && !req.KnownStyles.Contains(req.StyleName)))
            errors.Add($"UNKNOWN_STYLE: style '{req.StyleName}' 미등록 — 임의 style 생성 금지.");

        if (string.IsNullOrWhiteSpace(req.NumberText))
            errors.Add("UNKNOWN_BINDING: 번호 문자열 미지정 — 옥내 배관번호 binding 불가.");

        var key = new IdrKey(req.NumberText ?? "", req.ReceivingCode ?? "", req.PavementCode ?? "");
        bool duplicate = existing.Any(k => k.Composite == key.Composite);
        if (duplicate && !req.DeclareAsSeparateAsset)
            errors.Add($"DUPLICATE_KEY: 복합키 '{key.Composite}'가 도면 scope에 이미 존재 — 별개 설비 여부를 명시 결정해야 함(자동 병합/자동 번호 변경 금지).");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(경로·kind·style·번호·복합키 중복 확인).");
            return new IdrResult(steps, errors, null, null, key.Composite, false, duplicate, true, true,
                "", "result=REFUSED no_change=TRUE", "");
        }

        var pathPlan = new IdrPathPlan(path, length, req.PlacementOption ?? "");
        string labelText = (req.NumberText ?? "") + " · " + mainD.Kind + " " +
            mainD.ValueMm.ToString("0.###", CultureInfo.InvariantCulture) + "/" + branchD.Kind + " " +
            branchD.ValueMm.ToString("0.###", CultureInfo.InvariantCulture) +
            " · " + (req.ReceivingCode ?? "") + "/" + (req.PavementCode ?? "");
        var labelPlan = new IdrLabelPlan(labelText, req.StyleName, true);

        steps.Add($"옥내배관(CREATE) · 경로 {path.Count}점 길이 {length:F3} · 배치 {req.PlacementOption} · 번호 '{req.NumberText}'.");
        steps.Add($"복합키 '{key.Composite}'(번호+받이+포장) 도면 scope 등록 계획 · 중복 {(duplicate ? "명시 별개 설비로 선언됨" : "없음")}.");
        steps.Add($"경로와 화면 라벨 분리(경로 길이 {length:F3} / 라벨 '{labelText}') · style '{req.StyleName}'.");
        steps.Add("관찰된 명령 표기 " + aliases.Count + "건은 별칭 후보로만 기록(등록·구현 금지) · 물리 연결/수량/BIM 확정 없음.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-118 옥내배관 PROVENANCE]");
        prov.AppendLine("number_managed_in_drawing_scope=TRUE");
        prov.AppendLine("duplicate_requires_explicit_separate_asset_decision=TRUE");
        prov.AppendLine("path_and_screen_label_separated=TRUE");
        prov.AppendLine("command_aliases_recorded_as_candidates_only=TRUE");
        prov.AppendLine("physical_connection_confirmed=FALSE");
        prov.AppendLine("reuse=TECH-BIM-001|TECH-EXCEL-COMPOSITE-KEY-001|TECH-HOST-001|TECH-UNIT-001");
        prov.AppendLine("contract_body=ABSENT(02_CONTRACTS_349/G-118.md 로컬 미존재)");

        var manifest = "[INDOORDRAIN MANIFEST]\npath_points=" + path.Count +
            "\npath_len=" + length.ToString("F3", CultureInfo.InvariantCulture) +
            "\nnumber=" + req.NumberText + "\nkey=" + key.Composite +
            "\nreceiving=" + req.ReceivingCode + "\npavement=" + req.PavementCode +
            "\nplacement=" + req.PlacementOption + "\nstyle=" + req.StyleName +
            "\nduplicate=" + duplicate + "\nseparate_declared=" + req.DeclareAsSeparateAsset +
            "\nalias_candidates=" + string.Join(",", aliases.Take(4));

        var receipt = "[G-118 옥내배관 RECEIPT]\nplanned_lines=1\nplanned_labels=1\nkey_registered=1" +
            "\nwrite_scope=NEW_INDOOR_LINES_LABELS_AND_NUMBER_BINDING_ONLY\nphysical_connection=FALSE" +
            "\npath_label_separated=TRUE\naliases_registered=FALSE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_CREATE";

        return new IdrResult(steps, errors, pathPlan, labelPlan, key.Composite, true, duplicate, true, true,
            manifest, prov.ToString(), receipt);
    }

    private static double Dist(OdrPoint a, OdrPoint b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) + (a.Z - b.Z) * (a.Z - b.Z));
}