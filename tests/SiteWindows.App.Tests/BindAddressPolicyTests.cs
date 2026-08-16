using System.Net;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class BindAddressPolicyTests
{
    [TestMethod]
    public void Classify_100_63_255_255_IsReject()
    {
        Assert.AreEqual(BindDecision.Reject, BindAddressPolicy.Classify(IPAddress.Parse("100.63.255.255")));
    }

    [TestMethod]
    public void Classify_100_64_0_0_IsAllowTailscale()
    {
        Assert.AreEqual(BindDecision.AllowTailscale, BindAddressPolicy.Classify(IPAddress.Parse("100.64.0.0")));
    }

    [TestMethod]
    public void Classify_100_127_255_255_IsAllowTailscale()
    {
        Assert.AreEqual(BindDecision.AllowTailscale, BindAddressPolicy.Classify(IPAddress.Parse("100.127.255.255")));
    }

    [TestMethod]
    public void Classify_100_128_0_0_IsReject()
    {
        Assert.AreEqual(BindDecision.Reject, BindAddressPolicy.Classify(IPAddress.Parse("100.128.0.0")));
    }

    [TestMethod]
    public void Classify_127_0_0_1_IsAllowLoopback()
    {
        Assert.AreEqual(BindDecision.AllowLoopback, BindAddressPolicy.Classify(IPAddress.Parse("127.0.0.1")));
    }

    [TestMethod]
    public void Classify_IPv6Loopback_IsAllowLoopback()
    {
        Assert.AreEqual(BindDecision.AllowLoopback, BindAddressPolicy.Classify(IPAddress.IPv6Loopback));
    }

    [TestMethod]
    public void Classify_0_0_0_0_IsReject()
    {
        Assert.AreEqual(BindDecision.Reject, BindAddressPolicy.Classify(IPAddress.Any));
    }

    [TestMethod]
    public void Classify_IPv6Any_IsReject()
    {
        Assert.AreEqual(BindDecision.Reject, BindAddressPolicy.Classify(IPAddress.IPv6Any));
    }

    [TestMethod]
    public void Classify_192_168_1_5_IsReject()
    {
        Assert.AreEqual(BindDecision.Reject, BindAddressPolicy.Classify(IPAddress.Parse("192.168.1.5")));
    }

    [TestMethod]
    public void Classify_10_0_0_5_IsReject()
    {
        Assert.AreEqual(BindDecision.Reject, BindAddressPolicy.Classify(IPAddress.Parse("10.0.0.5")));
    }

    [TestMethod]
    public void Classify_172_16_0_1_IsReject()
    {
        Assert.AreEqual(BindDecision.Reject, BindAddressPolicy.Classify(IPAddress.Parse("172.16.0.1")));
    }

    [TestMethod]
    public void Classify_8_8_8_8_IsReject()
    {
        Assert.AreEqual(BindDecision.Reject, BindAddressPolicy.Classify(IPAddress.Parse("8.8.8.8")));
    }

    [TestMethod]
    public void Classify_1_1_1_1_IsReject()
    {
        Assert.AreEqual(BindDecision.Reject, BindAddressPolicy.Classify(IPAddress.Parse("1.1.1.1")));
    }

    [TestMethod]
    public void Classify_203_0_113_5_IsReject()
    {
        Assert.AreEqual(BindDecision.Reject, BindAddressPolicy.Classify(IPAddress.Parse("203.0.113.5")));
    }

    [TestMethod]
    public void Classify_169_254_1_1_IsReject()
    {
        Assert.AreEqual(BindDecision.Reject, BindAddressPolicy.Classify(IPAddress.Parse("169.254.1.1")));
    }

    [TestMethod]
    public void Classify_TailscaleIPv6Prefix_IsAllowTailscale()
    {
        Assert.AreEqual(BindDecision.AllowTailscale, BindAddressPolicy.Classify(IPAddress.Parse("fd7a:115c:a1e0::")));
    }

    [TestMethod]
    public void Classify_TailscaleIPv6InsidePrefix_IsAllowTailscale()
    {
        Assert.AreEqual(BindDecision.AllowTailscale, BindAddressPolicy.Classify(IPAddress.Parse("fd7a:115c:a1e0:1::1")));
    }

    [TestMethod]
    public void Classify_IPv6JustPastTailscalePrefix_IsReject()
    {
        Assert.AreEqual(BindDecision.Reject, BindAddressPolicy.Classify(IPAddress.Parse("fd7a:115c:a1e1::")));
    }
}