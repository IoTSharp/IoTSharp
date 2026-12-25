<template>
	<div class="account-login">
		<div class="account-login__form-card">
			<el-form class="account-login__form" size="large" @submit.prevent="onSignIn">
				<el-form-item class="account-login__field account-login__field--1">
					<div class="account-login__label-row">
						<div class="account-login__label">账号</div>
					</div>
					<el-input
						v-model="ruleForm.userName"
						type="text"
						placeholder="请输入用户名"
						clearable
						autocomplete="username"
						@keyup.enter="onSignIn"
					>
						<template #prefix>
							<el-icon class="el-input__icon"><User /></el-icon>
						</template>
					</el-input>
				</el-form-item>

				<div class="account-login__label-row account-login__label-row--between">
					<div class="account-login__label">密码</div>
				</div>

				<el-form-item class="account-login__field account-login__field--2">
					<el-input
						v-model="ruleForm.password"
						:type="isShowPassword ? 'text' : 'password'"
						placeholder="请输入密码"
						autocomplete="current-password"
						@keyup.enter="onSignIn"
					>
						<template #prefix>
							<el-icon class="el-input__icon"><Unlock /></el-icon>
						</template>
						<template #suffix>
							<el-icon class="el-input__icon account-login__password-toggle" @click="isShowPassword = !isShowPassword">
								<component :is="isShowPassword ? Hide : View" />
							</el-icon>
						</template>
					</el-input>
				</el-form-item>

				<el-form-item class="account-login__field account-login__field--3">
					<div class="account-login__actions">
						<el-button type="primary" class="account-login__submit" native-type="submit" :loading="loading.signIn">
							登录控制台
						</el-button>
					</div>
				</el-form-item>
			</el-form>

			<div class="account-login__signup">
				<router-link to="/signup">
					<el-link type="primary" underline="never">申请创建租户</el-link>
				</router-link>
			</div>
		</div>

		<el-dialog
			v-model="dialogVisible"
			width="var(--iotsharp-dialog-width)"
			align-center
			class="account-login__verify-dialog"
			:close-on-click-modal="!loading.signIn"
			:close-on-press-escape="!loading.signIn"
			:show-close="!loading.signIn"
			@closed="onDialogClosed"
		>
			<div class="account-login__verify-header">
				<h3>安全校验</h3>
				<p>拖动滑块，让拼图块回到缺口位置。系统会在松手后自动验证，并尝试完成登录。</p>
			</div>

			<div class="captcha-shell" v-loading="captcha.loading || loading.signIn">
				<div v-if="captcha.error" class="captcha-shell__error">{{ captcha.error }}</div>

				<div v-if="captcha.bigImage" class="captcha-shell__board" :style="boardStyle">
					<img class="captcha-shell__background" :src="captcha.bigImage" alt="captcha background" @load="onBackgroundLoad" />
					<img class="captcha-shell__piece" :src="captcha.smallImage" :style="pieceStyle" alt="captcha piece" @load="onPieceLoad" />
				</div>

				<div class="captcha-shell__actions">
					<el-slider
						v-model="captcha.sliderValue"
						:max="sliderMax"
						:show-tooltip="false"
						:disabled="captcha.loading || loading.signIn || !captcha.ready"
						@change="onCaptchaRelease"
					/>
					<div class="captcha-shell__footer">
						<span>{{ captcha.ready ? '拖动下方滑块完成拼图' : '正在加载拼图资源' }}</span>
						<el-button link type="primary" :disabled="captcha.loading || loading.signIn" @click="refreshCaptcha">刷新拼图</el-button>
					</div>
				</div>
			</div>
		</el-dialog>
	</div>
</template>

<script setup lang="ts">
import { computed, reactive, ref } from 'vue';
import { useRoute, useRouter } from 'vue-router';
import { Hide, Unlock, User, View } from '@element-plus/icons-vue';
import { ElMessage } from 'element-plus';
import { storeToRefs } from 'pinia';
import { useI18n } from 'vue-i18n';
import { useCaptchaApi } from '/@/api/captcha';
import { useLoginApi } from '/@/api/login';
import { initBackEndControlRoutes } from '/@/router/backEnd';
import { initFrontEndControlRoutes } from '/@/router/frontEnd';
import { useThemeConfig } from '/@/stores/themeConfig';
import { formatAxis } from '/@/utils/formatTime';
import { NextLoading } from '/@/utils/loading';
import { Session } from '/@/utils/storage';

const CAPTCHA_SUCCESS_CODE = 10000;
const LOGIN_ERROR_CODE = 10001;

interface CaptchaState {
	clientId: string;
	bigImage: string;
	smallImage: string;
	yHeight: number;
	imageWidth: number;
	imageHeight: number;
	pieceWidth: number;
	pieceHeight: number;
	sliderValue: number;
	loading: boolean;
	ready: boolean;
	error: string;
}

const { t } = useI18n();
const storesThemeConfig = useThemeConfig();
const { themeConfig } = storeToRefs(storesThemeConfig);
const route = useRoute();
const router = useRouter();

const dialogVisible = ref(false);
const isShowPassword = ref(false);
const ruleForm = reactive({
	userName: 'iotmaster@iotsharp.net',
	password: '',
});

const loading = reactive({
	signIn: false,
});

const captcha = reactive<CaptchaState>({
	clientId: '',
	bigImage: '',
	smallImage: '',
	yHeight: 0,
	imageWidth: 0,
	imageHeight: 0,
	pieceWidth: 0,
	pieceHeight: 0,
	sliderValue: 0,
	loading: false,
	ready: false,
	error: '',
});

const currentTime = computed(() => formatAxis(new Date()));
const sliderMax = computed(() => Math.max(captcha.imageWidth - captcha.pieceWidth, 0));
const boardStyle = computed(() => ({
	width: `${captcha.imageWidth || 360}px`,
	height: `${captcha.imageHeight || 180}px`,
}));
const pieceStyle = computed(() => ({
	width: `${captcha.pieceWidth || 56}px`,
	height: `${captcha.pieceHeight || 56}px`,
	transform: `translate3d(${Math.min(captcha.sliderValue, sliderMax.value)}px, ${captcha.yHeight}px, 0)`,
}));

const createCaptchaClientId = () => {
	if (globalThis.crypto?.randomUUID) return globalThis.crypto.randomUUID();
	return `captcha-${Date.now()}-${Math.random().toString(36).slice(2, 10)}`;
};

const resetCaptchaState = () => {
	captcha.clientId = '';
	captcha.bigImage = '';
	captcha.smallImage = '';
	captcha.yHeight = 0;
	captcha.imageWidth = 0;
	captcha.imageHeight = 0;
	captcha.pieceWidth = 0;
	captcha.pieceHeight = 0;
	captcha.sliderValue = 0;
	captcha.loading = false;
	captcha.ready = false;
	captcha.error = '';
};

const updateCaptchaReady = () => {
	captcha.ready = Boolean(
		captcha.bigImage && captcha.smallImage && captcha.imageWidth && captcha.imageHeight && captcha.pieceWidth && captcha.pieceHeight
	);
};

const refreshCaptcha = async () => {
	captcha.loading = true;
	captcha.ready = false;
	captcha.error = '';
	captcha.sliderValue = 0;
	captcha.imageWidth = 0;
	captcha.imageHeight = 0;
	captcha.pieceWidth = 0;
	captcha.pieceHeight = 0;
	captcha.clientId = createCaptchaClientId();

	try {
		const res: any = await useCaptchaApi().getChallenge(captcha.clientId);
		const code = res.code ?? res.Code;
		if (code !== CAPTCHA_SUCCESS_CODE) {
			throw new Error(res.msg ?? res.Msg ?? '验证码加载失败。');
		}
		const data = res.data ?? res.Data;
		const bigImage = data?.bigImage ?? data?.BigImage;
		const smallImage = data?.smallImage ?? data?.SmallImage;
		captcha.bigImage = bigImage ? `data:image/jpeg;base64,${bigImage}` : '';
		captcha.smallImage = smallImage ? `data:image/png;base64,${smallImage}` : '';
		captcha.yHeight = data?.yheight ?? data?.Yheight ?? 0;
	} catch (error) {
		captcha.error = '验证码加载失败，请刷新后重试。';
	}

	captcha.loading = false;
};

const openCaptchaDialog = async () => {
	dialogVisible.value = true;
	await refreshCaptcha();
};

const onBackgroundLoad = (event: Event) => {
	const image = event.target as HTMLImageElement;
	captcha.imageWidth = image.naturalWidth || image.width;
	captcha.imageHeight = image.naturalHeight || image.height;
	updateCaptchaReady();
};

const onPieceLoad = (event: Event) => {
	const image = event.target as HTMLImageElement;
	captcha.pieceWidth = image.naturalWidth || image.width;
	captcha.pieceHeight = image.naturalHeight || image.height;
	updateCaptchaReady();
};

const onDialogClosed = () => {
	if (!loading.signIn) resetCaptchaState();
};

const onSignIn = async () => {
	if (!ruleForm.userName || !ruleForm.password) {
		ElMessage.warning('请输入用户名和密码。');
		return;
	}

	await openCaptchaDialog();
};

const onCaptchaRelease = async (value: number) => {
	if (!captcha.ready || loading.signIn) return;
	await submitSignIn(Math.round(value));
};

const submitSignIn = async (captchaMove: number) => {
	loading.signIn = true;
	captcha.error = '';

	try {
		const res: any = await useLoginApi().signIn({
			password: ruleForm.password,
			userName: ruleForm.userName,
			captchaClientId: captcha.clientId,
			captchaMove,
		});
		const code = res.code ?? res.Code;
		const message = res.msg ?? res.Msg ?? '登录失败，请重试。';
		const token = res.data?.token?.access_token ?? res.Data?.Token?.access_token;

		if (code === CAPTCHA_SUCCESS_CODE && token) {
			Session.set('token', token);
			dialogVisible.value = false;

			if (!themeConfig.value.isRequestRoutes) {
				await initFrontEndControlRoutes();
			} else {
				await initBackEndControlRoutes();
			}

			signInSuccess();
			return;
		}

		if (code === LOGIN_ERROR_CODE) {
			dialogVisible.value = false;
			ElMessage.error(message);
			return;
		}

		captcha.error = message;
		await refreshCaptcha();
	} catch (error: any) {
		const code = error?.code ?? error?.Code;
		const message = error?.msg ?? error?.Msg ?? '登录失败，请稍后重试。';

		if (code === LOGIN_ERROR_CODE) {
			dialogVisible.value = false;
			ElMessage.error(message);
		} else {
			captcha.error = message;
			await refreshCaptcha();
		}
	} finally {
		loading.signIn = false;
	}
};

const signInSuccess = () => {
	const signInText = t('message.signInText');
	const redirect = route.query?.redirect as string | undefined;
	const params = route.query?.params as string | undefined;

	if (redirect) {
		router.push({
			path: redirect,
			query: params ? JSON.parse(params) : undefined,
		});
	} else {
		router.push('/dashboard');
	}

	ElMessage.success(`${currentTime.value}，${signInText}`);
	NextLoading.start();
};
</script>

<style scoped lang="scss">
.account-login__signup, .captcha-shell__footer {
	display: flex;
	align-items: center;
	justify-content: space-between;
	gap: var(--iotsharp-gap-content);
}

.account-login__form {
	display: flex;
	flex-direction: column;
	gap: var(--iotsharp-space-4);
}

.account-login__field {
	margin-bottom: var(--iotsharp-space-10);
}

.account-login__field--1 {
	margin-bottom: 0;
}

.account-login__label-row {
	display: flex;
	align-items: center;
	justify-content: space-between;
	gap: var(--iotsharp-gap-compact);
	margin-bottom: var(--iotsharp-space-8);
}

.account-login__label-row--between {
	margin: 0 0 var(--iotsharp-space-8);
	padding: 0 var(--iotsharp-space-2);
}

.account-login__label {
	display: inline-flex;
	align-items: center;
	min-height: var(--iotsharp-size-22);
	color: var(--iotsharp-ink);
	font-size: var(--iotsharp-font-label);
	font-weight: 700;
	letter-spacing: 0.06em;
	line-height: 1.2;
}

.account-login__actions {
	display: flex;
	flex-direction: column;
	gap: var(--iotsharp-gap-content);
	width: 100%;
}

.account-login__signup {
	margin-top: var(--iotsharp-space-2);
	padding-top: var(--iotsharp-space-16);
	border-top: 1px solid var(--iotsharp-border);
	color: var(--iotsharp-text-soft);
	font-size: var(--iotsharp-font-compact);
}

.account-login__password-toggle {
	cursor: pointer;

	&:hover {
		color: var(--iotsharp-accent);
	}
}

.account-login__verify-header {
	margin-bottom: var(--iotsharp-space-16);

	h3 {
		margin: 0 0 var(--iotsharp-space-8);
		color: var(--iotsharp-ink);
		font-size: var(--iotsharp-font-metric);
	}

	p {
		margin: 0;
		color: var(--iotsharp-text-soft);
		font-size: var(--iotsharp-font-compact);
		line-height: 1.7;
	}
}

.captcha-shell {
	display: flex;
	flex-direction: column;
	gap: var(--iotsharp-space-16);
}

.captcha-shell__error {
	padding: var(--iotsharp-space-10) var(--iotsharp-space-12);
	border-radius: var(--iotsharp-radius-panel);
	background: rgba(239, 68, 68, 0.08);
	color: var(--iotsharp-danger);
	font-size: var(--iotsharp-font-compact);
}

.captcha-shell__board {
	position: relative;
	overflow: hidden;
	margin: 0 auto;
	border-radius: var(--iotsharp-radius-panel);
	border: 1px solid rgba(148, 163, 184, 0.16);
	background: linear-gradient(180deg, rgba(248, 250, 252, 0.9), rgba(241, 245, 249, 0.9));
	box-shadow: inset 0 1px 0 rgba(255, 255, 255, 0.6);
}

.captcha-shell__background,
.captcha-shell__piece {
	user-select: none;
	-webkit-user-drag: none;
}

.captcha-shell__background {
	display: block;
	width: 100%;
	height: 100%;
	object-fit: cover;
}

.captcha-shell__piece {
	position: absolute;
	left: 0;
	top: 0;
	pointer-events: none;
	filter: drop-shadow(0 10px 24px rgba(15, 23, 42, 0.22));
	will-change: transform;
}

.captcha-shell__actions {
	padding: var(--iotsharp-space-2) var(--iotsharp-space-4) 0;
}

.captcha-shell__footer {
	margin-top: var(--iotsharp-space-8);
	color: var(--iotsharp-text-soft);
	font-size: var(--iotsharp-font-label);
}

:deep(.el-input__inner::placeholder) { color: var(--iotsharp-text-muted); }

/* 认证表单使用单一实色工作面，避免在登录面板中继续嵌套说明卡片。 */
.account-login {
	gap: var(--iotsharp-space-16);
}

.account-login__form-card {
	padding: 0;
	border: 0;
	border-radius: 0;
	background: transparent;
}

.account-login__label {
	color: var(--iotsharp-text);
	letter-spacing: 0;
}

.account-login__submit {
	width: 100%;
	min-height: var(--iotsharp-form-height);
	border-radius: var(--iotsharp-radius-control);
	background: var(--iotsharp-accent-gradient);
	box-shadow: 0 9px 20px rgba(var(--iotsharp-accent-rgb), 0.18);
}

.account-login__signup {
	a { display: inline-flex; min-height: var(--iotsharp-form-height); align-items: center; }
}

:deep(.el-input__wrapper) {
	min-height: var(--iotsharp-form-height);
	border-radius: var(--iotsharp-radius-control);
}

:deep(.account-login__verify-dialog .el-dialog),
.captcha-shell__board,
.captcha-shell__error {
	border-radius: var(--iotsharp-radius-panel);
}

@media (max-width: 767px) {
	.account-login__label-row,
	.account-login__signup,
	.captcha-shell__footer {
		flex-direction: column;
		align-items: flex-start;
	}

	.account-login__label-row--between {
		padding: 0;
	}
}
</style>
