using System.Windows;
using System.Windows.Media;
using System.Windows.Shapes;
using CaptnzBoard.Models;
using Path = System.Windows.Shapes.Path;

namespace CaptnzBoard.Controls;

public static class ShapeRenderer
{
    public static Path CreateShapePath(BoardShapeData sh)
    {
        var path = new Path
        {
            Stroke = new SolidColorBrush(sh.Color),
            StrokeThickness = Math.Max(1.5, sh.StrokeWidth),
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Data = BuildGeometry(sh)
        };
        if (sh.IsDashed)
            path.StrokeDashArray = [4, 3];
        return path;
    }

    private static Geometry BuildGeometry(BoardShapeData sh)
    {
        double x1 = sh.Start.X, y1 = sh.Start.Y;
        double x2 = sh.End.X, y2 = sh.End.Y;
        double left = Math.Min(x1, x2), top = Math.Min(y1, y2);
        double w = Math.Max(2, Math.Abs(x2 - x1)), h = Math.Max(2, Math.Abs(y2 - y1));

        switch (sh.ShapeType)
        {
            case ToolType.ShapeLine:
                return new LineGeometry(sh.Start, sh.End);

            case ToolType.ShapeArrow:
            case ToolType.ShapeDoubleArrow:
            {
                var group = new GeometryGroup();
                group.Children.Add(new LineGeometry(sh.Start, sh.End));
                AddArrowHead(group, sh.Start, sh.End);
                if (sh.ShapeType == ToolType.ShapeDoubleArrow)
                    AddArrowHead(group, sh.End, sh.Start);
                return group;
            }

            case ToolType.ShapeRect:
                return new RectangleGeometry(new Rect(left, top, w, h));

            case ToolType.ShapeRoundedRect:
                return new RectangleGeometry(new Rect(left, top, w, h), 14, 14);

            case ToolType.ShapeCircle:
                return new EllipseGeometry(new Point(left + w / 2, top + h / 2), w / 2, h / 2);

            case ToolType.ShapeTriangle:
            {
                var geo = new StreamGeometry();
                using var ctx = geo.Open();
                ctx.BeginFigure(new Point(left + w / 2, top), false, true);
                ctx.LineTo(new Point(left + w, top + h), true, false);
                ctx.LineTo(new Point(left, top + h), true, false);
                geo.Freeze();
                return geo;
            }

            case ToolType.ShapeAxes:
            {
                double cx = left + w / 2, cy = top + h / 2;
                var group = new GeometryGroup();
                group.Children.Add(new LineGeometry(new Point(left, cy), new Point(left + w, cy)));
                group.Children.Add(new LineGeometry(new Point(cx, top), new Point(cx, top + h)));
                AddArrowHead(group, new Point(left, cy), new Point(left + w, cy));
                AddArrowHead(group, new Point(left + w, cy), new Point(left, cy));
                AddArrowHead(group, new Point(cx, top + h), new Point(cx, top));
                AddArrowHead(group, new Point(cx, top), new Point(cx, top + h));
                return group;
            }

            default:
                return new RectangleGeometry(new Rect(left, top, w, h));
        }
    }

    private static void AddArrowHead(GeometryGroup group, Point from, Point tip)
    {
        double angle = Math.Atan2(tip.Y - from.Y, tip.X - from.X);
        const double headLen = 16;
        const double spread = 0.45;
        var p1 = new Point(tip.X - headLen * Math.Cos(angle - spread), tip.Y - headLen * Math.Sin(angle - spread));
        var p2 = new Point(tip.X - headLen * Math.Cos(angle + spread), tip.Y - headLen * Math.Sin(angle + spread));
        group.Children.Add(new LineGeometry(tip, p1));
        group.Children.Add(new LineGeometry(tip, p2));
    }
}
