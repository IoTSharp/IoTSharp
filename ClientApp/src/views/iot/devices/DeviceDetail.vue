<template>
	<div>
		<el-drawer v-model="drawer" :size="'78%'" class="device-detail-drawer" append-to-body destroy-on-close>
			<div class="device-detail">
				<section class="device-detail__hero">
					<div class="device-detail__hero-main">
						<div class="device-detail__eyebrow">Device Workspace</div>
						<div class="device-detail__title-row">
							<div>
								<h2>{{ deviceName }}</h2>
								<p>聚合查看基础信息、属性、遥测、规则和告警，减少在多个页面之间反复切换。</p>
							</div>
							<div class="device-detail__hero-actions">
								<el-button :icon="Refresh" circle @click="reloadbaseinfo" :loading="refreshing" />
								<el-button v-if="canDownloadCert" type="primary" plain :icon="Download" @click="downloadCert">下载证书</el-button>
							</div>
						</div>
						<div class="device-detail__hero-meta">
							<div class="status-pill" :class="`status-pill--${statusClass}`">
								<el-icon>
									<CircleCheckFilled v-if="deviceRef?.online" />
									<CircleCloseFilled v-else />
								</el-icon>
								{{ statusText }}
							</div>
							<div class="hero-meta-item">
								<span>设备类型</span>
								<strong>{{ deviceTypeText }}</strong>
							</div>
							<div class="hero-meta-item">
								<span>认证方式</span>
								<strong>{{ identityTypeText }}</strong>
							</div>
							<div class="hero-meta-item">
								<span>最近在线</span>
								<strong>{{ lastOnlineText }}</strong>
							</div>
						</div>
					</div>

					<div class="device-detail__hero-side">
						<div v-for="item in summaryCards" :key="item.label" class="summary-card">
							<div class="summary-card__label">{{ item.label }}</div>
							<div class="summary-card__value">{{ item.value }}</div>
							<p>{{ item.hint }}</p>
						</div>
					</div>
				</section>

				<section class="device-detail__tabs-wrap">
					<el-tabs v-model="activeTabName" class="device-detail-tabs">
						<el-tab-pane name="basic">
							<template #label>
								<span class="device-tab-label">
									<el-icon><Monitor /></el-icon>
									概览
								</span>
							</template>
							<div class="detail-pane">
								<div class="detail-grid">
									<article class="detail-card detail-card--main">
										<div class="detail-card__header">
											<div>
												<h3>设备基础信息</h3>
												<p>展示设备类型、认证方式、最后上线时间以及平台内标识信息。</p>
											</div>
										</div>
										<AdvancedKeyValue
											:obj="deviceRef"
											:config="columns"
											:hide-key-list="['owner', 'ownerName', 'ownerType', 'identityValue', 'tenantName', 'customerName', 'tenantId', 'customerId']"
											:label-width="160"
										>
											<template #footer v-if="canDownloadCert">
												<div class="detail-cert-row">
													<div class="detail-cert-row__label">证书下载</div>
													<div class="detail-cert-row__value">
														<el-button type="primary" plain @click="downloadCert">导出 X509 证书包</el-button>
													</div>
												</div>
											</template>
										</AdvancedKeyValue>
									</article>

									<article class="detail-card">
										<div class="detail-card__header">
											<div>
												<h3>快速信息</h3>
												<p>当前设备在租户、客户和鉴权层面的关键信息。</p>
											</div>
										</div>
										<div class="quick-info-list">
											<div v-for="item in quickInfoItems" :key="item.label" class="quick-info-item">
												<span>{{ item.label }}</span>
												<strong>{{ item.value }}</strong>
											</div>
										</div>
									</article>
								</div>
							</div>
						</el-tab-pane>

						<el-tab-pane name="props">
							<template #label>
								<span class="device-tab-label">
									<el-icon><Grid /></el-icon>
									属性
								</span>
							</template>
							<div class="detail-pane">
								<DeviceDetailProps :device-id="deviceRef?.id" />
							</div>
						</el-tab-pane>

						<el-tab-pane name="telemetry" :lazy="true">
							<template #label>
								<span class="device-tab-label">
									<el-icon><DataAnalysis /></el-icon>
									遥测
								</span>
							</template>
							<div class="detail-pane">
								<DeviceDetailTelemetry :device-id="deviceRef?.id" />
							</div>
						</el-tab-pane>

						<el-tab-pane name="telemetryHistory" :lazy="true">
							<template #label>
								<span class="device-tab-label">
									<el-icon><TrendCharts /></el-icon>
									遥测历史
								</span>
							</template>
							<div class="detail-pane">
								<DeviceDetailTelemetryHistory :device-id="deviceRef?.id" />
							</div>
						</el-tab-pane>

						<el-tab-pane name="alarm">
							<template #label>
								<span class="device-tab-label">
									<el-icon><Bell /></el-icon>
									告警
								</span>
							</template>
							<div class="detail-pane">
								<alarmlist :originator="deviceRef" wrapper="div"></alarmlist>
							</div>
						</el-tab-pane>

						<el-tab-pane name="rules">
							<template #label>
								<span class="device-tab-label">
									<el-icon><Connection /></el-icon>
									规则
								</span>
							</template>
							<div class="detail-pane">
								<DeviceDetailRules :device-id="deviceRef?.id" />
							</div>
						</el-tab-pane>

						<el-tab-pane name="rulesHistory">
							<template #label>
								<span class="device-tab-label">
									<el-icon><Clock /></el-icon>
									规则历史
								</span>
							</template>
							<div class="detail-pane">
								<flowevents :creator="deviceRef?.id" :creatorname="deviceRef?.name" wrapper="div"></flowevents>
							</div>
						</el-tab-pane>

						<el-tab-pane name="map">
							<template #label>
								<span class="device-tab-label">
									<el-icon><Location /></el-icon>
									地图
								</span>
							</template>
							<div class="detail-pane">
								<BMap :device-id="deviceRef?.id"></BMap>
							</div>
						</el-tab-pane>
					</el-tabs>
				</section>
			</div>
		</el-drawer>
	</div>
</template>

<script lang="ts" setup>
import dayjs from 'dayjs';
import { computed, ref } from 'vue';
import { ElMessage } from 'element-plus';
import {
	Bell,
	CircleCheckFilled,
	CircleCloseFilled,
	Clock,
	Connection,
	DataAnalysis,
	Download,
	Grid,
	Location,
	Monitor,
	Refresh,
	TrendCharts,
} from '@element-plus/icons-vue';
import { deviceDetailBaseInfoColumns } from '/@/views/iot/devices/detail/deviceDetailBaseInfoColumns';
import AdvancedKeyValue from '/@/components/AdvancedKeyValue/AdvancedKeyValue.vue';
import DeviceDetailProps from '/@/views/iot/devices/detail/DeviceDetailProps.vue';
import DeviceDetailRules from '/@/views/iot/devices/detail/DeviceDetailRules.vue';
import DeviceDetailTelemetry from '/@/views/iot/devices/detail/DeviceDetailTelemetry.vue';
import DeviceDetailTelemetryHistory from '/@/views/iot/devices/detail/DeviceDetailTelemetryHistory.vue';
import Alarmlist from '/@/views/iot/alarms/alarmlist.vue';
import Flowevents from '/@/views/iot/rules/flowevents.vue';
import { deviceApi } from '/@/api/devices';
import { downloadByData } from '/@/utils/download';
import BMap from '/@/views/iot/devices/detail/maps/bmap/BMap.vue';

const drawer = ref(false);
const activeTabName = ref('basic');
const deviceRef = ref<any>();
const refreshing = ref(false);
const columns = deviceDetailBaseInfoColumns;

const deviceName = computed(() => deviceRef.value?.name || '设备详情');
const canDownloadCert = computed(() => deviceRef.value?.identityType === 'X509Certificate');
const statusClass = computed(() => deviceRef.value?.online === true ? 'online' : deviceRef.value?.online === false ? 'offline' : 'unknown');
const statusText = computed(() => deviceRef.value?.online === true ? '在线' : deviceRef.value?.online === false ? '离线' : '未知');
const onlineReasonText = computed(() => deviceRef.value?.onlineReasonText || ({
	PersistentConnection: '持久连接有效',
	RecentActivity: '最近活动在超时窗口内',
	Disconnected: '持久连接已断开',
	ActivityTimeout: '最近活动已超时',
	Unknown: '缺少有效观测',
}[deviceRef.value?.onlineReason] || '缺少有效观测'));
const deviceTypeText = computed(() => {
	if (deviceRef.value?.deviceType === 'Gateway') return '网关';
	if (deviceRef.value?.deviceType === 'Device') return '设备';
	return deviceRef.value?.deviceType || '--';
});
const identityTypeText = computed(() => {
	if (deviceRef.value?.identityType === 'AccessToken') return 'AccessToken';
	if (deviceRef.value?.identityType === 'X509Certificate') return 'X509 Certificate';
	return deviceRef.value?.identityType || '--';
});
const lastOnlineText = computed(() => {
	const value = deviceRef.value?.onlineObservedAtDateTime || deviceRef.value?.lastActivityDateTime || deviceRef.value?.lastConnectDateTime;
	if (!value) return '暂无记录';
	return dayjs(value).format('YYYY-MM-DD HH:mm:ss');
});

const summaryCards = computed(() => [
	{
		label: '设备 ID',
		value: deviceRef.value?.id || '--',
		hint: '平台内唯一标识',
	},
	{
		label: '在线状态',
		value: statusText.value,
		hint: `${onlineReasonText.value} · ${lastOnlineText.value}`,
	},
	{
		label: '认证方式',
		value: identityTypeText.value,
		hint: deviceRef.value?.identityId || '暂无鉴权标识',
	},
]);

const quickInfoItems = computed(() => [
	{ label: '租户', value: deviceRef.value?.tenantName || '--' },
	{ label: '客户', value: deviceRef.value?.customerName || '--' },
	{ label: '拥有者', value: deviceRef.value?.ownerName || formatOwner(deviceRef.value?.owner) || '--' },
	{ label: '超时设置', value: deviceRef.value?.timeout ? `${deviceRef.value.timeout}` : '--' },
]);

const formatOwner = (owner: any) => {
	if (!owner) return '';
	if (typeof owner === 'string') return owner;
	return owner.name || owner.Name || '';
};

const openDialog = (device: any) => {
	drawer.value = true;
	activeTabName.value = 'basic';
	deviceRef.value = Object.assign({}, device);
	void reloadbaseinfo();
};

const reloadbaseinfo = async () => {
	if (!deviceRef.value?.id) return;
	refreshing.value = true;
	try {
		const response = await deviceApi().getdevcie(deviceRef.value.id);
		deviceRef.value = Object.assign({}, response.data);
	}
	catch (error) {
		ElMessage.error('设备基础信息刷新失败');
	}
	finally {
		refreshing.value = false;
	}
};

const downloadCert = async () => {
	if (!deviceRef.value?.id) return;
	const res = await deviceApi().downloadCertificates(deviceRef.value.id);
	downloadByData(res, `${deviceRef.value.id}.zip`);
};

defineExpose({
	openDialog,
});
</script>

<style lang="scss" scoped>
:deep(.device-detail-drawer .el-drawer__header) {
	margin-bottom: 0;
	padding-bottom: 0;
}

:deep(.device-detail-drawer .el-drawer__body) {
	padding: var(--iotsharp-space-20);
	background: var(--iotsharp-page-gradient);
	color: var(--iotsharp-text);
}

.device-detail {
	--device-detail-pane-height: calc(100vh - var(--iotsharp-size-diagram-lg));
	display: flex;
	flex-direction: column;
	gap: var(--iotsharp-space-20);
}

.device-detail__hero,
.detail-card,
.device-detail__tabs-wrap {
	border: 1px solid var(--iotsharp-border);
	background: var(--iotsharp-surface);
	box-shadow: var(--iotsharp-shadow-panel);
}

.device-detail__hero {
	display: grid;
	grid-template-columns: 1.6fr 1fr;
	gap: var(--iotsharp-space-20);
	padding: var(--iotsharp-space-24);
	border-radius: var(--iotsharp-radius-panel);
}

.device-detail__eyebrow {
	margin-bottom: var(--iotsharp-space-10);
	color: var(--iotsharp-accent);
	font-size: var(--iotsharp-font-label);
	font-weight: 700;
	letter-spacing: 0.18em;
	text-transform: uppercase;
}

.device-detail__title-row {
	display: flex;
	align-items: flex-start;
	justify-content: space-between;
	gap: var(--iotsharp-space-20);

	h2 {
		margin: 0 0 var(--iotsharp-space-10);
		color: var(--iotsharp-text);
		font-size: var(--iotsharp-font-display);
		letter-spacing: -0.04em;
	}

	p {
		color: var(--iotsharp-text-muted);
		font-size: var(--iotsharp-font-body);
		line-height: 1.8;
	}
}

.device-detail__hero-actions {
	display: flex;
	gap: var(--iotsharp-space-10);
	flex-shrink: 0;
}

.device-detail__hero-meta {
	display: flex;
	flex-wrap: wrap;
	gap: var(--iotsharp-gap-content);
	margin-top: var(--iotsharp-space-24);
}

.status-pill,
.hero-meta-item,
.summary-card,
.quick-info-item {
	padding: var(--iotsharp-space-16) var(--iotsharp-space-16);
	border-radius: var(--iotsharp-radius-panel);
	border: 1px solid var(--iotsharp-border);
	background: var(--iotsharp-surface-muted);
}

.status-pill {
	display: inline-flex;
	align-items: center;
	gap: var(--iotsharp-gap-compact);
	font-weight: 600;
}

.status-pill--online {
	color: var(--iotsharp-success);
	background: var(--iotsharp-success-surface);
}

.status-pill--offline {
	color: var(--iotsharp-danger);
	background: var(--iotsharp-danger-surface);
}

.status-pill--unknown {
	color: var(--iotsharp-info);
	background: var(--iotsharp-info-surface);
}

.hero-meta-item {
	display: flex;
	flex-direction: column;
	gap: var(--iotsharp-gap-icon);
	min-width: var(--iotsharp-size-summary-wide);

	span {
		color: var(--iotsharp-text-muted);
		font-size: var(--iotsharp-font-label);
	}

	strong {
		color: var(--iotsharp-text);
		font-size: var(--iotsharp-font-title);
		font-weight: 700;
	}
}

.device-detail__hero-side {
	display: flex;
	flex-direction: column;
	gap: var(--iotsharp-gap-content);
}

.summary-card__label {
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
}

.summary-card__value {
	margin: var(--iotsharp-space-10) 0 var(--iotsharp-space-8);
	color: var(--iotsharp-text);
	font-size: var(--iotsharp-font-heading);
	font-weight: 700;
	word-break: break-all;
}

.summary-card p {
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
	line-height: 1.7;
}

.device-detail__tabs-wrap {
	padding: var(--iotsharp-space-16) var(--iotsharp-space-20);
	border-radius: var(--iotsharp-radius-panel);
}

.device-tab-label {
	display: inline-flex;
	align-items: center;
	gap: var(--iotsharp-gap-compact);
	font-weight: 600;
}

:deep(.device-detail-tabs .el-tabs__item) {
	color: var(--iotsharp-text-soft);
}

:deep(.device-detail-tabs .el-tabs__item.is-active),
:deep(.device-detail-tabs .el-tabs__item:hover) {
	color: var(--iotsharp-accent);
}

:deep(.device-detail-tabs .el-tabs__active-bar) {
	background-color: var(--iotsharp-accent);
}

:deep(.device-detail-tabs .el-tabs__nav-wrap::after) {
	background-color: var(--iotsharp-border);
}

.detail-pane {
	padding-top: var(--iotsharp-space-10);
}

.detail-grid {
	display: grid;
	grid-template-columns: 2fr 1fr;
	gap: var(--iotsharp-space-20);
}

.detail-card {
	padding: var(--iotsharp-space-20);
	border-radius: var(--iotsharp-radius-panel);
}

.detail-card--main {
	min-height: 100%;
}

.detail-card__header {
	margin-bottom: var(--iotsharp-space-16);

	h3 {
		margin: 0 0 var(--iotsharp-space-8);
		color: var(--iotsharp-text);
		font-size: var(--iotsharp-font-metric);
	}

	p {
		color: var(--iotsharp-text-muted);
		font-size: var(--iotsharp-font-compact);
		line-height: 1.7;
	}
}

.detail-cert-row {
	display: flex;
	align-items: center;
	flex-wrap: wrap;
	gap: var(--iotsharp-gap-content);
	width: 100%;
	padding: var(--iotsharp-space-10) var(--iotsharp-space-16) 0;
}

.detail-cert-row__label {
	width: var(--iotsharp-size-detail-offset);
	color: var(--iotsharp-text-muted);
}

.detail-cert-row__value {
	flex: 1;
}

.quick-info-list {
	display: grid;
	grid-template-columns: repeat(1, minmax(0, 1fr));
	gap: var(--iotsharp-gap-content);
}

.quick-info-item {
	display: flex;
	flex-direction: column;
	gap: var(--iotsharp-gap-compact);

	span {
		color: var(--iotsharp-text-muted);
		font-size: var(--iotsharp-font-label);
	}

	strong {
		color: var(--iotsharp-text);
		font-size: var(--iotsharp-font-title);
		word-break: break-all;
	}
}

@media (max-width: 1280px) {
	.device-detail__hero,
	.detail-grid {
		grid-template-columns: 1fr;
	}
}

@media (max-width: 767px) {
	:deep(.device-detail-drawer) {
		width: 100% !important;
	}

	:deep(.device-detail-drawer .el-drawer__body) {
		padding: var(--iotsharp-space-12);
	}

	.device-detail {
		--device-detail-pane-height: calc(100vh - var(--iotsharp-size-form));
	}

	.device-detail__hero,
	.device-detail__tabs-wrap {
		padding: var(--iotsharp-panel-padding);
		border-radius: var(--iotsharp-radius-panel);
	}

	.device-detail__title-row {
		flex-direction: column;
	}

	.device-detail__hero-actions {
		width: 100%;
	}

	.device-detail__hero-actions :deep(.el-button) {
		flex: 1;
	}

	.hero-meta-item {
		width: 100%;
	}
}
</style>
