using System.Net;
using System.Security.Cryptography;
using System.Text;
using GymFlow.AccessAgent.Abstractions;
using GymFlow.AccessAgent.Api;
using GymFlow.AccessAgent.Offline;
using GymFlow.AccessAgent.Security;
using GymFlow.AccessAgent.Services;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace GymFlow.AccessAgent.Tests.Services;

public sealed class AccessDecisionServiceTests : IDisposable
{
    private const string Provider = "synthetic-provider";
    private static readonly CancellationToken Ct = CancellationToken.None;
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"avelri-a463-{Guid.NewGuid():N}.db");
    private readonly AgentCredentials _pair = new(Guid.NewGuid(), Guid.NewGuid(),
        "synthetic-pairing", "https://example.invalid");
    private readonly ILocalSensitiveDataProtector _protector = Substitute.For<ILocalSensitiveDataProtector>();
    private readonly IAgentCredentialStore _credentials = Substitute.For<IAgentCredentialStore>();
    private readonly IAvelriAccessApiClient _api = Substitute.For<IAvelriAccessApiClient>();
    private readonly IPinAttemptLimiter _limiter = Substitute.For<IPinAttemptLimiter>();
    private readonly IAccessDeviceAdapter _adapter = Substitute.For<IAccessDeviceAdapter>();

    public AccessDecisionServiceTests()
    {
        _protector.ComputeLookupHash(Arg.Any<string>(), Arg.Any<int>(), Arg.Any<string>()).Returns(call =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{call[0]}|{call[1]}|{call[2]}"))));
        _protector.Protect(Arg.Any<string>()).Returns(call =>
            Convert.ToBase64String(Encoding.UTF8.GetBytes(call.Arg<string>())));
        _protector.Unprotect(Arg.Any<string>()).Returns(call =>
            Encoding.UTF8.GetString(Convert.FromBase64String(call.Arg<string>())));
        _credentials.LoadAsync(Ct).Returns(_pair);
        _api.LoginAsync(_pair, Ct).Returns(new AgentLoginResult(_pair.AgentId, _pair.GymId, "Synthetic", "test-session"));
        _limiter.TryConsumeAsync(_pair.GymId, Ct).Returns(true);
        _adapter.ProviderKey.Returns(Provider);
    }

    [Theory]
    [InlineData(AccessCredentialType.PinExternalId, true)]
    [InlineData(AccessCredentialType.BiometricExternalId, true)]
    [InlineData(AccessCredentialType.PinExternalId, false)]
    [InlineData(AccessCredentialType.BiometricExternalId, false)]
    public async Task RestartedOfflineUsesLastDecisionAndKeepsQueues(AccessCredentialType type, bool allowed)
    {
        var original = Attempt(type) with { OccurredAt = DateTime.UtcNow.AddDays(-40) };
        var store = Store();
        SetResult(original, allowed);
        Assert.Equal(allowed, (await Service(store).DecideAsync(Provider, original, Ct)).Allowed);
        var existingPassages = new SqlitePhysicalPassageOfflineStore(Options());
        await existingPassages.EnqueueAsync(new(original.RequestId, original.OccurredAt, original.OccurredAt, null,
            original.DeviceKey), Ct);

        var offline = original with { RequestId = Guid.NewGuid(), OccurredAt = DateTime.UtcNow };
        Outage(offline);
        var restarted = Store();
        var decision = await Service(restarted).DecideAsync(Provider, offline, Ct);
        Assert.Equal(allowed, decision.Allowed);
        Assert.Equal(allowed ? "Eligible" : "CredentialInactive", decision.Reason);
        var queued = Assert.Single(await restarted.GetPendingEventsAsync(10, Ct));
        Assert.Equal((offline.RequestId, allowed, AccessDecisionSource.OfflineCache),
            (queued.RequestId, queued.Allowed, queued.Source));
        var passage = Assert.Single(await existingPassages.GetPendingAsync(10, Ct));
        Assert.Equal(original.RequestId, passage.RequestId);
    }

    [Theory]
    [InlineData(AccessCredentialType.PinExternalId, 4, true, true)]
    [InlineData(AccessCredentialType.PinExternalId, 6, true, null)]
    [InlineData(AccessCredentialType.PinExternalId, 6, false, false)]
    [InlineData(AccessCredentialType.BiometricExternalId, 31, true, null)]
    [InlineData(AccessCredentialType.BiometricExternalId, 31, false, false)]
    public async Task ConvertsLegacyDecisionsOnlyOnceWithoutProof(AccessCredentialType type, int age,
        bool allowed, bool? expected)
    {
        var store = Store();
        var key = Key(Attempt(type));
        var now = DateTime.UtcNow;
        await store.UpsertPermissionAsync(new(Provider, type, key.Attempt.ExternalIdentifier, allowed,
            allowed ? "Eligible" : "CredentialInactive", now.AddMinutes(30 - age), now.AddMinutes(-age),
            _pair.GymId, _pair.AgentId, key.Attempt.DeviceKey), Ct);

        Assert.Equal(expected, (await store.ReadAsync(_pair, key, Ct))?.Allowed);
        Assert.Empty(await store.CandidatesAsync(_pair, Ct));

        await store.UpsertPermissionAsync(new(Provider, type, key.Attempt.ExternalIdentifier, !allowed,
            allowed ? "CredentialInactive" : "Eligible", now.AddMinutes(20), now,
            _pair.GymId, _pair.AgentId, key.Attempt.DeviceKey), Ct);
        Assert.Equal(expected, (await Store().ReadAsync(_pair, key, Ct))?.Allowed);
    }

    [Fact]
    public async Task RestartResumesInterruptedBackgroundProofWithoutRestoringUnverifiedAccess()
    {
        var first = Store();
        var key = Key(Attempt());
        await RecordAsync(first, key, true);
        var candidate = Assert.Single(await first.CandidatesAsync(_pair, Ct));
        Assert.NotNull(await first.BeginAsync(_pair, key, candidate, Ct));

        var restarted = Store();
        Assert.Null(await restarted.ReadAsync(_pair, key, Ct));
        var recovered = Assert.Single(await restarted.CandidatesAsync(_pair, Ct));
        var retry = await restarted.BeginAsync(_pair, key, recovered, Ct);
        Assert.NotNull(retry);
        Assert.True(retry.PreviouslyUnresolved);
        Assert.True(await restarted.FinishAsync(retry, null, null, false, false, Ct, "proofUnavailable"));
        Assert.Null(await restarted.ReadAsync(_pair, key, Ct));

        retry = await restarted.BeginAsync(_pair, key, Assert.Single(await restarted.CandidatesAsync(_pair, Ct)), Ct);
        Assert.NotNull(retry);
        Assert.True(await restarted.FinishAsync(retry, new(false, "OfflineAuthorizationRevoked"),
            null, true, false, Ct, "denied"));
        Assert.Empty(await restarted.CandidatesAsync(_pair, Ct));
    }

    [Theory]
    [InlineData("{\"code\":\"GYM_MAINTENANCE\"}", "AgentAuthorizationBlocked", false)]
    [InlineData("{\"code\":\"PIN_DECISION_UNAVAILABLE\"}", "PinServiceUnavailable", false)]
    [InlineData("synthetic upstream outage", "Eligible", true)]
    public async Task Http503DistinguishesKnownBlocksFromTransport(string body, string reason, bool allowed)
    {
        var store = Store();
        var original = Attempt(AccessCredentialType.PinExternalId);
        await RecordAsync(store, Key(original), true);
        var attempt = original with { RequestId = Guid.NewGuid() };
        using var http = new HttpClient(new FixedResponseHandler(body));
        var session = Substitute.For<IAgentSessionService>();
        session.GetTokenAsync(_pair, Ct).Returns("test-session");
        var service = new AccessDecisionService(_credentials, new AvelriAccessApiClient(http), store,
            Options(), session, _limiter, store);
        var result = await service.DecideAsync(Provider, attempt, Ct);
        Assert.Equal(allowed, result.Allowed);
        Assert.Equal(reason, result.Reason);
    }

    [Fact]
    public void EmergencyCommandRejectsWindowsAdminWithoutManagerDelegation()
    {
        Assert.Throws<UnauthorizedAccessException>(() =>
            OfflineEmergencyCommand.RequireDelegatedActor("S-1-5-21-42-42-42-1001", false));
        Assert.Equal("S-1-5-21-42-42-42-1001",
            OfflineEmergencyCommand.RequireDelegatedActor("S-1-5-21-42-42-42-1001", true));
    }

    [Fact]
    public async Task ScopeChangeAndDeviceChangeDoNotReuseDecisions()
    {
        var store = Store();
        var key = Key(Attempt());
        await RecordAsync(store, key, true);
        var changedDevice = Key(key.Attempt with { DeviceKey = "synthetic-second-device" });
        Assert.Null(await store.ReadAsync(_pair, changedDevice, Ct));

        var rotated = _pair with { Secret = "synthetic-rotated" };
        var earlier = Assert.Single(await store.CandidatesAsync(_pair, Ct));
        var oldOperation = await store.BeginAsync(_pair, key, earlier, Ct);
        Assert.NotNull(oldOperation);
        Assert.Null(await store.ReadAsync(rotated, key, Ct));
        Assert.False(await store.FinishAsync(oldOperation, new(true, "Eligible"), null, true, false, Ct));
        Assert.Null(await Store().ReadAsync(rotated, key, Ct));
    }

    [Fact]
    public async Task RevalidationPartialResultsPreserveUnconfirmedDecisionDuringNewOutage()
    {
        var store = Store();
        var first = Attempt(reference: "synthetic-first");
        var second = Attempt(reference: "synthetic-second");
        var third = Attempt(reference: "synthetic-third");
        foreach (var item in new[] { first, second, third }) await RecordAsync(store, Key(item), true);
        _api.RevalidateOfflineAsync(_pair, "test-session", Arg.Is<IReadOnlyList<AuthorizationKey>>(x => x.Count == 3), Ct)
            .Returns(new AgentOfflineRevalidationResult[]
            {
                new(first.RequestId, "denied"),
                new(second.RequestId, "proofUnavailable")
            });
        var service = Service(store);
        await service.ObserveControlPlaneAsync(true, () => Task.FromResult(true), Ct);
        var expected = new[] { false, true, true };
        foreach (var (original, allowed) in new[] { first, second, third }.Zip(expected))
        {
            var offline = original with { RequestId = Guid.NewGuid() };
            Outage(offline);
            Assert.Equal(allowed, (await service.DecideAsync(Provider, offline, Ct)).Allowed);
        }
        Assert.Equal(2, (await Store().CandidatesAsync(_pair, Ct)).Count);
        Assert.Equal(3, await store.CountPendingEventsAsync(Ct));
    }

    [Fact]
    public async Task LatePositiveCannotUndoLiveDenialAndFreshDecisionCanReactivate()
    {
        var store = Store();
        var original = Attempt();
        await RecordAsync(store, Key(original), true);
        var revalidationStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueRevalidation = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _api.RevalidateOfflineAsync(_pair, "test-session", Arg.Any<IReadOnlyList<AuthorizationKey>>(), Ct)
            .Returns<Task<IReadOnlyList<AgentOfflineRevalidationResult>>>(async _ =>
            {
                revalidationStarted.SetResult();
                await continueRevalidation.Task.WaitAsync(TimeSpan.FromSeconds(10));
                return new[] { new AgentOfflineRevalidationResult(original.RequestId, "allowed") };
            });
        var service = Service(store);
        var inFlight = service.ObserveControlPlaneAsync(true, () => Task.FromResult(true), Ct);
        try
        {
            await revalidationStarted.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var denial = original with { RequestId = Guid.NewGuid() };
            SetResult(denial, false);
            Assert.False((await service.DecideAsync(Provider, denial, Ct)).Allowed);
        }
        finally
        {
            continueRevalidation.TrySetResult();
            await inFlight.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.False((await store.ReadAsync(_pair, Key(original), Ct))?.Allowed);
        var fresh = original with { RequestId = Guid.NewGuid() };
        SetResult(fresh, true);
        Assert.True((await service.DecideAsync(Provider, fresh, Ct)).Allowed);
    }

    [Fact]
    public async Task ReplayNeverDispatchesAndDispatchClaimSurvivesRestart()
    {
        var store = Store();
        var attempt = Attempt();
        SetResult(attempt, true);
        var service = Service(store);
        var first = await service.DecideAsync(Provider, attempt, Ct);
        Assert.True((await service.ApplyAsync(_adapter, attempt, first, Ct)).Allowed);

        var restarted = Service(Store());
        SetResult(attempt, true, fresh: false);
        var replay = await restarted.DecideAsync(Provider, attempt, Ct);
        Assert.False((await restarted.ApplyAsync(_adapter, attempt, replay, Ct)).Allowed);

        Outage(attempt);
        var offline = await restarted.DecideAsync(Provider, attempt, Ct);
        Assert.True(offline.Allowed);
        Assert.False((await restarted.ApplyAsync(_adapter, attempt, offline, Ct)).Allowed);
        await _adapter.Received(1).ApplyDecisionAsync(attempt, first, Ct);
        await _adapter.Received(1).ApplyDecisionAsync(Arg.Any<DeviceAccessAttempt>(), Arg.Any<AccessDeviceDecision>(), Ct);
    }

    [Fact]
    public async Task KnownScopeBlockSurvivesRestartAndDoesNotBecomeFallback()
    {
        var store = Store();
        var attempt = Attempt();
        await RecordAsync(store, Key(attempt), true);
        var denied = attempt with { RequestId = Guid.NewGuid() };
        _api.DecideAsync(_pair, "test-session", Provider, denied, Ct)
            .Returns(_ => Task.FromException<AgentAccessDecisionResult>(new AgentScopeBlockedException()));
        Assert.False((await Service(store).DecideAsync(Provider, denied, Ct)).Allowed);
        var unknown = attempt with { RequestId = Guid.NewGuid() };
        Outage(unknown);
        Assert.False((await Service(Store()).DecideAsync(Provider, unknown, Ct)).Allowed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RevalidationWriteFailureRetainsKnownRevocationThroughCleanupAndRestart(bool failRetention)
    {
        var store = Store();
        var revoked = Attempt(reference: "synthetic-revoked");
        var untouched = Attempt(reference: "synthetic-untouched");
        await RecordAsync(store, Key(revoked), true);
        await RecordAsync(store, Key(untouched), true);
        await SqlAsync("""
            CREATE TRIGGER fail_revocation BEFORE UPDATE OF Allowed ON OfflineAuthorizations
            WHEN OLD.Allowed = 1 AND NEW.Allowed = 0
            BEGIN SELECT RAISE(ABORT, 'synthetic-revocation-write-failure'); END;
            """);
        if (failRetention)
            await SqlAsync("""
                CREATE TRIGGER fail_retention BEFORE UPDATE OF PendingBackground ON OfflineAuthorizations
                WHEN OLD.PendingBackground = 1 AND NEW.PendingBackground = 2
                BEGIN SELECT RAISE(ABORT, 'synthetic-retention-write-failure'); END;
                """);

        _api.RevalidateOfflineAsync(_pair, "test-session", Arg.Any<IReadOnlyList<AuthorizationKey>>(), Ct)
            .Returns(new AgentOfflineRevalidationResult[] { new(revoked.RequestId, "denied") });
        var service = Service(store);
        await service.ObserveControlPlaneAsync(true, () => Task.FromResult(true), Ct);

        // The batch cleanup and following transport fallbacks can write successfully.
        var offline = revoked with { RequestId = Guid.NewGuid() };
        var otherOffline = untouched with { RequestId = Guid.NewGuid() };
        Outage(offline);
        Outage(otherOffline);
        Assert.False((await service.DecideAsync(Provider, offline, Ct)).Allowed);
        Assert.True((await service.DecideAsync(Provider, otherOffline, Ct)).Allowed);

        await SqlAsync("DROP TRIGGER fail_revocation; DROP TRIGGER IF EXISTS fail_retention;");
        var restarted = Service(Store());
        Assert.False((await restarted.DecideAsync(Provider, offline, Ct)).Allowed);
        Assert.True((await restarted.DecideAsync(Provider, otherOffline, Ct)).Allowed);

        var replay = revoked with { RequestId = Guid.NewGuid() };
        SetResult(replay, true, fresh: false);
        Assert.False((await restarted.DecideAsync(Provider, replay, Ct)).Allowed);
        Assert.False((await restarted.DecideAsync(Provider, offline, Ct)).Allowed);

        var fresh = revoked with { RequestId = Guid.NewGuid() };
        SetResult(fresh, true);
        Assert.True((await restarted.DecideAsync(Provider, fresh, Ct)).Allowed);
        Assert.True((await restarted.DecideAsync(Provider, offline, Ct)).Allowed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ScopeBlockWriteFailureRetainsWholeScopeUntilFreshConfirmation(bool fromRevalidation)
    {
        var store = Store();
        var attempt = Attempt();
        await RecordAsync(store, Key(attempt), true);
        await SqlAsync("""
            CREATE TRIGGER fail_global_block BEFORE UPDATE OF Blocked ON OfflineAuthorizationState
            WHEN NEW.Blocked = 1
            BEGIN SELECT RAISE(ABORT, 'synthetic-global-write-failure'); END;
            """);
        if (fromRevalidation)
            _api.RevalidateOfflineAsync(_pair, "test-session", Arg.Any<IReadOnlyList<AuthorizationKey>>(), Ct)
                .Returns(_ => Task.FromException<IReadOnlyList<AgentOfflineRevalidationResult>>(
                    new AgentScopeBlockedException()));

        var service = Service(store);
        await Assert.ThrowsAsync<SqliteException>(() =>
            service.ObserveControlPlaneAsync(true, () => Task.FromResult(fromRevalidation), Ct));
        var offline = attempt with { RequestId = Guid.NewGuid() };
        Outage(offline);
        Assert.False((await service.DecideAsync(Provider, offline, Ct)).Allowed);

        await SqlAsync("DROP TRIGGER fail_global_block;");
        _api.RevalidateOfflineAsync(_pair, "test-session", Arg.Any<IReadOnlyList<AuthorizationKey>>(), Ct)
            .Returns(_ => Task.FromException<IReadOnlyList<AgentOfflineRevalidationResult>>(
                new HttpRequestException("Synthetic transport outage")));
        var restarted = Service(Store());
        Assert.False((await restarted.DecideAsync(Provider, offline, Ct)).Allowed);
        await restarted.ObserveControlPlaneAsync(true, () => Task.FromResult(true), Ct);
        Assert.True((await restarted.DecideAsync(Provider, offline, Ct)).Allowed);
    }

    [Fact]
    public async Task RevalidationTransportFailurePreservesLastDecisionsBeforeAndAfterRestart()
    {
        var store = Store();
        var positive = Attempt(reference: "synthetic-positive");
        var negative = Attempt(reference: "synthetic-negative");
        await RecordAsync(store, Key(positive), true);
        await RecordAsync(store, Key(negative), false);
        _api.RevalidateOfflineAsync(_pair, "test-session", Arg.Any<IReadOnlyList<AuthorizationKey>>(), Ct)
            .Returns(_ => Task.FromException<IReadOnlyList<AgentOfflineRevalidationResult>>(
                new HttpRequestException("Synthetic transport outage")));

        var service = Service(store);
        await service.ObserveControlPlaneAsync(true, () => Task.FromResult(true), Ct);
        var offlinePositive = positive with { RequestId = Guid.NewGuid() };
        var offlineNegative = negative with { RequestId = Guid.NewGuid() };
        Outage(offlinePositive);
        Outage(offlineNegative);
        var restarted = Service(Store());
        foreach (var current in new[] { service, restarted })
        {
            Assert.True((await current.DecideAsync(Provider, offlinePositive, Ct)).Allowed);
            Assert.False((await current.DecideAsync(Provider, offlineNegative, Ct)).Allowed);
        }
    }

    [Fact]
    public async Task FailedPersistenceKeepsUnresolvedDecisionAfterRestart()
    {
        var store = Store();
        var attempt = Attempt();
        await RecordAsync(store, Key(attempt), true);
        await SqlAsync("""
            CREATE TRIGGER fail_authorization BEFORE UPDATE OF Allowed ON OfflineAuthorizations
            WHEN NEW.Allowed = 0 BEGIN SELECT RAISE(ABORT, 'synthetic-write-failure'); END;
            """);
        var denied = attempt with { RequestId = Guid.NewGuid() };
        SetResult(denied, false);
        Assert.False((await Service(store).DecideAsync(Provider, denied, Ct)).Allowed);
        var offline = attempt with { RequestId = Guid.NewGuid() };
        Outage(offline);
        Assert.False((await Service(Store()).DecideAsync(Provider, offline, Ct)).Allowed);
        await SqlAsync("DROP TRIGGER fail_authorization;");
        var restored = attempt with { RequestId = Guid.NewGuid() };
        SetResult(restored, true);
        Assert.True((await Service(Store()).DecideAsync(Provider, restored, Ct)).Allowed);
    }

    [Fact]
    public async Task LocalSuspensionPreventsDispatchAcrossRestartAndHeartbeatUntilExplicitResume()
    {
        var store = Store();
        var attempt = Attempt();
        var latest = await RecordAsync(store, Key(attempt), true);
        await OfflineEmergencyCommand.SetAsync(_path, true, "S-1-5-21-42-42-42-1001", "security-incident", Ct);
        var restarted = Store();
        Assert.Null(await restarted.ReadAsync(_pair, Key(attempt), Ct));
        await Service(restarted).ObserveControlPlaneAsync(true, () => Task.FromResult(true), Ct);
        Assert.Null(await restarted.ReadAsync(_pair, Key(attempt), Ct));
        Assert.False((await Service(restarted).ApplyAsync(_adapter, attempt, latest, Ct)).Allowed);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            OfflineEmergencyCommand.SetAsync(_path, false, "S-1-5-21-42-42-42-1002", "invalid", Ct));
        await OfflineEmergencyCommand.SetAsync(_path, false, "S-1-5-21-42-42-42-1002", "incident-resolved", Ct);
        Assert.True((await Service(Store()).ApplyAsync(_adapter, attempt, latest, Ct)).Allowed);
        await using var connection = new SqliteConnection($"Data Source={_path};Pooling=False");
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT ActorSid, Reason FROM LocalReleaseSuspensionAudit ORDER BY Id;";
        await using var reader = await command.ExecuteReaderAsync(Ct);
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal(("S-1-5-21-42-42-42-1001", "security-incident"), (reader.GetString(0), reader.GetString(1)));
        Assert.True(await reader.ReadAsync(Ct));
        Assert.Equal(("S-1-5-21-42-42-42-1002", "incident-resolved"), (reader.GetString(0), reader.GetString(1)));
        Assert.False(await reader.ReadAsync(Ct));
    }

    [Fact]
    public async Task PinLimiterStillDeniesBeforeNetworkAndCountsUnknownOfflinePin()
    {
        var store = Store();
        var attempt = Attempt(AccessCredentialType.PinExternalId);
        _limiter.IsLockedAsync(_pair.GymId, Ct).Returns(true, false);
        var service = Service(store);
        Assert.Equal("PinRateLimited", (await service.DecideAsync(Provider, attempt, Ct)).Reason);
        await _api.DidNotReceive().LoginAsync(Arg.Any<AgentCredentials>(), Ct);
        _limiter.TryConsumeAsync(_pair.GymId, Ct).Returns(false);
        Outage(attempt);
        Assert.Equal("PinRateLimited", (await service.DecideAsync(Provider, attempt, Ct)).Reason);
        await _limiter.Received(1).TryConsumeAsync(_pair.GymId, Ct);
        Assert.Equal(0, await store.CountPendingEventsAsync(Ct));
    }

    [Fact]
    public async Task AgentAuthenticationRetriesOnceAndDoesNotReuseTokenAfterPairingChange()
    {
        var store = Store();
        var attempt = Attempt();
        var rejected = Task.FromException<AgentAccessDecisionResult>(
            new HttpRequestException("Synthetic rejection", null, HttpStatusCode.Unauthorized));
        var allowed = Task.FromResult(new AgentAccessDecisionResult(attempt.RequestId, true, "Eligible", DateTime.UtcNow, true));
        _api.DecideAsync(_pair, "test-session", Provider, attempt, Ct).Returns(rejected, allowed);
        var session = new AgentSessionService(_api);
        var service = new AccessDecisionService(_credentials, _api, store, Options(), session, _limiter, store);
        Assert.True((await service.DecideAsync(Provider, attempt, Ct)).Allowed);
        await _api.Received(2).LoginAsync(_pair, Ct);
        Assert.Equal("test-session", await session.GetTokenAsync(_pair, Ct));
        await _api.Received(2).LoginAsync(_pair, Ct);

        var changed = _pair with { AgentId = Guid.NewGuid() };
        _api.LoginAsync(changed, Ct).Returns(new AgentLoginResult(_pair.AgentId, _pair.GymId, "Synthetic", "old-session"));
        Assert.Null(await session.GetTokenAsync(changed, Ct));
    }

    [Fact]
    public async Task UnpairedAgentIsDeniedBeforeNetwork()
    {
        _credentials.LoadAsync(Ct).Returns((AgentCredentials?)null);
        Assert.Equal("AgentNotPaired", (await Service(Store()).DecideAsync(Provider, Attempt(), Ct)).Reason);
        await _api.DidNotReceive().LoginAsync(Arg.Any<AgentCredentials>(), Ct);
    }

    private sealed class FixedResponseHandler(string response) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent(response) });
    }

    private IOptions<AccessOfflineStoreOptions> Options() =>
        Microsoft.Extensions.Options.Options.Create(new AccessOfflineStoreOptions { DatabasePath = _path });

    private SqliteAccessOfflineStore Store() => new(Options(), _protector);

    private AccessDecisionService Service(SqliteAccessOfflineStore store) =>
        new(_credentials, _api, store, Options(), new AgentSessionService(_api), _limiter, store);

    private static DeviceAccessAttempt Attempt(AccessCredentialType type = AccessCredentialType.BiometricExternalId,
        string? reference = null) => new(Guid.NewGuid(),
            reference ?? (type == AccessCredentialType.PinExternalId ? "0007" : "synthetic-reference"),
            type, DateTime.UtcNow, "synthetic-device");

    private static AuthorizationKey Key(DeviceAccessAttempt attempt) => new(Provider, attempt);

    private async Task<AccessDeviceDecision> RecordAsync(SqliteAccessOfflineStore store, AuthorizationKey key, bool allowed)
    {
        var operation = await store.BeginAsync(_pair, key, null, Ct);
        Assert.NotNull(operation);
        Assert.True(await store.FinishAsync(operation, new(allowed, allowed ? "Eligible" : "CredentialInactive"),
            allowed ? key.Attempt : null, true, false, Ct));
        return (await store.ReadAsync(_pair, key, Ct))!;
    }

    private void SetResult(DeviceAccessAttempt attempt, bool allowed, bool fresh = true) =>
        _api.DecideAsync(_pair, "test-session", Provider, attempt, Ct).Returns(
            new AgentAccessDecisionResult(attempt.RequestId, allowed, allowed ? "Eligible" : "CredentialInactive",
                DateTime.UtcNow, fresh));

    private void Outage(DeviceAccessAttempt attempt) =>
        _api.DecideAsync(_pair, "test-session", Provider, attempt, Ct)
            .Returns(_ => Task.FromException<AgentAccessDecisionResult>(new HttpRequestException("Synthetic outage")));

    private async Task SqlAsync(string sql)
    {
        await using var connection = new SqliteConnection($"Data Source={_path};Pooling=False");
        await connection.OpenAsync(Ct);
        await using var command = connection.CreateCommand();
        command.CommandText = sql;
        await command.ExecuteNonQueryAsync(Ct);
    }

    public void Dispose()
    {
        SqliteConnection.ClearPool(new SqliteConnection($"Data Source={_path};Mode=ReadWriteCreate;Cache=Shared"));
        foreach (var suffix in new[] { "", "-wal", "-shm" })
            if (File.Exists(_path + suffix)) File.Delete(_path + suffix);
    }
}
