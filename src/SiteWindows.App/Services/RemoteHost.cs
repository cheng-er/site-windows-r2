using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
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
    private static readonly SerializedHostSlot<RemoteHost> Slot = new();
    public static RemoteHost? Instance => Slot.Current;
    private WebApplication? _app;
    public int Port { get; private set; }
    public string BoundAddressesText { get; private set; } = "";
    public string DetectStatusText { get; private set; } = "";
    internal IReadOnlyList<string> AllowedHosts { get; private set; } = [];

    internal static Func<IEnumerable<IPAddress>> EnumerateCandidateAddresses { get; set; } = EnumerateLocalUnicast;

    private static readonly object FailGate = new();
    private static readonly Dictionary<string, FailRecord> Failures = new(StringComparer.Ordinal);

    private sealed class FailRecord
    {
        public int Count;
        public DateTimeOffset? LockedUntil;
    }

    public static Task<RemoteHost?> StartIfConfiguredAsync(MainViewModel vm) =>
        Slot.EnsureStartedAsync(() => StartConfiguredCoreAsync(vm));

    public static Task<RemoteHost?> RestartIfRunningAsync(MainViewModel vm) =>
        Slot.RestartAsync(static host => host.DisposeCoreAsync(), () => StartConfiguredCoreAsync(vm));

    public static Task StopAsync() =>
        Slot.StopAsync(static host => host.DisposeCoreAsync());

    private static async Task<RemoteHost?> StartConfiguredCoreAsync(MainViewModel vm)
    {
        if (!TryResolveListenPort(out var port)) return null;
        if (!RemoteAccessCredential.HasPin)
        {
            DiagnosticLog.Default.Write("remote", "\u672a\u8bbe\u7f6e\u8fdc\u7a0b\u53e3\u4ee4\uff0c\u8fdc\u7a0b\u5bbf\u4e3b\u672a\u542f\u52a8");
            return null;
        }
        if (BlazorDialogHost.Current is null)
        {
            DiagnosticLog.Default.Write("remote", "BlazorDialogHost.Current \u4e3a\u7a7a\uff0c\u8fdc\u7a0b\u5bbf\u4e3b\u672a\u542f\u52a8");
            return null;
        }
        var host = new RemoteHost();
        try
        {
            await host.StartAsync(vm, port);
            return host;
        }
        catch
        {
            await host.DisposeCoreAsync();
            throw;
        }
    }

    internal static bool TryResolveEnvironmentPort(out int port)
    {
        port = 0;
        var instance = Environment.GetEnvironmentVariable("SITE_WINDOWS_INSTANCE");
        if (string.IsNullOrEmpty(instance))
        {
            if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SITE_WINDOWS_REMOTE_PORT")))
                DiagnosticLog.Default.Write("remote", "SITE_WINDOWS_REMOTE_PORT \u5df2\u5ffd\u7565\uff08\u672a\u8bbe SITE_WINDOWS_INSTANCE\uff09");
            return false;
        }
        var raw = Environment.GetEnvironmentVariable("SITE_WINDOWS_REMOTE_PORT");
        return int.TryParse(raw, out port) && port is >= 1024 and <= 65535;
    }

    internal static bool TryResolveListenPort(out int port)
    {
        var instance = Environment.GetEnvironmentVariable("SITE_WINDOWS_INSTANCE");
        var raw = Environment.GetEnvironmentVariable("SITE_WINDOWS_REMOTE_PORT");
        if (string.IsNullOrEmpty(instance) && !string.IsNullOrEmpty(raw))
            DiagnosticLog.Default.Write("remote", "SITE_WINDOWS_REMOTE_PORT \u5df2\u5ffd\u7565\uff08\u672a\u8bbe SITE_WINDOWS_INSTANCE\uff09");
        var settings = new AppSettingsService();
        return TryResolveListenPort(instance, raw, settings.RemoteEnabled, settings.RemotePort, out port);
    }

    internal static bool TryResolveListenPort(
        string? instance,
        string? environmentPort,
        bool settingsEnabled,
        int settingsPort,
        out int port)
    {
        port = 0;
        if (!string.IsNullOrEmpty(instance) &&
            int.TryParse(environmentPort, out var envPort) &&
            envPort is >= 1024 and <= 65535)
        {
            port = envPort;
            return true;
        }
        if (settingsEnabled && settingsPort is >= 1024 and <= 65535)
        {
            port = settingsPort;
            return true;
        }
        return false;
    }

    internal static IReadOnlyList<IPAddress> SelectListenAddresses(RemoteBindMode mode, IEnumerable<IPAddress> candidates)
    {
        var list = new List<IPAddress> { IPAddress.Loopback };
        if (mode != RemoteBindMode.Tailscale) return list;
        var seen = new HashSet<IPAddress>();
        seen.Add(IPAddress.Loopback);
        foreach (var raw in candidates)
        {
            var address = raw.IsIPv4MappedToIPv6 ? raw.MapToIPv4() : raw;
            var decision = BindAddressPolicy.Classify(address);
            if (decision == BindDecision.Reject)
            {
                DiagnosticLog.Default.Write("remote", $"skip {address.AddressFamily} {decision}");
                continue;
            }
            if (decision != BindDecision.AllowTailscale) continue;
            if (!seen.Add(address)) continue;
            EnsureBindable(address);
            list.Add(address);
        }
        return list;
    }

    internal static void EnsureBindable(IPAddress address)
    {
        if (BindAddressPolicy.Classify(address) == BindDecision.Reject)
            throw new InvalidOperationException("rejected bind");
    }

    internal static IReadOnlyList<string> BuildAllowedHosts(IEnumerable<IPAddress> bound, string extraHost)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "localhost",
            "127.0.0.1",
            "::1",
            "[::1]",
        };
        foreach (var address in bound)
        {
            var text = address.ToString();
            set.Add(text);
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
                set.Add("[" + text + "]");
        }
        extraHost = (extraHost ?? "").Trim();
        if (extraHost.Length > 0) set.Add(extraHost);
        return set.ToArray();
    }

    internal static bool IsAllowedHost(string? hostHeader, IReadOnlyCollection<string> allowed)
    {
        if (string.IsNullOrWhiteSpace(hostHeader)) return false;
        if (!TryNormalizeHost(hostHeader, out var host)) return false;
        foreach (var item in allowed)
        {
            if (string.Equals(item, host, StringComparison.OrdinalIgnoreCase)) return true;
        }
        if (IPAddress.TryParse(host, out var parsed))
        {
            foreach (var item in allowed)
            {
                if (IPAddress.TryParse(item.Trim('[', ']'), out var allowedIp) && allowedIp.Equals(parsed))
                    return true;
            }
        }
        return false;
    }

    internal static bool IsAllowedOrigin(string? origin, IReadOnlyCollection<string> allowed)
    {
        if (string.IsNullOrWhiteSpace(origin)) return true;
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)) return false;
        return IsAllowedHost(uri.IsDefaultPort ? uri.Host : uri.Host + ":" + uri.Port, allowed)
            || IsAllowedHost(uri.Host, allowed);
    }

    private static bool TryNormalizeHost(string raw, out string host)
    {
        host = "";
        raw = raw.Trim();
        if (raw.Length == 0) return false;
        if (raw[0] == '[')
        {
            var close = raw.IndexOf(']');
            if (close <= 1) return false;
            host = raw[1..close];
            return host.Length > 0;
        }
        var colon = raw.LastIndexOf(':');
        var firstColon = raw.IndexOf(':');
        if (colon > 0 && firstColon == colon)
            host = raw[..colon];
        else
            host = raw;
        return host.Length > 0;
    }

    internal static IEnumerable<IPAddress> EnumerateLocalUnicast()
    {
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up) continue;
            foreach (var unicast in nic.GetIPProperties().UnicastAddresses)
            {
                var address = unicast.Address;
                if (address.IsIPv4MappedToIPv6) address = address.MapToIPv4();
                yield return address;
            }
        }
    }

    private async Task StartAsync(MainViewModel vm, int port)
    {
        var settings = new AppSettingsService();
        var mode = settings.RemoteBindMode;
        var selected = SelectListenAddresses(mode, EnumerateCandidateAddresses());
        AllowedHosts = BuildAllowedHosts(selected, settings.RemoteExtraHost);
        var allowed = AllowedHosts;
        BoundAddressesText = FormatBoundText(selected, port);
        DetectStatusText = mode == RemoteBindMode.Tailscale && selected.Count == 1
            ? "\u672a\u68c0\u6d4b\u5230 Tailscale\uff0c\u5f53\u524d\u4ec5\u672c\u673a\u53ef\u7528"
            : "\u5df2\u542f\u7528 " + BoundAddressesText;

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            ContentRootPath = AppContext.BaseDirectory,
            WebRootPath = "wwwroot",
        });
        builder.Logging.SetMinimumLevel(LogLevel.Warning);
        builder.WebHost.UseStaticWebAssets();
        builder.WebHost.ConfigureKestrel(o =>
        {
            foreach (var address in selected)
            {
                EnsureBindable(address);
                o.Listen(address, port);
            }
        });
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
        // 设计/88 §4.4：一个 photos 实例同时供 BlazorAppContext 与 /photos endpoint。
        var photos = RecordPhotoServing.Create("/photos");
        builder.Services.AddSingleton(new BlazorAppContext { App = vm, Photos = photos });
        _app = builder.Build();
        _app.Use(async (HttpContext ctx, RequestDelegate next) =>
        {
            if (!IsAllowedHost(ctx.Request.Host.Value, allowed))
            {
                ctx.Response.StatusCode = StatusCodes.Status400BadRequest;
                await ctx.Response.WriteAsync("\u4e3b\u673a\u540d\u4e0d\u88ab\u5141\u8bb8");
                return;
            }
            if (HttpMethods.IsPost(ctx.Request.Method))
            {
                var origin = ctx.Request.Headers.Origin.ToString();
                if (!IsAllowedOrigin(origin, allowed))
                {
                    ctx.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
            await next(ctx);
        });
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
        RemotePhotoEndpoint.Map(_app, photos);
        await _app.StartAsync();
        Port = port;
        DiagnosticLog.Default.Write("remote", $"\u8fdc\u7a0b\u5bbf\u4e3b\u5df2\u542f\u52a8 {BoundAddressesText}");
        if (mode == RemoteBindMode.Tailscale && selected.Count == 1)
            DiagnosticLog.Default.Write("remote", DetectStatusText);
    }

    private static string FormatBoundText(IReadOnlyList<IPAddress> selected, int port)
    {
        var parts = new List<string>();
        foreach (var address in selected)
        {
            if (IPAddress.IsLoopback(address))
                parts.Add($"\u672c\u673a {address}:{port}");
            else
                parts.Add($"Tailscale {address}:{port}");
        }
        return string.Join("\uff1b", parts);
    }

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

    public ValueTask DisposeAsync() =>
        new(Slot.StopIfCurrentAsync(this, static host => host.DisposeCoreAsync()));

    private async Task DisposeCoreAsync()
    {
        if (_app is null) return;
        try { await _app.StopAsync(TimeSpan.FromSeconds(3)); }
        catch (Exception ex) { DiagnosticLog.Default.Write("remote", $"\u505c\u673a\u5f02\u5e38\uff1a{ex.Message}"); }
        await _app.DisposeAsync();
        _app = null;
    }
}