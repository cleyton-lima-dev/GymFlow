using GymFlow.Application.Interfaces.Repositories;
using GymFlow.Application.Interfaces.Time;
using GymFlow.Application.Services;
using NSubstitute;
using GymFlow.Domain.Entities;
using GymFlow.Domain.Enums;
using GymFlow.Application.DTOs.Charges;

namespace GymFlow.Application.Tests.Services;

public class ChargeServiceTests
{
    private readonly IChargeRepository _chargeRepository;
    private readonly IGymTimeZoneProvider _gymTimeZoneProvider;
    private readonly IFinancialAuditRepository _financialAuditRepository;
    private readonly ChargeService _service;

    public ChargeServiceTests()
    {
        _chargeRepository =
            Substitute.For<IChargeRepository>();

        _gymTimeZoneProvider =
        Substitute.For<IGymTimeZoneProvider>();

        _financialAuditRepository =
            Substitute.For<IFinancialAuditRepository>();

        _service = new ChargeService(
            _chargeRepository,
            _gymTimeZoneProvider,
            _financialAuditRepository);
    }

    private static PaymentDetailsRequest CreateValidPaymentRequest(
    decimal amount)
    {
        return new PaymentDetailsRequest
        {
            PaidAmount = amount,
            DiscountAmount = 0m,
            PaymentMethod = PaymentMethod.Pix,
            PaidAt = DateTimeOffset.UtcNow
        };
    }

    [Fact]
    public async Task ConfirmPaymentAsync_WhenChargeIsPending_ShouldMarkAsPaidAndActivateEnrollment()
    {
        var gymId = Guid.NewGuid();
        var actorUserId = Guid.NewGuid();
        var chargeId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var student = new Student
        {
            Id = Guid.NewGuid(),
            NoValidEnrollmentSince = today.AddDays(-40),
            InactivationReason =
                StudentInactivationReason.NoValidEnrollment,
            InactivatedAt = DateTime.UtcNow.AddDays(-10),
            User = new User
            {
                Id = Guid.NewGuid(),
                GymId = gymId,
                Name = "Aluno Teste",
                IsActive = false,
                Role = UserRole.Student
            }
        };

        var enrollment = new Enrollment
        {
            Id = Guid.NewGuid(),
            StudentId = student.Id,
            PlanId = Guid.NewGuid(),
            StartDate = today,
            EndDate = today.AddMonths(1),
            Status = EnrollmentStatus.PendingPayment,
            Student = student
        };
        var previousEnrollmentToken = DateTime.UtcNow.AddYears(1).AddTicks(7);
        var expectedEnrollmentToken = new DateTime(
            previousEnrollmentToken.Ticks - previousEnrollmentToken.Ticks % 10 + 10,
            DateTimeKind.Utc);
        enrollment.UpdatedAt = previousEnrollmentToken;

        var charge = new Charge
        {
            Id = chargeId,
            EnrollmentId = enrollment.Id,
            Amount = 150m,
            DueDate = today,
            Status = ChargeStatus.Pending,
            Enrollment = enrollment
        };

        _chargeRepository
            .GetByIdAsync(chargeId, gymId)
            .Returns(charge);

        _gymTimeZoneProvider
            .GetTimeZone(gymId)
            .Returns(TimeZoneInfo.Utc);

        var paidAt =
    new DateTimeOffset(
        2026, 9, 28, 18, 30, 0,
        TimeSpan.FromHours(-3));

        var paymentRequest =
            CreateValidPaymentRequest(150m);

        paymentRequest.PaidAt = paidAt;

        var result =
     await _service.ConfirmPaymentAsync(
         gymId,
         actorUserId,
         chargeId,
         paymentRequest);

        Assert.True(result);
        Assert.Equal(ChargeStatus.Paid, charge.Status);
        Assert.Equal(PaymentOrigin.Avelri, charge.PaymentOrigin);
        Assert.NotNull(charge.PaidAt);
        Assert.Equal(150m, charge.PaidAmount);
        Assert.Equal(0m, charge.DiscountAmount);
        Assert.Equal(PaymentMethod.Pix, charge.PaymentMethod);
        Assert.Equal(
        paidAt.UtcDateTime,
        charge.PaidAt);

        Assert.Equal(
            EnrollmentStatus.Active,
            enrollment.Status);
        Assert.Equal(expectedEnrollmentToken, enrollment.UpdatedAt);

        Assert.False(student.User.IsActive); // Payment cannot enable the app account.
        Assert.Null(student.NoValidEnrollmentSince);
        Assert.Null(student.InactivationReason);
        Assert.Null(student.InactivatedAt);

        await _chargeRepository
            .Received(1)
            .UpdateAsync(charge);

        await _financialAuditRepository
    .Received(1)
    .StageAsync(
        Arg.Is<FinancialAuditLog>(audit =>
            audit.GymId == gymId &&
            audit.ActorUserId == actorUserId &&
            audit.EntityType == nameof(Charge) &&
            audit.EntityId == chargeId &&
            audit.Action ==
                FinancialAuditAction.PaymentConfirmed &&
            audit.PreviousValues.Contains("Pending") &&
            audit.NewValues.Contains("Paid")));
    }

    [Fact]
    public async Task ConfirmPaymentAsync_WhenEnrollmentStartsInFuture_ShouldNotReactivateStudentYet()
    {
        var gymId = Guid.NewGuid();
        var chargeId = Guid.NewGuid();
        var actorUserId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var student = new Student
        {
            Id = Guid.NewGuid(),
            NoValidEnrollmentSince = today.AddDays(-40),
            InactivationReason =
                StudentInactivationReason.NoValidEnrollment,
            InactivatedAt = DateTime.UtcNow.AddDays(-10),
            User = new User
            {
                Id = Guid.NewGuid(),
                GymId = gymId,
                Name = "Aluno Teste",
                IsActive = false,
                Role = UserRole.Student
            }
        };

        var enrollment = new Enrollment
        {
            Id = Guid.NewGuid(),
            StudentId = student.Id,
            PlanId = Guid.NewGuid(),
            StartDate = today.AddDays(5),
            EndDate = today.AddMonths(1),
            Status = EnrollmentStatus.PendingPayment,
            Student = student
        };

        var charge = new Charge
        {
            Id = chargeId,
            EnrollmentId = enrollment.Id,
            Amount = 150m,
            DueDate = enrollment.StartDate,
            Status = ChargeStatus.Pending,
            Enrollment = enrollment
        };

        _chargeRepository
            .GetByIdAsync(chargeId, gymId)
            .Returns(charge);

        _gymTimeZoneProvider
            .GetTimeZone(gymId)
            .Returns(TimeZoneInfo.Utc);

        var result =
    await _service.ConfirmPaymentAsync(
        gymId,
        actorUserId,
        chargeId,
        CreateValidPaymentRequest(150m));

        Assert.True(result);
        Assert.Equal(ChargeStatus.Paid, charge.Status);
        Assert.Equal(
            EnrollmentStatus.Active,
            enrollment.Status);

        Assert.False(student.User.IsActive);
        Assert.NotNull(student.NoValidEnrollmentSince);
        Assert.Equal(
            StudentInactivationReason.NoValidEnrollment,
            student.InactivationReason);
        Assert.NotNull(student.InactivatedAt);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    public async Task ConfirmPaymentAsync_WhenEnrollmentEnded_ShouldKeepPaymentAndExpireEnrollment(int endDateOffset)
    {
        var gymId = Guid.NewGuid();
        var chargeId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var student = new Student
        {
            Id = Guid.NewGuid(),
            GymId = gymId,
            NoValidEnrollmentSince = today.AddDays(-5),
            InactivationReason = StudentInactivationReason.NoValidEnrollment,
            InactivatedAt = DateTime.UtcNow.AddDays(-5)
        };
        var enrollment = new Enrollment
        {
            Id = Guid.NewGuid(),
            StudentId = student.Id,
            StartDate = today.AddDays(-30),
            EndDate = today.AddDays(endDateOffset),
            Status = EnrollmentStatus.PendingPayment,
            Student = student
        };
        var charge = new Charge
        {
            Id = chargeId,
            EnrollmentId = enrollment.Id,
            Amount = 150m,
            Status = ChargeStatus.Pending,
            Enrollment = enrollment
        };
        _chargeRepository.GetByIdAsync(chargeId, gymId).Returns(charge);
        _gymTimeZoneProvider.GetTimeZone(gymId).Returns(TimeZoneInfo.Utc);

        var result = await _service.ConfirmPaymentAsync(
            gymId, Guid.NewGuid(), chargeId, CreateValidPaymentRequest(150m));

        Assert.True(result);
        Assert.Equal(ChargeStatus.Paid, charge.Status);
        Assert.Equal(PaymentOrigin.Avelri, charge.PaymentOrigin);
        Assert.Equal(EnrollmentStatus.Expired, enrollment.Status);
        Assert.NotNull(enrollment.UpdatedAt);
        Assert.Equal(StudentInactivationReason.NoValidEnrollment, student.InactivationReason);
        Assert.NotNull(student.NoValidEnrollmentSince);
        Assert.NotNull(student.InactivatedAt);
        await _chargeRepository.Received(1).UpdateAsync(charge);
        await _financialAuditRepository.Received(1).StageAsync(
            Arg.Is<FinancialAuditLog>(audit => audit.GymId == gymId &&
                audit.EntityId == chargeId && audit.Action == FinancialAuditAction.PaymentConfirmed));
    }

    [Fact]
    public async Task ConfirmPaymentAsync_WhenChargeBelongsToAnotherGym_ShouldNotChangeIt()
    {
        var ownGymId = Guid.NewGuid();
        var otherGymId = Guid.NewGuid();
        var chargeId = Guid.NewGuid();
        var foreignCharge = new Charge
        {
            Id = chargeId,
            Amount = 150m,
            Status = ChargeStatus.Pending,
            Enrollment = new Enrollment
            {
                Student = new Student { GymId = otherGymId }
            }
        };
        _chargeRepository.GetByIdAsync(chargeId, otherGymId).Returns(foreignCharge);

        var result = await _service.ConfirmPaymentAsync(
            ownGymId, Guid.NewGuid(), chargeId, CreateValidPaymentRequest(150m));

        Assert.False(result);
        Assert.Equal(ChargeStatus.Pending, foreignCharge.Status);
        await _chargeRepository.Received(1).GetByIdAsync(chargeId, ownGymId);
        await _chargeRepository.DidNotReceive().UpdateAsync(Arg.Any<Charge>());
        await _financialAuditRepository.DidNotReceive().StageAsync(Arg.Any<FinancialAuditLog>());
    }

    [Fact]
    public async Task ConfirmPaymentAsync_WhenChargeIsAlreadyPaid_ShouldReturnFalse()
    {
        var gymId = Guid.NewGuid();
        var chargeId = Guid.NewGuid();
        var actorUserId = Guid.NewGuid();

        var charge = new Charge
        {
            Id = chargeId,
            Status = ChargeStatus.Paid,
            PaidAt = DateTime.UtcNow
        };

        _chargeRepository
            .GetByIdAsync(chargeId, gymId)
            .Returns(charge);

        var result =
    await _service.ConfirmPaymentAsync(
        gymId,
        actorUserId,
        chargeId,
        CreateValidPaymentRequest(150m));

        Assert.False(result);

        await _chargeRepository
            .DidNotReceive()
            .UpdateAsync(Arg.Any<Charge>());
    }

    [Fact]
    public async Task ConfirmPaymentAsync_WhenChargeIsCancelled_ShouldReturnFalse()
    {
        var gymId = Guid.NewGuid();
        var chargeId = Guid.NewGuid();
        var actorUserId = Guid.NewGuid();

        var charge = new Charge
        {
            Id = chargeId,
            Status = ChargeStatus.Cancelled
        };

        _chargeRepository
            .GetByIdAsync(chargeId, gymId)
            .Returns(charge);

        var result =
    await _service.ConfirmPaymentAsync(
        gymId,
        actorUserId,
        chargeId,
        CreateValidPaymentRequest(150m));

        Assert.False(result);

        await _chargeRepository
            .DidNotReceive()
            .UpdateAsync(Arg.Any<Charge>());
    }

    [Fact]
    public async Task ListAsync_ShouldReturnChargesFromAuthenticatedGym()
    {
        var gymId = Guid.NewGuid();

        var student = new Student
        {
            Id = Guid.NewGuid(),
            GymId = gymId,
            Name = "Aluno Teste",
            User = new User
            {
                Id = Guid.NewGuid(),
                GymId = gymId,
                Name = "Aluno Teste",
                Role = UserRole.Student
            }
        };

        var enrollment = new Enrollment
        {
            Id = Guid.NewGuid(),
            StudentId = student.Id,
            PlanName = "Plano Mensal",
            Student = student
        };

        var charge = new Charge
        {
            Id = Guid.NewGuid(),
            EnrollmentId = enrollment.Id,
            Amount = 150m,
            DueDate = DateOnly.FromDateTime(DateTime.UtcNow),
            Status = ChargeStatus.Pending,
            Enrollment = enrollment
        };

        _chargeRepository
            .GetByGymAsync(gymId)
            .Returns(new List<Charge> { charge });

        _gymTimeZoneProvider
            .GetTimeZone(gymId)
            .Returns(TimeZoneInfo.Utc);

        var result =
            await _service.ListAsync(gymId);

        Assert.Single(result);

        Assert.Equal(charge.Id, result[0].Id);
        Assert.Equal(student.Id, result[0].StudentId);
        Assert.Equal("Aluno Teste", result[0].StudentName);
        Assert.Equal("Plano Mensal", result[0].PlanName);
        Assert.Equal(150m, result[0].Amount);
        Assert.Equal(ChargeStatus.Pending, result[0].Status);
    }

    [Fact]
    public async Task ListAsync_WhenPendingChargeIsPastDue_ShouldReturnOverdue()
    {
        var gymId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var student = new Student
        {
            Id = Guid.NewGuid(),
            User = new User
            {
                Id = Guid.NewGuid(),
                GymId = gymId,
                Name = "Aluno Teste",
                Role = UserRole.Student
            }
        };

        var enrollment = new Enrollment
        {
            Id = Guid.NewGuid(),
            StudentId = student.Id,
            PlanName = "Plano Mensal",
            Student = student
        };

        var charge = new Charge
        {
            Id = Guid.NewGuid(),
            EnrollmentId = enrollment.Id,
            Amount = 150m,
            DueDate = today.AddDays(-1),
            Status = ChargeStatus.Pending,
            Enrollment = enrollment
        };

        _chargeRepository
            .GetByGymAsync(gymId)
            .Returns(new List<Charge> { charge });

        _gymTimeZoneProvider
            .GetTimeZone(gymId)
            .Returns(TimeZoneInfo.Utc);

        var result =
            await _service.ListAsync(gymId);

        Assert.Single(result);
        Assert.Equal(
            ChargeStatus.Overdue,
            result[0].Status);
    }

    [Fact]
    public async Task UnverifiedMigrationCharge_RemainsPendingAfterDueDate_AndCannotBeConfirmedAsNewPayment()
    {
        var gymId = Guid.NewGuid();
        var chargeId = Guid.NewGuid();
        var student = new Student { Id = Guid.NewGuid(), GymId = gymId, Name = "Synthetic" };
        var enrollment = new Enrollment
        {
            Id = Guid.NewGuid(), StudentId = student.Id, Student = student,
            PlanName = "Synthetic", Status = EnrollmentStatus.Expired,
            StartDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-30),
            EndDate = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-1)
        };
        var charge = new Charge
        {
            Id = chargeId, EnrollmentId = enrollment.Id, Enrollment = enrollment,
            Amount = 90m, DueDate = enrollment.EndDate,
            Status = ChargeStatus.Pending, Origin = ChargeOrigin.Migration,
            PaymentOrigin = PaymentOrigin.None,
            VerificationStatus = ChargeVerificationStatus.Unverified
        };
        _chargeRepository.GetByGymAsync(gymId).Returns([charge]);
        _chargeRepository.GetByIdAsync(chargeId, gymId).Returns(charge);
        _gymTimeZoneProvider.GetTimeZone(gymId).Returns(TimeZoneInfo.Utc);

        var listed = Assert.Single(await _service.ListAsync(gymId));
        Assert.Equal(ChargeStatus.Pending, listed.Status);
        Assert.Equal(ChargeVerificationStatus.Unverified, listed.VerificationStatus);
        Assert.Equal(ChargeOrigin.Migration, listed.Origin);
        Assert.Equal(PaymentOrigin.None, listed.PaymentOrigin);
        Assert.False(await _service.ConfirmPaymentAsync(gymId, Guid.NewGuid(), chargeId,
            CreateValidPaymentRequest(90m)));

        Assert.Equal(ChargeStatus.Pending, charge.Status);
        Assert.Equal(EnrollmentStatus.Expired, enrollment.Status);
        Assert.Null(charge.PaidAmount);
        Assert.Null(charge.PaidAt);
        await _chargeRepository.DidNotReceive().UpdateAsync(Arg.Any<Charge>());
        await _financialAuditRepository.DidNotReceive().StageAsync(Arg.Any<FinancialAuditLog>());
    }

    [Fact]
    public async Task ConfirmPaymentAsync_WithDiscount_ShouldPersistPaidAndDiscountAmounts()
    {
        var gymId = Guid.NewGuid();
        var actorUserId = Guid.NewGuid();
        var chargeId = Guid.NewGuid();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);

        var student = new Student
        {
            Id = Guid.NewGuid(),
            User = new User
            {
                Id = Guid.NewGuid(),
                GymId = gymId,
                Name = "Aluno Teste",
                IsActive = true,
                Role = UserRole.Student
            }
        };

        var enrollment = new Enrollment
        {
            Id = Guid.NewGuid(),
            StudentId = student.Id,
            StartDate = today,
            EndDate = today.AddMonths(1),
            Status = EnrollmentStatus.PendingPayment,
            Student = student
        };

        var charge = new Charge
        {
            Id = chargeId,
            EnrollmentId = enrollment.Id,
            Amount = 150m,
            DueDate = today,
            Status = ChargeStatus.Pending,
            Enrollment = enrollment
        };

        _chargeRepository
            .GetByIdAsync(chargeId, gymId)
            .Returns(charge);

        _gymTimeZoneProvider
            .GetTimeZone(gymId)
            .Returns(TimeZoneInfo.Utc);

        var request = new PaymentDetailsRequest
        {
            PaidAmount = 140m,
            DiscountAmount = 10m,
            PaymentMethod = PaymentMethod.Cash,
            PaidAt = DateTimeOffset.UtcNow
        };

        var result =
            await _service.ConfirmPaymentAsync(
                gymId,
                actorUserId,
                chargeId,
                request);

        Assert.True(result);
        Assert.Equal(ChargeStatus.Paid, charge.Status);
        Assert.Equal(140m, charge.PaidAmount);
        Assert.Equal(10m, charge.DiscountAmount);
        Assert.Equal(PaymentMethod.Cash, charge.PaymentMethod);
    }

    [Fact]
    public async Task ConfirmPaymentAsync_WhenPaidAmountAndDiscountDoNotMatchCharge_ShouldReturnFalse()
    {
        var gymId = Guid.NewGuid();
        var actorUserId = Guid.NewGuid();
        var chargeId = Guid.NewGuid();

        var charge = new Charge
        {
            Id = chargeId,
            Amount = 150m,
            Status = ChargeStatus.Pending
        };

        _chargeRepository
            .GetByIdAsync(chargeId, gymId)
            .Returns(charge);

        var request = new PaymentDetailsRequest
        {
            PaidAmount = 100m,
            DiscountAmount = 10m,
            PaymentMethod = PaymentMethod.Pix,
            PaidAt = DateTimeOffset.UtcNow
        };

        var result =
            await _service.ConfirmPaymentAsync(
                gymId,
                actorUserId,
                chargeId,
                request);

        Assert.False(result);
        Assert.Equal(ChargeStatus.Pending, charge.Status);

        await _chargeRepository
            .DidNotReceive()
            .UpdateAsync(Arg.Any<Charge>());

        await _financialAuditRepository
            .DidNotReceive()
            .StageAsync(Arg.Any<FinancialAuditLog>());
    }
}
