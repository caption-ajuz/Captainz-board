using System.IO;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Media;
using CaptnzBoard.Controls;
using CaptnzBoard.Models;
using PdfSharpCore.Drawing;
using PdfSharpCore.Pdf;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;
using PdfDocument = PdfSharpCore.Pdf.PdfDocument;
using WinRtPdfDocument = Windows.Data.Pdf.PdfDocument;

namespace CaptnzBoard.Services;

public static class PdfExportService
{
    private const double PdfWidth = 1920.0;
    private const double PdfHeight = 1080.0;
    private const double Scale = PdfWidth / BoardPage.CanvasWidth; // 0.5

    public static Task ExportPagesToPdfAsync(IReadOnlyList<BoardPage> pages, string outputPath)
    {
        return Task.Run(() =>
        {
            using var doc = new PdfDocument();
            doc.Info.Title = "Captnz Board Export";
            doc.Info.Creator = $"Captnz Board v{App.CurrentVersion}";

            foreach (var boardPage in pages)
            {
                var pdfPage = doc.AddPage();
                pdfPage.Width = XUnit.FromPoint(PdfWidth);
                pdfPage.Height = XUnit.FromPoint(PdfHeight);

                using var gfx = XGraphics.FromPdfPage(pdfPage);
                DrawVectorBackground(gfx, boardPage.Background);

                if (boardPage.BackgroundImageBytes is { Length: > 0 } bgBytes)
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

    public static async Task<List<byte[]>> ImportPdfPagesAsPngAsync(string pdfPath, uint maxPages = 30)
    {
        var result = new List<byte[]>();
        var file = await StorageFile.GetFileFromPathAsync(pdfPath);
        var pdfDoc = await WinRtPdfDocument.LoadFromFileAsync(file);
        uint count = Math.Min(pdfDoc.PageCount, maxPages);

        for (uint i = 0; i < count; i++)
        {
            using var page = pdfDoc.GetPage(i);
            using var stream = new InMemoryRandomAccessStream();
            var options = new PdfPageRenderOptions
            {
                DestinationWidth = 2560
            };
            await page.RenderToStreamAsync(stream, options);
            stream.Seek(0);
            using var netStream = stream.AsStreamForRead();
            using var ms = new MemoryStream();
            await netStream.CopyToAsync(ms);
            result.Add(ms.ToArray());
        }

        return result;
    }

    private static void DrawVectorBackground(XGraphics gfx, BoardBackground bg)
    {
        var bgColor = bg == BoardBackground.SolidBlack
            ? XColor.FromArgb(9, 13, 22)
            : XColors.White;
        gfx.DrawRectangle(new XSolidBrush(bgColor), 0, 0, PdfWidth, PdfHeight);

        if (bg == BoardBackground.RuledLines)
        {
            var pen = new XPen(XColor.FromArgb(203, 213, 225), 0.75);
            double step = 64 * Scale;
            for (double y = step; y < PdfHeight; y += step)
                gfx.DrawLine(pen, 0, y, PdfWidth, y);
        }
        else if (bg == BoardBackground.GridGraph)
        {
            double step = 48 * Scale;
            var minorPen = new XPen(XColor.FromArgb(226, 232, 240), 0.5);
            var majorPen = new XPen(XColor.FromArgb(203, 213, 225), 0.9);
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
            double step = 48 * Scale;
            var dotBrush = new XSolidBrush(XColor.FromArgb(148, 163, 184));
            for (double x = step / 2; x < PdfWidth; x += step)
            {
                for (double y = step / 2; y < PdfHeight; y += step)
                    gfx.DrawEllipse(dotBrush, x - 1.2, y - 1.2, 2.4, 2.4);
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
                double angle = Math.Atan2(y2 - y1, x2 - x1);
                double headLen = Math.Max(9, shape.StrokeWidth * 4.5 * Scale);
                const double headAngle = Math.PI / 6.0;
                gfx.DrawLine(pen, x2, y2, x2 - headLen * Math.Cos(angle - headAngle), y2 - headLen * Math.Sin(angle - headAngle));
                gfx.DrawLine(pen, x2, y2, x2 - headLen * Math.Cos(angle + headAngle), y2 - headLen * Math.Sin(angle + headAngle));
                break;

            case ToolType.ShapeRect:
                gfx.DrawRectangle(pen, Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
                break;

            case ToolType.ShapeCircle:
                gfx.DrawEllipse(pen, Math.Min(x1, x2), Math.Min(y1, y2), Math.Abs(x2 - x1), Math.Abs(y2 - y1));
                break;

            case ToolType.ShapeTriangle:
                double left = Math.Min(x1, x2);
                double right = Math.Max(x1, x2);
                double top = Math.Min(y1, y2);
                double bottom = Math.Max(y1, y2);
                gfx.DrawPolygon(pen,
                [
                    new XPoint((left + right) / 2.0, top),
                    new XPoint(right, bottom),
                    new XPoint(left, bottom)
                ]);
                break;
        }
    }

    private static void DrawVectorText(XGraphics gfx, BoardTextData text)
    {
        if (string.IsNullOrWhiteSpace(text.Text)) return;

        var xColor = XColor.FromArgb(text.Color.A, text.Color.R, text.Color.G, text.Color.B);
        var brush = new XSolidBrush(xColor);
        double fontSize = Math.Max(8, text.FontSize * Scale);
        var font = new XFont("Segoe UI", fontSize, XFontStyle.Regular);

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

        var lines = text.Text.Replace("\r\n", "\n").Split('\n');
        double lineY = y + fontSize;
        foreach (var line in lines)
        {
            gfx.DrawString(line, font, brush, new XPoint(x + 4, lineY));
            lineY += fontSize * 1.3;
        }

        gfx.Restore(state);
    }

    private static void DrawImageBytes(XGraphics gfx, byte[] bytes, double x, double y, double w, double h, double rotDeg)
    {
        using var ms = new MemoryStream(bytes);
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
