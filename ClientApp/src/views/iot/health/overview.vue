<template>
	<div class="health-workspace console-list-page">
		<ConsolePageShell
			eyebrow="Device Health"
			title="设备健康与诊断"
			description="查看当前客户范围内的设备连接、活动、告警和 EdgeNode 最近上报。"
		>
			<template #actions>
				<el-button type="primary" :loading="devices.loading || edges.loading" @click="refresh">刷新快照</el-button>
				<router-link class="health-link" to="/iot/assets/assetlist">资产清单</router-link>
				<router-link class="health-link" to="/iot/alarms/alarmlist">告警列表</router-link>
			</template>

			<section class="health-panel" aria-labelledby="health-device-heading">
				<header class="health-panel__header">
					<h2 id="health-device-heading">设备快照</h2>
					<span v-if="devices.readAt" class="health-panel__time">读取于 {{ formatDate(devices.readAt) }}</span>
				</header>
				<form class="health-filters" @submit.prevent="applyFilters">
					<label>设备名称或 ID <el-input v-model="draftName" maxlength="128" clearable /></label>
					<label>资产 ID <el-input v-model="draftAssetId" maxlength="36" clearable /></label>
					<el-button type="primary" native-type="submit">查询</el-button>
				</form>
				<p v-if="filterError || devices.failed" class="health-error" role="alert">{{ filterError || '设备快照读取失败，请刷新重试。' }}</p>
				<div class="console-list-grid" :aria-busy="devices.loading">
					<el-table :data="devices.items" size="small" :empty-text="emptyText(devices, '当前范围无设备')">
						<el-table-column label="设备" min-width="160">
							<template #default="{ row }">
								<router-link class="health-link" :to="{ query: { ...route.query, device: row.id } }">{{ row.name || row.id }}</router-link>
								<small v-if="row.name" class="health-id">{{ row.id }}</small>
							</template>
						</el-table-column>
						<el-table-column label="在线" width="96">
							<template #default="{ row }">{{ triState(row.online, '在线', '离线') }}</template>
						</el-table-column>
						<el-table-column label="连接" width="96">
							<template #default="{ row }">{{ triState(row.connected, '在线', '离线') }}</template>
						</el-table-column>
						<el-table-column label="活动" width="96">
							<template #default="{ row }">{{ triState(row.active, '活跃', '非活跃') }}</template>
						</el-table-column>
						<el-table-column label="最近活动" min-width="160">
							<template #default="{ row }">{{ formatDate(row.lastActivityDateTime) }}</template>
						</el-table-column>
						<el-table-column label="状态证据" min-width="220">
							<template #default="{ row }">
								<span class="health-evidence">{{ statusEvidenceLabel(row) }}</span>
							</template>
						</el-table-column>
						<el-table-column label="活跃 / 未应答告警" min-width="135">
							<template #default="{ row }">{{ row.alarmSummary ? row.alarmSummary.activeCount + ' / ' + row.alarmSummary.unacknowledgedCount : '未知' }}</template>
						</el-table-column>
					</el-table>
				</div>
				<el-pagination
					v-if="devices.total > pageSize"
					class="console-list-pagination"
					:current-page="devices.page"
					:page-size="pageSize"
					:total="devices.total"
					layout="prev, pager, next"
					@update:current-page="loadDevices"
				/>
			</section>

			<section v-if="selectedDevice" class="health-panel" aria-labelledby="health-timeline-heading">
				<header class="health-panel__header">
					<h2 id="health-timeline-heading">设备最近状态时间线</h2>
					<span class="health-id">{{ selectedDevice.name || selectedDevice.id }}</span>
				</header>
				<ol class="health-timeline">
					<li v-for="item in selectedTimeline" :key="item.label" class="health-timeline__item">
						<span class="health-timeline__meta">
							<strong>{{ item.label }}</strong>
							<small>{{ item.source }}</small>
						</span>
						<time v-if="item.date" :datetime="item.date">{{ formatDate(item.date) }}</time>
						<span v-else>未知</span>
					</li>
				</ol>
				<div class="health-impact">
					<strong>当前影响范围</strong>
					<span>{{ selectedImpact.status }}</span>
					<small>{{ selectedImpact.source }}</small>
					<router-link class="health-link" to="/iot/alarms/alarmlist">查看告警</router-link>
				</div>
			</section>

			<section v-if="selectedDevice?.gatewayId && observationState.visible" class="health-panel" aria-labelledby="health-observation-heading">
				<header class="health-panel__header">
					<h2 id="health-observation-heading">受管 Edge 健康证据</h2>
					<span class="health-id">{{ selectedDevice.gatewayId }}</span>
				</header>
				<p v-if="observationState.failed" class="health-error" role="alert">健康观测读取失败，请刷新重试。</p>
				<ol v-else class="health-timeline" :aria-busy="observationState.loading">
					<li v-for="item in observationState.items" :key="item.observationId" class="health-timeline__item">
						<span class="health-timeline__meta">
							<strong>{{ item.semanticId }}</strong>
							<small>{{ observationSourceLabel(item) }}</small>
						</span>
						<span>{{ item.statusCode || '未知' }}</span>
						<span class="health-observation-quality">质量 {{ item.quality || '未知' }} · {{ observationFreshnessLabel(item) }}</span>
						<time :datetime="item.observedAt || item.receivedAt">{{ observationTimeLabel(item) }}</time>
					</li>
					<li v-if="!observationState.loading && !observationState.items.length" class="health-timeline__item">暂无受管 Edge 回执</li>
				</ol>
				<p class="health-id health-timeline__source">回执按平台接收时间排序，缺少执行端源时间时新鲜度保持未知。</p>
			</section>

			<section class="health-panel" aria-labelledby="health-edge-heading">
				<header class="health-panel__header">
					<h2 id="health-edge-heading">EdgeNode 最近上报</h2>
					<span v-if="edges.readAt" class="health-panel__time">读取于 {{ formatDate(edges.readAt) }}</span>
				</header>
				<p v-if="edges.failed" class="health-error" role="alert">EdgeNode 快照读取失败，请刷新重试。</p>
				<div class="console-list-grid" :aria-busy="edges.loading">
					<el-table :data="edges.items" size="small" :empty-text="emptyText(edges, '当前客户无已登记的 EdgeNode')">
						<el-table-column label="边缘节点" min-width="160">
							<template #default="{ row }">
								{{ row.name || row.id }}
								<router-link class="health-link health-id" :to="{ query: { device: row.gatewayId } }">查看所属网关</router-link>
							</template>
						</el-table-column>
						<el-table-column label="版本" min-width="105">
							<template #default="{ row }">{{ row.version || '未知' }}</template>
						</el-table-column>
						<el-table-column label="上报状态" min-width="110">
							<template #default="{ row }">{{ row.lastHeartbeatDateTime ? row.status || '未知' : '未知' }}</template>
						</el-table-column>
						<el-table-column label="上报健康" width="108">
							<template #default="{ row }">{{ row.lastHeartbeatDateTime ? triState(row.healthy, '正常', '异常') : '未知' }}</template>
						</el-table-column>
						<el-table-column label="最近心跳" min-width="160">
							<template #default="{ row }">{{ formatDate(row.lastHeartbeatDateTime) }}</template>
						</el-table-column>
					</el-table>
				</div>
				<el-pagination
					v-if="edges.total > pageSize"
					class="console-list-pagination"
					:current-page="edges.page"
					:page-size="pageSize"
					:total="edges.total"
					layout="prev, pager, next"
					@update:current-page="loadEdges"
				/>
			</section>
		</ConsolePageShell>
	</div>
</template>

<script setup lang="ts">
import dayjs from 'dayjs';
import { computed, onMounted, reactive, ref, watch } from 'vue';
import { useRoute, useRouter } from 'vue-router';
import { getDeviceHealth, getEdgeHealth, getHealthObservations, type DeviceHealthRow, type EdgeHealthRow, type HealthObservationRow } from '/@/api/health';
import ConsolePageShell from '/@/components/console/ConsolePageShell.vue';

interface Snapshot<T> {
	items: T[];
	total: number;
	page: number;
	loading: boolean;
	failed: boolean;
	readAt: Date | null;
	requestId: number;
}

const pageSize = 20;
const guidPattern = /^[0-9a-f]{8}(?:-[0-9a-f]{4}){3}-[0-9a-f]{12}$/i;
const route = useRoute();
const router = useRouter();
const draftName = ref('');
const draftAssetId = ref('');
const filterError = ref('');
const devices = reactive<Snapshot<DeviceHealthRow>>({ items: [], total: 0, page: 1, loading: false, failed: false, readAt: null, requestId: 0 });
const edges = reactive<Snapshot<EdgeHealthRow>>({ items: [], total: 0, page: 1, loading: false, failed: false, readAt: null, requestId: 0 });
const observationState = reactive({ items: [] as HealthObservationRow[], loading: false, failed: false, visible: false, requestId: 0 });

const selectedDevice = computed(() => {
	const deviceId = queryText(route.query.device).toLowerCase();
	return devices.items.find((device) => device.id.toLowerCase() === deviceId);
});

const selectedTimeline = computed(() => {
	const device = selectedDevice.value;
	if (!device) return [];
	const timestamps = [
		{ label: '最近活动', date: device.lastActivityDateTime, source: '设备属性快照' },
		{ label: '最后连接', date: device.lastConnectDateTime, source: '设备属性快照' },
		{ label: '最后断开', date: device.lastDisconnectDateTime, source: '设备属性快照' },
	];
	return timestamps.map(({ label, date }) => {
		const timestamp = date ? Date.parse(date) : NaN;
		return Number.isFinite(timestamp) ? { label, date, source: '设备属性快照', timestamp } : { label, date: null, source: '设备属性快照', timestamp: -Infinity };
	}).sort((left, right) => right.timestamp - left.timestamp);
});

const selectedImpact = computed(() => {
	const summary = selectedDevice.value?.alarmSummary;
	if (!summary) {
		return { status: '未知', source: '告警摘要未返回，无法判断影响范围' };
	}

	return {
		status: `${summary.activeCount} 个活跃告警，${summary.unacknowledgedCount} 个未应答告警`,
		source: '设备健康查询返回的当前客户范围摘要',
	};
});

function formatDate(value: string | Date | null) {
	return value && dayjs(value).isValid() ? dayjs(value).format('YYYY-MM-DD HH:mm:ss') : '未知';
}

function triState(value: boolean | null, yes: string, no: string) {
	return value === true ? yes : value === false ? no : '未知';
}

function statusEvidenceLabel(device: DeviceHealthRow) {
	const reason = {
		PersistentConnection: '持久连接有效',
		RecentActivity: '最近活动在超时窗口内',
		Disconnected: '持久连接已断开',
		ActivityTimeout: '最近活动已超时',
		Unknown: '缺少有效观测',
	}[device.onlineReason] || '缺少有效观测';
	const connected = device.connectedObservedAtDateTime ? `连接源时间 ${formatDate(device.connectedObservedAtDateTime)}` : '连接源时间未知';
	const active = device.activeObservedAtDateTime ? `活跃源时间 ${formatDate(device.activeObservedAtDateTime)}` : '活跃源时间未知';
	return `${reason} · ${connected} · ${active}`;
}

function observationSourceLabel(item: HealthObservationRow) {
	if (!item.source?.type) return '来源未知';
	return item.source.id ? `来源 ${item.source.type} · ${item.source.id}` : `来源 ${item.source.type}`;
}

function observationTimeLabel(item: HealthObservationRow) {
	if (item.observedAt) return `源时间 ${formatDate(item.observedAt)}`;
	return `接收于 ${formatDate(item.receivedAt)}，源时间未知`;
}

function observationFreshnessLabel(item: HealthObservationRow) {
	if (!item.expiresAt) return '新鲜度未知';
	const expiresAt = Date.parse(item.expiresAt);
	if (!Number.isFinite(expiresAt)) return '新鲜度未知';
	return expiresAt > Date.now() ? '未过期' : '已过期';
}

function emptyText(snapshot: Snapshot<unknown>, empty: string) {
	if (snapshot.loading) return '读取中…';
	if (snapshot.failed || (snapshot === devices && filterError.value)) return '快照不可用';
	return empty;
}

async function loadPage<T>(snapshot: Snapshot<T>, page: number, read: (offset: number) => Promise<{ items: T[]; totalCount: number }>) {
	const requestId = ++snapshot.requestId;
	snapshot.page = page;
	snapshot.loading = true;
	snapshot.failed = false;
	snapshot.items = [];
	snapshot.readAt = null;
	try {
		const result = await read((page - 1) * pageSize);
		if (requestId !== snapshot.requestId) return;
		snapshot.items = result.items;
		snapshot.total = result.totalCount;
		snapshot.readAt = new Date();
	} catch {
		if (requestId !== snapshot.requestId) return;
		snapshot.total = 0;
		snapshot.failed = true;
	} finally {
		if (requestId === snapshot.requestId) snapshot.loading = false;
	}
}

function queryText(value: unknown) {
	return typeof value === 'string' ? value.trim() : '';
}

async function applyFilters() {
	const name = draftName.value.trim();
	const assetId = draftAssetId.value.trim();
	if (assetId && !guidPattern.test(assetId)) {
		filterError.value = '请输入有效的资产 ID。';
		return;
	}
	filterError.value = '';
	if (name === queryText(route.query.name) && assetId === queryText(route.query.assetId)) {
		await loadDevices(1);
		return;
	}
	await router.push({ query: { ...route.query, name: name || undefined, device: undefined, assetId: assetId || undefined } });
}

function loadDevices(page: number) {
	const name = queryText(route.query.name) || queryText(route.query.device);
	const assetId = queryText(route.query.assetId);
	if (assetId && !guidPattern.test(assetId)) {
		devices.requestId++;
		devices.items = [];
		devices.total = 0;
		devices.loading = false;
		devices.failed = false;
		devices.readAt = null;
		filterError.value = '请输入有效的资产 ID。';
		return;
	}
	filterError.value = '';
	return loadPage(devices, page, (offset) => getDeviceHealth(offset, name, assetId));
}

async function loadObservations(device: DeviceHealthRow | undefined) {
	const gatewayId = device?.gatewayId;
	const requestId = ++observationState.requestId;
	observationState.visible = Boolean(gatewayId);
	observationState.items = [];
	observationState.failed = false;
	observationState.loading = false;
	if (!gatewayId) return;
	observationState.loading = true;
	try {
		const observations = await getHealthObservations(gatewayId);
		if (requestId === observationState.requestId) observationState.items = observations;
	} catch {
		if (requestId === observationState.requestId) observationState.failed = true;
	} finally {
		if (requestId === observationState.requestId) observationState.loading = false;
	}
}

function loadEdges(page: number) {
	return loadPage(edges, page, getEdgeHealth);
}

function refresh() {
	void loadDevices(devices.page);
	void loadEdges(edges.page);
}

watch(() => [route.query.name, route.query.device, route.query.assetId], ([name, device, assetId]) => {
	draftName.value = queryText(name);
	if (!draftName.value) draftName.value = queryText(device);
	draftAssetId.value = queryText(assetId);
	void loadDevices(1);
}, { immediate: true });
watch(selectedDevice, (device) => { void loadObservations(device); }, { immediate: true });
onMounted(() => { void loadEdges(1); });
</script>

<style lang="scss" scoped>
.health-panel {
	min-width: 0;
	padding: var(--iotsharp-space-12);
	border: 1px solid var(--iotsharp-border);
	border-radius: var(--iotsharp-radius-panel);
	background: var(--iotsharp-surface);
}

.health-panel__header, .health-filters {
	display: flex;
	flex-wrap: wrap;
	align-items: center;
	gap: var(--iotsharp-gap-compact) var(--iotsharp-space-16);
	margin-bottom: var(--iotsharp-space-10);
}

.health-panel__header { justify-content: space-between; }
.health-panel__header h2 { margin: 0; color: var(--iotsharp-ink); font-size: var(--iotsharp-font-title); }
.health-panel__time, .health-id { color: var(--iotsharp-text-soft); font-size: var(--iotsharp-font-label); }
.health-filters { align-items: end; }
.health-filters label { display: grid; flex: 1 1 var(--iotsharp-size-detail-offset); gap: var(--iotsharp-space-4); max-width: var(--iotsharp-size-field-max); color: var(--iotsharp-text-soft); font-size: var(--iotsharp-font-label); }
.health-id { display: block; overflow-wrap: anywhere; }
.health-link { align-self: center; color: var(--iotsharp-data-accent, var(--iotsharp-accent)); text-decoration: underline; }
.health-error { color: var(--iotsharp-danger); font-size: var(--iotsharp-font-compact); }
.health-timeline { margin: 0; padding-left: var(--iotsharp-space-20); color: var(--iotsharp-ink); }
.health-timeline__item { padding-block: var(--iotsharp-space-4); font-size: var(--iotsharp-font-compact); }
.health-timeline__item span + * { margin-inline-start: var(--iotsharp-space-12); color: var(--iotsharp-text-soft); }
.health-timeline__meta { display: inline-grid; gap: var(--iotsharp-space-2); margin-inline-end: var(--iotsharp-space-12); }
.health-timeline__meta small, .health-impact small { color: var(--iotsharp-text-soft); font-size: var(--iotsharp-font-label); }
.health-observation-quality { color: var(--iotsharp-text-soft); font-size: var(--iotsharp-font-label); }
.health-evidence { display: inline-block; color: var(--iotsharp-text-soft); font-size: var(--iotsharp-font-label); line-height: 1.5; }
.health-timeline__source { margin: var(--iotsharp-space-6) 0 0; }
.health-impact { display: flex; flex-wrap: wrap; align-items: baseline; gap: var(--iotsharp-gap-icon) var(--iotsharp-gap-content); margin-top: var(--iotsharp-space-10); padding: var(--iotsharp-space-8) var(--iotsharp-space-10); border: 1px solid var(--iotsharp-border); border-radius: var(--iotsharp-radius-control); }
.health-impact span { color: var(--iotsharp-ink); }

@media (max-width: 767px) {
	.health-filters {
		display: grid;
		grid-template-columns: repeat(2, minmax(0, 1fr));
		gap: var(--iotsharp-gap-content);
	}

	.health-filters label { min-width: 0; max-width: none; }
	.health-filters .el-button { grid-column: 1 / -1; }
	.health-workspace :deep(.el-button),
	.health-workspace :deep(.el-input__wrapper) { min-height: var(--iotsharp-touch); }
	.health-link { display: inline-flex; align-items: center; min-height: var(--iotsharp-touch); }
	.health-panel__header { align-items: flex-start; }
}
</style>
