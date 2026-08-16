using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class RemoteHostSecurityTests
{
    [TestMethod]
    public void EnvPort_IgnoredWhenInstanceUnset()
    {
        var prevInstance = Environment.GetEnvironmentVariable("SITE_WINDOWS_INSTANCE");
        var prevPort = Environment.GetEnvironmentVariable("SITE_WINDOWS_REMOTE_PORT");
        try
        {
            Environment.SetEnvironmentVariable("SITE_WINDOWS_INSTANCE", null);
            Environment.SetEnvironmentVariable("SITE_WINDOWS_REMOTE_PORT", "5090");
            Assert.IsFalse(RemoteHost.TryResolveEnvironmentPort(out _));
        }
        finally
        {
            Environment.SetEnvironmentVariable("SITE_WINDOWS_INSTANCE", prevInstance);
            Environment.SetEnvironmentVariable("SITE_WINDOWS_REMOTE_PORT", prevPort);
        }
    }

    [TestMethod]
    public void EnvPort_AcceptedWhenInstanceAndPortSet()
    {
        var prevInstance = Environment.GetEnvironmentVariable("SITE_WINDOWS_INSTANCE");
        var prevPort = Environment.GetEnvironmentVariable("SITE_WINDOWS_REMOTE_PORT");
        try
        {
            Environment.SetEnvironmentVariable("SITE_WINDOWS_INSTANCE", "cr092c-env");
            Environment.SetEnvironmentVariable("SITE_WINDOWS_REMOTE_PORT", "5090");
            Assert.IsTrue(RemoteHost.TryResolveEnvironmentPort(out var port));
            Assert.AreEqual(5090, port);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SITE_WINDOWS_INSTANCE", prevInstance);
            Environment.SetEnvironmentVariable("SITE_WINDOWS_REMOTE_PORT", prevPort);
        }
    }

    [TestMethod]
    public void SelectListenAddresses_LoopbackMode_IgnoresInjectedTailscale()
    {
        var selected = RemoteHost.SelectListenAddresses(
            RemoteBindMode.LoopbackOnly,
            [IPAddress.Parse("100.64.1.8")]);
        Assert.AreEqual(1, selected.Count);
        Assert.AreEqual(IPAddress.Loopback, selected[0]);
    }

    [TestMethod]
    public void SelectListenAddresses_TailscaleMode_BindsInjectedTailscaleAndLoopback()
    {
        var ts = IPAddress.Parse("100.64.1.8");
        var selected = RemoteHost.SelectListenAddresses(
            RemoteBindMode.Tailscale,
            [ts]);
        Assert.AreEqual(2, selected.Count);
        Assert.AreEqual(IPAddress.Loopback, selected[0]);
        Assert.AreEqual(ts, selected[1]);
        Assert.AreEqual(BindDecision.AllowTailscale, BindAddressPolicy.Classify(selected[1]));
    }

    [TestMethod]
    public void SelectListenAddresses_TailscaleMode_SkipsLanAndStaysLoopback()
    {
        var selected = RemoteHost.SelectListenAddresses(
            RemoteBindMode.Tailscale,
            [IPAddress.Parse("192.168.1.5"), IPAddress.Parse("10.0.0.5")]);
        Assert.AreEqual(1, selected.Count);
        Assert.AreEqual(IPAddress.Loopback, selected[0]);
    }

    [TestMethod]
    public void EnsureBindable_RejectsPublicAddress()
    {
        Assert.ThrowsException<InvalidOperationException>(() =>
            RemoteHost.EnsureBindable(IPAddress.Parse("8.8.8.8")));
    }

    [TestMethod]
    public void HostWhitelist_AllowsLoopback_RejectsEvil()
    {
        var allowed = RemoteHost.BuildAllowedHosts([IPAddress.Loopback], extraHost: "");
        Assert.IsTrue(RemoteHost.IsAllowedHost("127.0.0.1", allowed));
        Assert.IsTrue(RemoteHost.IsAllowedHost("127.0.0.1:5090", allowed));
        Assert.IsTrue(RemoteHost.IsAllowedHost("localhost", allowed));
        Assert.IsTrue(RemoteHost.IsAllowedHost("localhost:5090", allowed));
        Assert.IsFalse(RemoteHost.IsAllowedHost("evil.com", allowed));
        Assert.IsFalse(RemoteHost.IsAllowedHost("evil.com:5090", allowed));
    }

    [TestMethod]
    public void OriginCheck_RejectsEvil_AllowsMissingAndLoopback()
    {
        var allowed = RemoteHost.BuildAllowedHosts([IPAddress.Loopback], extraHost: "");
        Assert.IsTrue(RemoteHost.IsAllowedOrigin(null, allowed));
        Assert.IsTrue(RemoteHost.IsAllowedOrigin("", allowed));
        Assert.IsTrue(RemoteHost.IsAllowedOrigin("http://127.0.0.1:5090", allowed));
        Assert.IsFalse(RemoteHost.IsAllowedOrigin("http://evil.com", allowed));
    }

    [TestMethod]
    public void TryResolveListenPort_NullInstance_EnvIgnoredWhenSettingsDisabled()
    {
        Assert.IsFalse(RemoteHost.TryResolveListenPort(null, "5090", false, 0, out _));
    }

    [TestMethod]
    public void TryResolveListenPort_NullInstance_UsesSettingsPortNotEnv()
    {
        Assert.IsTrue(RemoteHost.TryResolveListenPort(null, "5090", true, 5092, out var port));
        Assert.AreEqual(5092, port);
    }

    [TestMethod]
    public void TryResolveListenPort_InstanceSet_UsesEnvPort()
    {
        Assert.IsTrue(RemoteHost.TryResolveListenPort("wa", "5090", false, 0, out var port));
        Assert.AreEqual(5090, port);
    }

    [TestMethod]
    public void TryResolveListenPort_InstanceSet_InvalidEnv_ReturnsFalse()
    {
        Assert.IsFalse(RemoteHost.TryResolveListenPort("wa", "abc", false, 0, out _));
        Assert.IsFalse(RemoteHost.TryResolveListenPort("wa", "80", false, 0, out _));
    }

    [TestMethod]
    public void HostWhitelist_AllowsTailscaleIpv4_RejectsEvil()
    {
        var ts = IPAddress.Parse("100.64.1.8");
        var allowed = RemoteHost.BuildAllowedHosts([IPAddress.Loopback, ts], extraHost: "");
        Assert.IsTrue(RemoteHost.IsAllowedHost("100.64.1.8", allowed));
        Assert.IsTrue(RemoteHost.IsAllowedHost("100.64.1.8:5090", allowed));
        Assert.IsFalse(RemoteHost.IsAllowedHost("evil.com", allowed));
        Assert.IsFalse(RemoteHost.IsAllowedHost("evil.com:5090", allowed));
    }

    [TestMethod]
    public void HostWhitelist_AllowsTailscaleIpv6()
    {
        var ts = IPAddress.Parse("fd7a:115c:a1e0::1");
        var allowed = RemoteHost.BuildAllowedHosts([IPAddress.Loopback, ts], extraHost: "");
        Assert.IsTrue(RemoteHost.IsAllowedHost("[fd7a:115c:a1e0::1]", allowed));
        Assert.IsTrue(RemoteHost.IsAllowedHost("fd7a:115c:a1e0::1", allowed));
        Assert.IsFalse(RemoteHost.IsAllowedHost("evil.com", allowed));
    }

    [TestMethod]
    public void HostWhitelist_AllowsExtraMagicDnsHost_RejectsEvil()
    {
        var allowed = RemoteHost.BuildAllowedHosts([IPAddress.Loopback], extraHost: "wa.tailxxxxx.ts.net");
        Assert.IsTrue(RemoteHost.IsAllowedHost("wa.tailxxxxx.ts.net", allowed));
        Assert.IsTrue(RemoteHost.IsAllowedHost("wa.tailxxxxx.ts.net:5090", allowed));
        Assert.IsFalse(RemoteHost.IsAllowedHost("evil.com", allowed));
    }
}