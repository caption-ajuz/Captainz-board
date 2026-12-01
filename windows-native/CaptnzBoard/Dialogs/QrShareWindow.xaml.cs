using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CaptnzBoard.Services;

namespace CaptnzBoard.Dialogs;

public partial class QrShareWindow : Window
{
    private readonly ShareResult _shareResult;
    private readonly string _tempPdfPath;
    private readonly Action _onSavePdf;
    private readonly Action _onSaveCboard;

    public QrShareWindow(
        ShareResult shareResult,
        string tempPdfPath,
        string initialTextForQr,
        Action onSavePdf,
        Action onSaveCboard)
    {
        InitializeComponent();
        _shareResult = shareResult;
        _tempPdfPath = tempPdfPath;
        _onSavePdf = onSavePdf;
        _onSaveCboard = onSaveCboard;

        QrImage.Source = shareResult.QrImage;
        UrlBox.Text = shareResult.Url;
        ProviderText.Text = shareResult.ProviderName;

        if (shareResult.IsLocalLan)
        {
            ModeBadge.Background = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            HintText.Text = "No internet required! Students on the same classroom Wi-Fi / hotspot can scan to download.";
        }

        if (!string.IsNullOrWhiteSpace(initialTextForQr))
        {
            ShareTextInput.Text = initialTextForQr;
        }
    }

    private void TabPdfBtn_Click(object sender, RoutedEventArgs e)
    {
        PdfPane.Visibility = Visibility.Visible;
        TextPane.Visibility = Visibility.Collapsed;
        TabPdfBtn.Background = new SolidColorBrush(Color.FromRgb(40, 53, 77));
        TabPdfBtn.Foreground = new SolidColorBrush(Color.FromRgb(79, 139, 255));
        TabTextBtn.Background = Brushes.Transparent;
        TabTextBtn.Foreground = new SolidColorBrush(Color.FromRgb(166, 176, 194));
    }

    private void TabTextBtn_Click(object sender, RoutedEventArgs e)
    {
        PdfPane.Visibility = Visibility.Collapsed;
        TextPane.Visibility = Visibility.Visible;
        TabTextBtn.Background = new SolidColorBrush(Color.FromRgb(40, 53, 77));
        TabTextBtn.Foreground = new SolidColorBrush(Color.FromRgb(79, 139, 255));
        TabPdfBtn.Background = Brushes.Transparent;
        TabPdfBtn.Foreground = new SolidColorBrush(Color.FromRgb(166, 176, 194));
    }

    private void ShareTextInput_TextChanged(object sender, TextChangedEventArgs e)
    {
        string txt = (ShareTextInput.Text ?? string.Empty).Trim();
        if (string.IsNullOrEmpty(txt))
        {
            TextQrImage.Visibility = Visibility.Collapsed;
            TextQrEmptyHint.Visibility = Visibility.Visible;
            return;
        }
        TextQrImage.Source = HybridShareService.GenerateQrBitmap(txt);
        TextQrImage.Visibility = Visibility.Visible;
        TextQrEmptyHint.Visibility = Visibility.Collapsed;
    }

    private void CopyBtn_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_shareResult.Url))
            Clipboard.SetText(_shareResult.Url);
    }

    private void NearbyShareBtn_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            if (File.Exists(_tempPdfPath))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{_tempPdfPath}\"")
                {
                    UseShellExecute = true
                });
            }
        }
        catch { }
    }

    private void SavePdfBtn_Click(object sender, RoutedEventArgs e)
    {
        _onSavePdf.Invoke();
    }

    private void SaveCboardBtn_Click(object sender, RoutedEventArgs e)
    {
        _onSaveCboard.Invoke();
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e) => Close();

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _shareResult.Dispose();
    }
}
