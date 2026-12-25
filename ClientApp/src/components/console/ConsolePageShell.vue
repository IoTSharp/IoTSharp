<template>
	<div class="console-page-shell">
		<header class="console-page-shell__header">
			<div class="console-page-shell__headline">
				<div class="console-page-shell__copy">
					<span v-if="eyebrow" class="console-page-shell__eyebrow">{{ eyebrow }}</span>
					<h1>{{ title }}</h1>
					<p>{{ description }}</p>
				</div>
				<div v-if="badges.length" class="console-page-shell__badges" aria-label="页面状态">
					<span v-for="badge in badges" :key="badge" class="console-page-shell__badge">{{ badge }}</span>
				</div>
			</div>

			<div v-if="$slots.actions || metrics.length" class="console-page-shell__context">
				<div v-if="$slots.actions" class="console-page-shell__actions">
					<slot name="actions" />
				</div>
				<dl v-if="metrics.length" class="console-page-shell__metrics">
					<div v-for="item in metrics" :key="item.label" class="console-metric" :class="`tone-${item.tone || 'primary'}`">
						<dt>{{ item.label }}</dt>
						<dd>{{ item.value }}</dd>
						<small>{{ item.hint }}</small>
					</div>
				</dl>
			</div>
		</header>

		<section class="console-page-shell__body">
			<slot />
		</section>
	</div>
</template>

<script setup lang="ts">
interface ConsoleMetric {
	label: string;
	value: string | number;
	hint: string;
	tone?: 'primary' | 'accent' | 'success' | 'warning' | 'danger';
}

withDefaults(
	defineProps<{
		eyebrow: string;
		title: string;
		description: string;
		badges?: string[];
		metrics?: ConsoleMetric[];
	}>(),
	{
		badges: () => [],
		metrics: () => [],
	}
);
</script>

<style scoped lang="scss">
.console-page-shell {
	display: flex;
	flex: 1 1 auto;
	flex-direction: column;
	gap: var(--iotsharp-gap-compact);
	min-width: 0;
	min-height: 0;
	color: var(--iotsharp-text);
}

.console-page-shell__header {
	display: grid;
	flex: 0 0 auto;
	gap: var(--iotsharp-gap-compact);
	padding: var(--iotsharp-space-8) var(--iotsharp-space-12);
	border: 1px solid var(--iotsharp-border);
	border-radius: var(--iotsharp-radius-panel);
	background: linear-gradient(115deg, var(--iotsharp-surface), var(--iotsharp-page));
	box-shadow: var(--iotsharp-shadow-panel);
}

.console-page-shell__headline,
.console-page-shell__context {
	display: flex;
	align-items: flex-start;
	justify-content: space-between;
	gap: var(--iotsharp-gap-compact) var(--iotsharp-gap-content);
}

.console-page-shell__copy {
	max-width: 74ch;
}

.console-page-shell__eyebrow {
	display: block;
	margin-bottom: var(--iotsharp-space-4);
	color: var(--workspace-accent, var(--iotsharp-data-accent, var(--iotsharp-accent)));
	font-size: var(--iotsharp-font-label);
	font-weight: 700;
	letter-spacing: 0.12em;
	line-height: 1.3;
	text-transform: uppercase;
}

.console-page-shell__copy h1 {
	margin: 0;
	color: var(--iotsharp-ink);
	font-size: var(--iotsharp-page-title);
	font-weight: 680;
	letter-spacing: 0;
	line-height: 1.25;
}

.console-page-shell__copy p {
	margin: var(--iotsharp-space-2) 0 0;
	color: var(--iotsharp-text-soft);
	font-size: var(--iotsharp-font-label);
	line-height: 1.45;
}

.console-page-shell__badges,
.console-page-shell__actions {
	display: flex;
	flex-wrap: wrap;
	justify-content: flex-end;
	gap: var(--iotsharp-gap-compact);
}

.console-page-shell__badge {
	display: inline-flex;
	min-height: var(--iotsharp-size-22);
	align-items: center;
	padding: 0 var(--iotsharp-space-10);
	border: 1px solid var(--iotsharp-border);
	border-radius: var(--iotsharp-radius-small);
	background: var(--iotsharp-surface);
	color: var(--workspace-accent, var(--iotsharp-data-accent, var(--iotsharp-accent)));
	font-size: var(--iotsharp-font-label);
	font-weight: 650;
	white-space: nowrap;
}

.console-page-shell__context {
	align-items: end;
	padding-top: var(--iotsharp-space-6);
	border-top: 1px solid var(--iotsharp-border);
}

.console-page-shell__actions :deep(.el-button) {
	height: var(--iotsharp-action-height);
	padding: 0 var(--iotsharp-space-12);
	border-radius: var(--iotsharp-radius-control);
	font-weight: 600;
}

.console-page-shell__actions :deep(.el-button + .el-button) {
	margin-inline-start: 0;
}

.console-page-shell__metrics {
	display: flex;
	flex: 1;
	flex-wrap: wrap;
	justify-content: flex-end;
	row-gap: var(--iotsharp-space-4);
	margin: 0;
}

.console-metric {
	display: grid;
	grid-template-columns: auto auto;
	gap: var(--iotsharp-space-2) var(--iotsharp-gap-compact);
	min-width: var(--iotsharp-size-summary);
	padding: 0 var(--iotsharp-space-10);
	border-inline-start: 1px solid var(--iotsharp-border);
	--metric-accent: var(--workspace-accent, var(--iotsharp-data-accent, var(--iotsharp-accent)));
}

.console-metric.tone-accent {
	--metric-accent: var(--iotsharp-operation-accent, var(--iotsharp-theme-contrast));
}

.console-metric.tone-success {
	--metric-accent: var(--iotsharp-success);
}

.console-metric.tone-warning {
	--metric-accent: var(--iotsharp-warning);
}

.console-metric.tone-danger {
	--metric-accent: var(--iotsharp-danger);
}

.console-metric dt {
	align-self: center;
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
}

.console-metric dd {
	margin: 0;
	color: var(--metric-accent);
	font-size: var(--iotsharp-font-title);
	font-weight: 700;
	font-variant-numeric: tabular-nums;
}

.console-metric small {
	grid-column: 1 / -1;
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
	line-height: 1.4;
}

.console-page-shell__body {
	display: flex;
	flex: 1 1 auto;
	flex-direction: column;
	gap: var(--iotsharp-gap-compact);
	min-width: 0;
	min-height: 0;
}

@media (max-width: 1000px) {
	.console-page-shell__headline,
	.console-page-shell__context {
		flex-direction: column;
	}

	.console-page-shell__badges,
	.console-page-shell__metrics {
		justify-content: flex-start;
	}

	.console-page-shell__metrics {
		width: 100%;
	}

	.console-metric:first-child {
		border-inline-start: 0;
		padding-inline-start: 0;
	}
}

@media (max-width: 767px) {
	.console-page-shell__header {
		padding: var(--iotsharp-space-8) var(--iotsharp-space-10);
	}

	.console-page-shell__metrics {
		display: grid;
		grid-template-columns: repeat(2, minmax(0, 1fr));
	}

	.console-metric {
		min-width: 0;
		padding: var(--iotsharp-space-4) var(--iotsharp-space-8);
		border: 1px solid var(--iotsharp-border);
		border-radius: var(--iotsharp-radius-small);
		background: var(--iotsharp-surface);
	}

	.console-metric:first-child {
		padding-inline-start: var(--iotsharp-space-8);
		border-inline-start: 1px solid var(--iotsharp-border);
	}

	.console-page-shell__actions {
		width: 100%;
		justify-content: flex-start;
	}
}
</style>
