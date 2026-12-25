<template>
	<div class="layout-navbars-breadcrumb-user-news">
		<div class="head-box">
			<div class="head-box-title">{{ $t('message.user.newTitle') }}</div>
			<div class="head-box-btn" v-if="newsList.length > 0" @click="onAllReadClick">{{ $t('message.user.newBtn') }}</div>
		</div>
		<div class="content-box">
			<template v-if="newsList.length > 0">
				<div class="content-box-item" v-for="(v, k) in newsList" :key="k">
					<div>{{ v.label }}</div>
					<div class="content-box-msg">
						{{ v.value }}
					</div>
					<div class="content-box-time">{{ v.time }}</div>
				</div>
			</template>
			<el-empty :description="$t('message.user.newDesc')" v-else></el-empty>
		</div>
		<div class="foot-box" @click="onGoToRepoClick" v-if="newsList.length > 0">{{ $t('message.user.newGo') }}</div>
	</div>
</template>

<script lang="ts">
import { reactive, toRefs, defineComponent } from 'vue';

export default defineComponent({
	name: 'layoutBreadcrumbUserNews',
	setup() {
		const state = reactive({
			newsList: [
				{
					label: '登录入口已调整',
					value: '未登录页面已简化为登录、注册和初始化入口。',
					time: '2026-03-20',
				},
				{
					label: '控制台提示',
					value: '请根据账号权限进入对应菜单处理设备、规则和系统配置。',
					time: '2026-03-20',
				},
			],
		});

		const onAllReadClick = () => {
			state.newsList = [];
		};

		const onGoToRepoClick = () => {
			window.open('https://github.com/IoTSharp/IoTSharp');
		};

		return {
			onAllReadClick,
			onGoToRepoClick,
			...toRefs(state),
		};
	},
});
</script>

<style scoped lang="scss">
.layout-navbars-breadcrumb-user-news {
	.head-box {
		display: flex;
		border-bottom: 1px solid var(--el-border-color-lighter);
		box-sizing: border-box;
		color: var(--el-text-color-primary);
		justify-content: space-between;
		height: var(--iotsharp-size-35);
		align-items: center;
		.head-box-btn {
			color: var(--el-color-primary);
			font-size: var(--iotsharp-font-compact);
			cursor: pointer;
			opacity: 0.8;
			&:hover {
				opacity: 1;
			}
		}
	}
	.content-box {
		font-size: var(--iotsharp-font-compact);
		.content-box-item {
			padding-top: var(--iotsharp-space-12);
			&:last-of-type {
				padding-bottom: var(--iotsharp-space-12);
			}
			.content-box-msg {
				color: var(--el-text-color-secondary);
				margin-top: var(--iotsharp-space-6);
				margin-bottom: var(--iotsharp-space-6);
			}
			.content-box-time {
				color: var(--el-text-color-secondary);
			}
		}
	}
	.foot-box {
		height: var(--iotsharp-size-35);
		color: var(--el-color-primary);
		font-size: var(--iotsharp-font-compact);
		cursor: pointer;
		opacity: 0.8;
		display: flex;
		align-items: center;
		justify-content: center;
		border-top: 1px solid var(--el-border-color-lighter);
		&:hover {
			opacity: 1;
		}
	}
	:deep(.el-empty__description p) {
		font-size: var(--iotsharp-font-compact);
	}
}
</style>
