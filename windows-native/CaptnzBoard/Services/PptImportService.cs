using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CaptnzBoard.Models;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Presentation;
using Microsoft.Win32;
using A = DocumentFormat.OpenXml.Drawing;
using P = DocumentFormat.OpenXml.Presentation;
using Transform = System.Windows.Media.Transform;

namespace CaptnzBoard.Services;

public sealed class PptImportResult
{
    /// <summary>
    /// If non-null, the PPT/PPTX was converted to a temporary PDF and can be opened lazily via PdfImportService.
    /// </summary>
    public string? ConvertedPdfPath { get; init; }

    /// <summary>
    /// Engine label ("PowerPoint", "LibreOffice", or "Built-in OpenXml") for user feedback.
    /// </summary>
    public string EngineUsed { get; init; } = string.Empty;

    /// <summary>
    /// Native OpenXML extracted pages when PowerPoint / LibreOffice is unavailable.
    /// </summary>
    public List<BoardPage> NativeSlides { get; init; } = [];
}

public static class PptImportService
{
    private const double TargetWidth = 2560.0;
    private const double TargetHeight = 1440.0; // Crisp 16:9 slide visual

    public static async Task<PptImportResult> ImportAsync(string pptPath, IProgress<string>? progress = null)
    {
        if (string.IsNullOrWhiteSpace(pptPath) || !File.Exists(pptPath))
            throw new FileNotFoundException("Presentation file not found.", pptPath);

        string fullPath = Path.GetFullPath(pptPath);
        string tempRoot = Path.Combine(Path.GetTempPath(), "CaptnzBoard_PptCache");
        Directory.CreateDirectory(tempRoot);
        string baseName = Path.GetFileNameWithoutExtension(fullPath);
        string tempPdf = Path.Combine(tempRoot, $"{baseName}_{Guid.NewGuid():N}.pdf");

        // Tier 1A: Microsoft PowerPoint COM automation (100% layout fidelity)
        if (Type.GetTypeFromProgID("PowerPoint.Application") != null)
        {
            progress?.Report("Converting presentation via Microsoft PowerPoint...");
            if (await TryConvertViaPowerPointComAsync(fullPath, tempPdf))
            {
                return new PptImportResult
                {
                    ConvertedPdfPath = tempPdf,
                    EngineUsed = "Microsoft PowerPoint"
                };
            }
        }

        // Tier 1B: LibreOffice headless conversion (100% layout fidelity)
        string? soffice = FindLibreOfficePath();
        if (soffice != null)
        {
            progress?.Report("Converting presentation via LibreOffice...");
            if (await TryConvertViaLibreOfficeAsync(soffice, fullPath, tempPdf))
            {
                return new PptImportResult
                {
                    ConvertedPdfPath = tempPdf,
                    EngineUsed = "LibreOffice"
                };
            }
        }

        // Tier 2: Pure-.NET DocumentFormat.OpenXml 16:9 slide renderer
        string ext = Path.GetExtension(fullPath).ToLowerInvariant();
        if (ext == ".pptx")
        {
            progress?.Report("Rendering slides with built-in PPTX engine...");
            var pages = await RenderPptxNativeOnStaAsync(fullPath, progress);
            if (pages.Count == 0)
                throw new InvalidDataException("No slides were found inside the .pptx presentation.");

            return new PptImportResult
            {
                NativeSlides = pages,
                EngineUsed = "Built-in OpenXML"
            };
        }

        throw new NotSupportedException(
            "Legacy binary .ppt files require Microsoft PowerPoint or LibreOffice installed to convert. " +
            "Please install LibreOffice or re-save the deck as .pptx / .pdf.");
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

                try
                {
                    // ReadOnly=-1 (msoTrue), Untitled=0 (msoFalse), WithWindow=0 (msoFalse)
                    pres = app.Presentations.Open(pptPath, -1, 0, 0);
                }
                catch
                {
                    // Some Office installs disallow WithWindow=0 unless Visible is true
                    app.Visible = -1;
                    try { app.WindowState = 2; } catch { } // ppWindowMinimized
                    pres = app.Presentations.Open(pptPath, -1, 0, -1);
                }

                try
                {
                    // 2 = ppFixedFormatTypePDF
                    pres.ExportAsFixedFormat(outputPdfPath, 2);
                }
                catch
                {
                    // 32 = ppSaveAsPDF
                    pres.SaveAs(outputPdfPath, 32);
                }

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
                try { if (pres != null && Marshal.IsComObject(pres)) Marshal.FinalReleaseComObject(pres); } catch { }
                try { if (app != null && Marshal.IsComObject(app)) Marshal.FinalReleaseComObject(app); } catch { }
            }
        });
    }

    private static async Task<bool> TryConvertViaLibreOfficeAsync(string sofficePath, string pptPath, string targetPdfPath)
    {
        string jobDir = Path.Combine(Path.GetTempPath(), "CaptnzBoard_LoJob_" + Guid.NewGuid().ToString("N"));
        string profileDir = Path.Combine(jobDir, "profile");
        Directory.CreateDirectory(jobDir);
        Directory.CreateDirectory(profileDir);

        try
        {
            string profileUri = new Uri(profileDir).AbsoluteUri;
            var psi = new ProcessStartInfo
            {
                FileName = sofficePath,
                Arguments = $"\"-env:UserInstallation={profileUri}\" --headless --norestore --nolockcheck --convert-to pdf --outdir \"{jobDir}\" \"{pptPath}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi);
            if (proc == null) return false;

            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(60));
            await proc.WaitForExitAsync(cts.Token);

            string produced = Path.Combine(jobDir, Path.GetFileNameWithoutExtension(pptPath) + ".pdf");
            if (!File.Exists(produced))
            {
                produced = Directory.GetFiles(jobDir, "*.pdf").FirstOrDefault() ?? string.Empty;
            }

            if (!string.IsNullOrEmpty(produced) && File.Exists(produced) && new FileInfo(produced).Length > 0)
            {
                File.Move(produced, targetPdfPath, overwrite: true);
                return File.Exists(targetPdfPath) && new FileInfo(targetPdfPath).Length > 0;
            }
        }
        catch
        {
            // Fall through to native OpenXml extraction
        }
        finally
        {
            try { Directory.Delete(jobDir, recursive: true); } catch { }
        }
        return false;
    }

    private static string? FindLibreOfficePath()
    {
        var candidates = new List<string>
        {
            @"C:\Program Files\LibreOffice\program\soffice.exe",
            @"C:\Program Files (x86)\LibreOffice\program\soffice.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Programs\LibreOffice\program\soffice.exe")
        };

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\App Paths\soffice.exe");
            if (key?.GetValue(null) is string regPath && !string.IsNullOrWhiteSpace(regPath))
                candidates.Add(regPath.Trim('"'));
        }
        catch { }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\LibreOffice\UNO\InstallPath");
            if (key?.GetValue(null) is string unoDir && !string.IsNullOrWhiteSpace(unoDir))
                candidates.Add(Path.Combine(unoDir.Trim('"'), "soffice.exe"));
        }
        catch { }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                candidates.Add(Path.Combine(dir.Trim(), "soffice.exe"));
            }
        }

        return candidates.FirstOrDefault(File.Exists);
    }

    #region Pure-.NET OpenXML 16:9 Slide Visual Renderer

    private static Task<List<BoardPage>> RenderPptxNativeOnStaAsync(string pptxPath, IProgress<string>? progress)
    {
        var tcs = new TaskCompletionSource<List<BoardPage>>();
        var thread = new Thread(() =>
        {
            try
            {
                var pages = RenderPptxNative(pptxPath, progress);
                tcs.SetResult(pages);
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.IsBackground = true;
        thread.Start();
        return tcs.Task;
    }

    private sealed class SlideRenderContext
    {
        public Dictionary<string, Color> ThemeColors { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, string> ColorMap { get; } = new(StringComparer.OrdinalIgnoreCase);
        public double ScaleX { get; init; }
        public double ScaleY { get; init; }
        public double OffsetX { get; init; }
        public double OffsetY { get; init; }
        public double SlideWidthPx { get; init; }
        public double SlideHeightPx { get; init; }
    }

    private static List<BoardPage> RenderPptxNative(string pptxPath, IProgress<string>? progress)
    {
        var pages = new List<BoardPage>();
        using var doc = PresentationDocument.Open(pptxPath, false);
        var presPart = doc.PresentationPart;
        var slideIds = presPart?.Presentation?.SlideIdList?.Elements<SlideId>().ToList();
        if (presPart == null || slideIds == null || slideIds.Count == 0)
            return pages;

        // 1 EMU = 1/914400 inch = 96/914400 px
        const double emuToPx = 96.0 / 914400.0;
        var slideSize = presPart.Presentation?.SlideSize;
        double srcW = (slideSize?.Cx?.Value ?? 12192000) * emuToPx;
        double srcH = (slideSize?.Cy?.Value ?? 6858000) * emuToPx;
        if (srcW <= 1) srcW = 1280;
        if (srcH <= 1) srcH = 720;

        double uniformScale = Math.Min(TargetWidth / srcW, TargetHeight / srcH);
        double drawnW = srcW * uniformScale;
        double drawnH = srcH * uniformScale;
        double offsetX = (TargetWidth - drawnW) / 2.0;
        double offsetY = (TargetHeight - drawnH) / 2.0;

        int total = slideIds.Count;
        for (int idx = 0; idx < total; idx++)
        {
            if (slideIds[idx].RelationshipId?.Value is not string relId) continue;
            if (presPart.GetPartById(relId) is not SlidePart slidePart) continue;

            progress?.Report($"Rendering slide {idx + 1} of {total}...");

            var ctx = BuildSlideContext(presPart, slidePart, uniformScale, drawnW, drawnH, offsetX, offsetY);
            byte[] pngBytes = RenderSingleSlideToPng(slidePart, ctx, srcW, srcH);

            pages.Add(new BoardPage
            {
                Background = BoardBackground.PureWhite,
                BackgroundImageBytes = pngBytes
            });
        }

        return pages;
    }

    private static SlideRenderContext BuildSlideContext(
        PresentationPart presPart,
        SlidePart slidePart,
        double scale,
        double drawnW,
        double drawnH,
        double offsetX,
        double offsetY)
    {
        var ctx = new SlideRenderContext
        {
            ScaleX = scale,
            ScaleY = scale,
            OffsetX = offsetX,
            OffsetY = offsetY,
            SlideWidthPx = drawnW,
            SlideHeightPx = drawnH
        };

        // Default Office theme palette fallback
        ctx.ThemeColors["dk1"] = Colors.Black;
        ctx.ThemeColors["lt1"] = Colors.White;
        ctx.ThemeColors["dk2"] = Color.FromRgb(31, 41, 55);
        ctx.ThemeColors["lt2"] = Color.FromRgb(243, 244, 246);
        ctx.ThemeColors["accent1"] = Color.FromRgb(68, 114, 196);
        ctx.ThemeColors["accent2"] = Color.FromRgb(237, 125, 49);
        ctx.ThemeColors["accent3"] = Color.FromRgb(165, 165, 165);
        ctx.ThemeColors["accent4"] = Color.FromRgb(255, 192, 0);
        ctx.ThemeColors["accent5"] = Color.FromRgb(91, 155, 213);
        ctx.ThemeColors["accent6"] = Color.FromRgb(112, 173, 71);
        ctx.ThemeColors["hlink"] = Color.FromRgb(5, 99, 193);
        ctx.ThemeColors["folHlink"] = Color.FromRgb(149, 79, 114);

        var masterPart = slidePart.SlideLayoutPart?.SlideMasterPart ?? presPart.SlideMasterParts.FirstOrDefault();
        var themePart = masterPart?.ThemePart ?? presPart.ThemePart;
        var colorScheme = themePart?.Theme?.ThemeElements?.ColorScheme;
        if (colorScheme != null)
        {
            TryStoreSchemeColor(ctx.ThemeColors, "dk1", colorScheme.Dark1Color);
            TryStoreSchemeColor(ctx.ThemeColors, "lt1", colorScheme.Light1Color);
            TryStoreSchemeColor(ctx.ThemeColors, "dk2", colorScheme.Dark2Color);
            TryStoreSchemeColor(ctx.ThemeColors, "lt2", colorScheme.Light2Color);
            TryStoreSchemeColor(ctx.ThemeColors, "accent1", colorScheme.Accent1Color);
            TryStoreSchemeColor(ctx.ThemeColors, "accent2", colorScheme.Accent2Color);
            TryStoreSchemeColor(ctx.ThemeColors, "accent3", colorScheme.Accent3Color);
            TryStoreSchemeColor(ctx.ThemeColors, "accent4", colorScheme.Accent4Color);
            TryStoreSchemeColor(ctx.ThemeColors, "accent5", colorScheme.Accent5Color);
            TryStoreSchemeColor(ctx.ThemeColors, "accent6", colorScheme.Accent6Color);
            TryStoreSchemeColor(ctx.ThemeColors, "hlink", colorScheme.Hyperlink);
            TryStoreSchemeColor(ctx.ThemeColors, "folHlink", colorScheme.FollowedHyperlinkColor);
        }

        // Default ColorMap (bg1->lt1, tx1->dk1, bg2->lt2, tx2->dk2)
        ctx.ColorMap["bg1"] = "lt1";
        ctx.ColorMap["tx1"] = "dk1";
        ctx.ColorMap["bg2"] = "lt2";
        ctx.ColorMap["tx2"] = "dk2";

        var masterMap = masterPart?.SlideMaster?.ColorMap;
        if (masterMap != null)
        {
            if (masterMap.Background1?.InnerText is string b1) ctx.ColorMap["bg1"] = b1;
            if (masterMap.Text1?.InnerText is string t1) ctx.ColorMap["tx1"] = t1;
            if (masterMap.Background2?.InnerText is string b2) ctx.ColorMap["bg2"] = b2;
            if (masterMap.Text2?.InnerText is string t2) ctx.ColorMap["tx2"] = t2;
        }

        var overrideMap = slidePart.Slide?.ColorMapOverride?.GetFirstChild<A.OverrideColorMapping>();
        if (overrideMap != null)
        {
            if (overrideMap.Background1?.InnerText is string b1) ctx.ColorMap["bg1"] = b1;
            if (overrideMap.Text1?.InnerText is string t1) ctx.ColorMap["tx1"] = t1;
            if (overrideMap.Background2?.InnerText is string b2) ctx.ColorMap["bg2"] = b2;
            if (overrideMap.Text2?.InnerText is string t2) ctx.ColorMap["tx2"] = t2;
        }

        return ctx;
    }

    private static void TryStoreSchemeColor(Dictionary<string, Color> dict, string key, A.Color2Type? colorNode)
    {
        if (colorNode == null) return;
        var srgb = colorNode.GetFirstChild<A.RgbColorModelHex>();
        if (srgb?.Val?.Value is string hex && TryParseHexColor(hex, out var c))
        {
            dict[key] = c;
            return;
        }
        var sys = colorNode.GetFirstChild<A.SystemColor>();
        if (sys?.LastColor?.Value is string sysHex && TryParseHexColor(sysHex, out var sc))
        {
            dict[key] = sc;
        }
    }

    private static byte[] RenderSingleSlideToPng(SlidePart slidePart, SlideRenderContext ctx, double srcW, double srcH)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            // Outer 16:9 canvas letterbox/base
            dc.DrawRectangle(Brushes.White, null, new Rect(0, 0, TargetWidth, TargetHeight));

            var slideRect = new Rect(ctx.OffsetX, ctx.OffsetY, ctx.SlideWidthPx, ctx.SlideHeightPx);
            dc.PushClip(new RectangleGeometry(slideRect));

            // 1. Slide Background (Slide -> Layout -> Master)
            DrawSlideBackground(dc, slidePart, ctx, slideRect);

            // 2. Master & Layout non-placeholder background shapes (if ShowMasterShapes != false)
            bool showMaster = slidePart.Slide?.ShowMasterShapes?.Value ?? true;
            var layoutPart = slidePart.SlideLayoutPart;
            var masterPart = layoutPart?.SlideMasterPart;

            if (showMaster)
            {
                if (masterPart?.SlideMaster?.CommonSlideData?.ShapeTree is ShapeTree masterTree)
                    RenderShapeTree(dc, masterTree, masterPart, ctx, skipPlaceholders: true);

                bool layoutShowMaster = layoutPart?.SlideLayout?.ShowMasterShapes?.Value ?? true;
                if (layoutShowMaster && layoutPart?.SlideLayout?.CommonSlideData?.ShapeTree is ShapeTree layoutTree)
                    RenderShapeTree(dc, layoutTree, layoutPart, ctx, skipPlaceholders: true);
            }

            // 3. Slide shapes, pictures, connectors, tables, and groups
            if (slidePart.Slide?.CommonSlideData?.ShapeTree is ShapeTree slideTree)
            {
                RenderShapeTree(dc, slideTree, slidePart, ctx, skipPlaceholders: false);
            }

            dc.Pop();
        }

        var rtb = new RenderTargetBitmap((int)TargetWidth, (int)TargetHeight, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);

        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(rtb));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        return ms.ToArray();
    }

    private static void DrawSlideBackground(DrawingContext dc, SlidePart slidePart, SlideRenderContext ctx, Rect slideRect)
    {
        var layoutPart = slidePart.SlideLayoutPart;
        var masterPart = layoutPart?.SlideMasterPart;

        (Background? bg, OpenXmlPart owner)[] candidates =
        [
            (slidePart.Slide?.CommonSlideData?.Background, slidePart),
            (layoutPart?.SlideLayout?.CommonSlideData?.Background, (OpenXmlPart?)layoutPart ?? slidePart),
            (masterPart?.SlideMaster?.CommonSlideData?.Background, (OpenXmlPart?)masterPart ?? slidePart)
        ];

        foreach (var (bg, owner) in candidates)
        {
            if (bg == null) continue;
            if (bg.BackgroundProperties != null)
            {
                var brush = ResolveFillBrush(bg.BackgroundProperties, owner, ctx, slideRect);
                if (brush != null)
                {
                    dc.DrawRectangle(brush, null, slideRect);
                    return;
                }
            }
            if (bg.BackgroundStyleReference != null)
            {
                var c = ResolveColorElement(bg.BackgroundStyleReference, ctx) ?? Colors.White;
                dc.DrawRectangle(new SolidColorBrush(c), null, slideRect);
                return;
            }
        }

        // Default to theme bg1 or white
        Color fallback = ResolveSchemeColorName("bg1", ctx) ?? Colors.White;
        dc.DrawRectangle(new SolidColorBrush(fallback), null, slideRect);
    }

    private static void RenderShapeTree(
        DrawingContext dc,
        OpenXmlCompositeElement container,
        OpenXmlPart ownerPart,
        SlideRenderContext ctx,
        bool skipPlaceholders,
        Transform? parentTransform = null)
    {
        const double emuToPx = 96.0 / 914400.0;

        foreach (var child in container.ChildElements)
        {
            if (child is P.Shape sp)
            {
                if (skipPlaceholders && sp.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape != null)
                    continue;
                RenderShape(dc, sp, ownerPart, ctx, emuToPx, parentTransform);
            }
            else if (child is P.Picture pic)
            {
                if (skipPlaceholders && pic.NonVisualPictureProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape != null)
                    continue;
                RenderPicture(dc, pic, ownerPart, ctx, emuToPx, parentTransform);
            }
            else if (child is P.ConnectionShape cxn)
            {
                RenderConnectionShape(dc, cxn, ctx, emuToPx, parentTransform);
            }
            else if (child is P.GraphicFrame gf)
            {
                RenderGraphicFrame(dc, gf, ctx, emuToPx, parentTransform);
            }
            else if (child is P.GroupShape grp)
            {
                var xfrm = grp.GroupShapeProperties?.TransformGroup;
                var grpXf = ComposeGroupTransform(xfrm, emuToPx, parentTransform);
                RenderShapeTree(dc, grp, ownerPart, ctx, skipPlaceholders, grpXf);
            }
        }
    }

    private static Transform? ComposeGroupTransform(A.TransformGroup? xfrm, double emuToPx, Transform? parent)
    {
        if (xfrm?.Offset == null || xfrm.Extents == null || xfrm.ChildOffset == null || xfrm.ChildExtents == null)
            return parent;

        double ox = (xfrm.Offset.X?.Value ?? 0) * emuToPx;
        double oy = (xfrm.Offset.Y?.Value ?? 0) * emuToPx;
        double ow = Math.Max(1, (xfrm.Extents.Cx?.Value ?? 1) * emuToPx);
        double oh = Math.Max(1, (xfrm.Extents.Cy?.Value ?? 1) * emuToPx);

        double cx = (xfrm.ChildOffset.X?.Value ?? 0) * emuToPx;
        double cy = (xfrm.ChildOffset.Y?.Value ?? 0) * emuToPx;
        double cw = Math.Max(1, (xfrm.ChildExtents.Cx?.Value ?? 1) * emuToPx);
        double ch = Math.Max(1, (xfrm.ChildExtents.Cy?.Value ?? 1) * emuToPx);

        var m = Matrix.Identity;
        m.Translate(-cx, -cy);
        m.Scale(ow / cw, oh / ch);
        m.Translate(ox, oy);
        if (parent != null)
            m = Matrix.Multiply(m, parent.Value);
        return new MatrixTransform(m);
    }

    private static Rect MapRect(A.Transform2D? xfrm, double emuToPx, SlideRenderContext ctx, Transform? groupTransform, out double rotDeg, out bool flipH, out bool flipV)
    {
        rotDeg = (xfrm?.Rotation?.Value ?? 0) / 60000.0;
        flipH = xfrm?.HorizontalFlip?.Value ?? false;
        flipV = xfrm?.VerticalFlip?.Value ?? false;

        double x = (xfrm?.Offset?.X?.Value ?? 0) * emuToPx;
        double y = (xfrm?.Offset?.Y?.Value ?? 0) * emuToPx;
        double w = (xfrm?.Extents?.Cx?.Value ?? 0) * emuToPx;
        double h = (xfrm?.Extents?.Cy?.Value ?? 0) * emuToPx;

        if (groupTransform != null)
        {
            var r = groupTransform.TransformBounds(new Rect(x, y, Math.Max(0, w), Math.Max(0, h)));
            x = r.X; y = r.Y; w = r.Width; h = r.Height;
        }

        return new Rect(
            ctx.OffsetX + x * ctx.ScaleX,
            ctx.OffsetY + y * ctx.ScaleY,
            Math.Max(0, w * ctx.ScaleX),
            Math.Max(0, h * ctx.ScaleY));
    }

    private static void RenderPicture(DrawingContext dc, P.Picture pic, OpenXmlPart ownerPart, SlideRenderContext ctx, double emuToPx, Transform? groupTransform)
    {
        string? embedId = pic.BlipFill?.Blip?.Embed?.Value;
        if (string.IsNullOrEmpty(embedId)) return;

        BitmapImage? bmp = LoadPartImage(ownerPart, embedId);
        if (bmp == null) return;

        var xfrm = pic.ShapeProperties?.Transform2D;
        var rect = MapRect(xfrm, emuToPx, ctx, groupTransform, out double rotDeg, out bool flipH, out bool flipV);
        if (rect.Width < 1 || rect.Height < 1) return;

        int pushes = PushElementTransform(dc, rect, rotDeg, flipH, flipV);
        dc.DrawImage(bmp, rect);

        var pen = ResolveOutlinePen(pic.ShapeProperties?.GetFirstChild<A.Outline>(), ctx);
        if (pen != null)
            dc.DrawRectangle(null, pen, rect);

        PopTransforms(dc, pushes);
    }

    private static void RenderShape(DrawingContext dc, P.Shape sp, OpenXmlPart ownerPart, SlideRenderContext ctx, double emuToPx, Transform? groupTransform)
    {
        var spPr = sp.ShapeProperties;
        var xfrm = spPr?.Transform2D;
        if (xfrm == null && sp.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape != null)
        {
            xfrm = ResolvePlaceholderTransform(sp, ownerPart);
        }
        if (xfrm == null) return;

        var rect = MapRect(xfrm, emuToPx, ctx, groupTransform, out double rotDeg, out bool flipH, out bool flipV);
        if (rect.Width < 0.5 && rect.Height < 0.5) return;

        int pushes = PushElementTransform(dc, rect, rotDeg, flipH, flipV);

        Brush? fill = spPr != null ? ResolveFillBrush(spPr, ownerPart, ctx, rect) : null;
        if (fill == null && spPr?.GetFirstChild<A.NoFill>() == null && sp.ShapeStyle?.FillReference is A.FillReference fRef)
        {
            if ((fRef.Index?.Value ?? 0) > 0)
            {
                var fc = ResolveColorElement(fRef, ctx);
                if (fc.HasValue) fill = new SolidColorBrush(fc.Value);
            }
        }

        Pen? pen = ResolveOutlinePen(spPr?.GetFirstChild<A.Outline>(), ctx);
        if (pen == null && spPr?.GetFirstChild<A.Outline>()?.GetFirstChild<A.NoFill>() == null && sp.ShapeStyle?.LineReference is A.LineReference lRef)
        {
            if ((lRef.Index?.Value ?? 0) > 0)
            {
                var lc = ResolveColorElement(lRef, ctx);
                if (lc.HasValue) pen = new Pen(new SolidColorBrush(lc.Value), Math.Max(1.0, 1.2 * ctx.ScaleX));
            }
        }

        string preset = spPr?.GetFirstChild<A.PresetGeometry>()?.Preset?.Value.ToString() ?? "rect";
        if (fill != null || pen != null)
        {
            var geom = BuildPresetGeometry(preset, rect);
            if (geom != null)
                dc.DrawGeometry(fill, pen, geom);
        }

        if (sp.TextBody != null)
        {
            DrawTextBody(dc, sp, sp.TextBody, rect, ctx, fill);
        }

        PopTransforms(dc, pushes);
    }

    private static void RenderConnectionShape(DrawingContext dc, P.ConnectionShape cxn, SlideRenderContext ctx, double emuToPx, Transform? groupTransform)
    {
        var spPr = cxn.ShapeProperties;
        var rect = MapRect(spPr?.Transform2D, emuToPx, ctx, groupTransform, out double rotDeg, out bool flipH, out bool flipV);
        var pen = ResolveOutlinePen(spPr?.GetFirstChild<A.Outline>(), ctx);
        if (pen == null && cxn.ShapeStyle?.LineReference is A.LineReference lRef)
        {
            var lc = ResolveColorElement(lRef, ctx) ?? Colors.Black;
            pen = new Pen(new SolidColorBrush(lc), Math.Max(1.5, 1.5 * ctx.ScaleX));
        }
        if (pen == null) return;

        int pushes = PushElementTransform(dc, rect, rotDeg, flipH, flipV);
        var start = new Point(rect.Left, rect.Top);
        var end = new Point(rect.Right, rect.Bottom);
        dc.DrawLine(pen, start, end);

        var outline = spPr?.GetFirstChild<A.Outline>();
        if (outline?.GetFirstChild<A.TailEnd>()?.Type?.Value is A.LineEndValues tail && tail != A.LineEndValues.None)
            DrawArrowHead(dc, pen, start, end);
        if (outline?.GetFirstChild<A.HeadEnd>()?.Type?.Value is A.LineEndValues head && head != A.LineEndValues.None)
            DrawArrowHead(dc, pen, end, start);

        PopTransforms(dc, pushes);
    }

    private static void RenderGraphicFrame(DrawingContext dc, P.GraphicFrame gf, SlideRenderContext ctx, double emuToPx, Transform? groupTransform)
    {
        var table = gf.Graphic?.GraphicData?.GetFirstChild<A.Table>();
        if (table == null) return;

        var xfrm = gf.Transform;
        if (xfrm == null) return;
        double gx = (xfrm.Offset?.X?.Value ?? 0) * emuToPx;
        double gy = (xfrm.Offset?.Y?.Value ?? 0) * emuToPx;
        if (groupTransform != null)
        {
            var p = groupTransform.Transform(new Point(gx, gy));
            gx = p.X; gy = p.Y;
        }

        var colWidths = table.TableGrid?.Elements<A.GridColumn>()
            .Select(c => (c.Width?.Value ?? 914400) * emuToPx * ctx.ScaleX)
            .ToList() ?? [];

        double curY = ctx.OffsetY + gy * ctx.ScaleY;
        var borderPen = new Pen(new SolidColorBrush(Color.FromRgb(180, 190, 205)), Math.Max(1.0, ctx.ScaleX));
        borderPen.Freeze();

        int rowIndex = 0;
        foreach (var row in table.Elements<A.TableRow>())
        {
            double rowH = Math.Max(28 * ctx.ScaleY, (row.Height?.Value ?? 370840) * emuToPx * ctx.ScaleY);
            double curX = ctx.OffsetX + gx * ctx.ScaleX;
            int colIdx = 0;
            foreach (var cell in row.Elements<A.TableCell>())
            {
                double cellW = colIdx < colWidths.Count ? colWidths[colIdx] : 160 * ctx.ScaleX;
                var cellRect = new Rect(curX, curY, cellW, rowH);

                Brush? cellFill = cell.TableCellProperties != null
                    ? ResolveFillBrush(cell.TableCellProperties, null, ctx, cellRect)
                    : null;
                if (cellFill == null)
                {
                    cellFill = new SolidColorBrush(rowIndex == 0 ? Color.FromRgb(226, 232, 240) : (rowIndex % 2 == 0 ? Colors.White : Color.FromRgb(248, 250, 252)));
                }
                dc.DrawRectangle(cellFill, borderPen, cellRect);

                if (cell.TextBody != null)
                {
                    DrawTextBody(dc, null, cell.TextBody, cellRect, ctx, cellFill, defaultFontPt: rowIndex == 0 ? 15 : 13);
                }
                curX += cellW;
                colIdx++;
            }
            curY += rowH;
            rowIndex++;
        }
    }

    private static void DrawTextBody(
        DrawingContext dc,
        P.Shape? ownerShape,
        OpenXmlCompositeElement textBody,
        Rect boxRect,
        SlideRenderContext ctx,
        Brush? shapeFill,
        double defaultFontPt = 18)
    {
        var bodyPr = textBody.GetFirstChild<A.BodyProperties>();
        const double emuToPx = 96.0 / 914400.0;
        double padL = (bodyPr?.LeftInset?.Value ?? 91440) * emuToPx * ctx.ScaleX;
        double padR = (bodyPr?.RightInset?.Value ?? 91440) * emuToPx * ctx.ScaleX;
        double padT = (bodyPr?.TopInset?.Value ?? 45720) * emuToPx * ctx.ScaleY;
        double padB = (bodyPr?.BottomInset?.Value ?? 45720) * emuToPx * ctx.ScaleY;

        double maxTextW = Math.Max(20, boxRect.Width - padL - padR);
        double maxTextH = Math.Max(20, boxRect.Height - padT - padB);

        var phType = ownerShape?.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape?.Type?.Value;
        bool isTitle = phType == PlaceholderValues.Title || phType == PlaceholderValues.CenteredTitle;
        bool isSubTitle = phType == PlaceholderValues.SubTitle;
        if (isTitle) defaultFontPt = 36;
        else if (isSubTitle) defaultFontPt = 22;

        Color fallbackTextColor = Colors.Black;
        if (shapeFill is SolidColorBrush scb)
        {
            double lum = (0.299 * scb.Color.R + 0.587 * scb.Color.G + 0.114 * scb.Color.B) / 255.0;
            fallbackTextColor = lum < 0.45 ? Colors.White : Color.FromRgb(17, 24, 39);
        }
        else
        {
            fallbackTextColor = ResolveSchemeColorName("tx1", ctx) ?? Color.FromRgb(17, 24, 39);
        }

        var paragraphs = textBody.Elements<A.Paragraph>().ToList();
        var formattedLines = new List<(FormattedText Ft, TextAlignment Align, double SpaceAfter)>();
        double totalTextH = 0;

        int autoNum = 1;
        foreach (var para in paragraphs)
        {
            var pPr = para.ParagraphProperties;
            string bulletPrefix = string.Empty;
            if (pPr?.GetFirstChild<A.NoBullet>() == null)
            {
                if (pPr?.GetFirstChild<A.CharacterBullet>()?.Char?.Value is string bChar)
                    bulletPrefix = bChar + " ";
                else if (pPr?.GetFirstChild<A.AutoNumberedBullet>() != null)
                    bulletPrefix = $"{autoNum++}. ";
            }

            var runs = para.Elements<A.Run>().ToList();
            string rawText = bulletPrefix + string.Concat(para.ChildElements.Select(ch => ch switch
            {
                A.Run r => r.Text?.Text ?? string.Empty,
                A.Break => "\n",
                A.Field f => f.Text?.Text ?? string.Empty,
                _ => string.Empty
            }));

            if (string.IsNullOrWhiteSpace(rawText))
            {
                double blankH = defaultFontPt * (96.0 / 72.0) * ctx.ScaleY * 0.65;
                totalTextH += blankH;
                continue;
            }

            var firstRunPr = runs.FirstOrDefault()?.RunProperties;
            var defRunPr = pPr?.GetFirstChild<A.DefaultRunProperties>();

            double fontPt = (firstRunPr?.FontSize?.Value ?? defRunPr?.FontSize?.Value ?? (int)(defaultFontPt * 100)) / 100.0;
            double fontPx = Math.Max(8, fontPt * (96.0 / 72.0) * ctx.ScaleY);

            bool bold = firstRunPr?.Bold?.Value ?? defRunPr?.Bold?.Value ?? isTitle;
            bool italic = firstRunPr?.Italic?.Value ?? defRunPr?.Italic?.Value ?? false;
            string fontFace = firstRunPr?.GetFirstChild<A.LatinFont>()?.Typeface?.Value
                ?? defRunPr?.GetFirstChild<A.LatinFont>()?.Typeface?.Value
                ?? "Segoe UI";
            if (fontFace.StartsWith("+")) fontFace = "Segoe UI";

            Color textColor = ResolveFillColor(firstRunPr, ctx)
                ?? ResolveFillColor(defRunPr, ctx)
                ?? fallbackTextColor;

            var alignVal = pPr?.Alignment?.Value;
            TextAlignment align;
            if (alignVal == A.TextAlignmentTypeValues.Center)
                align = TextAlignment.Center;
            else if (alignVal == A.TextAlignmentTypeValues.Right)
                align = TextAlignment.Right;
            else if (alignVal == A.TextAlignmentTypeValues.Justified)
                align = TextAlignment.Justify;
            else
                align = isTitle && phType == PlaceholderValues.CenteredTitle ? TextAlignment.Center : TextAlignment.Left;

            var typeface = new Typeface(
                new FontFamily(fontFace),
                italic ? FontStyles.Italic : FontStyles.Normal,
                bold ? FontWeights.Bold : FontWeights.Normal,
                FontStretches.Normal);

            var ft = new FormattedText(
                rawText,
                CultureInfo.CurrentUICulture,
                FlowDirection.LeftToRight,
                typeface,
                fontPx,
                new SolidColorBrush(textColor),
                1.0)
            {
                MaxTextWidth = maxTextW,
                TextAlignment = align,
                Trimming = TextTrimming.WordEllipsis
            };

            double spaceAfter = fontPx * 0.25;
            formattedLines.Add((ft, align, spaceAfter));
            totalTextH += ft.Height + spaceAfter;
        }

        if (formattedLines.Count == 0) return;

        double startY = boxRect.Top + padT;
        var anchor = bodyPr?.Anchor?.Value;
        if (anchor == A.TextAnchoringTypeValues.Center)
            startY = boxRect.Top + padT + Math.Max(0, (maxTextH - totalTextH) / 2.0);
        else if (anchor == A.TextAnchoringTypeValues.Bottom)
            startY = boxRect.Top + padT + Math.Max(0, maxTextH - totalTextH);

        double curY = startY;
        foreach (var (ft, _, spaceAfter) in formattedLines)
        {
            if (curY > boxRect.Bottom) break;
            dc.DrawText(ft, new Point(boxRect.Left + padL, curY));
            curY += ft.Height + spaceAfter;
        }
    }

    private static A.Transform2D? ResolvePlaceholderTransform(P.Shape sp, OpenXmlPart ownerPart)
    {
        var ph = sp.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape;
        if (ph == null) return null;

        IEnumerable<ShapeTree?> trees = ownerPart switch
        {
            SlidePart s => [s.SlideLayoutPart?.SlideLayout?.CommonSlideData?.ShapeTree, s.SlideLayoutPart?.SlideMasterPart?.SlideMaster?.CommonSlideData?.ShapeTree],
            SlideLayoutPart l => [l.SlideMasterPart?.SlideMaster?.CommonSlideData?.ShapeTree],
            _ => []
        };

        foreach (var tree in trees)
        {
            if (tree == null) continue;
            foreach (var candidate in tree.Elements<P.Shape>())
            {
                var cph = candidate.NonVisualShapeProperties?.ApplicationNonVisualDrawingProperties?.PlaceholderShape;
                if (cph == null) continue;
                bool match = (ph.Index != null && cph.Index != null && ph.Index.Value == cph.Index.Value)
                    || (ph.Type != null && cph.Type != null && ph.Type.Value == cph.Type.Value);
                if (match && candidate.ShapeProperties?.Transform2D != null)
                    return candidate.ShapeProperties.Transform2D;
            }
        }
        return null;
    }

    private static BitmapImage? LoadPartImage(OpenXmlPart ownerPart, string relId)
    {
        try
        {
            var part = ownerPart.GetPartById(relId);
            if (part is not ImagePart imgPart) return null;
            using var stream = imgPart.GetStream();
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            ms.Position = 0;

            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private static int PushElementTransform(DrawingContext dc, Rect rect, double rotDeg, bool flipH, bool flipV)
    {
        int count = 0;
        double cx = rect.Left + rect.Width / 2.0;
        double cy = rect.Top + rect.Height / 2.0;

        if (Math.Abs(rotDeg) > 0.05)
        {
            dc.PushTransform(new RotateTransform(rotDeg, cx, cy));
            count++;
        }
        if (flipH || flipV)
        {
            dc.PushTransform(new ScaleTransform(flipH ? -1 : 1, flipV ? -1 : 1, cx, cy));
            count++;
        }
        return count;
    }

    private static void PopTransforms(DrawingContext dc, int count)
    {
        for (int i = 0; i < count; i++) dc.Pop();
    }

    private static Brush? ResolveFillBrush(OpenXmlCompositeElement container, OpenXmlPart? ownerPart, SlideRenderContext ctx, Rect bounds)
    {
        if (container.GetFirstChild<A.NoFill>() != null)
            return null;

        if (container.GetFirstChild<A.SolidFill>() is A.SolidFill solid)
        {
            var c = ResolveColorElement(solid, ctx);
            if (c.HasValue)
            {
                var b = new SolidColorBrush(c.Value);
                b.Freeze();
                return b;
            }
        }

        if (container.GetFirstChild<A.GradientFill>() is A.GradientFill grad && grad.GradientStopList != null)
        {
            var stops = new GradientStopCollection();
            foreach (var gs in grad.GradientStopList.Elements<A.GradientStop>())
            {
                var c = ResolveColorElement(gs, ctx) ?? Colors.White;
                double offset = (gs.Position?.Value ?? 0) / 100000.0;
                stops.Add(new GradientStop(c, Math.Clamp(offset, 0, 1)));
            }
            if (stops.Count > 0)
            {
                double ang = (grad.GetFirstChild<A.LinearGradientFill>()?.Angle?.Value ?? 0) / 60000.0;
                double rad = ang * Math.PI / 180.0;
                var brush = new LinearGradientBrush(
                    stops,
                    new Point(0.5 - Math.Cos(rad) * 0.5, 0.5 - Math.Sin(rad) * 0.5),
                    new Point(0.5 + Math.Cos(rad) * 0.5, 0.5 + Math.Sin(rad) * 0.5));
                brush.Freeze();
                return brush;
            }
        }

        if (ownerPart != null && container.GetFirstChild<A.BlipFill>()?.Blip?.Embed?.Value is string relId)
        {
            var bmp = LoadPartImage(ownerPart, relId);
            if (bmp != null)
            {
                var ib = new ImageBrush(bmp) { Stretch = Stretch.UniformToFill };
                ib.Freeze();
                return ib;
            }
        }

        return null;
    }

    private static Pen? ResolveOutlinePen(A.Outline? outline, SlideRenderContext ctx)
    {
        if (outline == null || outline.GetFirstChild<A.NoFill>() != null) return null;
        var solid = outline.GetFirstChild<A.SolidFill>();
        if (solid == null) return null;
        var color = ResolveColorElement(solid, ctx);
        if (!color.HasValue) return null;

        const double emuToPx = 96.0 / 914400.0;
        double width = Math.Max(1.0, (outline.Width?.Value ?? 12700) * emuToPx * ctx.ScaleX);
        var pen = new Pen(new SolidColorBrush(color.Value), width)
        {
            LineJoin = PenLineJoin.Round,
            StartLineCap = PenLineCap.Round,
            EndLineCap = PenLineCap.Round
        };

        var dashVal = outline.GetFirstChild<A.PresetDash>()?.Val?.Value;
        if (dashVal == A.PresetLineDashValues.Dash || dashVal == A.PresetLineDashValues.SystemDash)
            pen.DashStyle = DashStyles.Dash;
        else if (dashVal == A.PresetLineDashValues.Dot || dashVal == A.PresetLineDashValues.SystemDot)
            pen.DashStyle = DashStyles.Dot;
        else if (dashVal == A.PresetLineDashValues.DashDot)
            pen.DashStyle = DashStyles.DashDot;

        pen.Freeze();
        return pen;
    }

    private static Color? ResolveFillColor(OpenXmlCompositeElement? runPr, SlideRenderContext ctx)
    {
        if (runPr == null) return null;
        var solid = runPr.GetFirstChild<A.SolidFill>();
        return solid != null ? ResolveColorElement(solid, ctx) : null;
    }

    private static Color? ResolveColorElement(OpenXmlCompositeElement parent, SlideRenderContext ctx)
    {
        if (parent.GetFirstChild<A.RgbColorModelHex>() is A.RgbColorModelHex srgb &&
            srgb.Val?.Value is string hex &&
            TryParseHexColor(hex, out var c))
        {
            return ApplyColorTransforms(c, srgb);
        }

        if (parent.GetFirstChild<A.SchemeColor>() is A.SchemeColor scheme &&
            scheme.Val?.InnerText is string key)
        {
            var baseCol = ResolveSchemeColorName(key, ctx);
            if (baseCol.HasValue)
                return ApplyColorTransforms(baseCol.Value, scheme);
        }

        if (parent.GetFirstChild<A.PresetColor>() is A.PresetColor preset &&
            preset.Val?.InnerText is string pName)
        {
            try
            {
                var pc = (Color)ColorConverter.ConvertFromString(pName);
                return ApplyColorTransforms(pc, preset);
            }
            catch { }
        }

        return null;
    }

    private static Color? ResolveSchemeColorName(string key, SlideRenderContext ctx)
    {
        if (ctx.ColorMap.TryGetValue(key, out string? mapped))
            key = mapped;
        return ctx.ThemeColors.TryGetValue(key, out var c) ? c : null;
    }

    private static Color ApplyColorTransforms(Color baseColor, OpenXmlCompositeElement colorNode)
    {
        double r = baseColor.R / 255.0;
        double g = baseColor.G / 255.0;
        double b = baseColor.B / 255.0;
        double a = baseColor.A / 255.0;

        if (colorNode.GetFirstChild<A.Alpha>()?.Val?.Value is int alphaVal)
            a = Math.Clamp(alphaVal / 100000.0, 0, 1);

        if (colorNode.GetFirstChild<A.Tint>()?.Val?.Value is int tintVal)
        {
            double t = tintVal / 100000.0;
            r = r * t + (1 - t);
            g = g * t + (1 - t);
            b = b * t + (1 - t);
        }

        if (colorNode.GetFirstChild<A.Shade>()?.Val?.Value is int shadeVal)
        {
            double s = shadeVal / 100000.0;
            r *= s; g *= s; b *= s;
        }

        if (colorNode.GetFirstChild<A.LuminanceModulation>()?.Val?.Value is int lmVal)
        {
            double m = lmVal / 100000.0;
            r *= m; g *= m; b *= m;
        }

        if (colorNode.GetFirstChild<A.LuminanceOffset>()?.Val?.Value is int loVal)
        {
            double o = loVal / 100000.0;
            r += o; g += o; b += o;
        }

        return Color.FromArgb(
            (byte)Math.Clamp(Math.Round(a * 255), 0, 255),
            (byte)Math.Clamp(Math.Round(r * 255), 0, 255),
            (byte)Math.Clamp(Math.Round(g * 255), 0, 255),
            (byte)Math.Clamp(Math.Round(b * 255), 0, 255));
    }

    private static bool TryParseHexColor(string hex, out Color color)
    {
        hex = hex.Trim().TrimStart('#');
        if (hex.Length == 6 &&
            byte.TryParse(hex[..2], NumberStyles.HexNumber, null, out byte r) &&
            byte.TryParse(hex[2..4], NumberStyles.HexNumber, null, out byte g) &&
            byte.TryParse(hex[4..6], NumberStyles.HexNumber, null, out byte b))
        {
            color = Color.FromRgb(r, g, b);
            return true;
        }
        color = Colors.Black;
        return false;
    }

    private static Geometry? BuildPresetGeometry(string preset, Rect r)
    {
        switch (preset)
        {
            case "ellipse":
                return new EllipseGeometry(r);

            case "roundRect":
            {
                double rad = Math.Min(28, Math.Min(r.Width, r.Height) * 0.14);
                return new RectangleGeometry(r, rad, rad);
            }

            case "line":
            case "straightConnector1":
                return new LineGeometry(new Point(r.Left, r.Top), new Point(r.Right, r.Bottom));

            case "triangle":
                return BuildPolygon([
                    new Point(r.Left + r.Width / 2, r.Top),
                    new Point(r.Right, r.Bottom),
                    new Point(r.Left, r.Bottom)
                ]);

            case "rtTriangle":
                return BuildPolygon([
                    new Point(r.Left, r.Top),
                    new Point(r.Right, r.Bottom),
                    new Point(r.Left, r.Bottom)
                ]);

            case "diamond":
                return BuildPolygon([
                    new Point(r.Left + r.Width / 2, r.Top),
                    new Point(r.Right, r.Top + r.Height / 2),
                    new Point(r.Left + r.Width / 2, r.Bottom),
                    new Point(r.Left, r.Top + r.Height / 2)
                ]);

            case "rightArrow":
                return BuildPolygon([
                    new Point(r.Left, r.Top + r.Height * 0.25),
                    new Point(r.Left + r.Width * 0.6, r.Top + r.Height * 0.25),
                    new Point(r.Left + r.Width * 0.6, r.Top),
                    new Point(r.Right, r.Top + r.Height * 0.5),
                    new Point(r.Left + r.Width * 0.6, r.Bottom),
                    new Point(r.Left + r.Width * 0.6, r.Top + r.Height * 0.75),
                    new Point(r.Left, r.Top + r.Height * 0.75)
                ]);

            case "leftArrow":
                return BuildPolygon([
                    new Point(r.Right, r.Top + r.Height * 0.25),
                    new Point(r.Left + r.Width * 0.4, r.Top + r.Height * 0.25),
                    new Point(r.Left + r.Width * 0.4, r.Top),
                    new Point(r.Left, r.Top + r.Height * 0.5),
                    new Point(r.Left + r.Width * 0.4, r.Bottom),
                    new Point(r.Left + r.Width * 0.4, r.Top + r.Height * 0.75),
                    new Point(r.Right, r.Top + r.Height * 0.75)
                ]);

            default:
                return new RectangleGeometry(r);
        }
    }

    private static PathGeometry BuildPolygon(IReadOnlyList<Point> pts)
    {
        var geom = new PathGeometry();
        if (pts.Count == 0) return geom;
        var fig = new PathFigure { StartPoint = pts[0], IsClosed = true };
        for (int i = 1; i < pts.Count; i++)
            fig.Segments.Add(new LineSegment(pts[i], true));
        geom.Figures.Add(fig);
        geom.Freeze();
        return geom;
    }

    private static void DrawArrowHead(DrawingContext dc, Pen pen, Point from, Point to)
    {
        double angle = Math.Atan2(to.Y - from.Y, to.X - from.X);
        double len = Math.Max(12, pen.Thickness * 4.0);
        const double ha = Math.PI / 6.0;
        dc.DrawLine(pen, to, new Point(to.X - len * Math.Cos(angle - ha), to.Y - len * Math.Sin(angle - ha)));
        dc.DrawLine(pen, to, new Point(to.X - len * Math.Cos(angle + ha), to.Y - len * Math.Sin(angle + ha)));
    }

    #endregion
}
