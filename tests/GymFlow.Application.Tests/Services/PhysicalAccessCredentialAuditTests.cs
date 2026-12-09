using GymFlow.Application.DTOs.PhysicalAccess;
using GymFlow.Application.Interfaces.Persistence;
using GymFlow.Application.Interfaces.Repositories;
using GymFlow.Application.Interfaces.Security;
using GymFlow.Application.Services;
using GymFlow.Domain.Entities;
using GymFlow.Domain.Enums;
using NSubstitute;

namespace GymFlow.Application.Tests.Services;

public class PhysicalAccessCredentialAuditTests
{
    private readonly IPhysicalAccessCredentialRepository _credentials =
        Substitute.For<IPhysicalAccessCredentialRepository>();
    private readonly IStudentRepository _students = Substitute.For<IStudentRepository>();
    private readonly IPhysicalAccessCredentialAuditRepository _audits =
        Substitute.For<IPhysicalAccessCredentialAuditRepository>();
    private readonly IPhysicalAccessPinProtector _protector =
        Substitute.For<IPhysicalAccessPinProtector>();
    private readonly IApplicationTransaction _transaction = Substitute.For<IApplicationTransaction>();

    private PhysicalAccessCredentialService Service() =>
        new(_credentials, _students, _protector, _audits, _transaction);

    private void CommitImmediately() => _transaction.ExecuteAsync(Arg.Any<Func<Task>>())
        .Returns(call => call.Arg<Func<Task>>()());

    [Fact]
    public async Task CreationStagesTenantActorAndSafeStateInsideTransaction()
    {
        CommitImmediately();
        var gym = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var student = new Student { Id = Guid.NewGuid(), GymId = gym };
        _credentials.LockStudentNowaitAsync(student.Id, gym).Returns(student);

        var result = await Service().CreateAsync(gym, new CreatePhysicalAccessCredentialRequest
        {
            StudentId = student.Id, Type = PhysicalAccessCredentialType.Card,
            ProviderKey = "provider", ExternalIdentifier = "secret-external-id"
        }, actor, "InitialEnrollment");

        Assert.NotNull(result);
        await _audits.Received(1).StageAsync(Arg.Is<PhysicalAccessCredentialAuditLog>(audit =>
            audit.GymId == gym && audit.ActorUserId == actor &&
            audit.StudentId == student.Id && audit.CredentialId == result.Id &&
            audit.Action == PhysicalAccessCredentialAuditAction.Create &&
            audit.Reason == "InitialEnrollment" &&
            audit.PreviousValues == "{}" && audit.NewValues == "{\"isActive\":true}" &&
            !audit.NewValues.Contains("secret-external-id") &&
            audit.OccurredAt.Kind == DateTimeKind.Utc));
        await _credentials.Received(1).AddAsync(Arg.Any<PhysicalAccessCredential>());
    }

    [Fact]
    public async Task FailedAuditPreventsCredentialWrite()
    {
        CommitImmediately();
        var gym = Guid.NewGuid();
        var student = new Student { Id = Guid.NewGuid(), GymId = gym };
        _credentials.LockStudentNowaitAsync(student.Id, gym).Returns(student);
        _audits.StageAsync(Arg.Any<PhysicalAccessCredentialAuditLog>())
            .Returns<Task>(_ => throw new InvalidOperationException("audit failure"));

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Service().CreateAsync(gym, new CreatePhysicalAccessCredentialRequest
            {
                StudentId = student.Id, Type = PhysicalAccessCredentialType.Card,
                ProviderKey = "provider", ExternalIdentifier = "external"
            }, Guid.NewGuid()));
        await _credentials.DidNotReceive().AddAsync(Arg.Any<PhysicalAccessCredential>());
    }

    [Fact]
    public async Task UnchangedStatusDoesNotWriteOrAudit()
    {
        CommitImmediately();
        var gym = Guid.NewGuid();
        var student = new Student { Id = Guid.NewGuid(), GymId = gym };
        var credential = new PhysicalAccessCredential
        {
            Id = Guid.NewGuid(), GymId = gym, StudentId = student.Id,
            IsActive = true
        };
        _credentials.GetStudentIdForCredentialAsync(credential.Id, gym)
            .Returns(student.Id);
        _credentials.LockStudentNowaitAsync(student.Id, gym).Returns(student);
        _credentials.GetByIdAsync(credential.Id, gym).Returns(credential);

        Assert.True(await Service().UpdateStatusAsync(gym, credential.Id, true, Guid.NewGuid()));
        await _credentials.DidNotReceive().UpdateAsync(Arg.Any<PhysicalAccessCredential>());
        await _audits.DidNotReceive().StageAsync(Arg.Any<PhysicalAccessCredentialAuditLog>());
    }

    [Fact]
    public async Task StatusChangeIsAuditedAfterStudentLock()
    {
        CommitImmediately();
        var gym = Guid.NewGuid();
        var actor = Guid.NewGuid();
        var student = new Student { Id = Guid.NewGuid(), GymId = gym };
        var credential = new PhysicalAccessCredential
        {
            Id = Guid.NewGuid(), GymId = gym, StudentId = student.Id,
            IsActive = true
        };
        var locked = false;
        _credentials.GetStudentIdForCredentialAsync(credential.Id, gym).Returns(student.Id);
        _credentials.LockStudentNowaitAsync(student.Id, gym).Returns(_ =>
        {
            locked = true;
            return Task.FromResult<Student?>(student);
        });
        _credentials.GetByIdAsync(credential.Id, gym).Returns(_ =>
        {
            Assert.True(locked);
            return Task.FromResult<PhysicalAccessCredential?>(credential);
        });

        Assert.True(await Service().UpdateStatusAsync(gym, credential.Id, false, actor));
        await _audits.Received(1).StageAsync(Arg.Is<PhysicalAccessCredentialAuditLog>(audit =>
            audit.GymId == gym && audit.ActorUserId == actor &&
            audit.Action == PhysicalAccessCredentialAuditAction.Deactivate &&
            audit.PreviousValues == "{\"isActive\":true}" &&
            audit.NewValues == "{\"isActive\":false}"));
        await _credentials.Received(1).UpdateAsync(credential);
    }

    [Fact]
    public async Task PinIsNotReturnedIfTransactionCommitFails()
    {
        var gym = Guid.NewGuid();
        var student = new Student { Id = Guid.NewGuid(), GymId = gym, IsActive = true };
        _credentials.LockStudentNowaitAsync(student.Id, gym).Returns(student);
        _credentials.GetByStudentAsync(student.Id, gym)
            .Returns(new List<PhysicalAccessCredential>());
        _protector.ComputeLookupHash(gym, Arg.Any<string>()).Returns("synthetic-hmac");
        _transaction.ExecuteAsync(Arg.Any<Func<Task>>()).Returns(async call =>
        {
            await call.Arg<Func<Task>>()();
            throw new InvalidOperationException("commit failure");
        });

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            Service().IssuePinAsync(gym, student.Id, Guid.NewGuid()));
        await _audits.Received(1).StageAsync(Arg.Is<PhysicalAccessCredentialAuditLog>(audit =>
            audit.Action == PhysicalAccessCredentialAuditAction.IssuePin &&
            audit.PreviousValues == "{}" && audit.NewValues == "{\"isActive\":true}" &&
            !audit.NewValues.Contains("synthetic-hmac")));
    }

    [Fact]
    public async Task OtherTenantCannotChangeStatus()
    {
        CommitImmediately();
        Assert.False(await Service().UpdateStatusAsync(Guid.NewGuid(), Guid.NewGuid(),
            false, Guid.NewGuid()));
        await _credentials.DidNotReceive().UpdateAsync(Arg.Any<PhysicalAccessCredential>());
        await _audits.DidNotReceive().StageAsync(Arg.Any<PhysicalAccessCredentialAuditLog>());
    }

    [Theory]
    [InlineData("1234")]
    [InlineData("external-identifier")]
    [InlineData("0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef")]
    public async Task ArbitraryReasonCannotEnterAudit(string reason)
    {
        var gym = Guid.NewGuid();
        var studentId = Guid.NewGuid();
        await Assert.ThrowsAsync<ArgumentException>(() => Service().CreateAsync(gym,
            new CreatePhysicalAccessCredentialRequest
            {
                StudentId = studentId, Type = PhysicalAccessCredentialType.Card,
                ProviderKey = "provider", ExternalIdentifier = "external"
            }, Guid.NewGuid(), reason));
        await _audits.DidNotReceive().StageAsync(Arg.Any<PhysicalAccessCredentialAuditLog>());
    }
}
