using System.Windows.Controls;
using Microsoft.Extensions.DependencyInjection;
using SiteWindows.App.Ui;

namespace SiteWindows.App.Views;

public partial class BlazorPreviewPage : UserControl
{
    public BlazorPreviewPage()
    {
        var services = new ServiceCollection();
        services.AddWpfBlazorWebView();
        services.AddSingleton(new PreviewData());
        Resources.Add("previewServices", services.BuildServiceProvider());
        InitializeComponent();
    }
}
