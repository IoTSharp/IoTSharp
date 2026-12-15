// 在 ClientApp 完成 Vite 构建后执行 node tests/integration-applications.cjs [dist 路径]。
// 测试环境提供 playwright 和本机 Chrome。所有请求均由本地合成数据或本次构建的静态资源应答。
const { chromium } = require('playwright');
const { randomUUID } = require('node:crypto');
const assert = require('node:assert/strict');
const path = require('node:path');
const root = path.resolve(process.argv[2] || 'dist');
const origin = 'https://integration-ui.test';
const settingsPath = '/#/settings/integrations';
const api = '/api/IntegrationApplications';

async function verify(browser, roles, demo, label, mobile = false, http = false) {
	const context = await browser.newContext({ serviceWorkers: 'block', viewport: { width: mobile ? 390 : 1366, height: 840 } });
	try {
		const target = http ? origin.replace('https:', 'http:') : origin;
		await context.addCookies([{ name: 'token', value: randomUUID(), url: target }]);
		const page = await context.newPage();
		page.setDefaultTimeout(6500);
		let gets = 0;
		let postCount = 0;
		let issued = '';
		const clientId = randomUUID();
		const settings = { applications: [], audit: [] };
		let badRequest = false;
		const profile = { name: 'Admin', roles, tenant: { name: 'Sample Tenant' }, customer: { name: 'Sample Customer' }, demoResetMinutes: demo ? 30 : null };
		const menu = [{ vpath: '/console', routename: 'console', children: [{ vpath: '/dashboard', routename: 'dashboard', children: [
			{ vpath: '/dashboard', routename: 'dashboard', text: 'Dashboard' }
		] }] }];
		await context.route('**/*', async (route) => {
			const request = route.request();
			const url = new URL(request.url());
			if (url.origin !== target) return route.abort();
			const endpoint = url.pathname;
			if (http && endpoint.startsWith('/api/')) badRequest = true;
			const respond = (data) => route.fulfill({ json: { code: 10000, data } });
			if (endpoint === '/api/Account/MyInfo') return respond(profile);
			if (endpoint === '/api/Menu/GetProfile') return respond({ menu });
			if (endpoint === '/api/Installer/Instance') return respond({ installed: true });
			if (endpoint === '/api/personal-center/inbox/unread-count') return respond({ unreadCount: 0 });
			if (endpoint === '/api/personal-center/inbox') return respond({ items: [], total: 0, unreadCount: 0 });
			if (endpoint === api && request.method() === 'GET') {
				gets++;
				return respond(settings);
			}
			if (endpoint.startsWith(api) && request.method() === 'POST') {
				postCount++;
				const action = endpoint === api ? 'create' : endpoint.split('/').pop();
				const now = new Date().toISOString();
				if (action === 'create') {
					if (request.postData() !== JSON.stringify({ name: 'LaneBoss' })) badRequest = true;
					settings.applications.push({ clientId, scope: 'device.latest.read', name: 'LaneBoss', enabled: true, createdAtUtc: now });
				} else if (endpoint === api + '/' + clientId + '/rotate') {
					settings.applications[0].rotatedAtUtc = now;
				} else if (endpoint === api + '/' + clientId + '/disable') {
					settings.applications[0].enabled = false;
					settings.applications[0].disabledAtUtc = now;
				} else {
					badRequest = true;
					return route.abort();
				}
				settings.audit.unshift({ clientId, occurredAtUtc: now, action, actorId: 'admin' });
				if (action === 'disable') return respond(true);
				issued = randomUUID();
				return respond({ clientId, clientSecret: issued });
			}
			if (endpoint.startsWith('/api/')) return respond({});
			const asset = path.resolve(root, '.' + (endpoint === '/' ? '/index.html' : endpoint));
			if (!asset.startsWith(root + path.sep)) return route.abort();
			return route.fulfill({ path: asset });
		});
		await page.goto(target + settingsPath);
		if (http) {
			await page.getByText(/请通过 HTTPS/).waitFor();
			assert.equal(badRequest, false);
			return;
		}
		if (!label) {
			await page.waitForURL('**/#/401');
			assert.equal(gets, 0);
			assert.equal(await page.locator('.layout-aside__account a[href="#/settings/integrations"]').count(), 0);
			return;
		}
		const settingsPage = page.locator('.settings-page');
		await settingsPage.locator('h1').filter({ hasText: label }).waitFor();
		if (!mobile) {
			const account = page.locator('.layout-aside__account:visible a');
			assert.deepEqual(await account.allTextContents(), [label, '个人中心', '信箱']);
		}
		const button = (scope, name) => scope.getByRole('button', { name, exact: true });
		const dialog = page.getByRole('dialog');
		const secret = page.locator('.issued-secret');
		async function dismissSecret() {
			await secret.waitFor();
			assert.ok(issued && await secret.textContent() === issued);
			assert.equal(await page.evaluate((value) => [localStorage, sessionStorage].some(s => JSON.stringify(s).includes(value)), issued), false);
			await button(dialog, '已安全保存，关闭').click();
			await secret.waitFor({ state: 'detached' });
			assert.equal((await page.locator('body').textContent()).includes(issued), false);
		}
		await button(settingsPage, '创建应用').click();
		await dialog.locator('input').fill('   ');
		assert.equal(await button(dialog, '创建应用').isEnabled(), false);
		await dialog.locator('input').fill(' LaneBoss ');
		await button(dialog, '创建应用').click();
		await dismissSecret();
		await button(settingsPage, '轮换密钥').click();
		await button(dialog, '取消').click();
		assert.equal(postCount, 1);
		await button(settingsPage, '轮换密钥').click();
		await button(dialog, '轮换密钥').click();
		await dismissSecret();
		await button(settingsPage, '禁用应用').click();
		await button(dialog, '禁用应用').click();
		await settingsPage.getByText('已禁用', { exact: true }).waitFor();
		assert.equal(await settingsPage.locator('tbody tr').count(), 3);
		assert.equal(await button(settingsPage, '轮换密钥').count(), 0);
		assert.equal(await secret.count(), 0);
		assert.equal(postCount, 3);
		assert.equal(gets, 4);
		assert.equal(badRequest, false);
		assert.equal(await settingsPage.evaluate(el => el.scrollWidth > el.clientWidth + 1), false);
	} finally {
		await context.close();
	}
}

async function run() {
	const browser = await chromium.launch({ channel: 'chrome', headless: true, timeout: 12000 });
	const timeout = setTimeout(() => browser.close(), 60000);
	try {
		await verify(browser, 'normaluser,customeradmin,tenantadmin', false, '租户设置');
		process.stdout.write('tenant lifecycle and navigation OK\n');
		if (process.argv[3] === '--smoke') return;
		await verify(browser, 'CustomerAdmin,normaluser', false, '客户设置', true);
		process.stdout.write('customer mobile lifecycle OK\n');
		await verify(browser, 'normaluser,other_tenantadmin', false, null);
		await verify(browser, 'normaluser,tenantadmin', true, null);
		process.stdout.write('unauthorized and online-demo guards OK\n');
		await verify(browser, 'normaluser,tenantadmin', false, null, false, true);
		process.stdout.write('HTTP blocked before any API call OK\n');
	} finally {
		clearTimeout(timeout);
		await browser.close();
	}
}

run().catch(error => {
	// 浏览器错误可能附带 DOM 快照，仅回传断言位置。
	process.stderr.write(error.name + ' ' + error.stack.split('\n').find(line => line.includes('integration-applications.cjs:')) + '\n');
	process.exitCode = 1;
});
