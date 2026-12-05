#nullable enable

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

namespace IoTSharp.Test;

/// <summary>
/// 验证 Swagger 中受保护的 API 在没有登录凭据时不会执行到业务层。
/// </summary>
[Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
public sealed class ApiAuthorizationCoverageTests
{
    private readonly AppFixture _fixture;

    public ApiAuthorizationCoverageTests(AppFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact(Timeout = 120000)]
    public async Task Protected_Swagger_Operations_Reject_Anonymous_Requests()
    {
        using var discoveryClient = _fixture.CreateClient();
        using var document = JsonDocument.Parse(await discoveryClient.GetStringAsync("/swagger/v1/swagger.json"));
        var protectedRoutes = GetProtectedRoutes();
        var failures = new List<string>();
        var checkedOperations = 0;

        foreach (var path in document.RootElement.GetProperty("paths").EnumerateObject())
        {
            if (IsExcludedExternalOperation(path.Name))
            {
                continue;
            }

            foreach (var operation in path.Value.EnumerateObject())
            {
                var method = operation.Name.ToUpperInvariant();
                if (!protectedRoutes.Contains($"{method} {NormalizeRoute(path.Name)}"))
                {
                    continue;
                }

                checkedOperations++;
                using var client = _fixture.CreateClient();
                using var request = BuildRequest(path.Name, method, operation.Value);
                using var response = await client.SendAsync(request);
                if (response.StatusCode is HttpStatusCode.Unauthorized
                    or HttpStatusCode.Forbidden
                    or HttpStatusCode.BadRequest
                    or HttpStatusCode.NotFound
                    or HttpStatusCode.UnsupportedMediaType)
                {
                    continue;
                }

                var body = await response.Content.ReadAsStringAsync();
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

    private static HttpRequestMessage BuildRequest(string path, string method, JsonElement operation)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), BuildUrl(path, operation));
        if (method is "POST" or "PUT" or "PATCH" or "DELETE")
        {
            request.Content = new StringContent("{}", Encoding.UTF8, "application/json");
        }

        return request;
    }

    private static string BuildUrl(string path, JsonElement operation)
    {
        var url = path;
        if (!operation.TryGetProperty("parameters", out var parameters))
        {
            return url;
        }

        var query = new List<string>();
        foreach (var parameter in parameters.EnumerateArray())
        {
            var name = parameter.GetProperty("name").GetString() ?? string.Empty;
            var value = SampleValue(name);
            var location = parameter.GetProperty("in").GetString();
            if (string.Equals(location, "path", StringComparison.OrdinalIgnoreCase))
            {
                url = url.Replace($"{{{name}}}", Uri.EscapeDataString(value), StringComparison.OrdinalIgnoreCase);
            }
            else if (string.Equals(location, "query", StringComparison.OrdinalIgnoreCase))
            {
                query.Add($"{name}={Uri.EscapeDataString(value)}");
            }
        }

        return query.Count == 0 ? url : $"{url}?{string.Join("&", query)}";
    }

    private static string SampleValue(string name)
    {
        if (name.Contains("id", StringComparison.OrdinalIgnoreCase))
        {
            return Guid.Empty.ToString();
        }

        if (name.Contains("begin", StringComparison.OrdinalIgnoreCase))
        {
            return DateTime.UtcNow.AddHours(-1).ToString("O");
        }

        if (name.Contains("end", StringComparison.OrdinalIgnoreCase))
        {
            return DateTime.UtcNow.ToString("O");
        }

        if (name.Contains("keys", StringComparison.OrdinalIgnoreCase))
        {
            return "temperature";
        }

        if (name.Contains("format", StringComparison.OrdinalIgnoreCase)
            || name.Contains("fromat", StringComparison.OrdinalIgnoreCase))
        {
            return "json";
        }

        return "test";
    }

    private static bool TryReadApiCode(string body, out int code)
    {
        code = 0;
        try
        {
            using var document = JsonDocument.Parse(body);
            return document.RootElement.TryGetProperty("code", out var value) && value.TryGetInt32(out code);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static string NormalizeRoute(string route)
        => RouteConstraintRegex().Replace(route, "{$1}");

    private static bool IsExcludedExternalOperation(string path)
        => path.StartsWith("/api/BlobStorage", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/api/ReleasePackages", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/api/Captcha", StringComparison.OrdinalIgnoreCase)
            || path.StartsWith("/api/SystemSettings/email", StringComparison.OrdinalIgnoreCase)
            || path.Contains("/ai", StringComparison.OrdinalIgnoreCase);

    private static Regex RouteConstraintRegex() => new(@"\{([^}:]+):[^}]+\}", RegexOptions.Compiled);
}
