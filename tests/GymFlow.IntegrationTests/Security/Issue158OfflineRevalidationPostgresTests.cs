using System.Net;
using System.Net.Http.Json;
using GymFlow.Application.DTOs.PhysicalAccess;
using GymFlow.Application.Interfaces.Security;
using GymFlow.Domain.Entities;
using GymFlow.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Text.Json;

namespace GymFlow.IntegrationTests.Security;

public partial class TenantEnrollmentAccessTests
{
    private const string A463Provider = "synthetic-provider";
    private const string A463Device = "synthetic-reader";
    private const string A463Decisions = "/api/access-agent/physical-access/decisions";
    private const string A463Revalidation = "/api/access-agent/physical-access/offline-revalidation";

    [Fact]
    public async Task A463PostgresRevalidatesReplacedPinAndRetiredBiometricsWithoutWritingAccessHistory()
    {
        await using var factory = NewIssue158Fixture();
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var student = AddIssue158Student(factory, admin.GymId);
        var pinId = Guid.NewGuid();
        var biometric = SeedBiometric(factory, admin.GymId, student, "synthetic-biometric");
        var other = SeedBiometric(factory, admin.GymId, student, "synthetic-other");
        const string originalPin = "0007";
        const string updatedPin = "0008";
        using var scope = factory.Services.CreateScope();
        var protector = scope.ServiceProvider.GetRequiredService<IPhysicalAccessPinProtector>();
        factory.WithDb(db => db.PhysicalAccessCredentials.Add(new PhysicalAccessCredential
        {
            Id = pinId, GymId = admin.GymId, StudentId = student, IsActive = true, ProviderKey = A463Provider,
            Type = PhysicalAccessCredentialType.PinExternalId,
            ExternalIdentifier = protector.ComputeLookupHash(admin.GymId, originalPin)
        }));
        using var agent = CreateA463Agent(factory, admin.GymId);
        using var administrator = Issue158AdminClient(factory, admin);
        var pin = A463Attempt(originalPin, PhysicalAccessCredentialType.PinExternalId);
        var bio = A463Attempt("synthetic-biometric");
        var unaffected = A463Attempt("synthetic-other");
        foreach (var attempt in new[] { pin, bio, unaffected })
        {
            var decision = await A463DecideAsync(agent, attempt);
            Assert.True(decision.IsFresh);
            Assert.Equal(PhysicalAccessDecision.Allowed, decision.Decision);
        }
        Assert.All(await A463RevalidateAsync(agent, pin, bio, unaffected), item => Assert.Equal("allowed", item.Outcome));

        factory.WithDb(db =>
            db.PhysicalAccessCredentials.Single(row => row.Id == pinId).ExternalIdentifier =
                protector.ComputeLookupHash(admin.GymId, updatedPin));
        using var replacement = await ReplaceBiometricAsync(administrator, student, biometric,
            "synthetic-successor", Guid.NewGuid());
        Assert.Equal(HttpStatusCode.Created, replacement.StatusCode);

        var results = await A463RevalidateAsync(agent, pin, bio, unaffected);
        Assert.Equal(new[] { "denied", "denied", "allowed" }, results.Select(result => result.Outcome));
        Assert.Equal(new[] { pin.RequestId, bio.RequestId, unaffected.RequestId }, results.Select(result => result.RequestId));

        factory.WithDb(db => db.Students.Single(row => row.Id == student).ArchivedAt = DateTime.UtcNow);
        Assert.Equal("denied", Assert.Single(await A463RevalidateAsync(agent, unaffected)).Outcome);
        factory.WithDb(db =>
        {
            Assert.Equal(3, db.PhysicalAccessEvents.Count());
            Assert.Empty(db.CheckIns);
            Assert.Equal(pinId, db.PhysicalAccessCredentials.Single(row =>
                row.Type == PhysicalAccessCredentialType.PinExternalId).Id);
            Assert.True(db.PhysicalAccessCredentials.Single(row => row.Id == other).IsActive);
        });
    }

    [Fact]
    public async Task A463PostgresRequiresMatchingTenantAgentDeviceAndProofWithoutAnOracle()
    {
        await using var factory = NewIssue158Fixture();
        var student = AddIssue158Student(factory, factory.EnabledGym);
        SeedBiometric(factory, factory.EnabledGym, student, "synthetic-proof-origin");
        using var origin = CreateA463Agent(factory, factory.EnabledGym);
        using var differentAgent = CreateA463Agent(factory, factory.EnabledGym);
        using var differentTenant = CreateA463Agent(factory, factory.OtherEnabledGym);
        var proof = A463Attempt("synthetic-proof-origin");
        Assert.True((await A463DecideAsync(origin, proof)).IsFresh);

        var wrongDevice = proof with { DeviceKey = "synthetic-second-reader" };
        var wrongTime = proof with { RequestId = Guid.NewGuid(), OccurredAt = proof.OccurredAt.AddTicks(1) };
        var corruptedReference = proof with { ExternalIdentifier = "synthetic-unproven-value" };
        var changedTime = proof with { OccurredAt = proof.OccurredAt.AddTicks(1) };
        foreach (var invalid in new[] { wrongDevice, wrongTime, corruptedReference, changedTime })
            Assert.Equal("proofUnavailable", Assert.Single(await A463RevalidateAsync(origin, invalid)).Outcome);
        using var limited = await origin.PostAsJsonAsync(A463Revalidation, new[] { proof });
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
        foreach (var client in new[] { differentAgent, differentTenant })
            Assert.Equal("proofUnavailable", Assert.Single(await A463RevalidateAsync(client, proof)).Outcome);

        using var admin = Issue158AdminClient(factory, factory.AddUser(factory.EnabledGym, UserRole.Admin));
        using var forbidden = await admin.PostAsJsonAsync(A463Revalidation, new[] { proof });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        factory.WithDb(db => Assert.Equal(proof.RequestId, db.PhysicalAccessEvents.Single().RequestId));
    }

    [Fact]
    public async Task A463PostgresIdempotentInsertRaceReturnsExactlyOneFreshDecision()
    {
        await using var factory = NewIssue158Fixture();
        var student = AddIssue158Student(factory, factory.EnabledGym);
        SeedBiometric(factory, factory.EnabledGym, student, "synthetic-race");
        using var agent = CreateA463Agent(factory, factory.EnabledGym);
        var attempt = A463Attempt("synthetic-race");
        var arrived = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueWrites = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contexts = new System.Collections.Concurrent.ConcurrentBag<Guid>();
        var timeout = TimeSpan.FromSeconds(15);
        factory.BeforeEveryAsyncSave = async db =>
        {
            if (!db.ChangeTracker.Entries<PhysicalAccessEvent>().Any(entry => entry.State == EntityState.Added))
                return;
            contexts.Add(db.ContextId.InstanceId);
            if (contexts.Count == 2) arrived.TrySetResult();
            await continueWrites.Task.WaitAsync(timeout);
        };

        var first = A463DecideAsync(agent, attempt);
        var second = A463DecideAsync(agent, attempt);
        try
        {
            await arrived.Task.WaitAsync(timeout);
            Assert.Equal(2, contexts.Distinct().Count());
        }
        finally
        {
            continueWrites.TrySetResult();
            await Task.WhenAll(first, second).WaitAsync(timeout);
        }

        Assert.Single(new[] { await first, await second }, response => response.IsFresh);
        var replay = await A463DecideAsync(agent, attempt);
        Assert.Equal(PhysicalAccessDecision.Allowed, replay.Decision);
        Assert.False(replay.IsFresh);
        factory.WithDb(db => Assert.Equal(attempt.RequestId, db.PhysicalAccessEvents.Single().RequestId));
    }

    private static HttpClient CreateA463Agent(TestApi factory, Guid tenant)
    {
        var agentId = Guid.NewGuid();
        var agent = new AccessAgent
        {
            Id = agentId, GymId = tenant, IsActive = true, Name = "Synthetic agent",
            MachineName = $"synthetic-{agentId:N}", SecretHash = "synthetic-test",
            DeviceConfigurationJson = JsonSerializer.Serialize(new[]
            {
                new { DeviceKey = A463Device, ProviderKey = A463Provider, Enabled = true }
            })
        };
        factory.WithDb(db => db.AccessAgents.Add(agent));
        using var scope = factory.Services.CreateScope();
        var token = scope.ServiceProvider.GetRequiredService<IAccessAgentTokenService>().GenerateToken(agent);
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

    private static A463Request A463Attempt(string reference,
        PhysicalAccessCredentialType type = PhysicalAccessCredentialType.BiometricExternalId) => new()
    {
        RequestId = Guid.NewGuid(), ProviderKey = A463Provider, DeviceKey = A463Device,
        CredentialType = type, ExternalIdentifier = reference, OccurredAt = DateTime.UtcNow
    };

    private static async Task<PhysicalAccessDecisionResponse> A463DecideAsync(HttpClient agent,
        A463Request attempt)
    {
        using var response = await agent.PostAsJsonAsync(A463Decisions, attempt);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<PhysicalAccessDecisionResponse>())!;
    }

    private static async Task<OfflineRevalidationResult[]> A463RevalidateAsync(HttpClient agent,
        params A463Request[] attempts)
    {
        using var response = await agent.PostAsJsonAsync(A463Revalidation, attempts);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<OfflineRevalidationResult[]>())!;
    }
    private sealed record A463Request
    {
        public Guid RequestId { get; init; }
        public string ProviderKey { get; init; } = string.Empty;
        public string DeviceKey { get; init; } = string.Empty;
        public PhysicalAccessCredentialType CredentialType { get; init; }
        public string ExternalIdentifier { get; init; } = string.Empty;
        public DateTime OccurredAt { get; init; }
    }
}
