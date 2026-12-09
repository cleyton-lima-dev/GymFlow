using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GymFlow.Domain.Entities;
using GymFlow.Domain.Enums;
using GymFlow.Infrastructure.Data;
using GymFlow.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace GymFlow.IntegrationTests.Security;

public partial class TenantEnrollmentAccessTests
{
    [Fact]
    public async Task Issue158DistinctStudentsRaceOnPostgresUniqueIndex()
    {
        await using var factory = NewIssue158Fixture();
        var actor = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var firstStudent = AddIssue158Student(factory, factory.EnabledGym);
        var secondStudent = AddIssue158Student(factory, factory.EnabledGym);
        using var firstClient = Issue158AdminClient(factory, actor);
        using var secondClient = Issue158AdminClient(factory, actor);
        var firstReady = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseFirst = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSecond = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new TaskCompletionSource<(string State, string? Constraint)>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(20);

        factory.OnAsyncSaveFailure = exception =>
        {
            if (exception is DbUpdateException { InnerException: PostgresException postgres })
                failure.TrySetResult((postgres.SqlState, postgres.ConstraintName));
        };
        factory.BeforeEveryAsyncSave = async db =>
        {
            var entry = Assert.Single(db.ChangeTracker.Entries<PhysicalAccessCredential>());
            Assert.Equal(EntityState.Added, entry.State);
            var audit = Assert.Single(db.ChangeTracker.Entries<PhysicalAccessCredentialAuditLog>());
            Assert.Equal(EntityState.Added, audit.State);
            Assert.Equal(entry.Entity.Id, audit.Entity.CredentialId);
            Assert.NotNull(db.Database.CurrentTransaction);
            var pid = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
            if (entry.Entity.StudentId == firstStudent)
            {
                firstReady.SetResult(pid);
                await releaseFirst.Task;
            }
            else
            {
                Assert.Equal(secondStudent, entry.Entity.StudentId);
                secondReady.SetResult(pid);
                await releaseSecond.Task;
            }
        };

        var firstTask = Issue158CreateCardAsync(firstClient, firstStudent);
        var secondTask = Issue158CreateCardAsync(secondClient, secondStudent);
        Guid winnerId;
        try
        {
            var pids = await Task.WhenAll(firstReady.Task, secondReady.Task).WaitAsync(timeout);
            Assert.NotEqual(pids[0], pids[1]);
            releaseFirst.SetResult();
            using var winner = await firstTask.WaitAsync(timeout);
            winnerId = await ReadIssue158CreatedIdAsync(winner);
            releaseSecond.SetResult();
            using var loser = await secondTask.WaitAsync(timeout);
            await AssertIssue158ErrorAsync(loser, HttpStatusCode.Conflict, "Credencial já cadastrada.");
            Assert.Equal((PostgresErrorCodes.UniqueViolation,
                    "IX_PhysicalAccessCredentials_GymId_ProviderKey_Type_ExternalId~"),
                await failure.Task.WaitAsync(timeout));
        }
        finally
        {
            releaseFirst.TrySetResult();
            releaseSecond.TrySetResult();
            await ((Task)Task.WhenAll(firstTask, secondTask))
                .ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            factory.BeforeEveryAsyncSave = null;
            factory.OnAsyncSaveFailure = null;
        }

        factory.WithDb(db =>
        {
            AssertIssue158Card(Assert.Single(db.PhysicalAccessCredentials.AsNoTracking()),
                winnerId, factory.EnabledGym, firstStudent);
            AssertIssue158CreateAudit(Assert.Single(db.PhysicalAccessCredentialAuditLogs.AsNoTracking()),
                winnerId, actor, firstStudent);
        });
    }

    [Fact]
    public async Task Issue158CredentialWritesAndAuditActorStayWithinTenant()
    {
        await using var factory = NewIssue158Fixture();
        var firstActor = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var secondActor = factory.AddUser(factory.OtherEnabledGym, UserRole.Admin);
        var firstStudent = AddIssue158Student(factory, firstActor.GymId);
        var secondStudent = AddIssue158Student(factory, secondActor.GymId);
        using var firstClient = Issue158AdminClient(factory, firstActor);
        using var secondClient = Issue158AdminClient(factory, secondActor);
        using var first = await Issue158CreateCardAsync(firstClient, firstStudent, secondActor);
        var firstId = await ReadIssue158CreatedIdAsync(first);
        using var second = await Issue158CreateCardAsync(secondClient, secondStudent, firstActor);
        var secondId = await ReadIssue158CreatedIdAsync(second);
        Assert.NotEqual(firstId, secondId);

        using var foreignCreate = await Issue158CreateCardAsync(secondClient, firstStudent, firstActor);
        await AssertIssue158ErrorAsync(foreignCreate, HttpStatusCode.Conflict,
            "Não foi possível cadastrar a credencial de acesso.");
        using var foreignPin = await secondClient.PostAsJsonAsync(
            $"/api/physical-access/credentials/student/{firstStudent}/pin", new { });
        await AssertIssue158ErrorAsync(foreignPin, HttpStatusCode.Conflict, "Não foi possível emitir o PIN.");
        using var foreignStatus = await secondClient.PatchAsJsonAsync(
            $"/api/physical-access/credentials/{firstId}/status", new { isActive = false });
        await AssertIssue158ErrorAsync(foreignStatus, HttpStatusCode.NotFound,
            "Credencial de acesso não encontrada.");

        factory.WithDb(db =>
        {
            var cards = db.PhysicalAccessCredentials.AsNoTracking().ToDictionary(x => x.Id);
            var audit = db.PhysicalAccessCredentialAuditLogs.AsNoTracking().ToDictionary(x => x.CredentialId);
            Assert.Equal(2, cards.Count);
            Assert.Equal(2, audit.Count);
            AssertIssue158Card(cards[firstId], firstId, firstActor.GymId, firstStudent);
            AssertIssue158Card(cards[secondId], secondId, secondActor.GymId, secondStudent);
            AssertIssue158CreateAudit(audit[firstId], firstId, firstActor, firstStudent);
            AssertIssue158CreateAudit(audit[secondId], secondId, secondActor, secondStudent);
        });
    }

    [Fact]
    public async Task Issue158AuditRestrictForeignKeysRejectPrincipalDeletes()
    {
        await using var factory = NewIssue158Fixture();
        var actor = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var student = AddIssue158Student(factory, actor.GymId);
        var otherStudent = AddIssue158Student(factory, actor.GymId);
        using var client = Issue158AdminClient(factory, actor);
        using var created = await Issue158CreateCardAsync(client, student);
        var card = await ReadIssue158CreatedIdAsync(created);
        Guid auditId = default;
        factory.WithDb(db => auditId = db.PhysicalAccessCredentialAuditLogs.AsNoTracking().Single().Id);

        await AssertIssue158DeleteBlockedAsync(factory,
            "FK_PhysicalAccessCredentialAuditLogs_Users_ActorUserId",
            db => db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM "Users" WHERE "Id" = {actor.Id}"""));
        await AssertIssue158DeleteBlockedAsync(factory,
            "FK_PhysicalAccessCredentialAuditLogs_PhysicalAccessCredentials~",
            db => db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM "PhysicalAccessCredentials" WHERE "Id" = {card}"""));
        await AssertIssue158DeleteBlockedAsync(factory,
            "FK_PhysicalAccessCredentialAuditLogs_Students_StudentId",
            async db =>
            {
                // Isolate the audit FK from the preexisting credential-to-student FK.
                // This synthetic change exists only inside the transaction rolled back below.
                Assert.Equal(1, await db.Database.ExecuteSqlInterpolatedAsync(
                    $"""UPDATE "PhysicalAccessCredentials" SET "StudentId" = {otherStudent} WHERE "Id" = {card}"""));
                return await db.Database.ExecuteSqlInterpolatedAsync($"""DELETE FROM "Students" WHERE "Id" = {student}""");
            });

        factory.WithDb(db =>
        {
            Assert.Equal(actor.GymId, db.Users.AsNoTracking().Single(x => x.Id == actor.Id).GymId);
            Assert.Equal(actor.GymId, db.Students.AsNoTracking().Single(x => x.Id == student).GymId);
            AssertIssue158Card(Assert.Single(db.PhysicalAccessCredentials.AsNoTracking()), card, actor.GymId, student);
            var audit = Assert.Single(db.PhysicalAccessCredentialAuditLogs.AsNoTracking());
            Assert.Equal(auditId, audit.Id);
            AssertIssue158CreateAudit(audit, card, actor, student);
        });
    }

    private static async Task AssertIssue158DeleteBlockedAsync(TestApi factory, string constraint,
        Func<AppDbContext, Task<int>> delete)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var connection = (NpgsqlConnection)db.Database.GetDbConnection();
        await DisposablePostgresCluster.OpenVerifiedConnectionAsync(connection);
        await using var command = new NpgsqlCommand("""
            SELECT confdeltype::text FROM pg_constraint
            WHERE conrelid = '"PhysicalAccessCredentialAuditLogs"'::regclass
              AND conname = @constraint AND contype = 'f'
            """, connection);
        command.Parameters.AddWithValue("constraint", constraint);
        Assert.Equal("r", (string?)await command.ExecuteScalarAsync());

        await using var transaction = await db.Database.BeginTransactionAsync();
        var rejected = await Assert.ThrowsAsync<PostgresException>(() => delete(db));
        Assert.Equal(PostgresErrorCodes.ForeignKeyViolation, rejected.SqlState);
        Assert.Equal(constraint, rejected.ConstraintName);
        await transaction.RollbackAsync();
    }

    private static TestApi NewIssue158Fixture() =>
        new(usePostgres: true, migrateSchema: true) { EnabledFlag = "false" };

    private static Guid AddIssue158Student(TestApi factory, Guid gymId)
    {
        var student = Guid.NewGuid();
        factory.WithDb(db =>
        {
            var settings = new NpgsqlConnectionStringBuilder(db.Database.GetDbConnection().ConnectionString);
            var identity = DisposablePostgresCluster.CurrentOwnedIdentityForTests();
            Assert.Equal("127.0.0.1", settings.Host);
            Assert.Equal(identity.Port, settings.Port);
            Assert.StartsWith("gymflow_codex_test_", settings.Database);
            Assert.StartsWith(Path.GetTempPath(), identity.DataDirectory, StringComparison.OrdinalIgnoreCase);
            db.Students.Add(new Student { Id = student, GymId = gymId, Name = "Synthetic student" });
        });
        return student;
    }

    private static HttpClient Issue158AdminClient(TestApi factory, User actor)
    {
        var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(actor));
        return client;
    }

    private static Task<HttpResponseMessage> Issue158CreateCardAsync(HttpClient client, Guid studentId,
        User? submittedActor = null) =>
        client.PostAsJsonAsync("/api/physical-access/credentials", new
        {
            studentId, type = PhysicalAccessCredentialType.Card, providerKey = "synthetic-provider",
            externalIdentifier = "synthetic-shared-card", actorUserId = submittedActor?.Id,
            gymId = submittedActor?.GymId
        });

    private static async Task<Guid> ReadIssue158CreatedIdAsync(HttpResponseMessage response)
    {
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        return json.RootElement.GetProperty("id").GetGuid();
    }

    private static async Task AssertIssue158ErrorAsync(HttpResponseMessage response, HttpStatusCode status,
        string expectedMessage)
    {
        Assert.Equal(status, response.StatusCode);
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var message = Assert.Single(json.RootElement.EnumerateObject());
        Assert.Equal("message", message.Name);
        Assert.True(message.Value.GetString() == expectedMessage, "Unexpected error response.");
    }

    private static void AssertIssue158Card(PhysicalAccessCredential credential, Guid id, Guid gym, Guid student)
    {
        Assert.Equal(id, credential.Id);
        Assert.Equal(gym, credential.GymId);
        Assert.Equal(student, credential.StudentId);
        Assert.Equal(PhysicalAccessCredentialType.Card, credential.Type);
        Assert.Equal("synthetic-provider", credential.ProviderKey);
        Assert.True(credential.ExternalIdentifier == "synthetic-shared-card", "Credential value changed.");
        Assert.True(credential.IsActive);
        Assert.Null(credential.UpdatedAt);
    }

    private static void AssertIssue158CreateAudit(PhysicalAccessCredentialAuditLog audit, Guid credential,
        User actor, Guid student)
    {
        Assert.Equal(actor.Id, audit.ActorUserId);
        Assert.Equal(actor.GymId, audit.GymId);
        Assert.Equal(student, audit.StudentId);
        Assert.Equal(credential, audit.CredentialId);
        Assert.Equal(PhysicalAccessCredentialAuditAction.Create, audit.Action);
        Assert.Null(audit.Reason);
        using var before = JsonDocument.Parse(audit.PreviousValues);
        using var after = JsonDocument.Parse(audit.NewValues);
        Assert.Empty(before.RootElement.EnumerateObject());
        var state = Assert.Single(after.RootElement.EnumerateObject());
        Assert.Equal("isActive", state.Name);
        Assert.True(state.Value.GetBoolean());
    }
}
