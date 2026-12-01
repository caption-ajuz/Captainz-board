using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Effects;
using CaptnzBoard.Models;

namespace CaptnzBoard.Controls;

public partial class EditableTextBoxControl : UserControl
{
    public static bool SnapToGrid { get; set; }
    public BoardTextData Data { get; }
    public event Action<EditableTextBoxControl>? DeleteRequested;
    public event Action<EditableTextBoxControl>? Selected;

    public EditableTextBoxControl(BoardTextData data)
    {
        InitializeComponent();
        Data = data;
        Width = data.Width;
        Height = data.Height;
        Canvas.SetLeft(this, data.X);
        Canvas.SetTop(this, data.Y);
        BoxRotate.Angle = data.RotationDeg;

        InnerTextBox.Text = data.Text;
        InnerTextBox.FontSize = data.FontSize;
        InnerTextBox.FontFamily = new FontFamily(data.FontFamily);
        InnerTextBox.FontWeight = data.IsBold ? FontWeights.Bold : FontWeights.Normal;
        InnerTextBox.FontStyle = data.IsItalic ? FontStyles.Italic : FontStyles.Normal;
        InnerTextBox.Foreground = new SolidColorBrush(data.Color);

        if (data.IsStickyNote)
        {
            ChromeBorder.Background = new SolidColorBrush(data.StickyBackground);
            ChromeBorder.Effect = new DropShadowEffect
            {
                BlurRadius = 16,
                ShadowDepth = 4,
                Opacity = 0.28,
                Color = Colors.Black
            };
        }

        SetChromeVisible(false);
    }

    public void FocusEditor()
    {
        SetChromeVisible(true);
        InnerTextBox.Focus();
        InnerTextBox.CaretIndex = InnerTextBox.Text.Length;
    }

    public void SetChromeVisible(bool visible)
    {
        var vis = visible ? Visibility.Visible : Visibility.Collapsed;
        MoveThumb.Visibility = vis;
        DeleteBtn.Visibility = vis;
        RotateThumb.Visibility = vis;
        ResizeThumb.Visibility = vis;
        FormatBar.Visibility = vis;

        if (Data.IsStickyNote)
        {
            ChromeBorder.BorderThickness = visible ? new Thickness(2) : new Thickness(0);
            ChromeBorder.Background = new SolidColorBrush(Data.StickyBackground);
        }
        else
        {
            ChromeBorder.BorderThickness = visible ? new Thickness(1.5) : new Thickness(0);
            ChromeBorder.Background = visible
                ? new SolidColorBrush(Color.FromArgb(38, 27, 30, 37))
                : Brushes.Transparent;
        }
    }

    public void ApplyStyle(Color color, double fontSize)
    {
        Data.Color = color;
        Data.FontSize = fontSize;
        InnerTextBox.Foreground = new SolidColorBrush(color);
        InnerTextBox.FontSize = fontSize;
    }

    private void BoldBtn_Click(object sender, RoutedEventArgs e)
    {
        Data.IsBold = !Data.IsBold;
        InnerTextBox.FontWeight = Data.IsBold ? FontWeights.Bold : FontWeights.Normal;
        BoldBtn.Foreground = new SolidColorBrush(Data.IsBold ? Color.FromRgb(77, 139, 255) : Color.FromRgb(245, 242, 235));
    }

    private void ItalicBtn_Click(object sender, RoutedEventArgs e)
    {
        Data.IsItalic = !Data.IsItalic;
        InnerTextBox.FontStyle = Data.IsItalic ? FontStyles.Italic : FontStyles.Normal;
        ItalicBtn.Foreground = new SolidColorBrush(Data.IsItalic ? Color.FromRgb(77, 139, 255) : Color.FromRgb(245, 242, 235));
    }

    private void FontDownBtn_Click(object sender, RoutedEventArgs e)
    {
        Data.FontSize = Math.Max(14, Data.FontSize - 3);
        InnerTextBox.FontSize = Data.FontSize;
    }

    private void FontUpBtn_Click(object sender, RoutedEventArgs e)
    {
        Data.FontSize = Math.Min(72, Data.FontSize + 3);
        InnerTextBox.FontSize = Data.FontSize;
    }

    private void InnerTextBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        Data.Text = InnerTextBox.Text;
    }

    private void InnerTextBox_GotFocus(object sender, RoutedEventArgs e)
    {
        SetChromeVisible(true);
        Selected?.Invoke(this);
    }

    private void InnerTextBox_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!IsMouseOver)
            SetChromeVisible(false);
    }

    private void MoveThumb_DragDelta(object sender, DragDeltaEventArgs e)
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
        double newW = Math.Max(MinWidth, Width + e.HorizontalChange);
        double newH = Math.Max(MinHeight, Height + e.VerticalChange);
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
        DeleteRequested?.Invoke(this);
    }
}
