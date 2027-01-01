using System;
using System.Linq;
using System.Threading.Tasks;
using IoTSharp.Data;
using IoTSharp.Data.MySQL;
using IoTSharp.Data.Oracle;
using IoTSharp.Data.PostgreSQL;
using IoTSharp.Data.SonnetDB;
using IoTSharp.Data.SqlServer;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Migrations.Operations;
using Xunit;

namespace IoTSharp.Test.Persistence;

/// <summary>核对会在 Edge 测试宿主启动时执行的资产外键迁移。SQLite 使用独立的无外键迁移。</summary>
public sealed class AssetForeignKeyMigrationTests
{
    /// <summary>校验迁移对象中的主列与删除策略，并通过各 provider 生成升级和降级脚本。</summary>
    [Theory(Timeout = 30000)]
    [InlineData("MySQL")]
    [InlineData("SonnetDB")]
    [InlineData("PostgreSQL")]
    [InlineData("SqlServer")]
    [InlineData("Oracle")]
    public async Task AssetReferences_UseIdAsPrincipalColumn(string provider)
        => await Task.Run(() => VerifyMigration(provider)).WaitAsync(TimeSpan.FromSeconds(25));

    private static void VerifyMigration(string provider)
    {
        const string previous = "20261215090000_AddIntegrationApplications";
        const string current = "20270101030000_AddO1BusinessModel";
        using ApplicationDbContext db = provider switch
        {
            "MySQL" => new MySqlDesignTimeApplicationDbContextFactory().CreateDbContext([]),
            "SonnetDB" => new SonnetDbDesignTimeApplicationDbContextFactory().CreateDbContext([]),
            "PostgreSQL" => new NpgsqlDesignTimeApplicationDbContextFactory().CreateDbContext([]),
            "SqlServer" => new SqlServerDesignTimeApplicationDbContextFactory().CreateDbContext([]),
            "Oracle" => new OracleDesignTimeApplicationDbContextFactory().CreateDbContext([]),
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        var assembly = db.GetService<IMigrationsAssembly>();
        var migration = assembly.CreateMigration(assembly.Migrations[current], db.Database.ProviderName!);
        var keys = migration.UpOperations.OfType<AddForeignKeyOperation>().ToArray();
        Assert.Equal(2, keys.Length);
        Assert.All(keys, key =>
        {
            Assert.Null(key.Schema);
            Assert.Null(key.PrincipalSchema);
            Assert.Equal("Assets", key.PrincipalTable);
            Assert.Equal("Id", Assert.Single(key.PrincipalColumns));
        });
        Assert.Equal(ReferentialAction.Restrict, Assert.Single(keys, k => k.Table == "Assets").OnDelete);
        Assert.Equal(ReferentialAction.SetNull, Assert.Single(keys, k => k.Table == "Device").OnDelete);
        var migrator = db.GetService<IMigrator>();
        var up = migrator.GenerateScript(previous, current);
        var down = migrator.GenerateScript(current, previous);
        Assert.All(keys, key =>
        {
            Assert.Contains(key.Name, up, StringComparison.Ordinal);
            Assert.Contains(key.Name, down, StringComparison.Ordinal);
        });
    }
}
