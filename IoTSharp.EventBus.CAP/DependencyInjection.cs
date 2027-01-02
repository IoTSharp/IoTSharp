
using DotNetCore.CAP;
using DotNetCore.CAP.Dashboard;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using RabbitMQ.Client;
using Savorboard.CAP.InMemoryMessageQueue;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using IoTSharp.Contracts;
using static IoTSharp.EventBus.EventBusOption;

namespace IoTSharp.EventBus.CAP
{
    public static class DependencyInjection
    {

        private const string DashboardPolicy = "IoTSharp.CapDashboard";
        private const string DashboardPath = "/cap";

        /// <summary>在身份认证后校验整个面板路径，包括 CAP 标记为匿名的端点。</summary>
        public static IApplicationBuilder UseCAPEventBus(this IApplicationBuilder app)
        {
            var settings = app.ApplicationServices.GetRequiredService<EventBusOption>().AppSettings;
            // 与宿主的注册分支一致，除 SonnetMQ 外的默认分支也会注册 CAP。
            if (settings.EventBus == EventBusFramework.SonnetMQ || !settings.EnableCapDashboard)
                return app;

            return app.Use(async (context, next) =>
            {
                if (context.Request.Path.StartsWithSegments(DashboardPath, StringComparison.OrdinalIgnoreCase))
                {
                    var authorization = context.RequestServices.GetRequiredService<IAuthorizationService>();
                    var result = await authorization.AuthorizeAsync(context.User, context, DashboardPolicy);
                    if (!result.Succeeded)
                    {
                        context.Response.StatusCode = context.User.Identity?.IsAuthenticated == true
                            ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized;
                        return;
                    }
                }
                await next(context);
            });
        }

        public static void UserCAP(this EventBusOption opt)
        {
            var settings = opt.AppSettings;
            var healthChecks = opt.HealthChecks;
            var _EventBusStore = opt.EventBusStore;
            var _EventBusMQ = opt.EventBusMQ;
            var services = opt.services;
            services.AddTransient<ISubscriber, CapSubscriber>();
            services.AddTransient<IPublisher, CapPublisher>();
            if (settings.EnableCapDashboard)
            {
                services.AddAuthorization(options => options.AddPolicy(DashboardPolicy, policy => policy
                    .RequireAuthenticatedUser().RequireRole(nameof(UserRole.SystemAdmin))));
            }
            services.AddCap(x =>
            {
                string _hc_EventBusStore = $"{nameof(EventBusStore)}-{Enum.GetName(settings.EventBusStore)}";
                x.SucceedMessageExpiredAfter = settings.SucceedMessageExpiredAfter;
                x.ConsumerThreadCount = settings.ConsumerThreadCount;
                switch (settings.EventBusStore)
                {
                    case EventBusStore.PostgreSql:
                        x.UsePostgreSql(_EventBusStore);
                        healthChecks.AddNpgSql(_EventBusStore, name: _hc_EventBusStore);
                        break;

                    case EventBusStore.MongoDB:
                        x.UseMongoDB(_EventBusStore);  //注意，仅支持MongoDB 4.0+集群
                        healthChecks.AddMongoDb(s => new MongoDB.Driver.MongoClient(_EventBusStore), name: _hc_EventBusStore);
                        break;

                    case EventBusStore.LiteDB:
                        x.UseLiteDBStorage(_EventBusStore);
                        break;
                    case EventBusStore.MySql:
                        x.UseMySql(_EventBusStore);
                        break;
                    case EventBusStore.SqlServer:
                        x.UseSqlServer(_EventBusStore);
                        break;
                    case EventBusStore.InMemory:
                    default:
                        x.UseInMemoryStorage();
                        break;
                }
                string _hc_EventBusMQ = $"{nameof(EventBusMQ)}-{Enum.GetName(settings.EventBusMQ)}";
                switch (settings.EventBusMQ)
                {
                    case EventBusMQ.RabbitMQ:
                        var url = new Uri(_EventBusMQ);
                        x.UseRabbitMQ(cfg =>
                        {
                            cfg.ConnectionFactoryOptions = cf =>
                            {
                                cf.AutomaticRecoveryEnabled = true;
                                cf.Uri = new Uri(_EventBusMQ);
                            };
                        });
                        //amqp://guest:guest@localhost:5672
                        var connectionFactory = new ConnectionFactory()
                        {
                            Uri = new Uri(_EventBusMQ)
                        };

                        healthChecks.AddRabbitMQ(async s => await connectionFactory.CreateConnectionAsync(), name: _hc_EventBusMQ);
                        break;

                    case EventBusMQ.Kafka:
                        x.UseKafka(_EventBusMQ);
                        healthChecks.AddKafka(cfg =>
                        {
                            cfg.BootstrapServers = _EventBusMQ;
                        }, name: _hc_EventBusMQ);
                        break;

                    case EventBusMQ.AzureServiceBus:
                        x.UseAzureServiceBus(_EventBusMQ);
                        break;
                    case EventBusMQ.AmazonSQS:
                        x.UseAmazonSQS(opts =>
                        {
                            var uri = new Uri(_EventBusMQ);
                            if (!string.IsNullOrEmpty(uri.UserInfo) && uri.UserInfo?.Split(':').Length == 2)
                            {
                                var userinfo = uri.UserInfo.Split(':');
                                opts.Credentials = new Amazon.Runtime.BasicAWSCredentials(userinfo[0], userinfo[1]);
                            }
                            opts.Region = Amazon.RegionEndpoint.GetBySystemName(uri.Host);
                        });
                        break;
                    case EventBusMQ.RedisStreams:
                        x.UseRedis(_EventBusMQ);
                        break;
                    case EventBusMQ.NATS:
                        x.UseNATS(_EventBusMQ);
                        break;
                    case EventBusMQ.Pulsar:
                        x.UsePulsar(_EventBusMQ);
                        break;
                    case EventBusMQ.InMemory:
                    default:
                        x.UseInMemoryMessageQueue();
                        break;
                }
                if (settings.EnableCapDashboard)
                {
                    x.UseDashboard(options =>
                    {
                        options.AllowAnonymousExplicit = false;
                        options.PathMatch = DashboardPath;
                        options.AuthorizationPolicy = DashboardPolicy;
                    });
                }
            });
        }


    }
}
