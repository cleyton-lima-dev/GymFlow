using System.Net;
using System.Net.Http.Json;
using GymFlow.Domain.Entities;
using GymFlow.Domain.Enums;
using Microsoft.EntityFrameworkCore;

namespace GymFlow.IntegrationTests.Security;

public partial class TenantEnrollmentAccessTests
{
    [PostgresFact]
    public async Task Issue142_ManualConfirmation_RespectsEnrollmentPeriodAndTenant_PostgreSql()
    {
        await using var factory = new TestApi(usePostgres: true);
        var adminA = factory.AddUser(factory.EnabledGym, UserRole.Admin);
        var adminB = factory.AddUser(factory.OtherEnabledGym, UserRole.Admin);
        var currentStudent = factory.AddUser(factory.EnabledGym);
        var endedStudent = factory.AddUser(factory.EnabledGym);
        var futureStudent = factory.AddUser(factory.EnabledGym);
        var foreignStudent = factory.AddUser(factory.OtherEnabledGym);

        var currentEnrollment = factory.AddEnrollment(currentStudent, factory.EnabledGym,
            EnrollmentStatus.PendingPayment, -5, 10);
        var endedEnrollment = factory.AddEnrollment(endedStudent, factory.EnabledGym,
            EnrollmentStatus.PendingPayment, -30, 0);
        var futureEnrollment = factory.AddEnrollment(futureStudent, factory.EnabledGym,
            EnrollmentStatus.PendingPayment, 2, 30);
        var foreignEnrollment = factory.AddEnrollment(foreignStudent, factory.OtherEnabledGym,
            EnrollmentStatus.PendingPayment, -5, 10);

        var charges = new Dictionary<Guid, Guid>();
        var enrollments = new[] { currentEnrollment, endedEnrollment, futureEnrollment, foreignEnrollment };
        factory.WithDb(db =>
        {
            foreach (var enrollmentId in enrollments)
            {
                var chargeId = Guid.NewGuid();
                charges[enrollmentId] = chargeId;
                db.Charges.Add(new Charge
                {
                    Id = chargeId,
                    EnrollmentId = enrollmentId,
                    Amount = 100m,
                    DueDate = DateOnly.FromDateTime(DateTime.UtcNow),
                    Status = ChargeStatus.Pending,
                    Origin = ChargeOrigin.Migration,
                    PaymentOrigin = PaymentOrigin.None,
                    VerificationStatus = ChargeVerificationStatus.Unverified
                });
            }
        });

        using var client = factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(adminA));
        var payment = new
        {
            paidAmount = 100m,
            discountAmount = 0m,
            paymentMethod = PaymentMethod.Pix,
            paidAt = DateTimeOffset.UtcNow
        };

        foreach (var enrollmentId in new[] { currentEnrollment, endedEnrollment, futureEnrollment })
        {
            using var response = await client.PatchAsJsonAsync(
                $"/api/charges/{charges[enrollmentId]}/confirm-payment", payment);
            Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        }
        using (var denied = await client.PatchAsJsonAsync(
                   $"/api/charges/{charges[foreignEnrollment]}/confirm-payment", payment))
            Assert.Equal(HttpStatusCode.Conflict, denied.StatusCode);

        factory.WithDb(db =>
        {
            Assert.Equal(EnrollmentStatus.Active, db.Enrollments.Single(e => e.Id == currentEnrollment).Status);
            Assert.Equal(EnrollmentStatus.Expired, db.Enrollments.Single(e => e.Id == endedEnrollment).Status);
            Assert.Equal(EnrollmentStatus.Active, db.Enrollments.Single(e => e.Id == futureEnrollment).Status);
            Assert.Equal(EnrollmentStatus.PendingPayment,
                db.Enrollments.Single(e => e.Id == foreignEnrollment).Status);
            Assert.Equal(ChargeStatus.Pending, db.Charges.Single(c => c.Id == charges[foreignEnrollment]).Status);
            Assert.Equal(3, db.FinancialAuditLogs.Count(a => a.GymId == factory.EnabledGym &&
                a.Action == FinancialAuditAction.PaymentConfirmed));
            Assert.Empty(db.FinancialAuditLogs.Where(a => a.GymId == factory.OtherEnabledGym));
            Assert.Equal(currentStudent.Id, db.Students.Single(s => s.UserId == currentStudent.Id).UserId);
            Assert.Equal(endedStudent.Id, db.Students.Single(s => s.UserId == endedStudent.Id).UserId);
            Assert.Equal(futureStudent.Id, db.Students.Single(s => s.UserId == futureStudent.Id).UserId);
            Assert.Equal(foreignStudent.Id, db.Students.Single(s => s.UserId == foreignStudent.Id).UserId);
        });

        client.DefaultRequestHeaders.Authorization = new("Bearer", factory.Token(adminB));
        using var allowed = await client.PatchAsJsonAsync(
            $"/api/charges/{charges[foreignEnrollment]}/confirm-payment", payment);
        Assert.Equal(HttpStatusCode.NoContent, allowed.StatusCode);
        factory.WithDb(db => Assert.Equal(EnrollmentStatus.Active,
            db.Enrollments.Single(e => e.Id == foreignEnrollment).Status));
    }
}
