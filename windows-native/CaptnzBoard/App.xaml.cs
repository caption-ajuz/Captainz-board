using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;

namespace CaptnzBoard;

public partial class App : Application
{
    public const string CurrentVersion = "1.1.6";

    protected override void OnStartup(StartupEventArgs e)
    {
        // Ensure hardware-accelerated DirectX rendering is enabled for 4K panels
        RenderOptions.ProcessRenderMode = RenderMode.Default;
        base.OnStartup(e);
    }
}
