using GymFlow.Domain.Entities;
using GymFlow.Domain.Enums;

namespace GymFlow.Application.Interfaces.Repositories;

public interface IPhysicalAccessCredentialRepository
{
    Task<bool> IsActiveAdminAsync(Guid gymId, Guid actorUserId);

    Task<List<CredentialWithRevision>> GetByStudentWithRevisionAsync(Guid studentId, Guid gymId);

    Task<Student?> LockStudentNowaitAsync(Guid studentId, Guid gymId);

    Task<Guid?> GetStudentIdForCredentialAsync(Guid credentialId, Guid gymId);

    Task<PhysicalAccessCredential?> GetByExternalIdentifierAsync(
        Guid gymId,
        string providerKey,
        PhysicalAccessCredentialType type,
        string externalIdentifier);

    Task<PhysicalAccessCredential?> GetByIdAsync(
        Guid credentialId,
        Guid gymId);

    Task<List<PhysicalAccessCredential>> GetByStudentAsync(
        Guid studentId,
        Guid gymId);

    Task AddAsync(PhysicalAccessCredential credential);

    Task UpdateAsync(PhysicalAccessCredential credential);
}

public sealed record CredentialWithRevision(PhysicalAccessCredential Credential, long Revision, bool IsSuperseded);
