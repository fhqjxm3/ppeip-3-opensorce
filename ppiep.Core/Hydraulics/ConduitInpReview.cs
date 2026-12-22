using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace ppiep.Core;

public sealed record ConduitReviewEdit(double? Length, double? Roughness, double? InletOffset, double? OutletOffset,
    double? StartInvert, double? EndInvert, double? Width, double? Height, string Datum, double Tolerance = 0.005,
    string? StartNode = null, string? EndNode = null, string? PublishedLinkId = null);

public sealed record ConduitReviewPlan(IReadOnlyList<CdeChange> Changes, IReadOnlyList<string> Errors);

public sealed class ConduitInpReview
{
    private readonly InpWorkbook _source;
    private readonly ConduitHydraulicData? _saved;
    public string CurrentPublishedLinkId => _saved?.PublishedLinkId ?? Conduit.Link.Id;
    public string SavedDatum => _saved?.Datum ?? "";
    public InpWorkbook.Conduit Conduit { get; }
    public string SourceRevision => _source.SourceSha256;
    public string LengthUnit => _source.LengthUnit;
    public CdeOffsetMode Mode => _source.OffsetConvention == "ELEVATION" ? CdeOffsetMode.ELEVATION : CdeOffsetMode.DEPTH;
    public double? StartNodeInvert { get; }
    public double? EndNodeInvert { get; }
    public double? InitialEndInvert => Evaluate(StartNodeInvert, Conduit.InletOffset);
    public double? FinalEndInvert => Evaluate(EndNodeInvert, Conduit.OutletOffset);
    public double? Width { get; }
    public double? Height { get; }

    private ConduitInpReview(InpWorkbook source, InpWorkbook.Conduit conduit, ConduitHydraulicData? saved)
    {
        _source = source;
        _saved = saved;
        Conduit = conduit;
        if (source.NodeInverts.TryGetValue(conduit.Link.FromNode, out double start)) StartNodeInvert = start;
        if (source.NodeInverts.TryGetValue(conduit.Link.ToNode, out double end)) EndNodeInvert = end;
        var dimensions = conduit.ShapeParameters.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        switch (conduit.Shape)
        {
            case "CIRCULAR":
                Width = Height = Dimension(dimensions, 0);
                break;
            case "RECT_CLOSED":
            case "TRAPEZOIDAL":
                Height = Dimension(dimensions, 0);
                Width = Dimension(dimensions, 1);
                break;
        }
    }

    public static ConduitInpReview Open(byte[] inp, string linkId, ConduitHydraulicData? saved = null)
    {
        var source = InpWorkbook.Parse(inp);
        var conduit = source.Conduits.SingleOrDefault(candidate => candidate.Link.Id == linkId)
            ?? throw new ArgumentException("연결한 INP에서 선택한 관로의 고정 ID를 찾을 수 없습니다.");
        return new ConduitInpReview(source, saved?.Apply(conduit, source.SourceSha256, source.NodeInverts) ?? conduit, saved);
    }

    public ConduitReviewPlan Preview(ConduitReviewEdit edit, byte[] currentInp)
    {
        if (SwmmSnapshotParser.Sha256Hex(currentInp) != SourceRevision)
            throw new InvalidOperationException("INP가 변경됐습니다. 파일을 다시 여세요.");

        var errors = new List<string>();
        var changes = new List<CdeChange>();
        bool validTolerance = ConduitEditEngine.Finite(edit.Tolerance) && edit.Tolerance >= 0;
        if (!validTolerance)
            errors.Add("TOLERANCE_INVALID: 허용오차에는 0 이상의 유한한 수를 입력하세요.");
        if ((edit.InletOffset.HasValue || edit.OutletOffset.HasValue || edit.StartInvert.HasValue || edit.EndInvert.HasValue) &&
            string.IsNullOrWhiteSpace(edit.Datum))
            errors.Add("REFERENCE_BASIS_REQUIRED: 관로와 절점이 공유하는 표고 기준면을 입력하세요.");
        if ((edit.InletOffset.HasValue || edit.OutletOffset.HasValue || edit.StartInvert.HasValue || edit.EndInvert.HasValue) &&
            SavedDatum.Length > 0 && !string.Equals(SavedDatum, edit.Datum.Trim(), StringComparison.OrdinalIgnoreCase))
            errors.Add("DATUM_MISMATCH: 도면에 저장된 관로의 표고 기준면을 사용하세요.");
        if (edit.Length.HasValue && !Positive(edit.Length.Value))
            errors.Add("NONPOSITIVE_LENGTH: 연장은 0보다 큰 유한한 수여야 합니다.");
        if (edit.Roughness.HasValue && (!Positive(edit.Roughness.Value) || edit.Roughness.Value > 1))
            errors.Add("ROUGHNESS_INVALID: Manning 조도계수는 0보다 크고 1 이하여야 합니다.");

        string from = edit.StartNode ?? Conduit.Link.FromNode;
        string to = edit.EndNode ?? Conduit.Link.ToNode;
        bool startChanged = from != Conduit.Link.FromNode;
        bool endChanged = to != Conduit.Link.ToNode;
        if ((startChanged || endChanged) && from == to)
            errors.Add("SELF_CONNECTION_INVALID: 시작과 종점에 서로 다른 절점을 선택하세요.");

        CheckEnd("시작", from, Conduit.InletOffset, edit.InletOffset, edit.StartInvert, startChanged);
        CheckEnd("종점", to, Conduit.OutletOffset, edit.OutletOffset, edit.EndInvert, endChanged);
        if (edit.Width.HasValue || edit.Height.HasValue)
        {
            if (!Width.HasValue || !Height.HasValue)
                errors.Add("SHAPE_SCHEMA_UNKNOWN: 원형·폐쇄형 사각·사다리꼴 단면의 확인된 치수만 검토할 수 있습니다.");
            if ((edit.Width.HasValue && !Positive(edit.Width.Value)) || (edit.Height.HasValue && !Positive(edit.Height.Value)))
                errors.Add("DIMENSION_INVALID: 단면 치수는 0보다 큰 유한한 수여야 합니다.");
            if (Conduit.Shape == "CIRCULAR" && edit.Height.HasValue)
                errors.Add("CIRCULAR_HEIGHT_NOT_APPLICABLE: 원형 관로는 지름만 입력하세요.");
        }

        if (edit.PublishedLinkId != null)
        {
            string target = edit.PublishedLinkId;
            if (!ConduitHydraulicData.ValidPublishedId(target))
                errors.Add("PUBLISHED_ID_INVALID: 공백이나 예약어가 없는 새 관로 ID를 입력하세요.");
            if (target != Conduit.Link.Id &&
                (_source.Topology.Links.Any(link => link.Id != Conduit.Link.Id &&
                    link.Id.Equals(target, StringComparison.OrdinalIgnoreCase)) ||
                    _source.Topology.NodeIds.Contains(target, StringComparer.OrdinalIgnoreCase)))
                errors.Add("ID_COLLISION: 새 관로 ID가 기존 관로 또는 절점과 중복됩니다.");
        }

        if (errors.Count > 0) return new ConduitReviewPlan(Array.Empty<CdeChange>(), errors.AsReadOnly());
        if (edit.PublishedLinkId != null && edit.PublishedLinkId != CurrentPublishedLinkId)
            changes.Add(new CdeChange(changes.Count, "PUBLISHED_LINK_ID", CurrentPublishedLinkId, edit.PublishedLinkId));
        if (startChanged) changes.Add(new CdeChange(changes.Count, "START_NODE", Conduit.Link.FromNode, from));
        if (endChanged) changes.Add(new CdeChange(changes.Count, "END_NODE", Conduit.Link.ToNode, to));
        Add("LENGTH", Conduit.Length, edit.Length);
        Add("ROUGHNESS", Conduit.Roughness, edit.Roughness);
        Add("INLET_OFFSET", Conduit.InletOffset, edit.InletOffset);
        Add("OUTLET_OFFSET", Conduit.OutletOffset, edit.OutletOffset);
        Add(Conduit.Shape == "CIRCULAR" ? "DIAMETER" : "WIDTH", Width, edit.Width);
        Add("HEIGHT", Height, edit.Height);
        return new ConduitReviewPlan(changes.AsReadOnly(), Array.Empty<string>());

        void CheckEnd(string end, string nodeId, double? current, double? proposed, double? independent, bool nodeChanged)
        {
            if (!proposed.HasValue && !independent.HasValue && !nodeChanged) return;
            double? node = _source.NodeInverts.TryGetValue(nodeId, out double value) ? value : (double?)null;
            if (nodeChanged && !node.HasValue)
            {
                errors.Add($"DANGLING_REF: {end} 절점 '{nodeId}'의 INP 관저고를 확인할 수 없습니다.");
                return;
            }
            double? offset = nodeChanged ? proposed : proposed ?? current;
            if (!offset.HasValue || !independent.HasValue || (Mode == CdeOffsetMode.DEPTH && !node.HasValue))
            {
                errors.Add($"END_BASIS_REQUIRED: {end} 단차와 확인용 관저고를 입력하고 절점 관저고를 확인하세요.");
                return;
            }
            if (!ConduitEditEngine.Finite(offset.Value) || !ConduitEditEngine.Finite(independent.Value))
            {
                errors.Add($"HYDRAULIC_VALUE_INVALID: {end} 단차와 확인용 관저고에 유한한 수를 입력하세요.");
                return;
            }
            var calculated = Evaluate(node, offset);
            if (!calculated.HasValue)
                errors.Add($"HYDRAULIC_VALUE_INVALID: {end} 관저고의 계산 범위를 확인하세요.");
            else if (nodeChanged && node.HasValue && calculated.Value < node.Value)
                errors.Add($"OFFSET_BELOW_NODE: {end} 관로 관저고는 연결할 절점 관저고 이상이어야 합니다.");
            else if (validTolerance && Math.Abs(calculated.Value - independent.Value) > edit.Tolerance)
                errors.Add($"INVERT_CONFLICT: {end} 계산 관저고 {Format(calculated)}와 확인값 {Format(independent)}의 차이가 허용오차를 넘습니다.");
        }

        void Add(string field, double? oldValue, double? newValue)
        {
            if (newValue.HasValue && oldValue != newValue)
                changes.Add(new CdeChange(changes.Count, field, Format(oldValue), Format(newValue)));
        }
    }

    public ConduitHydraulicData PrepareWrite(ConduitReviewEdit edit, byte[] currentInp)
    {
        var plan = Preview(edit, currentInp);
        if (plan.Errors.Count > 0) throw new InvalidOperationException(plan.Errors[0]);
        if (plan.Changes.Count == 0) throw new InvalidOperationException("변경할 값이 없습니다.");

        return new ConduitHydraulicData(Conduit.Link.Id, SourceRevision,
            edit.InletOffset.HasValue || edit.OutletOffset.HasValue ? edit.Datum.Trim() : SavedDatum,
            edit.Length ?? _saved?.Length, edit.Roughness ?? _saved?.Roughness,
            edit.InletOffset ?? _saved?.InletOffset, edit.OutletOffset ?? _saved?.OutletOffset,
            edit.Width ?? _saved?.Width, edit.Height ?? _saved?.Height,
            edit.StartNode != null && edit.StartNode != Conduit.Link.FromNode ? edit.StartNode : _saved?.StartNode,
            edit.EndNode != null && edit.EndNode != Conduit.Link.ToNode ? edit.EndNode : _saved?.EndNode, _saved?.SourceKey,
            edit.PublishedLinkId == Conduit.Link.Id ? null : edit.PublishedLinkId ?? _saved?.PublishedLinkId);
    }

    private double? Evaluate(double? node, double? offset)
    {
        if (!offset.HasValue) return null;
        double? value = ConduitEditEngine.EndInvert(Mode, node, offset.Value);
        return value.HasValue && ConduitEditEngine.Finite(value.Value) ? value : null;
    }

    private static double? Dimension(string[] dimensions, int index) =>
        dimensions.Length > index && double.TryParse(dimensions[index], NumberStyles.Float, CultureInfo.InvariantCulture,
            out double value) && Positive(value) ? value : null;

    private static bool Positive(double value) => ConduitEditEngine.Finite(value) && value > 0;
    private static string Format(double? value) => value?.ToString("R", CultureInfo.InvariantCulture) ?? "미지정";
}
