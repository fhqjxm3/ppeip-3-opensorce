using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;

namespace ppiep.Core;

public enum ClipPredicate { Contained, CentroidInside, Intersects }

public enum ClipEntityKind { Point, Line, Polyline, Circle, Text, MText }

public sealed record ClipPoint(double X, double Y);

public sealed record ClipCandidate(
    string Id, ClipEntityKind Kind, IReadOnlyList<ClipPoint> Points,
    double Radius = 0, bool Closed = false);

public sealed record ClipBoundary(IReadOnlyList<ClipPoint> Vertices);

public sealed record ClipRetained(
    string Id, ClipEntityKind Kind, IReadOnlyList<ClipPoint> Points,
    double Radius, bool Closed);

public sealed record ClipExcluded(string Id, string Reason);

public sealed record ClipCopyPlan(
    ClipPredicate Predicate,
    double Tolerance,
    string Plane,
    string Revision,
    IReadOnlyList<ClipRetained> Retained,
    IReadOnlyList<ClipExcluded> Excluded,
    IReadOnlyList<string> LossReport);

public static class ClipCopyEngine
{
        public static void PublishNewFile(string path, byte[] bytes)
    {
        string target = Path.GetFullPath(path);
        if (File.Exists(target))
            throw new IOException("이미 같은 이름의 파일이 있습니다. 다른 이름으로 저장하세요.");

        string directory = Path.GetDirectoryName(target)!;
        Directory.CreateDirectory(directory);
        string temporary = Path.Combine(directory, ".ppiep-clip-" + Guid.NewGuid().ToString("N") + ".tmp");
        bool ownsTemporary = false;
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                ownsTemporary = true;
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush(true);
            }
            string expected = SwmmSnapshotParser.Sha256Hex(bytes);
            if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(temporary)) != expected)
                throw new IOException("저장 준비 파일의 내용이 일치하지 않습니다.");

            File.Move(temporary, target);
            ownsTemporary = false;
            if (SwmmSnapshotParser.Sha256Hex(File.ReadAllBytes(target)) != expected)
                throw new IOException("저장된 파일의 내용이 일치하지 않습니다.");
        }
        finally
        {
            if (ownsTemporary)
                File.Delete(temporary);
        }
    }


    private const int MaxBoundaryVertices = 2000;
    private const int MaxCandidates = 5000;
    private const long MaxIntersectEdgeProduct = 25_000_000;

        public static string ComputeRevision(IReadOnlyList<ClipCandidate> candidates)
    {
        if (candidates == null) throw new ArgumentNullException(nameof(candidates));
        var array = new JsonArray();
        foreach (var c in candidates)
        {
            var pts = new JsonArray();
            foreach (var p in c.Points)
                pts.Add(JsonValue.Create(p.X.ToString("R", CultureInfo.InvariantCulture) + "," +
                                           p.Y.ToString("R", CultureInfo.InvariantCulture)));
            array.Add(new JsonObject
            {
                ["id"] = c.Id,
                ["kind"] = c.Kind.ToString(),
                ["points"] = pts,
                ["radius"] = c.Radius.ToString("R", CultureInfo.InvariantCulture),
                ["closed"] = c.Closed,
            });
        }
        return SwmmSnapshotParser.Sha256Hex(JsonCanonical.Serialize(array));
    }

        public static string ComputeRevision(ClipBoundary boundary, IReadOnlyList<ClipCandidate> candidates,
        IReadOnlyList<string> extractionLoss)
    {
        var points = new JsonArray();
        foreach (var point in boundary.Vertices)
            points.Add(new JsonArray(point.X.ToString("R", CultureInfo.InvariantCulture),
                point.Y.ToString("R", CultureInfo.InvariantCulture)));
        var losses = new JsonArray();
        foreach (string reason in extractionLoss) losses.Add(JsonValue.Create(reason));
        return SwmmSnapshotParser.Sha256Hex(JsonCanonical.Serialize(new JsonObject
        {
            ["boundary"] = points,
            ["candidates"] = ComputeRevision(candidates),
            ["extraction_loss"] = losses,
        }));
    }

        public static ClipCopyPlan Plan(
        ClipBoundary boundary,
        IReadOnlyList<ClipCandidate> candidates,
        ClipPredicate predicate,
        double tolerance,
        string plane,
        string revision) => Plan(boundary, candidates, predicate, tolerance, plane, revision, useCadClipboard: false);

    public static ClipCopyPlan Plan(
        ClipBoundary boundary,
        IReadOnlyList<ClipCandidate> candidates,
        ClipPredicate predicate,
        double tolerance,
        string plane,
        string revision,
        bool useCadClipboard)
    {
        if (boundary == null) throw new ArgumentNullException(nameof(boundary));
        if (candidates == null) throw new ArgumentNullException(nameof(candidates));
        if (string.IsNullOrEmpty(revision)) throw new ArgumentException("revision 필수", nameof(revision));
        if (double.IsNaN(tolerance) || double.IsInfinity(tolerance) || tolerance < 0)
            throw new ArgumentException("tolerance는 0 이상의 유한수여야 합니다(기본값 없음)");
        if (!string.Equals(plane, "XY", StringComparison.Ordinal))
            throw new ArgumentException("미지원 평면: " + plane + " (XY만 지원 — NOT_APPLIED)");

        var poly = NormalizeBoundary(boundary.Vertices);
        if (poly.Count < 3)
            throw new ArgumentException("경계 정점이 3개 미만(폐합 폴리선 필요)");
        if (poly.Count > MaxBoundaryVertices)
            throw new ArgumentException($"경계 정점 한계 초과({poly.Count} > {MaxBoundaryVertices})");
        foreach (var p in poly)
            if (!Finite(p)) throw new ArgumentException("경계 좌표가 비유한수");
        if (Math.Abs(Area(poly)) < 1e-12)
            throw new ArgumentException("경계 면적이 0(영면적 거절)");
        if (SelfIntersects(poly))
            throw new ArgumentException("경계 자기교차(UNSUPPORTED)");

        if (candidates.Count > MaxCandidates)
            throw new ArgumentException($"후보 한계 초과({candidates.Count} > {MaxCandidates})");

        var retained = new List<ClipRetained>();
        var excluded = new List<ClipExcluded>();
        var loss = new List<string>();
        long boundaryEdges = poly.Count;

        foreach (var c in candidates)
        {
            string? invalid = ValidateCandidate(c);
            if (invalid != null) { excluded.Add(new ClipExcluded(c.Id, invalid)); loss.Add(c.Id + ": " + invalid); continue; }

            if (IsCadText(c.Kind) && !useCadClipboard)
            {
                excluded.Add(new ClipExcluded(c.Id, "문자는 CAD 클립보드로 복사할 수 있습니다."));
                continue;
            }

            if (predicate != ClipPredicate.CentroidInside && c.Kind == ClipEntityKind.Polyline)
            {
                long product = (long)(c.Points.Count - 1 + (c.Closed ? 1 : 0)) * boundaryEdges;
                if (product > MaxIntersectEdgeProduct)
                {
                    string reason = $"{predicate} 변곱 한계 초과 — 제외";
                    excluded.Add(new ClipExcluded(c.Id, reason));
                    loss.Add(c.Id + ": " + reason);
                    continue;
                }
            }

            bool keep = predicate switch
            {
                ClipPredicate.Contained => IsContained(c, poly, tolerance),
                ClipPredicate.CentroidInside => PointInsideOrOn(Representative(c), poly, tolerance),
                _ => IntersectsInterior(c, poly, tolerance),
            };
            if (keep) retained.Add(new ClipRetained(c.Id, c.Kind, c.Points, c.Radius, c.Closed));
            else excluded.Add(new ClipExcluded(c.Id, "경계 외부(술어 " + predicate + ")"));
        }

        if (useCadClipboard)
            loss.Add("붙여넣기 후 복사 결과를 확인하세요.");
        loss.Add("CENTROID_INSIDE 대표점 = 폴리라인 정점 산술평균(면적 중심 아님)");
        return new ClipCopyPlan(predicate, tolerance, plane, revision, retained, excluded, loss);
    }

        public static byte[] SerializeSnapshot(ClipCopyPlan plan)
    {
        if (plan == null) throw new ArgumentNullException(nameof(plan));
        var retained = new JsonArray();
        foreach (var r in plan.Retained)
        {
            if (IsCadText(r.Kind))
                throw new ArgumentException("JSON 스냅샷에 문자 객체를 저장할 수 없습니다. 파일용으로 다시 계산하세요.", nameof(plan));
            var pts = new JsonArray();
            foreach (var p in r.Points)
                pts.Add(new JsonObject { ["x"] = p.X, ["y"] = p.Y });
            retained.Add(new JsonObject
            {
                ["id"] = r.Id,
                ["kind"] = r.Kind.ToString(),
                ["points"] = pts,
                ["radius"] = r.Radius,
                ["closed"] = r.Closed,
            });
        }
        var excluded = new JsonArray();
        foreach (var x in plan.Excluded)
            excluded.Add(new JsonObject { ["id"] = x.Id, ["reason"] = x.Reason });
        var loss = new JsonArray();
        foreach (var l in plan.LossReport) loss.Add(JsonValue.Create(l));
        var root = new JsonObject
        {
            ["format"] = "ppiep.clipcopy.v1",
            ["revision"] = plan.Revision,
            ["predicate"] = plan.Predicate.ToString(),
            ["tolerance"] = plan.Tolerance,
            ["plane"] = plan.Plane,
            ["retained"] = retained,
            ["excluded"] = excluded,
            ["loss_report"] = loss,
        };
        return JsonCanonical.Serialize(root);
    }


    private static List<ClipPoint> NormalizeBoundary(IReadOnlyList<ClipPoint> vertices)
    {
        if (vertices == null) throw new ArgumentNullException(nameof(vertices));
        var list = new List<ClipPoint>(vertices);
        while (list.Count >= 2 &&
               Math.Abs(list[0].X - list[list.Count - 1].X) < 1e-12 &&
               Math.Abs(list[0].Y - list[list.Count - 1].Y) < 1e-12)
            list.RemoveAt(list.Count - 1);
        return list;
    }

    private static double Area(List<ClipPoint> poly)
    {
        double sum = 0;
        for (int i = 0; i < poly.Count; i++)
        {
            var a = poly[i];
            var b = poly[(i + 1) % poly.Count];
            sum += a.X * b.Y - b.X * a.Y;
        }
        return sum / 2.0;
    }

    private static bool SelfIntersects(List<ClipPoint> poly)
    {
        int n = poly.Count;
        for (int i = 0; i < n; i++)
        {
            var a1 = poly[i];
            var a2 = poly[(i + 1) % n];
            var next = poly[(i + 2) % n];
            if (a1 == a2 || (Cross(a1, a2, next) == 0 &&
                (a2.X - a1.X) * (next.X - a2.X) + (a2.Y - a1.Y) * (next.Y - a2.Y) < 0))
                return true;
            for (int j = i + 1; j < n; j++)
            {
                if ((j + 1) % n == i || (i + 1) % n == j) continue;
                var b1 = poly[j];
                var b2 = poly[(j + 1) % n];
                if (ProperIntersect(a1, a2, b1, b2) ||
                    OnSegment(a1, b1, b2) || OnSegment(a2, b1, b2) ||
                    OnSegment(b1, a1, a2) || OnSegment(b2, a1, a2))
                    return true;
            }
        }
        return false;
    }

    private static bool OnSegment(ClipPoint p, ClipPoint a, ClipPoint b) =>
        Cross(a, b, p) == 0 &&
        p.X >= Math.Min(a.X, b.X) && p.X <= Math.Max(a.X, b.X) &&
        p.Y >= Math.Min(a.Y, b.Y) && p.Y <= Math.Max(a.Y, b.Y);


    private static string? ValidateCandidate(ClipCandidate c)
    {
        if (string.IsNullOrEmpty(c.Id)) return "ID 누락";
        if (c.Points == null || c.Points.Count == 0) return "좌표 누락";
        foreach (var p in c.Points)
            if (!Finite(p)) return "비유한 좌표";
        switch (c.Kind)
        {
            case ClipEntityKind.Point:
                if (c.Points.Count != 1) return "Point는 1점 필요";
                break;
            case ClipEntityKind.Text:
            case ClipEntityKind.MText:
                if (c.Points.Count != 1) return "문자 삽입점은 1개여야 합니다.";
                break;
            case ClipEntityKind.Line:
                if (c.Points.Count != 2) return "Line은 2점 필요";
                break;
            case ClipEntityKind.Polyline:
                if (c.Points.Count < 2) return "Polyline은 2점 이상 필요";
                break;
            case ClipEntityKind.Circle:
                if (c.Points.Count != 1) return "Circle은 중심 1점 필요";
                if (double.IsNaN(c.Radius) || double.IsInfinity(c.Radius) || c.Radius <= 0)
                    return "Circle 반지름은 양의 유한수";
                break;
            default:
                return "지원하지 않는 객체 종류";
        }
        return null;
    }

    private static bool IsCadText(ClipEntityKind kind) =>
        kind == ClipEntityKind.Text || kind == ClipEntityKind.MText;

    private static bool Finite(ClipPoint p) =>
        !double.IsNaN(p.X) && !double.IsInfinity(p.X) &&
        !double.IsNaN(p.Y) && !double.IsInfinity(p.Y);


    private static bool IsContained(ClipCandidate c, List<ClipPoint> poly, double tol)
    {
        if (c.Kind == ClipEntityKind.Circle)
        {
            var center = c.Points[0];
            return PointInsideOrOn(center, poly, tol) &&
                   MinDistToEdges(center, poly) >= c.Radius - tol;
        }
        foreach (var p in c.Points)
            if (!PointInsideOrOn(p, poly, tol)) return false;
        int edges = c.Points.Count - 1 + (c.Closed && c.Points.Count >= 3 ? 1 : 0);
        for (int i = 0; i < edges; i++)
            if (!SegmentIsContained(c.Points[i], c.Points[(i + 1) % c.Points.Count], poly, tol))
                return false;
        return true;
    }

    private static bool SegmentIsContained(ClipPoint a, ClipPoint b, List<ClipPoint> poly, double tol)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double lengthSquared = dx * dx + dy * dy;
        if (lengthSquared == 0) return true;

        var cuts = new List<double> { 0, 1 };
        for (int i = 0; i < poly.Count; i++)
        {
            var start = poly[i];
            var end = poly[(i + 1) % poly.Count];
            double ex = end.X - start.X, ey = end.Y - start.Y;
            double ox = start.X - a.X, oy = start.Y - a.Y;
            double determinant = dx * ey - dy * ex;
            if (determinant != 0)
            {
                double t = (ox * ey - oy * ex) / determinant;
                double u = (ox * dy - oy * dx) / determinant;
                if (t > 0 && t < 1 && u >= 0 && u <= 1)
                    cuts.Add(t);
            }
            else if (ox * dy - oy * dx == 0)
            {
                double startT = (ox * dx + oy * dy) / lengthSquared;
                double endT = ((end.X - a.X) * dx + (end.Y - a.Y) * dy) / lengthSquared;
                if (startT > 0 && startT < 1) cuts.Add(startT);
                if (endT > 0 && endT < 1) cuts.Add(endT);
            }
        }
        cuts.Sort();
        for (int i = 1; i < cuts.Count; i++)
        {
            if (cuts[i] == cuts[i - 1]) continue;
            double midpoint = (cuts[i] + cuts[i - 1]) / 2;
            if (!PointInsideOrOn(new ClipPoint(a.X + midpoint * dx, a.Y + midpoint * dy), poly, tol))
                return false;
        }
        return true;
    }

    private static ClipPoint Representative(ClipCandidate c)
    {
        if (c.Kind == ClipEntityKind.Line)
            return new ClipPoint((c.Points[0].X + c.Points[1].X) / 2, (c.Points[0].Y + c.Points[1].Y) / 2);
        if (c.Kind == ClipEntityKind.Polyline)
        {
            double sx = 0, sy = 0;
            foreach (var p in c.Points) { sx += p.X; sy += p.Y; }
            return new ClipPoint(sx / c.Points.Count, sy / c.Points.Count);
        }
        return c.Points[0];
    }

    private static bool IntersectsInterior(ClipCandidate c, List<ClipPoint> poly, double tol)
    {
        if (c.Kind == ClipEntityKind.Circle)
        {
            var center = c.Points[0];
            return PointInsideOrOn(center, poly, tol) ||
                   MinDistToEdges(center, poly) <= c.Radius + tol;
        }
        foreach (var p in c.Points)
            if (PointInsideOrOn(p, poly, tol)) return true;
        int edges = c.Points.Count - 1 + (c.Closed && c.Points.Count >= 3 ? 1 : 0);
        for (int i = 0; i < edges; i++)
        {
            var a1 = c.Points[i];
            var a2 = c.Points[(i + 1) % c.Points.Count];
            for (int j = 0; j < poly.Count; j++)
            {
                var b1 = poly[j];
                var b2 = poly[(j + 1) % poly.Count];
                if (ProperIntersect(a1, a2, b1, b2)) return true;
                if (DistToSegment(a1, b1, b2) <= tol || DistToSegment(a2, b1, b2) <= tol) return true;
                if (DistToSegment(b1, a1, a2) <= tol || DistToSegment(b2, a1, a2) <= tol) return true;
            }
        }
        if (c.Closed && c.Kind == ClipEntityKind.Polyline && c.Points.Count >= 3)
        {
            var candPoly = new List<ClipPoint>(c.Points);
            foreach (var p in poly)
                if (PointInsideOrOn(p, candPoly, tol)) return true;
        }
        return false;
    }

        private static bool PointInsideOrOn(ClipPoint p, List<ClipPoint> poly, double tol)
    {
        for (int i = 0; i < poly.Count; i++)
            if (DistToSegment(p, poly[i], poly[(i + 1) % poly.Count]) <= tol) return true;
        bool inside = false;
        for (int i = 0, j = poly.Count - 1; i < poly.Count; j = i++)
        {
            var pi = poly[i];
            var pj = poly[j];
            if ((pi.Y > p.Y) != (pj.Y > p.Y))
            {
                double xCross = pi.X + (p.Y - pi.Y) * (pj.X - pi.X) / (pj.Y - pi.Y);
                if (p.X < xCross) inside = !inside;
            }
        }
        return inside;
    }

    private static double MinDistToEdges(ClipPoint p, List<ClipPoint> poly)
    {
        double min = double.PositiveInfinity;
        for (int i = 0; i < poly.Count; i++)
        {
            double d = DistToSegment(p, poly[i], poly[(i + 1) % poly.Count]);
            if (d < min) min = d;
        }
        return min;
    }

    private static double DistToSegment(ClipPoint p, ClipPoint a, ClipPoint b)
    {
        double dx = b.X - a.X, dy = b.Y - a.Y;
        double len2 = dx * dx + dy * dy;
        if (len2 == 0) return Math.Sqrt((p.X - a.X) * (p.X - a.X) + (p.Y - a.Y) * (p.Y - a.Y));
        double t = ((p.X - a.X) * dx + (p.Y - a.Y) * dy) / len2;
        t = Math.Max(0, Math.Min(1, t));
        double px = a.X + t * dx, py = a.Y + t * dy;
        return Math.Sqrt((p.X - px) * (p.X - px) + (p.Y - py) * (p.Y - py));
    }

        private static bool ProperIntersect(ClipPoint a1, ClipPoint a2, ClipPoint b1, ClipPoint b2)
    {
        double d1 = Cross(b1, b2, a1);
        double d2 = Cross(b1, b2, a2);
        double d3 = Cross(a1, a2, b1);
        double d4 = Cross(a1, a2, b2);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0)) &&
               ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    private static double Cross(ClipPoint a, ClipPoint b, ClipPoint c) =>
        (b.X - a.X) * (c.Y - a.Y) - (b.Y - a.Y) * (c.X - a.X);
}
