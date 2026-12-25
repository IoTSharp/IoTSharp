<template>
	<div class="installer-page">
		<div class="installer-page__glow"></div>
		<div class="installer-shell">
			<AuthShowcase
				eyebrow="系统初始化"
				:title="showcaseTitle"
				:description="showcaseDescription"
				link-to="/"
				link-label="返回入口"
				:primary-card="showcasePrimaryCard"
				:metrics="showcaseMetrics"
				:tags="showcaseTags"
			/>

			<section class="installer-panel">
				<div class="installer-panel__header">
					<div class="installer-panel__eyebrow">Installer</div>
					<h2>{{ isInstalled ? '系统已完成初始化' : '安装向导' }}</h2>
					<p>
						{{
							isInstalled
								? '当前实例已经完成首次初始化，可以直接进入登录页。'
								: '填写管理员账号、邮箱与密码，完成 IoTSharp 的首次初始化。'
						}}
					</p>
				</div>

				<div class="installer-panel__steps">
					<article v-for="item in setupSteps" :key="item.label" class="installer-step">
						<span>{{ item.label }}</span>
						<strong>{{ item.title }}</strong>
						<small>{{ item.description }}</small>
					</article>
				</div>

				<div v-if="isInstalled" class="installer-status">
					<div class="installer-status__head">
						<div>
							<div class="installer-status__title">IoTSharp 已完成安装</div>
							<p>基础配置和管理员账号已经就绪。</p>
						</div>
						<span class="installer-status__badge">Ready</span>
					</div>

					<div class="installer-status__grid">
						<div class="installer-status__item">
							<span>当前版本</span>
							<strong>{{ versionText }}</strong>
						</div>
						<div class="installer-status__item">
							<span>下一步</span>
							<strong>登录控制台</strong>
						</div>
					</div>

					<div class="installer-status__actions">
						<Button type="primary" class="installer-status__action" @click="router.replace({ name: 'login' })">
							前往登录
						</Button>
						<RouterLink class="installer-status__link" to="/">返回首页</RouterLink>
					</div>
				</div>

				<div v-else class="installer-form-card">
					<div class="installer-form-card__tip">
						<div class="installer-form-card__tip-title">首次部署</div>
						<div class="installer-form-card__tip-text">
							安装完成后，使用这里配置的管理员账号登录控制台。
						</div>
					</div>

					<FormCreate
						v-model:api="fApi"
						v-model="value"
						:rule="rules"
						:option="options"
						@submit="onSubmit"
					></FormCreate>

					<div class="installer-form-card__actions">
						<Button type="primary" class="installer-form-card__action" :loading="isSubmitting" @click="submitInstall">
							开始安装
						</Button>
					</div>
				</div>

				<div class="installer-panel__footer">
					<div>版本 {{ versionText }}</div>
					<div>{{ currentYear }} {{ pageTitle }}</div>
				</div>
			</section>
		</div>
	</div>
</template>

<script setup lang="ts">
import { computed, reactive, ref, type Ref, onMounted } from 'vue';
import { RouterLink, useRouter } from 'vue-router';
import formCreate, { type Api } from '/@/utils/formCreate';
import { ElButton as Button, ElMessage } from 'element-plus';
import { storeToRefs } from 'pinia';
import { initSysAdmin } from '/@/api/installer';
import { useAppInfo } from '/@/stores/appInfo';
import { useThemeConfig } from '/@/stores/themeConfig';
import { NextLoading } from '/@/utils/loading';
import AuthShowcase from '/@/views/login/component/AuthShowcase.vue';
import { installerFormRule } from './installer_form_rules';
import installerFormOption from './installer_form_option.json';

const FormCreate = formCreate.$form();
const router = useRouter();
const storesAppInfo = useAppInfo();
const storesThemeConfig = useThemeConfig();
const { themeConfig } = storeToRefs(storesThemeConfig);

const fApi: Ref<Api | null> = ref(null);
const value = ref({});
const options = reactive(installerFormOption);
const isSubmitting = ref(false);
const pageTitle = computed(() => themeConfig.value.globalTitle || 'IoTSharp');
const currentYear = new Date().getFullYear();

const isInstalled = computed(() => Boolean(storesAppInfo.appInfo.installed));
const versionText = computed(() => storesAppInfo.appInfo.version || 'Latest');
const showcaseTitle = computed(() =>
	isInstalled.value ? `${pageTitle.value} 已完成初始化` : `初始化 ${pageTitle.value}`
);
const showcaseDescription = computed(() =>
	isInstalled.value
		? '基础配置已经写入，可以返回登录页继续操作。'
		: '首次运行前需要创建系统管理员并写入基础配置。'
);

const showcasePrimaryCard = computed(() => ({
	label: '初始化状态',
	value: isInstalled.value ? 'Ready' : 'Pending',
	title: isInstalled.value ? '当前实例可登录' : '创建系统管理员',
	description: isInstalled.value
		? '系统已经写入基础配置，可直接进入登录页。'
		: '填写管理员信息后，系统会完成首次部署所需的基础数据初始化。',
}));

const showcaseMetrics = computed(() => [
	{
		label: '初始化状态',
		value: isInstalled.value ? 'Completed' : 'Pending',
		description: isInstalled.value ? '当前实例已完成首次部署。' : '安装完成后会自动转入登录页。',
		tone: 'primary' as const,
	},
	{
		label: '管理员入口',
		value: 'Admin',
		description: '首次安装创建的账号用于后续系统配置。',
		tone: 'accent' as const,
	},
	{
		label: '当前版本',
		value: versionText.value,
		description: '用于核对当前部署状态。',
		tone: 'success' as const,
	},
]);

const showcaseTags = ['首次初始化', '管理员', '版本', '登录'];

const setupSteps = [
	{ label: '01', title: '配置管理员账号', description: '设置用于登录控制台的管理员邮箱、账号与密码。' },
	{ label: '02', title: '完成系统初始化', description: '提交后写入首次运行所需的基础配置。' },
	{ label: '03', title: '进入登录页', description: '安装完成后使用管理员账号登录。' },
];

const rules = ref(JSON.parse(JSON.stringify(installerFormRule)));

const validatePassCheck = (rule: unknown, fieldValue: string, callback: (error?: Error) => void) => {
	if (fieldValue === '') {
		callback(new Error('请再次输入密码'));
	} else if (fieldValue !== fApi.value?.form.password) {
		callback(new Error('两次输入的密码不一致'));
	} else {
		callback();
	}
};

rules.value[3].validate?.push({
	required: true,
	trigger: 'change',
	validator: validatePassCheck,
});

const onSubmit = async (data: unknown) => {
   if (isSubmitting.value) {
		return;
	}

	try {
        isSubmitting.value = true;
		fApi.value?.validate(async (valid: boolean) => {
			if (!valid) {
               isSubmitting.value = false;
				ElMessage.error('请正确填写安装信息');
				return;
			}

			try {
				await initSysAdmin(data);
				ElMessage.success('安装完成，正在前往登录页');
				await router.replace({ name: 'login' });
			} catch (error) {
				ElMessage.error('安装失败，请稍后重试');
           } finally {
				isSubmitting.value = false;
			}
		});
	} catch (error) {
       isSubmitting.value = false;
		ElMessage.error('请正确填写安装信息');
	}
};

const submitInstall = async () => {
	await onSubmit(fApi.value?.form ?? value.value);
};

onMounted(() => {
	NextLoading.done();
});
</script>

<style scoped lang="scss">
.installer-page {
	position: relative;
	display: flex;
	align-items: flex-start;
	justify-content: center;
	width: 100%;
	height: 100%;
	min-height: 100%;
	padding: var(--iotsharp-space-24);
	background:
		radial-gradient(circle at top left, rgba(96, 165, 250, 0.16), transparent 28%),
		radial-gradient(circle at bottom right, rgba(14, 165, 233, 0.18), transparent 28%),
		linear-gradient(180deg, #f3f8ff 0%, #eef6ff 46%, #fbfdff 100%);
	overflow-x: hidden;
	overflow-y: auto;

	:deep(.app-logo) {
		--app-logo-text: #ffffff;
		--app-logo-subtext: rgba(191, 219, 254, 0.9);
	}
}

.installer-page__glow {
	position: absolute;
	inset: 0;
	background:
		linear-gradient(rgba(148, 163, 184, 0.08) 1px, transparent 1px),
		linear-gradient(90deg, rgba(148, 163, 184, 0.08) 1px, transparent 1px);
	background-size: 48px 48px;
	mask-image: radial-gradient(circle at center, #000 42%, transparent 88%);
	pointer-events: none;
}

.installer-shell {
	position: relative;
	z-index: 1;
	display: grid;
	grid-template-columns: minmax(0, 1.08fr) minmax(var(--iotsharp-size-diagram-lg), var(--iotsharp-size-setup-panel));
	width: min(var(--iotsharp-size-setup), 100%);
	min-height: calc(100% - var(--iotsharp-size-row-lg));
	border-radius: var(--iotsharp-radius-panel);
	border: 1px solid rgba(255, 255, 255, 0.72);
	background: rgba(255, 255, 255, 0.42);
	box-shadow: 0 30px 80px rgba(15, 23, 42, 0.12);
	backdrop-filter: blur(20px);
	overflow: visible;
}

.installer-panel {
	display: flex;
	flex-direction: column;
    justify-content: flex-start;
	gap: var(--iotsharp-space-24);
	padding: var(--iotsharp-space-36) var(--iotsharp-space-40);
	background: var(--iotsharp-surface);
}

.installer-panel__eyebrow {
	margin-bottom: var(--iotsharp-space-12);
	color: #2563eb;
	font-size: var(--iotsharp-font-label);
	font-weight: 700;
	letter-spacing: 0.18em;
	text-transform: uppercase;
}

.installer-panel__header h2 {
	margin: 0 0 var(--iotsharp-space-12);
	color: #123b6d;
	font-size: var(--iotsharp-font-display);
	letter-spacing: -0.04em;
}

.installer-panel__header p {
	margin: 0;
	color: #64748b;
	font-size: var(--iotsharp-font-body);
	line-height: 1.85;
}

.installer-panel__steps {
	display: grid;
	grid-template-columns: repeat(3, minmax(0, 1fr));
	gap: var(--iotsharp-gap-content);
}

.installer-step {
	padding: var(--iotsharp-space-16) var(--iotsharp-space-16);
	border-radius: var(--iotsharp-radius-panel);
	border: 1px solid rgba(226, 232, 240, 0.9);
	background: linear-gradient(180deg, rgba(248, 251, 255, 0.96), rgba(255, 255, 255, 0.98));
}

.installer-step span {
	display: inline-flex;
	align-items: center;
	justify-content: center;
	width: var(--iotsharp-size-30);
	height: var(--iotsharp-size-30);
	border-radius: var(--iotsharp-radius-pill);
	background: rgba(37, 99, 235, 0.08);
	color: #2563eb;
	font-size: var(--iotsharp-font-label);
	font-weight: 700;
}

.installer-step strong {
	display: block;
	margin-top: var(--iotsharp-space-12);
	color: #123b6d;
	font-size: var(--iotsharp-font-title);
	font-weight: 700;
}

.installer-step small {
	display: block;
	margin-top: var(--iotsharp-space-6);
	color: #7c8da1;
	font-size: var(--iotsharp-font-label);
	line-height: 1.6;
}

.installer-form-card,
.installer-status {
	padding: var(--iotsharp-space-24);
	border-radius: var(--iotsharp-radius-panel);
	border: 1px solid rgba(226, 232, 240, 0.9);
	background: linear-gradient(180deg, rgba(248, 251, 255, 0.94), rgba(255, 255, 255, 0.98));
}

.installer-form-card__tip {
	margin-bottom: var(--iotsharp-space-20);
	padding: var(--iotsharp-space-16) var(--iotsharp-space-20);
	border-radius: var(--iotsharp-radius-panel);
	border: 1px solid rgba(37, 99, 235, 0.12);
	background: linear-gradient(135deg, rgba(37, 99, 235, 0.08), rgba(14, 165, 233, 0.08));
}

.installer-form-card__actions {
	margin-top: var(--iotsharp-space-20);
}

.installer-form-card__action {
	width: 100%;
	height: var(--iotsharp-size-row-lg);
	border-radius: var(--iotsharp-radius-panel);
	letter-spacing: 0.08em;
	font-weight: 600;
	box-shadow: 0 18px 32px rgba(37, 99, 235, 0.18);
}

.installer-form-card__tip-title,
.installer-status__title {
	color: #123b6d;
	font-size: var(--iotsharp-font-title);
	font-weight: 700;
}

.installer-form-card__tip-text,
.installer-status p {
	margin-top: var(--iotsharp-space-6);
	color: #64748b;
	font-size: var(--iotsharp-font-compact);
	line-height: 1.75;
}

.installer-status__head,
.installer-status__actions,
.installer-panel__footer {
	display: flex;
	align-items: center;
	justify-content: space-between;
	gap: var(--iotsharp-space-16);
}

.installer-status__badge {
	display: inline-flex;
	align-items: center;
	justify-content: center;
	height: var(--iotsharp-size-34);
	padding: 0 var(--iotsharp-space-16);
	border-radius: var(--iotsharp-radius-pill);
	background: rgba(22, 163, 74, 0.08);
	color: #15803d;
	font-size: var(--iotsharp-font-label);
	font-weight: 700;
	white-space: nowrap;
}

.installer-status__grid {
	display: grid;
	grid-template-columns: repeat(2, minmax(0, 1fr));
	gap: var(--iotsharp-gap-content);
	margin-top: var(--iotsharp-space-20);
}

.installer-status__item {
	padding: var(--iotsharp-panel-padding);
	border-radius: var(--iotsharp-radius-panel);
	border: 1px solid rgba(226, 232, 240, 0.9);
	background: rgba(255, 255, 255, 0.9);
}

.installer-status__item span {
	display: block;
	color: #64748b;
	font-size: var(--iotsharp-font-label);
}

.installer-status__item strong {
	display: block;
	margin-top: var(--iotsharp-space-10);
	color: #123b6d;
	font-size: var(--iotsharp-font-subtitle);
	font-weight: 700;
}

.installer-status__actions {
	margin-top: var(--iotsharp-space-20);
	align-items: stretch;
}

.installer-status__action {
	flex: 1;
	height: var(--iotsharp-size-row-lg);
	border-radius: var(--iotsharp-radius-panel);
	letter-spacing: 0.08em;
	font-weight: 600;
	box-shadow: 0 18px 32px rgba(37, 99, 235, 0.18);
}

.installer-status__link {
	min-height: var(--iotsharp-form-height);
	display: inline-flex;
	align-items: center;
	justify-content: center;
	min-width: var(--iotsharp-size-step);
	padding: 0 var(--iotsharp-space-16);
	border-radius: var(--iotsharp-radius-panel);
	border: 1px solid var(--iotsharp-border-strong);
	color: var(--iotsharp-accent);
	text-decoration: none;
	font-size: var(--iotsharp-font-body);
	font-weight: 600;
}

.installer-panel__footer {
	padding-top: var(--iotsharp-space-20);
	border-top: 1px solid rgba(226, 232, 240, 0.9);
	color: #64748b;
	font-size: var(--iotsharp-font-label);
}

:deep(.el-form-item) {
	margin-bottom: var(--iotsharp-space-16);
}

:deep(.el-form--large.el-form--label-top .el-form-item .el-form-item__label) {
	margin-bottom: var(--iotsharp-space-8) !important;
	color: #334155;
	font-size: var(--iotsharp-font-compact);
	font-weight: 600;
}

:deep(.el-input__wrapper) {
	min-height: var(--iotsharp-size-46);
	border-radius: var(--iotsharp-radius-panel);
}

:deep(.fc-form .el-button) {
	width: 100%;
	height: var(--iotsharp-size-row-lg);
	border-radius: var(--iotsharp-radius-panel);
	letter-spacing: 0.08em;
	font-weight: 600;
	box-shadow: 0 18px 32px rgba(37, 99, 235, 0.18);
}

@media (max-width: 1000px) {
	.installer-shell {
		grid-template-columns: minmax(0, 1fr);
		grid-template-rows: auto 1fr;
		max-width: var(--iotsharp-size-editor);
	}
}

@media (max-width: 767px) {
	.installer-page {
		padding: 0;
	}

	.installer-shell {
		min-height: 100vh;
		border-radius: 0;
	}

	.installer-panel {
		padding: var(--iotsharp-space-24);
	}

	.installer-panel__steps,
	.installer-status__grid {
		grid-template-columns: 1fr;
	}

	.installer-status__head,
	.installer-status__actions,
	.installer-panel__footer {
		flex-direction: column;
		align-items: flex-start;
	}

	.installer-status__action,
	.installer-status__link {
		width: 100%;
	}
}

/* 安装器与认证入口使用同一套主题与单层表单结构。 */
.installer-page {
	background: var(--iotsharp-quiet-gradient);
}

.installer-page__glow,
.installer-panel__eyebrow,
.installer-panel__steps {
	display: none;
}

.installer-shell {
	border: 1px solid rgba(var(--iotsharp-accent-rgb), 0.18);
	border-radius: var(--iotsharp-radius-panel);
	background: rgba(255, 255, 255, 0.66);
	box-shadow: var(--iotsharp-shadow-float);
	backdrop-filter: blur(20px) saturate(1.15);
}

.installer-panel {
	gap: var(--iotsharp-space-20);
	background: var(--iotsharp-surface);
}

.installer-panel__header h2 {
	margin-bottom: var(--iotsharp-space-8);
	color: var(--iotsharp-ink);
	font-size: var(--iotsharp-font-heading);
	letter-spacing: 0;
}

.installer-panel__header p,
.installer-panel__footer,
.installer-form-card__tip-text,
.installer-status p {
	color: var(--iotsharp-text-muted);
}

.installer-form-card,
.installer-status {
	padding: 0;
	border: 0;
	border-radius: 0;
	background: transparent;
}

.installer-form-card__tip {
	padding: var(--iotsharp-space-10) var(--iotsharp-space-12);
	border-color: rgba(var(--iotsharp-accent-rgb), 0.16);
	border-radius: var(--iotsharp-radius-control);
	background: var(--iotsharp-selection);
}

.installer-form-card__tip-title,
.installer-status__title,
.installer-status__item strong {
	color: var(--iotsharp-ink);
}

.installer-status__item {
	border-color: var(--iotsharp-border);
	border-radius: var(--iotsharp-radius-control);
	background: var(--iotsharp-surface-muted);
}

.installer-form-card__action,
.installer-status__action,
.installer-status__link,
:deep(.el-input__wrapper),
:deep(.fc-form .el-button) {
	border-radius: var(--iotsharp-radius-control);
}

.installer-form-card__action,
.installer-status__action,
:deep(.fc-form .el-button) {
	min-height: var(--iotsharp-form-height);
	box-shadow: 0 9px 20px rgba(var(--iotsharp-accent-rgb), 0.18);
}

.installer-panel__footer {
	border-color: var(--iotsharp-border);
}

@media (max-width: 767px) {
	.installer-panel { padding: var(--iotsharp-panel-padding); gap: var(--iotsharp-gap-content); }
	.installer-shell { border: 0; border-radius: 0; }
	.installer-status__item { padding: var(--iotsharp-gap-compact); }
}
</style>
