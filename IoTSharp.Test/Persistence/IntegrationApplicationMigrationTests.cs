#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Data;
using IoTSharp.Data.MySQL;
using IoTSharp.Data.Oracle;
using IoTSharp.Data.PostgreSQL;
using IoTSharp.Data.SonnetDB;
using IoTSharp.Data.Sqlite;
using IoTSharp.Data.SqlServer;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Metadata;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace IoTSharp.Test.Persistence;

/// <summary>验证第三方应用的迁移、密钥摘要与并发撤销保护。</summary>
public sealed class IntegrationApplicationMigrationTests
{
    private const string Previous = "20261127090000_AddPersonalCenter";
    private const string Current = "20261215090000_AddIntegrationApplications";

    /// <summary>从上一版本生成每种数据库的双向迁移并检查字段和并发标记。</summary>
    [Theory(Timeout = 30000)]
    [InlineData("Sqlite")]
    [InlineData("PostgreSQL")]
    [InlineData("SqlServer")]
    [InlineData("MySQL")]
    [InlineData("Oracle")]
    [InlineData("SonnetDB")]
    public async Task ProviderMigration_ContainsOnlyApplicationCredentialsAndOwnership(string provider)
        => await Task.Run(() => VerifyScripts(provider)).WaitAsync(TimeSpan.FromSeconds(25));

    /// <summary>只解析设计时模型与脚本，不连接外部服务器。</summary>
    private static void VerifyScripts(string provider)
    {
        using ApplicationDbContext db = provider switch
        {
            "Sqlite" => new SqliteDesignTimeApplicationDbContextFactory().CreateDbContext(["Data Source=:memory:"]),
            "PostgreSQL" => new NpgsqlDesignTimeApplicationDbContextFactory().CreateDbContext([]),
            "SqlServer" => new SqlServerDesignTimeApplicationDbContextFactory().CreateDbContext([]),
            "MySQL" => new MySqlDesignTimeApplicationDbContextFactory().CreateDbContext([]),
            "Oracle" => new OracleDesignTimeApplicationDbContextFactory().CreateDbContext([]),
            "SonnetDB" => new SonnetDbDesignTimeApplicationDbContextFactory().CreateDbContext([]),
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        var model = db.GetService<IDesignTimeModel>().Model.FindEntityType(typeof(IntegrationApplication))!;
        var snapshot = db.GetService<IMigrationsAssembly>().ModelSnapshot!.Model.FindEntityType(model.Name)!;
        Assert.Equal(10, model.GetProperties().Count());
        Assert.Equal(model.GetProperties().Select(p => (p.Name, p.IsNullable, p.IsConcurrencyToken, p.GetMaxLength(), p.GetColumnType())),
            snapshot.GetProperties().Select(p => (p.Name, p.IsNullable, p.IsConcurrencyToken, p.GetMaxLength(), p.GetColumnType())));
        Assert.True(model.FindProperty(nameof(IntegrationApplication.CredentialVersion))!.IsConcurrencyToken);
        var migrator = db.GetService<IMigrator>();
        var sql = migrator.GenerateScript(Previous, Current);
        Assert.Contains("IntegrationApplications", sql, StringComparison.Ordinal);
        Assert.Contains("IX_IntegrationApps_Owner", sql, StringComparison.Ordinal);
        Assert.Contains("SecretHash", sql, StringComparison.Ordinal);
        Assert.DoesNotContain("ClientSecret", sql, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("IntegrationApplications", migrator.GenerateScript(Current, Previous), StringComparison.Ordinal);
    }

    /// <summary>在隔离的真实 SonnetDB 嵌入库中应用增量建表，确保并发轮换不能覆盖先完成的禁用。</summary>
    [Fact(Timeout = 30000)]
    public async Task SonnetDbMigration_CreatesWritableTableAndRejectsStaleCredentialVersion()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("iotsharp-integration-apps-");
        try
        {
            await using var db = new SonnetDbDesignTimeApplicationDbContextFactory()
                .CreateDbContext([$"Data Source={Path.Combine(root.FullName, "data")}"]);
            var migrations = db.GetService<IMigrationsAssembly>();
            var migration = migrations.CreateMigration(migrations.Migrations[Current], db.Database.ProviderName!);
            var commands = db.GetService<IMigrationsSqlGenerator>()
                .Generate(migration.UpOperations, db.GetService<IDesignTimeModel>().Model);
            Assert.Equal(2, commands.Count);
            foreach (var command in commands)
                await db.Database.ExecuteSqlRawAsync(command.CommandText, token);

            var app = new IntegrationApplication
            {
                Name = "测试应用", TenantId = Guid.NewGuid(), Scope = "device.latest.read", SecretHash = new string('a', 64)
            };
            db.IntegrationApplications.Add(app);
            await db.SaveChangesAsync(token);
            db.ChangeTracker.Clear();
            var row = await db.IntegrationApplications.SingleAsync(x => x.Id == app.Id, token);
            Assert.Equal(app.TenantId, row.TenantId);
            Assert.Null(row.CustomerId);
            Assert.Equal(app.SecretHash, row.SecretHash);
            Assert.DoesNotContain(nameof(IntegrationApplication.SecretHash), JsonSerializer.Serialize(row));
            var disabledAt = DateTime.UtcNow;
            var revokedVersion = Guid.NewGuid();
            Assert.Equal(1, await db.IntegrationApplications.Where(x => x.Id == app.Id)
                .ExecuteUpdateAsync(changes => changes.SetProperty(x => x.CredentialVersion, revokedVersion)
                    .SetProperty(x => x.DisabledAtUtc, disabledAt), token));
            row.CredentialVersion = Guid.NewGuid();
            row.RotatedAtUtc = DateTime.UtcNow;
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync(token));
            db.ChangeTracker.Clear();
            var saved = await db.IntegrationApplications.SingleAsync(token);
            Assert.Equal(revokedVersion, saved.CredentialVersion);
            Assert.Equal(disabledAt, saved.DisabledAtUtc);
            Assert.Null(saved.RotatedAtUtc);
        }
        finally
        {
            root.Refresh();
            if (root.Exists && root.LinkTarget is null
                && root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath()))
                && root.Name.StartsWith("iotsharp-integration-apps-", StringComparison.Ordinal))
                root.Delete(recursive: true);
        }
    }
}
