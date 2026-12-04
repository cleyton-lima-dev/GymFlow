using GymFlow.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace GymFlow.Infrastructure.Data.Configurations;

public sealed class StudentAccessRecoveryConfiguration : IEntityTypeConfiguration<StudentAccessRecovery>
{
    public void Configure(EntityTypeBuilder<StudentAccessRecovery> builder)
    {
        builder.ToTable("StudentAccessRecoveries");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.TokenHash).HasMaxLength(64).IsRequired();
        builder.HasIndex(x => x.TokenHash).IsUnique();
        builder.HasIndex(x => new { x.GymId, x.StudentId, x.IssuedAt });
    }
}
