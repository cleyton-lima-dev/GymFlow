namespace GymFlow.Domain.Enums;

public enum PhysicalAccessCredentialAuditAction
{
    Create = 1,
    IssuePin = 2,
    ReplacePin = 3,
    Activate = 4,
    Deactivate = 5,
    ReplaceBiometricSource = 6,
    ReplaceBiometricTarget = 7
}
