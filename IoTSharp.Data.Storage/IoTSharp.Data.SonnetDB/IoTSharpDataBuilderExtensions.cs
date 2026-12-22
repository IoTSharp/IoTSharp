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
            => services.AddSonnetDbAttributeBatchContext(256, false);

        /// <summary>
        /// 限定无规则属性批次的单次 DML 容量，可选启用同值属性的集合水位更新。
        /// 已显式配置批量大小的应用上下文优先，其他业务仍使用原来的上下文池。
        /// </summary>
        /// <param name="services">已注册 SonnetDB 应用上下文的服务集合。</param>
        /// <param name="dmlBatchSize">单次合并的最大 DML 数，允许 64、128、256。</param>
        /// <param name="watermarkBatchEnabled">是否在可串行化事务内批量保存未变化的属性上报时间。</param>
        public static IServiceCollection AddSonnetDbAttributeBatchContext(this IServiceCollection services,
            int dmlBatchSize, bool watermarkBatchEnabled)
        {
            if (dmlBatchSize is not (64 or 128 or 256))
                throw new ArgumentOutOfRangeException(nameof(dmlBatchSize), "属性 DML 批量大小只能为 64、128、256。");
            if (watermarkBatchEnabled)
            {
                services.AddSingleton<IQueuedAttributeWatermarkWriter, SonnetDbAttributeWatermarkWriter>();
                services.AddSingleton<QueuedAttributeWatermarkBackoff>();
            }
            return services.AddKeyedScoped<ApplicationDbContext>(typeof(AttributeLatest), (provider, _) =>
            {
                var defaults = provider.GetRequiredService<DbContextOptions<ApplicationDbContext>>();
                var settings = RelationalOptionsExtension.Extract(defaults);
                if (settings.MaxBatchSize.HasValue || string.IsNullOrEmpty(settings.ConnectionString))
                    return new ApplicationDbContext(defaults);

                var options = new DbContextOptionsBuilder<ApplicationDbContext>(defaults);
                options.UseSonnetDB(settings.ConnectionString, db => db.MaxBatchSize(dmlBatchSize));
                return new ApplicationDbContext(options.Options);
            });
        }

        /// <summary>注册无状态的属性差量写入器。缺省使用现有 EF 事务批量 DML。</summary>
        /// <param name="services">已配置 SonnetDB 的应用服务集合。</param>
        /// <param name="nativeUpsert">只有已验证关系复合主键快速路径的服务端才可显式启用。</param>
        public static IServiceCollection AddSonnetDbAttributeDeltaWriter(this IServiceCollection services,
            bool nativeUpsert = false)
            => services.AddSingleton<IQueuedAttributeDeltaWriter>(new SonnetDbAttributeDeltaWriter(nativeUpsert));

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
