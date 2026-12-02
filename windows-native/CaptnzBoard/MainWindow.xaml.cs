using System.Collections.Concurrent;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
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
using CaptnzBoard.Data;
using CaptnzBoard.Dialogs;
using CaptnzBoard.Models;
using CaptnzBoard.Services;
using Microsoft.Web.WebView2.Core;
using Microsoft.Win32;
using Path = System.Windows.Shapes.Path;

namespace CaptnzBoard;

public partial class MainWindow : Window
{
    // Win32 SetWindowRgn for transparent WebView2 HUD hit-test pass-through
    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect);

    [DllImport("gdi32.dll")]
    private static extern int CombineRgn(IntPtr hrgnDest, IntPtr hrgnSrc1, IntPtr hrgnSrc2, int fnCombineMode);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("user32.dll")]
    private static extern int SetWindowRgn(IntPtr hWnd, IntPtr hRgn, bool bRedraw);

    private const int RGN_OR = 2;

    private readonly List<BoardPage> _pages = [new BoardPage()];
    private int _currentPageIndex;

    private ToolType _currentTool = ToolType.PenFountain;
    private Color _currentColor = Colors.White;
    private Color _highlighterColor = Color.FromRgb(250, 204, 21);
    private readonly bool _highlighterChisel = true;
    private readonly bool _highlighterSnap = true;
    private double _strokeThickness = 4.0;
    private double _streamlinePct = 35.0;
    private double _nibAngleDeg = 38.0;
    private bool _isDottedPattern;
    private double _vanishFadeSeconds = 4.0;

    private bool _smartInkMode;
    private bool _quickShapeEnabled = true;
    private bool _vanishSlidesEnabled;
    private bool _stickyGridEnabled;
    private bool _touchLocked;
    private bool _palmEraserMode = true;

    private readonly SmartInkService _smartInkService = new();
    private readonly List<Stroke> _recentSmartInkStrokes = [];
    private readonly ConcurrentDictionary<string, TaskCompletionSource<string?>> _pendingOcrRequests = new();
    private GitHubUpdateInfo? _pendingUpdate;
    private CancellationTokenSource? _pdfRenderCts;
    private bool _hudReady;

    // QuickShape 450ms hold-to-snap
    private readonly DispatcherTimer _quickShapeHoldTimer;
    private bool _quickShapeHeldLongEnough;
    private bool _isInkingNow;
    private Point _lastInkMovePt;

    // Auto-recovery periodic timer
    private readonly DispatcherTimer _recoveryTimer;

    // Laser pointer state
    private bool _isLasering;
    private readonly List<(Point Pt, DateTime Time)> _laserPoints = [];
    private readonly DispatcherTimer _laserTimer;

    // Vanishing ink tracking
    private readonly List<(Stroke Stroke, BoardPage Page, DateTime Created, double FadeSeconds)> _vanishingStrokes = [];
    private readonly DispatcherTimer _vanishTimer;

    // Geometry tools (Ruler, Protractor, Compass, Coordinate Axes)
    private Border? _rulerVisual;
    private double _rulerX = 320, _rulerY = 340, _rulerAngle;
    private Border? _protractorVisual;
    private double _protractorX = 680, _protractorY = 280, _protractorAngle;
    private Grid? _compassVisual;
    private double _compassX = 520, _compassY = 320, _compassRadius = 140;
    private Border? _axesVisual;
    private double _axesX = 480, _axesY = 240, _axesSize = 360;
    private bool _recoveryPromptPending;

    // Pan & Zoom state (100% scale = 1.0 at startup)
    private Matrix _boardMatrix = Matrix.Identity;
    private bool _isPanning;
    private Point _lastPanPoint;
    private int? _panTouchId;

    // Multi-touch pinch/pan & palm rejection
    private readonly Dictionary<int, Point> _activeTouches = new();
    private double _initialPinchDistance;
    private Point _initialPinchCenter;
    private Matrix _initialPinchMatrix;
    private bool _isPinching;
    private bool _isPalmErasing;
    private bool _stylusActive;
    private InkCanvasEditingMode _savedInkMode = InkCanvasEditingMode.Ink;
    private readonly CaptnzDynamicRenderer _dynamicRenderer = new();

    // Suppress undo recording while programmatically syncing strokes
    private bool _suppressStrokeEvents;
    private readonly List<Stroke> _pendingErasedStrokes = [];
    private StrokeCollection? _lassoClipboard;

    // Snip / Capture Region state
    private bool _isSnipping;
    private Point _snipStartPt;
    private Point _snipEndPt;
    private int? _snipTouchId;
    private byte[]? _pendingSnipPngBytes;
    private Rect _pendingSnipSurfaceRect;

    public MainWindow()
    {
        InitializeComponent();
        BoardInkCanvas.DynamicRenderer = _dynamicRenderer;

        // Default Blackboard + White Ink + Ink mode immediately active
        CurrentPage.Background = BoardBackground.SolidBlack;
        _currentColor = Colors.White;
        ApplyInkAttributes();
        LoadPage(_currentPageIndex);

        _laserTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(16) };
        _laserTimer.Tick += LaserTimer_Tick;

        _vanishTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(80) };
        _vanishTimer.Tick += VanishTimer_Tick;

        _quickShapeHoldTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(450) };
        _quickShapeHoldTimer.Tick += (_, _) =>
        {
            _quickShapeHoldTimer.Stop();
            if (_isInkingNow && _quickShapeEnabled)
            {
                _quickShapeHeldLongEnough = true;
                SendToastToHud("QuickShape ready — lift pen to snap", 1000);
            }
        };

        _recoveryPromptPending = CboardProjectService.HasRecoveryFile();

        _recoveryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(15) };
        _recoveryTimer.Tick += (_, _) => CboardProjectService.SaveRecovery(_pages, _currentPageIndex, PdfImportService.GetAllSessions());
        _recoveryTimer.Start();

        Loaded += async (_, _) =>
        {
            ResetZoomTo100();
            await InitializeHudWebViewAsync();
            _ = CheckForUpdatesInBackgroundAsync();
        };

        Closing += (_, _) => CboardProjectService.ClearRecovery();
        SizeChanged += (_, _) => UpdateBackgroundImageLayout();
    }

    private BoardPage CurrentPage => _pages[_currentPageIndex];

    #region WebView2 Transparent HUD & SetWindowRgn Pass-Through

    private const string AppAssetsHost = "https://appassets.example";
    private static readonly Lazy<Dictionary<string, string>> EmbeddedWwwRootMap = new(BuildEmbeddedWwwRootMap);

    private static Dictionary<string, string> BuildEmbeddedWwwRootMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var assembly = typeof(MainWindow).Assembly;
        foreach (string resName in assembly.GetManifestResourceNames())
        {
            string normalized = resName.Replace('\\', '/');
            const string prefix = "wwwroot/";
            if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                string relPath = normalized[prefix.Length..].TrimStart('/');
                map[relPath] = resName;
            }
        }
        return map;
    }

    private async Task InitializeHudWebViewAsync()
    {
        try
        {
            string userDataDir = System.IO.Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "CaptnzBoard", "WebView2");
            Directory.CreateDirectory(userDataDir);

            var env = await CoreWebView2Environment.CreateAsync(null, userDataDir);
            await HudWebView.EnsureCoreWebView2Async(env);

            var cw = HudWebView.CoreWebView2;
            cw.Settings.AreDefaultContextMenusEnabled = false;
            cw.Settings.IsZoomControlEnabled = false;
            cw.Settings.AreDevToolsEnabled = false;
            cw.AddWebResourceRequestedFilter($"{AppAssetsHost}/*", CoreWebView2WebResourceContext.All);
            cw.WebResourceRequested += HudWebView_WebResourceRequested;
            cw.WebMessageReceived += HudWebView_WebMessageReceived;
            cw.Navigate($"{AppAssetsHost}/index.html");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"HUD WebView2 initialization failed: {ex.Message}", "Captnz Board",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void HudWebView_WebResourceRequested(object? sender, CoreWebView2WebResourceRequestedEventArgs e)
    {
        if (!Uri.TryCreate(e.Request.Uri, UriKind.Absolute, out var uri)) return;
        if (!string.Equals(uri.Host, "appassets.example", StringComparison.OrdinalIgnoreCase)) return;

        string relPath = Uri.UnescapeDataString(uri.AbsolutePath).Replace('\\', '/').TrimStart('/');
        if (string.IsNullOrEmpty(relPath)) relPath = "index.html";

        Stream? stream = null;
        if (EmbeddedWwwRootMap.Value.TryGetValue(relPath, out string? resName))
        {
            stream = typeof(MainWindow).Assembly.GetManifestResourceStream(resName);
        }
        else
        {
            string targetRes = $"wwwroot/{relPath}";
            string? fallbackName = typeof(MainWindow).Assembly
                .GetManifestResourceNames()
                .FirstOrDefault(n => string.Equals(n.Replace('\\', '/'), targetRes, StringComparison.OrdinalIgnoreCase));
            if (fallbackName != null)
            {
                stream = typeof(MainWindow).Assembly.GetManifestResourceStream(fallbackName);
            }
        }

        if (stream == null)
        {
            string diskPath = System.IO.Path.Combine(ResolveWwwRootDirectory(), relPath.Replace('/', System.IO.Path.DirectorySeparatorChar));
            if (File.Exists(diskPath))
                stream = File.OpenRead(diskPath);
        }

        if (stream == null)
        {
            if (string.Equals(relPath, "index.html", StringComparison.OrdinalIgnoreCase))
            {
                byte[] fallbackBytes = System.Text.Encoding.UTF8.GetBytes(BuildOfflineFallbackHtml());
                var fallbackStream = new MemoryStream(fallbackBytes);
                e.Response = HudWebView.CoreWebView2.Environment.CreateWebResourceResponse(
                    fallbackStream, 200, "OK", "Content-Type: text/html; charset=utf-8");
                return;
            }

            e.Response = HudWebView.CoreWebView2.Environment.CreateWebResourceResponse(
                Stream.Null, 404, "Not Found", "Content-Type: text/plain");
            return;
        }

        string contentType = GetContentType(relPath);
        e.Response = HudWebView.CoreWebView2.Environment.CreateWebResourceResponse(
            stream, 200, "OK", $"Content-Type: {contentType}");
    }

    private static string GetContentType(string path) =>
        System.IO.Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".html" or ".htm" => "text/html; charset=utf-8",
            ".js" or ".mjs" => "application/javascript; charset=utf-8",
            ".css" => "text/css; charset=utf-8",
            ".png" => "image/png",
            ".svg" => "image/svg+xml",
            ".webmanifest" => "application/manifest+json; charset=utf-8",
            ".json" => "application/json; charset=utf-8",
            ".wasm" => "application/wasm",
            ".gz" => "application/gzip",
            ".ico" => "image/x-icon",
            _ => "application/octet-stream"
        };

    private static string ResolveWwwRootDirectory()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            System.IO.Path.Combine(baseDir, "wwwroot"),
            System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDir, "..", "..", "dist")),
            System.IO.Path.GetFullPath(System.IO.Path.Combine(baseDir, "..", "..", "..", "..", "..", "dist")),
            System.IO.Path.Combine(Directory.GetCurrentDirectory(), "dist")
        ];

        foreach (string candidate in candidates)
        {
            if (Directory.Exists(candidate)) return candidate;
        }

        return baseDir;
    }

    private static string BuildOfflineFallbackHtml() => """
        <!DOCTYPE html>
        <html lang="en">
        <head>
          <meta charset="utf-8" />
          <meta name="viewport" content="width=device-width, initial-scale=1.0" />
          <title>Captnz Board HUD — Offline</title>
          <style>
            * { box-sizing: border-box; margin: 0; padding: 0; }
            html, body {
              width: 100%; height: 100%;
              background: #0F1117;
              color: #F8FAFC;
              font-family: -apple-system, BlinkMacSystemFont, "Segoe UI", Roboto, sans-serif;
              display: flex; align-items: center; justify-content: center;
            }
            .card {
              background: #1E2128;
              border: 1px solid rgba(255, 255, 255, 0.08);
              border-radius: 16px;
              padding: 28px 32px;
              max-width: 420px;
              text-align: center;
              box-shadow: 0 18px 40px rgba(0, 0, 0, 0.45);
            }
            .badge {
              display: inline-block;
              font-size: 11px;
              font-weight: 600;
              letter-spacing: 0.06em;
              text-transform: uppercase;
              color: #38BDF8;
              background: rgba(56, 189, 248, 0.12);
              border: 1px solid rgba(56, 189, 248, 0.28);
              border-radius: 999px;
              padding: 4px 10px;
              margin-bottom: 14px;
            }
            h1 { font-size: 18px; font-weight: 600; margin-bottom: 8px; }
            p { font-size: 13px; color: #94A3B8; line-height: 1.5; margin-bottom: 20px; }
            button {
              background: #38BDF8;
              color: #0F1117;
              border: none;
              border-radius: 10px;
              padding: 10px 20px;
              font-size: 13px;
              font-weight: 600;
              cursor: pointer;
            }
            button:hover { background: #7DD3FC; }
          </style>
        </head>
        <body>
          <div class="card">
            <div class="badge">Offline Status</div>
            <h1>HUD Assets Unavailable</h1>
            <p>The native whiteboard canvas remains ready offline. Click below to reload the HUD overlay.</p>
            <button type="button" onclick="window.location.reload()">Reload HUD</button>
          </div>
        </body>
        </html>
        """;

    private void UpdateHudHitRegion(JsonElement rectsElement, double jsDpr)
    {
        IntPtr hwnd = HudWebView.Handle;
        if (hwnd == IntPtr.Zero) return;

        double dpiScale = VisualTreeHelper.GetDpi(this).DpiScaleX;
        double scale = dpiScale > 0 ? dpiScale : (jsDpr > 0 ? jsDpr : 1.0);
        int pad = (int)Math.Ceiling(14 * scale);

        IntPtr totalRgn = CreateRectRgn(0, 0, 0, 0);
        if (rectsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in rectsElement.EnumerateArray())
            {
                int x1, y1, x2, y2;
                if (r.TryGetProperty("left", out var leftProp) &&
                    r.TryGetProperty("top", out var topProp) &&
                    r.TryGetProperty("right", out var rightProp) &&
                    r.TryGetProperty("bottom", out var bottomProp))
                {
                    // Already scaled by window.devicePixelRatio in nativeBridge.js
                    x1 = (int)Math.Floor(leftProp.GetDouble()) - pad;
                    y1 = (int)Math.Floor(topProp.GetDouble()) - pad;
                    x2 = (int)Math.Ceiling(rightProp.GetDouble()) + pad;
                    y2 = (int)Math.Ceiling(bottomProp.GetDouble()) + pad;
                }
                else
                {
                    int x = (int)Math.Floor(r.GetProperty("x").GetDouble() * scale) - pad;
                    int y = (int)Math.Floor(r.GetProperty("y").GetDouble() * scale) - pad;
                    int w = (int)Math.Ceiling(r.GetProperty("w").GetDouble() * scale) + pad * 2;
                    int h = (int)Math.Ceiling(r.GetProperty("h").GetDouble() * scale) + pad * 2;
                    x1 = x;
                    y1 = y;
                    x2 = x + w;
                    y2 = y + h;
                }
                if (x2 <= x1 || y2 <= y1) continue;

                IntPtr itemRgn = CreateRectRgn(x1, y1, x2, y2);
                CombineRgn(totalRgn, totalRgn, itemRgn, RGN_OR);
                DeleteObject(itemRgn);
            }
        }

        // SetWindowRgn transfers ownership of totalRgn to Windows on success
        if (SetWindowRgn(hwnd, totalRgn, true) == 0)
            DeleteObject(totalRgn);
    }

    private void PostToHud(object payload)
    {
        if (!_hudReady || HudWebView.CoreWebView2 == null) return;
        try
        {
            string json = JsonSerializer.Serialize(payload);
            HudWebView.CoreWebView2.PostWebMessageAsJson(json);
        }
        catch { }
    }

    private void SyncHudState()
    {
        PostToHud(new
        {
            type = "sync-state",
            currentPageIndex = _currentPageIndex,
            pageCount = _pages.Count,
            zoomScale = _boardMatrix.M11,
            background = CurrentPage.Background switch
            {
                BoardBackground.PureWhite => "white",
                BoardBackground.GridGraph => "grid",
                BoardBackground.RuledLines => "ruled",
                BoardBackground.DottedGrid => "grid",
                _ => "blackboard"
            },
            color = $"#{_currentColor.R:X2}{_currentColor.G:X2}{_currentColor.B:X2}",
            tool = MapToolToWeb(_currentTool),
            lassoVisible = BoardInkCanvas.GetSelectedStrokes().Count > 0,
            lassoBounds = GetSelectionScreenBounds(),
            snipVisible = _pendingSnipPngBytes is { Length: > 0 },
            snipBounds = GetScreenRectDto(SurfaceRectToScreenRect(_pendingSnipSurfaceRect)),
            smartChipVisible = _smartInkMode && _recentSmartInkStrokes.Count > 0,
            smartChipBounds = _smartInkMode && _recentSmartInkStrokes.Count > 0
                ? GetScreenRectDto(SurfaceRectToScreenRect(GetCombinedStrokeBounds(_recentSmartInkStrokes)))
                : null,
            recoveryVisible = _recoveryPromptPending,
            touchLocked = _touchLocked,
            geometryState = new
            {
                ruler = _rulerVisual != null,
                protractor = _protractorVisual != null,
                compass = _compassVisual != null,
                axes = _axesVisual != null
            },
            recentFiles = CboardProjectService.LoadRecentFiles(),
            pages = _pages.Select((p, i) => new
            {
                label = !string.IsNullOrEmpty(p.PdfSessionId)
                    ? $"Slide {p.PdfPageIndex + 1}"
                    : (p.BackgroundImageBytes != null ? $"Image {i + 1}" : $"Page {i + 1}"),
                type = !string.IsNullOrEmpty(p.PdfSessionId)
                    ? "pdf"
                    : (p.BackgroundImageBytes != null ? "image" : "blank")
            }).ToList()
        });
    }

    private void SendToastToHud(string text, int durationMs = 2000)
    {
        PostToHud(new { type = "show-toast", text, duration = durationMs });
    }

    private async void HudWebView_WebMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (!root.TryGetProperty("type", out var typeProp)) return;
            string msgType = typeProp.GetString() ?? string.Empty;

            switch (msgType)
            {
                case "hud-rects":
                    double dpr = root.TryGetProperty("dpr", out var dprProp) ? dprProp.GetDouble() : 1.0;
                    if (root.TryGetProperty("rects", out var rectsEl))
                        UpdateHudHitRegion(rectsEl, dpr);
                    break;

                case "hud-ready":
                    _hudReady = true;
                    // Default HUD to Blackboard + White ink matching initial native board
                    CurrentPage.Background = BoardBackground.SolidBlack;
                    _currentColor = Colors.White;
                    ApplyBoardBackground(CurrentPage.Background);
                    ApplyInkAttributes();
                    SyncHudState();
                    break;

                case "request-sync":
                    SyncHudState();
                    break;

                case "select-tool":
                case "set-tool":
                    if (root.TryGetProperty("tool", out var tProp))
                        SetActiveTool(MapWebToTool(tProp.GetString() ?? "calligraphy"));
                    break;

                case "set-color":
                    if (root.TryGetProperty("color", out var cProp))
                        SelectColor(ParseColorHex(cProp.GetString(), Colors.White));
                    break;

                case "set-size":
                    if (root.TryGetProperty("size", out var sProp))
                    {
                        _strokeThickness = Math.Clamp(sProp.GetDouble(), 2, 32);
                        ApplyInkAttributes();
                    }
                    break;

                case "set-streamline":
                    if (root.TryGetProperty("pct", out var slProp))
                        _streamlinePct = Math.Clamp(slProp.GetDouble(), 0, 100);
                    break;

                case "set-nib-angle":
                    if (root.TryGetProperty("deg", out var naProp))
                    {
                        _nibAngleDeg = Math.Clamp(naProp.GetDouble(), 30, 45);
                        ApplyInkAttributes();
                    }
                    break;

                case "set-dash-style":
                    if (root.TryGetProperty("style", out var dsProp))
                    {
                        _isDottedPattern = dsProp.GetString() == "dotted";
                        _dynamicRenderer.IsDotted = _isDottedPattern;
                    }
                    break;

                case "set-vanish-fade":
                    if (root.TryGetProperty("sec", out var vfProp))
                        _vanishFadeSeconds = Math.Clamp(vfProp.GetDouble(), 1, 15);
                    break;

                case "undo":
                    UndoAction();
                    break;

                case "redo":
                    RedoAction();
                    break;

                case "reset-zoom":
                    ResetZoomTo100();
                    break;

                case "set-touch-lock":
                    if (root.TryGetProperty("locked", out var tlProp))
                    {
                        _touchLocked = tlProp.GetBoolean();
                        SetActiveTool(_currentTool);
                        SendToastToHud(LocalizationService.T(_touchLocked ? "toastTouchLocked" : "toastTouchUnlocked"), 1500);
                    }
                    break;

                case "toggle-geometry":
                    if (root.TryGetProperty("tool", out var gProp))
                    {
                        string gName = gProp.GetString() ?? "";
                        if (gName == "ruler") ToggleRuler();
                        else if (gName == "protractor") ToggleProtractor();
                        else if (gName == "compass") ToggleCompass();
                        else if (gName == "axes") ToggleAxes();
                    }
                    break;

                case "place-axes":
                    ToggleAxes();
                    break;

                case "place-chem-stencil":
                    if (root.TryGetProperty("id", out var idProp))
                        PlaceChemStencilCentered(idProp.GetString() ?? "");
                    break;

                case "place-chem-formula":
                    if (root.TryGetProperty("formula", out var fProp))
                        PlaceChemFormulaCentered(fProp.GetString() ?? "");
                    break;

                case "place-chem-condition":
                    if (root.TryGetProperty("ascii", out var aProp))
                        PlaceChemFormulaCentered(aProp.GetString() ?? "");
                    break;

                case "place-element":
                    if (root.TryGetProperty("number", out var nProp))
                        PlacePeriodicElementCentered(nProp.GetInt32());
                    break;

                case "set-smart-state":
                    if (root.TryGetProperty("quickShape", out var qsProp)) _quickShapeEnabled = qsProp.GetBoolean();
                    if (root.TryGetProperty("vanishSlides", out var vsProp)) _vanishSlidesEnabled = vsProp.GetBoolean();
                    if (root.TryGetProperty("smartInk", out var siProp)) _smartInkMode = siProp.GetBoolean();
                    if (root.TryGetProperty("stickyGrid", out var sgProp))
                    {
                        _stickyGridEnabled = sgProp.GetBoolean();
                        EditableTextBoxControl.SnapToGrid = _stickyGridEnabled;
                        InteractiveKitElementControl.SnapToGrid = _stickyGridEnabled;
                    }
                    break;

                case "add-sticky-note":
                    var stickyColor = root.TryGetProperty("color", out var scProp)
                        ? ParseColorHex(scProp.GetString(), Color.FromRgb(254, 240, 138))
                        : Color.FromRgb(254, 240, 138);
                    PlaceStickyNoteCentered(stickyColor);
                    break;

                case "prev-page":
                    if (_currentPageIndex > 0) LoadPage(_currentPageIndex - 1);
                    break;

                case "next-page":
                    if (_currentPageIndex < _pages.Count - 1) LoadPage(_currentPageIndex + 1);
                    break;

                case "add-page":
                    var blank = new BoardPage { Background = CurrentPage.Background };
                    _pages.Insert(_currentPageIndex + 1, blank);
                    LoadPage(_currentPageIndex + 1);
                    SendToastToHud("Blank page inserted", 1400);
                    break;

                case "go-to-page":
                    if (root.TryGetProperty("index", out var idxProp))
                        LoadPage(idxProp.GetInt32());
                    break;

                case "delete-page":
                    if (root.TryGetProperty("index", out var delIdxProp) && _pages.Count > 1)
                    {
                        int delIdx = Math.Clamp(delIdxProp.GetInt32(), 0, _pages.Count - 1);
                        _pages.RemoveAt(delIdx);
                        LoadPage(Math.Clamp(_currentPageIndex, 0, _pages.Count - 1));
                    }
                    break;

                case "duplicate-page":
                    if (root.TryGetProperty("index", out var dupIdxProp))
                    {
                        DuplicatePage(dupIdxProp.GetInt32());
                    }
                    break;

                case "set-background":
                    if (root.TryGetProperty("bg", out var bgProp))
                    {
                        var bg = bgProp.GetString() switch
                        {
                            "white" => BoardBackground.PureWhite,
                            "grid" => BoardBackground.GridGraph,
                            "ruled" => BoardBackground.RuledLines,
                            "dotted" => BoardBackground.DottedGrid,
                            _ => BoardBackground.SolidBlack
                        };
                        CurrentPage.Background = bg;
                        ApplyBoardBackground(bg);
                        if (bg.IsDark() && _currentColor == Color.FromRgb(17, 24, 39))
                            SelectColor(Colors.White);
                        else if (!bg.IsDark() && _currentColor == Colors.White)
                            SelectColor(Color.FromRgb(17, 24, 39));
                        SyncHudState();
                    }
                    break;

                case "set-palm-mode":
                    if (root.TryGetProperty("mode", out var pmProp))
                        _palmEraserMode = pmProp.GetString() == "eraser";
                    break;

                case "set-language":
                    if (root.TryGetProperty("lang", out var lgProp))
                    {
                        string lang = lgProp.GetString() ?? "en";
                        LocalizationService.SetLanguage(lang);
                        _smartInkService.SelectedLanguageCode = lang switch
                        {
                            "ml" => "ml-IN",
                            "ar" => "ar-SA",
                            _ => "en-US"
                        };
                    }
                    break;

                case "clear-page":
                    ClearCurrentPage();
                    break;

                case "new-board":
                    _pages.Clear();
                    _pages.Add(new BoardPage { Background = CurrentPage.Background });
                    CboardProjectService.ClearRecovery();
                    LoadPage(0);
                    break;

                case "open-cboard":
                    await OpenCboardProjectAsync();
                    break;

                case "save-cboard":
                    await SaveCboardProjectAsync();
                    break;

                case "open-pdf":
                    await PickAndOpenPdfAsync();
                    break;

                case "open-ppt":
                    await PickAndOpenPptAsync();
                    break;

                case "import-image":
                    await PickAndImportImageAsync();
                    break;

                case "export-pdf":
                    await ExportPdfAsync();
                    break;

                case "share-board":
                    await ShareBoardAsync();
                    break;

                case "open-recent":
                    if (root.TryGetProperty("path", out var pProp))
                        await OpenRecentFileAsync(pProp.GetString() ?? "");
                    break;

                case "lasso-paste":
                case "lasso-duplicate":
                    LassoPasteHere();
                    break;

                case "lasso-move-resize":
                    BoardInkCanvas.EditingMode = InkCanvasEditingMode.Select;
                    SendToastToHud("Drag inside selection to move, handles to resize", 1800);
                    break;

                case "lasso-delete":
                    DeleteSelectedStrokes();
                    break;

                case "lasso-color":
                    if (root.TryGetProperty("color", out var lcProp))
                        ChangeSelectedStrokesColor(ParseColorHex(lcProp.GetString(), _currentColor));
                    break;

                case "lasso-to-text":
                case "smart-convert":
                    await ConvertSelectedOrAllStrokesToTextAsync();
                    break;

                case "lasso-new-page":
                    LassoSnipToNewPage();
                    break;

                case "lasso-cancel":
                    BoardInkCanvas.Select(new StrokeCollection());
                    SyncHudState();
                    break;

                case "snip-insert":
                    InsertPendingSnipAsImage();
                    break;

                case "snip-copy":
                    CopyPendingSnipToClipboard();
                    break;

                case "snip-save":
                    SavePendingSnipToPng();
                    break;

                case "snip-cancel":
                    ClearSnipSelection();
                    break;

                case "smart-dismiss":
                    _recentSmartInkStrokes.Clear();
                    PostToHud(new { type = "sync-state", smartChipVisible = false });
                    break;

                case "tesseract-ocr-result":
                    if (root.TryGetProperty("requestId", out var reqIdProp))
                    {
                        string reqId = reqIdProp.GetString() ?? "";
                        string? ocrText = root.TryGetProperty("text", out var txtProp) ? txtProp.GetString() : null;
                        if (_pendingOcrRequests.TryRemove(reqId, out var tcs))
                            tcs.TrySetResult(ocrText);
                    }
                    break;

                case "recovery-restore":
                    _recoveryPromptPending = false;
                    await RestoreRecoverySessionAsync();
                    break;

                case "recovery-dismiss":
                    _recoveryPromptPending = false;
                    CboardProjectService.ClearRecovery();
                    PostToHud(new { type = "sync-state", recoveryVisible = false });
                    break;

                case "install-update":
                    await InstallPendingUpdateAsync();
                    break;
            }
        }
        catch { }
    }

    private static ToolType MapWebToTool(string tool) => tool switch
    {
        "technical" => ToolType.PenFineliner,
        "calligraphy" => ToolType.PenFountain,
        "chalk" => ToolType.PenChalk,
        "pencil" => ToolType.PenPencil,
        "marker" => ToolType.PenMarker,
        "dashed" => ToolType.PenDashed,
        "highlighter" => ToolType.Highlighter,
        "vanishing" => ToolType.PenVanishing,
        "eraser-stroke" => ToolType.EraserStroke,
        "eraser-pixel" => ToolType.EraserPoint,
        "laser-red" => ToolType.LaserRed,
        "laser-blue" => ToolType.LaserBlue,
        "lasso" => ToolType.Select,
        "snip" => ToolType.Snip,
        "hand" => ToolType.Hand,
        _ => ToolType.PenFountain
    };

    private static string MapToolToWeb(ToolType tool) => tool switch
    {
        ToolType.PenFineliner => "technical",
        ToolType.PenFountain => "calligraphy",
        ToolType.PenChalk => "chalk",
        ToolType.PenPencil => "pencil",
        ToolType.PenMarker => "marker",
        ToolType.PenDashed => "dashed",
        ToolType.Highlighter => "highlighter",
        ToolType.PenVanishing => "vanishing",
        ToolType.EraserStroke => "eraser-stroke",
        ToolType.EraserPoint => "eraser-pixel",
        ToolType.LaserRed => "laser-red",
        ToolType.LaserBlue => "laser-blue",
        ToolType.Select => "lasso",
        ToolType.Snip => "snip",
        ToolType.Hand => "hand",
        _ => "calligraphy"
    };

    private static Color ParseColorHex(string? hex, Color fallback)
    {
        if (string.IsNullOrWhiteSpace(hex)) return fallback;
        try { return (Color)ColorConverter.ConvertFromString(hex); }
        catch { return fallback; }
    }

    #endregion

    #region Ink Attributes & Tool Selection

    private void SelectColor(Color c)
    {
        if (_currentTool == ToolType.Highlighter)
            _highlighterColor = c;
        else
            _currentColor = c;

        if (_currentTool is ToolType.EraserStroke or ToolType.EraserPoint or ToolType.Select or ToolType.Snip or ToolType.Hand)
            SetActiveTool(ToolType.PenFountain);
        else
            ApplyInkAttributes();
    }

    private void SetActiveTool(ToolType tool)
    {
        _currentTool = tool;

        if (tool != ToolType.Select && BoardInkCanvas.GetSelectedStrokes().Count > 0)
            BoardInkCanvas.Select(new StrokeCollection());

        if (tool != ToolType.Snip && (_pendingSnipPngBytes != null || SnipOverlayCanvas.Children.Count > 0))
            ClearSnipSelection();

        switch (tool)
        {
            case ToolType.EraserStroke:
                BoardInkCanvas.EditingMode = InkCanvasEditingMode.EraseByStroke;
                BoardInkCanvas.Cursor = Cursors.Cross;
                break;

            case ToolType.EraserPoint:
                BoardInkCanvas.EditingMode = InkCanvasEditingMode.EraseByPoint;
                BoardInkCanvas.Cursor = Cursors.Cross;
                break;

            case ToolType.Select:
                BoardInkCanvas.EditingMode = InkCanvasEditingMode.Select;
                BoardInkCanvas.Cursor = Cursors.Arrow;
                break;

            case ToolType.Snip:
                BoardInkCanvas.EditingMode = InkCanvasEditingMode.None;
                BoardInkCanvas.Cursor = Cursors.Cross;
                SendToastToHud("Drag a rectangle anywhere on the board to capture", 1800);
                break;

            case ToolType.Hand:
                BoardInkCanvas.EditingMode = InkCanvasEditingMode.None;
                BoardInkCanvas.Cursor = Cursors.Hand;
                break;

            case ToolType.LaserRed:
            case ToolType.LaserBlue:
                BoardInkCanvas.EditingMode = InkCanvasEditingMode.None;
                BoardInkCanvas.Cursor = Cursors.Cross;
                break;

            default:
                BoardInkCanvas.EditingMode = InkCanvasEditingMode.Ink;
                BoardInkCanvas.Cursor = Cursors.Pen;
                ApplyInkAttributes();
                break;
        }
        _dynamicRenderer.ActiveTool = tool;
        _dynamicRenderer.IsDotted = _isDottedPattern;
        _savedInkMode = BoardInkCanvas.EditingMode;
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
            case ToolType.PenDashed:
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
        _recentSmartInkStrokes.Clear();
        var page = CurrentPage;

        _suppressStrokeEvents = true;
        BoardInkCanvas.Strokes = page.Strokes;
        _suppressStrokeEvents = false;

        ApplyBoardBackground(page.Background);

        _pdfRenderCts?.Cancel();
        _pdfRenderCts = null;

        if (!string.IsNullOrEmpty(page.PdfSessionId))
        {
            var session = PdfImportService.GetSession(page.PdfSessionId);
            if (session != null)
            {
                if (session.TryGetCachedPage(page.PdfPageIndex, out var cachedBmp) && cachedBmp != null)
                {
                    BackgroundImageLayer.Source = cachedBmp;
                    BackgroundImageFrame.Visibility = Visibility.Visible;
                    UpdateBackgroundImageLayout();
                    session.PrefetchNeighbors(page.PdfPageIndex, Math.Max(1280, BoardViewport.ActualWidth), Math.Max(720, BoardViewport.ActualHeight));
                }
                else
                {
                    BackgroundImageLayer.Source = null;
                    BackgroundImageFrame.Visibility = Visibility.Collapsed;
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
            BackgroundImageFrame.Visibility = Visibility.Visible;
            UpdateBackgroundImageLayout();
        }
        else
        {
            BackgroundImageLayer.Source = null;
            BackgroundImageFrame.Visibility = Visibility.Collapsed;
        }

        RebuildShapesAndImages();
        RebuildTextBoxes();
        SyncHudState();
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
                BackgroundImageFrame.Visibility = Visibility.Visible;
                UpdateBackgroundImageLayout();
                session.PrefetchNeighbors(pageIndex, vw, vh);
            }
        }
        catch (OperationCanceledException) { }
    }

    private void UpdateBackgroundImageLayout()
    {
        double vw = BoardViewport.ActualWidth > 0 ? BoardViewport.ActualWidth : SystemParameters.PrimaryScreenWidth;
        double vh = BoardViewport.ActualHeight > 0 ? BoardViewport.ActualHeight : SystemParameters.PrimaryScreenHeight;

        double marginX = Math.Clamp(vw * 0.045, 36, 76);
        double marginY = Math.Clamp(vh * 0.045, 28, 64);
        double availW = Math.Max(240, vw - marginX * 2);
        double availH = Math.Max(180, vh - marginY * 2);

        if (BackgroundImageLayer.Source is BitmapSource bmp && bmp.PixelWidth > 0 && bmp.PixelHeight > 0)
        {
            double fitScale = Math.Min(availW / bmp.PixelWidth, availH / bmp.PixelHeight);
            double drawW = Math.Round(bmp.PixelWidth * fitScale);
            double drawH = Math.Round(bmp.PixelHeight * fitScale);
            double left = Math.Round((vw - drawW) / 2.0);
            double top = Math.Round((vh - drawH) / 2.0);

            BackgroundImageFrame.Width = drawW;
            BackgroundImageFrame.Height = drawH;
            BackgroundImageFrame.Margin = new Thickness(left, top, 0, 0);
            BackgroundImageLayer.Width = drawW;
            BackgroundImageLayer.Height = drawH;
        }
        else
        {
            BackgroundImageFrame.Width = availW;
            BackgroundImageFrame.Height = availH;
            BackgroundImageFrame.Margin = new Thickness(Math.Round((vw - availW) / 2.0), Math.Round((vh - availH) / 2.0), 0, 0);
            BackgroundImageLayer.Width = availW;
            BackgroundImageLayer.Height = availH;
        }
    }

    private void ApplyBoardBackground(BoardBackground bg)
    {
        var brush = BoardBackgroundHelper.CreateVectorBrush(bg);
        if (brush is DrawingBrush db)
            db.Transform = new MatrixTransform(_boardMatrix);
        BackgroundLayer.Background = brush;
        RootGrid.Background = bg.IsDark()
            ? new SolidColorBrush(BoardBackgroundHelper.BlackBgColor)
            : new SolidColorBrush(BoardBackgroundHelper.WhiteBgColor);
    }

    private void RebuildShapesAndImages()
    {
        ShapesAndImagesCanvas.Children.Clear();
        for (int i = GeometryOverlayCanvas.Children.Count - 1; i >= 0; i--)
        {
            if (GeometryOverlayCanvas.Children[i] is InteractiveKitElementControl)
                GeometryOverlayCanvas.Children.RemoveAt(i);
        }

        foreach (var imgData in CurrentPage.Images)
        {
            if (imgData.IsKitElement)
            {
                AddKitElementToCanvas(imgData, selectInitially: false);
                continue;
            }

            var img = new Image
            {
                Source = imgData.ToBitmapImage(),
                Width = imgData.Width,
                Height = imgData.Height,
                Stretch = Stretch.Uniform,
                Cursor = Cursors.SizeAll
            };
            Canvas.SetLeft(img, imgData.X);
            Canvas.SetTop(img, imgData.Y);

            bool dragging = false;
            Point dragStart = default;
            img.MouseLeftButtonDown += (_, ev) =>
            {
                if (_currentTool != ToolType.Hand && _currentTool != ToolType.Select) return;
                dragging = true;
                dragStart = ev.GetPosition(ShapesAndImagesCanvas);
                img.CaptureMouse();
                ev.Handled = true;
            };
            img.MouseMove += (_, ev) =>
            {
                if (!dragging) return;
                var pt = ev.GetPosition(ShapesAndImagesCanvas);
                double nx = imgData.X + (pt.X - dragStart.X);
                double ny = imgData.Y + (pt.Y - dragStart.Y);
                if (_stickyGridEnabled)
                {
                    nx = Math.Round(nx / 24.0) * 24.0;
                    ny = Math.Round(ny / 24.0) * 24.0;
                }
                imgData.X = nx;
                imgData.Y = ny;
                Canvas.SetLeft(img, nx);
                Canvas.SetTop(img, ny);
                dragStart = pt;
            };
            img.MouseLeftButtonUp += (_, _) => { dragging = false; img.ReleaseMouseCapture(); };

            ShapesAndImagesCanvas.Children.Add(img);
        }

        foreach (var sh in CurrentPage.Shapes)
        {
            var path = ShapeRenderer.CreateShapePath(sh);
            ShapesAndImagesCanvas.Children.Add(path);
        }
    }

    private void AddKitElementToCanvas(BoardImageData imgData, bool selectInitially)
    {
        if (selectInitially) DeselectAllKitElements();
        var ctrl = new InteractiveKitElementControl(imgData, selectInitially);
        ctrl.Selected += selected => DeselectAllKitElements(selected);
        ctrl.DeleteRequested += c =>
        {
            CurrentPage.Images.Remove(c.Data);
            GeometryOverlayCanvas.Children.Remove(c);
            CurrentPage.RecordCommand(new ImageRemovedCommand(c.Data));
        };
        GeometryOverlayCanvas.Children.Add(ctrl);
    }

    private void DeselectAllKitElements(InteractiveKitElementControl? except = null)
    {
        foreach (var child in GeometryOverlayCanvas.Children)
        {
            if (child is InteractiveKitElementControl kitCtrl && !ReferenceEquals(kitCtrl, except))
                kitCtrl.SetSelected(false);
        }
    }

    private void DuplicatePage(int index)
    {
        if (index < 0 || index >= _pages.Count) return;
        var src = _pages[index];
        var copy = new BoardPage
        {
            Background = src.Background,
            BackgroundImageBytes = src.BackgroundImageBytes?.ToArray(),
            PdfSessionId = src.PdfSessionId,
            PdfPageIndex = src.PdfPageIndex
        };
        foreach (var s in src.Strokes)
            copy.Strokes.Add(s.Clone());
        foreach (var sh in src.Shapes)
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
        foreach (var t in src.Texts)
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
        foreach (var img in src.Images)
        {
            copy.Images.Add(new BoardImageData
            {
                PngBytes = img.PngBytes.ToArray(),
                X = img.X,
                Y = img.Y,
                Width = img.Width,
                Height = img.Height,
                RotationDeg = img.RotationDeg,
                IsKitElement = img.IsKitElement
            });
        }
        _pages.Insert(index + 1, copy);
        LoadPage(index + 1);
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
            TextOverlayCanvas.Children.Remove(c);
            CurrentPage.RecordCommand(new TextRemovedCommand(c.Data));
        };
        TextOverlayCanvas.Children.Add(ctrl);
        if (focus) ctrl.FocusEditor();
    }

    #endregion

    #region Undo / Redo / Clear / Kit Placements

    private void UndoAction()
    {
        if (CurrentPage.Undo())
        {
            _suppressStrokeEvents = true;
            RebuildShapesAndImages();
            RebuildTextBoxes();
            _suppressStrokeEvents = false;
        }
    }

    private void RedoAction()
    {
        if (CurrentPage.Redo())
        {
            _suppressStrokeEvents = true;
            RebuildShapesAndImages();
            RebuildTextBoxes();
            _suppressStrokeEvents = false;
        }
    }

    private void ClearCurrentPage()
    {
        var cmd = new ClearBoardCommand(
            CurrentPage.Strokes.ToList(),
            CurrentPage.Shapes.ToList(),
            CurrentPage.Texts.ToList(),
            CurrentPage.Images.ToList(),
            CurrentPage.BackgroundImageBytes);

        _suppressStrokeEvents = true;
        CurrentPage.Strokes.Clear();
        _recentSmartInkStrokes.Clear();
        CurrentPage.Shapes.Clear();
        CurrentPage.Texts.Clear();
        CurrentPage.Images.Clear();
        CurrentPage.BackgroundImageBytes = null;
        BackgroundImageLayer.Source = null;
        BackgroundImageFrame.Visibility = Visibility.Collapsed;
        _suppressStrokeEvents = false;

        CurrentPage.RecordCommand(cmd);
        RebuildShapesAndImages();
        RebuildTextBoxes();
        SendToastToHud("Page cleared", 1400);
    }

    private Point GetViewportCenterInSurface()
    {
        double vw = BoardViewport.ActualWidth > 0 ? BoardViewport.ActualWidth : ActualWidth;
        double vh = BoardViewport.ActualHeight > 0 ? BoardViewport.ActualHeight : ActualHeight;
        var inv = _boardMatrix;
        if (inv.HasInverse)
        {
            inv.Invert();
            return inv.Transform(new Point(vw / 2.0, vh / 2.0));
        }
        return new Point(vw / 2.0, vh / 2.0);
    }

    private Color GetKitStrokeColor()
    {
        return CurrentPage.Background.IsDark() && _currentColor == Color.FromRgb(17, 24, 39)
            ? Color.FromRgb(248, 250, 252)
            : _currentColor;
    }

    private void PlaceImageBytesCentered(byte[] pngBytes, double w, double h, bool isKitElement = false)
    {
        if (pngBytes.Length == 0) return;
        var center = GetViewportCenterInSurface();
        double x = center.X - w / 2;
        double y = center.Y - h / 2;
        if (_stickyGridEnabled)
        {
            x = Math.Round(x / 24.0) * 24.0;
            y = Math.Round(y / 24.0) * 24.0;
        }

        var imgData = new BoardImageData
        {
            PngBytes = pngBytes,
            X = x,
            Y = y,
            Width = w,
            Height = h,
            IsKitElement = isKitElement
        };
        CurrentPage.Images.Add(imgData);
        CurrentPage.RecordCommand(new ImageAddedCommand(imgData));
        if (isKitElement)
            AddKitElementToCanvas(imgData, selectInitially: true);
        else
            RebuildShapesAndImages();
    }

    private void PlaceChemStencilCentered(string id)
    {
        var (bytes, w, h) = ChemistryService.RenderStencilPng(id, GetKitStrokeColor());
        PlaceImageBytesCentered(bytes, w, h, isKitElement: true);
    }

    private void PlaceChemFormulaCentered(string formula)
    {
        var (bytes, w, h) = ChemistryService.RenderFormulaPng(formula, GetKitStrokeColor(), CurrentPage.Background.IsDark());
        PlaceImageBytesCentered(bytes, w, h, isKitElement: true);
    }

    private void PlacePeriodicElementCentered(int atomicNumber)
    {
        var el = PeriodicTableData.Elements.FirstOrDefault(e => e.Number == atomicNumber);
        if (el == null) return;
        var (bytes, w, h) = ChemistryService.RenderElementBadgePng(el);
        PlaceImageBytesCentered(bytes, w, h, isKitElement: true);
    }

    private void PlaceStickyNoteCentered(Color bg)
    {
        var center = GetViewportCenterInSurface();
        double x = center.X - 130;
        double y = center.Y - 100;
        if (_stickyGridEnabled)
        {
            x = Math.Round(x / 24.0) * 24.0;
            y = Math.Round(y / 24.0) * 24.0;
        }

        var note = new BoardTextData
        {
            Text = "Note...",
            X = x,
            Y = y,
            Width = 260,
            Height = 200,
            FontSize = 22,
            Color = Color.FromRgb(17, 24, 39),
            IsStickyNote = true,
            StickyBackground = bg
        };
        CurrentPage.Texts.Add(note);
        CurrentPage.RecordCommand(new TextAddedCommand(note));
        AddTextControlToCanvas(note, focus: true);
    }

    #endregion

    #region Ink Events, QuickShape, Ruler Snapping, Vanishing Ink & Highlighter Snap

    private void BoardInkCanvas_StrokeCollected(object sender, InkCanvasStrokeCollectedEventArgs e)
    {
        if (_suppressStrokeEvents) return;
        _isInkingNow = false;
        _quickShapeHoldTimer.Stop();

        var activeStroke = e.Stroke;

        // StreamLine stroke smoothing
        if (_streamlinePct > 0 && _currentTool is not ToolType.PenDashed and not ToolType.Highlighter)
        {
            var smoothed = ApplyStreamlineSmoothing(activeStroke, _streamlinePct / 100.0);
            _suppressStrokeEvents = true;
            CurrentPage.Strokes.Remove(activeStroke);
            CurrentPage.Strokes.Add(smoothed);
            _suppressStrokeEvents = false;
            activeStroke = smoothed;
        }

        // 1. Ruler edge-snapping
        if (_rulerVisual != null && _currentTool != ToolType.Highlighter)
        {
            var snapped = TrySnapStrokeToRuler(activeStroke);
            if (snapped != null)
            {
                var wrappedSnap = CustomStrokeMetadata.Wrap(snapped, _currentTool, _isDottedPattern, _nibAngleDeg);
                _suppressStrokeEvents = true;
                CurrentPage.Strokes.Remove(activeStroke);
                CurrentPage.Strokes.Add(wrappedSnap);
                _suppressStrokeEvents = false;
                CurrentPage.RecordCommand(new StrokeAddedCommand(wrappedSnap));
                return;
            }
        }

        // 2. Highlighter straight-line snap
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

        // 3. QuickShape 450ms hold-to-snap
        if (_quickShapeEnabled && _quickShapeHeldLongEnough && _currentTool != ToolType.Highlighter && _currentTool != ToolType.PenVanishing && _currentTool != ToolType.PenDashed)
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
                SendToastToHud("Shape snapped", 1100);
                return;
            }
        }
        _quickShapeHeldLongEnough = false;

        // 4. Upgrade to custom Stroke subclass (DashedStroke, CalligraphyStroke, ChalkStroke, PencilStroke)
        var customStroke = CustomStrokeMetadata.Wrap(activeStroke, _currentTool, _isDottedPattern, _nibAngleDeg);
        if (!ReferenceEquals(customStroke, activeStroke))
        {
            _suppressStrokeEvents = true;
            CurrentPage.Strokes.Remove(activeStroke);
            CurrentPage.Strokes.Add(customStroke);
            _suppressStrokeEvents = false;
            activeStroke = customStroke;
        }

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
        {
            _recentSmartInkStrokes.Add(activeStroke);
            PostToHud(new
            {
                type = "sync-state",
                smartChipVisible = true,
                smartChipBounds = GetScreenRectDto(SurfaceRectToScreenRect(GetCombinedStrokeBounds(_recentSmartInkStrokes)))
            });
        }
    }

    private static Rect GetCombinedStrokeBounds(IEnumerable<Stroke> strokes)
    {
        Rect combined = Rect.Empty;
        foreach (var s in strokes)
        {
            var b = s.GetBounds();
            if (!b.IsEmpty)
                combined = combined.IsEmpty ? b : Rect.Union(combined, b);
        }
        return combined;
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
        SyncLassoHudState();
    }

    private void SyncLassoHudState()
    {
        var sel = BoardInkCanvas.GetSelectedStrokes();
        PostToHud(new
        {
            type = "sync-state",
            lassoVisible = sel.Count > 0,
            lassoBounds = GetSelectionScreenBounds()
        });
    }

    private object? GetSelectionScreenBounds()
    {
        var sel = BoardInkCanvas.GetSelectedStrokes();
        if (sel.Count == 0) return null;
        return GetScreenRectDto(SurfaceRectToScreenRect(sel.GetBounds()));
    }

    private Rect SurfaceRectToScreenRect(Rect surfaceRect)
    {
        if (surfaceRect.IsEmpty || surfaceRect.Width <= 0 || surfaceRect.Height <= 0)
            return Rect.Empty;
        var p1 = _boardMatrix.Transform(surfaceRect.TopLeft);
        var p2 = _boardMatrix.Transform(surfaceRect.BottomRight);
        return new Rect(
            Math.Min(p1.X, p2.X),
            Math.Min(p1.Y, p2.Y),
            Math.Abs(p2.X - p1.X),
            Math.Abs(p2.Y - p1.Y));
    }

    private Rect ScreenRectToSurfaceRect(Rect screenRect)
    {
        if (screenRect.IsEmpty || screenRect.Width <= 0 || screenRect.Height <= 0)
            return Rect.Empty;
        var inv = _boardMatrix;
        if (!inv.HasInverse) return screenRect;
        inv.Invert();
        var p1 = inv.Transform(screenRect.TopLeft);
        var p2 = inv.Transform(screenRect.BottomRight);
        return new Rect(
            Math.Min(p1.X, p2.X),
            Math.Min(p1.Y, p2.Y),
            Math.Abs(p2.X - p1.X),
            Math.Abs(p2.Y - p1.Y));
    }

    private static object? GetScreenRectDto(Rect rect)
    {
        if (rect.IsEmpty || rect.Width <= 0 || rect.Height <= 0) return null;
        return new { x = rect.X, y = rect.Y, w = rect.Width, h = rect.Height };
    }

    private void DeleteSelectedStrokes()
    {
        var sel = BoardInkCanvas.GetSelectedStrokes();
        if (sel.Count == 0) return;

        var removed = sel.ToList();
        _suppressStrokeEvents = true;
        BoardInkCanvas.Select(new StrokeCollection());
        foreach (var s in removed)
            CurrentPage.Strokes.Remove(s);
        _suppressStrokeEvents = false;

        CurrentPage.RecordCommand(new StrokesReplacedCommand(removed, []));
        SyncLassoHudState();
        SendToastToHud("Selection deleted", 1200);
    }

    private void ChangeSelectedStrokesColor(Color newColor)
    {
        var sel = BoardInkCanvas.GetSelectedStrokes();
        if (sel.Count == 0) return;

        foreach (var s in sel)
            CustomStrokeMetadata.ApplyColor(s, newColor);

        SyncLassoHudState();
    }

    private void LassoPasteHere()
    {
        var sel = BoardInkCanvas.GetSelectedStrokes();
        if (sel.Count > 0)
        {
            _lassoClipboard = sel.Clone();
        }
        if (_lassoClipboard == null || _lassoClipboard.Count == 0) return;

        var clones = _lassoClipboard.Clone();
        var m = new Matrix();
        m.Translate(28, 28);
        clones.Transform(m, false);

        _suppressStrokeEvents = true;
        foreach (var s in clones) CurrentPage.Strokes.Add(s);
        _suppressStrokeEvents = false;
        CurrentPage.RecordCommand(new StrokesReplacedCommand([], clones.ToList()));
        BoardInkCanvas.Select(clones);
        SyncLassoHudState();
    }

    private void LassoSnipToNewPage()
    {
        var sel = BoardInkCanvas.GetSelectedStrokes();
        if (sel.Count == 0) return;

        var newPage = new BoardPage { Background = CurrentPage.Background };
        foreach (var s in sel)
            newPage.Strokes.Add(s.Clone());

        _pages.Insert(_currentPageIndex + 1, newPage);
        BoardInkCanvas.Select(new StrokeCollection());
        LoadPage(_currentPageIndex + 1);
        SendToastToHud("Snipped to new page", 1400);
    }

    private void DrawSnipMarquee(Point a, Point b)
    {
        SnipOverlayCanvas.Children.Clear();
        double vw = BoardViewport.ActualWidth > 0 ? BoardViewport.ActualWidth : ActualWidth;
        double vh = BoardViewport.ActualHeight > 0 ? BoardViewport.ActualHeight : ActualHeight;

        double x = Math.Clamp(Math.Min(a.X, b.X), 0, vw);
        double y = Math.Clamp(Math.Min(a.Y, b.Y), 0, vh);
        double right = Math.Clamp(Math.Max(a.X, b.X), 0, vw);
        double bottom = Math.Clamp(Math.Max(a.Y, b.Y), 0, vh);
        double w = Math.Max(0, right - x);
        double h = Math.Max(0, bottom - y);

        var cropRect = new Rect(x, y, w, h);
        var veilGeom = new CombinedGeometry(
            GeometryCombineMode.Exclude,
            new RectangleGeometry(new Rect(0, 0, vw, vh)),
            new RectangleGeometry(cropRect));
        SnipOverlayCanvas.Children.Add(new Path
        {
            Data = veilGeom,
            Fill = new SolidColorBrush(Color.FromArgb(95, 8, 12, 22))
        });

        var outline = new Rectangle
        {
            Width = w,
            Height = h,
            Stroke = new SolidColorBrush(Color.FromRgb(77, 139, 255)),
            StrokeThickness = 2.0,
            StrokeDashArray = [6, 4],
            Fill = Brushes.Transparent
        };
        Canvas.SetLeft(outline, x);
        Canvas.SetTop(outline, y);
        SnipOverlayCanvas.Children.Add(outline);

        if (w >= 28 && h >= 20)
        {
            var dimPill = new Border
            {
                Background = new SolidColorBrush(Color.FromArgb(220, 24, 27, 34)),
                BorderBrush = new SolidColorBrush(Color.FromRgb(77, 139, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(6),
                Padding = new Thickness(7, 3, 7, 3),
                Child = new TextBlock
                {
                    Text = $"{(int)Math.Round(w)} × {(int)Math.Round(h)}",
                    Foreground = Brushes.White,
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold
                }
            };
            Canvas.SetLeft(dimPill, x);
            Canvas.SetTop(dimPill, y > 30 ? y - 26 : y + 6);
            SnipOverlayCanvas.Children.Add(dimPill);
        }
    }

    private void FinishSnipCapture(Point a, Point b)
    {
        double vw = BoardViewport.ActualWidth > 0 ? BoardViewport.ActualWidth : ActualWidth;
        double vh = BoardViewport.ActualHeight > 0 ? BoardViewport.ActualHeight : ActualHeight;

        double x = Math.Clamp(Math.Min(a.X, b.X), 0, vw);
        double y = Math.Clamp(Math.Min(a.Y, b.Y), 0, vh);
        double right = Math.Clamp(Math.Max(a.X, b.X), 0, vw);
        double bottom = Math.Clamp(Math.Max(a.Y, b.Y), 0, vh);
        double w = right - x;
        double h = bottom - y;

        if (w < 16 || h < 16)
        {
            ClearSnipSelection();
            return;
        }

        var screenRect = new Rect(x, y, w, h);
        _pendingSnipPngBytes = CaptureViewportRegionPng(screenRect);
        if (_pendingSnipPngBytes == null || _pendingSnipPngBytes.Length == 0)
        {
            ClearSnipSelection();
            SendToastToHud("Could not capture region", 1800);
            return;
        }

        _pendingSnipSurfaceRect = ScreenRectToSurfaceRect(screenRect);
        DrawSnipMarquee(screenRect.TopLeft, screenRect.BottomRight);
        PostToHud(new
        {
            type = "sync-state",
            snipVisible = true,
            snipBounds = GetScreenRectDto(screenRect)
        });
    }

    private byte[]? CaptureViewportRegionPng(Rect screenRect)
    {
        var prevVis = SnipOverlayCanvas.Visibility;
        SnipOverlayCanvas.Visibility = Visibility.Collapsed;
        SnipOverlayCanvas.UpdateLayout();

        try
        {
            double dpiScale = Math.Max(2.0, VisualTreeHelper.GetDpi(this).DpiScaleX);
            double vw = Math.Max(1, BoardViewport.ActualWidth);
            double vh = Math.Max(1, BoardViewport.ActualHeight);

            int fullW = Math.Max(1, (int)Math.Ceiling(vw * dpiScale));
            int fullH = Math.Max(1, (int)Math.Ceiling(vh * dpiScale));
            var rtb = new RenderTargetBitmap(fullW, fullH, 96.0 * dpiScale, 96.0 * dpiScale, PixelFormats.Pbgra32);

            var dv = new DrawingVisual();
            using (var dc = dv.RenderOpen())
            {
                dc.DrawRectangle(new VisualBrush(BoardViewport) { Stretch = Stretch.None }, null, new Rect(0, 0, vw, vh));
            }
            rtb.Render(dv);

            int cx = Math.Clamp((int)Math.Floor(screenRect.X * dpiScale), 0, fullW - 1);
            int cy = Math.Clamp((int)Math.Floor(screenRect.Y * dpiScale), 0, fullH - 1);
            int cw = Math.Clamp((int)Math.Ceiling(screenRect.Width * dpiScale), 1, fullW - cx);
            int ch = Math.Clamp((int)Math.Ceiling(screenRect.Height * dpiScale), 1, fullH - cy);

            var cropped = new CroppedBitmap(rtb, new Int32Rect(cx, cy, cw, ch));
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(cropped));
            using var ms = new MemoryStream();
            encoder.Save(ms);
            return ms.ToArray();
        }
        catch
        {
            return null;
        }
        finally
        {
            SnipOverlayCanvas.Visibility = prevVis;
        }
    }

    private void InsertPendingSnipAsImage()
    {
        if (_pendingSnipPngBytes is not { Length: > 0 } bytes) return;

        var rect = _pendingSnipSurfaceRect;
        if (rect.IsEmpty || rect.Width < 10 || rect.Height < 10)
        {
            var bmp = BytesToBitmapImage(bytes);
            PlaceImageBytesCentered(bytes, bmp.PixelWidth * 0.5, bmp.PixelHeight * 0.5, isKitElement: true);
        }
        else
        {
            var imgData = new BoardImageData
            {
                PngBytes = bytes,
                X = rect.X + 20,
                Y = rect.Y + 20,
                Width = rect.Width,
                Height = rect.Height,
                IsKitElement = true
            };
            CurrentPage.Images.Add(imgData);
            CurrentPage.RecordCommand(new ImageAddedCommand(imgData));
            AddKitElementToCanvas(imgData, selectInitially: true);
        }

        ClearSnipSelection();
        SendToastToHud("Snip inserted as movable image", 1800);
    }

    private void CopyPendingSnipToClipboard()
    {
        if (_pendingSnipPngBytes is not { Length: > 0 } bytes) return;
        try
        {
            var bmp = BytesToBitmapImage(bytes);
            Clipboard.SetImage(bmp);
            ClearSnipSelection();
            SendToastToHud("Snip copied to clipboard", 1600);
        }
        catch (Exception ex)
        {
            SendToastToHud($"Clipboard copy failed: {ex.Message}", 2600);
        }
    }

    private void SavePendingSnipToPng()
    {
        if (_pendingSnipPngBytes is not { Length: > 0 } bytes) return;
        var dlg = new SaveFileDialog
        {
            Title = "Save Board Snip as PNG",
            Filter = "PNG Image (*.png)|*.png",
            FileName = $"CaptnzBoard_Snip_{DateTime.Now:yyyyMMdd_HHmmss}.png"
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            File.WriteAllBytes(dlg.FileName, bytes);
            ClearSnipSelection();
            SendToastToHud("Snip saved as PNG", 1800);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not save snip:\n{ex.Message}", "Save PNG", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private void ClearSnipSelection()
    {
        _isSnipping = false;
        _snipTouchId = null;
        _pendingSnipPngBytes = null;
        _pendingSnipSurfaceRect = Rect.Empty;
        SnipOverlayCanvas.Children.Clear();
        PostToHud(new { type = "sync-state", snipVisible = false });
    }

    #endregion

    #region Laser Pointer Timer

    private void LaserTimer_Tick(object? sender, EventArgs e)
    {
        var now = DateTime.UtcNow;
        _laserPoints.RemoveAll(p => (now - p.Time).TotalMilliseconds > 850);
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
            double opacity = Math.Clamp(1.0 - age / 850.0, 0, 1);
            var line = new Line
            {
                X1 = _laserPoints[i - 1].Pt.X,
                Y1 = _laserPoints[i - 1].Pt.Y,
                X2 = _laserPoints[i].Pt.X,
                Y2 = _laserPoints[i].Pt.Y,
                Stroke = new SolidColorBrush(Color.FromArgb((byte)(opacity * 255), baseColor.R, baseColor.G, baseColor.B)),
                StrokeThickness = 5.0 * opacity + 1.5,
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

    #endregion

    #region Geometry Tools (Ruler, Protractor, Compass, Coordinate Axes)

    private static Button CreateKitCloseButton(string toolTip, Action onClose)
    {
        var borderFactory = new FrameworkElementFactory(typeof(Border));
        borderFactory.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(224, 72, 72)));
        borderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(12));
        borderFactory.SetValue(Border.BorderBrushProperty, Brushes.White);
        borderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1.2));

        var textFactory = new FrameworkElementFactory(typeof(TextBlock));
        textFactory.SetValue(TextBlock.TextProperty, "✕");
        textFactory.SetValue(TextBlock.ForegroundProperty, Brushes.White);
        textFactory.SetValue(TextBlock.FontSizeProperty, 11.0);
        textFactory.SetValue(TextBlock.FontWeightProperty, FontWeights.Bold);
        textFactory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        textFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        borderFactory.AppendChild(textFactory);

        var btn = new Button
        {
            Width = 24,
            Height = 24,
            Cursor = Cursors.Hand,
            ToolTip = toolTip,
            Template = new ControlTemplate(typeof(Button)) { VisualTree = borderFactory }
        };
        btn.Click += (_, e) =>
        {
            e.Handled = true;
            onClose();
        };
        return btn;
    }

    private void ToggleRuler()
    {
        if (_rulerVisual != null)
        {
            GeometryOverlayCanvas.Children.Remove(_rulerVisual);
            _rulerVisual = null;
            PostToHud(new { type = "geometry-state", tool = "ruler", active = false });
            return;
        }
        _rulerVisual = CreateRulerVisual();
        GeometryOverlayCanvas.Children.Add(_rulerVisual);
        PostToHud(new { type = "geometry-state", tool = "ruler", active = true });
    }

    private void ToggleProtractor()
    {
        if (_protractorVisual != null)
        {
            GeometryOverlayCanvas.Children.Remove(_protractorVisual);
            _protractorVisual = null;
            PostToHud(new { type = "geometry-state", tool = "protractor", active = false });
            return;
        }
        _protractorVisual = CreateProtractorVisual();
        GeometryOverlayCanvas.Children.Add(_protractorVisual);
        PostToHud(new { type = "geometry-state", tool = "protractor", active = true });
    }

    private void ToggleCompass()
    {
        if (_compassVisual != null)
        {
            GeometryOverlayCanvas.Children.Remove(_compassVisual);
            _compassVisual = null;
            PostToHud(new { type = "geometry-state", tool = "compass", active = false });
            return;
        }
        _compassVisual = CreateCompassVisual();
        GeometryOverlayCanvas.Children.Add(_compassVisual);
        PostToHud(new { type = "geometry-state", tool = "compass", active = true });
    }

    private void ToggleAxes()
    {
        if (_axesVisual != null)
        {
            GeometryOverlayCanvas.Children.Remove(_axesVisual);
            _axesVisual = null;
            PostToHud(new { type = "geometry-state", tool = "axes", active = false });
            return;
        }
        var center = GetViewportCenterInSurface();
        _axesX = center.X - _axesSize / 2.0;
        _axesY = center.Y - _axesSize / 2.0;
        _axesVisual = CreateAxesVisual();
        GeometryOverlayCanvas.Children.Add(_axesVisual);
        PostToHud(new { type = "geometry-state", tool = "axes", active = true });
    }

    private Border CreateRulerVisual()
    {
        var canvas = new Canvas { Width = 520, Height = 68 };
        for (int x = 16; x <= 504; x += 10)
        {
            bool major = (x - 16) % 50 == 0;
            canvas.Children.Add(new Line
            {
                X1 = x, Y1 = 0, X2 = x, Y2 = major ? 18 : 9,
                Stroke = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                StrokeThickness = major ? 1.6 : 1.0
            });
        }
        var label = new TextBlock
        {
            Text = $"RULER • {(int)Math.Round(_rulerAngle)}° (Drag to move, corner to rotate)",
            Foreground = new SolidColorBrush(Color.FromRgb(166, 176, 194)),
            FontSize = 11,
            Margin = new Thickness(16, 36, 0, 0)
        };
        canvas.Children.Add(label);

        var closeBtn = CreateKitCloseButton("Hide Ruler", ToggleRuler);
        Canvas.SetLeft(closeBtn, 460);
        Canvas.SetTop(closeBtn, 22);
        canvas.Children.Add(closeBtn);

        var rotThumb = new Thumb
        {
            Width = 22, Height = 22,
            Background = new SolidColorBrush(Color.FromRgb(77, 139, 255)),
            Cursor = Cursors.Hand,
            ToolTip = "Drag to rotate"
        };
        Canvas.SetLeft(rotThumb, 490);
        Canvas.SetTop(rotThumb, 23);
        rotThumb.DragDelta += (_, e) =>
        {
            _rulerAngle = (_rulerAngle + (e.HorizontalChange + e.VerticalChange) * 0.4) % 360;
            _rulerVisual!.RenderTransform = new RotateTransform(_rulerAngle);
            label.Text = $"RULER • {(int)Math.Round(_rulerAngle)}° (Drag to move, corner to rotate)";
        };
        canvas.Children.Add(rotThumb);

        var border = new Border
        {
            Width = 520, Height = 68,
            CornerRadius = new CornerRadius(10),
            Background = new SolidColorBrush(Color.FromArgb(190, 34, 38, 47)),
            BorderBrush = new SolidColorBrush(Color.FromRgb(77, 139, 255)),
            BorderThickness = new Thickness(1.5),
            RenderTransformOrigin = new Point(0.5, 0.5),
            RenderTransform = new RotateTransform(_rulerAngle),
            Cursor = Cursors.SizeAll,
            Child = canvas
        };
        Canvas.SetLeft(border, _rulerX);
        Canvas.SetTop(border, _rulerY);

        bool dragging = false;
        Point last = default;
        border.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject src && (IsDescendantOf(src, closeBtn) || IsDescendantOf(src, rotThumb)))
                return;
            dragging = true;
            last = e.GetPosition(GeometryOverlayCanvas);
            border.CaptureMouse();
            e.Handled = true;
        };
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
        var grid = new Grid { Width = 300, Height = 155 };
        for (int deg = 0; deg <= 180; deg += 15)
        {
            double rad = deg * Math.PI / 180.0;
            double x1 = 150 + Math.Cos(rad) * 140;
            double y1 = 148 - Math.Sin(rad) * 140;
            double x2 = 150 + Math.Cos(rad) * 124;
            double y2 = 148 - Math.Sin(rad) * 124;
            grid.Children.Add(new Line
            {
                X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
                Stroke = new SolidColorBrush(Color.FromRgb(226, 232, 240)),
                StrokeThickness = deg % 45 == 0 ? 2 : 1
            });
        }
        grid.Children.Add(new TextBlock
        {
            Text = "PROTRACTOR 180°",
            Foreground = new SolidColorBrush(Color.FromRgb(166, 176, 194)),
            FontSize = 11,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 0, 12)
        });

        var closeBtn = CreateKitCloseButton("Hide Protractor", ToggleProtractor);
        closeBtn.HorizontalAlignment = HorizontalAlignment.Left;
        closeBtn.VerticalAlignment = VerticalAlignment.Bottom;
        closeBtn.Margin = new Thickness(14, 0, 0, 10);
        grid.Children.Add(closeBtn);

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
        border.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject src && (IsDescendantOf(src, closeBtn) || IsDescendantOf(src, rotBtn)))
                return;
            dragging = true;
            last = e.GetPosition(GeometryOverlayCanvas);
            border.CaptureMouse();
            e.Handled = true;
        };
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

    private Grid CreateCompassVisual()
    {
        var root = new Grid { Width = 360, Height = 360 };
        var ring = new Ellipse
        {
            Width = _compassRadius * 2,
            Height = _compassRadius * 2,
            Stroke = new SolidColorBrush(Color.FromArgb(170, 79, 139, 255)),
            StrokeThickness = 2,
            StrokeDashArray = [4, 3],
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };
        root.Children.Add(ring);

        var pivot = new Border
        {
            Width = 28, Height = 28, CornerRadius = new CornerRadius(14),
            Background = new SolidColorBrush(Color.FromRgb(79, 139, 255)),
            Cursor = Cursors.SizeAll,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
            ToolTip = "Drag pivot to move compass",
            Child = new TextBlock { Text = "⊕", Foreground = Brushes.White, FontSize = 14, HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center }
        };
        bool dragging = false;
        Point last = default;
        pivot.MouseLeftButtonDown += (_, e) => { dragging = true; last = e.GetPosition(GeometryOverlayCanvas); pivot.CaptureMouse(); e.Handled = true; };
        pivot.MouseMove += (_, e) =>
        {
            if (!dragging) return;
            var cur = e.GetPosition(GeometryOverlayCanvas);
            _compassX += cur.X - last.X;
            _compassY += cur.Y - last.Y;
            Canvas.SetLeft(root, _compassX);
            Canvas.SetTop(root, _compassY);
            last = cur;
        };
        pivot.MouseLeftButtonUp += (_, _) => { dragging = false; pivot.ReleaseMouseCapture(); };
        root.Children.Add(pivot);

        var bottomBar = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Bottom
        };

        var drawBtn = new Button
        {
            Content = $"Draw Circle (r={(int)_compassRadius})",
            Background = new SolidColorBrush(Color.FromRgb(30, 33, 40)),
            Foreground = Brushes.White,
            BorderBrush = new SolidColorBrush(Color.FromRgb(79, 139, 255)),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(10, 4, 10, 4),
            FontSize = 11,
            Cursor = Cursors.Hand
        };
        drawBtn.Click += (_, _) =>
        {
            double cx = _compassX + 180;
            double cy = _compassY + 180;
            var sh = new BoardShapeData
            {
                ShapeType = ToolType.ShapeCircle,
                Start = new Point(cx - _compassRadius, cy - _compassRadius),
                End = new Point(cx + _compassRadius, cy + _compassRadius),
                Color = GetKitStrokeColor(),
                StrokeWidth = Math.Max(2.5, _strokeThickness)
            };
            CurrentPage.Shapes.Add(sh);
            CurrentPage.RecordCommand(new ShapeAddedCommand(sh));
            RebuildShapesAndImages();
        };
        bottomBar.Children.Add(drawBtn);

        var closeBtn = CreateKitCloseButton("Hide Compass", ToggleCompass);
        closeBtn.Margin = new Thickness(6, 0, 0, 0);
        bottomBar.Children.Add(closeBtn);
        root.Children.Add(bottomBar);

        var radiusThumb = new Thumb
        {
            Width = 18, Height = 18,
            Background = new SolidColorBrush(Color.FromRgb(16, 185, 129)),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            Cursor = Cursors.SizeWE,
            ToolTip = "Drag to resize radius"
        };
        radiusThumb.DragDelta += (_, e) =>
        {
            _compassRadius = Math.Clamp(_compassRadius + e.HorizontalChange, 40, 170);
            ring.Width = _compassRadius * 2;
            ring.Height = _compassRadius * 2;
            drawBtn.Content = $"Draw Circle (r={(int)_compassRadius})";
        };
        root.Children.Add(radiusThumb);

        Canvas.SetLeft(root, _compassX);
        Canvas.SetTop(root, _compassY);
        return root;
    }

    private Border CreateAxesVisual()
    {
        var grid = new Grid { Width = _axesSize, Height = _axesSize };
        var axesCanvas = new Canvas { Width = _axesSize, Height = _axesSize, IsHitTestVisible = false };

        void RedrawAxes(double size)
        {
            axesCanvas.Width = size;
            axesCanvas.Height = size;
            axesCanvas.Children.Clear();

            double pad = 22;
            double mid = size / 2.0;
            var axisBrush = new SolidColorBrush(Color.FromRgb(226, 232, 240));
            var tickBrush = new SolidColorBrush(Color.FromRgb(148, 163, 184));

            // X and Y main lines
            axesCanvas.Children.Add(new Line { X1 = pad, Y1 = mid, X2 = size - pad, Y2 = mid, Stroke = axisBrush, StrokeThickness = 2.0 });
            axesCanvas.Children.Add(new Line { X1 = mid, Y1 = pad, X2 = mid, Y2 = size - pad, Stroke = axisBrush, StrokeThickness = 2.0 });

            // Arrowheads (+X, -X, +Y, -Y)
            void AddHead(double x1, double y1, double x2, double y2)
            {
                double ang = Math.Atan2(y2 - y1, x2 - x1);
                const double len = 9;
                const double spread = 0.48;
                axesCanvas.Children.Add(new Line { X1 = x2, Y1 = y2, X2 = x2 - len * Math.Cos(ang - spread), Y2 = y2 - len * Math.Sin(ang - spread), Stroke = axisBrush, StrokeThickness = 2.0 });
                axesCanvas.Children.Add(new Line { X1 = x2, Y1 = y2, X2 = x2 - len * Math.Cos(ang + spread), Y2 = y2 - len * Math.Sin(ang + spread), Stroke = axisBrush, StrokeThickness = 2.0 });
            }
            AddHead(pad, mid, size - pad, mid);
            AddHead(size - pad, mid, pad, mid);
            AddHead(mid, size - pad, mid, pad);
            AddHead(mid, pad, mid, size - pad);

            // Tick marks every 30px from origin
            for (double d = 30; d < mid - pad - 12; d += 30)
            {
                axesCanvas.Children.Add(new Line { X1 = mid + d, Y1 = mid - 4, X2 = mid + d, Y2 = mid + 4, Stroke = tickBrush, StrokeThickness = 1.2 });
                axesCanvas.Children.Add(new Line { X1 = mid - d, Y1 = mid - 4, X2 = mid - d, Y2 = mid + 4, Stroke = tickBrush, StrokeThickness = 1.2 });
                axesCanvas.Children.Add(new Line { X1 = mid - 4, Y1 = mid + d, X2 = mid + 4, Y2 = mid + d, Stroke = tickBrush, StrokeThickness = 1.2 });
                axesCanvas.Children.Add(new Line { X1 = mid - 4, Y1 = mid - d, X2 = mid + 4, Y2 = mid - d, Stroke = tickBrush, StrokeThickness = 1.2 });
            }

            var lblX = new TextBlock { Text = "X", Foreground = axisBrush, FontSize = 12, FontWeight = FontWeights.Bold };
            Canvas.SetLeft(lblX, size - pad - 4);
            Canvas.SetTop(lblX, mid + 6);
            axesCanvas.Children.Add(lblX);

            var lblY = new TextBlock { Text = "Y", Foreground = axisBrush, FontSize = 12, FontWeight = FontWeights.Bold };
            Canvas.SetLeft(lblY, mid + 8);
            Canvas.SetTop(lblY, pad - 4);
            axesCanvas.Children.Add(lblY);

            var lblO = new TextBlock { Text = "O", Foreground = tickBrush, FontSize = 11, FontWeight = FontWeights.SemiBold };
            Canvas.SetLeft(lblO, mid + 5);
            Canvas.SetTop(lblO, mid + 4);
            axesCanvas.Children.Add(lblO);
        }

        RedrawAxes(_axesSize);
        grid.Children.Add(axesCanvas);

        var closeBtn = CreateKitCloseButton("Hide Coordinate Axes", ToggleAxes);
        closeBtn.HorizontalAlignment = HorizontalAlignment.Right;
        closeBtn.VerticalAlignment = VerticalAlignment.Top;
        closeBtn.Margin = new Thickness(0, 8, 8, 0);
        grid.Children.Add(closeBtn);

        var resizeThumb = new Thumb
        {
            Width = 20, Height = 20,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Margin = new Thickness(0, 0, 6, 6),
            Cursor = Cursors.SizeNWSE,
            ToolTip = "Drag to resize axes"
        };
        var thumbBorder = new FrameworkElementFactory(typeof(Border));
        thumbBorder.SetValue(Border.BackgroundProperty, new SolidColorBrush(Color.FromRgb(77, 139, 255)));
        thumbBorder.SetValue(Border.CornerRadiusProperty, new CornerRadius(10));
        thumbBorder.SetValue(Border.BorderBrushProperty, Brushes.White);
        thumbBorder.SetValue(Border.BorderThicknessProperty, new Thickness(1.2));
        resizeThumb.Template = new ControlTemplate(typeof(Thumb)) { VisualTree = thumbBorder };
        grid.Children.Add(resizeThumb);

        var border = new Border
        {
            Width = _axesSize, Height = _axesSize,
            CornerRadius = new CornerRadius(12),
            Background = new SolidColorBrush(Color.FromArgb(145, 22, 26, 34)),
            BorderBrush = new SolidColorBrush(Color.FromArgb(190, 77, 139, 255)),
            BorderThickness = new Thickness(1.5),
            Cursor = Cursors.SizeAll,
            Child = grid
        };
        Canvas.SetLeft(border, _axesX);
        Canvas.SetTop(border, _axesY);

        resizeThumb.DragDelta += (_, e) =>
        {
            double delta = Math.Abs(e.HorizontalChange) >= Math.Abs(e.VerticalChange) ? e.HorizontalChange : e.VerticalChange;
            _axesSize = Math.Clamp(_axesSize + delta, 200, 720);
            border.Width = _axesSize;
            border.Height = _axesSize;
            grid.Width = _axesSize;
            grid.Height = _axesSize;
            RedrawAxes(_axesSize);
        };

        bool dragging = false;
        Point last = default;
        border.MouseLeftButtonDown += (_, e) =>
        {
            if (e.OriginalSource is DependencyObject src && (IsDescendantOf(src, closeBtn) || IsDescendantOf(src, resizeThumb)))
                return;
            dragging = true;
            last = e.GetPosition(GeometryOverlayCanvas);
            border.CaptureMouse();
            e.Handled = true;
        };
        border.MouseMove += (_, e) =>
        {
            if (!dragging) return;
            var cur = e.GetPosition(GeometryOverlayCanvas);
            _axesX += cur.X - last.X;
            _axesY += cur.Y - last.Y;
            Canvas.SetLeft(border, _axesX);
            Canvas.SetTop(border, _axesY);
            last = cur;
        };
        border.MouseLeftButtonUp += (_, _) => { dragging = false; border.ReleaseMouseCapture(); };
        return border;
    }

    #endregion

    #region Pan, Zoom, Multi-Touch & Palm Rejection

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
        if (BackgroundLayer.Background is DrawingBrush db)
            db.Transform = new MatrixTransform(_boardMatrix);
        var sel = BoardInkCanvas.GetSelectedStrokes();
        PostToHud(new
        {
            type = "sync-state",
            zoomScale = _boardMatrix.M11,
            lassoVisible = sel.Count > 0,
            lassoBounds = sel.Count > 0 ? GetSelectionScreenBounds() : null
        });
    }

    private static bool IsDescendantOf(DependencyObject? source, DependencyObject ancestor)
    {
        while (source != null)
        {
            if (ReferenceEquals(source, ancestor)) return true;
            source = source is Visual || source is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(source)
                : LogicalTreeHelper.GetParent(source);
        }
        return false;
    }

    private void BoardViewport_PreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        PostToHud(new { type = "close-orb" });

        // Let interactive text boxes, sticky notes, and geometry tools handle their own input
        if (e.OriginalSource is DependencyObject src &&
            (IsDescendantOf(src, TextOverlayCanvas) || IsDescendantOf(src, GeometryOverlayCanvas)))
        {
            return;
        }

        DeselectAllKitElements();

        // Restore active editing mode when using a real mouse after touch-lock or palm-eraser
        if (e.StylusDevice == null && !_isPinching && !_isPalmErasing && BoardInkCanvas.EditingMode != _savedInkMode)
        {
            BoardInkCanvas.EditingMode = _savedInkMode;
        }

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

        if (_currentTool == ToolType.Snip)
        {
            ClearSnipSelection();
            _isSnipping = true;
            _snipStartPt = e.GetPosition(BoardViewport);
            _snipEndPt = _snipStartPt;
            DrawSnipMarquee(_snipStartPt, _snipEndPt);
            BoardViewport.CaptureMouse();
            e.Handled = true;
            return;
        }

        if (_currentTool is ToolType.LaserRed or ToolType.LaserBlue)
        {
            _isLasering = true;
            _laserPoints.Add((e.GetPosition(LaserCanvas), DateTime.UtcNow));
            if (!_laserTimer.IsEnabled) _laserTimer.Start();
            BoardViewport.CaptureMouse();
            e.Handled = true;
            return;
        }

        if (_currentTool == ToolType.EraserStroke || _currentTool == ToolType.EraserPoint)
        {
            _pendingErasedStrokes.Clear();
            _pendingErasedStrokes.AddRange(CurrentPage.Strokes);
        }

        if (BoardInkCanvas.EditingMode == InkCanvasEditingMode.Ink)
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
    }

    private void BoardViewport_PreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_isInkingNow && _quickShapeEnabled)
        {
            var pt = e.GetPosition(BoardViewport);
            if ((pt - _lastInkMovePt).Length > 8)
            {
                _lastInkMovePt = pt;
                _quickShapeHoldTimer.Stop();
                _quickShapeHoldTimer.Start();
            }
        }

        if (_isPanning)
        {
            var cur = e.GetPosition(BoardViewport);
            var delta = cur - _lastPanPoint;
            _boardMatrix.Translate(delta.X, delta.Y);
            ApplyBoardTransform();
            _lastPanPoint = cur;
            e.Handled = true;
            return;
        }

        if (_isSnipping)
        {
            _snipEndPt = e.GetPosition(BoardViewport);
            DrawSnipMarquee(_snipStartPt, _snipEndPt);
            e.Handled = true;
            return;
        }

        if (_isLasering)
        {
            _laserPoints.Add((e.GetPosition(LaserCanvas), DateTime.UtcNow));
            e.Handled = true;
        }
    }

    private void BoardViewport_PreviewMouseUp(object sender, MouseButtonEventArgs e)
    {
        _isInkingNow = false;
        _quickShapeHoldTimer.Stop();

        if (_isPanning)
        {
            _isPanning = false;
            BoardViewport.ReleaseMouseCapture();
            e.Handled = true;
            return;
        }

        if (_isSnipping)
        {
            _isSnipping = false;
            _snipEndPt = e.GetPosition(BoardViewport);
            BoardViewport.ReleaseMouseCapture();
            FinishSnipCapture(_snipStartPt, _snipEndPt);
            e.Handled = true;
            return;
        }

        if (_isLasering)
        {
            _isLasering = false;
            BoardViewport.ReleaseMouseCapture();
            e.Handled = true;
        }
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
        PostToHud(new { type = "close-orb" });

        if (e.OriginalSource is DependencyObject src &&
            (IsDescendantOf(src, TextOverlayCanvas) || IsDescendantOf(src, GeometryOverlayCanvas)))
        {
            return;
        }

        DeselectAllKitElements();

        var tp = e.GetTouchPoint(BoardViewport);
        bool isWidePalm = tp.Bounds.Width > 32 || tp.Bounds.Height > 32;

        if (isWidePalm && !_stylusActive)
        {
            if (_palmEraserMode)
            {
                _isPalmErasing = true;
                _pendingErasedStrokes.Clear();
                _pendingErasedStrokes.AddRange(CurrentPage.Strokes);
                BoardInkCanvas.EditingMode = InkCanvasEditingMode.EraseByStroke;
                return;
            }
            BoardInkCanvas.EditingMode = InkCanvasEditingMode.None;
            e.Handled = true;
            return;
        }

        if (_touchLocked && !_stylusActive)
            BoardInkCanvas.EditingMode = InkCanvasEditingMode.None;

        _activeTouches[e.TouchDevice.Id] = tp.Position;

        if (_activeTouches.Count >= 2)
        {
            _panTouchId = null;
            _isPinching = true;
            BoardInkCanvas.EditingMode = InkCanvasEditingMode.None;

            var pts = _activeTouches.Values.Take(2).ToArray();
            _initialPinchDistance = Math.Max(10, (pts[0] - pts[1]).Length);
            _initialPinchCenter = new Point((pts[0].X + pts[1].X) / 2, (pts[0].Y + pts[1].Y) / 2);
            _initialPinchMatrix = _boardMatrix;
            e.Handled = true;
        }
        else if (_currentTool == ToolType.Snip && _activeTouches.Count == 1 && !_stylusActive)
        {
            ClearSnipSelection();
            _isSnipping = true;
            _snipTouchId = e.TouchDevice.Id;
            _snipStartPt = tp.Position;
            _snipEndPt = tp.Position;
            DrawSnipMarquee(_snipStartPt, _snipEndPt);
            e.Handled = true;
        }
        else if (_currentTool == ToolType.Hand && _activeTouches.Count == 1 && !_stylusActive)
        {
            _panTouchId = e.TouchDevice.Id;
            _lastPanPoint = tp.Position;
            e.Handled = true;
        }
    }

    private void BoardViewport_PreviewTouchMove(object sender, TouchEventArgs e)
    {
        if (!_activeTouches.ContainsKey(e.TouchDevice.Id)) return;
        Point curPos = e.GetTouchPoint(BoardViewport).Position;
        _activeTouches[e.TouchDevice.Id] = curPos;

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
        else if (_isSnipping && _snipTouchId == e.TouchDevice.Id && _activeTouches.Count == 1)
        {
            _snipEndPt = curPos;
            DrawSnipMarquee(_snipStartPt, _snipEndPt);
            e.Handled = true;
        }
        else if (_panTouchId == e.TouchDevice.Id && _currentTool == ToolType.Hand && _activeTouches.Count == 1)
        {
            var delta = curPos - _lastPanPoint;
            _boardMatrix.Translate(delta.X, delta.Y);
            ApplyBoardTransform();
            _lastPanPoint = curPos;
            e.Handled = true;
        }
    }

    private void BoardViewport_PreviewTouchUp(object sender, TouchEventArgs e)
    {
        _activeTouches.Remove(e.TouchDevice.Id);
        if (_isSnipping && _snipTouchId == e.TouchDevice.Id)
        {
            _isSnipping = false;
            _snipTouchId = null;
            FinishSnipCapture(_snipStartPt, _snipEndPt);
            e.Handled = true;
        }
        if (_panTouchId == e.TouchDevice.Id)
        {
            _panTouchId = null;
            e.Handled = true;
        }
        if (_isPalmErasing)
        {
            _isPalmErasing = false;
            BoardInkCanvas.EditingMode = _savedInkMode;
        }
        if (_isPinching && _activeTouches.Count < 2)
        {
            _isPinching = false;
            SetActiveTool(_currentTool);
        }
        else if (_activeTouches.Count == 0 && !_isPinching && !_isPalmErasing && BoardInkCanvas.EditingMode != _savedInkMode)
        {
            BoardInkCanvas.EditingMode = _savedInkMode;
        }
    }

    private void Window_PreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is TextBox) return;

        if ((Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (e.Key == Key.Z) { UndoAction(); e.Handled = true; }
            else if (e.Key == Key.Y) { RedoAction(); e.Handled = true; }
            else if (e.Key == Key.D0 || e.Key == Key.NumPad0) { ResetZoomTo100(); e.Handled = true; }
        }
        else if (e.Key == Key.Delete || e.Key == Key.Back)
        {
            if (BoardInkCanvas.GetSelectedStrokes().Count > 0)
            {
                DeleteSelectedStrokes();
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Escape)
        {
            if (_pendingSnipPngBytes != null || _isSnipping)
            {
                ClearSnipSelection();
                e.Handled = true;
            }
            else if (BoardInkCanvas.GetSelectedStrokes().Count > 0)
            {
                BoardInkCanvas.Select(new StrokeCollection());
                SyncLassoHudState();
                e.Handled = true;
            }
        }
        else if (e.Key == Key.Left && _currentPageIndex > 0) { LoadPage(_currentPageIndex - 1); e.Handled = true; }
        else if (e.Key == Key.Right && _currentPageIndex < _pages.Count - 1) { LoadPage(_currentPageIndex + 1); e.Handled = true; }
    }

    #endregion

    #region Window Controls

    private void MinimizeWinBtn_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeRestoreWinBtn_Click(object sender, RoutedEventArgs e)
        => WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;

    private void CloseWinBtn_Click(object sender, RoutedEventArgs e) => Close();

    #endregion

    #region Files (.cboard, PDF, PPTX, Image, Export, Share, Smart Ink, Updater)

    private async Task OpenCboardProjectAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open Captnz Board Project",
            Filter = "Captnz Board Project (*.cboard)|*.cboard"
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            SendToastToHud("Opening project...", 4000);
            byte[] bytes = await File.ReadAllBytesAsync(dlg.FileName);
            var (pages, idx, sessions) = await CboardProjectService.DeserializeProjectAsync(bytes);
            foreach (var kv in sessions)
                PdfImportService.RegisterSession(kv.Value);
            _pages.Clear();
            _pages.AddRange(pages);
            CboardProjectService.AddRecentFile(dlg.FileName, "cboard");
            LoadPage(idx);
            SendToastToHud($"Opened: {System.IO.Path.GetFileName(dlg.FileName)}");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not open .cboard project:\n{ex.Message}", "Open Project", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task SaveCboardProjectAsync()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Save Captnz Board Project",
            Filter = "Captnz Board Project (*.cboard)|*.cboard",
            FileName = $"CaptnzBoard_{DateTime.Now:yyyyMMdd_HHmm}.cboard"
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            byte[] bytes = CboardProjectService.SerializeProject(_pages, _currentPageIndex, PdfImportService.GetAllSessions());
            await File.WriteAllBytesAsync(dlg.FileName, bytes);
            CboardProjectService.AddRecentFile(dlg.FileName, "cboard");
            SyncHudState();
            SendToastToHud("Project saved (.cboard)");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Could not save .cboard project:\n{ex.Message}", "Save Project", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task RestoreRecoverySessionAsync()
    {
        try
        {
            if (!CboardProjectService.HasRecoveryFile()) return;
            byte[] bytes = await File.ReadAllBytesAsync(CboardProjectService.RecoveryFilePath);
            var (pages, idx, sessions) = await CboardProjectService.DeserializeProjectAsync(bytes);
            foreach (var kv in sessions)
                PdfImportService.RegisterSession(kv.Value);
            _pages.Clear();
            _pages.AddRange(pages);
            LoadPage(idx);
            SendToastToHud("Previous session restored");
        }
        catch { }
    }

    private async Task PickAndOpenPdfAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open PDF",
            Filter = "PDF Documents (*.pdf)|*.pdf"
        };
        if (dlg.ShowDialog(this) != true) return;

        await OpenPdfLazilyAsync(dlg.FileName);
        CboardProjectService.AddRecentFile(dlg.FileName, "pdf");
        SyncHudState();
    }

    private async Task PickAndOpenPptAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Open PPT / PPTX",
            Filter = "PowerPoint (*.ppt;*.pptx)|*.ppt;*.pptx"
        };
        if (dlg.ShowDialog(this) != true) return;

        await OpenPptFileAsync(dlg.FileName);
    }

    private async Task OpenPptFileAsync(string pptPath)
    {
        try
        {
            SendToastToHud("Importing presentation...", 15000);
            var progress = new Progress<string>(status =>
            {
                Dispatcher.Invoke(() => SendToastToHud(status, 15000));
            });

            var res = await PptImportService.ImportAsync(pptPath, progress);
            if (!string.IsNullOrEmpty(res.ConvertedPdfPath) && File.Exists(res.ConvertedPdfPath))
            {
                await OpenPdfLazilyAsync(res.ConvertedPdfPath);
                SendToastToHud($"Imported presentation via {res.EngineUsed}", 2600);
            }
            else if (res.NativeSlides.Count > 0)
            {
                InsertImportedPages(res.NativeSlides);
                SendToastToHud($"Imported {res.NativeSlides.Count} slides ({res.EngineUsed})", 2600);
            }
            else
            {
                throw new InvalidOperationException("No slides could be extracted from the presentation.");
            }
            CboardProjectService.AddRecentFile(pptPath, "ppt");
            SyncHudState();
        }
        catch (Exception ex)
        {
            SendToastToHud($"PPT import failed: {ex.Message}", 4500);
            MessageBox.Show(this, $"PowerPoint import failed:\n{ex.Message}", "Import Presentation", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task PickAndImportImageAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Image",
            Filter = "Images (*.png;*.jpg;*.jpeg;*.webp;*.bmp)|*.png;*.jpg;*.jpeg;*.webp;*.bmp"
        };
        if (dlg.ShowDialog(this) != true) return;

        try
        {
            byte[] bytes = await File.ReadAllBytesAsync(dlg.FileName);
            var bmp = BytesToBitmapImage(bytes);
            double maxW = 720;
            double scale = bmp.PixelWidth > maxW ? maxW / bmp.PixelWidth : 1.0;
            PlaceImageBytesCentered(bytes, bmp.PixelWidth * scale, bmp.PixelHeight * scale);
            CboardProjectService.AddRecentFile(dlg.FileName, "image");
            SyncHudState();
            SendToastToHud("Image added to board");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Image import failed:\n{ex.Message}", "Import", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task OpenRecentFileAsync(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            SendToastToHud("File not found on disk", 2200);
            return;
        }
        string ext = System.IO.Path.GetExtension(path).ToLowerInvariant();
        if (ext == ".cboard")
        {
            byte[] bytes = await File.ReadAllBytesAsync(path);
            var (pages, idx, sessions) = await CboardProjectService.DeserializeProjectAsync(bytes);
            foreach (var kv in sessions) PdfImportService.RegisterSession(kv.Value);
            _pages.Clear();
            _pages.AddRange(pages);
            LoadPage(idx);
        }
        else if (ext == ".pdf")
        {
            await OpenPdfLazilyAsync(path);
        }
        else if (ext is ".ppt" or ".pptx")
        {
            await OpenPptFileAsync(path);
        }
        else if (ext is ".png" or ".jpg" or ".jpeg" or ".webp" or ".bmp")
        {
            byte[] bytes = await File.ReadAllBytesAsync(path);
            var bmp = BytesToBitmapImage(bytes);
            double maxW = 720;
            double scale = bmp.PixelWidth > maxW ? maxW / bmp.PixelWidth : 1.0;
            PlaceImageBytesCentered(bytes, bmp.PixelWidth * scale, bmp.PixelHeight * scale);
            SendToastToHud("Image added to board");
        }
    }

    private async Task OpenPdfLazilyAsync(string pdfPath)
    {
        SendToastToHud("Opening PDF...", 5000);
        var session = await PdfImportService.OpenLazyAsync(pdfPath);
        if (session == null || session.PageCount == 0)
        {
            SendToastToHud("Could not open PDF", 2400);
            return;
        }

        var newPages = new List<BoardPage>((int)session.PageCount);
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
        SendToastToHud($"Opened {session.PageCount}-page PDF");
    }

    private void InsertImportedPages(List<BoardPage> newPages)
    {
        if (newPages.Count == 0) return;
        bool currentIsEmpty = _pages.Count == 1
            && CurrentPage.Strokes.Count == 0
            && CurrentPage.Shapes.Count == 0
            && CurrentPage.Texts.Count == 0
            && CurrentPage.Images.Count == 0
            && CurrentPage.BackgroundImageBytes == null
            && string.IsNullOrEmpty(CurrentPage.PdfSessionId);

        if (currentIsEmpty)
        {
            _pages.Clear();
            _pages.AddRange(newPages);
            ResetZoomTo100();
            LoadPage(0);
        }
        else
        {
            int insertAt = _currentPageIndex + 1;
            _pages.InsertRange(insertAt, newPages);
            ResetZoomTo100();
            LoadPage(insertAt);
        }
    }

    private async Task ExportPdfAsync()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Export Board as Vector PDF",
            Filter = "PDF Document (*.pdf)|*.pdf",
            FileName = $"CaptnzBoard_{DateTime.Now:yyyyMMdd_HHmm}.pdf"
        };
        if (dlg.ShowDialog(this) != true) return;

        SendToastToHud("Exporting high-resolution PDF...", 8000);
        try
        {
            await PdfExportService.ExportPagesToPdfAsync(_pages, dlg.FileName);
            SendToastToHud("PDF exported successfully");
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Export failed: {ex.Message}", "Export PDF", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task ShareBoardAsync()
    {
        SendToastToHud("Creating shareable QR code...", 8000);
        try
        {
            string tempPdf = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"Captnz_Board_{DateTime.Now:HHmmss}.pdf");
            await PdfExportService.ExportPagesToPdfAsync(_pages, tempPdf);
            var shareResult = await HybridShareService.SharePdfAsync(tempPdf);

            string initialText = string.Join(Environment.NewLine, CurrentPage.Texts.Select(t => t.Text).Where(t => !string.IsNullOrWhiteSpace(t)));
            var qrWin = new QrShareWindow(
                shareResult,
                tempPdf,
                initialText,
                onSavePdf: () => _ = ExportPdfAsync(),
                onSaveCboard: () => _ = SaveCboardProjectAsync())
            { Owner = this };
            qrWin.ShowDialog();
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"QR Share failed: {ex.Message}", "Share Board", MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private async Task<string?> RunWebViewTesseractFallbackAsync(string pngDataUrl, string langCode)
    {
        if (!_hudReady || HudWebView.CoreWebView2 == null) return null;

        string reqId = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingOcrRequests[reqId] = tcs;

        PostToHud(new
        {
            type = "run-tesseract-ocr",
            requestId = reqId,
            imageDataUrl = pngDataUrl,
            lang = langCode
        });

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        using (cts.Token.Register(() => tcs.TrySetResult(null)))
        {
            try
            {
                return await tcs.Task;
            }
            finally
            {
                _pendingOcrRequests.TryRemove(reqId, out _);
            }
        }
    }

    private async Task ConvertSelectedOrAllStrokesToTextAsync()
    {
        var selected = BoardInkCanvas.GetSelectedStrokes();
        List<Stroke> targetStrokes;
        if (selected.Count > 0)
        {
            targetStrokes = selected.ToList();
        }
        else
        {
            var recentActive = _recentSmartInkStrokes.Where(s => CurrentPage.Strokes.Contains(s)).ToList();
            targetStrokes = recentActive.Count > 0 ? recentActive : CurrentPage.Strokes.ToList();
        }

        if (targetStrokes.Count == 0)
        {
            SendToastToHud("Write or select ink first", 1800);
            return;
        }

        SendToastToHud("Recognizing handwriting offline...", 6000);
        try
        {
            var result = await _smartInkService.RecognizeStrokesWithFallbackAsync(
                targetStrokes,
                RunWebViewTesseractFallbackAsync);

            if (result == null || string.IsNullOrWhiteSpace(result.Text))
            {
                SendToastToHud("No handwriting detected", 2200);
                return;
            }

            Color textColor = targetStrokes[0].DrawingAttributes.Color;
            if (textColor.A < 200)
                textColor = Color.FromRgb(textColor.R, textColor.G, textColor.B);

            var textData = new BoardTextData
            {
                Text = result.Text,
                X = Math.Max(16, result.Bounds.X),
                Y = Math.Max(16, result.Bounds.Y),
                Width = Math.Max(220, result.Bounds.Width + 48),
                Height = Math.Max(68, result.Bounds.Height + 28),
                FontSize = Math.Clamp(result.Bounds.Height * 0.44, 22, 52),
                Color = textColor
            };

            var cmd = new SmartInkConvertCommand(targetStrokes, textData);
            _suppressStrokeEvents = true;
            if (selected.Count > 0)
                BoardInkCanvas.Select(new StrokeCollection());
            cmd.Redo(CurrentPage);
            _suppressStrokeEvents = false;
            CurrentPage.RecordCommand(cmd);

            foreach (var s in targetStrokes)
                _recentSmartInkStrokes.Remove(s);

            AddTextControlToCanvas(textData, focus: true);
            PostToHud(new
            {
                type = "sync-state",
                smartInkLast = result.Text,
                smartChipVisible = false,
                lassoVisible = false
            });
            SendToastToHud("Handwriting converted to text", 1600);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, $"Smart Ink error: {ex.Message}", "Smart Ink", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async Task CheckForUpdatesInBackgroundAsync()
    {
        var info = await GitHubUpdateService.CheckForUpdateAsync();
        if (info == null) return;
        _pendingUpdate = info;
        PostToHud(new { type = "update-available", version = info.Version });
    }

    private async Task InstallPendingUpdateAsync()
    {
        if (_pendingUpdate == null) return;
        SendToastToHud("Downloading update...", 15000);
        try
        {
            await GitHubUpdateService.DownloadAndRunInstallerAsync(_pendingUpdate);
        }
        catch
        {
            SendToastToHud("Update download failed", 3000);
        }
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

    #endregion
}
