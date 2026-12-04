using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using GymFlow.Infrastructure.Data;

#nullable disable

namespace GymFlow.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261204000000_AddStudentAccessRecovery")]
public sealed class AddStudentAccessRecovery : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<long>(
            name: "CredentialVersion", table: "Users", type: "bigint",
            nullable: false, defaultValue: 0L);

        migrationBuilder.CreateTable(
            name: "StudentAccessRecoveries",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                GymId = table.Column<Guid>(type: "uuid", nullable: false),
                StudentId = table.Column<Guid>(type: "uuid", nullable: false),
                UserId = table.Column<Guid>(type: "uuid", nullable: false),
                IssuedByAdminId = table.Column<Guid>(type: "uuid", nullable: false),
                TokenHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                IssuedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                RevokedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                ConsumedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
            },
            constraints: table => table.PrimaryKey("PK_StudentAccessRecoveries", x => x.Id));

        migrationBuilder.CreateIndex(
            name: "IX_StudentAccessRecoveries_TokenHash", table: "StudentAccessRecoveries",
            column: "TokenHash", unique: true);
        migrationBuilder.CreateIndex(
            name: "IX_StudentAccessRecoveries_GymId_StudentId_IssuedAt", table: "StudentAccessRecoveries",
            columns: new[] { "GymId", "StudentId", "IssuedAt" });
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("StudentAccessRecoveries");
        migrationBuilder.DropColumn(name: "CredentialVersion", table: "Users");
    }
}
