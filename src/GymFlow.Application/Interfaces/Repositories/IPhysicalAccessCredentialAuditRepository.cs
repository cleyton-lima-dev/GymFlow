using GymFlow.Domain.Entities;

namespace GymFlow.Application.Interfaces.Repositories;

public interface IPhysicalAccessCredentialAuditRepository
{
    Task StageAsync(PhysicalAccessCredentialAuditLog auditLog);
}
