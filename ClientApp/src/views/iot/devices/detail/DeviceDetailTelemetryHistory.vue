<template>
  <div class="telemetry-history">
    <div class="search">
      <el-form ref="formRef" :model="queryForm" label-width="120px" size="small">
        <el-form-item prop="keys" label="遥测属性" class="z-search-keys">
          <div class="z-checkbox-group">
            <el-checkbox-group v-model="queryForm.keys">
              <el-checkbox v-for="key in state.telemetryKeys" :label="key" :key="key"/>
            </el-checkbox-group>
          </div>
<!--          <el-button  type="primary" @click="backToRealtime">-->
<!--            <el-icon><ArrowLeft /></el-icon>返回实时遥测</el-button>-->
        </el-form-item>
        <el-form-item prop="datetimeRange" label="时间区间">
          <div style="width:var(--iotsharp-size-thumbnail)">
            <el-date-picker
                v-model="queryForm.datetimeRange"
                type="datetimerange"
                :shortcuts="shortcuts"
                range-separator="To"
                start-placeholder="Start date"
                end-placeholder="End date"
            />
          </div>
        </el-form-item>
        <el-form-item prop="every" label="时间间隔">
          <el-time-picker v-model="queryForm.every" placeholder="时间间隔" value-format="HH:mm:ss"/>
        </el-form-item>
        <el-form-item prop="aggregate" label="取值方式">
          <el-radio-group v-model="queryForm.aggregate">
            <el-radio-button label="None">所有值</el-radio-button>
            <el-radio-button label="Mean">平均值</el-radio-button>
            <el-radio-button label="Median">中值</el-radio-button>
            <el-radio-button label="Last">末值</el-radio-button>
            <el-radio-button label="First">首值</el-radio-button>
            <el-radio-button label="Max">最大值</el-radio-button>
            <el-radio-button label="Min">最小值</el-radio-button>
            <el-radio-button label="Sum">合计</el-radio-button>
          </el-radio-group>
        </el-form-item>
        <el-form-item class="z-search-button-area">
          <div>
            <el-button type="primary" :loading="loading" @click="search">查询</el-button>
            <el-button :disabled="loading" @click="resetForm(formRef)">重置</el-button>
          </div>
          <el-radio-group v-model="dataDisplayStatus" class="ml-12px">
            <el-radio-button label="chart">图表</el-radio-button>
            <el-radio-button label="dataTable">数据</el-radio-button>
          </el-radio-group>

        </el-form-item>
      </el-form>
    </div>
    <el-alert v-if="queryFailed" title="遥测历史查询失败，请重试" type="error" :closable="false" show-icon />
    <!--    表格数据 -->
    <div v-show="dataDisplayStatus === 'dataTable'" class="z-table">
      <el-table :data="tableData" style="width: 100%" size="small" v-loading="loading">
        <el-table-column prop="keyName" label="名称"></el-table-column>
        <el-table-column prop="value" label="值"></el-table-column>
        <el-table-column prop="dataType" label="类型"></el-table-column>
        <el-table-column prop="dateTime" label="时间" :formatter="formatColumnDataTime"></el-table-column>
      </el-table>
    </div>
    <div v-show="dataDisplayStatus === 'chart'">
      <div style="height: var(--iotsharp-size-graph)" ref="messageChartRef" v-loading="loading"></div>
    </div>
  </div>
</template>

<script setup lang="ts">
import {dateUtil, ElDateTimePickerShortcuts, formatToDateTime} from "/@/utils/dateUtil";
import {deviceApi} from "/@/api/devices";
import { ref } from "vue";
import { EChartsOption } from "echarts";
import * as echarts from "echarts";
import _ from 'lodash-es';
import { telemetryHistoryChartOptions } from "/@/views/iot/devices/detail/telemetryHistoryChartOptions";
import { createDeviceRulesCrudOptions } from "/@/views/iot/devices/detail/deviceRulesCrudOptions";
const formatColumnDataTime = (row, column, cellValue, index) => {
  return formatToDateTime(cellValue)
}
const formRef = ref()
const loading = ref(false)
const queryFailed = ref(false)
// const dataDisplayStatus = ref('dataTable')
const dataDisplayStatus = ref('chart')
const messageChartRef = ref();
let historyChart:any = null

interface IQueryForm {
  pi: number;
  ps: number;
  deviceId: string;
  keys: string | any;
  end: string | Date;
  every: string;
  begin: string | Date;
  sorter: string;
  aggregate: string;
  status: any;
  datetimeRange: Date | number | string | Array<Date>
}


const shortcuts = ElDateTimePickerShortcuts

const props = defineProps({
  deviceId: {
    type: String,
    default: ''
  },
})
const queryInitialState = {
  pi: 0,
  deviceId: props.deviceId,
  ps: 10,
  keys: [],
  every: '01:00:00',
  aggregate: 'Mean',
  begin: dateUtil().subtract(1, 'day').toISOString(),
  end: dateUtil().toISOString(),
  sorter: '',
  status: null,
  datetimeRange: []
}
const queryForm: IQueryForm = reactive({...queryInitialState })
const tableData = ref([])


const search = async () => {
  if (queryForm.keys.length === 0) {
    ElMessage.warning('请选择遥测属性')
    return
  }
  await getData()
}
const resetForm = (formEl) => {
  if (!formEl) return
  formEl.resetFields()
  queryFailed.value = false
}
// const backToRealtime = ()=>{
//   proxy.mittBus.emit('updateTelemetryPageSate', 'realtime')
//
// }
const getData = async () => {
  const params = {...queryForm}
  if (params.datetimeRange?.[0]) params.begin = params.datetimeRange[0]
  if (params.datetimeRange?.[1]) params.end = params.datetimeRange[1]
  params.keys = params.keys.join(',')
  // queryForm.every 由 el-time-picker 的 value-format="HH:mm:ss" 保证格式，直接透传即可；
  // 若拼成 '0.HH:mm:ss:000' 不是合法 TimeSpan，后端模型绑定失败会恒返回 HTTP 400。
  queryFailed.value = false
  loading.value = true
  try {
    const res = await deviceApi().getDeviceTelemetryData(props.deviceId, params)
    tableData.value = res.data
    updateChart(res.data)
  } catch {
    tableData.value = []
    updateChart([])
    queryFailed.value = true
  } finally {
    loading.value = false
  }
}
const updateChart = (rawData) => {
  let series = []
  let xAxisData = []
  series = queryForm.keys.map((key)=>{
    return {
      name: key,
      type: 'line',
      smooth: true,
      symbol: 'none',
      data: [],
      seriesLayoutBy: 'row'
    }
  })
  Object.entries(_.groupBy(rawData, 'dateTime')).forEach(([dateTime, values])=>{
    xAxisData.push(dateTime)
    for (const data of values) {
      const seriesItem = series.find((x)=>x.name === data.keyName)
      seriesItem.data.push(data.value)

    }
  })
  telemetryHistoryChartOptions.series = series
  telemetryHistoryChartOptions.xAxis.data = xAxisData
  historyChart?.setOption(telemetryHistoryChartOptions, {
    replaceMerge: ["series", "yAxis", "xAxis"],
  });
}
const initChart = (target: any, option: EChartsOption) => {
  historyChart = echarts.init(target.value);
  historyChart.setOption(option);
};
const state = reactive({
  telemetryKeys: []
})
const getTelemetryKeys = async (deviceId) => {
  const res = await deviceApi().getDeviceLatestTelemetry(deviceId);
  console.log(`%c-getTelemetryKeys@DeviceDetailTelemetryHistory:193`, 'color:white;font-size:16px;background:blue;font-weight: bold;',res)
  state.telemetryKeys = res.data.filter((x) => typeof x.value === 'number').map((c) => c.keyName);
}
watch(() => props.deviceId, async () => {
  queryFailed.value = false
  await getTelemetryKeys(props.deviceId);
  telemetryHistoryChartOptions.series = []
  telemetryHistoryChartOptions.xAxis.data = []
  historyChart.setOption(telemetryHistoryChartOptions, {
    replaceMerge: ["series", "yAxis", "xAxis"],
  });
  formRef.value.resetFields()
})

onMounted(async ()=>{
  await getTelemetryKeys(props.deviceId)
  initChart(messageChartRef, telemetryHistoryChartOptions as EChartsOption);
  window.addEventListener('resize', resizeChart)
})

const resizeChart = () => {
  historyChart?.resize()
}

onUnmounted(() => {
  window.removeEventListener('resize', resizeChart)
  historyChart?.dispose?.()
  historyChart = null
})
</script>

<style lang="scss" scoped>
.telemetry-history {
  min-height: var(--device-detail-pane-height, calc(100vh - var(--iotsharp-size-detail-offset)));
}

.z-table {
  width: 100%;
  height: calc(var(--device-detail-pane-height, calc(100vh - var(--iotsharp-size-detail-offset))) - var(--iotsharp-size-column));
  overflow: auto;
}

.z-search-button-area {
  padding-right: var(--iotsharp-space-20);

  :deep(.el-form-item__content) {
    display: flex;
    justify-content: space-between;
  }

}
.z-search-keys {
  :deep(.el-form-item__content) {
    display: flex;
    justify-content: space-between;
    flex-wrap: nowrap;
    align-items: start;
    .z-checkbox-group {

    }
  }
}
</style>
