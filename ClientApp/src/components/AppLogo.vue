<template>
	<template v-if="original">
		<img v-if="hideText" class="app-logo__original-icon" :src="originalIcon" alt="IoTSharp" />
		<img v-else class="app-logo__original" :src="originalLogo" alt="IoTSharp" />
	</template>
	<template v-else>
  <div class="app-logo" :class="{ 'app-logo--icon-only': hideText, 'app-logo--text-only': hideIcon }">
    <div v-if="!hideIcon" class="app-logo__mark" aria-hidden="true">
      <span class="app-logo__shape app-logo__shape--primary"></span>
      <span class="app-logo__shape app-logo__shape--secondary"></span>
    </div>
    <div v-if="!hideText" class="app-logo__wordmark">
      <span class="app-logo__prefix">{{ titleParts.prefix }}</span>
      <span v-if="titleParts.suffix" class="app-logo__suffix">{{ titleParts.suffix }}</span>
    </div>
  </div>
	</template>
</template>

<script lang="ts" setup>
import { computed } from 'vue';
import { storeToRefs } from 'pinia';
import { useThemeConfig } from '/@/stores/themeConfig';
import originalIcon from '/@/assets/logo-icon.svg';

const { original, hideIcon, hideText } = defineProps({
	original: {
		type: Boolean,
		default: false,
	},
  hideIcon: {
    type: Boolean,
    default: false,
  },
  hideText: {
    type: Boolean,
    default: false,
  },
});

const storesThemeConfig = useThemeConfig();
const { themeConfig } = storeToRefs(storesThemeConfig);
const originalLogo = `${import.meta.env.BASE_URL}logo_white.svg`;

const titleParts = computed(() => {
  const rawTitle = (themeConfig.value.globalTitle || 'IoTSharp').trim();

  if (/^iot\s*sharp$/i.test(rawTitle)) {
    return { prefix: 'IoT', suffix: 'Sharp' };
  }

  if (/^iot/i.test(rawTitle)) {
    const suffix = rawTitle.slice(3).trim() || 'Sharp';
    return { prefix: 'IoT', suffix };
  }

  return { prefix: rawTitle, suffix: '' };
});
</script>

<style lang="scss" scoped>
.app-logo {
  display: inline-flex;
  align-items: center;
  gap: var(--iotsharp-gap-content);
  min-width: 0;
  user-select: none;
}

.app-logo__original {
	display: block;
	width: min(var(--iotsharp-size-logo), 100%);
	height: auto;
	filter: brightness(0) invert(1);
}

.app-logo__original-icon {
	display: block;
	width: var(--iotsharp-size-34);
	height: var(--iotsharp-size-34);
}

.app-logo--icon-only {
  justify-content: center;
}

.app-logo__mark {
  position: relative;
  width: var(--iotsharp-size-30);
  height: var(--iotsharp-size-22);
  flex-shrink: 0;
}

.app-logo__shape {
  position: absolute;
  display: block;
  width: var(--iotsharp-size-17);
  height: var(--iotsharp-size-17);
  border-radius: var(--iotsharp-radius-control);
  transform: rotate(45deg);
  box-shadow: 0 7px 16px rgba(var(--iotsharp-accent-rgb), 0.18);
}

.app-logo__shape--primary {
  top: 0;
  left: 0;
  background: linear-gradient(135deg, #ffffff 0%, var(--iotsharp-theme-light) 100%);
}

.app-logo__shape--secondary {
  right: 0;
  bottom: 0;
  background: var(--iotsharp-accent-gradient);
}

.app-logo__wordmark {
  display: inline-flex;
  align-items: baseline;
  gap: var(--iotsharp-space-4);
  min-width: 0;
  color: var(--app-logo-text, var(--iotsharp-ink));
  font-family: 'Segoe UI Variable', 'Segoe UI', 'PingFang SC', 'Microsoft YaHei', sans-serif;
  font-size: var(--iotsharp-font-headline);
  font-weight: 700;
  line-height: 1;
  letter-spacing: 0;
  white-space: nowrap;
}

.app-logo__suffix {
  color: var(--app-logo-subtext, var(--iotsharp-text-soft));
  font-weight: 600;
}

@media (max-width: 767px) {
  .app-logo {
    gap: var(--iotsharp-space-10);
  }

  .app-logo__mark {
    width: var(--iotsharp-size-28);
    height: var(--iotsharp-size-icon-lg);
  }

  .app-logo__shape {
    width: var(--iotsharp-size-15);
    height: var(--iotsharp-size-15);
    border-radius: var(--iotsharp-radius-control);
  }

  .app-logo__wordmark {
    font-size: var(--iotsharp-font-heading);
  }
}
</style>
