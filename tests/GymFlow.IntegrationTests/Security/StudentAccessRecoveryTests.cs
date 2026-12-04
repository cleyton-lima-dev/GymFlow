using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using GymFlow.Application.Interfaces.Security;
using GymFlow.Domain.Enums;
using Microsoft.Extensions.DependencyInjection;
using System.IdentityModel.Tokens.Jwt;
using Microsoft.IdentityModel.Tokens;
using System.Text;

namespace GymFlow.IntegrationTests.Security;

public partial class TenantEnrollmentAccessTests
{
    [Fact]
    public async Task AccessRecovery_ReissueAndRedeem_ConsumeOnceAndRevokePreviousJwt()
    {
        await using var factory = new TestApi();
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var student = factory.AddUser(factory.EnabledGym);
        factory.AddEnrollment(student, factory.EnabledGym, EnrollmentStatus.Active, -1, 30);
        var studentId = Guid.Empty;
        factory.WithDb(db => studentId = db.Students.Single(x => x.UserId == student.Id).Id);
        var previousJwt = factory.Token(student);
        var parsed = new JwtSecurityTokenHandler().ReadJwtToken(previousJwt);
        var legacyJwt = new JwtSecurityTokenHandler().WriteToken(new JwtSecurityToken(
            issuer: parsed.Issuer, audience: parsed.Audiences.Single(),
            claims: parsed.Claims.Where(x => x.Type != "credential_version"),
            expires: DateTime.UtcNow.AddMinutes(30),
            signingCredentials: new SigningCredentials(
                new SymmetricSecurityKey(Encoding.UTF8.GetBytes("synthetic-test-key-only-01234567890123456789")),
                SecurityAlgorithms.HmacSha256)));
        using var adminClient = factory.CreateClient();
        adminClient.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));

        async Task<string> Issue()
        {
            using var response = await adminClient.PostAsync($"/api/students/{studentId}/access-recovery", null);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
            Assert.InRange(body.RootElement.GetProperty("expiresAt").GetDateTime(),
                DateTime.UtcNow.AddMinutes(29), DateTime.UtcNow.AddMinutes(31));
            return body.RootElement.GetProperty("token").GetString()!;
        }

        var first = await Issue();
        var second = await Issue();
        Assert.NotEqual(first, second);
        using var publicClient = factory.CreateClient();
        publicClient.DefaultRequestHeaders.Authorization = new("Bearer", legacyJwt);
        Assert.Equal(HttpStatusCode.OK, (await publicClient.GetAsync("/api/auth/me")).StatusCode);
        publicClient.DefaultRequestHeaders.Authorization = null;
        var endpoint = "/api/students/access-recovery/redeem";
        Assert.Equal(HttpStatusCode.BadRequest,
            (await publicClient.PostAsJsonAsync(endpoint, new { token = first, password = "changed-password-123" })).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent,
            (await publicClient.PostAsJsonAsync(endpoint, new { token = second, password = "changed-password-123" })).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest,
            (await publicClient.PostAsJsonAsync(endpoint, new { token = second, password = "another-password-123" })).StatusCode);

        using var verificationScope = factory.Services.CreateScope();
        var hasher = verificationScope.ServiceProvider.GetRequiredService<IPasswordHasher>();
        factory.WithDb(db =>
        {
            var current = db.Users.Single(x => x.Id == student.Id);
            Assert.Equal(1, current.CredentialVersion);
            Assert.True(hasher.Verify("changed-password-123", current.PasswordHash));
            Assert.Equal(student.Id, db.Students.Single(x => x.Id == studentId).UserId);
            var records = db.StudentAccessRecoveries.OrderBy(x => x.IssuedAt).ToList();
            Assert.Equal(2, records.Count);
            Assert.All(records, x => Assert.Equal(studentId, x.StudentId));
            Assert.Contains(records, x => x.RevokedAt is not null);
            Assert.Contains(records, x => x.ConsumedAt is not null);
        });

        publicClient.DefaultRequestHeaders.Authorization = new("Bearer", previousJwt);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await publicClient.GetAsync("/api/auth/me")).StatusCode);
        publicClient.DefaultRequestHeaders.Authorization = new("Bearer", legacyJwt);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await publicClient.GetAsync("/api/auth/me")).StatusCode);
    }

    [Fact]
    public async Task AccessRecovery_RejectsCrossTenantAndBlockedStudent()
    {
        await using var factory = new TestApi();
        var admin = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var otherAdmin = factory.AddUser(factory.OtherEnabledGym, UserRole.Admin);
        var student = factory.AddUser(factory.EnabledGym);
        var studentId = Guid.Empty;
        factory.WithDb(db => studentId = db.Students.Single(x => x.UserId == student.Id).Id);
        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(otherAdmin));
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PostAsync($"/api/students/{studentId}/access-recovery", null)).StatusCode);
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(admin));
        factory.WithDb(db => db.Students.Single(x => x.Id == studentId).AppAccessEnabled = false);
        Assert.Equal(HttpStatusCode.NotFound,
            (await client.PostAsync($"/api/students/{studentId}/access-recovery", null)).StatusCode);
        factory.WithDb(db => Assert.Empty(db.StudentAccessRecoveries));
    }
}
