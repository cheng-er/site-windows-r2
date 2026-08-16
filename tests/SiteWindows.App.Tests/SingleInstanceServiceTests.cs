using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.App.Services;

namespace SiteWindows.App.Tests;

[TestClass]
public sealed class SingleInstanceServiceTests
{
    [TestMethod]
    public void InstanceEnv_WhenSet_SuffixesMutexAndPipe_WhenCleared_RestoresOriginalNames()
    {
        var previous = Environment.GetEnvironmentVariable("SITE_WINDOWS_INSTANCE");
        try
        {
            Environment.SetEnvironmentVariable("SITE_WINDOWS_INSTANCE", null);
            var mutexOriginal = SingleInstanceService.MutexName;
            var pipeOriginal = SingleInstanceService.ActivationPipeName;
            Assert.AreEqual(@"Local\SiteWindows.App.SingleInstance", mutexOriginal);
            Assert.AreEqual(
                $"SiteWindows.App.ActivationPipe.{Process.GetCurrentProcess().SessionId}",
                pipeOriginal);

            Environment.SetEnvironmentVariable("SITE_WINDOWS_INSTANCE", "cr092");
            Assert.AreEqual(@"Local\SiteWindows.App.SingleInstance.cr092", SingleInstanceService.MutexName);
            Assert.AreEqual(pipeOriginal + ".cr092", SingleInstanceService.ActivationPipeName);

            Environment.SetEnvironmentVariable("SITE_WINDOWS_INSTANCE", null);
            Assert.AreEqual(mutexOriginal, SingleInstanceService.MutexName);
            Assert.AreEqual(pipeOriginal, SingleInstanceService.ActivationPipeName);
        }
        finally
        {
            Environment.SetEnvironmentVariable("SITE_WINDOWS_INSTANCE", previous);
        }
    }
}
