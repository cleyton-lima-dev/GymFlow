using GymFlow.Application.DTOs.Enrollments;
using GymFlow.Application.Interfaces.Repositories;
using GymFlow.Application.Interfaces.Time;
using GymFlow.Domain.Entities;
using GymFlow.Domain.Enums;
using GymFlow.Application.DTOs.Students;
using System.Text.Json;
using GymFlow.Application.Interfaces.Security;
using GymFlow.Application.Interfaces.Persistence;

namespace GymFlow.Application.Services;

public class EnrollmentService
{
    private readonly IEnrollmentRepository _enrollmentRepository;
    private readonly IStudentRepository _studentRepository;
    private readonly IPlanRepository _planRepository;
    private readonly IGymTimeZoneProvider _gymTimeZoneProvider;
    private readonly IChargeRepository _chargeRepository;
    private readonly IFinancialAuditRepository _financialAuditRepository;
    private readonly IGymErpPolicy _erpPolicy;
    private readonly IApplicationTransaction _transaction;

    public EnrollmentService(
    IEnrollmentRepository enrollmentRepository,
    IStudentRepository studentRepository,
    IPlanRepository planRepository,
    IChargeRepository chargeRepository,
    IGymTimeZoneProvider gymTimeZoneProvider,
    IFinancialAuditRepository financialAuditRepository,
    IGymErpPolicy erpPolicy,
    IApplicationTransaction transaction)
    {
        _enrollmentRepository = enrollmentRepository;
        _studentRepository = studentRepository;
        _planRepository = planRepository;
        _chargeRepository = chargeRepository;
        _gymTimeZoneProvider = gymTimeZoneProvider;
        _financialAuditRepository = financialAuditRepository;
        _erpPolicy = erpPolicy;
        _transaction = transaction;
    }

    public async Task<EnrollmentResponse?> CreateAsync(
    Guid gymId,
    Guid actorUserId,
    CreateEnrollmentRequest request)
    {
        if (request.StudentId == Guid.Empty ||
            request.PlanId == Guid.Empty ||
            request.StartDate == default)
        {
            return null;
        }

        var student = await _studentRepository
            .GetByIdAndGymIdAsync(request.StudentId, gymId);

        if (student is null ||
            student.ArchivedAt is not null)
        {
            return null;
        }

        var plan = await _planRepository
            .GetByIdAsync(request.PlanId, gymId);

        if (plan is null || !plan.IsActive)
            return null;

        var payment = request.Payment;

        if (payment is null ||
            payment.PaidAmount <= 0m ||
            payment.DiscountAmount < 0m ||
            payment.PaidAmount + payment.DiscountAmount != plan.Price ||
            !Enum.IsDefined(payment.PaymentMethod) ||
            payment.PaidAt == default)
        {
            return null;
        }

        var paidAtUtc = payment.PaidAt.UtcDateTime;

        var today = GetToday(gymId);

        var endDate =
            request.StartDate.AddMonths(
            plan.DurationMonths);

        var hasOverlappingEnrollment =
            await _enrollmentRepository
                .HasOverlappingEnrollmentAsync(
                    request.StudentId,
                    gymId,
                    request.StartDate,
                    endDate);

        if (hasOverlappingEnrollment)
            return null;

        var enrollment = new Enrollment
        {
            Id = Guid.NewGuid(),
            StudentId = student.Id,
            PlanId = plan.Id,
            StartDate = request.StartDate,
            EndDate = endDate,

            Status = EnrollmentStatus.Active,

            PlanName = plan.Name,
            PlanPrice = plan.Price,
            PlanDurationMonths = plan.DurationMonths,
            PlanBillingCycle = plan.BillingCycle,

            CreatedAt = DateTime.UtcNow,

            Student = student,
            Plan = plan
        };

        var now = DateTime.UtcNow;

        var charge = new Charge
        {
            Id = Guid.NewGuid(),
            EnrollmentId = enrollment.Id,
            Amount = enrollment.PlanPrice,
            DueDate = enrollment.StartDate,
            Status = ChargeStatus.Pending,
            CreatedAt = now
        };

        var previousValues = JsonSerializer.Serialize(new
        {
            Status = charge.Status.ToString(),
            charge.Amount,
            charge.DiscountAmount,
            charge.PaidAmount,
            PaymentMethod = charge.PaymentMethod?.ToString(),
            charge.PaidAt
        });

        charge.Status = ChargeStatus.Paid;
        charge.DiscountAmount = payment.DiscountAmount;
        charge.PaidAmount = payment.PaidAmount;
        charge.PaymentMethod = payment.PaymentMethod;
        charge.PaidAt = paidAtUtc;
        charge.UpdatedAt = now;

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

        enrollment.Charge = charge;

        // Repository saves share this transaction. Financial writes are not
        // committed until the student update also succeeds. Never retry payments.
        await _transaction.ExecuteAsync(async () =>
        {
            await _financialAuditRepository.StageAsync(auditLog);
            await _enrollmentRepository.AddAsync(enrollment);

            var isValidToday =
                enrollment.Status == EnrollmentStatus.Active &&
                enrollment.StartDate <= today &&
                enrollment.EndDate > today;

            if (isValidToday)
            {
                if (student.NoValidEnrollmentSince is not null)
                {
                    student.NoValidEnrollmentSince = null;
                }

                if (student.InactivationReason ==
                    StudentInactivationReason.NoValidEnrollment)
                {
                    student.InactivationReason = null;
                    student.InactivatedAt = null;
                }
            }

            // Always check the student's concurrency tokens, even for future enrollments
            // or an already active student. The transaction rolls back all financial writes
            // if archival won; UpdatedAt also prevents a stale lifecycle pass winning later.
            // Advance by at least PostgreSQL's microsecond precision.
            student.UpdatedAt = student.UpdatedAt is { } previous && now.Ticks / 10 <= previous.Ticks / 10
                ? previous.AddTicks(10)
                : now;
            await _studentRepository.SaveChangesAsync();
        });

        return ToResponse(
            enrollment,
            GetEffectiveStatus(
                enrollment,
                GetToday(gymId)));
    }

    public async Task<bool> CancelAsync(
    Guid gymId,
    Guid actorUserId,
    Guid enrollmentId)
    {
        var enrollment = await _enrollmentRepository
            .GetByIdAsync(enrollmentId, gymId);

        if (enrollment is null)
            return false;

        var today = GetToday(gymId);

        var effectiveStatus =
            GetEffectiveStatus(enrollment, today);

        if (effectiveStatus != EnrollmentStatus.Active &&
            effectiveStatus != EnrollmentStatus.PendingPayment)
        {
            return false;
        }

        var now = DateTime.UtcNow;

        var previousEnrollmentValues = JsonSerializer.Serialize(new
        {
            Status = enrollment.Status.ToString(),
            enrollment.CancellationDate
        });

        var newEnrollmentValues = JsonSerializer.Serialize(new
        {
            Status = EnrollmentStatus.Cancelled.ToString(),
            CancellationDate = today
        });

        var enrollmentAuditLog = new FinancialAuditLog
        {
            Id = Guid.NewGuid(),
            GymId = gymId,
            ActorUserId = actorUserId,
            EntityType = nameof(Enrollment),
            EntityId = enrollment.Id,
            Action = FinancialAuditAction.Cancel,
            PreviousValues = previousEnrollmentValues,
            NewValues = newEnrollmentValues,
            OccurredAt = now
        };

        FinancialAuditLog? chargeAuditLog = null;
        if (effectiveStatus == EnrollmentStatus.PendingPayment &&
            enrollment.Charge is not null &&
            (enrollment.Charge.Status == ChargeStatus.Pending ||
             enrollment.Charge.Status == ChargeStatus.Overdue))
        {
            var previousChargeValues = JsonSerializer.Serialize(new
            {
                Status = enrollment.Charge.Status.ToString(),
                enrollment.Charge.Amount,
                enrollment.Charge.PaidAt
            });

            chargeAuditLog = new FinancialAuditLog
            {
                Id = Guid.NewGuid(),
                GymId = gymId,
                ActorUserId = actorUserId,
                EntityType = "Charge",
                EntityId = enrollment.Charge.Id,
                Action = FinancialAuditAction.ChargeCancelled,
                PreviousValues = previousChargeValues,
                NewValues = JsonSerializer.Serialize(new
                {
                    Status = ChargeStatus.Cancelled.ToString(),
                    enrollment.Charge.Amount,
                    enrollment.Charge.PaidAt
                }),
                OccurredAt = now
            };
        }

        enrollment.Status = EnrollmentStatus.Cancelled;
        enrollment.CancellationDate = today;
        enrollment.UpdatedAt = PostgresConcurrencyTimestamp.Next(
            now,
            enrollment.UpdatedAt);

        await _transaction.ExecuteAsync(async () =>
        {
            if (chargeAuditLog is not null)
            {
                enrollment.Charge!.Status = ChargeStatus.Cancelled;
                enrollment.Charge.UpdatedAt = now;
                await _financialAuditRepository.StageAsync(chargeAuditLog);
            }

            await _financialAuditRepository.StageAsync(enrollmentAuditLog);
            await _enrollmentRepository.UpdateAsync(enrollment);
        });

        return true;
    }

    public async Task<EnrollmentResponse?> RenewAsync(
    Guid gymId,
    Guid enrollmentId,
    RenewEnrollmentRequest request)
    {
        if (request.PlanId == Guid.Empty)
            return null;

        var currentEnrollment = await _enrollmentRepository
            .GetByIdAsync(enrollmentId, gymId);

        if (currentEnrollment is null ||
            currentEnrollment.Student.ArchivedAt is not null)
        {
            return null;
        }

        var plan = await _planRepository
            .GetByIdAsync(request.PlanId, gymId);

        if (plan is null || !plan.IsActive)
            return null;

        var today = GetToday(gymId);

        var currentStatus =
            GetEffectiveStatus(currentEnrollment, today);

        var startDate =
            currentStatus == EnrollmentStatus.Active
                ? currentEnrollment.EndDate
                : today;

        var endDate =
            startDate.AddMonths(plan.DurationMonths);

        var hasOverlappingEnrollment =
            await _enrollmentRepository
                .HasOverlappingEnrollmentAsync(
                    currentEnrollment.StudentId,
                    gymId,
                    startDate,
                    endDate);

        if (hasOverlappingEnrollment)
            return null;

        var renewedEnrollment = new Enrollment
        {
            Id = Guid.NewGuid(),

            StudentId = currentEnrollment.StudentId,
            PlanId = plan.Id,

            StartDate = startDate,
            EndDate = endDate,

            Status = EnrollmentStatus.PendingPayment,

            PlanName = plan.Name,
            PlanPrice = plan.Price,
            PlanDurationMonths = plan.DurationMonths,
            PlanBillingCycle = plan.BillingCycle,

            CreatedAt = DateTime.UtcNow,

            Student = currentEnrollment.Student,
            Plan = plan
        };

        renewedEnrollment.Charge = new Charge
        {
            Id = Guid.NewGuid(),
            EnrollmentId = renewedEnrollment.Id,
            Amount = renewedEnrollment.PlanPrice,
            DueDate = renewedEnrollment.StartDate,
            Status = ChargeStatus.Pending,
            CreatedAt = DateTime.UtcNow
        };

        await _enrollmentRepository
            .AddAsync(renewedEnrollment);

        var student = currentEnrollment.Student;

        var isValidToday =
            renewedEnrollment.Status == EnrollmentStatus.Active &&
            renewedEnrollment.StartDate <= today &&
            renewedEnrollment.EndDate > today;

        if (isValidToday)
        {
            var studentChanged = false;

            if (student.NoValidEnrollmentSince is not null)
            {
                student.NoValidEnrollmentSince = null;
                studentChanged = true;
            }

            if (student.InactivationReason ==
                StudentInactivationReason.NoValidEnrollment)
            {
                var now = DateTime.UtcNow;
                student.InactivationReason = null;
                student.InactivatedAt = null;
                student.UpdatedAt = now;

                studentChanged = true;
            }

            if (studentChanged)
            {
                await _studentRepository.SaveChangesAsync();
            }
        }

        return ToResponse(
            renewedEnrollment,
            GetEffectiveStatus(
                renewedEnrollment,
                today));
    }

    public async Task<EnrollmentResponse?> ReactivateArchivedStudentAsync(
    Guid gymId,
    Guid studentId,
    ReactivateArchivedStudentRequest request)
    {
        if (studentId == Guid.Empty ||
            request.PlanId == Guid.Empty ||
            request.StartDate == default)
        {
            return null;
        }

        var student = await _studentRepository
            .GetByIdAndGymIdAsync(studentId, gymId);

        if (student is null ||
            student.ArchivedAt is null)
        {
            return null;
        }

        var plan = await _planRepository
            .GetByIdAsync(request.PlanId, gymId);

        if (plan is null || !plan.IsActive)
            return null;

        var today = GetToday(gymId);

        var endDate =
            request.StartDate.AddMonths(
                plan.DurationMonths);

        if (endDate <= today)
            return null;

        var hasOverlappingEnrollment =
            await _enrollmentRepository
                .HasOverlappingEnrollmentAsync(
                    student.Id,
                    gymId,
                    request.StartDate,
                    endDate);

        if (hasOverlappingEnrollment)
            return null;

        var now = DateTime.UtcNow;

        student.ArchivedAt = null;

        var requiresEnrollment = _erpPolicy.IsEnabled(gymId);

        var isValidToday =
            request.StartDate <= today &&
            endDate > today;

        // Unarchiving must not override a manual block, regardless of the tenant policy.
        var preserveManualBlock =
            student.InactivationReason == StudentInactivationReason.Manual;

        if (!preserveManualBlock && (isValidToday || !requiresEnrollment))
        {
            student.IsActive = true;
            student.NoValidEnrollmentSince = null;
            student.InactivationReason = null;
            student.InactivatedAt = null;
        }
        else if (!preserveManualBlock)
        {
            student.IsActive = false;
            student.NoValidEnrollmentSince = today;
            student.InactivationReason =
                StudentInactivationReason.NoValidEnrollment;
            student.InactivatedAt = now;
        }
        else
        {
            student.IsActive = false;
        }

        student.UpdatedAt = now;

        var enrollment = new Enrollment
        {
            Id = Guid.NewGuid(),

            StudentId = student.Id,
            PlanId = plan.Id,

            StartDate = request.StartDate,
            EndDate = endDate,

            Status = EnrollmentStatus.Active,

            PlanName = plan.Name,
            PlanPrice = plan.Price,
            PlanDurationMonths = plan.DurationMonths,
            PlanBillingCycle = plan.BillingCycle,

            CreatedAt = now,

            Student = student,
            Plan = plan
        };

        await _enrollmentRepository
            .AddAsync(enrollment);

        await _studentRepository
            .SaveChangesAsync();

        return ToResponse(
            enrollment,
            GetEffectiveStatus(
                enrollment,
                today));
    }

    public async Task<List<EnrollmentResponse>> ListAsync(
        Guid gymId,
        EnrollmentStatus? status = null,
        int? expiringWithinDays = null)
    {
        var today = GetToday(gymId);
        if (expiringWithinDays is < 1 or > 365)
            throw new ArgumentOutOfRangeException(nameof(expiringWithinDays));

        var enrollments = expiringWithinDays.HasValue
            ? await _enrollmentRepository.GetExpiringByGymAsync(
                gymId, today, expiringWithinDays.Value)
            : await _enrollmentRepository.GetByGymAsync(gymId, null);

        return enrollments
            .Select(enrollment => new
            {
                Enrollment = enrollment,
                EffectiveStatus =
                    GetEffectiveStatus(enrollment, today)
            })
            .Where(item =>
                !status.HasValue ||
                item.EffectiveStatus == status.Value)
            .Select(item =>
                ToResponse(
                    item.Enrollment,
                    item.EffectiveStatus))
            .ToList();
    }

    public async Task<List<StudentFinancialHistoryItemResponse>?>
    GetStudentFinancialHistoryAsync(
        Guid gymId,
        Guid studentId)
    {
        var student = await _studentRepository
            .GetByIdAndGymIdAsync(
                studentId,
                gymId);

        if (student is null)
        {
            return null;
        }

        var enrollments = await _enrollmentRepository
            .GetFinancialHistoryByStudentAsync(
                studentId,
                gymId);

        var today = GetToday(gymId);

        return enrollments
            .Select(enrollment =>
            {
                var charge = enrollment.Charge;

                return new StudentFinancialHistoryItemResponse
                {
                    EnrollmentId = enrollment.Id,
                    PlanName = enrollment.PlanName,
                    PlanPrice = enrollment.PlanPrice,
                    StartDate = enrollment.StartDate,
                    EndDate = enrollment.EndDate,
                    EnrollmentStatus =
                        GetEffectiveStatus(
                            enrollment,
                            today),
                    CancellationDate =
                        enrollment.CancellationDate,

                    ChargeId = charge?.Id,
                    ChargeAmount = charge?.Amount,
                    DiscountAmount =
                        charge?.DiscountAmount,
                    PaidAmount = charge?.PaidAmount,
                    PaymentMethod =
                        charge?.PaymentMethod,
                    DueDate = charge?.DueDate,
                    ChargeStatus = charge is null
                        ? null
                        : GetEffectiveChargeStatus(
                            charge.Status,
                            charge.VerificationStatus,
                            charge.DueDate,
                            today),
                    VerificationStatus = charge?.VerificationStatus,
                    PaymentOrigin = charge?.PaymentOrigin,
                    PaidAt = charge?.PaidAt,

                    CreatedAt = enrollment.CreatedAt
                };
            })
            .ToList();
    }

    private DateOnly GetToday(Guid gymId)
    {
        var timeZone =
            _gymTimeZoneProvider.GetTimeZone(gymId);

        var localNow =
            TimeZoneInfo.ConvertTimeFromUtc(
                DateTime.UtcNow,
                timeZone);

        return DateOnly.FromDateTime(localNow);
    }

    private static EnrollmentStatus GetEffectiveStatus(
        Enrollment enrollment,
        DateOnly today)
    {
        if (enrollment.Status == EnrollmentStatus.Active &&
            enrollment.EndDate <= today)
        {
            return EnrollmentStatus.Expired;
        }

        return enrollment.Status;
    }

    private static ChargeStatus GetEffectiveChargeStatus(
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

    private static EnrollmentResponse ToResponse(
        Enrollment enrollment,
        EnrollmentStatus status)
    {
        return new EnrollmentResponse
        {
            Id = enrollment.Id,
            StudentId = enrollment.StudentId,
            StudentName = enrollment.Student.Name,

            PlanId = enrollment.PlanId,
            PlanName = enrollment.PlanName,
            PlanPrice = enrollment.PlanPrice,
            PlanDurationMonths =
                enrollment.PlanDurationMonths,
            PlanBillingCycle =
                enrollment.PlanBillingCycle,

            StartDate = enrollment.StartDate,
            EndDate = enrollment.EndDate,
            Status = status,
            CancellationDate =
                enrollment.CancellationDate,

            CreatedAt = enrollment.CreatedAt,
            UpdatedAt = enrollment.UpdatedAt
        };
    }
}
