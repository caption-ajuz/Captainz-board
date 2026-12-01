using System.Windows;
using System.Windows.Ink;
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

/// <summary>
/// 100% offline handwriting recognition powered by Windows built-in InkAnalyzer.
/// </summary>
public sealed class SmartInkService
{
    public async Task<SmartInkResult?> RecognizeStrokesAsync(IReadOnlyList<WpfStroke> strokes)
    {
        if (strokes.Count == 0) return null;

        var analyzer = new InkAnalyzer();
        var builder = new InkStrokeBuilder();
        var winRtStrokes = new List<WinRtInkStroke>();

        Rect combinedBounds = Rect.Empty;

        foreach (var wpfStroke in strokes)
        {
            var bounds = wpfStroke.GetBounds();
            combinedBounds = combinedBounds.IsEmpty ? bounds : Rect.Union(combinedBounds, bounds);

            var pts = wpfStroke.StylusPoints
                .Select(sp => new InkPoint(new WinRtPoint(sp.X, sp.Y), Math.Clamp(sp.PressureFactor, 0.1f, 1.0f)))
                .ToList();

            if (pts.Count == 0) continue;

            var winRtStroke = builder.CreateStrokeFromInkPoints(pts, System.Numerics.Matrix3x2.Identity);
            winRtStrokes.Add(winRtStroke);
        }

        if (winRtStrokes.Count == 0) return null;

        analyzer.AddDataForStrokes(winRtStrokes);
        var result = await analyzer.AnalyzeAsync();

        if (result.Status != InkAnalysisStatus.Updated)
            return null;

        var writingRegions = analyzer.AnalysisRoot
            .FindNodes(InkAnalysisNodeKind.InkWord)
            .OfType<InkAnalysisInkWord>()
            .ToList();

        string recognizedText;
        if (writingRegions.Count > 0)
        {
            // Group words into lines by Y coordinate, then join words left-to-right
            var lines = analyzer.AnalysisRoot
                .FindNodes(InkAnalysisNodeKind.Line)
                .OfType<InkAnalysisLine>()
                .OrderBy(l => l.BoundingRect.Top)
                .Select(l => l.RecognizedText?.Trim())
                .Where(t => !string.IsNullOrWhiteSpace(t))
                .ToList();

            recognizedText = lines.Count > 0
                ? string.Join(Environment.NewLine, lines)
                : string.Join(" ", writingRegions.Select(w => w.RecognizedText).Where(t => !string.IsNullOrWhiteSpace(t)));
        }
        else
        {
            var rootText = analyzer.AnalysisRoot
                .FindNodes(InkAnalysisNodeKind.WritingRegion)
                .OfType<InkAnalysisWritingRegion>()
                .OrderBy(r => r.BoundingRect.Top)
                .Select(r => r.RecognizedText?.Trim())
                .Where(t => !string.IsNullOrWhiteSpace(t));
            recognizedText = string.Join(Environment.NewLine, rootText);
        }

        if (string.IsNullOrWhiteSpace(recognizedText))
            return null;

        return new SmartInkResult
        {
            Text = recognizedText.Trim(),
            Bounds = combinedBounds
        };
    }
}
