using GymFlow.Domain.Enums;

namespace GymFlow.Application.DTOs.Charges;

public class ChargeResponse
{
    public Guid Id { get; set; }

    public Guid EnrollmentId { get; set; }

    public Guid StudentId { get; set; }

    public string StudentName { get; set; } = string.Empty;

    public string PlanName { get; set; } = string.Empty;

    public decimal Amount { get; set; }

    public decimal DiscountAmount { get; set; }

    public decimal? PaidAmount { get; set; }

    public PaymentMethod? PaymentMethod { get; set; }

    public DateOnly DueDate { get; set; }

    public ChargeStatus Status { get; set; }

    public ChargeOrigin Origin { get; set; }

    public PaymentOrigin PaymentOrigin { get; set; }

    public ChargeVerificationStatus VerificationStatus { get; set; }

    public DateTime? PaidAt { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? UpdatedAt { get; set; }
}
