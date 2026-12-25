<template>
	<nav class="account-nav" :aria-label="t('message.personalCenter.navigation')">
		<RouterLink v-if="settingsRole" :to="integrationSettingsPath" class="account-nav__link account-nav__link--profile">
			<el-icon aria-hidden="true"><Setting /></el-icon>
			{{ t('message.integrations.' + settingsRole) }}
		</RouterLink>
		<RouterLink to="/profile" class="account-nav__link account-nav__link--profile">
			<el-icon aria-hidden="true"><User /></el-icon>
			{{ t('message.personalCenter.profile') }}
		</RouterLink>
		<RouterLink to="/inbox" class="account-nav__link account-nav__link--inbox">
			<el-icon aria-hidden="true"><Message /></el-icon>
			{{ t('message.personalCenter.inbox') }}
		</RouterLink>
	</nav>
</template>

<script setup lang="ts">
import { Message, Setting, User } from '@element-plus/icons-vue';
import { computed } from 'vue';
import { useI18n } from 'vue-i18n';
import { integrationSettingsPath, integrationSettingsRole } from '/@/utils/integrationSettings';

const { t } = useI18n();
const settingsRole = computed(integrationSettingsRole);
</script>

<style scoped lang="scss">
.account-nav {
	display: flex;
	flex-wrap: wrap;
	gap: var(--iotsharp-gap-compact);
	margin-bottom: var(--iotsharp-space-8);
	border-bottom: 1px solid var(--iotsharp-border, #dfe7e4);
}

.account-nav__link {
	display: inline-flex;
	align-items: center;
	gap: var(--iotsharp-gap-compact);
	padding: var(--iotsharp-space-8) var(--iotsharp-space-10);
	border-bottom: 2px solid transparent;
	color: var(--iotsharp-text-soft, #52635f);
	font-size: var(--iotsharp-font-body);
	font-weight: 550;
	text-decoration: none;

	&:hover,
	&.router-link-exact-active {
		color: var(--nav-ink);
		background: var(--nav-surface);
	}

	&.router-link-exact-active {
		border-color: var(--nav-accent);
		font-weight: 700;
	}
}

.account-nav__link--profile {
	--nav-accent: var(--iotsharp-profile-accent, #236551);
	--nav-ink: var(--nav-accent);
	--nav-surface: var(--iotsharp-profile-surface, #e5f4ee);
}

.account-nav__link--inbox {
	--nav-accent: var(--iotsharp-inbox-accent, #30639d);
	--nav-ink: var(--nav-accent);
	--nav-surface: var(--iotsharp-inbox-surface, #eaf2fd);
}
</style>
