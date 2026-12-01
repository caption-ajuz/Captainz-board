using System.Windows;
using System.Windows.Media;
using CaptnzBoard.Models;

namespace CaptnzBoard.Controls;

public static class BoardBackgroundHelper
{
    // Matches web app --viewport-bg: #0b0f17
    public static readonly Color BlackBgColor = Color.FromRgb(11, 15, 23);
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
        const double step = 44;
        var group = new DrawingGroup();

        var bgGeom = new RectangleGeometry(new Rect(0, 0, step, step));
        group.Children.Add(new GeometryDrawing(CreateFrozenSolidBrush(WhiteBgColor), null, bgGeom));

        var pen = new Pen(CreateFrozenSolidBrush(RuledLineColor), 1.0);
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
        const double minor = 32;
        const double major = minor * 4;
        var group = new DrawingGroup();

        group.Children.Add(new GeometryDrawing(
            CreateFrozenSolidBrush(WhiteBgColor),
            null,
            new RectangleGeometry(new Rect(0, 0, major, major))));

        var minorPen = new Pen(CreateFrozenSolidBrush(GridLineColor), 0.8);
        minorPen.Freeze();
        for (int i = 1; i < 4; i++)
        {
            double pos = i * minor;
            group.Children.Add(new GeometryDrawing(null, minorPen, new LineGeometry(new Point(pos, 0), new Point(pos, major))));
            group.Children.Add(new GeometryDrawing(null, minorPen, new LineGeometry(new Point(0, pos), new Point(major, pos))));
        }

        var majorPen = new Pen(CreateFrozenSolidBrush(GridMajorLineColor), 1.3);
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
        const double step = 32;
        var group = new DrawingGroup();

        group.Children.Add(new GeometryDrawing(
            CreateFrozenSolidBrush(WhiteBgColor),
            null,
            new RectangleGeometry(new Rect(0, 0, step, step))));

        group.Children.Add(new GeometryDrawing(
            CreateFrozenSolidBrush(DotColor),
            null,
            new EllipseGeometry(new Point(step / 2, step / 2), 1.6, 1.6)));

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
                AddArrowHead(group, shape.Start, shape.End, shape.StrokeWidth);
                return group;
            }

            case ToolType.ShapeDoubleArrow:
            {
                var group = new GeometryGroup();
                group.Children.Add(new LineGeometry(shape.Start, shape.End));
                AddArrowHead(group, shape.Start, shape.End, shape.StrokeWidth);
                AddArrowHead(group, shape.End, shape.Start, shape.StrokeWidth);
                return group;
            }

            case ToolType.ShapeRect:
            {
                var rect = new Rect(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
                return new RectangleGeometry(rect);
            }

            case ToolType.ShapeRoundedRect:
            {
                var rect = new Rect(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
                double r = Math.Min(24, Math.Min(rect.Width, rect.Height) * 0.2);
                return new RectangleGeometry(rect, r, r);
            }

            case ToolType.ShapeCircle:
            {
                var rect = new Rect(Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
                return new EllipseGeometry(rect);
            }

            case ToolType.ShapeTriangle:
            {
                double minX = Math.Min(x1, x2);
                double maxX = Math.Max(x1, x2);
                double minY = Math.Min(y1, y2);
                double maxY = Math.Max(y1, y2);

                var geom = new PathGeometry();
                var fig = new PathFigure { StartPoint = new Point((minX + maxX) / 2.0, minY), IsClosed = true };
                fig.Segments.Add(new LineSegment(new Point(maxX, maxY), true));
                fig.Segments.Add(new LineSegment(new Point(minX, maxY), true));
                geom.Figures.Add(fig);
                return geom;
            }

            case ToolType.ShapeStar:
            {
                double minX = Math.Min(x1, x2);
                double maxX = Math.Max(x1, x2);
                double minY = Math.Min(y1, y2);
                double maxY = Math.Max(y1, y2);
                double cx = (minX + maxX) / 2.0;
                double cy = (minY + maxY) / 2.0;
                double rx = Math.Max(10, (maxX - minX) / 2.0);
                double ry = Math.Max(10, (maxY - minY) / 2.0);

                var geom = new PathGeometry();
                var fig = new PathFigure { IsClosed = true };
                for (int i = 0; i < 10; i++)
                {
                    double a = -Math.PI / 2.0 + i * Math.PI / 5.0;
                    double mult = (i % 2 == 0) ? 1.0 : 0.42;
                    var pt = new Point(cx + Math.Cos(a) * rx * mult, cy + Math.Sin(a) * ry * mult);
                    if (i == 0) fig.StartPoint = pt;
                    else fig.Segments.Add(new LineSegment(pt, true));
                }
                geom.Figures.Add(fig);
                return geom;
            }

            case ToolType.ShapeAxes:
            {
                double minX = Math.Min(x1, x2);
                double maxX = Math.Max(x1, x2);
                double minY = Math.Min(y1, y2);
                double maxY = Math.Max(y1, y2);
                double cx = (minX + maxX) / 2.0;
                double cy = (minY + maxY) / 2.0;

                var group = new GeometryGroup();
                var xStart = new Point(minX, cy);
                var xEnd = new Point(maxX, cy);
                var yStart = new Point(cx, maxY);
                var yEnd = new Point(cx, minY);

                group.Children.Add(new LineGeometry(xStart, xEnd));
                group.Children.Add(new LineGeometry(yStart, yEnd));
                AddArrowHead(group, xStart, xEnd, shape.StrokeWidth);
                AddArrowHead(group, xEnd, xStart, shape.StrokeWidth);
                AddArrowHead(group, yStart, yEnd, shape.StrokeWidth);
                AddArrowHead(group, yEnd, yStart, shape.StrokeWidth);

                // Tick marks
                double step = Math.Max(24, Math.Min(maxX - minX, maxY - minY) / 8.0);
                for (double dx = step; dx < (maxX - minX) / 2.0 - 16; dx += step)
                {
                    group.Children.Add(new LineGeometry(new Point(cx + dx, cy - 5), new Point(cx + dx, cy + 5)));
                    group.Children.Add(new LineGeometry(new Point(cx - dx, cy - 5), new Point(cx - dx, cy + 5)));
                }
                for (double dy = step; dy < (maxY - minY) / 2.0 - 16; dy += step)
                {
                    group.Children.Add(new LineGeometry(new Point(cx - 5, cy + dy), new Point(cx + 5, cy + dy)));
                    group.Children.Add(new LineGeometry(new Point(cx - 5, cy - dy), new Point(cx + 5, cy - dy)));
                }
                return group;
            }

            default:
                return new LineGeometry(shape.Start, shape.End);
        }
    }

    private static void AddArrowHead(GeometryGroup group, Point from, Point to, double strokeWidth)
    {
        double angle = Math.Atan2(to.Y - from.Y, to.X - from.X);
        double headLen = Math.Max(14, strokeWidth * 3.8);
        const double headAngle = Math.PI / 6.0;

        var p1 = new Point(
            to.X - headLen * Math.Cos(angle - headAngle),
            to.Y - headLen * Math.Sin(angle - headAngle));
        var p2 = new Point(
            to.X - headLen * Math.Cos(angle + headAngle),
            to.Y - headLen * Math.Sin(angle + headAngle));

        var head = new PathGeometry();
        var fig = new PathFigure { StartPoint = p1, IsClosed = false };
        fig.Segments.Add(new LineSegment(to, true));
        fig.Segments.Add(new LineSegment(p2, true));
        head.Figures.Add(fig);
        group.Children.Add(head);
    }
}
