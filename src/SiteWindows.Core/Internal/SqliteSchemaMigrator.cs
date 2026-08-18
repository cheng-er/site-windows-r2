using System.Globalization;
using Microsoft.Data.Sqlite;
using SiteWindows.Core.Contracts;
using SiteWindows.Core.Models;

namespace SiteWindows.Core.Internal;

internal sealed class SqliteConnectionFactory
{
    private readonly string _databasePath;

    public SqliteConnectionFactory(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _databasePath = Path.GetFullPath(databasePath);
    }

    public async Task<SqliteConnection> OpenReadOnlyAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadOnly,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        }.ToString());

        await connection.OpenAsync(cancellationToken);
        await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys=ON", cancellationToken);
        await ExecuteNonQueryAsync(connection, "PRAGMA busy_timeout=5000", cancellationToken);
        await ExecuteNonQueryAsync(connection, "PRAGMA query_only=ON", cancellationToken);
        return connection;
    }

    public async Task<SqliteConnection> OpenForMigrationAsync(CancellationToken cancellationToken)
    {
        return await OpenForWriteAsync(cancellationToken);
    }

    public async Task<SqliteConnection> OpenForWriteAsync(CancellationToken cancellationToken)
    {
        var connection = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = _databasePath,
            Mode = SqliteOpenMode.ReadWrite,
            Cache = SqliteCacheMode.Shared,
            Pooling = false,
        }.ToString());

        await connection.OpenAsync(cancellationToken);
        await ExecuteNonQueryAsync(connection, "PRAGMA foreign_keys=ON", cancellationToken);
        await ExecuteNonQueryAsync(connection, "PRAGMA busy_timeout=5000", cancellationToken);
        var journalMode = await ExecuteScalarAsync(connection, "PRAGMA journal_mode=WAL", cancellationToken);
        if (!string.Equals(journalMode?.ToString(), "wal", StringComparison.OrdinalIgnoreCase))
        {
            await connection.DisposeAsync();
            throw new InvalidOperationException("SQLite database could not be switched to WAL mode.");
        }

        await ExecuteNonQueryAsync(connection, "PRAGMA synchronous=NORMAL", cancellationToken);
        return connection;
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<object?> ExecuteScalarAsync(
        SqliteConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(cancellationToken);
    }
}

internal sealed class SqliteSchemaMigrator(SqliteConnectionFactory connections, string databasePath) : ISchemaMigrator
{
    internal const string TargetSchemaVersion = "2.4";

    public async Task<MigrationResult> MigrateAsync(CancellationToken cancellationToken = default)
    {
        // O7：版本确实要变时，先经既有 SQLite 在线备份机制（BackupDatabase API + 目标完整性校验）
        // 做迁移前快照；迁移后跑 PRAGMA integrity_check，非 ok 即大声失败。
        var versionWillChange = await ShouldSnapshotBeforeMigrationAsync(cancellationToken);
        if (versionWillChange)
        {
            await CreatePreMigrationSnapshotAsync(cancellationToken);
        }

        await SqliteWriteGate.Instance.WaitAsync(cancellationToken);
        try
        {
            await using var connection = await connections.OpenForMigrationAsync(cancellationToken);
            using var transaction = connection.BeginTransaction(deferred: false);
            try
            {
                var currentVersion = await GetSchemaVersionAsync(connection, transaction, cancellationToken);
                if (currentVersion is not "1.0" and not "1.1" and not "1.2" and not "1.3" and not "1.4"
                    and not "1.5" and not "1.6" and not "1.7" and not "1.8" and not "1.9" and not "2.0" and not "2.1"
                    and not "2.2" and not "2.3" and not TargetSchemaVersion)
                {
                    throw new InvalidOperationException(
                        $"Unsupported schema version '{currentVersion}'. Expected 1.0 through 2.3, or {TargetSchemaVersion}.");
                }

                var columns = await GetItemColumnsAsync(connection, transaction, cancellationToken);
                if (columns.Count == 0)
                {
                    throw new InvalidOperationException("The items table is required before the v1.4 migration.");
                }

                var remindAtAdded = false;
                if (!columns.Contains("remind_at"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE items ADD COLUMN remind_at TEXT NOT NULL DEFAULT ''",
                        cancellationToken);
                    remindAtAdded = true;
                }

                var remindUpdatedAtAdded = false;
                if (!columns.Contains("remind_updated_at"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE items ADD COLUMN remind_updated_at TEXT NOT NULL DEFAULT ''",
                        cancellationToken);
                    remindUpdatedAtAdded = true;
                }

                var sjLastStatusAdded = false;
                if (!columns.Contains("sj_last_status"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE items ADD COLUMN sj_last_status TEXT NOT NULL DEFAULT ''",
                        cancellationToken);
                    sjLastStatusAdded = true;
                }

                var recurrencesTableCreated = !await TableExistsAsync(
                    connection,
                    transaction,
                    "recurrences",
                    cancellationToken);
                if (recurrencesTableCreated)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        """
                    CREATE TABLE recurrences (
                      id TEXT PRIMARY KEY,
                      enabled INTEGER NOT NULL DEFAULT 1,
                      template TEXT NOT NULL,
                      rule TEXT NOT NULL,
                      lead_days INTEGER NOT NULL DEFAULT 0,
                      next_due TEXT NOT NULL,
                      created_at TEXT NOT NULL
                    )
                    """,
                    cancellationToken);
                }

                var nextStepsAdded = false;
                if (!columns.Contains("next_steps"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE items ADD COLUMN next_steps TEXT NOT NULL DEFAULT '[]'",
                        cancellationToken);
                    nextStepsAdded = true;
                }

                var reminderFiredTableCreated = !await TableExistsAsync(
                    connection,
                    transaction,
                    "reminder_fired",
                    cancellationToken);
                if (reminderFiredTableCreated)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        """
                    CREATE TABLE reminder_fired (
                      id INTEGER PRIMARY KEY AUTOINCREMENT,
                      item_id TEXT NOT NULL,
                      kind TEXT NOT NULL,
                      at TEXT NOT NULL,
                      fired_at TEXT NOT NULL,
                      UNIQUE(item_id, kind, at)
                    )
                    """,
                        cancellationToken);
                }

                var tombstonesTableCreated = !await TableExistsAsync(
                    connection,
                    transaction,
                    "tombstones",
                    cancellationToken);
                if (tombstonesTableCreated)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        """
                    CREATE TABLE IF NOT EXISTS tombstones (
                      id TEXT NOT NULL,
                      tbl TEXT NOT NULL,
                      deleted_at TEXT NOT NULL,
                      by_device TEXT NOT NULL DEFAULT '',
                      PRIMARY KEY (tbl, id)
                    )
                    """,
                        cancellationToken);
                }

                // CR-021：旧库（主键仅 id）就地重建为 (tbl, id)。
                // 门禁走 PRAGMA 自省而非 schema_version——Python 旧版每次启动会把
                // meta.schema_version 踩回 1.1（site-console/app/db.py:198），
                // 用版本号做门会导致反复重建。
                var tombstonesPrimaryKeyRebuilt = false;
                if (!tombstonesTableCreated
                    && !await TombstonePrimaryKeyIsCompositeAsync(connection, transaction, cancellationToken))
                {
                    await RebuildTombstonesWithCompositeKeyAsync(connection, transaction, cancellationToken);
                    tombstonesPrimaryKeyRebuilt = true;
                }

                // 2.1: mobile protocol deletes are intentionally not stored in the C2C
                // tombstones table. They use epoch-ms ordering and never imply a C2C restore.
                var mobileTombstonesTableCreated = !await TableExistsAsync(
                    connection,
                    transaction,
                    "mobile_tombstones",
                    cancellationToken);
                if (mobileTombstonesTableCreated)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        """
                        CREATE TABLE mobile_tombstones (
                          item_id TEXT NOT NULL PRIMARY KEY,
                          local_item_id TEXT NOT NULL,
                          deleted_at_ms INTEGER NOT NULL CHECK (deleted_at_ms > 0),
                          origin TEXT NOT NULL,
                          last_known_type TEXT NOT NULL
                        )
                        """,
                        cancellationToken);
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "CREATE INDEX idx_mobile_tombstones_deleted_at_ms ON mobile_tombstones(deleted_at_ms)",
                        cancellationToken);
                }

                if (!await MobileTombstoneSchemaIsExactAsync(connection, transaction, cancellationToken))
                {
                    throw new InvalidOperationException("schema 2.1 迁移中止：mobile_tombstones 结构不符合契约。");
                }

                // 2.3: once a PC create/promote has been observed by a capable phone, that
                // relationship must survive sync_outbox retention.  Otherwise a later delete
                // could be silently withheld after the 30-day delivered-row pruning window.
                var mobileCounterpartsTableCreated = !await TableExistsAsync(
                    connection,
                    transaction,
                    "mobile_counterparts",
                    cancellationToken);
                if (mobileCounterpartsTableCreated)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        """
                        CREATE TABLE mobile_counterparts (
                          local_item_id TEXT NOT NULL PRIMARY KEY,
                          mobile_item_id TEXT NOT NULL,
                          observed_at_ms INTEGER NOT NULL CHECK (observed_at_ms > 0),
                          source TEXT NOT NULL
                        )
                        """,
                        cancellationToken);
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "CREATE INDEX idx_mobile_counterparts_mobile_item_id ON mobile_counterparts(mobile_item_id)",
                        cancellationToken);
                }

                if (!await MobileCounterpartSchemaIsExactAsync(connection, transaction, cancellationToken))
                {
                    throw new InvalidOperationException("schema 2.3 迁移中止：mobile_counterparts 结构不符合契约。");
                }

                var progressNodeColumns = await GetProgressNodeColumnsAsync(connection, transaction, cancellationToken);
                var progressNodesLockedAdded = false;
                if (!progressNodeColumns.Contains("locked"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE progress_nodes ADD COLUMN locked INTEGER NOT NULL DEFAULT 0",
                        cancellationToken);
                    progressNodesLockedAdded = true;
                }

                if (!progressNodeColumns.Contains("locked_at"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE progress_nodes ADD COLUMN locked_at TEXT NOT NULL DEFAULT ''",
                        cancellationToken);
                    progressNodesLockedAdded = true;
                }

                if (!progressNodeColumns.Contains("locked_by"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE progress_nodes ADD COLUMN locked_by TEXT NOT NULL DEFAULT ''",
                        cancellationToken);
                    progressNodesLockedAdded = true;
                }

                // ── CR-031：schema 1.6 —— shadow 复制三表 + 时间线稳定事件标识 ──
                var replicationOpsTableCreated = !await TableExistsAsync(
                    connection, transaction, "replication_ops", cancellationToken);
                if (replicationOpsTableCreated)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        """
                        CREATE TABLE replication_ops (
                          relay_seq          INTEGER PRIMARY KEY AUTOINCREMENT,
                          op_id              TEXT    NOT NULL UNIQUE,
                          origin_device_id   TEXT    NOT NULL,
                          origin_seq         INTEGER NOT NULL CHECK (origin_seq > 0),
                          batch_id           TEXT    NOT NULL,
                          tbl                TEXT    NOT NULL,
                          item_id            TEXT    NOT NULL,
                          field              TEXT    NOT NULL,
                          kind               TEXT    NOT NULL CHECK (
                                               kind IN ('set','delete','append','replace_generation')
                                             ),
                          value_json         TEXT    NOT NULL,
                          logical_version    INTEGER NOT NULL CHECK (logical_version > 0),
                          base_op_id         TEXT    NOT NULL DEFAULT '',
                          created_at         TEXT    NOT NULL,
                          UNIQUE (origin_device_id, origin_seq)
                        );

                        CREATE INDEX idx_replication_ops_origin
                          ON replication_ops(origin_device_id, origin_seq);

                        CREATE INDEX idx_replication_ops_field
                          ON replication_ops(tbl, item_id, field, logical_version, origin_device_id, op_id);

                        CREATE INDEX idx_replication_ops_batch
                          ON replication_ops(batch_id, origin_seq);
                        """,
                        cancellationToken);
                }

                var replicationFieldVersionsTableCreated = !await TableExistsAsync(
                    connection, transaction, "replication_field_versions", cancellationToken);
                if (replicationFieldVersionsTableCreated)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        """
                        CREATE TABLE replication_field_versions (
                          tbl                TEXT    NOT NULL,
                          item_id            TEXT    NOT NULL,
                          field              TEXT    NOT NULL,
                          logical_version    INTEGER NOT NULL CHECK (logical_version > 0),
                          origin_device_id   TEXT    NOT NULL,
                          op_id              TEXT    NOT NULL,
                          PRIMARY KEY (tbl, item_id, field)
                        );

                        CREATE UNIQUE INDEX idx_replication_field_versions_op
                          ON replication_field_versions(op_id);
                        """,
                        cancellationToken);
                }

                var replicationPeerCursorsTableCreated = !await TableExistsAsync(
                    connection, transaction, "replication_peer_cursors", cancellationToken);
                if (replicationPeerCursorsTableCreated)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        """
                        CREATE TABLE replication_peer_cursors (
                          peer_id              TEXT    PRIMARY KEY,
                          endpoint_generation  TEXT    NOT NULL,
                          relay_cursor         INTEGER NOT NULL CHECK (relay_cursor >= 0),
                          last_success_at      TEXT    NOT NULL DEFAULT '',
                          protocol_version     TEXT    NOT NULL
                        );
                        """,
                        cancellationToken);
                }

                // 时间线稳定事件标识：加列 → 回填 → 唯一索引与拒绝空 ID 的触发器。
                var timelineColumns = await GetTimelineColumnsAsync(
                    connection, transaction, cancellationToken);
                var timelineEventIdAdded = false;
                if (!timelineColumns.Contains("event_id"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE timeline ADD COLUMN event_id TEXT NOT NULL DEFAULT ''",
                        cancellationToken);
                    timelineEventIdAdded = true;
                }

                var deviceId = await SqlitePeerDeviceService.GetOrCreateDeviceIdAsync(
                    connection, transaction, cancellationToken);

                // 确定性回填/自愈：legacy:{device_id}:{timeline.id}。非空 ID 一律不改写。
                // 重复非空 ID 会让下方唯一索引创建响亮失败并整体回滚——不做猜测性覆盖。
                await ExecuteNonQueryAsync(
                    connection,
                    transaction,
                    """
                    UPDATE timeline
                    SET event_id = 'legacy:' || $deviceId || ':' || CAST(id AS TEXT)
                    WHERE event_id = ''
                    """,
                    cancellationToken,
                    ("$deviceId", deviceId));

                if (!await ObjectExistsAsync(connection, transaction, "index", "idx_timeline_event_id", cancellationToken))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "CREATE UNIQUE INDEX idx_timeline_event_id ON timeline(event_id)",
                        cancellationToken);
                }

                if (!await ObjectExistsAsync(connection, transaction, "trigger", "trg_timeline_event_id_insert", cancellationToken))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        """
                        CREATE TRIGGER trg_timeline_event_id_insert
                        BEFORE INSERT ON timeline
                        WHEN NEW.event_id = ''
                        BEGIN
                          SELECT RAISE(ABORT, 'timeline.event_id is required');
                        END
                        """,
                        cancellationToken);
                }

                if (!await ObjectExistsAsync(connection, transaction, "trigger", "trg_timeline_event_id_update", cancellationToken))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        """
                        CREATE TRIGGER trg_timeline_event_id_update
                        BEFORE UPDATE OF event_id ON timeline
                        WHEN NEW.event_id = ''
                        BEGIN
                          SELECT RAISE(ABORT, 'timeline.event_id is required');
                        END
                        """,
                        cancellationToken);
                }

                // ── CR-033：schema 1.7 —— 持久化冲突箱 ──
                var syncConflictsTableCreated = false;
                if (!await TableExistsAsync(connection, transaction, "sync_conflicts", cancellationToken))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        """
                        CREATE TABLE sync_conflicts (
                          conflict_id            TEXT    PRIMARY KEY,
                          tbl                    TEXT    NOT NULL,
                          item_id                TEXT    NOT NULL,
                          field                  TEXT    NOT NULL,
                          detected_at            TEXT    NOT NULL,
                          op_a_id                TEXT    NOT NULL,
                          op_a_value_json        TEXT    NOT NULL,
                          op_a_logical_version   INTEGER NOT NULL,
                          op_a_origin_device_id  TEXT    NOT NULL,
                          op_b_id                TEXT    NOT NULL,
                          op_b_value_json        TEXT    NOT NULL,
                          op_b_logical_version   INTEGER NOT NULL,
                          op_b_origin_device_id  TEXT    NOT NULL,
                          winner_op_id           TEXT    NOT NULL,
                          loser_op_id            TEXT    NOT NULL,
                          status                 TEXT    NOT NULL DEFAULT 'open' CHECK (
                                                   status IN ('open','resolved','dismissed')
                                                 ),
                          resolution             TEXT    NOT NULL DEFAULT '' CHECK (
                                                   resolution IN ('','keep_winner','reapply_loser','custom')
                                                 ),
                          resolution_op_id       TEXT    NOT NULL DEFAULT '',
                          resolution_note        TEXT    NOT NULL DEFAULT '',
                          resolved_at            TEXT    NOT NULL DEFAULT '',
                          CHECK (op_a_id < op_b_id),
                          CHECK (winner_op_id IN (op_a_id, op_b_id)),
                          CHECK (loser_op_id IN (op_a_id, op_b_id)),
                          CHECK (winner_op_id <> loser_op_id)
                        );
                        """,
                        cancellationToken);
                    syncConflictsTableCreated = true;
                }

                if (!await ObjectExistsAsync(connection, transaction, "index", "idx_sync_conflicts_status_time", cancellationToken))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        """
                        CREATE INDEX idx_sync_conflicts_status_time
                          ON sync_conflicts(status, detected_at DESC, conflict_id)
                        """,
                        cancellationToken);
                }

                if (!await ObjectExistsAsync(connection, transaction, "index", "idx_sync_conflicts_entity", cancellationToken))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        """
                        CREATE INDEX idx_sync_conflicts_entity
                          ON sync_conflicts(tbl, item_id, field, detected_at DESC)
                        """,
                        cancellationToken);
                }

                // ── CR-034：schema 1.8 —— 计划代际列与索引 ──
                // P1：不只看名字存在性。同名结构必须精确自省：列 TEXT NOT NULL DEFAULT '' 且 pk=0；
                // 索引非 unique、非 partial、key 列恰为 (plan_generation_id, id)、BINARY 排序、均 ASC。
                // 畸形结构一律显式失败，禁止猜测/重建/静默写成 1.8。
                var progressNodesPlanGenerationAdded = false;
                var planGenerationColumn = await GetPlanGenerationColumnInfoAsync(
                    connection, transaction, cancellationToken);
                if (planGenerationColumn is null)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE progress_nodes ADD COLUMN plan_generation_id TEXT NOT NULL DEFAULT ''",
                        cancellationToken);
                    progressNodesPlanGenerationAdded = true;
                }
                else if (planGenerationColumn is not { Type: "TEXT", NotNull: true, DefaultValue: "''", PrimaryKey: false })
                {
                    throw new InvalidOperationException(
                        "schema 1.8 迁移中止：progress_nodes.plan_generation_id 已存在但结构不精确"
                        + $"（type={planGenerationColumn.Type}, notnull={planGenerationColumn.NotNull},"
                        + $" dflt_value={planGenerationColumn.DefaultValue ?? "(null)"}, pk={planGenerationColumn.PrimaryKey}）。"
                        + "迁移器不允许猜测或重建已有列；请人工修正后重试。");
                }

                var generationIndex = await GetGenerationIndexInfoAsync(
                    connection, transaction, cancellationToken);
                if (generationIndex is null)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "CREATE INDEX idx_progress_nodes_generation ON progress_nodes(plan_generation_id, id)",
                        cancellationToken);
                    progressNodesPlanGenerationAdded = true;
                }
                else if (!generationIndex.Exact)
                {
                    throw new InvalidOperationException(
                        "schema 1.8 迁移中止：索引 idx_progress_nodes_generation 已存在但结构不精确"
                        + $"（unique={generationIndex.Unique}, partial={generationIndex.Partial},"
                        + $" columns={string.Join(",", generationIndex.Columns)}）。"
                        + "迁移器不允许猜测或重建已有索引；请人工修正后重试。");
                }

                // CR-034 P1-3：无论索引是既有还是本轮新建（新建索引会继承列的 COLLATE 声明），
                // 写 schema 1.8 前必须二次 exact 自省：nonunique、nonpartial、恰两个 key、
                // 顺序 (plan_generation_id, id)、均 BINARY、均 ASC。失败整体回滚（含本轮新建索引），
                // schema 保持 1.7，不猜测/重建已有列。
                var verifiedIndex = await GetGenerationIndexInfoAsync(
                    connection, transaction, cancellationToken);
                if (verifiedIndex is null || !verifiedIndex.Exact)
                {
                    throw new InvalidOperationException(
                        "schema 1.8 迁移中止：idx_progress_nodes_generation 写版本前自省不精确"
                        + $"（unique={verifiedIndex?.Unique}, partial={verifiedIndex?.Partial},"
                        + $" key={string.Join(",", verifiedIndex?.Columns.Select(column => $"{column.Name}:{(column.Descending ? "DESC" : "ASC")}:{column.Collation}") ?? [])}）。"
                        + "迁移器不允许猜测或重建已有列/索引；请人工修正后重试。");
                }

                // 2.0: canonical mobile taxonomy and millisecond field versions.  The legacy
                // columns remain intact for old UI/peer projections, so this is add-only and
                // reversible at the protocol boundary.
                var canonicalModelColumnsAdded = false;
                foreach (var (name, definition) in new[]
                         {
                             ("canonical_type", "TEXT NOT NULL DEFAULT ''"),
                             ("canonical_status", "TEXT NOT NULL DEFAULT ''"),
                             ("business_date", "TEXT NOT NULL DEFAULT ''"),
                             ("created_at_ms", "INTEGER NOT NULL DEFAULT 0"),
                             ("updated_at_ms", "INTEGER NOT NULL DEFAULT 0"),
                             ("due_updated_at_ms", "INTEGER NOT NULL DEFAULT 0"),
                             ("remind_updated_at_ms", "INTEGER NOT NULL DEFAULT 0"),
                             ("closed_at_ms", "INTEGER NOT NULL DEFAULT 0"),
                         })
                {
                    if (columns.Contains(name))
                    {
                        continue;
                    }

                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        $"ALTER TABLE items ADD COLUMN {name} {definition}",
                        cancellationToken);
                    canonicalModelColumnsAdded = true;
                }

                await ExecuteNonQueryAsync(
                    connection,
                    transaction,
                    """
                    UPDATE items
                    SET canonical_type = CASE UPPER(item_type)
                        WHEN 'ISSUE' THEN 'SITE_ISSUE'
                        WHEN 'TASK' THEN 'WORK_TASK'
                        WHEN 'WORK_ITEM' THEN 'WORK_TASK'
                        WHEN 'NOTE' THEN 'WORK_NOTE'
                        WHEN 'DAILY_REMINDER' THEN 'DAILY_REMINDER'
                        WHEN 'SITE_FACT' THEN 'SITE_FACT'
                        WHEN 'SITE_ISSUE' THEN 'SITE_ISSUE'
                        WHEN 'WORK_TASK' THEN 'WORK_TASK'
                        WHEN 'WORK_NOTE' THEN 'WORK_NOTE'
                        ELSE 'WORK_NOTE'
                    END
                    WHERE canonical_type = ''
                    """,
                    cancellationToken);
                await ExecuteNonQueryAsync(
                    connection,
                    transaction,
                    """
                    UPDATE items
                    SET canonical_status = CASE
                        WHEN canonical_status <> '' THEN canonical_status
                        WHEN status IN ('', '未处理') THEN 'OPEN'
                        WHEN status = '跟进中' THEN 'FOLLOW_UP'
                        WHEN status = '已闭环' THEN 'DONE'
                        WHEN UPPER(status) IN ('OPEN','FOLLOW_UP','IN_PROGRESS','WAITING','DONE','CANCELLED') THEN UPPER(status)
                        ELSE 'OPEN'
                    END
                    """,
                    cancellationToken);
                await ExecuteNonQueryAsync(
                    connection,
                    transaction,
                    "UPDATE items SET business_date=substr(created_at, 1, 10) WHERE business_date=''",
                    cancellationToken);
                await BackfillCanonicalEpochMillisAsync(connection, transaction, cancellationToken);

                // A 2.2 database cannot tell us whether a delivered create was pruned thirty
                // days ago.  Conservatively retain a mobile counterpart for every common record
                // (including promoted/archived sources): an extra tombstone is idempotent on an
                // unknown capable peer, whereas withholding a real delete can resurrect data.
                // Progress nodes never live in items and therefore cannot enter this surface.
                await BackfillMobileCounterpartsAsync(connection, transaction, cancellationToken);

                // 2.2: lifecycle arbitration deliberately has an independent epoch-ms version.
                // Existing nonterminal rows have no trustworthy historic status-write timestamp,
                // so retain 0 as an explicit legacy baseline rather than forging one from a later
                // content/management edit. Terminal rows can safely use their closed timestamp.
                var statusUpdatedAtMillisAdded = false;
                if (!columns.Contains("status_updated_at_ms"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE items ADD COLUMN status_updated_at_ms INTEGER NOT NULL DEFAULT 0",
                        cancellationToken);
                    statusUpdatedAtMillisAdded = true;
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "UPDATE items SET status_updated_at_ms=closed_at_ms WHERE status_updated_at_ms=0 AND canonical_status IN ('DONE','CANCELLED') AND closed_at_ms>0",
                        cancellationToken);
                }

                // CR-034 B2：审计变更集批次。只允许精确的 TEXT NOT NULL DEFAULT '' 非主键列；
                // 已存在但畸形的列必须显式失败，绝不重建或猜测性修复。
                var editLogBatchIdAdded = false;
                var editLogBatchIdColumn = await GetEditLogBatchIdColumnInfoAsync(
                    connection, transaction, cancellationToken);
                if (editLogBatchIdColumn is null)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE edit_log ADD COLUMN batch_id TEXT NOT NULL DEFAULT ''",
                        cancellationToken);
                    editLogBatchIdAdded = true;
                }
                else if (editLogBatchIdColumn is not { Type: "TEXT", NotNull: true, DefaultValue: "''", PrimaryKey: false })
                {
                    throw new InvalidOperationException(
                        "schema 1.9 迁移中止：edit_log.batch_id 已存在但结构不精确"
                        + $"（type={editLogBatchIdColumn.Type}, notnull={editLogBatchIdColumn.NotNull},"
                        + $" dflt_value={editLogBatchIdColumn.DefaultValue ?? "(null)"}, pk={editLogBatchIdColumn.PrimaryKey}）。"
                        + "迁移器不允许猜测或重建已有列；请人工修正后重试。");
                }

                // 2.4（CR-100）：「不补全」标记。待补全队列是**电脑端本地的 UI 概念**，手机端没有它，
                // 所以这一列不进复制面（ItemSurface.ReplicatedFields），只 add-only 加列、默认 0。
                var completionIgnoredAdded = false;
                if (!columns.Contains("completion_ignored"))
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "ALTER TABLE items ADD COLUMN completion_ignored INTEGER NOT NULL DEFAULT 0",
                        cancellationToken);
                    completionIgnoredAdded = true;
                }

                // CR-031：固定本地激活态 meta。CR-035 之前只允许 shadow。
                await ExecuteNonQueryAsync(
                    connection,
                    transaction,
                    """
                    INSERT INTO meta(k, v) VALUES('replication_v2_mode', 'shadow')
                    ON CONFLICT(k) DO UPDATE SET v=excluded.v
                    """,
                    cancellationToken);

                // 最终写入 schema_version 前再次精确自省。若任一步骤使定义不满足契约，
                // 调用方 catch 将回滚本事务内的 ALTER、meta 写入和版本更新。
                var verifiedEditLogBatchIdColumn = await GetEditLogBatchIdColumnInfoAsync(
                    connection, transaction, cancellationToken);
                if (verifiedEditLogBatchIdColumn is not { Type: "TEXT", NotNull: true, DefaultValue: "''", PrimaryKey: false })
                {
                    throw new InvalidOperationException(
                        "schema 1.9 迁移中止：写入 schema_version 前 edit_log.batch_id 结构不精确"
                        + $"（type={verifiedEditLogBatchIdColumn?.Type ?? "(missing)"},"
                        + $" notnull={verifiedEditLogBatchIdColumn?.NotNull},"
                        + $" dflt_value={verifiedEditLogBatchIdColumn?.DefaultValue ?? "(null)"},"
                        + $" pk={verifiedEditLogBatchIdColumn?.PrimaryKey}）。");
                }

                var schemaVersionUpdated = !string.Equals(
                    currentVersion,
                    TargetSchemaVersion,
                    StringComparison.Ordinal);
                if (schemaVersionUpdated)
                {
                    await ExecuteNonQueryAsync(
                        connection,
                        transaction,
                        "UPDATE meta SET v=$version WHERE k='schema_version'",
                        cancellationToken,
                        ("$version", TargetSchemaVersion));

                    // O7：版本真变了 —— 提交前对迁移后的库跑完整性检查，非 ok 则整单回滚并大声失败。
                    var integrity = Convert.ToString(
                        await ExecuteScalarAsync(connection, transaction, "PRAGMA integrity_check", cancellationToken),
                        CultureInfo.InvariantCulture);
                    if (!string.Equals(integrity, "ok", StringComparison.Ordinal))
                    {
                        throw new InvalidOperationException($"迁移后完整性检查失败：{integrity ?? "(无结果)"}。");
                    }
                }

                transaction.Commit();

                var appliedChangeCount = Convert.ToInt32(remindAtAdded)
                    + Convert.ToInt32(remindUpdatedAtAdded)
                    + Convert.ToInt32(sjLastStatusAdded)
                    + Convert.ToInt32(recurrencesTableCreated)
                    + Convert.ToInt32(nextStepsAdded)
                    + Convert.ToInt32(reminderFiredTableCreated)
                    + Convert.ToInt32(tombstonesTableCreated)
                    + Convert.ToInt32(progressNodesLockedAdded)
                    + Convert.ToInt32(tombstonesPrimaryKeyRebuilt)
                    + Convert.ToInt32(replicationOpsTableCreated)
                    + Convert.ToInt32(replicationFieldVersionsTableCreated)
                    + Convert.ToInt32(replicationPeerCursorsTableCreated)
                    + Convert.ToInt32(timelineEventIdAdded)
                    + Convert.ToInt32(syncConflictsTableCreated)
                    + Convert.ToInt32(progressNodesPlanGenerationAdded)
                    + Convert.ToInt32(editLogBatchIdAdded)
                    + Convert.ToInt32(canonicalModelColumnsAdded)
                    + Convert.ToInt32(mobileTombstonesTableCreated)
                    + Convert.ToInt32(statusUpdatedAtMillisAdded)
                    + Convert.ToInt32(mobileCounterpartsTableCreated)
                    + Convert.ToInt32(completionIgnoredAdded);
                // R3：具名构造 —— 位置布尔串位即编译期防呆，错位不再能悄悄编成假迁移报告。
                return new MigrationResult(
                    SchemaVersion: TargetSchemaVersion,
                    AppliedChangeCount: appliedChangeCount,
                    RemindAtAdded: remindAtAdded,
                    RemindUpdatedAtAdded: remindUpdatedAtAdded,
                    RecurrencesTableCreated: recurrencesTableCreated,
                    SchemaVersionUpdated: schemaVersionUpdated,
                    NextStepsAdded: nextStepsAdded,
                    ReminderFiredTableCreated: reminderFiredTableCreated,
                    TombstonesTableCreated: tombstonesTableCreated,
                    ProgressNodesLockedAdded: progressNodesLockedAdded,
                    TombstonesPrimaryKeyRebuilt: tombstonesPrimaryKeyRebuilt,
                    ReplicationOpsTableCreated: replicationOpsTableCreated,
                    ReplicationFieldVersionsTableCreated: replicationFieldVersionsTableCreated,
                    ReplicationPeerCursorsTableCreated: replicationPeerCursorsTableCreated,
                    TimelineEventIdAdded: timelineEventIdAdded,
                    SyncConflictsTableCreated: syncConflictsTableCreated,
                    ProgressNodesPlanGenerationAdded: progressNodesPlanGenerationAdded,
                    EditLogBatchIdAdded: editLogBatchIdAdded,
                    CanonicalModelColumnsAdded: canonicalModelColumnsAdded,
                    MobileTombstonesTableCreated: mobileTombstonesTableCreated,
                    StatusUpdatedAtMillisAdded: statusUpdatedAtMillisAdded,
                    MobileCounterpartsTableCreated: mobileCounterpartsTableCreated,
                    CompletionIgnoredAdded: completionIgnoredAdded);
            }
            catch
            {
                transaction.Rollback();
                throw;
            }
        }
        finally
        {
            SqliteWriteGate.Instance.Release();
        }
    }

    private static async Task<string> GetSchemaVersionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT v FROM meta WHERE k='schema_version'";
        var value = await command.ExecuteScalarAsync(cancellationToken);
        if (value is null || value is DBNull)
        {
            throw new InvalidOperationException("meta.schema_version is required before the v1.4 migration.");
        }

        return Convert.ToString(value) ?? "";
    }

    /// <summary>O7：读只读探针判断本次迁移是否会真正改变 schema 版本。</summary>
    private async Task<bool> ShouldSnapshotBeforeMigrationAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        var current = await GetSchemaVersionAsync(connection, null!, cancellationToken);
        return !string.Equals(current, TargetSchemaVersion, StringComparison.Ordinal);
    }

    /// <summary>
    /// O7：迁移前快照 —— 复用既有在线备份机制（SqliteConnection.BackupDatabase + 目标库完整性校验），
    /// 快照落在库文件旁（.pre-migration-{旧版本}.db），不写审计（旧 schema 的 edit_log 尚无 batch_id，
    /// 标准备份审计在该阶段无法落账）。目标完整性不过则中止迁移。
    /// </summary>
    private async Task CreatePreMigrationSnapshotAsync(CancellationToken cancellationToken)
    {
        await using var connection = await connections.OpenReadOnlyAsync(cancellationToken);
        var version = await GetSchemaVersionAsync(connection, null!, cancellationToken);
        var snapshotPath = databasePath + $".pre-migration-{version}.db";
        if (File.Exists(snapshotPath))
        {
            File.Delete(snapshotPath);
        }

        await using var destination = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = snapshotPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Private,
            Pooling = false,
        }.ToString());
        await destination.OpenAsync(cancellationToken);
        connection.BackupDatabase(destination);

        await using var integrity = destination.CreateCommand();
        integrity.CommandText = "PRAGMA integrity_check";
        var result = Convert.ToString(await integrity.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        if (!string.Equals(result, "ok", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"迁移前快照完整性检查失败：{result ?? "(无结果)"}。");
        }
    }

    /// <summary>
    /// 2.0 将 LWW 的权威版本统一为毫秒。历史库仍保留 ISO 字段，因此只回填值为 0 的
    /// 新列；遇到非空但不可解析的历史时间必须中止迁移，不能以当前时间偷偷覆盖。
    /// </summary>
    private static async Task BackfillCanonicalEpochMillisAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        var rows = new List<LegacyTimestampRow>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = """
                SELECT id, created_at, updated_at, due_updated_at, remind_updated_at, closed_at,
                       created_at_ms, updated_at_ms, due_updated_at_ms, remind_updated_at_ms, closed_at_ms
                FROM items
                WHERE created_at_ms=0 OR updated_at_ms=0 OR due_updated_at_ms=0
                   OR remind_updated_at_ms=0 OR closed_at_ms=0
                """;
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(new LegacyTimestampRow(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.GetString(4),
                    reader.GetString(5),
                    reader.GetInt64(6),
                    reader.GetInt64(7),
                    reader.GetInt64(8),
                    reader.GetInt64(9),
                    reader.GetInt64(10)));
            }
        }

        foreach (var row in rows)
        {
            var changes = new Dictionary<string, long>(StringComparer.Ordinal);
            AddTimestampIfNeeded(changes, "created_at_ms", row.CreatedAtMillis, row.CreatedAt, row.Id);
            AddTimestampIfNeeded(changes, "updated_at_ms", row.UpdatedAtMillis, row.UpdatedAt, row.Id);
            AddTimestampIfNeeded(changes, "due_updated_at_ms", row.DueUpdatedAtMillis, row.DueUpdatedAt, row.Id);
            AddTimestampIfNeeded(changes, "remind_updated_at_ms", row.RemindUpdatedAtMillis, row.RemindUpdatedAt, row.Id);
            AddTimestampIfNeeded(changes, "closed_at_ms", row.ClosedAtMillis, row.ClosedAt, row.Id);
            if (changes.Count == 0)
            {
                continue;
            }

            await using var update = connection.CreateCommand();
            update.Transaction = transaction;
            update.CommandText = $"UPDATE items SET {string.Join(", ", changes.Keys.Select(column => column + "=$" + column))} WHERE id=$id";
            foreach (var (column, value) in changes)
            {
                update.Parameters.AddWithValue("$" + column, value);
            }

            update.Parameters.AddWithValue("$id", row.Id);
            if (await update.ExecuteNonQueryAsync(cancellationToken) != 1)
            {
                throw new InvalidOperationException($"Canonical timestamp backfill lost item '{row.Id}'.");
            }
        }
    }

    private static void AddTimestampIfNeeded(
        IDictionary<string, long> changes,
        string targetColumn,
        long currentValue,
        string legacyValue,
        string itemId)
    {
        if (currentValue != 0 || string.IsNullOrWhiteSpace(legacyValue))
        {
            return;
        }

        changes[targetColumn] = ParseLegacyEpochMillis(legacyValue, itemId, targetColumn);
    }

    private static long ParseLegacyEpochMillis(string value, string itemId, string targetColumn)
    {
        var text = value.Trim();
        if (HasExplicitUtcOffset(text)
            && DateTimeOffset.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces,
                out var offsetMoment))
        {
            return offsetMoment.ToUnixTimeMilliseconds();
        }

        if (DateTime.TryParse(
                text,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AllowWhiteSpaces,
                out var localMoment))
        {
            // Historic PC/phone payloads without an offset were defined as China local time.
            return new DateTimeOffset(
                DateTime.SpecifyKind(localMoment, DateTimeKind.Unspecified),
                TimeSpan.FromHours(8)).ToUnixTimeMilliseconds();
        }

        throw new InvalidOperationException(
            $"Canonical timestamp backfill failed for '{itemId}.{targetColumn}': '{value}'.");
    }

    private static bool HasExplicitUtcOffset(string value)
    {
        if (value.EndsWith("Z", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return value.Length >= 6
            && (value[^6] is '+' or '-')
            && char.IsAsciiDigit(value[^5])
            && char.IsAsciiDigit(value[^4])
            && value[^3] == ':'
            && char.IsAsciiDigit(value[^2])
            && char.IsAsciiDigit(value[^1]);
    }

    private static async Task<HashSet<string>> GetItemColumnsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(items)";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var columns = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static async Task<HashSet<string>> GetProgressNodeColumnsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(progress_nodes)";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var columns = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    private static async Task<HashSet<string>> GetTimelineColumnsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(timeline)";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var columns = new HashSet<string>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            columns.Add(reader.GetString(1));
        }

        return columns;
    }

    /// <summary>CR-034 P1：精确读取 progress_nodes.plan_generation_id 列定义；不存在返回 null。</summary>
    /// <remarks>PRAGMA table_info 列序：cid, name, type, notnull, dflt_value, pk。</remarks>
    private static async Task<PlanGenerationColumnInfo?> GetPlanGenerationColumnInfoAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(progress_nodes)";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!string.Equals(reader.GetString(1), "plan_generation_id", StringComparison.Ordinal))
            {
                continue;
            }

            return new PlanGenerationColumnInfo(
                reader.GetString(2),
                reader.GetInt64(3) != 0,
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt64(5) != 0);
        }

        return null;
    }

    /// <summary>CR-034 B2：精确读取 edit_log.batch_id 列定义；不存在返回 null。</summary>
    /// <remarks>PRAGMA table_info 列序：cid, name, type, notnull, dflt_value, pk。</remarks>
    private static async Task<EditLogBatchIdColumnInfo?> GetEditLogBatchIdColumnInfoAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(edit_log)";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            if (!string.Equals(reader.GetString(1), "batch_id", StringComparison.Ordinal))
            {
                continue;
            }

            return new EditLogBatchIdColumnInfo(
                reader.GetString(2),
                reader.GetInt64(3) != 0,
                reader.IsDBNull(4) ? null : reader.GetString(4),
                reader.GetInt64(5) != 0);
        }

        return null;
    }

    /// <summary>CR-034 P1：精确读取 idx_progress_nodes_generation 索引定义；不存在返回 null。</summary>
    /// <remarks>PRAGMA index_list 列序：seq, name, unique, origin, partial；
    /// PRAGMA index_xinfo 列序：seqno, cid, name, desc, coll, key——key=1 才是真正参与排序的列，
    /// rowid 辅助项（key=0）不算第三个 key。</remarks>
    private static async Task<GenerationIndexInfo?> GetGenerationIndexInfoAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        var unique = false;
        var partial = false;
        var found = false;
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "PRAGMA index_list('progress_nodes')";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (!string.Equals(reader.GetString(1), "idx_progress_nodes_generation", StringComparison.Ordinal))
                {
                    continue;
                }

                found = true;
                unique = reader.GetInt64(2) != 0;
                partial = reader.GetInt64(4) != 0;
                break;
            }
        }

        if (!found)
        {
            return null;
        }

        var keyColumns = new List<IndexKeyColumn>();
        await using (var command = connection.CreateCommand())
        {
            command.Transaction = transaction;
            command.CommandText = "PRAGMA index_xinfo('idx_progress_nodes_generation')";
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                if (reader.GetInt64(5) == 0)
                {
                    continue;
                }

                keyColumns.Add(new IndexKeyColumn(
                    reader.GetString(2),
                    reader.GetInt64(3) != 0,
                    reader.GetString(4)));
            }
        }

        return new GenerationIndexInfo(unique, partial, keyColumns);
    }

    private static async Task<bool> ObjectExistsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string type,
        string name,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type=$type AND name=$name)";
        command.Parameters.AddWithValue("$type", type);
        command.Parameters.AddWithValue("$name", name);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    private static async Task<bool> TableExistsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string tableName,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type='table' AND name=$name)";
        command.Parameters.AddWithValue("$name", tableName);
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken)) == 1;
    }

    /// <summary>CR-021：tombstones 主键是否已是 (tbl, id) 复合主键。</summary>
    /// <remarks>PRAGMA table_info 的第 6 列（索引 5）是 pk：非主键列为 0，主键列为 1 起的序号。</remarks>
    /// <summary>
    /// 2.1 must not silently accept a same-named table with a weaker delete contract. Unlike
    /// the older C2C tombstone table this schema is add-only and has no foreign key, so an
    /// unknown remote delete can be retained before its record ever arrives.
    /// </summary>
    private static async Task<bool> MobileTombstoneSchemaIsExactAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        var expected = new Dictionary<string, (string Type, bool NotNull, bool PrimaryKey)>(StringComparer.Ordinal)
        {
            ["item_id"] = ("TEXT", true, true),
            ["local_item_id"] = ("TEXT", true, false),
            ["deleted_at_ms"] = ("INTEGER", true, false),
            ["origin"] = ("TEXT", true, false),
            ["last_known_type"] = ("TEXT", true, false),
        };

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(mobile_tombstones)";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var actual = new Dictionary<string, (string Type, bool NotNull, bool PrimaryKey)>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            actual[reader.GetString(1)] = (
                reader.GetString(2),
                reader.GetInt64(3) != 0,
                reader.GetInt64(5) != 0);
        }

        return actual.Count == expected.Count
            && expected.All(pair => actual.TryGetValue(pair.Key, out var found)
                && found == pair.Value)
            && await ObjectExistsAsync(
                connection,
                transaction,
                "index",
                "idx_mobile_tombstones_deleted_at_ms",
                cancellationToken);
    }

    private static async Task<bool> MobileCounterpartSchemaIsExactAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        var expected = new Dictionary<string, (string Type, bool NotNull, bool PrimaryKey)>(StringComparer.Ordinal)
        {
            ["local_item_id"] = ("TEXT", true, true),
            ["mobile_item_id"] = ("TEXT", true, false),
            ["observed_at_ms"] = ("INTEGER", true, false),
            ["source"] = ("TEXT", true, false),
        };

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(mobile_counterparts)";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var actual = new Dictionary<string, (string Type, bool NotNull, bool PrimaryKey)>(StringComparer.Ordinal);
        while (await reader.ReadAsync(cancellationToken))
        {
            actual[reader.GetString(1)] = (
                reader.GetString(2),
                reader.GetInt64(3) != 0,
                reader.GetInt64(5) != 0);
        }

        return actual.Count == expected.Count
            && expected.All(pair => actual.TryGetValue(pair.Key, out var found) && found == pair.Value)
            && await ObjectExistsAsync(
                connection,
                transaction,
                "index",
                "idx_mobile_counterparts_mobile_item_id",
                cancellationToken);
    }

    private static async Task BackfillMobileCounterpartsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await ExecuteNonQueryAsync(
            connection,
            transaction,
            """
            INSERT INTO mobile_counterparts(local_item_id, mobile_item_id, observed_at_ms, source)
            SELECT id,
                   CASE WHEN TRIM(origin_ref)<>'' THEN origin_ref ELSE id END,
                   CASE WHEN updated_at_ms>0 THEN updated_at_ms ELSE created_at_ms END,
                   'migration_2_3'
            FROM items
            WHERE canonical_type IN ('DAILY_REMINDER', 'SITE_FACT', 'SITE_ISSUE', 'WORK_TASK', 'WORK_NOTE')
            ON CONFLICT(local_item_id) DO NOTHING
            """,
            cancellationToken);
    }

    private static async Task<bool> TombstonePrimaryKeyIsCompositeAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "PRAGMA table_info(tombstones)";
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        var idInKey = false;
        var tableInKey = false;
        while (await reader.ReadAsync(cancellationToken))
        {
            var name = reader.GetString(1);
            var primaryKeyOrdinal = reader.GetInt32(5);
            if (string.Equals(name, "id", StringComparison.Ordinal))
            {
                idInKey = primaryKeyOrdinal > 0;
            }
            else if (string.Equals(name, "tbl", StringComparison.Ordinal))
            {
                tableInKey = primaryKeyOrdinal > 0;
            }
        }

        return idInKey && tableInKey;
    }

    /// <summary>
    /// CR-021：把 tombstones 主键从 id 重建为 (tbl, id)。
    /// 必须在调用方的同一事务内执行；任何一步抛出都由调用方 Rollback 整体回滚。
    /// </summary>
    private static async Task RebuildTombstonesWithCompositeKeyAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken cancellationToken)
    {
        // 步骤 1：旧表允许 id 为 NULL（SQLite 对 "id TEXT PRIMARY KEY" 不隐含 NOT NULL），
        // 新表 id TEXT NOT NULL 会让复制撞约束。先给明确诊断，禁止猜造或丢弃（设计\15 §5.2）。
        var unusableRows = await ScalarLongAsync(
            connection,
            transaction,
            """
            SELECT COUNT(*) FROM tombstones
            WHERE id IS NULL OR TRIM(id)='' OR tbl IS NULL OR TRIM(tbl)=''
            """,
            cancellationToken);
        if (unusableRows != 0)
        {
            throw new InvalidOperationException(
                $"tombstones 迁移中止：存在 {unusableRows} 行 id 或 tbl 为空，无法进入 (tbl, id) 复合主键。"
                + "请人工核查这些行后再迁移；迁移器不允许猜造或丢弃记录。");
        }

        var beforeCount = await ScalarLongAsync(
            connection, transaction, "SELECT COUNT(*) FROM tombstones", cancellationToken);

        // 步骤 2：建新表并整表复制。
        // 旧主键保证 id 全局唯一 ⇒ (tbl, id) 必然唯一 ⇒ 复制不可能因去重丢行。
        // 故意不写 DROP TABLE IF EXISTS：中间表只存在于本事务内，任何失败都会回滚，
        // 不可能残留；若它竟然已存在，那是异常状态，就该在这里响亮地失败。
        await ExecuteNonQueryAsync(
            connection,
            transaction,
            """
            CREATE TABLE tombstones_cr021 (
              id TEXT NOT NULL,
              tbl TEXT NOT NULL,
              deleted_at TEXT NOT NULL,
              by_device TEXT NOT NULL DEFAULT '',
              PRIMARY KEY (tbl, id)
            )
            """,
            cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            transaction,
            """
            INSERT INTO tombstones_cr021(id, tbl, deleted_at, by_device)
            SELECT id, tbl, deleted_at, by_device FROM tombstones
            """,
            cancellationToken);

        // 步骤 3：核对计数，不等即抛（调用方回滚整个事务）。
        var copiedCount = await ScalarLongAsync(
            connection, transaction, "SELECT COUNT(*) FROM tombstones_cr021", cancellationToken);
        if (copiedCount != beforeCount)
        {
            throw new InvalidOperationException(
                $"tombstones 迁移中止：复制前 {beforeCount} 行、复制后 {copiedCount} 行，计数不一致。");
        }

        // 步骤 4：替换旧表。
        await ExecuteNonQueryAsync(connection, transaction, "DROP TABLE tombstones", cancellationToken);
        await ExecuteNonQueryAsync(
            connection,
            transaction,
            "ALTER TABLE tombstones_cr021 RENAME TO tombstones",
            cancellationToken);

        // 步骤 5：自证。主键必须真的变了，行数必须一行不差。
        if (!await TombstonePrimaryKeyIsCompositeAsync(connection, transaction, cancellationToken))
        {
            throw new InvalidOperationException("tombstones 迁移中止：重建后主键仍不是 (tbl, id)。");
        }

        var finalCount = await ScalarLongAsync(
            connection, transaction, "SELECT COUNT(*) FROM tombstones", cancellationToken);
        if (finalCount != beforeCount)
        {
            throw new InvalidOperationException(
                $"tombstones 迁移中止：重建后 {finalCount} 行，与迁移前 {beforeCount} 行不一致。");
        }
    }

    private static async Task<long> ScalarLongAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return Convert.ToInt64(await command.ExecuteScalarAsync(cancellationToken));
    }

    private static async Task ExecuteNonQueryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken cancellationToken,
        params (string Name, object Value)[] parameters)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
        {
            command.Parameters.AddWithValue(name, value);
        }

        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task<object?> ExecuteScalarAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = connection.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = sql;
        return await command.ExecuteScalarAsync(cancellationToken);
    }

    private sealed record LegacyTimestampRow(
        string Id,
        string CreatedAt,
        string UpdatedAt,
        string DueUpdatedAt,
        string RemindUpdatedAt,
        string ClosedAt,
        long CreatedAtMillis,
        long UpdatedAtMillis,
        long DueUpdatedAtMillis,
        long RemindUpdatedAtMillis,
        long ClosedAtMillis);

    /// <summary>CR-034 P1：plan_generation_id 列的精确定义快照。</summary>
    private sealed record PlanGenerationColumnInfo(string Type, bool NotNull, string? DefaultValue, bool PrimaryKey);

    /// <summary>CR-034 B2：edit_log.batch_id 列的精确定义快照。</summary>
    private sealed record EditLogBatchIdColumnInfo(string Type, bool NotNull, string? DefaultValue, bool PrimaryKey);

    /// <summary>CR-034 P1：索引 key 列的精确排序/排序规则快照。</summary>
    private sealed record IndexKeyColumn(string Name, bool Descending, string Collation);

    /// <summary>CR-034 P1：idx_progress_nodes_generation 索引的精确定义快照。</summary>
    private sealed record GenerationIndexInfo(bool Unique, bool Partial, IReadOnlyList<IndexKeyColumn> Columns)
    {
        public bool Exact =>
            !Unique
            && !Partial
            && Columns.Count == 2
            && Columns[0] is { Name: "plan_generation_id", Descending: false, Collation: "BINARY" }
            && Columns[1] is { Name: "id", Descending: false, Collation: "BINARY" };
    }
}
