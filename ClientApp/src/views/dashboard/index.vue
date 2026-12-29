<template>
	<div class="ops-dashboard">
		<el-alert v-if="userInfos.demoResetMinutes" class="demo-workspace" title="IoTSharp 公开演示" type="info" :closable="false">
			<p>{{ userInfos.email }} · {{ demoRole }} · {{ userInfos.customer?.name }}</p>
			<p>可查看冷链仓库的设备、遥测、采集配置、告警和发布记录。演示数据为合成样例，每 {{ userInfos.demoResetMinutes }} 分钟恢复一次。设备接入、规则执行和发布下发在公开演示中停用。</p>
		</el-alert>
		<header class="overview-bar">
			<div class="overview-bar__head">
				<div class="overview-bar__copy">
					<h1>运行概览</h1>
					<p>汇总接入状态、消息链路、平台健康和当前待处理事项。</p>
				</div>
				<div class="overview-bar__tools">
					<span>{{ versionText }}</span>
					<span>更新于 {{ lastUpdatedText }}</span>
					<el-button type="primary" :loading="loading || trendState === 'loading'" @click="refreshDashboard">
						<el-icon><RefreshRight /></el-icon>
						刷新
					</el-button>
				</div>
			</div>

			<dl class="overview-metrics">
				<div v-for="item in overviewMetrics" :key="item.label" class="overview-metric" :class="'tone-' + item.tone">
					<div class="overview-metric__topline">
						<dt>{{ item.label }}</dt>
						<el-icon class="overview-metric__icon"><component :is="item.icon" /></el-icon>
					</div>
					<dd>
						<NumberFlow
							v-if="item.numericValue !== null"
							:value="item.numericValue"
							locales="zh-CN"
							:format="{ useGrouping: true }"
							:respect-motion-preference="true"
							:aria-label="item.label + ' ' + formatCount(item.numericValue)"
						/>
						<span v-else>—</span>
					</dd>
					<small>{{ item.hint }}</small>
				</div>
			</dl>
		</header>

		<section class="dashboard-spotlight" :class="{ 'dashboard-spotlight--demo': isDemo }">
			<article class="dashboard-panel status-card">
				<header class="dashboard-panel__head">
					<div>
						<h2>设备活跃快照</h2>
						<p>按平台记录的设备活动状态汇总。</p>
					</div>
				</header>
				<div class="status-card__body">
					<div class="status-donut" :style="{ '--status-progress': (activityRate ?? 0) + '%' }">
						<div class="status-donut__center">
							<strong>{{ activityRate === null ? '—' : percentText(activityRate) }}</strong>
							<span>活跃占比</span>
						</div>
					</div>
					<ul class="status-legend">
						<li><span class="status-legend__dot status-legend__dot--online"></span><span>活跃设备</span><strong>{{ formatCount(kanban.onlineDeviceCount) }}</strong></li>
						<li><span class="status-legend__dot status-legend__dot--total"></span><span>设备总数</span><strong>{{ formatCount(kanban.deviceCount) }}</strong></li>
					</ul>
				</div>
				<p class="status-card__evidence">{{ activityEvidenceText }}</p>
			</article>

			<article v-if="!isDemo" class="dashboard-panel signal-card">
				<div class="signal-card__copy">
					<h2>实时运行中心</h2>
					<p>从接入、采集到规则处理，沿着一条清晰的信号路径追踪平台状态。</p>
					<div class="signal-card__facts">
						<span><b>{{ formatCount(messageTotal24h) }}</b> 条消息 / 24h</span>
						<span><b>{{ percentText(messageSuccessRate) }}</b> 处理成功率</span>
					</div>
				</div>
				<div class="signal-card__visual" aria-hidden="true">
					<div class="signal-card__orbit signal-card__orbit--outer"></div>
					<div class="signal-card__orbit signal-card__orbit--inner"></div>
					<div class="signal-card__line signal-card__line--one"></div>
					<div class="signal-card__line signal-card__line--two"></div>
					<div class="signal-card__core"><el-icon><Connection /></el-icon><span>IoTSharp</span></div>
					<div class="signal-card__node signal-card__node--a">接入</div>
					<div class="signal-card__node signal-card__node--b">采集</div>
					<div class="signal-card__node signal-card__node--c">规则</div>
				</div>
			</article>

			<article v-if="!isDemo" class="dashboard-panel status-card status-card--health">
				<header class="dashboard-panel__head">
					<div>
						<h2>平台健康</h2>
						<p>基础服务与依赖的最近检查结果。</p>
					</div>
				</header>
				<div class="status-card__body">
					<div class="status-donut status-donut--health" :style="{ '--status-progress': healthRate + '%' }">
						<div class="status-donut__center">
							<strong>{{ hasHealthResults ? percentText(healthRate) : '—' }}</strong>
							<span>健康检查</span>
						</div>
					</div>
					<div class="health-summary">
						<strong>{{ healthSummary }}</strong>
						<span>{{ healthDescription }}</span>
					</div>
				</div>
			</article>
		</section>

		<section v-if="!isDemo" class="dashboard-core">
			<article class="dashboard-panel dashboard-panel--trend">
				<header class="dashboard-panel__head">
					<div>
						<h2>消息总线趋势</h2>
						<p>接收数按成功入队统计，处理数按消费完成统计。遥测和属性按上报消息计数，活跃设备数取各时段的最后一次快照。</p>
					</div>
					<div class="panel-facts">
						<span>节点 {{ formatCount(messageMetrics.servers) }}</span>
						<span>订阅端 {{ formatCount(messageMetrics.subscribers) }}</span>
					</div>
				</header>
				<div class="trend-toolbar">
					<el-radio-group v-model="trendRange" size="small" aria-label="消息总线趋势范围" @change="loadTrend">
						<el-radio-button value="24h">最近 24 小时</el-radio-button>
						<el-radio-button value="7d">最近 7 天</el-radio-button>
					</el-radio-group>
					<span>{{ trendRange === '24h' ? '按小时统计' : '每 6 小时统计' }}</span>
				</div>
				<div ref="trendPlotRef" class="trend-plot" :aria-busy="trendState === 'loading'">
					<div v-if="trendState === 'ready'" ref="messageChartRef" class="message-chart" role="img" aria-label="消息接收数、消息处理数、遥测数、属性数和活跃设备总量曲线"></div>
					<div v-else class="trend-status" role="status">
						<strong>{{ trendStatusText[trendState] }}</strong>
						<el-button v-if="trendState === 'error'" size="small" @click="loadTrend">重试</el-button>
					</div>
				</div>
				<p v-if="trendState === 'ready' && trendNote" class="trend-note">{{ trendNote }}</p>
				<div class="trend-summary">
					<div>
						<span>24 小时消息</span>
						<strong>{{ formatCount(messageTotal24h) }}</strong>
					</div>
					<div>
						<span>处理成功率</span>
						<strong>{{ percentText(messageSuccessRate) }}</strong>
					</div>
					<div>
						<span>失败消息</span>
						<strong :class="{ 'text-danger': messageFailureTotal > 0 }">{{ formatCount(messageFailureTotal) }}</strong>
					</div>
				</div>
			</article>

			<article v-if="!isDemo" class="dashboard-panel dashboard-panel--health">
				<header class="dashboard-panel__head">
					<div>
						<h2>平台健康</h2>
						<p>{{ healthReadAt ? '最近读取于 ' + dayjs(healthReadAt).format('HH:mm:ss') : '优先显示异常依赖与基础服务。' }}</p>
					</div>
					<span class="console-status" :class="healthTone" role="status">{{ healthSummary }}</span>
				</header>

				<div v-if="healthState === 'ready'" class="health-list">
					<div v-for="item in healthEntries" :key="item.name" class="health-item">
						<span class="health-item__indicator" :class="{ 'is-healthy': item.status === 'Healthy', 'is-degraded': item.status === 'Degraded', 'is-unknown': !healthStatusLabels[item.status] }" aria-hidden="true"></span>
						<div class="health-item__copy">
							<strong>{{ item.name }}</strong>
							<small>{{ item.description || '未提供补充说明' }}</small>
						</div>
						<span class="health-item__status">{{ healthStatusLabel(item.status) }}</span>
					</div>
				</div>
				<p v-else class="health-placeholder">{{ healthDescription }}</p>
			</article>
		</section>

		<section class="dashboard-lower">
			<article class="dashboard-panel capability-panel">
				<header class="dashboard-panel__head">
					<div>
						<h2>平台能力</h2>
						<p>按接入采集、实时规则和运维闭环组织日常工作入口。</p>
					</div>
				</header>
				<div class="capability-groups">
					<section v-for="group in capabilityGroups" :key="group.title" class="capability-group" :class="'tone-' + group.tone">
						<div class="capability-group__title">
							<el-icon><component :is="group.icon" /></el-icon>
							<div>
								<h3>{{ group.title }}</h3>
								<p>{{ group.description }}</p>
							</div>
						</div>
						<nav class="capability-links" :aria-label="group.title">
							<button v-for="link in group.links" :key="link.path" type="button" @click="openRoute(link.path)">
								<span>{{ link.label }}</span>
								<el-icon><ArrowRight /></el-icon>
							</button>
						</nav>
					</section>
				</div>
			</article>

			<article class="dashboard-panel attention-panel">
				<header class="dashboard-panel__head">
					<div>
						<h2>当前关注</h2>
						<p>根据真实运行数据生成的处置入口。</p>
					</div>
				</header>
				<div class="attention-list">
					<button
						v-for="item in attentionItems"
						:key="item.label"
						type="button"
						class="attention-item"
						:class="'tone-' + item.tone"
						:disabled="!item.path"
						@click="item.path && openRoute(item.path)"
					>
						<span class="attention-item__value">{{ item.value }}</span>
						<span class="attention-item__copy">
							<strong>{{ item.label }}</strong>
							<small>{{ item.hint }}</small>
						</span>
						<el-icon v-if="item.path"><ArrowRight /></el-icon>
					</button>
				</div>
			</article>
		</section>
	</div>
</template>

<script lang="ts" setup>
import dayjs from 'dayjs';
import * as echarts from 'echarts';
import type { EChartsOption, LineSeriesOption } from 'echarts';
import { isAxiosError } from 'axios';
import { computed, nextTick, onActivated, onBeforeUnmount, onMounted, ref, watch } from 'vue';
import { animate } from 'motion/mini';
import BezierEasing from 'bezier-easing';
import { useRouter } from 'vue-router';
import { ArrowRight, Bell, Box, Connection, Cpu, RefreshRight, SetUp } from '@element-plus/icons-vue';
import NumberFlow from '@number-flow/vue';
import { ElMessage } from 'element-plus';
import { storeToRefs } from 'pinia';
import { useAppInfo } from '/@/stores/appInfo';
import { useUserInfo } from '/@/stores/userInfo';
import { getDashboardTrend, getHealthChecks, getKanban, getMessageInfo } from '/@/api/dashboard';
import type { DashboardTrend, DashboardTrendRange } from '/@/api/dashboard';

const { userInfos } = storeToRefs(useUserInfo());
const isDemo = computed(() => Boolean(userInfos.value.demoResetMinutes));
const demoRole = computed(() => {
	const roles = userInfos.value.roles.flatMap((entry) => entry.split(','));
	if (roles.includes('tenantadmin')) return '演示租户管理员';
	if (roles.includes('customeradmin')) return '客户管理员';
	return '普通用户';
});

interface KanbanData {
	eventCount: number;
	onlineDeviceCount: number | null;
	onlineDeviceCountSource: 'database' | 'cache' | 'stale-cache' | 'unknown';
	onlineDeviceCountFreshness: 'fresh' | 'stale' | 'unknown';
	onlineDeviceCountReadAtUtc: string | null;
	attributesDataCount: number | null;
	deviceCount: number | null;
	alarmsCount: number;
	userCount: number;
	productCount?: number;
	ProductCount: number;
	rulesCount: number;
}

interface MessageMetrics {
	servers: number;
	subscribers: number;
	publishedSucceeded: number;
	receivedSucceeded: number;
	publishedFailed: number;
	receivedFailed: number;
	publishSuccessed: number[];
	publishFailed: number[];
	subscribeSuccessed: number[];
	subscribeFailed: number[];
}

interface HealthEntry {
	name: string;
	status: string;
	description: string;
	duration: string;
}

const router = useRouter();
let metricAnimations: Array<{ stop: () => void }> = [];
const storesAppInfo = useAppInfo();
const { appInfo } = storeToRefs(storesAppInfo);
const trendPlotRef = ref<HTMLDivElement>();
const messageChartRef = ref<HTMLDivElement>();
const trendRange = ref<DashboardTrendRange>('24h');
const trend = ref<DashboardTrend | null>(null);
const trendState = ref<DashboardTrend['state'] | 'loading' | 'forbidden' | 'error'>('loading');
let latestTrendRequest = 0;
let chartInstance: echarts.ECharts | undefined;
let chartResizeObserver: ResizeObserver | undefined;
const loading = ref(false);
const lastUpdated = ref<Date | null>(null);
const healthEntries = ref<HealthEntry[]>([]);
const healthState = ref<'loading' | 'ready' | 'empty' | 'forbidden' | 'error'>('loading');
const healthReadAt = ref<Date | null>(null);
const kanban = ref<KanbanData>({
	eventCount: 0,
	onlineDeviceCount: null,
	onlineDeviceCountSource: 'unknown',
	onlineDeviceCountFreshness: 'unknown',
	onlineDeviceCountReadAtUtc: null,
	attributesDataCount: null,
	deviceCount: null,
	alarmsCount: 0,
	userCount: 0,
	ProductCount: 0,
	rulesCount: 0,
});
const messageMetrics = ref<MessageMetrics>({
	servers: 0,
	subscribers: 0,
	publishedSucceeded: 0,
	receivedSucceeded: 0,
	publishedFailed: 0,
	receivedFailed: 0,
	publishSuccessed: [],
	publishFailed: [],
	subscribeSuccessed: [],
	subscribeFailed: [],
});

const trendStatusText = {
	loading: '正在加载消息总线趋势…',
	collecting: '趋势数据尚未采集，请稍后刷新。',
	empty: '所选时段暂无趋势记录。',
	forbidden: '当前账号无权查看消息总线趋势。',
	error: '消息总线趋势加载失败。',
};
const trendMetrics = [
	{ key: 'received', label: '消息接收数', color: '--iotsharp-profile-accent', fallback: '#21876F', symbol: 'circle' },
	{ key: 'processed', label: '消息处理数', color: '--iotsharp-data-accent', fallback: '#4675B7', symbol: 'diamond' },
	{ key: 'telemetry', label: '遥测数', color: '--iotsharp-operation-accent', fallback: '#A9691C', symbol: 'triangle' },
	{ key: 'attributes', label: '属性数', color: '--dashboard-attributes-color', fallback: '#954D71', symbol: 'rect' },
	{ key: 'onlineDevices', label: '活跃设备总量', color: '--iotsharp-text-muted', fallback: '#5F7186', symbol: 'pin' },
] as const;
const trendNote = computed(() => {
	const points = trend.value?.points ?? [];
	const hasGaps = points.some((point) => trendMetrics.some(({ key }) => point[key] == null));
	const hasPartialPoints = points.some((point) => point.partial && trendMetrics.some(({ key }) => point[key] != null));
	return [
		hasGaps ? '曲线空缺表示该时段的数据尚未采集。' : '',
		hasPartialPoints ? '采集未完成的时段仅显示已采集数据。' : '',
	].filter(Boolean).join(' ');
});

const versionText = computed(() => (appInfo.value.version ? '版本 ' + appInfo.value.version : '自托管部署'));
const lastUpdatedText = computed(() => (lastUpdated.value ? dayjs(lastUpdated.value).format('HH:mm:ss') : '尚未同步'));
const activityRate = computed(() => {
	const { deviceCount, onlineDeviceCount } = kanban.value;
	return deviceCount && onlineDeviceCount !== null ? ratio(onlineDeviceCount, deviceCount) : null;
});
const activityEvidenceText = computed(() => {
	if (kanban.value.onlineDeviceCount === null || kanban.value.onlineDeviceCountFreshness === 'unknown') {
		return '活跃状态未知，当前没有可确认的在线统计证据。';
	}
	const source = kanban.value.onlineDeviceCountSource === 'database'
		? '数据库'
		: kanban.value.onlineDeviceCountSource === 'cache'
			? '缓存'
			: '过期缓存';
	const freshness = kanban.value.onlineDeviceCountFreshness === 'fresh' ? '新鲜' : '过期';
	return `证据来源 ${source}，状态 ${freshness}`;
});
const healthyChecksCount = computed(() => healthEntries.value.filter((item) => item.status === 'Healthy').length);
const unhealthyChecksCount = computed(() => healthEntries.value.filter((item) => item.status === 'Degraded' || item.status === 'Unhealthy').length);
const unknownChecksCount = computed(() => healthEntries.value.length - healthyChecksCount.value - unhealthyChecksCount.value);
const hasUnhealthyChecks = computed(() => unhealthyChecksCount.value > 0);
const hasHealthResults = computed(() => healthState.value === 'ready' && unknownChecksCount.value === 0);
const healthRate = computed(() => ratio(healthyChecksCount.value, healthEntries.value.length));
const healthStateText = {
	loading: ['检查数据加载中', '正在读取平台健康检查。'],
	empty: ['暂无检查数据', '尚未收到平台健康检查结果。'],
	forbidden: ['无权查看', '当前账号无法读取平台健康检查。'],
	error: ['读取失败', '无法读取平台健康检查，请刷新重试。'],
};
const healthSummary = computed(() => {
	if (healthState.value !== 'ready') return healthStateText[healthState.value][0];
	if (hasUnhealthyChecks.value) return unhealthyChecksCount.value + ' 项待处理';
	return unknownChecksCount.value ? '检查状态未知' : '检查通过';
});
const healthDescription = computed(() => {
	if (healthState.value !== 'ready') return healthStateText[healthState.value][1];
	const normal = healthyChecksCount.value + ' / ' + healthEntries.value.length + ' 项正常';
	return unknownChecksCount.value ? normal + '，' + unknownChecksCount.value + ' 项未知' : normal;
});
const healthTone = computed(() => ({
	'console-status--success': hasHealthResults.value && !hasUnhealthyChecks.value,
	'console-status--warning': healthState.value === 'ready' && (hasUnhealthyChecks.value || unknownChecksCount.value > 0),
	'console-status--danger': healthState.value === 'error',
}));
const messageFailureTotal = computed(() => messageMetrics.value.publishedFailed + messageMetrics.value.receivedFailed);
const messageTotal24h = computed(
	() =>
		sumValues(messageMetrics.value.publishSuccessed) +
		sumValues(messageMetrics.value.publishFailed) +
		sumValues(messageMetrics.value.subscribeSuccessed) +
		sumValues(messageMetrics.value.subscribeFailed)
);
const messageSuccessRate = computed(() =>
	ratio(
		messageMetrics.value.publishedSucceeded + messageMetrics.value.receivedSucceeded,
		messageMetrics.value.publishedSucceeded + messageMetrics.value.receivedSucceeded + messageFailureTotal.value
	)
);

const overviewMetrics = computed(() => [
	{ label: '设备总数', numericValue: kanban.value.deviceCount, hint: '运行实例', icon: Box, tone: 'data' },
	{ label: '活跃设备', numericValue: kanban.value.onlineDeviceCount, hint: activityRate.value === null ? '暂无活跃占比' : percentText(activityRate.value) + ' 活跃', icon: Connection, tone: 'success' },
	{ label: '产品', numericValue: kanban.value.productCount ?? kanban.value.ProductCount, hint: '能力模板', icon: Cpu, tone: 'profile' },
	{ label: '实时规则', numericValue: kanban.value.rulesCount, hint: '规则链', icon: SetUp, tone: 'data' },
	{ label: '告警设备', numericValue: kanban.value.alarmsCount, hint: '当前告警', icon: Bell, tone: 'warning' },
	{ label: '平台事件', numericValue: kanban.value.eventCount, hint: '事件记录', icon: RefreshRight, tone: 'operation' },
]);

const capabilityGroups = [
	{
		title: '接入与采集',
		tone: 'profile',
		description: '建模业务对象，管理设备与边缘运行时。',
		icon: Connection,
		links: [
			{ label: '产品', path: '/iot/product/productlist' },
			{ label: '资产', path: '/iot/assets/assetlist' },
			{ label: '设备', path: '/iot/devices/devicelist' },
			{ label: '设备健康', path: '/iot/health/overview' },
			{ label: 'Edge 节点', path: '/iot/devices/edgelist' },
		],
	},
	{
		title: '实时规则',
		tone: 'data',
		description: '设计实时规则并查看处理事件。',
		icon: SetUp,
		links: [
			{ label: '规则链', path: '/iot/rules/flowlist' },
			{ label: '规则审计', path: '/iot/rules/flowevents' },
			{ label: '设备告警', path: '/iot/alarms/alarmlist' },
		],
	},
	{
		title: '运维与发布',
		tone: 'operation',
		description: '围绕边缘任务、配置版本与运行诊断闭环。',
		icon: Cpu,
		links: [
			{ label: 'Edge 任务', path: '/iot/devices/edgetasks' },
			{ label: 'Edge 节点', path: '/iot/devices/edgelist' },
		],
	},
];

const attentionItems = computed(() => {
	const items = [];
	if (hasUnhealthyChecks.value) {
		items.push({ label: '健康检查异常', value: unhealthyChecksCount.value + ' 项', hint: '检查依赖与基础服务', tone: 'danger', path: '' });
	}
	if (messageFailureTotal.value > 0) {
		items.push({ label: '失败消息', value: formatCount(messageFailureTotal.value) + ' 条', hint: '查看规则审计与消息时段', tone: 'warning', path: '/iot/rules/flowevents' });
	}
	if (kanban.value.alarmsCount > 0) {
		items.push({ label: '设备告警', value: formatCount(kanban.value.alarmsCount) + ' 台', hint: '进入告警列表处置', tone: 'danger', path: '/iot/alarms/alarmlist' });
	}
	if (!items.length) {
		items.push({ label: '暂无待处理异常', value: '正常', hint: '当前采集到的运行指标未发现异常', tone: 'success', path: '' });
	}
	return items;
});

const formatCount = (value: number | null | undefined) => value === null || value === undefined ? '—' : new Intl.NumberFormat('zh-CN').format(value);
const percentText = (value: number) => value.toFixed(1) + '%';
const ratio = (value: number, total: number) => (total ? (value / total) * 100 : 0);
const sumValues = (values: number[]) => values.reduce((sum, current) => sum + current, 0);
const healthStatusLabels: Record<string, string> = { Healthy: '正常', Degraded: '降级', Unhealthy: '异常' };
const healthStatusLabel = (status: string) => healthStatusLabels[status] || '未知';
const openRoute = (path: string) => void router.push(path);

function normalizeHealthEntries(payload: any): HealthEntry[] {
	const latestExecution = Array.isArray(payload) ? payload[0] : undefined;
	const rawEntries = latestExecution?.entries ? Object.entries(latestExecution.entries) : [];
	return rawEntries
		.map(([name, entry]: [string, any]) => ({
			name,
			status: entry?.status ?? 'Unknown',
			description: entry?.description ?? '',
			duration: entry?.duration ?? '',
		}))
		.sort((left, right) => Number(left.status === 'Healthy') - Number(right.status === 'Healthy'));
}

function renderChart() {
	const element = messageChartRef.value;
	const data = trend.value;
	if (!element || !data) {
		chartInstance?.dispose();
		chartInstance = undefined;
		return;
	}
	if (!element.clientWidth || !element.clientHeight) return;
	chartInstance ??= echarts.init(element);
	const themeStyles = getComputedStyle(element);
	const text = themeStyles.getPropertyValue('--iotsharp-text-muted').trim() || '#71807C';
	const border = themeStyles.getPropertyValue('--iotsharp-border').trim() || '#DFE7E4';
	const popover = themeStyles.getPropertyValue('--iotsharp-surface').trim() || '#FFFFFF';
	const popoverText = themeStyles.getPropertyValue('--iotsharp-text').trim() || '#23332F';
	const axisLabel = { color: text, fontSize: 10 };
	const series: LineSeriesOption[] = trendMetrics.map((metric) => ({
		name: metric.label,
		type: 'line',
		yAxisIndex: metric.key === 'onlineDevices' ? 1 : 0,
		connectNulls: false,
		symbol: metric.symbol,
		symbolSize: 6,
		itemStyle: { color: themeStyles.getPropertyValue(metric.color).trim() || metric.fallback },
		lineStyle: { width: 2, type: metric.key === 'onlineDevices' ? 'dashed' : metric.key === 'attributes' ? 'dotted' : 'solid' },
		data: data.points.map((point) => point[metric.key] ?? '-'),
	}));
	const option: EChartsOption = {
		animationDuration: 420,
		tooltip: {
			trigger: 'axis',
			confine: true,
			renderMode: 'richText',
			backgroundColor: popover,
			borderColor: border,
			textStyle: { color: popoverText },
			formatter: (params) => {
				const index = Array.isArray(params) ? params[0]?.dataIndex : params.dataIndex;
				if (index === undefined) return '';
				const point = data.points[index];
				if (!point) return '';
				const start = dayjs(point.startUtc);
				const end = start.add(data.bucketMinutes, 'minute');
				const values = trendMetrics.map(({ key, label }) => {
					const value = point[key];
					const unit = key === 'onlineDevices' ? ' 台' : ' 条';
					return label + '  ' + (value == null ? '未采集' : formatCount(value) + unit);
				});
				const interval = start.format('MM-DD HH:mm') + ' — ' + end.format('MM-DD HH:mm');
				return [interval + (point.partial ? '（采集未完成）' : ''), ...values].join('\n');
			},
		},
		legend: { top: 0, left: 6, right: 6, itemWidth: 20, itemGap: 10, textStyle: { color: text, fontSize: 11 } },
		grid: { top: 66, right: 12, bottom: 12, left: 12, containLabel: true },
		xAxis: {
			type: 'category',
			boundaryGap: false,
			data: data.points.map((point) => point.startUtc),
			axisLine: { lineStyle: { color: border } },
			axisLabel: {
				...axisLabel,
				hideOverlap: true,
				formatter: (value, index) => {
					const time = dayjs(value);
					return time.format(data.range === '7d' || index === 0 || time.hour() === 0 ? 'MM-DD HH:mm' : 'HH:mm');
				},
			},
		},
		yAxis: [
			{ type: 'value', min: 0, minInterval: 1, name: '条', nameTextStyle: axisLabel, axisLabel, splitLine: { lineStyle: { color: border, type: 'dashed' } } },
			{ type: 'value', min: 0, minInterval: 1, name: '台', nameTextStyle: axisLabel, axisLabel, splitLine: { show: false } },
		],
		series,
	};
	chartInstance.setOption(option);
}

function resizeChart() {
	if (chartInstance) chartInstance.resize();
	else renderChart();
}

async function loadTrend() {
	const requestId = ++latestTrendRequest;
	const range = trendRange.value;
	trendState.value = 'loading';
	trend.value = null;
	try {
		const data = await getDashboardTrend(range);
		if (requestId !== latestTrendRequest) return;
		const expectedBucketMinutes = range === '24h' ? 60 : 360;
		if (data?.range !== range || data.bucketMinutes !== expectedBucketMinutes
			|| !Array.isArray(data.points) || !['ready', 'empty', 'collecting'].includes(data.state)) {
			throw new Error('Invalid dashboard trend response');
		}
		trend.value = data;
		trendState.value = data.state;
	} catch (error) {
		if (requestId !== latestTrendRequest) return;
		const status = isAxiosError(error) ? error.response?.status : undefined;
		trendState.value = status === 401 || status === 403 ? 'forbidden' : 'error';
	}
}

async function fetchDashboardData() {
	if (loading.value) return;
	loading.value = true;
	try {
		if (isDemo.value) {
			const result = await getKanban();
			kanban.value = { ...kanban.value, ...result.data };
			lastUpdated.value = new Date();
			return;
		}
		healthState.value = 'loading';
		const [kanbanRes, messageRes, healthRes] = await Promise.allSettled([getKanban(), getMessageInfo(), getHealthChecks()]);
		if (kanbanRes.status === 'fulfilled' && kanbanRes.value?.data) kanban.value = { ...kanban.value, ...kanbanRes.value.data };
		else clearDeviceSummary();
		if (messageRes.status === 'fulfilled') messageMetrics.value = { ...messageMetrics.value, ...messageRes.value.data };
		if (healthRes.status === 'fulfilled') {
			healthEntries.value = normalizeHealthEntries(healthRes.value);
			healthState.value = healthEntries.value.length ? 'ready' : 'empty';
			healthReadAt.value = new Date();
		} else {
			healthEntries.value = [];
			healthReadAt.value = null;
			const status = healthRes.reason?.response?.status;
			healthState.value = status === 401 || status === 403 ? 'forbidden' : 'error';
		}
		const results = [kanbanRes, messageRes, healthRes];
		if (results.some((result) => result.status === 'fulfilled')) lastUpdated.value = new Date();
		if (results.some((result) => result.status === 'rejected')) {
			ElMessage.error('部分运行概览数据加载失败，请稍后重试');
		}
	} catch {
		clearDeviceSummary();
		ElMessage.error('运行概览加载失败，请稍后重试');
	} finally {
		loading.value = false;
	}
}

function clearDeviceSummary() {
	kanban.value = {
		...kanban.value,
		deviceCount: null,
		onlineDeviceCount: null,
		onlineDeviceCountSource: 'unknown',
		onlineDeviceCountFreshness: 'unknown',
		onlineDeviceCountReadAtUtc: null,
		attributesDataCount: null,
	};
}

function refreshDashboard() {
	void fetchDashboardData();
	if (!isDemo.value) void loadTrend();
}

function animateOverviewMetrics() {
	if (window.matchMedia('(prefers-reduced-motion: reduce)').matches) return;
	const rootStyles = getComputedStyle(document.documentElement);
	const duration = Number.parseFloat(rootStyles.getPropertyValue('--iotsharp-motion-enter')) / 1000 || 0.42;
	const stagger = Number.parseFloat(rootStyles.getPropertyValue('--iotsharp-motion-stagger')) / 1000 || 0.04;
	const easingMatch = rootStyles.getPropertyValue('--iotsharp-ease-emphasis').match(/cubic-bezier\(([^)]+)\)/);
	const easingPoints = easingMatch?.[1].split(',').map(Number);
	const dashboardEntranceEase = easingPoints?.length === 4 && easingPoints.every(Number.isFinite)
		? BezierEasing(easingPoints[0], easingPoints[1], easingPoints[2], easingPoints[3])
		: BezierEasing(0.16, 1, 0.3, 1);
	metricAnimations.forEach((animation) => animation.stop());
	metricAnimations = Array.from(document.querySelectorAll<HTMLElement>('.overview-metric')).map((element, index) =>
		animate(element, { opacity: [0, 1], y: [10, 0] }, { duration, delay: index * stagger, ease: dashboardEntranceEase })
	);
}
const onThemeChange = () => void nextTick(renderChart);

watch([trend, messageChartRef], renderChart, { flush: 'post' });
onMounted(() => {
	chartResizeObserver = new ResizeObserver(resizeChart);
	if (trendPlotRef.value) chartResizeObserver.observe(trendPlotRef.value);
	window.addEventListener('iotsharp-theme-change', onThemeChange);
	refreshDashboard();
	nextTick(animateOverviewMetrics);
});

onActivated(() => void nextTick(resizeChart));
onBeforeUnmount(() => {
	latestTrendRequest++;
	chartResizeObserver?.disconnect();
	window.removeEventListener('iotsharp-theme-change', onThemeChange);
	metricAnimations.forEach((animation) => animation.stop());
	metricAnimations = [];
	chartInstance?.dispose();
});
</script>

<style scoped lang="scss">
.ops-dashboard {
	--dashboard-attributes-color: #954d71;
	display: flex;
	flex-direction: column;
	gap: var(--iotsharp-gap-content);
	color: var(--iotsharp-text);
}

:global(.dark .ops-dashboard) {
	--dashboard-attributes-color: #f6a0cd;
}

.tone-profile {
	--dashboard-accent: var(--iotsharp-profile-accent);
	--dashboard-tint: var(--iotsharp-profile-surface);
}

.tone-data {
	--dashboard-accent: var(--iotsharp-data-accent, var(--iotsharp-theme-signal));
	--dashboard-tint: var(--iotsharp-data-surface, var(--iotsharp-theme-signal-soft));
}

.tone-operation {
	--dashboard-accent: var(--iotsharp-operation-accent, var(--iotsharp-theme-contrast));
	--dashboard-tint: var(--iotsharp-operation-surface, var(--iotsharp-surface-muted));
}

.tone-success {
	--dashboard-accent: var(--iotsharp-success);
	--dashboard-tint: var(--iotsharp-success-surface);
}

.tone-warning {
	--dashboard-accent: var(--iotsharp-warning);
	--dashboard-tint: var(--iotsharp-warning-surface);
}

.overview-bar {
	padding: var(--iotsharp-space-10) var(--iotsharp-space-12) 0;
	border: 1px solid var(--iotsharp-border);
	border-radius: var(--iotsharp-radius-panel);
	background: linear-gradient(115deg, var(--iotsharp-surface), var(--iotsharp-page));
	box-shadow: var(--iotsharp-shadow-panel);
}

.overview-bar__head,
.dashboard-panel__head,
.overview-bar__tools,
.panel-facts {
	display: flex;
	align-items: center;
	justify-content: space-between;
	gap: var(--iotsharp-gap-content);
}

.overview-bar__copy h1 {
	margin: 0;
	color: var(--iotsharp-ink);
	font-size: var(--iotsharp-page-title);
	font-weight: 700;
	letter-spacing: 0;
}

.overview-bar__copy p,
.dashboard-panel__head p,
.capability-group__title p {
	margin: var(--iotsharp-space-6) 0 0;
	color: var(--iotsharp-text-soft);
	font-size: var(--iotsharp-font-label);
	line-height: 1.55;
}

.overview-bar__tools {
	justify-content: flex-end;
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
}

.overview-bar__tools .el-button {
	height: var(--iotsharp-action-height);
	border-radius: var(--iotsharp-radius-control);
}

.overview-metrics {
	display: grid;
	grid-template-columns: repeat(var(--iotsharp-metric-columns), minmax(0, 1fr));
	gap: var(--iotsharp-gap-compact);
	margin: var(--iotsharp-space-8) 0 var(--iotsharp-space-10);
}

.overview-metric {
	display: grid;
	min-height: var(--iotsharp-size-metric-min);
	min-width: 0;
	padding: var(--iotsharp-gap-compact) var(--iotsharp-space-12);
	border: 1px solid var(--iotsharp-border);
	border-radius: var(--iotsharp-radius-control);
	background: var(--iotsharp-surface);
}

.overview-metric__topline {
	display: flex;
	align-items: center;
	justify-content: space-between;
	gap: var(--iotsharp-gap-compact);
}

.overview-metric dt,
.trend-summary span {
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
}

.overview-metric__icon {
	width: var(--iotsharp-size-25);
	height: var(--iotsharp-size-25);
	border-radius: var(--iotsharp-radius-control);
	background: var(--dashboard-tint);
	color: var(--dashboard-accent);
	font-size: var(--iotsharp-font-body);
}

.overview-metric dd {
	margin: var(--iotsharp-space-4) 0 0;
	color: var(--iotsharp-ink);
	font-size: var(--iotsharp-font-metric);
	font-weight: 700;
	font-variant-numeric: tabular-nums;
}

.overview-metric dd :deep(number-flow-vue) {
	display: inline-block;
}

.overview-metric small {
	display: block;
	margin-top: var(--iotsharp-space-2);
	color: var(--iotsharp-text-soft);
	font-size: var(--iotsharp-font-label);
}

.dashboard-spotlight {
	display: grid;
	grid-template-columns: minmax(var(--iotsharp-size-detail-column), 0.85fr) minmax(var(--iotsharp-size-picker-sm), 1.5fr) minmax(var(--iotsharp-size-detail-column), 0.85fr);
	gap: var(--iotsharp-space-16);
}

.dashboard-spotlight.dashboard-spotlight--demo {
	grid-template-columns: minmax(0, 1fr);
}

.dashboard-core,
.dashboard-lower {
	display: grid;
	grid-template-columns: minmax(0, 2fr) minmax(var(--iotsharp-size-field-max), 1fr);
	gap: var(--iotsharp-space-16);
}

.dashboard-panel {
	min-width: 0;
	border: 1px solid var(--iotsharp-border);
	border-radius: var(--iotsharp-radius-panel);
	background: var(--iotsharp-surface);
	box-shadow: var(--iotsharp-shadow-panel);
}

.dashboard-panel__head {
	flex-wrap: wrap;
	min-height: var(--iotsharp-size-62);
	align-items: flex-start;
	padding: var(--iotsharp-space-12) var(--iotsharp-space-16);
	border-bottom: 1px solid var(--iotsharp-border);
}

.dashboard-panel__head h2 {
	margin: 0;
	color: var(--iotsharp-ink);
	font-size: var(--iotsharp-font-title);
	font-weight: 680;
	letter-spacing: 0;
}

.status-card__body {
	display: flex;
	align-items: center;
	gap: var(--iotsharp-gap-content);
	flex-wrap: wrap;
	min-height: var(--iotsharp-size-snapshot);
	padding: var(--iotsharp-panel-padding);
}

.status-card__evidence {
	margin: calc(-1 * var(--iotsharp-space-4)) var(--iotsharp-space-16) var(--iotsharp-space-16);
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
}

.status-donut {
	position: relative;
	display: grid;
	width: var(--iotsharp-size-donut);
	height: var(--iotsharp-size-donut);
	flex: 0 0 var(--iotsharp-size-donut);
	place-items: center;
	border-radius: 50%;
	background: conic-gradient(var(--iotsharp-success) 0 var(--status-progress), var(--iotsharp-surface-muted) var(--status-progress) 100%);
}

.status-donut::after {
	position: absolute;
	inset: 10px;
	border-radius: inherit;
	background: var(--iotsharp-surface);
	content: '';
}

.status-donut__center {
	position: relative;
	z-index: 1;
	display: grid;
	justify-items: center;
	gap: var(--iotsharp-space-2);
}

.status-donut__center strong {
	color: var(--iotsharp-ink);
	font-size: var(--iotsharp-font-subtitle);
	font-variant-numeric: tabular-nums;
}

.status-donut__center span {
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
}

.status-legend {
	min-width: var(--iotsharp-size-summary);
	display: grid;
	flex: 1;
	gap: var(--iotsharp-space-10);
	margin: 0;
	padding: 0;
	list-style: none;
}

.status-legend li {
	display: grid;
	grid-template-columns: var(--iotsharp-size-dot-lg) minmax(0, 1fr) auto;
	align-items: center;
	gap: var(--iotsharp-gap-compact);
	color: var(--iotsharp-text-soft);
	font-size: var(--iotsharp-font-label);
}

.status-legend strong {
	color: var(--iotsharp-ink);
	font-size: var(--iotsharp-font-label);
	font-variant-numeric: tabular-nums;
}

.status-legend__dot {
	width: var(--iotsharp-size-dot);
	height: var(--iotsharp-size-dot);
	border-radius: 50%;
}

.status-legend__dot--online { background: var(--iotsharp-success); }
.status-legend__dot--total { background: var(--iotsharp-border-strong); }

.health-summary {
	display: grid;
	gap: var(--iotsharp-gap-icon);
}

.health-summary strong {
	color: var(--iotsharp-ink);
	font-size: var(--iotsharp-font-body);
}

.health-summary span {
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
	line-height: 1.5;
}

.signal-card {
	display: grid;
	grid-template-columns: minmax(0, 1fr) var(--iotsharp-size-column);
	align-items: center;
	min-height: var(--iotsharp-size-signal-height);
	padding: var(--iotsharp-space-20);
	overflow: hidden;
	background: linear-gradient(120deg, var(--iotsharp-surface), var(--iotsharp-data-surface, var(--iotsharp-theme-signal-soft)));
}

.signal-card__copy {
	position: relative;
	z-index: 1;
}

.signal-card__copy h2 {
	margin: 0;
	color: var(--iotsharp-ink);
	font-size: var(--iotsharp-font-metric);
	font-weight: 700;
}

.signal-card__copy p {
	max-width: 30ch;
	margin: var(--iotsharp-space-8) 0 var(--iotsharp-space-16);
	color: var(--iotsharp-text-soft);
	font-size: var(--iotsharp-font-label);
	line-height: 1.7;
}

.signal-card__facts {
	display: grid;
	gap: var(--iotsharp-gap-icon);
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
}

.signal-card__facts b {
	margin-right: var(--iotsharp-space-4);
	color: var(--iotsharp-data-accent, var(--iotsharp-theme-signal));
	font-size: var(--iotsharp-font-body);
	font-variant-numeric: tabular-nums;
}

.signal-card__visual {
	position: relative;
	height: var(--iotsharp-size-column);
}

.signal-card__orbit,
.signal-card__line {
	position: absolute;
	border: 1px solid rgba(var(--iotsharp-accent-rgb), 0.28);
	border-radius: 50%;
}

.signal-card__orbit--outer {
	inset: 8px 0 8px 6px;
	transform: rotate(-18deg) scaleY(0.58);
}

.signal-card__orbit--inner {
	inset: 30px 20px 30px 26px;
	border-color: rgba(var(--iotsharp-accent-rgb), 0.18);
	transform: rotate(28deg) scaleY(0.52);
}

.signal-card__line {
	width: var(--iotsharp-size-signal);
	height: var(--iotsharp-size-rule);
	border: 0;
	border-top: 1px dashed rgba(var(--iotsharp-accent-rgb), 0.42);
	border-radius: 0;
	transform-origin: left center;
}

.signal-card__line--one { top: 58px; left: 86px; transform: rotate(-26deg); }
.signal-card__line--two { top: 114px; left: 88px; transform: rotate(23deg); }

.signal-card__core {
	position: absolute;
	top: 50%;
	left: 50%;
	display: grid;
	width: var(--iotsharp-size-tile);
	height: var(--iotsharp-size-tile);
	place-items: center;
	align-content: center;
	gap: var(--iotsharp-space-4);
	transform: translate(-50%, -50%);
	border: 1px solid rgba(var(--iotsharp-accent-rgb), 0.45);
	border-radius: 50%;
	background: var(--iotsharp-surface-soft);
	box-shadow: 0 10px 26px rgba(var(--iotsharp-accent-rgb), 0.16);
	color: var(--iotsharp-data-accent, var(--iotsharp-theme-signal));
}

.signal-card__core span { font-size: var(--iotsharp-font-label); font-weight: 700; }
.signal-card__node {
	position: absolute;
	padding: var(--iotsharp-space-6) var(--iotsharp-space-8);
	border-radius: var(--iotsharp-radius-control);
	background: var(--iotsharp-surface-soft);
	box-shadow: 0 5px 12px rgba(var(--iotsharp-accent-rgb), 0.1);
	color: var(--iotsharp-data-accent, var(--iotsharp-theme-signal));
	font-size: var(--iotsharp-font-label);
}

.signal-card__node--a { top: 28px; left: 2px; }
.signal-card__node--b { right: 2px; top: 68px; }
.signal-card__node--c { bottom: 25px; left: 8px; }

.panel-facts {
	flex: 0 0 auto;
	white-space: nowrap;
	justify-content: flex-end;
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
}

.panel-facts span {
	padding: var(--iotsharp-space-6) var(--iotsharp-space-8);
	border-radius: var(--iotsharp-radius-small);
	background: var(--iotsharp-data-surface, var(--iotsharp-theme-signal-soft));
	color: var(--iotsharp-data-accent, var(--iotsharp-theme-signal));
}

.trend-toolbar {
	display: flex;
	flex-wrap: wrap;
	align-items: center;
	justify-content: space-between;
	gap: var(--iotsharp-gap-compact) var(--iotsharp-gap-content);
	padding: var(--iotsharp-space-12) var(--iotsharp-space-16) var(--iotsharp-space-6);
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
}

.trend-plot {
	height: var(--iotsharp-size-trend);
	padding: var(--iotsharp-space-4) var(--iotsharp-space-8) 0;
}

.message-chart {
	width: 100%;
	height: 100%;
}

.trend-status {
	display: grid;
	height: 100%;
	place-content: center;
	justify-items: center;
	gap: var(--iotsharp-gap-content);
	padding: var(--iotsharp-space-12);
	color: var(--iotsharp-text-muted);
	text-align: center;
	font-size: var(--iotsharp-font-label);
}

.trend-status strong {
	font-weight: 500;
}

.trend-note {
	margin: 0;
	padding: 0 var(--iotsharp-space-16) var(--iotsharp-space-10);
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
}

.trend-summary {
	display: grid;
	grid-template-columns: repeat(3, minmax(0, 1fr));
	border-top: 1px solid var(--iotsharp-border);
}

.trend-summary > div {
	padding: var(--iotsharp-space-12) var(--iotsharp-space-16);
	border-left: 1px solid var(--iotsharp-border);
}

.trend-summary > div:first-child {
	border-left: 0;
}

.trend-summary strong {
	display: block;
	margin-top: var(--iotsharp-space-2);
	color: var(--iotsharp-ink);
	font-size: var(--iotsharp-font-title);
	font-variant-numeric: tabular-nums;
}

.text-danger {
	color: var(--iotsharp-danger) !important;
}

.health-placeholder {
	margin: 0;
	padding: var(--iotsharp-panel-padding);
	color: var(--iotsharp-text-muted);
}

.health-list {
	padding: var(--iotsharp-space-4) 0;
}

.health-item {
	display: grid;
	grid-template-columns: var(--iotsharp-size-dot-lg) minmax(0, 1fr) auto;
	align-items: center;
	gap: var(--iotsharp-space-10);
	min-height: var(--iotsharp-size-52);
	padding: var(--iotsharp-space-8) var(--iotsharp-space-16);
	border-bottom: 1px solid var(--iotsharp-border);
}

.health-item:last-child {
	border-bottom: 0;
}

.health-item__indicator {
	width: var(--iotsharp-size-dot);
	height: var(--iotsharp-size-dot);
	border-radius: 50%;
	background: var(--iotsharp-danger);
}

.health-item__indicator.is-healthy {
	background: var(--iotsharp-success);
}

.health-item__indicator.is-degraded {
	background: var(--iotsharp-warning);
}

.health-item__indicator.is-unknown {
	background: var(--iotsharp-text-muted);
}

.health-item__copy {
	display: grid;
	min-width: 0;
	gap: var(--iotsharp-space-2);
}

.health-item__copy strong {
	overflow: hidden;
	color: var(--iotsharp-text);
	font-size: var(--iotsharp-font-label);
	text-overflow: ellipsis;
	white-space: nowrap;
}

.health-item__copy small,
.health-item__status {
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
}

.capability-groups {
	display: grid;
	grid-template-columns: repeat(3, minmax(0, 1fr));
}

.capability-group {
	min-width: 0;
	padding: var(--iotsharp-panel-padding);
	border-left: 1px solid var(--iotsharp-border);
}

.capability-group:first-child {
	border-left: 0;
}

.capability-group__title {
	display: grid;
	grid-template-columns: var(--iotsharp-size-30) minmax(0, 1fr);
	gap: var(--iotsharp-space-10);
}

.capability-group__title > .el-icon {
	width: var(--iotsharp-size-30);
	height: var(--iotsharp-size-30);
	border-radius: var(--iotsharp-radius-control);
	background: var(--dashboard-tint);
	color: var(--dashboard-accent);
}

.capability-group__title h3 {
	margin: 0;
	color: var(--iotsharp-ink);
	font-size: var(--iotsharp-font-compact);
}

.capability-links {
	display: grid;
	gap: var(--iotsharp-space-2);
	margin-top: var(--iotsharp-space-12);
}

.capability-links button {
	display: flex;
	width: 100%;
	min-height: var(--iotsharp-control-md);
	align-items: center;
	justify-content: space-between;
	padding: 0 var(--iotsharp-space-8);
	border: 0;
	border-radius: var(--iotsharp-radius-small);
	background: transparent;
	color: var(--iotsharp-text-soft);
	font: inherit;
	font-size: var(--iotsharp-font-label);
	cursor: pointer;
}

.capability-links button:hover,
.capability-links button:focus-visible {
	background: var(--dashboard-tint);
	color: var(--dashboard-accent);
}

.attention-list {
	display: grid;
	padding: var(--iotsharp-space-6) 0;
}

.attention-item {
	display: grid;
	grid-template-columns: var(--iotsharp-size-rail) minmax(0, 1fr) var(--iotsharp-size-icon);
	align-items: center;
	gap: var(--iotsharp-space-10);
	min-height: var(--iotsharp-size-58);
	padding: var(--iotsharp-space-8) var(--iotsharp-space-16);
	border: 0;
	border-bottom: 1px solid var(--iotsharp-border);
	background: transparent;
	color: inherit;
	font: inherit;
	text-align: left;
	cursor: pointer;
}

.attention-item:last-child {
	border-bottom: 0;
}

.attention-item:not(:disabled):hover {
	background: var(--iotsharp-surface-muted);
}

.attention-item:disabled {
	cursor: default;
}

.attention-item__value {
	font-size: var(--iotsharp-font-label);
	font-weight: 700;
	font-variant-numeric: tabular-nums;
}

.tone-success .attention-item__value {
	color: var(--iotsharp-success);
}

.tone-warning .attention-item__value {
	color: var(--iotsharp-warning);
}

.tone-danger .attention-item__value {
	color: var(--iotsharp-danger);
}

.attention-item__copy {
	display: grid;
	min-width: 0;
	gap: var(--iotsharp-space-2);
}

.attention-item__copy strong {
	font-size: var(--iotsharp-font-label);
}

.attention-item__copy small {
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
	line-height: 1.4;
}

/* 平板第一行并排两个状态面板，跨栏信息放到第二行，避免自动放置留下半行空白。 */
@media (min-width: 768px) and (max-width: 1160px) {
	.dashboard-spotlight .signal-card { grid-row: 2; }
}

@media (max-width: 1160px) {

	.dashboard-spotlight {
		grid-template-columns: repeat(2, minmax(0, 1fr));
	}

	.signal-card {
		grid-column: 1 / -1;
		grid-template-columns: minmax(0, 1fr) var(--iotsharp-size-designer-rail);
	}

	.dashboard-core,
	.dashboard-lower {
		grid-template-columns: 1fr;
	}
}

@media (max-width: 767px) {
	.overview-bar {
		padding: var(--iotsharp-space-8) var(--iotsharp-space-10) 0;
	}

	.overview-bar__head {
		align-items: flex-start;
		flex-wrap: wrap;
		gap: var(--iotsharp-gap-icon);
	}

	.overview-bar__tools {
		flex-wrap: wrap;
		gap: var(--iotsharp-gap-icon) var(--iotsharp-space-10);
	}


	.dashboard-spotlight {
		grid-template-columns: 1fr;
	}

	.signal-card {
		grid-column: auto;
		grid-template-columns: minmax(0, 1fr) minmax(0, var(--iotsharp-size-preview-sm));
		padding-left: var(--iotsharp-space-16);
	}

	.dashboard-panel--trend .dashboard-panel__head {
		align-items: flex-start;
	}

	.trend-plot {
		height: var(--iotsharp-size-trend-sm);
	}

	.status-card__body {
		min-height: var(--iotsharp-size-snapshot-sm);
	}

	.capability-groups {
		grid-template-columns: 1fr;
	}

	.capability-group {
		border-top: 1px solid var(--iotsharp-border);
		border-left: 0;
	}

	.capability-group:first-child {
		border-top: 0;
	}
}
@media (max-width: 480px) {
	.signal-card { grid-template-columns: minmax(0, 1fr); }
	.signal-card__visual { display: none; }
	.overview-bar__tools { justify-content: flex-start; }
	.status-legend { min-width: var(--iotsharp-size-summary); }
	.overview-metric { padding-inline: var(--iotsharp-gap-compact); }
}

.dashboard-panel--trend .dashboard-panel__head > :first-child {
	flex: 1 1 var(--iotsharp-size-panel);
}

@media (min-width: 1161px) and (max-width: 1280px) {
	.status-card__body { padding: var(--iotsharp-gap-content); gap: var(--iotsharp-gap-compact); }
	.status-donut {
		width: var(--iotsharp-size-signal);
		height: var(--iotsharp-size-signal);
		flex-basis: var(--iotsharp-size-signal);
	}
}
</style>
