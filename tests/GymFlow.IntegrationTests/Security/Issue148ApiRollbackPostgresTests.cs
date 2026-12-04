using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using GymFlow.Domain.Entities;
using GymFlow.Domain.Enums;
using GymFlow.Infrastructure.Data;
using GymFlow.Infrastructure.Security;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace GymFlow.IntegrationTests.Security;

public sealed class Issue148ApiRollbackPostgresTests
{
    private const string Key = "synthetic-rollback-key-01234567890123456789";
    private const string Issuer = "isolated-rollback";
    private const string Email = "rollback-student@example.invalid";
    private const string OldPassword = "synthetic-prior-password";
    private const string NewPassword = "synthetic-redefined-password";

    [Fact]
    public async Task AdditiveSchemaAllowsLoginButRevokesPriorAndLegacyJwtWithoutRecoveryRoutes()
    {
        var supplied = Environment.GetEnvironmentVariable("GYMFLOW_ISSUE148_LOCAL_POSTGRES_ADMIN")
            ?? throw new InvalidOperationException("A conexão PostgreSQL local isolada não foi fornecida.");
        var adminBuilder = new NpgsqlConnectionStringBuilder(supplied);
        if (adminBuilder.Host != "127.0.0.1" || adminBuilder.Port != 5432 ||
            adminBuilder.Database != "postgres" || adminBuilder.Username != "postgres")
            throw new InvalidOperationException("Destino PostgreSQL local inesperado.");

        await using var admin = new NpgsqlConnection(adminBuilder.ConnectionString);
        await admin.OpenAsync();
        await using (var proof = new NpgsqlCommand("""
            SELECT current_database() = 'postgres' AND current_user = 'postgres'
               AND inet_server_addr() = '127.0.0.1'::inet
               AND current_setting('data_directory') = 'C:/Program Files/PostgreSQL/17/data'
            """, admin))
            Assert.True((bool)(await proof.ExecuteScalarAsync())!);

        var databaseName = $"gymflow_issue148_rollback_{Guid.NewGuid():N}";
        await using (var exists = new NpgsqlCommand(
            "SELECT EXISTS(SELECT 1 FROM pg_database WHERE datname = @name)", admin))
        {
            exists.Parameters.AddWithValue("name", databaseName);
            Assert.False((bool)(await exists.ExecuteScalarAsync())!);
        }
        await using (var create = new NpgsqlCommand($"CREATE DATABASE \"{databaseName}\"", admin))
            await create.ExecuteNonQueryAsync();

        var isolated = new NpgsqlConnectionStringBuilder(adminBuilder.ConnectionString)
        {
            Database = databaseName, Pooling = false
        };
        try
        {
            await VerifyCandidateAsync(isolated.ConnectionString);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var drop = new NpgsqlCommand($"DROP DATABASE \"{databaseName}\" WITH (FORCE)", admin);
            await drop.ExecuteNonQueryAsync();
        }
    }

    private static async Task VerifyCandidateAsync(string connection)
    {
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection).Options;
        await using var db = new AppDbContext(options);
        Assert.Contains("20261204000000_AddStudentAccessRecovery", db.Database.GetMigrations());
        await db.Database.MigrateAsync();
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        var gymId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        var now = DateTime.UtcNow;
        db.Users.Add(new User { Id = userId, GymId = gymId, Name = "Synthetic student", Email = Email,
            PasswordHash = new PasswordHasher().Hash(OldPassword), Role = UserRole.Student,
            IsActive = true, CreatedAt = now });
        db.Students.Add(new Student { Id = studentId, GymId = gymId, UserId = userId,
            Name = "Synthetic student", Email = Email, IsActive = true,
            AppAccessEnabled = true, CreatedAt = now });
        await db.SaveChangesAsync();
        Assert.Equal(0, await db.Users.Where(x => x.Id == userId).Select(x => x.CredentialVersion).SingleAsync());

        await using var factory = new RollbackApi(connection);
        using var client = factory.CreateClient();
        var legacyToken = LegacyToken(userId, gymId);
        Assert.Equal(HttpStatusCode.OK, (await Me(client, legacyToken)).StatusCode);
        var oldLogin = await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = OldPassword });
        Assert.Equal(HttpStatusCode.OK, oldLogin.StatusCode);
        var oldJwt = (await oldLogin.Content.ReadFromJsonAsync<TokenResponse>())!.Token;
        Assert.Equal(HttpStatusCode.OK, (await Me(client, oldJwt)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(
            $"/api/students/{studentId}/access-recovery", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync(
            "/api/students/access-recovery/redeem", new { token = "fictitious", password = NewPassword })).StatusCode);

        var user = await db.Users.SingleAsync(x => x.Id == userId);
        user.PasswordHash = new PasswordHasher().Hash(NewPassword);
        user.CredentialVersion = 1;
        user.UpdatedAt = DateTime.UtcNow;
        await db.SaveChangesAsync();

        Assert.Equal(HttpStatusCode.Unauthorized, (await Me(client, legacyToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await Me(client, oldJwt)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync(
            "/api/auth/login", new { email = Email, password = OldPassword })).StatusCode);
        var newLogin = await client.PostAsJsonAsync("/api/auth/login", new { email = Email, password = NewPassword });
        Assert.Equal(HttpStatusCode.OK, newLogin.StatusCode);
        var newJwt = (await newLogin.Content.ReadFromJsonAsync<TokenResponse>())!.Token;
        Assert.Equal(HttpStatusCode.OK, (await Me(client, newJwt)).StatusCode);
        Assert.Equal("1", new JwtSecurityTokenHandler().ReadJwtToken(newJwt).Claims
            .Single(x => x.Type == "credential_version").Value);
        Assert.Equal(userId, await db.Students.Where(x => x.Id == studentId).Select(x => x.UserId).SingleAsync());
    }

    private static Task<HttpResponseMessage> Me(HttpClient client, string token)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, "/api/auth/me");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        return client.SendAsync(request);
    }

    private static string LegacyToken(Guid userId, Guid gymId)
    {
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(Key)),
            SecurityAlgorithms.HmacSha256);
        var claims = new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()),
            new Claim(ClaimTypes.Name, "Synthetic student"), new Claim(ClaimTypes.Email, Email),
            new Claim(ClaimTypes.Role, UserRole.Student.ToString()), new Claim("gym_id", gymId.ToString()) };
        return new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: Issuer, audience: Issuer, claims: claims,
            expires: DateTime.UtcNow.AddMinutes(30), signingCredentials: credentials));
    }

    private sealed record TokenResponse(string Token);

    private sealed class RollbackApi(string connection) : WebApplicationFactory<Program>
    {
        protected override IHost CreateHost(IHostBuilder builder)
        {
            builder.ConfigureHostConfiguration(config => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["environment"] = "Testing", ["ConnectionStrings:DefaultConnection"] = connection,
                ["Jwt:Key"] = Key, ["Jwt:Issuer"] = Issuer, ["Jwt:Audience"] = Issuer,
                ["Jwt:ExpirationMinutes"] = "30", ["StudentLifecycle:Enabled"] = "false",
                ["StudentImportCleanup:Enabled"] = "false", ["Platform:Enabled"] = "false"
            }));
            return base.CreateHost(builder);
        }

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            builder.UseEnvironment("Testing");
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Key"] = Key, ["Jwt:Issuer"] = Issuer, ["Jwt:Audience"] = Issuer,
                ["Jwt:ExpirationMinutes"] = "30", ["ConnectionStrings:DefaultConnection"] = connection,
                ["StudentLifecycle:Enabled"] = "false", ["StudentImportCleanup:Enabled"] = "false",
                ["Platform:Enabled"] = "false"
            }));
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<AppDbContext>();
                services.RemoveAll<DbContextOptions<AppDbContext>>();
                services.RemoveAll<IDbContextOptionsConfiguration<AppDbContext>>();
                services.AddDbContext<AppDbContext>(options => options.UseNpgsql(connection));
            });
        }
    }
}
