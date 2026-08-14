using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class DatabasePathPolicyTests
{
    private static readonly string DefaultPath = DatabasePathPolicy.DefaultDatabasePath;
    private static readonly string LegacyPath = DatabasePathPolicy.LegacyDatabasePath;

    [TestMethod]
    public void DefaultPath_PointsAtSiteWindowsData()
    {
        Assert.AreEqual(
            @"D:\CCSwitch\claude\site-windows\data\console.db",
            DatabasePathPolicy.DefaultDatabasePath);
        Assert.AreEqual(
            @"D:\CCSwitch\claude\site-console\data\console.db",
            DatabasePathPolicy.LegacyDatabasePath);
    }

    [TestMethod]
    public void MissingDefault_WithLegacyPresent_RefusesSilentCreate()
    {
        var message = DatabasePathPolicy.DescribeMissingDatabase(
            DefaultPath,
            usedDefaultPath: true,
            fileExists: path => PathsEqual(path, LegacyPath));

        StringAssert.Contains(message, LegacyPath);
        StringAssert.Contains(message, "禁止在此静默新建空库");
        StringAssert.Contains(message, "--db");
    }

    [TestMethod]
    public void MissingDefault_WithoutLegacy_KeepsGenericNotFound()
    {
        var message = DatabasePathPolicy.DescribeMissingDatabase(
            DefaultPath,
            usedDefaultPath: true,
            fileExists: _ => false);

        StringAssert.Contains(message, "未找到数据库");
        Assert.IsFalse(message.Contains("禁止在此静默新建空库", StringComparison.Ordinal));
    }

    [TestMethod]
    public void ExplicitOverride_EvenIfLegacyPresent_KeepsGenericNotFound()
    {
        var overridePath = @"D:\tmp\a4-override\console.db";
        var message = DatabasePathPolicy.DescribeMissingDatabase(
            overridePath,
            usedDefaultPath: false,
            fileExists: path => PathsEqual(path, LegacyPath));

        StringAssert.Contains(message, "未找到数据库");
        StringAssert.Contains(message, overridePath);
        Assert.IsFalse(message.Contains("禁止在此静默新建空库", StringComparison.Ordinal));
    }

    [TestMethod]
    public void DefaultFileAlreadyPresent_IsNotAMissingDatabaseCase()
    {
        var message = DatabasePathPolicy.DescribeMissingDatabase(
            DefaultPath,
            usedDefaultPath: true,
            fileExists: path => PathsEqual(path, DefaultPath) || PathsEqual(path, LegacyPath));

        Assert.IsNull(message);
    }

    private static bool PathsEqual(string left, string right) =>
        string.Equals(Path.GetFullPath(left), Path.GetFullPath(right), StringComparison.OrdinalIgnoreCase);
}
