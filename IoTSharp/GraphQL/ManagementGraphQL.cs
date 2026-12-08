using GraphQL;
using GraphQL.Execution;
using GraphQL.Types;
using GraphQLParser.AST;
using IoTSharp.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using System;
using System.Security.Claims;

namespace IoTSharp.GraphQL;

internal static class ManagementGraphQL
{
    private const string Policy = "ManagementGraphQL";

    /// <summary>注册管理查询 schema、请求级查询服务和当前客户授权。</summary>
    internal static void AddManagementGraphQL(this IServiceCollection services)
    {
        services.AddAuthorization(options => options.AddPolicy(Policy, policy => policy
            .RequireAuthenticatedUser()
            .RequireRole(nameof(UserRole.NormalUser))
            .RequireAssertion(context =>
                HasScopeId(context.User, IoTSharpClaimTypes.Tenant)
                && HasScopeId(context.User, IoTSharpClaimTypes.Customer))));
        services.AddHttpContextAccessor();
        services.AddScoped<ManagementQueries>();
        services.AddSingleton<ManagementQueryType>();
        services.AddSingleton(typeof(ManagementPageType<,>));
        services.AddSingleton<ProductType>();
        services.AddSingleton<AssetType>();
        services.AddSingleton<DeviceItemType>();
        services.AddSingleton<EdgeNodeType>();
        services.AddSingleton<ReleasePlanTypeGraph>();
        services.AddSingleton<LatestAttributeType>();
        services.AddSingleton<AlarmSummaryType>();
        services.AddGraphQL(builder => builder
            .AddSchema<ManagementSchema>()
            .AddSystemTextJson()
            .AddDataLoader()
            // 同一查询的 resolver 共享请求范围内的 DbContext，需要串行访问。
            .AddExecutionStrategy<SerialExecutionStrategy>(OperationType.Query)
            .AddComplexityAnalyzer(options =>
            {
                options.MaxDepth = 8;
                options.MaxComplexity = 2_000;
            })
            .ConfigureExecutionOptions(options => options.Timeout = TimeSpan.FromSeconds(15)));
    }

    /// <summary>通过已认证的 HTTP POST 执行只读管理查询。</summary>
    internal static void MapManagementGraphQL(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapGraphQL("/graphql", options =>
        {
            options.HandleGet = false;
            options.HandleWebSockets = false;
            options.EnableBatchedRequests = false;
            options.ReadQueryStringOnPost = false;
        }).RequireAuthorization(Policy);
    }

    private static bool HasScopeId(ClaimsPrincipal user, string type) =>
        Guid.TryParse(user.FindFirstValue(type), out var id) && id != Guid.Empty;
}

internal sealed class ManagementSchema : Schema
{
    public ManagementSchema(IServiceProvider services, ManagementQueryType query)
        : base(services)
    {
        Query = query;
    }
}
