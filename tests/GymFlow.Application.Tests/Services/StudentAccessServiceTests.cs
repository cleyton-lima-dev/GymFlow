using GymFlow.Application.Interfaces.Repositories;
using GymFlow.Application.Interfaces.Time;
using GymFlow.Application.Interfaces.Security;
using GymFlow.Application.Services;
using GymFlow.Domain.Entities;
using NSubstitute;

namespace GymFlow.Application.Tests.Services;

public class StudentAccessServiceTests
{
    private readonly IStudentRepository _studentRepository;
    private readonly IEnrollmentRepository _enrollmentRepository;
    private readonly IGymTimeZoneProvider _gymTimeZoneProvider;
    private readonly StudentAccessService _service;
    private readonly IGymErpPolicy _erpPolicy;

    public StudentAccessServiceTests()
    {
        _studentRepository =
            Substitute.For<IStudentRepository>();

        _enrollmentRepository =
            Substitute.For<IEnrollmentRepository>();

        _gymTimeZoneProvider =
            Substitute.For<IGymTimeZoneProvider>();

        _erpPolicy = Substitute.For<IGymErpPolicy>();
        _service = new StudentAccessService(
            _studentRepository,
            _enrollmentRepository,
            _gymTimeZoneProvider,
            _erpPolicy);
    }

    [Fact]
    public async Task CanAccessApplicationAsync_LegacyTenant_DoesNotQueryEnrollmentOrTimeZone()
    {
        var userId = Guid.NewGuid();
        var gymId = Guid.NewGuid();
        _studentRepository.GetByUserIdAndGymIdAsync(userId, gymId).Returns(new Student
            { Id = Guid.NewGuid(), AppAccessEnabled = true, User = new User { IsActive = true } });
        Assert.True(await _service.CanAccessApplicationAsync(userId, gymId));
        await _studentRepository.Received(1).GetByUserIdAndGymIdAsync(userId, gymId);
        Assert.Empty(_enrollmentRepository.ReceivedCalls());
        Assert.Empty(_gymTimeZoneProvider.ReceivedCalls());
    }

    [Fact]
    public async Task CanAccessApplicationAsync_EnabledTenant_DoesNotUseAnotherTenantsPolicy()
    {
        var enabledGym = Guid.NewGuid();
        var legacyGym = Guid.NewGuid();
        var userId = Guid.NewGuid();
        _erpPolicy.IsEnabled(enabledGym).Returns(true);
        _studentRepository.GetByUserIdAndGymIdAsync(userId, legacyGym).Returns(new Student
            { Id = Guid.NewGuid(), AppAccessEnabled = true, User = new User { IsActive = true } });

        Assert.False(await _service.CanAccessApplicationAsync(userId, enabledGym));
        Assert.True(await _service.CanAccessApplicationAsync(userId, legacyGym));
        await _studentRepository.Received(1).GetByUserIdAndGymIdAsync(userId, enabledGym);
        await _studentRepository.Received(1).GetByUserIdAndGymIdAsync(userId, legacyGym);
    }

    [Fact]
    public async Task CanAccessApplicationAsync_TemporaryTenantOverride_AllowsWithoutEnrollmentOnlyForConfiguredTenant()
    {
        var temporaryGym = Guid.NewGuid();
        var otherErpGym = Guid.NewGuid();
        var userId = Guid.NewGuid();
        _erpPolicy.IsEnabled(temporaryGym).Returns(true);
        _erpPolicy.IsEnabled(otherErpGym).Returns(true);
        _erpPolicy.AllowsStudentAppAccessWithoutValidEnrollment(temporaryGym).Returns(true);
        _studentRepository.GetByUserIdAndGymIdAsync(userId, temporaryGym).Returns(new Student
        {
            Id = Guid.NewGuid(), IsActive = true, AppAccessEnabled = true,
            User = new User { IsActive = true }
        });
        _studentRepository.GetByUserIdAndGymIdAsync(userId, otherErpGym).Returns(new Student
        {
            Id = Guid.NewGuid(), IsActive = true, AppAccessEnabled = true,
            User = new User { IsActive = true }
        });
        _gymTimeZoneProvider.GetTimeZone(otherErpGym).Returns(TimeZoneInfo.Utc);

        Assert.True(await _service.CanAccessApplicationAsync(userId, temporaryGym));
        Assert.False(await _service.CanAccessApplicationAsync(userId, otherErpGym));
        await _enrollmentRepository.Received(1).GetActiveByStudentAsync(
            Arg.Any<Guid>(), otherErpGym, Arg.Any<DateOnly>());
        _erpPolicy.Received(1).AllowsStudentAppAccessWithoutValidEnrollment(temporaryGym);
        _erpPolicy.Received(1).AllowsStudentAppAccessWithoutValidEnrollment(otherErpGym);
    }

    [Theory]
    [InlineData(false, true, false, true)]
    [InlineData(true, false, false, true)]
    [InlineData(true, true, true, true)]
    [InlineData(true, true, false, false)]
    public async Task CanAccessApplicationAsync_TemporaryOverrideStillRequiresValidStudentAndUser(
        bool studentActive, bool appAccessEnabled, bool archived, bool userActive)
    {
        var gymId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        _erpPolicy.IsEnabled(gymId).Returns(true);
        _erpPolicy.AllowsStudentAppAccessWithoutValidEnrollment(gymId).Returns(true);
        _studentRepository.GetByUserIdAndGymIdAsync(userId, gymId).Returns(new Student
        {
            Id = Guid.NewGuid(), IsActive = studentActive, AppAccessEnabled = appAccessEnabled,
            ArchivedAt = archived ? DateTime.UtcNow : null,
            User = new User { IsActive = userActive }
        });

        Assert.False(await _service.CanAccessApplicationAsync(userId, gymId));
        Assert.Empty(_enrollmentRepository.ReceivedCalls());
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CanAccessApplicationAsync_RequiresAdminEnablementAndIdentity(
        bool appEnabled, bool hasUser)
    {
        var gym = Guid.NewGuid();
        var user = Guid.NewGuid();
        _studentRepository.GetByUserIdAndGymIdAsync(user, gym).Returns(new Student
        {
            Id = Guid.NewGuid(), IsActive = true, AppAccessEnabled = appEnabled,
            User = hasUser ? new User { IsActive = true } : null
        });
        Assert.False(await _service.CanAccessApplicationAsync(user, gym));
        Assert.Empty(_enrollmentRepository.ReceivedCalls());
    }

    [Fact]
    public async Task HasActiveEnrollmentAsync_WhenStudentDoesNotExist_ShouldReturnFalse()
    {
        var userId = Guid.NewGuid();
        var gymId = Guid.NewGuid();

        _studentRepository
            .GetByUserIdAndGymIdAsync(userId, gymId)
            .Returns((Student?)null);

        var result =
            await _service.HasActiveEnrollmentAsync(
                userId,
                gymId);

        Assert.False(result);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HasActiveEnrollmentAsync_WhenEnrollmentIsActive_ShouldReturnTrue(bool archived)
    {
        var userId = Guid.NewGuid();
        var gymId = Guid.NewGuid();

        var student = new Student
        {
            Id = Guid.NewGuid(),
            ArchivedAt = archived ? DateTime.UtcNow : null
        };

        _studentRepository
            .GetByUserIdAndGymIdAsync(userId, gymId)
            .Returns(student);

        _gymTimeZoneProvider
            .GetTimeZone(gymId)
            .Returns(TimeZoneInfo.Utc);

        _enrollmentRepository
            .GetActiveByStudentAsync(
                student.Id,
                gymId,
                Arg.Any<DateOnly>())
            .Returns(new Enrollment
            {
                Id = Guid.NewGuid(),
                StudentId = student.Id
            });

        var result =
            await _service.HasActiveEnrollmentAsync(
                userId,
                gymId);

        Assert.True(result);
    }

    [Fact]
    public async Task HasActiveEnrollmentAsync_WhenNoValidEnrollmentExists_ShouldReturnFalse()
    {
        var userId = Guid.NewGuid();
        var gymId = Guid.NewGuid();

        var student = new Student
        {
            Id = Guid.NewGuid()
        };

        _studentRepository
            .GetByUserIdAndGymIdAsync(userId, gymId)
            .Returns(student);

        _gymTimeZoneProvider
            .GetTimeZone(gymId)
            .Returns(TimeZoneInfo.Utc);

        _enrollmentRepository
            .GetActiveByStudentAsync(
                student.Id,
                gymId,
                Arg.Any<DateOnly>())
            .Returns((Enrollment?)null);

        var result =
            await _service.HasActiveEnrollmentAsync(
                userId,
                gymId);

        Assert.False(result);
    }
}
