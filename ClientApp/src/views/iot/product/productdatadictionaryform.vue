<template>
	<div>
		<el-drawer
			v-model="state.drawer"
			size="96%"
			class="Product-dict-drawer"
			append-to-body
			destroy-on-close
		>
			<ConsoleDrawerWorkspace
				eyebrow="Product Dictionary"
				:title="state.dialogtitle"
				description="继续补齐字段的展示名、单位、默认值和标签元数据，让产品模型从抽象字段进入可展示、可解释、可映射的阶段。"
				:badges="badges"
				:metrics="metrics"
			>
				<template #actions>
					<el-button @click="closeDialog">取消</el-button>
					<el-button plain :icon="Plus" @click="onAddRow">新增词条</el-button>
					<el-button type="primary" :icon="Check" :loading="saving" @click="save">保存字典</el-button>
				</template>

				<section class="Product-dict-layout">
					<article class="editor-card editor-card--main">
						<div class="editor-card__header">
							<div>
								<h3>字段元数据工作区</h3>
								<p>这里负责描述字段如何被展示、如何转换以及如何被外部系统识别，是产品建模中最接近业务语义的一层。</p>
							</div>
						</div>

						<el-table :data="state.rows" class="editor-table" empty-text="暂无字典词条，点击新增词条开始补充。">
							<el-table-column label="字段名称" min-width="180">
								<template #default="{ row }">
									<el-input v-model="row.keyName" placeholder="字段名称" clearable />
								</template>
							</el-table-column>

							<el-table-column label="展示名称" min-width="180">
								<template #default="{ row }">
									<el-input v-model="row.displayName" placeholder="展示名称" clearable />
								</template>
							</el-table-column>

							<el-table-column label="单位" min-width="120">
								<template #default="{ row }">
									<el-input v-model="row.unit" placeholder="℃ / kWh" clearable />
								</template>
							</el-table-column>

							<el-table-column label="单位换算表达式" min-width="220">
								<template #default="{ row }">
									<el-input v-model="row.unitExpression" placeholder="例如 value / 10" clearable />
								</template>
							</el-table-column>

							<el-table-column label="启用换算" width="110" align="center">
								<template #default="{ row }">
									<el-switch v-model="row.unitConvert" />
								</template>
							</el-table-column>

							<el-table-column label="字段备注" min-width="180">
								<template #default="{ row }">
									<el-input v-model="row.keyDesc" placeholder="字段说明" clearable />
								</template>
							</el-table-column>

							<el-table-column label="默认值" min-width="140">
								<template #default="{ row }">
									<el-input v-model="row.defaultValue" placeholder="默认值" clearable />
								</template>
							</el-table-column>

							<el-table-column label="默认展示" width="110" align="center">
								<template #default="{ row }">
									<el-switch v-model="row.display" />
								</template>
							</el-table-column>

							<el-table-column label="位置名称" min-width="140">
								<template #default="{ row }">
									<el-input v-model="row.place0" placeholder="位置名称" clearable />
								</template>
							</el-table-column>

							<el-table-column label="Tag" min-width="180">
								<template #default="{ row }">
									<el-input v-model="row.tag" placeholder="外部系统标识" clearable />
								</template>
							</el-table-column>

							<el-table-column label="数据类型" min-width="180">
								<template #default="{ row }">
									<el-select v-model="row.dataType" placeholder="选择数据类型">
										<el-option
											v-for="item in dataTypeOptions"
											:key="item.value"
											:label="item.label"
											:value="item.value"
										/>
									</el-select>
								</template>
							</el-table-column>

							<el-table-column label="操作" width="100" fixed="right">
								<template #default="{ row }">
									<el-button text type="danger" @click="deleterow(row)">删除</el-button>
								</template>
							</el-table-column>
						</el-table>
					</article>

					<aside class="Product-dict-side">
						<article class="editor-card">
							<div class="editor-card__header">
								<div>
									<h3>编辑提醒</h3>
									<p>把字典当作字段的业务解释层来维护，后面映射到具体设备时会更顺手。</p>
								</div>
							</div>
							<ul class="editor-tips">
								<li><strong>展示名称</strong> 面向控制台和看板，建议业务化命名。</li>
								<li><strong>单位换算</strong> 适合协议原值和展示值不一致的场景。</li>
								<li><strong>Tag</strong> 建议保持稳定，便于对接外部系统。</li>
							</ul>
						</article>

						<article class="editor-card">
							<div class="editor-card__header">
								<div>
									<h3>当前摘要</h3>
									<p>快速感知字典完善程度，避免保存后还要回头补字段。</p>
								</div>
							</div>
							<div class="side-summary">
								<div v-for="item in summaryItems" :key="item.label" class="side-summary__item">
									<span>{{ item.label }}</span>
									<strong>{{ item.value }}</strong>
								</div>
							</div>
						</article>
					</aside>
				</section>
			</ConsoleDrawerWorkspace>
		</el-drawer>
	</div>
</template>

<script lang="ts" setup>
import { computed, reactive, ref } from 'vue';
import { ElMessage } from 'element-plus';
import { Check, Plus } from '@element-plus/icons-vue';
import { NIL as NIL_UUID, v4 as uuidv4 } from 'uuid';
import { editProductDictionary, getProductDictionary } from '/@/api/product';
import ConsoleDrawerWorkspace from '/@/components/console/ConsoleDrawerWorkspace.vue';

interface ProductDictionaryRow {
	_rowId: string;
	id: string;
	keyName: string;
	displayName: string;
	unit: string;
	unitExpression: string;
	unitConvert: boolean;
	keyDesc: string;
	defaultValue: string;
	display: boolean;
	place0: string;
	tag: string;
	dataType: string;
}

interface ProductDictionaryState {
	productId: string;
	drawer: boolean;
	dialogtitle: string;
	rows: ProductDictionaryRow[];
}

const dataTypeOptions = [
	{ value: 'Boolean', label: 'Boolean' },
	{ value: 'String', label: 'String' },
	{ value: 'Long', label: 'Long' },
	{ value: 'Double', label: 'Double' },
	{ value: 'Json', label: 'Json' },
	{ value: 'XML', label: 'XML' },
	{ value: 'Binary', label: 'Binary' },
	{ value: 'DateTime', label: 'DateTime' },
];

const emit = defineEmits(['close', 'submit']);
const saving = ref(false);

const state = reactive<ProductDictionaryState>({
	productId: '',
	drawer: false,
	dialogtitle: '产品字典',
	rows: [],
});

const badges = computed(() => [
	'字段元数据',
	`${state.rows.length} 个词条`,
	state.rows.some((item) => item.display) ? '含默认展示字段' : '待设置展示字段',
]);

const metrics = computed(() => [
	{
		label: '词条总数',
		value: state.rows.length,
		hint: '当前产品字典中维护的字段词条数量。',
		tone: 'primary' as const,
	},
	{
		label: '默认展示',
		value: state.rows.filter((item) => item.display).length,
		hint: '这些字段更适合在控制台优先展示。',
		tone: 'accent' as const,
	},
	{
		label: '启用换算',
		value: state.rows.filter((item) => item.unitConvert).length,
		hint: '需要按表达式处理的展示字段数量。',
		tone: 'success' as const,
	},
	{
		label: '数据类型',
		value: new Set(state.rows.map((item) => item.dataType).filter(Boolean)).size,
		hint: '已覆盖的数据类型种类数量。',
		tone: 'warning' as const,
	},
]);

const summaryItems = computed(() => [
	{ label: '已命名词条', value: state.rows.filter((item) => item.keyName.trim()).length },
	{ label: '已配置 Tag', value: state.rows.filter((item) => item.tag.trim()).length },
	{ label: '含默认值', value: state.rows.filter((item) => item.defaultValue.trim()).length },
	{ label: '待补充词条', value: state.rows.filter((item) => !item.keyName.trim() || !item.tag.trim()).length },
]);

const openDialog = async (productId: string) => {
	state.productId = productId;
	state.rows = [];

	try {
		const response = await getProductDictionary(productId);
		state.rows = (response.data ?? []).map((item: any) => ({
			_rowId: uuidv4(),
			id: item.id ?? NIL_UUID,
			keyName: item.keyName ?? '',
			displayName: item.displayName ?? '',
			unit: item.unit ?? '',
			unitExpression: item.unitExpression ?? '',
			unitConvert: !!item.unitConvert,
			keyDesc: item.keyDesc ?? '',
			defaultValue: item.defaultValue ?? '',
			display: !!item.display,
			place0: item.place0 ?? '',
			tag: item.tag ?? '',
			dataType: item.dataType ?? '',
		}));
	}
	catch {
		state.rows = [];
	}

	state.drawer = true;
};

const closeDialog = () => {
	state.drawer = false;
};

const onAddRow = () => {
	state.rows.push({
		_rowId: uuidv4(),
		id: NIL_UUID,
		keyName: '',
		displayName: '',
		unit: '',
		unitExpression: '',
		unitConvert: false,
		keyDesc: '',
		defaultValue: '',
		display: false,
		place0: '',
		tag: '',
		dataType: '',
	});
};

const deleterow = (row: ProductDictionaryRow) => {
	state.rows = state.rows.filter((item) => item._rowId !== row._rowId);
};

const validateRows = () => {
	const invalidRow = state.rows.find((item) => !item.keyName.trim() || !item.tag.trim());
	if (invalidRow) {
		ElMessage.warning('请至少补全字段名称和 Tag 后再保存');
		return false;
	}

	return true;
};

const save = async () => {
	if (saving.value || !validateRows()) return;
	saving.value = true;

	try {
		const result = await editProductDictionary({
			productId: state.productId,
			productDictionaryData: state.rows.map((item) => ({
				id: item.id,
				keyName: item.keyName.trim(),
				displayName: item.displayName.trim(),
				unit: item.unit.trim(),
				unitExpression: item.unitExpression.trim(),
				unitConvert: item.unitConvert,
				keyDesc: item.keyDesc.trim(),
				defaultValue: item.defaultValue.trim(),
				display: item.display,
				place0: item.place0.trim(),
				tag: item.tag.trim(),
				dataType: item.dataType,
			})),
		});

		if (result.code === 10000) {
			ElMessage.success('产品字典已保存');
			state.drawer = false;
			emit('close', state.rows);
		}
		else {
			ElMessage.warning(`保存失败: ${result.msg}`);
			emit('close', state.rows);
		}
	}
	finally {
		saving.value = false;
	}
};

defineExpose({
	openDialog,
});
</script>

<style lang="scss" scoped>
:deep(.Product-dict-drawer .el-drawer__header) {
	margin-bottom: 0;
	padding-bottom: 0;
}

:deep(.Product-dict-drawer .el-drawer__body) {
	padding: var(--iotsharp-space-20);
	background: linear-gradient(180deg, #f8fbff 0%, #f3f7fc 100%);
}

.Product-dict-layout {
	display: grid;
	grid-template-columns: minmax(0, 1.85fr) var(--iotsharp-size-panel-sm);
	gap: var(--iotsharp-space-20);
}

.Product-dict-side {
	display: flex;
	flex-direction: column;
	gap: var(--iotsharp-space-20);
}

.editor-card {
	padding: var(--iotsharp-space-24);
	border-radius: var(--iotsharp-radius-panel);
	border: 1px solid rgba(226, 232, 240, 0.92);
	background:
		radial-gradient(circle at top right, rgba(59, 130, 246, 0.08), transparent 32%),
		linear-gradient(180deg, rgba(255, 255, 255, 0.98), rgba(248, 250, 252, 0.96));
	box-shadow: 0 18px 42px rgba(15, 23, 42, 0.05);
	min-width: 0;
}

.editor-card__header {
	margin-bottom: var(--iotsharp-space-16);

	h3 {
		margin: 0 0 var(--iotsharp-space-8);
		color: #123b6d;
		font-size: var(--iotsharp-font-metric);
		letter-spacing: -0.04em;
	}

	p {
		margin: 0;
		color: #64748b;
		font-size: var(--iotsharp-font-compact);
		line-height: 1.75;
	}
}

.editor-table {
	border-radius: var(--iotsharp-radius-panel);
	overflow: hidden;
}

.editor-card :deep(.el-table th.el-table__cell) {
	background: #f8fbff;
}

.editor-card :deep(.el-input__wrapper),
.editor-card :deep(.el-select__wrapper) {
	border-radius: var(--iotsharp-radius-panel);
}

.editor-tips {
	margin: 0;
	padding-left: var(--iotsharp-space-20);
	color: #475569;
	font-size: var(--iotsharp-font-compact);
	line-height: 1.8;
}

.side-summary {
	display: grid;
	gap: var(--iotsharp-gap-content);
}

.side-summary__item {
	padding: var(--iotsharp-space-16) var(--iotsharp-space-16);
	border-radius: var(--iotsharp-radius-panel);
	border: 1px solid rgba(191, 219, 254, 0.72);
	background: rgba(255, 255, 255, 0.78);
}

.side-summary__item span {
	display: block;
	color: #64748b;
	font-size: var(--iotsharp-font-label);
}

.side-summary__item strong {
	display: block;
	margin-top: var(--iotsharp-space-8);
	color: #123b6d;
	font-size: var(--iotsharp-font-subtitle);
	font-weight: 700;
}

@media (max-width: 1080px) {
	.Product-dict-layout {
		grid-template-columns: 1fr;
	}
}

@media (max-width: 767px) {
	:deep(.Product-dict-drawer) {
		width: 100% !important;
	}

	:deep(.Product-dict-drawer .el-drawer__body) {
		padding: var(--iotsharp-space-12);
	}

	.editor-card {
		padding: var(--iotsharp-panel-padding);
		border-radius: var(--iotsharp-radius-panel);
	}
}
</style>
