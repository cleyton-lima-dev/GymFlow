using GymFlow.Application.Interfaces.Repositories;
using GymFlow.Application.Interfaces.Time;
using GymFlow.Domain.Enums;
using GymFlow.Application.DTOs.Charges;
using System.Text.Json;
using GymFlow.Domain.Entities;


namespace GymFlow.Application.Services;

public class ChargeService
{
    private readonly IChargeRepository _chargeRepository;
    private readonly IGymTimeZoneProvider _gymTimeZoneProvider;
    private readonly IFinancialAuditRepository _financialAuditRepository;

    public ChargeService(
    IChargeRepository chargeRepository,
    IGymTimeZoneProvider gymTimeZoneProvider,
    IFinancialAuditRepository financialAuditRepository)
    {
        _chargeRepository = chargeRepository;
        _gymTimeZoneProvider = gymTimeZoneProvider;
        _financialAuditRepository = financialAuditRepository;
    }

    public async Task<List<ChargeResponse>> ListAsync(Guid gymId, DateOnly? paidMonth = null)
    {
        var timeZone = _gymTimeZoneProvider.GetTimeZone(gymId);
        var charges = paidMonth.HasValue
            ? await _chargeRepository.GetPaidByGymAndPeriodAsync(
                gymId,
                TimeZoneInfo.ConvertTimeToUtc(
                    paidMonth.Value.ToDateTime(TimeOnly.MinValue), timeZone),
                TimeZoneInfo.ConvertTimeToUtc(
                    paidMonth.Value.AddMonths(1).ToDateTime(TimeOnly.MinValue), timeZone))
            : await _chargeRepository.GetByGymAsync(gymId);
        var now = DateTime.UtcNow;

        var today = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeFromUtc(now, timeZone));

        return charges
            .Select(charge => new ChargeResponse
            {
                Id = charge.Id,
                EnrollmentId = charge.EnrollmentId,
                StudentId = charge.Enrollment.StudentId,
                StudentName = charge.Enrollment.Student.Name,
                PlanName = charge.Enrollment.PlanName,
                Amount = charge.Amount,
                DiscountAmount = charge.DiscountAmount,
                PaidAmount = charge.PaidAmount,
                PaymentMethod = charge.PaymentMethod,
                DueDate = charge.DueDate,
                Status = GetEffectiveStatus(
                        charge.Status,
                        charge.VerificationStatus,
                        charge.DueDate,
                        today),
                Origin = charge.Origin,
                PaymentOrigin = charge.PaymentOrigin,
                VerificationStatus = charge.VerificationStatus,
                PaidAt = charge.PaidAt,
                CreatedAt = charge.CreatedAt,
                UpdatedAt = charge.UpdatedAt
            })
            .ToList();
    }

    public async Task<bool> ConfirmPaymentAsync(
    Guid gymId,
    Guid actorUserId,
    Guid chargeId,
    PaymentDetailsRequest request)
    {
        var charge = await _chargeRepository
            .GetByIdAsync(chargeId, gymId);

        if (charge is null ||
            charge.Status == ChargeStatus.Paid ||
            charge.Status == ChargeStatus.Cancelled ||
            charge.VerificationStatus == ChargeVerificationStatus.Unverified)
        {
            return false;
        }

        if (request.PaidAmount <= 0m ||
            request.DiscountAmount < 0m ||
            request.PaidAmount + request.DiscountAmount != charge.Amount ||
            !Enum.IsDefined(request.PaymentMethod) ||
            request.PaidAt == default)
        {
            return false;
        }

        var paidAtUtc = request.PaidAt.UtcDateTime;

        var previousValues = JsonSerializer.Serialize(new
        {
            Status = charge.Status.ToString(),
            charge.Amount,
            charge.DiscountAmount,
            charge.PaidAmount,
            PaymentMethod = charge.PaymentMethod?.ToString(),
            charge.PaidAt
        });

        var now = DateTime.UtcNow;

        charge.Status = ChargeStatus.Paid;
        charge.DiscountAmount = request.DiscountAmount;
        charge.PaidAmount = request.PaidAmount;
        charge.PaymentMethod = request.PaymentMethod;
        charge.PaymentOrigin = PaymentOrigin.Avelri;
        charge.VerificationStatus = ChargeVerificationStatus.Verified;
        charge.PaidAt = paidAtUtc;
        charge.UpdatedAt = now;

        var timeZone = _gymTimeZoneProvider.GetTimeZone(gymId);

        var today = DateOnly.FromDateTime(
            TimeZoneInfo.ConvertTimeFromUtc(now, timeZone));

        charge.Enrollment.Status = charge.Enrollment.EndDate <= today
            ? EnrollmentStatus.Expired
            : EnrollmentStatus.Active;
        charge.Enrollment.UpdatedAt = PostgresConcurrencyTimestamp.Next(
            now,
            charge.Enrollment.UpdatedAt);

        var student = charge.Enrollment.Student;

        var isValidToday =
            charge.Enrollment.StartDate <= today &&
            charge.Enrollment.EndDate > today;

        if (student.ArchivedAt is null && isValidToday &&
            student.InactivationReason ==
                StudentInactivationReason.NoValidEnrollment)
        {
            student.NoValidEnrollmentSince = null;
            student.InactivationReason = null;
            student.InactivatedAt = null;
            student.UpdatedAt = now;
        }

        var newValues = JsonSerializer.Serialize(new
        {
            Status = charge.Status.ToString(),
            charge.Amount,
            charge.DiscountAmount,
            charge.PaidAmount,
            PaymentMethod = charge.PaymentMethod?.ToString(),
            charge.PaidAt
        });

        var auditLog = new FinancialAuditLog
        {
            Id = Guid.NewGuid(),
            GymId = gymId,
            ActorUserId = actorUserId,
            EntityType = nameof(Charge),
            EntityId = charge.Id,
            Action = FinancialAuditAction.PaymentConfirmed,
            PreviousValues = previousValues,
            NewValues = newValues,
            OccurredAt = now
        };

        await _financialAuditRepository.StageAsync(auditLog);

        await _chargeRepository.UpdateAsync(charge);

        return true;
    }

    private static ChargeStatus GetEffectiveStatus(
    ChargeStatus status,
    ChargeVerificationStatus verificationStatus,
    DateOnly dueDate,
    DateOnly today)
    {
        if (verificationStatus == ChargeVerificationStatus.Verified &&
            status == ChargeStatus.Pending &&
            dueDate < today)
        {
            return ChargeStatus.Overdue;
        }

        return status;
    }
}
