using System;
using System.Collections.Generic;
using System.Linq;

namespace ppiep.Core;

public sealed record DxfRouteResult(
    string Handle, string Layer, int UnitsCode, IReadOnlyList<DxfVertex> Vertices, string SourceSha256);

public static class DxfRouteImport
{
    public const string Note =
        "Read-only extraction; result hash identifies derived JSON, not the original DXF.";

        public static readonly IReadOnlyDictionary<string, int> UnitCodes =
        new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
        {
            ["in"] = 1, ["ft"] = 2, ["mm"] = 4, ["cm"] = 5, ["m"] = 6,
        };

    public static DxfRouteResult Import(byte[] raw, string handle, string distanceUnit)
    {
        if (raw is null) throw new ArgumentNullException(nameof(raw));
        if (string.IsNullOrWhiteSpace(handle)) throw new ArgumentException("handle required", nameof(handle));
        if (string.IsNullOrWhiteSpace(distanceUnit)) throw new ArgumentException("distance_unit required", nameof(distanceUnit));
        if (!UnitCodes.TryGetValue(distanceUnit.Trim(), out int expectedUnits))
            throw new ArgumentException($"unsupported unit: '{distanceUnit}' (m, mm, cm, ft, in)", nameof(distanceUnit));

        int units = DxfDocument.ReadUnits(raw);
        if (units != expectedUnits)
            throw new ArgumentException(
                $"DXF units do not match explicit distance_unit (dxf $INSUNITS={units}, expected {expectedUnits})");

        var matches = DxfDocument.Polylines(raw)
            .Where(p => string.Equals(p.Handle, handle.Trim(), StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (matches.Count != 1)
            throw new ArgumentException(
                $"handle must identify exactly one modelspace polyline (matched {matches.Count})", nameof(handle));

        var poly = matches[0];
        var reasons = new List<string>();

        if (poly.EntityType == "POLYLINE")
        {
            if ((poly.Flags & 8) != 0) reasons.Add("NOT_2D_POLYLINE");
            if ((poly.Flags & ~129) != 0 || poly.Vertices.Any(v => v.Flags != 0))
                reasons.Add("FITTED_OR_SPECIAL_VERTICES");
        }
        if (poly.Closed) reasons.Add("CLOSED");
        if (poly.Extrusion.Length != 3
            || poly.Extrusion[0] != 0.0 || poly.Extrusion[1] != 0.0 || poly.Extrusion[2] != 1.0)
            reasons.Add("NONDEFAULT_PLANE");
        if (poly.Elevation != 0.0) reasons.Add("NONZERO_ELEVATION");
        if (poly.Vertices.Any(v => v.Bulge != 0.0)) reasons.Add("ARC_SEGMENT");

        if (reasons.Count > 0)
            throw new ArgumentException("unsupported polyline: " + string.Join(", ", reasons));
        if (poly.Vertices.Count < 2)
            throw new ArgumentException("polyline needs at least two vertices");

        return new DxfRouteResult(
            poly.Handle, poly.Layer, units, poly.Vertices,
            JsonContracts.Sha256Hex(raw));
    }
}
