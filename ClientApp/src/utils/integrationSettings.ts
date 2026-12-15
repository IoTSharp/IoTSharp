import { useUserInfo } from '/@/stores/userInfo';

export const integrationSettingsPath = '/settings/integrations';

/** 管理页与配置的 API 地址均需 HTTPS，不能把登录凭据或一次性密钥放在明文链路上。 */
export function secureIntegrationOrigin() {
	return location.protocol === 'https:' && new URL(import.meta.env.VITE_API_URL || '/', location.href).protocol === 'https:';
}

/** MyInfo 将角色合并为逗号分隔的字符串。拥有多个管理员角色时以租户为准，与服务端保持一致。 */
export function integrationSettingsRole() {
	const { roles, demoResetMinutes } = useUserInfo().userInfos;
	if (demoResetMinutes || !Array.isArray(roles)) return null;
	const grants = roles.flatMap((entry) => String(entry).toLowerCase().split(',').map((role) => role.trim()));
	if (grants.includes('tenantadmin')) return 'tenant';
	if (grants.includes('customeradmin')) return 'customer';
	return null;
}
