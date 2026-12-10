using GymFlow.AccessAgent.Offline;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace GymFlow.AccessAgent.Tests.Offline;

public class SqlitePhysicalPassageOfflineStoreTests
{
    [Fact]
    public async Task EnqueueAndMarkSyncedAsync_ShouldPersistPassage()
    {
        var databasePath =
            CreateDatabasePath();

        try
        {
            var store =
                CreateStore(
                    databasePath);

            var now =
                DateTime.UtcNow;

            var passage =
                new PendingPhysicalPassage(
                    Guid.NewGuid(),
                    now.AddSeconds(-2),
                    now,
                    null,
                    "door-a");

            await store.EnqueueAsync(
                passage,
                CancellationToken.None);

            Assert.Equal(
                1,
                await store.CountPendingAsync(
                    CancellationToken.None));

            var pending =
                await store.GetPendingAsync(
                    100,
                    CancellationToken.None);

            var result =
                Assert.Single(
                    pending);

            Assert.Equal(
                passage.RequestId,
                result.RequestId);

            Assert.Equal(
                passage.OccurredAt,
                result.OccurredAt);

            Assert.Equal(
                passage.CreatedAt,
                result.CreatedAt);

            Assert.Null(
                result.SyncedAt);

            await store.MarkSyncedAsync(
                passage.RequestId,
                now.AddMinutes(1),
                CancellationToken.None);

            Assert.Equal(
                0,
                await store.CountPendingAsync(
                    CancellationToken.None));

            Assert.Empty(
                await store.GetPendingAsync(
                    100,
                    CancellationToken.None));
        }
        finally
        {
            Cleanup(
                databasePath);
        }
    }

    [Fact]
    public async Task EnqueueAsync_WhenRequestAlreadyExists_ShouldBeIdempotent()
    {
        var databasePath =
            CreateDatabasePath();

        try
        {
            var store =
                CreateStore(
                    databasePath);

            var requestId =
                Guid.NewGuid();

            var now =
                DateTime.UtcNow;

            var first =
                new PendingPhysicalPassage(
                    requestId,
                    now,
                    now,
                    null,
                    "door-a");

            var duplicate =
                new PendingPhysicalPassage(
                    requestId,
                    now.AddMinutes(5),
                    now.AddMinutes(5),
                    null,
                    "door-b");

            await store.EnqueueAsync(
                first,
                CancellationToken.None);

            await store.EnqueueAsync(
                duplicate,
                CancellationToken.None);

            var pending =
                await store.GetPendingAsync(
                    100,
                    CancellationToken.None);

            var result =
                Assert.Single(
                    pending);

            Assert.Equal(
                first.OccurredAt,
                result.OccurredAt);

            Assert.Equal(
                first.CreatedAt,
                result.CreatedAt);
        }
        finally
        {
            Cleanup(
                databasePath);
        }
    }

    [Fact]
    public async Task LegacyQueueRetainsTerminalEvidenceAndExcludesItAfterRestart()
    {
        var path = CreateDatabasePath();
        var ct = CancellationToken.None;
        var now = DateTime.UtcNow;
        var rejected = new PendingPhysicalPassage(Guid.NewGuid(), now, now, null, "door-a");
        var remaining = new PendingPhysicalPassage(Guid.NewGuid(), now, now.AddSeconds(1), null, "door-b");
        try
        {
            await using var db = new SqliteConnection($"Data Source={path};Pooling=False");
            await db.OpenAsync(ct);
            await using var query = db.CreateCommand();
            query.CommandText = """
                CREATE TABLE PendingPhysicalPassages (
                    RequestId TEXT PRIMARY KEY, OccurredAt TEXT NOT NULL, CreatedAt TEXT NOT NULL,
                    SyncedAt TEXT NULL, DeviceKey TEXT NOT NULL DEFAULT ''
                );
                INSERT INTO PendingPhysicalPassages VALUES ($id, $at, $at, NULL, 'door-a');
                """;
            query.Parameters.AddWithValue("$id", rejected.RequestId.ToString());
            query.Parameters.AddWithValue("$at", now.ToString("O", System.Globalization.CultureInfo.InvariantCulture));
            await query.ExecuteNonQueryAsync(ct);

            var store = CreateStore(path);
            Assert.Equal(rejected, Assert.Single(await store.GetPendingAsync(10, ct)));
            await store.EnqueueAsync(remaining, ct);
            query.CommandText = """
                CREATE TRIGGER fail_terminal BEFORE UPDATE OF TerminalAt ON PendingPhysicalPassages
                BEGIN SELECT RAISE(ABORT, 'synthetic-terminal-write-failure'); END;
                """;
            await query.ExecuteNonQueryAsync(ct);
            await Assert.ThrowsAsync<SqliteException>(() => store.MarkOfflineRejectedAsync(rejected.RequestId, now, ct));
            Assert.Equal(2, await store.CountPendingAsync(ct));
            Assert.Equal(rejected, (await store.GetPendingAsync(10, ct))[0]);
            query.CommandText = "DROP TRIGGER fail_terminal;";
            await query.ExecuteNonQueryAsync(ct);
            await store.MarkOfflineRejectedAsync(rejected.RequestId, now, ct);

            var restarted = CreateStore(path);
            await restarted.EnqueueAsync(rejected with { DeviceKey = "unexpected-device" }, ct);
            await restarted.MarkOfflineRejectedAsync(rejected.RequestId, now.AddMinutes(1), ct);
            await restarted.MarkSyncedAsync(rejected.RequestId, now.AddMinutes(1), ct);
            Assert.Equal(1, await restarted.CountPendingAsync(ct));
            Assert.Equal(remaining, Assert.Single(await restarted.GetPendingAsync(10, ct)));
            await restarted.MarkSyncedAsync(remaining.RequestId, now.AddMinutes(1), ct);
            Assert.Equal(0, await restarted.CountPendingAsync(ct));

            query.CommandText = """
                SELECT OccurredAt, CreatedAt, DeviceKey, SyncedAt, TerminalAt, TerminalReason
                FROM PendingPhysicalPassages WHERE RequestId = $id;
                """;
            await using var row = await query.ExecuteReaderAsync(ct);
            Assert.True(await row.ReadAsync(ct));
            Assert.Equal(now, DateTime.Parse(row.GetString(0), null, System.Globalization.DateTimeStyles.RoundtripKind));
            Assert.Equal(now, DateTime.Parse(row.GetString(1), null, System.Globalization.DateTimeStyles.RoundtripKind));
            Assert.Equal("door-a", row.GetString(2));
            Assert.True(row.IsDBNull(3));
            Assert.Equal(now, DateTime.Parse(row.GetString(4), null, System.Globalization.DateTimeStyles.RoundtripKind));
            Assert.Equal("OFFLINE_PASSAGE_NOT_ELIGIBLE", row.GetString(5));
            Assert.False(await row.ReadAsync(ct));
        }
        finally
        {
            Cleanup(path);
        }
    }

    private static SqlitePhysicalPassageOfflineStore
        CreateStore(
            string databasePath)
    {
        var options =
            Options.Create(
                new AccessOfflineStoreOptions
                {
                    DatabasePath =
                        databasePath
                });

        return new SqlitePhysicalPassageOfflineStore(
            options);
    }

    private static string CreateDatabasePath()
    {
        return Path.Combine(
            Path.GetTempPath(),
            $"avelri-passage-{Guid.NewGuid():N}.db");
    }

    private static void Cleanup(
        string databasePath)
    {
        SqliteConnection.ClearAllPools();

        DeleteIfExists(
            databasePath);

        DeleteIfExists(
            $"{databasePath}-wal");

        DeleteIfExists(
            $"{databasePath}-shm");
    }

    private static void DeleteIfExists(
        string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
