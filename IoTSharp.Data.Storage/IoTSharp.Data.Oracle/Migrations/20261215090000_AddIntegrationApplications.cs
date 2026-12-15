using System;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IoTSharp.Data.Oracle.Migrations;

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
                Id = table.Column<Guid>(type: "RAW(16)", nullable: false),
                TenantId = table.Column<Guid>(type: "RAW(16)", nullable: false),
                CustomerId = table.Column<Guid>(type: "RAW(16)", nullable: true),
                Name = table.Column<string>(type: "NVARCHAR2(100)", maxLength: 100, nullable: false),
                Scope = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: false),
                SecretHash = table.Column<string>(type: "NVARCHAR2(64)", maxLength: 64, nullable: false),
                CredentialVersion = table.Column<Guid>(type: "RAW(16)", nullable: false),
                CreatedAtUtc = table.Column<DateTime>(type: "TIMESTAMP(7)", nullable: false),
                RotatedAtUtc = table.Column<DateTime>(type: "TIMESTAMP(7)", nullable: true),
                DisabledAtUtc = table.Column<DateTime>(type: "TIMESTAMP(7)", nullable: true)
            },
            constraints: table =>
            {
                table.PrimaryKey("PK_IntegrationApplications", app => app.Id);
            });

        migrationBuilder.CreateIndex(
            name: "IX_IntegrationApps_Owner",
            table: "IntegrationApplications",
            columns: new[] { "TenantId", "CustomerId", "CreatedAtUtc" });
    }

    /// <inheritdoc />
    protected override void Down(MigrationBuilder migrationBuilder)
        => migrationBuilder.DropTable("IntegrationApplications");
}
