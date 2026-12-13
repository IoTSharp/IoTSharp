import request from '/@/utils/request';

export interface CertificateCapability {
	profile: string;
	label: string;
	state: 'ready' | 'planned' | string;
	detail: string;
}

export interface CertificateRootSummary {
	enabled: boolean;
	initialized: boolean;
	domain?: string;
	subject?: string;
	issuer?: string;
	thumbprint?: string;
	validFromUtc?: string;
	validToUtc?: string;
	signatureAlgorithm?: string;
	keyAlgorithm?: string;
	supports: CertificateCapability[];
}

export interface CertificateRow {
	identityId: string;
	deviceId: string;
	deviceName: string;
	deviceType?: string;
	customerName?: string;
	tenantName?: string;
	fingerprint: string;
	profile: string;
	status: 'active' | 'revoked' | string;
	issuedAtUtc?: string;
	notAfterUtc?: string;
	revokedAtUtc?: string;
	revocationReason?: string;
	lastUsedAtUtc?: string;
}

export interface CertificateRecentUse {
	deviceId: string;
	deviceName: string;
	fingerprint: string;
	profile: string;
	usedAtUtc: string;
	result: string;
}

export interface CertificateOverview {
	root: CertificateRootSummary;
	canManage: boolean;
	scopeLabel: string;
	total: number;
	active: number;
	revoked: number;
	expiringSoon: number;
	rows: CertificateRow[];
	recentUses: CertificateRecentUse[];
}

export function getCertificateOverview(params: { offset?: number; limit?: number; status?: string; profile?: string; search?: string } = {}) {
	return request<unknown, { data: CertificateOverview }>({
		url: '/api/Certificates/Overview',
		method: 'get',
		params,
	});
}

export function initializeCertificateRoot() {
	return request({
		url: '/api/Certificates/InitializeRoot',
		method: 'post',
	});
}

export function issueDeviceCertificate(deviceId: string, profile = 'x509-rsa') {
	return request<unknown, { data: CertificateRow }>({
		url: `/api/Certificates/${deviceId}/Issue`,
		method: 'post',
		data: { profile },
	});
}

export function revokeDeviceCertificate(deviceId: string, reason: string) {
	return request<unknown, { data: CertificateRow }>({
		url: `/api/Certificates/${deviceId}/Revoke`,
		method: 'post',
		data: { reason },
	});
}
