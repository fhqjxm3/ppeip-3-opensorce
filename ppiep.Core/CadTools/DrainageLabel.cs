using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum DblScope { LABEL_ONLY, ASSET_UPDATE }

public sealed record DblAsset(string StableId, int CurrentNumber);
public sealed record DblLeader(string Handle, string BoundAssetId, int? CurrentNumber, string LabelText, string GeometryHash);

public sealed record DblRequest(
    string ExpectedLabelRevision, string ActualLabelRevision, string ExpectedLeaderRevision, string ActualLeaderRevision,
    IReadOnlyList<DblLeader> Leaders, IReadOnlyList<DblAsset> Assets, IReadOnlyList<int> UsedNumbers,
    int NewNumber, string NewText, DblScope Scope, IReadOnlyList<string> PropagationHandles, string Prefix);

public sealed record DblLabelChange(string Handle, string Field, string OldValue, string NewValue, bool Propagated);
public sealed record DblAssetChange(string StableId, int OldNumber, int NewNumber);

public sealed record DblResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors, IReadOnlyList<DblLabelChange> LabelChanges,
    IReadOnlyList<DblAssetChange> AssetChanges, bool GeometryPreserved, bool UnrelatedLabelsUnchanged,
    bool PropagationExplicit, bool SharedDefinitionUnchanged,
    string Manifest, string Provenance, string Receipt);

public static class DrainageLabelEngine
{
    public static DblResult Run(DblRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var labelChanges = new List<DblLabelChange>();
        var assetChanges = new List<DblAssetChange>();
        var leaders = req.Leaders ?? new List<DblLeader>();
        var assets = req.Assets ?? new List<DblAsset>();
        var used = new HashSet<int>(req.UsedNumbers ?? new List<int>());

        if (string.IsNullOrWhiteSpace(req.ExpectedLabelRevision) || req.ExpectedLabelRevision != req.ActualLabelRevision)
            errors.Add($"STALE_LABEL: label revision '{req.ActualLabelRevision}' ≠ expected '{req.ExpectedLabelRevision}' — 재선택.");
        if (string.IsNullOrWhiteSpace(req.ExpectedLeaderRevision) || req.ExpectedLeaderRevision != req.ActualLeaderRevision)
            errors.Add($"STALE_LEADER: leader revision '{req.ActualLeaderRevision}' ≠ expected '{req.ExpectedLeaderRevision}' — 재선택.");
        if (leaders.Count == 0) errors.Add("UNKNOWN_BINDING: 선택 MLEADER 없음 — 대상 identity 불명.");
        if (req.NewNumber <= 0) errors.Add("UNKNOWN_BINDING: 새 번호 미지정/비양수.");
        if (req.Scope == DblScope.ASSET_UPDATE && leaders.Any(l => string.IsNullOrWhiteSpace(l.BoundAssetId)))
            errors.Add("UNBOUND_ASSET: asset update는 bound asset ID 필요(미바인딩 리더 포함).");

        foreach (var l in leaders)
        {
            if (string.IsNullOrWhiteSpace(l.BoundAssetId)) continue;
            if (!assets.Any(a => a.StableId == l.BoundAssetId))
                errors.Add($"UNKNOWN_BINDING: 리더 '{l.Handle}'가 미등록 asset '{l.BoundAssetId}'에 바인딩 — 갱신 불가.");
        }

        var targetAssets = leaders.Where(l => !string.IsNullOrWhiteSpace(l.BoundAssetId))
            .Select(l => l.BoundAssetId).Distinct()
            .Select(id => assets.FirstOrDefault(a => a.StableId == id)).Where(a => a != null).ToList();
        if (used.Contains(req.NewNumber) && targetAssets.All(a => a!.CurrentNumber != req.NewNumber))
            errors.Add($"DUPLICATE_NUMBER: 번호 {req.NewNumber} 이미 사용 중 — 중복 표시 금지(자동 재할당 없음).");

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(revision·binding·번호 중복 확인).");
            return new DblResult(steps, errors, labelChanges, assetChanges, true, true, true, true,
                "", "result=REFUSED no_change=TRUE", "");
        }

        string display = (req.Prefix ?? "") + req.NewNumber.ToString(CultureInfo.InvariantCulture);
        var propagate = new HashSet<string>(req.PropagationHandles ?? new List<string>());

        foreach (var l in leaders)
        {
            bool isTarget = req.Scope == DblScope.LABEL_ONLY || propagate.Contains(l.Handle);
            if (!isTarget)
            {
                continue;
            }
            if (req.Scope == DblScope.LABEL_ONLY && !string.IsNullOrWhiteSpace(req.NewText) && req.NewText == l.LabelText)
                continue;
            labelChanges.Add(new DblLabelChange(l.Handle, "NumberLabel",
                l.CurrentNumber?.ToString(CultureInfo.InvariantCulture) ?? l.LabelText, display,
                req.Scope == DblScope.ASSET_UPDATE));
        }

        if (req.Scope == DblScope.ASSET_UPDATE)
        {
            foreach (var a in targetAssets)
                assetChanges.Add(new DblAssetChange(a!.StableId, a.CurrentNumber, req.NewNumber));
        }

        steps.Add($"배수설비번호넣기({req.Scope}) · 리더 {leaders.Count} · 새 번호 {display} · asset 갱신 {assetChanges.Count}건.");
        steps.Add(req.Scope == DblScope.LABEL_ONLY
            ? "LABEL_ONLY: 선택 라벨 payload만 수정 — asset 번호/다른 라벨/leader geometry 불변."
            : "ASSET_UPDATE: asset 번호 변경 + 명시 propagation 목록의 라벨만 전파(목록 외 동일 라벨 불변).");
        steps.Add("anchor/style/leader geometry 보존 · 공유 정의 불변 · 중복 표시 번호 금지.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-113 배수설비번호넣기 PROVENANCE]");
        prov.AppendLine("leader_geometry_and_unrelated_fields_preserved=TRUE");
        prov.AppendLine("propagation_only_via_explicit_asset_update_policy=TRUE");
        prov.AppendLine("unrelated_same_label_assets_unchanged=TRUE");
        prov.AppendLine("label_only_override_separated_from_asset_number_change=TRUE");
        prov.AppendLine("shared_definition_unchanged=TRUE");
        prov.AppendLine("reuse=TECH-HOST-001");

        var manifest = "[DRAINAGELABEL MANIFEST]\nscope=" + req.Scope + "\nnew_number=" + req.NewNumber +
            "\ndisplay=" + display + "\nleaders=" + leaders.Count + "\nlabel_changes=" + labelChanges.Count +
            "\nasset_changes=" + assetChanges.Count + "\npropagation=" + string.Join(",", req.PropagationHandles ?? new List<string>());

        var receipt = "[G-113 배수설비번호넣기 RECEIPT]\nlabel_changes=" + labelChanges.Count +
            "\nasset_changes=" + assetChanges.Count +
            "\nwrite_scope=SELECTED_LABEL_OR_ATTRIBUTE_ONLY\nleader_geometry_preserved=TRUE" +
            "\nunrelated_labels_unchanged=TRUE\nshared_definition_unchanged=TRUE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\ncommit_gate=POLICY_CONSENT_THEN_EDIT";

        return new DblResult(steps, errors, labelChanges, assetChanges, true, true, true, true,
            manifest, prov.ToString(), receipt);
    }
}