using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using CaptnzBoard.Models;

namespace CaptnzBoard.Controls;

public partial class InteractiveKitElementControl : UserControl
{
    public static bool SnapToGrid { get; set; }
    public BoardImageData Data { get; }
    public event Action<InteractiveKitElementControl>? DeleteRequested;
    public event Action<InteractiveKitElementControl>? Selected;

    private readonly double _aspectRatio;
    private bool _isSelected;

    public InteractiveKitElementControl(BoardImageData data, bool selectInitially = false)
    {
        InitializeComponent();
        Data = data;
        double safeW = Math.Max(MinWidth, data.Width);
        double safeH = Math.Max(MinHeight, data.Height);
        _aspectRatio = safeW / Math.Max(1.0, safeH);

        Width = safeW;
        Height = safeH;
        Canvas.SetLeft(this, data.X);
        Canvas.SetTop(this, data.Y);
        BoxRotate.Angle = data.RotationDeg;
        KitImage.Source = data.ToBitmapImage();

        SetSelected(selectInitially);

        MouseEnter += (_, _) =>
        {
            if (!_isSelected) ShowChrome(true);
        };
        MouseLeave += (_, _) =>
        {
            if (!_isSelected) ShowChrome(false);
        };
        PreviewTouchDown += (_, _) =>
        {
            SetSelected(true);
            Selected?.Invoke(this);
        };
    }

    public void SetSelected(bool selected)
    {
        _isSelected = selected;
        ShowChrome(selected);
    }

    private void ShowChrome(bool visible)
    {
        var vis = visible ? Visibility.Visible : Visibility.Collapsed;
        DeleteBtn.Visibility = vis;
        RotateThumb.Visibility = vis;
        ResizeThumb.Visibility = vis;
        ChromeBorder.BorderThickness = visible ? new Thickness(1.5) : new Thickness(0);
        ChromeBorder.Background = visible
            ? new SolidColorBrush(Color.FromArgb(26, 77, 139, 255))
            : Brushes.Transparent;
    }

    private void BodyDragThumb_DragStarted(object sender, DragStartedEventArgs e)
    {
        SetSelected(true);
        Selected?.Invoke(this);
    }

    private void Handle_DragStarted(object sender, DragStartedEventArgs e)
    {
        SetSelected(true);
        Selected?.Invoke(this);
    }

    private void BodyDragThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double nx = Data.X + e.HorizontalChange;
        double ny = Data.Y + e.VerticalChange;
        if (SnapToGrid)
        {
            nx = Math.Round(nx / 24.0) * 24.0;
            ny = Math.Round(ny / 24.0) * 24.0;
        }
        Data.X = nx;
        Data.Y = ny;
        Canvas.SetLeft(this, Data.X);
        Canvas.SetTop(this, Data.Y);
    }

    private void ResizeThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        double delta = Math.Abs(e.HorizontalChange) >= Math.Abs(e.VerticalChange)
            ? e.HorizontalChange
            : e.VerticalChange * _aspectRatio;

        double newW = Math.Clamp(Width + delta, MinWidth, 1600.0);
        double newH = newW / _aspectRatio;
        if (newH < MinHeight)
        {
            newH = MinHeight;
            newW = newH * _aspectRatio;
        }

        Width = newW;
        Height = newH;
        Data.Width = newW;
        Data.Height = newH;
    }

    private void RotateThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        Data.RotationDeg = (Data.RotationDeg + (e.HorizontalChange + e.VerticalChange) * 0.6) % 360.0;
        BoxRotate.Angle = Data.RotationDeg;
    }

    private void DeleteBtn_Click(object sender, RoutedEventArgs e)
    {
        e.Handled = true;
        DeleteRequested?.Invoke(this);
    }
}
