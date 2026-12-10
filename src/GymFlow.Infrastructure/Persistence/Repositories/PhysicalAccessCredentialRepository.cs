using GymFlow.Application.Interfaces.Repositories;
using GymFlow.Application.Exceptions;
using GymFlow.Domain.Entities;
using GymFlow.Domain.Enums;
using GymFlow.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace GymFlow.Infrastructure.Persistence.Repositories;

public class PhysicalAccessCredentialRepository
    : IPhysicalAccessCredentialRepository
{
    private readonly AppDbContext _context;

    public PhysicalAccessCredentialRepository(
        AppDbContext context)
    {
        _context = context;
    }

    public Task<bool> IsActiveAdminAsync(Guid gymId, Guid actorUserId) =>
        _context.Users.AnyAsync(user => user.Id == actorUserId && user.GymId == gymId &&
            user.IsActive && user.Role == UserRole.Admin);

    public Task<List<CredentialWithRevision>> GetByStudentWithRevisionAsync(Guid studentId, Guid gymId) =>
        _context.PhysicalAccessCredentials.AsNoTracking()
            .Where(credential => credential.StudentId == studentId && credential.GymId == gymId &&
                credential.Student.GymId == gymId)
            .OrderBy(credential => credential.ProviderKey).ThenBy(credential => credential.Type)
            .Select(credential => new CredentialWithRevision(credential,
                _context.PhysicalAccessCredentialAuditLogs.LongCount(audit =>
                    audit.GymId == gymId && audit.CredentialId == credential.Id &&
                    PhysicalAccessCredentialAuditRepository.RevisionActions.Contains(audit.Action)),
                _context.PhysicalAccessCredentialAuditLogs.Any(audit =>
                    audit.GymId == gymId && audit.CredentialId == credential.Id &&
                    audit.Action == PhysicalAccessCredentialAuditAction.ReplaceBiometricSource)))
            .ToListAsync();

    public async Task<Student?> LockStudentNowaitAsync(Guid studentId, Guid gymId)
    {
        if (_context.Database.CurrentTransaction is null)
            throw new InvalidOperationException("A alteração de credencial exige transação ativa.");

        if (_context.Database.ProviderName == "Microsoft.EntityFrameworkCore.Sqlite")
            return await _context.Students.SingleOrDefaultAsync(
                student => student.Id == studentId && student.GymId == gymId);

        if (_context.Database.ProviderName != "Npgsql.EntityFrameworkCore.PostgreSQL")
            throw new NotSupportedException("Provider de credenciais físicas não suportado.");

        // SQLite above supports functional fixtures only; concurrency is
        // guaranteed by this PostgreSQL row lock, held until commit.
        try
        {
            var rows = await _context.Students.FromSqlInterpolated(
                    $"SELECT * FROM \"Students\" WHERE \"Id\" = {studentId} AND \"GymId\" = {gymId} FOR UPDATE NOWAIT")
                .AsTracking().ToListAsync();
            return rows.SingleOrDefault();
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            throw new PhysicalAccessCredentialContentionException(ex);
        }
        catch (InvalidOperationException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.LockNotAvailable })
        {
            throw new PhysicalAccessCredentialContentionException(ex);
        }
    }

    public Task<Guid?> GetStudentIdForCredentialAsync(Guid credentialId, Guid gymId) =>
        _context.PhysicalAccessCredentials.AsNoTracking()
            .Where(credential => credential.Id == credentialId && credential.GymId == gymId)
            .Select(credential => (Guid?)credential.StudentId)
            .SingleOrDefaultAsync();

    public async Task<PhysicalAccessCredential?>
        GetByExternalIdentifierAsync(
            Guid gymId,
            string providerKey,
            PhysicalAccessCredentialType type,
            string externalIdentifier)
    {
        return await _context.PhysicalAccessCredentials
            .Include(credential => credential.Student)
                .ThenInclude(student => student.User)
            .FirstOrDefaultAsync(credential =>
                credential.GymId == gymId &&
                credential.Student.GymId == gymId &&
                credential.ProviderKey == providerKey &&
                credential.Type == type &&
                credential.ExternalIdentifier ==
                    externalIdentifier);
    }

    public async Task<PhysicalAccessCredential?>
        GetByIdAsync(
            Guid credentialId,
            Guid gymId)
    {
        return await _context.PhysicalAccessCredentials
            .Include(credential => credential.Student)
                .ThenInclude(student => student.User)
            .FirstOrDefaultAsync(credential =>
                credential.Id == credentialId &&
                credential.GymId == gymId &&
                credential.Student.GymId == gymId);
    }

    public async Task<List<PhysicalAccessCredential>>
        GetByStudentAsync(
            Guid studentId,
            Guid gymId)
    {
        return await _context.PhysicalAccessCredentials
            .AsNoTracking()
            .Include(credential => credential.Student)
                .ThenInclude(student => student.User)
            .Where(credential =>
                credential.StudentId == studentId &&
                credential.GymId == gymId &&
                credential.Student.GymId == gymId)
            .OrderBy(credential => credential.ProviderKey)
            .ThenBy(credential => credential.Type)
            .ToListAsync();
    }

    public async Task AddAsync(
        PhysicalAccessCredential credential)
    {
        await _context.PhysicalAccessCredentials
            .AddAsync(credential);

        await _context.SaveChangesAsync();
    }

    public async Task UpdateAsync(
        PhysicalAccessCredential credential)
    {
        // Update the credential row only. Student may have been loaded with
        // AsNoTracking by the issuance flow; attaching its graph here can
        // conflict with the already tracked student in this request.
        _context.Entry(credential).State = EntityState.Modified;

        await _context.SaveChangesAsync();
    }
}
