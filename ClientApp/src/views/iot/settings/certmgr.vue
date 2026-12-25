<template>
	<div class="certificate-page">
		<ConsolePageShell
			eyebrow="Trust & Identity"
			title="设备证书管理"
			description="管理平台与设备、网关之间的内部认证证书。此处的信任链独立于浏览器 HTTPS 证书。"
			:badges="overview ? [overview.scopeLabel, canManage ? '系统管理员' : '只读'] : []"
			:metrics="metrics"
		>
			<template #actions>
				<el-button :icon="Refresh" :loading="loading" :disabled="mutating" @click="load">刷新</el-button>
				<el-button v-if="canManage && overview?.root.canInitialize" type="primary" :icon="Key" :disabled="busy" @click="initializeRoot">
					初始化内部根证书
				</el-button>
			</template>

			<el-alert
				v-if="loadFailed"
				title="证书信息加载失败，请刷新重试。"
				type="error"
				:closable="false"
				show-icon
			/>
			<el-alert v-if="canManage && overview?.root.canEnable" title="按域名启用 MQTT 内部 TLS" type="warning" show-icon :closable="false" class="tls-enable-alert">
				<form class="tls-enable-form" @submit.prevent="enableTls">
					<el-input v-model="tlsDomain" maxlength="253" placeholder="例如 iotsharp.online" aria-label="MQTT 服务域名" :disabled="busy" />
					<el-button type="warning" native-type="submit" :loading="tlsEnabling" :disabled="busy || !tlsDomain.trim()">启用内部 TLS</el-button>
				</form>
			</el-alert>
			<el-skeleton v-else-if="!overview" :rows="5" animated />
			<section v-if="overview" class="certificate-grid" aria-label="证书管理概览">
				<article class="root-panel panel-surface">
					<div class="panel-heading">
						<h2>平台内部根证书</h2>
						<el-tag :type="rootTagType" effect="plain">{{ rootStatus }}</el-tag>
					</div>
					<div class="root-content">
						<div class="root-orbit" :class="{ 'is-ready': overview.root.initialized }" aria-hidden="true">
							<div class="root-orbit__ring root-orbit__ring--outer" /><div class="root-orbit__ring root-orbit__ring--inner" />
							<div class="root-orbit__core"><el-icon><Lock /></el-icon></div>
						</div>
						<div class="root-facts">
							<div class="root-fact"><span>信任模型</span><strong>平台私有 CA</strong></div>
							<div class="root-fact"><span>服务域名</span><strong>{{ overview.root.domain || '未配置' }}</strong></div>
							<div class="root-fact"><span>主题</span><strong :title="overview.root.subject">{{ overview.root.subject || '—' }}</strong></div>
							<div class="root-fact"><span>签发者</span><strong :title="overview.root.issuer">{{ overview.root.issuer || '—' }}</strong></div>
							<div class="root-fact"><span>指纹</span><strong class="mono" :title="overview.root.thumbprint">{{ overview.root.thumbprint || '—' }}</strong></div>
							<div class="root-fact"><span>签名算法</span><strong>{{ overview.root.signatureAlgorithm || '—' }}</strong></div>
							<div class="root-fact"><span>有效期</span><strong>{{ validRange }}</strong></div>
						</div>
					</div>
				</article>

				<article class="capability-panel panel-surface">
					<div class="panel-heading"><h2>签发能力</h2><el-icon class="panel-heading__icon"><Connection /></el-icon></div>
					<div class="capability-list">
						<div v-for="capability in overview.root.supports" :key="capability.profile" class="capability-row">
							<div class="capability-mark" :class="`is-${capability.state}`"><span /></div>
							<div class="capability-copy">
								<div class="capability-title">
									<strong>{{ capability.label }}</strong>
									<el-tag size="small" :type="capability.state === 'ready' ? 'success' : 'warning'" effect="plain">
										{{ capability.state === 'ready' ? '可签发' : capability.state === 'planned' ? '待部署' : '暂不可签发' }}
									</el-tag>
								</div>
								<p>{{ capability.detail }}</p>
							</div>
						</div>
					</div>
				</article>
			</section>

			<section v-if="overview" class="workspace-grid">
				<article class="ledger-panel panel-surface">
					<div class="panel-heading panel-heading--ledger">
						<h2>设备证书台账</h2>
						<el-button v-if="canManage" type="primary" :disabled="busy || readyProfiles.length === 0" :icon="Key" @click="openIssueDialog">
							签发设备证书
						</el-button>
					</div>
					<form class="ledger-toolbar" aria-label="证书筛选" @submit.prevent="applyFilters">
						<el-input v-model="filters.search" clearable maxlength="100" aria-label="搜索设备、客户或指纹" :prefix-icon="Search" placeholder="设备、客户或指纹" @clear="applyFilters" />
						<el-select v-model="filters.status" clearable aria-label="证书状态" placeholder="状态" @change="applyFilters">
							<el-option v-for="(status, value) in certificateStatuses" :key="value" :label="status.label" :value="value" />
						</el-select>
						<el-select v-model="filters.profile" clearable aria-label="证书类型" placeholder="证书类型" @change="applyFilters">
							<el-option v-for="profile in overview.root.supports" :key="profile.profile" :label="profile.label" :value="profile.profile" />
						</el-select>
						<el-button native-type="submit" :disabled="mutating">查询</el-button>
					</form>
					<el-table v-loading="loading" :data="overview.rows" class="ledger-table" row-key="identityId" table-layout="fixed">
						<el-table-column label="设备" min-width="190">
							<template #default="{ row }">
								<div class="device-cell">
									<span class="device-cell__glyph"><el-icon><Cpu /></el-icon></span>
									<div>
										<strong>{{ row.deviceName }}</strong>
										<small :title="deviceScope(row)">{{ deviceTypeLabel(row.deviceType) }} {{ deviceScope(row) }}</small>
									</div>
								</div>
							</template>
						</el-table-column>
						<el-table-column label="认证证书" min-width="196"><template #default="{ row }"><div class="fingerprint-cell"><el-tag size="small" effect="plain">{{ profileLabel(row.profile) }}</el-tag><span class="mono" :title="row.fingerprint">{{ shortFingerprint(row.fingerprint) }}</span></div></template></el-table-column>
						<el-table-column label="状态" width="108"><template #default="{ row }"><el-tag :type="certificateStatus(row.status).type" :title="row.revocationReason" effect="light">{{ certificateStatus(row.status).label }}</el-tag></template></el-table-column>
						<el-table-column label="有效期至" width="148"><template #default="{ row }"><span :class="{ 'is-expiring': isExpiring(row) }">{{ formatDate(row.notAfterUtc) }}</span></template></el-table-column>
						<el-table-column label="最近证书认证" width="148"><template #default="{ row }"><span :title="formatDate(row.lastUsedAtUtc)">{{ formatDateTime(row.lastUsedAtUtc) }}</span></template></el-table-column>
						<el-table-column v-if="canManage" label="操作" width="172" fixed="right">
							<template #default="{ row }">
								<div class="row-actions">
									<el-button
										v-if="row.fingerprint && row.status !== 'unissued'"
										link type="primary" :disabled="busy || !isProfileReady(row.profile)" @click="reissue(row)"
									>重新签发</el-button>
									<el-button v-if="canRevoke(row)" link type="danger" :disabled="busy" @click="revoke(row)">吊销</el-button>
								</div>
							</template>
						</el-table-column>
						<template #empty><div class="table-empty"><el-icon><Key /></el-icon><p>当前查询没有设备证书</p></div></template>
					</el-table>
					<el-pagination
						v-if="overview.total > 0"
						class="ledger-pagination"
						:current-page="page"
						:page-size="pageSize"
						:total="overview.total"
						:disabled="busy"
						layout="total, prev, pager, next"
						@current-change="changePage"
					/>
				</article>

				<aside class="activity-panel panel-surface">
					<div class="panel-heading"><h2>最近证书认证</h2><el-icon class="panel-heading__icon"><TrendCharts /></el-icon></div>
					<div v-if="overview.recentUses?.length" class="activity-list">
						<div v-for="item in overview.recentUses" :key="`${item.deviceId}-${item.fingerprint}-${item.usedAtUtc}`" class="activity-item">
							<div class="activity-item__line"><strong>{{ item.deviceName }}</strong><time :datetime="item.usedAtUtc" :title="formatDate(item.usedAtUtc)">{{ formatDateTime(item.usedAtUtc) }}</time></div>
							<div class="activity-item__detail"><span>{{ profileLabel(item.profile) }}</span><span class="mono" :title="item.fingerprint">{{ shortFingerprint(item.fingerprint) }}</span><em>{{ item.result }}</em></div>
						</div>
					</div>
					<div v-else class="activity-empty"><el-icon><Clock /></el-icon><p>暂无证书认证记录</p></div>
				</aside>
			</section>
		</ConsolePageShell>
		<el-dialog v-model="issueDialogOpen" title="签发设备证书" width="min(92vw, 520px)" :close-on-click-modal="false" :show-close="!mutating" :close-on-press-escape="!mutating">
			<el-form label-position="top" :disabled="mutating">
				<el-form-item label="查找设备或网关">
					<div class="target-search">
						<el-input v-model="targetSearch" clearable maxlength="100" placeholder="输入设备名称或 ID" @keyup.enter="loadTargets" @clear="loadTargets" />
						<el-button :loading="targetLoading" @click="loadTargets">查找</el-button>
					</div>
				</el-form-item>
				<el-alert v-if="targetLoadFailed" title="设备清单加载失败，请重试。" type="error" :closable="false" />
				<el-form-item label="设备或网关">
					<el-select v-model="targetId" :loading="targetLoading" placeholder="选择设备或网关" no-data-text="没有匹配的待签发设备">
						<el-option
							v-for="target in targets"
							:key="target.deviceId"
							:label="targetLabel(target)"
							:value="target.deviceId"
							:disabled="!!target.fingerprint"
						/>
					</el-select>
				</el-form-item>
				<el-form-item label="证书类型">
					<el-select v-model="issueProfile" placeholder="选择证书类型">
						<el-option v-for="profile in readyProfiles" :key="profile.profile" :label="profile.label" :value="profile.profile" />
					</el-select>
				</el-form-item>
			</el-form>
			<template #footer>
				<el-button :disabled="mutating" @click="issueDialogOpen = false">取消</el-button>
				<el-button type="primary" :loading="mutating" :disabled="!canManage || !targetId || !isProfileReady(issueProfile)" @click="issueNewCertificate">签发</el-button>
			</template>
		</el-dialog>
	</div>
</template>

<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue';
import { Connection, Clock, Cpu, Key, Lock, Refresh, Search, TrendCharts } from '@element-plus/icons-vue';
import { ElMessage, ElMessageBox } from 'element-plus';
import ConsolePageShell from '/@/components/console/ConsolePageShell.vue';
import {
	getCertificateOverview, getCertificateTargets, initializeCertificateRoot, issueDeviceCertificate, revokeDeviceCertificate,
	enableCertificateTls,
	type CertificateOverview, type CertificateRow, type CertificateTarget,
} from '/@/api/certificates';

const overview = ref<CertificateOverview>();
const loading = ref(false);
const loadFailed = ref(false);
const mutating = ref(false);
const busy = computed(() => loading.value || mutating.value || loadFailed.value);
const canManage = computed(() => overview.value?.canManage === true);
const readyProfiles = computed(() => overview.value?.root.supports.filter(profile => profile.state === 'ready') ?? []);
const pageSize = 20;
const page = ref(1);
const emptyFilters = { search: '', status: '', profile: '' };
const filters = reactive({ ...emptyFilters });
let appliedFilters = { ...emptyFilters };
let overviewRequestId = 0;

const issueDialogOpen = ref(false);
const targetSearch = ref('');
const targetLoading = ref(false);
const targetLoadFailed = ref(false);
const targetId = ref('');
const issueProfile = ref('');
const tlsDomain = ref(window.location.hostname);
const tlsEnabling = ref(false);
const targets = ref<CertificateTarget[]>([]);
let targetRequestId = 0;

const certificateStatuses = {
	active: { label: '有效', type: 'success' },
	expired: { label: '已过期', type: 'warning' },
	revoked: { label: '已吊销', type: 'danger' },
	unissued: { label: '未签发', type: 'info' },
	unknown: { label: '状态未知', type: 'info' },
} as const;

const metrics = computed(() => [
	{ label: '有效证书', value: overview.value?.active ?? '—', hint: '当前范围', tone: 'success' as const },
	{ label: '即将到期', value: overview.value?.expiringSoon ?? '—', hint: '30 天内', tone: 'warning' as const },
	{ label: '已吊销', value: overview.value?.revoked ?? '—', hint: '当前范围', tone: 'danger' as const },
]);
const rootExpired = computed(() => {
	const expiry = overview.value?.root.validToUtc;
	return !!expiry && Date.parse(expiry) <= Date.now();
});
const rootStatus = computed(() => {
	const root = overview.value?.root;
	if (root?.restartRequired) return '配置已保存，待重启';
	if (!root?.enabled) return '内部 TLS 未启用';
	if (!root.initialized) return '等待初始化';
	return rootExpired.value ? '已过期' : '已初始化';
});
const rootTagType = computed(() => rootStatus.value === '已初始化' ? 'success' : 'warning');
const validRange = computed(() => {
	const root = overview.value?.root;
	return root?.validFromUtc ? `${formatDate(root.validFromUtc)} 至 ${formatDate(root.validToUtc)}` : '—';
});

async function fetchOverview(nextPage: number, nextFilters: typeof emptyFilters) {
	const requestId = ++overviewRequestId;
	loading.value = true;
	loadFailed.value = false;
	try {
		const { data } = await getCertificateOverview({
			offset: (nextPage - 1) * pageSize,
			limit: pageSize,
			search: nextFilters.search || undefined,
			status: nextFilters.status || undefined,
			profile: nextFilters.profile || undefined,
		});
		if (requestId !== overviewRequestId) return;

		const lastPage = Math.max(1, Math.ceil(data.total / pageSize));
		if (nextPage > lastPage) {
			await fetchOverview(1, nextFilters);
			return;
		}
		overview.value = data;
		page.value = nextPage;
		appliedFilters = nextFilters;
	} catch {
		if (requestId === overviewRequestId) loadFailed.value = true;
	} finally {
		if (requestId === overviewRequestId) loading.value = false;
	}
}

function load() {
	return fetchOverview(page.value, appliedFilters);
}

function applyFilters() {
	if (mutating.value) return;
	return fetchOverview(1, { ...filters, search: filters.search.trim() });
}

function changePage(nextPage: number) {
	if (!busy.value && nextPage !== page.value) return fetchOverview(nextPage, appliedFilters);
}

async function mutate(operation: () => Promise<void>) {
	if (!canManage.value || mutating.value) return;
	mutating.value = true;
	try {
		await operation();
	} catch {
		// 公共请求客户端显示接口错误，关闭或取消确认弹窗时不执行变更。
	} finally {
		mutating.value = false;
	}
}

async function initializeRoot() {
	if (!overview.value?.root.canInitialize) return;
	await mutate(async () => {
		await ElMessageBox.confirm('初始化会创建平台内部 CA 和 MQTT Broker 证书，用于设备与网关认证。', '初始化内部根证书', {
			type: 'warning',
			confirmButtonText: '继续初始化',
			cancelButtonText: '取消',
		});
		await initializeCertificateRoot();
		ElMessage.success('平台内部根证书已初始化');
		await load();
	});
}

async function enableTls() {
	const domain = tlsDomain.value.trim();
	if (!overview.value?.root.canEnable || !domain || busy.value) return;
	await mutate(async () => {
		await ElMessageBox.confirm(`将为 ${domain} 配置 MQTT Broker 证书。内部 TLS 在 IoTSharp 服务重启后生效。`, '启用内部 TLS', {
			type: 'warning', confirmButtonText: '启用', cancelButtonText: '取消',
		});
		tlsEnabling.value = true;
		try {
			const response = await enableCertificateTls(domain);
			ElMessage.success(response.msg);
			await load();
		} finally {
			tlsEnabling.value = false;
		}
	});
}

function openIssueDialog() {
	if (!canManage.value || readyProfiles.value.length === 0 || busy.value) return;
	issueProfile.value = readyProfiles.value[0].profile;
	targetSearch.value = '';
	issueDialogOpen.value = true;
	void loadTargets();
}

async function loadTargets() {
	const requestId = ++targetRequestId;
	targetLoading.value = true;
	targetLoadFailed.value = false;
	targetId.value = '';
	targets.value = [];
	try {
		const { data } = await getCertificateTargets(targetSearch.value.trim());
		if (requestId === targetRequestId) targets.value = data;
	} catch {
		if (requestId === targetRequestId) targetLoadFailed.value = true;
	} finally {
		if (requestId === targetRequestId) targetLoading.value = false;
	}
}

async function issueNewCertificate() {
	const deviceId = targetId.value;
	const profile = issueProfile.value;
	if (!deviceId || !isProfileReady(profile)) return;
	await mutate(async () => {
		await issueDeviceCertificate(deviceId, profile, null);
		issueDialogOpen.value = false;
		ElMessage.success('设备证书已签发');
		await load();
	});
}

async function reissue(row: CertificateRow) {
	if (!row.fingerprint || !isProfileReady(row.profile)) return;
	await mutate(async () => {
		await ElMessageBox.confirm(`将为设备“${row.deviceName}”生成新证书，旧证书会失去使用资格。`, '重新签发证书', {
			type: 'warning',
			confirmButtonText: '重新签发',
			cancelButtonText: '取消',
		});
		await issueDeviceCertificate(row.deviceId, row.profile, row.fingerprint);
		ElMessage.success(`已为 ${row.deviceName} 重新签发证书`);
		await load();
	});
}

async function revoke(row: CertificateRow) {
	const fingerprint = row.fingerprint;
	if (!fingerprint || !canRevoke(row)) return;
	await mutate(async () => {
		const reason = await ElMessageBox.prompt('请输入吊销原因，便于审计和现场排查。', `吊销 ${row.deviceName} 的证书`, {
			type: 'warning',
			confirmButtonText: '确认吊销',
			cancelButtonText: '取消',
			inputValidator: value => (value?.trim().length > 0 && value.trim().length <= 200) || '请输入 1 至 200 个字符。',
		});
		await revokeDeviceCertificate(row.deviceId, reason.value.trim(), fingerprint);
		ElMessage.success(`已吊销 ${row.deviceName} 的证书`);
		await load();
	});
}

function targetLabel(target: CertificateTarget) {
	return [
		target.deviceName, deviceTypeLabel(target.deviceType), deviceScope(target), target.deviceId,
		target.fingerprint ? '已有证书' : undefined,
	]
		.filter(Boolean).join(' · ');
}

function deviceTypeLabel(type?: string) {
	return type === 'Gateway' ? '网关' : '设备';
}

function deviceScope(device: Pick<CertificateTarget, 'tenantName' | 'customerName'>) {
	return [device.tenantName, device.customerName].filter(Boolean).join(' / ');
}

function certificateStatus(status: string) {
	return certificateStatuses[status as keyof typeof certificateStatuses] ?? certificateStatuses.unknown;
}

function canRevoke(row: CertificateRow) {
	return !!row.fingerprint && (row.status === 'active' || row.status === 'expired');
}

function isProfileReady(profile: string) {
	return readyProfiles.value.some(capability => capability.profile === profile);
}

function profileLabel(profile?: string | null) {
	return overview.value?.root.supports.find(capability => capability.profile === profile)?.label || profile || '—';
}

function shortFingerprint(value?: string) {
	if (!value) return '—';
	return value.length > 22 ? `${value.slice(0, 10)}…${value.slice(-8)}` : value;
}

const dateFormat = new Intl.DateTimeFormat('zh-CN', { year: 'numeric', month: '2-digit', day: '2-digit' });
const dateTimeFormat = new Intl.DateTimeFormat('zh-CN', {
	month: '2-digit', day: '2-digit', hour: '2-digit', minute: '2-digit', hour12: false,
});

function formatDate(value?: string) {
	const timestamp = value ? Date.parse(value) : NaN;
	return Number.isFinite(timestamp) ? dateFormat.format(timestamp) : '—';
}

function formatDateTime(value?: string) {
	const timestamp = value ? Date.parse(value) : NaN;
	return Number.isFinite(timestamp) ? dateTimeFormat.format(timestamp) : '—';
}

function isExpiring(row: CertificateRow) {
	return row.status === 'active' && !!row.notAfterUtc && Date.parse(row.notAfterUtc) <= Date.now() + 30 * 86400000;
}

onMounted(load);
</script>

<style scoped lang="scss">
.certificate-page { min-width: 0; --workspace-accent: #157f68; }
.ledger-pagination { justify-content: flex-end; margin-top: var(--iotsharp-space-12); }
.target-search { display: flex; gap: var(--iotsharp-gap-compact); width: 100%; }
.certificate-page :deep(.console-page-shell__body) { gap: var(--iotsharp-gap-content); }
.tls-enable-alert { margin-block: var(--iotsharp-space-2); }
.tls-enable-form { display: flex; align-items: center; gap: var(--iotsharp-space-10); width: 100%; margin-top: var(--iotsharp-space-8); }
.tls-enable-form .el-input { max-width: var(--iotsharp-size-panel); }
.certificate-grid, .workspace-grid { display: grid; gap: var(--iotsharp-gap-content); min-width: 0; }
.certificate-grid { grid-template-columns: minmax(0, 1.28fr) minmax(var(--iotsharp-size-panel-sm), .72fr); }
.workspace-grid { grid-template-columns: minmax(0, 1fr) var(--iotsharp-size-panel-sm); align-items: start; }
.panel-surface { min-width: 0; border: 1px solid var(--iotsharp-border); border-radius: var(--iotsharp-radius-panel); background: var(--iotsharp-surface); box-shadow: var(--iotsharp-shadow-panel); }
.root-panel, .capability-panel, .ledger-panel, .activity-panel { padding: var(--iotsharp-panel-padding); }
.panel-heading { display: flex; align-items: flex-start; justify-content: space-between; gap: var(--iotsharp-gap-content); }
.panel-heading h2 { margin: var(--iotsharp-space-2) 0 0; color: var(--iotsharp-ink); font-size: var(--iotsharp-font-subtitle); font-weight: 700; }
.panel-heading__icon { color: var(--workspace-accent); font-size: var(--iotsharp-font-metric); }
.root-content { display: flex; align-items: center; gap: var(--iotsharp-space-20); min-height: var(--iotsharp-size-detail-offset); padding: var(--iotsharp-space-20) var(--iotsharp-space-4) var(--iotsharp-space-8); }
.root-orbit { position: relative; flex: 0 0 var(--iotsharp-size-compact-tile); width: var(--iotsharp-size-compact-tile); height: var(--iotsharp-size-compact-tile); }
.root-orbit__ring { position: absolute; inset: 0; border: 1px solid rgba(21, 127, 104, .2); border-radius: 50%; transform: rotate(-12deg); }
.root-orbit__ring--outer { inset: 4px; border-style: dashed; animation: orbit 22s linear infinite; }
.root-orbit__ring--inner { inset: 18px; border-color: rgba(21, 127, 104, .35); transform: rotate(38deg); }
.root-orbit__core { position: absolute; inset: 40px; display: grid; place-items: center; border-radius: 50%; background: linear-gradient(145deg, #157f68, #0d5a4c); color: #ecfff8; box-shadow: 0 8px 24px rgba(21, 127, 104, .25); font-size: var(--iotsharp-font-heading); }
.root-orbit:not(.is-ready) .root-orbit__core { background: #a9b5b0; box-shadow: none; }
.root-facts { display: grid; flex: 1; gap: var(--iotsharp-gap-content); min-width: 0; }
.root-fact { display: grid; grid-template-columns: var(--iotsharp-size-74) minmax(0, 1fr); gap: var(--iotsharp-space-10); align-items: baseline; padding-bottom: var(--iotsharp-space-8); border-bottom: 1px solid var(--iotsharp-border); }
.root-fact span { color: var(--iotsharp-text-muted); font-size: var(--iotsharp-font-label); }
.root-fact strong { min-width: 0; overflow: hidden; color: var(--iotsharp-text); font-size: var(--iotsharp-font-label); font-weight: 650; text-overflow: ellipsis; white-space: nowrap; }
.mono { font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-label) !important; letter-spacing: .01em; }
.capability-list { display: grid; gap: var(--iotsharp-space-10); margin-top: var(--iotsharp-space-20); }.capability-row { display: flex; gap: var(--iotsharp-space-10); padding: var(--iotsharp-space-10); border: 1px solid var(--iotsharp-border); border-radius: var(--iotsharp-radius-control); background: var(--iotsharp-page); }.capability-mark { display: grid; flex: 0 0 var(--iotsharp-size-25); place-items: center; width: var(--iotsharp-size-25); height: var(--iotsharp-size-25); border-radius: var(--iotsharp-radius-control); background: rgba(21, 127, 104, .12); }.capability-mark span { width: var(--iotsharp-size-dot-lg); height: var(--iotsharp-size-dot-lg); border-radius: 50%; background: var(--workspace-accent); box-shadow: 0 0 0 4px rgba(21, 127, 104, .12); }.capability-mark.is-planned { background: rgba(205, 134, 37, .12); }.capability-mark.is-planned span { background: #c78324; box-shadow: 0 0 0 4px rgba(205, 134, 37, .12); }.capability-copy { min-width: 0; flex: 1; }.capability-title { display: flex; align-items: center; justify-content: space-between; gap: var(--iotsharp-gap-compact); }.capability-title strong { color: var(--iotsharp-text); font-size: var(--iotsharp-font-label); }.capability-copy p { margin: var(--iotsharp-space-4) 0 0; color: var(--iotsharp-text-muted); font-size: var(--iotsharp-font-label); line-height: 1.45; }.capability-footnote { margin-top: var(--iotsharp-space-12); }.capability-footnote .el-icon { color: #c78324; flex: none; }
.panel-heading--ledger { align-items: center; }.ledger-heading__meta { color: var(--iotsharp-text-muted); font-size: var(--iotsharp-font-label); }.live-dot, .activity-item__signal { display: inline-block; width: var(--iotsharp-size-dot); height: var(--iotsharp-size-dot); margin-right: var(--iotsharp-space-6); border-radius: 50%; background: var(--workspace-accent); box-shadow: 0 0 0 3px rgba(21, 127, 104, .12); }.ledger-toolbar { display: flex; gap: var(--iotsharp-gap-compact); margin: var(--iotsharp-space-16) 0 var(--iotsharp-space-10); }.ledger-toolbar .el-input { flex: 1; }.ledger-toolbar .el-select { width: var(--iotsharp-size-compact-tile); }.ledger-table { width: 100%; }.device-cell, .fingerprint-cell, .row-actions { display: flex; align-items: center; gap: var(--iotsharp-gap-compact); }.device-cell__glyph { display: grid; flex: 0 0 var(--iotsharp-size-28); place-items: center; width: var(--iotsharp-size-28); height: var(--iotsharp-size-28); border-radius: var(--iotsharp-radius-panel); background: rgba(21, 127, 104, .1); color: var(--workspace-accent); }.device-cell strong { display: block; overflow: hidden; color: var(--iotsharp-text); font-size: var(--iotsharp-font-label); text-overflow: ellipsis; white-space: nowrap; }.device-cell small { display: block; margin-top: var(--iotsharp-space-2); color: var(--iotsharp-text-muted); font-size: var(--iotsharp-font-label); }.fingerprint-cell { flex-wrap: wrap; }.fingerprint-cell .mono { color: var(--iotsharp-text-muted); }.is-expiring { color: #b56e14; font-weight: 650; }.table-empty { display: grid; justify-items: center; gap: var(--iotsharp-gap-icon); padding: var(--iotsharp-space-36) 0; color: var(--iotsharp-text-muted); }.table-empty .el-icon { color: var(--workspace-accent); font-size: var(--iotsharp-font-heading); }.table-empty p { margin: 0; color: var(--iotsharp-text); font-size: var(--iotsharp-font-compact); }.table-empty span { font-size: var(--iotsharp-font-label); }
.activity-list { display: grid; gap: var(--iotsharp-space-2); margin-top: var(--iotsharp-space-16); }.activity-item { padding: var(--iotsharp-space-10) 0; border-bottom: 1px solid var(--iotsharp-border); }.activity-item__line { display: flex; align-items: center; gap: var(--iotsharp-space-2); color: var(--iotsharp-text); font-size: var(--iotsharp-font-label); }.activity-item__line .activity-item__signal { flex: none; }.activity-item__line time { margin-left: auto; color: var(--iotsharp-text-muted); font-size: var(--iotsharp-font-label); }.activity-item__detail { display: flex; align-items: center; gap: var(--iotsharp-gap-compact); margin: var(--iotsharp-space-6) 0 0 var(--iotsharp-space-16); color: var(--iotsharp-text-muted); font-size: var(--iotsharp-font-label); }.activity-item__detail em { margin-left: auto; color: var(--workspace-accent); font-style: normal; }.activity-empty { display: grid; justify-items: center; gap: var(--iotsharp-gap-icon); padding: var(--iotsharp-space-40) var(--iotsharp-space-12); text-align: center; color: var(--iotsharp-text-muted); }.activity-empty .el-icon { color: var(--workspace-accent); font-size: var(--iotsharp-font-heading); }.activity-empty p { margin: 0; color: var(--iotsharp-text); font-size: var(--iotsharp-font-compact); }.activity-empty span { font-size: var(--iotsharp-font-label); line-height: 1.5; }
@keyframes orbit { to { transform: rotate(348deg); } }
@media (prefers-reduced-motion: reduce) { .root-orbit__ring--outer { animation: none; } }
@media (max-width: 1050px) { .certificate-grid, .workspace-grid { grid-template-columns: 1fr; }.activity-panel { order: 3; }.activity-list { grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 0 var(--iotsharp-space-16); } }
@media (max-width: 620px) { .root-content { align-items: flex-start; flex-direction: column; }.root-orbit { align-self: center; }.ledger-toolbar { flex-wrap: wrap; }.ledger-toolbar .el-input { flex-basis: 100%; }.ledger-toolbar .el-select { flex: 1; width: auto; }.activity-list { grid-template-columns: 1fr; }.ledger-table :deep(.el-table__cell) { padding: var(--iotsharp-space-8) 0; } }
@media (max-width: 620px) { .tls-enable-form { align-items: stretch; flex-direction: column; }.tls-enable-form .el-input { max-width: none; } }
</style>
