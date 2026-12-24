using EasyCaching.Core.Configurations;
using EasyCaching.Serialization.SystemTextJson.Configurations;
using HealthChecks.UI.Client;
using IoTSharp.Contracts;
using IoTSharp.Data;
using IoTSharp.Data.Extensions;
using IoTSharp.Data.SonnetDB;
using IoTSharp.Data.TimeSeries;
using IoTSharp.EventBus;
using IoTSharp.EventBus.CAP;
using IoTSharp.EventBus.SonnetMQ;
using IoTSharp.FlowRuleEngine;
using IoTSharp.Gateways;
using IoTSharp.GraphQL;
using IoTSharp.HealthChecks;
using IoTSharp.Interpreter;
using IoTSharp.McpTools;
using IoTSharp.Services;
using IoTSharp.Services.Coap;
using IoTSharp.Services.Integrations;
using IoTSharp.TaskActions;
using IoTSharp.Storage;
using Jdenticon.AspNetCore;
using Jdenticon.Rendering;
using LettuceEncrypt;
using LettuceEncrypt.Dns.Ali;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using ModelContextProtocol.Server;
using MQTTnet.AspNetCore;
using Quartz;
using Quartz.AspNetCore;
using SonnetDB.Quartz;
using Storage.Net;
using System;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace IoTSharp
{
    public class Startup
    {
        public Startup(IConfiguration configuration)
        {
            Configuration = configuration;
        }

        public IConfiguration Configuration { get; private set; }

        // This method gets called by the runtime. Use this method to add services to the container.
        public void ConfigureServices(IServiceCollection services)
        {
            System.Text.Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            var settings = new AppSettings();
            Configuration.Bind(settings);
            var jwtKey = RequireJwtKey(settings.JwtKey);
            var jwtIssuer = RequireSetting(settings.JwtIssuer, nameof(AppSettings.JwtIssuer));
            var jwtAudience = RequireSetting(settings.JwtAudience, nameof(AppSettings.JwtAudience));
            var certificateSettings = new SystemCertificateSettings(Configuration);
            certificateSettings.Apply(settings.MqttBroker);
            var hostOptions = new IoTSharpHostOptions();
            Configuration.Bind(hostOptions);
            services.Configure<HostOptions>(options =>
            {
                options.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore;
            });
            services.AddSingleton(certificateSettings);
            services.Configure<AppSettings>(setting =>
            {
                Configuration.Bind(setting);
                setting.MqttBroker = settings.MqttBroker;
            });
            var healthChecksUI = services.AddHealthChecksUI(setup =>
            {
                setup.SetHeaderText("IoTSharp HealthChecks");
                //Maximum history entries by endpoint
                setup.MaximumHistoryEntriesPerEndpoint(50);
                setup.AddIoTSharpHealthCheckEndpoint(hostOptions);
            });

            var healthChecks = services.AddHealthChecks()
                .AddCheck(
                    "self",
                    () => HealthCheckResult.Healthy("IoTSharp 进程正在运行。"),
                    tags: new[] { "live" })
                .AddDiskStorageHealthCheck(dso =>
                {
                    System.IO.DriveInfo.GetDrives()
                        .Where(d => d.DriveType == System.IO.DriveType.Fixed && d.DriveFormat != "overlay" && !d.Name.StartsWith("/sys"))
                        .Select(f => f.Name).Distinct().ToList()
                        .ForEach(f => dso.AddDrive(f));
                }, name: "Disk Storage");

            switch (settings.DataBase)
            {
                case DataBaseType.MySql:
                    services.ConfigureMySql(GetConnectionString(settings, "IoTSharp"), settings.DbContextPoolSize, healthChecks, healthChecksUI);
                    break;

                case DataBaseType.SqlServer:
                    services.ConfigureSqlServer(GetConnectionString(settings, "IoTSharp"), settings.DbContextPoolSize, healthChecks, healthChecksUI);
                    break;

                case DataBaseType.Oracle:
                    services.ConfigureOracle(GetConnectionString(settings, "IoTSharp"), settings.DbContextPoolSize, healthChecks, healthChecksUI);
                    break;

                case DataBaseType.Sqlite:
                    services.ConfigureSqlite(GetConnectionString(settings, "IoTSharp"), settings.DbContextPoolSize, healthChecks, healthChecksUI);
                    break;
                case DataBaseType.InMemory:
                    services.ConfigureInMemory(settings.DbContextPoolSize, healthChecksUI);
                    settings.TelemetryStorage = TelemetryStorage.SingleTable;
                    break;
                case DataBaseType.ClickHouse:
                    services.ConfigureClickHouse(GetConnectionString(settings, "IoTSharp"), settings.DbContextPoolSize, healthChecks, healthChecksUI);
                    settings.TelemetryStorage = TelemetryStorage.SingleTable;
                    break;
                case DataBaseType.SonnetDB:
                    services.ConfigureSonnetDB(GetConnectionString(settings, "IoTSharp"), settings.DbContextPoolSize, healthChecks, healthChecksUI);
                    if (Configuration.GetValue<bool>("SonnetMQ:AttributeDeltaCacheEnabled"))
                    {
                        if (settings.EventBus != EventBusFramework.SonnetMQ
                            || Configuration.GetValue<bool>("SonnetMQ:AttributeWatermarkBatchEnabled"))
                            throw new InvalidOperationException("差量缓存要求使用 SonnetMQ，不能与集合时间更新同时启用。");
                        var clockRoot = Configuration["SonnetMQ:AttributeObservationPath"];
                        int capacity = Configuration.GetValue<int>("SonnetMQ:AttributeCacheMaxKeys", 524288);
                        services.AddSingleton(_ => new QueuedAttributeDeltaCache(clockRoot, capacity));
                        services.AddSonnetDbAttributeDeltaWriter(Configuration.GetValue<bool>("SonnetMQ:AttributeNativeUpsert"));
                    }
                    if (settings.EventBus == EventBusFramework.SonnetMQ
                        && (Configuration["SonnetMQ:AttributeDmlBatchSize"] != null
                            || Configuration.GetValue<bool>("SonnetMQ:AttributeWatermarkBatchEnabled")))
                        services.AddSonnetDbAttributeBatchContext(
                            Configuration.GetValue<int>("SonnetMQ:AttributeDmlBatchSize", 64),
                            Configuration.GetValue<bool>("SonnetMQ:AttributeWatermarkBatchEnabled"));
                    break;
                case DataBaseType.PostgreSql:
                default:
                    services.ConfigureNpgsql(GetConnectionString(settings, "IoTSharp"), settings.DbContextPoolSize, healthChecks, healthChecksUI);
                    break;
            }
            healthChecks.AddCheck<ApplicationDatabaseHealthCheck>(
                "ApplicationDatabase",
                tags: new[] { "ready" });

            var heartbeatUrl = Configuration["Healthchecks:PingUrl"];
            if (!string.IsNullOrWhiteSpace(heartbeatUrl))
            {
                if (!Uri.TryCreate(heartbeatUrl, UriKind.Absolute, out var pingUrl) || pingUrl.Scheme != Uri.UriSchemeHttps)
                {
                    throw new InvalidOperationException("Healthchecks:PingUrl 必须是完整的 HTTPS 心跳地址。");
                }

                // 心跳和 /readyz 使用相同的就绪检查，涵盖当前数据库与遥测存储。
                services.Configure<HealthCheckPublisherOptions>(options =>
                {
                    options.Period = TimeSpan.FromMinutes(5);
                    options.Predicate = check => check.Tags.Contains("ready");
                });
                healthChecks.AddHealthchecksIoPublisher(pingUrl, options => options.Name = "IoTSharp readiness");
            }

            services.AddDatabaseDeveloperPageExceptionFilter();
            services.AddIdentity<IdentityUser, IdentityRole>()
                .AddRoles<IdentityRole>()
                .AddRoleManager<RoleManager<IdentityRole>>()
                .AddDefaultTokenProviders()
                .AddEntityFrameworkStores<ApplicationDbContext>();
            services.AddSingleton<SystemEmailSettings>();
            services.AddSingleton<TenantEmailVerification>();
            services.AddSingleton<ITenantVerificationMailSender, SystemEmailSender>();





            services.AddAuthentication(option =>
            {
                option.DefaultAuthenticateScheme = JwtBearerDefaults.AuthenticationScheme;
                option.DefaultChallengeScheme = JwtBearerDefaults.AuthenticationScheme;
                option.DefaultScheme = JwtBearerDefaults.AuthenticationScheme;
            }).AddJwtBearer(options =>
            {
                options.SaveToken = true;
                options.TokenValidationParameters = new TokenValidationParameters
                {
                    ValidateIssuer = true,
                    ValidateAudience = true,
                    ValidateLifetime = true,
                    RequireExpirationTime = true,
                    RequireSignedTokens = true,
                    ValidateIssuerSigningKey = true,
                    ValidIssuer = jwtIssuer,
                    ValidAudience = jwtAudience,
                    IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
                    //     ClockSkew=TimeSpan.Zero //JWT的缓冲时间默认5分钟，token实际过期时间为 appsettings.json 当中JwtExpireHours配置的时间（小时）加上这个时间。
                }; ;
            });

            services.AddIntegrationApplications();
            var allowedCorsOrigins = settings.AllowedCorsOrigins
                .Where(origin => !string.IsNullOrWhiteSpace(origin))
                .Select(origin => origin.Trim().TrimEnd('/'))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToArray();
            services.AddCors(options => options.AddDefaultPolicy(policy =>
            {
                if (allowedCorsOrigins.Length > 0)
                {
                    policy.WithOrigins(allowedCorsOrigins)
                        .AllowAnyMethod()
                        .AllowAnyHeader();
                }
            }));
            services.AddLogging(loggingBuilder =>
                {
                    // 请求开始和结束日志由宿主在路由前生成，可能包含路径中的认证凭据。
                    loggingBuilder.AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.Warning);
                    loggingBuilder.AddRinLogger();
                    loggingBuilder.AddPrettyConsole();
                }
            );
            services.AddRin();
            services.AddOpenApiDocument(configure =>
            {
                Assembly assembly = typeof(Startup).GetTypeInfo().Assembly;
                var description = (AssemblyDescriptionAttribute)Attribute.GetCustomAttribute(assembly, typeof(AssemblyDescriptionAttribute));
                configure.Title = assembly.GetName().Name;
                configure.Version = assembly.GetName().Version.ToString();
                configure.Description = description?.Description;
                configure.AddJWTSecurity();
            });

            services.AddTransient<ApplicationDBInitializer>();
            services.AddScoped<ConfigurationOperationLeaseService>();
            services.AddIoTSharpMqttServer(settings.MqttBroker);
            services.AddMqttClient(settings.MqttClient);
            var persistQuartzJobs = Configuration.GetValue<bool>("Quartz:UseSonnetDB");
            var quartzConnection = persistQuartzJobs ? GetConnectionString(settings, "IoTSharp") : null;
            if (persistQuartzJobs)
            {
                if (settings.DataBase != DataBaseType.SonnetDB || string.IsNullOrWhiteSpace(quartzConnection))
                {
                    throw new InvalidOperationException("Quartz:UseSonnetDB requires the SonnetDB IoTSharp connection string.");
                }

                using var schemaTimeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
                SonnetDbQuartzSchema.EnsureCreatedAsync(quartzConnection, schemaTimeout.Token).GetAwaiter().GetResult();
                services.Configure<QuartzOptions>(options =>
                {
                    // 启动时只添加缺失的任务和触发器，保留上次持久化的运行状态。
                    options.Scheduling.IgnoreDuplicates = true;
                    options.Scheduling.OverWriteExistingData = false;
                });
            }

            services.AddQuartz(q =>
            {
                if (quartzConnection != null)
                {
                    q.SchedulerName = "IoTSharp";
                    q.UsePersistentStore(store => store.UseSonnetDB(quartzConnection));
                }

                q.DiscoverJobs([typeof(Startup).Assembly]);
            });

            // ASP.NET Core hosting
            services.AddQuartzServer(options =>
            {
                options.StartDelay = TimeSpan.FromSeconds(10);
                // when shutting down we want jobs to complete gracefully
                options.WaitForJobsToComplete = true;
            });
            services.AddResponseCompression();
            services.AddSingleton(new OnlineDemoSettings(Configuration));
            services.AddScoped<OnlineDemoActionFilter>();
            services.AddControllers(options => options.Filters.AddService<OnlineDemoActionFilter>()).AddJsonOptions(options =>
            {
                options.JsonSerializerOptions.PropertyNameCaseInsensitive = true;
                options.JsonSerializerOptions.NumberHandling = System.Text.Json.Serialization.JsonNumberHandling.AllowReadingFromString;
            });

            services.AddMemoryCache();
            string _hc_Caching = $"{nameof(CachingUseIn)}-{Enum.GetName(settings.CachingUseIn)}";
            services.AddEasyCaching(options =>
            {
                switch (settings.CachingUseIn)
                {
                    case CachingUseIn.Redis:
                        options.UseRedis(config =>
                        {
                            settings.CachingUseRedisHosts?.Split(';').ToList().ForEach(h =>
                            {
                                var hx = h.Split(':');
                                config.DBConfig.Endpoints.Add(new ServerEndPoint(hx[0], int.Parse(hx[1])));
                            });
                        }, _hc_Caching);
                        options.WithSystemTextJson(_hc_Caching);
                        healthChecks.AddRedis(settings.CachingUseRedisHosts, name: _hc_Caching);
                        break;

                    case CachingUseIn.LiteDB:
                        options.UseLiteDB(cfg => cfg.DBConfig = new EasyCaching.LiteDB.LiteDBDBOptions() { }, name: _hc_Caching);
                        break;

                    case CachingUseIn.SonnetDB:
                        options.UseSonnetDB(config =>
                        {
                            config.ConnectionString = !string.IsNullOrWhiteSpace(settings.CachingUseSonnetDBConnectionString)
                                ? settings.CachingUseSonnetDBConnectionString
                                : GetConnectionString(settings, "TelemetryStorage") ?? string.Empty;
                            config.Keyspace = settings.CachingUseSonnetDBKeyspace;
                            config.Namespace = settings.CachingUseSonnetDBNamespace;
                        }, _hc_Caching);
                        break;

                    case CachingUseIn.InMemory:
                    default:
                        options.UseInMemory(_hc_Caching);
                        break;
                }
            });
            services.AddTelemetryStorage(settings, healthChecks);
            var multiMeasurement = Configuration.GetValue<bool>("SonnetDB:MultiMeasurementReceiptEnabled");
            var compactAcknowledged = Configuration.GetValue<bool>("SonnetDB:CompactAcknowledgedReceipts");
            var serverInbox = Configuration.GetValue<bool>("SonnetDB:ConsumerInboxEnabled");
            var inboxConnection = serverInbox ? GetConnectionString(settings, "EventBusMQ") : null;
            if (serverInbox && (!multiMeasurement || string.IsNullOrWhiteSpace(inboxConnection)
                || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("IOTSHARP_NO_RULE_REVIEW"))))
                throw new InvalidOperationException("服务端收件箱需要多表回执及原消息库连接，且不能复用历史审批参数。");
            if (compactAcknowledged && !multiMeasurement)
                throw new InvalidOperationException("回执压缩仅适用于使用独立新账本的多设备回执模式。");
            if (multiMeasurement && (!Configuration.GetValue<bool>("SonnetDB:PointReceiptEnabled")
                || settings.EventBus != EventBusFramework.SonnetMQ))
                throw new InvalidOperationException("多设备回执需要启用 SonnetMQ 和 SonnetDB:PointReceiptEnabled。");
            if (Configuration.GetValue<bool>("SonnetDB:PointReceiptEnabled"))
            {
                if (settings.TelemetryStorage != TelemetryStorage.SonnetDB)
                    throw new InvalidOperationException("SonnetDB:PointReceiptEnabled 仅适用于 SonnetDB 遥测存储。");
                var journalPath = Configuration.GetValue<string>("SonnetDB:ReceiptJournalPath");
                if (!serverInbox && (string.IsNullOrWhiteSpace(journalPath) || !Path.IsPathFullyQualified(journalPath)))
                    throw new InvalidOperationException("启用逐点回执必须配置本机持久卷上的 SonnetDB:ReceiptJournalPath 绝对路径。");
                services.AddSingleton<SonnetDbReceiptWriter>(provider =>
                {
                    var storage = provider.GetRequiredService<IStorage>() as SonnetDBStorage
                        ?? throw new InvalidOperationException("逐点回执需要 SonnetDBStorage。");
                    return SonnetDbReceiptWriter.Create(
                        storage,
                        provider.GetRequiredService<IServiceScopeFactory>(),
                        journalPath,
                        Math.Clamp(Configuration.GetValue<int>("SonnetDB:ReceiptRealtimeConcurrency", 1), 1, 16),
                        Math.Clamp(Configuration.GetValue<int>("SonnetDB:ReceiptBackfillConcurrency", 1), 1, 16),
                        multiMeasurement, compactAcknowledged, inboxConnection,
                        Configuration.GetValue<bool>("SonnetDB:NativeInboxIngest"));
                });
            }
            services.AddSingleton<DashboardTrendCounters>();
            services.AddHostedService<DashboardTrendCollector>();
            services.AddEventBus(opt =>
            {
                opt.AppSettings = settings;
                opt.EventBusStore = GetConnectionString(settings, "EventBusStore");
                opt.EventBusMQ = GetConnectionString(settings, "EventBusMQ");
                opt.HealthChecks = healthChecks;
                switch (settings.EventBus)
                {
                    case EventBusFramework.SonnetMQ:
                        opt.TelemetryRuleConcurrency = Math.Clamp(
                            Configuration.GetValue<int>("SonnetMQ:TelemetryRuleConcurrency", 1), 1, 16);
                        opt.UseSonnetMQ();
                        services.Configure<SonnetMqEventBusOptions>(options =>
                        {
                            options.ProcessingDiagnosticsSeconds = Configuration.GetValue<int>("SonnetMQ:ProcessingDiagnosticsSeconds");
                            options.ContinuousDiagnosticsHours = Math.Clamp(Configuration.GetValue<int>("SonnetMQ:ContinuousDiagnosticsHours"), 0, 720);
                            options.QueueStallWarningSeconds = Math.Clamp(Configuration.GetValue<int>("SonnetMQ:QueueStallWarningSeconds", 120), 0, 86400);
                            options.DataPartitions = Configuration.GetValue<int>("SonnetMQ:DataPartitions", 1);
                            options.PreviousDataPartitions = Configuration.GetValue<int>("SonnetMQ:PreviousDataPartitions", 1);
                            options.CombineNoRulesAck = Configuration.GetValue<bool>("SonnetMQ:CombineNoRulesAck");
                            options.TelemetryBatchMaxBytes = Configuration.GetValue<int>("SonnetMQ:TelemetryBatchMaxBytes");
                            options.TelemetryPullBatchSize = Math.Clamp(Configuration.GetValue<int>("SonnetMQ:TelemetryPullBatchSize"), 0, 1000);
                            options.AttributeWriteBatchSize = Math.Clamp(Configuration.GetValue<int>("SonnetMQ:AttributeWriteBatchSize"), 0, 16);
                            options.PauseTelemetryConsumption = Configuration.GetValue<bool>("SonnetMQ:PauseTelemetryConsumption");
                            options.TelemetryPreviewOffset = Configuration.GetValue<long?>("SonnetMQ:TelemetryPreviewOffset");
                            options.TelemetryPreviewCount = Configuration.GetValue<int>("SonnetMQ:TelemetryPreviewCount");
                            options.TelemetryReconcileStartOffset = Configuration.GetValue<long?>("SonnetMQ:TelemetryReconcileStartOffset");
                            options.TelemetryReconcileCount = Configuration.GetValue<int>("SonnetMQ:TelemetryReconcileCount");
                        });
                        break;
                    case EventBusFramework.CAP:
                    default:
                        opt.UserCAP();
                        break;
                }
            });
            services.AddCoapServer(Configuration.GetSection("CoapServer"));
            services.AddIoTSharpCoapResources();
            services.AddTransient(_ =>
            {
                var blobStorage = GetConnectionString(settings, "BlobStorage");
                if (!string.IsNullOrWhiteSpace(blobStorage)
                    && blobStorage.StartsWith("sonnetdb://", StringComparison.OrdinalIgnoreCase))
                {
                    var parsed = SonnetDbBlobStorage.ParseConnectionString(blobStorage);
                    return new SonnetDbBlobStorage(parsed.ConnectionString, parsed.Bucket);
                }

                if (string.IsNullOrWhiteSpace(blobStorage))
                {
                    blobStorage = $"disk://path={Environment.GetFolderPath(Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.Create)}/IoTSharp/";
                }

                return StorageFactory.Blobs.FromConnectionString(blobStorage);
            });

            services.AddRazorPages();

            services.AddScriptEngines(Configuration.GetSection("EngineSetting"));
            services.AddTransient<FlowRuleProcessor>();
            services.AddTransient<CustomeAlarmPullExcutor>();
            services.AddSingleton<TaskExecutorHelper>();
            services.AddTransient<PublishAttributeDataTask>();
            services.AddTransient<PublishTelemetryDataTask>();
            services.AddTransient<PublishAlarmDataTask>();
            services.AddTransient<RawDataGateway>();
            services.AddTransient<KepServerEx>();

            if (hostOptions.IOTSHARP_ACME)
            {
                services.AddLettuceEncrypt()
                        .PersistDataToDirectory(new DirectoryInfo(Path.Combine(AppContext.BaseDirectory, "security")), "kissme")
                        .Services.AddAliDnsChallengeProvider();
                services.AddHsts(options =>
                {
                    options.Preload = true;
                    options.IncludeSubDomains = true;
                    options.MaxAge = TimeSpan.FromDays(60);
                });
            }

            services.AddManagementGraphQL();
            services.AddHttpContextAccessor();
            services.AddMcpServer(options => options.InitializationTimeout = TimeSpan.FromSeconds(600))
             .WithHttpTransport(options =>
             {
                 options.Stateless = true;
             })
             .WithPromptsFromAssembly()
             .WithResourcesFromAssembly()
                .WithToolsFromAssembly();
        }

        private static string RequireSetting(string value, string name)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new InvalidOperationException($"{name} 未配置。");
            }

            return value;
        }

        private static string RequireJwtKey(string value)
        {
            var key = RequireSetting(value, nameof(AppSettings.JwtKey)).Trim();
            if (Encoding.UTF8.GetByteCount(key) < 32)
            {
                throw new InvalidOperationException("JwtKey 至少需要 32 个 UTF-8 字节。");
            }

            var insecureMarkers = new[]
            {
                "change-me",
                "changeme",
                "development-only",
                "default",
                "example",
                "placeholder",
                "sample"
            };
            if (insecureMarkers.Any(marker => key.Contains(marker, StringComparison.OrdinalIgnoreCase))
                || IsRepeatedJwtKey(key))
            {
                throw new InvalidOperationException("JwtKey 不能使用仓库默认值、占位值或重复模式。");
            }

            return key;
        }

        private static bool IsRepeatedJwtKey(string value)
        {
            var maxSegmentLength = Math.Min(value.Length / 2, 64);
            for (var segmentLength = 1; segmentLength <= maxSegmentLength; segmentLength++)
            {
                if (value.Length % segmentLength != 0)
                {
                    continue;
                }

                var segment = value.AsSpan(0, segmentLength);
                var repeated = true;
                for (var offset = segmentLength; offset < value.Length; offset += segmentLength)
                {
                    if (!value.AsSpan(offset, segmentLength).SequenceEqual(segment))
                    {
                        repeated = false;
                        break;
                    }
                }

                if (repeated)
                {
                    return true;
                }
            }

            return false;
        }

        private static string GetConnectionString(AppSettings settings, string name)
        {
            if (settings.ConnectionStrings == null)
            {
                return null;
            }

            if (settings.ConnectionStrings.TryGetValue(name, out var connectionString))
            {
                return connectionString;
            }

            return settings.ConnectionStrings
                .FirstOrDefault(item => string.Equals(item.Key, name, StringComparison.OrdinalIgnoreCase))
                .Value;
        }





        // This method gets called by the runtime. Use this method to configure the HTTP request pipeline.
        public void Configure(IApplicationBuilder app, IWebHostEnvironment env)
        {
            // 在开放接入前验证持久卷独占权。不能因为水位不可用而默默关闭时间保护。
            _ = app.ApplicationServices.GetService<QueuedAttributeDeltaCache>();
            var settings = new AppSettings();
            Configuration.Bind(settings);

            if ((env.IsDevelopment() || !env.IsEnvironment("Production")) && !env.IsEnvironment("Test"))
            {
                // 开发诊断不捕获 OAuth 请求头和包含一次性密钥的管理响应。
                app.UseWhen(ctx => !ctx.Request.Path.StartsWithSegments("/oauth2")
                    && !ctx.Request.Path.StartsWithSegments("/api/IntegrationApplications")
                    && !ctx.Request.Path.StartsWithSegments("/api/v1/integrations"), branch =>
                {
                    branch.UseRin();
                    branch.UseRinMvcSupport();
                });
                app.UseDeveloperExceptionPage();
                app.UseRinDiagnosticsHandler();
            }
            else
            {
                app.UseExceptionHandler("/Home/Error");
                // The default HSTS value is 30 days. You may want to change this for production scenarios, see https://aka.ms/aspnetcore-hsts.
                app.UseHsts();
            }

            app.CheckApplicationDBMigrations();
            //添加定时任务创建表

            app.UseRouting();
            app.UseCors();
            app.UseRateLimiter();
            app.UseAuthentication();
            app.UseAuthorization();
            app.UseDefaultFiles();
            app.UseStaticFiles();
            app.UseResponseCompression();
            app.UseIotSharpMqttServer();
            app.UseCoapServer();
            app.UseHealthChecksUI();
            if (!env.IsProduction() || settings.EnableSwagger)
            {
                app.UseSwaggerUi();
                app.UseOpenApi();
            }
            app.UseEventBus(opt =>
            {
                var frp = app.ApplicationServices.GetService<FlowRuleProcessor>();
                EventBusOption.RunRulesEventHander handler = frp.RunRules;
                opt.ReceiptRules = (handler, frp.RunReceiptRulesAsync);
                if (settings.EventBus == EventBusFramework.SonnetMQ
                    && Configuration.GetValue<bool>("SonnetMQ:CheckEmptyRulesByBatch"))
                {
                    var pointReceipts = opt.services.Any(service => service.ServiceType == typeof(SonnetDbReceiptWriter));
                    opt.ConfigureTelemetryRuleCheck(handler, frp.HasNoTelemetryRulesAsync,
                        messages => frp.SelectTelemetryRuleMessagesAsync(messages, pointReceipts),
                        frp.HasNoAttributeRulesAsync);
                }
                return handler;
            });

            app.UseEndpoints(endpoints =>
            {
                endpoints.MapMqtt("/mqtt");
                endpoints.MapHealthChecks("/healthz", new HealthCheckOptions()
                {
                    Predicate = check => check.Tags.Contains("live"),
                    ResponseWriter = UIResponseWriter.WriteHealthCheckUIResponse
                });
                endpoints.MapHealthChecks("/readyz", new HealthCheckOptions()
                {
                    Predicate = check => check.Tags.Contains("ready"),
                    ResponseWriter = UIResponseWriter.WriteHealthCheckUIResponse
                });
                endpoints.MapHealthChecksUI();
                endpoints.MapControllers();
                endpoints.MapManagementGraphQL();
                endpoints.MapDefaultControllerRoute();
                endpoints.MapRazorPages();
                endpoints.MapMcp("/mcp/{api_key}");
            });

            app.UseJdenticon(defaultStyle =>
            {
                // Custom identicon style
                // https://jdenticon.com/icon-designer.html?config=8644440010c4330a24461852
                defaultStyle.Hues = new HueCollection { { 196, HueUnit.Degrees } };
                defaultStyle.BackColor = Color.FromRgba(134, 68, 68, 0);
                defaultStyle.ColorLightness = Jdenticon.Range.Create(0.36f, 0.70f);
                defaultStyle.GrayscaleLightness = Jdenticon.Range.Create(0.24f, 0.82f);
                defaultStyle.ColorSaturation = 0.51f;
                defaultStyle.GrayscaleSaturation = 0.10f;
            });
            app.UseTelemetryStorage();

            var provider = new FileExtensionContentTypeProvider();
            provider.Mappings[".fbx"] = "application/octet-stream";
            provider.Mappings[".glb"] = "application/octet-stream";
            app.Use(async (context, next) =>
            {
                if (ShouldServeSpaFallback(context.Request))
                {
                    context.Request.Path = "/index.html";
                }

                await next();
            });
            app.UseStaticFiles(new StaticFileOptions
            {
                ContentTypeProvider = provider,
            });
        }

        /// <summary>
        /// 判断请求是否应回退到 SPA 入口页；平台 API、管理端点和静态资源不参与前端路由回退。
        /// </summary>
        /// <param name="request">当前 HTTP 请求。</param>
        /// <returns>需要返回前端入口页时为 true。</returns>
        private static bool ShouldServeSpaFallback(HttpRequest request)
        {
            if (!HttpMethods.IsGet(request.Method) && !HttpMethods.IsHead(request.Method))
            {
                return false;
            }

            var path = request.Path;
            var pathValue = path.Value ?? string.Empty;
            if (Path.HasExtension(pathValue))
            {
                return false;
            }

            return !path.StartsWithSegments("/api", StringComparison.OrdinalIgnoreCase)
                   && !path.StartsWithSegments("/cap", StringComparison.OrdinalIgnoreCase)
                   && !path.StartsWithSegments("/healthz", StringComparison.OrdinalIgnoreCase)
                   && !path.StartsWithSegments("/readyz", StringComparison.OrdinalIgnoreCase)
                   && !path.StartsWithSegments("/mcp", StringComparison.OrdinalIgnoreCase)
                   && !path.StartsWithSegments("/mqtt", StringComparison.OrdinalIgnoreCase)
                   && !path.StartsWithSegments("/swagger", StringComparison.OrdinalIgnoreCase)
                   && !path.StartsWithSegments("/healthchecks-ui", StringComparison.OrdinalIgnoreCase);
        }

    }
}
