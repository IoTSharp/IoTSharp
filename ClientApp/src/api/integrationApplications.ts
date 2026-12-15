import request from '/@/utils/request';

export interface IntegrationApplication {
	clientId: string;
	name: string;
	scope: string;
	enabled: boolean;
	createdAtUtc: string;
	rotatedAtUtc?: string | null;
	disabledAtUtc?: string | null;
}

export interface IntegrationSettings {
	applications: IntegrationApplication[];
	audit: {
		clientId: string;
		action: string;
		occurredAtUtc: string;
		actorId: string;
	}[];
}

export interface IssuedCredential {
	clientId: string;
	clientSecret: string;
}

type Result<T> = { data: T };
const base = '/api/IntegrationApplications';

export async function getIntegrationSettings() {
	const { data } = await request.get<unknown, Result<IntegrationSettings>>(base);
	if (!Array.isArray(data?.applications) || !Array.isArray(data?.audit)) throw new Error('Invalid application list');
	return data;
}

export async function createApplication(name: string) {
	const { data } = await request.post<unknown, Result<IssuedCredential>>(base, { name });
	return data;
}

export async function rotateApplicationKey(clientId: string) {
	const { data } = await request.post<unknown, Result<IssuedCredential>>(`${base}/${encodeURIComponent(clientId)}/rotate`);
	return data;
}

export async function disableApplication(clientId: string) {
	const { data } = await request.post<unknown, Result<boolean>>(`${base}/${encodeURIComponent(clientId)}/disable`);
	if (data !== true) throw new Error('Disable was not confirmed');
}
