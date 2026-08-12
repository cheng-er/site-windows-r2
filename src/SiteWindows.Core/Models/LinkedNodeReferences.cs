namespace SiteWindows.Core.Models;

public static class LinkedNodeReferences
{
    private static readonly char[] Separators = [',', '，', ';', '；', '|'];

    public static IReadOnlyList<string> ParseIds(string linkedNode)
    {
        if (string.IsNullOrWhiteSpace(linkedNode))
        {
            return Array.Empty<string>();
        }

        var ids = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var id in linkedNode.Split(Separators, StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            if (seen.Add(id))
            {
                ids.Add(id);
            }
        }

        return ids;
    }

    public static bool ContainsId(string linkedNode, string nodeId)
    {
        if (string.IsNullOrWhiteSpace(nodeId))
        {
            return false;
        }

        foreach (var id in ParseIds(linkedNode))
        {
            if (string.Equals(id, nodeId, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}
