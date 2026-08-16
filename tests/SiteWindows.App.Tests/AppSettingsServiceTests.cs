using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class AppSettingsServiceTests
{
    [TestMethod]
    public void RegistryPaths_WhenInstanceUnset_MatchProductionLiterals()
    {
        var previous = Environment.GetEnvironmentVariable("SITE_WINDOWS_INSTANCE");
        try
        {
            Environment.SetEnvironmentVariable("SITE_WINDOWS_INSTANCE", null);
            Assert.AreEqual(@"Software\SiteWindows", AppSettingsService.AppKeyPath);
            Assert.AreEqual(
                $@"Software\SiteWindows\SyncSources\{AppEnvironment.SyncSourceToken}",
                AppSettingsService.SyncKeyPath);
            Assert.AreEqual(
                $@"Software\SiteWindows\DataSources\{AppEnvironment.DataSourceToken}",
                AppSettingsService.DataSourceKeyPath);
            Assert.AreEqual("SiteWindows", AppSettingsService.RunValueName);
            Assert.AreEqual(@"Software\Microsoft\Windows\CurrentVersion\Run", AppSettingsService.RunKeyPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SITE_WINDOWS_INSTANCE", previous);
        }
    }

    [TestMethod]
    public void RegistryPaths_WhenInstanceSet_UseInstancesSuffix()
    {
        var previous = Environment.GetEnvironmentVariable("SITE_WINDOWS_INSTANCE");
        try
        {
            Environment.SetEnvironmentVariable("SITE_WINDOWS_INSTANCE", "t1");
            Assert.AreEqual(@"Software\SiteWindows\Instances\t1", AppSettingsService.AppKeyPath);
            Assert.AreEqual(
                $@"Software\SiteWindows\Instances\t1\SyncSources\{AppEnvironment.SyncSourceToken}",
                AppSettingsService.SyncKeyPath);
            Assert.AreEqual(
                $@"Software\SiteWindows\Instances\t1\DataSources\{AppEnvironment.DataSourceToken}",
                AppSettingsService.DataSourceKeyPath);
            Assert.AreEqual("SiteWindows.t1", AppSettingsService.RunValueName);
            Assert.AreEqual(@"Software\Microsoft\Windows\CurrentVersion\Run", AppSettingsService.RunKeyPath);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SITE_WINDOWS_INSTANCE", previous);
        }
    }
}
