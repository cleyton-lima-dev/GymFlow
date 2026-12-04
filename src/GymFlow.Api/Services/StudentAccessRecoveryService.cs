using System.Security.Cryptography;
using System.Text;
using GymFlow.Application.Interfaces.Security;
using GymFlow.Application.Security;
using GymFlow.Domain.Entities;
using GymFlow.Domain.Enums;
using GymFlow.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace GymFlow.Api.Services;

public sealed class StudentAccessRecoveryService(AppDbContext db, IPasswordHasher passwords,
    IConfiguration configuration)
{
    private int LifetimeMinutes
    {
        get
        {
            var minutes = configuration.GetValue("AccessRecovery:TokenLifetimeMinutes", 30);
            if (minutes is < 1 or > 1440)
                throw new InvalidOperationException("AccessRecovery:TokenLifetimeMinutes deve estar entre 1 e 1440.");
            return minutes;
        }
    }

    public async Task<(string Token, DateTime ExpiresAt)?> IssueAsync(
        Guid gymId, Guid studentId, Guid adminId, CancellationToken cancellationToken)
    {
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var student = await LockStudentAsync(studentId, gymId, cancellationToken);
        if (student is null || !await EligibleAsync(student, cancellationToken)) return null;

        var now = DateTime.UtcNow;
        await db.StudentAccessRecoveries
            .Where(x => x.GymId == gymId && x.StudentId == studentId &&
                        x.ConsumedAt == null && x.RevokedAt == null)
            .ExecuteUpdateAsync(setters => setters.SetProperty(x => x.RevokedAt, now), cancellationToken);

        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var expiresAt = now.AddMinutes(LifetimeMinutes);
        db.StudentAccessRecoveries.Add(new StudentAccessRecovery
        {
            Id = Guid.NewGuid(), GymId = gymId, StudentId = studentId,
            UserId = student.UserId!.Value, IssuedByAdminId = adminId,
            TokenHash = Hash(token), IssuedAt = now, ExpiresAt = expiresAt
        });
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return (token, expiresAt);
    }

    public async Task<bool> RedeemAsync(string token, string password, CancellationToken cancellationToken)
    {
        PasswordPolicy.Validate(password);
        if (string.IsNullOrWhiteSpace(token) || token.Length != 64 || !token.All(Uri.IsHexDigit)) return false;
        var hash = Hash(token);
        var reference = await db.StudentAccessRecoveries.AsNoTracking()
            .Where(x => x.TokenHash == hash)
            .Select(x => new { x.StudentId, x.GymId })
            .SingleOrDefaultAsync(cancellationToken);
        if (reference is null) return false;

        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        var student = await LockStudentAsync(reference.StudentId, reference.GymId, cancellationToken);
        if (student is null || !await EligibleAsync(student, cancellationToken)) return false;
        var recovery = await db.StudentAccessRecoveries.SingleOrDefaultAsync(x =>
            x.TokenHash == hash && x.StudentId == student.Id && x.GymId == student.GymId,
            cancellationToken);
        if (recovery is null || recovery.UserId != student.UserId || recovery.ConsumedAt is not null ||
            recovery.RevokedAt is not null || recovery.ExpiresAt <= DateTime.UtcNow) return false;

        var user = await db.Users.SingleAsync(x => x.Id == recovery.UserId && x.GymId == recovery.GymId,
            cancellationToken);
        user.PasswordHash = passwords.Hash(password);
        user.CredentialVersion = checked(user.CredentialVersion + 1);
        user.UpdatedAt = DateTime.UtcNow;
        recovery.ConsumedAt = user.UpdatedAt;
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    private async Task<Student?> LockStudentAsync(Guid studentId, Guid gymId, CancellationToken cancellationToken)
    {
        if (db.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
            return await db.Students.SingleOrDefaultAsync(x => x.Id == studentId && x.GymId == gymId,
                cancellationToken);
        // The same row lock serializes issuance, reissuance and consumption.
        var rows = await db.Students.FromSqlInterpolated(
            $"SELECT * FROM \"Students\" WHERE \"Id\" = {studentId} AND \"GymId\" = {gymId} FOR UPDATE")
            .AsTracking().ToListAsync(cancellationToken);
        return rows.SingleOrDefault();
    }

    private async Task<bool> EligibleAsync(Student student, CancellationToken cancellationToken) =>
        student.UserId is { } userId && student.IsActive && student.ArchivedAt is null &&
        student.AppAccessEnabled && await db.Users.AsNoTracking().AnyAsync(x => x.Id == userId &&
            x.GymId == student.GymId && x.IsActive && x.Role == UserRole.Student,
            cancellationToken);

    private static string Hash(string token) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token)));
}
