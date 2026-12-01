using System.Windows;
using System.Windows.Media;
using CaptnzBoard.Models;

namespace CaptnzBoard.Controls;

public static class BoardBackgroundHelper
{
    public static readonly Color BlackBgColor = Color.FromRgb(9, 13, 22);
    public static readonly Color WhiteBgColor = Color.FromRgb(255, 255, 255);
    public static readonly Color RuledLineColor = Color.FromRgb(203, 213, 225);
    public static readonly Color GridLineColor = Color.FromRgb(226, 232, 240);
    public static readonly Color GridMajorLineColor = Color.FromRgb(203, 213, 225);
    public static readonly Color DotColor = Color.FromRgb(148, 163, 184);

    public static Brush CreateVectorBrush(BoardBackground bg)
    {
        return bg switch
        {
            BoardBackground.SolidBlack => CreateFrozenSolidBrush(BlackBgColor),
            BoardBackground.PureWhite => CreateFrozenSolidBrush(WhiteBgColor),
            BoardBackground.RuledLines => CreateRuledBrush(),
            BoardBackground.GridGraph => CreateGridBrush(),
            BoardBackground.DottedGrid => CreateDottedBrush(),
            _ => CreateFrozenSolidBrush(BlackBgColor)
        };
    }

    private static SolidColorBrush CreateFrozenSolidBrush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static DrawingBrush CreateRuledBrush()
    {
        const double step = 64;
        var group = new DrawingGroup();

        var bgGeom = new RectangleGeometry(new Rect(0, 0, step, step));
        group.Children.Add(new GeometryDrawing(CreateFrozenSolidBrush(WhiteBgColor), null, bgGeom));

        var pen = new Pen(CreateFrozenSolidBrush(RuledLineColor), 1.5);
        pen.Freeze();
        group.Children.Add(new GeometryDrawing(null, pen, new LineGeometry(new Point(0, step), new Point(step, step))));

        var brush = new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, step, step),
            ViewportUnits = BrushMappingMode.Absolute
        };
        brush.Freeze();
        return brush;
    }

    private static DrawingBrush CreateGridBrush()
    {
        const double minor = 48;
        const double major = minor * 4;
        var group = new DrawingGroup();

        group.Children.Add(new GeometryDrawing(
            CreateFrozenSolidBrush(WhiteBgColor),
            null,
            new RectangleGeometry(new Rect(0, 0, major, major))));

        var minorPen = new Pen(CreateFrozenSolidBrush(GridLineColor), 1.0);
        minorPen.Freeze();
        for (int i = 1; i < 4; i++)
        {
            double pos = i * minor;
            group.Children.Add(new GeometryDrawing(null, minorPen, new LineGeometry(new Point(pos, 0), new Point(pos, major))));
            group.Children.Add(new GeometryDrawing(null, minorPen, new LineGeometry(new Point(0, pos), new Point(major, pos))));
        }

        var majorPen = new Pen(CreateFrozenSolidBrush(GridMajorLineColor), 1.8);
        majorPen.Freeze();
        group.Children.Add(new GeometryDrawing(null, majorPen, new LineGeometry(new Point(0, major), new Point(major, major))));
        group.Children.Add(new GeometryDrawing(null, majorPen, new LineGeometry(new Point(major, 0), new Point(major, major))));

        var brush = new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, major, major),
            ViewportUnits = BrushMappingMode.Absolute
        };
        brush.Freeze();
        return brush;
    }

    private static DrawingBrush CreateDottedBrush()
    {
        const double step = 48;
        var group = new DrawingGroup();

        group.Children.Add(new GeometryDrawing(
            CreateFrozenSolidBrush(WhiteBgColor),
            null,
            new RectangleGeometry(new Rect(0, 0, step, step))));

        group.Children.Add(new GeometryDrawing(
            CreateFrozenSolidBrush(DotColor),
            null,
            new EllipseGeometry(new Point(step / 2, step / 2), 2.4, 2.4)));

        var brush = new DrawingBrush(group)
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, step, step),
            ViewportUnits = BrushMappingMode.Absolute
        };
        brush.Freeze();
        return brush;
    }

    public static Geometry BuildShapeGeometry(BoardShapeData shape)
    {
        double x1 = shape.Start.X;
        double y1 = shape.Start.Y;
        double x2 = shape.End.X;
        double y2 = shape.End.Y;

        switch (shape.ShapeType)
        {
            case ToolType.ShapeLine:
                return new LineGeometry(shape.Start, shape.End);

            case ToolType.ShapeArrow:
            {
                var group = new GeometryGroup();
                group.Children.Add(new LineGeometry(shape.Start, shape.End));

                double angle = Math.Atan2(y2 - y1, x2 - x1);
                double headLen = Math.Max(18, shape.StrokeWidth * 4.5);
                const double headAngle = Math.PI / 6.0;

                var p1 = new Point(
                    x2 - headLen * Math.Cos(angle - headAngle),
                    y2 - headLen * Math.Sin(angle - headAngle));
                var p2 = new Point(
                    x2 - headLen * Math.Cos(angle + headAngle),
                    y2 - headLen * Math.Sin(angle + headAngle));

                var head = new PathGeometry();
                var fig = new PathFigure { StartPoint = p1, IsClosed = false };
                fig.Segments.Add(new LineSegment(shape.End, true));
                fig.Segments.Add(new LineSegment(p2, true));
                head.Figures.Add(fig);
                group.Children.Add(head);
                return group;
            }

            case ToolType.ShapeRect:
            {
                var rect = new Rect(
                    Math.Min(x1, x2),
                    Math.Min(y1, y2),
                    Math.Abs(x2 - x1),
                    Math.Abs(y2 - y1));
                return new RectangleGeometry(rect);
            }

            case ToolType.ShapeCircle:
            {
                double cx = (x1 + x2) / 2.0;
                double cy = (y1 + y2) / 2.0;
                double rx = Math.Abs(x2 - x1) / 2.0;
                double ry = Math.Abs(y2 - y1) / 2.0;
                return new EllipseGeometry(new Point(cx, cy), rx, ry);
            }

            case ToolType.ShapeTriangle:
            {
                double left = Math.Min(x1, x2);
                double right = Math.Max(x1, x2);
                double top = Math.Min(y1, y2);
                double bottom = Math.Max(y1, y2);
                double midX = (left + right) / 2.0;

                var geom = new PathGeometry();
                var fig = new PathFigure { StartPoint = new Point(midX, top), IsClosed = true };
                fig.Segments.Add(new LineSegment(new Point(right, bottom), true));
                fig.Segments.Add(new LineSegment(new Point(left, bottom), true));
                geom.Figures.Add(fig);
                return geom;
            }

            default:
                return new LineGeometry(shape.Start, shape.End);
        }
    }
}
