import request from '/@/utils/request';

export interface CertificateCapability {
	profile: string;
	label: string;
	state: string;
	detail: string;
}

export interface CertificateRootSummary {
	enabled: boolean;
	initialized: boolean;
	canInitialize: boolean;
	canEnable: boolean;
	restartRequired: boolean;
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
	fingerprint?: string;
	profile: string;
	status: string;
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
	profile?: string | null;
	usedAtUtc: string;
	result: string;
}

export interface CertificateTarget {
	deviceId: string;
	deviceName: string;
	deviceType?: string;
	customerName?: string;
	tenantName?: string;
	fingerprint?: string | null;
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

export function enableCertificateTls(domain: string) {
	return request<unknown, { msg: string; data: { enabled: boolean; domain: string; restartRequired: boolean } }>({
		url: '/api/Certificates/EnableTls',
		method: 'post',
		data: { domain },
	});
}

export function getCertificateTargets(search: string) {
	return request<unknown, { data: CertificateTarget[] }>({
		url: '/api/Certificates/Targets',
		method: 'get',
		params: { search },
	});
}

export function issueDeviceCertificate(deviceId: string, profile: string, expectedFingerprint?: string | null) {
	return request<unknown, { data: CertificateRow }>({
		url: `/api/Certificates/${deviceId}/Issue`,
		method: 'post',
		data: { profile, expectedFingerprint },
	});
}

export function revokeDeviceCertificate(deviceId: string, reason: string, expectedFingerprint: string) {
	return request<unknown, { data: CertificateRow }>({
		url: `/api/Certificates/${deviceId}/Revoke`,
		method: 'post',
		data: { reason, expectedFingerprint },
	});
}
