#nullable enable
using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Data;
using IoTSharp.Data.Sqlite;
using IoTSharp.Data.SonnetDB;
using IoTSharp.Services;
using IoTSharp.Services.Integrations;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using SonnetDB.EntityFrameworkCore.Extensions;
using Xunit;

namespace IoTSharp.Test.Api.Integrations;

public sealed class LaneBossBootstrapTests : IAsyncLifetime
{
    private readonly CancellationTokenSource _deadline = new(TimeSpan.FromSeconds(25));
    private readonly SqliteConnection _connection = new("Data Source=:memory:");
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("iotsharp-laneboss-");
    private readonly RSA _recipient = RSA.Create(2048);
    private readonly Tenant _tenant = new() { Name = "合成租户" };
    private ServiceProvider _services = null!;
    private CancellationToken Stop => _deadline.Token;
    private string Key => Path.Combine(_root.FullName, "test.pem");
    private string Output => Path.Combine(_root.FullName, "envelope.bin");

    public async Task InitializeAsync()
    {
        await _connection.OpenAsync(Stop);
        var services = new ServiceCollection();
        services.AddSingleton<IDataBaseModelBuilderOptions, SqliteModelBuilderOptions>();
        services.AddDbContext<ApplicationDbContext>(options => options.UseSqlite(_connection));
        services.AddSingleton(new OnlineDemoSettings(new ConfigurationBuilder().Build()));
        services.AddScoped<IntegrationApplicationService>();
        _services = services.BuildServiceProvider(validateScopes: true);
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(Stop);
        await File.WriteAllTextAsync(Key, _recipient.ExportSubjectPublicKeyInfoPem(), Stop);
    }

    private Task<int> Run(string? output = null) =>
        LaneBossBootstrap.RunAsync(_services, ["--bootstrap-laneboss", Key, output ?? Output], Stop);

    [Theory(Timeout = 30000)]
    [InlineData(false)]
    [InlineData(true)]
    public async Task SingleTenant_CreatesOneAuditedApplication_AndEncryptsForRecipientOnly(bool useSonnet)
    {
        if (useSonnet)
        {
            await _services.DisposeAsync();
            var services = new ServiceCollection();
            services.AddSingleton<IDataBaseModelBuilderOptions, SonnetDbModelBuilderOptions>();
            services.AddDbContext<ApplicationDbContext>(options =>
                options.UseSonnetDB($"Data Source={Path.Combine(_root.FullName, "control")}"));
            services.AddSingleton(new OnlineDemoSettings(new ConfigurationBuilder().Build()));
            services.AddScoped<IntegrationApplicationService>();
            _services = services.BuildServiceProvider(validateScopes: true);
        }
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.EnsureCreatedAsync(Stop);
        var product = new Product { Name = "LaneApp", Tenant = _tenant };
        db.Device.AddRange(
            new Device { Name = "A", Product = product, Tenant = _tenant },
            new Device { Name = "B", Product = product, Tenant = _tenant },
            new Device { Name = "已删除设备", Product = product, Deleted = true },
            new Device { Name = "其他产品", Product = new Product { Name = "Other" } });
        await db.SaveChangesAsync(Stop);

        Assert.Equal(0, await Run());
        var app = await db.IntegrationApplications.AsNoTracking().SingleAsync(Stop);
        Assert.Equal(_tenant.Id, app.TenantId);
        Assert.Null(app.CustomerId);
        Assert.Equal("LaneBoss", app.Name);
        Assert.Equal("device.latest.read", app.Scope);
        var log = await db.AuditLog.AsNoTracking().SingleAsync(Stop);
        Assert.Equal("local:laneboss-bootstrap", log.UserId);
        Assert.Equal(app.Id, log.ObjectID);
        var encrypted = await File.ReadAllBytesAsync(Output, Stop);
        Assert.Equal(_recipient.KeySize / 8, encrypted.Length);
        var clear = _recipient.Decrypt(encrypted, RSAEncryptionPadding.OaepSHA256);
        try
        {
            using var payload = JsonDocument.Parse(clear);
            Assert.Equal(2, payload.RootElement.EnumerateObject().Count());
            Assert.Equal(app.Id, payload.RootElement.GetProperty("clientId").GetGuid());
            var secret = payload.RootElement.GetProperty("clientSecret").GetString()!;
            var service = scope.ServiceProvider.GetRequiredService<IntegrationApplicationService>();
            Assert.NotNull(await service.AuthenticateAsync(app.Id, secret, Stop));
            Assert.False(log.ActionData.Contains(secret, StringComparison.Ordinal));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clear);
        }

        var another = Path.Combine(_root.FullName, "again.bin");
        Assert.NotEqual(0, await Run(another));
        Assert.False(File.Exists(another));
        Assert.Equal(1, await db.IntegrationApplications.CountAsync(Stop));
        Assert.Equal(1, await db.AuditLog.CountAsync(Stop));
    }

    [Theory(Timeout = 30000)]
    [InlineData("empty")]
    [InlineData("deleted-tenant")]
    [InlineData("deleted-device")]
    [InlineData("deleted-product")]
    [InlineData("gateway")]
    [InlineData("mismatch")]
    [InlineData("multiple")]
    [InlineData("missing-tenant")]
    public async Task AmbiguousOrInactiveOwner_DoesNotIssueCredential(string scenario)
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        _tenant.Deleted = scenario == "deleted-tenant";
        var product = new Product { Name = "LaneApp", Tenant = _tenant, Deleted = scenario == "deleted-product" };
        var other = new Tenant { Name = "其他租户" };
        if (scenario == "gateway")
            db.Gateway.Add(new Gateway { Name = "Gateway", Product = product, Tenant = _tenant });
        else if (scenario != "empty")
            db.Device.Add(new Device
            {
                Name = "设备", Tenant = scenario == "missing-tenant" ? null : _tenant,
                Product = product, Deleted = scenario == "deleted-device"
            });
        if (scenario is "multiple" or "mismatch")
            db.Device.Add(new Device
            {
                Name = "其他设备", Tenant = other,
                Product = scenario == "mismatch" ? product : new Product { Name = "LaneApp", Tenant = other }
            });
        await db.SaveChangesAsync(Stop);
        Assert.NotEqual(0, await Run());
        Assert.False(File.Exists(Output));
        Assert.False(await db.IntegrationApplications.AnyAsync(Stop));
        Assert.False(await db.AuditLog.AnyAsync(Stop));
    }

    [Fact(Timeout = 30000)]
    public async Task RejectsNonPublicOrWeakPemAndExistingDestination_BeforeSaving()
    {
        await using var scope = _services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        db.Device.Add(new Device { Name = "A", Product = new Product { Name = "LaneApp", Tenant = _tenant }, Tenant = _tenant });
        await db.SaveChangesAsync(Stop);
        Assert.NotEqual(0, await Run("relative.bin"));
        using var weak = RSA.Create(1024);
        await File.WriteAllTextAsync(Key, weak.ExportRSAPublicKeyPem(), Stop);
        Assert.NotEqual(0, await Run());
        await File.WriteAllTextAsync(Key, _recipient.ExportRSAPrivateKeyPem(), Stop);
        Assert.NotEqual(0, await Run());
        await File.WriteAllTextAsync(Key, _recipient.ExportRSAPublicKeyPem() + "\n" + _recipient.ExportRSAPublicKeyPem(), Stop);
        Assert.NotEqual(0, await Run());
        Assert.False(File.Exists(Output));
        await File.WriteAllTextAsync(Key, _recipient.ExportRSAPublicKeyPem(), Stop);
        await File.WriteAllTextAsync(Output, "keep", Stop);
        Assert.NotEqual(0, await Run());
        Assert.Equal("keep", await File.ReadAllTextAsync(Output, Stop));
        Assert.False(await db.IntegrationApplications.AnyAsync(Stop));
        Assert.False(await db.AuditLog.AnyAsync(Stop));
    }

    public async Task DisposeAsync()
    {
        _deadline.Dispose();
        _recipient.Dispose();
        if (_services is not null)
            await _services.DisposeAsync();
        await _connection.DisposeAsync();
        _root.Refresh();
        if (_root.Exists && _root.LinkTarget is null && _root.Name.StartsWith("iotsharp-laneboss-", StringComparison.Ordinal)
            && _root.Parent?.FullName == Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
            _root.Delete(recursive: true);
    }
}
