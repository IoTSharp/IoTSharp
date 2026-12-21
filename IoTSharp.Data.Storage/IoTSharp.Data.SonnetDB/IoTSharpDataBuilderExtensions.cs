using System;
using System.Collections.Generic;
using System.Data.Common;
using IoTSharp.Data;
using IoTSharp.Data.SonnetDB;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Infrastructure;
using ShardingCore.Core.ShardingConfigurations;
using ShardingCore.Core.VirtualRoutes.TableRoutes.RouteTails.Abstractions;
using ShardingCore.TableExists.Abstractions;
using SonnetDB.Data;
using SonnetDB.EntityFrameworkCore.Extensions;

namespace Microsoft.Extensions.DependencyInjection
{
    public static class IoTSharpDataBuilderExtensions
    {
        public static void ConfigureSonnetDB(
            this IServiceCollection services,
            string connectionString,
            int poolSize,
            IHealthChecksBuilder checksBuilder,
            HealthChecksUIBuilder healthChecksUI)
        {
            SndbResourceInitializer.EnsureDatabase(connectionString, "主数据库");
            services.AddSingleton<IDataBaseModelBuilderOptions>(static _ => new SonnetDbModelBuilderOptions());
            services.AddDbContextPool<ApplicationDbContext>(options =>
            {
                options.UseSonnetDB(connectionString, opt =>
                    opt.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)
                       .MigrationsAssembly("IoTSharp.Data.SonnetDB"));
                options.ConfigureWarnings(w => w.Ignore(RelationalEventId.PendingModelChangesWarning));
            }, poolSize);
            checksBuilder.AddCheck<SonnetDbHealthCheck>(
                "IoTSharp.Data.SonnetDB",
                tags: new[] { "ready" });
            healthChecksUI.AddInMemoryStorage(opt => opt.ConfigureWarnings(w => w.Ignore(RelationalEventId.MultipleCollectionIncludeWarning)));
        }

        /// <summary>
        /// 仅为同租户无规则属性小批扩展 DML 合并上限，保留主上下文选项、拦截器和显式批量配置。
        /// 服务端未声明事务批处理能力时，由 SonnetDB 客户端沿用逐条执行。
        /// </summary>
        /// <param name="services">已注册 SonnetDB 应用上下文的服务集合。</param>
        /// <returns>原服务集合。普通应用作用域仍使用原上下文。</returns>
        public static IServiceCollection AddSonnetDbAttributeBatchContext(this IServiceCollection services)
        {
            return services.AddKeyedScoped<ApplicationDbContext>(typeof(AttributeLatest), (provider, _) =>
            {
                var defaults = provider.GetRequiredService<DbContextOptions<ApplicationDbContext>>();
                var settings = RelationalOptionsExtension.Extract(defaults);
                if (settings.MaxBatchSize.HasValue || string.IsNullOrEmpty(settings.ConnectionString))
                    return new ApplicationDbContext(defaults);

                var options = new DbContextOptionsBuilder<ApplicationDbContext>(defaults);
                options.UseSonnetDB(settings.ConnectionString, db => db.MaxBatchSize(256));
                return new ApplicationDbContext(options.Options);
            });
        }

        public static void UseSonnetDBToSharding(this ShardingConfigOptions options)
        {
            options.UseShardingQuery((conStr, builder) =>
                builder.UseSonnetDB(conStr, opt => opt.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)));

            options.UseShardingTransaction((conn, builder) =>
                builder.UseSonnetDB(conn, opt => opt.UseQuerySplittingBehavior(QuerySplittingBehavior.SplitQuery)));
        }
    }
}

namespace IoTSharp.Data.SonnetDB
{
    public sealed class SonnetDbTableEnsureManager : AbstractTableEnsureManager
    {
        public SonnetDbTableEnsureManager(IRouteTailFactory routeTailFactory)
            : base(routeTailFactory)
        {
        }

        public override ISet<string> DoGetExistTables(DbConnection connection, string dataSourceName)
        {
            if (connection is not SndbConnection)
            {
                return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            }

            var tables = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            using var command = connection.CreateCommand();
            command.CommandText = "SHOW TABLES";
            using var reader = command.ExecuteReader();
            while (reader.Read())
            {
                tables.Add(reader.GetString(0));
            }

            return tables;
        }
    }
}
