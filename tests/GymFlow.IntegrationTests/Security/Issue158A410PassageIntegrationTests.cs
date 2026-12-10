extern alias A410Agent;

using System.Net;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text;
using A410Agent::GymFlow.AccessAgent.Abstractions;
using A410Agent::GymFlow.AccessAgent.Api;
using A410Agent::GymFlow.AccessAgent.Offline;
using A410Agent::GymFlow.AccessAgent.Security;
using A410Agent::GymFlow.AccessAgent.Services;
using GymFlow.Domain.Enums;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Options;

namespace GymFlow.IntegrationTests.Security;

public partial class TenantEnrollmentAccessTests
{
    [Fact]
    public async Task A410OfflinePassageRejectionDoesNotStarveLaterOnlineConfirmation()
    {
        await using var factory = NewIssue158Fixture();
        var gym = factory.EnabledGym;
        var student = AddIssue158Student(factory, gym);
        const string reference = "synthetic-a410-reader-reference";
        SeedBiometric(factory, gym, student, reference);
        using var http = CreateA463Agent(factory, gym);
        var token = http.DefaultRequestHeaders.Authorization!.Parameter!;
        Guid agentId = Guid.Empty;
        factory.WithDb(db => agentId = db.AccessAgents.Single().Id);
        var credentials = new AgentCredentials(agentId, gym, "synthetic-a410", http.BaseAddress!.AbsoluteUri);
        var pairing = new A410Pairing(credentials);
        var session = new A410Session(token);
        var api = new AvelriAccessApiClient(http);
        var ct = CancellationToken.None;
        var path = Path.Combine(Path.GetTempPath(), $"avelri-a410-{Guid.NewGuid():N}.db");
        var options = Options.Create(new AccessOfflineStoreOptions { DatabasePath = path });
        try
        {
            var events = new SqliteAccessOfflineStore(options, new A410SyntheticProtector());
            var passages = new SqlitePhysicalPassageOfflineStore(options);
            var health = new InMemoryAccessOperationalHealthStore();
            var eventSync = new OfflineEventSyncService(pairing, api, session, events, health, options);
            var passageSync = new PhysicalPassageSyncService(pairing, api, session, passages, health, options);
            var offlineId = Guid.NewGuid();
            var online = await A463DecideAsync(http, A463Attempt(reference));
            Assert.True(online.IsFresh);
            Assert.Equal(PhysicalAccessDecision.Allowed, online.Decision);
            var offlineAt = DateTime.UtcNow.AddSeconds(-20);
            var onlineAt = DateTime.UtcNow;
            await events.EnqueueEventAsync(new(offlineId, A463Provider, AccessCredentialType.BiometricExternalId,
                reference, offlineAt, true, "Eligible", AccessDecisionSource.OfflineCache, offlineAt, null,
                A463Device, agentId), ct);
            // The two rows simulate confirmed passages delivered by the adapter during an outage and after reconnect.
            await passages.EnqueueAsync(new(offlineId, offlineAt, offlineAt, null, A463Device), ct);
            await passages.EnqueueAsync(new(online.RequestId, onlineAt, onlineAt, null, A463Device), ct);

            Assert.Equal(1, await eventSync.SyncPendingAsync(ct));
            factory.WithDb(db =>
            {
                Assert.Empty(db.CheckIns);
                Assert.Equal(PhysicalAccessDecisionSource.OfflineCache,
                    db.PhysicalAccessEvents.Single(e => e.RequestId == offlineId).Source);
            });
            using var otherAgent = CreateA463Agent(factory, gym);
            using var otherGym = CreateA463Agent(factory, factory.OtherEnabledGym);
            const string endpoint = "/api/access-agent/check-ins/physical-passage";
            var request = new { requestId = offlineId, occurredAt = offlineAt, deviceKey = A463Device };
            using var rejected = await http.PostAsJsonAsync(endpoint, request, ct);
            Assert.Equal(HttpStatusCode.Conflict, rejected.StatusCode);
            var body = await rejected.Content.ReadFromJsonAsync<JsonElement>(ct);
            Assert.Equal("OFFLINE_PASSAGE_NOT_ELIGIBLE", body.GetProperty("code").GetString());

            using var wrongDevice = await http.PostAsJsonAsync(endpoint,
                new { requestId = offlineId, occurredAt = offlineAt, deviceKey = "other-reader" }, ct);
            using var wrongAgent = await otherAgent.PostAsJsonAsync(endpoint, request, ct);
            foreach (var conflict in new[] { wrongDevice, wrongAgent })
            {
                Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
                Assert.False((await conflict.Content.ReadFromJsonAsync<JsonElement>(ct)).TryGetProperty("code", out _));
            }
            using var wrongGym = await otherGym.PostAsJsonAsync(endpoint, request, ct);
            Assert.Equal(HttpStatusCode.NotFound, wrongGym.StatusCode);
            Assert.False((await wrongGym.Content.ReadFromJsonAsync<JsonElement>(ct)).TryGetProperty("code", out _));

            Assert.Equal(1, await passageSync.SyncPendingAsync(ct));
            var restarted = new SqlitePhysicalPassageOfflineStore(options);
            var restartedSync = new PhysicalPassageSyncService(pairing, api, session, restarted, health, options);
            await restarted.EnqueueAsync(new(offlineId, offlineAt, offlineAt, null, A463Device), ct);
            Assert.Equal(0, await restartedSync.SyncPendingAsync(ct));
            Assert.Equal(0, await restarted.CountPendingAsync(ct));
            Assert.Empty(await restarted.GetPendingAsync(10, ct));
            await api.ConfirmPhysicalPassageAsync(credentials, token, online.RequestId, A463Device, onlineAt, ct);
            factory.WithDb(db =>
            {
                Assert.Equal(online.RequestId, Assert.Single(db.CheckIns).RequestId);
                Assert.Equal(PhysicalAccessDecisionSource.OfflineCache,
                    db.PhysicalAccessEvents.Single(e => e.RequestId == offlineId).Source);
            });
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            foreach (var p in new[] { path, path + "-wal", path + "-shm" })
                if (File.Exists(p)) File.Delete(p);
        }
    }

    private sealed class A410Pairing(AgentCredentials credentials) : IAgentCredentialStore
    {
        public Task<AgentCredentials?> LoadAsync(CancellationToken token) => Task.FromResult<AgentCredentials?>(credentials);
        public Task SaveAsync(AgentCredentials value, CancellationToken token) => throw new NotSupportedException();
    }

    private sealed class A410Session(string token) : IAgentSessionService
    {
        public Task<string?> GetTokenAsync(AgentCredentials credentials, CancellationToken ct) => Task.FromResult<string?>(token);
        public void InvalidateToken() => throw new InvalidOperationException("Unexpected authentication retry in A410.");
    }

    // Synthetic storage codec for the fixture. Production DPAPI is outside this test.
    private sealed class A410SyntheticProtector : ILocalSensitiveDataProtector
    {
        public string Protect(string value) => Convert.ToBase64String(Encoding.UTF8.GetBytes(value));
        public string Unprotect(string value) => Encoding.UTF8.GetString(Convert.FromBase64String(value));
        public string ComputeLookupHash(string provider, int type, string reference) =>
            Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes($"{provider}:{type}:{reference}")));
    }
}

