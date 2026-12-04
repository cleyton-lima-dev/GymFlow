using System.Security.Cryptography;
using System.Text;
using GymFlow.Api.Services;
using GymFlow.Infrastructure.Data;
using GymFlow.Infrastructure.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Configuration;
using Npgsql;

namespace GymFlow.IntegrationTests.Security;

public sealed class Issue148PostgresRecoveryTests
{
    private const string Previous = "20261113003407_AddGymMaintenanceStateAndAudit";
    private const string Current = "20261204000000_AddStudentAccessRecovery";

    [Fact]
    public async Task PostgreSql_MigrationAndConcurrentRecovery_AreIsolatedAndAtomic()
    {
        var supplied = Environment.GetEnvironmentVariable("GYMFLOW_ISSUE148_LOCAL_POSTGRES_ADMIN")
            ?? throw new InvalidOperationException("A conexão local exclusiva da Issue #148 não foi fornecida.");
        var adminBuilder = new NpgsqlConnectionStringBuilder(supplied);
        if (adminBuilder.Host != "127.0.0.1" || adminBuilder.Port != 5432 ||
            adminBuilder.Database != "postgres" || adminBuilder.Username != "postgres")
            throw new InvalidOperationException("Destino PostgreSQL não é o administrador local esperado.");

        await using var admin = new NpgsqlConnection(adminBuilder.ConnectionString);
        await admin.OpenAsync();
        await using (var proof = new NpgsqlCommand("""
            SELECT current_database() = 'postgres' AND current_user = 'postgres'
               AND inet_server_addr() = '127.0.0.1'::inet
               AND current_setting('data_directory') = 'C:/Program Files/PostgreSQL/17/data'
            """, admin))
        {
            Assert.True((bool)(await proof.ExecuteScalarAsync())!);
        }

        var databaseName = $"gymflow_issue148_{Guid.NewGuid():N}";
        await using (var exists = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM pg_database WHERE datname = @name)", admin))
        {
            exists.Parameters.AddWithValue("name", databaseName);
            Assert.False((bool)(await exists.ExecuteScalarAsync())!);
        }
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", admin))
            await create.ExecuteNonQueryAsync();

        var testBuilder = new NpgsqlConnectionStringBuilder(adminBuilder.ConnectionString)
        {
            Database = databaseName, Pooling = false
        };
        var options = new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql(testBuilder.ConnectionString).Options;
        try
        {
            await ValidateAsync(options);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var drop = new NpgsqlCommand($"DROP DATABASE \"{databaseName}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task ValidateAsync(DbContextOptions<AppDbContext> options)
    {
        await using var db = new AppDbContext(options);
        Assert.Contains(Current, db.Database.GetMigrations());
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(Previous);
        Assert.DoesNotContain(Current, await db.Database.GetAppliedMigrationsAsync());

        var gymId = Guid.NewGuid();
        var adminId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var oldHash = new PasswordHasher().Hash("synthetic-old-password");
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Users" ("Id", "GymId", "Name", "Email", "PasswordHash", "Role", "IsActive", "CreatedAt")
            VALUES ({adminId}, {gymId}, 'Synthetic admin', 'issue148-admin@example.invalid', {oldHash}, 1, TRUE, {DateTime.UtcNow}),
                   ({userId}, {gymId}, 'Synthetic student', 'issue148-student@example.invalid', {oldHash}, 3, TRUE, {DateTime.UtcNow})
            """);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO "Students" ("Id", "GymId", "Name", "Email", "UserId", "IsActive", "AppAccessEnabled", "CreatedAt")
            VALUES ({studentId}, {gymId}, 'Synthetic student', 'issue148-student@example.invalid', {userId}, TRUE, TRUE, {DateTime.UtcNow})
            """);

        var sql = migrator.GenerateScript(Previous, Current);
        Assert.Contains("ADD \"CredentialVersion\"", sql);
        Assert.Contains("CREATE TABLE \"StudentAccessRecoveries\"", sql);
        Assert.DoesNotContain("DROP TABLE", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DROP COLUMN", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("DELETE FROM", sql, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("UPDATE \"Students\"", sql, StringComparison.OrdinalIgnoreCase);
        await migrator.MigrateAsync(Current);
        Assert.Contains(Current, await db.Database.GetAppliedMigrationsAsync());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Equal(0, await db.Users.Where(x => x.Id == userId).Select(x => x.CredentialVersion).SingleAsync());
        Assert.Equal(userId, await db.Students.Where(x => x.Id == studentId).Select(x => x.UserId).SingleAsync());

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["AccessRecovery:TokenLifetimeMinutes"] = "30"
        }).Build();
        async Task<(string Token, DateTime ExpiresAt)?> IssueAsync()
        {
            await using var context = new AppDbContext(options);
            return await new StudentAccessRecoveryService(context, new PasswordHasher(), config)
                .IssueAsync(gymId, studentId, adminId, CancellationToken.None);
        }
        var issued = await Task.WhenAll(IssueAsync(), IssueAsync());
        Assert.All(issued, x => Assert.NotNull(x));
        var records = await db.StudentAccessRecoveries.AsNoTracking().ToListAsync();
        Assert.Equal(2, records.Count);
        var active = Assert.Single(records.Where(x => x.RevokedAt is null));
        Assert.Single(records.Where(x => x.RevokedAt is not null));
        Assert.All(records, x =>
        {
            Assert.Equal(gymId, x.GymId);
            Assert.Equal(studentId, x.StudentId);
            Assert.Equal(userId, x.UserId);
            Assert.Equal(adminId, x.IssuedByAdminId);
            Assert.InRange(x.ExpiresAt - x.IssuedAt, TimeSpan.FromMinutes(30), TimeSpan.FromMinutes(30));
            Assert.DoesNotContain(issued.Select(item => item!.Value.Token), token => x.TokenHash == token);
        });
        var liveToken = issued.Single(x => Hash(x!.Value.Token) == active.TokenHash)!.Value.Token;
        var revokedToken = issued.Single(x => Hash(x!.Value.Token) != active.TokenHash)!.Value.Token;

        async Task<bool> RedeemAsync(string token, string password)
        {
            await using var context = new AppDbContext(options);
            return await new StudentAccessRecoveryService(context, new PasswordHasher(), config)
                .RedeemAsync(token, password, CancellationToken.None);
        }
        Assert.False(await RedeemAsync(revokedToken, "synthetic-new-password"));
        await db.Database.ExecuteSqlRawAsync(
            "ALTER TABLE \"Users\" ADD CONSTRAINT \"CK_Issue148_ForcedRollback\" CHECK (\"CredentialVersion\" = 0)");
        try
        {
            await Assert.ThrowsAsync<DbUpdateException>(() =>
                RedeemAsync(liveToken, "synthetic-failed-password"));
            var unchanged = await db.Users.AsNoTracking().SingleAsync(x => x.Id == userId);
            Assert.Equal(0, unchanged.CredentialVersion);
            Assert.Equal(oldHash, unchanged.PasswordHash);
            Assert.Null((await db.StudentAccessRecoveries.AsNoTracking()
                .SingleAsync(x => x.Id == active.Id)).ConsumedAt);
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync(
                "ALTER TABLE \"Users\" DROP CONSTRAINT \"CK_Issue148_ForcedRollback\"");
        }
        var results = await Task.WhenAll(
            RedeemAsync(liveToken, "synthetic-new-password-a"),
            RedeemAsync(liveToken, "synthetic-new-password-b"));
        Assert.Equal(1, results.Count(x => x));
        Assert.Equal(1, results.Count(x => !x));
        await db.Entry(await db.Users.SingleAsync(x => x.Id == userId)).ReloadAsync();
        var user = await db.Users.SingleAsync(x => x.Id == userId);
        Assert.Equal(1, user.CredentialVersion);
        Assert.True(new PasswordHasher().Verify("synthetic-new-password-a", user.PasswordHash) ||
                    new PasswordHasher().Verify("synthetic-new-password-b", user.PasswordHash));
        Assert.NotEqual(oldHash, user.PasswordHash);
        var consumed = await db.StudentAccessRecoveries.AsNoTracking().SingleAsync(x => x.Id == active.Id);
        Assert.NotNull(consumed.ConsumedAt);
        Assert.Null(consumed.RevokedAt);
        Assert.Equal(userId, await db.Students.Where(x => x.Id == studentId).Select(x => x.UserId).SingleAsync());
        Assert.Equal(2, await db.Users.CountAsync());
        Assert.Equal(1, await db.Students.CountAsync());
    }

    private static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
