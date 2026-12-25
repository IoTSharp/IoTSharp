<template>
	<ConsolePageShell :eyebrow="eyebrow" :title="title" :description="description" :badges="badges" :metrics="metrics">
		<template v-if="$slots.actions" #actions>
			<slot name="actions" />
		</template>

		<section class="console-crud-workspace" :class="{ 'console-list-panel': list || fastCrud }">
			<header class="console-crud-workspace__head">
				<div class="console-crud-workspace__copy">
					<span v-if="cardEyebrow" class="console-crud-workspace__eyebrow">{{ cardEyebrow }}</span>
					<h2>{{ cardTitle }}</h2>
					<p v-if="cardDescription">{{ cardDescription }}</p>
				</div>
				<div v-if="summary || $slots.aside" class="console-crud-workspace__aside">
					<span v-if="summary" class="console-crud-workspace__summary">{{ summary }}</span>
					<slot v-else name="aside" />
				</div>
			</header>

			<div
				class="console-crud-workspace__body"
				:class="{ 'console-crud-workspace__body--list': list || fastCrud, 'console-list-grid': fastCrud }"
			>
				<slot />
			</div>
		</section>
	</ConsolePageShell>
</template>

<script setup lang="ts">
import ConsolePageShell from './ConsolePageShell.vue';

interface ConsoleMetric {
	label: string;
	value: string | number;
	hint: string;
	tone?: 'primary' | 'accent' | 'success' | 'warning';
}

withDefaults(
	defineProps<{
		eyebrow: string;
		title: string;
		description: string;
		cardEyebrow: string;
		cardTitle: string;
		cardDescription?: string;
		summary?: string;
		list?: boolean;
		fastCrud?: boolean;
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
.console-crud-workspace {
	border: 1px solid var(--iotsharp-border);
	border-radius: var(--iotsharp-radius-panel);
	background: var(--iotsharp-surface);
	box-shadow: var(--iotsharp-shadow-panel);
}

.console-crud-workspace__head {
	display: flex;
	align-items: center;
	justify-content: space-between;
	gap: var(--iotsharp-space-16);
	min-height: var(--iotsharp-size-58);
	padding: var(--iotsharp-space-12) var(--iotsharp-space-16);
	border-bottom: 1px solid var(--iotsharp-border);
}

.console-crud-workspace__copy {
	min-width: 0;
}

.console-crud-workspace__eyebrow {
	display: block;
	margin-bottom: var(--iotsharp-space-4);
	color: var(--workspace-accent, var(--iotsharp-data-accent, var(--iotsharp-accent)));
	font-size: var(--iotsharp-font-label);
	font-weight: 700;
	letter-spacing: 0.1em;
	line-height: 1.3;
	text-transform: uppercase;
}

.console-crud-workspace__head h2 {
	margin: 0;
	color: var(--iotsharp-ink);
	font-size: var(--iotsharp-font-title);
	font-weight: 680;
	letter-spacing: 0;
}

.console-crud-workspace__head p {
	margin: var(--iotsharp-space-4) 0 0;
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
	line-height: 1.5;
}

.console-crud-workspace__aside {
	flex: 0 0 auto;
}

.console-crud-workspace__summary {
	color: var(--iotsharp-text-muted);
	font-size: var(--iotsharp-font-label);
	font-variant-numeric: tabular-nums;
}

.console-crud-workspace__body {
	padding: var(--iotsharp-space-16) var(--iotsharp-space-16) var(--iotsharp-space-16);
}

.console-crud-workspace.console-list-panel .console-crud-workspace__head {
	min-height: 0;
	padding-block: var(--iotsharp-space-8);
}

.console-crud-workspace__body--list {
	display: flex;
	flex: 1 1 auto;
	flex-direction: column;
	min-inline-size: 0;
	min-block-size: 0;
	padding-block: var(--iotsharp-space-8) var(--iotsharp-space-10);
}

:deep(.console-crud-tags) {
	display: flex;
	flex-wrap: wrap;
	justify-content: flex-end;
	gap: var(--iotsharp-gap-icon);
}

:deep(.console-crud-tag) {
	display: inline-flex;
	min-height: var(--iotsharp-size-26);
	align-items: center;
	padding: 0 var(--iotsharp-space-10);
	border: 1px solid var(--iotsharp-border);
	border-radius: var(--iotsharp-radius-pill);
	background: var(--iotsharp-surface-muted);
	color: var(--iotsharp-text-soft);
	font-size: var(--iotsharp-font-label);
	font-weight: 600;
}

:deep(.console-crud-tag.is-primary) {
	border-color: rgba(var(--iotsharp-accent-rgb), 0.2);
	background: var(--iotsharp-selection);
	color: var(--iotsharp-accent);
}

@media (max-width: 680px) {
	.console-crud-workspace__head {
		align-items: flex-start;
		flex-direction: column;
	}

	.console-crud-workspace__aside {
		width: 100%;
	}

	.console-crud-workspace__body {
		padding: var(--iotsharp-space-10);
	}
}
</style>
