<template>
	<div class="iotsharp-shell">
		<a class="iotsharp-skip-link" href="#iotsharp-main-content">跳转到主要内容</a>
		<el-container class="layout-container iotsharp-shell__container">
			<el-drawer
				v-if="isMobile"
				v-model="mobileOpen"
				direction="ltr"
				size="var(--iotsharp-drawer-width)"
				class="iotsharp-navigation-drawer"
				:title="t('message.consoleLayout.navigation')"
			>
				<Aside drawer @navigate="mobileOpen = false" />
			</el-drawer>
			<Aside v-else />
			<el-container class="iotsharp-shell__body" direction="vertical">
				<Header class="iotsharp-shell__header" />
				<el-container class="flex-center iotsharp-shell__workspace">
					<Main />
				</el-container>
			</el-container>
			<el-backtop target=".layout-main .el-scrollbar__wrap"></el-backtop>
		</el-container>
	</div>
</template>

<script setup lang="ts" name="layoutDefaults">
import { provide, ref, watch } from 'vue';
import { useMediaQuery } from '@vueuse/core';
import { useI18n } from 'vue-i18n';
import { useRoute } from 'vue-router';
import Aside from '/@/layout/component/aside.vue';
import Header from '/@/layout/component/header.vue';
import Main from '/@/layout/component/main.vue';
import { consoleNavigationKey } from '/@/layout/consoleNavigation';

const isMobile = useMediaQuery('(max-width: 1000px)');
const mobileOpen = ref(false);
const route = useRoute();
const { t } = useI18n();

provide(consoleNavigationKey, {
	isMobile,
	open: mobileOpen,
	toggle: () => { mobileOpen.value = !mobileOpen.value; },
});

watch([isMobile, () => route.fullPath], () => { mobileOpen.value = false; });
</script>

<style scoped lang="scss">
.iotsharp-shell {
	min-height: 100%;
	background: var(--iotsharp-page);
}

.iotsharp-skip-link {
	position: fixed;
	top: -120px;
	left: 16px;
	z-index: 3000;
	padding: var(--iotsharp-space-10) var(--iotsharp-space-16);
	border: 1px solid var(--iotsharp-border-strong);
	border-radius: var(--iotsharp-radius-control);
	background: var(--iotsharp-surface);
	box-shadow: var(--iotsharp-shadow-float);
	color: var(--iotsharp-ink);
	font-size: var(--iotsharp-font-label);
	font-weight: 650;
	text-decoration: none;
	transition: top 160ms ease;
}

.iotsharp-skip-link:focus {
	top: 12px;
}

.iotsharp-shell__container {
	height: 100vh;
	height: 100dvh;
	min-height: 0;
	background: var(--iotsharp-page);
}

.iotsharp-shell__header {
	flex: 0 0 auto;
}

.iotsharp-shell__body {
	flex: 1 1 auto;
	min-width: 0;
	min-height: 0;
	background: var(--iotsharp-page);
}

.iotsharp-shell__workspace {
	flex: 1 1 auto;
	min-width: 0;
	min-height: 0;
	padding: 0;
	background: var(--iotsharp-page);
}

:deep(.iotsharp-navigation-drawer.el-drawer) {
	border-radius: 0;
	background: var(--iotsharp-nav-gradient);
}

:deep(.iotsharp-navigation-drawer .el-drawer__header) {
	background: transparent;
	border-color: var(--iotsharp-nav-divider);
	color: var(--iotsharp-nav-ink);
}

:deep(.iotsharp-navigation-drawer .el-drawer__title),
:deep(.iotsharp-navigation-drawer .el-drawer__close-btn) {
	color: var(--iotsharp-nav-ink);
}

:deep(.iotsharp-navigation-drawer .el-drawer__body) {
	min-height: 0;
	overflow: hidden;
}
</style>
