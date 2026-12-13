<template>
	<div class="certificate-page">
		<ConsolePageShell
			eyebrow="Trust & Identity"
			title="设备证书管理"
			description="管理平台与设备、网关之间的内部认证证书。此处的信任链独立于浏览器 HTTPS 证书。"
			:badges="[overview?.scopeLabel || '加载中', isSystemAdmin ? '系统管理员视图' : '只读视图']"
			:metrics="metrics"
		>
			<template #actions>
				<el-button :icon="Refresh" :loading="loading" @click="load">刷新</el-button>
				<el-button v-if="isSystemAdmin && !overview?.root.initialized" type="primary" :icon="Key" :loading="initializing" @click="initializeRoot">
					初始化内部根证书
				</el-button>
			</template>

			<section class="certificate-grid" aria-label="证书管理概览">
				<article class="root-panel panel-surface">
					<div class="panel-heading">
						<div><span class="panel-kicker">Internal trust anchor</span><h2>平台内部根证书</h2></div>
						<el-tag :type="rootTagType" effect="plain">{{ rootStatus }}</el-tag>
					</div>
					<div v-if="overview" class="root-content">
						<div class="root-orbit" :class="{ 'is-ready': overview.root.initialized }" aria-hidden="true">
							<div class="root-orbit__ring root-orbit__ring--outer" /><div class="root-orbit__ring root-orbit__ring--inner" />
							<div class="root-orbit__core"><el-icon><Lock /></el-icon></div>
						</div>
						<div class="root-facts">
							<div class="root-fact"><span>信任模型</span><strong>平台私有 CA</strong></div>
							<div class="root-fact"><span>服务域名</span><strong>{{ overview.root.domain || '未配置' }}</strong></div>
							<div class="root-fact"><span>指纹</span><strong class="mono">{{ overview.root.thumbprint || '初始化后生成' }}</strong></div>
							<div class="root-fact"><span>有效期</span><strong>{{ validRange }}</strong></div>
						</div>
					</div>
					<div v-else class="loading-block"><el-skeleton :rows="4" animated /></div>
					<div v-if="overview?.root.initialized" class="root-note"><el-icon><InfoFilled /></el-icon><span>此根证书仅用于 MQTT / 网关设备身份认证，不能作为浏览器 HTTPS 公共信任链。</span></div>
					<div v-else class="root-empty"><p>尚未初始化平台内部 CA。</p><span>初始化后，系统管理员可以为设备签发内部客户端证书。</span></div>
				</article>

				<article class="capability-panel panel-surface">
					<div class="panel-heading"><div><span class="panel-kicker">Issuance profiles</span><h2>签发能力</h2></div><el-icon class="panel-heading__icon"><Connection /></el-icon></div>
					<div class="capability-list">
						<div v-for="capability in overview?.root.supports || []" :key="capability.profile" class="capability-row">
							<div class="capability-mark" :class="`is-${capability.state}`"><span /></div>
							<div class="capability-copy"><div class="capability-title"><strong>{{ capability.label }}</strong><el-tag size="small" :type="capability.state === 'ready' ? 'success' : 'warning'" effect="plain">{{ capability.state === 'ready' ? '可用' : '待部署' }}</el-tag></div><p>{{ capability.detail }}</p></div>
						</div>
					</div>
					<div class="capability-footnote"><el-icon><WarningFilled /></el-icon><span>国密证书签发和信任根由平台管理，设备接入还需要网关或设备端启用对应的国密 TLS 能力。</span></div>
				</article>
			</section>

			<section class="workspace-grid">
				<article class="ledger-panel panel-surface">
					<div class="panel-heading panel-heading--ledger"><div><span class="panel-kicker">Certificate ledger</span><h2>已签发证书</h2></div><div class="ledger-heading__meta"><span class="live-dot" />{{ filteredRows.length }} 条当前结果</div></div>
					<div class="ledger-toolbar">
						<el-input v-model="filters.search" clearable :prefix-icon="Search" placeholder="搜索设备、客户或指纹" @keyup.enter="load" />
						<el-select v-model="filters.status" clearable placeholder="状态" @change="load"><el-option label="有效" value="active" /><el-option label="已吊销" value="revoked" /></el-select>
						<el-select v-model="filters.profile" clearable placeholder="证书类型" @change="load"><el-option label="X.509 / RSA" value="x509-rsa" /><el-option label="国密 SM2 / SM3" value="sm2" /></el-select>
					</div>
					<el-table v-loading="loading" :data="overview?.rows || []" class="ledger-table" row-key="identityId" table-layout="fixed">
						<el-table-column label="设备" min-width="190"><template #default="{ row }"><div class="device-cell"><span class="device-cell__glyph"><el-icon><Cpu /></el-icon></span><div><strong>{{ row.deviceName }}</strong><small>{{ row.deviceType || 'Device' }} · {{ row.customerName || '当前范围' }}</small></div></div></template></el-table-column>
						<el-table-column label="认证证书" min-width="220"><template #default="{ row }"><div class="fingerprint-cell"><el-tag size="small" effect="plain">{{ profileLabel(row.profile) }}</el-tag><span class="mono">{{ shortFingerprint(row.fingerprint) }}</span></div></template></el-table-column>
						<el-table-column label="状态" width="108"><template #default="{ row }"><el-tag :type="row.status === 'active' ? 'success' : 'danger'" effect="light">{{ row.status === 'active' ? '有效' : '已吊销' }}</el-tag></template></el-table-column>
						<el-table-column label="有效期至" width="148"><template #default="{ row }"><span :class="{ 'is-expiring': isExpiring(row) }">{{ formatDate(row.notAfterUtc) }}</span></template></el-table-column>
						<el-table-column label="最近使用" width="148"><template #default="{ row }">{{ formatDate(row.lastUsedAtUtc) }}</template></el-table-column>
						<el-table-column v-if="isSystemAdmin" label="操作" width="172" fixed="right"><template #default="{ row }"><div class="row-actions"><el-button link type="primary" :disabled="!overview?.root.initialized" @click="reissue(row)">重新签发</el-button><el-button v-if="row.status === 'active'" link type="danger" @click="revoke(row)">吊销</el-button></div></template></el-table-column>
						<template #empty><div class="table-empty"><el-icon><Key /></el-icon><p>当前范围还没有设备证书</p><span>证书签发后会在这里形成可追溯台账。</span></div></template>
					</el-table>
				</article>

				<aside class="activity-panel panel-surface">
					<div class="panel-heading"><div><span class="panel-kicker">Usage signal</span><h2>最近使用</h2></div><el-icon class="panel-heading__icon"><TrendCharts /></el-icon></div>
					<div v-if="overview?.recentUses?.length" class="activity-list"><div v-for="item in overview.recentUses" :key="`${item.deviceId}-${item.usedAtUtc}`" class="activity-item"><div class="activity-item__line"><span class="activity-item__signal" /><strong>{{ item.deviceName }}</strong><time>{{ relativeTime(item.usedAtUtc) }}</time></div><div class="activity-item__detail"><span>{{ profileLabel(item.profile) }}</span><span class="mono">{{ shortFingerprint(item.fingerprint) }}</span><em>{{ item.result }}</em></div></div></div>
					<div v-else class="activity-empty"><el-icon><Clock /></el-icon><p>暂无使用记录</p><span>设备建立连接后，最近活动会显示在这里。</span></div>
					<div class="activity-note"><el-icon><InfoFilled /></el-icon><span>使用时间取设备最近一次活跃上报，用于运维观察。</span></div>
				</aside>
			</section>
		</ConsolePageShell>
	</div>
</template>

<script setup lang="ts">
import { computed, onMounted, reactive, ref } from 'vue';
import { Connection, Clock, Cpu, InfoFilled, Key, Lock, Refresh, Search, TrendCharts, WarningFilled } from '@element-plus/icons-vue';
import { ElMessage, ElMessageBox } from 'element-plus';
import { storeToRefs } from 'pinia';
import ConsolePageShell from '/@/components/console/ConsolePageShell.vue';
import { useUserInfo } from '/@/stores/userInfo';
import { getCertificateOverview, initializeCertificateRoot, issueDeviceCertificate, revokeDeviceCertificate, type CertificateOverview, type CertificateRow } from '/@/api/certificates';

const { userInfos } = storeToRefs(useUserInfo());
const overview = ref<CertificateOverview>();
const loading = ref(false);
const initializing = ref(false);
const filters = reactive({ search: '', status: '', profile: '' });
const isSystemAdmin = computed(() => userInfos.value.roles?.some((role: string) => role.toLowerCase().split(',').includes('systemadmin')) ?? false);
const filteredRows = computed(() => overview.value?.rows || []);
const metrics = computed(() => [
	{ label: '有效证书', value: overview.value?.active ?? '—', hint: '当前范围', tone: 'success' as const },
	{ label: '即将到期', value: overview.value?.expiringSoon ?? '—', hint: '30 天内', tone: 'warning' as const },
	{ label: '已吊销', value: overview.value?.revoked ?? '—', hint: '历史留痕', tone: 'danger' as const },
]);
const rootStatus = computed(() => overview.value?.root.initialized ? '已建立信任锚' : overview.value?.root.enabled ? '等待初始化' : '内部 TLS 未启用');
const rootTagType = computed(() => overview.value?.root.initialized ? 'success' : 'warning');
const validRange = computed(() => overview.value?.root.validFromUtc ? `${formatDate(overview.value.root.validFromUtc)} — ${formatDate(overview.value.root.validToUtc)}` : '初始化后生成');

async function load() {
	loading.value = true;
	try { overview.value = (await getCertificateOverview({ search: filters.search || undefined, status: filters.status || undefined, profile: filters.profile || undefined })).data; }
	finally { loading.value = false; }
}
async function initializeRoot() {
	if (initializing.value) return;
	await ElMessageBox.confirm('初始化后会创建平台内部 CA 和 MQTT Broker 证书，用于设备与网关认证。是否继续？', '初始化内部根证书', { type: 'warning', confirmButtonText: '继续初始化', cancelButtonText: '取消' });
	initializing.value = true;
	try { await initializeCertificateRoot(); ElMessage.success('平台内部根证书已初始化'); await load(); } finally { initializing.value = false; }
}
async function reissue(row: CertificateRow) {
	await ElMessageBox.confirm(`将为设备“${row.deviceName}”生成新证书，旧证书会失去使用资格。是否继续？`, '重新签发证书', { type: 'warning', confirmButtonText: '重新签发', cancelButtonText: '取消' });
	await issueDeviceCertificate(row.deviceId, row.profile); ElMessage.success(`已为 ${row.deviceName} 重新签发证书`); await load();
}
async function revoke(row: CertificateRow) {
	const reason = await ElMessageBox.prompt('请输入吊销原因，便于审计和现场排查。', `吊销 ${row.deviceName} 的证书`, { confirmButtonText: '确认吊销', cancelButtonText: '取消', inputPlaceholder: '例如：设备更换或密钥疑似泄露' });
	await revokeDeviceCertificate(row.deviceId, reason.value); ElMessage.success(`已吊销 ${row.deviceName} 的证书`); await load();
}
function profileLabel(profile?: string) { return profile === 'sm2' ? '国密 SM2' : 'X.509 RSA'; }
function shortFingerprint(value?: string) { return value ? `${value.slice(0, 10)}…${value.slice(-8)}` : '—'; }
function formatDate(value?: string) { return value ? new Intl.DateTimeFormat('zh-CN', { year: 'numeric', month: '2-digit', day: '2-digit' }).format(new Date(value)) : '—'; }
function relativeTime(value?: string) { if (!value) return '—'; const minutes = Math.max(1, Math.round((Date.now() - new Date(value).getTime()) / 60000)); return minutes < 60 ? `${minutes} 分钟前` : minutes < 1440 ? `${Math.round(minutes / 60)} 小时前` : `${Math.round(minutes / 1440)} 天前`; }
function isExpiring(row: CertificateRow) { return row.status === 'active' && !!row.notAfterUtc && new Date(row.notAfterUtc).getTime() <= Date.now() + 30 * 86400000; }
onMounted(load);
</script>

<style scoped lang="scss">
.certificate-page { min-width: 0; --workspace-accent: #157f68; }
.certificate-page :deep(.console-page-shell__body) { gap: 12px; }
.certificate-grid, .workspace-grid { display: grid; gap: 12px; min-width: 0; }
.certificate-grid { grid-template-columns: minmax(0, 1.28fr) minmax(320px, .72fr); }
.workspace-grid { grid-template-columns: minmax(0, 1fr) 320px; align-items: start; }
.panel-surface { min-width: 0; border: 1px solid var(--iotsharp-border); border-radius: var(--iotsharp-radius-panel); background: var(--iotsharp-surface); box-shadow: var(--iotsharp-shadow-panel); }
.root-panel, .capability-panel, .ledger-panel, .activity-panel { padding: 14px; }
.panel-heading { display: flex; align-items: flex-start; justify-content: space-between; gap: 12px; }
.panel-heading h2 { margin: 2px 0 0; color: var(--iotsharp-ink); font-size: 17px; font-weight: 700; }
.panel-kicker { color: var(--iotsharp-text-muted); font-family: 'IBM Plex Mono', monospace; font-size: 10px; letter-spacing: .12em; text-transform: uppercase; }
.panel-heading__icon { color: var(--workspace-accent); font-size: 20px; }
.root-content { display: flex; align-items: center; gap: 20px; min-height: 160px; padding: 18px 4px 8px; }
.root-orbit { position: relative; flex: 0 0 130px; width: 130px; height: 130px; }
.root-orbit__ring { position: absolute; inset: 0; border: 1px solid rgba(21, 127, 104, .2); border-radius: 50%; transform: rotate(-12deg); }
.root-orbit__ring--outer { inset: 4px; border-style: dashed; animation: orbit 22s linear infinite; }
.root-orbit__ring--inner { inset: 18px; border-color: rgba(21, 127, 104, .35); transform: rotate(38deg); }
.root-orbit__core { position: absolute; inset: 40px; display: grid; place-items: center; border-radius: 50%; background: linear-gradient(145deg, #157f68, #0d5a4c); color: #ecfff8; box-shadow: 0 8px 24px rgba(21, 127, 104, .25); font-size: 25px; }
.root-orbit:not(.is-ready) .root-orbit__core { background: #a9b5b0; box-shadow: none; }
.root-facts { display: grid; flex: 1; gap: 11px; min-width: 0; }
.root-fact { display: grid; grid-template-columns: 74px minmax(0, 1fr); gap: 10px; align-items: baseline; padding-bottom: 8px; border-bottom: 1px solid var(--iotsharp-border); }
.root-fact span { color: var(--iotsharp-text-muted); font-size: 11px; }
.root-fact strong { min-width: 0; overflow: hidden; color: var(--iotsharp-text); font-size: 12px; font-weight: 650; text-overflow: ellipsis; white-space: nowrap; }
.mono { font-family: 'IBM Plex Mono', monospace; font-size: 11px !important; letter-spacing: .01em; }
.root-note, .capability-footnote, .activity-note { display: flex; align-items: flex-start; gap: 7px; margin-top: 8px; padding: 8px 10px; border-radius: var(--iotsharp-radius-small); background: var(--iotsharp-page); color: var(--iotsharp-text-muted); font-size: 11px; line-height: 1.45; }
.root-note .el-icon, .activity-note .el-icon { color: var(--workspace-accent); flex: none; margin-top: 1px; }
.root-empty { padding: 30px 8px 20px; color: var(--iotsharp-text-muted); }.root-empty p { margin: 0 0 5px; color: var(--iotsharp-text); font-size: 14px; font-weight: 650; }.root-empty span { font-size: 12px; }
.capability-list { display: grid; gap: 9px; margin-top: 20px; }.capability-row { display: flex; gap: 10px; padding: 10px; border: 1px solid var(--iotsharp-border); border-radius: var(--iotsharp-radius-control); background: var(--iotsharp-page); }.capability-mark { display: grid; flex: 0 0 25px; place-items: center; width: 25px; height: 25px; border-radius: 7px; background: rgba(21, 127, 104, .12); }.capability-mark span { width: 8px; height: 8px; border-radius: 50%; background: var(--workspace-accent); box-shadow: 0 0 0 4px rgba(21, 127, 104, .12); }.capability-mark.is-planned { background: rgba(205, 134, 37, .12); }.capability-mark.is-planned span { background: #c78324; box-shadow: 0 0 0 4px rgba(205, 134, 37, .12); }.capability-copy { min-width: 0; flex: 1; }.capability-title { display: flex; align-items: center; justify-content: space-between; gap: 8px; }.capability-title strong { color: var(--iotsharp-text); font-size: 12px; }.capability-copy p { margin: 4px 0 0; color: var(--iotsharp-text-muted); font-size: 11px; line-height: 1.45; }.capability-footnote { margin-top: 13px; }.capability-footnote .el-icon { color: #c78324; flex: none; }
.panel-heading--ledger { align-items: center; }.ledger-heading__meta { color: var(--iotsharp-text-muted); font-size: 11px; }.live-dot, .activity-item__signal { display: inline-block; width: 7px; height: 7px; margin-right: 5px; border-radius: 50%; background: var(--workspace-accent); box-shadow: 0 0 0 3px rgba(21, 127, 104, .12); }.ledger-toolbar { display: flex; gap: 8px; margin: 14px 0 10px; }.ledger-toolbar .el-input { flex: 1; }.ledger-toolbar .el-select { width: 130px; }.ledger-table { width: 100%; }.device-cell, .fingerprint-cell, .row-actions { display: flex; align-items: center; gap: 8px; }.device-cell__glyph { display: grid; flex: 0 0 28px; place-items: center; width: 28px; height: 28px; border-radius: 8px; background: rgba(21, 127, 104, .1); color: var(--workspace-accent); }.device-cell strong { display: block; overflow: hidden; color: var(--iotsharp-text); font-size: 12px; text-overflow: ellipsis; white-space: nowrap; }.device-cell small { display: block; margin-top: 2px; color: var(--iotsharp-text-muted); font-size: 10px; }.fingerprint-cell { flex-wrap: wrap; }.fingerprint-cell .mono { color: var(--iotsharp-text-muted); }.is-expiring { color: #b56e14; font-weight: 650; }.table-empty { display: grid; justify-items: center; gap: 5px; padding: 34px 0; color: var(--iotsharp-text-muted); }.table-empty .el-icon { color: var(--workspace-accent); font-size: 24px; }.table-empty p { margin: 0; color: var(--iotsharp-text); font-size: 13px; }.table-empty span { font-size: 11px; }
.activity-list { display: grid; gap: 2px; margin-top: 15px; }.activity-item { padding: 10px 0; border-bottom: 1px solid var(--iotsharp-border); }.activity-item__line { display: flex; align-items: center; gap: 2px; color: var(--iotsharp-text); font-size: 12px; }.activity-item__line .activity-item__signal { flex: none; }.activity-item__line time { margin-left: auto; color: var(--iotsharp-text-muted); font-size: 10px; }.activity-item__detail { display: flex; align-items: center; gap: 7px; margin: 5px 0 0 14px; color: var(--iotsharp-text-muted); font-size: 10px; }.activity-item__detail em { margin-left: auto; color: var(--workspace-accent); font-style: normal; }.activity-empty { display: grid; justify-items: center; gap: 6px; padding: 40px 12px; text-align: center; color: var(--iotsharp-text-muted); }.activity-empty .el-icon { color: var(--workspace-accent); font-size: 24px; }.activity-empty p { margin: 0; color: var(--iotsharp-text); font-size: 13px; }.activity-empty span { font-size: 11px; line-height: 1.5; }
@keyframes orbit { to { transform: rotate(348deg); } }
@media (max-width: 1050px) { .certificate-grid, .workspace-grid { grid-template-columns: 1fr; }.activity-panel { order: 3; }.activity-list { grid-template-columns: repeat(2, minmax(0, 1fr)); gap: 0 16px; } }
@media (max-width: 620px) { .root-content { align-items: flex-start; flex-direction: column; }.root-orbit { align-self: center; }.ledger-toolbar { flex-wrap: wrap; }.ledger-toolbar .el-input { flex-basis: 100%; }.ledger-toolbar .el-select { flex: 1; width: auto; }.activity-list { grid-template-columns: 1fr; }.ledger-table :deep(.el-table__cell) { padding: 7px 0; } }
</style>
