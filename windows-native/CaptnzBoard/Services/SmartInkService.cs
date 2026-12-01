using System.IO;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using Windows.Globalization;
using Windows.Media.Ocr;
using Windows.UI.Input.Inking;
using Windows.UI.Input.Inking.Analysis;
using WpfStroke = System.Windows.Ink.Stroke;
using WinRtInkStroke = Windows.UI.Input.Inking.InkStroke;
using WinRtPoint = Windows.Foundation.Point;

namespace CaptnzBoard.Services;

public sealed class SmartInkResult
{
    public string Text { get; init; } = string.Empty;
    public Rect Bounds { get; init; }
}

public sealed record OfflinePackStatus(string Code, string DisplayName, bool IsReady);

/// <summary>
/// 100% offline handwriting recognition powered by Windows InkRecognizerContainer &amp; InkAnalyzer,
/// with high-contrast PNG rendering fallback to offline Tesseract.
/// </summary>
public sealed class SmartInkService
{
    public string SelectedLanguageCode { get; set; } = "en-US";

    public static IReadOnlyList<OfflinePackStatus> GetOfflinePackStatuses()
    {
        var installedRecognizers = new List<string>();
        try
        {
            var container = new InkRecognizerContainer();
            foreach (var r in container.GetRecognizers())
            {
                if (!string.IsNullOrWhiteSpace(r.Name))
                    installedRecognizers.Add(r.Name);
            }
        }
        catch { }

        bool CheckPack(string langTag, params string[] keywords)
        {
            try
            {
                var lang = new Language(langTag);
                if (OcrEngine.IsLanguageSupported(lang))
                    return true;
            }
            catch { }

            return installedRecognizers.Any(name =>
                keywords.Any(k => name.Contains(k, StringComparison.OrdinalIgnoreCase)));
        }

        return
        [
            new("en-US", "English", CheckPack("en-US", "English", "en-")),
            new("ml-IN", "മലയാളം", CheckPack("ml-IN", "Malayalam", "മലയാളം")),
            new("ar-SA", "العربية", CheckPack("ar-SA", "Arabic", "العربية")),
        ];
    }

    public Task<SmartInkResult?> RecognizeStrokesAsync(IReadOnlyList<WpfStroke> strokes, string? languageCode = null)
        => RecognizeStrokesWithFallbackAsync(strokes, null, languageCode);

    public async Task<SmartInkResult?> RecognizeStrokesWithFallbackAsync(
        IReadOnlyList<WpfStroke> strokes,
        Func<string, string, Task<string?>>? tesseractFallbackAsync,
        string? languageCode = null)
    {
        if (strokes.Count == 0) return null;

        Rect combinedBounds = Rect.Empty;
        foreach (var s in strokes)
        {
            var b = s.GetBounds();
            if (!b.IsEmpty)
                combinedBounds = combinedBounds.IsEmpty ? b : Rect.Union(combinedBounds, b);
        }
        if (combinedBounds.IsEmpty) return null;

        string targetLang = languageCode ?? SelectedLanguageCode;
        string recognizedText = await TryRecognizeViaWinRtAsync(strokes, combinedBounds, targetLang);

        // Fallback: render WPF strokes onto a crisp high-contrast white-background PNG and run offline Tesseract
        if (string.IsNullOrWhiteSpace(recognizedText) && tesseractFallbackAsync != null)
        {
            string? pngDataUrl = RenderStrokesToHighContrastPngDataUrl(strokes, combinedBounds);
            if (!string.IsNullOrEmpty(pngDataUrl))
            {
                string? tessText = await tesseractFallbackAsync(pngDataUrl, targetLang);
                if (!string.IsNullOrWhiteSpace(tessText))
                    recognizedText = tessText;
            }
        }

        if (string.IsNullOrWhiteSpace(recognizedText))
            return null;

        return new SmartInkResult
        {
            Text = recognizedText.Trim(),
            Bounds = combinedBounds
        };
    }

    private static async Task<string> TryRecognizeViaWinRtAsync(
        IReadOnlyList<WpfStroke> strokes,
        Rect combinedBounds,
        string targetLang)
    {
        var builder = new InkStrokeBuilder();
        var winRtStrokes = new List<WinRtInkStroke>();

        // Normalize coordinates near (24, 24) so WinRT InkRecognizer handles arbitrary canvas offsets cleanly
        double ox = combinedBounds.X - 24.0;
        double oy = combinedBounds.Y - 24.0;

        foreach (var wpfStroke in strokes)
        {
            var pts = new List<InkPoint>();
            Point? lastPt = null;
            foreach (var sp in wpfStroke.StylusPoints)
            {
                var p = new Point(sp.X - ox, sp.Y - oy);
                if (lastPt.HasValue && (p - lastPt.Value).Length < 0.4) continue;
                pts.Add(new InkPoint(new WinRtPoint(p.X, p.Y), Math.Clamp(sp.PressureFactor, 0.1f, 1.0f)));
                lastPt = p;
            }

            if (pts.Count == 0 && wpfStroke.StylusPoints.Count > 0)
            {
                var sp = wpfStroke.StylusPoints[0];
                pts.Add(new InkPoint(new WinRtPoint(sp.X - ox, sp.Y - oy), 0.5f));
            }
            if (pts.Count == 0) continue;

            try
            {
                var winRtStroke = builder.CreateStrokeFromInkPoints(pts, System.Numerics.Matrix3x2.Identity);
                winRtStrokes.Add(winRtStroke);
            }
            catch { }
        }

        if (winRtStrokes.Count == 0) return string.Empty;

        // 1. Primary: Windows InkRecognizerContainer (supports English + installed language packs)
        try
        {
            var container = new InkRecognizerContainer();
            var recognizers = container.GetRecognizers();
            string keyword = targetLang.StartsWith("ar", StringComparison.OrdinalIgnoreCase) ? "Arabic"
                : targetLang.StartsWith("ml", StringComparison.OrdinalIgnoreCase) ? "Malayalam"
                : "English";

            var matched = recognizers.FirstOrDefault(r =>
                r.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase));
            if (matched != null)
                container.SetDefaultRecognizer(matched);

            var strokeContainer = new InkStrokeContainer();
            strokeContainer.AddStrokes(winRtStrokes);
            var results = await container.RecognizeAsync(strokeContainer, InkRecognitionTarget.All);
            var words = results
                .Select(r => r.GetTextCandidates().FirstOrDefault())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();

            if (words.Count > 0)
                return string.Join(" ", words);
        }
        catch { }

        // 2. Secondary: Windows InkAnalyzer layout + line analysis
        try
        {
            var analyzer = new InkAnalyzer();
            analyzer.AddDataForStrokes(winRtStrokes);
            var result = await analyzer.AnalyzeAsync();

            if (result.Status == InkAnalysisStatus.Updated)
            {
                var writingRegions = analyzer.AnalysisRoot
                    .FindNodes(InkAnalysisNodeKind.InkWord)
                    .OfType<InkAnalysisInkWord>()
                    .ToList();

                if (writingRegions.Count > 0)
                {
                    var lines = analyzer.AnalysisRoot
                        .FindNodes(InkAnalysisNodeKind.Line)
                        .OfType<InkAnalysisLine>()
                        .OrderBy(l => l.BoundingRect.Top)
                        .Select(l => l.RecognizedText?.Trim())
                        .Where(t => !string.IsNullOrWhiteSpace(t))
                        .ToList();

                    if (lines.Count > 0)
                        return string.Join(Environment.NewLine, lines);

                    string joined = string.Join(" ", writingRegions.Select(w => w.RecognizedText).Where(t => !string.IsNullOrWhiteSpace(t)));
                    if (!string.IsNullOrWhiteSpace(joined)) return joined;
                }

                var rootText = analyzer.AnalysisRoot
                    .FindNodes(InkAnalysisNodeKind.WritingRegion)
                    .OfType<InkAnalysisWritingRegion>()
                    .OrderBy(r => r.BoundingRect.Top)
                    .Select(r => r.RecognizedText?.Trim())
                    .Where(t => !string.IsNullOrWhiteSpace(t));
                string fallback = string.Join(Environment.NewLine, rootText);
                if (!string.IsNullOrWhiteSpace(fallback)) return fallback;
            }
        }
        catch { }

        return string.Empty;
    }

    public static string? RenderStrokesToHighContrastPngDataUrl(IReadOnlyList<WpfStroke> strokes, Rect bounds)
    {
        if (strokes.Count == 0 || bounds.IsEmpty) return null;

        byte[]? EncodeOnCurrentThread()
        {
            const double pad = 28.0;
            double srcW = Math.Max(48, bounds.Width + pad * 2);
            double srcH = Math.Max(48, bounds.Height + pad * 2);
            // Scale small handwriting up so Tesseract sees crisp >= 140px glyphs
            double scale = Math.Clamp(Math.Max(2.0, 220.0 / Math.Min(srcW, srcH)), 1.75, 3.5);
            int pxW = Math.Clamp((int)Math.Ceiling(srcW * scale), 96, 3200);
            int pxH = Math.Clamp((int)Math.Ceiling(srcH * scale), 96, 3200);

            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, srcW, srcH));
                dc.PushTransform(new TranslateTransform(pad - bounds.X, pad - bounds.Y));

                var blackBrush = Brushes.Black;
                foreach (var s in strokes)
                {
                    var pts = s.StylusPoints;
                    if (pts.Count == 0) continue;
                    double thickness = Math.Clamp(s.DrawingAttributes.Width, 2.5, 14.0);
                    if (pts.Count == 1)
                    {
                        dc.DrawEllipse(blackBrush, null, new Point(pts[0].X, pts[0].Y), thickness * 0.55, thickness * 0.55);
                        continue;
                    }

                    var pen = new Pen(blackBrush, thickness)
                    {
                        StartLineCap = PenLineCap.Round,
                        EndLineCap = PenLineCap.Round,
                        LineJoin = PenLineJoin.Round
                    };
                    pen.Freeze();

                    var geom = new StreamGeometry();
                    using (var gctx = geom.Open())
                    {
                        gctx.BeginFigure(new Point(pts[0].X, pts[0].Y), isFilled: false, isClosed: false);
                        for (int i = 1; i < pts.Count; i++)
                            gctx.LineTo(new Point(pts[i].X, pts[i].Y), isStroked: true, isSmoothJoin: true);
                    }
                    geom.Freeze();
                    dc.DrawGeometry(null, pen, geom);
                }
                dc.Pop();
            }

            var rtb = new RenderTargetBitmap(pxW, pxH, 96.0 * scale, 96.0 * scale, PixelFormats.Pbgra32);
            rtb.Render(dv);

            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(rtb));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }

        byte[]? pngBytes = Application.Current?.Dispatcher != null && !Application.Current.Dispatcher.CheckAccess()
            ? Application.Current.Dispatcher.Invoke(EncodeOnCurrentThread)
            : EncodeOnCurrentThread();

        return pngBytes is { Length: > 0 }
            ? $"data:image/png;base64,{Convert.ToBase64String(pngBytes)}"
            : null;
    }
}
