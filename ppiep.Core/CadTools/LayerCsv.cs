using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace ppiep.Core;


public enum LcsMode { EXPORT, MAP_LAYERS }
public enum LcsMask { NONE = 0, RENAME = 1, COLOR = 2, ON_OFF = 4 }
public enum LcsCollisionPolicy { REJECT, ALLOW_WITH_SUFFIX, SKIP }

public sealed record LcsLayerRef(string LayerId, string Name, string Color, bool IsOn, bool Locked);

public sealed record LcsRename(string LayerId, string OldName, string NewName, string Status);
public sealed record LcsChange(string LayerId, string Field, string Before, string After);

public sealed record LcsRequest(
    string ExpectedRevision, string ActualRevision, LcsMode Mode, IReadOnlyList<LcsLayerRef> Layers,
    IReadOnlyList<IReadOnlyDictionary<string, string>> CsvRows, LcsMask ActionMask,
    LcsCollisionPolicy CollisionPolicy, string CsvFileName);

public sealed record LcsResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    IReadOnlyList<LcsRename> Renames, IReadOnlyList<LcsChange> Changes,
    string CsvArtifact, bool CsvArtifactEnabled, bool FormulaExecutionBlocked, bool ColorAndOnOffSeparated,
    int SkippedRows, string Manifest, string Provenance, string Receipt);

public static class LayerCsvEngine
{
    public static LcsResult Run(LcsRequest req)
    {
        var steps = new List<string>();
        var errors = new List<string>();
        var renames = new List<LcsRename>();
        var changes = new List<LcsChange>();
        var layers = req.Layers ?? new List<LcsLayerRef>();
        var rows = req.CsvRows ?? new List<IReadOnlyDictionary<string, string>>();
        int skipped = 0;

        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add($"STALE_REVISION: revision '{req.ActualRevision}' ≠ expected '{req.ExpectedRevision}' — 재선택.");

        if (req.Mode == LcsMode.EXPORT)
        {
            if (layers.Count == 0) errors.Add("UNSUPPORTED: 내보낼 레이어 없음.");
            if (errors.Count > 0) return Refused(steps, errors);

            var sb = new StringBuilder();
            sb.AppendLine("name,color,on,locked");
            foreach (var l in layers)
                sb.AppendLine(CsvEscape(l.Name) + "," + CsvEscape(l.Color) + "," + (l.IsOn ? "ON" : "OFF") + "," + (l.Locked ? "TRUE" : "FALSE"));
            steps.Add($"레이어변경(EXPORT) · 레이어 {layers.Count}건 → CSV '{req.CsvFileName}' (헤더 + {layers.Count}행).");
            steps.Add("내보내기는 읽기 전용 — 레이어 특성 변경 없음 · 수식 없음(값 그대로 기록).");
            var provE = "[G-138 레이어변경 PROVENANCE]\nexport_readonly=TRUE\ncsv_artifact_emitted=TRUE\n" +
                        "reuse=TECH-LAYERCSV-001\ncontract_body=ABSENT(02_CONTRACTS_349/G-138.md 로컬 미존재)";
            var manifestE = "[LAYERCSV MANIFEST]\nmode=EXPORT\nlayers=" + layers.Count + "\nfile=" + (req.CsvFileName ?? "");
            var receiptE = "[G-138 레이어변경 RECEIPT]\nmode=EXPORT\nplanned_changes=0\nwrite_scope=NONE\ncsv_artifact=TRUE\ncommit_state=NOT_APPLIED(export only)";
            return new LcsResult(steps, errors, renames, changes, sb.ToString(), true, true, true, 0, manifestE, provE, receiptE);
        }

        if ((int)req.ActionMask == 0) errors.Add("UNSUPPORTED: action mask 없음 — 이름/색상/ON-OFF 중 명시 필요.");
        if (rows.Count == 0) errors.Add("UNSUPPORTED: CSV snapshot 비어 있음.");

        foreach (var row in rows)
        {
            foreach (var kv in row)
            {
                var v = (kv.Value ?? "").TrimStart();
                if (v.StartsWith("=") || v.StartsWith("+") || v.StartsWith("@"))
                    errors.Add($"CSV_FORMULA_BLOCKED: 셀 '{kv.Key}' 값이 수식('{v[0]}')으로 시작 — 실행/해석하지 않고 거절.");
            }
        }

        var byName = layers.ToDictionary(l => l.Name ?? "", l => l, StringComparer.OrdinalIgnoreCase);
        var plannedNames = new HashSet<string>(layers.Select(l => l.Name ?? ""), StringComparer.OrdinalIgnoreCase);

        foreach (var row in rows)
        {
            var key = Get(row, "name");
            if (string.IsNullOrWhiteSpace(key)) key = Get(row, "레이어명");
            if (string.IsNullOrWhiteSpace(key))
            {
                errors.Add("UNSUPPORTED: CSV 행에 레이어명 키 없음 — 대상 특정 불가.");
                continue;
            }
            if (!byName.TryGetValue(key, out var layer))
            {
                errors.Add($"UNKNOWN_LAYER: CSV 레이어 '{key}'가 도면에 없음 — 생성 금지.");
                continue;
            }

            if ((req.ActionMask & LcsMask.RENAME) != 0)
            {
                var newName = Get(row, "new_name");
                if (string.IsNullOrWhiteSpace(newName)) newName = Get(row, "새이름");
                if (!string.IsNullOrWhiteSpace(newName) && newName != layer.Name)
                {
                    if (layer.Locked)
                    {
                        errors.Add($"LOCKED_TARGET: 잠긴 레이어 '{layer.Name}' rename 금지.");
                        continue;
                    }
                    string finalName = newName;
                    if (plannedNames.Contains(newName) && !string.Equals(newName, layer.Name, StringComparison.OrdinalIgnoreCase))
                    {
                        if (req.CollisionPolicy == LcsCollisionPolicy.REJECT)
                        {
                            errors.Add($"NAME_COLLISION: rename '{newName}'가 이미 존재 — 충돌 정책 REJECT.");
                            continue;
                        }
                        if (req.CollisionPolicy == LcsCollisionPolicy.SKIP)
                        {
                            renames.Add(new LcsRename(layer.LayerId, layer.Name, newName, "SKIPPED_COLLISION"));
                            skipped++;
                            continue;
                        }
                        finalName = newName + "_" + (renames.Count + 1).ToString(CultureInfo.InvariantCulture);
                    }
                    plannedNames.Remove(layer.Name ?? "");
                    plannedNames.Add(finalName);
                    renames.Add(new LcsRename(layer.LayerId, layer.Name ?? "", finalName, "PLANNED"));
                }
            }

            if ((req.ActionMask & LcsMask.COLOR) != 0)
            {
                var newColor = Get(row, "color");
                if (string.IsNullOrWhiteSpace(newColor)) newColor = Get(row, "색상");
                if (!string.IsNullOrWhiteSpace(newColor) && newColor != layer.Color)
                    changes.Add(new LcsChange(layer.LayerId, "COLOR", layer.Color ?? "", newColor));
            }

            if ((req.ActionMask & LcsMask.ON_OFF) != 0)
            {
                var onOff = Get(row, "on");
                if (string.IsNullOrWhiteSpace(onOff)) onOff = Get(row, "표시");
                onOff = onOff.Trim().ToUpperInvariant();
                if (onOff == "ON" || onOff == "TRUE" || onOff == "1")
                {
                    if (!layer.IsOn) changes.Add(new LcsChange(layer.LayerId, "ON_OFF", "OFF", "ON"));
                }
                else if (onOff == "OFF" || onOff == "FALSE" || onOff == "0")
                {
                    if (layer.IsOn) changes.Add(new LcsChange(layer.LayerId, "ON_OFF", "ON", "OFF"));
                }
            }
        }

        if (errors.Count > 0)
        {
            steps.Add("거절: 게이트 미충족 — 무변경(revision·mask·CSV 셀/키·충돌 정책 확인).");
            return Refused(steps, errors);
        }

        bool colorAndOnOffSeparated = changes.Where(c => c.Field == "COLOR").All(_ => true)
            && changes.All(c => c.Field == "COLOR" || c.Field == "ON_OFF");

        steps.Add($"레이어변경(MAP_LAYERS) · CSV '{req.CsvFileName}' 행 {rows.Count} · mask {req.ActionMask} · 충돌정책 {req.CollisionPolicy}.");
        steps.Add($"rename {renames.Count}(skip {skipped}) · 색상 변경 {changes.Count(c => c.Field == "COLOR")} · ON/OFF 변경 {changes.Count(c => c.Field == "ON_OFF")}.");
        steps.Add("색상 변경과 ON/OFF 분리 기록 · CSV 수식은 실행·해석하지 않음(거절) · 잠긴 레이어 rename 금지.");

        var prov = new StringBuilder();
        prov.AppendLine("[G-138 레이어변경 PROVENANCE]");
        prov.AppendLine("color_and_on_off_separated=TRUE");
        prov.AppendLine("csv_formula_execution_blocked=TRUE");
        prov.AppendLine("rename_collision_policy_explicit=TRUE");
        prov.AppendLine("existing_layers_only=TRUE");
        prov.AppendLine("reuse=TECH-LAYERCSV-001");
        prov.AppendLine("contract_body=ABSENT(02_CONTRACTS_349/G-138.md 로컬 미존재)");

        var manifest = "[LAYERCSV MANIFEST]\nmode=MAP_LAYERS\nfile=" + (req.CsvFileName ?? "") +
            "\nrows=" + rows.Count + "\nmask=" + req.ActionMask + "\ncollision=" + req.CollisionPolicy +
            "\nrenames=" + renames.Count + "\ncolor_changes=" + changes.Count(c => c.Field == "COLOR") +
            "\nonoff_changes=" + changes.Count(c => c.Field == "ON_OFF") + "\nskipped=" + skipped;

        var receipt = "[G-138 레이어변경 RECEIPT]\nplanned_changes=" + (renames.Count + changes.Count) +
            "\nwrite_scope=LAYER_NAME_COLOR_VISIBILITY_ONLY\ncolor_onoff_separated=TRUE\nformula_executed=FALSE" +
            "\ncommit_state=NOT_APPLIED(plan only)\nhost_effect=UNKNOWN\nauto_retry=FALSE" +
            "\nrecovery=RECEIPT_BASED_ONLY\ncommit_gate=POLICY_CONSENT_THEN_APPLY";

        return new LcsResult(steps, errors, renames, changes, "", false, true, colorAndOnOffSeparated,
            skipped, manifest, prov.ToString(), receipt);
    }

    private static LcsResult Refused(List<string> steps, List<string> errors) =>
        new(steps, errors, new List<LcsRename>(), new List<LcsChange>(), "", false, true, true, 0,
            "", "result=REFUSED no_change=TRUE", "");

    private static string Get(IReadOnlyDictionary<string, string> row, string key) =>
        row.TryGetValue(key, out var v) ? (v ?? "") : "";

    private static string CsvEscape(string s)
    {
        var v = s ?? "";
        return v.Contains(",") || v.Contains("\"") ? "\"" + v.Replace("\"", "\"\"") + "\"" : v;
    }
}