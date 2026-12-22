using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace ppiep.Core;

public sealed record DxfVertex(double X, double Y, double Z, double Bulge, int Flags = 0);

public sealed record DxfPolyline(
    string Handle, string Layer, string EntityType,
    IReadOnlyList<DxfVertex> Vertices, bool Closed, double Elevation,
    double[] Extrusion, int Flags);

public sealed record DxfLine(string Handle, string Layer, double X1, double Y1, double X2, double Y2);

public static class DxfDocument
{
    private static readonly double[] DefaultExtrusion = { 0.0, 0.0, 1.0 };

        public static int ReadUnits(byte[] raw)
    {
        var pairs = ReadPairs(raw);
        for (int i = 0; i + 1 < pairs.Count; i++)
        {
            if (pairs[i].Code == 9 && pairs[i].Value == "$INSUNITS")
                return (int)Num(pairs[i + 1].Value, "$INSUNITS");
        }
        return 0;
    }

    public static IReadOnlyList<DxfPolyline> Polylines(byte[] raw) => Parse(raw).Polylines;

    public static IReadOnlyList<DxfLine> Lines(byte[] raw) => Parse(raw).Lines;

    private sealed class Parsed
    {
        public List<DxfPolyline> Polylines { get; } = new();
        public List<DxfLine> Lines { get; } = new();
    }

    private static Parsed Parse(byte[] raw)
    {
        var pairs = ReadPairs(raw);
        var result = new Parsed();
        var section = FindEntitiesSection(pairs);
        if (section is null) return result;

        var blocks = SplitBlocks(pairs, section.Value.Start, section.Value.End);
        for (int b = 0; b < blocks.Count; b++)
        {
            var (type, body) = blocks[b];
            if (type == "LWPOLYLINE")
            {
                result.Polylines.Add(ParseLwPolyline(body));
            }
            else if (type == "POLYLINE")
            {
                var vertices = new List<DxfVertex>();
                int k = b + 1;
                while (k < blocks.Count && blocks[k].Type == "VERTEX")
                {
                    vertices.Add(ParseVertex(blocks[k].Body));
                    k++;
                }
                if (k < blocks.Count && blocks[k].Type == "SEQEND") {  }
                result.Polylines.Add(ParsePolyline(body, vertices));
                b = k - 1;
            }
            else if (type == "LINE")
            {
                result.Lines.Add(new DxfLine(
                    Str(body, 5, string.Empty), Str(body, 8, "0"),
                    Num(body, 10, 0), Num(body, 20, 0), Num(body, 11, 0), Num(body, 21, 0)));
            }
        }
        return result;
    }

    private static DxfPolyline ParseLwPolyline(List<(int Code, string Value)> body)
    {
        var vertices = new List<DxfVertex>();
        double elevation = Num(body, 38, 0);
        double x = 0;
        DxfVertex? current = null;
        foreach (var (code, value) in body)
        {
            switch (code)
            {
                case 10:
                    if (current is not null) vertices.Add(current);
                    x = Num(value, "10");
                    current = new DxfVertex(x, 0, elevation, 0);
                    break;
                case 20:
                    if (current is null) throw new FormatException("LWPOLYLINE vertex has y before x");
                    current = current with { Y = Num(value, "20") };
                    break;
                case 42:
                    if (current is null) throw new FormatException("LWPOLYLINE bulge before vertex");
                    current = current with { Bulge = Num(value, "42") };
                    break;
            }
        }
        if (current is not null) vertices.Add(current);
        return new DxfPolyline(
            Str(body, 5, string.Empty), Str(body, 8, "0"), "LWPOLYLINE", vertices,
            (Int(body, 70, 0) & 1) != 0, elevation, Extrusion(body), Int(body, 70, 0));
    }

    private static DxfPolyline ParsePolyline(List<(int Code, string Value)> body, List<DxfVertex> vertices)
    {
        int flags = Int(body, 70, 0);
        double elevation = Num(body, 30, 0);
        return new DxfPolyline(
            Str(body, 5, string.Empty), Str(body, 8, "0"), "POLYLINE", vertices,
            (flags & 1) != 0, elevation, Extrusion(body), flags);
    }

    private static DxfVertex ParseVertex(List<(int Code, string Value)> body) =>
        new(Num(body, 10, 0), Num(body, 20, 0), Num(body, 30, 0), Num(body, 42, 0), Int(body, 70, 0));

    private static double[] Extrusion(List<(int Code, string Value)> body)
    {
        if (!body.Exists(p => p.Code == 210 || p.Code == 220 || p.Code == 230)) return DefaultExtrusion;
        return new[] { Num(body, 210, 0), Num(body, 220, 0), Num(body, 230, 1) };
    }

    private static (int Start, int End)? FindEntitiesSection(List<(int Code, string Value)> pairs)
    {
        for (int i = 0; i + 1 < pairs.Count; i++)
        {
            if (pairs[i].Code == 0 && pairs[i].Value == "SECTION" && pairs[i + 1].Code == 2 && pairs[i + 1].Value == "ENTITIES")
            {
                for (int j = i + 2; j < pairs.Count; j++)
                    if (pairs[j].Code == 0 && pairs[j].Value == "ENDSEC") return (i + 2, j);
                throw new FormatException("ENTITIES section has no ENDSEC");
            }
        }
        return null;
    }

    private static List<(string Type, List<(int Code, string Value)> Body)> SplitBlocks(
        List<(int Code, string Value)> pairs, int start, int end)
    {
        var blocks = new List<(string, List<(int, string)>)>();
        int i = start;
        while (i < end)
        {
            if (pairs[i].Code != 0) { i++; continue; }
            string type = pairs[i].Value;
            int j = i + 1;
            while (j < end && pairs[j].Code != 0) j++;
            blocks.Add((type, pairs.GetRange(i + 1, j - i - 1)));
            i = j;
        }
        return blocks;
    }

    internal static List<(int Code, string Value)> ReadPairs(byte[] raw)
    {
        if (raw is null) throw new ArgumentNullException(nameof(raw));
        string text;
        try { text = new UTF8Encoding(false, true).GetString(raw); }
        catch (DecoderFallbackException ex) { throw new FormatException("DXF is not valid UTF-8", ex); }
        if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
        var lines = text.Split('\n');
        var pairs = new List<(int, string)>(lines.Length / 2 + 1);
        for (int i = 0; i + 1 < lines.Length; i += 2)
        {
            string codeText = lines[i].TrimEnd('\r').Trim();
            string value = lines[i + 1].TrimEnd('\r');
            if (codeText.Length == 0)
            {
                if (value.Trim().Length == 0) { i--; continue; }
                throw new FormatException("DXF group code is empty");
            }
            if (!int.TryParse(codeText, NumberStyles.Integer, CultureInfo.InvariantCulture, out int code))
                throw new FormatException($"DXF group code is not an integer: '{codeText}'");
            pairs.Add((code, value.Trim()));
        }
        if (pairs.Count == 0) throw new FormatException("DXF contains no group pairs");
        return pairs;
    }

    private static string Str(List<(int Code, string Value)> body, int code, string fallback)
    {
        foreach (var (c, v) in body) if (c == code) return v;
        return fallback;
    }

    private static int Int(List<(int Code, string Value)> body, int code, int fallback)
    {
        foreach (var (c, v) in body) if (c == code) return (int)Num(v, code.ToString(CultureInfo.InvariantCulture));
        return fallback;
    }

    private static double Num(List<(int Code, string Value)> body, int code, double fallback)
    {
        foreach (var (c, v) in body) if (c == code) return Num(v, code.ToString(CultureInfo.InvariantCulture));
        return fallback;
    }

    private static double Num(string value, string what)
    {
        if (!double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture, out double d) || double.IsNaN(d) || double.IsInfinity(d))
            throw new FormatException($"DXF {what} is not a finite number: '{value}'");
        return d;
    }
}
