using System.Collections.Concurrent;
using GymFlow.AccessAgent.Abstractions;
using GymFlow.AccessAgent.Security;
using Microsoft.Data.Sqlite;

namespace GymFlow.AccessAgent.Offline;

public sealed partial class SqliteAccessOfflineStore
{
    private readonly SemaphoreSlim _authorizationInitialization = new(1, 1);
    private bool _authorizationInitialized;
    private readonly ConcurrentDictionary<string, AuthorizationOperation> _revocationsAwaitingRetention = new();

    private string PairingScope(AgentCredentials credentials) =>
        _protector.ComputeLookupHash($"offline-pairing:{credentials.GymId:N}:{credentials.AgentId:N}:" +
            credentials.ApiBaseUrl.TrimEnd('/'), 0, credentials.Secret);

    private string AuthorizationLookup(AgentCredentials credentials, AuthorizationKey key) =>
        ComputeScopedLookupHash(credentials.GymId, credentials.AgentId, key.Attempt.DeviceKey,
            key.ProviderKey, key.Attempt.CredentialType, key.Attempt.ExternalIdentifier);

    private static SqliteCommand AuthorizationCommand(SqliteConnection connection, SqliteTransaction tx,
        string sql, params (string Name, object? Value)[] parameters)
    {
        var command = connection.CreateCommand();
        command.Transaction = tx;
        command.CommandText = sql;
        foreach (var (name, value) in parameters)
            command.Parameters.AddWithValue(name, value ?? DBNull.Value);
        return command;
    }

    private async Task InitializeAuthorizationAsync(CancellationToken token)
    {
        await _authorizationInitialization.WaitAsync(token);
        try
        {
            if (_authorizationInitialized) return;
            await InitializeAsync(token);
            await using var connection = await OpenConnectionAsync(token);
            using var tx = connection.BeginTransaction(deferred: false);
            await using var command = AuthorizationCommand(connection, tx, """
                CREATE TABLE IF NOT EXISTS OfflineAuthorizationState (
                    Id INTEGER PRIMARY KEY CHECK (Id = 1), Pairing TEXT NOT NULL,
                    Binding TEXT NOT NULL,
                    Blocked INTEGER NOT NULL, RecoveryRequired INTEGER NOT NULL,
                    Sequence INTEGER NOT NULL DEFAULT 0, AppliedSequence INTEGER NOT NULL DEFAULT 0
                );
                CREATE TABLE IF NOT EXISTS LocalReleaseSuspension (
                    Id INTEGER PRIMARY KEY CHECK (Id = 1), Suspended INTEGER NOT NULL,
                    ActorSid TEXT NOT NULL, ChangedAt TEXT NOT NULL, Reason TEXT NOT NULL
                );
                CREATE TABLE IF NOT EXISTS OfflineReleaseClaims (
                    Pairing TEXT NOT NULL, RequestId TEXT NOT NULL,
                    PRIMARY KEY (Pairing, RequestId)
                );
                CREATE TABLE IF NOT EXISTS OfflineAuthorizations (
                    Pairing TEXT NOT NULL, Lookup TEXT NOT NULL,
                    Provider TEXT NOT NULL, Type INTEGER NOT NULL, Device TEXT NOT NULL,
                    ProtectedReference TEXT, Allowed INTEGER, Reason TEXT,
                    Revision TEXT NOT NULL, Pending TEXT, PendingBackground INTEGER NOT NULL DEFAULT 0,
                    ProofId TEXT, ProofAt TEXT, CheckedAt TEXT, RevalidationOutcome TEXT,
                    PRIMARY KEY (Pairing, Lookup)
                );
                UPDATE OfflineAuthorizationState SET RecoveryRequired = 1
                WHERE EXISTS (
                    SELECT 1 FROM OfflineAuthorizations
                    WHERE Pairing = OfflineAuthorizationState.Pairing AND Pending IS NOT NULL
                      AND PendingBackground = 0
                );
                UPDATE OfflineAuthorizations SET PendingBackground = 2
                WHERE Pending IS NOT NULL AND PendingBackground = 1;
                """);
            await command.ExecuteNonQueryAsync(token);
            await tx.CommitAsync(token);
            _authorizationInitialized = true;
        }
        finally
        {
            _authorizationInitialization.Release();
        }
    }

    private async Task<string> BindPairingAsync(SqliteConnection connection, SqliteTransaction tx,
        AgentCredentials credentials, CancellationToken token)
    {
        var binding = PairingScope(credentials);
        await using var read = AuthorizationCommand(connection, tx,
            "SELECT Pairing, Binding FROM OfflineAuthorizationState WHERE Id = 1;");
        string? current = null;
        await using (var reader = await read.ExecuteReaderAsync(token))
        {
            if (await reader.ReadAsync(token))
            {
                current = reader.GetString(0);
                if (reader.GetString(1) == binding) return current;
            }
        }
        var scope = Guid.NewGuid().ToString("N");

        if (current is null)
        {
            var now = DateTime.UtcNow;
            await using var convert = AuthorizationCommand(connection, tx, """
                INSERT INTO OfflineAuthorizations
                    (Pairing, Lookup, Provider, Type, Device, ProtectedReference, Allowed, Reason, Revision)
                SELECT $scope, LookupHash, ProviderKey, CredentialType, DeviceKey,
                       EncryptedExternalIdentifier, Allowed, Reason, lower(hex(randomblob(16)))
                FROM CachedPermissions
                WHERE GymId = $gym AND AgentId = $agent AND DeviceKey <> ''
                  AND (Allowed = 0 OR (
                    $legacyEnabled = 1 AND ValidUntil > $now AND (
                      CredentialType <> $pin OR (UpdatedAt > $pinCutoff AND UpdatedAt <= $now)
                    )
                  ));
                """, ("$scope", scope), ("$gym", credentials.GymId.ToString()),
                ("$agent", credentials.AgentId.ToString()), ("$now", ToDatabaseDateTime(now)),
                ("$pinCutoff", ToDatabaseDateTime(now.AddMinutes(-5))),
                ("$pin", (int)AccessCredentialType.PinExternalId),
                ("$legacyEnabled", _options.PermissionCacheMinutes > 0));
            await convert.ExecuteNonQueryAsync(token);
        }
        else
        {
            // A different secret, API or pair cannot recover the former pair's decisions.
            await using var retire = AuthorizationCommand(connection, tx, "DELETE FROM OfflineAuthorizations; DELETE FROM OfflineReleaseClaims;");
            await retire.ExecuteNonQueryAsync(token);
        }

        await using var write = AuthorizationCommand(connection, tx, """
            INSERT INTO OfflineAuthorizationState (Id, Pairing, Binding, Blocked, RecoveryRequired)
            VALUES (1, $scope, $binding, 0, 0)
            ON CONFLICT(Id) DO UPDATE SET Pairing = excluded.Pairing, Binding = excluded.Binding, Blocked = 0, RecoveryRequired = 0,
                Sequence = 0, AppliedSequence = 0;
            """, ("$scope", scope), ("$binding", binding));
        await write.ExecuteNonQueryAsync(token);
        return scope;
    }

    public async Task<AuthorizationOperation?> BeginAsync(AgentCredentials credentials, AuthorizationKey key,
        RevalidationCandidate? candidate, CancellationToken token)
    {
        await InitializeAuthorizationAsync(token);
        await using var connection = await OpenConnectionAsync(token);
        using var tx = connection.BeginTransaction(deferred: false);
        var scope = await BindPairingAsync(connection, tx, credentials, token);
        var lookup = AuthorizationLookup(credentials, key);
        await using var next = AuthorizationCommand(connection, tx, """
            UPDATE OfflineAuthorizationState SET Sequence = Sequence + 1 WHERE Id = 1 RETURNING Sequence;
            """);
        var sequence = (long)(await next.ExecuteScalarAsync(token))!;
        var id = Guid.NewGuid().ToString("N");
        await using var previous = AuthorizationCommand(connection, tx, """
            SELECT Pending, PendingBackground FROM OfflineAuthorizations
            WHERE Pairing = $scope AND Lookup = $lookup;
            """, ("$scope", scope), ("$lookup", lookup));
        string? previousOperation = null;
        var previousBackground = 0;
        await using (var reader = await previous.ExecuteReaderAsync(token))
        {
            if (await reader.ReadAsync(token) && !reader.IsDBNull(0))
            {
                previousOperation = reader.GetString(0);
                previousBackground = reader.GetInt32(1);
            }
        }
        var awaitingRetention = previousOperation is not null && _revocationsAwaitingRetention.ContainsKey(previousOperation);
        var scopedRetention = previousOperation is not null && (previousBackground == 2 || awaitingRetention);
        var unresolved = previousOperation is not null && (previousBackground != 1 || scopedRetention);

        var sql = candidate is null
            ? """
              INSERT INTO OfflineAuthorizations (Pairing, Lookup, Provider, Type, Device, Revision, Pending)
              VALUES ($scope, $lookup, $provider, $type, $device, $id, $id)
              ON CONFLICT(Pairing, Lookup) DO UPDATE SET Pending = $id, PendingBackground = 0;
              """
            : """
              UPDATE OfflineAuthorizations SET Pending = $id,
                  PendingBackground = CASE WHEN $scopedRetention = 1 THEN 2 ELSE 1 END
              WHERE Pairing = $scope AND Lookup = $lookup AND Revision = $revision
                AND (Pending IS NULL OR PendingBackground = 2);
              """;
        await using var command = AuthorizationCommand(connection, tx, sql, ("$scope", scope),
            ("$lookup", lookup), ("$provider", key.ProviderKey), ("$type", (int)key.Attempt.CredentialType),
            ("$device", key.Attempt.DeviceKey), ("$id", id), ("$revision", candidate?.Revision),
            ("$scopedRetention", scopedRetention));
        var applied = await command.ExecuteNonQueryAsync(token);
        await tx.CommitAsync(token);
        if (applied != 1) return null;
        if (awaitingRetention) _revocationsAwaitingRetention.TryRemove(previousOperation!, out _);
        return new(scope, lookup, id, sequence, unresolved, candidate is not null, scopedRetention);
    }

    public async Task RetainRevocationsAsync(IReadOnlyCollection<AuthorizationOperation> operations,
        CancellationToken token)
    {
        // Pending was written before the request. Preserve it in this process even if SQLite
        // refuses this write, and let startup recover it if the process stops first.
        foreach (var operation in operations)
            _revocationsAwaitingRetention[operation.Operation] = operation;

        await InitializeAuthorizationAsync(token);
        await using var connection = await OpenConnectionAsync(token);
        using var tx = connection.BeginTransaction(deferred: false);
        foreach (var operation in operations)
        {
            await using var command = AuthorizationCommand(connection, tx, """
                UPDATE OfflineAuthorizations SET PendingBackground = 2
                WHERE Pairing = $scope AND Lookup = $lookup AND Pending = $operation;
                """, ("$scope", operation.Scope), ("$lookup", operation.Lookup), ("$operation", operation.Operation));
            await command.ExecuteNonQueryAsync(token);
        }
        await tx.CommitAsync(token);
        foreach (var operation in operations)
            _revocationsAwaitingRetention.TryRemove(operation.Operation, out _);
    }

    public async Task<bool> FinishAsync(AuthorizationOperation operation, AccessDeviceDecision? fresh,
        DeviceAccessAttempt? proof, bool authenticatedResponse, bool globalDenial, CancellationToken token,
        string? revalidationOutcome = null)
    {
        await InitializeAuthorizationAsync(token);
        await using var connection = await OpenConnectionAsync(token);
        using var tx = connection.BeginTransaction(deferred: false);
        var confirmed = fresh is not null || authenticatedResponse || globalDenial;
        var allowTransportCleanup = !operation.PreviouslyUnresolved &&
            !_revocationsAwaitingRetention.ContainsKey(operation.Operation);
        await using var update = AuthorizationCommand(connection, tx, """
            UPDATE OfflineAuthorizations SET
                Pending = CASE WHEN $confirmed = 1 OR ($cleanup = 1 AND PendingBackground <> 2)
                    THEN NULL ELSE Pending END,
                PendingBackground = CASE WHEN $confirmed = 0 AND $cleanup = 0
                    AND (PendingBackground = 1 OR $scopedRetention = 1) THEN 2 ELSE PendingBackground END,
                Revision = CASE WHEN $decision = 1 THEN $operation ELSE Revision END,
                Allowed = CASE WHEN $decision = 1 THEN $allowed ELSE Allowed END,
                Reason = CASE WHEN $decision = 1 THEN $reason ELSE Reason END,
                ProtectedReference = CASE WHEN $proofId IS NOT NULL THEN $reference
                    WHEN $decision = 1 AND $allowed = 0 THEN NULL ELSE ProtectedReference END,
                ProofId = CASE WHEN $proofId IS NOT NULL THEN $proofId
                    WHEN $decision = 1 AND $allowed = 0 THEN NULL ELSE ProofId END,
                ProofAt = CASE WHEN $proofId IS NOT NULL THEN $proofAt ELSE ProofAt END,
                CheckedAt = CASE WHEN $outcome IS NOT NULL THEN $now ELSE CheckedAt END,
                RevalidationOutcome = CASE WHEN $proofId IS NOT NULL THEN NULL
                    WHEN $outcome IS NOT NULL THEN $outcome ELSE RevalidationOutcome END
            WHERE Pairing = $scope AND Lookup = $lookup AND Pending = $operation
              AND EXISTS (SELECT 1 FROM OfflineAuthorizationState WHERE Id = 1 AND Pairing = $scope);
            """, ("$confirmed", confirmed), ("$cleanup", allowTransportCleanup),
            ("$scopedRetention", operation.PreviouslyScopedRetention),
            ("$decision", fresh is not null), ("$allowed", fresh?.Allowed),
            ("$reason", fresh?.Reason), ("$reference", proof is null ? null : _protector.Protect(proof.ExternalIdentifier)),
            ("$proofId", proof?.RequestId.ToString()), ("$proofAt", proof is null ? null : ToDatabaseDateTime(proof.OccurredAt)),
            ("$outcome", revalidationOutcome),
            ("$now", ToDatabaseDateTime(DateTime.UtcNow)), ("$scope", operation.Scope),
            ("$lookup", operation.Lookup), ("$operation", operation.Operation));
        var applied = await update.ExecuteNonQueryAsync(token) == 1;
        if (globalDenial || applied && authenticatedResponse && !operation.Background)
        {
            await using var gate = AuthorizationCommand(connection, tx, """
                UPDATE OfflineAuthorizationState SET Blocked = $blocked, RecoveryRequired = 0,
                    AppliedSequence = $sequence
                WHERE Id = 1 AND Pairing = $scope AND AppliedSequence < $sequence;
                """, ("$blocked", globalDenial), ("$scope", operation.Scope), ("$sequence", operation.Sequence));
            await gate.ExecuteNonQueryAsync(token);
        }
        await tx.CommitAsync(token);
        if (applied && confirmed) _revocationsAwaitingRetention.TryRemove(operation.Operation, out _);
        return applied;
    }

    public async Task<AccessDeviceDecision?> ReadAsync(AgentCredentials credentials, AuthorizationKey key,
        CancellationToken token)
    {
        await InitializeAuthorizationAsync(token);
        await using var connection = await OpenConnectionAsync(token);
        using var tx = connection.BeginTransaction(deferred: false);
        var scope = await BindPairingAsync(connection, tx, credentials, token);
        await using var command = AuthorizationCommand(connection, tx, """
            SELECT Allowed, Reason, Revision FROM OfflineAuthorizations
            WHERE Pairing = $scope AND Lookup = $lookup AND Pending IS NULL AND Allowed IS NOT NULL
              AND EXISTS (SELECT 1 FROM OfflineAuthorizationState
                  WHERE Id = 1 AND Pairing = $scope AND Blocked = 0 AND RecoveryRequired = 0)
              AND NOT EXISTS (SELECT 1 FROM LocalReleaseSuspension WHERE Id = 1 AND Suspended = 1);
            """, ("$scope", scope), ("$lookup", AuthorizationLookup(credentials, key)));
        AccessDeviceDecision? decision;
        await using (var reader = await command.ExecuteReaderAsync(token))
            decision = await reader.ReadAsync(token) ? new AccessDeviceDecision(reader.GetBoolean(0), reader.GetString(1))
                { AuthorizationRevision = reader.GetString(2) } : null;
        await tx.CommitAsync(token);
        return decision;
    }

    public async Task<IReadOnlyList<RevalidationCandidate>> CandidatesAsync(AgentCredentials credentials,
        CancellationToken token)
    {
        var outstandingRetentions = _revocationsAwaitingRetention.Values.ToArray();
        if (outstandingRetentions.Length != 0) await RetainRevocationsAsync(outstandingRetentions, token);

        await InitializeAuthorizationAsync(token);
        await using var connection = await OpenConnectionAsync(token);
        using var tx = connection.BeginTransaction(deferred: false);
        var scope = await BindPairingAsync(connection, tx, credentials, token);
        await using var command = AuthorizationCommand(connection, tx, """
            SELECT Lookup, Revision, Provider, Type, Device, ProtectedReference, ProofId, ProofAt
            FROM OfflineAuthorizations
            WHERE Pairing = $scope AND Allowed = 1 AND ProofId IS NOT NULL
              AND (Pending IS NULL OR PendingBackground = 2)
            ORDER BY CheckedAt, Lookup LIMIT 25;
            """, ("$scope", scope));
        var result = new List<RevalidationCandidate>();
        await using (var reader = await command.ExecuteReaderAsync(token))
        {
            while (await reader.ReadAsync(token))
                result.Add(new(reader.GetString(0), reader.GetString(1), new(reader.GetString(2),
                    new(Guid.Parse(reader.GetString(6)), _protector.Unprotect(reader.GetString(5)),
                        (AccessCredentialType)reader.GetInt32(3), ParseDatabaseDateTime(reader.GetString(7)),
                        reader.GetString(4)))));
        }
        await tx.CommitAsync(token);
        return result;
    }

    public async Task<bool> ApplyAuthorizedAsync(AgentCredentials credentials, AuthorizationKey key,
        string revision, Func<CancellationToken, Task> dispatch, CancellationToken token)
    {
        await InitializeAuthorizationAsync(token);
        await using var connection = await OpenConnectionAsync(token);
        // Serialize the release boundary with persisted denials and the separate Windows command.
        using var tx = connection.BeginTransaction(deferred: false);
        var scope = await BindPairingAsync(connection, tx, credentials, token);
        await using var command = AuthorizationCommand(connection, tx, """
            SELECT EXISTS (
                SELECT 1 FROM OfflineAuthorizations a
                JOIN OfflineAuthorizationState s ON s.Id = 1 AND s.Pairing = a.Pairing
                WHERE a.Pairing = $scope AND a.Lookup = $lookup AND a.Revision = $revision
                  AND a.Pending IS NULL AND a.Allowed = 1 AND s.Blocked = 0 AND s.RecoveryRequired = 0
                  AND NOT EXISTS (SELECT 1 FROM LocalReleaseSuspension WHERE Id = 1 AND Suspended = 1)
            );
            """, ("$scope", scope), ("$lookup", AuthorizationLookup(credentials, key)), ("$revision", revision));
        if ((long)(await command.ExecuteScalarAsync(token))! != 1)
        {
            await tx.CommitAsync(token);
            return false;
        }
        await using var claim = AuthorizationCommand(connection, tx, """
            INSERT OR IGNORE INTO OfflineReleaseClaims (Pairing, RequestId) VALUES ($scope, $id);
            """, ("$scope", scope), ("$id", key.Attempt.RequestId.ToString()));
        var claimed = await claim.ExecuteNonQueryAsync(token) == 1;
        await tx.CommitAsync(token);
        if (!claimed) return false;

        // Commit the at-most-once claim before the device side effect; recheck after reacquiring the writer lock.
        using var dispatchTx = connection.BeginTransaction(deferred: false);
        command.Transaction = dispatchTx;
        if ((long)(await command.ExecuteScalarAsync(token))! != 1) return false;
        await dispatch(token);
        return true;
    }
}
