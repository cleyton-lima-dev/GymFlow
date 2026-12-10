using GymFlow.Application.Interfaces.Repositories;
using GymFlow.Domain.Entities;
using GymFlow.Domain.Enums;
using GymFlow.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace GymFlow.Infrastructure.Persistence.Repositories;

public sealed class PhysicalAccessCredentialAuditRepository : IPhysicalAccessCredentialAuditRepository
{
    private readonly AppDbContext _context;

    public PhysicalAccessCredentialAuditRepository(AppDbContext context) => _context = context;

    public async Task StageAsync(PhysicalAccessCredentialAuditLog auditLog) =>
        await _context.PhysicalAccessCredentialAuditLogs.AddAsync(auditLog);

    // Every current action changes state or creates/replaces a credential. The
    // explicit list keeps future informational actions out of the revision.
    internal static readonly PhysicalAccessCredentialAuditAction[] RevisionActions =
    [
        PhysicalAccessCredentialAuditAction.Create, PhysicalAccessCredentialAuditAction.Activate,
        PhysicalAccessCredentialAuditAction.Deactivate, PhysicalAccessCredentialAuditAction.ReplaceBiometricSource,
        PhysicalAccessCredentialAuditAction.ReplaceBiometricTarget
    ];

    public Task<long> GetRevisionAsync(Guid gymId, Guid credentialId) =>
        _context.PhysicalAccessCredentialAuditLogs.LongCountAsync(audit =>
            audit.GymId == gymId && audit.CredentialId == credentialId && RevisionActions.Contains(audit.Action));

    public Task<bool> IsSupersededAsync(Guid gymId, Guid credentialId) =>
        _context.PhysicalAccessCredentialAuditLogs.AnyAsync(audit =>
            audit.GymId == gymId && audit.CredentialId == credentialId &&
            audit.Action == PhysicalAccessCredentialAuditAction.ReplaceBiometricSource);

    public Task<List<PhysicalAccessCredentialAuditLog>> GetReplacementEventsAsync(Guid gymId, Guid studentId) =>
        _context.PhysicalAccessCredentialAuditLogs.AsNoTracking().Where(audit =>
            audit.GymId == gymId && audit.StudentId == studentId &&
            (audit.Action == PhysicalAccessCredentialAuditAction.ReplaceBiometricSource ||
             audit.Action == PhysicalAccessCredentialAuditAction.ReplaceBiometricTarget)).ToListAsync();
}
