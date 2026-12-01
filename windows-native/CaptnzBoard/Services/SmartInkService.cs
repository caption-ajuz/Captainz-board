using System.Windows;
using System.Windows.Ink;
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
/// 100% offline handwriting recognition powered by Windows built-in InkAnalyzer &amp; InkRecognizerContainer.
/// Supports English, Malayalam, and Arabic offline language packs.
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

    public async Task<SmartInkResult?> RecognizeStrokesAsync(IReadOnlyList<WpfStroke> strokes, string? languageCode = null)
    {
        if (strokes.Count == 0) return null;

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

        string targetLang = languageCode ?? SelectedLanguageCode;
        string recognizedText = string.Empty;

        // If a non-English language is selected, try matching InkRecognizer first
        if (!targetLang.StartsWith("en", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var container = new InkRecognizerContainer();
                string keyword = targetLang.StartsWith("ar", StringComparison.OrdinalIgnoreCase) ? "Arabic" : "Malayalam";
                var rec = container.GetRecognizers().FirstOrDefault(r =>
                    r.Name.Contains(keyword, StringComparison.OrdinalIgnoreCase));
                if (rec != null)
                {
                    container.SetDefaultRecognizer(rec);
                    var strokeContainer = new InkStrokeContainer();
                    strokeContainer.AddStrokes(winRtStrokes);
                    var results = await container.RecognizeAsync(strokeContainer, InkRecognitionTarget.All);
                    var words = results
                        .Select(r => r.GetTextCandidates().FirstOrDefault())
                        .Where(t => !string.IsNullOrWhiteSpace(t));
                    recognizedText = string.Join(" ", words);
                }
            }
            catch { }
        }

        if (string.IsNullOrWhiteSpace(recognizedText))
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
}
