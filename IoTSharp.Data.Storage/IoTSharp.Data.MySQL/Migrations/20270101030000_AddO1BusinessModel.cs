using System;
using IoTSharp.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace IoTSharp.Data.MySQL.Migrations;

[DbContext(typeof(ApplicationDbContext))]
[Migration("20270101030000_AddO1BusinessModel")]
public partial class AddO1BusinessModel : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<Guid>("AssetId", "Device", type: "char(36)", nullable: true, collation: "ascii_general_ci");
        migrationBuilder.AddColumn<string>("BusinessOwnerReference", "Assets", maxLength: 200, nullable: true);
        migrationBuilder.AddColumn<string>("MaintenanceOwnerReference", "Assets", maxLength: 200, nullable: true);
        migrationBuilder.AddColumn<string>("MaintenancePolicy", "Assets", maxLength: 1000, nullable: true);
        migrationBuilder.AddColumn<Guid>("ParentAssetId", "Assets", type: "char(36)", nullable: true, collation: "ascii_general_ci");
        migrationBuilder.AddColumn<string>("ComponentKey", "AssetRelations", maxLength: 256, nullable: true);
        migrationBuilder.AddColumn<string>("MappingVersion", "AssetRelations", maxLength: 128, nullable: true);
        migrationBuilder.AddColumn<string>("SemanticId", "AssetRelations", maxLength: 256, nullable: true);

        migrationBuilder.CreateIndex("IX_Device_AssetId_Deleted", "Device", new[] { "AssetId", "Deleted" });
        migrationBuilder.CreateIndex("IX_Assets_ParentAssetId_Deleted", "Assets", new[] { "ParentAssetId", "Deleted" });
        migrationBuilder.AddForeignKey("FK_Assets_Assets_ParentAssetId", "Assets", "ParentAssetId", principalTable: "Assets", principalColumn: "Id", onDelete: ReferentialAction.Restrict);
        migrationBuilder.AddForeignKey("FK_Device_Assets_AssetId", "Device", "AssetId", principalTable: "Assets", principalColumn: "Id", onDelete: ReferentialAction.SetNull);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey("FK_Assets_Assets_ParentAssetId", "Assets");
        migrationBuilder.DropForeignKey("FK_Device_Assets_AssetId", "Device");
        migrationBuilder.DropIndex("IX_Device_AssetId_Deleted", "Device");
        migrationBuilder.DropIndex("IX_Assets_ParentAssetId_Deleted", "Assets");
        migrationBuilder.DropColumn("AssetId", "Device");
        migrationBuilder.DropColumn("BusinessOwnerReference", "Assets");
        migrationBuilder.DropColumn("MaintenanceOwnerReference", "Assets");
        migrationBuilder.DropColumn("MaintenancePolicy", "Assets");
        migrationBuilder.DropColumn("ParentAssetId", "Assets");
        migrationBuilder.DropColumn("ComponentKey", "AssetRelations");
        migrationBuilder.DropColumn("MappingVersion", "AssetRelations");
        migrationBuilder.DropColumn("SemanticId", "AssetRelations");
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
    }
}
