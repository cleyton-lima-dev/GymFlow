using GymFlow.Domain.Entities;
using GymFlow.Domain.Enums;
using GymFlow.Infrastructure.Data;
using GymFlow.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql;
using Xunit.Abstractions;

namespace GymFlow.IntegrationTests.Security;

public sealed class Issue158AuditMigrationPostgresTests(ITestOutputHelper output)
{
    private const string Previous = "20261204000000_AddStudentAccessRecovery";
    private const string Current = "20261208233031_AddPhysicalAccessCredentialAuditLogs";

    [Fact]
    public async Task OnlyAuditTableIsAddedAndSyntheticRecordsSurvive()
    {
        var baseConnection = DisposablePostgresCluster.BuildConnectionString(
            "GYMFLOW_ISOLATED_POSTGRES", "GYMFLOW_ISOLATED_POSTGRES_PORT",
            "gymflow_codex_test_base", "gymflow_test",
            "GYMFLOW_ISOLATED_POSTGRES_DATA_DIRECTORY");
        var identity = DisposablePostgresCluster.CurrentOwnedIdentityForTests();
        Assert.Equal("127.0.0.1", baseConnection.Host);
        Assert.Equal(identity.Port, baseConnection.Port);
        Assert.StartsWith(Path.GetTempPath(), identity.DataDirectory,
            StringComparison.OrdinalIgnoreCase);
        output.WriteLine($"ISOLATION=owned-loopback; port={identity.Port}; data_directory={identity.DataDirectory}");

        await using var admin = new NpgsqlConnection(
            DisposablePostgresCluster.CreateVerifiedAdministrativeConnectionString());
        await DisposablePostgresCluster.OpenVerifiedConnectionAsync(admin);
        var database = DisposablePostgresCluster.NewDatabaseName("gymflow_codex_test_");
        await DisposablePostgresCluster.CreateDatabaseAsync(admin, database);
        var connectionString = new NpgsqlConnectionStringBuilder(baseConnection.ConnectionString)
        {
            Database = database, Pooling = false
        }.ConnectionString;
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(connectionString).Options;
        output.WriteLine($"DATABASE={database}");
        try
        {
            await using var db = new AppDbContext(options);
            Assert.Contains(Current, db.Database.GetMigrations());
            var migrator = db.GetService<IMigrator>();
            await DisposablePostgresCluster.RunWithVerifiedConnectionAsync(
                (NpgsqlConnection)db.Database.GetDbConnection(),
                () => migrator.MigrateAsync(Previous));
            Assert.Equal(Previous, (await db.Database.GetAppliedMigrationsAsync()).Last());
            output.WriteLine("PREDECESSOR=PASS");

            var gym = Guid.NewGuid();
            var student = new Student { Id = Guid.NewGuid(), GymId = gym, Name = "Synthetic student" };
            var plan = new Plan { Id = Guid.NewGuid(), GymId = gym, Name = "Synthetic plan",
                Price = 100m, DurationMonths = 1, BillingCycle = PlanBillingCycle.Monthly };
            var enrollment = new Enrollment { Id = Guid.NewGuid(), StudentId = student.Id,
                PlanId = plan.Id, StartDate = new DateOnly(2026, 12, 1),
                EndDate = new DateOnly(2026, 12, 31), PlanName = plan.Name,
                PlanPrice = plan.Price, PlanDurationMonths = 1,
                PlanBillingCycle = PlanBillingCycle.Monthly };
            var charge = new Charge { Id = Guid.NewGuid(), EnrollmentId = enrollment.Id,
                Amount = 100m, DueDate = new DateOnly(2026, 12, 10), Status = ChargeStatus.Pending };
            var credential = new PhysicalAccessCredential { Id = Guid.NewGuid(), GymId = gym,
                StudentId = student.Id, Type = PhysicalAccessCredentialType.Card,
                ProviderKey = "synthetic-provider", ExternalIdentifier = "synthetic-reference" };
            db.AddRange(new GymSettings { GymId = gym, AdministrativeName = "Synthetic gym",
                TimeZoneId = "UTC", CreatedAt = DateTime.UtcNow, UpdatedAt = DateTime.UtcNow },
                new User { Id = Guid.NewGuid(), GymId = gym, Name = "Synthetic admin",
                    Email = "issue158-admin@example.invalid", PasswordHash = "synthetic-only",
                    Role = UserRole.Admin }, student, plan, enrollment, charge, credential);
            await db.SaveChangesAsync();

            var before = await CatalogueAsync(connectionString);
            var countsBefore = await CountsAsync(db);
            Assert.Equal((1, 1, 1, 1, 1, 1, 1), countsBefore);
            await DisposablePostgresCluster.RunWithVerifiedConnectionAsync(
                (NpgsqlConnection)db.Database.GetDbConnection(),
                () => migrator.MigrateAsync(Current));
            Assert.Equal(Current, (await db.Database.GetAppliedMigrationsAsync()).Last());
            Assert.Equal(before, await CatalogueAsync(connectionString));
            Assert.Equal(countsBefore, await CountsAsync(db));
            Assert.Equal(0, await db.PhysicalAccessCredentialAuditLogs.CountAsync());
            Assert.False(db.Database.HasPendingModelChanges());

            await using var connection = new NpgsqlConnection(connectionString);
            await DisposablePostgresCluster.OpenVerifiedConnectionAsync(connection);
            await using var command = new NpgsqlCommand("""
                SELECT (SELECT count(*) FROM information_schema.columns
                        WHERE table_schema = 'public' AND table_name = 'PhysicalAccessCredentialAuditLogs'),
                       (SELECT count(*) FROM pg_constraint WHERE conrelid = '"PhysicalAccessCredentialAuditLogs"'::regclass AND contype = 'p'),
                       (SELECT count(*) FROM pg_constraint WHERE conrelid = '"PhysicalAccessCredentialAuditLogs"'::regclass AND contype = 'f' AND confdeltype = 'r'),
                       (SELECT count(*) FROM pg_indexes WHERE schemaname = 'public' AND tablename = 'PhysicalAccessCredentialAuditLogs' AND indexname <> 'PK_PhysicalAccessCredentialAuditLogs'),
                       (SELECT count(*) FROM information_schema.columns WHERE table_name = 'PhysicalAccessCredentialAuditLogs' AND column_name IN ('PreviousValues','NewValues') AND udt_name = 'jsonb'),
                       (SELECT is_nullable FROM information_schema.columns WHERE table_name = 'PhysicalAccessCredentialAuditLogs' AND column_name = 'Reason')
                """, connection);
            await using var reader = await command.ExecuteReaderAsync();
            Assert.True(await reader.ReadAsync());
            Assert.Equal(10, reader.GetInt64(0));
            Assert.Equal(1, reader.GetInt64(1));
            Assert.Equal(3, reader.GetInt64(2));
            Assert.Equal(4, reader.GetInt64(3));
            Assert.Equal(2, reader.GetInt64(4));
            Assert.Equal("YES", reader.GetString(5));
            output.WriteLine("AUDIT_TABLE=10-columns; pk=1; restrict-fk=3; secondary-indexes=4; jsonb=2; reason=nullable; empty=true");
            output.WriteLine("SCHEMA=only-audit-added; DATA=preserved; HISTORY=predecessor-then-current; PENDING_MODEL_CHANGES=false");
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await DisposablePostgresCluster.DropDatabaseAsync(admin, database);
            output.WriteLine("DISPOSABLE_DATABASE=dropped");
        }
    }

    private static async Task<string> CatalogueAsync(string connectionString)
    {
        await using var connection = new NpgsqlConnection(connectionString);
        await DisposablePostgresCluster.OpenVerifiedConnectionAsync(connection);
        await using var command = new NpgsqlCommand("""
            SELECT string_agg(item, E'\n' ORDER BY item) FROM (
                SELECT 'C|' || table_name || '|' || column_name || '|' || udt_name || '|' || is_nullable || '|' || coalesce(column_default,'') AS item
                FROM information_schema.columns WHERE table_schema = 'public' AND table_name <> 'PhysicalAccessCredentialAuditLogs'
                UNION ALL
                SELECT 'I|' || tablename || '|' || indexname || '|' || indexdef
                FROM pg_indexes WHERE schemaname = 'public' AND tablename <> 'PhysicalAccessCredentialAuditLogs'
                UNION ALL
                SELECT 'K|' || conrelid::regclass::text || '|' || conname || '|' || pg_get_constraintdef(oid)
                FROM pg_constraint WHERE connamespace = 'public'::regnamespace AND conrelid <> coalesce(to_regclass('"PhysicalAccessCredentialAuditLogs"'), 0::oid)
            ) x
            """, connection);
        return (string)(await command.ExecuteScalarAsync())!;
    }

    private static async Task<(int, int, int, int, int, int, int)> CountsAsync(AppDbContext db) =>
        (await db.GymSettings.CountAsync(), await db.Users.CountAsync(),
         await db.Students.CountAsync(), await db.Plans.CountAsync(),
         await db.Enrollments.CountAsync(), await db.Charges.CountAsync(),
         await db.PhysicalAccessCredentials.CountAsync());
}
