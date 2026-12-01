using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using CaptnzBoard.Models;

namespace CaptnzBoard.Controls;

public partial class EditableTextBoxControl : UserControl
{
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
        InnerTextBox.Foreground = new SolidColorBrush(data.Color);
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
        ChromeBorder.BorderThickness = visible ? new Thickness(1.5) : new Thickness(0);
        ChromeBorder.Background = visible
            ? new SolidColorBrush(Color.FromArgb(30, 15, 23, 42))
            : Brushes.Transparent;
    }

    public void ApplyStyle(Color color, double fontSize)
    {
        Data.Color = color;
        Data.FontSize = fontSize;
        InnerTextBox.Foreground = new SolidColorBrush(color);
        InnerTextBox.FontSize = fontSize;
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
        // Keep chrome hidden when unfocused unless user hovers/clicks handle
        if (!IsMouseOver)
            SetChromeVisible(false);
    }

    private void MoveThumb_DragDelta(object sender, DragDeltaEventArgs e)
    {
        Data.X += e.HorizontalChange;
        Data.Y += e.VerticalChange;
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
