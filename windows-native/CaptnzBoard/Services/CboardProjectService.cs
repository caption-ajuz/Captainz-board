using System.IO;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Media;
using CaptnzBoard.Models;

namespace CaptnzBoard.Services;

public sealed class RecentFileEntry
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public string Kind { get; set; } = "cboard";
    public long TimestampUtc { get; set; }
}

internal sealed class CboardProjectDto
{
    public string Format { get; set; } = "captnz-board-wpf";
    public int Version { get; set; } = 2;
    public long SavedAt { get; set; }
    public int CurrentIndex { get; set; }
    public List<CboardPageDto> Pages { get; set; } = [];
    public Dictionary<string, string> PdfDocs { get; set; } = [];
}

internal sealed class CboardPageDto
{
    public string Id { get; set; } = string.Empty;
    public BoardBackground Background { get; set; }
    public string? BackgroundImageBase64 { get; set; }
    public string? PdfSessionId { get; set; }
    public uint PdfPageIndex { get; set; }
    public string? StrokesIsfBase64 { get; set; }
    public List<CboardShapeDto> Shapes { get; set; } = [];
    public List<CboardTextDto> Texts { get; set; } = [];
    public List<CboardImageDto> Images { get; set; } = [];
}

internal sealed class CboardShapeDto
{
    public string Id { get; set; } = string.Empty;
    public ToolType ShapeType { get; set; }
    public double StartX { get; set; }
    public double StartY { get; set; }
    public double EndX { get; set; }
    public double EndY { get; set; }
    public string ColorHex { get; set; } = "#FFFFFFFF";
    public double StrokeWidth { get; set; }
    public bool IsDashed { get; set; }
}

internal sealed class CboardTextDto
{
    public string Id { get; set; } = string.Empty;
    public string Text { get; set; } = string.Empty;
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double FontSize { get; set; }
    public string FontFamily { get; set; } = "Segoe UI Variable Text";
    public bool IsBold { get; set; }
    public bool IsItalic { get; set; }
    public string ColorHex { get; set; } = "#FFFFFFFF";
    public bool IsStickyNote { get; set; }
    public string StickyBgHex { get; set; } = "#FFFEF08A";
    public double RotationDeg { get; set; }
}

internal sealed class CboardImageDto
{
    public string Id { get; set; } = string.Empty;
    public string PngBase64 { get; set; } = string.Empty;
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double RotationDeg { get; set; }
    public bool IsKitElement { get; set; }
}

public static class CboardProjectService
{
    private static readonly string AppDataDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "CaptnzBoard");

    private static string RecentFilePath => Path.Combine(AppDataDir, "recent.json");
    public static string RecoveryFilePath => Path.Combine(AppDataDir, "recovery.cboard");

    public static byte[] SerializeProject(
        IReadOnlyList<BoardPage> pages,
        int currentIndex,
        IReadOnlyDictionary<string, LazyPdfSession> pdfSessions)
    {
        var dto = new CboardProjectDto
        {
            SavedAt = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            CurrentIndex = currentIndex
        };

        foreach (var kv in pdfSessions)
        {
            if (File.Exists(kv.Value.FilePath))
            {
                try
                {
                    dto.PdfDocs[kv.Key] = Convert.ToBase64String(File.ReadAllBytes(kv.Value.FilePath));
                }
                catch { }
            }
        }

        foreach (var p in pages)
        {
            string? isfB64 = null;
            if (p.Strokes.Count > 0)
            {
                using var ms = new MemoryStream();
                p.Strokes.Save(ms, true);
                isfB64 = Convert.ToBase64String(ms.ToArray());
            }

            var pageDto = new CboardPageDto
            {
                Id = p.Id,
                Background = p.Background,
                BackgroundImageBase64 = p.BackgroundImageBytes != null ? Convert.ToBase64String(p.BackgroundImageBytes) : null,
                PdfSessionId = p.PdfSessionId,
                PdfPageIndex = p.PdfPageIndex,
                StrokesIsfBase64 = isfB64,
                Shapes = p.Shapes.Select(s => new CboardShapeDto
                {
                    Id = s.Id,
                    ShapeType = s.ShapeType,
                    StartX = s.Start.X,
                    StartY = s.Start.Y,
                    EndX = s.End.X,
                    EndY = s.End.Y,
                    ColorHex = s.Color.ToString(),
                    StrokeWidth = s.StrokeWidth,
                    IsDashed = s.IsDashed
                }).ToList(),
                Texts = p.Texts.Select(t => new CboardTextDto
                {
                    Id = t.Id,
                    Text = t.Text,
                    X = t.X,
                    Y = t.Y,
                    Width = t.Width,
                    Height = t.Height,
                    FontSize = t.FontSize,
                    FontFamily = t.FontFamily,
                    IsBold = t.IsBold,
                    IsItalic = t.IsItalic,
                    ColorHex = t.Color.ToString(),
                    IsStickyNote = t.IsStickyNote,
                    StickyBgHex = t.StickyBackground.ToString(),
                    RotationDeg = t.RotationDeg
                }).ToList(),
                Images = p.Images.Select(img => new CboardImageDto
                {
                    Id = img.Id,
                    PngBase64 = Convert.ToBase64String(img.PngBytes),
                    X = img.X,
                    Y = img.Y,
                    Width = img.Width,
                    Height = img.Height,
                    RotationDeg = img.RotationDeg,
                    IsKitElement = img.IsKitElement
                }).ToList()
            };
            dto.Pages.Add(pageDto);
        }

        var jsonBytes = JsonSerializer.SerializeToUtf8Bytes(dto);
        using var outMs = new MemoryStream();
        using (var gzip = new GZipStream(outMs, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(jsonBytes, 0, jsonBytes.Length);
        }
        return outMs.ToArray();
    }

    public static async Task<(List<BoardPage> Pages, int CurrentIndex, Dictionary<string, LazyPdfSession> PdfSessions)> DeserializeProjectAsync(byte[] fileBytes)
    {
        byte[] jsonBytes;
        bool isGzip = fileBytes.Length >= 2 && fileBytes[0] == 0x1F && fileBytes[1] == 0x8B;
        if (isGzip)
        {
            using var inMs = new MemoryStream(fileBytes);
            using var gzip = new GZipStream(inMs, CompressionMode.Decompress);
            using var outMs = new MemoryStream();
            await gzip.CopyToAsync(outMs);
            jsonBytes = outMs.ToArray();
        }
        else
        {
            jsonBytes = fileBytes;
        }

        var dto = JsonSerializer.Deserialize<CboardProjectDto>(jsonBytes)
            ?? throw new InvalidDataException("Invalid .cboard project file.");

        if (dto.Pages.Count == 0)
            throw new InvalidDataException("Project contains no pages.");

        Directory.CreateDirectory(AppDataDir);
        var sessions = new Dictionary<string, LazyPdfSession>();
        foreach (var kv in dto.PdfDocs)
        {
            try
            {
                var pdfBytes = Convert.FromBase64String(kv.Value);
                var tempPdf = Path.Combine(AppDataDir, $"embedded_{kv.Key}.pdf");
                await File.WriteAllBytesAsync(tempPdf, pdfBytes);
                var session = await PdfImportService.OpenSessionAsync(tempPdf);
                sessions[kv.Key] = session;
            }
            catch { }
        }

        var pages = new List<BoardPage>();
        foreach (var pDto in dto.Pages)
        {
            var page = new BoardPage
            {
                Id = string.IsNullOrWhiteSpace(pDto.Id) ? Guid.NewGuid().ToString("N") : pDto.Id,
                Background = pDto.Background,
                BackgroundImageBytes = !string.IsNullOrEmpty(pDto.BackgroundImageBase64)
                    ? Convert.FromBase64String(pDto.BackgroundImageBase64)
                    : null,
                PdfSessionId = pDto.PdfSessionId != null && sessions.ContainsKey(pDto.PdfSessionId) ? pDto.PdfSessionId : null,
                PdfPageIndex = pDto.PdfPageIndex
            };

            if (!string.IsNullOrEmpty(pDto.StrokesIsfBase64))
            {
                var isfBytes = Convert.FromBase64String(pDto.StrokesIsfBase64);
                using var ms = new MemoryStream(isfBytes);
                var loadedStrokes = new StrokeCollection(ms);
                foreach (var s in loadedStrokes)
                    page.Strokes.Add(CustomStrokeMetadata.ReconstructFromIsf(s));
            }

            foreach (var sDto in pDto.Shapes)
            {
                page.Shapes.Add(new BoardShapeData
                {
                    Id = sDto.Id,
                    ShapeType = sDto.ShapeType,
                    Start = new Point(sDto.StartX, sDto.StartY),
                    End = new Point(sDto.EndX, sDto.EndY),
                    Color = ParseColor(sDto.ColorHex, Colors.White),
                    StrokeWidth = sDto.StrokeWidth,
                    IsDashed = sDto.IsDashed
                });
            }

            foreach (var tDto in pDto.Texts)
            {
                page.Texts.Add(new BoardTextData
                {
                    Id = tDto.Id,
                    Text = tDto.Text,
                    X = tDto.X,
                    Y = tDto.Y,
                    Width = tDto.Width,
                    Height = tDto.Height,
                    FontSize = tDto.FontSize,
                    FontFamily = tDto.FontFamily,
                    IsBold = tDto.IsBold,
                    IsItalic = tDto.IsItalic,
                    Color = ParseColor(tDto.ColorHex, Colors.White),
                    IsStickyNote = tDto.IsStickyNote,
                    StickyBackground = ParseColor(tDto.StickyBgHex, Color.FromRgb(254, 240, 138)),
                    RotationDeg = tDto.RotationDeg
                });
            }

            foreach (var imgDto in pDto.Images)
            {
                page.Images.Add(new BoardImageData
                {
                    Id = imgDto.Id,
                    PngBytes = Convert.FromBase64String(imgDto.PngBase64),
                    X = imgDto.X,
                    Y = imgDto.Y,
                    Width = imgDto.Width,
                    Height = imgDto.Height,
                    RotationDeg = imgDto.RotationDeg,
                    IsKitElement = imgDto.IsKitElement
                });
            }

            pages.Add(page);
        }

        int idx = Math.Clamp(dto.CurrentIndex, 0, pages.Count - 1);
        return (pages, idx, sessions);
    }

    private static Color ParseColor(string hex, Color fallback)
    {
        try
        {
            return (Color)ColorConverter.ConvertFromString(hex);
        }
        catch
        {
            return fallback;
        }
    }

    public static List<RecentFileEntry> LoadRecentFiles()
    {
        try
        {
            if (!File.Exists(RecentFilePath)) return [];
            var json = File.ReadAllText(RecentFilePath, Encoding.UTF8);
            return JsonSerializer.Deserialize<List<RecentFileEntry>>(json) ?? [];
        }
        catch
        {
            return [];
        }
    }

    public static void AddRecentFile(string path, string kind)
    {
        try
        {
            Directory.CreateDirectory(AppDataDir);
            var list = LoadRecentFiles()
                .Where(r => !string.Equals(r.Path, path, StringComparison.OrdinalIgnoreCase))
                .ToList();
            list.Insert(0, new RecentFileEntry
            {
                Name = Path.GetFileName(path),
                Path = path,
                Kind = kind,
                TimestampUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds()
            });
            if (list.Count > 8) list = list.Take(8).ToList();
            File.WriteAllText(RecentFilePath, JsonSerializer.Serialize(list), Encoding.UTF8);
        }
        catch { }
    }

    public static void SaveRecovery(IReadOnlyList<BoardPage> pages, int currentIndex, IReadOnlyDictionary<string, LazyPdfSession> pdfSessions)
    {
        try
        {
            bool hasContent = pages.Count > 1 || pages.Any(p =>
                p.Strokes.Count > 0 || p.Shapes.Count > 0 || p.Texts.Count > 0 || p.Images.Count > 0 || p.BackgroundImageBytes != null);
            if (!hasContent) return;
            Directory.CreateDirectory(AppDataDir);
            var bytes = SerializeProject(pages, currentIndex, pdfSessions);
            File.WriteAllBytes(RecoveryFilePath, bytes);
        }
        catch { }
    }

    public static void ClearRecovery()
    {
        try
        {
            if (File.Exists(RecoveryFilePath))
                File.Delete(RecoveryFilePath);
        }
        catch { }
    }

    public static bool HasRecoveryFile() => File.Exists(RecoveryFilePath);
}
