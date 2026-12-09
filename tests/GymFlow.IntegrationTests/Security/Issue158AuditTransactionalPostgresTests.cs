using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GymFlow.Application.Exceptions;
using GymFlow.Application.Interfaces.Security;
using GymFlow.Domain.Entities;
using GymFlow.Domain.Enums;
using GymFlow.Infrastructure.Data;
using GymFlow.Infrastructure.Persistence.Repositories;
using GymFlow.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace GymFlow.IntegrationTests.Security;

public partial class TenantEnrollmentAccessTests
{
    [Fact]
    public async Task Issue158AuditPersistsFiveOperationsWithoutSecretsOrNoOp()
    {
        await using var factory = new TestApi(usePostgres: true, migrateSchema: true)
            { EnabledFlag = "false" };
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var studentId = Guid.NewGuid();
        factory.WithDb(db => db.Students.Add(new Student
        {
            Id = studentId, GymId = factory.EnabledGym, Name = "Synthetic audit student",
            IsActive = true
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));

        var create = await client.PostAsJsonAsync("/api/physical-access/credentials", new
        {
            studentId, type = PhysicalAccessCredentialType.Card,
            providerKey = "synthetic-provider", externalIdentifier = "synthetic-private-reference"
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        using var created = JsonDocument.Parse(await create.Content.ReadAsStringAsync());
        var credentialId = created.RootElement.GetProperty("id").GetGuid();

        var pinPath = $"/api/physical-access/credentials/student/{studentId}/pin";
        using var firstRequest = new HttpRequestMessage(HttpMethod.Post, pinPath)
            { Content = JsonContent.Create(new { }) };
        firstRequest.Headers.Add("X-Avelri-Audit-Reason", "InitialEnrollment");
        var first = await client.SendAsync(firstRequest);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);
        using var firstJson = JsonDocument.Parse(await first.Content.ReadAsStringAsync());
        var firstPin = firstJson.RootElement.GetProperty("pin").GetString()!;
        var pinCredentialId = firstJson.RootElement.GetProperty("credential").GetProperty("id").GetGuid();

        var second = await client.PostAsJsonAsync(pinPath, new { });
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        using var secondJson = JsonDocument.Parse(await second.Content.ReadAsStringAsync());
        var secondPin = secondJson.RootElement.GetProperty("pin").GetString()!;
        Assert.NotEqual(firstPin, secondPin);

        var statusPath = $"/api/physical-access/credentials/{credentialId}/status";
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PatchAsJsonAsync(statusPath, new { isActive = false })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PatchAsJsonAsync(statusPath, new { isActive = false })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await client.PatchAsJsonAsync(statusPath, new { isActive = true })).StatusCode);

        factory.WithDb(db =>
        {
            var audit = db.PhysicalAccessCredentialAuditLogs.AsNoTracking()
                .OrderBy(x => x.OccurredAt).ToList();
            Assert.Equal(5, audit.Count);
            Assert.Equal(new[] {
                PhysicalAccessCredentialAuditAction.Create,
                PhysicalAccessCredentialAuditAction.IssuePin,
                PhysicalAccessCredentialAuditAction.ReplacePin,
                PhysicalAccessCredentialAuditAction.Deactivate,
                PhysicalAccessCredentialAuditAction.Activate
            }, audit.Select(x => x.Action));
            Assert.All(audit, row =>
            {
                Assert.Equal(factory.EnabledGym, row.GymId);
                Assert.Equal(admin.Id, row.ActorUserId);
                Assert.Equal(studentId, row.StudentId);
                Assert.True(row.OccurredAt.Kind == DateTimeKind.Utc);
                Assert.Contains(row.CredentialId, new[] { credentialId, pinCredentialId });
                Assert.DoesNotContain(firstPin, row.PreviousValues + row.NewValues + row.Reason);
                Assert.DoesNotContain(secondPin, row.PreviousValues + row.NewValues + row.Reason);
                Assert.DoesNotContain("synthetic-private-reference", row.PreviousValues + row.NewValues + row.Reason);
                Assert.DoesNotContain("pin:v1:", row.PreviousValues + row.NewValues + row.Reason);
                if (row.Action is PhysicalAccessCredentialAuditAction.Create or
                    PhysicalAccessCredentialAuditAction.IssuePin)
                    Assert.Equal("{}", row.PreviousValues);
            });
            Assert.Equal("InitialEnrollment", audit[1].Reason);
            Assert.Null(audit[0].Reason);
            Assert.True(Active(audit[0].NewValues));
            Assert.True(Active(audit[2].PreviousValues));
            Assert.False(Active(audit[3].NewValues));
            Assert.False(Active(audit[4].PreviousValues));
            Assert.True(db.PhysicalAccessCredentials.Single(x => x.Id == credentialId).IsActive);
        });

        using var invalid = new HttpRequestMessage(HttpMethod.Post, pinPath)
            { Content = JsonContent.Create(new { }) };
        invalid.Headers.Add("X-Avelri-Audit-Reason", "1234");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(invalid)).StatusCode);
        factory.WithDb(db => Assert.Equal(5, db.PhysicalAccessCredentialAuditLogs.Count()));
    }

    private static bool Active(string json)
    {
        using var document = JsonDocument.Parse(json);
        return document.RootElement.GetProperty("isActive").GetBoolean();
    }

    [Fact]
    public async Task Issue158DatabaseAuditFailureAndPostSaveFailureRollBackPin()
    {
        await using var factory = new TestApi(usePostgres: true, migrateSchema: true)
            { EnabledFlag = "false" };
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var studentId = Guid.NewGuid();
        factory.WithDb(db => db.Students.Add(new Student
        {
            Id = studentId, GymId = factory.EnabledGym,
            Name = "Synthetic rollback student", IsActive = true
        }));
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));
        var path = $"/api/physical-access/credentials/student/{studentId}/pin";

        factory.BeforeNextAsyncSave = db =>
        {
            db.ChangeTracker.Entries<PhysicalAccessCredentialAuditLog>()
                .Single().Entity.ActorUserId = Guid.NewGuid();
            return Task.CompletedTask;
        };
        var auditFailure = await client.PostAsJsonAsync(path, new { });
        Assert.NotEqual(HttpStatusCode.OK, auditFailure.StatusCode);
        using (var failureJson = JsonDocument.Parse(await auditFailure.Content.ReadAsStringAsync()))
            Assert.False(failureJson.RootElement.TryGetProperty("pin", out _));
        factory.WithDb(db =>
        {
            Assert.Empty(db.PhysicalAccessCredentials.AsNoTracking().Where(x => x.StudentId == studentId));
            Assert.Empty(db.PhysicalAccessCredentialAuditLogs.AsNoTracking().Where(x => x.StudentId == studentId));
        });

        factory.AfterNextAsyncSave = _ => throw new InvalidOperationException("synthetic post-save failure");
        var postSaveFailure = await client.PostAsJsonAsync(path, new { });
        Assert.NotEqual(HttpStatusCode.OK, postSaveFailure.StatusCode);
        using (var failureJson = JsonDocument.Parse(await postSaveFailure.Content.ReadAsStringAsync()))
            Assert.False(failureJson.RootElement.TryGetProperty("pin", out _));
        factory.WithDb(db =>
        {
            Assert.Empty(db.PhysicalAccessCredentials.AsNoTracking().Where(x => x.StudentId == studentId));
            Assert.Empty(db.PhysicalAccessCredentialAuditLogs.AsNoTracking().Where(x => x.StudentId == studentId));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Issue158ConcurrentPinIssuanceOrReplacementHasOneWinner(bool replacement)
    {
        await using var factory = new TestApi(usePostgres: true, migrateSchema: true)
            { EnabledFlag = "false" };
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var studentId = Guid.NewGuid();
        factory.WithDb(db => db.Students.Add(new Student
        {
            Id = studentId, GymId = factory.EnabledGym,
            Name = "Synthetic concurrent PIN student", IsActive = true
        }));
        using var winnerClient = factory.CreateClient();
        using var loserClient = factory.CreateClient();
        winnerClient.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));
        loserClient.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));
        var path = $"/api/physical-access/credentials/student/{studentId}/pin";
        if (replacement)
            Assert.Equal(HttpStatusCode.OK,
                (await winnerClient.PostAsJsonAsync(path, new { })).StatusCode);

        var (winner, loser) = await ContendAsync(factory,
            () => winnerClient.PostAsJsonAsync(path, new { }),
            () => loserClient.PostAsJsonAsync(path, new { }));
        Assert.Equal(HttpStatusCode.OK, winner.StatusCode);
        await AssertCredentialContentionAsync(loser);
        var winningPin = await ReadPinAsync(winner);
        var expectedAudit = replacement
            ? new[] { PhysicalAccessCredentialAuditAction.IssuePin, PhysicalAccessCredentialAuditAction.ReplacePin }
            : new[] { PhysicalAccessCredentialAuditAction.IssuePin };
        AssertCommittedPin(factory, studentId, winningPin, expectedAudit);

        var reissued = await winnerClient.PostAsJsonAsync(path, new { });
        Assert.Equal(HttpStatusCode.OK, reissued.StatusCode);
        var reissuedPin = await ReadPinAsync(reissued);
        Assert.True(reissuedPin != winningPin, "A reemissão deve substituir o PIN.");
        AssertCommittedPin(factory, studentId, reissuedPin,
            [.. expectedAudit, PhysicalAccessCredentialAuditAction.ReplacePin]);
    }

    private static async Task<string> ReadPinAsync(HttpResponseMessage response)
    {
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var pin = json.RootElement.GetProperty("pin").GetString()!;
        Assert.True(pin.Length == 4 && pin.All(char.IsAsciiDigit), "PIN fora do contrato.");
        return pin;
    }

    private static async Task AssertCredentialContentionAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var message = Assert.Single(json.RootElement.EnumerateObject());
        Assert.Equal("message", message.Name);
        Assert.True(message.Value.GetString() == "Credencial em atualização. Tente novamente.",
            "Resposta de contenção fora do contrato sanitizado.");
    }

    private static void AssertCommittedPin(TestApi factory, Guid studentId, string deliveredPin,
        PhysicalAccessCredentialAuditAction[] expectedAudit)
    {
        factory.WithDb(db =>
        {
            var pin = db.PhysicalAccessCredentials.AsNoTracking().Single(x =>
                x.StudentId == studentId && x.Type == PhysicalAccessCredentialType.PinExternalId);
            Assert.True(pin.IsActive);
            Assert.Equal(factory.EnabledGym, pin.GymId);
            var protector = factory.Services.GetRequiredService<IPhysicalAccessPinProtector>();
            var expectedHash = protector.ComputeLookupHash(factory.EnabledGym, deliveredPin);
            Assert.True(string.Equals(expectedHash, pin.ExternalIdentifier, StringComparison.Ordinal),
                "O hash persistido deve corresponder ao PIN entregue.");
            var audit = db.PhysicalAccessCredentialAuditLogs.AsNoTracking()
                .Where(x => x.StudentId == studentId)
                .OrderBy(x => x.OccurredAt).ThenBy(x => x.Id).ToList();
            Assert.Equal(expectedAudit, audit.Select(x => x.Action));
            Assert.All(audit, row => Assert.Equal(pin.Id, row.CredentialId));
        });
    }

    [Fact]
    public async Task Issue158PinAndStatusContentionRejectsLoser()
    {
        await using var factory = new TestApi(usePostgres: true, migrateSchema: true)
            { EnabledFlag = "false" };
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var studentId = Guid.NewGuid();
        var credentialId = Guid.NewGuid();
        factory.WithDb(db =>
        {
            db.Students.Add(new Student { Id = studentId, GymId = factory.EnabledGym,
                Name = "Synthetic status student", IsActive = true });
            db.PhysicalAccessCredentials.Add(new PhysicalAccessCredential
            {
                Id = credentialId, GymId = factory.EnabledGym, StudentId = studentId,
                Type = PhysicalAccessCredentialType.Card,
                ProviderKey = "synthetic-provider", ExternalIdentifier = "synthetic-card"
            });
        });
        using var winnerClient = factory.CreateClient();
        using var loserClient = factory.CreateClient();
        winnerClient.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));
        loserClient.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));
        var (winner, loser) = await ContendAsync(factory,
            () => winnerClient.PatchAsJsonAsync(
                $"/api/physical-access/credentials/{credentialId}/status", new { isActive = false }),
            () => loserClient.PostAsJsonAsync(
                $"/api/physical-access/credentials/student/{studentId}/pin", new { }));
        Assert.Equal(HttpStatusCode.NoContent, winner.StatusCode);
        await AssertCredentialContentionAsync(loser);
        factory.WithDb(db =>
        {
            Assert.False(db.PhysicalAccessCredentials.AsNoTracking()
                .Single(x => x.Id == credentialId).IsActive);
            Assert.DoesNotContain(db.PhysicalAccessCredentials.AsNoTracking(), x =>
                x.StudentId == studentId && x.Type == PhysicalAccessCredentialType.PinExternalId);
            var audit = db.PhysicalAccessCredentialAuditLogs.AsNoTracking()
                .Where(x => x.StudentId == studentId).ToList();
            var recorded = Assert.Single(audit);
            Assert.Equal(PhysicalAccessCredentialAuditAction.Deactivate, recorded.Action);
            Assert.Equal(credentialId, recorded.CredentialId);
            Assert.True(Active(recorded.PreviousValues));
            Assert.False(Active(recorded.NewValues));
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Issue158PinWinnerRejectsStatusOrCreate(bool createLoses)
    {
        await using var factory = new TestApi(usePostgres: true, migrateSchema: true)
            { EnabledFlag = "false" };
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var studentId = Guid.NewGuid();
        var cardId = Guid.NewGuid();
        factory.WithDb(db =>
        {
            db.Students.Add(new Student { Id = studentId, GymId = factory.EnabledGym,
                Name = "Synthetic contention student", IsActive = true });
            db.PhysicalAccessCredentials.Add(new PhysicalAccessCredential
            {
                Id = cardId, GymId = factory.EnabledGym, StudentId = studentId,
                Type = PhysicalAccessCredentialType.Card,
                ProviderKey = "synthetic-provider", ExternalIdentifier = "synthetic-existing"
            });
        });
        using var winnerClient = factory.CreateClient();
        using var loserClient = factory.CreateClient();
        winnerClient.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));
        loserClient.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));
        var (winner, loser) = await ContendAsync(factory,
            () => winnerClient.PostAsJsonAsync(
                $"/api/physical-access/credentials/student/{studentId}/pin", new { }),
            () => createLoses
                ? loserClient.PostAsJsonAsync("/api/physical-access/credentials", new
                {
                    studentId, type = PhysicalAccessCredentialType.Card,
                    providerKey = "synthetic-provider", externalIdentifier = "synthetic-new"
                })
                : loserClient.PatchAsJsonAsync(
                    $"/api/physical-access/credentials/{cardId}/status", new { isActive = false }));
        Assert.Equal(HttpStatusCode.OK, winner.StatusCode);
        await AssertCredentialContentionAsync(loser);
        AssertCommittedPin(factory, studentId, await ReadPinAsync(winner),
            [PhysicalAccessCredentialAuditAction.IssuePin]);
        factory.WithDb(db =>
        {
            var card = db.PhysicalAccessCredentials.AsNoTracking().Single(x =>
                x.StudentId == studentId && x.Type == PhysicalAccessCredentialType.Card);
            Assert.Equal(cardId, card.Id);
            Assert.True(card.IsActive);
            Assert.Null(card.UpdatedAt);
            Assert.True(card.ExternalIdentifier == "synthetic-existing", "Cartão anterior modificado.");
        });
    }

    [Fact]
    public async Task Issue158PinWithoutLookupKeyStillReturnsServiceUnavailable()
    {
        await using var factory = new TestApi(usePostgres: true, migrateSchema: true)
            { EnabledFlag = "false" };
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var studentId = Guid.NewGuid();
        factory.WithDb(db => db.Students.Add(new Student { Id = studentId,
            GymId = factory.EnabledGym, Name = "Synthetic unavailable student", IsActive = true }));
        factory.Services.GetRequiredService<IConfiguration>()["PhysicalAccess:PinLookupKey"] = "";
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));

        var response = await client.PostAsJsonAsync(
            $"/api/physical-access/credentials/student/{studentId}/pin", new { });
        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var message = Assert.Single(json.RootElement.EnumerateObject());
        Assert.Equal("message", message.Name);
        Assert.True(message.Value.GetString() == "Emissão de PIN indisponível.",
            "Resposta de indisponibilidade fora do contrato sanitizado.");
        factory.WithDb(db =>
        {
            Assert.False(db.PhysicalAccessCredentials.Any(x => x.StudentId == studentId));
            Assert.False(db.PhysicalAccessCredentialAuditLogs.Any(x => x.StudentId == studentId));
        });
    }

    [Theory]
    [InlineData(PostgresErrorCodes.LockNotAvailable, false, true)]
    [InlineData(PostgresErrorCodes.LockNotAvailable, true, true)]
    [InlineData(PostgresErrorCodes.DeadlockDetected, false, false)]
    [InlineData(PostgresErrorCodes.DeadlockDetected, true, false)]
    public async Task Issue158LockTranslatesOnlyExpectedSqlState(string sqlState, bool wrapped,
        bool shouldTranslate)
    {
        await using var factory = new TestApi(usePostgres: true, migrateSchema: true);
        factory.WithDb(_ => { });
        await using var scope = factory.Services.CreateAsyncScope();
        var fixtureContext = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var connection = (NpgsqlConnection)fixtureContext.Database.GetDbConnection();
        await DisposablePostgresCluster.OpenVerifiedConnectionAsync(connection);
        var postgres = new PostgresException("Synthetic lock probe", "ERROR", "ERROR", sqlState);
        Exception original = wrapped ? new InvalidOperationException("Synthetic wrapper", postgres) : postgres;
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection)
            // Inject both exception shapes at the lock query without the provider rewrapping them.
            .ReplaceService<IExecutionStrategyFactory, Issue158ProbeExecutionStrategyFactory>()
            .AddInterceptors(new Issue158LockCommandFailure(original)).Options;
        await using var context = new AppDbContext(options);
        await using var transaction = await context.Database.BeginTransactionAsync();

        var exception = await Record.ExceptionAsync(() => new PhysicalAccessCredentialRepository(context)
            .LockStudentNowaitAsync(Guid.NewGuid(), factory.EnabledGym));
        if (shouldTranslate)
            Assert.Same(original, Assert.IsType<PhysicalAccessCredentialContentionException>(exception).InnerException);
        else
            Assert.Same(original, exception);
    }

    private sealed class Issue158ProbeExecutionStrategyFactory(ExecutionStrategyDependencies dependencies)
        : IExecutionStrategyFactory
    {
        public IExecutionStrategy Create() => new NonRetryingExecutionStrategy(dependencies);
    }

    private sealed class Issue158LockCommandFailure(Exception failure) : DbCommandInterceptor
    {
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default) =>
            command.CommandText.Contains("FOR UPDATE NOWAIT", StringComparison.Ordinal)
                ? ValueTask.FromException<InterceptionResult<DbDataReader>>(failure)
                : ValueTask.FromResult(result);
    }

    private static async Task<(HttpResponseMessage Winner, HttpResponseMessage Loser)> ContendAsync(
        TestApi factory, Func<Task<HttpResponseMessage>> winner,
        Func<Task<HttpResponseMessage>> loser)
    {
        var entered = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        factory.BeforeNextAsyncSave = async db =>
        {
            entered.SetResult(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);
            await release.Task;
        };
        var winningTask = winner();
        Task<HttpResponseMessage>? losingTask = null;
        try
        {
            var winnerPid = await entered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            var loserPid = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            factory.BeforeNextTransaction = db =>
            {
                loserPid.SetResult(((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID);
                return Task.CompletedTask;
            };
            losingTask = loser();
            var losingResponse = await losingTask.WaitAsync(TimeSpan.FromSeconds(20));
            Assert.NotEqual(winnerPid, await loserPid.Task.WaitAsync(TimeSpan.FromSeconds(20)));
            release.TrySetResult();
            return (await winningTask.WaitAsync(TimeSpan.FromSeconds(20)), losingResponse);
        }
        finally
        {
            release.TrySetResult();
            await ((Task)winningTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            if (losingTask is not null)
                await ((Task)losingTask).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            factory.BeforeNextTransaction = null;
        }
    }
}
