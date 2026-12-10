using GymFlow.Application.DTOs.PhysicalAccess;
using GymFlow.Application.Interfaces.Repositories;
using GymFlow.Application.Exceptions;
using GymFlow.Application.Interfaces.Persistence;
using GymFlow.Application.Interfaces.Security;
using GymFlow.Application.Validation;
using GymFlow.Domain.Entities;
using GymFlow.Domain.Enums;
using System.Security.Cryptography;
using System.Globalization;

namespace GymFlow.Application.Services;

public partial class PhysicalAccessCredentialService
{
    private readonly IPhysicalAccessCredentialRepository
        _credentialRepository;

    private readonly IStudentRepository
        _studentRepository;

    private readonly IPhysicalAccessPinProtector _pinProtector;
    private readonly IPhysicalAccessCredentialAuditRepository _auditRepository;
    private readonly IApplicationTransaction _transaction;

    public const string PinProviderKey = "toletus-litenet2";

    public PhysicalAccessCredentialService(
        IPhysicalAccessCredentialRepository credentialRepository,
        IStudentRepository studentRepository,
        IPhysicalAccessPinProtector pinProtector,
        IPhysicalAccessCredentialAuditRepository auditRepository,
        IApplicationTransaction transaction)
    {
        _credentialRepository = credentialRepository;
        _studentRepository = studentRepository;
        _pinProtector = pinProtector;
        _auditRepository = auditRepository;
        _transaction = transaction;
    }

    public async Task<PhysicalAccessCredentialResponse?> CreateAsync(
        Guid gymId,
        CreatePhysicalAccessCredentialRequest request,
        Guid actorUserId,
        string? reason = null)
    {
        if (request.StudentId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.ProviderKey) ||
            string.IsNullOrWhiteSpace(request.ExternalIdentifier) ||
            !Enum.IsDefined(request.Type) ||
            request.Type == PhysicalAccessCredentialType.PinExternalId)
        {
            return null;
        }

        var providerKey =
            request.ProviderKey.Trim();

        var externalIdentifier =
            request.ExternalIdentifier.Trim();

        PersistenceTextPolicy.ValidateMaxLength(
            providerKey,
            PersistenceTextPolicy
                .PhysicalAccessProviderKeyMaxLength,
            "O identificador do provedor");

        PersistenceTextPolicy.ValidateMaxLength(
            externalIdentifier,
            PersistenceTextPolicy
                .PhysicalAccessExternalIdentifierMaxLength,
            "O identificador externo");

        ValidateActorAndReason(actorUserId, reason);
        PhysicalAccessCredentialResponse? response = null;
        await _transaction.ExecuteAsync(async () =>
        {
            var student = await _credentialRepository.LockStudentNowaitAsync(request.StudentId, gymId);
            if (student is null || student.ArchivedAt is not null)
                return;

            var existing = await _credentialRepository.GetByExternalIdentifierAsync(
                gymId, providerKey, request.Type, externalIdentifier);
            if (existing is not null)
                return;

            var credential = new PhysicalAccessCredential
            {
                Id = Guid.NewGuid(), GymId = gymId, StudentId = student.Id,
                Type = request.Type, ProviderKey = providerKey,
                ExternalIdentifier = externalIdentifier, IsActive = true,
                CreatedAt = DateTime.UtcNow, Student = student
            };
            await _auditRepository.StageAsync(NewAudit(gymId, actorUserId,
                student.Id, credential.Id, PhysicalAccessCredentialAuditAction.Create,
                reason, "{}", State(true)));
            await _credentialRepository.AddAsync(credential);
            response = ToResponse(credential);
        });
        return response;
    }

    public async Task<IssuedPhysicalAccessPinResponse?> IssuePinAsync(
        Guid gymId,
        Guid studentId,
        Guid actorUserId,
        string? reason = null)
    {
        if (gymId == Guid.Empty || studentId == Guid.Empty)
            return null;

        ValidateActorAndReason(actorUserId, reason);
        IssuedPhysicalAccessPinResponse? result = null;
        await _transaction.ExecuteAsync(async () =>
        {
        var student = await _credentialRepository.LockStudentNowaitAsync(studentId, gymId);
        if (student is null || !student.IsActive || student.ArchivedAt is not null)
            return;

        var pins = (await _credentialRepository.GetByStudentAsync(studentId, gymId))
            .Where(credential => credential.Type == PhysicalAccessCredentialType.PinExternalId)
            .ToList();

        // Multiple historical PIN rows have ambiguous revocation semantics.
        if (pins.Count > 1)
            return;

        var existing = pins.SingleOrDefault();

        var start = RandomNumberGenerator.GetInt32(10000);
        int step;
        do
        {
            step = RandomNumberGenerator.GetInt32(1, 10000);
        }
        while (step % 2 == 0 || step % 5 == 0);

        // The coprime step visits every four-digit value exactly once.
        for (var attempt = 0; attempt < 10000; attempt++)
        {
            var pin = ((start + attempt * step) % 10000)
                .ToString("D4", CultureInfo.InvariantCulture);
            var lookupHash = _pinProtector.ComputeLookupHash(gymId, pin);
            var collision = await _credentialRepository.GetByExternalIdentifierAsync(
                gymId, PinProviderKey, PhysicalAccessCredentialType.PinExternalId,
                lookupHash);

            if (collision is not null)
                continue;

            var wasExisting = existing is not null;
            var previousState = wasExisting ? State(existing!.IsActive) : "{}";
            if (existing is null)
            {
                existing = new PhysicalAccessCredential
                {
                    Id = Guid.NewGuid(),
                    GymId = gymId,
                    StudentId = studentId,
                    Type = PhysicalAccessCredentialType.PinExternalId,
                    ProviderKey = PinProviderKey,
                    ExternalIdentifier = lookupHash,
                    IsActive = true,
                    CreatedAt = DateTime.UtcNow,
                    Student = student
                };
            }
            else
            {
                if (existing.ExternalIdentifier == lookupHash)
                    continue;

                existing.ProviderKey = PinProviderKey;
                existing.ExternalIdentifier = lookupHash;
                existing.IsActive = true;
                existing.UpdatedAt = DateTime.UtcNow;
            }
            await _auditRepository.StageAsync(NewAudit(gymId, actorUserId,
                studentId, existing.Id,
                wasExisting ? PhysicalAccessCredentialAuditAction.ReplacePin
                    : PhysicalAccessCredentialAuditAction.IssuePin,
                reason, previousState, State(true)));
            if (wasExisting)
                await _credentialRepository.UpdateAsync(existing);
            else
                await _credentialRepository.AddAsync(existing);
            result = new IssuedPhysicalAccessPinResponse(ToResponse(existing), pin);
            return;
        }
        });
        // A PIN is revealed only after ExecuteAsync has committed successfully.
        return result;
    }

    public async Task<List<PhysicalAccessCredentialResponse>>
        ListByStudentAsync(
            Guid gymId,
            Guid studentId)
    {
        var student =
            await _studentRepository
                .GetByIdAndGymIdAsync(
                    studentId,
                    gymId);

        if (student is null)
        {
            return [];
        }

        var credentials =
            await _credentialRepository
                .GetByStudentWithRevisionAsync(
                    studentId,
                    gymId);

        return credentials
            .Select(row =>
            {
                var response = ToResponse(row.Credential);
                if (row.Credential.Type == PhysicalAccessCredentialType.BiometricExternalId)
                {
                    response.Revision = row.Revision;
                    response.IsSuperseded = row.IsSuperseded;
                }
                return response;
            })
            .ToList();
    }

    public async Task<bool> UpdateStatusAsync(
        Guid gymId,
        Guid credentialId,
        bool isActive,
        Guid actorUserId,
        string? reason = null)
    {
        ValidateActorAndReason(actorUserId, reason);
        var found = false;
        await _transaction.ExecuteAsync(async () =>
        {
            // This preliminary read locates the student; all state decisions
            // happen after the student row has been locked and revalidated.
            var studentId = await _credentialRepository.GetStudentIdForCredentialAsync(
                credentialId, gymId);
            if (studentId is null)
                return;
            var student = await _credentialRepository.LockStudentNowaitAsync(studentId.Value, gymId);
            if (student is null)
                return;
            var credential = await _credentialRepository.GetByIdAsync(credentialId, gymId);
            if (credential is null || credential.StudentId != student.Id)
                return;
            found = true;
            if (isActive && credential.Type == PhysicalAccessCredentialType.BiometricExternalId &&
                await _auditRepository.IsSupersededAsync(gymId, credential.Id))
                throw new BiometricReplacementConflictException("CREDENTIAL_SUPERSEDED");
            if (credential.IsActive == isActive)
                return;
            var previousState = State(credential.IsActive);
            credential.IsActive = isActive;
            credential.UpdatedAt = DateTime.UtcNow;
            await _auditRepository.StageAsync(NewAudit(gymId, actorUserId,
                student.Id, credential.Id,
                isActive ? PhysicalAccessCredentialAuditAction.Activate
                    : PhysicalAccessCredentialAuditAction.Deactivate,
                reason, previousState, State(isActive)));
            await _credentialRepository.UpdateAsync(credential);
        });
        return found;
    }

    private static string State(bool isActive) => isActive ? "{\"isActive\":true}" : "{\"isActive\":false}";

    private static void ValidateActorAndReason(Guid actorUserId, string? reason)
    {
        if (actorUserId == Guid.Empty)
            throw new ArgumentException("Administrador inválido.");
        // Only fixed operational codes may be persisted; arbitrary identifiers,
        // PINs, hashes and free text are not accepted as an audit reason.
        if (reason is not null && reason is not (
            "InitialEnrollment" or "AdministrativeCorrection" or
            "CredentialReplacement" or "LostCredential" or
            "SecurityRevocation"))
            throw new ArgumentException("Motivo inválido.");
    }

    private static PhysicalAccessCredentialAuditLog NewAudit(
        Guid gymId, Guid actorUserId, Guid studentId, Guid credentialId,
        PhysicalAccessCredentialAuditAction action, string? reason,
        string previous, string current) => new()
    {
        Id = Guid.NewGuid(), GymId = gymId, ActorUserId = actorUserId,
        StudentId = studentId, CredentialId = credentialId, Action = action,
        OccurredAt = DateTime.UtcNow, Reason = reason,
        PreviousValues = previous, NewValues = current
    };

    private static PhysicalAccessCredentialResponse ToResponse(
        PhysicalAccessCredential credential)
    {
        return new PhysicalAccessCredentialResponse
        {
            Id = credential.Id,
            StudentId = credential.StudentId,
            Type = credential.Type,
            ProviderKey = credential.ProviderKey,
            ExternalIdentifier =
                credential.Type == PhysicalAccessCredentialType.PinExternalId
                    ? string.Empty
                    : credential.ExternalIdentifier,
            IsActive = credential.IsActive,
            CreatedAt = credential.CreatedAt,
            UpdatedAt = credential.UpdatedAt
        };
    }
}
