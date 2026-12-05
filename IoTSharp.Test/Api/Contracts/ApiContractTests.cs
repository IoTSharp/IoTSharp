#nullable enable

using IoTSharp.Test;

using Microsoft.AspNetCore.Mvc.Controllers;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.Routing.Patterns;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Threading.Tasks;
using Xunit;

namespace IoTSharp.Test.Api.Contracts
{
    /// <summary>集中验证 ApiContractTests 相关的测试行为。</summary>
    [Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
    public sealed class ApiContractTests
    {
        private readonly AppFixture _fixture;

        /// <summary>验证 ApiContractTests 对应的测试场景。</summary>
        public ApiContractTests(AppFixture fixture)
        {
            _fixture = fixture;
        }

        /// <summary>验证 OpenApi_Documents_All_Controller_Api_Endpoints 对应的测试场景。</summary>
        [Fact]
        public async Task OpenApi_Documents_All_Controller_Api_Endpoints()
        {
            using var client = _fixture.CreateClient();
            using var document = JsonDocument.Parse(await client.GetStringAsync("/swagger/v1/swagger.json"));
            var openApiOperations = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // 遍历测试数据或重试窗口，覆盖该范围内的场景。
            foreach (var path in document.RootElement.GetProperty("paths").EnumerateObject())
            {
                // 遍历测试数据或重试窗口，覆盖该范围内的场景。
                foreach (var operation in path.Value.EnumerateObject())
                {
                    openApiOperations.Add($"{operation.Name.ToUpperInvariant()} {path.Name}");
                }
            }

            var routeOperations = _fixture.Services
                .GetRequiredService<EndpointDataSource>()
                .Endpoints
                .OfType<RouteEndpoint>()
                .Where(endpoint => endpoint.RoutePattern.RawText is not null)
                .Where(endpoint => endpoint.Metadata.GetMetadata<ControllerActionDescriptor>() is not null)
                .SelectMany(endpoint => endpoint.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods.Select(method =>
                    $"{method.ToUpperInvariant()} /{NormalizeRoute(endpoint.RoutePattern)}") ?? Enumerable.Empty<string>())
                .Where(route => route.Contains(" /api/", StringComparison.OrdinalIgnoreCase))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var missing = routeOperations.Where(route => !openApiOperations.Contains(route)).OrderBy(route => route).ToArray();
            Assert.True(missing.Length == 0, string.Join(Environment.NewLine, missing));
        }

        /// <summary>封装 NormalizeRoute 使用的测试辅助逻辑。</summary>
        private static string NormalizeRoute(RoutePattern pattern)
        {
            var rawText = pattern.RawText ?? string.Empty;
            return RouteConstraintRegex().Replace(rawText.Replace("{*", "{"), "{$1}");
        }

        /// <summary>创建用于归一化路由约束的正则表达式。</summary>
        private static Regex RouteConstraintRegex() => new(@"\{([^}:]+):[^}]+\}", RegexOptions.Compiled);
    }
}
