using System.IO;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class TestAssemblyInit
{
    [AssemblyInitialize]
    public static void GuardDatabasePath(TestContext context)
    {
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("SITE_WINDOWS_DB"))) return;
        Environment.SetEnvironmentVariable(
            "SITE_WINDOWS_DB",
            Path.Combine(Path.GetTempPath(), "sitewindows-app-tests-missing.db"));
    }
}