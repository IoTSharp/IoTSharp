// 在 ClientApp 构建后运行。只使用本地静态文件与合成数据，所有请求均在隔离上下文内处理。
const { randomUUID } = require('node:crypto');
const fs = require('node:fs');
const path = require('node:path');
const { cases } = require('../../design-check.json');

// 优先使用测试环境中的 Playwright。桌面环境仅尝试 PATH 中已登记的应用运行时。
function testingBrowser() {
	try {
		return require('playwright').chromium;
	} catch (err) {
		if (err.code !== 'MODULE_NOT_FOUND') throw err;
	}
	if (process.platform === 'win32' && process.env.ProgramFiles) {
		const apps = path.join(process.env.ProgramFiles, 'WindowsApps');
		for (const bin of (process.env.PATH || '').split(path.delimiter).slice(0, 160)) {
			if (!/^OpenAI\.CodexPrimaryRuntime[\w.-]+\\dependencies\\node\\bin$/i.test(path.relative(apps, bin))) continue;
			const modulePath = path.resolve(bin, '../node_modules/playwright');
			if (fs.existsSync(path.join(modulePath, 'package.json'))) return require(modulePath).chromium;
		}
	}
	throw Error('请使用已提供 Playwright 的前端测试环境，或为本次运行指定 NODE_PATH');
}
const chromium = testingBrowser();
const root = fs.realpathSync(process.argv[2] || 'dist');
const out = path.resolve(process.argv[3] || 'test-results/design-' + Date.now());
const requested = process.argv.slice(4);
const origin = 'https://iotsharp-ui.test';
const started = Date.now();
const results = [];
const pages = {
	installer: ['/installer', '.installer-panel'],
	login: ['/login', '.account-login__submit'],
	signup: ['/signup', '.tenant-application__card'],
	landing: ['/', '.landing-hero'],
	dashboard: ['/dashboard', '.overview-metrics'],
	health: ['/iot/health/overview', '.health-panel .el-table'],
	settings: ['/settings/integrations', '.settings-page .page-header'],
};
const menu = [
	{
		vpath: '/console',
		routename: 'console',
		children: [
			{ vpath: '/dashboard', routename: 'dashboard', children: [{ vpath: '/dashboard', routename: 'dashboard', text: '运行概览' }] },
			{ vpath: '/iot/health/overview', routename: 'health', text: '设备健康与诊断' },
		],
	},
];
const devices = ['冷却水循环泵 · A 组', '北区环境采集终端', '备用电源监测模块'].map((name, i) => ({
	id: 'demo-unit-0' + (i + 1),
	name,
	connected: i !== 1,
	active: i === 0,
	online: i === 0,
	onlineReason: 'unknown',
	alarmSummary: { activeCount: i === 1 ? 1 : 0, unacknowledgedCount: 0 },
}));

async function respond(route) {
	const url = new URL(route.request().url());
	if (url.origin !== origin) return route.abort();
	const p = url.pathname;
	const ok = (data) => route.fulfill({ json: { code: 10000, data } });
	if (p === '/api/Account/MyInfo')
		return ok({ name: '现场运维', roles: 'tenantadmin', tenant: { name: '样例项目' }, customer: { name: '北区站点' } });
	if (p === '/api/Menu/GetProfile') return ok({ menu });
	if (p === '/api/Installer/Instance') return ok({ installed: true });
	if (p === '/api/personal-center/inbox/unread-count') return ok({ unreadCount: 0 });
	if (p === '/api/personal-center/inbox') return ok({ items: [], total: 0 });
	if (p === '/api/IntegrationApplications') return ok({ applications: [], audit: [] });
	if (p === '/api/home/kanban')
		return ok({
			deviceCount: 128,
			onlineDeviceCount: 123,
			onlineDeviceCountSource: 'database',
			onlineDeviceCountFreshness: 'fresh',
			productCount: 12,
			rulesCount: 16,
			alarmsCount: 2,
			eventCount: 735,
		});
	if (p === '/api/healthChecks') return route.fulfill({ json: [{ entries: { Database: { status: 'Healthy' }, EventBus: { status: 'Healthy' } } }] });
	if (p === '/api/DashBoard/Trend') return ok({ range: '24h', bucketMinutes: 60, state: 'empty', points: [] });
	if (p === '/graphql')
		return route.fulfill({ json: { data: { devices: { totalCount: devices.length, items: devices }, edgeNodes: { totalCount: 0, items: [] } } } });
	if (p.startsWith('/api/')) return ok({});
	const file = path.resolve(root, '.' + (p === '/' ? '/index.html' : p));
	if (!file.startsWith(root + path.sep) || !fs.existsSync(file)) return route.abort();
	return route.fulfill({ path: file });
}

function measure({ view, width, theme, drawer }) {
	const failures = [],
		facts = {};
	const test = (ok, msg) => {
		if (!ok) failures.push(msg);
	};
	const q = (sel) => document.querySelector(sel);
	const box = (sel) => q(sel).getBoundingClientRect();
	const root = document.documentElement;
	facts.theme = root.dataset.uiTheme;
	test(facts.theme === theme, 'theme');
	test(innerWidth === width, 'viewport');
	test(!!getComputedStyle(root).getPropertyValue('--iotsharp-page-title'), 'token entry not loaded');
	test(document.querySelectorAll('h1').length === 1, 'heading');
	facts.overflow = [];
	for (const el of Array.from(
		document.querySelectorAll(
			'html,body,#app,.iotsharp-main__body,.iotsharp-main__content,.ops-dashboard,.overview-bar,.layout-shell-topbar,.health-panel,.health-filters,.auth-page,.auth-panel,.auth-shell,.settings-page,.tenant-application,.landing-page,.installer-panel,.installer-shell'
		)
	).slice(0, 40)) {
		if (el.scrollWidth > el.clientWidth + 1) facts.overflow.push((el.className || el.nodeName) + '+' + (el.scrollWidth - el.clientWidth));
	}
	test(!facts.overflow.length, 'horizontal overflow');
	if (view === 'installer') {
		facts.actionBottom = Math.round(box('.installer-status__action').bottom);
		test(facts.actionBottom <= innerHeight + 1, 'installer action below fold');
		test(box('.installer-status__link').height >= (width <= 1000 ? 44 : 40), 'installer secondary size');
	}
	if (view === 'login') {
		const btn = box('.account-login__submit');
		facts.submitBottom = Math.round(btn.bottom);
		test(btn.y >= 0 && btn.bottom <= innerHeight + 1, 'submit below fold');
		test(Math.abs(box('.auth-panel__header').left - btn.left) <= 1, 'form alignment');
		test(btn.height >= (width < 768 ? 44 : 40), 'submit height');
	}
	if (view === 'dashboard' || view === 'health') {
		const page = box(view === 'dashboard' ? '.overview-bar' : '.console-page-shell__header');
		const frame = box('.iotsharp-main__body');
		const gutter = page.left - frame.left;
		facts.gutter = gutter;
		test(Math.abs(gutter - (width < 768 ? 12 : width <= 1000 ? 16 : 24)) <= 1, 'page gutter');
		test(Math.abs(frame.right - page.right - gutter) <= 1, 'unbalanced page');
		test(Boolean(q('.layout-aside')) === (width > 1000 || drawer), 'navigation mode');
		const nav = box('.layout-shell-topbar__toggle');
		const title = q('.layout-shell-topbar__title');
		if (title.clientWidth) test(title.scrollWidth <= title.clientWidth + 1, 'clipped topbar title');
		test(Math.abs(nav.left - page.left) <= 1, 'header alignment');
		test(Math.min(nav.width, nav.height) >= (width <= 1000 ? 44 : 36), 'toggle size');
		if (view === 'dashboard') {
			facts.columns = getComputedStyle(q('.overview-metrics')).gridTemplateColumns.split(' ').length;
			test(facts.columns === (width < 768 ? 2 : width <= 1160 ? 3 : 6), 'metric columns');
			const factsBox = q('.panel-facts');
			if (factsBox)
				test(
					[...factsBox.children].every((item) => item.clientHeight <= 36),
					'wrapped metric label'
				);
			const deviceMetric = q('.overview-metric dd');
			test(deviceMetric?.querySelector('number-flow-vue')?.getAttribute('aria-label') === '设备总数 128', 'dashboard fixture');
			test(Math.abs(box('.dashboard-spotlight').left - page.left) <= 1, 'panel alignment');
			if (width >= 768 && width <= 1160) {
				const activity = box('.status-card');
				const health = box('.status-card--health');
				const signal = box('.signal-card');
				facts.statusRowOffset = Math.round(Math.abs(activity.top - health.top));
				test(facts.statusRowOffset <= 1 && health.left > activity.right, 'unfilled status row');
				test(signal.top >= activity.bottom && Math.abs(signal.width - page.width) <= 1, 'signal row span');
			}
		}
		if (view === 'health') {
			test(!q('.health-error') && q('.health-panel').textContent.includes('冷却水循环泵'), 'health fixture');
			test(Math.abs(box('.health-panel').left - page.left) <= 1, 'table alignment');
		}
	}
	return { facts, failures };
}

async function capture(browser, spec) {
	const { id, view, width, theme = 'deep-sea', height = width < 768 ? 844 : 900 } = spec;
	const context = await browser.newContext({
		viewport: { width, height },
		isMobile: width < 768,
		hasTouch: width < 768,
		locale: 'zh-CN',
		reducedMotion: 'reduce',
		serviceWorkers: 'block',
	});
	const result = { id, view, width, height, theme, failures: [] };
	try {
		await context.route('**/*', respond);
		if (['dashboard', 'health', 'settings'].includes(view)) await context.addCookies([{ name: 'token', value: randomUUID(), url: origin }]);
		await context.addInitScript((value) => localStorage.setItem('iotsharp-ui-theme', value), theme);
		const page = await context.newPage();
		page.setDefaultTimeout(6000);
		let errors = 0;
		page.on('pageerror', () => errors++);
		const [route, ready] = pages[view];
		await page.goto(origin + '/#' + route, { waitUntil: 'domcontentloaded', timeout: 12000 });
		await page.locator(ready).first().waitFor({ state: 'visible' });
		await page.waitForLoadState('networkidle');
		await page.evaluate(() => document.fonts.ready);
		// 不保留登录页的预填账号。测试不提交表单。
		if (view === 'login') await page.locator('input[autocomplete="username"]').fill('');
		if (spec.scroll) await page.locator(spec.scroll).first().scrollIntoViewIfNeeded();
		if (spec.open) await page.locator(spec.open).first().click();
		if (spec.visible) await page.locator(spec.visible).first().waitFor({ state: 'visible' });
		await page.waitForTimeout(350);
		Object.assign(result, await page.evaluate(measure, { view, width, theme, drawer: spec.id === 'drawer-390' }));
		if (errors) result.failures.push('page errors ' + errors);
		result.file = id + '.png';
		await page.screenshot({ path: path.join(out, result.file), animations: 'disabled' });
	} catch (e) {
		result.failures.push('render ' + e.name + ' ' + e.message.split('\n')[0].slice(0, 96));
	} finally {
		await context.close();
	}
	results.push(result);
	console.log(id, result.failures.length ? 'FAIL ' + result.failures.join(', ') : 'PASS', JSON.stringify(result.facts));
}

async function run() {
	const plan = cases.filter((c) => !requested.length || requested.includes(c.id));
	if (
		!plan.length ||
		plan.length > 36 ||
		new Set(plan.map((c) => c.id)).size !== plan.length ||
		requested.some((id) => !plan.some((c) => c.id === id)) ||
		plan.some((c) => !/^[a-z0-9-]{1,60}$/.test(c.id) || !pages[c.view])
	)
		throw Error('Invalid case selection');
	fs.mkdirSync(path.dirname(out), { recursive: true });
	fs.mkdirSync(out, { recursive: false });
	console.log(JSON.stringify({ pid: process.pid, parent: process.ppid, start: new Date(started).toISOString(), command: process.argv }));
	const browser = await chromium.launch({
		headless: true,
		channel: process.env.PW_CHANNEL || (process.platform === 'win32' ? 'msedge' : undefined),
		timeout: 12000,
	});
	const stop = () => browser.close().catch(() => {});
	process.once('SIGINT', stop);
	process.once('SIGTERM', stop);
	const timer = setTimeout(stop, 140000);
	try {
		for (const spec of plan) {
			if (Date.now() - started > 135000 || !browser.isConnected()) throw Error('Visual test deadline');
			await capture(browser, spec);
		}
	} finally {
		clearTimeout(timer);
		const version = browser.version();
		await browser.close();
		const passed = results.length === plan.length && results.every((r) => r.file && !r.failures.length);
		fs.writeFileSync(path.join(out, 'report.json'), JSON.stringify({ version, synthetic: true, passed, visualReview: 'REQUIRED', results }, null, 2));
		if (!passed) process.exitCode = 1;
	}
}
run().catch((e) => {
	console.error(e.message);
	process.exitCode = 2;
});
