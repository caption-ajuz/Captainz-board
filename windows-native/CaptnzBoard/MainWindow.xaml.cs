using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Ink;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Threading;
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

    private ToolType _currentTool = ToolType.PenFountain;
    private ToolType _activePenStyle = ToolType.PenFountain;
    private ToolType _activeEraserStyle = ToolType.EraserStroke;
    private ToolType _activeLaserStyle = ToolType.LaserRed;

    private Color _currentColor = Colors.White;
    private Color _highlighterColor = Color.FromRgb(250, 204, 21);
    private bool _highlighterChisel = true;
    private bool _highlighterSnap = true;
    private double _strokeThickness = 4.0;
    private double _streamlineSmoothness = 35.0;
    private double _nibAngleDeg = 38.0;
    private string _dashPattern = "dashed";
    private double _vanishFadeSeconds = 4.0;
    private bool _isLightToolbar;
    private bool _smartInkMode;
    private bool _quickShapeEnabled = true;
    private bool _vanishSlidesEnabled;
    private bool _stickyGridEnabled;
    private bool _palmEraserEnabled = true;
    private bool _touchLocked;
    private bool _isOrbOpen = true;
    private string _activeOrbTab = "pens";
    private string _activeKit = "geometry";
    private string _activeChemGroup = "organic";

    private readonly SmartInkService _smartInkService = new();
    private GitHubUpdateInfo? _pendingUpdate;
    private CancellationTokenSource? _pdfRenderCts;
    private readonly Dictionary<string, LazyPdfSession> _pdfSessions = new();
    private string? _currentCboardPath;

    // Floating card drag state
    private bool _isDraggingOrb;
    private Point _orbDragStart;
    private double _orbOffsetX;
    private double _orbOffsetY;

    // Favorite pen slots (Tool, Color, Thickness)
    private readonly (ToolType Tool, Color Color, double Size)[] _favPens =
    [
        (ToolType.PenFountain, Colors.White, 4.0),
        (ToolType.PenFineliner, Color.FromRgb(77, 139, 255), 3.0),
        (ToolType.PenMarker, Color.FromRgb(239, 68, 68), 7.0)
    ];

    // Shape drawing state
    private bool _isDrawingShape;
    private Point _shapeStart;
    private Path? _shapePreviewPath;

    // QuickShape 450ms hold-to-snap state
    private readonly DispatcherTimer _quickShapeHoldTimer;
    private Point _lastInkMovePt;
    private bool _quickShapeHeldLongEnough;
    private bool _isInkingNow;

    // Laser pointer state
    private bool _isLasering;
    private readonly List<(Point Pt, DateTime Time)> _laserPoints = [];
    private readonly DispatcherTimer _laserTimer;

    // Vanishing ink tracking (Stroke, Page, Created, FadeSeconds)
    private readonly List<(Stroke Stroke, BoardPage Page, DateTime Created, double FadeSec)> _vanishingStrokes = [];
    private readonly DispatcherTimer _vanishTimer;
    private readonly DispatcherTimer _autosaveTimer;

    // Geometry tools (Ruler, Protractor, Compass)
    private Border? _rulerVisual;
    private double _rulerX = 320, _rulerY = 340, _rulerAngle;
    private Border? _protractorVisual;
    private double _protractorX = 680, _protractorY = 280, _protractorAngle;
    private Border? _compassVisual;
    private double _compassX = 500, _compassY = 320, _compassRadius = 110;

    // Pan & Zoom state (100% scale = 1.0 at startup)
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
        Color.FromRgb(17, 24, 39),
        Colors.White,
        Color.FromRgb(239, 68, 68),
        Color.FromRgb(37, 99, 235),
        Color.FromRgb(16, 185, 129),
        Color.FromRgb(245, 158, 11),
        Color.FromRgb(139, 92, 246),
        Color.FromRgb(6, 182, 212)
    ];

    public MainWindow()
    {
        InitializeComponent();
        MaxHeight = SystemParameters.MaximizedPrimaryScreenHeight;
        MaxWidth = SystemParameters.MaximizedPrimaryScreenWidth;

        InitColorPalette();
        InitChemistryKit();
        ApplyInkAttributes();
        SetActiveTool(ToolType.PenFountain);
        LoadPage(_currentPageIndex);

        _laserTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _laserTimer.Tick += LaserTimer_Tick;

        _vanishTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _vanishTimer.Tick += VanishTimer_Tick;

        _quickShapeHoldTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _quickShapeHoldTimer.Tick += (_, _) =>
        {
            _quickShapeHoldTimer.Stop();
            if (_isInkingNow) _quickShapeHeldLongEnough = true;
        };

        _autosaveTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(18) };
        _autosaveTimer.Tick += async (_, _) => await AutosaveRecoveryAsync();
        _autosaveTimer.Start();

        Loaded += (_, _) =>
        {
            MaxHeight = SystemParameters.MaximizedPrimaryScreenHeight;
            MaxWidth = SystemParameters.MaximizedPrimaryScreenWidth;
            ResetZoomTo100();
            CheckStartupRecovery();
            RefreshRecentFilesList();
            _ = CheckForUpdatesInBackgroundAsync();
        };

        StateChanged += (_, _) =>
        {
            MaxHeight = SystemParameters.MaximizedPrimaryScreenHeight;
            MaxWidth = SystemParameters.MaximizedPrimaryScreenWidth;
        };

        Closing += (_, _) => CboardProjectService.ClearRecovery();
        SizeChanged += (_, _) => UpdateBackgroundImageLayout();
    }

    private BoardPage CurrentPage => _pages[_currentPageIndex];

    #region Initialization & Color Palette

    private void InitColorPalette()
    {
        ColorPalettePanel.Children.Clear();
        foreach (var color in QuickColors)
        {
            var c = color;
            var btn = new Button
            {
                Width = 22,
                Height = 22,
                Margin = new Thickness(3, 0, 3, 0),
                Cursor = Cursors.Hand,
                ToolTip = $"#{c.R:X2}{c.G:X2}{c.B:X2}"
            };

            var template = new ControlTemplate(typeof(Button));
            var borderFactory = new FrameworkElementFactory(typeof(Border));
            borderFactory.SetValue(Border.BackgroundProperty, new SolidColorBrush(c));
            borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(11));
            borderFactory.SetValue(Border.BorderBrushProperty, new SolidColorBrush(Color.FromArgb(140, 255, 255, 255)));
            borderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1.5));
            template.VisualTree = borderFactory;
            btn.Template = template;

            btn.Click += (_, _) => SelectColor(c);
            ColorPalettePanel.Children.Add(btn);
        }
    }

    private void SelectColor(Color c)
    {
        if (_currentTool == ToolType.Highlighter)
            _highlighterColor = c;
        else
            _currentColor = c;

        ThicknessPreviewDot.Fill = new SolidColorBrush(c);
        if (_currentTool is ToolType.EraserStroke or ToolType.EraserPoint or ToolType.Select or ToolType.Hand)
            SetActiveTool(_activePenStyle);
        else
            ApplyInkAttributes();
    }

    private void ApplyInkAttributes()
    {
        Color activeColor = _currentTool == ToolType.Highlighter ? _highlighterColor : _currentColor;
        double width = _strokeThickness;
        double height = _strokeThickness;
        bool isHighlighter = _currentTool == ToolType.Highlighter;
        bool ignorePressure = false;
        StylusTip tip = StylusTip.Ellipse;
        Matrix tipTransform = Matrix.Identity;

        switch (_currentTool)
        {
            case ToolType.PenFountain:
                tip = StylusTip.Rectangle;
                width = Math.Max(1.8, _strokeThickness * 0.75);
                height = Math.Max(3.0, _strokeThickness * 1.45);
                tipTransform.Rotate(_nibAngleDeg);
                break;

            case ToolType.PenFineliner:
                ignorePressure = true;
                break;

            case ToolType.PenMarker:
                width = _strokeThickness * 1.8;
                height = _strokeThickness * 1.8;
                break;

            case ToolType.PenChalk:
                activeColor = Color.FromArgb(205, activeColor.R, activeColor.G, activeColor.B);
                width = _strokeThickness * 1.4;
                height = _strokeThickness * 1.4;
                break;

            case ToolType.PenPencil:
                activeColor = Color.FromArgb(175, activeColor.R, activeColor.G, activeColor.B);
                width = Math.Max(1.5, _strokeThickness * 0.85);
                height = Math.Max(1.5, _strokeThickness * 0.85);
                break;

            case ToolType.Highlighter:
                width = _highlighterChisel ? _strokeThickness * 2.2 : _strokeThickness * 3.6;
                height = _highlighterChisel ? _strokeThickness * 4.5 : _strokeThickness * 3.6;
                tip = _highlighterChisel ? StylusTip.Rectangle : StylusTip.Ellipse;
                if (_highlighterChisel) tipTransform.Rotate(30);
                ignorePressure = true;
                break;
        }

        var da = new DrawingAttributes
        {
            Color = activeColor,
            Width = width,
            Height = height,
            IsHighlighter = isHighlighter,
            FitToCurve = true,
            IgnorePressure = ignorePressure,
            StylusTip = tip,
            StylusTipTransform = tipTransform
        };
        BoardInkCanvas.DefaultDrawingAttributes = da;
        double eraserSize = Math.Max(16, _strokeThickness * 3.0);
        BoardInkCanvas.EraserShape = new EllipseStylusShape(eraserSize, eraserSize);
    }

    #endregion

    #region Page Management & Lazy PDF Rendering

    private void LoadPage(int index)
    {
        _currentPageIndex = Math.Clamp(index, 0, _pages.Count - 1);
        var page = CurrentPage;

        _suppressStrokeEvents = true;
        BoardInkCanvas.Strokes = page.Strokes;
        _suppressStrokeEvents = false;

        ApplyBoardBackground(page.Background);
        UpdateBackgroundImageLayout();

        // Lazy PDF rendering (<200ms open, async background render of current page + neighbors)
        _pdfRenderCts?.Cancel();
        if (!string.IsNullOrEmpty(page.PdfSessionId))
        {
            var session = PdfImportService.GetSession(page.PdfSessionId);
            if (session != null)
            {
                if (session.TryGetCachedPage(page.PdfPageIndex, out var cachedBmp) && cachedBmp != null)
                {
                    BackgroundImageLayer.Source = cachedBmp;
                    BackgroundImageLayer.Visibility = Visibility.Visible;
                    session.PrefetchNeighbors(page.PdfPageIndex, Math.Max(1280, BoardViewport.ActualWidth), Math.Max(720, BoardViewport.ActualHeight));
                }
                else
                {
                    BackgroundImageLayer.Source = null;
                    BackgroundImageLayer.Visibility = Visibility.Collapsed;
                    _pdfRenderCts = new CancellationTokenSource();
                    var ct = _pdfRenderCts.Token;
                    double vw = Math.Max(1280, BoardViewport.ActualWidth);
                    double vh = Math.Max(720, BoardViewport.ActualHeight);
                    _ = RenderLazyPdfPageAsync(session, page.PdfPageIndex, vw, vh, ct);
                }
            }
        }
        else if (page.BackgroundImageBytes is { Length: > 0 } bgBytes)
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
        if (SlideDrawer.Visibility == Visibility.Visible)
            RebuildPageThumbnails();
    }

    private async Task RenderLazyPdfPageAsync(LazyPdfSession session, uint pageIndex, double vw, double vh, CancellationToken ct)
    {
        try
        {
            var bmp = await session.RenderPageAsync(pageIndex, vw, vh, ct);
            if (ct.IsCancellationRequested || bmp == null) return;
            if (CurrentPage.PdfSessionId == session.Id && CurrentPage.PdfPageIndex == pageIndex)
            {
                BackgroundImageLayer.Source = bmp;
                BackgroundImageLayer.Visibility = Visibility.Visible;
                session.PrefetchNeighbors(pageIndex, vw, vh);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void UpdateBackgroundImageLayout()
    {
        double w = BoardViewport.ActualWidth > 0 ? BoardViewport.ActualWidth : SystemParameters.PrimaryScreenWidth;
        double h = BoardViewport.ActualHeight > 0 ? BoardViewport.ActualHeight : SystemParameters.PrimaryScreenHeight;
        BackgroundImageLayer.Width = w;
        BackgroundImageLayer.Height = h;
    }

    private void ApplyBoardBackground(BoardBackground bg)
    {
        var brush = BoardBackgroundHelper.CreateVectorBrush(bg);
        if (brush is DrawingBrush db)
        {
            var clone = db.Clone();
            clone.Transform = new MatrixTransform(_boardMatrix);
            BackgroundLayer.Background = clone;
        }
        else
        {
            BackgroundLayer.Background = brush;
        }
        RootGrid.Background = bg.IsDark()
            ? new SolidColorBrush(BoardBackgroundHelper.BlackBgColor)
            : new SolidColorBrush(BoardBackgroundHelper.WhiteBgColor);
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
            if (shape.IsDashed)
                path.StrokeDashArray = [4, 3];
            ShapesAndImagesCanvas.Children.Add(path);
        }
    }

    private void RebuildTextBoxes()
    {
        TextOverlayCanvas.Children.Clear();
        foreach (var textData in CurrentPage.Texts)
            AddTextControlToCanvas(textData, focus: false);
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
        if (focus) ctrl.FocusEditor();
    }

    private void UpdatePageCounter()
    {
        PageCounterText.Text = $"{_currentPageIndex + 1} / {_pages.Count}";
    }

    private void PrevPageBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPageIndex > 0) LoadPage(_currentPageIndex - 1);
    }

    private void NextPageBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_currentPageIndex < _pages.Count - 1) LoadPage(_currentPageIndex + 1);
    }

    private void AddPageBtn_Click(object sender, RoutedEventArgs e)
    {
        var newPage = new BoardPage { Background = CurrentPage.Background };
        _pages.Insert(_currentPageIndex + 1, newPage);
        LoadPage(_currentPageIndex + 1);
    }

    private void DuplicatePageBtn_Click(object sender, RoutedEventArgs e)
    {
        var clone = CurrentPage.ClonePage();
        _pages.Insert(_currentPageIndex + 1, clone);
        LoadPage(_currentPageIndex + 1);
    }

    private void BgChip_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is string tag && Enum.TryParse<BoardBackground>(tag, out var bg))
        {
            CurrentPage.Background = bg;
            ApplyBoardBackground(bg);

            if (bg.IsDark() && _currentColor == Color.FromRgb(17, 24, 39))
                SelectColor(Colors.White);
            else if (!bg.IsDark() && _currentColor == Colors.White)
                SelectColor(Color.FromRgb(17, 24, 39));
        }
    }

    #endregion

    #region Floating Card Controller (Pens | Kits | Smart)

    private void SetActiveTool(ToolType tool)
    {
        _currentTool = tool;

        bool isPen = tool is ToolType.PenFountain or ToolType.PenFineliner or ToolType.PenMarker
            or ToolType.PenChalk or ToolType.PenPencil or ToolType.PenDashed or ToolType.PenVanishing;
        bool isEraser = tool is ToolType.EraserStroke or ToolType.EraserPoint;
        bool isLaser = tool is ToolType.LaserRed or ToolType.LaserBlue;

        if (isPen) _activePenStyle = tool;
        if (isEraser) _activeEraserStyle = tool;
        if (isLaser) _activeLaserStyle = tool;

        UpdateToolTileVisuals();
        UpdateDynamicContextRow();
        ApplyInkAttributes();

        BoardInkCanvas.EditingMode = tool switch
        {
            ToolType.EraserStroke => InkCanvasEditingMode.EraseByStroke,
            ToolType.EraserPoint => InkCanvasEditingMode.EraseByPoint,
            ToolType.Select => InkCanvasEditingMode.Select,
            _ when isPen || tool == ToolType.Highlighter => InkCanvasEditingMode.Ink,
            _ => InkCanvasEditingMode.None
        };

        BoardInkCanvas.IsHitTestVisible = BoardInkCanvas.EditingMode != InkCanvasEditingMode.None;
        TextOverlayCanvas.IsHitTestVisible = tool is ToolType.Text or ToolType.StickyNote or ToolType.Select || BoardInkCanvas.EditingMode == InkCanvasEditingMode.Ink;
        if (tool != ToolType.Select) LassoActionsPill.Visibility = Visibility.Collapsed;
    }

    private void UpdateToolTileVisuals()
    {
        if (!IsInitialized) return;

        var activeBg = new SolidColorBrush(Color.FromRgb(40, 53, 77));   // #28354D
        var activeBorder = new SolidColorBrush(Color.FromRgb(79, 139, 255)); // #4F8BFF
        var activeText = new SolidColorBrush(Color.FromRgb(245, 242, 235));
        var mutedBrush = new SolidColorBrush(Color.FromRgb(166, 176, 194));

        Button[] penBtns =
        [
            ToolTechnicalBtn, ToolFountainBtn, ToolChalkBtn, ToolPencilBtn,
            ToolMarkerBtn, ToolDashedBtn, ToolHighlightBtn, ToolVanishBtn
        ];
        foreach (var btn in penBtns)
        {
            if (btn == null) continue;
            bool isActive = Enum.TryParse<ToolType>(btn.Tag?.ToString(), out var t) && t == _currentTool;
            btn.Background = isActive ? activeBg : Brushes.Transparent;
            btn.BorderBrush = isActive ? activeBorder : Brushes.Transparent;
            if (btn.Content is StackPanel sp)
            {
                if (sp.Children[0] is Path p) p.Stroke = isActive ? activeBorder : mutedBrush;
                if (sp.Children[1] is TextBlock tb) tb.Foreground = isActive ? activeText : mutedBrush;
            }
        }

        Button[] utilBtns =
        [
            UtilEraserStrokeBtn, UtilEraserPointBtn, UtilLaserRedBtn,
            UtilLaserBlueBtn, UtilLassoBtn, UtilHandBtn
        ];
        foreach (var btn in utilBtns)
        {
            if (btn == null) continue;
            bool isActive = Enum.TryParse<ToolType>(btn.Tag?.ToString(), out var t) && t == _currentTool;
            btn.Background = isActive ? activeBg : Brushes.Transparent;
            btn.BorderBrush = isActive ? activeBorder : Brushes.Transparent;
            if (btn.Content is Path p) p.Stroke = isActive ? activeBorder : mutedBrush;
        }

        if (FooterHandBtn != null && FooterHandIcon != null)
        {
            bool handActive = _currentTool == ToolType.Hand;
            FooterHandBtn.Background = handActive ? activeBg : new SolidColorBrush(Color.FromRgb(20, 23, 29));
            FooterHandBtn.BorderBrush = handActive ? activeBorder : Brushes.Transparent;
            FooterHandIcon.Stroke = handActive ? activeBorder : mutedBrush;
        }
    }

    private void UpdateDynamicContextRow()
    {
        if (!IsInitialized) return;
        if (_currentTool == ToolType.PenDashed)
        {
            NibAngleRow.Visibility = Visibility.Collapsed;
            DashStyleRow.Visibility = Visibility.Visible;
            VanishFadeRow.Visibility = Visibility.Collapsed;
        }
        else if (_currentTool == ToolType.PenVanishing)
        {
            NibAngleRow.Visibility = Visibility.Collapsed;
            DashStyleRow.Visibility = Visibility.Collapsed;
            VanishFadeRow.Visibility = Visibility.Visible;
        }
        else
        {
            NibAngleRow.Visibility = Visibility.Visible;
            DashStyleRow.Visibility = Visibility.Collapsed;
            VanishFadeRow.Visibility = Visibility.Collapsed;
        }
    }

    private void OrbToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _isOrbOpen = !_isOrbOpen;
        FloatingToolCard.Visibility = _isOrbOpen ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OrbTabBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tab) return;
        _activeOrbTab = tab;

        PensTabPane.Visibility = tab == "pens" ? Visibility.Visible : Visibility.Collapsed;
        KitsTabPane.Visibility = tab == "kits" ? Visibility.Visible : Visibility.Collapsed;
        SmartTabPane.Visibility = tab == "smart" ? Visibility.Visible : Visibility.Collapsed;

        var activeBg = new SolidColorBrush(Color.FromRgb(40, 53, 77));
        var activeFg = new SolidColorBrush(Color.FromRgb(79, 139, 255));
        var mutedFg = new SolidColorBrush(Color.FromRgb(166, 176, 194));

        TabPensBtn.Background = tab == "pens" ? activeBg : Brushes.Transparent;
        TabPensBtn.Foreground = tab == "pens" ? activeFg : mutedFg;
        TabKitsBtn.Background = tab == "kits" ? activeBg : Brushes.Transparent;
        TabKitsBtn.Foreground = tab == "kits" ? activeFg : mutedFg;
        TabSmartBtn.Background = tab == "smart" ? activeBg : Brushes.Transparent;
        TabSmartBtn.Foreground = tab == "smart" ? activeFg : mutedFg;
    }

    private void PenGridBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && Enum.TryParse<ToolType>(btn.Tag?.ToString(), out var tool))
            SetActiveTool(tool);
    }

    private void FooterHandBtn_Click(object sender, RoutedEventArgs e)
    {
        SetActiveTool(_currentTool == ToolType.Hand ? _activePenStyle : ToolType.Hand);
    }

    private void StreamlineSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _streamlineSmoothness = e.NewValue;
        if (StreamlineValueText != null)
            StreamlineValueText.Text = $"{Math.Round(_streamlineSmoothness)}%";
    }

    private void NibAngleSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _nibAngleDeg = e.NewValue;
        if (NibAngleValueText != null)
            NibAngleValueText.Text = $"{Math.Round(_nibAngleDeg)}°";
        if (IsLoaded) ApplyInkAttributes();
    }

    private void DashPatternBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string pattern) return;
        _dashPattern = pattern;
        var activeBg = new SolidColorBrush(Color.FromRgb(40, 53, 77));
        var activeFg = new SolidColorBrush(Color.FromRgb(79, 139, 255));
        var idleBg = new SolidColorBrush(Color.FromRgb(30, 33, 40));
        var idleFg = new SolidColorBrush(Color.FromRgb(166, 176, 194));

        DashPatternBtn.Background = pattern == "dashed" ? activeBg : idleBg;
        DashPatternBtn.Foreground = pattern == "dashed" ? activeFg : idleFg;
        DotPatternBtn.Background = pattern == "dotted" ? activeBg : idleBg;
        DotPatternBtn.Foreground = pattern == "dotted" ? activeFg : idleFg;
    }

    private void VanishQuickBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && double.TryParse(btn.Tag?.ToString(), out double sec))
            VanishFadeSlider.Value = sec;
    }

    private void VanishFadeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _vanishFadeSeconds = e.NewValue;
        if (VanishFadeValueText != null)
            VanishFadeValueText.Text = $"{Math.Round(_vanishFadeSeconds)}s";
    }

    private void CardDragHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _isDraggingOrb = true;
        _orbDragStart = e.GetPosition(RootGrid);
        CardDragHandle.CaptureMouse();
        e.Handled = true;
    }

    private void CardDragHandle_MouseMove(object sender, MouseEventArgs e)
    {
        if (!_isDraggingOrb) return;
        var cur = e.GetPosition(RootGrid);
        double dx = cur.X - _orbDragStart.X;
        double dy = cur.Y - _orbDragStart.Y;
        _orbDragStart = cur;

        double maxLeft = -(RootGrid.ActualWidth - FloatingOrbDock.ActualWidth - 48);
        double maxUp = -(RootGrid.ActualHeight - FloatingOrbDock.ActualHeight - 50);
        _orbOffsetX = Math.Clamp(_orbOffsetX + dx, Math.Min(0, maxLeft), 0);
        _orbOffsetY = Math.Clamp(_orbOffsetY + dy, Math.Min(0, maxUp), 0);

        OrbDragTransform.X = _orbOffsetX;
        OrbDragTransform.Y = _orbOffsetY;
    }

    private void CardDragHandle_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isDraggingOrb) return;
        _isDraggingOrb = false;
        CardDragHandle.ReleaseMouseCapture();
    }

    private void KitSubtabBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string kit) return;
        _activeKit = kit;
        GeoSubPane.Visibility = kit == "geometry" ? Visibility.Visible : Visibility.Collapsed;
        ChemSubPane.Visibility = kit == "chemistry" ? Visibility.Visible : Visibility.Collapsed;

        var activeBg = new SolidColorBrush(Color.FromRgb(40, 53, 77));
        var activeFg = new SolidColorBrush(Color.FromRgb(79, 139, 255));
        var mutedFg = new SolidColorBrush(Color.FromRgb(166, 176, 194));

        KitGeoBtn.Background = kit == "geometry" ? activeBg : Brushes.Transparent;
        KitGeoBtn.Foreground = kit == "geometry" ? activeFg : mutedFg;
        KitChemBtn.Background = kit == "chemistry" ? activeBg : Brushes.Transparent;
        KitChemBtn.Foreground = kit == "chemistry" ? activeFg : mutedFg;
    }

    private void GeoToolBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string geo) return;
        switch (geo)
        {
            case "ruler": ToggleRuler(); break;
            case "protractor": ToggleProtractor(); break;
            case "compass": ToggleCompass(); break;
            case "axes": PlaceAxesCentered(); break;
        }
    }

    private void PlaceAxesCentered()
    {
        Matrix inv = _boardMatrix;
        inv.Invert();
        Point center = inv.Transform(new Point(BoardViewport.ActualWidth / 2, BoardViewport.ActualHeight / 2));
        var shape = new BoardShapeData
        {
            ShapeType = ToolType.ShapeAxes,
            Start = new Point(center.X - 220, center.Y - 160),
            End = new Point(center.X + 220, center.Y + 160),
            Color = CurrentPage.Background.IsDark() ? Colors.White : Color.FromRgb(17, 24, 39),
            StrokeWidth = Math.Max(2.5, _strokeThickness)
        };
        CurrentPage.Shapes.Add(shape);
        CurrentPage.RecordCommand(new ShapeAddedCommand(shape));
        RebuildShapesAndImages();
        ShowToast("Axes placed on board");
    }

    private void InitChemistryKit()
    {
        ChemConditionsPanel.Children.Clear();
        foreach (var (label, ascii) in ChemistryService.ReactionConditions)
        {
            var cond = label;
            var btn = new Button
            {
                Content = label,
                Background = new SolidColorBrush(Color.FromRgb(20, 23, 29)),
                Foreground = new SolidColorBrush(Color.FromRgb(245, 242, 235)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(46, 52, 64)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(7, 3, 7, 3),
                Margin = new Thickness(0, 0, 4, 4),
                FontSize = 11,
                Cursor = Cursors.Hand
            };
            btn.Click += (_, _) => PlaceChemFormulaCentered(cond);
            ChemConditionsPanel.Children.Add(btn);
        }
        RebuildChemStencilGrid();
    }

    private void ChemGroupBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string grp) return;
        _activeChemGroup = grp;

        var activeBg = new SolidColorBrush(Color.FromRgb(40, 53, 77));
        var activeFg = new SolidColorBrush(Color.FromRgb(79, 139, 255));
        var idleBg = new SolidColorBrush(Color.FromRgb(20, 23, 29));
        var idleFg = new SolidColorBrush(Color.FromRgb(166, 176, 194));

        ChemTabRingsBtn.Background = grp == "organic" ? activeBg : idleBg;
        ChemTabRingsBtn.Foreground = grp == "organic" ? activeFg : idleFg;
        ChemTabArrowsBtn.Background = grp == "arrows" ? activeBg : idleBg;
        ChemTabArrowsBtn.Foreground = grp == "arrows" ? activeFg : idleFg;
        ChemTabLabBtn.Background = grp == "lab" ? activeBg : idleBg;
        ChemTabLabBtn.Foreground = grp == "lab" ? activeFg : idleFg;
        ChemTabVseprBtn.Background = grp == "vsepr" ? activeBg : idleBg;
        ChemTabVseprBtn.Foreground = grp == "vsepr" ? activeFg : idleFg;

        RebuildChemStencilGrid();
    }

    private void RebuildChemStencilGrid()
    {
        if (ChemStencilGrid == null) return;
        ChemStencilGrid.Children.Clear();
        foreach (var stencil in ChemistryService.Stencils.Where(s => s.Category == _activeChemGroup))
        {
            var st = stencil;
            var btn = new Button
            {
                Content = st.Label,
                Background = new SolidColorBrush(Color.FromRgb(20, 23, 29)),
                Foreground = new SolidColorBrush(Color.FromRgb(245, 242, 235)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(46, 52, 64)),
                BorderThickness = new Thickness(1),
                Padding = new Thickness(6, 7, 6, 7),
                Margin = new Thickness(2),
                FontSize = 11,
                Cursor = Cursors.Hand
            };
            btn.Click += (_, _) =>
            {
                Color inkColor = CurrentPage.Background.IsDark() ? Colors.White : Color.FromRgb(17, 24, 39);
                var (png, w, h) = ChemistryService.RenderStencilPng(st.Id, inkColor);
                PlaceBoardImageCentered(png, w, h);
            };
            ChemStencilGrid.Children.Add(btn);
        }
    }

    private void ChemFormulaInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (ChemFormulaPreview == null) return;
        ChemFormulaPreview.Text = ChemistryService.FormatFormulaUnicode(ChemFormulaInput.Text);
    }

    private void PlaceFormulaBtn_Click(object sender, RoutedEventArgs e)
    {
        string raw = (ChemFormulaInput.Text ?? string.Empty).Trim();
        if (!string.IsNullOrEmpty(raw))
            PlaceChemFormulaCentered(raw);
    }

    private void PlaceChemFormulaCentered(string rawFormula)
    {
        Color inkColor = CurrentPage.Background.IsDark() ? Colors.White : Color.FromRgb(17, 24, 39);
        var (png, w, h) = ChemistryService.RenderFormulaPng(rawFormula, inkColor, CurrentPage.Background.IsDark());
        if (png.Length > 0)
            PlaceBoardImageCentered(png, w, h);
    }

    private void OpenPeriodicBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new PeriodicTableWindow { Owner = this };
        if (dlg.ShowDialog() == true && dlg.SelectedElementToPlace != null)
        {
            var (png, w, h) = ChemistryService.RenderElementBadgePng(dlg.SelectedElementToPlace);
            PlaceBoardImageCentered(png, w, h);
        }
    }

    private void PlaceBoardImageCentered(byte[] pngBytes, double w, double h)
    {
        Matrix inv = _boardMatrix;
        inv.Invert();
        Point center = inv.Transform(new Point(BoardViewport.ActualWidth / 2, BoardViewport.ActualHeight / 2));
        var img = new BoardImageData
        {
            PngBytes = pngBytes,
            X = SnapCoord(center.X - w / 2),
            Y = SnapCoord(center.Y - h / 2),
            Width = w,
            Height = h
        };
        CurrentPage.Images.Add(img);
        CurrentPage.RecordCommand(new ImageAddedCommand(img));
        RebuildShapesAndImages();
    }

    private void SmartHelpBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string tag) return;
        TextBlock target = tag switch
        {
            "quickshape" => QuickShapeHelpText,
            "vanish" => VanishSlidesHelpText,
            "smartink" => SmartInkHelpText,
            _ => StickyGridHelpText
        };
        target.Visibility = target.Visibility == Visibility.Visible ? Visibility.Collapsed : Visibility.Visible;
    }

    private void SmartToggle_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not ToggleButton tb || tb.Tag is not string tag) return;
        bool on = tb.IsChecked == true;
        switch (tag)
        {
            case "quickshape":
                _quickShapeEnabled = on;
                break;
            case "vanish":
                _vanishSlidesEnabled = on;
                break;
            case "smartink":
                _smartInkMode = on;
                SmartInkBtn.IsChecked = on;
                if (!on) SmartInkChip.Visibility = Visibility.Collapsed;
                break;
            case "stickygrid":
                _stickyGridEnabled = on;
                if (on && CurrentPage.Background != BoardBackground.DottedGrid)
                {
                    CurrentPage.Background = BoardBackground.DottedGrid;
                    ApplyBoardBackground(BoardBackground.DottedGrid);
                }
                break;
        }
    }

    private void OcrLangBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string code) return;
        _smartInkService.SelectedLanguageCode = code;

        var activeBg = new SolidColorBrush(Color.FromRgb(40, 53, 77));
        var activeFg = new SolidColorBrush(Color.FromRgb(79, 139, 255));
        var idleBg = new SolidColorBrush(Color.FromRgb(30, 33, 40));
        var idleFg = new SolidColorBrush(Color.FromRgb(166, 176, 194));

        OcrEnBtn.Background = code == "en-US" ? activeBg : idleBg;
        OcrEnBtn.Foreground = code == "en-US" ? activeFg : idleFg;
        OcrMlBtn.Background = code == "ml-IN" ? activeBg : idleBg;
        OcrMlBtn.Foreground = code == "ml-IN" ? activeFg : idleFg;
        OcrArBtn.Background = code == "ar-SA" ? activeBg : idleBg;
        OcrArBtn.Foreground = code == "ar-SA" ? activeFg : idleFg;
    }

    private void DropStickyNoteBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string hex) return;
        var color = (Color)ColorConverter.ConvertFromString(hex);
        PlaceStickyNoteCentered(color);
    }

    private double SnapCoord(double v) => _stickyGridEnabled ? Math.Round(v / 28.0) * 28.0 : v;

    private void PlaceStickyNoteCentered(Color bg)
    {
        Matrix inv = _boardMatrix;
        inv.Invert();
        Point center = inv.Transform(new Point(BoardViewport.ActualWidth / 2, BoardViewport.ActualHeight / 2));
        var data = new BoardTextData
        {
            Text = "Note...",
            X = SnapCoord(center.X - 130),
            Y = SnapCoord(center.Y - 90),
            Width = 260,
            Height = 180,
            FontSize = 22,
            Color = Color.FromRgb(17, 24, 39),
            IsStickyNote = true,
            StickyBackground = bg
        };
        CurrentPage.Texts.Add(data);
        CurrentPage.RecordCommand(new TextAddedCommand(data));
        AddTextControlToCanvas(data, focus: true);
    }

    #endregion

    private void CustomColorBtn_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new ColorPickerWindow(_currentColor) { Owner = this };
        if (dlg.ShowDialog() == true)
            SelectColor(dlg.SelectedColor);
    }

    private void ThicknessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        _strokeThickness = e.NewValue;
        if (ThicknessPreviewDot != null)
        {
            double dotSize = Math.Clamp(_strokeThickness * 0.65, 5, 18);
            ThicknessPreviewDot.Width = dotSize;
            ThicknessPreviewDot.Height = dotSize;
        }
        if (ThicknessValueText != null)
            ThicknessValueText.Text = $"{Math.Round(_strokeThickness)}px";
        if (OrbToggleBtn != null)
            OrbToggleBtn.Tag = $"{Math.Round(_strokeThickness)}";
        if (IsLoaded) ApplyInkAttributes();
    }

    private void UndoBtn_Click(object sender, RoutedEventArgs e)
    {
        _suppressStrokeEvents = true;
        bool changed = CurrentPage.Undo();
        _suppressStrokeEvents = false;
        if (changed) { RebuildShapesAndImages(); RebuildTextBoxes(); }
    }

    private void RedoBtn_Click(object sender, RoutedEventArgs e)
    {
        _suppressStrokeEvents = true;
        bool changed = CurrentPage.Redo();
        _suppressStrokeEvents = false;
        if (changed) { RebuildShapesAndImages(); RebuildTextBoxes(); }
    }

    private void ClearBtn_Click(object sender, RoutedEventArgs e)
    {
        if (CurrentPage.Strokes.Count == 0 && CurrentPage.Shapes.Count == 0 &&
            CurrentPage.Texts.Count == 0 && CurrentPage.Images.Count == 0 &&
            CurrentPage.BackgroundImageBytes == null)
            return;

        var cmd = new ClearBoardCommand(
            CurrentPage.Strokes.ToList(),
            CurrentPage.Shapes.ToList(),
            CurrentPage.Texts.ToList(),
            CurrentPage.Images.ToList(),
            CurrentPage.BackgroundImageBytes);

        _suppressStrokeEvents = true;
        cmd.Redo(CurrentPage);
        _suppressStrokeEvents = false;
        CurrentPage.RecordCommand(cmd);
        LoadPage(_currentPageIndex);
    }

    #region Ink Events, Ruler Snapping, Vanishing Ink & Highlighter Snap

    private void BoardInkCanvas_StrokeCollected(object sender, InkCanvasStrokeCollectedEventArgs e)
    {
        if (_suppressStrokeEvents) return;
        _isInkingNow = false;
        _quickShapeHoldTimer.Stop();

        var activeStroke = e.Stroke;

        // 0. StreamLine Smoothing
        if (_streamlineSmoothness > 0 && activeStroke.StylusPoints.Count >= 4)
        {
            activeStroke = ApplyStreamlineSmoothing(activeStroke, _streamlineSmoothness / 100.0);
            _suppressStrokeEvents = true;
            CurrentPage.Strokes.Remove(e.Stroke);
            CurrentPage.Strokes.Add(activeStroke);
            _suppressStrokeEvents = false;
        }

        // 1. Dashed / Dotted Pen post-process
        if (_currentTool == ToolType.PenDashed)
        {
            var dashed = BuildDashedStroke(activeStroke, _dashPattern == "dotted");
            _suppressStrokeEvents = true;
            CurrentPage.Strokes.Remove(activeStroke);
            foreach (var seg in dashed)
            {
                CurrentPage.Strokes.Add(seg);
                CurrentPage.RecordCommand(new StrokeAddedCommand(seg));
            }
            _suppressStrokeEvents = false;
            return;
        }

        // 2. Ruler edge-snapping
        if (_rulerVisual != null && _currentTool != ToolType.Highlighter)
        {
            var snapped = TrySnapStrokeToRuler(activeStroke);
            if (snapped != null)
            {
                _suppressStrokeEvents = true;
                CurrentPage.Strokes.Remove(activeStroke);
                CurrentPage.Strokes.Add(snapped);
                _suppressStrokeEvents = false;
                CurrentPage.RecordCommand(new StrokeAddedCommand(snapped));
                return;
            }
        }

        // 3. Highlighter straight-line snap
        if (_currentTool == ToolType.Highlighter && _highlighterSnap)
        {
            var straightened = TryStraightenHighlighterStroke(activeStroke);
            if (straightened != null)
            {
                _suppressStrokeEvents = true;
                CurrentPage.Strokes.Remove(activeStroke);
                CurrentPage.Strokes.Add(straightened);
                _suppressStrokeEvents = false;
                CurrentPage.RecordCommand(new StrokeAddedCommand(straightened));
                return;
            }
        }

        // 4. QuickShape 450ms hold-to-snap
        if (_quickShapeEnabled && _quickShapeHeldLongEnough && _currentTool != ToolType.Highlighter && _currentTool != ToolType.PenVanishing)
        {
            _quickShapeHeldLongEnough = false;
            var pts = activeStroke.StylusPoints.Select(sp => sp.ToPoint()).ToList();
            var recognized = ShapeRecognizer.RecognizeShape(pts);
            if (recognized != null)
            {
                var shape = new BoardShapeData
                {
                    ShapeType = recognized.ShapeType,
                    Start = recognized.Start,
                    End = recognized.End,
                    Color = activeStroke.DrawingAttributes.Color,
                    StrokeWidth = Math.Max(2.5, _strokeThickness)
                };
                _suppressStrokeEvents = true;
                CurrentPage.Strokes.Remove(activeStroke);
                _suppressStrokeEvents = false;
                CurrentPage.Shapes.Add(shape);
                CurrentPage.RecordCommand(new ShapeAddedCommand(shape));
                RebuildShapesAndImages();
                return;
            }
        }
        _quickShapeHeldLongEnough = false;

        CurrentPage.RecordCommand(new StrokeAddedCommand(activeStroke));

        // 5. Vanishing Ink or Auto-Vanish on Slides (3s laser ink)
        bool isSlide = !string.IsNullOrEmpty(CurrentPage.PdfSessionId) || CurrentPage.BackgroundImageBytes != null;
        if (_currentTool == ToolType.PenVanishing)
        {
            _vanishingStrokes.Add((activeStroke, CurrentPage, DateTime.UtcNow, _vanishFadeSeconds));
            if (!_vanishTimer.IsEnabled) _vanishTimer.Start();
            return;
        }
        if (_vanishSlidesEnabled && isSlide)
        {
            _vanishingStrokes.Add((activeStroke, CurrentPage, DateTime.UtcNow, 3.0));
            if (!_vanishTimer.IsEnabled) _vanishTimer.Start();
            return;
        }

        if (_smartInkMode && _currentTool != ToolType.Highlighter)
            SmartInkChip.Visibility = Visibility.Visible;
    }

    private static Stroke ApplyStreamlineSmoothing(Stroke src, double factor)
    {
        var pts = src.StylusPoints;
        if (pts.Count < 4) return src;
        double alpha = Math.Clamp(1.0 - factor * 0.65, 0.25, 1.0);
        var smoothed = new StylusPointCollection { pts[0] };
        double sx = pts[0].X, sy = pts[0].Y;
        for (int i = 1; i < pts.Count - 1; i++)
        {
            sx += (pts[i].X - sx) * alpha;
            sy += (pts[i].Y - sy) * alpha;
            smoothed.Add(new StylusPoint(sx, sy, pts[i].PressureFactor));
        }
        smoothed.Add(pts[^1]);
        return new Stroke(smoothed, src.DrawingAttributes.Clone());
    }

    private void VanishTimer_Tick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        for (int i = _vanishingStrokes.Count - 1; i >= 0; i--)
        {
            var (stroke, page, created, fadeSec) = _vanishingStrokes[i];
            double age = (now - created).TotalSeconds;
            double fadeStart = Math.Max(0.5, fadeSec * 0.65);
            if (age >= fadeSec)
            {
                _suppressStrokeEvents = true;
                page.Strokes.Remove(stroke);
                _suppressStrokeEvents = false;
                _vanishingStrokes.RemoveAt(i);
            }
            else if (age > fadeStart)
            {
                byte alpha = (byte)Math.Clamp((1.0 - (age - fadeStart) / Math.Max(0.3, fadeSec - fadeStart)) * 255, 10, 255);
                var c = stroke.DrawingAttributes.Color;
                stroke.DrawingAttributes.Color = Color.FromArgb(alpha, c.R, c.G, c.B);
            }
        }
        if (_vanishingStrokes.Count == 0) _vanishTimer.Stop();
    }

    private static List<Stroke> BuildDashedStroke(Stroke src, bool dotted = false)
    {
        var result = new List<Stroke>();
        var pts = src.StylusPoints;
        if (pts.Count < 2) { result.Add(src); return result; }

        double dashLen = dotted ? Math.Max(4, src.DrawingAttributes.Width * 0.9) : Math.Max(14, src.DrawingAttributes.Width * 3.2);
        double gapLen = dotted ? Math.Max(10, src.DrawingAttributes.Width * 2.2) : dashLen * 0.75;
        bool drawing = true;
        double accum = 0;
        var cur = new StylusPointCollection { pts[0] };

        for (int i = 1; i < pts.Count; i++)
        {
            double dx = pts[i].X - pts[i - 1].X;
            double dy = pts[i].Y - pts[i - 1].Y;
            accum += Math.Sqrt(dx * dx + dy * dy);
            if (drawing)
            {
                cur.Add(pts[i]);
                if (accum >= dashLen)
                {
                    result.Add(new Stroke(cur, src.DrawingAttributes.Clone()));
                    cur = new StylusPointCollection();
                    drawing = false;
                    accum = 0;
                }
            }
            else if (accum >= gapLen)
            {
                drawing = true;
                accum = 0;
                cur = new StylusPointCollection { pts[i] };
            }
        }
        if (drawing && cur.Count >= 2)
            result.Add(new Stroke(cur, src.DrawingAttributes.Clone()));
        return result.Count > 0 ? result : [src];
    }

    private static Stroke? TryStraightenHighlighterStroke(Stroke stroke)
    {
        var pts = stroke.StylusPoints;
        if (pts.Count < 5) return null;
        var p0 = pts[0].ToPoint();
        var p1 = pts[^1].ToPoint();
        double len = (p1 - p0).Length;
        if (len < 40) return null;

        double maxDev = 0;
        foreach (var sp in pts)
        {
            double dev = DistancePointToSegment(sp.ToPoint(), p0, p1);
            if (dev > maxDev) maxDev = dev;
        }
        if (maxDev > Math.Max(18, len * 0.08)) return null;

        var linePts = new StylusPointCollection
        {
            new StylusPoint(p0.X, p0.Y),
            new StylusPoint(p1.X, p1.Y)
        };
        return new Stroke(linePts, stroke.DrawingAttributes.Clone());
    }

    private Stroke? TrySnapStrokeToRuler(Stroke stroke)
    {
        if (_rulerVisual == null || stroke.StylusPoints.Count < 2) return null;
        double rad = _rulerAngle * Math.PI / 180.0;
        double cos = Math.Cos(rad), sin = Math.Sin(rad);
        double cx = _rulerX + 260, cy = _rulerY + 34;

        var pStart = stroke.StylusPoints[0].ToPoint();
        var pEnd = stroke.StylusPoints[^1].ToPoint();

        Point ToLocal(Point p) => new((p.X - cx) * cos + (p.Y - cy) * sin, -(p.X - cx) * sin + (p.Y - cy) * cos);
        Point ToWorld(Point l) => new(cx + l.X * cos - l.Y * sin, cy + l.X * sin + l.Y * cos);

        var l0 = ToLocal(pStart);
        var l1 = ToLocal(pEnd);
        if (Math.Abs(l0.X) > 290 || Math.Abs(l1.X) > 290) return null;

        double edgeY = Math.Abs(l0.Y + 34) < Math.Abs(l0.Y - 34) ? -36 : 36;
        if (Math.Abs(l0.Y - edgeY) > 28 && Math.Abs(l1.Y - edgeY) > 28) return null;

        var w0 = ToWorld(new Point(l0.X, edgeY));
        var w1 = ToWorld(new Point(l1.X, edgeY));
        return new Stroke(new StylusPointCollection { new StylusPoint(w0.X, w0.Y), new StylusPoint(w1.X, w1.Y) }, stroke.DrawingAttributes.Clone());
    }

    private static double DistancePointToSegment(Point p, Point a, Point b)
    {
        Vector ab = b - a;
        double lenSq = ab.LengthSquared;
        if (lenSq < 1e-6) return (p - a).Length;
        double t = Math.Clamp(((p.X - a.X) * ab.X + (p.Y - a.Y) * ab.Y) / lenSq, 0, 1);
        var proj = new Point(a.X + t * ab.X, a.Y + t * ab.Y);
        return (p - proj).Length;
    }

    private void BoardInkCanvas_StrokeErased(object sender, RoutedEventArgs e)
    {
        if (_suppressStrokeEvents) return;
        if (_pendingErasedStrokes.Count > 0)
        {
            CurrentPage.RecordCommand(new StrokesReplacedCommand(_pendingErasedStrokes.ToList(), []));
            _pendingErasedStrokes.Clear();
        }
    }

    private void BoardInkCanvas_SelectionChanged(object sender, EventArgs e)
    {
        LassoActionsPill.Visibility = BoardInkCanvas.GetSelectedStrokes().Count > 0
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void LassoPasteHereBtn_Click(object sender, RoutedEventArgs e)
    {
        var sel = BoardInkCanvas.GetSelectedStrokes();
        if (sel.Count == 0) return;
        var bounds = sel.GetBounds();
        Matrix inv = _boardMatrix;
        inv.Invert();
        Point center = inv.Transform(new Point(BoardViewport.ActualWidth / 2, BoardViewport.ActualHeight / 2));
        var m = new Matrix();
        m.Translate(center.X - (bounds.X + bounds.Width / 2), center.Y - (bounds.Y + bounds.Height / 2));

        var clones = new StrokeCollection();
        foreach (var s in sel)
        {
            var c = s.Clone();
            c.Transform(m, false);
            clones.Add(c);
        }
        _suppressStrokeEvents = true;
        foreach (var c in clones)
        {
            CurrentPage.Strokes.Add(c);
            CurrentPage.RecordCommand(new StrokeAddedCommand(c));
        }
        _suppressStrokeEvents = false;
        BoardInkCanvas.Select(clones);
    }

    private void LassoSnipPageBtn_Click(object sender, RoutedEventArgs e)
    {
        var sel = BoardInkCanvas.GetSelectedStrokes();
        if (sel.Count == 0) return;

        var newPage = new BoardPage { Background = CurrentPage.Background };
        foreach (var s in sel)
            newPage.Strokes.Add(s.Clone());

        _pages.Insert(_currentPageIndex + 1, newPage);
        LoadPage(_currentPageIndex + 1);
        ShowToast("Snipped selection to new page");
    }

    private async void SmartConvertChipBtn_Click(object sender, RoutedEventArgs e)
    {
        SmartInkChip.Visibility = Visibility.Collapsed;
        var target = CurrentPage.Strokes.ToList();
        if (target.Count > 0)
            await ConvertStrokesToSmartTextAsync(target);
    }

    private void SmartDismissChipBtn_Click(object sender, RoutedEventArgs e)
        => SmartInkChip.Visibility = Visibility.Collapsed;

    private async void LassoToTextBtn_Click(object sender, RoutedEventArgs e)
    {
        var sel = BoardInkCanvas.GetSelectedStrokes().ToList();
        if (sel.Count > 0) await ConvertStrokesToSmartTextAsync(sel);
    }

    private void LassoDuplicateBtn_Click(object sender, RoutedEventArgs e)
    {
        var sel = BoardInkCanvas.GetSelectedStrokes();
        if (sel.Count == 0) return;
        var clones = new StrokeCollection();
        var m = new Matrix();
        m.Translate(36, 36);
        foreach (var s in sel)
        {
            var c = s.Clone();
            c.Transform(m, false);
            clones.Add(c);
        }
        _suppressStrokeEvents = true;
        foreach (var c in clones)
        {
            CurrentPage.Strokes.Add(c);
            CurrentPage.RecordCommand(new StrokeAddedCommand(c));
        }
        _suppressStrokeEvents = false;
        BoardInkCanvas.Select(clones);
    }

    private void LassoRecolorBtn_Click(object sender, RoutedEventArgs e)
    {
        var sel = BoardInkCanvas.GetSelectedStrokes();
        if (sel.Count == 0) return;
        var dlg = new ColorPickerWindow(_currentColor) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            foreach (var s in sel)
                s.DrawingAttributes.Color = dlg.SelectedColor;
        }
    }

    private void LassoDeleteBtn_Click(object sender, RoutedEventArgs e)
    {
        var sel = BoardInkCanvas.GetSelectedStrokes().ToList();
        if (sel.Count == 0) return;
        _suppressStrokeEvents = true;
        foreach (var s in sel) CurrentPage.Strokes.Remove(s);
        _suppressStrokeEvents = false;
        CurrentPage.RecordCommand(new StrokesReplacedCommand(sel, []));
        LassoActionsPill.Visibility = Visibility.Collapsed;
    }

    #endregion

    #region Laser Pointer & Geometry Tools

    private void LaserTimer_Tick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        _laserPoints.RemoveAll(p => (now - p.Time).TotalMilliseconds > 550);
        LaserCanvas.Children.Clear();

        if (_laserPoints.Count < 2)
        {
            if (!_isLasering && _laserPoints.Count == 0) _laserTimer.Stop();
            return;
        }

        Color baseColor = _currentTool == ToolType.LaserBlue
            ? Color.FromRgb(56, 189, 248)
            : Color.FromRgb(239, 68, 68);

        for (int i = 1; i < _laserPoints.Count; i++)
        {
            double age = (now - _laserPoints[i].Time).TotalMilliseconds;
            double alpha = Math.Clamp(1.0 - age / 550.0, 0, 1);
            var line = new Line
            {
                X1 = _laserPoints[i - 1].Pt.X,
                Y1 = _laserPoints[i - 1].Pt.Y,
                X2 = _laserPoints[i].Pt.X,
                Y2 = _laserPoints[i].Pt.Y,
                Stroke = new SolidColorBrush(Color.FromArgb((byte)(alpha * 235), baseColor.R, baseColor.G, baseColor.B)),
                StrokeThickness = 6 * alpha + 2,
                StrokeStartLineCap = PenLineCap.Round,
                StrokeEndLineCap = PenLineCap.Round
            };
            LaserCanvas.Children.Add(line);
        }

        var tip = _laserPoints[^1].Pt;
        var dot = new Ellipse { Width = 14, Height = 14, Fill = Brushes.White, Stroke = new SolidColorBrush(baseColor), StrokeThickness = 3 };
        Canvas.SetLeft(dot, tip.X - 7);
        Canvas.SetTop(dot, tip.Y - 7);
        LaserCanvas.Children.Add(dot);
    }

    private void ToggleRuler()
    {
        if (_rulerVisual != null)
        {
            GeometryOverlayCanvas.Children.Remove(_rulerVisual);
            _rulerVisual = null;
        }
        else
        {
            _rulerVisual = CreateRulerVisual();
            GeometryOverlayCanvas.Children.Add(_rulerVisual);
        }
        UpdateGeometryTileVisuals();
    }

    private void ToggleProtractor()
    {
        if (_protractorVisual != null)
        {
            GeometryOverlayCanvas.Children.Remove(_protractorVisual);
            _protractorVisual = null;
        }
        else
        {
            _protractorVisual = CreateProtractorVisual();
            GeometryOverlayCanvas.Children.Add(_protractorVisual);
        }
        UpdateGeometryTileVisuals();
    }

    private void ToggleCompass()
    {
        if (_compassVisual != null)
        {
            GeometryOverlayCanvas.Children.Remove(_compassVisual);
            _compassVisual = null;
        }
        else
        {
            _compassVisual = CreateCompassVisual();
            GeometryOverlayCanvas.Children.Add(_compassVisual);
        }
        UpdateGeometryTileVisuals();
    }

    private void UpdateGeometryTileVisuals()
    {
        var activeBorder = new SolidColorBrush(Color.FromRgb(79, 139, 255));
        var idleBorder = new SolidColorBrush(Color.FromRgb(46, 52, 64));
        if (GeoRulerBtn != null) GeoRulerBtn.BorderBrush = _rulerVisual != null ? activeBorder : idleBorder;
        if (GeoProtractorBtn != null) GeoProtractorBtn.BorderBrush = _protractorVisual != null ? activeBorder : idleBorder;
        if (GeoCompassBtn != null) GeoCompassBtn.BorderBrush = _compassVisual != null ? activeBorder : idleBorder;
    }

    private Border CreateCompassVisual()
    {
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        var radiusLbl = new TextBlock
        {
            Text = $"r = {Math.Round(_compassRadius)}px",
            Foreground = new SolidColorBrush(Color.FromRgb(245, 242, 235)),
            FontSize = 11.5, FontWeight = FontWeights.SemiBold, HorizontalAlignment = HorizontalAlignment.Center
        };
        var slider = new Slider
        {
            Width = 140, Minimum = 40, Maximum = 320, Value = _compassRadius, Margin = new Thickness(0, 6, 0, 6)
        };
        slider.ValueChanged += (_, ev) =>
        {
            _compassRadius = ev.NewValue;
            radiusLbl.Text = $"r = {Math.Round(_compassRadius)}px";
        };
        var drawBtn = new Button
        {
            Content = "Draw Circle",
            Background = new SolidColorBrush(Color.FromRgb(79, 139, 255)),
            Foreground = Brushes.White, BorderThickness = new Thickness(0),
            Padding = new Thickness(10, 4, 10, 4), FontSize = 11, FontWeight = FontWeights.SemiBold, Cursor = Cursors.Hand
        };
        drawBtn.Click += (_, _) =>
        {
            double cx = _compassX + 90;
            double cy = _compassY + 55;
            var pts = new StylusPointCollection();
            for (int deg = 0; deg <= 360; deg += 4)
            {
                double rad = deg * Math.PI / 180.0;
                pts.Add(new StylusPoint(cx + _compassRadius * Math.Cos(rad), cy + _compassRadius * Math.Sin(rad)));
            }
            var da = BoardInkCanvas.DefaultDrawingAttributes.Clone();
            da.Color = _currentColor;
            var stroke = new Stroke(pts, da);
            _suppressStrokeEvents = true;
            CurrentPage.Strokes.Add(stroke);
            _suppressStrokeEvents = false;
            CurrentPage.RecordCommand(new StrokeAddedCommand(stroke));
        };
        stack.Children.Add(radiusLbl);
        stack.Children.Add(slider);
        stack.Children.Add(drawBtn);

        var border = new Border
        {
            Width = 180, Height = 110, CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.FromArgb(200, 30, 33, 40)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(79, 139, 255)),
            BorderThickness = new Thickness(1.5),
            Cursor = Cursors.SizeAll,
            Child = stack
        };
        Canvas.SetLeft(border, _compassX);
        Canvas.SetTop(border, _compassY);

        bool dragging = false;
        Point last = default;
        border.MouseLeftButtonDown += (_, e) => { dragging = true; last = e.GetPosition(GeometryOverlayCanvas); border.CaptureMouse(); e.Handled = true; };
        border.MouseMove += (_, e) =>
        {
            if (!dragging) return;
            var cur = e.GetPosition(GeometryOverlayCanvas);
            _compassX += cur.X - last.X;
            _compassY += cur.Y - last.Y;
            Canvas.SetLeft(border, _compassX);
            Canvas.SetTop(border, _compassY);
            last = cur;
        };
        border.MouseLeftButtonUp += (_, _) => { dragging = false; border.ReleaseMouseCapture(); };
        return border;
    }

    private Border CreateRulerVisual()
    {
        var grid = new Grid();
        var ticks = new Canvas();
        for (int x = 20; x <= 500; x += 20)
        {
            double h = x % 100 == 0 ? 18 : 10;
            ticks.Children.Add(new Line { X1 = x, Y1 = 0, X2 = x, Y2 = h, Stroke = new SolidColorBrush(Color.FromArgb(180, 245, 242, 235)), StrokeThickness = 1.2 });
        }
        grid.Children.Add(ticks);

        var rotBtn = new Thumb
        {
            Width = 22, Height = 22, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 10, 0), Cursor = Cursors.Hand, ToolTip = "Drag to rotate"
        };
        rotBtn.DragDelta += (_, e) =>
        {
            _rulerAngle = (_rulerAngle + (e.HorizontalChange + e.VerticalChange) * 0.4) % 360;
            _rulerVisual!.RenderTransform = new RotateTransform(_rulerAngle);
        };
        grid.Children.Add(rotBtn);

        var border = new Border
        {
            Width = 520, Height = 68, CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(170, 34, 38, 47)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(77, 139, 255)),
            BorderThickness = new Thickness(1.5),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(_rulerAngle),
            Cursor = Cursors.SizeAll,
            Child = grid
        };
        Canvas.SetLeft(border, _rulerX);
        Canvas.SetTop(border, _rulerY);

        bool dragging = false;
        Point last = default;
        border.MouseLeftButtonDown += (_, e) => { dragging = true; last = e.GetPosition(GeometryOverlayCanvas); border.CaptureMouse(); e.Handled = true; };
        border.MouseMove += (_, e) =>
        {
            if (!dragging) return;
            var cur = e.GetPosition(GeometryOverlayCanvas);
            _rulerX += cur.X - last.X;
            _rulerY += cur.Y - last.Y;
            Canvas.SetLeft(border, _rulerX);
            Canvas.SetTop(border, _rulerY);
            last = cur;
        };
        border.MouseLeftButtonUp += (_, _) => { dragging = false; border.ReleaseMouseCapture(); };
        return border;
    }

    private Border CreateProtractorVisual()
    {
        var grid = new Grid();
        grid.Children.Add(new TextBlock
        {
            Text = "180°", Foreground = new SolidColorBrush(Color.FromRgb(245, 242, 235)),
            FontSize = 13, FontWeight = FontWeights.SemiBold,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 10)
        });

        var rotBtn = new Thumb
        {
            Width = 22, Height = 22, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 12, 10), Cursor = Cursors.Hand, ToolTip = "Drag to rotate"
        };
        rotBtn.DragDelta += (_, e) =>
        {
            _protractorAngle = (_protractorAngle + (e.HorizontalChange + e.VerticalChange) * 0.4) % 360;
            _protractorVisual!.RenderTransform = new RotateTransform(_protractorAngle);
        };
        grid.Children.Add(rotBtn);

        var border = new Border
        {
            Width = 300, Height = 155,
            CornerRadius = new CornerRadius(150, 150, 10, 10),
            Background = new SolidColorBrush(Color.FromArgb(155, 34, 38, 47)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(77, 139, 255)),
            BorderThickness = new Thickness(1.5),
            RenderTransformOrigin = new Point(0.5, 1.0),
            RenderTransform = new RotateTransform(_protractorAngle),
            Cursor = Cursors.SizeAll,
            Child = grid
        };
        Canvas.SetLeft(border, _protractorX);
        Canvas.SetTop(border, _protractorY);

        bool dragging = false;
        Point last = default;
        border.MouseLeftButtonDown += (_, e) => { dragging = true; last = e.GetPosition(GeometryOverlayCanvas); border.CaptureMouse(); e.Handled = true; };
        border.MouseMove += (_, e) =>
        {
            if (!dragging) return;
            var cur = e.GetPosition(GeometryOverlayCanvas);
            _protractorX += cur.X - last.X;
            _protractorY += cur.Y - last.Y;
            Canvas.SetLeft(border, _protractorX);
            Canvas.SetTop(border, _protractorY);
            last = cur;
        };
        border.MouseLeftButtonUp += (_, _) => { dragging = false; border.ReleaseMouseCapture(); };
        return border;
    }

    #endregion

    #region Pan, Zoom, Shapes, Text, Multi-Touch & Palm Rejection

    private void BoardViewport_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        double factor = e.Delta > 0 ? 1.12 : 1.0 / 1.12;
        Point cursor = e.GetPosition(BoardViewport);
        ZoomAtPoint(factor, cursor);
        e.Handled = true;
    }

    private void ZoomAtPoint(double factor, Point viewportCenter)
    {
        double currentScale = _boardMatrix.M11;
        double targetScale = Math.Clamp(currentScale * factor, 0.2, 6.0);
        double actualFactor = targetScale / currentScale;

        _boardMatrix.ScaleAt(actualFactor, actualFactor, viewportCenter.X, viewportCenter.Y);
        ApplyBoardTransform();
    }

    private void ResetZoomTo100()
    {
        _boardMatrix = Matrix.Identity;
        ApplyBoardTransform();
    }

    private void ApplyBoardTransform()
    {
        BoardTransform.Matrix = _boardMatrix;
        string pct = $"{Math.Round(_boardMatrix.M11 * 100)}%";
        ZoomResetText.Text = pct;
        if (FooterZoomText != null) FooterZoomText.Text = pct;
        if (BackgroundLayer.Background is DrawingBrush db)
            db.Transform = new MatrixTransform(_boardMatrix);
    }

    private void ZoomResetBtn_Click(object sender, RoutedEventArgs e) => ResetZoomTo100();

    private void BoardViewport_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        // Track strokes before stroke/point eraser runs so Undo restores erased strokes
        if ((_currentTool == ToolType.EraserStroke || _currentTool == ToolType.EraserPoint) && e.LeftButton == MouseButtonState.Pressed)
            _pendingErasedStrokes.AddRange(CurrentPage.Strokes);

        if (BoardInkCanvas.EditingMode == InkCanvasEditingMode.Ink && e.LeftButton == MouseButtonState.Pressed)
        {
            _isInkingNow = true;
            _quickShapeHeldLongEnough = false;
            _lastInkMovePt = e.GetPosition(BoardViewport);
            if (_quickShapeEnabled)
            {
                _quickShapeHoldTimer.Stop();
                _quickShapeHoldTimer.Start();
            }
        }

        // Middle mouse, Space+Drag, or Hand tool pans the canvas
        if (e.MiddleButton == MouseButtonState.Pressed ||
            ((Keyboard.Modifiers & ModifierKeys.Alt) == ModifierKeys.Alt && e.LeftButton == MouseButtonState.Pressed) ||
            (_currentTool == ToolType.Hand && e.LeftButton == MouseButtonState.Pressed))
        {
            _isPanning = true;
            _lastPanPoint = e.GetPosition(BoardViewport);
            BoardViewport.CaptureMouse();
            e.Handled = true;
            return;
        }

        if (e.LeftButton != MouseButtonState.Pressed) return;

        // Laser Pointer
        if (_currentTool is ToolType.LaserRed or ToolType.LaserBlue)
        {
            _isLasering = true;
            _laserPoints.Add((e.GetPosition(BoardSurface), DateTime.UtcNow));
            if (!_laserTimer.IsEnabled) _laserTimer.Start();
            BoardViewport.CaptureMouse();
            e.Handled = true;
            return;
        }

        // Place Rich Text Box
        if (_currentTool == ToolType.Text)
        {
            if (FindParent<EditableTextBoxControl>(e.OriginalSource as DependencyObject) != null)
                return;

            Point pt = e.GetPosition(BoardSurface);
            var data = new BoardTextData
            {
                X = pt.X,
                Y = pt.Y,
                Width = 340,
                Height = 96,
                FontSize = 26,
                Color = CurrentPage.Background.IsDark() ? Colors.White : Color.FromRgb(17, 24, 39)
            };
            CurrentPage.Texts.Add(data);
            CurrentPage.RecordCommand(new TextAddedCommand(data));
            AddTextControlToCanvas(data, focus: true);
            SetActiveTool(_activePenStyle);
            e.Handled = true;
            return;
        }

        // Draw Vector Shapes
        if (_currentTool is ToolType.ShapeLine or ToolType.ShapeArrow or ToolType.ShapeDoubleArrow
            or ToolType.ShapeRect or ToolType.ShapeRoundedRect or ToolType.ShapeCircle
            or ToolType.ShapeTriangle or ToolType.ShapeStar or ToolType.ShapeAxes)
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
            LaserCanvas.Children.Add(_shapePreviewPath);
            BoardViewport.CaptureMouse();
            e.Handled = true;
        }
    }

    private void BoardViewport_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_isInkingNow && _quickShapeEnabled)
        {
            var pt = e.GetPosition(BoardViewport);
            if ((pt - _lastInkMovePt).Length > 4.0)
            {
                _lastInkMovePt = pt;
                _quickShapeHoldTimer.Stop();
                _quickShapeHoldTimer.Start();
            }
        }

        if (_isPanning)
        {
            Point current = e.GetPosition(BoardViewport);
            _boardMatrix.Translate(current.X - _lastPanPoint.X, current.Y - _lastPanPoint.Y);
            _lastPanPoint = current;
            ApplyBoardTransform();
            e.Handled = true;
            return;
        }

        if (_isLasering)
        {
            _laserPoints.Add((e.GetPosition(BoardSurface), DateTime.UtcNow));
            e.Handled = true;
            return;
        }

        if (_isDrawingShape && _shapePreviewPath != null)
        {
            Point end = e.GetPosition(BoardSurface);
            _shapePreviewPath.Data = BoardBackgroundHelper.BuildShapeGeometry(new BoardShapeData
            {
                ShapeType = _currentTool,
                Start = _shapeStart,
                End = end,
                Color = _currentColor,
                StrokeWidth = _strokeThickness
            });
            e.Handled = true;
        }
    }

    private void BoardViewport_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isPanning)
        {
            _isPanning = false;
            BoardViewport.ReleaseMouseCapture();
            e.Handled = true;
            return;
        }

        if (_isLasering)
        {
            _isLasering = false;
            BoardViewport.ReleaseMouseCapture();
            e.Handled = true;
            return;
        }

        if (_isDrawingShape && _shapePreviewPath != null)
        {
            _isDrawingShape = false;
            BoardViewport.ReleaseMouseCapture();
            LaserCanvas.Children.Remove(_shapePreviewPath);
            _shapePreviewPath = null;

            Point end = e.GetPosition(BoardSurface);
            if ((end - _shapeStart).Length > 8)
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

        _pendingErasedStrokes.Clear();
    }

    private void BoardViewport_PreviewStylusInRange(object sender, StylusEventArgs e)
    {
        _stylusActive = true;
        if (_savedInkMode != InkCanvasEditingMode.None)
            BoardInkCanvas.EditingMode = _savedInkMode;
    }

    private void BoardViewport_PreviewStylusOutOfRange(object sender, StylusEventArgs e) => _stylusActive = false;

    private void BoardViewport_PreviewTouchDown(object sender, TouchEventArgs e)
    {
        var touchPt = e.GetTouchPoint(BoardViewport);
        // Wide Palm Touch: Palm Eraser or Palm Reject
        if (!_stylusActive && (touchPt.Bounds.Width > 28 || touchPt.Bounds.Height > 28))
        {
            if (_palmEraserEnabled)
            {
                Point surfPt = e.GetTouchPoint(BoardSurface).Position;
                var hit = CurrentPage.Strokes.HitTest(surfPt, 26);
                if (hit.Count > 0)
                {
                    _suppressStrokeEvents = true;
                    foreach (var s in hit) CurrentPage.Strokes.Remove(s);
                    _suppressStrokeEvents = false;
                    CurrentPage.RecordCommand(new StrokesReplacedCommand(hit.ToList(), []));
                }
            }
            BoardInkCanvas.EditingMode = InkCanvasEditingMode.None;
            e.Handled = true;
            return;
        }

        if (_touchLocked && !_stylusActive)
        {
            BoardInkCanvas.EditingMode = InkCanvasEditingMode.None;
        }

        var pt = touchPt.Position;
        _activeTouches[e.TouchDevice.Id] = pt;

        if (_activeTouches.Count >= 2)
        {
            _isPinching = true;
            _savedInkMode = BoardInkCanvas.EditingMode;
            BoardInkCanvas.EditingMode = InkCanvasEditingMode.None;

            var pts = _activeTouches.Values.Take(2).ToArray();
            _initialPinchDistance = Math.Max(10, (pts[0] - pts[1]).Length);
            _initialPinchCenter = new Point((pts[0].X + pts[1].X) / 2, (pts[0].Y + pts[1].Y) / 2);
            _initialPinchMatrix = _boardMatrix;
            e.Handled = true;
        }
    }

    private void BoardViewport_PreviewTouchMove(object sender, TouchEventArgs e)
    {
        if (!_activeTouches.ContainsKey(e.TouchDevice.Id)) return;
        _activeTouches[e.TouchDevice.Id] = e.GetTouchPoint(BoardViewport).Position;

        if (_isPinching && _activeTouches.Count >= 2)
        {
            var pts = _activeTouches.Values.Take(2).ToArray();
            double dist = Math.Max(10, (pts[0] - pts[1]).Length);
            var center = new Point((pts[0].X + pts[1].X) / 2, (pts[0].Y + pts[1].Y) / 2);

            double scaleFactor = dist / _initialPinchDistance;
            double newScale = Math.Clamp(_initialPinchMatrix.M11 * scaleFactor, 0.2, 6.0);
            double actualFactor = newScale / _initialPinchMatrix.M11;

            Matrix m = _initialPinchMatrix;
            m.ScaleAt(actualFactor, actualFactor, _initialPinchCenter.X, _initialPinchCenter.Y);
            m.Translate(center.X - _initialPinchCenter.X, center.Y - _initialPinchCenter.Y);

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
            SetActiveTool(_currentTool);
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;

        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (e.Key == Key.Z) { UndoBtn_Click(this, new RoutedEventArgs()); e.Handled = true; }
            else if (e.Key == Key.Y) { RedoBtn_Click(this, new RoutedEventArgs()); e.Handled = true; }
            else if (e.Key == Key.D0 || e.Key == Key.NumPad0) { ResetZoomTo100(); e.Handled = true; }
        }
        else if (e.Key == Key.M) { ToggleDrawer(); e.Handled = true; }
        else if (e.Key == Key.Escape && SlideDrawer.Visibility == Visibility.Visible) { CloseDrawer(); e.Handled = true; }
        else if (e.Key == Key.Left) { PrevPageBtn_Click(this, new RoutedEventArgs()); e.Handled = true; }
        else if (e.Key == Key.Right) { NextPageBtn_Click(this, new RoutedEventArgs()); e.Handled = true; }
    }

    #endregion

    #region Slide Drawer, Thumbnails & Window Controls

    private void HamburgerBtn_Click(object sender, RoutedEventArgs e) => ToggleDrawer();
    private void PageCounterBtn_Click(object sender, RoutedEventArgs e) => ToggleDrawer();
    private void CloseDrawerBtn_Click(object sender, RoutedEventArgs e) => CloseDrawer();
    private void DrawerBackdrop_MouseDown(object sender, MouseButtonEventArgs e) => CloseDrawer();

    private void ToggleDrawer()
    {
        if (SlideDrawer.Visibility == Visibility.Visible) CloseDrawer();
        else
        {
            RebuildPageThumbnails();
            DrawerBackdrop.Visibility = Visibility.Visible;
            SlideDrawer.Visibility = Visibility.Visible;
        }
    }

    private void CloseDrawer()
    {
        SlideDrawer.Visibility = Visibility.Collapsed;
        DrawerBackdrop.Visibility = Visibility.Collapsed;
    }

    private void RebuildPageThumbnails()
    {
        PageThumbnailList.Children.Clear();
        for (int i = 0; i < _pages.Count; i++)
        {
            int idx = i;
            var pg = _pages[idx];
            bool isActive = idx == _currentPageIndex;

            var card = new Border
            {
                Background = new SolidColorBrush(Color.FromRgb(34, 38, 47)),
                BorderBrush = new SolidColorBrush(isActive ? Color.FromRgb(77, 139, 255) : Color.FromRgb(58, 65, 80)),
                BorderThickness = new Thickness(isActive ? 2 : 1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(10, 8, 10, 8),
                Margin = new Thickness(0, 0, 0, 8),
                Cursor = Cursors.Hand
            };

            var grid = new Grid();
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var title = new TextBlock
            {
                Text = $"Page {idx + 1} • {pg.Background.GetLabel()}",
                Foreground = new SolidColorBrush(Color.FromRgb(245, 242, 235)),
                FontSize = 13,
                FontWeight = isActive ? FontWeights.Bold : FontWeights.Medium,
                VerticalAlignment = VerticalAlignment.Center
            };
            Grid.SetColumn(title, 0);
            grid.Children.Add(title);

            if (_pages.Count > 1)
            {
                var delBtn = new Button
                {
                    Content = "✕",
                    Width = 26, Height = 26,
                    Background = Brushes.Transparent,
                    Foreground = new SolidColorBrush(Color.FromRgb(224, 72, 72)),
                    BorderThickness = new Thickness(0),
                    Cursor = Cursors.Hand,
                    ToolTip = "Delete Page"
                };
                delBtn.Click += (_, ev) =>
                {
                    ev.Handled = true;
                    _pages.RemoveAt(idx);
                    if (_currentPageIndex >= _pages.Count) _currentPageIndex = _pages.Count - 1;
                    LoadPage(_currentPageIndex);
                };
                Grid.SetColumn(delBtn, 1);
                grid.Children.Add(delBtn);
            }

            card.Child = grid;
            card.MouseLeftButtonDown += (_, _) => { LoadPage(idx); CloseDrawer(); };
            PageThumbnailList.Children.Add(card);
        }
    }

    private void NewBoardBtn_Click(object sender, RoutedEventArgs e)
    {
        _pages.Clear();
        _pages.Add(new BoardPage());
        LoadPage(0);
        CloseDrawer();
    }

    private void TouchLockBtn_Click(object sender, RoutedEventArgs e)
    {
        _touchLocked = !_touchLocked;
        TouchLockBtn.Content = _touchLocked ? "Stylus Only" : "Touch: ON";
    }

    private void HighlighterSnapBtn_Click(object sender, RoutedEventArgs e)
    {
        _highlighterSnap = !_highlighterSnap;
        HighlighterSnapBtn.Content = _highlighterSnap ? "Snap: ON" : "Snap: OFF";
    }

    private void ThemeToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        _isLightToolbar = !_isLightToolbar;
        var bg = _isLightToolbar
            ? new SolidColorBrush(Color.FromArgb(245, 244, 241, 234))
            : new SolidColorBrush(Color.FromRgb(30, 33, 40)); // #1E2128
        var pillBg = _isLightToolbar
            ? new SolidColorBrush(Color.FromArgb(242, 244, 241, 234))
            : new SolidColorBrush(Color.FromArgb(238, 27, 30, 37));
        var border = _isLightToolbar
            ? new SolidColorBrush(Color.FromRgb(201, 195, 182))
            : new SolidColorBrush(Color.FromRgb(46, 52, 64));

        FloatingToolCard.Background = bg;
        FloatingToolCard.BorderBrush = border;
        PageNavPill.Background = pillBg;
        PageNavPill.BorderBrush = border;
        ZoomPill.Background = pillBg;
        ZoomPill.BorderBrush = border;
        QuickActionPill.Background = pillBg;
        QuickActionPill.BorderBrush = border;
        WindowControlPill.Background = pillBg;
        WindowControlPill.BorderBrush = border;
        ThemeToggleBtn.Content = _isLightToolbar ? LocalizationService.T("lightMode") : LocalizationService.T("darkMode");
    }

    private void PalmActionBtn_Click(object sender, RoutedEventArgs e)
    {
        _palmEraserEnabled = !_palmEraserEnabled;
        PalmActionBtn.Content = _palmEraserEnabled
            ? LocalizationService.T("palmEraser")
            : LocalizationService.T("palmReject");
    }

    private void LanguageBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string lang) return;
        LocalizationService.SetLanguage(lang);

        var activeBorder = new SolidColorBrush(Color.FromRgb(79, 139, 255));
        var idleBorder = new SolidColorBrush(Color.FromRgb(58, 65, 80));
        LangEnBtn.BorderBrush = lang == "en" ? activeBorder : idleBorder;
        LangMlBtn.BorderBrush = lang == "ml" ? activeBorder : idleBorder;
        LangArBtn.BorderBrush = lang == "ar" ? activeBorder : idleBorder;

        ApplyLocalization();
    }

    private void ApplyLocalization()
    {
        var flow = LocalizationService.GetFlowDirection();
        SlideDrawer.FlowDirection = flow;
        FloatingToolCard.FlowDirection = flow;

        TabPensBtn.Content = LocalizationService.T("tabPens");
        TabKitsBtn.Content = LocalizationService.T("tabKits");
        TabSmartBtn.Content = LocalizationService.T("tabSmart");

        LblToolTechnical.Text = LocalizationService.T("toolTechnical");
        LblToolFountain.Text = LocalizationService.T("toolCalligraphy");
        LblToolChalk.Text = LocalizationService.T("toolChalk");
        LblToolPencil.Text = LocalizationService.T("toolPencil");
        LblToolMarker.Text = LocalizationService.T("toolMarker");
        LblToolDashed.Text = LocalizationService.T("toolDashed");
        LblToolHighlight.Text = LocalizationService.T("toolHighlighter");
        LblToolVanish.Text = LocalizationService.T("toolVanishing");

        LblStrokeSize.Text = LocalizationService.T("strokeSize");
        LblSmooth.Text = LocalizationService.T("streamline");
        LblNibAngle.Text = LocalizationService.T("nibAngle");
        LblPattern.Text = LocalizationService.T("lineStyle");
        DashPatternBtn.Content = LocalizationService.T("styleDashed");
        DotPatternBtn.Content = LocalizationService.T("styleDotted");
        LblFade.Text = LocalizationService.T("vanishFade");

        KitGeoBtn.Content = LocalizationService.T("kitGeometry");
        KitChemBtn.Content = LocalizationService.T("kitChemistry");
        LblGeoRuler.Text = LocalizationService.T("geoRuler");
        LblGeoProtractor.Text = LocalizationService.T("geoProtractor");
        LblGeoCompass.Text = LocalizationService.T("geoCompass");
        LblGeoAxes.Text = LocalizationService.T("geoAxes");
        LblGeoHint.Text = LocalizationService.T("geoHint");
        PlaceFormulaBtn.Content = LocalizationService.T("placeShort");
        LblOpenPeriodic.Text = LocalizationService.T("openPeriodic");
        ChemTabRingsBtn.Content = LocalizationService.T("chemRings");
        ChemTabArrowsBtn.Content = LocalizationService.T("chemArrows");
        ChemTabLabBtn.Content = LocalizationService.T("chemLab");
        ChemTabVseprBtn.Content = LocalizationService.T("chemVsepr");

        LblSmartQuickShape.Text = LocalizationService.T("smartQuickShape");
        QuickShapeHelpText.Text = LocalizationService.T("smartQuickShapeDesc");
        LblSmartVanishSlides.Text = LocalizationService.T("smartVanishSlides");
        VanishSlidesHelpText.Text = LocalizationService.T("smartVanishSlidesDesc");
        LblSmartInk.Text = LocalizationService.T("smartInkRec");
        SmartInkHelpText.Text = LocalizationService.T("smartInkRecDesc");
        LblSmartStickyGrid.Text = LocalizationService.T("smartStickyGrid");
        StickyGridHelpText.Text = LocalizationService.T("smartStickyGridDesc");
        LblDropNote.Text = LocalizationService.T("addStickyNote");

        LassoPasteHereBtn.Content = LocalizationService.T("lassoPasteHere");
        LassoToTextBtn.Content = LocalizationService.T("lassoToText");
        LassoSnipPageBtn.Content = LocalizationService.T("lassoNewPage");
        SmartConvertChipBtn.Content = LocalizationService.T("convertToText");

        LblDrawerFiles.Text = LocalizationService.T("files");
        DrawerOpenCboardBtn.Content = LocalizationService.T("openProject");
        DrawerSaveCboardBtn.Content = LocalizationService.T("saveProject");
        DrawerImportBtn.Content = LocalizationService.T("importImage");
        DrawerExportPdfBtn.Content = LocalizationService.T("exportPdf");
        DrawerShareBtn.Content = LocalizationService.T("shareBoard");
        DrawerNewBtn.Content = LocalizationService.T("newBoard");
        LblRecentFiles.Text = LocalizationService.T("recentFiles");
        LblBoardBg.Text = LocalizationService.T("boardBackground");
        LblPreferences.Text = LocalizationService.T("preferences");
        LblThemePref.Text = LocalizationService.T("appearance");
        ThemeToggleBtn.Content = _isLightToolbar ? LocalizationService.T("lightMode") : LocalizationService.T("darkMode");
        LblPalmTouch.Text = LocalizationService.T("palmAction");
        PalmActionBtn.Content = _palmEraserEnabled ? LocalizationService.T("palmEraser") : LocalizationService.T("palmReject");
        LblTouchDraw.Text = LocalizationService.T("touchDraw");
        LblHighlighterSnap.Text = LocalizationService.T("highlighterSnap");
        LblLanguage.Text = LocalizationService.T("language");
        LblPages.Text = LocalizationService.T("pages");

        RecoveryPromptText.Text = LocalizationService.T("recoveryPrompt");
        RecoveryRestoreBtn.Content = LocalizationService.T("restore");
        RecoveryDismissBtn.Content = LocalizationService.T("dismiss");
    }

    private async void OpenCboardBtn_Click(object sender, RoutedEventArgs e)
    {
        CloseDrawer();
        var dlg = new OpenFileDialog
        {
            Title = "Open Captnz Board Project",
            Filter = "Captnz Board Project (*.cboard)|*.cboard|All Files (*.*)|*.*"
        };
        if (dlg.ShowDialog(this) != true) return;
        await LoadCboardFileAsync(dlg.FileName);
    }

    private async Task LoadCboardFileAsync(string path)
    {
        ShowToast("Opening project...");
        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(path);
            var (pages, curIdx, sessions) = await CboardProjectService.DeserializeProjectAsync(bytes);
            _pages.Clear();
            _pages.AddRange(pages);
            foreach (var kv in sessions) _pdfSessions[kv.Key] = kv.Value;
            _currentCboardPath = path;
            CboardProjectService.AddRecentFile(path, "cboard");
            RefreshRecentFilesList();
            LoadPage(Math.Clamp(curIdx, 0, _pages.Count - 1));
            ShowToast("Project loaded!");
            await Task.Delay(1200);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to open .cboard project: {ex.Message}", "Open Project", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            HideToast();
        }
    }

    private async void SaveCboardBtn_Click(object sender, RoutedEventArgs e)
    {
        CloseDrawer();
        var dlg = new SaveFileDialog
        {
            Title = "Save Captnz Board Project",
            Filter = "Captnz Board Project (*.cboard)|*.cboard",
            FileName = string.IsNullOrEmpty(_currentCboardPath)
                ? $"Captnz_Board_{DateTime.Now:yyyyMMdd_HHmm}.cboard"
                : System.IO.Path.GetFileName(_currentCboardPath)
        };
        if (dlg.ShowDialog(this) != true) return;

        ShowToast("Saving .cboard project...");
        try
        {
            byte[] data = CboardProjectService.SerializeProject(_pages, _currentPageIndex, _pdfSessions);
            await File.WriteAllBytesAsync(dlg.FileName, data);
            _currentCboardPath = dlg.FileName;
            CboardProjectService.AddRecentFile(dlg.FileName, "cboard");
            CboardProjectService.ClearRecovery();
            RefreshRecentFilesList();
            ShowToast("Project saved!");
            await Task.Delay(1200);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to save project: {ex.Message}", "Save Project", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            HideToast();
        }
    }

    private void RecentFilesToggleBtn_Click(object sender, RoutedEventArgs e)
    {
        RecentFilesList.Visibility = RecentFilesList.Visibility == Visibility.Visible
            ? Visibility.Collapsed
            : Visibility.Visible;
    }

    private void RefreshRecentFilesList()
    {
        var items = CboardProjectService.LoadRecentFiles();
        RecentCountBadge.Text = items.Count.ToString();
        RecentFilesList.Children.Clear();
        if (items.Count == 0)
        {
            RecentFilesList.Children.Add(new TextBlock
            {
                Text = LocalizationService.T("noRecentFiles"),
                Foreground = new SolidColorBrush(Color.FromRgb(166, 176, 194)),
                FontSize = 11.5, Margin = new Thickness(4, 2, 0, 2)
            });
            return;
        }

        foreach (var entry in items)
        {
            var ent = entry;
            var btn = new Button
            {
                Style = (Style)FindResource("DrawerActionBtnStyle"),
                Content = $"{ent.Name} ({ent.Kind.ToUpperInvariant()})",
                Margin = new Thickness(0, 0, 0, 4),
                Padding = new Thickness(10, 6, 10, 6),
                FontSize = 11.5
            };
            btn.Click += async (_, _) =>
            {
                CloseDrawer();
                if (!File.Exists(ent.Path))
                {
                    ShowToast("File not found on disk");
                    await Task.Delay(1400);
                    HideToast();
                    return;
                }
                if (ent.Kind == "cboard") await LoadCboardFileAsync(ent.Path);
                else if (ent.Kind == "pdf") await OpenPdfLazilyAsync(ent.Path);
            };
            RecentFilesList.Children.Add(btn);
        }
    }

    private void CheckStartupRecovery()
    {
        if (CboardProjectService.HasRecoveryFile())
            RecoveryBanner.Visibility = Visibility.Visible;
    }

    private async void RecoveryRestoreBtn_Click(object sender, RoutedEventArgs e)
    {
        RecoveryBanner.Visibility = Visibility.Collapsed;
        if (File.Exists(CboardProjectService.RecoveryFilePath))
            await LoadCboardFileAsync(CboardProjectService.RecoveryFilePath);
    }

    private void RecoveryDismissBtn_Click(object sender, RoutedEventArgs e)
    {
        RecoveryBanner.Visibility = Visibility.Collapsed;
        CboardProjectService.ClearRecovery();
    }

    private Task AutosaveRecoveryAsync()
    {
        bool hasContent = _pages.Count > 1 || CurrentPage.Strokes.Count > 0 ||
                          CurrentPage.Shapes.Count > 0 || CurrentPage.Texts.Count > 0 ||
                          CurrentPage.Images.Count > 0;
        if (!hasContent) return Task.CompletedTask;

        return Task.Run(() =>
        {
            try { CboardProjectService.SaveRecovery(_pages, _currentPageIndex, _pdfSessions); }
            catch { }
        });
    }

    private void MinimizeWinBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeRestoreWinBtn_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWinBtn_Click(object sender, RoutedEventArgs e) => Close();

    #endregion

    #region Import Image / PDF / PPTX, Export PDF, Hybrid QR Share, Smart Ink

    private async void ImportBtn_Click(object sender, RoutedEventArgs e)
    {
        CloseDrawer();
        var dlg = new OpenFileDialog
        {
            Title = "Import Image, PDF, or PowerPoint",
            Filter = "All Supported|*.png;*.jpg;*.jpeg;*.bmp;*.pdf;*.ppt;*.pptx|Images|*.png;*.jpg;*.jpeg;*.bmp|PDF Documents|*.pdf|PowerPoint|*.ppt;*.pptx"
        };

        if (dlg.ShowDialog(this) != true) return;

        string ext = System.IO.Path.GetExtension(dlg.FileName).ToLowerInvariant();
        if (ext == ".pdf")
        {
            await OpenPdfLazilyAsync(dlg.FileName);
        }
        else if (ext is ".ppt" or ".pptx")
        {
            ShowToast("Opening presentation...");
            try
            {
                var res = await PptImportService.ImportAsync(dlg.FileName);
                if (!string.IsNullOrEmpty(res.ConvertedPdfPath))
                {
                    await OpenPdfLazilyAsync(res.ConvertedPdfPath);
                }
                else if (res.NativeSlides.Count > 0)
                {
                    InsertImportedPages(res.NativeSlides);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, $"Failed to open presentation: {ex.Message}", "PPT Import", MessageBoxButton.OK, MessageBoxImage.Error);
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
            double maxW = 960;
            double scale = bmp.PixelWidth > maxW ? maxW / bmp.PixelWidth : 1.0;
            double w = bmp.PixelWidth * scale;
            double h = bmp.PixelHeight * scale;

            Matrix inv = _boardMatrix;
            inv.Invert();
            Point center = inv.Transform(new Point(BoardViewport.ActualWidth / 2, BoardViewport.ActualHeight / 2));

            var imgData = new BoardImageData
            {
                PngBytes = bytes,
                X = center.X - w / 2.0,
                Y = center.Y - h / 2.0,
                Width = w,
                Height = h
            };
            CurrentPage.Images.Add(imgData);
            CurrentPage.RecordCommand(new ImageAddedCommand(imgData));
            RebuildShapesAndImages();
        }
    }

    private async Task OpenPdfLazilyAsync(string pdfPath)
    {
        ShowToast("Opening PDF...");
        try
        {
            var session = await PdfImportService.OpenSessionAsync(pdfPath);
            _pdfSessions[session.Id] = session;
            CboardProjectService.AddRecentFile(pdfPath, "pdf");
            RefreshRecentFilesList();
            var newPages = new List<BoardPage>();
            for (uint i = 0; i < session.PageCount; i++)
            {
                newPages.Add(new BoardPage
                {
                    Background = BoardBackground.PureWhite,
                    PdfSessionId = session.Id,
                    PdfPageIndex = i
                });
            }
            InsertImportedPages(newPages);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Failed to open PDF: {ex.Message}", "PDF Import", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            HideToast();
        }
    }

    private void InsertImportedPages(List<BoardPage> newPages)
    {
        if (newPages.Count == 0) return;

        bool currentIsEmpty = CurrentPage.Strokes.Count == 0 && CurrentPage.Shapes.Count == 0 &&
                              CurrentPage.Texts.Count == 0 && CurrentPage.Images.Count == 0 &&
                              CurrentPage.BackgroundImageBytes == null && string.IsNullOrEmpty(CurrentPage.PdfSessionId);

        if (currentIsEmpty)
        {
            _pages.RemoveAt(_currentPageIndex);
            _pages.InsertRange(_currentPageIndex, newPages);
            LoadPage(_currentPageIndex);
        }
        else
        {
            _pages.InsertRange(_currentPageIndex + 1, newPages);
            LoadPage(_currentPageIndex + 1);
        }
    }

    private async void ExportPdfBtn_Click(object sender, RoutedEventArgs e)
    {
        CloseDrawer();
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
            await Task.Delay(1600);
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
        CloseDrawer();
        ShowToast("Preparing QR share...");
        try
        {
            string tempPdf = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"Captnz_Board_{DateTime.Now:HHmmss}.pdf");
            await PdfExportService.ExportPagesToPdfAsync(_pages, tempPdf);
            var shareResult = await HybridShareService.SharePdfAsync(tempPdf);
            HideToast();

            string initialText = string.Join(Environment.NewLine,
                CurrentPage.Texts.Select(t => t.Text).Where(s => !string.IsNullOrWhiteSpace(s)));

            var qrWin = new QrShareWindow(
                shareResult,
                tempPdf,
                initialText,
                () => ExportPdfBtn_Click(this, new RoutedEventArgs()),
                () => SaveCboardBtn_Click(this, new RoutedEventArgs()))
            { Owner = this };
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
            var targetStrokes = BoardInkCanvas.GetSelectedStrokes().Count > 0
                ? BoardInkCanvas.GetSelectedStrokes().ToList()
                : CurrentPage.Strokes.ToList();

            if (targetStrokes.Count > 0)
                await ConvertStrokesToSmartTextAsync(targetStrokes);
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
                FontSize = Math.Clamp(result.Bounds.Height * 0.48, 22, 54),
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
            var progress = new Progress<double>(p => UpdateNowBtn.Content = $"Downloading {(int)(p * 100)}%...");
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

    private void DismissUpdateBtn_Click(object sender, RoutedEventArgs e) => UpdateBanner.Visibility = Visibility.Collapsed;

    #endregion

    #region Helpers

    private void ShowToast(string msg)
    {
        StatusToastText.Text = msg;
        StatusToast.Visibility = Visibility.Visible;
    }

    private void HideToast() => StatusToast.Visibility = Visibility.Collapsed;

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

    private static T? FindParent<T>(DependencyObject? child) where T : DependencyObject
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
