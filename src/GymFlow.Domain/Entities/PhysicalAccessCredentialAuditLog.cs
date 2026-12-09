using GymFlow.Domain.Enums;

namespace GymFlow.Domain.Entities;

public class PhysicalAccessCredentialAuditLog
{
    public Guid Id { get; set; }
    public Guid GymId { get; set; }
    public Guid ActorUserId { get; set; }
    public Guid StudentId { get; set; }
    public Guid CredentialId { get; set; }
    public PhysicalAccessCredentialAuditAction Action { get; set; }
    public DateTime OccurredAt { get; set; }
    public string? Reason { get; set; }
    public string PreviousValues { get; set; } = "{}";
    public string NewValues { get; set; } = "{}";
}
