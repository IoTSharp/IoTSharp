using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IoTSharp.Data.MySQL.Migrations;

/// <summary>按租户和客户保存第三方应用及其凭据摘要。</summary>
[DbContext(typeof(ApplicationDbContext))]
[Migration("20261215090000_AddIntegrationApplications")]
public sealed class AddIntegrationApplications : Migration
{
    /// <inheritdoc />
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.CreateTable(
            name: "IntegrationApplications",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                TenantId = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                CustomerId = table.Column<Guid>(type: "char(36)", nullable: true, collation: "ascii_general_ci"),
                Name = table.Column<string>(type: "varchar(100)", maxLength: 100, nullable: false),
                Scope = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                SecretHash = table.Column<string>(type: "varchar(64)", maxLength: 64, nullable: false),
                CredentialVersion = table.Column<Guid>(type: "char(36)", nullable: false, collation: "ascii_general_ci"),
                CreatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: false),
                RotatedAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: true),
                DisabledAtUtc = table.Column<DateTime>(type: "datetime(6)", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IntegrationApplications", app => app.Id);
            })
            .Annotation("MySql:CharSet", "utf8mb4");

        migrationBuilder.CreateIndex(
            name: "IX_IntegrationApps_Owner",
            table: "IntegrationApplications",
            columns: new[] { "TenantId", "CustomerId", "CreatedAtUtc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.DropTable("IntegrationApplications");
}
