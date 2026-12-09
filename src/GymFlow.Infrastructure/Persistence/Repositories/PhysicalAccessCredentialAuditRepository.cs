using GymFlow.Application.Interfaces.Repositories;
using GymFlow.Domain.Entities;
using GymFlow.Infrastructure.Data;

namespace GymFlow.Infrastructure.Persistence.Repositories;

public sealed class PhysicalAccessCredentialAuditRepository : IPhysicalAccessCredentialAuditRepository
{
    private readonly AppDbContext _context;

    public PhysicalAccessCredentialAuditRepository(AppDbContext context) => _context = context;

    public async Task StageAsync(PhysicalAccessCredentialAuditLog auditLog) =>
        await _context.PhysicalAccessCredentialAuditLogs.AddAsync(auditLog);
}
