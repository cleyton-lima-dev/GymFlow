using GymFlow.Domain.Entities;

namespace GymFlow.Application.Interfaces.Repositories;

public interface IPhysicalAccessCredentialAuditRepository
{
    Task StageAsync(PhysicalAccessCredentialAuditLog auditLog);

    Task<long> GetRevisionAsync(Guid gymId, Guid credentialId);

    Task<bool> IsSupersededAsync(Guid gymId, Guid credentialId);

    Task<List<PhysicalAccessCredentialAuditLog>> GetReplacementEventsAsync(Guid gymId, Guid studentId);
}
