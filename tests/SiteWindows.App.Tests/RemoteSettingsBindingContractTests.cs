using System.IO;
using System.Reflection;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class RemoteSettingsBindingContractTests
{
    [TestMethod]
    public void RemoteBindRadioHandlers_DoNotTreatRadioValueAsBoolean()
    {
        var source = File.ReadAllText(Path.Combine(RepositoryRoot(), "src", "SiteWindows.App", "Ui", "SettingsLive.razor"));

        Assert.IsFalse(source.Contains("OnBindLoopback(ChangeEventArgs", StringComparison.Ordinal),
            "OnBindLoopback must not take ChangeEventArgs.");
        Assert.IsFalse(source.Contains("OnBindTailscale(ChangeEventArgs", StringComparison.Ordinal),
            "OnBindTailscale must not take ChangeEventArgs.");

        var loopback = ExtractMember(source, "OnBindLoopback");
        var tailscale = ExtractMember(source, "OnBindTailscale");
        Assert.IsTrue(loopback.Contains("OnBindLoopback()", StringComparison.Ordinal),
            "OnBindLoopback must be parameterless.");
        Assert.IsTrue(tailscale.Contains("OnBindTailscale()", StringComparison.Ordinal),
            "OnBindTailscale must be parameterless.");

        Assert.IsTrue(loopback.Contains("AppThread.Post", StringComparison.Ordinal),
            "OnBindLoopback must marshal through AppThread.Post.");
        Assert.IsTrue(tailscale.Contains("AppThread.Post", StringComparison.Ordinal),
            "OnBindTailscale must marshal through AppThread.Post.");
        Assert.IsTrue(loopback.Contains("SetRemoteBindLoopback", StringComparison.Ordinal),
            "OnBindLoopback must call SetRemoteBindLoopback.");
        Assert.IsTrue(tailscale.Contains("SetRemoteBindTailscale", StringComparison.Ordinal),
            "OnBindTailscale must call SetRemoteBindTailscale.");

        Assert.IsFalse(loopback.Contains("e.Value is true", StringComparison.Ordinal),
            "OnBindLoopback must not treat radio value as bool.");
        Assert.IsFalse(tailscale.Contains("e.Value is true", StringComparison.Ordinal),
            "OnBindTailscale must not treat radio value as bool.");
        Assert.IsFalse(loopback.Contains("ChangeEventArgs", StringComparison.Ordinal));
        Assert.IsFalse(tailscale.Contains("ChangeEventArgs", StringComparison.Ordinal));

        StringAssert.Contains(source, "name=\"remotebind\"");
        Assert.AreEqual(2, Count(source, "name=\"remotebind\""));
        StringAssert.Contains(source, "@onchange=\"OnBindLoopback\"");
        StringAssert.Contains(source, "@onchange=\"OnBindTailscale\"");
        StringAssert.Contains(source,
            "<input type=\"checkbox\" checked=\"@Vm.RemoteEnabled\" @onchange=\"e => AppThread.Post(() => Vm.RemoteEnabled = e.Value is true)\"");
    }

    private static string ExtractMember(string source, string name)
    {
        var signature = "void " + name;
        var start = source.IndexOf(signature, StringComparison.Ordinal);
        Assert.IsTrue(start >= 0, "missing " + name);
        var arrow = source.IndexOf("=>", start);
        var brace = source.IndexOf('{', start);
        var nextVoid = source.IndexOf("void ", start + signature.Length, StringComparison.Ordinal);
        var nextAsync = source.IndexOf("async ", start + signature.Length, StringComparison.Ordinal);
        var nextMember = MinPositive(nextVoid, nextAsync);
        if (arrow >= 0 && (brace < 0 || arrow < brace) && (nextMember < 0 || arrow < nextMember))
        {
            var end = source.IndexOf(';', arrow);
            Assert.IsTrue(end > arrow, "unterminated expression-bodied " + name);
            return source[start..(end + 1)];
        }

        Assert.IsTrue(brace >= 0 && (nextMember < 0 || brace < nextMember), "missing body for " + name);
        var depth = 0;
        for (var i = brace; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}')
            {
                depth--;
                if (depth == 0) return source[start..(i + 1)];
            }
        }

        Assert.Fail("unterminated " + name);
        return "";
    }

    private static int Count(string source, string token)
    {
        var n = 0;
        for (var i = 0; (i = source.IndexOf(token, i, StringComparison.Ordinal)) >= 0; i += token.Length)
            n++;
        return n;
    }

    private static int MinPositive(int a, int b)
    {
        if (a < 0) return b;
        if (b < 0) return a;
        return Math.Min(a, b);
    }

    private static string RepositoryRoot()
    {
        foreach (var attribute in typeof(RemoteSettingsBindingContractTests).Assembly
                     .GetCustomAttributes<AssemblyMetadataAttribute>())
        {
            if (string.Equals(attribute.Key, "RepositoryRoot", StringComparison.Ordinal)
                && !string.IsNullOrWhiteSpace(attribute.Value)
                && File.Exists(Path.Combine(attribute.Value, "src", "SiteWindows.App", "App.xaml")))
            {
                return attribute.Value;
            }
        }

        foreach (var origin in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            for (var directory = new DirectoryInfo(origin); directory is not null; directory = directory.Parent)
            {
                if (File.Exists(Path.Combine(directory.FullName, "src", "SiteWindows.App", "App.xaml")))
                    return directory.FullName;
            }
        }

        throw new DirectoryNotFoundException("Unable to locate the SiteWindows repository root.");
    }
}