using System.Net;
using System.Net.Sockets;

namespace SiteWindows.App.Services;

public enum BindDecision
{
    AllowLoopback,
    AllowTailscale,
    Reject,
}

public enum RemoteBindMode
{
    LoopbackOnly = 0,
    Tailscale = 1,
}

public static class BindAddressPolicy
{
    private static readonly byte[] TailscaleV6Prefix = [0xfd, 0x7a, 0x11, 0x5c, 0xa1, 0xe0];

    public static BindDecision Classify(IPAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (address.IsIPv4MappedToIPv6)
            address = address.MapToIPv4();
        if (IPAddress.IsLoopback(address))
            return BindDecision.AllowLoopback;
        if (IsTailscaleV4(address) || IsTailscaleV6(address))
            return BindDecision.AllowTailscale;
        return BindDecision.Reject;
    }

    public static string Explain(IPAddress address) => Classify(address) switch
    {
        BindDecision.AllowLoopback => "\u672c\u673a\u56de\u73af",
        BindDecision.AllowTailscale => "Tailscale \u52a0\u5bc6\u901a\u9053",
        _ => "\u975e\u672c\u673a\u4e14\u975e Tailscale\uff0c\u5df2\u62d2\u7edd",
    };

    private static bool IsTailscaleV4(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork) return false;
        var bytes = address.GetAddressBytes();
        return bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127;
    }

    private static bool IsTailscaleV6(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6) return false;
        var bytes = address.GetAddressBytes();
        return bytes.AsSpan(0, 6).SequenceEqual(TailscaleV6Prefix);
    }
}