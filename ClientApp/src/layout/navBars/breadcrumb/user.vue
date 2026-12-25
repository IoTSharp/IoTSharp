<template>
	<div class="layout-navbars-breadcrumb-user">
		<button type="button" class="topbar-tool" title="搜索菜单" @click="onSearchClick">
			<el-icon><SearchIcon /></el-icon>
		</button>

		<el-dropdown trigger="click" @command="onLanguageChange">
			<button type="button" class="topbar-tool" title="切换语言">
				<el-icon><Connection /></el-icon>
			</button>
			<template #dropdown>
				<el-dropdown-menu>
					<el-dropdown-item command="zh-cn" :disabled="disabledI18n === 'zh-cn'">简体中文</el-dropdown-item>
					<el-dropdown-item command="en" :disabled="disabledI18n === 'en'">English</el-dropdown-item>
					<el-dropdown-item command="zh-tw" :disabled="disabledI18n === 'zh-tw'">繁體中文</el-dropdown-item>
				</el-dropdown-menu>
			</template>
		</el-dropdown>

		<button type="button" class="topbar-tool topbar-tool--desktop" :title="isScreenfull ? '退出全屏' : '进入全屏'" @click="onScreenfullClick">
			<el-icon><FullScreen /></el-icon>
		</button>

		<ThemePicker show-texture />
		<RouterLink
			to="/inbox"
			class="topbar-tool inbox-trigger"
			:aria-label="inboxLabel"
			:title="inboxLabel"
		>
			<el-icon><Message /></el-icon>
			<span v-if="unreadCount > 0" class="inbox-trigger__count" aria-hidden="true">{{ unreadCount > 99 ? '99+' : unreadCount }}</span>
		</RouterLink>

		<el-dropdown trigger="click" @command="onHandleCommandClick">
			<button type="button" class="account-trigger" aria-label="账号菜单">
				<img v-if="userInfos.photo" :src="userInfos.photo" class="account-trigger__photo" alt="" />
				<span v-else class="account-trigger__initial">{{ userInitial }}</span>
				<span class="account-trigger__name">{{ displayName }}</span>
				<el-icon><ArrowDown /></el-icon>
			</button>
			<template #dropdown>
				<el-dropdown-menu>
					<el-dropdown-item command="/dashboard">控制台首页</el-dropdown-item>
					<el-dropdown-item command="/profile">{{ $t('message.personalCenter.profile') }}</el-dropdown-item>
					<el-dropdown-item command="/inbox">{{ $t('message.personalCenter.inbox') }}</el-dropdown-item>
					<el-dropdown-item divided command="logOut">退出登录</el-dropdown-item>
				</el-dropdown-menu>
			</template>
		</el-dropdown>

		<Search ref="searchRef" />
	</div>
</template>

<script lang="ts">
import { computed, defineComponent, getCurrentInstance, onMounted, onUnmounted, reactive, ref, toRefs } from 'vue';
import { useRouter } from 'vue-router';
import { ArrowDown, Connection, FullScreen, Message, Search as SearchIcon } from '@element-plus/icons-vue';
import { ElMessage, ElMessageBox } from 'element-plus';
import screenfull from 'screenfull';
import { useI18n } from 'vue-i18n';
import { storeToRefs } from 'pinia';
import { useUserInfo } from '/@/stores/userInfo';
import { useThemeConfig } from '/@/stores/themeConfig';
import other from '/@/utils/other';
import { Local, Session } from '/@/utils/storage';
import Search from '/@/layout/navBars/breadcrumb/search.vue';
import ThemePicker from '/@/components/theme/ThemePicker.vue';
import { getInboxUnreadCount, inboxUnreadEvent } from '/@/api/personalCenter';

export default defineComponent({
	name: 'layoutBreadcrumbUser',
	components: { ArrowDown, Connection, FullScreen, Message, SearchIcon, Search, ThemePicker },
	setup() {
		const { messages, t } = useI18n();
		const { proxy } = <any>getCurrentInstance();
		const router = useRouter();
		const stores = useUserInfo();
		const storesThemeConfig = useThemeConfig();
		const { userInfos } = storeToRefs(stores);
		const { themeConfig } = storeToRefs(storesThemeConfig);
		const searchRef = ref();
		const state = reactive({ isScreenfull: false, disabledI18n: 'zh-cn' });

		const displayName = computed(() => userInfos.value.userName || 'IoTSharp 用户');
		const userInitial = computed(() => displayName.value.trim().slice(0, 1).toUpperCase());
		const unreadCount = ref(0);
		let inboxRevision = 0;
		const inboxLabel = computed(() =>
			unreadCount.value > 0
				? `${t('message.personalCenter.inbox')} · ${t('message.personalCenter.unreadCount', { count: unreadCount.value })}`
				: t('message.personalCenter.inbox')
		);

		const refreshInboxCount = async () => {
			const revision = ++inboxRevision;
			try {
				const count = await getInboxUnreadCount();
				if (revision === inboxRevision) unreadCount.value = count;
			} catch {
				// 计数读取失败时，信箱入口仍可用于重试。
			}
		};

		const syncInboxCount = (event: Event) => {
			inboxRevision++;
			unreadCount.value = (event as CustomEvent<number>).detail;
		};

		const onScreenfullChange = () => {
			state.isScreenfull = screenfull.isFullscreen;
		};

		const onScreenfullClick = () => {
			if (!screenfull.isEnabled) {
				ElMessage.warning('当前浏览器不支持全屏');
				return;
			}
			void screenfull.toggle();
		};

		const onHandleCommandClick = async (path: string) => {
			if (path !== 'logOut') {
				await router.push(path);
				return;
			}

			try {
				await ElMessageBox.confirm('退出后需要重新验证身份才能进入控制台。', '退出登录', {
					confirmButtonText: '退出',
					cancelButtonText: '取消',
					type: 'warning',
				});
				Session.clear();
				window.location.reload();
			} catch {
				// 用户取消退出时保持当前工作上下文。
			}
		};

		const onSearchClick = () => searchRef.value?.openSearch?.();

		const setI18nConfig = (locale: string) => {
			proxy.mittBus.emit('getI18nConfig', messages.value[locale]);
		};

		const syncLanguage = () => {
			state.disabledI18n = themeConfig.value.globalI18n || 'zh-cn';
			setI18nConfig(state.disabledI18n);
		};

		const onLanguageChange = (language: string) => {
			themeConfig.value.globalI18n = language;
			Local.set('themeConfig', themeConfig.value);
			proxy.$i18n.locale = language;
			syncLanguage();
			other.useTitle();
		};

		onMounted(() => {
			syncLanguage();
			window.addEventListener(inboxUnreadEvent, syncInboxCount);
			window.addEventListener('focus', refreshInboxCount);
			void refreshInboxCount();
			if (screenfull.isEnabled) screenfull.on('change', onScreenfullChange);
		});

		onUnmounted(() => {
			inboxRevision++;
			window.removeEventListener(inboxUnreadEvent, syncInboxCount);
			window.removeEventListener('focus', refreshInboxCount);
			if (screenfull.isEnabled) screenfull.off('change', onScreenfullChange);
		});

		return {
			userInfos,
			displayName,
			userInitial,
			unreadCount,
			inboxLabel,
			onHandleCommandClick,
			onScreenfullClick,
			onSearchClick,
			onLanguageChange,
			searchRef,
			...toRefs(state),
		};
	},
});
</script>

<style scoped lang="scss">
.layout-navbars-breadcrumb-user {
	display: flex;
	flex: 0 0 auto;
	align-items: center;
	justify-content: flex-end;
	gap: var(--iotsharp-gap-compact);
	min-width: 0;
}

.topbar-tool,
.account-trigger {
	display: inline-flex;
	height: var(--iotsharp-tool);
	align-items: center;
	justify-content: center;
	border: 1px solid rgba(var(--iotsharp-accent-rgb), 0.18);
	border-radius: var(--iotsharp-radius-control);
	background: var(--iotsharp-surface-soft);
	color: var(--iotsharp-text-soft);
	font: inherit;
	cursor: pointer;
	transition: background-color 160ms ease, border-color 160ms ease, color 160ms ease, box-shadow 160ms ease;
}

.topbar-tool {
	width: var(--iotsharp-tool);
	flex: 0 0 auto;
}

.topbar-tool.inbox-trigger {
	position: relative;
	border-color: var(--iotsharp-border);
	background: var(--iotsharp-inbox-surface);
	color: var(--iotsharp-inbox-accent);
	text-decoration: none;
}

.topbar-tool.inbox-trigger.router-link-active {
	border-color: currentColor;
}

.inbox-trigger__count {
	position: absolute;
	inset: -5px -5px auto auto;
	min-width: var(--iotsharp-size-icon);
	padding: var(--iotsharp-space-2) var(--iotsharp-space-4);
	border-radius: var(--iotsharp-radius-panel);
	background: var(--iotsharp-inbox-accent);
	color: var(--iotsharp-inbox-on-accent);
	font-size: var(--iotsharp-font-label);
	font-weight: 700;
	line-height: var(--iotsharp-size-icon-sm);
	text-align: center;
}

.topbar-tool:hover,
.account-trigger:hover,
.topbar-tool:focus-visible,
.account-trigger:focus-visible {
	border-color: var(--iotsharp-accent);
	background: var(--iotsharp-surface);
	color: var(--iotsharp-accent);
	box-shadow: 0 6px 16px rgba(22, 36, 32, 0.08);
}

.account-trigger {
	gap: var(--iotsharp-gap-compact);
	max-width: var(--iotsharp-size-account);
	padding: 0 var(--iotsharp-space-10) 0 var(--iotsharp-space-6);
	color: var(--iotsharp-ink);
}

.account-trigger__photo,
.account-trigger__initial {
	display: inline-flex;
	width: var(--iotsharp-size-26);
	height: var(--iotsharp-size-26);
	flex: 0 0 auto;
	align-items: center;
	justify-content: center;
	border-radius: 50%;
	background: var(--iotsharp-profile-accent);
	color: var(--iotsharp-profile-on-accent);
	font-size: var(--iotsharp-font-label);
	font-weight: 700;
	object-fit: cover;
}

.account-trigger__name {
	overflow: hidden;
	font-size: var(--iotsharp-font-label);
	font-weight: 600;
	text-overflow: ellipsis;
	white-space: nowrap;
}

@media (max-width: 767px) {
	.layout-navbars-breadcrumb-user {
		gap: var(--iotsharp-gap-icon);
	}

	.topbar-tool--desktop,
	.account-trigger__name {
		display: none;
	}

	.account-trigger {
		width: var(--iotsharp-tool);
		padding: 0;
	}

	.account-trigger > .el-icon {
		display: none;
	}
}

@media (max-width: 480px) {
	.layout-navbars-breadcrumb-user {
		display: contents;
		gap: var(--iotsharp-space-4);
	}
}
</style>
