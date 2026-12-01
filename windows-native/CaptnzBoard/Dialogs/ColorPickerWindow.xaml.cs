using System.Windows;
using System.Windows.Media;

namespace CaptnzBoard.Dialogs;

public partial class ColorPickerWindow : Window
{
    private bool _updating;
    public Color SelectedColor { get; private set; }

    public ColorPickerWindow(Color initial)
    {
        InitializeComponent();
        SelectedColor = initial;
        _updating = true;
        SliderR.Value = initial.R;
        SliderG.Value = initial.G;
        SliderB.Value = initial.B;
        _updating = false;
        UpdatePreview();
    }

    private void Channel_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updating) return;
        SelectedColor = Color.FromRgb((byte)SliderR.Value, (byte)SliderG.Value, (byte)SliderB.Value);
        UpdatePreview();
    }

    private void HexBox_TextChanged(object sender, System.Windows.Controls.TextChangedEventArgs e)
    {
        if (_updating) return;
        try
        {
            string txt = HexBox.Text.Trim();
            if (!txt.StartsWith('#')) txt = "#" + txt;
            if (txt.Length == 7 && ColorConverter.ConvertFromString(txt) is Color c)
            {
                _updating = true;
                SelectedColor = c;
                SliderR.Value = c.R;
                SliderG.Value = c.G;
                SliderB.Value = c.B;
                PreviewSwatch.Background = new SolidColorBrush(c);
                ValR.Text = c.R.ToString();
                ValG.Text = c.G.ToString();
                ValB.Text = c.B.ToString();
                _updating = false;
            }
        }
        catch
        {
            // Ignore partial hex input
        }
    }

    private void UpdatePreview()
    {
        _updating = true;
        PreviewSwatch.Background = new SolidColorBrush(SelectedColor);
        ValR.Text = SelectedColor.R.ToString();
        ValG.Text = SelectedColor.G.ToString();
        ValB.Text = SelectedColor.B.ToString();
        HexBox.Text = $"#{SelectedColor.R:X2}{SelectedColor.G:X2}{SelectedColor.B:X2}";
        _updating = false;
    }

    private void ApplyBtn_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = true;
        Close();
    }

    private void CancelBtn_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
        Close();
    }
}
