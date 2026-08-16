using System.Net;
using System.Security.Claims;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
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

    private static readonly object FailGate = new();
    private static readonly Dictionary<string, FailRecord> Failures = new(StringComparer.Ordinal);

    private sealed class FailRecord
    {
        public int Count;
        public DateTimeOffset? LockedUntil;
    }

    public static async Task<RemoteHost?> StartIfConfiguredAsync(MainViewModel vm)
    {
        if (!TryResolveListenPort(out var port)) return null;
        if (!RemoteAccessCredential.HasPin)
        {
            DiagnosticLog.Default.Write("remote", "\u672a\u8bbe\u7f6e\u8fdc\u7a0b\u53e3\u4ee4\uff0c\u8fdc\u7a0b\u5bbf\u4e3b\u672a\u542f\u52a8");
            return null;
        }
        if (Instance is not null) return Instance;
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

    private static bool TryResolveListenPort(out int port)
    {
        var raw = Environment.GetEnvironmentVariable("SITE_WINDOWS_REMOTE_PORT");
        if (int.TryParse(raw, out port) && port is >= 1024 and <= 65535) return true;
        var settings = new AppSettingsService();
        if (settings.RemoteEnabled)
        {
            port = settings.RemotePort;
            return port is >= 1024 and <= 65535;
        }
        port = 0;
        return false;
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
        builder.Services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
            .AddCookie(o =>
            {
                o.LoginPath = "/login";
                o.Cookie.HttpOnly = true;
                o.Cookie.SameSite = SameSiteMode.Strict;
                o.Cookie.Name = "sw.remote";
                o.ExpireTimeSpan = TimeSpan.FromHours(12);
                o.SlidingExpiration = true;
                o.Cookie.SecurePolicy = CookieSecurePolicy.SameAsRequest;
            });
        builder.Services.AddAuthorization();
        builder.Services.AddSingleton(BlazorDialogHost.Current!);
        builder.Services.AddSingleton(new BlazorAppContext { App = vm, Photos = new RecordPhotoServing() });
        _app = builder.Build();
        _app.UseStaticFiles();
        _app.UseAuthentication();
        _app.UseAuthorization();
        _app.UseAntiforgery();
        _app.MapRazorComponents<WebRoot>().AddInteractiveServerRenderMode().RequireAuthorization();
        _app.MapGet("/login", (HttpContext ctx) =>
        {
            var err = ctx.Request.Query["e"] == "1";
            var locked = ctx.Request.Query["locked"] == "1";
            return Results.Content(BuildLoginHtml(err, locked), "text/html; charset=utf-8");
        }).AllowAnonymous();
        _app.MapPost("/login", (Delegate)HandleLoginAsync).AllowAnonymous().DisableAntiforgery();
        _app.MapPost("/logout", (Delegate)HandleLogoutAsync).AllowAnonymous().DisableAntiforgery();
        await _app.StartAsync();
        Port = port;
        DiagnosticLog.Default.Write("remote", $"\u8fdc\u7a0b\u5bbf\u4e3b\u5df2\u542f\u52a8 http://127.0.0.1:{port}");
    }

    // DisableAntiforgery: login HTML is a static form (not a Razor component), so it has no
    // antiforgery token. Generating a token on GET and validating on POST would couple the two
    // endpoints and add a new failure mode. Logout is the same (curl / a plain form).
    private static async Task<IResult> HandleLoginAsync(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress?.ToString() ?? "";
        if (IsLocked(ip))
            return Results.Redirect("/login?locked=1");

        var form = await ctx.Request.ReadFormAsync();
        var pin = form["pin"].ToString();
        if (!RemoteAccessCredential.Verify(pin))
        {
            RegisterFail(ip);
            return Results.Redirect("/login?e=1");
        }

        ClearFails(ip);
        var identity = new ClaimsIdentity(
            [new Claim(ClaimTypes.Name, "remote")],
            CookieAuthenticationDefaults.AuthenticationScheme);
        await ctx.SignInAsync(
            CookieAuthenticationDefaults.AuthenticationScheme,
            new ClaimsPrincipal(identity));
        return Results.Redirect("/");
    }

    private static async Task<IResult> HandleLogoutAsync(HttpContext ctx)
    {
        await ctx.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        return Results.Redirect("/login");
    }

    private static bool IsLocked(string ip)
    {
        lock (FailGate)
        {
            if (!Failures.TryGetValue(ip, out var rec) || rec.LockedUntil is null) return false;
            if (rec.LockedUntil.Value > DateTimeOffset.UtcNow) return true;
            Failures.Remove(ip);
            return false;
        }
    }

    private static void RegisterFail(string ip)
    {
        lock (FailGate)
        {
            if (!Failures.TryGetValue(ip, out var rec))
            {
                rec = new FailRecord();
                Failures[ip] = rec;
            }
            rec.Count++;
            if (rec.Count >= 5)
                rec.LockedUntil = DateTimeOffset.UtcNow.AddMinutes(10);
        }
    }

    private static void ClearFails(string ip)
    {
        lock (FailGate)
        {
            Failures.Remove(ip);
        }
    }

    private static string BuildLoginHtml(bool error, bool locked)
    {
        var banner = locked
            ? "<p class=\"login-banner locked\">\u5c1d\u8bd5\u8fc7\u591a\uff0c\u8bf7\u7a0d\u540e\u518d\u8bd5</p>"
            : error
                ? "<p class=\"login-banner err\">\u53e3\u4ee4\u9519\u8bef</p>"
                : "";
        var sb = new StringBuilder();
        sb.Append("<!DOCTYPE html><html lang=\"zh-CN\"><head><meta charset=\"utf-8\"/>");
        sb.Append("<meta name=\"viewport\" content=\"width=device-width\"/>");
        sb.Append("<title>\u8fdc\u7a0b\u8bbf\u95ee</title><base href=\"/\"/>");
        sb.Append("<link rel=\"stylesheet\" href=\"css/app.css\"/></head><body>");
        sb.Append("<div class=\"login-wrap\"><div class=\"login-card\">");
        sb.Append("<h1>\u8fdc\u7a0b\u8bbf\u95ee</h1>");
        sb.Append(banner);
        sb.Append("<form method=\"post\" action=\"/login\" autocomplete=\"off\">");
        sb.Append("<label class=\"dlg-label\" for=\"pin\">\u8bbf\u95ee\u53e3\u4ee4</label>");
        sb.Append("<input id=\"pin\" class=\"input\" type=\"password\" name=\"pin\" required minlength=\"6\" autocomplete=\"current-password\" />");
        sb.Append("<div class=\"dlg-actions\"><button type=\"submit\" class=\"btn primary\">\u8fdb\u5165</button></div>");
        sb.Append("</form></div></div></body></html>");
        return sb.ToString();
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