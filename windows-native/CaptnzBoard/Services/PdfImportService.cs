using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media.Imaging;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;
using WinRtPdfDocument = Windows.Data.Pdf.PdfDocument;

namespace CaptnzBoard.Services;

/// <summary>
/// Holds an open WinRT PdfDocument handle and a bounded page bitmap cache
/// so multi-hundred-page PDFs open in &lt;200ms with zero upfront 4K rendering.
/// </summary>
public sealed class LazyPdfSession
{
    public string Id { get; } = Guid.NewGuid().ToString("N");
    public string FilePath { get; }
    public WinRtPdfDocument Document { get; }
    public uint PageCount => Document.PageCount;

    private readonly ConcurrentDictionary<uint, BitmapImage> _pageCache = new();
    private readonly ConcurrentDictionary<uint, BitmapImage> _thumbCache = new();
    private readonly ConcurrentDictionary<uint, Task<BitmapImage?>> _inflight = new();
    private readonly object _lruLock = new();
    private readonly LinkedList<uint> _lruOrder = new();
    private const int MaxCachedPages = 9;

    public LazyPdfSession(string filePath, WinRtPdfDocument document)
    {
        FilePath = filePath;
        Document = document;
    }

    public bool TryGetCachedPage(uint pageIndex, out BitmapImage? bmp)
        => _pageCache.TryGetValue(pageIndex, out bmp);

    public bool TryGetCachedThumb(uint pageIndex, out BitmapImage? bmp)
        => _thumbCache.TryGetValue(pageIndex, out bmp);

    public async Task<BitmapImage?> RenderPageAsync(
        uint pageIndex,
        double viewportWidth,
        double viewportHeight,
        CancellationToken ct = default)
    {
        if (pageIndex >= PageCount) return null;

        if (_pageCache.TryGetValue(pageIndex, out var cached))
        {
            TouchLru(pageIndex);
            return cached;
        }

        var task = _inflight.GetOrAdd(pageIndex, idx => RenderInternalAsync(idx, viewportWidth, viewportHeight));
        try
        {
            var bmp = await task.WaitAsync(ct);
            if (bmp != null)
            {
                _pageCache[pageIndex] = bmp;
                TouchLru(pageIndex);
                EvictIfNeeded(pageIndex);
            }
            return bmp;
        }
        finally
        {
            _inflight.TryRemove(pageIndex, out _);
        }
    }

    public void PrefetchNeighbors(uint currentIndex, double viewportWidth, double viewportHeight)
    {
        if (currentIndex + 1 < PageCount && !_pageCache.ContainsKey(currentIndex + 1))
        {
            _ = Task.Run(() => RenderPageAsync(currentIndex + 1, viewportWidth, viewportHeight));
        }
        if (currentIndex > 0 && !_pageCache.ContainsKey(currentIndex - 1))
        {
            _ = Task.Run(() => RenderPageAsync(currentIndex - 1, viewportWidth, viewportHeight));
        }
    }

    public async Task<BitmapImage?> RenderThumbnailAsync(uint pageIndex)
    {
        if (pageIndex >= PageCount) return null;
        if (_thumbCache.TryGetValue(pageIndex, out var cached)) return cached;

        try
        {
            using var page = Document.GetPage(pageIndex);
            using var stream = new InMemoryRandomAccessStream();
            await page.RenderToStreamAsync(stream, new PdfPageRenderOptions
            {
                DestinationWidth = 360,
                BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255),
                IsIgnoringHighContrast = true
            });
            stream.Seek(0);
            var bmp = StreamToFrozenBitmap(stream);
            _thumbCache[pageIndex] = bmp;
            return bmp;
        }
        catch
        {
            return null;
        }
    }

    private async Task<BitmapImage?> RenderInternalAsync(uint pageIndex, double viewportWidth, double viewportHeight)
    {
        using var page = Document.GetPage(pageIndex);
        var size = page.Size;
        double pageW = Math.Max(size.Width, 1);
        double pageH = Math.Max(size.Height, 1);
        double aspect = pageW / pageH;

        // Compute fitted screen dimensions inside padded viewport
        double availW = Math.Max(400, viewportWidth - 96);
        double availH = Math.Max(300, viewportHeight - 80);
        double fitScale = Math.Min(availW / pageW, availH / pageH);
        double fittedW = pageW * fitScale;
        double fittedH = pageH * fitScale;

        // Render at 2.5x–3x DPI (minimum 220 DPI; 2.75x of 96 DPI = 264 DPI)
        const double minDpiScale = 264.0 / 96.0; // 2.75x (~264 DPI, >= 220 DPI)
        double desiredW = Math.Max(pageW * minDpiScale, fittedW * 2.75);
        double desiredH = desiredW / aspect;

        // Clamp longest edge to 4200px to keep memory safe on huge architectural PDFs
        const double maxEdge = 4200.0;
        if (desiredW > maxEdge || desiredH > maxEdge)
        {
            double clampScale = maxEdge / Math.Max(desiredW, desiredH);
            desiredW *= clampScale;
            desiredH *= clampScale;
        }

        uint destW = (uint)Math.Max(1280, Math.Round(desiredW));
        uint destH = (uint)Math.Max(720, Math.Round(desiredH));

        using var stream = new InMemoryRandomAccessStream();
        var options = new PdfPageRenderOptions
        {
            DestinationWidth = destW,
            DestinationHeight = destH,
            BackgroundColor = Windows.UI.Color.FromArgb(255, 255, 255, 255),
            IsIgnoringHighContrast = true
        };
        await page.RenderToStreamAsync(stream, options);
        stream.Seek(0);
        return StreamToFrozenBitmap(stream);
    }

    private void TouchLru(uint pageIndex)
    {
        lock (_lruLock)
        {
            _lruOrder.Remove(pageIndex);
            _lruOrder.AddLast(pageIndex);
        }
    }

    private void EvictIfNeeded(uint keepIndex)
    {
        lock (_lruLock)
        {
            while (_lruOrder.Count > MaxCachedPages)
            {
                var oldest = _lruOrder.First!.Value;
                if (oldest == keepIndex || Math.Abs((int)oldest - (int)keepIndex) <= 1)
                {
                    _lruOrder.RemoveFirst();
                    _lruOrder.AddLast(oldest);
                    if (_lruOrder.Count <= 3) break;
                    continue;
                }
                _lruOrder.RemoveFirst();
                _pageCache.TryRemove(oldest, out _);
            }
        }
    }

    private static BitmapImage StreamToFrozenBitmap(InMemoryRandomAccessStream stream)
    {
        using var netStream = stream.AsStreamForRead();
        using var ms = new MemoryStream();
        netStream.CopyTo(ms);
        ms.Position = 0;

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
}

public static class PdfImportService
{
    private static readonly ConcurrentDictionary<string, LazyPdfSession> Sessions = new();

    /// <summary>
    /// Opens a PDF and reads only page count/metadata in &lt;200ms without rendering pages.
    /// </summary>
    public static async Task<LazyPdfSession> OpenSessionAsync(string pdfPath)
    {
        var file = await StorageFile.GetFileFromPathAsync(pdfPath);
        var doc = await WinRtPdfDocument.LoadFromFileAsync(file);
        var session = new LazyPdfSession(pdfPath, doc);
        Sessions[session.Id] = session;
        return session;
    }

    public static Task<LazyPdfSession> OpenLazyAsync(string pdfPath) => OpenSessionAsync(pdfPath);

    public static LazyPdfSession? GetSession(string? sessionId)
        => string.IsNullOrEmpty(sessionId) ? null : Sessions.GetValueOrDefault(sessionId);

    public static void RegisterSession(LazyPdfSession session)
        => Sessions[session.Id] = session;

    public static IReadOnlyDictionary<string, LazyPdfSession> GetAllSessions()
        => Sessions;
}
