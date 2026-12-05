#nullable enable

using IoTSharp.Test;

using System;
using System.Collections.Generic;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;
using IoTSharp.Dtos;
using Xunit;

namespace IoTSharp.Test.Api.Smoke
{
    /// <summary>集中验证 ApiSmokeTests 相关的测试行为。</summary>
    [Collection(IntegrationTestCollectionNames.ProviderMatrixApplication)]
    public sealed class ApiSmokeTests
    {
        private readonly AppFixture _fixture;

        /// <summary>验证 ApiSmokeTests 对应的测试场景。</summary>
        public ApiSmokeTests(AppFixture fixture)
        {
            _fixture = fixture;
        }

        /// <summary>验证 All_Documented_Api_Endpoints_Do_Not_Return_Server_Error 对应的测试场景。</summary>
        [Fact]
        public async Task All_Documented_Api_Endpoints_Do_Not_Return_Server_Error()
        {
            using var discoveryClient = _fixture.CreateClient();
            using var document = JsonDocument.Parse(await discoveryClient.GetStringAsync("/swagger/v1/swagger.json"));
            var failures = new List<string>();

            // 遍历测试数据或重试窗口，覆盖该范围内的场景。
            foreach (var path in document.RootElement.GetProperty("paths").EnumerateObject())
            {
                // 遍历测试数据或重试窗口，覆盖该范围内的场景。
                foreach (var operation in path.Value.EnumerateObject())
                {
                    // 根据当前测试条件选择对应的验证路径。
                    if (IsExcludedExternalOperation(path.Name))
                    {
                        continue;
                    }

                    using var client = _fixture.CreateClient();
                    await _fixture.AuthorizeClientAsync(client);

                    using var request = await BuildRequestAsync(path.Name, operation.Name, operation.Value);
                    using var response = await client.SendAsync(request);

                    // 根据当前测试条件选择对应的验证路径。
                    if ((int)response.StatusCode >= 500)
                    {
                        failures.Add($"{operation.Name.ToUpperInvariant()} {path.Name} => {(int)response.StatusCode} {response.StatusCode}");
                    }
                }
            }

            Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
        }

        /// <summary>验证 IsExcludedExternalOperation 对应的测试场景。</summary>
        private static bool IsExcludedExternalOperation(string path)
            => path.StartsWith("/api/BlobStorage", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/api/ReleasePackages", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/api/Captcha", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("/api/SystemSettings/email", StringComparison.OrdinalIgnoreCase)
                || path.Contains("/ai", StringComparison.OrdinalIgnoreCase);

        /// <summary>封装 BuildRequestAsync 使用的测试辅助逻辑。</summary>
        private async Task<HttpRequestMessage> BuildRequestAsync(string path, string method, JsonElement operation)
        {
            var request = new HttpRequestMessage(new HttpMethod(method.ToUpperInvariant()), BuildUrl(path, operation));

            // 按当前测试输入选择对应的协议或业务处理路径。
            switch (method.ToUpperInvariant())
            {
                // 覆盖当前枚举值对应的测试行为。
                case "POST":
                // 覆盖当前枚举值对应的测试行为。
                case "PUT":
                // 覆盖当前枚举值对应的测试行为。
                case "PATCH":
                // 覆盖当前枚举值对应的测试行为。
                case "DELETE":
                    var content = await BuildRequestBodyAsync(path, method);
                    // 根据当前测试条件选择对应的验证路径。
                    if (content is not null)
                    {
                        request.Content = content;
                    }
                    break;
            }

            return request;
        }

        /// <summary>封装 BuildRequestBodyAsync 使用的测试辅助逻辑。</summary>
        private async Task<HttpContent?> BuildRequestBodyAsync(string path, string method)
        {
            // 根据当前测试条件选择对应的验证路径。
            if (path.Equals("/api/Installer/Install", StringComparison.OrdinalIgnoreCase))
            {
                return JsonContent.Create(new InstallDto
                {
                    CustomerEMail = "customer@iotsharp.net",
                    CustomerName = "customer_test",
                    Email = "admin@iotsharp.net",
                    Password = "P@ssw0rd",
                    PhoneNumber = "18900000000",
                    TenantEMail = "tenant@iotsharp.net",
                    TenantName = "tenant_test"
                });
            }

            // 根据当前测试条件选择对应的验证路径。
            if (path.Equals("/api/Account/Login", StringComparison.OrdinalIgnoreCase))
            {
                using var client = _fixture.CreateClient();
                var captchaClientId = Guid.NewGuid().ToString("N");
                await client.GetAsync($"/api/Captcha/Index?clientid={captchaClientId}");

                return JsonContent.Create(new
                {
                    userName = "admin@iotsharp.net",
                    password = "P@ssw0rd",
                    captchaClientId,
                    captchaMove = 100
                });
            }

            // 根据当前测试条件选择对应的验证路径。
            if (path.Contains("/api/Devices", StringComparison.OrdinalIgnoreCase) && method.Equals("post", StringComparison.OrdinalIgnoreCase))
            {
                return JsonContent.Create(new
                {
                    deviceType = 0,
                    name = $"smoke-{Guid.NewGuid():N}",
                    timeout = 30
                });
            }

            // 根据当前测试条件选择对应的验证路径。
            if (path.Equals("/api/Captcha/Vertify", StringComparison.OrdinalIgnoreCase))
            {
                return JsonContent.Create(new { move = 100, action = Array.Empty<int>() });
            }

            return new StringContent("{}", Encoding.UTF8, "application/json");
        }

        /// <summary>封装 BuildUrl 使用的测试辅助逻辑。</summary>
        private static string BuildUrl(string path, JsonElement operation)
        {
            var url = path;
            // 根据当前测试条件选择对应的验证路径。
            if (operation.TryGetProperty("parameters", out var parameters))
            {
                var query = new List<string>();
                // 遍历测试数据或重试窗口，覆盖该范围内的场景。
                foreach (var parameter in parameters.EnumerateArray())
                {
                    var name = parameter.GetProperty("name").GetString() ?? string.Empty;
                    var value = GetSampleValue(name);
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

                // 根据当前测试条件选择对应的验证路径。
                if (query.Count > 0)
                {
                    url = $"{url}?{string.Join("&", query)}";
                }
            }

            return url;
        }

        /// <summary>封装 GetSampleValue 使用的测试辅助逻辑。</summary>
        private static string GetSampleValue(string name)
        {
            // 根据当前测试条件选择对应的验证路径。
            if (name.Contains("access_token", StringComparison.OrdinalIgnoreCase))
            {
                return "smoke-token";
            }

            // 根据当前测试条件选择对应的验证路径。
            if (name.Contains("id", StringComparison.OrdinalIgnoreCase))
            {
                return Guid.Empty.ToString();
            }

            // 根据当前测试条件选择对应的验证路径。
            if (name.Contains("keys", StringComparison.OrdinalIgnoreCase))
            {
                return "temperature";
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
            if (name.Contains("format", StringComparison.OrdinalIgnoreCase) || name.Contains("fromat", StringComparison.OrdinalIgnoreCase))
            {
                return "json";
            }

            // 根据当前测试条件选择对应的验证路径。
            if (name.Contains("dataSide", StringComparison.OrdinalIgnoreCase))
            {
                return "server";
            }

            // 根据当前测试条件选择对应的验证路径。
            if (name.Contains("clientid", StringComparison.OrdinalIgnoreCase))
            {
                return Guid.NewGuid().ToString("N");
            }

            return "test";
        }
    }
}
