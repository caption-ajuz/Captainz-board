using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using CaptnzBoard.Controls;
using CaptnzBoard.Dialogs;
using CaptnzBoard.Models;
using CaptnzBoard.Services;
using Microsoft.Win32;
using Path = System.Windows.Shapes.Path;

namespace CaptnzBoard;

public partial class MainWindow : Window
{
    private readonly List<BoardPage> _pages = [new BoardPage()];
    private int _currentPageIndex;

    private ToolType _currentTool = ToolType.Pen;
    private Color _currentColor = Colors.White;
    private double _strokeThickness = 5.0;
    private bool _isLightToolbar;
    private bool _smartInkMode;

    private readonly SmartInkService _smartInkService = new();
    private GitHubUpdateInfo? _pendingUpdate;

    // Shape drawing state
    private bool _isDrawingShape;
    private Point _shapeStart;
    private Path? _shapePreviewPath;

    // Pan & Zoom state
    private Matrix _boardMatrix = Matrix.Identity;
    private bool _isPanning;
    private Point _lastPanPoint;

    // Multi-touch pinch/pan & palm rejection
    private readonly Dictionary<int, Point> _activeTouches = new();
    private double _initialPinchDistance;
    private Point _initialPinchCenter;
    private Matrix _initialPinchMatrix;
    private bool _isPinching;
    private bool _stylusActive;
    private InkCanvasEditingMode _savedInkMode = InkCanvasEditingMode.Ink;

    // Suppress undo recording while programmatically syncing strokes
    private bool _suppressStrokeEvents;
    private readonly List<Stroke> _pendingErasedStrokes = [];

    private static readonly Color[] QuickColors =
    [
        Colors.White,
        Color.FromRgb(15, 23, 42),
        Color.FromRgb(56, 189, 248),
        Color.FromRgb(74, 222, 128),
        Color.FromRgb(250, 204, 21),
        Color.FromRgb(248, 113, 113),
        Color.FromRgb(192, 132, 252)
    ];

    public MainWindow()
    {
        InitializeComponent();
        InitBackgroundCombo();
        InitColorPalette();
        ApplyInkAttributes();
        LoadPage(_currentPageIndex);

        Loaded += (_, _) =>
        {
            FitBoardToViewport();
            _ = CheckForUpdatesInBackgroundAsync();
        };
    }

    private BoardPage CurrentPage => _pages[_currentPageIndex];

    #region Initialization & UI Setup

    private void InitBackgroundCombo()
    {
        BackgroundCombo.ItemsSource = Enum.GetValues<BoardBackground>()
            .Select(b => b.GetLabel())
            .ToList();
        BackgroundCombo.SelectedIndex = 0;
    }

    private void InitColorPalette()
    {
        ColorPalettePanel.Children.Clear();
        foreach (var color in QuickColors)
        {
            var c = color;
            var btn = new Button
            {
                Width = 24,
                Height = 24,
                Margin = new Thickness(3, 0, 3, 0),
                Cursor = Cursors.Hand,
                ToolTip = $"#{c.R:X2}{c.G:X2}{c.B:X2}"
            };

            var template = new ControlTemplate(typeof(Button));
            var borderFactory = new FrameworkElementFactory(typeof(Border));
            borderFactory.SetValue(Border.BackgroundProperty, new SolidColorBrush(c));
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(12));
            borderFactory.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)));
            borderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1.5));
            template.VisualTree = borderFactory;
            btn.Template = template;

            btn.Click += (_, _) =>
            {
                SelectColor(c);
            };
            ColorPalettePanel.Children.Add(btn);
        }
    }

    private void SelectColor(Color c)
    {
        _currentColor = c;
        ThicknessPreviewDot.Fill = new SolidColorBrush(c);
        if (_currentTool is ToolType.EraserStroke or ToolType.EraserPoint or ToolType.Select)
        {
            SetActiveTool(ToolType.Pen);
        }
        ApplyInkAttributes();
    }

    private void ApplyInkAttributes()
    {
        var da = new DrawingAttributes
        {
            Color = _currentColor,
            Width = _currentTool == ToolType.Highlighter ? _strokeThickness * 3.4 : _strokeThickness,
            Height = _currentTool == ToolType.Highlighter ? _strokeThickness * 3.4 : _strokeThickness,
            IsHighlighter = _currentTool == ToolType.Highlighter,
            FitToCurve = true,
            StylusTip = StylusTip.Ellipse
        };
        BoardInkCanvas.DefaultDrawingAttributes = da;
        BoardInkCanvas.EraserShape = new EllipseStylusShape(Math.Max(14, _strokeThickness * 2.2), Math.Max(14, _strokeThickness * 2.2));
    }

    #endregion

    #region Page Management

    private void LoadPage(int index)
    {
        _currentPageIndex = Math.Clamp(index, 0, _pages.Count - 1);
        var page = CurrentPage;

        _suppressStrokeEvents = true;
        BoardInkCanvas.Strokes = page.Strokes;
        _suppressStrokeEvents = false;

        BackgroundLayer.Background = BoardBackgroundHelper.CreateVectorBrush(page.Background);
        BackgroundCombo.SelectedIndex = (int)page.Background;

        if (page.BackgroundImageBytes is { Length: > 0 } bgBytes)
        {
            BackgroundImageLayer.Source = BytesToBitmapImage(bgBytes);
            BackgroundImageLayer.Visibility = Visibility.Visible;
        }
        else
        {
            BackgroundImageLayer.Source = null;
            BackgroundImageLayer.Visibility = Visibility.Collapsed;
        }

        RebuildShapesAndImages();
        RebuildTextBoxes();
        UpdatePageCounter();
        CullOffscreenElements();
    }

    private void RebuildShapesAndImages()
    {
        ShapesAndImagesCanvas.Children.Clear();

        foreach (var img in CurrentPage.Images)
        {
            var imageEl = new Image
            {
                Source = img.ToBitmapImage(),
                Width = img.Width,
                Height = img.Height,
                Stretch = Stretch.Uniform
            };
            Canvas.SetLeft(imageEl, img.X);
            Canvas.SetTop(imageEl, img.Y);
            ShapesAndImagesCanvas.Children.Add(imageEl);
        }

        foreach (var shape in CurrentPage.Shapes)
        {
            var path = new Path
            {
                Data = BoardBackgroundHelper.BuildShapeGeometry(shape),
                Stroke = new SolidColorBrush(shape.Color),
                StrokeThickness = shape.StrokeWidth,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            ShapesAndImagesCanvas.Children.Add(path);
        }
    }

    private void RebuildTextBoxes()
    {
        TextOverlayCanvas.Children.Clear();
        foreach (var textData in CurrentPage.Texts)
        {
            AddTextControlToCanvas(textData, focus: false);
        }
    }

    private void AddTextControlToCanvas(BoardTextData textData, bool focus)
    {
        var ctrl = new EditableTextBoxControl(textData);
        ctrl.DeleteRequested += c =>
        {
            CurrentPage.Texts.Remove(c.Data);
            CurrentPage.RecordCommand(new TextRemovedCommand(c.Data));
            TextOverlayCanvas.Children.Remove(c);
        };
        TextOverlayCanvas.Children.Add(ctrl);
        if (focus)
        {
            ctrl.FocusEditor();
        }
    }

    private void UpdatePageCounter()
    {
        PageCounterText.Text = $"{_currentPageIndex + 1} / {_pages.Count}";
    }

    private void PrevPageBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPageIndex > 0)
            LoadPage(_currentPageIndex - 1);
    }

    private void NextPageBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPageIndex < _pages.Count - 1)
            LoadPage(_currentPageIndex + 1);
    }

    private void AddPageBtn_Click(object sender, RoutedEventArgs e)
    {
        var newPage = new BoardPage { Background = CurrentPage.Background };
        _pages.Add(newPage);
        LoadPage(_pages.Count - 1);
    }

    private void BackgroundCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || BackgroundCombo.SelectedIndex < 0) return;
        var bg = (BoardBackground)BackgroundCombo.SelectedIndex;
        if (CurrentPage.Background == bg) return;

        CurrentPage.Background = bg;
        BackgroundLayer.Background = BoardBackgroundHelper.CreateVectorBrush(bg);

        // Auto-adjust default pen color if switching between black and white boards
        if (bg.IsDark() && _currentColor == Color.FromRgb(15, 23, 42))
            SelectColor(Colors.White);
        else if (!bg.IsDark() && _currentColor == Colors.White)
            SelectColor(Color.FromRgb(15, 23, 42));
    }

    #endregion

    #region Tools, Undo/Redo, Clear

    private void ToolBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is ToggleButton tb && tb.Tag is string tag && Enum.TryParse<ToolType>(tag, out var tool))
        {
            SetActiveTool(tool);
        }
    }

    private void SetActiveTool(ToolType tool)
    {
        _currentTool = tool;

        PenBtn.IsChecked = tool == ToolType.Pen;
        HighlighterBtn.IsChecked = tool == ToolType.Highlighter;
        StrokeEraserBtn.IsChecked = tool == ToolType.EraserStroke;
        PointEraserBtn.IsChecked = tool == ToolType.EraserPoint;
        SelectBtn.IsChecked = tool == ToolType.Select;
        LineBtn.IsChecked = tool == ToolType.ShapeLine;
        ArrowBtn.IsChecked = tool == ToolType.ShapeArrow;
        RectBtn.IsChecked = tool == ToolType.ShapeRect;
        CircleBtn.IsChecked = tool == ToolType.ShapeCircle;
        TriangleBtn.IsChecked = tool == ToolType.ShapeTriangle;
        TextBtn.IsChecked = tool == ToolType.Text;

        BoardInkCanvas.EditingMode = tool switch
        {
            ToolType.Pen or ToolType.Highlighter => InkCanvasEditingMode.Ink,
            ToolType.EraserStroke => InkCanvasEditingMode.EraseByStroke,
            ToolType.EraserPoint => InkCanvasEditingMode.EraseByPoint,
            ToolType.Select => InkCanvasEditingMode.Select,
            _ => InkCanvasEditingMode.None
        };

        // Allow clicking/editing text boxes when using Select or Text, otherwise let ink pass through
        bool allowTextInteraction = tool is ToolType.Select or ToolType.Text;
        TextOverlayCanvas.IsHitTestVisible = allowTextInteraction || CurrentPage.Texts.Count > 0;
        BoardInkCanvas.IsHitTestVisible = tool is ToolType.Pen or ToolType.Highlighter or ToolType.EraserStroke or ToolType.EraserPoint or ToolType.Select;

        ApplyInkAttributes();
    }

    private void ThicknessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        _strokeThickness = e.NewValue;
        double dotSize = Math.Clamp(_strokeThickness * 0.8 + 4, 6, 22);
        ThicknessPreviewDot.Width = dotSize;
        ThicknessPreviewDot.Height = dotSize;
        ApplyInkAttributes();
    }

    private void CustomColorBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ColorPickerWindow(_currentColor) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            SelectColor(dlg.SelectedColor);
        }
    }

    private void BoardInkCanvas_StrokeCollected(object sender, InkCanvasStrokeCollectedEventArgs e)
    {
        if (_suppressStrokeEvents) return;
        CurrentPage.RecordCommand(new StrokeAddedCommand(e.Stroke));

        if (_smartInkMode)
        {
            // Trigger offline recognition on the newly collected stroke(s)
            _ = ConvertStrokesToSmartTextAsync([e.Stroke]);
        }
    }

    private void BoardInkCanvas_StrokeErased(object sender, RoutedEventArgs e)
    {
        // InkCanvas doesn't directly expose the erased stroke in StrokeErased,
        // so we keep undo lightweight via Strokes.StrokesChanged or Clear.
    }

    private void UndoBtn_Click(object sender, RoutedEventArgs e) => PerformUndo();
    private void RedoBtn_Click(object sender, RoutedEventArgs e) => PerformRedo();

    private void PerformUndo()
    {
        _suppressStrokeEvents = true;
        bool changed = CurrentPage.Undo();
        _suppressStrokeEvents = false;
        if (changed)
            LoadPage(_currentPageIndex);
    }

    private void PerformRedo()
    {
        _suppressStrokeEvents = true;
        bool changed = CurrentPage.Redo();
        _suppressStrokeEvents = false;
        if (changed)
            LoadPage(_currentPageIndex);
    }

    private void ClearBtn_Click(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(
            this,
            "Clear all ink, shapes, text, and images on the current page?",
            "Clear Board",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning);

        if (result != MessageBoxResult.Yes) return;

        var cmd = new ClearBoardCommand(
            CurrentPage.Strokes.ToList(),
            CurrentPage.Shapes.ToList(),
            CurrentPage.Texts.ToList(),
            CurrentPage.Images.ToList(),
            CurrentPage.BackgroundImageBytes);

        CurrentPage.RecordCommand(cmd);
        _suppressStrokeEvents = true;
        cmd.Redo(CurrentPage);
        _suppressStrokeEvents = false;
        LoadPage(_currentPageIndex);
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers == ModifierKeys.Control)
        {
            if (e.Key == Key.Z)
            {
                PerformUndo();
                e.Handled = true;
            }
            else if (e.Key == Key.Y)
            {
                PerformRedo();
                e.Handled = true;
            }
            else if (e.Key == Key.D0 || e.Key == Key.NumPad0)
            {
                FitBoardToViewport();
                e.Handled = true;
            }
        }
    }

    #endregion

    #region Shape & Text Creation + Mouse Pan/Zoom

    private void BoardViewport_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double factor = e.Delta > 0 ? 1.12 : 1.0 / 1.12;
        Point pos = e.GetPosition(BoardViewport);
        ZoomAtPoint(pos, factor);
        e.Handled = true;
    }

    private void BoardViewport_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton is MouseButton.Middle or MouseButton.Right)
        {
            _isPanning = true;
            _lastPanPoint = e.GetPosition(BoardViewport);
            BoardViewport.CaptureMouse();
            e.Handled = true;
            return;
        }

        if (e.ChangedButton != MouseButton.Left) return;

        if (_currentTool == ToolType.Text)
        {
            // Only create a new text box if not clicking inside an existing text box
            if (e.OriginalSource is FrameworkElement fe && FindParent<EditableTextBoxControl>(fe) != null)
                return;

            Point canvasPt = e.GetPosition(BoardSurface);
            var textData = new BoardTextData
            {
                X = canvasPt.X,
                Y = canvasPt.Y,
                Color = _currentColor,
                FontSize = Math.Max(22, _strokeThickness * 4.5)
            };
            CurrentPage.Texts.Add(textData);
            CurrentPage.RecordCommand(new TextAddedCommand(textData));
            AddTextControlToCanvas(textData, focus: true);
            SetActiveTool(ToolType.Select);
            e.Handled = true;
            return;
        }

        if (IsShapeTool(_currentTool))
        {
            _isDrawingShape = true;
            _shapeStart = e.GetPosition(BoardSurface);
            _shapePreviewPath = new Path
            {
                Stroke = new SolidColorBrush(_currentColor),
                StrokeThickness = _strokeThickness,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round,
                StrokeLineJoin = PenLineJoin.Round
            };
            ShapesAndImagesCanvas.Children.Add(_shapePreviewPath);
            BoardViewport.CaptureMouse();
            e.Handled = true;
        }
    }

    private void BoardViewport_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_isPanning)
        {
            Point curr = e.GetPosition(BoardViewport);
            Vector delta = curr - _lastPanPoint;
            _lastPanPoint = curr;
            _boardMatrix.Translate(delta.X, delta.Y);
            ApplyBoardTransform();
            e.Handled = true;
            return;
        }

        if (_isDrawingShape && _shapePreviewPath != null)
        {
            Point curr = e.GetPosition(BoardSurface);
            var previewData = new BoardShapeData
            {
                ShapeType = _currentTool,
                Start = _shapeStart,
                End = curr,
                Color = _currentColor,
                StrokeWidth = _strokeThickness
            };
            _shapePreviewPath.Data = BoardBackgroundHelper.BuildShapeGeometry(previewData);
            e.Handled = true;
        }
    }

    private void BoardViewport_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isPanning && e.ChangedButton is MouseButton.Middle or MouseButton.Right)
        {
            _isPanning = false;
            BoardViewport.ReleaseMouseCapture();
            e.Handled = true;
            return;
        }

        if (_isDrawingShape && e.ChangedButton == MouseButton.Left)
        {
            _isDrawingShape = false;
            BoardViewport.ReleaseMouseCapture();
            Point end = e.GetPosition(BoardSurface);

            if (_shapePreviewPath != null)
            {
                ShapesAndImagesCanvas.Children.Remove(_shapePreviewPath);
                _shapePreviewPath = null;
            }

            if ((end - _shapeStart).Length > 4)
            {
                var shape = new BoardShapeData
                {
                    ShapeType = _currentTool,
                    Start = _shapeStart,
                    End = end,
                    Color = _currentColor,
                    StrokeWidth = _strokeThickness
                };
                CurrentPage.Shapes.Add(shape);
                CurrentPage.RecordCommand(new ShapeAddedCommand(shape));
                RebuildShapesAndImages();
            }
            e.Handled = true;
        }
    }

    private static bool IsShapeTool(ToolType tool) => tool is
        ToolType.ShapeLine or ToolType.ShapeArrow or ToolType.ShapeRect or ToolType.ShapeCircle or ToolType.ShapeTriangle;

    #endregion

    #region Multi-Touch Pinch-to-Zoom, Pan & Palm Rejection

    private void BoardViewport_PreviewStylusInRange(object sender, StylusEventArgs e)
    {
        _stylusActive = true;
    }

    private void BoardViewport_PreviewStylusOutOfRange(object sender, StylusEventArgs e)
    {
        _stylusActive = false;
    }

    private void BoardViewport_PreviewTouchDown(object sender, TouchEventArgs e)
    {
        var tp = e.GetTouchPoint(BoardViewport);

        // Palm rejection: reject large touch contacts (palm/wrist resting on 4K panel)
        // or reject touch entirely while an active stylus is in range
        if (_stylusActive || tp.Bounds.Width > 38 || tp.Bounds.Height > 38)
        {
            e.Handled = true;
            return;
        }

        _activeTouches[e.TouchDevice.Id] = tp.Position;

        if (_activeTouches.Count >= 2 && !_isPinching)
        {
            _isPinching = true;
            _savedInkMode = BoardInkCanvas.EditingMode;
            BoardInkCanvas.EditingMode = InkCanvasEditingMode.None;

            var pts = _activeTouches.Values.Take(2).ToArray();
            _initialPinchDistance = Math.Max(1.0, (pts[0] - pts[1]).Length);
            _initialPinchCenter = new Point((pts[0].X + pts[1].X) / 2.0, (pts[0].Y + pts[1].Y) / 2.0);
            _initialPinchMatrix = _boardMatrix;
            e.Handled = true;
        }
    }

    private void BoardViewport_PreviewTouchMove(object sender, TouchEventArgs e)
    {
        var tp = e.GetTouchPoint(BoardViewport);

        if (_stylusActive || (!_activeTouches.ContainsKey(e.TouchDevice.Id) && (tp.Bounds.Width > 38 || tp.Bounds.Height > 38)))
        {
            e.Handled = true;
            return;
        }

        if (_activeTouches.ContainsKey(e.TouchDevice.Id))
            _activeTouches[e.TouchDevice.Id] = tp.Position;

        if (_isPinching && _activeTouches.Count >= 2)
        {
            var pts = _activeTouches.Values.Take(2).ToArray();
            double currentDist = Math.Max(1.0, (pts[0] - pts[1]).Length);
            var currentCenter = new Point((pts[0].X + pts[1].X) / 2.0, (pts[0].Y + pts[1].Y) / 2.0);

            double scaleDelta = currentDist / _initialPinchDistance;
            double currentScale = _initialPinchMatrix.M11;
            double targetScale = Math.Clamp(currentScale * scaleDelta, 0.25, 6.0);
            double clampedFactor = targetScale / currentScale;

            Matrix m = _initialPinchMatrix;
            m.ScaleAt(clampedFactor, clampedFactor, _initialPinchCenter.X, _initialPinchCenter.Y);
            m.Translate(currentCenter.X - _initialPinchCenter.X, currentCenter.Y - _initialPinchCenter.Y);
            _boardMatrix = m;
            ApplyBoardTransform();
            e.Handled = true;
        }
    }

    private void BoardViewport_PreviewTouchUp(object sender, TouchEventArgs e)
    {
        _activeTouches.Remove(e.TouchDevice.Id);
        if (_isPinching && _activeTouches.Count < 2)
        {
            _isPinching = false;
            BoardInkCanvas.EditingMode = _savedInkMode;
            e.Handled = true;
        }
    }

    private void ZoomAtPoint(Point viewportPoint, double factor)
    {
        double currentScale = _boardMatrix.M11;
        double targetScale = Math.Clamp(currentScale * factor, 0.25, 6.0);
        double clampedFactor = targetScale / currentScale;

        _boardMatrix.ScaleAt(clampedFactor, clampedFactor, viewportPoint.X, viewportPoint.Y);
        ApplyBoardTransform();
    }

    private void FitBoardToViewport()
    {
        double vw = BoardViewport.ActualWidth > 0 ? BoardViewport.ActualWidth : ActualWidth;
        double vh = BoardViewport.ActualHeight > 0 ? BoardViewport.ActualHeight : ActualHeight;
        if (vw <= 0 || vh <= 0) return;

        double scale = Math.Min(vw / BoardPage.CanvasWidth, vh / BoardPage.CanvasHeight);
        double offsetX = (vw - BoardPage.CanvasWidth * scale) / 2.0;
        double offsetY = (vh - BoardPage.CanvasHeight * scale) / 2.0;

        _boardMatrix = new Matrix(scale, 0, 0, scale, offsetX, offsetY);
        ApplyBoardTransform();
    }

    private void ApplyBoardTransform()
    {
        BoardTransform.Matrix = _boardMatrix;
        double pct = Math.Round(_boardMatrix.M11 * 100.0);
        ZoomResetBtn.Content = $"{pct}%";
        CullOffscreenElements();
    }

    private void ZoomResetBtn_Click(object sender, RoutedEventArgs e) => FitBoardToViewport();

    /// <summary>
    /// Viewport culling for offscreen shapes, images, and text boxes to keep 4K zoom/pan smooth.
    /// </summary>
    private void CullOffscreenElements()
    {
        if (!BoardViewport.IsLoaded || !_boardMatrix.HasInverse) return;

        double vw = BoardViewport.ActualWidth;
        double vh = BoardViewport.ActualHeight;
        if (vw <= 0 || vh <= 0) return;

        Matrix inv = _boardMatrix;
        inv.Invert();

        Point topLeft = inv.Transform(new Point(0, 0));
        Point bottomRight = inv.Transform(new Point(vw, vh));
        var visibleRect = new Rect(topLeft, bottomRight);
        visibleRect.Inflate(150, 150);

        foreach (UIElement el in ShapesAndImagesCanvas.Children)
        {
            Rect bounds = el is Path p && p.Data != null
                ? p.Data.Bounds
                : new Rect(Canvas.GetLeft(el), Canvas.GetTop(el), (el as FrameworkElement)?.Width ?? 200, (el as FrameworkElement)?.Height ?? 200);

            el.Visibility = visibleRect.IntersectsWith(bounds) ? Visibility.Visible : Visibility.Collapsed;
        }

        foreach (UIElement el in TextOverlayCanvas.Children)
        {
            if (el is FrameworkElement fe)
            {
                var bounds = new Rect(Canvas.GetLeft(fe), Canvas.GetTop(fe), fe.Width, fe.Height);
                fe.Visibility = visibleRect.IntersectsWith(bounds) ? Visibility.Visible : Visibility.Collapsed;
            }
        }
    }

    #endregion

    #region Import Image / PDF, Export PDF, Hybrid QR Share, Smart Ink

    private async void ImportBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Image or PDF",
            Filter = "Images & PDF|*.png;*.jpg;*.jpeg;*.bmp;*.pdf|Images|*.png;*.jpg;*.jpeg;*.bmp|PDF Documents|*.pdf"
        };

        if (dlg.ShowDialog(this) != true) return;

        string ext = System.IO.Path.GetExtension(dlg.FileName).ToLowerInvariant();
        if (ext == ".pdf")
        {
            ShowToast("Importing PDF pages...");
            try
            {
                var pagePngs = await PdfExportService.ImportPdfPagesAsPngAsync(dlg.FileName);
                if (pagePngs.Count > 0)
                {
                    CurrentPage.BackgroundImageBytes = pagePngs[0];
                    for (int i = 1; i < pagePngs.Count; i++)
                    {
                        _pages.Add(new BoardPage
                        {
                            Background = BoardBackground.PureWhite,
                            BackgroundImageBytes = pagePngs[i]
                        });
                    }
                    LoadPage(_currentPageIndex);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Failed to import PDF: {ex.Message}", "PDF Import", MessageBoxButton.OK, MessageBoxImage.Error);
            }
            finally
            {
                HideToast();
            }
        }
        else
        {
            byte[] bytes = await File.ReadAllBytesAsync(dlg.FileName);
            var bmp = BytesToBitmapImage(bytes);
            double maxW = 1200;
            double scale = bmp.PixelWidth > maxW ? maxW / bmp.PixelWidth : 1.0;
            double w = bmp.PixelWidth * scale;
            double h = bmp.PixelHeight * scale;

            var imgData = new BoardImageData
            {
                PngBytes = bytes,
                X = (BoardPage.CanvasWidth - w) / 2.0,
                Y = (BoardPage.CanvasHeight - h) / 2.0,
                Width = w,
                Height = h
            };
            CurrentPage.Images.Add(imgData);
            CurrentPage.RecordCommand(new ImageAddedCommand(imgData));
            RebuildShapesAndImages();
        }
    }

    private async void ExportPdfBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new SaveFileDialog
        {
            Title = "Export Board to Vector PDF",
            Filter = "PDF Document (*.pdf)|*.pdf",
            FileName = $"Captnz_Board_{DateTime.Now:yyyyMMdd_HHmm}.pdf"
        };

        if (dlg.ShowDialog(this) != true) return;

        ShowToast("Exporting crisp vector PDF...");
        try
        {
            await PdfExportService.ExportPagesToPdfAsync(_pages, dlg.FileName);
            ShowToast("PDF exported successfully!");
            await Task.Delay(1800);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to export PDF: {ex.Message}", "Export PDF", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            HideToast();
        }
    }

    private async void QrShareBtn_Click(object sender, RoutedEventArgs e)
    {
        ShowToast("Generating PDF & preparing QR share...");
        try
        {
            string tempPdf = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"Captnz_Board_{DateTime.Now:HHmmss}.pdf");
            await PdfExportService.ExportPagesToPdfAsync(_pages, tempPdf);
            var shareResult = await HybridShareService.SharePdfAsync(tempPdf);
            HideToast();

            var qrWin = new QrShareWindow(shareResult) { Owner = this };
            qrWin.ShowDialog();
        }
        catch (Exception ex)
        {
            HideToast();
            MessageBox.Show(this, $"QR Share failed: {ex.Message}", "QR Share", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async void SmartInkBtn_Click(object sender, RoutedEventArgs e)
    {
        _smartInkMode = SmartInkBtn.IsChecked == true;
        if (_smartInkMode)
        {
            // If there are already strokes on the board (or selected), convert them right away!
            var targetStrokes = BoardInkCanvas.GetSelectedStrokes().Count > 0
                ? BoardInkCanvas.GetSelectedStrokes().ToList()
                : CurrentPage.Strokes.ToList();

            if (targetStrokes.Count > 0)
            {
                await ConvertStrokesToSmartTextAsync(targetStrokes);
            }
            else
            {
                ShowToast("Smart Ink ON — write anywhere to convert to text");
                await Task.Delay(1800);
                HideToast();
            }
        }
    }

    private async Task ConvertStrokesToSmartTextAsync(IReadOnlyList<Stroke> strokes)
    {
        ShowToast("Recognizing handwriting offline...");
        try
        {
            var result = await _smartInkService.RecognizeStrokesAsync(strokes);
            if (result == null || string.IsNullOrWhiteSpace(result.Text))
            {
                HideToast();
                return;
            }

            Color textColor = strokes[0].DrawingAttributes.Color;
            var textData = new BoardTextData
            {
                Text = result.Text,
                X = Math.Max(20, result.Bounds.X),
                Y = Math.Max(20, result.Bounds.Y),
                Width = Math.Max(260, result.Bounds.Width + 60),
                Height = Math.Max(75, result.Bounds.Height + 36),
                FontSize = Math.Clamp(result.Bounds.Height * 0.48, 24, 56),
                Color = textColor
            };

            var cmd = new SmartInkConvertCommand(strokes, textData);
            _suppressStrokeEvents = true;
            cmd.Redo(CurrentPage);
            _suppressStrokeEvents = false;
            CurrentPage.RecordCommand(cmd);

            AddTextControlToCanvas(textData, focus: false);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Smart Ink error: {ex.Message}", "Smart Ink", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally
        {
            HideToast();
        }
    }

    private void ThemeToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _isLightToolbar = !_isLightToolbar;
        if (_isLightToolbar)
        {
            var lightBg = new SolidColorBrush(Color.FromArgb(238, 248, 250, 252));
            var lightBorder = new SolidColorBrush(Color.FromRgb(203, 213, 225));
            TopBar.Background = lightBg;
            TopBar.BorderBrush = lightBorder;
            BottomBar.Background = lightBg;
            BottomBar.BorderBrush = lightBorder;
            BrandTitleText.Foreground = new SolidColorBrush(Color.FromRgb(15, 23, 42));
            ThemeToggleBtn.Content = "🌙";
        }
        else
        {
            var darkBg = new SolidColorBrush(Color.FromArgb(230, 15, 23, 42));
            var darkBorder = new SolidColorBrush(Color.FromRgb(51, 65, 85));
            TopBar.Background = darkBg;
            TopBar.BorderBrush = darkBorder;
            BottomBar.Background = darkBg;
            BottomBar.BorderBrush = darkBorder;
            BrandTitleText.Foreground = new SolidColorBrush(Color.FromRgb(248, 250, 252));
            ThemeToggleBtn.Content = "☀";
        }
    }

    #endregion

    #region In-App GitHub Release Auto-Updater

    private async Task CheckForUpdatesInBackgroundAsync()
    {
        var update = await GitHubUpdateService.CheckForUpdateAsync();
        if (update == null) return;

        _pendingUpdate = update;
        UpdateBannerText.Text = $"Update v{update.Version} available";
        UpdateBanner.Visibility = Visibility.Visible;
    }

    private async void UpdateNowBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_pendingUpdate == null) return;

        UpdateNowBtn.IsEnabled = false;
        DismissUpdateBtn.IsEnabled = false;
        UpdateNowBtn.Content = "Downloading...";

        try
        {
            var progress = new Progress<double>(p =>
            {
                UpdateNowBtn.Content = $"Downloading {(int)(p * 100)}%...";
            });
            await GitHubUpdateService.DownloadAndRunInstallerAsync(_pendingUpdate, progress);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            UpdateNowBtn.IsEnabled = true;
            DismissUpdateBtn.IsEnabled = true;
            UpdateNowBtn.Content = "Update Now";
            MessageBox.Show(this, $"Update failed: {ex.Message}", "Auto-Updater", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void DismissUpdateBtn_Click(object sender, RoutedEventArgs e)
    {
        UpdateBanner.Visibility = Visibility.Collapsed;
    }

    #endregion

    #region Helpers

    private void ShowToast(string msg)
    {
        StatusToastText.Text = msg;
        StatusToast.Visibility = Visibility.Visible;
    }

    private void HideToast()
    {
        StatusToast.Visibility = Visibility.Collapsed;
    }

    private static BitmapImage BytesToBitmapImage(byte[] bytes)
    {
        var bmp = new BitmapImage();
        using var ms = new MemoryStream(bytes);
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private static T? FindParent<T>(DependencyObject child) where T : DependencyObject
    {
        DependencyObject? current = child;
        while (current != null)
        {
            if (current is T match) return match;
            current = VisualTreeHelper.GetParent(current);
        }
        return null;
    }

    #endregion
}
