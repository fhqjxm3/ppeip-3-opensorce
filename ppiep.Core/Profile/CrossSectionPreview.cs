using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace ppiep.Core;

public enum CatalogKind { Pipe, Culvert, Manhole }

public enum DimensionRole { Width, Height, Depth, WallThickness }

public enum RenderStyle { Schematic, Dimensioned }

public sealed record CatalogDimension(DimensionRole Role, double Value, string Unit, bool LegacyImport);

public sealed record CatalogSpec(
    string SpecId, CatalogKind Kind, IReadOnlyList<CatalogDimension> Dimensions, string CatalogRevision);

public readonly record struct PreviewSegment(double X1, double Y1, double X2, double Y2, string Label);

public sealed record CrossPreviewResult(
    IReadOnlyList<string> Errors, IReadOnlyList<string> Warnings,
    IReadOnlyList<PreviewSegment> RenderPlan, string Receipt);

public static class CrossSectionPreviewEngine
{
    private static readonly HashSet<string> KnownUnits = new(StringComparer.OrdinalIgnoreCase)
        { "mm", "cm", "m", "in", "ft" };

        public static (double Width, double Height, double Depth, double? WallThickness) ResolveDefaultKindInputs(
        CatalogKind kind, string? unit)
    {
        string? normalizedUnit = unit?.Trim();
        if (normalizedUnit is null)
            throw new ArgumentException("mm, cm, m, in, ft 중 하나의 단위를 명시해야 합니다.", nameof(unit));
        if (normalizedUnit.Length == 0 || !KnownUnits.Contains(normalizedUnit))
            throw new ArgumentException("mm, cm, m, in, ft 중 하나의 단위를 명시해야 합니다.", nameof(unit));

        var values = kind switch
        {
            CatalogKind.Pipe => (Width: 600.0, Height: 600.0, Depth: 1800.0, WallThickness: (double?)null),
            CatalogKind.Culvert => (Width: 1500.0, Height: 1500.0, Depth: 3100.0, WallThickness: (double?)200.0),
            CatalogKind.Manhole => (Width: 1200.0, Height: 1500.0, Depth: 3000.0, WallThickness: (double?)150.0),
            _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "지원하지 않는 제원 종류입니다."),
        };
        double factor = normalizedUnit.ToLowerInvariant() switch
        {
            "mm" => 1.0,
            "cm" => 1.0 / 10.0,
            "m" => 1.0 / 1000.0,
            "in" => 1.0 / 25.4,
            "ft" => 1.0 / 304.8,
            _ => throw new ArgumentException("mm, cm, m, in, ft 중 하나의 단위를 명시해야 합니다.", nameof(unit)),
        };
        return (values.Width * factor, values.Height * factor, values.Depth * factor,
            values.WallThickness.HasValue ? values.WallThickness.Value * factor : null);
    }

        public static string FormatDimensionLabel(
        CatalogKind kind, string dimensionSegmentLabel, double value, string unit, bool minimumCoverApplied = false)
    {
        if (dimensionSegmentLabel.StartsWith("dim-width", StringComparison.Ordinal))
            return kind == CatalogKind.Pipe ? $"외경 {value:0.##} {unit}" : $"내공 폭 {value:0.##} {unit}";
        if (dimensionSegmentLabel.StartsWith("dim-height", StringComparison.Ordinal))
            return kind == CatalogKind.Pipe ? $"외경 {value:0.##} {unit}" : $"내공 높이 {value:0.##} {unit}";
        if (dimensionSegmentLabel.StartsWith("dim-wall", StringComparison.Ordinal))
            return $"벽체 {value:0.##} {unit}";
        return minimumCoverApplied
            ? $"깊이 {value:0.##} {unit} (최소토피 반영)"
            : $"깊이 {value:0.##} {unit}";
    }

        public static CrossPreviewResult Preview(CatalogSpec spec, RenderStyle style, double frameWidth, double frameHeight)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var segments = new List<PreviewSegment>();
        if (string.IsNullOrWhiteSpace(spec.CatalogRevision))
            errors.Add("STALE_CATALOG: catalog revision 명시 필수.");
        if (frameWidth <= 0 || frameHeight <= 0)
            errors.Add("INVALID_GEOMETRY: preview frame 양수 명시 필수.");
        if (spec.Dimensions.Count == 0)
            errors.Add("INVALID_GEOMETRY: 치수 0건.");
        var byRole = new Dictionary<DimensionRole, CatalogDimension>();
        foreach (var d in spec.Dimensions)
        {
            if (string.IsNullOrWhiteSpace(d.Unit))
            { errors.Add($"UNKNOWN_UNIT: {d.Role} 단위 명시 필수(크기 추론 금지)."); continue; }
            if (!KnownUnits.Contains(d.Unit.Trim()))
            { errors.Add($"UNKNOWN_UNIT: 미지원 단위 '{d.Unit}' — {d.Role}."); continue; }
            if (double.IsNaN(d.Value) || double.IsInfinity(d.Value) || d.Value <= 0)
            { errors.Add($"INVALID_GEOMETRY: {d.Role} 값 양수·유한 필수 — {d.Value}."); continue; }
            if (d.LegacyImport)
                warnings.Add($"LEGACY_TAGGED: {d.Role} legacy threshold import 명시 태그 수용(값 {d.Value} {d.Unit}).");
            if (byRole.ContainsKey(d.Role))
                errors.Add($"INVALID_GEOMETRY: 치수 역할 중복 — {d.Role}.");
            else
                byRole[d.Role] = d;
        }
        if (errors.Count == 0)
        {
            double w = byRole.TryGetValue(DimensionRole.Width, out var wd) ? wd.Value : 0;
            double h = byRole.TryGetValue(DimensionRole.Height, out var ht) ? ht.Value : 0;
            double depth = byRole.TryGetValue(DimensionRole.Depth, out var dp) ? dp.Value : 0;
            var units = byRole.Values.Select(d => d.Unit.Trim().ToLowerInvariant()).Distinct().ToList();
            if (units.Count > 1)
                errors.Add("UNKNOWN_UNIT: 치수 간 단위 혼용 — 단일 단위 명시 필수(자동 환산 금지).");
            else if (spec.Kind == CatalogKind.Pipe && Math.Abs(w - h) > 1e-6)
                errors.Add("INVALID_GEOMETRY: 원형관은 외경 기준 폭과 높이가 같아야 합니다.");
            else
            {
                double nominalThickness = byRole.TryGetValue(DimensionRole.WallThickness, out var wallDim)
                    ? wallDim.Value
                    : spec.Kind == CatalogKind.Pipe ? Math.Max(Math.Min(w, h) * 0.08, 1e-6)
                    : spec.Kind == CatalogKind.Culvert
                        ? Math.Max(Math.Min(w, h) * 0.133, ToUnit(0.20, units[0]))
                        : Math.Max(Math.Min(w, h) * 0.12, 1e-6);
                double outerW = spec.Kind == CatalogKind.Pipe ? w : w + 2.0 * nominalThickness;
                double outerH = spec.Kind == CatalogKind.Pipe ? h : h + 2.0 * nominalThickness;
                double minimumCover = ToUnit(1.20, units[0]);
                double effectiveDepth = depth;
                double cover = depth - outerH;
                if (cover < minimumCover)
                {
                    effectiveDepth = outerH + minimumCover;
                    warnings.Add($"MINIMUM_COVER_PREVIEW: 입력 매설깊이 {depth:0.##} {units[0]}의 토피고({cover:0.##} {units[0]})가 최소 토피(1.20m) 미만이므로 참고도에 최소 토피 1.20m를 반영했습니다.");
                }
                double scale = Math.Min(frameWidth / Math.Max(outerW, 1e-6),
                    frameHeight / Math.Max(outerH + effectiveDepth, 1e-6)) * 0.8;
                double cw = outerW * scale, ch = outerH * scale, cd = effectiveDepth * scale;
                double wall = nominalThickness * scale;
                double x0 = (frameWidth - cw) / 2, groundY = frameHeight - 8.0;
                double y0 = groundY - cd;
                segments.Add(new PreviewSegment(0, groundY, frameWidth, groundY, "ground"));
                if (spec.Kind == CatalogKind.Pipe && nominalThickness * 2.0 >= Math.Min(w, h))
                    errors.Add("INVALID_GEOMETRY: 벽체 두께는 단면 폭·높이의 절반보다 작아야 합니다.");
                else if (spec.Kind == CatalogKind.Pipe)
                {
                    double diameter = Math.Min(w, h) * scale;
                    double radius = diameter / 2.0;
                    double cx = x0 + cw / 2.0, cy = y0 + ch / 2.0;
                    double innerRadius = Math.Max(0, radius - nominalThickness * scale);
                    for (int i = 0; i < 36; i++)
                    {
                        double a0 = (i * 10.0) * Math.PI / 180.0;
                        double a1 = ((i + 1) * 10.0) * Math.PI / 180.0;
                        segments.Add(new PreviewSegment(cx + radius * Math.Cos(a0), cy + radius * Math.Sin(a0),
                            cx + radius * Math.Cos(a1), cy + radius * Math.Sin(a1), "pipe-outer-" + i.ToString("00", CultureInfo.InvariantCulture)));
                        segments.Add(new PreviewSegment(cx + innerRadius * Math.Cos(a0), cy + innerRadius * Math.Sin(a0),
                            cx + innerRadius * Math.Cos(a1), cy + innerRadius * Math.Sin(a1), "pipe-inner-" + i.ToString("00", CultureInfo.InvariantCulture)));
                    }
                    segments.Add(new PreviewSegment(cx - radius * 1.18, cy, cx + radius * 1.18, cy, "center-h"));
                    segments.Add(new PreviewSegment(cx, cy - radius * 1.18, cx, cy + radius * 1.18, "center-v"));
                }
                else if (spec.Kind == CatalogKind.Culvert)
                {
                    AddRectangle(segments, x0, y0, cw, ch, "Culvert");
                    double ix = x0 + wall, iy = y0 + wall, iw = w * scale, ih = h * scale;
                    AddRectangle(segments, ix, iy, iw, ih, "culvert-inner");
                    double haunch = Math.Min(wall * 0.65, Math.Min(iw, ih) * 0.25);
                    segments.Add(new PreviewSegment(ix, iy + ih, ix + haunch, iy + ih - haunch, "culvert-haunch-tl"));
                    segments.Add(new PreviewSegment(ix + iw, iy + ih, ix + iw - haunch, iy + ih - haunch, "culvert-haunch-tr"));
                    segments.Add(new PreviewSegment(ix, iy, ix + haunch, iy + haunch, "culvert-haunch-bl"));
                    segments.Add(new PreviewSegment(ix + iw, iy, ix + iw - haunch, iy + haunch, "culvert-haunch-br"));
                    double apron = Math.Max(4.0, wall * 0.25);
                    segments.Add(new PreviewSegment(x0 - apron, y0 - apron, x0 + cw + apron, y0 - apron, "culvert-lean-concrete"));
                }
                else
                {
                    AddRectangle(segments, x0, y0, cw, ch, "manhole-wall");
                    double innerW = w * scale, innerH = h * scale;
                    AddRectangle(segments, x0 + wall, y0 + wall, innerW, innerH, "manhole-inner");
                    double slab = Math.Max(wall * 0.55, ch * 0.045);
                    segments.Add(new PreviewSegment(x0 - wall * 0.35, y0, x0 + cw + wall * 0.35, y0, "manhole-base-top"));
                    segments.Add(new PreviewSegment(x0 - wall * 0.35, y0 - slab, x0 + cw + wall * 0.35, y0 - slab, "manhole-base-bottom"));
                    segments.Add(new PreviewSegment(x0 - wall * 0.35, y0, x0 - wall * 0.35, y0 - slab, "manhole-base-left"));
                    segments.Add(new PreviewSegment(x0 + cw + wall * 0.35, y0, x0 + cw + wall * 0.35, y0 - slab, "manhole-base-right"));
                    double benchY = y0 + wall + Math.Max(4, ch * 0.06);
                    segments.Add(new PreviewSegment(x0 + wall, benchY, x0 + cw * 0.36, benchY + Math.Max(4, wall * 0.25), "manhole-bench-left"));
                    segments.Add(new PreviewSegment(x0 + cw * 0.36, benchY + Math.Max(4, wall * 0.25), x0 + cw * 0.64, benchY + Math.Max(4, wall * 0.25), "manhole-bench-channel"));
                    segments.Add(new PreviewSegment(x0 + cw * 0.64, benchY + Math.Max(4, wall * 0.25), x0 + cw - wall, benchY, "manhole-bench-right"));
                    double coneHeight = Math.Min(cd * 0.45, ch * 0.24);
                    double neckWidth = Math.Min(cw * 0.82, cw * Math.Min(ToUnit(0.648, units[0]) / Math.Max(w, 1e-6), 0.82));
                    double neckX = x0 + (cw - neckWidth) / 2.0;
                    double coneTop = Math.Min(groundY, y0 + ch + coneHeight);
                    double coneBottom = y0 + ch;
                    segments.Add(new PreviewSegment(x0, coneBottom, neckX, coneTop, "manhole-cone-left"));
                    segments.Add(new PreviewSegment(x0 + cw, coneBottom, neckX + neckWidth, coneTop, "manhole-cone-right"));
                    segments.Add(new PreviewSegment(neckX, coneTop, neckX, groundY, "manhole-neck-left"));
                    segments.Add(new PreviewSegment(neckX + neckWidth, coneTop, neckX + neckWidth, groundY, "manhole-neck-right"));
                    segments.Add(new PreviewSegment(neckX - 4, groundY, neckX + neckWidth + 4, groundY, "manhole-cover"));
                    int rungs = 4;
                    for (int i = 1; i <= rungs; i++)
                    {
                        double ry = y0 + slab + (ch - slab) * i / (rungs + 1.0);
                        segments.Add(new PreviewSegment(x0 + wall, ry, x0 + wall + Math.Max(5, wall * 0.35), ry, "manhole-ladder-" + i.ToString("00", CultureInfo.InvariantCulture)));
                    }
                }
                if (style == RenderStyle.Dimensioned)
                {
                    double dimX = spec.Kind == CatalogKind.Pipe ? x0 : x0 + wall;
                    double dimY = spec.Kind == CatalogKind.Pipe ? y0 : y0 + wall;
                    double dimW = spec.Kind == CatalogKind.Pipe ? cw : w * scale;
                    double dimH = spec.Kind == CatalogKind.Pipe ? ch : h * scale;
                    double dimOffset = Math.Max(10.0, Math.Min(frameWidth, frameHeight) * 0.045);
                    double widthDimY = y0 - dimOffset;
                    double heightDimX = x0 + cw + dimOffset;
                    segments.Add(new PreviewSegment(dimX, widthDimY, dimX + dimW, widthDimY, $"dim-width={w}"));
                    segments.Add(new PreviewSegment(dimX, widthDimY - dimOffset * 0.35, dimX, widthDimY + dimOffset * 0.35, "ext-width-left"));
                    segments.Add(new PreviewSegment(dimX + dimW, widthDimY - dimOffset * 0.35, dimX + dimW, widthDimY + dimOffset * 0.35, "ext-width-right"));
                    segments.Add(new PreviewSegment(heightDimX, dimY, heightDimX, dimY + dimH, $"dim-height={h}"));
                    segments.Add(new PreviewSegment(heightDimX - dimOffset * 0.35, dimY, heightDimX + dimOffset * 0.35, dimY, "ext-height-bottom"));
                    segments.Add(new PreviewSegment(heightDimX - dimOffset * 0.35, dimY + dimH, heightDimX + dimOffset * 0.35, dimY + dimH, "ext-height-top"));
                    if (effectiveDepth > 0)
                        segments.Add(new PreviewSegment(x0 - 8, groundY, x0 - 8, y0,
                            FormattableString.Invariant($"dim-depth={effectiveDepth}")));
                    if (byRole.ContainsKey(DimensionRole.WallThickness))
                        segments.Add(new PreviewSegment(heightDimX + dimOffset, widthDimY,
                            heightDimX + dimOffset + wall, widthDimY,
                            $"dim-wall={nominalThickness}"));
                }
            }
        }
        string receipt = $"PREVIEW|kind={spec.Kind}|style={style}|segments={segments.Count}|errors={errors.Count}|NOT_STRUCTURAL_APPROVAL(시공 승인·구조 검증 아님)|read-only(무변경)";
        return new CrossPreviewResult(errors, warnings, segments, receipt);
    }

    private static void AddRectangle(List<PreviewSegment> segments, double x, double y, double w, double h, string prefix)
    {
        segments.Add(new PreviewSegment(x, y, x + w, y, prefix + "-bottom"));
        segments.Add(new PreviewSegment(x + w, y, x + w, y + h, prefix + "-right"));
        segments.Add(new PreviewSegment(x + w, y + h, x, y + h, prefix + "-top"));
        segments.Add(new PreviewSegment(x, y + h, x, y, prefix + "-left"));
    }

    private static double ToUnit(double meters, string unit) => unit.Trim().ToLowerInvariant() switch
    {
        "mm" => meters * 1000.0,
        "cm" => meters * 100.0,
        "m" => meters,
        "ft" => meters / 0.3048,
        "in" => meters / 0.0254,
        _ => meters,
    };
}

public sealed record CatalogEntry(
    string SpecId, string DisplayName, CatalogKind Kind, IReadOnlyList<CatalogDimension> Dimensions, string Revision, DateTimeOffset SavedAt);

public sealed record CatalogSaveReceipt(
    string SpecId, string DisplayName, string Revision, DateTimeOffset SavedAt, bool WasAlreadyLatest);

public sealed class CatalogStore
{
    private const string Schema = "ppiep.catalog.v1";
    private readonly string _path;
    public CatalogStore(string path) { _path = path; }

    private List<JsonElement> LoadVersions()
    {
        if (!File.Exists(_path)) return new List<JsonElement>();
        using var doc = JsonDocument.Parse(File.ReadAllText(_path));
        if (doc.RootElement.GetProperty("schema").GetString() != Schema)
            throw new InvalidDataException("카탈로그 스키마 불일치: " + _path);
        return doc.RootElement.GetProperty("versions").EnumerateArray().Select(v => v.Clone()).ToList();
    }

        public string? LatestRevision()
    {
        var all = LoadVersions();
        return all.Count == 0 ? null : all[all.Count - 1].GetProperty("revision").GetString();
    }

        public int VersionCount() => LoadVersions().Count;

        public CatalogSaveReceipt SaveEntry(CatalogSpec spec, string? displayName = null, string? expectedRevision = null)
    {
        var check = CrossSectionPreviewEngine.Preview(spec, RenderStyle.Schematic, 100, 100);
        if (check.Errors.Count > 0)
            throw new InvalidOperationException("검증 실패 제원 저장 불가: " + string.Join("; ", check.Errors));

        string trimmedName = displayName?.Trim() ?? string.Empty;
        string name = trimmedName.Length == 0 ? FormatOfficialSpecName(spec) : trimmedName;
        string revision = ComputeRevision(spec);
        var all = LoadVersions();
        string? current = all.Count == 0 ? null : StringOf(all[all.Count - 1], "revision");
        if (expectedRevision != null && !string.Equals(current, expectedRevision, StringComparison.Ordinal))
            throw new InvalidOperationException($"STALE_CATALOG: expected {expectedRevision} ≠ current {current ?? "(없음)"}.");

        JsonElement? latest = LatestVersionFor(all, spec.SpecId);
        if (latest != null && !IsDeleted(latest.Value)
            && string.Equals(StringOf(latest.Value, "revision"), revision, StringComparison.Ordinal)
            && string.Equals(StringOf(latest.Value, "displayName"), name, StringComparison.Ordinal))
        {
            return new CatalogSaveReceipt(spec.SpecId, name, revision, SavedAtOf(latest.Value), WasAlreadyLatest: true);
        }

        DateTimeOffset now = DateTimeOffset.UtcNow;
        all.Add(VersionRecord(spec.SpecId, spec.Kind, spec.Dimensions, revision, name, now, deleted: false));
        WriteAll(all);
        return new CatalogSaveReceipt(spec.SpecId, name, revision, now, WasAlreadyLatest: false);
    }

        public string Save(CatalogSpec spec, string? expectedRevision)
        => SaveEntry(spec, null, expectedRevision).Revision;

        public IReadOnlyList<CatalogEntry> ListEntries()
    {
        var latestById = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        foreach (JsonElement version in LoadVersions())
        {
            latestById[StringOf(version, "specId")] = version;
        }

        var entries = new List<CatalogEntry>();
        foreach (JsonElement version in latestById.Values)
        {
            if (!IsDeleted(version) && TryToEntry(version, out CatalogEntry? entry) && entry != null)
            {
                entries.Add(entry);
            }
        }

        return entries.OrderByDescending(e => e.SavedAt).ToList();
    }

        public CatalogEntry? FindBySpecId(string specId)
    {
        JsonElement? latest = LatestVersionFor(LoadVersions(), specId);
        if (latest == null || IsDeleted(latest.Value)) return null;
        return TryToEntry(latest.Value, out CatalogEntry? entry) ? entry : null;
    }

        public bool Delete(string specId)
    {
        var all = LoadVersions();
        JsonElement? latest = LatestVersionFor(all, specId);
        if (latest == null || IsDeleted(latest.Value)) return false;
        if (!TryToEntry(latest.Value, out CatalogEntry? entry) || entry == null) return false;

        all.Add(VersionRecord(entry.SpecId, entry.Kind, entry.Dimensions, entry.Revision, entry.DisplayName, DateTimeOffset.UtcNow, deleted: true));
        WriteAll(all);
        return true;
    }

        public static string FormatOfficialSpecName(CatalogSpec spec)
    {
        CatalogDimension? w = FindDim(spec.Dimensions, DimensionRole.Width);
        CatalogDimension? h = FindDim(spec.Dimensions, DimensionRole.Height);
        CatalogDimension? d = FindDim(spec.Dimensions, DimensionRole.Depth);
        string unit = (w ?? spec.Dimensions.FirstOrDefault())?.Unit?.Trim() ?? string.Empty;
        string ws = FormatNumber(w?.Value ?? 0);
        string hs = FormatNumber(h?.Value ?? 0);
        switch (spec.Kind)
        {
            case CatalogKind.Pipe:
                return $"원형관 D{ws} ({ws}×{hs}{unit}"
                    + (d == null ? ")" : $", 매설 {FormatNumber(d.Value)}{unit})");
            case CatalogKind.Culvert:
                return $"박스암거 {ws}×{hs}{unit}"
                    + (d == null ? string.Empty : $" (매설 {FormatNumber(d.Value)}{unit})");
            default:
                return $"맨홀 Φ{ws}×{hs}{unit}"
                    + (d == null ? string.Empty : $" (매설 {FormatNumber(d.Value)}{unit})");
        }
    }

    private static string FormatNumber(double value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    private static CatalogDimension? FindDim(IReadOnlyList<CatalogDimension> dims, DimensionRole role)
    {
        foreach (CatalogDimension dim in dims)
        {
            if (dim.Role == role) return dim;
        }

        return null;
    }

    private static string ComputeRevision(CatalogSpec spec) => SwmmSnapshotParser.Sha256Hex(Encoding.UTF8.GetBytes(
        spec.SpecId + "|" + spec.Kind + "|" + string.Join(";", spec.Dimensions
            .OrderBy(d => d.Role).Select(d => $"{d.Role}:{d.Value}:{d.Unit}:{d.LegacyImport}"))));

    private static JsonElement? LatestVersionFor(List<JsonElement> all, string specId)
    {
        for (int i = all.Count - 1; i >= 0; i--)
        {
            if (string.Equals(StringOf(all[i], "specId"), specId, StringComparison.Ordinal)) return all[i];
        }

        return null;
    }

    private static bool IsDeleted(JsonElement version) =>
        version.TryGetProperty("deleted", out JsonElement flag) && flag.ValueKind == JsonValueKind.True;

    private static string StringOf(JsonElement obj, string property) =>
        obj.TryGetProperty(property, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static DateTimeOffset SavedAtOf(JsonElement version) =>
        DateTimeOffset.TryParse(StringOf(version, "savedAt"), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out DateTimeOffset savedAt)
            ? savedAt
            : DateTimeOffset.MinValue;

        private static bool TryToEntry(JsonElement version, out CatalogEntry? entry)
    {
        entry = null;
        if (!Enum.TryParse(StringOf(version, "kind"), out CatalogKind kind)) return false;
        string specId = StringOf(version, "specId");
        string revision = StringOf(version, "revision");
        if (specId.Length == 0 || revision.Length == 0) return false;

        var dims = new List<CatalogDimension>();
        if (version.TryGetProperty("dimensions", out JsonElement dimEls) && dimEls.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement d in dimEls.EnumerateArray())
            {
                if (!Enum.TryParse(StringOf(d, "role"), out DimensionRole role)) continue;
                if (!d.TryGetProperty("value", out JsonElement valueEl) || valueEl.ValueKind != JsonValueKind.Number) continue;
                bool legacy = d.TryGetProperty("legacyImport", out JsonElement legacyEl) && legacyEl.ValueKind == JsonValueKind.True;
                dims.Add(new CatalogDimension(role, valueEl.GetDouble(), StringOf(d, "unit"), legacy));
            }
        }

        var spec = new CatalogSpec(specId, kind, dims, revision);
        string name = StringOf(version, "displayName").Trim();
        if (name.Length == 0) name = FormatOfficialSpecName(spec);
        entry = new CatalogEntry(specId, name, kind, dims, revision, SavedAtOf(version));
        return true;
    }

    private static JsonElement VersionRecord(string specId, CatalogKind kind, IReadOnlyList<CatalogDimension> dims,
        string revision, string displayName, DateTimeOffset savedAt, bool deleted)
    {
        var record = new Dictionary<string, object?>
        {
            ["specId"] = specId,
            ["displayName"] = displayName,
            ["kind"] = kind.ToString(),
            ["revision"] = revision,
            ["dimensions"] = dims.Select(d => new Dictionary<string, object?>
            {
                ["role"] = d.Role.ToString(), ["value"] = d.Value, ["unit"] = d.Unit, ["legacyImport"] = d.LegacyImport,
            }).ToList(),
            ["savedAt"] = savedAt.ToString("O", CultureInfo.InvariantCulture),
        };
        if (deleted) record["deleted"] = true;
        using JsonDocument doc = JsonDocument.Parse(JsonSerializer.Serialize(record));
        return doc.RootElement.Clone();
    }

    private void WriteAll(List<JsonElement> all)
    {
        string json = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["schema"] = Schema,
            ["versions"] = all,
        }, new JsonSerializerOptions { WriteIndented = true });
        WBlockBatchEngine.AtomicWrite(_path, Encoding.UTF8.GetBytes(json));
    }
}
