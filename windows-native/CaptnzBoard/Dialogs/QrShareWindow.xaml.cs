using System.Windows;
using System.Windows.Media;
using CaptnzBoard.Services;

namespace CaptnzBoard.Dialogs;

public partial class QrShareWindow : Window
{
    private readonly ShareResult _shareResult;

    public QrShareWindow(ShareResult shareResult)
    {
        InitializeComponent();
        _shareResult = shareResult;
        QrImage.Source = shareResult.QrImage;
        UrlBox.Text = shareResult.Url;
        ProviderText.Text = shareResult.ProviderName;

        if (shareResult.IsLocalLan)
        {
            ModeBadge.Background = new SolidColorBrush(Color.FromRgb(16, 185, 129));
            HintText.Text = "No internet required! Students on the same classroom Wi-Fi / hotspot can scan to download.";
        }
    }

    private void CopyBtn_Click(object sender, RoutedEventArgs e)
    {
        Clipboard.SetText(_shareResult.Url);
    }

    private void CloseBtn_Click(object sender, RoutedEventArgs e)
    {
        Close();
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _shareResult.Dispose();
    }
}
