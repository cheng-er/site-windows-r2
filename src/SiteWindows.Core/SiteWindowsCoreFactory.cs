using SiteWindows.Core.Contracts;
using SiteWindows.Core.Internal;

namespace SiteWindows.Core;

public sealed class SiteWindowsCoreFactory : ISiteWindowsCoreFactory
{
    public IQueryService OpenReadOnly(string databasePath)
    {
        return new SqliteQueryService(new SqliteConnectionFactory(databasePath));
    }

    public IItemWriter OpenWriter(string databasePath)
    {
        return new SqliteItemWriter(new SqliteConnectionFactory(databasePath));
    }

    public ISchemaMigrator CreateMigrator(string databasePath)
    {
        return new SqliteSchemaMigrator(new SqliteConnectionFactory(databasePath));
    }
}
