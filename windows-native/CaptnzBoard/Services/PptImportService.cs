using System.Diagnostics;
using System.IO;
using System.Windows.Media;
using CaptnzBoard.Models;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using A = DocumentFormat.OpenXml.Drawing;

namespace CaptnzBoard.Services;

public sealed class PptImportResult
{
    /// <summary>
    /// If non-null, the PPT/PPTX was converted to a temporary PDF and can be opened lazily via PdfImportService.
    /// </summary>
    public string? ConvertedPdfPath { get; init; }

    /// <summary>
    /// Native OpenXML extracted pages when PowerPoint / LibreOffice is unavailable.
    /// </summary>
    public List<BoardPage> NativeSlides { get; init; } = [];
}

public static class PptImportService
{
    public static async Task<PptImportResult> ImportAsync(string pptPath)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "CaptnzBoard_PptCache");
        Directory.CreateDirectory(tempDir);
        string baseName = Path.GetFileNameWithoutExtension(pptPath);
        string tempPdf = Path.Combine(tempDir, $"{baseName}_{Guid.NewGuid():N}.pdf");

        // 1. Try installed Microsoft PowerPoint COM automation (fast, zero-UI)
        if (await TryConvertViaPowerPointComAsync(pptPath, tempPdf))
        {
            return new PptImportResult { ConvertedPdfPath = tempPdf };
        }

        // 2. Try installed LibreOffice headless
        if (await TryConvertViaLibreOfficeAsync(pptPath, tempDir, tempPdf))
        {
            return new PptImportResult { ConvertedPdfPath = tempPdf };
        }

        // 3. Native DocumentFormat.OpenXml extraction (works offline with zero external tools)
        string ext = Path.GetExtension(pptPath).ToLowerInvariant();
        if (ext == ".pptx")
        {
            var pages = await Task.Run(() => ExtractPptxNative(pptPath));
            return new PptImportResult { NativeSlides = pages };
        }

        throw new NotSupportedException(
            "Legacy .ppt files require Microsoft PowerPoint or LibreOffice installed to convert, or save as .pptx / .pdf.");
    }

    private static Task<bool> TryConvertViaPowerPointComAsync(string pptPath, string outputPdfPath)
    {
        return Task.Run(() =>
        {
            Type? pptType = Type.GetTypeFromProgID("PowerPoint.Application");
            if (pptType == null) return false;

            dynamic? app = null;
            dynamic? pres = null;
            try
            {
                app = Activator.CreateInstance(pptType);
                if (app == null) return false;
                // Open ReadOnly=true, Untitled=false, WithWindow=false
                pres = app.Presentations.Open(pptPath, -1, 0, 0);
                // 32 = ppSaveAsPDF
                pres.SaveAs(outputPdfPath, 32);
                return File.Exists(outputPdfPath) && new FileInfo(outputPdfPath).Length > 0;
            }
            catch
            {
                return false;
            }
            finally
            {
                try { pres?.Close(); } catch { }
                try { app?.Quit(); } catch { }
            }
        });
    }

    private static async Task<bool> TryConvertViaLibreOfficeAsync(string pptPath, string outDir, string targetPdfPath)
    {
        string? soffice = FindLibreOfficePath();
        if (soffice == null) return false;

        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = soffice,
                Arguments = $"--headless --convert-to pdf --outdir \"{outDir}\" \"{pptPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) return false;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
            await proc.WaitForExitAsync(cts.Token);

            string produced = Path.Combine(outDir, Path.GetFileNameWithoutExtension(pptPath) + ".pdf");
            if (File.Exists(produced))
            {
                if (!string.Equals(produced, targetPdfPath, StringComparison.OrdinalIgnoreCase))
                    File.Move(produced, targetPdfPath, overwrite: true);
                return new FileInfo(targetPdfPath).Length > 0;
            }
        }
        catch
        {
            // Fall through to native OpenXml extraction
        }
        return false;
    }

    private static string? FindLibreOfficePath()
    {
        string[] candidates =
        [
            @"C:\Program Files\LibreOffice\program\soffice.exe",
            @"C:\Program Files (x86)\LibreOffice\program\soffice.exe"
        ];
        return candidates.FirstOrDefault(File.Exists);
    }

    private static List<BoardPage> ExtractPptxNative(string pptxPath)
    {
        var pages = new List<BoardPage>();
        using var doc = PresentationDocument.Open(pptxPath, false);
        var presPart = doc.PresentationPart;
        if (presPart?.Presentation?.SlideIdList == null)
            return pages;

        foreach (var slideId in presPart.Presentation.SlideIdList.Elements<SlideId>())
        {
            if (slideId.RelationshipId?.Value is not string relId) continue;
            if (presPart.GetPartById(relId) is not SlidePart slidePart) continue;

            var page = new BoardPage { Background = BoardBackground.PureWhite };

            // Extract text blocks from shapes
            double yCursor = 120;
            bool isFirstText = true;
            var spTree = slidePart.Slide?.CommonSlideData?.ShapeTree;
            if (spTree != null)
            {
                foreach (var shape in spTree.Elements<Shape>())
                {
                    var paragraphs = shape.TextBody?.Elements<A.Paragraph>()
                        .Select(p => string.Concat(p.Descendants<A.Text>().Select(t => t.Text)).Trim())
                        .Where(t => !string.IsNullOrEmpty(t))
                        .ToList();

                    if (paragraphs is not { Count: > 0 }) continue;

                    string block = string.Join(Environment.NewLine, paragraphs);
                    double fontSize = isFirstText ? 40 : 24;
                    double estHeight = Math.Max(70, paragraphs.Count * (fontSize * 1.45) + 24);

                    page.Texts.Add(new BoardTextData
                    {
                        Text = block,
                        X = 140,
                        Y = yCursor,
                        Width = 1600,
                        Height = estHeight,
                        FontSize = fontSize,
                        IsBold = isFirstText,
                        Color = Color.FromRgb(17, 24, 39)
                    });

                    yCursor += estHeight + 24;
                    isFirstText = false;
                }
            }

            // Extract embedded images
            double imgX = 140;
            foreach (var imgPart in slidePart.ImageParts)
            {
                using var stream = imgPart.GetStream();
                using var ms = new MemoryStream();
                stream.CopyTo(ms);
                byte[] bytes = ms.ToArray();
                if (bytes.Length == 0) continue;

                page.Images.Add(new BoardImageData
                {
                    PngBytes = bytes,
                    X = imgX,
                    Y = Math.Min(yCursor, 560),
                    Width = 640,
                    Height = 420
                });
                imgX += 680;
            }

            pages.Add(page);
        }

        return pages;
    }
}
