using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace GymFlow.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPhysicalAccessCredentialAuditLogs : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PhysicalAccessCredentialAuditLogs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    GymId = table.Column<Guid>(type: "uuid", nullable: false),
                    ActorUserId = table.Column<Guid>(type: "uuid", nullable: false),
                    StudentId = table.Column<Guid>(type: "uuid", nullable: false),
                    CredentialId = table.Column<Guid>(type: "uuid", nullable: false),
                    Action = table.Column<int>(type: "integer", nullable: false),
                    OccurredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Reason = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    PreviousValues = table.Column<string>(type: "jsonb", nullable: false),
                    NewValues = table.Column<string>(type: "jsonb", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PhysicalAccessCredentialAuditLogs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PhysicalAccessCredentialAuditLogs_PhysicalAccessCredentials~",
                        column: x => x.CredentialId,
                        principalTable: "PhysicalAccessCredentials",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PhysicalAccessCredentialAuditLogs_Students_StudentId",
                        column: x => x.StudentId,
                        principalTable: "Students",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PhysicalAccessCredentialAuditLogs_Users_ActorUserId",
                        column: x => x.ActorUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PhysicalAccessCredentialAuditLogs_ActorUserId",
                table: "PhysicalAccessCredentialAuditLogs",
                column: "ActorUserId");

            migrationBuilder.CreateIndex(
                name: "IX_PhysicalAccessCredentialAuditLogs_CredentialId_OccurredAt",
                table: "PhysicalAccessCredentialAuditLogs",
                columns: new[] { "CredentialId", "OccurredAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PhysicalAccessCredentialAuditLogs_GymId_OccurredAt",
                table: "PhysicalAccessCredentialAuditLogs",
                columns: new[] { "GymId", "OccurredAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PhysicalAccessCredentialAuditLogs_StudentId",
                table: "PhysicalAccessCredentialAuditLogs",
                column: "StudentId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PhysicalAccessCredentialAuditLogs");
        }
    }
}
