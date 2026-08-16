using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SiteWindows.App.Ui;
using SiteWindows.App.ViewModels;

namespace SiteWindows.App.Services;

public sealed class RemoteHost : IAsyncDisposable
{
    public static RemoteHost? Instance { get; private set; }
    private WebApplication? _app;
    public int Port { get; private set; }

    public static async Task<RemoteHost?> StartIfConfiguredAsync(MainViewModel vm)
    {
        var raw = Environment.GetEnvironmentVariable("SITE_WINDOWS_REMOTE_PORT");
        if (!int.TryParse(raw, out var port) || port is < 1024 or > 65535) return null;
        if (BlazorDialogHost.Current is null)
        {
            DiagnosticLog.Default.Write("remote", "BlazorDialogHost.Current \u4e3a\u7a7a\uff0c\u8fdc\u7a0b\u5bbf\u4e3b\u672a\u542f\u52a8");
            return null;
        }
        var host = new RemoteHost();
        await host.StartAsync(vm, port);
        Instance = host;
        return host;
    }

    private async Task StartAsync(MainViewModel vm, int port)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = "wwwroot",
        });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseStaticWebAssets();
        builder.WebHost.ConfigureKestrel(o => o.Listen(IPAddress.Loopback, port));
        builder.Services.AddRazorComponents().AddInteractiveServerComponents();
        builder.Services.AddSingleton(BlazorDialogHost.Current!);
        builder.Services.AddSingleton(new BlazorAppContext { App = vm, Photos = new RecordPhotoServing() });
        _app = builder.Build();
        _app.UseStaticFiles();
        _app.UseAntiforgery();
        _app.MapRazorComponents<WebRoot>().AddInteractiveServerRenderMode();
        await _app.StartAsync();
        Port = port;
        DiagnosticLog.Default.Write("remote", $"\u8fdc\u7a0b\u5bbf\u4e3b\u5df2\u542f\u52a8 http://127.0.0.1:{port}");
    }

    public async ValueTask DisposeAsync()
    {
        if (_app is null) return;
        try { await _app.StopAsync(TimeSpan.FromSeconds(3)); }
        catch (Exception ex) { DiagnosticLog.Default.Write("remote", $"\u505c\u673a\u5f02\u5e38\uff1a{ex.Message}"); }
        await _app.DisposeAsync();
        _app = null;
        Instance = null;
    }
}
