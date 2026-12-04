namespace GymFlow.Domain.Entities;

public sealed class StudentAccessRecovery
{
    public Guid Id { get; set; }
    public Guid GymId { get; set; }
    public Guid StudentId { get; set; }
    public Guid UserId { get; set; }
    public Guid IssuedByAdminId { get; set; }
    public string TokenHash { get; set; } = string.Empty;
    public DateTime IssuedAt { get; set; }
    public DateTime ExpiresAt { get; set; }
    public DateTime? RevokedAt { get; set; }
    public DateTime? ConsumedAt { get; set; }
}
