using Microsoft.AspNetCore.Identity.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using IoTSharp.Data.Configurations;
using IoTSharp.Contracts;

namespace IoTSharp.Data
{
    public class ApplicationDbContext : IdentityDbContext
    {
        internal static event Action<Guid, string> AttributeWriting;
        private (Guid Device, string Key)[] _attributeInvalidations;

        /// <summary>差量专用上下文由提交者发布新快照。常规 API、配置和活动事件需使同进程快照失效。</summary>
        protected virtual bool PublishesAttributeInvalidations => true;

        public ApplicationDbContext(DbContextOptions<ApplicationDbContext> options)
            : base(options)
        {
            SavingChanges += (_, _) =>
            {
                if (!PublishesAttributeInvalidations || AttributeWriting == null)
                    return;
                _attributeInvalidations = ChangeTracker.Entries<AttributeLatest>()
                    .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
                    .Select(e => (e.Entity.DeviceId, e.Entity.KeyName)).ToArray();
                InvalidateAttributeValues();
            };
            SavedChanges += (_, _) =>
            {
                InvalidateAttributeValues();
                _attributeInvalidations = null;
            };
            SaveChangesFailed += (_, _) => _attributeInvalidations = null;
        }

        private void InvalidateAttributeValues()
        {
            if (_attributeInvalidations == null)
                return;
            foreach (var (id, key) in _attributeInvalidations)
                if (key != null)
                    AttributeWriting?.Invoke(id, key);
        }

        protected override void OnModelCreating(ModelBuilder modelBuilder)
        {

            modelBuilder.ApplyConfiguration(new DataStorageConfiguration());
            modelBuilder.ApplyConfiguration(new EdgeNodeConfiguration());
            modelBuilder.ApplyConfiguration(new EdgeTaskConfiguration());
            modelBuilder.ApplyConfiguration(new EdgeTaskReceiptConfiguration());
            modelBuilder.ApplyConfiguration(new ReleasePackageConfiguration());
            modelBuilder.ApplyConfiguration(new ReleasePlanConfiguration());
            modelBuilder.ApplyConfiguration(new ReleaseTaskConfiguration());
            modelBuilder.ApplyConfiguration(new ReleaseReceiptConfiguration());
            modelBuilder.ApplyConfiguration(new CollectionConfigurationVersionConfiguration());
            modelBuilder.ApplyConfiguration(new EdgeCollectionAssignmentConfiguration());
            modelBuilder.ApplyConfiguration(new CollectionTemplateConfiguration());
            modelBuilder.ApplyConfiguration(new CollectionProtocolTemplateConfiguration());
            modelBuilder.ApplyConfiguration(new CollectionConnectionTemplateConfiguration());
            modelBuilder.ApplyConfiguration(new CollectionPointTemplateConfiguration());
            modelBuilder.ApplyConfiguration(new CollectionTransformTemplateConfiguration());
            modelBuilder.ApplyConfiguration(new CollectionSamplingPolicyConfiguration());
            modelBuilder.ApplyConfiguration(new CollectionMappingPolicyConfiguration());
            var dashboardTrend = modelBuilder.Entity<DashboardTrendSample>();
            dashboardTrend.ToTable("DashboardTrendSamples");
            dashboardTrend.HasKey(sample => new { sample.TenantId, sample.StartUtc, sample.CollectorId });
            dashboardTrend.Property(sample => sample.TenantId).ValueGeneratedNever();
            dashboardTrend.Property(sample => sample.StartUtc).ValueGeneratedNever();
            dashboardTrend.Property(sample => sample.CollectorId).ValueGeneratedNever();
            dashboardTrend.HasIndex(sample => sample.StartUtc).HasDatabaseName("IX_DashboardTrend_StartUtc");
            var personalProfile = modelBuilder.Entity<PersonalProfile>();
            personalProfile.HasKey(profile => profile.UserId);
            personalProfile.Property(profile => profile.UserId).HasMaxLength(128).ValueGeneratedNever();
            personalProfile.Property(profile => profile.DisplayName).HasMaxLength(80);
            personalProfile.Property(profile => profile.Introduction).HasMaxLength(300);

            var integration = modelBuilder.Entity<IntegrationApplication>();
            integration.Property(app => app.Id).ValueGeneratedNever();
            integration.Property(app => app.Name).HasMaxLength(100).IsRequired();
            integration.Property(app => app.Scope).HasMaxLength(64).IsRequired();
            integration.Property(app => app.SecretHash).HasMaxLength(64).IsRequired();
            integration.Property(app => app.CredentialVersion).IsConcurrencyToken();
            integration.HasIndex(app => new { app.TenantId, app.CustomerId, app.CreatedAtUtc })
                .HasDatabaseName("IX_IntegrationApps_Owner");

            var inboxMessage = modelBuilder.Entity<InboxMessage>();
            inboxMessage.Property(message => message.Id).ValueGeneratedNever();
            inboxMessage.Property(message => message.UserId).HasMaxLength(128).IsRequired();
            inboxMessage.Property(message => message.Title).HasMaxLength(160).IsRequired();
            inboxMessage.Property(message => message.Body).HasMaxLength(1500).IsRequired();
            inboxMessage.Property(message => message.Category).HasMaxLength(32).IsRequired();
            inboxMessage.Property(message => message.Sender).HasMaxLength(80).IsRequired();
            inboxMessage.HasIndex(message => new { message.UserId, message.TenantId, message.CustomerId, message.CreatedAt })
                .HasDatabaseName("IX_Inbox_Recipient_CreatedAt");
            inboxMessage.HasIndex(message => new { message.UserId, message.TenantId, message.CustomerId, message.ReadAt })
                .HasDatabaseName("IX_Inbox_Recipient_ReadAt");
            ConfigureProviderSpecificMappings(modelBuilder);
            modelBuilder.Entity<AttributeLatest>().HasDiscriminator<DataCatalog>(nameof(Data.DataStorage.Catalog));
            modelBuilder.Entity<TelemetryLatest>().HasDiscriminator<DataCatalog>(nameof(Data.DataStorage.Catalog));
            modelBuilder.Entity<ProductData>().HasDiscriminator<DataCatalog>(nameof(Data.DataStorage.Catalog));

            modelBuilder.Entity<Device>().HasOne(c => c.DeviceIdentity).WithOne(c => c.Device).HasForeignKey<DeviceIdentity>(c => c.DeviceId);
            // 比较写入前的凭据，避免证书吊销和换发覆盖先提交的变更。
            modelBuilder.Entity<DeviceIdentity>().Property(c => c.IdentityId).IsConcurrencyToken();
            modelBuilder.Entity<DeviceIdentity>().Property(c => c.IdentityValue).IsConcurrencyToken();
            modelBuilder.Entity<Device>().HasOne(c => c.Product).WithMany(c => c.Devices).HasForeignKey("ProductId");
            modelBuilder.Entity<Device>().HasOne(c => c.Asset).WithMany().HasForeignKey(c => c.AssetId).OnDelete(DeleteBehavior.SetNull);
            modelBuilder.Entity<Asset>().HasOne(c => c.ParentAsset).WithMany(c => c.ChildAssets).HasForeignKey(c => c.ParentAssetId).OnDelete(DeleteBehavior.Restrict);
            modelBuilder.Entity<Asset>().Property(c => c.BusinessOwnerReference).HasMaxLength(200);
            modelBuilder.Entity<Asset>().Property(c => c.MaintenanceOwnerReference).HasMaxLength(200);
            modelBuilder.Entity<Asset>().Property(c => c.MaintenancePolicy).HasMaxLength(1000);
            modelBuilder.Entity<AssetRelation>().Property(c => c.SemanticId).HasMaxLength(256);
            modelBuilder.Entity<AssetRelation>().Property(c => c.ComponentKey).HasMaxLength(256);
            modelBuilder.Entity<AssetRelation>().Property(c => c.MappingVersion).HasMaxLength(128);
            modelBuilder.Entity<Asset>().HasIndex(nameof(Asset.ParentAssetId), nameof(Asset.Deleted));
            modelBuilder.Entity<Device>().HasIndex(nameof(IoTSharp.Data.Device.AssetId), nameof(IoTSharp.Data.Device.Deleted));
            modelBuilder.Entity<ProductCommand>().HasOne(c => c.Product).WithMany(c => c.Commands).HasForeignKey(c => c.ProductId);
            modelBuilder.Entity<ProductCommand>().HasIndex(c => new { c.ProductId, c.CommandStatus });
            modelBuilder.Entity<Device>().HasIndex(nameof(IoTSharp.Data.Device.CustomerId), nameof(IoTSharp.Data.Device.TenantId), nameof(IoTSharp.Data.Device.Deleted));
            modelBuilder.Entity<Device>().HasIndex(nameof(IoTSharp.Data.Device.TenantId), nameof(IoTSharp.Data.Device.Deleted));
            modelBuilder.Entity<Device>().HasDiscriminator<DeviceType>(nameof(Data.Device.DeviceType)).HasValue<Gateway>(DeviceType.Gateway).HasValue<Device>(DeviceType.Device);
            modelBuilder.Entity<Gateway>().HasDiscriminator<DeviceType>(nameof(Data.Device.DeviceType));

            var builder_options = this.GetService<IDataBaseModelBuilderOptions>();
            builder_options.Infrastructure = this;
            builder_options.OnModelCreating(modelBuilder);
            modelBuilder.ApplyConfiguration(new TelemetryDataConfiguration());
            base.OnModelCreating(modelBuilder);
        }

        /// <summary>
        /// 补充采集配置版本在特定数据库 provider 上的字段映射差异。
        /// </summary>
        /// <param name="modelBuilder">EF 模型构建器。</param>
        private void ConfigureProviderSpecificMappings(ModelBuilder modelBuilder)
        {
            if (Database.ProviderName?.Contains("Oracle", StringComparison.OrdinalIgnoreCase) != true)
            {
                return;
            }

            modelBuilder.Entity<CollectionConfigurationVersion>().Property(c => c.Payload).HasColumnType("NCLOB");
            modelBuilder.Entity<CollectionConfigurationVersion>().Property(c => c.SourceMetadata).HasColumnType("NCLOB");
            modelBuilder.Entity<ReleasePlan>().Property(c => c.Metadata).HasColumnType("NCLOB");
            modelBuilder.Entity<ReleaseTask>().Property(c => c.Metadata).HasColumnType("NCLOB");
            modelBuilder.Entity<ReleaseReceipt>().Property(c => c.Result).HasColumnType("NCLOB");
            modelBuilder.Entity<ReleaseReceipt>().Property(c => c.Metadata).HasColumnType("NCLOB");
            modelBuilder.Entity<ReleaseReceipt>().Property(c => c.Payload).HasColumnType("NCLOB");
            modelBuilder.Entity<PersonalProfile>().Property(profile => profile.AvatarPng).HasColumnType("BLOB");
        }

        public DbSet<Tenant> Tenant { get; set; }
        public DbSet<Customer> Customer { get; set; }
        public DbSet<Relationship> Relationship { get; set; }
        public DbSet<Device> Device { get; set; }
        public DbSet<Gateway> Gateway { get; set; }
        public DbSet<EdgeNode> EdgeNodes { get; set; }
        public DbSet<EdgeTask> EdgeTasks { get; set; }
        public DbSet<EdgeTaskReceipt> EdgeTaskReceipts { get; set; }
        public DbSet<ReleasePackage> ReleasePackages { get; set; }
        public DbSet<ReleasePlan> ReleasePlans { get; set; }
        public DbSet<ReleaseTask> ReleaseTasks { get; set; }
        public DbSet<ReleaseReceipt> ReleaseReceipts { get; set; }
        public DbSet<PersonalProfile> PersonalProfiles { get; set; }
        public DbSet<IntegrationApplication> IntegrationApplications { get; set; }
        public DbSet<InboxMessage> InboxMessages { get; set; }
        public DbSet<CollectionConfigurationVersion> CollectionConfigurationVersions { get; set; }
        public DbSet<EdgeCollectionAssignment> EdgeCollectionAssignments { get; set; }
        public DbSet<CollectionTemplate> CollectionTemplates { get; set; }
        public DbSet<CollectionProtocolTemplate> CollectionProtocolTemplates { get; set; }
        public DbSet<CollectionConnectionTemplate> CollectionConnectionTemplates { get; set; }
        public DbSet<CollectionPointTemplate> CollectionPointTemplates { get; set; }
        public DbSet<CollectionTransformTemplate> CollectionTransformTemplates { get; set; }
        public DbSet<CollectionSamplingPolicy> CollectionSamplingPolicies { get; set; }
        public DbSet<CollectionMappingPolicy> CollectionMappingPolicies { get; set; }
        public DbSet<TelemetryData> TelemetryData { get; set; }
        public DbSet<AttributeLatest> AttributeLatest { get; set; }
        public DbSet<DataStorage> DataStorage { get; set; }
        public DbSet<TelemetryLatest> TelemetryLatest { get; set; }
        public DbSet<DeviceIdentity> DeviceIdentities { get; set; }
        public DbSet<AuditLog> AuditLog { get; set; }

        public DbSet<BaseDictionaryGroup> BaseDictionaryGroups { get; set; }
        public DbSet<BaseDictionary> BaseDictionaries { get; set; }
        public DbSet<DynamicFormFieldInfo> DynamicFormFieldInfos { get; set; }
        public DbSet<DynamicFormFieldValueInfo> DynamicFormFieldValueInfos { get; set; }
        public DbSet<DynamicFormInfo> DynamicFormInfos { get; set; }
        public DbSet<BaseEvent> BaseEvents { get; set; }
        public DbSet<FlowRule> FlowRules { get; set; }
        public DbSet<Flow> Flows { get; set; }
        public DbSet<FlowOperation> FlowOperations { get; set; }
        public DbSet<DeviceRule> DeviceRules { get; set; }

        public DbSet<RuleTaskExecutor> RuleTaskExecutors { get; set; }

        public DbSet<SubscriptionTask> SubscriptionTasks { get; set; }
        public DbSet<SubscriptionEvent> SubscriptionEvents { get; set; }

        public DbSet<DevicePort> DevicePorts { get; set; }
        public DbSet<DevicePortMapping> DevicePortMappings { get; set; }

        [Obsolete("DeviceModel 已合并到 Product，保留该 DbSet 仅用于历史数据库结构。")]
        public DbSet<DeviceModel> DeviceModels { get; set; }

        [Obsolete("DeviceModelCommand 已合并到 ProductCommand，保留该 DbSet 仅用于历史数据库结构。")]
        public DbSet<DeviceModelCommand> DeviceModelCommands { get; set; }

        public DbSet<RefreshToken> RefreshTokens { get; set; }

        public DbSet<Alarm> Alarms { get; set; }
        public DbSet<Asset> Assets { get; set; }
        public DbSet<AssetRelation> AssetRelations { get; set; }
        public DbSet<Product> Products { get; set; }

        public DbSet<ProductData> ProductDatas { get; set; }

        public DbSet<ProductDictionary> ProductDictionaries { get; set; }

        public DbSet<ProductDataMapping> ProductDataMappings { get; set; }

        public DbSet<ProductCommand> ProductCommands { get; set; }

        public DbSet<AISettings> AISettings { get; set; }
    }

}
