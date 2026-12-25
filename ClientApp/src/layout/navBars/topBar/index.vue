<template>
	<div class="layout-navbars-breadcrumb-index">
		<div class="layout-navbars-breadcrumb-index__left">
			<Logo v-if="setIsShowLogo" />
			<Breadcrumb />
		</div>
		<div class="layout-navbars-breadcrumb-index__status" v-if="!isLayoutTransverse">
			<div class="shell-pill shell-pill--brand">IoTSharp Console</div>
			<div class="shell-pill">{{ currentSection }}</div>
			<div class="shell-pill shell-pill--version">v{{ appVersion }}</div>
		</div>
		<Horizontal :menuList="state.menuList" v-if="isLayoutTransverse" />
		<User />
	</div>
</template>

<script setup lang="ts" name="layoutBreadcrumbIndex">
import { defineAsyncComponent, computed, reactive, onMounted, onUnmounted } from 'vue';
import { useRoute } from 'vue-router';
import { useI18n } from 'vue-i18n';
import { storeToRefs } from 'pinia';
import { useRoutesList } from '/@/stores/routesList';
import { useThemeConfig } from '/@/stores/themeConfig';
import { useAppInfo } from '/@/stores/appInfo';
import mittBus from '/@/utils/mitt';

const Breadcrumb = defineAsyncComponent(() => import('/@/layout/navBars/topBar/breadcrumb.vue'));
const User = defineAsyncComponent(() => import('/@/layout/navBars/topBar/user.vue'));
const Logo = defineAsyncComponent(() => import('/@/layout/logo/index.vue'));
const Horizontal = defineAsyncComponent(() => import('/@/layout/navMenu/horizontal.vue'));

const stores = useRoutesList();
const storesThemeConfig = useThemeConfig();
const storesAppInfo = useAppInfo();
const { themeConfig } = storeToRefs(storesThemeConfig);
const { routesList } = storeToRefs(stores);
const route = useRoute();
const { t } = useI18n();
const state = reactive({
	menuList: [] as RouteItems,
});

const setIsShowLogo = computed(() => {
	let { isShowLogo, layout } = themeConfig.value;
	return (isShowLogo && layout === 'classic') || (isShowLogo && layout === 'transverse');
});

const isLayoutTransverse = computed(() => {
	let { layout, isClassicSplitMenu } = themeConfig.value;
	return layout === 'transverse' || (isClassicSplitMenu && layout === 'classic');
});

const currentSection = computed(() => {
	const tagsViewName = route.meta.tagsViewName as string | undefined;
	if (tagsViewName) return tagsViewName;
	const title = route.meta.title as string | undefined;
	if (!title) return 'Workspace';
	return title.startsWith('message.') ? t(title) : title;
});

// Fall back to the frontend package version when backend app info is not ready yet.
const appVersion = computed(() => storesAppInfo.appInfo.version || __IOTSHARP_VERSION__);

const setFilterRoutes = () => {
	let { layout, isClassicSplitMenu } = themeConfig.value;
	if (layout === 'classic' && isClassicSplitMenu) {
		state.menuList = delClassicChildren(filterRoutesFun(routesList.value));
		const resData = setSendClassicChildren(route.path);
		mittBus.emit('setSendClassicChildren', resData);
	} else {
		state.menuList = filterRoutesFun(routesList.value);
	}
};

const delClassicChildren = <T extends ChilType>(arr: T[]): T[] => {
	arr.map((v: T) => {
		if (v.children) delete v.children;
	});
	return arr;
};

const filterRoutesFun = <T extends RouteItem>(arr: T[]): T[] => {
	return arr
		.filter((item: T) => !item.meta?.isHide)
		.map((item: T) => {
			item = Object.assign({}, item);
			if (item.children) item.children = filterRoutesFun(item.children);
			return item;
		});
};

const setSendClassicChildren = (path: string) => {
	const currentPathSplit = path.split('/');
	let currentData: MittMenu = { children: [] };
	filterRoutesFun(routesList.value).map((v: RouteItem, k: number) => {
		if (v.path === `/${currentPathSplit[1]}`) {
			v['k'] = k;
			currentData['item'] = { ...v };
			currentData['children'] = [{ ...v }];
			if (v.children) currentData['children'] = v.children;
		}
	});
	return currentData;
};

onMounted(() => {
	setFilterRoutes();
	mittBus.on('getBreadcrumbIndexSetFilterRoutes', () => {
		setFilterRoutes();
	});
});

onUnmounted(() => {
	mittBus.off('getBreadcrumbIndexSetFilterRoutes', () => {});
});
</script>

<style scoped lang="scss">
.layout-navbars-breadcrumb-index {
	min-height: var(--iotsharp-size-rail);
	display: flex;
	align-items: center;
	gap: var(--iotsharp-space-20);
	padding: var(--iotsharp-space-10) var(--iotsharp-space-16);
	border-radius: var(--iotsharp-radius-panel);
	border: 1px solid rgba(255, 255, 255, 0.66);
	background: linear-gradient(180deg, var(--iotsharp-surface), var(--iotsharp-surface-soft));
	box-shadow: var(--iotsharp-shadow-panel);
	backdrop-filter: blur(20px);
}

.layout-navbars-breadcrumb-index__left {
	flex: 1;
	min-width: 0;
	display: flex;
	align-items: center;
	gap: var(--iotsharp-gap-content);
}

.layout-navbars-breadcrumb-index__status {
	display: flex;
	align-items: center;
	gap: var(--iotsharp-space-10);
}

.shell-pill {
	display: inline-flex;
	align-items: center;
	height: var(--iotsharp-size-34);
	padding: 0 var(--iotsharp-space-16);
	border-radius: var(--iotsharp-radius-pill);
	border: 1px solid var(--iotsharp-border-strong);
	background: rgba(248, 250, 252, 0.88);
	color: var(--iotsharp-text-soft);
	font-size: var(--iotsharp-font-label);
	font-weight: 600;
	letter-spacing: 0.02em;
	white-space: nowrap;
}

.shell-pill--brand {
	background: var(--iotsharp-selection);
	color: #0f766e;
}

.shell-pill--version {
	color: var(--iotsharp-ink);
}

@media (max-width: 1200px) {
	.layout-navbars-breadcrumb-index__status {
		display: none;
	}
}

@media (max-width: 767px) {
	.layout-navbars-breadcrumb-index {
		padding: var(--iotsharp-space-8) var(--iotsharp-space-12);
		border-radius: var(--iotsharp-radius-panel);
	}
}
</style>
