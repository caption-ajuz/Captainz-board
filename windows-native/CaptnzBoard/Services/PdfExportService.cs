using System.IO;
using System.Windows;
using System.Windows.Ink;
using CaptnzBoard.Models;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using Windows.Data.Pdf;
using Windows.Storage.Streams;
using PdfDocument = PdfSharpCore.Pdf.PdfDocument;

namespace CaptnzBoard.Services;

public static class PdfExportService
{
    private const double PdfWidth = 1920.0;
    private const double PdfHeight = 1080.0;
    private const double Scale = PdfWidth / BoardPage.CanvasWidth; // 1.0

    public static async Task ExportPagesToPdfAsync(IReadOnlyList<BoardPage> pages, string outputPath)
    {
        // Pre-fetch any lazy PDF page backgrounds before entering PdfSharpCore loop
        var resolvedBgBytes = new byte[pages.Count][];
        for (int i = 0; i < pages.Count; i++)
        {
            var p = pages[i];
            if (p.BackgroundImageBytes is { Length: > 0 } existing)
            {
                resolvedBgBytes[i] = existing;
            }
            else if (!string.IsNullOrEmpty(p.PdfSessionId))
            {
                var session = PdfImportService.GetSession(p.PdfSessionId);
                if (session != null && p.PdfPageIndex < session.PageCount)
                {
                    using var pdfPage = session.Document.GetPage(p.PdfPageIndex);
                    using var stream = new InMemoryRandomAccessStream();
                    await pdfPage.RenderToStreamAsync(stream, new PdfPageRenderOptions
                    {
                        DestinationWidth = 2640,
                        BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255),
                        IsIgnoringHighContrast = true
                    });
                    stream.Seek(0);
                    using var netStream = stream.AsStreamForRead();
                    using var ms = new MemoryStream();
                    await netStream.CopyToAsync(ms);
                    resolvedBgBytes[i] = ms.ToArray();
                }
            }
        }

        await Task.Run(() =>
        {
            using var doc = new PdfDocument();
            doc.Info.Title = "Captnz Board Export";
            doc.Info.Creator = $"Captnz Board v{App.CurrentVersion}";

            for (int i = 0; i < pages.Count; i++)
            {
                var boardPage = pages[i];
                var pdfPage = doc.AddPage();
                pdfPage.Width = XUnit.FromPoint(PdfWidth);
                pdfPage.Height = XUnit.FromPoint(PdfHeight);

                using var gfx = XGraphics.FromPdfPage(pdfPage);
                DrawVectorBackground(gfx, boardPage.Background);

                if (resolvedBgBytes[i] is { Length: > 0 } bgBytes)
                {
                    DrawImageBytes(gfx, bgBytes, 0, 0, PdfWidth, PdfHeight, 0);
                }

                foreach (var img in boardPage.Images)
                {
                    DrawImageBytes(
                        gfx,
                        img.PngBytes,
                        img.X * Scale,
                        img.Y * Scale,
                        img.Width * Scale,
                        img.Height * Scale,
                        img.RotationDeg);
                }

                foreach (var stroke in boardPage.Strokes)
                {
                    DrawVectorStroke(gfx, stroke);
                }

                foreach (var shape in boardPage.Shapes)
                {
                    DrawVectorShape(gfx, shape);
                }

                foreach (var text in boardPage.Texts)
                {
                    DrawVectorText(gfx, text);
                }
            }

            doc.Save(outputPath);
        });
    }

    private static void DrawVectorBackground(XGraphics gfx, BoardBackground bg)
    {
        var bgColor = bg == BoardBackground.SolidBlack
            ? XColor.FromArgb(11, 15, 23)
            : XColors.White;
        gfx.DrawRectangle(new XSolidBrush(bgColor), 0, 0, PdfWidth, PdfHeight);

        if (bg == BoardBackground.RuledLines)
        {
            var pen = new XPen(XColor.FromArgb(203, 213, 225), 0.9);
            const double step = 44;
            for (double y = step; y < PdfHeight; y += step)
                gfx.DrawLine(pen, 0, y, PdfWidth, y);
        }
        else if (bg == BoardBackground.GridGraph)
        {
            const double step = 32;
            var minorPen = new XPen(XColor.FromArgb(226, 232, 240), 0.7);
            var majorPen = new XPen(XColor.FromArgb(203, 213, 225), 1.1);
            int idx = 0;
            for (double x = step; x < PdfWidth; x += step)
            {
                idx++;
                gfx.DrawLine(idx % 4 == 0 ? majorPen : minorPen, x, 0, x, PdfHeight);
            }
            idx = 0;
            for (double y = step; y < PdfHeight; y += step)
            {
                idx++;
                gfx.DrawLine(idx % 4 == 0 ? majorPen : minorPen, 0, y, PdfWidth, y);
            }
        }
        else if (bg == BoardBackground.DottedGrid)
        {
            const double step = 32;
            var dotBrush = new XSolidBrush(XColor.FromArgb(148, 163, 184));
            for (double x = step / 2; x < PdfWidth; x += step)
            {
                for (double y = step / 2; y < PdfHeight; y += step)
                    gfx.DrawEllipse(dotBrush, x - 1.5, y - 1.5, 3.0, 3.0);
            }
        }
    }

    private static void DrawVectorStroke(XGraphics gfx, Stroke stroke)
    {
        var pts = stroke.StylusPoints;
        if (pts.Count == 0) return;

        var attr = stroke.DrawingAttributes;
        byte alpha = attr.IsHighlighter ? (byte)96 : attr.Color.A;
        var xColor = XColor.FromArgb(alpha, attr.Color.R, attr.Color.G, attr.Color.B);
        double width = Math.Max(0.8, attr.Width * Scale);

        var pen = new XPen(xColor, width)
        {
            LineCap = XLineCap.Round,
            LineJoin = XLineJoin.Round
        };
        if (stroke is DashedStroke ds)
        {
            pen.DashStyle = ds.IsDotted ? XDashStyle.Dot : XDashStyle.Dash;
        }

        if (pts.Count == 1)
        {
            double x = pts[0].X * Scale;
            double y = pts[0].Y * Scale;
            gfx.DrawEllipse(new XSolidBrush(xColor), x - width / 2, y - width / 2, width, width);
            return;
        }

        var xPts = pts.Select(p => new XPoint(p.X * Scale, p.Y * Scale)).ToArray();
        gfx.DrawCurve(pen, xPts, 0.35);
    }

    private static void DrawVectorShape(XGraphics gfx, BoardShapeData shape)
    {
        var xColor = XColor.FromArgb(shape.Color.A, shape.Color.R, shape.Color.G, shape.Color.B);
        double width = Math.Max(1.0, shape.StrokeWidth * Scale);
        var pen = new XPen(xColor, width)
        {
            LineCap = XLineCap.Round,
            LineJoin = XLineJoin.Round
        };
        if (shape.IsDashed)
            pen.DashStyle = XDashStyle.Dash;

        double x1 = shape.Start.X * Scale;
        double y1 = shape.Start.Y * Scale;
        double x2 = shape.End.X * Scale;
        double y2 = shape.End.Y * Scale;

        switch (shape.ShapeType)
        {
            case ToolType.ShapeLine:
                gfx.DrawLine(pen, x1, y1, x2, y2);
                break;

            case ToolType.ShapeArrow:
                gfx.DrawLine(pen, x1, y1, x2, y2);
                DrawPdfArrowHead(gfx, pen, x1, y1, x2, y2, shape.StrokeWidth);
                break;

            case ToolType.ShapeDoubleArrow:
                gfx.DrawLine(pen, x1, y1, x2, y2);
                DrawPdfArrowHead(gfx, pen, x1, y1, x2, y2, shape.StrokeWidth);
                DrawPdfArrowHead(gfx, pen, x2, y2, x1, y1, shape.StrokeWidth);
                break;

            case ToolType.ShapeRect:
                gfx.DrawRectangle(pen, Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
                break;

            case ToolType.ShapeRoundedRect:
            {
                double rx = Math.Min(x1, x2), ry = Math.Min(y1, y2);
                double rw = Math.Abs(x2 - x1), rh = Math.Abs(y2 - y1);
                double r = Math.Min(24, Math.Min(rw, rh) * 0.2);
                gfx.DrawRoundedRectangle(pen, rx, ry, rw, rh, r, r);
                break;
            }

            case ToolType.ShapeCircle:
                gfx.DrawEllipse(pen, Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
                break;

            case ToolType.ShapeTriangle:
            {
                double left = Math.Min(x1, x2), right = Math.Max(x1, x2);
                double top = Math.Min(y1, y2), bottom = Math.Max(y1, y2);
                gfx.DrawPolygon(pen,
                [
                    new XPoint((left + right) / 2.0, top),
                    new XPoint(right, bottom),
                    new XPoint(left, bottom)
                ]);
                break;
            }

            case ToolType.ShapeStar:
            {
                double left = Math.Min(x1, x2), right = Math.Max(x1, x2);
                double top = Math.Min(y1, y2), bottom = Math.Max(y1, y2);
                double cx = (left + right) / 2.0, cy = (top + bottom) / 2.0;
                double rx = Math.Max(10, (right - left) / 2.0), ry = Math.Max(10, (bottom - top) / 2.0);
                var pts = new XPoint[10];
                for (int i = 0; i < 10; i++)
                {
                    double a = -Math.PI / 2.0 + i * Math.PI / 5.0;
                    double mult = (i % 2 == 0) ? 1.0 : 0.42;
                    pts[i] = new XPoint(cx + Math.Cos(a) * rx * mult, cy + Math.Sin(a) * ry * mult);
                }
                gfx.DrawPolygon(pen, pts);
                break;
            }

            case ToolType.ShapeAxes:
            {
                double left = Math.Min(x1, x2), right = Math.Max(x1, x2);
                double top = Math.Min(y1, y2), bottom = Math.Max(y1, y2);
                double cx = (left + right) / 2.0, cy = (top + bottom) / 2.0;
                gfx.DrawLine(pen, left, cy, right, cy);
                gfx.DrawLine(pen, cx, bottom, cx, top);
                DrawPdfArrowHead(gfx, pen, left, cy, right, cy, shape.StrokeWidth);
                DrawPdfArrowHead(gfx, pen, right, cy, left, cy, shape.StrokeWidth);
                DrawPdfArrowHead(gfx, pen, cx, bottom, cx, top, shape.StrokeWidth);
                DrawPdfArrowHead(gfx, pen, cx, top, cx, bottom, shape.StrokeWidth);
                break;
            }
        }
    }

    private static void DrawPdfArrowHead(XGraphics gfx, XPen pen, double x1, double y1, double x2, double y2, double strokeWidth)
    {
        double angle = Math.Atan2(y2 - y1, x2 - x1);
        double headLen = Math.Max(14, strokeWidth * 3.8 * Scale);
        const double headAngle = Math.PI / 6.0;
        gfx.DrawLine(pen, x2, y2, x2 - headLen * Math.Cos(angle - headAngle), y2 - headLen * Math.Sin(angle - headAngle));
        gfx.DrawLine(pen, x2, y2, x2 - headLen * Math.Cos(angle + headAngle), y2 - headLen * Math.Sin(angle + headAngle));
    }

    private static void DrawVectorText(XGraphics gfx, BoardTextData text)
    {
        double x = text.X * Scale;
        double y = text.Y * Scale;
        double w = text.Width * Scale;
        double h = text.Height * Scale;

        var state = gfx.Save();
        if (Math.Abs(text.RotationDeg) > 0.1)
        {
            gfx.TranslateTransform(x + w / 2, y + h / 2);
            gfx.RotateTransform(text.RotationDeg);
            gfx.TranslateTransform(-(x + w / 2), -(y + h / 2));
        }

        if (text.IsStickyNote)
        {
            var sb = text.StickyBackground;
            var bgBrush = new XSolidBrush(XColor.FromArgb(sb.A, sb.R, sb.G, sb.B));
            gfx.DrawRoundedRectangle(bgBrush, x, y, w, h, 12, 12);
        }

        if (!string.IsNullOrWhiteSpace(text.Text))
        {
            var xColor = XColor.FromArgb(text.Color.A, text.Color.R, text.Color.G, text.Color.B);
            var brush = new XSolidBrush(xColor);
            double fontSize = Math.Max(8, text.FontSize * Scale);
            var style = (text.IsBold, text.IsItalic) switch
            {
                (true, true) => XFontStyle.BoldItalic,
                (true, false) => XFontStyle.Bold,
                (false, true) => XFontStyle.Italic,
                _ => XFontStyle.Regular
            };
            var font = new XFont("Segoe UI", fontSize, style);

            var lines = text.Text.Replace("\r\n", "\n").Split('\n');
            double lineY = y + fontSize + 8;
            foreach (var line in lines)
            {
                gfx.DrawString(line, font, brush, new XPoint(x + 10, lineY));
                lineY += fontSize * 1.3;
            }
        }

        gfx.Restore(state);
    }

    private static void DrawImageBytes(XGraphics gfx, byte[] bytes, double x, double y, double w, double h, double rotDeg)
    {
        using var xImg = XImage.FromStream(() => new MemoryStream(bytes));
        var state = gfx.Save();
        if (Math.Abs(rotDeg) > 0.1)
        {
            gfx.TranslateTransform(x + w / 2, y + h / 2);
            gfx.RotateTransform(rotDeg);
            gfx.TranslateTransform(-(x + w / 2), -(y + h / 2));
        }
        gfx.DrawImage(xImg, x, y, w, h);
        gfx.Restore(state);
    }
}
