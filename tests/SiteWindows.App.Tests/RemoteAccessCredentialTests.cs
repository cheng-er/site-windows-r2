using Microsoft.VisualStudio.TestTools.UnitTesting;
using Microsoft.Win32;
using SiteWindows.App.Services;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class RemoteAccessCredentialTests
{
    private const string Instance = "cr092b-cred";
    private const string Pin = "probe-ok-092b";
    private const string Wrong = "wrong-pin-xxxx";
    private string? _previousInstance;

    [TestInitialize]
    public void Isolate()
    {
        _previousInstance = Environment.GetEnvironmentVariable("SITE_WINDOWS_INSTANCE");
        Environment.SetEnvironmentVariable("SITE_WINDOWS_INSTANCE", Instance);
        RemoteAccessCredential.ClearPin();
    }

    [TestCleanup]
    public void Restore()
    {
        try { RemoteAccessCredential.ClearPin(); }
        catch { /* isolation best-effort */ }
        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(@"Software\SiteWindows\Instances\" + Instance, throwOnMissingSubKey: false);
        }
        catch { /* isolation best-effort */ }
        Environment.SetEnvironmentVariable("SITE_WINDOWS_INSTANCE", _previousInstance);
    }

    [TestMethod]
    public void Verify_AfterSetPin_AcceptsCorrectPin()
    {
        RemoteAccessCredential.SetPin(Pin);
        Assert.IsTrue(RemoteAccessCredential.HasPin);
        Assert.IsTrue(RemoteAccessCredential.Verify(Pin));
    }

    [TestMethod]
    public void Verify_AfterSetPin_RejectsWrongPin()
    {
        RemoteAccessCredential.SetPin(Pin);
        Assert.IsFalse(RemoteAccessCredential.Verify(Wrong));
    }

    [TestMethod]
    public void Verify_WhenUnset_IsAlwaysFalse()
    {
        Assert.IsFalse(RemoteAccessCredential.HasPin);
        Assert.IsFalse(RemoteAccessCredential.Verify(Pin));
        Assert.IsFalse(RemoteAccessCredential.Verify(""));
        Assert.IsFalse(RemoteAccessCredential.Verify("abcdef"));
    }

    [TestMethod]
    public void SetPin_TwiceWithSamePin_ProducesDifferentSaltAndHash()
    {
        RemoteAccessCredential.SetPin(Pin);
        var (salt1, hash1) = ReadStored();
        RemoteAccessCredential.SetPin(Pin);
        var (salt2, hash2) = ReadStored();
        Assert.AreNotEqual(salt1, salt2);
        Assert.AreNotEqual(hash1, hash2);
        Assert.IsTrue(RemoteAccessCredential.Verify(Pin));
    }

    [TestMethod]
    public void SetPin_WhenShorterThanSix_ThrowsWithoutEchoingPin()
    {
        const string shortPin = "abc12";
        var ex = Assert.ThrowsException<ArgumentException>(() => RemoteAccessCredential.SetPin(shortPin));
        Assert.IsFalse(string.IsNullOrEmpty(ex.Message));
        Assert.IsFalse(ex.Message.Contains(shortPin, StringComparison.Ordinal));
        Assert.IsFalse(RemoteAccessCredential.HasPin);
    }

    private static (string Salt, string Hash) ReadStored()
    {
        using var key = Registry.CurrentUser.OpenSubKey(AppSettingsService.AppKeyPath, writable: false);
        Assert.IsNotNull(key);
        var salt = key.GetValue("RemotePinSalt") as string;
        var hash = key.GetValue("RemotePinHash") as string;
        Assert.IsFalse(string.IsNullOrEmpty(salt));
        Assert.IsFalse(string.IsNullOrEmpty(hash));
        var iterations = key.GetValue("RemotePinIterations");
        Assert.AreEqual(210000, Convert.ToInt32(iterations));
        return (salt!, hash!);
    }
}