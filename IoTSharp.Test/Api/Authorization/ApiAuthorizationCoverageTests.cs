#nullable enable

using IoTSharp.Test;

using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using Xunit;

namespace IoTSharp.Test.Api.Authorization;

/// <summary>
/// 验证 Swagger 中受保护的 API 在没有登录凭据时不会执行到业务层。
/// </summary>
[Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
public sealed class ApiAuthorizationCoverageTests
{
    private readonly AppFixture _fixture;

    /// <summary>验证 ApiAuthorizationCoverageTests 对应的测试场景。</summary>
    public ApiAuthorizationCoverageTests(AppFixture fixture)
    {
        _fixture = fixture;
    }

    /// <summary>验证 Protected_Swagger_Operations_Reject_Anonymous_Requests 对应的测试场景。</summary>
    [Fact(Timeout = 120000)]
    public async Task Protected_Swagger_Operations_Reject_Anonymous_Requests()
    {
        using var discoveryClient = _fixture.CreateClient();
        using var document = JsonDocument.Parse(await discoveryClient.GetStringAsync("/swagger/v1/swagger.json"));
        var protectedRoutes = GetProtectedRoutes();
        var failures = new List<string>();
        var checkedOperations = 0;

        // 遍历测试数据或重试窗口，覆盖该范围内的场景。
        foreach (var path in document.RootElement.GetProperty("paths").EnumerateObject())
        {
            // 根据当前测试条件选择对应的验证路径。
            if (IsExcludedExternalOperation(path.Name))
            {
                continue;
            }

            // 遍历测试数据或重试窗口，覆盖该范围内的场景。
            foreach (var operation in path.Value.EnumerateObject())
            {
                var method = operation.Name.ToUpperInvariant();
                // 根据当前测试条件选择对应的验证路径。
                if (!protectedRoutes.Contains($"{method} {NormalizeRoute(path.Name)}"))
                {
                    continue;
                }

                checkedOperations++;
                using var client = _fixture.CreateClient();
                using var request = BuildRequest(path.Name, method, operation.Value);
                using var response = await client.SendAsync(request);
                // 根据当前测试条件选择对应的验证路径。
                if (response.StatusCode is HttpStatusCode.Unauthorized
                    or HttpStatusCode.Forbidden
                    or HttpStatusCode.BadRequest
                    or HttpStatusCode.NotFound
                    or HttpStatusCode.UnsupportedMediaType)
                {
                    continue;
                }

                var body = await response.Content.ReadAsStringAsync();
                // 根据当前测试条件选择对应的验证路径。
                if (TryReadApiCode(body, out var code)
                    && code is (int)IoTSharp.Contracts.ApiCode.NotAuthorized
                        or (int)IoTSharp.Contracts.ApiCode.LoginError
                        or (int)IoTSharp.Contracts.ApiCode.UserTokenNotAvailable)
                {
                    continue;
                }

                failures.Add($"{method} {path.Name} => {(int)response.StatusCode} {response.StatusCode} {body}");
            }
        }

        Assert.True(checkedOperations > 0, "No protected Swagger operation was matched with controller endpoint metadata.");
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    /// <summary>封装 GetProtectedRoutes 使用的测试辅助逻辑。</summary>
    private HashSet<string> GetProtectedRoutes()
    {
        return _fixture.Services
            .GetRequiredService<EndpointDataSource>()
            .Endpoints
            .OfType<RouteEndpoint>()
            .Where(endpoint => endpoint.RoutePattern.RawText is not null)
            .Where(endpoint => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is not null)
            .Where(endpoint => endpoint.Metadata.GetMetadata<IAuthorizeData>() is not null)
            .Where(endpoint => endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null)
            .SelectMany(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Select(method =>
                $"{method.ToUpperInvariant()} /{NormalizeRoute(endpoint.RoutePattern.RawText!).TrimStart('/')}") ?? Enumerable.Empty<string>())
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>封装 BuildRequest 使用的测试辅助逻辑。</summary>
    private static HttpRequestMessage BuildRequest(string path, string method, JsonElement operation)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), BuildUrl(path, operation));
        // 根据当前测试条件选择对应的验证路径。
        if (method is "POST" or "PUT" or "PATCH" or "DELETE")
        {
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        return request;
    }

    /// <summary>封装 BuildUrl 使用的测试辅助逻辑。</summary>
    private static string BuildUrl(string path, JsonElement operation)
    {
        var url = path;
        // 根据当前测试条件选择对应的验证路径。
        if (!operation.TryGetProperty("parameters", out var parameters))
        {
            return url;
        }

        var query = new List<string>();
        // 遍历测试数据或重试窗口，覆盖该范围内的场景。
        foreach (var parameter in parameters.EnumerateArray())
        {
            var name = parameter.GetProperty("name").GetString() ?? string.Empty;
            var value = SampleValue(name);
            var location = parameter.GetProperty("in").GetString();
            // 根据当前测试条件选择对应的验证路径。
            if (string.Equals(location, "path", StringComparison.OrdinalIgnoreCase))
            {
                url = url.Replace($"{{{name}}}", Uri.EscapeDataString(value), StringComparison.OrdinalIgnoreCase);
            }
            // 前一个条件未满足时，继续验证当前条件分支。
            else if (string.Equals(location, "query", StringComparison.OrdinalIgnoreCase))
            {
                query.Add($"{name}={Uri.EscapeDataString(value)}");
            }
        }

        return query.Count == 0 ? url : $"{url}?{string.Join("&", query)}";
    }

    /// <summary>验证 SampleValue 对应的测试场景。</summary>
    private static string SampleValue(string name)
    {
        // 根据当前测试条件选择对应的验证路径。
        if (name.Contains("id", StringComparison.OrdinalIgnoreCase))
        {
            return Guid.Empty.ToString();
        }

        // 根据当前测试条件选择对应的验证路径。
        if (name.Contains("begin", StringComparison.OrdinalIgnoreCase))
        {
            return DateTime.UtcNow.AddHours(-1).ToString("O");
        }

        // 根据当前测试条件选择对应的验证路径。
        if (name.Contains("end", StringComparison.OrdinalIgnoreCase))
        {
            return DateTime.UtcNow.ToString("O");
        }

        // 根据当前测试条件选择对应的验证路径。
        if (name.Contains("keys", StringComparison.OrdinalIgnoreCase))
        {
            return "temperature";
        }

        // 根据当前测试条件选择对应的验证路径。
        if (name.Contains("format", StringComparison.OrdinalIgnoreCase)
            || name.Contains("fromat", StringComparison.OrdinalIgnoreCase))
        {
            return "json";
        }

        return "test";
    }

    /// <summary>封装 TryReadApiCode 使用的测试辅助逻辑。</summary>
    private static bool TryReadApiCode(string body, out int code)
    {
        code = 0;
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("code", out var value) && value.TryGetInt32(out code);
        }
        // 捕获预期异常，继续完成当前测试的清理和断言。
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>封装 NormalizeRoute 使用的测试辅助逻辑。</summary>
    private static string NormalizeRoute(string route)
        => RouteConstraintRegex().Replace(route, "{$1}");

    /// <summary>验证 IsExcludedExternalOperation 对应的测试场景。</summary>
    private static bool IsExcludedExternalOperation(string path)
        => path.StartsWith("/api/BlobStorage", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/api/ReleasePackages", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/api/Captcha", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/api/SystemSettings/email", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/ai", StringComparison.OrdinalIgnoreCase);

    /// <summary>创建用于归一化路由约束的正则表达式。</summary>
    private static Regex RouteConstraintRegex() => new(@"\{([^}:]+):[^}]+\}", RegexOptions.Compiled);
}
