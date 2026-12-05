#nullable enable

using IoTSharp.Test;

using System;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Dtos;
using IoTSharp.Models;
using Xunit;

namespace IoTSharp.Test.Api.Account;

/// <summary>验证前端账号管理 API 在当前 profile 下的完整用户生命周期。</summary>
[Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
public sealed class AccountApiIntegrationTests
{
    private readonly AppFixture _fixture;

    /// <summary>验证 AccountApiIntegrationTests 对应的测试场景。</summary>
    public AccountApiIntegrationTests(AppFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>验证 AccountManagement_CreatesListsReadsUpdatesLocksAndUnlocksUser 对应的测试场景。</summary>
    [Fact(Timeout = 60000)]
    public async Task AccountManagement_CreatesListsReadsUpdatesLocksAndUnlocksUser()
    {
        using var client = _fixture.CreateClient();
        await _fixture.AuthorizeClientAsync(client);
        var device = (await _fixture.CreateDeviceAsync(client, $"account-scope-{Guid.NewGuid():N}")).Data!;
        var customerId = device.Customer.Id;
        var email = $"profile-user-{Guid.NewGuid():N}@iotsharp.net";

        using var createResponse = await client.PostAsJsonAsync("/api/Account/CreateUser", new CreateUserDto
        {
            Email = email,
            Password = "P@ssw0rd",
            PhoneNumber = "18900000001",
            Customer = customerId
        });
        var created = await ReadApiResultAsync<LoginResult>(createResponse);
        Assert.Equal((int)ApiCode.Success, created.Code);

        var listed = await GetApiResultAsync<PagedData<UserItemDto>>(
            client,
            $"/api/Account/List?CustomerId={customerId}&offset=0&limit=100");
        var user = Assert.Single(listed.Data!.rows, item => item.Email == email);
        Assert.False(string.IsNullOrWhiteSpace(user.Id));

        var detail = await GetApiResultAsync<UserItemDto>(client, $"/api/Account/Get?id={Uri.EscapeDataString(user.Id)}");
        Assert.Equal(email, detail.Data!.Email);

        using var modifyResponse = await client.PutAsJsonAsync("/api/Account/Modify", new UserItemDto
        {
            Id = user.Id,
            PhoneNumber = "18900000002"
        });
        var modified = await ReadApiResultAsync<bool>(modifyResponse);
        Assert.Equal((int)ApiCode.Success, modified.Code);
        Assert.True(modified.Data);

        using var lockResponse = await client.PutAsJsonAsync("/api/Account/Lock", new LockDto
        {
            Id = Guid.Parse(user.Id),
            Opt = LockOpt.Lock
        });
        var locked = await ReadApiResultAsync<object>(lockResponse);
        Assert.Equal((int)ApiCode.Success, locked.Code);

        var lockedList = await GetApiResultAsync<PagedData<UserItemDto>>(
            client,
            $"/api/Account/List?CustomerId={customerId}&offset=0&limit=100");
        Assert.True(Assert.Single(lockedList.Data!.rows, item => item.Id == user.Id).LockoutEnabled);

        using var unlockResponse = await client.PutAsJsonAsync("/api/Account/Lock", new LockDto
        {
            Id = Guid.Parse(user.Id),
            Opt = LockOpt.Unlock
        });
        var unlocked = await ReadApiResultAsync<object>(unlockResponse);
        Assert.Equal((int)ApiCode.Success, unlocked.Code);

        var finalDetail = await GetApiResultAsync<UserItemDto>(client, $"/api/Account/Get?id={Uri.EscapeDataString(user.Id)}");
        Assert.Equal("18900000002", finalDetail.Data!.PhoneNumber);
    }

    /// <summary>封装 GetApiResultAsync 使用的测试辅助逻辑。</summary>
    private static async Task<ApiResult<T>> GetApiResultAsync<T>(HttpClient client, string uri)
    {
        using var response = await client.GetAsync(uri);
        return await ReadApiResultAsync<T>(response);
    }

    /// <summary>封装 ReadApiResultAsync 使用的测试辅助逻辑。</summary>
    private static async Task<ApiResult<T>> ReadApiResultAsync<T>(HttpResponseMessage response)
    {
        var body = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, $"{(int)response.StatusCode} {response.ReasonPhrase}: {body}");
        var result = System.Text.Json.JsonSerializer.Deserialize<ApiResult<T>>(body,
            new System.Text.Json.JsonSerializerOptions(System.Text.Json.JsonSerializerDefaults.Web));
        Assert.NotNull(result);
        return result!;
    }
}
