using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GymFlow.Domain.Entities;
using GymFlow.Domain.Enums;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GymFlow.IntegrationTests.Security;

public partial class TenantEnrollmentAccessTests
{
    [Fact]
    public async Task A462ReplacesOneCredentialAndReplaysOnlyTheAuthorizedCompleteIntent()
    {
        await using var factory = NewIssue158Fixture();
        var actor = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var otherAdmin = factory.AddUser(actor.GymId, UserRole.Admin);
        var foreignAdmin = factory.AddUser(factory.OtherEnabledGym, UserRole.Admin);
        var student = AddIssue158Student(factory, actor.GymId);
        var source = SeedBiometric(factory, actor.GymId, student, "synthetic-source");
        var untouched = SeedBiometric(factory, actor.GymId, student, "synthetic-other");
        var operation = Guid.NewGuid();
        using var client = Issue158AdminClient(factory, actor);
        using var other = Issue158AdminClient(factory, otherAdmin);
        using var foreign = Issue158AdminClient(factory, foreignAdmin);
        Assert.Equal((true, 0L, false), await ReadBiometricAsync(client, student, source));
        using var created = await ReplaceBiometricAsync(client, student, source, " synthetic-target ", operation);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var receipt = await created.Content.ReadFromJsonAsync<ReplacementReceipt>();
        Assert.NotNull(receipt);
        Assert.Equal(operation, receipt.OperationId);
        Assert.Equal(source, receipt.SourceCredentialId);
        Assert.Equal(DateTimeKind.Utc, receipt.OccurredAtUtc.Kind);
        Assert.Equal((false, 1L, true), await ReadBiometricAsync(client, student, source));
        Assert.Equal((true, 1L, false), await ReadBiometricAsync(client, student, receipt.ReplacementCredentialId));
        Assert.Equal((true, 0L, false), await ReadBiometricAsync(client, student, untouched));
        using var reactivation = await PatchBiometricAsync(client, source, true);
        await AssertReplacementErrorAsync(reactivation, HttpStatusCode.Conflict, "CREDENTIAL_SUPERSEDED");
        using var noOp = await PatchBiometricAsync(client, source, false);
        Assert.Equal(HttpStatusCode.NoContent, noOp.StatusCode);
        using var replay = await ReplaceBiometricAsync(client, student, source, "synthetic-target", operation);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        Assert.Equal(receipt, await replay.Content.ReadFromJsonAsync<ReplacementReceipt>());
        using var modified = await ReplaceBiometricAsync(client, student, source, "synthetic-different", operation);
        await AssertReplacementErrorAsync(modified, HttpStatusCode.Conflict, "OPERATION_CONFLICT");
        using var wrongActor = await ReplaceBiometricAsync(other, student, source, "synthetic-target", operation);
        await AssertReplacementErrorAsync(wrongActor, HttpStatusCode.Conflict, "OPERATION_CONFLICT");
        using var wrongGym = await ReplaceBiometricAsync(foreign, student, source, "synthetic-target", operation);
        await AssertReplacementErrorAsync(wrongGym, HttpStatusCode.NotFound, "CREDENTIAL_NOT_FOUND");

        factory.WithDb(db =>
        {
            var credentials = db.PhysicalAccessCredentials.AsNoTracking().ToDictionary(x => x.Id);
            Assert.Equal(3, credentials.Count);
            Assert.Equal(student, credentials[source].StudentId);
            Assert.True(credentials[source].ExternalIdentifier == "synthetic-source");
            Assert.True(credentials[receipt.ReplacementCredentialId].ExternalIdentifier == "synthetic-target");
            Assert.Equal(credentials[source].ProviderKey, credentials[receipt.ReplacementCredentialId].ProviderKey);
            Assert.Equal(student, credentials[receipt.ReplacementCredentialId].StudentId);
            var audit = db.PhysicalAccessCredentialAuditLogs.AsNoTracking().OrderBy(x => x.Action).ToArray();
            Assert.Collection(audit,
                row => AssertReplacementAudit(row, actor, student, source, receipt.ReplacementCredentialId,
                    PhysicalAccessCredentialAuditAction.ReplaceBiometricSource, receipt, false),
                row => AssertReplacementAudit(row, actor, student, receipt.ReplacementCredentialId, source,
                    PhysicalAccessCredentialAuditAction.ReplaceBiometricTarget, receipt, true));
        });
    }

    [Fact]
    public async Task A462RejectsStaleAbaAndOnlyAllowsExplicitInactiveSourceExceptions()
    {
        await using var factory = NewIssue158Fixture();
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var student = AddIssue158Student(factory, admin.GymId);
        var source = SeedBiometric(factory, admin.GymId, student, "synthetic-source");
        using var client = Issue158AdminClient(factory, admin);
        Assert.Equal(HttpStatusCode.NoContent, (await PatchBiometricAsync(client, source, false)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PatchBiometricAsync(client, source, true)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await PatchBiometricAsync(client, source, true)).StatusCode);
        Assert.Equal((true, 2L, false), await ReadBiometricAsync(client, student, source));
        using var stale = await ReplaceBiometricAsync(client, student, source, "synthetic-new", Guid.NewGuid());
        await AssertReplacementErrorAsync(stale, HttpStatusCode.Conflict, "STALE_CREDENTIAL");
        Assert.Equal(HttpStatusCode.NoContent, (await PatchBiometricAsync(client, source, false)).StatusCode);
        using var invalid = await ReplaceBiometricAsync(client, student, source, "synthetic-new",
            Guid.NewGuid(), revision: 3, active: false);
        await AssertReplacementErrorAsync(invalid, HttpStatusCode.Conflict, "INACTIVE_SOURCE");
        using var allowed = await ReplaceBiometricAsync(client, student, source, "synthetic-new",
            Guid.NewGuid(), revision: 3, active: false, reason: "LostCredential");
        Assert.Equal(HttpStatusCode.Created, allowed.StatusCode);
        Assert.Equal((false, 4L, true), await ReadBiometricAsync(client, student, source));
        factory.WithDb(db =>
        {
            var retired = db.PhysicalAccessCredentialAuditLogs.Single(x =>
                x.Action == PhysicalAccessCredentialAuditAction.ReplaceBiometricSource);
            Assert.False(Active(retired.PreviousValues));
            Assert.Equal("LostCredential", retired.Reason);
        });
    }

    [Fact]
    public async Task A462RejectsReservedReferencesAndIneligibleStudents()
    {
        await using var factory = NewIssue158Fixture();
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var student = AddIssue158Student(factory, admin.GymId);
        var another = AddIssue158Student(factory, admin.GymId);
        var source = SeedBiometric(factory, admin.GymId, student, "synthetic-source");
        SeedBiometric(factory, admin.GymId, student, "synthetic-own-active");
        SeedBiometric(factory, admin.GymId, student, "synthetic-own-inactive", active: false);
        SeedBiometric(factory, admin.GymId, another, "synthetic-foreign-active");
        SeedBiometric(factory, admin.GymId, another, "synthetic-foreign-inactive", active: false);
        using var client = Issue158AdminClient(factory, admin);
        foreach (var (reference, code) in new[]
        {
            ("synthetic-source", "SAME_REFERENCE"),
            ("synthetic-own-active", "REFERENCE_UNAVAILABLE"),
            ("synthetic-own-inactive", "REFERENCE_UNAVAILABLE"),
            ("synthetic-foreign-active", "REFERENCE_UNAVAILABLE"),
            ("synthetic-foreign-inactive", "REFERENCE_UNAVAILABLE")
        })
        {
            using var rejected = await ReplaceBiometricAsync(client, student, source, reference, Guid.NewGuid());
            await AssertReplacementErrorAsync(rejected, HttpStatusCode.Conflict, code);
        }
        foreach (var archived in new[] { false, true })
        {
            factory.WithDb(db =>
            {
                var item = db.Students.Single(x => x.Id == student);
                item.IsActive = archived;
                item.ArchivedAt = archived ? DateTime.UtcNow : null;
            });
            using var rejected = await ReplaceBiometricAsync(client, student, source, "synthetic-new", Guid.NewGuid());
            await AssertReplacementErrorAsync(rejected, HttpStatusCode.Conflict, "STUDENT_INELIGIBLE");
        }
        factory.WithDb(db =>
        {
            Assert.Equal(5, db.PhysicalAccessCredentials.Count());
            Assert.True(db.PhysicalAccessCredentials.Single(x => x.Id == source).IsActive);
            Assert.Empty(db.PhysicalAccessCredentialAuditLogs);
        });
    }

    [Fact]
    public async Task A462RollsBackSourceTargetAndAuditAfterSaveFailure()
    {
        await using var factory = NewIssue158Fixture();
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var student = AddIssue158Student(factory, admin.GymId);
        var source = SeedBiometric(factory, admin.GymId, student, "synthetic-source");
        using var client = Issue158AdminClient(factory, admin);
        var operation = Guid.NewGuid();
        factory.AfterNextAsyncSave = _ => throw new InvalidOperationException("Synthetic precommit failure.");
        using var failure = await ReplaceBiometricAsync(client, student, source, "synthetic-target", operation);
        Assert.Equal(HttpStatusCode.InternalServerError, failure.StatusCode);
        factory.WithDb(db =>
        {
            var original = Assert.Single(db.PhysicalAccessCredentials.AsNoTracking());
            Assert.Equal(source, original.Id);
            Assert.True(original.IsActive);
            Assert.Null(original.UpdatedAt);
            Assert.Empty(db.PhysicalAccessCredentialAuditLogs);
        });
        using var retry = await ReplaceBiometricAsync(client, student, source, "synthetic-target", operation);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
    }

    [Fact]
    public async Task A462SameStudentContentionAndPostCommitRetryHaveOneWinner()
    {
        await using var factory = NewIssue158Fixture();
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var student = AddIssue158Student(factory, admin.GymId);
        var source = SeedBiometric(factory, admin.GymId, student, "synthetic-source");
        var operation = Guid.NewGuid();
        using var first = Issue158AdminClient(factory, admin);
        using var retry = Issue158AdminClient(factory, admin);
        var (winner, loser) = await ContendAsync(factory,
            () => ReplaceBiometricAsync(first, student, source, "synthetic-target", operation),
            () => ReplaceBiometricAsync(retry, student, source, "synthetic-target", operation));
        using (winner)
        using (loser)
        {
            Assert.Equal(HttpStatusCode.Created, winner.StatusCode);
            await AssertReplacementErrorAsync(loser, HttpStatusCode.Conflict, "CREDENTIAL_BUSY");
        }
        using var replay = await ReplaceBiometricAsync(retry, student, source, "synthetic-target", operation);
        Assert.Equal(HttpStatusCode.OK, replay.StatusCode);
        factory.WithDb(db => Assert.Equal(2, db.PhysicalAccessCredentialAuditLogs.Count()));
    }

    [Fact]
    public async Task A462DistinctStudentsUseUniqueIndexAndRollBackTheLosingRetirement()
    {
        await using var factory = NewIssue158Fixture();
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var firstStudent = AddIssue158Student(factory, admin.GymId);
        var secondStudent = AddIssue158Student(factory, admin.GymId);
        var firstSource = SeedBiometric(factory, admin.GymId, firstStudent, "synthetic-first");
        var secondSource = SeedBiometric(factory, admin.GymId, secondStudent, "synthetic-second");
        var operation = Guid.NewGuid();
        using var first = Issue158AdminClient(factory, admin);
        using var second = Issue158AdminClient(factory, admin);
        var firstReady = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondReady = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
        var firstRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var secondRelease = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var failure = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(20);
        factory.BeforeEveryAsyncSave = async db =>
        {
            var successor = db.ChangeTracker.Entries<PhysicalAccessCredential>()
                .Single(x => x.State == EntityState.Added).Entity;
            var pid = ((NpgsqlConnection)db.Database.GetDbConnection()).ProcessID;
            if (successor.StudentId == firstStudent)
            {
                firstReady.SetResult(pid);
                await firstRelease.Task;
            }
            else
            {
                Assert.Equal(secondStudent, successor.StudentId);
                secondReady.SetResult(pid);
                await secondRelease.Task;
            }
        };
        factory.OnAsyncSaveFailure = error =>
        {
            if (error.InnerException is PostgresException postgres)
                failure.TrySetResult(postgres.SqlState);
        };

        var firstRequest = ReplaceBiometricAsync(first, firstStudent, firstSource, "synthetic-target", operation);
        var secondRequest = ReplaceBiometricAsync(second, secondStudent, secondSource, "synthetic-target", operation);
        try
        {
            var pids = await Task.WhenAll(firstReady.Task, secondReady.Task).WaitAsync(timeout);
            Assert.NotEqual(pids[0], pids[1]);
            firstRelease.SetResult();
            using var winner = await firstRequest.WaitAsync(timeout);
            Assert.Equal(HttpStatusCode.Created, winner.StatusCode);
            secondRelease.SetResult();
            using var loser = await secondRequest.WaitAsync(timeout);
            await AssertReplacementErrorAsync(loser, HttpStatusCode.Conflict, "REFERENCE_UNAVAILABLE");
            Assert.Equal(PostgresErrorCodes.UniqueViolation, await failure.Task.WaitAsync(timeout));
        }
        finally
        {
            firstRelease.TrySetResult();
            secondRelease.TrySetResult();
            await ((Task)Task.WhenAll(firstRequest, secondRequest)).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
            factory.BeforeEveryAsyncSave = null;
            factory.OnAsyncSaveFailure = null;
        }
        Assert.Equal((false, 1L, true), await ReadBiometricAsync(first, firstStudent, firstSource));
        Assert.Equal((true, 0L, false), await ReadBiometricAsync(second, secondStudent, secondSource));
        factory.WithDb(db =>
        {
            Assert.Equal(3, db.PhysicalAccessCredentials.Count());
            var audit = db.PhysicalAccessCredentialAuditLogs.AsNoTracking().ToList();
            Assert.Equal(2, audit.Count);
            Assert.All(audit, row => Assert.Equal(firstStudent, row.StudentId));
        });
        using var separateScope = await ReplaceBiometricAsync(second, secondStudent, secondSource,
            "synthetic-second-target", operation);
        Assert.Equal(HttpStatusCode.Created, separateScope.StatusCode);
    }

    [Fact]
    public async Task A462RejectsInvalidContractAndAnIncompleteReceipt()
    {
        await using var factory = NewIssue158Fixture();
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var student = AddIssue158Student(factory, admin.GymId);
        var source = SeedBiometric(factory, admin.GymId, student, "synthetic-source");
        var operation = Guid.NewGuid();
        using var client = Issue158AdminClient(factory, admin);
        using var invalid = await client.PostAsJsonAsync(
            $"/api/physical-access/credentials/student/{student}/biometric-replacements",
            new { sourceCredentialId = source, replacementExternalIdentifier = "synthetic-target",
                operationId = operation, expectedRevision = 0, reason = "CredentialReplacement" });
        await AssertReplacementErrorAsync(invalid, HttpStatusCode.BadRequest, "INVALID_REPLACEMENT");
        using var initial = await ReplaceBiometricAsync(client, student, source, "synthetic-target", operation);
        Assert.Equal(HttpStatusCode.Created, initial.StatusCode);
        // Simulate a historical inconsistency in this disposable database only.
        factory.WithDb(db => db.PhysicalAccessCredentialAuditLogs.Remove(
            db.PhysicalAccessCredentialAuditLogs.Single(x =>
                x.Action == PhysicalAccessCredentialAuditAction.ReplaceBiometricTarget)));
        using var rejected = await ReplaceBiometricAsync(client, student, source, "synthetic-target", operation);
        await AssertReplacementErrorAsync(rejected, HttpStatusCode.Conflict, "OPERATION_CONFLICT");
        factory.WithDb(db =>
        {
            Assert.Single(db.PhysicalAccessCredentialAuditLogs);
            Assert.Equal(2, db.PhysicalAccessCredentials.Count());
            Assert.False(db.PhysicalAccessCredentials.Single(x => x.Id == source).IsActive);
        });
    }

    [Fact]
    public async Task A462TenantScopeSeparatesReferencesAndRejectsAnOutOfScopeSourceOrActor()
    {
        await using var factory = NewIssue158Fixture();
        var firstActor = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var secondActor = factory.AddUser(factory.OtherEnabledGym, UserRole.Admin);
        var firstStudent = AddIssue158Student(factory, firstActor.GymId);
        var secondStudent = AddIssue158Student(factory, secondActor.GymId);
        var firstSource = SeedBiometric(factory, firstActor.GymId, firstStudent, "synthetic-source");
        var secondSource = SeedBiometric(factory, secondActor.GymId, secondStudent, "synthetic-source");
        using var first = Issue158AdminClient(factory, firstActor);
        using var second = Issue158AdminClient(factory, secondActor);
        var operation = Guid.NewGuid();

        using var outOfScope = await ReplaceBiometricAsync(second, secondStudent, firstSource,
            "synthetic-target", operation);
        await AssertReplacementErrorAsync(outOfScope, HttpStatusCode.NotFound, "CREDENTIAL_NOT_FOUND");
        using var firstCreated = await ReplaceBiometricAsync(first, firstStudent, firstSource,
            "synthetic-target", operation);
        using var secondCreated = await ReplaceBiometricAsync(second, secondStudent, secondSource,
            "synthetic-target", operation);
        Assert.Equal(HttpStatusCode.Created, firstCreated.StatusCode);
        Assert.Equal(HttpStatusCode.Created, secondCreated.StatusCode);

        // A still-valid token with an outdated role claim cannot read a receipt.
        factory.WithDb(db => db.Users.Single(x => x.Id == firstActor.Id).Role = UserRole.Professor);
        using var denied = await ReplaceBiometricAsync(first, firstStudent, firstSource,
            "synthetic-target", operation);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        factory.WithDb(db =>
        {
            var audit = db.PhysicalAccessCredentialAuditLogs.AsNoTracking().ToLookup(row => row.GymId);
            Assert.Equal(2, audit.Count);
            Assert.Equal(2, audit[firstActor.GymId].Count());
            Assert.Equal(2, audit[secondActor.GymId].Count());
            Assert.All(audit[firstActor.GymId], x => Assert.Equal(firstActor.Id, x.ActorUserId));
            Assert.All(audit[secondActor.GymId], x => Assert.Equal(secondActor.Id, x.ActorUserId));
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A462ReplacementAndLegacyPatchContentionHasOneWriter(bool replacementWins)
    {
        await using var factory = NewIssue158Fixture();
        var actor = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var student = AddIssue158Student(factory, actor.GymId);
        var source = SeedBiometric(factory, actor.GymId, student, "synthetic-source");
        var operation = Guid.NewGuid();
        using var replacing = Issue158AdminClient(factory, actor);
        using var patching = Issue158AdminClient(factory, actor);
        Task<HttpResponseMessage> Replace() =>
            ReplaceBiometricAsync(replacing, student, source, "synthetic-target", operation);
        Task<HttpResponseMessage> Patch() => PatchBiometricAsync(patching, source, false);
        var (winning, losing) = await ContendAsync(factory,
            replacementWins ? Replace : Patch, replacementWins ? Patch : Replace);
        using var winner = winning;
        using var loser = losing;

        if (replacementWins)
        {
            Assert.Equal(HttpStatusCode.Created, winner.StatusCode);
            await AssertIssue158ErrorAsync(loser, HttpStatusCode.Conflict,
                "Credencial em atualização. Tente novamente.");
            var receipt = await winner.Content.ReadFromJsonAsync<ReplacementReceipt>();
            Assert.NotNull(receipt);
            Assert.Equal(operation, receipt.OperationId);
            Assert.Equal(source, receipt.SourceCredentialId);
            Assert.Equal((false, 1L, true), await ReadBiometricAsync(replacing, student, source));
            Assert.Equal((true, 1L, false),
                await ReadBiometricAsync(replacing, student, receipt.ReplacementCredentialId));
            factory.WithDb(db =>
            {
                var credentials = db.PhysicalAccessCredentials.AsNoTracking().ToDictionary(x => x.Id);
                Assert.Equal(2, credentials.Count);
                Assert.False(credentials[source].IsActive);
                var target = credentials[receipt.ReplacementCredentialId];
                Assert.True(target.IsActive);
                Assert.Equal(student, target.StudentId);
                Assert.True(target.ExternalIdentifier == "synthetic-target");
                var audit = db.PhysicalAccessCredentialAuditLogs.AsNoTracking().OrderBy(x => x.Action);
                Assert.Collection(audit,
                    row => AssertReplacementAudit(row, actor, student, source, target.Id,
                        PhysicalAccessCredentialAuditAction.ReplaceBiometricSource, receipt, false),
                    row => AssertReplacementAudit(row, actor, student, target.Id, source,
                        PhysicalAccessCredentialAuditAction.ReplaceBiometricTarget, receipt, true));
            });
        }
        else
        {
            Assert.Equal(HttpStatusCode.NoContent, winner.StatusCode);
            await AssertReplacementErrorAsync(loser, HttpStatusCode.Conflict, "CREDENTIAL_BUSY");
            Assert.Equal((false, 1L, false), await ReadBiometricAsync(patching, student, source));
            factory.WithDb(db =>
            {
                var original = Assert.Single(db.PhysicalAccessCredentials.AsNoTracking());
                Assert.Equal(source, original.Id);
                Assert.True(original.ExternalIdentifier == "synthetic-source");
                Assert.False(original.IsActive);
                var audit = Assert.Single(db.PhysicalAccessCredentialAuditLogs.AsNoTracking());
                Assert.Equal((actor.GymId, actor.Id, student, source, PhysicalAccessCredentialAuditAction.Deactivate),
                    (audit.GymId, audit.ActorUserId, audit.StudentId, audit.CredentialId, audit.Action));
                Assert.True(Active(audit.PreviousValues));
                Assert.False(Active(audit.NewValues));
            });
        }
    }

    private static Guid SeedBiometric(TestApi factory, Guid gym, Guid student, string reference, bool active = true)
    {
        var id = Guid.NewGuid();
        factory.WithDb(db => db.PhysicalAccessCredentials.Add(new PhysicalAccessCredential
        {
            Id = id, GymId = gym, StudentId = student, ProviderKey = "synthetic-provider",
            Type = PhysicalAccessCredentialType.BiometricExternalId, ExternalIdentifier = reference, IsActive = active
        }));
        return id;
    }

    private static Task<HttpResponseMessage> ReplaceBiometricAsync(HttpClient client, Guid student,
        Guid source, string reference, Guid operation, long revision = 0, bool active = true,
        string reason = "CredentialReplacement") =>
        client.PostAsJsonAsync($"/api/physical-access/credentials/student/{student}/biometric-replacements",
            new { sourceCredentialId = source, replacementExternalIdentifier = reference, operationId = operation,
                expectedRevision = revision, expectedIsActive = active, reason });

    private static Task<HttpResponseMessage> PatchBiometricAsync(HttpClient client, Guid credential, bool active) =>
        client.PatchAsJsonAsync($"/api/physical-access/credentials/{credential}/status", new { isActive = active });

    private static async Task<(bool Active, long Revision, bool Superseded)> ReadBiometricAsync(
        HttpClient client, Guid student, Guid credential)
    {
        var rows = await client.GetFromJsonAsync<JsonElement>($"/api/physical-access/credentials/student/{student}");
        var row = rows.EnumerateArray().Single(x => x.GetProperty("id").GetGuid() == credential);
        return (row.GetProperty("isActive").GetBoolean(), row.GetProperty("revision").GetInt64(),
            row.GetProperty("isSuperseded").GetBoolean());
    }

    private static async Task AssertReplacementErrorAsync(HttpResponseMessage response, HttpStatusCode status, string code)
    {
        Assert.Equal(status, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.Equal(2, body.EnumerateObject().Count());
        Assert.DoesNotContain("synthetic-", body.GetProperty("message").GetString());
    }

    private static void AssertReplacementAudit(PhysicalAccessCredentialAuditLog audit, User actor,
        Guid student, Guid local, Guid counterpart, PhysicalAccessCredentialAuditAction action,
        ReplacementReceipt receipt, bool active)
    {
        Assert.Equal((actor.Id, actor.GymId, student, local, action, receipt.OccurredAtUtc, "CredentialReplacement"),
            (audit.ActorUserId, audit.GymId, audit.StudentId, audit.CredentialId, audit.Action, audit.OccurredAt, audit.Reason));
        using var json = JsonDocument.Parse(audit.NewValues);
        Assert.Equal(receipt.OperationId, json.RootElement.GetProperty("operationId").GetGuid());
        Assert.Equal(counterpart, json.RootElement.GetProperty("counterpartCredentialId").GetGuid());
        Assert.Equal(active, Active(audit.NewValues));
        Assert.True(active ? audit.PreviousValues == "{}" : Active(audit.PreviousValues));
        Assert.DoesNotContain("synthetic-", audit.PreviousValues + audit.NewValues);
    }

    private sealed record ReplacementReceipt(Guid OperationId, Guid SourceCredentialId,
        Guid ReplacementCredentialId, DateTime OccurredAtUtc);
}
