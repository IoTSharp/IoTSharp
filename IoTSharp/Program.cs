using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Figgle;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using LettuceEncrypt;
using LettuceEncrypt.Dns.Ali;
using Figgle.Fonts;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.EventLog;
using System.Net;
using Microsoft.Extensions.DependencyInjection;
using IoTSharp.Services;
using IoTSharp.Services.Integrations;

namespace IoTSharp
{
    public class Program
    {

        public static async Task<int> Main(string[] args)
        {
            // 包括误写的 --audit-telemetry=...，审计参数无效时也不能回落到启动消费者。
            if (args.Any(arg => arg.StartsWith("--audit-telemetry", StringComparison.OrdinalIgnoreCase)))
                return await TelemetryAudit.RunAsync(args, Console.Out, Environment.GetEnvironmentVariable, default);

            InitializeProcessPaths();
            if (args.Length > 0 && args[0] == "--bootstrap-laneboss")
            {
                // 只构建依赖容器，不启动 Web、MQTT 或消息消费者，不在引导时自动迁移。
                using var deadline = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(60));
                try
                {
                    using var host = CreateHostBuilder(Array.Empty<string>())
                        .ConfigureLogging(logging => logging.ClearProviders()).Build();
                    using var scope = host.Services.CreateScope();
                    return await LaneBossBootstrap.RunAsync(scope.ServiceProvider, args, deadline.Token);
                }
                catch (Exception)
                {
                    Console.Error.WriteLine("LaneBoss 本地初始化未完成，请核对配置、应用记录与密文文件。");
                    return 1;
                }
            }
            if (args.Length == 1 && args[0] == "--online-demo-reset")
            {
                using var maintenanceHost = CreateHostBuilder(Array.Empty<string>()).Build();
                using var scope = maintenanceHost.Services.CreateScope();
                return await OnlineDemoReset.RunCommandAsync(scope.ServiceProvider);
            }
            if (args.Length == 1 && args[0] == "--online-personal-tenant")
            {
                using var maintenanceHost = CreateHostBuilder(Array.Empty<string>()).Build();
                using var scope = maintenanceHost.Services.CreateScope();
                return await OnlinePersonalTenant.RunAsync(scope.ServiceProvider);
            }
            if (args.Length == 1 && args[0] == "--online-account-maintenance")
            {
                using var maintenanceHost = CreateHostBuilder(Array.Empty<string>()).Build();
                using var scope = maintenanceHost.Services.CreateScope();
                return await OnlineAccountMaintenance.RunCommandAsync(scope.ServiceProvider);
            }
            Console.WriteLine(FiggleFonts.Doom.Render("IoTSharp"));
            await CreateHostBuilder(args).Build().RunAsync();
            return 0;
        }

        public static IHostBuilder CreateHostBuilder(string[] args) =>
            Host.CreateDefaultBuilder(args)
                .ConfigureLogging(logging =>
                {
                    // Keep EventLog available for real Windows Service hosting, but
                    // avoid local debug startup failures when the current user cannot
                    // write to the Windows Event Log source.
                    if (!HostExtension.ShouldUseWindowsService())
                    {
                        logging.AddFilter<EventLogLoggerProvider>(level => false);
                    }
                })
                .UseContentRoot(AppContext.BaseDirectory)
                .ConfigureAppConfiguration((hostingContext, configuration) =>
                {
                    var environmentName = hostingContext.HostingEnvironment.EnvironmentName;

                    // The Windows installer writes environment-specific overrides so the
                    // selected database template can stay intact while secrets live in a
                    // separate file that is easier to rotate or regenerate.
                    configuration.AddJsonFile("appsettings.Installer.json", optional: true, reloadOnChange: false);
                    configuration.AddJsonFile($"appsettings.{environmentName}.Installer.json", optional: true, reloadOnChange: false);
                })
                .ConfigureWindowsServices()
                .ConfigureWebHostDefaults(webBuilder =>
                {
                    webBuilder.UseStartup<Startup>();

                    webBuilder.UseKestrel((context, options) =>
                     {
                         var appServices = options.ApplicationServices;
                         var hostOptions = new IoTSharpHostOptions();
                         context.Configuration.Bind(hostOptions);
                         if (hostOptions.IOTSHARP_ACME)
                         {
                             ConfigureAcmeEndpoints(options, appServices, hostOptions);
                         }
                     });

                });

        private static void ConfigureAcmeEndpoints(KestrelServerOptions options, IServiceProvider appServices, IoTSharpHostOptions hostOptions)
        {
            var urls = hostOptions.ASPNETCORE_URLS;

            if (!string.IsNullOrWhiteSpace(urls))
            {
                foreach (var url in urls.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (Uri.TryCreate(url, UriKind.Absolute, out var uri))
                    {
                        ConfigureListenEndpoint(options, uri, appServices);
                    }
                }

                return;
            }

            foreach (var port in GetConfiguredPorts(hostOptions.ASPNETCORE_HTTP_PORTS))
            {
                options.ListenAnyIP(port);
            }

            foreach (var port in GetConfiguredPorts(hostOptions.ASPNETCORE_HTTPS_PORTS))
            {
                options.ListenAnyIP(port, listenOptions =>
                {
                    listenOptions.UseHttps(httpsOptions =>
                    {
                        httpsOptions.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                    });
                    listenOptions.UseLettuceEncrypt(appServices);
                });
            }
        }

        private static IEnumerable<int> GetConfiguredPorts(string value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return Enumerable.Empty<int>();
            }

            return value.Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(segment => int.TryParse(segment, out var port) ? port : (int?)null)
                .Where(port => port.HasValue)
                .Select(port => port!.Value);
        }

        private static void ConfigureListenEndpoint(KestrelServerOptions options, Uri uri, IServiceProvider appServices)
        {
            var listen = CreateListenAction(uri, appServices);

            if (string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase))
            {
                options.ListenLocalhost(uri.Port, listen);
                return;
            }

            if (IPAddress.TryParse(uri.Host, out var address))
            {
                options.Listen(address, uri.Port, listen);
                return;
            }

            options.ListenAnyIP(uri.Port, listen);
        }

        private static Action<ListenOptions> CreateListenAction(Uri uri, IServiceProvider appServices) =>
            string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)
                ? listenOptions =>
                {
                    listenOptions.UseHttps(httpsOptions =>
                    {
                        httpsOptions.ClientCertificateMode = ClientCertificateMode.RequireCertificate;
                    });
                    listenOptions.UseLettuceEncrypt(appServices);
                }
        : _ => { };

        private static void InitializeProcessPaths()
        {
            // Services inherit a system working directory on Windows. Pinning it to the
            // executable location keeps relative SQLite, certificate, and log paths stable.
            var baseDirectory = AppContext.BaseDirectory;

            if (!string.IsNullOrWhiteSpace(baseDirectory))
            {
                Directory.SetCurrentDirectory(baseDirectory);
            }
        }

    }
}
