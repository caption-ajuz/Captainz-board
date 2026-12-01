using System.IO;
using System.Windows;
using System.Windows.Ink;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace CaptnzBoard.Models;

public enum ToolType
{
    PenFountain,
    PenFineliner,
    PenMarker,
    PenChalk,
    PenPencil,
    PenDashed,
    PenVanishing,
    Highlighter,
    EraserStroke,
    EraserPoint,
    Select,
    Snip,
    LaserRed,
    LaserBlue,
    Hand,
    ShapeLine,
    ShapeArrow,
    ShapeDoubleArrow,
    ShapeRect,
    ShapeRoundedRect,
    ShapeCircle,
    ShapeTriangle,
    ShapeStar,
    ShapeAxes,
    Text,
    StickyNote
}

public enum BoardBackground
{
    SolidBlack,
    PureWhite,
    RuledLines,
    GridGraph,
    DottedGrid
}

public static class BoardBackgroundExtensions
{
    public static string GetLabel(this BoardBackground bg) => bg switch
    {
        BoardBackground.SolidBlack => "Blackboard",
        BoardBackground.PureWhite => "White",
        BoardBackground.RuledLines => "Ruled",
        BoardBackground.GridGraph => "Grid",
        BoardBackground.DottedGrid => "Dotted",
        _ => "Blackboard"
    };

    public static bool IsDark(this BoardBackground bg) => bg == BoardBackground.SolidBlack;
}

public sealed class BoardShapeData
{
    public string Id { get; init; } = Guid.NewGuid().ToString();
    public ToolType ShapeType { get; set; }
    public Point Start { get; set; }
    public Point End { get; set; }
    public Color Color { get; set; }
    public double StrokeWidth { get; set; }
    public bool IsDashed { get; set; }
}

public sealed class BoardTextData
{
    public string Id { get; init; } = Guid.NewGuid().ToString();
    public string Text { get; set; } = string.Empty;
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; } = 360;
    public double Height { get; set; } = 96;
    public double FontSize { get; set; } = 26;
    public string FontFamily { get; set; } = "Segoe UI Variable Text";
    public bool IsBold { get; set; }
    public bool IsItalic { get; set; }
    public Color Color { get; set; } = Colors.White;
    public bool IsStickyNote { get; set; }
    public Color StickyBackground { get; set; } = Color.FromRgb(254, 240, 138);
    public double RotationDeg { get; set; }
}

public sealed class BoardImageData
{
    public string Id { get; init; } = Guid.NewGuid().ToString();
    public byte[] PngBytes { get; init; } = [];
    public double X { get; set; }
    public double Y { get; set; }
    public double Width { get; set; }
    public double Height { get; set; }
    public double RotationDeg { get; set; }
    public bool IsKitElement { get; set; }

    public BitmapImage ToBitmapImage()
    {
        var bmp = new BitmapImage();
        using var ms = new MemoryStream(PngBytes);
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }
}

public interface IBoardCommand
{
    void Undo(BoardPage page);
    void Redo(BoardPage page);
}

public sealed class StrokeAddedCommand(Stroke stroke) : IBoardCommand
{
    public void Undo(BoardPage page) => page.Strokes.Remove(stroke);
    public void Redo(BoardPage page)
    {
        if (!page.Strokes.Contains(stroke))
            page.Strokes.Add(stroke);
    }
}

public sealed class StrokesReplacedCommand(
    IReadOnlyList<Stroke> removed,
    IReadOnlyList<Stroke> added) : IBoardCommand
{
    public void Undo(BoardPage page)
    {
        foreach (var s in added) page.Strokes.Remove(s);
        foreach (var s in removed)
        {
            if (!page.Strokes.Contains(s))
                page.Strokes.Add(s);
        }
    }

    public void Redo(BoardPage page)
    {
        foreach (var s in removed) page.Strokes.Remove(s);
        foreach (var s in added)
        {
            if (!page.Strokes.Contains(s))
                page.Strokes.Add(s);
        }
    }
}

public sealed class ShapeAddedCommand(BoardShapeData shape) : IBoardCommand
{
    public void Undo(BoardPage page) => page.Shapes.Remove(shape);
    public void Redo(BoardPage page)
    {
        if (!page.Shapes.Contains(shape))
            page.Shapes.Add(shape);
    }
}

public sealed class TextAddedCommand(BoardTextData text) : IBoardCommand
{
    public void Undo(BoardPage page) => page.Texts.Remove(text);
    public void Redo(BoardPage page)
    {
        if (!page.Texts.Contains(text))
            page.Texts.Add(text);
    }
}

public sealed class TextRemovedCommand(BoardTextData text) : IBoardCommand
{
    public void Undo(BoardPage page)
    {
        if (!page.Texts.Contains(text))
            page.Texts.Add(text);
    }

    public void Redo(BoardPage page) => page.Texts.Remove(text);
}

public sealed class ImageAddedCommand(BoardImageData image) : IBoardCommand
{
    public void Undo(BoardPage page) => page.Images.Remove(image);
    public void Redo(BoardPage page)
    {
        if (!page.Images.Contains(image))
            page.Images.Add(image);
    }
}

public sealed class ImageRemovedCommand(BoardImageData image) : IBoardCommand
{
    public void Undo(BoardPage page)
    {
        if (!page.Images.Contains(image))
            page.Images.Add(image);
    }

    public void Redo(BoardPage page) => page.Images.Remove(image);
}

public sealed class SmartInkConvertCommand(
    IReadOnlyList<Stroke> removedStrokes,
    BoardTextData addedText) : IBoardCommand
{
    public void Undo(BoardPage page)
    {
        page.Texts.Remove(addedText);
        foreach (var s in removedStrokes)
        {
            if (!page.Strokes.Contains(s))
                page.Strokes.Add(s);
        }
    }

    public void Redo(BoardPage page)
    {
        foreach (var s in removedStrokes) page.Strokes.Remove(s);
        if (!page.Texts.Contains(addedText))
            page.Texts.Add(addedText);
    }
}

public sealed class ClearBoardCommand(
    IReadOnlyList<Stroke> strokes,
    IReadOnlyList<BoardShapeData> shapes,
    IReadOnlyList<BoardTextData> texts,
    IReadOnlyList<BoardImageData> images,
    byte[]? backgroundImageBytes) : IBoardCommand
{
    public void Undo(BoardPage page)
    {
        foreach (var s in strokes) page.Strokes.Add(s);
        page.Shapes.AddRange(shapes);
        page.Texts.AddRange(texts);
        page.Images.AddRange(images);
        page.BackgroundImageBytes = backgroundImageBytes;
    }

    public void Redo(BoardPage page)
    {
        page.Strokes.Clear();
        page.Shapes.Clear();
        page.Texts.Clear();
        page.Images.Clear();
        page.BackgroundImageBytes = null;
    }
}

public sealed class BoardPage
{
    // Reference logical page size for PDF export & default placement
    public const double CanvasWidth = 1920;
    public const double CanvasHeight = 1080;

    public string Id { get; init; } = Guid.NewGuid().ToString("N");
    public BoardBackground Background { get; set; } = BoardBackground.SolidBlack;
    public byte[]? BackgroundImageBytes { get; set; }

    // Lazy PDF page reference (renders on demand in <200ms without upfront 4K freeze)
    public string? PdfSessionId { get; set; }
    public uint PdfPageIndex { get; set; }

    public StrokeCollection Strokes { get; } = [];
    public List<BoardShapeData> Shapes { get; } = [];
    public List<BoardTextData> Texts { get; } = [];
    public List<BoardImageData> Images { get; } = [];

    public Stack<IBoardCommand> UndoStack { get; } = new();
    public Stack<IBoardCommand> RedoStack { get; } = new();

    public void RecordCommand(IBoardCommand cmd)
    {
        UndoStack.Push(cmd);
        RedoStack.Clear();
    }

    public bool Undo()
    {
        if (UndoStack.Count == 0) return false;
        var cmd = UndoStack.Pop();
        cmd.Undo(this);
        RedoStack.Push(cmd);
        return true;
    }

    public bool Redo()
    {
        if (RedoStack.Count == 0) return false;
        var cmd = RedoStack.Pop();
        cmd.Redo(this);
        UndoStack.Push(cmd);
        return true;
    }

    public BoardPage ClonePage()
    {
        var copy = new BoardPage
        {
            Background = Background,
            BackgroundImageBytes = BackgroundImageBytes,
            PdfSessionId = PdfSessionId,
            PdfPageIndex = PdfPageIndex
        };
        foreach (var s in Strokes)
            copy.Strokes.Add(s.Clone());
        foreach (var sh in Shapes)
        {
            copy.Shapes.Add(new BoardShapeData
            {
                ShapeType = sh.ShapeType,
                Start = sh.Start,
                End = sh.End,
                Color = sh.Color,
                StrokeWidth = sh.StrokeWidth,
                IsDashed = sh.IsDashed
            });
        }
        foreach (var t in Texts)
        {
            copy.Texts.Add(new BoardTextData
            {
                Text = t.Text,
                X = t.X,
                Y = t.Y,
                Width = t.Width,
                Height = t.Height,
                FontSize = t.FontSize,
                FontFamily = t.FontFamily,
                IsBold = t.IsBold,
                IsItalic = t.IsItalic,
                Color = t.Color,
                IsStickyNote = t.IsStickyNote,
                StickyBackground = t.StickyBackground,
                RotationDeg = t.RotationDeg
            });
        }
        foreach (var img in Images)
        {
            copy.Images.Add(new BoardImageData
            {
                PngBytes = img.PngBytes,
                X = img.X,
                Y = img.Y,
                Width = img.Width,
                Height = img.Height,
                RotationDeg = img.RotationDeg
            });
        }
        return copy;
    }
}
