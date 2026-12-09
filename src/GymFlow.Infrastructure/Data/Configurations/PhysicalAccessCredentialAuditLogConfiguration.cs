using GymFlow.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GymFlow.Infrastructure.Data.Configurations;

public sealed class PhysicalAccessCredentialAuditLogConfiguration
    : IEntityTypeConfiguration<PhysicalAccessCredentialAuditLog>
{
    public void Configure(EntityTypeBuilder<PhysicalAccessCredentialAuditLog> builder)
    {
        builder.ToTable("PhysicalAccessCredentialAuditLogs");
        builder.HasKey(audit => audit.Id);
        builder.Property(audit => audit.GymId).IsRequired();
        builder.Property(audit => audit.ActorUserId).IsRequired();
        builder.Property(audit => audit.StudentId).IsRequired();
        builder.Property(audit => audit.CredentialId).IsRequired();
        builder.Property(audit => audit.Action).IsRequired();
        builder.Property(audit => audit.OccurredAt).IsRequired();
        builder.Property(audit => audit.Reason).HasMaxLength(64);
        builder.Property(audit => audit.PreviousValues).IsRequired().HasColumnType("jsonb");
        builder.Property(audit => audit.NewValues).IsRequired().HasColumnType("jsonb");
        builder.HasOne<User>().WithMany().HasForeignKey(audit => audit.ActorUserId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<Student>().WithMany().HasForeignKey(audit => audit.StudentId)
            .OnDelete(DeleteBehavior.Restrict);
        builder.HasOne<PhysicalAccessCredential>().WithMany()
            .HasForeignKey(audit => audit.CredentialId).OnDelete(DeleteBehavior.Restrict);
        builder.HasIndex(audit => new { audit.GymId, audit.OccurredAt });
        builder.HasIndex(audit => new { audit.CredentialId, audit.OccurredAt });
    }
}
