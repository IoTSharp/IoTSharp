<template>
	<main v-if="!secure" class="settings-page">
		<p class="state" role="alert">{{ label('https') }}</p>
	</main>
	<main v-else-if="role" class="settings-page">
		<AccountPageNav />
		<header class="page-header">
			<div>
				<h1>{{ label(role) }}<span v-if="owner">{{ owner }}</span></h1>
				<p>{{ label(role + 'Hint') }}</p>
			</div>
			<el-button type="primary" :icon="Plus" :disabled="busy || !settings" @click="open('create')">
				{{ label('create') }}
			</el-button>
		</header>

		<div v-if="loadFailed" class="state" role="alert">
			{{ label('loadFailed') }}
			<el-button :loading="loading" @click="load">{{ t('message.personalCenter.retry') }}</el-button>
		</div>
		<p v-else-if="!settings" class="state" role="status">{{ t('message.personalCenter.loading') }}</p>
		<template v-else>
			<section class="panel" :aria-busy="loading">
				<header>
					<h2>{{ label('apps') }}</h2>
					<el-button text :icon="Refresh" :loading="loading" :disabled="saving" @click="load">{{ label('refresh') }}</el-button>
				</header>
				<p v-if="!settings.applications.length" class="state">{{ label('empty') }}</p>
				<article v-for="app in settings.applications" :key="app.clientId" class="application">
					<div>
						<h3>{{ app.name }} <el-tag :type="app.enabled ? 'success' : 'info'" size="small">{{ label(app.enabled ? 'enabled' : 'disabled') }}</el-tag></h3>
						<p>Client ID <code>{{ app.clientId }}</code></p>
						<p>{{ label('scope') }} <code>{{ app.scope }}</code></p>
						<p>
							{{ label('created') }} {{ formatTime(app.createdAtUtc) }}
							<span v-if="app.rotatedAtUtc"> · {{ label('rotated') }} {{ formatTime(app.rotatedAtUtc) }}</span>
							<span v-if="app.disabledAtUtc"> · {{ label('disabledAt') }} {{ formatTime(app.disabledAtUtc) }}</span>
						</p>
					</div>
					<div v-if="app.enabled" class="actions">
						<el-button :disabled="busy" @click="open('rotate', app)">{{ label('rotate') }}</el-button>
						<el-button type="danger" plain :disabled="busy" @click="open('disable', app)">{{ label('disable') }}</el-button>
					</div>
				</article>
			</section>

			<details class="panel">
				<summary>{{ label('howto') }}</summary>
				<p>{{ label('tokenHint') }}</p>
				<pre>POST /oauth2/token
Content-Type: application/x-www-form-urlencoded
Authorization: Basic &lt;base64(client_id:client_secret)&gt;

grant_type=client_credentials&amp;scope=device.latest.read</pre>
				<p>{{ label('latestHint') }}</p>
				<pre>GET /api/v1/integrations/devices/latest?pageSize=200&amp;attributeKeys=Id,plazaId,laneNo,stationId,laneId&amp;telemetryKeys=version,Id
Authorization: Bearer &lt;access_token&gt;</pre>
			</details>

			<section class="panel">
				<h2>{{ label('history') }}</h2>
				<p v-if="!settings.audit.length" class="state">{{ label('emptyHistory') }}</p>
				<div v-else class="table-wrap">
					<table>
						<thead><tr>
							<th>{{ label('when') }}</th><th>{{ label('action') }}</th><th>Client ID</th><th>{{ label('actor') }}</th>
						</tr></thead>
						<tbody>
							<tr v-for="(event, index) in settings.audit" :key="index">
								<td>{{ formatTime(event.occurredAtUtc) }}</td>
								<td>{{ actionLabel(event.action) }}</td>
								<td><code>{{ event.clientId }}</code></td>
								<td><code>{{ event.actorId || '—' }}</code></td>
							</tr>
						</tbody>
					</table>
				</div>
			</section>
		</template>

		<el-dialog
			v-if="action"
			:model-value="true"
			:title="label(action)"
			width="min(92vw, 480px)"
			:close-on-click-modal="false"
			:close-on-press-escape="!saving"
			:show-close="!saving"
			@close="clearDialog"
		>
			<form id="integration-action" @submit.prevent="submit">
				<template v-if="action === 'create'">
					<label for="application-name">{{ label('name') }}</label>
					<el-input id="application-name" v-model="name" maxlength="100" :disabled="saving" autofocus autocomplete="off" />
					<p>{{ label('scope') }} <code>device.latest.read</code></p>
				</template>
				<template v-else>
					<strong>{{ selected?.name }}</strong>
					<p>Client ID <code>{{ selected?.clientId }}</code></p>
					<p>{{ label(action + 'Hint') }}</p>
				</template>
			</form>
			<template #footer>
				<el-button :disabled="saving" @click="clearDialog">{{ label('cancel') }}</el-button>
				<el-button :type="action === 'disable' ? 'danger' : 'primary'" :loading="saving" :disabled="!canSubmit" native-type="submit" form="integration-action">
					{{ label(action) }}
				</el-button>
			</template>
		</el-dialog>

		<el-dialog
			v-if="issued"
			:model-value="true"
			:title="label('saveKey')"
			width="min(92vw, 530px)"
			:close-on-click-modal="false"
			:close-on-press-escape="false"
			:show-close="false"
		>
			<el-alert :closable="false" type="warning" :title="label('onlyOnce')" show-icon />
			<dl>
				<dt>Client ID</dt>
				<dd><code>{{ issued.clientId }}</code></dd>
				<dt>Client Secret</dt>
				<dd><code class="issued-secret">{{ issued.clientSecret }}</code></dd>
			</dl>
			<template #footer>
				<el-button type="primary" @click="issued = undefined">{{ label('saved') }}</el-button>
			</template>
		</el-dialog>
	</main>
</template>

<script setup lang="ts" name="integrationSettings">
import { Plus, Refresh } from '@element-plus/icons-vue';
import { ElMessage } from 'element-plus';
import { computed, onBeforeUnmount, onDeactivated, onMounted, ref, watch } from 'vue';
import { useI18n } from 'vue-i18n';
import { useUserInfo } from '/@/stores/userInfo';
import { integrationSettingsRole, secureIntegrationOrigin } from '/@/utils/integrationSettings';
import {
	createApplication, disableApplication, getIntegrationSettings, rotateApplicationKey,
	type IntegrationApplication, type IntegrationSettings, type IssuedCredential,
} from '/@/api/integrationApplications';
import AccountPageNav from './AccountPageNav.vue';

type Action = 'create' | 'rotate' | 'disable';
const { t, locale } = useI18n();
const label = (key: string) => t('message.integrations.' + key);
const actionLabel = (key: string) => ['create', 'rotate', 'disable', 'token', 'latest'].includes(key) ? label(key) : key;
const formatTime = (date: string) => new Date(date).toLocaleString(locale.value);
const role = computed(integrationSettingsRole);
const secure = secureIntegrationOrigin();
const users = useUserInfo();
const owner = computed(() => role.value && users.userInfos[role.value]?.name);
const settings = ref<IntegrationSettings>();
const loading = ref(false);
const loadFailed = ref(false);
const saving = ref(false);
const busy = computed(() => loading.value || saving.value);
const action = ref<Action>();
const selected = ref<IntegrationApplication>();
const name = ref('');
const canSubmit = computed(() => action.value === 'create' ? name.value.trim().length > 0 && name.value.trim().length <= 100 : selected.value?.enabled);
const issued = ref<IssuedCredential>();
let revision = 0;

async function load() {
	if (!secure || !role.value || loading.value) return;
	const current = ++revision;
	loading.value = true;
	loadFailed.value = false;
	try {
		const result = await getIntegrationSettings();
		if (current === revision) settings.value = result;
	} catch {
		if (current !== revision) return;
		settings.value = undefined;
		loadFailed.value = true;
	} finally {
		if (current === revision) loading.value = false;
	}
}

function open(kind: Action, app?: IntegrationApplication) {
	if (!busy.value && !issued.value && role.value) {
		action.value = kind;
		selected.value = app;
	}
}

function clearDialog() {
	action.value = undefined;
	selected.value = undefined;
	name.value = '';
}

async function submit() {
	if (!secure || busy.value || !role.value || !action.value || !canSubmit.value) return;
	const current = ++revision;
	saving.value = true;
	try {
		if (action.value === 'disable') {
			await disableApplication(selected.value!.clientId);
			if (current === revision) ElMessage.success(label('disabled'));
		} else {
			const result = action.value === 'create' ? await createApplication(name.value.trim()) : await rotateApplicationKey(selected.value!.clientId);
			if (!result?.clientId || !result.clientSecret) throw new Error('Missing credential');
			if (current === revision) issued.value = result;
		}
	} catch {
		// 响应丢失时操作可能已经生效，只刷新状态，禁止自动再次签发。
		if (current === revision) ElMessage.error(label('unconfirmed'));
	} finally {
		if (current === revision) {
			clearDialog();
			saving.value = false;
			await load();
		}
	}
}

// 密钥只保存在本次对话框内，关闭、离开或切换归属时丢弃，忽略此前所有在途响应。
function reset() {
	revision++;
	issued.value = undefined;
	settings.value = undefined;
	loading.value = saving.value = false;
	clearDialog();
}
watch([role, () => users.userInfos.tenant?.id, () => users.userInfos.customer?.id], () => {
	reset();
	void load();
});
onMounted(load);
onDeactivated(reset);
onBeforeUnmount(reset);
</script>

<style scoped lang="scss">
.settings-page {
	width: min(100%, var(--iotsharp-size-profile));
	margin: 0 auto;
	color: var(--iotsharp-text);
	h1, h2, h3 { display: flex; gap: var(--iotsharp-space-10); flex-wrap: wrap; align-items: center; margin: 0; line-height: 1.4; }
	h1 { font-size: var(--iotsharp-font-heading); }
	h1 span, p { font-size: var(--iotsharp-font-body); font-weight: 400; color: var(--iotsharp-text-soft); }
	h2, summary { font-size: var(--iotsharp-font-title); font-weight: 650; }
	h3 { font-size: var(--iotsharp-font-title); }
	p { margin: var(--iotsharp-space-6) 0 0; line-height: 1.6; }
	summary { cursor: pointer; }
	summary + p { margin-top: var(--iotsharp-space-12); }
	dd, pre { margin: var(--iotsharp-space-6) 0 var(--iotsharp-space-12); padding: var(--iotsharp-space-10); border-radius: var(--iotsharp-radius-control); background: var(--iotsharp-surface-soft); }
	pre { white-space: pre-wrap; }
	dd code { user-select: all; }
	label { display: block; margin-bottom: var(--iotsharp-space-6); }
	overflow-wrap: anywhere;
}

.panel, .state {
	padding: var(--iotsharp-fluid-profile-pad);
	margin: var(--iotsharp-space-12) 0;
	border: 1px solid var(--iotsharp-border);
	border-radius: var(--iotsharp-radius-panel);
	background: var(--iotsharp-surface);
}

.panel .state { border: 0; text-align: center; }
.page-header, .panel header, .application {
	display: flex;
	flex-wrap: wrap;
	align-items: center;
	justify-content: space-between;
	gap: var(--iotsharp-gap-content);
}
.application {
	margin-top: var(--iotsharp-space-12);
	padding-top: var(--iotsharp-space-12);
	border-top: 1px solid var(--iotsharp-border);
}
.table-wrap { overflow-x: auto; }
table {
	width: 100%;
	margin-top: var(--iotsharp-space-12);
	border-collapse: collapse;
	font-size: var(--iotsharp-font-body);
	text-align: start;
	th, td { text-align: start; vertical-align: top; padding: var(--iotsharp-space-10) var(--iotsharp-space-12) var(--iotsharp-space-10) 0; border-top: 1px solid var(--iotsharp-border); }
	th { color: var(--iotsharp-text-soft); }
	td:first-child, td:nth-child(2) { white-space: nowrap; }
	code { display: block; min-width: var(--iotsharp-code-min); }
}

@media (max-width: 767px) {
	.settings-page :deep(.el-button) { min-height: var(--iotsharp-touch); }
}
</style>
