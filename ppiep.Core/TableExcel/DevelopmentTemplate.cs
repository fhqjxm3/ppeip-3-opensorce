using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using ClosedXML.Excel;

namespace ppiep.Core;

public enum TemplateMode { Selected, Empty }

public enum DevColumn { ObjectHandle, RouteOccurrence, Order, Station, Distance, Ground, Invert, Width, Note }

public sealed record DevObjectRef(
    string Handle, string RouteOccurrence, int Order,
    IReadOnlyDictionary<DevColumn, string> Fields);

public sealed record DevTemplateRequest(
    TemplateMode Mode, bool SelectionCancelled,
    IReadOnlyList<DevObjectRef> Refs, IReadOnlyList<DevColumn> Schema,
    string SourceRevision, string TargetPath, TargetConflictPolicy? ConflictPolicy);

public sealed record DevRowBinding(int Row, string? Handle, string? RouteOccurrence, int? Order);

public sealed record DevTemplateResult(
    IReadOnlyList<DevRowBinding> Bindings, IReadOnlyList<string> NullCells,
    IReadOnlyList<string> Errors, string TargetPath, string SourceMapPath, string Receipt);

public static class DevelopmentTemplatePublisher
{
        public static DevTemplateResult Publish(DevTemplateRequest req)
    {
        var errors = new List<string>();
        if (req.SelectionCancelled)
            errors.Add("CANCELLED: 선택 취소 — Empty mode 자동 대체 금지(모드 명시 재선택 필요).");
        if (string.IsNullOrWhiteSpace(req.SourceRevision))
            errors.Add("STALE: source revision 명시 필수.");
        if (req.Schema.Count == 0)
            errors.Add("UNKNOWN_TEMPLATE: 스키마 열 명시 필수.");
        if (req.Schema.Distinct().Count() != req.Schema.Count)
            errors.Add("UNKNOWN_TEMPLATE: 스키마 열 중복.");
        if (string.IsNullOrWhiteSpace(req.TargetPath))
            errors.Add("TARGET_CONFLICT: 대상 경로 명시 필수.");
        if (req.Mode == TemplateMode.Selected)
        {
            if (req.Refs.Count == 0)
                errors.Add("AMBIGUOUS_ROUTE_ORDER: SELECTED 모드 객체 0건 — Empty 명시 전환 전 거절.");
            foreach (var r in req.Refs)
            {
                if (string.IsNullOrWhiteSpace(r.RouteOccurrence))
                    errors.Add($"AMBIGUOUS_ROUTE_ORDER: {r.Handle} route occurrence 누락 — 추측 금지.");
            }
            var dupOrder = req.Refs.GroupBy(r => r.Order).Where(g => g.Count() > 1).ToList();
            foreach (var d in dupOrder)
                errors.Add($"AMBIGUOUS_ROUTE_ORDER: order {d.Key} 중복 {d.Count()}건 — 순서 추측 금지.");
            var dupHandle = req.Refs.GroupBy(r => r.Handle).Where(g => g.Count() > 1).ToList();
            foreach (var d in dupHandle)
                errors.Add($"AMBIGUOUS_ROUTE_ORDER: 핸들 '{d.Key}' 중복 — 객체 식별 모호.");
        }
        if (errors.Count > 0)
            return new DevTemplateResult(Array.Empty<DevRowBinding>(), Array.Empty<string>(), errors, "", "", "");
        string target = req.TargetPath;
        if (File.Exists(target))
        {
            if (req.ConflictPolicy == null)
            {
                errors.Add("TARGET_CONFLICT: 기존 대상 존재 — SeparateName/Replace 명시 선택 필수.");
                return new DevTemplateResult(Array.Empty<DevRowBinding>(), Array.Empty<string>(), errors, "", "", "");
            }
            if (req.ConflictPolicy == TargetConflictPolicy.SeparateName)
            {
                string dir = Path.GetDirectoryName(target) ?? ".";
                string name = Path.GetFileNameWithoutExtension(target);
                int n = 1;
                do { target = Path.Combine(dir, $"{name}-{n}.xlsx"); n++; } while (File.Exists(target));
            }
        }
        var bindings = new List<DevRowBinding>();
        var nullCells = new List<string>();
        using (var wb = new XLWorkbook())
        {
            var ws = wb.AddWorksheet("전개도");
            for (int c = 0; c < req.Schema.Count; c++)
                ws.Cell(1, c + 1).Value = req.Schema[c].ToString();
            if (req.Mode == TemplateMode.Selected)
            {
                foreach (var r in req.Refs.OrderBy(x => x.Order))
                {
                    int row = r.Order + 1;
                    for (int c = 0; c < req.Schema.Count; c++)
                    {
                        var col = req.Schema[c];
                        string? value = col switch
                        {
                            DevColumn.ObjectHandle => r.Handle,
                            DevColumn.RouteOccurrence => r.RouteOccurrence,
                            DevColumn.Order => r.Order.ToString(),
                            _ => r.Fields.TryGetValue(col, out var v) ? v : null,
                        };
                        if (value != null) ws.Cell(row, c + 1).Value = value;
                        else nullCells.Add($"행{row}:{col}=NULL(미제공 — 가짜 값 금지)");
                    }
                    bindings.Add(new DevRowBinding(row, r.Handle, r.RouteOccurrence, r.Order));
                }
            }
            else
            {
                bindings.Add(new DevRowBinding(1, null, null, null));
            }
            ExcelTableDefaults.ApplyCenterAlignment(wb);
            wb.SaveAs(target);
        }
        string mapPath = Path.Combine(Path.GetDirectoryName(target) ?? ".",
            Path.GetFileNameWithoutExtension(target) + "-sourcemap.json");
        string json = System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = "ppiep.dev-template-sourcemap.v1",
            ["mode"] = req.Mode.ToString(),
            ["sourceRevision"] = req.SourceRevision,
            ["target"] = target,
            ["commandVariantNote"] = "원제품 명령 등록·별칭·동작 UNKNOWN — 동일성 주장 없음",
            ["bindings"] = bindings.Select(b => new Dictionary<string, object?>
            {
                ["row"] = b.Row, ["handle"] = b.Handle, ["occurrence"] = b.RouteOccurrence, ["order"] = b.Order,
            }).ToList(),
            ["nullCells"] = nullCells,
        }, new System.Text.Json.JsonSerializerOptions { WriteIndented = true });
        WBlockBatchEngine.AtomicWrite(mapPath, Encoding.UTF8.GetBytes(json));
        string hash = SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target));
        string receipt = $"PUBLISH|mode={req.Mode}|rows={(req.Mode == TemplateMode.Selected ? req.Refs.Count : 0)}|null={nullCells.Count}|원본불변|sha256={hash.Substring(0, 16)}";
        return new DevTemplateResult(bindings, nullCells, errors, target, mapPath, receipt);
    }
}