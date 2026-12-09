using Microsoft.EntityFrameworkCore;
using GymFlow.Domain.Entities;

namespace GymFlow.Infrastructure.Data;

public class AppDbContext : DbContext
{
    public AppDbContext(DbContextOptions<AppDbContext> options)
        : base(options)
    {
    }

    public DbSet<User> Users { get; set; }
    public DbSet<PlatformOperator> PlatformOperators => Set<PlatformOperator>();
    public DbSet<GymOnboarding> GymOnboardings => Set<GymOnboarding>();
    public DbSet<AdminActivationInvitation> AdminActivationInvitations => Set<AdminActivationInvitation>();
    public DbSet<GymOnboardingAuditLog> GymOnboardingAuditLogs => Set<GymOnboardingAuditLog>();
    public DbSet<GymSettings> GymSettings { get; set; }
    public DbSet<GymSettingsAuditLog> GymSettingsAuditLogs { get; set; }
    public DbSet<GymMaintenanceState> GymMaintenanceStates => Set<GymMaintenanceState>();
    public DbSet<GymMaintenanceAuditLog> GymMaintenanceAuditLogs => Set<GymMaintenanceAuditLog>();
    public DbSet<Student> Students { get; set; }
    public DbSet<StudentAccessRecovery> StudentAccessRecoveries => Set<StudentAccessRecovery>();
    public DbSet<StudentImportBatch> StudentImportBatches => Set<StudentImportBatch>();
    public DbSet<MigrationSession> MigrationSessions => Set<MigrationSession>();
    public DbSet<MigrationBatch> MigrationBatches => Set<MigrationBatch>();
    public DbSet<MigrationExternalReference> MigrationExternalReferences => Set<MigrationExternalReference>();
    public DbSet<Exercise> Exercises { get; set; }


    public DbSet<WorkoutTemplate> WorkoutTemplates { get; set; }
    public DbSet<WorkoutTemplateDay> WorkoutTemplateDays { get; set; }
    public DbSet<WorkoutTemplateExercise> WorkoutTemplateExercises { get; set; }
    public DbSet<PhysicalAssessment> PhysicalAssessments => Set<PhysicalAssessment>();


    public DbSet<Workout> Workouts { get; set; }
    public DbSet<WorkoutDay> WorkoutDays { get; set; }
    public DbSet<WorkoutExercise> WorkoutExercises { get; set; }
    public DbSet<WorkoutExecution> WorkoutExecutions { get; set; }
    public DbSet<WorkoutDayProgress> WorkoutDayProgresses => Set<WorkoutDayProgress>();
    public DbSet<WorkoutExerciseCompletion> WorkoutExerciseCompletions =>
        Set<WorkoutExerciseCompletion>();
    public DbSet<Plan> Plans { get; set; }
    public DbSet<Enrollment> Enrollments { get; set; }
    public DbSet<Charge> Charges { get; set; }
    public DbSet<FinancialAuditLog> FinancialAuditLogs { get; set; }
    public DbSet<PhysicalAccessCredential> PhysicalAccessCredentials { get; set; }
    public DbSet<PhysicalAccessCredentialAuditLog> PhysicalAccessCredentialAuditLogs => Set<PhysicalAccessCredentialAuditLog>();
    public DbSet<PhysicalAccessPinAttemptState> PhysicalAccessPinAttemptStates => Set<PhysicalAccessPinAttemptState>();
    public DbSet<PhysicalAccessOverride> PhysicalAccessOverrides { get; set; }
    public DbSet<PhysicalAccessEvent> PhysicalAccessEvents { get; set; }
    public DbSet<CheckIn> CheckIns { get; set; }
    public DbSet<AccessAgent> AccessAgents { get; set; }
    public DbSet<AccessAgentAuditLog> AccessAgentAuditLogs { get; set; }
    public DbSet<AccessAgentPairingCode> AccessAgentPairingCodes { get; set; }

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasPostgresExtension("unaccent");

        modelBuilder.ApplyConfigurationsFromAssembly(
            typeof(AppDbContext).Assembly);

        base.OnModelCreating(modelBuilder);
    }
}
