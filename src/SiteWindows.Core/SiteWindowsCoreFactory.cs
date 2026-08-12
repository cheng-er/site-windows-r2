using SiteWindows.Core.Contracts;
using SiteWindows.Core.Internal;
using SiteWindows.Core.Models;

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

    public IReminderService OpenReminderService(string databasePath)
    {
        return new SqliteReminderService(new SqliteConnectionFactory(databasePath));
    }

    public IMaintenanceService OpenMaintenanceService(string databasePath)
    {
        return new SqliteMaintenanceService(
            new SqliteConnectionFactory(databasePath),
            databasePath);
    }

    public ISettingsDiagnosticsService OpenSettingsDiagnosticsService(string databasePath)
    {
        return new SqliteSettingsDiagnosticsService(new SqliteConnectionFactory(databasePath));
    }

    public IRecurrenceService OpenRecurrenceService(string databasePath)
    {
        var connections = new SqliteConnectionFactory(databasePath);
        return new SqliteRecurrenceService(connections, new SqliteItemWriter(connections));
    }

    public IAiClient CreateAiClientFromConfig(
        string configPath,
        IReadOnlyList<AiSiteDictionaryEntry>? siteDictionary = null,
        HttpMessageHandler? httpMessageHandler = null)
    {
        return OpenAiCompatibleClient.FromConfig(
            configPath,
            siteDictionary ?? Array.Empty<AiSiteDictionaryEntry>(),
            httpMessageHandler);
    }

    public ISchemaMigrator CreateMigrator(string databasePath)
    {
        return new SqliteSchemaMigrator(new SqliteConnectionFactory(databasePath), databasePath);
    }

    public ISyncService CreateSyncService(
        string databasePath,
        IRemoteStore remoteStore,
        SyncOptions options)
    {
        ArgumentNullException.ThrowIfNull(remoteStore);
        ArgumentNullException.ThrowIfNull(options);
        return new SqliteSyncService(new SqliteConnectionFactory(databasePath), remoteStore, options);
    }

    public ISyncService CreateSyncServiceFromConfig(string databasePath, string configPath)
    {
        var configured = SyncConfigurationLoader.Load(configPath, databasePath);
        return new SqliteSyncService(
            new SqliteConnectionFactory(databasePath),
            configured.RemoteStore,
            configured.Options);
    }

    public ISyncScheduler CreateSyncScheduler(ISyncService syncService, TimeSpan? interval = null)
    {
        ArgumentNullException.ThrowIfNull(syncService);
        return new SyncScheduler(syncService, interval ?? TimeSpan.FromMinutes(2));
    }

    public IAuditLogStore OpenAuditLogStore(string databasePath)
        => new SqliteAuditLogStore(new SqliteConnectionFactory(databasePath));

    public IPeerReplicationService OpenPeerReplicationService(string databasePath)
        => new SqlitePeerReplicationService(new SqliteConnectionFactory(databasePath));

    public IPeerDeviceService OpenPeerDeviceService(string databasePath)
        => new SqlitePeerDeviceService(new SqliteConnectionFactory(databasePath));

    public IPeerEndpointTransport OpenPeerEndpointTransport(string configPath)
    {
        // The loader validates a database argument although peer transport only consumes its
        // remote-store settings. Use the config path as a harmless non-empty context value.
        var configured = SyncConfigurationLoader.Load(configPath, configPath);
        return new PeerEndpointTransport(configured.RemoteStore, configured.Options);
    }

    public IPeerMergeService OpenPeerMergeService(string databasePath, bool relayPhoneChanges = false)
        => new SqlitePeerMergeService(
            new SqliteConnectionFactory(databasePath),
            relayPhoneChanges);

    public IPeerC2CService OpenPeerC2CService(string databasePath, string configPath)
    {
        var configured = SyncConfigurationLoader.Load(configPath, databasePath);
        return new SqlitePeerC2CService(
            new SqliteConnectionFactory(databasePath),
            configured.RemoteStore,
            configured.Options);
    }

    public IReplicationV2MergeService OpenReplicationV2MergeService(string databasePath)
        => new SqliteReplicationV2MergeService(new SqliteConnectionFactory(databasePath));

    public ISyncConflictService OpenSyncConflictService(string databasePath)
        => new SqliteSyncConflictService(new SqliteConnectionFactory(databasePath));

    public IProgressNodeWriter OpenProgressNodeWriter(string databasePath)
        => new SqliteProgressNodeWriter(new SqliteConnectionFactory(databasePath));

    public IProgressImportService OpenProgressImportService(string databasePath)
        => new SqliteProgressImportService(new SqliteConnectionFactory(databasePath));
}
