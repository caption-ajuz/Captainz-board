using System.Windows;
using CaptnzBoard.Models;

namespace CaptnzBoard.Services;

public sealed class RecognizedShapeResult
{
    public ToolType ShapeType { get; init; }
    public Point Start { get; init; }
    public Point End { get; init; }
    public List<Point>? TrianglePoints { get; init; }
}

/// <summary>
/// 100% offline QuickShape recognizer (Line, Arrow, Circle/Ellipse, Rectangle, Triangle).
/// </summary>
public static class ShapeRecognizer
{
    private static double Dist(Point a, Point b) => Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static double PathLength(IReadOnlyList<Point> pts)
    {
        double len = 0;
        for (int i = 1; i < pts.Count; i++)
            len += Dist(pts[i - 1], pts[i]);
        return len;
    }

    private static double PointToSegmentDist(Point p, Point a, Point b)
    {
        double dx = b.X - a.X;
        double dy = b.Y - a.Y;
        double l2 = dx * dx + dy * dy;
        if (l2 == 0) return Dist(p, a);
        double t = Math.Clamp(((p.X - a.X) * dx + (p.Y - a.Y) * dy) / l2, 0, 1);
        return Math.Sqrt(Math.Pow(p.X - (a.X + t * dx), 2) + Math.Pow(p.Y - (a.Y + t * dy), 2));
    }

    private static List<Point> RdpSimplify(IReadOnlyList<Point> pts, double epsilon)
    {
        if (pts.Count < 3) return [.. pts];
        double maxDist = 0;
        int index = 0;
        int end = pts.Count - 1;
        for (int i = 1; i < end; i++)
        {
            double d = PointToSegmentDist(pts[i], pts[0], pts[end]);
            if (d > maxDist)
            {
                maxDist = d;
                index = i;
            }
        }
        if (maxDist > epsilon)
        {
            var left = RdpSimplify(pts.Take(index + 1).ToList(), epsilon);
            var right = RdpSimplify(pts.Skip(index).ToList(), epsilon);
            return [.. left.Take(left.Count - 1), .. right];
        }
        return [pts[0], pts[end]];
    }

    private static Rect GetBounds(IReadOnlyList<Point> pts)
    {
        double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
        double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
        foreach (var p in pts)
        {
            if (p.X < minX) minX = p.X;
            if (p.Y < minY) minY = p.Y;
            if (p.X > maxX) maxX = p.X;
            if (p.Y > maxY) maxY = p.Y;
        }
        return new Rect(minX, minY, Math.Max(0, maxX - minX), Math.Max(0, maxY - minY));
    }

    private static Point SnapAxisEndpoint(Point start, Point end)
    {
        var outPt = end;
        double angle = Math.Abs(Math.Atan2(outPt.Y - start.Y, outPt.X - start.X));
        if (angle < 0.08 || Math.Abs(angle - Math.PI) < 0.08)
            outPt.Y = start.Y;
        else if (Math.Abs(angle - Math.PI / 2) < 0.08)
            outPt.X = start.X;
        return outPt;
    }

    private static RecognizedShapeResult? RecognizeArrow(IReadOnlyList<Point> pts, double diag)
    {
        if (pts.Count < 8) return null;
        var start = pts[0];
        int tipIdx = 0;
        double maxDist = 0;
        for (int i = 1; i < pts.Count; i++)
        {
            double d = Dist(start, pts[i]);
            if (d > maxDist)
            {
                maxDist = d;
                tipIdx = i;
            }
        }

        if (maxDist < 42 || tipIdx < (int)(pts.Count * 0.42) || tipIdx >= pts.Count - 2)
            return null;

        var tip = pts[tipIdx];
        var shaftPts = pts.Take(tipIdx + 1).ToList();
        double shaftLen = PathLength(shaftPts);
        if (shaftLen / maxDist > 1.18) return null;

        double maxShaftDev = 0;
        foreach (var p in shaftPts)
            maxShaftDev = Math.Max(maxShaftDev, PointToSegmentDist(p, start, tip));
        if (maxShaftDev > Math.Max(16, maxDist * 0.09)) return null;

        var headPts = pts.Skip(tipIdx).ToList();
        double headPathLen = PathLength(headPts);
        double maxHeadRadius = 0;
        foreach (var p in headPts)
            maxHeadRadius = Math.Max(maxHeadRadius, Dist(tip, p));

        if (headPathLen < 12 || maxHeadRadius < 10 || maxHeadRadius > Math.Min(maxDist * 0.46, diag * 0.48))
            return null;

        double dirX = (tip.X - start.X) / maxDist;
        double dirY = (tip.Y - start.Y) / maxDist;
        bool hasBackward = false;
        for (int i = 1; i < headPts.Count; i++)
        {
            double proj = (headPts[i].X - tip.X) * dirX + (headPts[i].Y - tip.Y) * dirY;
            if (proj < -6)
            {
                hasBackward = true;
                break;
            }
        }
        if (!hasBackward) return null;

        return new RecognizedShapeResult
        {
            ShapeType = ToolType.ShapeArrow,
            Start = start,
            End = SnapAxisEndpoint(start, tip)
        };
    }

    public static RecognizedShapeResult? RecognizeShape(IReadOnlyList<Point> pts)
    {
        if (pts.Count < 6) return null;
        var bounds = GetBounds(pts);
        double diag = Math.Sqrt(bounds.Width * bounds.Width + bounds.Height * bounds.Height);
        if (diag < 30) return null;

        var start = pts[0];
        var end = pts[^1];
        double totalLen = PathLength(pts);
        double directDist = Dist(start, end);

        var arrow = RecognizeArrow(pts, diag);
        if (arrow != null) return arrow;

        if (directDist > diag * 0.72 && totalLen / Math.Max(directDist, 1) < 1.16)
        {
            double maxDev = 0;
            foreach (var p in pts)
                maxDev = Math.Max(maxDev, PointToSegmentDist(p, start, end));
            if (maxDev < Math.Max(18, directDist * 0.08))
            {
                return new RecognizedShapeResult
                {
                    ShapeType = ToolType.ShapeLine,
                    Start = start,
                    End = SnapAxisEndpoint(start, end)
                };
            }
        }

        double closureRatio = directDist / Math.Max(diag, 1);
        if (closureRatio > 0.48) return null;

        double cx = (bounds.Left + bounds.Right) / 2;
        double cy = (bounds.Top + bounds.Bottom) / 2;
        double rx = Math.Max(bounds.Width / 2, 1);
        double ry = Math.Max(bounds.Height / 2, 1);

        double normErrSum = 0;
        foreach (var p in pts)
        {
            double nx = (p.X - cx) / rx;
            double ny = (p.Y - cy) / ry;
            normErrSum += Math.Abs(Math.Sqrt(nx * nx + ny * ny) - 1);
        }
        double meanCircleErr = normErrSum / pts.Count;

        var vertices = RdpSimplify(pts, diag * 0.075);
        if (vertices.Count > 2 && Dist(vertices[0], vertices[^1]) < diag * 0.25)
            vertices.RemoveAt(vertices.Count - 1);

        if (vertices.Count == 3)
        {
            return new RecognizedShapeResult
            {
                ShapeType = ToolType.ShapeTriangle,
                Start = new Point(bounds.Left, bounds.Top),
                End = new Point(bounds.Right, bounds.Bottom),
                TrianglePoints = vertices
            };
        }

        if (vertices.Count == 4 && meanCircleErr > 0.14)
        {
            return new RecognizedShapeResult
            {
                ShapeType = ToolType.ShapeRect,
                Start = new Point(bounds.Left, bounds.Top),
                End = new Point(bounds.Right, bounds.Bottom)
            };
        }

        if (meanCircleErr < 0.22)
        {
            double aspect = rx / ry;
            if (aspect > 0.82 && aspect < 1.22)
            {
                double r = (rx + ry) / 2;
                return new RecognizedShapeResult
                {
                    ShapeType = ToolType.ShapeCircle,
                    Start = new Point(cx - r, cy - r),
                    End = new Point(cx + r, cy + r)
                };
            }
            return new RecognizedShapeResult
            {
                ShapeType = ToolType.ShapeCircle,
                Start = new Point(bounds.Left, bounds.Top),
                End = new Point(bounds.Right, bounds.Bottom)
            };
        }

        if (vertices.Count is >= 4 and <= 5)
        {
            return new RecognizedShapeResult
            {
                ShapeType = ToolType.ShapeRect,
                Start = new Point(bounds.Left, bounds.Top),
                End = new Point(bounds.Right, bounds.Bottom)
            };
        }

        return null;
    }

    private static class Math
    {
        public static double hypot(double x, double y) => System.Math.Sqrt(x * x + y * y);
        public static double Sqrt(double d) => System.Math.Sqrt(d);
        public static double Pow(double x, double y) => System.Math.Pow(x, y);
        public static double Abs(double v) => System.Math.Abs(v);
        public static double Atan2(double y, double x) => System.Math.Atan2(y, x);
        public static double Clamp(double v, double min, double max) => System.Math.Clamp(v, min, max);
        public static double Max(double a, double b) => System.Math.Max(a, b);
        public static double Min(double a, double b) => System.Math.Min(a, b);
        public const double PI = System.Math.PI;
    }
}
