using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace ppiep.Core;

public enum NdIntent { Unset, Create, Update }
public enum NdCoordPolicy { Unset, Geographic, NonGeographicLayout }
public enum NdRole { Node, Link, Symbol }

public sealed record NdPoint(double X, double Y);
public sealed record NdBinding(string ExternalId, string CadHandle, string Kind, bool Stable,
    string Layer = "", string Style = "", NdRole? Role = null)
{
    public NdRole EntityRole => Role ?? (Kind == "JUNCTIONS" || Kind == "RESERVOIRS" || Kind == "TANKS"
        ? NdRole.Node : NdRole.Link);
}
public sealed record NdSkipped(string ExternalId, string Reason);
public sealed record NdStroke(NdRole Role, string ExternalId, string Kind, string Layer,
    bool Closed, IReadOnlyList<NdPoint> Points, string? ExistingHandle);

public sealed record NdRequest(
    byte[] InpBytes, string InpHash, string ParserProfile,
    string TargetDrawingId, string DrawingRevision, string ModelId,
    NdCoordPolicy CoordPolicy, string LayerProfile, string StyleProfile,
    bool DerivePhysicalLength,
    NdIntent Intent, IReadOnlyList<NdBinding> ExistingBindings,
    string ExpectedRevision, string ActualRevision, double MarkerSize = 1);

public sealed record NdResult(
    IReadOnlyList<string> Steps, IReadOnlyList<string> Errors,
    IReadOnlyList<EpanetNode> Nodes, IReadOnlyList<EpanetLink> Links,
    IReadOnlyList<NdBinding> Bindings, IReadOnlyList<NdSkipped> Skipped,
    int PlacedNodes, int RepresentedLinks, bool InpBytesImmutable, bool CadReceiptSeparate, bool NoDuplicateOnUpdate,
    IReadOnlyList<string> Diagnostics, string Provenance, string Receipt,
    IReadOnlyList<NdStroke> Strokes, IReadOnlyList<NdBinding> RemovedBindings);

public static class NetinpDrawingEngine
{
    public static NdResult Run(NdRequest req)
    {
        var errors = new List<string>();
        if (req.Intent != NdIntent.Create && req.Intent != NdIntent.Update) errors.Add("INTENT_REQUIRED: 새로 그리기 또는 갱신을 선택하세요.");
        if (req.CoordPolicy != NdCoordPolicy.Geographic && req.CoordPolicy != NdCoordPolicy.NonGeographicLayout)
            errors.Add("COORD_POLICY_REQUIRED: INP 좌표 또는 개략 배치를 선택하세요.");
        if (!ValidId(req.ModelId)) errors.Add("모델 이름을 입력하세요.");
        if (string.IsNullOrWhiteSpace(req.TargetDrawingId)) errors.Add("대상 도면을 확인하세요.");
        if (string.IsNullOrWhiteSpace(req.ExpectedRevision) || req.ExpectedRevision != req.ActualRevision)
            errors.Add("STALE_REVISION: 도면 상태가 바뀌었습니다. 미리 보기를 다시 확인하세요.");
        if (req.InpBytes.Length == 0 || SwmmSnapshotParser.Sha256Hex(req.InpBytes) != req.InpHash)
            errors.Add("INP 파일과 읽은 파일의 해시를 확인하세요.");
        if (string.IsNullOrWhiteSpace(req.LayerProfile) || req.LayerProfile.Length > 40 ||
            req.LayerProfile.Any(c => !char.IsLetterOrDigit(c) && c != '_' && c != '-'))
            errors.Add("레이어 접두어에는 글자, 숫자, 밑줄, 붙임표를 사용하세요.");
        if (string.IsNullOrWhiteSpace(req.StyleProfile)) errors.Add("표현 방식을 확인하세요.");
        if (!Finite(req.MarkerSize) || req.MarkerSize <= 0 || !Finite(req.MarkerSize * 12))
            errors.Add("기호 크기는 양의 유한수여야 합니다.");
        if (req.Intent == NdIntent.Create && req.ExistingBindings.Count != 0)
            errors.Add("같은 이름의 관망이 있습니다. 갱신을 선택하세요.");
        if (req.Intent == NdIntent.Update && req.ExistingBindings.Count == 0)
            errors.Add("갱신할 관망을 현재 공간에서 찾을 수 없습니다.");
        if (req.DerivePhysicalLength)
            errors.Add("DERIVE_PHYSICAL_LENGTH_UNIMPLEMENTED: 물리 길이 유도는 아직 구현되지 않았습니다. 유도 없이 다시 요청하세요.");
        if (errors.Count > 0) return Refused(errors);

        var (nodes, links, parseErrors) = Epanet2KmlEngine.Parse(req.InpBytes, req.ParserProfile, strictMap: true);
        if (parseErrors.Count > 0) return Refused(parseErrors);
        if (!ValidIds(nodes.Select(n => n.Id)) || !ValidIds(links.Select(l => l.Id)))
            return Refused(new[] { "INP의 노드 또는 링크 ID가 비어 있거나 중복됩니다." });

        var existing = new Dictionary<(NdRole, string), NdBinding>();
        var handles = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var binding in req.ExistingBindings)
        {
            if (!binding.Stable || string.IsNullOrWhiteSpace(binding.CadHandle) || !handles.Add(binding.CadHandle) ||
                existing.ContainsKey((binding.EntityRole, binding.ExternalId)))
                return Refused(new[] { "관망에 중복되거나 식별할 수 없는 도면 객체가 있습니다." });
            existing.Add((binding.EntityRole, binding.ExternalId), binding);
        }

        var bindings = new List<NdBinding>();
        var skipped = new List<NdSkipped>();
        var strokes = new List<NdStroke>();
        var locations = new Dictionary<string, NdPoint>(StringComparer.Ordinal);
        bool schematic = req.CoordPolicy == NdCoordPolicy.NonGeographicLayout;
        double size = req.MarkerSize;

        void Add(NdRole role, string id, string kind, string layerEnding, bool closed, NdPoint[] points)
        {
            existing.TryGetValue((role, id), out var current);
            string layer = req.LayerProfile + layerEnding;
            strokes.Add(new NdStroke(role, id, kind, layer, closed, Array.AsReadOnly(points), current?.CadHandle));
            bindings.Add(new NdBinding(id, current?.CadHandle ?? "", kind, current != null, layer, req.StyleProfile, role));
        }

        int columns = Math.Max(1, (int)Math.Ceiling(Math.Sqrt(nodes.Count)));
        int index = 0;
        foreach (var node in nodes.OrderBy(n => n.Id, StringComparer.Ordinal))
        {
            NdPoint center;
            if (schematic)
            {
                center = new NdPoint((index % columns) * (size * 12), (index / columns) * (size * 12));
                index++;
            }
            else if (node.X is double x && node.Y is double y && Finite(x) && Finite(y))
                center = new NdPoint(x, y);
            else
            {
                skipped.Add(new NdSkipped(node.Id, "MISSING_COORD_NOT_PLACED_AT_ORIGIN"));
                continue;
            }

            var points = NodeShape(node.Kind, center, size);
            if (points.Any(p => !Finite(p.X) || !Finite(p.Y)) || points.Distinct().Count() != points.Length)
            {
                skipped.Add(new NdSkipped(node.Id, "MARKER_SCALE_INVALID"));
                continue;
            }
            locations.Add(node.Id, center);
            Add(NdRole.Node, node.Id, node.Kind, "-NODES", true, points);
        }

        int represented = 0;
        foreach (var link in links)
        {
            if (!locations.TryGetValue(link.From, out var from) || !locations.TryGetValue(link.To, out var to))
            {
                skipped.Add(new NdSkipped(link.Id, "ENDPOINT_NOT_PLACED"));
                continue;
            }
            if (!schematic && link.Vertices.Any(p => !Finite(p.X) || !Finite(p.Y)))
            {
                skipped.Add(new NdSkipped(link.Id, "INVALID_VERTEX"));
                continue;
            }

            var route = new List<NdPoint> { from };
            if (!schematic)
                foreach (var p in link.Vertices)
                    AddVertex(new NdPoint(p.X, p.Y));
            AddVertex(to);
            void AddVertex(NdPoint point) { if (point != route[route.Count - 1]) route.Add(point); }

            if (route.Count < 2)
            {
                skipped.Add(new NdSkipped(link.Id, "ZERO_GEOMETRY"));
                continue;
            }
            Add(NdRole.Link, link.Id, link.Kind, "-LINKS", false, route.ToArray());
            represented++;
            if (link.Kind == "PUMPS" || link.Kind == "VALVES")
            {
                var glyph = EquipmentShape(link.Kind, route, size);
                if (glyph.Length == 0) skipped.Add(new NdSkipped(link.Id, "SYMBOL_SCALE_INVALID"));
                else Add(NdRole.Symbol, link.Id, link.Kind, "-EQUIPMENT", true, glyph);
            }
        }

        if (strokes.Count == 0)
            return Refused(new[] { "그릴 수 있는 노드 또는 링크가 없습니다. INP 좌표와 기호 크기를 확인하세요." });
        var representedKeys = new HashSet<(NdRole, string)>(strokes.Select(s => (s.Role, s.ExternalId)));
        var removed = existing.Where(pair => !representedKeys.Contains(pair.Key)).Select(pair => pair.Value).ToArray();
        var steps = new[]
        {
            $"노드 {locations.Count}개 · 링크 {represented}개 · 제외 {skipped.Count}개",
            $"새 객체 {strokes.Count(s => s.ExistingHandle == null)}개 · 갱신 {strokes.Count(s => s.ExistingHandle != null)}개 · 제거 {removed.Length}개",
            "물리 길이 유도 금지. 링크 좌표는 도면 표현에 사용합니다."
        };
        const string provenance = "model_node_id_not_cad_handle=TRUE\nmissing_coord_not_at_origin=TRUE\n" +
            "pump_valve_symbol_representation_only=TRUE\nno_physical_length_derivation_default=TRUE\n" +
            "revision_bound_stable_binding_no_duplicate=TRUE\ninp_bytes_immutable=TRUE";
        return new NdResult(steps, errors, nodes, links, bindings.AsReadOnly(), skipped.AsReadOnly(), locations.Count,
            represented, true, true, true, Array.Empty<string>(), provenance, "도면 반영 대기",
            strokes.AsReadOnly(), Array.AsReadOnly(removed));
    }

    private static NdPoint[] NodeShape(string kind, NdPoint p, double size)
    {
        if (kind == "TANKS") return new[] { new NdPoint(p.X - size, p.Y - size), new NdPoint(p.X + size, p.Y - size),
            new NdPoint(p.X + size, p.Y + size), new NdPoint(p.X - size, p.Y + size) };
        if (kind == "RESERVOIRS") return new[] { new NdPoint(p.X - size, p.Y - size), new NdPoint(p.X + size, p.Y - size),
            new NdPoint(p.X, p.Y + size) };
        return new[] { new NdPoint(p.X - size, p.Y), new NdPoint(p.X, p.Y - size),
            new NdPoint(p.X + size, p.Y), new NdPoint(p.X, p.Y + size) };
    }

    private static NdPoint[] EquipmentShape(string kind, IReadOnlyList<NdPoint> route, double size)
    {
        double longest = 0, ux = 0, uy = 0, centerX = 0, centerY = 0;
        for (int i = 1; i < route.Count; i++)
        {
            var a = route[i - 1];
            var b = route[i];
            double dx = b.X - a.X, dy = b.Y - a.Y;
            double length = Math.Sqrt(dx * dx + dy * dy);
            if (!Finite(length) || length <= longest) continue;
            longest = length;
            ux = dx / length;
            uy = dy / length;
            centerX = a.X + dx / 2;
            centerY = a.Y + dy / 2;
        }
        if (longest <= 0) return Array.Empty<NdPoint>();
        double radius = Math.Min(size, longest / 4);
        NdPoint P(double along, double cross) => new NdPoint(centerX + radius * (along * ux - cross * uy),
            centerY + radius * (along * uy + cross * ux));
        var shape = kind == "PUMPS" ? new[] { P(-1, -1), P(1, 0), P(-1, 1) } :
            new[] { P(-1, 0), P(0, -1), P(1, 0), P(0, 1) };
        return shape.All(p => Finite(p.X) && Finite(p.Y)) && shape.Distinct().Count() == shape.Length ? shape : Array.Empty<NdPoint>();
    }

    private static bool Finite(double v) => !double.IsNaN(v) && !double.IsInfinity(v);
    private static bool ValidId(string id) => !string.IsNullOrWhiteSpace(id) && Encoding.UTF8.GetByteCount(id) <= 128;
    private static bool ValidIds(IEnumerable<string> ids)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return ids.All(id => ValidId(id) && set.Add(id));
    }

    private static NdResult Refused(IReadOnlyList<string> errors) => new NdResult(Array.Empty<string>(), errors,
        Array.Empty<EpanetNode>(), Array.Empty<EpanetLink>(), Array.Empty<NdBinding>(), Array.Empty<NdSkipped>(),
        0, 0, true, true, true, Array.Empty<string>(), "", "도면 미반영", Array.Empty<NdStroke>(), Array.Empty<NdBinding>());
}
