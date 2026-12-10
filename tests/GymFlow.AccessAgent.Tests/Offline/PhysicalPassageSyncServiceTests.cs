using System.Net;
using GymFlow.AccessAgent.Api;
using GymFlow.AccessAgent.Offline;
using GymFlow.AccessAgent.Security;
using GymFlow.AccessAgent.Services;
using Microsoft.Extensions.Options;
using NSubstitute;

namespace GymFlow.AccessAgent.Tests.Offline;

public class PhysicalPassageSyncServiceTests
{
    [Fact]
    public async Task SyncPendingAsync_WhenPassageSucceeds_ShouldMarkSynced()
    {
        var dependencies =
            CreateDependencies();

        var passage =
            CreatePassage();

        dependencies.PassageStore
            .GetPendingAsync(
                100,
                Arg.Any<CancellationToken>())
            .Returns([passage]);

        dependencies.SessionService
            .GetTokenAsync(
                dependencies.Credentials,
                Arg.Any<CancellationToken>())
            .Returns("agent-token");

        var result =
            await dependencies.Service
                .SyncPendingAsync(
                    CancellationToken.None);

        Assert.Equal(
            1,
            result);

        await dependencies.ApiClient
            .Received(1)
            .ConfirmPhysicalPassageAsync(
                dependencies.Credentials,
                "agent-token",
                passage.RequestId,
                passage.DeviceKey,
                passage.OccurredAt,
                Arg.Any<CancellationToken>());

        await dependencies.PassageStore
            .Received(1)
            .MarkSyncedAsync(
                passage.RequestId,
                Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SyncPendingAsync_WhenAccessEventIsNotAvailable_ShouldKeepPending()
    {
        var dependencies =
            CreateDependencies();

        var passage =
            CreatePassage();

        dependencies.PassageStore
            .GetPendingAsync(
                100,
                Arg.Any<CancellationToken>())
            .Returns([passage]);

        dependencies.SessionService
            .GetTokenAsync(
                dependencies.Credentials,
                Arg.Any<CancellationToken>())
            .Returns("agent-token");

        dependencies.ApiClient
            .ConfirmPhysicalPassageAsync(
                dependencies.Credentials,
                "agent-token",
                passage.RequestId,
                passage.DeviceKey,
                passage.OccurredAt,
                Arg.Any<CancellationToken>())
            .Returns<Task>(
                _ => throw new HttpRequestException(
                    "Not found",
                    null,
                    HttpStatusCode.NotFound));

        var result =
            await dependencies.Service
                .SyncPendingAsync(
                    CancellationToken.None);

        Assert.Equal(
            0,
            result);

        await dependencies.PassageStore
            .DidNotReceive()
            .MarkSyncedAsync(
                Arg.Any<Guid>(),
                Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>());

        dependencies.OperationalHealthStore
            .Received(1)
            .RecordFailure(
                "PhysicalPassageSync.AccessEventNotAvailable",
                Arg.Any<DateTime>());
    }

    [Fact]
    public async Task SyncPendingAsync_WhenFirstTokenIsUnauthorized_ShouldRefreshAndRetry()
    {
        var dependencies =
            CreateDependencies();

        var passage =
            CreatePassage();

        dependencies.PassageStore
            .GetPendingAsync(
                100,
                Arg.Any<CancellationToken>())
            .Returns([passage]);

        dependencies.SessionService
            .GetTokenAsync(
                dependencies.Credentials,
                Arg.Any<CancellationToken>())
            .Returns(
                "expired-token",
                "new-token");

        dependencies.ApiClient
            .ConfirmPhysicalPassageAsync(
                dependencies.Credentials,
                "expired-token",
                passage.RequestId,
                passage.DeviceKey,
                passage.OccurredAt,
                Arg.Any<CancellationToken>())
            .Returns<Task>(
                _ => throw new HttpRequestException(
                    "Unauthorized",
                    null,
                    HttpStatusCode.Unauthorized));

        var result =
            await dependencies.Service
                .SyncPendingAsync(
                    CancellationToken.None);

        Assert.Equal(
            1,
            result);

        dependencies.SessionService
            .Received(1)
            .InvalidateToken();

        await dependencies.ApiClient
            .Received(1)
            .ConfirmPhysicalPassageAsync(
                dependencies.Credentials,
                "new-token",
                passage.RequestId,
                passage.DeviceKey,
                passage.OccurredAt,
                Arg.Any<CancellationToken>());

        await dependencies.PassageStore
            .Received(1)
            .MarkSyncedAsync(
                passage.RequestId,
                Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task SyncPendingAsync_WhenApiIsUnavailable_ShouldKeepPending()
    {
        var dependencies =
            CreateDependencies();

        var passage =
            CreatePassage();

        dependencies.PassageStore
            .GetPendingAsync(
                100,
                Arg.Any<CancellationToken>())
            .Returns([passage]);

        dependencies.SessionService
            .GetTokenAsync(
                dependencies.Credentials,
                Arg.Any<CancellationToken>())
            .Returns("agent-token");

        dependencies.ApiClient
            .ConfirmPhysicalPassageAsync(
                dependencies.Credentials,
                "agent-token",
                passage.RequestId,
                passage.DeviceKey,
                passage.OccurredAt,
                Arg.Any<CancellationToken>())
            .Returns<Task>(
                _ => throw new HttpRequestException(
                    "API indisponível"));

        var result =
            await dependencies.Service
                .SyncPendingAsync(
                    CancellationToken.None);

        Assert.Equal(
            0,
            result);

        await dependencies.PassageStore
            .DidNotReceive()
            .MarkSyncedAsync(
                Arg.Any<Guid>(),
                Arg.Any<DateTime>(),
                Arg.Any<CancellationToken>());

        dependencies.OperationalHealthStore
            .Received(1)
            .RecordFailure(
                "PhysicalPassageSync.ApiUnavailable",
                Arg.Any<DateTime>());
    }

    [Fact]
    public async Task TerminalRejectionAfterTokenRefreshIsPersistedBeforeNextPassage()
    {
        var terminal = CreatePassage();
        var next = CreatePassage();
        var ct = CancellationToken.None;
        var tokens = new List<string?>();
        var responseCount = 0;
        using var http = new HttpClient(new PassageHttpHandler(request =>
        {
            tokens.Add(request.Headers.Authorization?.Parameter);
            responseCount++;
            return responseCount switch
            {
                1 => Task.FromResult(PassageResponse(HttpStatusCode.Unauthorized)),
                2 => Task.FromResult(PassageResponse(HttpStatusCode.Conflict, TerminalBody)),
                3 => Task.FromResult(PassageResponse(HttpStatusCode.OK)),
                _ => throw new InvalidOperationException("Unexpected request")
            };
        }));
        var dependencies = CreateDependencies(new AvelriAccessApiClient(http));
        dependencies.PassageStore.GetPendingAsync(100, ct).Returns([terminal, next]);
        dependencies.SessionService.GetTokenAsync(dependencies.Credentials, ct).Returns("synthetic-old", "synthetic-new");
        dependencies.PassageStore.MarkOfflineRejectedAsync(terminal.RequestId, Arg.Any<DateTime>(), ct)
            .Returns(_ =>
            {
                Assert.Equal(2, responseCount);
                return Task.CompletedTask;
            });

        Assert.Equal(1, await dependencies.Service.SyncPendingAsync(ct));
        Assert.Equal(new[] { "synthetic-old", "synthetic-new", "synthetic-new" }, tokens);
        dependencies.SessionService.Received(1).InvalidateToken();
        await dependencies.PassageStore.Received(1).MarkOfflineRejectedAsync(terminal.RequestId, Arg.Any<DateTime>(), ct);
        await dependencies.PassageStore.Received(1).MarkSyncedAsync(next.RequestId, Arg.Any<DateTime>(), ct);
        await dependencies.PassageStore.DidNotReceive().MarkSyncedAsync(terminal.RequestId, Arg.Any<DateTime>(), ct);
    }

    [Theory]
    [InlineData(409, "{\"message\":\"generic conflict\"}")]
    [InlineData(409, "{\"code\":\"UNKNOWN\"}")]
    [InlineData(409, "{\"code\":\"OFFLINE_PASSAGE_NOT_ELIGIBLE\",\"code\":\"UNKNOWN\"}")]
    [InlineData(409, "{")]
    [InlineData(404, TerminalBody)]
    [InlineData(503, TerminalBody)]
    [InlineData(0, "transport")]
    [InlineData(0, "timeout")]
    public async Task AmbiguousOrTransientResponsePreservesQueue(int status, string body)
    {
        var ct = CancellationToken.None;
        var sent = 0;
        using var http = new HttpClient(new PassageHttpHandler(_ =>
        {
            sent++;
            if (status != 0) return Task.FromResult(PassageResponse((HttpStatusCode)status, body));
            return body == "timeout"
                ? Task.FromException<HttpResponseMessage>(new TaskCanceledException("Synthetic timeout"))
                : Task.FromException<HttpResponseMessage>(new HttpRequestException("Synthetic transport failure"));
        }));
        var dependencies = CreateDependencies(new AvelriAccessApiClient(http));
        dependencies.PassageStore.GetPendingAsync(100, ct).Returns([CreatePassage(), CreatePassage()]);
        dependencies.SessionService.GetTokenAsync(dependencies.Credentials, ct).Returns("synthetic-agent");

        Assert.Equal(0, await dependencies.Service.SyncPendingAsync(ct));
        Assert.Equal(1, sent);
        await dependencies.PassageStore.DidNotReceiveWithAnyArgs().MarkOfflineRejectedAsync(default, default, default);
        await dependencies.PassageStore.DidNotReceiveWithAnyArgs().MarkSyncedAsync(default, default, default);
    }

    [Fact]
    public async Task TerminalPersistenceFailureStopsBeforeNextPassage()
    {
        var first = CreatePassage();
        var ct = CancellationToken.None;
        var sent = 0;
        using var http = new HttpClient(new PassageHttpHandler(_ =>
        {
            sent++;
            return Task.FromResult(PassageResponse(HttpStatusCode.Conflict, TerminalBody));
        }));
        var dependencies = CreateDependencies(new AvelriAccessApiClient(http));
        dependencies.PassageStore.GetPendingAsync(100, ct).Returns([first, CreatePassage()]);
        dependencies.SessionService.GetTokenAsync(dependencies.Credentials, ct).Returns("synthetic-agent");
        dependencies.PassageStore.MarkOfflineRejectedAsync(first.RequestId, Arg.Any<DateTime>(), ct)
            .Returns(Task.FromException(new InvalidOperationException("Synthetic SQLite write failure")));

        await Assert.ThrowsAsync<InvalidOperationException>(() => dependencies.Service.SyncPendingAsync(ct));
        Assert.Equal(1, sent);
        await dependencies.PassageStore.DidNotReceiveWithAnyArgs().MarkSyncedAsync(default, default, default);
    }

    private const string TerminalBody = "{\"code\":\"OFFLINE_PASSAGE_NOT_ELIGIBLE\"}";

    private static HttpResponseMessage PassageResponse(HttpStatusCode status, string body = "{}") =>
        new(status) { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") };

    private sealed class PassageHttpHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            send(request);
    }

    private static PendingPhysicalPassage
        CreatePassage()
    {
        var now =
            DateTime.UtcNow;

        return new PendingPhysicalPassage(
            Guid.NewGuid(),
            now.AddSeconds(-2),
            now,
            null,
            "door-a");
    }

    private static Dependencies
        CreateDependencies(IAvelriAccessApiClient? client = null)
    {
        var credentialStore =
            Substitute.For<IAgentCredentialStore>();

        var apiClient =
            client ?? Substitute.For<IAvelriAccessApiClient>();

        var sessionService =
            Substitute.For<IAgentSessionService>();

        var passageStore =
            Substitute.For<IPhysicalPassageOfflineStore>();

        var operationalHealthStore =
            Substitute.For<IAccessOperationalHealthStore>();

        var credentials =
            new AgentCredentials(
                Guid.NewGuid(),
                Guid.NewGuid(),
                "secret",
                "http://localhost:5137");

        credentialStore
            .LoadAsync(
                Arg.Any<CancellationToken>())
            .Returns(credentials);

        var options =
            Options.Create(
                new AccessOfflineStoreOptions
                {
                    SyncBatchSize = 100
                });

        var service =
            new PhysicalPassageSyncService(
                credentialStore,
                apiClient,
                sessionService,
                passageStore,
                operationalHealthStore,
                options);

        return new Dependencies(
            credentials,
            credentialStore,
            apiClient,
            sessionService,
            passageStore,
            operationalHealthStore,
            service);
    }

    private sealed record Dependencies(
        AgentCredentials Credentials,
        IAgentCredentialStore CredentialStore,
        IAvelriAccessApiClient ApiClient,
        IAgentSessionService SessionService,
        IPhysicalPassageOfflineStore PassageStore,
        IAccessOperationalHealthStore OperationalHealthStore,
        PhysicalPassageSyncService Service);
}
