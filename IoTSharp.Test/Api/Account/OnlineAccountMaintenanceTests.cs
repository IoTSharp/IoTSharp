#nullable enable

using IoTSharp.Test;
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.SonnetDB;
using IoTSharp.Services;
using IoTSharp.Controllers;
using IoTSharp.Dtos;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Xunit;

namespace IoTSharp.Test.Api.Account;

/// <summary>集中验证 OnlineAccountMaintenanceTests 相关的测试行为。</summary>
public sealed class OnlineAccountMaintenanceTests : IAsyncLifetime
{
    private ServiceProvider _provider = null!;
    private IServiceScope _scope = null!;
    private UserManager<IdentityUser> _users = null!;
    private OnlineAccountMaintenance _maintenance = null!;
    private ApplicationDbContext _context = null!;

    /// <summary>管理测试运行资源的初始化、启动、重启或释放过程。</summary>
    public async Task InitializeAsync()
    {
        var services = new ServiceCollection();
        var database = Guid.NewGuid().ToString("N");
        services.AddLogging();
        services.AddEntityFrameworkInMemoryDatabase();
        services.AddSingleton<IDataBaseModelBuilderOptions, SonnetDbModelBuilderOptions>();
        services.AddDbContext<ApplicationDbContext>((provider, options) => options.UseInMemoryDatabase(database).UseInternalServiceProvider(provider));
        services.AddIdentityCore<IdentityUser>().AddRoles<IdentityRole>().AddEntityFrameworkStores<ApplicationDbContext>();
        _provider = services.BuildServiceProvider();
        _scope = _provider.CreateScope();
        _context = _scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        _users = _scope.ServiceProvider.GetRequiredService<UserManager<IdentityUser>>();
        var roles = _scope.ServiceProvider.GetRequiredService<RoleManager<IdentityRole>>();
        // 遍历测试数据或重试窗口，覆盖该范围内的场景。
        foreach (var role in Enum.GetNames<UserRole>()) Assert.True((await roles.CreateAsync(new IdentityRole(role))).Succeeded);
        var admin = new IdentityUser { UserName = "demo@iotsharp.net", Email = "demo@iotsharp.net" };
        Assert.True((await _users.CreateAsync(admin, "OriginalAdmin1!")).Succeeded);
        Assert.True((await _users.AddToRoleAsync(admin, nameof(UserRole.SystemAdmin))).Succeeded);
        Assert.True((await _users.CreateAsync(new IdentityUser { UserName = "customer@example.test", Email = "customer@example.test" }, "CustomerPass1!")).Succeeded);
        _maintenance = new OnlineAccountMaintenance(_context, _users);
    }

    /// <summary>管理测试运行资源的初始化、启动、重启或释放过程。</summary>
    public Task DisposeAsync()
    {
        _scope.Dispose();
        _provider.Dispose();
        return Task.CompletedTask;
    }

    /// <summary>验证 DemoAdministrator_CannotLockOrModifyPlatformAdministrator 对应的测试场景。</summary>
    [Fact]
    public async Task DemoAdministrator_CannotLockOrModifyPlatformAdministrator()
    {
        var receipt = await BootstrapAsync();
        var customer = Assert.Single(_context.Customer);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.NameIdentifier, receipt.DemoUserId),
            new Claim(ClaimTypes.Role, nameof(UserRole.CustomerAdmin)),
            new Claim(ClaimTypes.Role, nameof(UserRole.TenantAdmin)),
            new Claim(IoTSharpClaimTypes.Tenant, receipt.DemoTenantId),
            new Claim(IoTSharpClaimTypes.Customer, customer.Id.ToString())
        ], "test"));
        var controller = CreateAccountController(principal);
        var admin = (await _users.FindByIdAsync(receipt.AdminUserId!))!;
        var result = await controller.Lock(new LockDto { Id = Guid.Parse(admin.Id), Opt = LockOpt.Lock });
        Assert.Equal((int)ApiCode.DoNotAllow, result.Code);
        var modified = await controller.Modify(new UserItemDto { Id = admin.Id, PhoneNumber = "12345678901" });
        Assert.Equal((int)ApiCode.DoNotAllow, modified.Code);
        Assert.Null(admin.PhoneNumber);
        Assert.Null(admin.LockoutEnd);
    }

    /// <summary>验证 PublicRegistration_CannotJoinAnExistingTenantByKnowingItsEmail 对应的测试场景。</summary>
    [Fact]
    public async Task PublicRegistration_CannotJoinAnExistingTenantByKnowingItsEmail()
    {
        var receipt = await BootstrapAsync();
        var controller = CreateAccountController(new ClaimsPrincipal());
        using var verification = new TenantEmailVerification();
        const string requestEmail = "uninvited@example.test";
        var challenge = verification.Reserve(OnlineAccountMaintenance.DemoName)!;
        verification.MarkDelivered(challenge);
        var result = await controller.Create(new TenantApplicationDto
        {
            Email = requestEmail,
            Password = "NewCustomer1!",
            TenantName = "uninvited",
            VerificationCode = challenge.Code,
            PhoneNumber = "18900000000"
        }, verification, CancellationToken.None);
        Assert.Equal((int)ApiCode.InValidData, result.Code);
        Assert.Null(await _users.FindByNameAsync(requestEmail));
        Assert.Single(_context.Tenant);
        Assert.NotNull(await _users.FindByIdAsync(receipt.DemoUserId));
    }

    /// <summary>验证 CustomerAdministrator_CreatesOnlyNormalUsersWithinOwnCustomer 对应的测试场景。</summary>
    [Fact]
    public async Task CustomerAdministrator_CreatesOnlyNormalUsersWithinOwnCustomer()
    {
        var receipt = await BootstrapAsync();
        var customer = Assert.Single(_context.Customer);
        var principal = new ClaimsPrincipal(new ClaimsIdentity([
            new Claim(ClaimTypes.Role, nameof(UserRole.CustomerAdmin)),
            new Claim(IoTSharpClaimTypes.Tenant, receipt.DemoTenantId),
            new Claim(IoTSharpClaimTypes.Customer, customer.Id.ToString())
        ], "test"));
        var controller = CreateAccountController(principal);
        var result = await controller.PostAccount(new CreateUserInput
        {
            Email = "invited@example.test",
            Password = "InvitedUser1!",
            CustomerId = customer.Id
        });
        Assert.Equal((int)ApiCode.Success, result.Code);
        var invited = (await _users.FindByNameAsync("invited@example.test"))!;
        Assert.Equal([nameof(UserRole.NormalUser)], await _users.GetRolesAsync(invited));
        var otherTenant = new Tenant { Name = "other", Email = "other@example.test" };
        var otherCustomer = new Customer { Name = "other", Email = "other@example.test", Tenant = otherTenant };
        _context.Customer.Add(otherCustomer);
        await _context.SaveChangesAsync();
        var denied = await controller.PostAccount(new CreateUserInput
        {
            Email = "cross-tenant@example.test",
            Password = "InvitedUser1!",
            CustomerId = otherCustomer.Id
        });
        Assert.Equal((int)ApiCode.DoNotAllow, denied.Code);
        Assert.Null(await _users.FindByNameAsync("cross-tenant@example.test"));
    }

    /// <summary>验证 PublicRegistration_CreatesIndependentTenantWithoutSystemAdministrator 对应的测试场景。</summary>
    [Fact]
    public async Task PublicRegistration_CreatesIndependentTenantWithoutSystemAdministrator()
    {
        var controller = CreateAccountController(new ClaimsPrincipal());
        using var verification = new TenantEmailVerification();
        const string email = "new@example.test";
        var challenge = verification.Reserve(email)!;
        verification.MarkDelivered(challenge);
        var result = await controller.Create(new TenantApplicationDto
        {
            Email = email,
            Password = "NewCustomer1!",
            TenantName = "new",
            VerificationCode = challenge.Code,
            PhoneNumber = "18900000000"
        }, verification, CancellationToken.None);
        Assert.Equal((int)ApiCode.Success, result.Code);
        var user = (await _users.FindByNameAsync(email))!;
        Assert.True(user.EmailConfirmed);
        Assert.True(await _users.IsInRoleAsync(user, nameof(UserRole.TenantAdmin)));
        Assert.True(await _users.IsInRoleAsync(user, nameof(UserRole.CustomerAdmin)));
        Assert.False(await _users.IsInRoleAsync(user, nameof(UserRole.SystemAdmin)));
        var tenant = Assert.Single(_context.Tenant);
        var customer = Assert.Single(_context.Customer);
        var claims = await _users.GetClaimsAsync(user);
        Assert.Equal(tenant.Id.ToString(), Assert.Single(claims, c => c.Type == IoTSharpClaimTypes.Tenant).Value);
        Assert.Equal(customer.Id.ToString(), Assert.Single(claims, c => c.Type == IoTSharpClaimTypes.Customer).Value);
    }

    /// <summary>验证 SystemEmailSettings_PersistsAndDoesNotReturnSmtpCredential 对应的测试场景。</summary>
    [Fact]
    public void SystemEmailSettings_PersistsAndDoesNotReturnSmtpCredential()
    {
        var directory = Directory.CreateTempSubdirectory("IoTSharp.Test-SystemEmail-");
        try
        {
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["SystemEmail:StateDirectory"] = directory.FullName
                })
                .Build();
            const string credential = "only-used-in-this-smtp-fixture";
            var controller = new SystemSettingsController(new SystemEmailSettings(configuration));
            var request = new SystemEmailSettingsDto
            {
                Host = "smtp.example.test",
                Username = "mailer@example.test",
                SenderAddress = "mailer@example.test",
                Password = credential
            };
            Assert.Equal((int)ApiCode.Success, controller.SetEmail(request).Code);
            Assert.DoesNotContain(credential, File.ReadAllText(Path.Combine(directory.FullName, "smtp.protected")));

            var afterRestart = new SystemEmailSettings(configuration);
            controller = new SystemSettingsController(afterRestart);
            var view = controller.GetEmail().Data;
            Assert.True(view.HasPassword);
            Assert.DoesNotContain(credential, System.Text.Json.JsonSerializer.Serialize(view));
            request.Password = null!;
            request.Port = 587;
            request.ImplicitTls = false;
            Assert.Equal((int)ApiCode.Success, controller.SetEmail(request).Code);
            Assert.Equal(587, afterRestart.Read().Port);
            Assert.Equal(credential, afterRestart.Read().Password);
        }
        // 无论测试结果如何，都执行必要的资源清理。
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    /// <summary>验证 Bootstrap_PreservesAdminIdentityAndCreatesIsolatedNonSystemDemo 对应的测试场景。</summary>
    [Fact]
    public async Task Bootstrap_PreservesAdminIdentityAndCreatesIsolatedNonSystemDemo()
    {
        var previousAdminId = (await _users.FindByNameAsync("demo@iotsharp.net"))!.Id;
        var receipt = await BootstrapAsync();
        var admin = (await _users.FindByNameAsync(OnlineAccountMaintenance.AdminName))!;
        var demo = (await _users.FindByIdAsync(receipt.DemoUserId))!;
        Assert.Equal(previousAdminId, receipt.AdminUserId);
        Assert.True(await _users.CheckPasswordAsync(admin, "operator-chosen1"));
        Assert.True(_users.Options.Password.RequireUppercase);
        Assert.Null(await _users.FindByNameAsync("demo@iotsharp.net"));
        Assert.False(await _users.IsInRoleAsync(demo, nameof(UserRole.SystemAdmin)));
        Assert.True(await _users.IsInRoleAsync(demo, nameof(UserRole.TenantAdmin)));
        Assert.Equal(OnlineAccountMaintenance.DemoName, Assert.Single(_context.Tenant).Email);
        Assert.Single(_context.Relationship);
    }

    /// <summary>验证 ResetDemo_RestoresRenamedAccountWithoutChangingOtherCredentialsOrData 对应的测试场景。</summary>
    [Fact]
    public async Task ResetDemo_RestoresRenamedAccountWithoutChangingOtherCredentialsOrData()
    {
        var receipt = await BootstrapAsync();
        var before = await OtherCredentialsAsync(receipt.DemoUserId);
        var demo = (await _users.FindByIdAsync(receipt.DemoUserId))!;
        Assert.True((await _users.ChangePasswordAsync(demo, "DemoOriginal1!", "ChangedDemo2!")).Succeeded);
        demo.UserName = "changed@example.test";
        demo.Email = "changed@example.test";
        Assert.True((await _users.UpdateAsync(demo)).Succeeded);
        var tenantCount = await _context.Tenant.CountAsync();
        var customerCount = await _context.Customer.CountAsync();

        await _maintenance.ExecuteAsync(new OnlineAccountMaintenance.Request
        {
            Mode = "reset-demo",
            DemoUserId = receipt.DemoUserId,
            DemoTenantId = receipt.DemoTenantId,
            DemoPassword = "DemoOriginal1!"
        });

        Assert.Equal(before, await OtherCredentialsAsync(receipt.DemoUserId));
        Assert.True(await _users.CheckPasswordAsync(demo, "DemoOriginal1!"));
        Assert.Equal(OnlineAccountMaintenance.DemoName, demo.UserName);
        Assert.Equal(OnlineAccountMaintenance.DemoName, demo.Email);
        Assert.Equal(tenantCount, await _context.Tenant.CountAsync());
        Assert.Equal(customerCount, await _context.Customer.CountAsync());
    }

    /// <summary>验证 ResetDemo_RejectsAdministratorIdBeforeChangingItsPassword 对应的测试场景。</summary>
    [Fact]
    public async Task ResetDemo_RejectsAdministratorIdBeforeChangingItsPassword()
    {
        var receipt = await BootstrapAsync();
        var admin = (await _users.FindByIdAsync(receipt.AdminUserId!))!;
        var previousHash = admin.PasswordHash;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _maintenance.ExecuteAsync(new OnlineAccountMaintenance.Request
        {
            Mode = "reset-demo",
            DemoUserId = admin.Id,
            DemoTenantId = receipt.DemoTenantId,
            DemoPassword = "DemoOriginal1!"
        }));
        Assert.Equal(previousHash, admin.PasswordHash);
    }

    /// <summary>验证 ResetDemo_RejectsChangedTenantBinding 对应的测试场景。</summary>
    [Fact]
    public async Task ResetDemo_RejectsChangedTenantBinding()
    {
        var receipt = await BootstrapAsync();
        var demo = (await _users.FindByIdAsync(receipt.DemoUserId))!;
        var previousHash = demo.PasswordHash;
        await Assert.ThrowsAsync<InvalidOperationException>(() => _maintenance.ExecuteAsync(new OnlineAccountMaintenance.Request
        {
            Mode = "reset-demo",
            DemoUserId = demo.Id,
            DemoTenantId = Guid.NewGuid().ToString(),
            DemoPassword = "DemoOriginal1!"
        }));
        Assert.Equal(previousHash, demo.PasswordHash);
    }

    /// <summary>验证 ExecuteAsync 对应的测试场景。</summary>
    private Task<OnlineAccountMaintenance.Receipt> BootstrapAsync() => _maintenance.ExecuteAsync(new OnlineAccountMaintenance.Request
    {
        Mode = "bootstrap",
        DemoPassword = "DemoOriginal1!",
        AdminPassword = "operator-chosen1"
    });

    /// <summary>创建带有指定身份上下文的账户控制器。</summary>
    private AccountController CreateAccountController(ClaimsPrincipal principal) => new(
        _users, null!, NullLogger<AccountController>.Instance, _context, Options.Create(new AppSettings()), null!)
    {
        ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { User = principal } }
    };

    /// <summary>验证 Where 对应的测试场景。</summary>
    private async Task<string[]> OtherCredentialsAsync(string demoId) => await _context.Users.Where(u => u.Id != demoId)
        .OrderBy(u => u.Id).Select(u => u.Id + ":" + u.UserName + ":" + u.PasswordHash + ":" + u.SecurityStamp).ToArrayAsync();
}
