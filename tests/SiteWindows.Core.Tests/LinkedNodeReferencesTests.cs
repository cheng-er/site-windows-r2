using Microsoft.VisualStudio.TestTools.UnitTesting;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Tests;

[TestClass]
public sealed class LinkedNodeReferencesTests
{
    [TestMethod]
    public void ParseIds_TrimsDeduplicatesAndPreservesFirstSeenOrder()
    {
        var ids = LinkedNodeReferences.ParseIds(" node-2, node-1； node-2 | node-3，node-1; node-4 ");

        CollectionAssert.AreEqual(new[] { "node-2", "node-1", "node-3", "node-4" }, ids.ToArray());
    }

    [TestMethod]
    public void ContainsId_UsesOrdinalExactIdMatching()
    {
        Assert.IsTrue(LinkedNodeReferences.ContainsId("node-1；node-2", "node-2"));
        Assert.IsFalse(LinkedNodeReferences.ContainsId("node-1", "NODE-1"));
        Assert.IsFalse(LinkedNodeReferences.ContainsId("node-001", "001"));
        Assert.IsFalse(LinkedNodeReferences.ContainsId("", "node-1"));
    }

    [TestMethod]
    public void NullLinkedNode_IsEmptyAndNeverMatches()
    {
        CollectionAssert.AreEqual(Array.Empty<string>(), LinkedNodeReferences.ParseIds(null!).ToArray());
        Assert.IsFalse(LinkedNodeReferences.ContainsId(null!, "node-1"));
        Assert.IsFalse(LinkedNodeReferences.ContainsId("node-1", null!));
    }

    [TestMethod]
    public void ParseIds_DeduplicatesOrdinallyAndRetainsDistinctCaseIds()
    {
        var ids = LinkedNodeReferences.ParseIds("node-A,node-a,node-A,NODE-A,node-a");

        CollectionAssert.AreEqual(new[] { "node-A", "node-a", "NODE-A" }, ids.ToArray());
    }
}
