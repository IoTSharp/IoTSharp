using IoTSharp.Test;
using CoAP.Server.Routing;
using IoTSharp.Services.Coap;
using Microsoft.Extensions.DependencyInjection;
using System.Linq;
using Xunit;

namespace IoTSharp.Test.Transport.Coap
{
    /// <summary>集中验证 CoapPlatformRouteConventionsTests 相关的测试行为。</summary>
    public class CoapPlatformRouteConventionsTests
    {
        /// <summary>验证 RecommendedRoutesUsePlatformRouteNames 对应的测试场景。</summary>
        [Fact]
        public void RecommendedRoutesUsePlatformRouteNames()
        {
            Assert.Contains(CoapPlatformRouteConventions.RecommendedRoutes, route => route.Template == "devices/{device}/telemetry");
            Assert.Contains(CoapPlatformRouteConventions.RecommendedRoutes, route => route.Template == "devices/{device}/attributes");
            Assert.Contains(CoapPlatformRouteConventions.RecommendedRoutes, route => route.Template == "devices/{device}/alarm");
            Assert.Contains(CoapPlatformRouteConventions.RecommendedRoutes, route => route.Template == "gateways/{gateway}/telemetry");
        }

        /// <summary>封装 TryMatchAcceptsDeviceTelemetryRoute 使用的测试辅助逻辑。</summary>
        [Fact]
        public void TryMatchAcceptsDeviceTelemetryRoute()
        {
            var matched = CoapPlatformRouteConventions.TryMatch(new[] { "devices", "device-001", "telemetry" }, out var route);

            Assert.True(matched);
            Assert.Equal(CoapPlatformTargetKind.Device, route.TargetKind);
            Assert.Equal("device-001", route.TargetName);
            Assert.Equal(CoapPlatformOperation.Telemetry, route.Operation);
        }

        /// <summary>封装 TryMatchRejectsGatewayAlarmRoute 使用的测试辅助逻辑。</summary>
        [Fact]
        public void TryMatchRejectsGatewayAlarmRoute()
        {
            var matched = CoapPlatformRouteConventions.TryMatch(new[] { "gateways", "gw-001", "alarm" }, out _);

            Assert.False(matched);
        }

        /// <summary>封装 TryMatchRejectsShortPathsOutsideRouteContract 使用的测试辅助逻辑。</summary>
        [Fact]
        public void TryMatchRejectsShortPathsOutsideRouteContract()
        {
            var matched = CoapPlatformRouteConventions.TryMatch(new[] { "Telemetry" }, out _);

            Assert.False(matched);
        }

        /// <summary>验证 CoapResourceDiscoveryRegistersRecommendedPlatformRoutes 对应的测试场景。</summary>
        [Fact]
        public void CoapResourceDiscoveryRegistersRecommendedPlatformRoutes()
        {
            var services = new ServiceCollection();
            services.AddCoapResources(options => options.AddApplicationPart<DeviceCoapResource>());

            using var provider = services.BuildServiceProvider();
            var endpoints = provider.GetRequiredService<ICoapEndpointDataSource>().Endpoints;
            var templates = endpoints
                .Where(endpoint => endpoint.Method == CoAP.Method.POST)
                .Select(endpoint => endpoint.RoutePattern.Template)
                .ToArray();

            Assert.Contains("devices/{device}/telemetry", templates);
            Assert.Contains("devices/{device}/attributes", templates);
            Assert.Contains("devices/{device}/alarm", templates);
            Assert.Contains("gateways/{gateway}/telemetry", templates);
            Assert.Contains("gateways/{gateway}/attributes", templates);
            Assert.DoesNotContain("Telemetry", templates);
        }

        /// <summary>验证 CoapNetMatcherHandlesPlatformMediaNegotiation 对应的测试场景。</summary>
        [Fact]
        public void CoapNetMatcherHandlesPlatformMediaNegotiation()
        {
            var services = new ServiceCollection();
            services.AddCoapResources(options => options.AddApplicationPart<DeviceCoapResource>());

            using var provider = services.BuildServiceProvider();
            var dataSource = provider.GetRequiredService<ICoapEndpointDataSource>();
            var matcher = provider.GetRequiredService<ICoapEndpointMatcher>();

            Assert.True(matcher.TryMatch(
                new CoapEndpointMatchContext(
                    CoAP.Method.POST,
                    new[] { "devices", "device-001", "telemetry" },
                    CoAP.MediaType.ApplicationJson,
                    CoAP.MediaType.TextPlain,
                    observe: null),
                out _));

            Assert.False(matcher.TryMatch(
                new CoapEndpointMatchContext(
                    CoAP.Method.POST,
                    new[] { "devices", "device-001", "telemetry" },
                    CoAP.MediaType.ApplicationXml,
                    CoAP.MediaType.TextPlain,
                    observe: null),
                out _));
        }
    }
}
