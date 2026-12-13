import request from '/@/utils/request';

export interface DeviceHealthRow {
	id: string;
	name: string | null;
	gatewayId: string | null;
	connected: boolean | null;
	active: boolean | null;
	activeObservedAtDateTime: string | null;
	connectedObservedAtDateTime: string | null;
	lastActivityDateTime: string | null;
	lastConnectDateTime: string | null;
	lastDisconnectDateTime: string | null;
	online: boolean | null;
	onlineReason: string;
	onlineObservedAtDateTime: string | null;
	alarmSummary: { activeCount: number; unacknowledgedCount: number } | null;
}

export interface EdgeHealthRow {
	id: string;
	gatewayId: string;
	name: string | null;
	version: string | null;
	status: string | null;
	healthy: boolean | null;
	lastHeartbeatDateTime: string | null;
}

export interface HealthObservationRow {
	observationId: string;
	deviceId: string;
	semanticId: string;
	source?: { type: string; id: string } | null;
	observedAt?: string | null;
	expiresAt?: string | null;
	statusCode: string | null;
	receivedAt: string;
	quality: string;
}

interface HealthPage<T> {
	items: T[];
	totalCount: number;
}

const devicesQuery = `query DeviceHealth($offset: Int!, $name: String, $assetId: ID) {
	devices(offset: $offset, first: 20, name: $name, assetId: $assetId) {
		totalCount
		items {
			id name gatewayId connected active activeObservedAtDateTime connectedObservedAtDateTime lastActivityDateTime lastConnectDateTime lastDisconnectDateTime online onlineReason onlineObservedAtDateTime
			alarmSummary { activeCount unacknowledgedCount }
		}
	}
}`;

const edgesQuery = `query EdgeHealth($offset: Int!) {
	edgeNodes(offset: $offset, first: 20) {
		totalCount
		items { id gatewayId name version status healthy lastHeartbeatDateTime }
	}
}`;

async function readHealthPage<T>(query: string, field: string, variables: Record<string, unknown>): Promise<HealthPage<T>> {
	type QueryResult = { data?: Record<string, HealthPage<T>>; errors?: unknown[] };
	const response = await request<QueryResult, QueryResult>({
		url: '/graphql',
		method: 'post',
		data: { query, variables },
		timeout: 20000,
	});
	const page = response?.data?.[field];
	if (response?.errors?.length || !page || !Array.isArray(page.items) || !Number.isInteger(page.totalCount)) {
		throw new Error('健康快照读取失败');
	}
	return page;
}

/** 查询当前客户可见的设备、连接与活动快照及活跃告警数。 */
export function getDeviceHealth(offset: number, name: string, assetId: string) {
	return readHealthPage<DeviceHealthRow>(devicesQuery, 'devices', { offset, name: name || null, assetId: assetId || null });
}

/** 查询当前客户已登记的 EdgeNode 与最近上报状态。 */
export function getEdgeHealth(offset: number) {
	return readHealthPage<EdgeHealthRow>(edgesQuery, 'edgeNodes', { offset });
}

/** 查询受管 Edge 最近的健康探测回执，缺少源时间时由页面显示为未知。 */
export async function getHealthObservations(gatewayId: string, limit = 20): Promise<HealthObservationRow[]> {
	const normalizedGatewayId = typeof gatewayId === 'string' ? gatewayId.trim() : '';
	if (!normalizedGatewayId) throw new Error('健康观测读取失败');
	const normalizedLimit = Number.isFinite(limit) ? Math.min(Math.max(Math.trunc(limit), 1), 100) : 20;
	const response = await request<{ data?: HealthObservationRow[] }, { data?: HealthObservationRow[] }>({
		url: `/api/Edge/${normalizedGatewayId}/HealthObservations`,
		method: 'get',
		params: { limit: normalizedLimit },
		timeout: 20000,
	});
	const observations = response?.data;
	if (!Array.isArray(observations)) {
		throw new Error('健康观测读取失败');
	}
	return observations;
}
