using System.Reflection;
using System.Text.Json;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace SiteWindows.Core.Tests.Support;

internal static class ContractCatalog
{
    public static string DirectoryPath { get; } = Locate();

    public static string ContractJsonPath => Path.Combine(DirectoryPath, "item-pool-contract.json");

    public static string GoldenDirectory => Path.Combine(DirectoryPath, "金标");

    public static string GoldenPath(string fileName) => Path.Combine(GoldenDirectory, fileName);

    public static JsonElement ReadContract()
    {
        using var document = JsonDocument.Parse(File.ReadAllText(ContractJsonPath));
        return document.RootElement.Clone();
    }

    public static JsonElement ReadGolden(string fileName)
    {
        using var document = JsonDocument.Parse(File.ReadAllText(GoldenPath(fileName)));
        return document.RootElement.Clone();
    }

    private static string Locate()
    {
        var starts = new List<string?>
        {
            Environment.CurrentDirectory,
            AppContext.BaseDirectory,
            Assembly.GetExecutingAssembly()
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(value => value.Key == "RepositoryRoot")
                ?.Value,
        };

        foreach (var start in starts.Where(value => !string.IsNullOrWhiteSpace(value)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            for (var directory = new DirectoryInfo(Path.GetFullPath(start!));
                 directory is not null;
                 directory = directory.Parent)
            {
                if (!File.Exists(Path.Combine(directory.FullName, "SiteWindows.sln")))
                {
                    continue;
                }

                var contractDirectory = Path.Combine(directory.FullName, "设计", "契约");
                if (File.Exists(Path.Combine(contractDirectory, "item-pool-contract.json")))
                {
                    return contractDirectory;
                }
            }
        }

        throw new AssertFailedException(
            "找不到含 SiteWindows.sln 的仓库根，或根下缺少 设计\\契约\\item-pool-contract.json。");
    }
}
