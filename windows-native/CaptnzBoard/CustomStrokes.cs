using System.Windows;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Input.StylusPlugIns;
using System.Windows.Media;
using CaptnzBoard.Models;

namespace CaptnzBoard;

public static class CustomStrokeMetadata
{
    public static readonly Guid StrokeKindGuid = new("8E29D4F1-7B2C-4E83-A1C9-6F20B4D31001");
    public static readonly Guid NibAngleGuid = new("8E29D4F1-7B2C-4E83-A1C9-6F20B4D31002");

    public static Stroke Wrap(Stroke source, ToolType tool, bool isDotted = false, double nibAngleDeg = 38.0)
    {
        var pts = source.StylusPoints.Clone();
        var da = source.DrawingAttributes.Clone();

        Stroke result = tool switch
        {
            ToolType.PenDashed => new DashedStroke(pts, da, isDotted),
            ToolType.PenFountain => new CalligraphyStroke(pts, da, nibAngleDeg),
            ToolType.PenChalk => new ChalkStroke(pts, da),
            ToolType.PenPencil => new PencilStroke(pts, da),
            _ => source
        };

        if (!ReferenceEquals(result, source))
        {
            CopyExtendedProperties(source, result);
            string kind = tool switch
            {
                ToolType.PenDashed => isDotted ? "dotted" : "dashed",
                ToolType.PenFountain => "calligraphy",
                ToolType.PenChalk => "chalk",
                ToolType.PenPencil => "pencil",
                _ => string.Empty
            };
            if (!string.IsNullOrEmpty(kind))
                result.AddPropertyData(StrokeKindGuid, kind);
            if (tool == ToolType.PenFountain)
                result.AddPropertyData(NibAngleGuid, nibAngleDeg);
        }

        return result;
    }

    public static Stroke ReconstructFromIsf(Stroke loaded)
    {
        if (!loaded.ContainsPropertyData(StrokeKindGuid))
            return loaded;

        string kind = loaded.GetPropertyData(StrokeKindGuid) as string ?? string.Empty;
        double nib = loaded.ContainsPropertyData(NibAngleGuid) && loaded.GetPropertyData(NibAngleGuid) is double d
            ? d
            : 38.0;

        Stroke? wrapped = kind switch
        {
            "dashed" => new DashedStroke(loaded.StylusPoints.Clone(), loaded.DrawingAttributes.Clone(), isDotted: false),
            "dotted" => new DashedStroke(loaded.StylusPoints.Clone(), loaded.DrawingAttributes.Clone(), isDotted: true),
            "calligraphy" => new CalligraphyStroke(loaded.StylusPoints.Clone(), loaded.DrawingAttributes.Clone(), nib),
            "chalk" => new ChalkStroke(loaded.StylusPoints.Clone(), loaded.DrawingAttributes.Clone()),
            "pencil" => new PencilStroke(loaded.StylusPoints.Clone(), loaded.DrawingAttributes.Clone()),
            _ => null
        };

        if (wrapped == null) return loaded;
        CopyExtendedProperties(loaded, wrapped);
        return wrapped;
    }

    public static void ApplyColor(Stroke stroke, Color newColor)
    {
        byte alpha = stroke switch
        {
            ChalkStroke => (byte)210,
            PencilStroke => (byte)180,
            _ when stroke.DrawingAttributes.IsHighlighter => stroke.DrawingAttributes.Color.A,
            _ => newColor.A
        };
        stroke.DrawingAttributes.Color = Color.FromArgb(alpha, newColor.R, newColor.G, newColor.B);
    }

    internal static void CopyExtendedProperties(Stroke src, Stroke dst)
    {
        foreach (Guid g in src.GetPropertyDataIds())
        {
            try { dst.AddPropertyData(g, src.GetPropertyData(g)); }
            catch { }
        }
    }

    internal static StreamGeometry BuildSmoothPathGeometry(StylusPointCollection pts)
    {
        var geom = new StreamGeometry();
        using var ctx = geom.Open();
        if (pts.Count == 0)
        {
            geom.Freeze();
            return geom;
        }

        ctx.BeginFigure(new Point(pts[0].X, pts[0].Y), isFilled: false, isClosed: false);
        if (pts.Count == 2)
        {
            ctx.LineTo(new Point(pts[1].X, pts[1].Y), isStroked: true, isSmoothJoin: true);
        }
        else
        {
            for (int i = 1; i < pts.Count - 1; i++)
            {
                var cur = pts[i];
                var next = pts[i + 1];
                var mid = new Point((cur.X + next.X) * 0.5, (cur.Y + next.Y) * 0.5);
                ctx.QuadraticBezierTo(new Point(cur.X, cur.Y), mid, isStroked: true, isSmoothJoin: true);
            }
            var last = pts[^1];
            ctx.LineTo(new Point(last.X, last.Y), isStroked: true, isSmoothJoin: true);
        }

        geom.Freeze();
        return geom;
    }

    internal static List<(Point Pt, float Pressure)> ResampleSmoothPoints(StylusPointCollection pts, double maxStep = 4.0)
    {
        var result = new List<(Point Pt, float Pressure)>(pts.Count * 2);
        if (pts.Count == 0) return result;
        if (pts.Count == 1)
        {
            result.Add((new Point(pts[0].X, pts[0].Y), pts[0].PressureFactor));
            return result;
        }

        Point prev = new(pts[0].X, pts[0].Y);
        float prevP = Math.Clamp(pts[0].PressureFactor, 0.15f, 1.0f);
        result.Add((prev, prevP));

        for (int i = 1; i < pts.Count; i++)
        {
            Point p0 = prev;
            Point ctrl = new(pts[i - 1].X, pts[i - 1].Y);
            Point end = i < pts.Count - 1
                ? new Point((pts[i].X + pts[i + 1].X) * 0.5, (pts[i].Y + pts[i + 1].Y) * 0.5)
                : new Point(pts[i].X, pts[i].Y);
            float endP = Math.Clamp(pts[i].PressureFactor, 0.15f, 1.0f);

            double dist = (end - p0).Length;
            int steps = Math.Clamp((int)Math.Ceiling(dist / maxStep), 1, 24);
            for (int s = 1; s <= steps; s++)
            {
                double t = (double)s / steps;
                double u = 1.0 - t;
                double x = u * u * p0.X + 2 * u * t * ctrl.X + t * t * end.X;
                double y = u * u * p0.Y + 2 * u * t * ctrl.Y + t * t * end.Y;
                float pr = (float)(prevP + (endP - prevP) * t);
                result.Add((new Point(x, y), pr));
            }
            prev = end;
            prevP = endP;
        }

        return result;
    }

    internal static int ComputeStrokeSeed(StylusPointCollection pts)
    {
        if (pts.Count == 0) return 17;
        unchecked
        {
            int h = pts.Count * 397;
            h = (h * 31) ^ (int)(pts[0].X * 13.0);
            h = (h * 31) ^ (int)(pts[0].Y * 7.0);
            h = (h * 31) ^ (int)(pts[^1].X * 5.0);
            return h == 0 ? 42 : h;
        }
    }
}

/// <summary>
/// True single-stroke dashed / dotted line rendered with WPF DashStyles and smooth Bézier geometry.
/// </summary>
public sealed class DashedStroke : Stroke
{
    public bool IsDotted { get; }

    public DashedStroke(StylusPointCollection stylusPoints, DrawingAttributes drawingAttributes, bool isDotted = false)
        : base(stylusPoints, drawingAttributes)
    {
        IsDotted = isDotted;
    }

    public override Stroke Clone()
    {
        var copy = new DashedStroke(StylusPoints.Clone(), DrawingAttributes.Clone(), IsDotted);
        CustomStrokeMetadata.CopyExtendedProperties(this, copy);
        return copy;
    }

    protected override void DrawCore(DrawingContext drawingContext, DrawingAttributes drawingAttributes)
    {
        var pts = StylusPoints;
        if (pts.Count == 0) return;

        var brush = new SolidColorBrush(drawingAttributes.Color);
        brush.Freeze();

        double thickness = Math.Max(1.4, drawingAttributes.Width);
        if (pts.Count == 1)
        {
            drawingContext.DrawEllipse(brush, null, new Point(pts[0].X, pts[0].Y), thickness * 0.5, thickness * 0.5);
            return;
        }

        var pen = new Pen(brush, thickness)
        {
            DashStyle = IsDotted ? new DashStyle([0.08, 2.2], 0) : DashStyles.Dash,
            DashCap = PenLineCap.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        pen.Freeze();

        var geom = CustomStrokeMetadata.BuildSmoothPathGeometry(pts);
        drawingContext.DrawGeometry(null, pen, geom);
    }
}

/// <summary>
/// Fountain / Calligraphy stroke with smooth Bézier centerline, 38° nib angle modulation, and velocity tapering.
/// </summary>
public sealed class CalligraphyStroke : Stroke
{
    public double NibAngleDeg { get; }

    public CalligraphyStroke(StylusPointCollection stylusPoints, DrawingAttributes drawingAttributes, double nibAngleDeg = 38.0)
        : base(stylusPoints, drawingAttributes)
    {
        NibAngleDeg = nibAngleDeg;
    }

    public override Stroke Clone()
    {
        var copy = new CalligraphyStroke(StylusPoints.Clone(), DrawingAttributes.Clone(), NibAngleDeg);
        CustomStrokeMetadata.CopyExtendedProperties(this, copy);
        return copy;
    }

    protected override void DrawCore(DrawingContext drawingContext, DrawingAttributes drawingAttributes)
    {
        var pts = StylusPoints;
        if (pts.Count == 0) return;

        var brush = new SolidColorBrush(drawingAttributes.Color);
        brush.Freeze();

        double baseWidth = Math.Max(1.8, (drawingAttributes.Width + drawingAttributes.Height) * 0.5);
        if (pts.Count == 1)
        {
            drawingContext.DrawEllipse(brush, null, new Point(pts[0].X, pts[0].Y), baseWidth * 0.45, baseWidth * 0.45);
            return;
        }

        var samples = CustomStrokeMetadata.ResampleSmoothPoints(pts, maxStep: 3.5);
        if (samples.Count < 2)
        {
            drawingContext.DrawEllipse(brush, null, samples[0].Pt, baseWidth * 0.45, baseWidth * 0.45);
            return;
        }

        double nibRad = NibAngleDeg * Math.PI / 180.0;
        int n = samples.Count;
        var leftPts = new Point[n];
        var rightPts = new Point[n];

        for (int i = 0; i < n; i++)
        {
            Point pPrev = samples[Math.Max(0, i - 1)].Pt;
            Point pNext = samples[Math.Min(n - 1, i + 1)].Pt;
            Vector tangent = pNext - pPrev;
            double len = tangent.Length;
            if (len < 1e-4) tangent = new Vector(1, 0);
            else tangent /= len;

            double tangentAngle = Math.Atan2(tangent.Y, tangent.X);
            double angleFactor = 0.28 + 0.72 * Math.Abs(Math.Sin(tangentAngle - nibRad));

            double stepDist = i > 0 ? (samples[i].Pt - samples[i - 1].Pt).Length : 3.0;
            double velFactor = Math.Clamp(1.12 - stepDist * 0.015, 0.58, 1.16);

            // Lead-in and tail taper for crisp fountain-pen entry/exit
            double taper = 1.0;
            if (i < 4) taper = Math.Min(taper, 0.45 + 0.55 * (i / 4.0));
            if (n - 1 - i < 5) taper = Math.Min(taper, 0.35 + 0.65 * ((n - 1 - i) / 5.0));

            double pressureFactor = 0.62 + 0.52 * samples[i].Pressure;
            double halfW = Math.Max(0.65, baseWidth * 0.55 * angleFactor * velFactor * pressureFactor * taper);

            Vector normal = new(-tangent.Y, tangent.X);
            leftPts[i] = samples[i].Pt + normal * halfW;
            rightPts[i] = samples[i].Pt - normal * halfW;
        }

        var ribbon = new StreamGeometry();
        using (var ctx = ribbon.Open())
        {
            ctx.BeginFigure(leftPts[0], isFilled: true, isClosed: true);
            for (int i = 1; i < n; i++)
                ctx.LineTo(leftPts[i], isStroked: false, isSmoothJoin: true);
            for (int i = n - 1; i >= 0; i--)
                ctx.LineTo(rightPts[i], isStroked: false, isSmoothJoin: true);
        }
        ribbon.Freeze();

        drawingContext.DrawGeometry(brush, null, ribbon);
        // Smooth round start/end caps
        double startR = Math.Max(0.8, (leftPts[0] - rightPts[0]).Length * 0.5);
        double endR = Math.Max(0.8, (leftPts[^1] - rightPts[^1]).Length * 0.5);
        drawingContext.DrawEllipse(brush, null, samples[0].Pt, startR, startR);
        drawingContext.DrawEllipse(brush, null, samples[^1].Pt, endR, endR);
    }
}

/// <summary>
/// Blackboard Chalk stroke with porous grain & dry-brush dust texture.
/// </summary>
public sealed class ChalkStroke : Stroke
{
    public ChalkStroke(StylusPointCollection stylusPoints, DrawingAttributes drawingAttributes)
        : base(stylusPoints, drawingAttributes)
    {
    }

    public override Stroke Clone()
    {
        var copy = new ChalkStroke(StylusPoints.Clone(), DrawingAttributes.Clone());
        CustomStrokeMetadata.CopyExtendedProperties(this, copy);
        return copy;
    }

    protected override void DrawCore(DrawingContext drawingContext, DrawingAttributes drawingAttributes)
    {
        var pts = StylusPoints;
        if (pts.Count == 0) return;

        Color c = drawingAttributes.Color;
        double width = Math.Max(2.5, drawingAttributes.Width);

        var coreColor = Color.FromArgb((byte)Math.Clamp(c.A * 0.72, 40, 215), c.R, c.G, c.B);
        var coreBrush = new SolidColorBrush(coreColor);
        coreBrush.Freeze();

        var dustBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(c.A * 0.36, 20, 110), c.R, c.G, c.B));
        dustBrush.Freeze();

        var brightBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(c.A * 0.88, 55, 235), c.R, c.G, c.B));
        brightBrush.Freeze();

        if (pts.Count == 1)
        {
            drawingContext.DrawEllipse(coreBrush, null, new Point(pts[0].X, pts[0].Y), width * 0.5, width * 0.5);
            return;
        }

        // Soft porous base path
        var basePen = new Pen(coreBrush, width * 0.88)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round,
            DashStyle = new DashStyle([2.2, 0.45], 0),
            DashCap = PenLineCap.Round
        };
        basePen.Freeze();
        drawingContext.DrawGeometry(null, basePen, CustomStrokeMetadata.BuildSmoothPathGeometry(pts));

        // Deterministic chalk grain & powder flecks along the stroke
        var samples = CustomStrokeMetadata.ResampleSmoothPoints(pts, maxStep: Math.Max(2.5, width * 0.4));
        var rng = new Random(CustomStrokeMetadata.ComputeStrokeSeed(pts));
        double spread = width * 0.65;

        foreach (var (pt, pressure) in samples)
        {
            int grains = Math.Clamp((int)(width * 0.65), 2, 7);
            for (int g = 0; g < grains; g++)
            {
                double ox = (rng.NextDouble() * 2 - 1) * spread;
                double oy = (rng.NextDouble() * 2 - 1) * spread;
                double r = Math.Max(0.6, width * (0.08 + rng.NextDouble() * 0.14) * (0.7 + pressure * 0.4));
                var b = g == 0 ? brightBrush : dustBrush;
                drawingContext.DrawEllipse(b, null, new Point(pt.X + ox, pt.Y + oy), r, r);
            }
        }
    }
}

/// <summary>
/// Graphite Sketch Pencil stroke with subtle paper-tooth opacity modulation.
/// </summary>
public sealed class PencilStroke : Stroke
{
    public PencilStroke(StylusPointCollection stylusPoints, DrawingAttributes drawingAttributes)
        : base(stylusPoints, drawingAttributes)
    {
    }

    public override Stroke Clone()
    {
        var copy = new PencilStroke(StylusPoints.Clone(), DrawingAttributes.Clone());
        CustomStrokeMetadata.CopyExtendedProperties(this, copy);
        return copy;
    }

    protected override void DrawCore(DrawingContext drawingContext, DrawingAttributes drawingAttributes)
    {
        var pts = StylusPoints;
        if (pts.Count == 0) return;

        Color c = drawingAttributes.Color;
        double width = Math.Max(1.4, drawingAttributes.Width);

        var haloBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(c.A * 0.22, 16, 75), c.R, c.G, c.B));
        haloBrush.Freeze();

        var coreBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(c.A * 0.68, 45, 195), c.R, c.G, c.B));
        coreBrush.Freeze();

        var grainBrush = new SolidColorBrush(Color.FromArgb((byte)Math.Clamp(c.A * 0.42, 24, 130), c.R, c.G, c.B));
        grainBrush.Freeze();

        if (pts.Count == 1)
        {
            drawingContext.DrawEllipse(coreBrush, null, new Point(pts[0].X, pts[0].Y), width * 0.5, width * 0.5);
            return;
        }

        var geom = CustomStrokeMetadata.BuildSmoothPathGeometry(pts);

        // Soft graphite edge
        var haloPen = new Pen(haloBrush, width * 1.25)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        haloPen.Freeze();
        drawingContext.DrawGeometry(null, haloPen, geom);

        // Core graphite lead
        var corePen = new Pen(coreBrush, width * 0.78)
        {
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round,
            LineJoin = PenLineJoin.Round
        };
        corePen.Freeze();
        drawingContext.DrawGeometry(null, corePen, geom);

        // Fine paper-tooth micro-stipple along stroke
        var samples = CustomStrokeMetadata.ResampleSmoothPoints(pts, maxStep: Math.Max(2.5, width * 0.55));
        var rng = new Random(CustomStrokeMetadata.ComputeStrokeSeed(pts));
        double spread = width * 0.45;
        foreach (var (pt, pressure) in samples)
        {
            if (rng.NextDouble() > 0.65) continue;
            double ox = (rng.NextDouble() * 2 - 1) * spread;
            double oy = (rng.NextDouble() * 2 - 1) * spread;
            double r = Math.Max(0.45, width * 0.14 * (0.6 + pressure * 0.5));
            drawingContext.DrawEllipse(grainBrush, null, new Point(pt.X + ox, pt.Y + oy), r, r);
        }
    }
}

/// <summary>
/// Thread-safe DynamicRenderer so dashed and textured pens preview accurately while drawing.
/// </summary>
public sealed class CaptnzDynamicRenderer : DynamicRenderer
{
    public volatile ToolType ActiveTool = ToolType.PenFountain;
    public volatile bool IsDotted;

    protected override void OnDraw(DrawingContext drawingContext, StylusPointCollection stylusPoints, Geometry geometry, Brush fillBrush)
    {
        if (ActiveTool == ToolType.PenDashed && stylusPoints.Count >= 2)
        {
            Color col = DrawingAttributes.Color;
            var b = new SolidColorBrush(col);
            b.Freeze();
            var pen = new Pen(b, Math.Max(1.4, DrawingAttributes.Width))
            {
                DashStyle = IsDotted ? new DashStyle([0.08, 2.2], 0) : DashStyles.Dash,
                DashCap = PenLineCap.Round,
                StartLineCap = PenLineCap.Round,
                EndLineCap = PenLineCap.Round,
                LineJoin = PenLineJoin.Round
            };
            pen.Freeze();
            drawingContext.DrawGeometry(null, pen, CustomStrokeMetadata.BuildSmoothPathGeometry(stylusPoints));
            return;
        }

        base.OnDraw(drawingContext, stylusPoints, geometry, fillBrush);
    }
}

/// <summary>
/// InkCanvas subclass exposing protected DynamicRenderer setter for custom live stroke previews.
/// </summary>
public sealed class CaptnzInkCanvas : System.Windows.Controls.InkCanvas
{
    public new DynamicRenderer DynamicRenderer
    {
        get => base.DynamicRenderer;
        set => base.DynamicRenderer = value;
    }
}
