using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;

public static class DxfWriter
{
    public static byte[] WritePolyline(
        IReadOnlyList<(double X, double Y)> vertices, string layer, string unit, bool closed = false)
    {
        if (vertices is null) throw new ArgumentNullException(nameof(vertices));
        if (vertices.Count < 2) throw new ArgumentException("polyline needs at least two vertices", nameof(vertices));
        if (string.IsNullOrWhiteSpace(layer)) throw new ArgumentException("layer required", nameof(layer));
        if (string.IsNullOrWhiteSpace(unit) || !DxfRouteImport.UnitCodes.TryGetValue(unit.Trim(), out int unitsCode))
            throw new ArgumentException($"unsupported unit: '{unit}' (m, mm, cm, ft, in)", nameof(unit));
        foreach (var (x, y) in vertices)
            if (double.IsNaN(x) || double.IsInfinity(x) || double.IsNaN(y) || double.IsInfinity(y))
                throw new ArgumentException("coordinate is not finite", nameof(vertices));

        string safeLayer = layer.Trim();
        int handle = 0x20;
        string NextHandle() => (handle++).ToString("X", CultureInfo.InvariantCulture);

        var sb = new StringBuilder(256 + vertices.Count * 48);
        void Pair(int code, string value) =>
            sb.Append(code.ToString(CultureInfo.InvariantCulture)).Append('\n').Append(value).Append('\n');

        Pair(0, "SECTION"); Pair(2, "HEADER");
        Pair(9, "$ACADVER"); Pair(1, "AC1009");
        Pair(9, "$INSUNITS"); Pair(70, unitsCode.ToString(CultureInfo.InvariantCulture));
        Pair(0, "ENDSEC");

        Pair(0, "SECTION"); Pair(2, "TABLES");
        Pair(0, "TABLE"); Pair(2, "LAYER"); Pair(70, "1");
        Pair(0, "LAYER"); Pair(2, safeLayer); Pair(70, "0"); Pair(62, "7"); Pair(6, "CONTINUOUS");
        Pair(0, "ENDTAB");
        Pair(0, "ENDSEC");

        Pair(0, "SECTION"); Pair(2, "ENTITIES");
        Pair(0, "POLYLINE"); Pair(5, NextHandle()); Pair(8, safeLayer);
        Pair(66, "1"); Pair(70, closed ? "1" : "0");
        Pair(10, "0"); Pair(20, "0"); Pair(30, "0");
        foreach (var (x, y) in vertices)
        {
            Pair(0, "VERTEX"); Pair(5, NextHandle()); Pair(8, safeLayer);
            Pair(10, Num(x)); Pair(20, Num(y)); Pair(30, "0");
        }
        Pair(0, "SEQEND"); Pair(5, NextHandle());
        Pair(0, "ENDSEC");
        Pair(0, "EOF");

        return new UTF8Encoding(false).GetBytes(sb.ToString());
    }

        public static byte[] WriteEntities(IReadOnlyList<ClipRetained> entities, string layer, string unit)
    {
        if (entities is null) throw new ArgumentNullException(nameof(entities));
        if (string.IsNullOrWhiteSpace(layer)) throw new ArgumentException("layer required", nameof(layer));
        if (string.IsNullOrWhiteSpace(unit) || !DxfRouteImport.UnitCodes.TryGetValue(unit.Trim(), out int unitsCode))
            throw new ArgumentException($"unsupported unit: '{unit}' (m, mm, cm, ft, in)", nameof(unit));
        foreach (var e in entities)
        {
            if (e.Points == null || e.Points.Count == 0)
                throw new ArgumentException("entity has no coordinates: " + e.Id);
            foreach (var p in e.Points)
                if (double.IsNaN(p.X) || double.IsInfinity(p.X) || double.IsNaN(p.Y) || double.IsInfinity(p.Y))
                    throw new ArgumentException("coordinate is not finite: " + e.Id);
            switch (e.Kind)
            {
                case ClipEntityKind.Point:
                    if (e.Points.Count != 1) throw new ArgumentException("POINT needs one position: " + e.Id);
                    break;
                case ClipEntityKind.Line:
                    if (e.Points.Count != 2) throw new ArgumentException("LINE needs two positions: " + e.Id);
                    break;
                case ClipEntityKind.Circle:
                    if (e.Points.Count != 1 || double.IsNaN(e.Radius) || double.IsInfinity(e.Radius) || e.Radius <= 0)
                        throw new ArgumentException("CIRCLE needs center and positive radius: " + e.Id);
                    break;
                case ClipEntityKind.Polyline:
                    if (e.Points.Count < 2) throw new ArgumentException("POLYLINE needs at least two vertices: " + e.Id);
                    break;
                default:
                    throw new ArgumentException("DXF에 저장할 수 없는 객체입니다: " + e.Id, nameof(entities));
            }
        }

        string safeLayer = layer.Trim();
        int handle = 0x20;
        string NextHandle() => (handle++).ToString("X", CultureInfo.InvariantCulture);

        var sb = new StringBuilder(256 + entities.Count * 96);
        void Pair(int code, string value) =>
            sb.Append(code.ToString(CultureInfo.InvariantCulture)).Append('\n').Append(value).Append('\n');

        Pair(0, "SECTION"); Pair(2, "HEADER");
        Pair(9, "$ACADVER"); Pair(1, "AC1009");
        Pair(9, "$INSUNITS"); Pair(70, unitsCode.ToString(CultureInfo.InvariantCulture));
        Pair(0, "ENDSEC");

        Pair(0, "SECTION"); Pair(2, "TABLES");
        Pair(0, "TABLE"); Pair(2, "LAYER"); Pair(70, "1");
        Pair(0, "LAYER"); Pair(2, safeLayer); Pair(70, "0"); Pair(62, "7"); Pair(6, "CONTINUOUS");
        Pair(0, "ENDTAB");
        Pair(0, "ENDSEC");

        Pair(0, "SECTION"); Pair(2, "ENTITIES");
        foreach (var e in entities)
        {
            switch (e.Kind)
            {
                case ClipEntityKind.Point:
                    Pair(0, "POINT"); Pair(5, NextHandle()); Pair(8, safeLayer);
                    Pair(10, Num(e.Points[0].X)); Pair(20, Num(e.Points[0].Y)); Pair(30, "0");
                    break;
                case ClipEntityKind.Line:
                    Pair(0, "LINE"); Pair(5, NextHandle()); Pair(8, safeLayer);
                    Pair(10, Num(e.Points[0].X)); Pair(20, Num(e.Points[0].Y)); Pair(30, "0");
                    Pair(11, Num(e.Points[1].X)); Pair(21, Num(e.Points[1].Y)); Pair(31, "0");
                    break;
                case ClipEntityKind.Circle:
                    Pair(0, "CIRCLE"); Pair(5, NextHandle()); Pair(8, safeLayer);
                    Pair(10, Num(e.Points[0].X)); Pair(20, Num(e.Points[0].Y)); Pair(30, "0");
                    Pair(40, Num(e.Radius));
                    break;
                case ClipEntityKind.Polyline:
                    Pair(0, "POLYLINE"); Pair(5, NextHandle()); Pair(8, safeLayer);
                    Pair(66, "1"); Pair(70, e.Closed ? "1" : "0");
                    Pair(10, "0"); Pair(20, "0"); Pair(30, "0");
                    foreach (var p in e.Points)
                    {
                        Pair(0, "VERTEX"); Pair(5, NextHandle()); Pair(8, safeLayer);
                        Pair(10, Num(p.X)); Pair(20, Num(p.Y)); Pair(30, "0");
                    }
                    Pair(0, "SEQEND"); Pair(5, NextHandle());
                    break;
            }
        }
        Pair(0, "ENDSEC");
        Pair(0, "EOF");

        return new UTF8Encoding(false).GetBytes(sb.ToString());
    }

    private static string Num(double v) => v.ToString("0.############", CultureInfo.InvariantCulture);
}
