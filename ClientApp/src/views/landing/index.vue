<template>
	<div class="landing-page">
		<div class="landing-page__grid" aria-hidden="true"></div>

		<header class="landing-header">
			<div class="landing-header__inner">
				<RouterLink class="landing-brand" to="/" aria-label="IoTSharp 首页">
					<img class="landing-brand__logo" :src="`${baseUrl}logo_dark.svg`" alt="IoTSharp" />
					<span class="landing-brand__descriptor">CONTROL PLANE</span>
				</RouterLink>

				<nav class="landing-nav" aria-label="首页导航">
					<template v-for="item in landingConfig.topNav" :key="item.href">
						<RouterLink v-if="item.href.startsWith('#')" :to="{ path: '/', hash: item.href }" @click="scrollToCurrentSection(item.href)">{{ item.label }}</RouterLink>
						<a v-else :href="item.href">{{ item.label }}</a>
					</template>
				</nav>

				<div class="landing-header__actions">
					<span v-if="landingConfig.demoMode" class="demo-chip"><span class="demo-chip__dot"></span>在线演示</span>
					<ThemePicker />
					<RouterLink class="header-login" to="/login">登录</RouterLink>
				</div>
			</div>
		</header>

		<main>
			<section class="landing-hero" aria-labelledby="hero-title">
				<div class="landing-hero__copy">
					<div class="section-kicker"><span>01</span> OPEN INDUSTRIAL CONTROL PLANE</div>
					<h1 id="hero-title">让现场数据，<em>变成可执行的运行证据。</em></h1>
					<p class="landing-hero__lead">IoTSharp 把设备接入、实时规则、边缘运行和受控发布放进一个清晰的控制平面，帮助团队从一次接入走到持续运营。</p>
					<div class="landing-hero__actions">
						<RouterLink class="button button--primary" :to="isInstalled ? '/login' : '/installer'">{{ isInstalled ? '进入控制台' : '开始初始化' }} <el-icon><TopRight /></el-icon></RouterLink>
						<RouterLink class="button button--quiet" :to="{ path: '/', hash: '#capabilities' }" @click="scrollToCurrentSection('#capabilities')">浏览平台能力</RouterLink>
					</div>
					<div class="hero-proof">
						<span><el-icon><CircleCheckFilled /></el-icon> 开源 Apache 2.0</span>
						<span><el-icon><CircleCheckFilled /></el-icon> 多租户与权限边界</span>
						<span><el-icon><CircleCheckFilled /></el-icon> 可自托管部署</span>
					</div>
				</div>

				<figure class="hero-persona" aria-label="IoTSharp 现场讲解员在技术工作台展示数据链路">
					<img class="hero-persona__image" :src="`${baseUrl}illustrations/sonnetdb-field-guide-hero.jpg`" alt="现场讲解员在技术工作台前展示数据链路和对象模型" />
					<figcaption class="hero-persona__caption">
						<span>IOTSHARP FIELD GUIDE / 01</span>
						<strong>把数据链路，讲成可执行的运行证据。</strong>
						<small>品牌人物主题示意图 · 不是实时监控截图</small>
					</figcaption>
				</figure>
			</section>

			<section class="signal-strip" aria-label="平台摘要"><div><strong>01</strong><span>统一控制平面</span></div><div><strong>04</strong><span>协议与运行边界</span></div><div><strong>∞</strong><span>从设备到业务现场</span></div><div class="signal-strip__note">为真实生产场景保留清晰的模型、权限和证据。</div></section>

			<section id="guide" class="landing-section guide-section" aria-labelledby="guide-title" tabindex="-1">
				<div class="guide-stage" aria-label="IoTSharp 现场讲解者与控制平面关系示意">
					<div class="guide-stage__signal guide-stage__signal--top"><span></span> FIELD GUIDE / 01</div>
					<img class="guide-stage__portrait" :src="`${baseUrl}illustrations/sonnetdb-field-guide-stage.jpg`" alt="现场讲解员在服务器工作台前展示设备、边缘和发布链路" />
					<div class="guide-stage__panel">
						<span>CONTROL PLANE / EXPLAINED</span>
						<strong>把现场讲清楚，才能把运行做稳。</strong>
						<small>Product · Device · Gateway · EdgeNode</small>
					</div>
				</div>
				<div class="section-intro guide-section__copy">
					<div class="section-kicker"><span>02</span> IOTSHARP FIELD GUIDE</div>
					<h2 id="guide-title">有人带你看懂现场，<br /><em>每一步都更值得信任。</em></h2>
					<p>IoTSharp 不是把设备、规则和发布堆在一起。我们用一套清晰的控制平面，把 Product、Device、Asset、Gateway 和 EdgeNode 的边界讲明白，再把每一次采集、执行和发布留下可追溯的证据。</p>
					<div class="guide-section__facts">
						<div><strong>01</strong><span>先理解对象，再进入操作</span></div>
						<div><strong>02</strong><span>先看到状态，再决定下一步</span></div>
						<div><strong>03</strong><span>先保留证据，再推进变更</span></div>
					</div>
				</div>
			</section>

			<section id="capabilities" class="landing-section capabilities-section" aria-labelledby="capabilities-title" tabindex="-1">
				<div class="section-intro"><div class="section-kicker"><span>02</span> ONE PLATFORM, CLEAR BOUNDARIES</div><h2 id="capabilities-title">从接入到运营，<br /><em>每一层都有自己的语言。</em></h2><p>Product 定义能力，Device 代表运行实例，Asset 对应业务现场，Gateway 与 EdgeNode 负责把现场带回控制平面。</p></div>
				<div class="capability-grid"><article v-for="(item, index) in capabilities" :key="item.title" class="capability-card" :class="`capability-card--${index + 1}`"><div class="capability-card__top"><span>0{{ index + 1 }}</span><el-icon><component :is="item.icon" /></el-icon></div><h3>{{ item.title }}</h3><p>{{ item.description }}</p><ul><li v-for="point in item.points" :key="point"><span></span>{{ point }}</li></ul><RouterLink class="card-link" :to="{ path: '/', hash: '#edge' }" @click="scrollToCurrentSection('#edge')">查看这层如何协作 <el-icon><TopRight /></el-icon></RouterLink></article></div>
			</section>

			<section id="edge" class="landing-section edge-section" aria-labelledby="edge-title" tabindex="-1">
				<div class="edge-diagram" aria-hidden="true"><div class="diagram-orbit diagram-orbit--one"></div><div class="diagram-orbit diagram-orbit--two"></div><div class="diagram-lines"><span></span><span></span><span></span><span></span></div><div class="diagram-core"><span>IS</span><small>control<br />plane</small></div><div class="diagram-node diagram-node--a"><span>01</span><strong>Device</strong><small>runtime state</small></div><div class="diagram-node diagram-node--b"><span>02</span><strong>Gateway</strong><small>southbound</small></div><div class="diagram-node diagram-node--c"><span>03</span><strong>EdgeNode</strong><small>managed runtime</small></div><div class="diagram-node diagram-node--d"><span>04</span><strong>Asset</strong><small>business scope</small></div></div>
				<div class="section-intro edge-section__copy"><div class="section-kicker"><span>03</span> COLLECTION & EDGE</div><h2 id="edge-title">把复杂的现场，<br /><em>收敛成可观察的链路。</em></h2><p>从协议连接、测点采样到映射和转换，Collection Template 保留配置意图。Gateway 和 EdgeNode 把任务接收、心跳、能力上报和诊断结果带回平台。</p><div class="edge-facts"><div><strong>MQTT</strong><span>HTTP · CoAP · OPC UA · Modbus</span></div><div><strong>Edge-ready</strong><span>心跳 · 能力 · 任务 · 回执</span></div></div></div>
			</section>

			<section id="release" class="landing-section release-section" aria-labelledby="release-title" tabindex="-1">
				<div class="section-intro"><div class="section-kicker"><span>04</span> RELEASE & OPERATIONS</div><h2 id="release-title">让变更有路径，<br /><em>让回滚有证据。</em></h2><p>发布中心承接配置、软件和固件任务，让灰度、确认、失败恢复和回滚在长期运行的现场拥有明确的闭环。</p><RouterLink class="text-link" :to="{ path: '/', hash: '#ecosystem' }" @click="scrollToCurrentSection('#ecosystem')">了解开源产品矩阵 <el-icon><TopRight /></el-icon></RouterLink></div>
				<div class="release-board"><div class="release-board__head"><span>RELEASE CENTER / EDGE-06</span><span class="release-board__status"><i></i> OBSERVING</span></div><div class="release-board__timeline"><div class="timeline-item timeline-item--done"><span class="timeline-marker"><el-icon><CircleCheckFilled /></el-icon></span><div><strong>配置版本 v24</strong><small>已生成 · sha256 8f1c…a2d0</small></div><b>09:42</b></div><div class="timeline-item timeline-item--done"><span class="timeline-marker"><el-icon><CircleCheckFilled /></el-icon></span><div><strong>灰度目标 Edge-06</strong><small>已接收 · 3 / 3 tasks acknowledged</small></div><b>09:44</b></div><div class="timeline-item timeline-item--active"><span class="timeline-marker"><i></i></span><div><strong>观察窗口</strong><small>遥测稳定 · 规则链无异常</small></div><b>现在</b></div><div class="timeline-item"><span class="timeline-marker"><i></i></span><div><strong>全量确认</strong><small>等待操作员确认</small></div><b>—</b></div></div><div class="release-board__footer"><span><el-icon><DocumentChecked /></el-icon> 可审计</span><span><el-icon><SwitchButton /></el-icon> 可回滚</span><span><el-icon><Monitor /></el-icon> 可观察</span></div></div>
			</section>

			<section v-if="landingConfig.demoMode" class="demo-section" aria-labelledby="demo-title">
				<div class="demo-section__copy">
					<div class="section-kicker section-kicker--light"><span>LIVE</span> ONLINE DEMO</div>
					<h2 id="demo-title">在真实控制台里，<br />看见一条完整的现场链路。</h2>
					<p>进入在线演示，体验设备、资产、规则链、边缘任务和发布中心的协作。注册后可在自己的租户中保留接入数据。</p>
					<div class="demo-section__actions">
						<RouterLink class="button button--light" to="/login">打开在线演示 <el-icon><TopRight /></el-icon></RouterLink>
						<RouterLink class="button button--quiet" to="/signup">注册账号</RouterLink>
					</div>
				</div>
				<div class="demo-credentials">
					<div class="demo-credentials__header">
						<span class="demo-credentials__lock"><el-icon><Connection /></el-icon></span>
						<div><small>SHARED DEMO ACCOUNT</small><strong>演示账号</strong></div>
						<span class="demo-credentials__live"><i></i> 可用</span>
					</div>
					<div class="credential-row"><span>账号</span><code>{{ landingConfig.demoAccount.username }}</code></div>
					<div class="credential-row"><span>密码</span><code>{{ landingConfig.demoAccount.password }}</code></div>
					<p>{{ landingConfig.demoAccount.resetNote }}</p>
				</div>
			</section>

			<section id="ecosystem" class="landing-section ecosystem-section" aria-labelledby="ecosystem-title" tabindex="-1"><div class="section-intro ecosystem-section__heading"><div class="section-kicker"><span>05</span> OPEN SOURCE ECOSYSTEM</div><h2 id="ecosystem-title">一套控制平面，<br /><em>连接一组开源产品。</em></h2><p>IoTSharp 负责平台控制面，边缘、嵌入式、数据底座和本地 AI 各自保持清晰边界，按需组合。</p></div><div class="ecosystem-grid"><a v-for="(item, index) in landingConfig.ecosystem" :key="item.name" class="ecosystem-card" :class="`ecosystem-card--${index + 1}`" :href="item.href" target="_blank" rel="noreferrer"><div class="ecosystem-card__top"><span>{{ item.tag }}</span><el-icon><TopRight /></el-icon></div><strong>{{ item.name }}</strong><p>{{ item.description }}</p></a></div></section>
		</main>

		<footer class="landing-footer"><div class="landing-footer__main"><div class="landing-footer__brand"><img class="landing-brand__logo" :src="`${baseUrl}logo_dark.svg`" alt="IoTSharp" /><p>Open industrial IoT control plane<br />for the real world.</p></div><nav class="landing-footer__nav" aria-label="首页底部导航"><a v-for="item in landingConfig.footerNav" :key="item.href" :href="item.href" target="_blank" rel="noreferrer">{{ item.label }} <el-icon><TopRight /></el-icon></a></nav><div class="landing-footer__meta"><span>IoTSharp {{ versionText }}</span><span>Apache-2.0</span><span>Built for operations</span></div></div><div class="landing-footer__bottom"><span>© {{ new Date().getFullYear() }} IoTSharp Authors</span><span>Device · Asset · Gateway · EdgeNode · RuleChain · Release</span></div></footer>
	</div>
</template>

<script setup lang="ts">
import { computed, onMounted, ref, watch } from 'vue';
import { RouterLink, useRoute } from 'vue-router';
import { CircleCheckFilled, Connection, Cpu, DataLine, DocumentChecked, Monitor, SwitchButton, TopRight } from '@element-plus/icons-vue';
import ThemePicker from '/@/components/theme/ThemePicker.vue';
import { useAppInfo } from '/@/stores/appInfo';

interface LandingLink { label: string; href: string; }
interface DemoAccount { username: string; password: string; resetNote: string; }
interface EcosystemItem { name: string; tag: string; description: string; href: string; }
interface LandingConfig { demoMode: boolean; demoAccount: DemoAccount; topNav: LandingLink[]; footerNav: LandingLink[]; ecosystem: EcosystemItem[]; }

const defaultLandingConfig: LandingConfig = {
	demoMode: false,
	demoAccount: { username: 'demo@example.com', password: '••••••••', resetNote: '演示账号信息由部署配置提供。' },
	topNav: [{ label: '平台能力', href: '#capabilities' }, { label: '采集与边缘', href: '#edge' }, { label: '发布中心', href: '#release' }, { label: '开源生态', href: '#ecosystem' }],
	footerNav: [],
	ecosystem: [],
};

const landingConfig = ref<LandingConfig>(defaultLandingConfig);
const route = useRoute();
const baseUrl = import.meta.env.BASE_URL;
const storesAppInfo = useAppInfo();
const isInstalled = computed(() => Boolean(storesAppInfo.appInfo.installed));
const versionText = computed(() => storesAppInfo.appInfo.version || __IOTSHARP_VERSION__);
const capabilities = [
	{ title: '接入与采集', description: '把不同协议和现场设备收敛到统一的数据与身份模型。', points: ['Product / Device / Asset', 'Gateway 与 EdgeNode', 'Collection Template'], icon: Connection },
	{ title: '实时规则', description: '在数据抵达的时刻完成转换、告警、通知和业务动作。', points: ['遥测与属性', 'RuleChain 与模拟', '追踪、审计与回放'], icon: DataLine },
	{ title: '运维与发布', description: '让配置、软件和固件发布拥有清晰的目标、状态和回执。', points: ['版本与灰度', '任务确认与失败恢复', '观察窗口与回滚'], icon: Cpu },
];

const loadLandingConfig = async () => {
	try {
		const response = await fetch(`${import.meta.env.BASE_URL}landing.config.json`, { cache: 'no-store' });
		if (!response.ok) return;
		const incoming = (await response.json()) as Partial<LandingConfig>;
		landingConfig.value = { ...defaultLandingConfig, ...incoming, demoAccount: { ...defaultLandingConfig.demoAccount, ...(incoming.demoAccount ?? {}) }, topNav: incoming.topNav?.length ? incoming.topNav : defaultLandingConfig.topNav, footerNav: incoming.footerNav ?? defaultLandingConfig.footerNav, ecosystem: incoming.ecosystem ?? defaultLandingConfig.ecosystem };
	} catch {
		// 静态配置不可用时继续使用内置默认值，首页入口仍然可用。
	}
};

function scrollToSection(hash: string) {
	if (!hash) return;
	const section = document.getElementById(hash.slice(1));
	if (!section?.classList.contains('landing-section')) return;
	section.focus({ preventScroll: true });
	section.scrollIntoView();
}

function scrollToCurrentSection(hash: string) {
	if (route.hash === hash) scrollToSection(hash);
}

watch(() => route.hash, scrollToSection, { flush: 'post' });
onMounted(() => {
	scrollToSection(route.hash);
	void loadLandingConfig();
});
</script>

<style scoped lang="scss">
.landing-page { --landing-ink: #e9f7f3; --landing-muted: #9bb9b5; --landing-dim: #6e8c89; --landing-deep: #061b22; --landing-line: rgba(141, 195, 185, 0.2); --landing-accent: #61e1c1; --landing-orange: #eab07a; height: 100%; overflow: auto; position: relative; background: radial-gradient(ellipse at 92% 0, rgba(36, 139, 132, 0.24), transparent 35%), #06171e; color: var(--landing-ink); font-family: 'Barlow', 'Segoe UI Variable Text', 'Segoe UI', 'PingFang SC', 'Microsoft YaHei', sans-serif; }
.landing-page__grid { position: absolute; inset: 0; background-image: linear-gradient(rgba(87, 157, 151, 0.055) 1px, transparent 1px), linear-gradient(90deg, rgba(87, 157, 151, 0.055) 1px, transparent 1px); background-size: 48px 48px; mask-image: linear-gradient(to bottom, black 0, transparent 67%); pointer-events: none; }
.landing-section { scroll-margin-top: 76px; }
.demo-section__actions { display: flex; flex-wrap: wrap; gap: var(--iotsharp-gap-content); margin-top: var(--iotsharp-space-28); }
.demo-section__actions .button { margin-top: 0; }
.landing-header { position: sticky; z-index: 10; top: 0; border-bottom: 1px solid rgba(151, 215, 202, 0.14); background: rgba(5, 24, 30, 0.82); backdrop-filter: blur(18px); }
.landing-header__inner { display: flex; width: var(--iotsharp-landing-width); min-height: var(--iotsharp-size-masthead); margin: 0 auto; align-items: center; gap: var(--iotsharp-space-36); }
.landing-brand { display: inline-flex; min-width: var(--iotsharp-size-brand); align-items: center; gap: var(--iotsharp-gap-content); color: inherit; text-decoration: none; }
.landing-brand__logo { display: block; max-width: 100%; width: var(--iotsharp-size-wordmark); height: auto; }
.landing-brand :deep(.app-logo) { --app-logo-text: #eefaf7; --app-logo-subtext: #9cc4bd; }
.landing-brand :deep(.app-logo__wordmark), .landing-footer__brand :deep(.app-logo__wordmark) { gap: 0; font-family: 'Barlow Semi Condensed', 'Segoe UI', sans-serif; font-size: var(--iotsharp-font-heading); letter-spacing: 0.01em; }
.landing-brand__descriptor { padding-left: var(--iotsharp-space-12); border-left: 1px solid rgba(169, 209, 200, 0.26); color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); letter-spacing: 0.12em; }
.landing-nav { display: flex; align-items: center; gap: var(--iotsharp-space-24); flex: 1; }
.landing-nav a, .header-login { color: var(--landing-muted); font-size: var(--iotsharp-font-compact); font-weight: 550; text-decoration: none; transition: color 160ms ease; }
.landing-nav a:hover, .landing-nav a:focus-visible { color: var(--landing-accent); }
.landing-header__actions { display: flex; align-items: center; gap: var(--iotsharp-space-10); }
.landing-header__actions :deep(.theme-picker__trigger) { border-color: rgba(148, 210, 198, 0.2); background: rgba(255, 255, 255, 0.045); color: var(--landing-muted); }
.landing-header__actions :deep(.theme-picker__trigger:hover) { border-color: var(--landing-accent); background: rgba(97, 225, 193, 0.08); color: var(--landing-ink); }
.demo-chip { display: inline-flex; height: var(--iotsharp-size-30); align-items: center; gap: var(--iotsharp-gap-compact); padding: 0 var(--iotsharp-space-10); border: 1px solid rgba(97, 225, 193, 0.3); border-radius: var(--iotsharp-radius-pill); color: var(--landing-accent); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); letter-spacing: 0.04em; }
.demo-chip__dot, .live-dot, .release-board__status i, .demo-credentials__live i { width: var(--iotsharp-size-dot-sm); height: var(--iotsharp-size-dot-sm); border-radius: 50%; background: var(--landing-accent); box-shadow: 0 0 0 4px rgba(97, 225, 193, 0.1); }
.header-login { display: inline-flex; min-height: var(--iotsharp-tool); align-items: center; padding: 0 var(--iotsharp-space-16); border: 1px solid rgba(97, 225, 193, 0.35); border-radius: var(--iotsharp-radius-small); color: var(--landing-ink); }
.header-login:hover { border-color: var(--landing-accent); background: rgba(97, 225, 193, 0.1); }
main, .landing-footer { position: relative; z-index: 1; }
.landing-hero { display: grid; width: var(--iotsharp-landing-width); min-height: var(--iotsharp-size-hero-height); margin: 0 auto; grid-template-columns: minmax(0, 0.91fr) minmax(var(--iotsharp-size-form), 1.09fr); align-items: center; gap: var(--iotsharp-space-64); padding: var(--iotsharp-space-80) 0 var(--iotsharp-space-72); }
.section-kicker { display: inline-flex; align-items: center; gap: var(--iotsharp-space-10); color: var(--landing-accent); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); letter-spacing: 0.11em; }
.section-kicker span { color: var(--landing-orange); }
.landing-hero h1 { max-width: var(--iotsharp-size-hero-caption); margin: var(--iotsharp-space-24) 0 0; color: var(--landing-ink); font-family: 'Barlow Semi Condensed', 'Segoe UI', sans-serif; font-size: var(--iotsharp-fluid-landing-title); font-weight: 600; letter-spacing: -0.045em; line-height: 1.15; }
.landing-hero h1 em, h2 em { color: var(--landing-accent); font-style: normal; }
.landing-hero__lead { max-width: var(--iotsharp-size-hero); margin: var(--iotsharp-space-28) 0 0; color: var(--landing-muted); font-size: var(--iotsharp-font-subtitle); line-height: 1.7; }
.landing-hero__actions { display: flex; flex-wrap: wrap; gap: var(--iotsharp-gap-content); margin-top: var(--iotsharp-space-36); }
.button { display: inline-flex; min-height: var(--iotsharp-size-row-lg); align-items: center; justify-content: center; gap: var(--iotsharp-gap-content); padding: 0 var(--iotsharp-space-20); border-radius: var(--iotsharp-radius-small); font-size: var(--iotsharp-font-compact); font-weight: 650; text-decoration: none; transition: transform 180ms ease, background 180ms ease, border-color 180ms ease; }
.button:hover { transform: translateY(-2px); }
.button--primary { background: var(--landing-accent); color: #073027; box-shadow: 0 10px 28px rgba(97, 225, 193, 0.16); }
.button--primary:hover { background: #a3f5df; }
.button--quiet { border: 1px solid var(--landing-line); color: var(--landing-ink); }
.button--quiet:hover { border-color: var(--landing-accent); background: rgba(97, 225, 193, 0.08); }
.hero-proof { display: flex; flex-wrap: wrap; gap: var(--iotsharp-space-16); margin-top: var(--iotsharp-space-36); color: var(--landing-dim); font-size: var(--iotsharp-font-label); }
.hero-proof span { display: inline-flex; align-items: center; gap: var(--iotsharp-gap-icon); }
.hero-proof .el-icon { color: var(--landing-accent); font-size: var(--iotsharp-font-compact); }
.hero-console { position: relative; border: 1px solid rgba(131, 205, 192, 0.25); border-radius: var(--iotsharp-radius-panel); background: rgba(11, 42, 49, 0.9); box-shadow: 0 35px 90px rgba(0, 0, 0, 0.28), inset 0 1px 0 rgba(255, 255, 255, 0.08); transform: perspective(1400px) rotateY(-4deg) rotateX(1deg); transition: transform 500ms ease; }
.hero-console:hover { transform: perspective(1400px) rotateY(0) rotateX(0) translateY(-3px); }
.hero-persona {
	position: relative;
	min-height: var(--iotsharp-size-hero-body);
	margin: 0;
	overflow: hidden;
	border: 1px solid rgba(131, 205, 192, 0.32);
	border-radius: var(--iotsharp-radius-panel);
	background: #0b2a31;
	box-shadow: 0 35px 90px rgba(0, 0, 0, 0.28), inset 0 1px 0 rgba(255, 255, 255, 0.08);
	transform: perspective(1400px) rotateY(-4deg) rotateX(1deg);
	transition: transform 500ms ease;
}
.hero-persona:hover { transform: perspective(1400px) rotateY(0) rotateX(0) translateY(-3px); }
.hero-persona::after {
	position: absolute;
	inset: 0;
	background: linear-gradient(180deg, rgba(6, 23, 30, 0.02) 42%, rgba(5, 24, 30, 0.86) 100%);
	content: '';
	pointer-events: none;
}
.hero-persona__image {
	display: block;
	width: 100%;
	height: var(--iotsharp-size-hero-body);
	object-fit: cover;
	object-position: center;
	filter: saturate(0.86) contrast(1.04);
}
.hero-persona__caption {
	position: absolute;
	z-index: 1;
	right: var(--iotsharp-space-24);
	bottom: var(--iotsharp-space-20);
	left: var(--iotsharp-space-24);
	display: grid;
	gap: var(--iotsharp-gap-compact);
	padding-top: var(--iotsharp-space-20);
}
.hero-persona__caption span,
.hero-persona__caption small {
	color: #9bb9b5;
	font-family: 'IBM Plex Mono', monospace;
	font-size: var(--iotsharp-font-diagram);
	letter-spacing: 0.08em;
}
.hero-persona__caption strong {
	max-width: var(--iotsharp-size-form);
	color: #e9f7f3;
	font-family: 'Barlow Semi Condensed', 'Segoe UI', sans-serif;
	font-size: var(--iotsharp-font-title);
	font-weight: 550;
}
.hero-persona__caption small {
	color: #61e1c1;
	letter-spacing: 0.03em;
}
.hero-console__topbar { display: grid; grid-template-columns: var(--iotsharp-size-banner-min) 1fr auto; min-height: var(--iotsharp-size-42); align-items: center; padding: 0 var(--iotsharp-space-16); border-bottom: 1px solid rgba(131, 205, 192, 0.15); color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); letter-spacing: 0.06em; }
.hero-console__window-dots { display: flex; gap: var(--iotsharp-gap-icon); }
.hero-console__window-dots i { width: var(--iotsharp-size-dot-sm); height: var(--iotsharp-size-dot-sm); border-radius: 50%; background: rgba(218, 238, 232, 0.25); }
.hero-console__window-dots i:first-child { background: #e9a878; }
.hero-console__topbar strong { display: inline-flex; align-items: center; gap: var(--iotsharp-gap-compact); color: var(--landing-accent); font-size: var(--iotsharp-font-diagram); font-weight: 500; }
.hero-console__body { display: grid; grid-template-columns: var(--iotsharp-size-52) 1fr; min-height: var(--iotsharp-size-hero-body); }
.hero-console__rail { display: flex; flex-direction: column; align-items: center; gap: var(--iotsharp-space-20); padding: var(--iotsharp-space-20) 0; border-right: 1px solid rgba(131, 205, 192, 0.13); }
.rail-mark { display: grid; width: var(--iotsharp-size-26); height: var(--iotsharp-size-26); place-items: center; border: 1px solid rgba(97, 225, 193, 0.6); border-radius: var(--iotsharp-radius-small); color: var(--landing-accent); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); }
.rail-item { display: grid; width: var(--iotsharp-size-26); height: var(--iotsharp-size-26); place-items: center; border-radius: var(--iotsharp-radius-small); color: #6f9693; font-size: var(--iotsharp-font-body); }
.rail-item.is-active { color: var(--landing-accent); background: rgba(97, 225, 193, 0.11); }
.hero-console__content { padding: var(--iotsharp-space-28) var(--iotsharp-space-28) var(--iotsharp-space-24); }
.console-heading { display: flex; align-items: end; justify-content: space-between; gap: var(--iotsharp-space-20); }
.console-heading div { display: grid; gap: var(--iotsharp-gap-compact); }
.console-heading small, .console-chart__label span, .demo-credentials__header small { color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); letter-spacing: 0.11em; }
.console-heading strong { color: var(--landing-ink); font-family: 'Barlow Semi Condensed', sans-serif; font-size: var(--iotsharp-font-headline); font-weight: 550; }
.console-heading > span { padding: var(--iotsharp-space-6) var(--iotsharp-space-8); border: 1px solid rgba(131, 205, 192, 0.18); border-radius: var(--iotsharp-radius-small); color: var(--landing-muted); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); }
.console-metrics { display: grid; grid-template-columns: repeat(3, 1fr); gap: var(--iotsharp-space-10); margin-top: var(--iotsharp-space-28); }
.console-metrics > div { display: grid; gap: var(--iotsharp-gap-compact); padding: var(--iotsharp-space-16) var(--iotsharp-space-12) var(--iotsharp-space-12); border: 1px solid rgba(131, 205, 192, 0.15); border-radius: var(--iotsharp-radius-small); background: rgba(255, 255, 255, 0.025); }
.console-metrics small { color: var(--landing-dim); font-size: var(--iotsharp-font-diagram); }
.console-metrics strong { color: #effdfa; font-family: 'Barlow Semi Condensed', sans-serif; font-size: var(--iotsharp-font-headline); font-weight: 500; letter-spacing: -0.02em; }
.console-metrics strong span { margin-left: var(--iotsharp-space-4); color: var(--landing-muted); font-family: inherit; font-size: var(--iotsharp-font-body); }
.metric-up, .metric-warn { font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); }
.metric-up { color: var(--landing-accent); }
.metric-warn { color: var(--landing-orange); }
.console-chart { margin-top: var(--iotsharp-space-16); padding: var(--iotsharp-space-16) var(--iotsharp-space-16) var(--iotsharp-space-10); border: 1px solid rgba(131, 205, 192, 0.15); border-radius: var(--iotsharp-radius-small); background: rgba(3, 18, 25, 0.26); }
.console-chart__label { display: flex; justify-content: space-between; }
.console-chart__label small { color: var(--landing-dim); font-size: var(--iotsharp-font-diagram); }
.console-chart svg { display: block; width: 100%; height: var(--iotsharp-size-diagram); margin-top: var(--iotsharp-space-16); overflow: visible; }
.chart-fill { fill: url(#flowFill); }
.chart-line { fill: none; stroke: var(--landing-accent); stroke-linecap: round; stroke-width: 2; }
.chart-point { fill: var(--landing-accent); stroke: rgba(97, 225, 193, 0.28); stroke-width: 7; }
.console-chart__axis { display: flex; justify-content: space-between; color: #5e7e7b; font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); }
.console-status-row { display: flex; flex-wrap: wrap; justify-content: space-between; gap: var(--iotsharp-space-10); margin-top: var(--iotsharp-space-20); color: #8fb1ad; font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); }
.status-dot { display: inline-block; width: var(--iotsharp-size-dot-xs); height: var(--iotsharp-size-dot-xs); margin-right: var(--iotsharp-space-6); border-radius: 50%; }
.status-dot--good { background: var(--landing-accent); }
.status-dot--accent { background: var(--landing-orange); }
.signal-strip { display: grid; width: var(--iotsharp-landing-width); min-height: var(--iotsharp-size-thumbnail); margin: 0 auto; grid-template-columns: var(--iotsharp-size-145) var(--iotsharp-size-185) var(--iotsharp-size-account) 1fr; align-items: center; border-top: 1px solid var(--landing-line); border-bottom: 1px solid var(--landing-line); }
.signal-strip > div { display: grid; gap: var(--iotsharp-gap-icon); padding: 0 var(--iotsharp-space-24); border-right: 1px solid var(--landing-line); }
.signal-strip strong { color: var(--landing-accent); font-family: 'Barlow Semi Condensed', sans-serif; font-size: var(--iotsharp-font-headline); font-weight: 500; }
.signal-strip span { color: var(--landing-muted); font-size: var(--iotsharp-font-label); }
.signal-strip__note { color: var(--landing-dim) !important; font-size: var(--iotsharp-font-label) !important; line-height: 1.6; }
.landing-section { width: var(--iotsharp-landing-width); margin: 0 auto; padding: var(--iotsharp-space-144) 0; }
.section-intro h2 { margin: var(--iotsharp-space-24) 0 0; color: var(--landing-ink); font-family: 'Barlow Semi Condensed', sans-serif; font-size: var(--iotsharp-fluid-landing-section); font-weight: 550; letter-spacing: -0.035em; line-height: 1.01; }
.section-intro p { max-width: var(--iotsharp-size-feature-min); margin: var(--iotsharp-space-24) 0 0; color: var(--landing-muted); font-size: var(--iotsharp-font-title); line-height: 1.8; }
.capability-grid { display: grid; grid-template-columns: repeat(3, 1fr); gap: var(--iotsharp-gap-content); margin-top: var(--iotsharp-space-56); }
.capability-card { min-height: var(--iotsharp-size-preview); padding: var(--iotsharp-space-24) var(--iotsharp-space-24) var(--iotsharp-space-24); border: 1px solid var(--landing-line); border-radius: var(--iotsharp-radius-control); background: linear-gradient(150deg, rgba(14, 54, 60, 0.75), rgba(8, 30, 37, 0.62)); }
.capability-card--2 { background: linear-gradient(150deg, rgba(12, 55, 58, 0.83), rgba(8, 31, 38, 0.62)); }
.capability-card--3 { background: linear-gradient(150deg, rgba(34, 52, 53, 0.85), rgba(13, 29, 36, 0.62)); }
.capability-card__top { display: flex; align-items: center; justify-content: space-between; color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); }
.capability-card__top .el-icon { display: grid; width: var(--iotsharp-size-34); height: var(--iotsharp-size-34); place-items: center; border: 1px solid rgba(97, 225, 193, 0.35); border-radius: var(--iotsharp-radius-small); color: var(--landing-accent); font-size: var(--iotsharp-font-subtitle); }
.capability-card h3 { margin: var(--iotsharp-space-56) 0 0; color: var(--landing-ink); font-family: 'Barlow Semi Condensed', sans-serif; font-size: var(--iotsharp-font-headline); font-weight: 550; }
.capability-card p { min-height: var(--iotsharp-size-52); margin: var(--iotsharp-space-12) 0 var(--iotsharp-space-20); color: var(--landing-muted); font-size: var(--iotsharp-font-label); line-height: 1.65; }
.capability-card ul { display: grid; gap: var(--iotsharp-space-10); margin: 0; padding: var(--iotsharp-space-16) 0 var(--iotsharp-space-20); border-top: 1px solid var(--landing-line); list-style: none; }
.capability-card li { display: flex; align-items: center; gap: var(--iotsharp-gap-compact); color: #b2cbc7; font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); }
.capability-card li span { width: var(--iotsharp-size-tick); height: var(--iotsharp-size-tick); border-radius: 50%; background: var(--landing-accent); }
.card-link, .text-link { display: inline-flex; align-items: center; gap: var(--iotsharp-gap-icon); color: var(--landing-accent); font-size: var(--iotsharp-font-label); font-weight: 600; text-decoration: none; }
.card-link:hover, .text-link:hover { color: #b1f7e6; }
.edge-section { display: grid; grid-template-columns: 1.04fr 0.96fr; gap: var(--iotsharp-space-80); align-items: center; padding-top: var(--iotsharp-space-128); }
.edge-diagram { position: relative; min-height: var(--iotsharp-size-edge-map); }
.diagram-orbit { position: absolute; border: 1px solid rgba(97, 225, 193, 0.2); border-radius: 50%; transform: rotate(-28deg); }
.diagram-orbit--one { inset: 43px 32px 49px 17px; }
.diagram-orbit--two { inset: 96px 74px 101px 62px; border-color: rgba(234, 176, 122, 0.24); transform: rotate(39deg); }
.diagram-lines { position: absolute; inset: 0; }
.diagram-lines span { position: absolute; top: 50%; left: 50%; width: 43%; height: var(--iotsharp-size-rule); transform-origin: left center; background: linear-gradient(90deg, rgba(97, 225, 193, 0.55), transparent); }
.diagram-lines span:nth-child(1) { transform: rotate(-28deg); }.diagram-lines span:nth-child(2) { transform: rotate(37deg); }.diagram-lines span:nth-child(3) { transform: rotate(144deg); }.diagram-lines span:nth-child(4) { transform: rotate(205deg); }
.diagram-core { position: absolute; top: 50%; left: 50%; display: grid; width: var(--iotsharp-size-diagram); height: var(--iotsharp-size-diagram); place-content: center; transform: translate(-50%, -50%); border: 1px solid rgba(97, 225, 193, 0.7); border-radius: 50%; background: radial-gradient(circle, rgba(97, 225, 193, 0.18), rgba(6, 30, 36, 0.95) 68%); box-shadow: 0 0 0 17px rgba(97, 225, 193, 0.045), 0 0 60px rgba(97, 225, 193, 0.17); text-align: center; }
.diagram-core span { color: var(--landing-accent); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-heading); font-weight: 600; }.diagram-core small { color: var(--landing-muted); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); line-height: 1.4; }
.diagram-node { position: absolute; display: grid; min-width: var(--iotsharp-size-node); gap: var(--iotsharp-space-4); padding: var(--iotsharp-space-12) var(--iotsharp-space-12); border: 1px solid rgba(131, 205, 192, 0.2); border-radius: var(--iotsharp-radius-small); background: rgba(11, 42, 49, 0.8); box-shadow: 0 14px 30px rgba(0, 0, 0, 0.18); }.diagram-node span { color: var(--landing-orange); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); }.diagram-node strong { color: var(--landing-ink); font-family: 'Barlow Semi Condensed', sans-serif; font-size: var(--iotsharp-font-title); font-weight: 550; }.diagram-node small { color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); }
.diagram-node--a { top: 31px; left: 31px; }.diagram-node--b { top: 49px; right: 17px; }.diagram-node--c { right: 0; bottom: 38px; }.diagram-node--d { bottom: 26px; left: 25px; }
.edge-section__copy { padding-bottom: var(--iotsharp-space-12); }.edge-facts { display: grid; gap: var(--iotsharp-gap-content); margin-top: var(--iotsharp-space-32); }.edge-facts div { display: grid; grid-template-columns: var(--iotsharp-size-120) 1fr; align-items: center; padding-top: var(--iotsharp-space-12); border-top: 1px solid var(--landing-line); }.edge-facts strong { color: var(--landing-accent); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-label); }.edge-facts span { color: var(--landing-muted); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); }
.release-section { display: grid; grid-template-columns: 0.82fr 1.18fr; align-items: center; gap: var(--iotsharp-space-112); }.release-board { border: 1px solid rgba(131, 205, 192, 0.24); border-radius: var(--iotsharp-radius-control); background: rgba(12, 41, 47, 0.82); box-shadow: 0 25px 60px rgba(0, 0, 0, 0.2); }
.release-board__head { display: flex; align-items: center; justify-content: space-between; padding: var(--iotsharp-space-16) var(--iotsharp-space-20); border-bottom: 1px solid var(--landing-line); color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); letter-spacing: 0.07em; }.release-board__status { display: inline-flex; align-items: center; gap: var(--iotsharp-gap-compact); color: var(--landing-accent); }.release-board__status i { display: inline-block; width: var(--iotsharp-size-dot-xs); height: var(--iotsharp-size-dot-xs); box-shadow: 0 0 0 3px rgba(97, 225, 193, 0.11); }
.release-board__timeline { display: grid; padding: var(--iotsharp-space-12) var(--iotsharp-space-20) var(--iotsharp-space-6); }.timeline-item { position: relative; display: grid; grid-template-columns: var(--iotsharp-size-26) 1fr auto; align-items: center; gap: var(--iotsharp-gap-content); min-height: var(--iotsharp-size-masthead); border-bottom: 1px solid rgba(131, 205, 192, 0.1); }.timeline-item:last-child { border-bottom: 0; }.timeline-marker { display: grid; width: var(--iotsharp-size-22); height: var(--iotsharp-size-22); place-items: center; border: 1px solid rgba(141, 195, 185, 0.28); border-radius: 50%; color: var(--landing-dim); font-size: var(--iotsharp-font-label); }.timeline-item--done .timeline-marker { border-color: rgba(97, 225, 193, 0.56); color: var(--landing-accent); }.timeline-item--active .timeline-marker { border-color: var(--landing-orange); box-shadow: 0 0 0 4px rgba(234, 176, 122, 0.1); }.timeline-item--active .timeline-marker i { width: var(--iotsharp-size-dot-sm); height: var(--iotsharp-size-dot-sm); border-radius: 50%; background: var(--landing-orange); }.timeline-item div { display: grid; gap: var(--iotsharp-gap-icon); }.timeline-item strong { color: var(--landing-ink); font-size: var(--iotsharp-font-compact); font-weight: 600; }.timeline-item small, .timeline-item b { color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); font-weight: 400; }.timeline-item b { color: var(--landing-muted); }
.release-board__footer { display: flex; gap: var(--iotsharp-space-20); padding: var(--iotsharp-space-16) var(--iotsharp-space-20); border-top: 1px solid var(--landing-line); color: var(--landing-muted); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); }.release-board__footer span { display: inline-flex; align-items: center; gap: var(--iotsharp-gap-icon); }.release-board__footer .el-icon { color: var(--landing-accent); font-size: var(--iotsharp-font-compact); }
.demo-section { display: grid; width: var(--iotsharp-landing-width); margin: 0 auto; grid-template-columns: 1fr 0.8fr; align-items: center; gap: var(--iotsharp-space-80); padding: var(--iotsharp-space-64) var(--iotsharp-space-64); border: 1px solid rgba(97, 225, 193, 0.26); border-radius: var(--iotsharp-radius-control); background: radial-gradient(circle at 82% 15%, rgba(97, 225, 193, 0.19), transparent 39%), linear-gradient(122deg, #0e3e43, #0b2931 64%, #0d2531); box-shadow: 0 30px 80px rgba(0, 0, 0, 0.18); }.section-kicker--light { color: #a4f0dd; }.section-kicker--light span { color: #f0c090; }.demo-section h2 { margin: var(--iotsharp-space-20) 0 0; color: #effdfa; font-family: 'Barlow Semi Condensed', sans-serif; font-size: var(--iotsharp-fluid-landing-action); font-weight: 550; letter-spacing: -0.035em; line-height: 1.02; }.demo-section p { max-width: var(--iotsharp-size-form); margin: var(--iotsharp-space-24) 0 0; color: rgba(222, 247, 240, 0.72); font-size: var(--iotsharp-font-compact); line-height: 1.8; }.button--light { margin-top: var(--iotsharp-space-28); background: #e6fff7; color: #0b4e40; }.button--light:hover { background: #ffffff; }
.demo-credentials { padding: var(--iotsharp-space-28) var(--iotsharp-space-24) var(--iotsharp-space-24); border: 1px solid rgba(155, 226, 211, 0.25); border-radius: var(--iotsharp-radius-control); background: rgba(4, 26, 32, 0.46); }.demo-credentials__header { display: flex; align-items: center; gap: var(--iotsharp-gap-content); padding-bottom: var(--iotsharp-space-20); border-bottom: 1px solid rgba(155, 226, 211, 0.18); }.demo-credentials__lock { display: grid; width: var(--iotsharp-size-34); height: var(--iotsharp-size-34); place-items: center; border: 1px solid rgba(97, 225, 193, 0.4); border-radius: var(--iotsharp-radius-small); color: var(--landing-accent); }.demo-credentials__header div { display: grid; gap: var(--iotsharp-space-4); }.demo-credentials__header strong { color: var(--landing-ink); font-family: 'Barlow Semi Condensed', sans-serif; font-size: var(--iotsharp-font-metric); font-weight: 550; }.demo-credentials__live { display: inline-flex; align-items: center; gap: var(--iotsharp-gap-icon); margin-left: auto; color: var(--landing-accent); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); }.demo-credentials__live i { display: inline-block; width: var(--iotsharp-size-dot-xs); height: var(--iotsharp-size-dot-xs); box-shadow: 0 0 0 3px rgba(97, 225, 193, 0.1); }.credential-row { display: grid; grid-template-columns: var(--iotsharp-size-42) 1fr; align-items: center; gap: var(--iotsharp-space-10); padding: var(--iotsharp-space-16) 0 0; }.credential-row span { color: var(--landing-dim); font-size: var(--iotsharp-font-label); }.credential-row code { color: #d8f7ed; font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-label); }.demo-credentials > p { margin: var(--iotsharp-space-20) 0 0; color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); line-height: 1.65; }
.ecosystem-section { display: grid; grid-template-columns: 0.8fr 1.2fr; align-items: start; gap: var(--iotsharp-space-80); padding-bottom: var(--iotsharp-space-144); }.ecosystem-section__heading p { max-width: var(--iotsharp-size-welcome); }.ecosystem-grid { display: grid; grid-template-columns: repeat(2, 1fr); gap: var(--iotsharp-gap-content); padding-top: var(--iotsharp-space-10); }.ecosystem-card { min-height: var(--iotsharp-size-release-flow); padding: var(--iotsharp-space-20) var(--iotsharp-space-20); border: 1px solid var(--landing-line); border-radius: var(--iotsharp-radius-small); background: rgba(9, 36, 44, 0.6); color: inherit; text-decoration: none; transition: border-color 180ms ease, background 180ms ease, transform 180ms ease; }.ecosystem-card:hover { border-color: rgba(97, 225, 193, 0.58); background: rgba(13, 55, 60, 0.76); transform: translateY(-3px); }.ecosystem-card--2 { background: rgba(14, 38, 47, 0.66); }.ecosystem-card--3 { background: rgba(21, 39, 45, 0.7); }.ecosystem-card--4 { background: rgba(12, 47, 53, 0.72); }.ecosystem-card__top { display: flex; justify-content: space-between; color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); letter-spacing: 0.08em; }.ecosystem-card__top .el-icon { color: var(--landing-accent); font-size: var(--iotsharp-font-body); }.ecosystem-card strong { display: block; margin-top: var(--iotsharp-space-32); color: var(--landing-ink); font-family: 'Barlow Semi Condensed', sans-serif; font-size: var(--iotsharp-font-headline); font-weight: 550; }.ecosystem-card p { margin: var(--iotsharp-space-8) 0 0; color: var(--landing-muted); font-size: var(--iotsharp-font-label); line-height: 1.55; }
.landing-footer { border-top: 1px solid var(--landing-line); background: rgba(4, 19, 25, 0.86); }.landing-footer__main, .landing-footer__bottom { display: flex; width: var(--iotsharp-landing-width); margin: 0 auto; }.landing-footer__main { min-height: var(--iotsharp-size-column); align-items: center; justify-content: space-between; gap: var(--iotsharp-space-40); }.landing-footer__brand { display: grid; gap: var(--iotsharp-gap-content); }.landing-footer__brand .landing-brand__logo { width: var(--iotsharp-size-drawer-summary); }.landing-footer__brand p { margin: 0; color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); line-height: 1.6; }.landing-footer__nav { display: flex; flex-wrap: wrap; gap: var(--iotsharp-space-20); }.landing-footer__nav a { display: inline-flex; align-items: center; gap: var(--iotsharp-gap-icon); color: var(--landing-muted); font-size: var(--iotsharp-font-label); text-decoration: none; }.landing-footer__nav a:hover { color: var(--landing-accent); }.landing-footer__nav .el-icon { font-size: var(--iotsharp-font-label); }.landing-footer__meta { display: grid; gap: var(--iotsharp-gap-compact); color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); text-align: right; }.landing-footer__bottom { justify-content: space-between; gap: var(--iotsharp-space-20); padding: var(--iotsharp-space-16) 0 var(--iotsharp-space-24); border-top: 1px solid rgba(131, 205, 192, 0.1); color: #54716f; font-family: 'IBM Plex Mono', monospace; font-size: var(--iotsharp-font-diagram); }
@media (max-width: 980px) { .landing-header__inner { gap: var(--iotsharp-space-20); }.landing-brand { min-width: 0; }.landing-brand__descriptor { display: none; }.landing-nav { gap: var(--iotsharp-space-16); }.landing-hero { grid-template-columns: 1fr; gap: var(--iotsharp-space-56); padding-top: var(--iotsharp-space-72); }.landing-hero__copy { max-width: var(--iotsharp-size-intro); }.hero-console, .hero-persona { max-width: var(--iotsharp-size-editor); }.signal-strip { grid-template-columns: repeat(3, 1fr); }.signal-strip__note { display: none !important; }.edge-section, .release-section, .ecosystem-section { grid-template-columns: 1fr; gap: var(--iotsharp-space-40); }.edge-diagram { min-height: var(--iotsharp-size-diagram-lg); max-width: var(--iotsharp-size-prose); }.release-section .section-intro { max-width: var(--iotsharp-size-prose); }.ecosystem-section { gap: var(--iotsharp-space-44); } }
@media (max-width: 700px) { .landing-header__inner, .landing-hero, .signal-strip, .landing-section, .landing-footer__main, .landing-footer__bottom { width: var(--iotsharp-landing-narrow); }.landing-header__inner { min-height: var(--iotsharp-size-rail); }.landing-nav { display: none; }.landing-header__actions { flex-shrink: 0; margin-left: auto; }.demo-chip { display: none; }.landing-hero { min-height: auto; padding: var(--iotsharp-space-56) 0 var(--iotsharp-space-56); }.landing-hero h1 { font-size: var(--iotsharp-fluid-landing-title-sm); text-wrap: balance; }.landing-hero__lead { font-size: var(--iotsharp-font-title); }.hero-console, .hero-persona { transform: none; }.hero-persona { min-height: var(--iotsharp-size-panel); }.hero-persona__image { height: var(--iotsharp-size-panel); object-position: 35% center; }.hero-persona__caption { right: var(--iotsharp-space-16); bottom: var(--iotsharp-space-16); left: var(--iotsharp-space-16); }.hero-persona__caption strong { font-size: var(--iotsharp-font-compact); }.hero-console__body { grid-template-columns: var(--iotsharp-size-42) 1fr; min-height: var(--iotsharp-size-panel); }.hero-console__content { padding: var(--iotsharp-space-20) var(--iotsharp-space-16) var(--iotsharp-space-20); }.console-heading strong { font-size: var(--iotsharp-font-metric); }.console-metrics { gap: var(--iotsharp-gap-icon); }.console-metrics > div { padding: var(--iotsharp-space-10) var(--iotsharp-space-8); }.console-metrics strong { font-size: var(--iotsharp-font-heading); }.console-status-row { display: grid; gap: var(--iotsharp-gap-compact); }.signal-strip { grid-template-columns: repeat(3, 1fr); min-height: var(--iotsharp-size-strip); }.signal-strip > div { padding: 0 var(--iotsharp-space-10); }.signal-strip strong { font-size: var(--iotsharp-font-heading); }.signal-strip span { font-size: var(--iotsharp-font-diagram); }.landing-section { padding: var(--iotsharp-space-96) 0; }.section-intro h2 { font-size: var(--iotsharp-font-hero); }.capability-grid, .ecosystem-grid { grid-template-columns: 1fr; }.capability-card { min-height: 0; }.edge-diagram { min-height: var(--iotsharp-size-preview); transform: scale(0.82); transform-origin: center left; margin-right: calc(-1 * var(--iotsharp-space-72)); }.diagram-node--a { left: 4px; }.diagram-node--b { right: 0; }.release-board__footer { gap: var(--iotsharp-space-10); }.release-board__footer span { font-size: var(--iotsharp-font-diagram); }.demo-section { width: var(--iotsharp-landing-narrow); grid-template-columns: 1fr; gap: var(--iotsharp-space-32); padding: var(--iotsharp-space-36) var(--iotsharp-space-24); }.demo-section h2 { font-size: var(--iotsharp-font-hero); }.ecosystem-section { padding-bottom: var(--iotsharp-space-96); }.landing-footer__main { display: grid; gap: var(--iotsharp-space-32); padding: var(--iotsharp-space-40) 0; }.landing-footer__meta { text-align: left; }.landing-footer__bottom { display: grid; gap: var(--iotsharp-gap-compact); } }
@media (prefers-reduced-motion: reduce) { .hero-console, .button, .ecosystem-card { transition: none; } }
</style>

<style scoped lang="scss">
.guide-section {
	display: grid;
	grid-template-columns: minmax(0, 1.08fr) minmax(0, 0.92fr);
	gap: var(--iotsharp-space-80);
	align-items: center;
	padding-top: var(--iotsharp-space-128);
}

.guide-stage {
	position: relative;
	min-height: var(--iotsharp-size-hero);
}

.guide-stage::after {
	position: absolute;
	inset: auto var(--iotsharp-space-20) var(--iotsharp-space-20) var(--iotsharp-space-20);
	height: var(--iotsharp-space-64);
	border-radius: 50%;
	background: radial-gradient(ellipse, rgba(97, 225, 193, 0.22), transparent 68%);
	content: '';
	filter: blur(10px);
	pointer-events: none;
}

.guide-stage__portrait {
	position: absolute;
	z-index: 1;
	inset: 0;
	display: block;
	width: 100%;
	height: 100%;
	object-fit: contain;
	object-position: center;
}

.guide-stage__signal {
	position: absolute;
	z-index: 2;
	display: inline-flex;
	align-items: center;
	gap: var(--iotsharp-gap-compact);
	color: var(--landing-accent);
	font-family: 'IBM Plex Mono', monospace;
	font-size: var(--iotsharp-font-diagram);
	letter-spacing: 0.1em;
}

.guide-stage__signal span {
	width: var(--iotsharp-size-dot-sm);
	height: var(--iotsharp-size-dot-sm);
	border-radius: 50%;
	background: var(--landing-accent);
	box-shadow: 0 0 0 var(--iotsharp-space-4) rgba(97, 225, 193, 0.1);
}

.guide-stage__signal--top {
	top: var(--iotsharp-space-24);
	left: var(--iotsharp-space-24);
}

.guide-stage__panel {
	position: absolute;
	z-index: 2;
	right: var(--iotsharp-space-20);
	bottom: var(--iotsharp-space-28);
	display: grid;
	width: min(76%, var(--iotsharp-size-dialog));
	gap: var(--iotsharp-gap-compact);
	padding: var(--iotsharp-space-20) var(--iotsharp-space-24);
	border: 1px solid rgba(141, 228, 210, 0.3);
	border-radius: var(--iotsharp-radius-control);
	background: rgba(5, 25, 31, 0.78);
	box-shadow: 0 var(--iotsharp-space-20) var(--iotsharp-space-56) rgba(0, 0, 0, 0.24);
	backdrop-filter: blur(18px) saturate(1.12);
}

.guide-stage__panel span,
.guide-stage__panel small {
	color: var(--landing-dim);
	font-family: 'IBM Plex Mono', monospace;
	font-size: var(--iotsharp-font-diagram);
	letter-spacing: 0.08em;
}

.guide-stage__panel strong {
	color: var(--landing-ink);
	font-family: 'Barlow Semi Condensed', sans-serif;
	font-size: var(--iotsharp-font-title);
	font-weight: 550;
}

.guide-stage__panel small {
	color: var(--landing-accent);
	letter-spacing: 0.03em;
}

.guide-section__copy {
	padding-bottom: var(--iotsharp-space-12);
}

.guide-section__copy p {
	max-width: var(--iotsharp-size-prose);
}

.guide-section__facts {
	display: grid;
	gap: var(--iotsharp-gap-content);
	margin-top: var(--iotsharp-space-32);
}

.guide-section__facts div {
	display: grid;
	grid-template-columns: var(--iotsharp-size-42) 1fr;
	align-items: center;
	gap: var(--iotsharp-space-12);
	padding-top: var(--iotsharp-space-12);
	border-top: 1px solid var(--landing-line);
}

.guide-section__facts strong {
	color: var(--landing-orange);
	font-family: 'IBM Plex Mono', monospace;
	font-size: var(--iotsharp-font-label);
}

.guide-section__facts span {
	color: var(--landing-muted);
	font-size: var(--iotsharp-font-label);
}

@media (max-width: 980px) {
	.guide-section {
		grid-template-columns: 1fr;
		gap: var(--iotsharp-space-40);
	}

	.guide-stage {
		min-height: var(--iotsharp-size-diagram-lg);
	}

	.guide-section__copy {
		max-width: var(--iotsharp-size-prose);
	}
}

@media (max-width: 700px) {
	.guide-section {
		padding-top: var(--iotsharp-space-96);
	}

	.guide-stage {
		min-height: var(--iotsharp-size-preview);
	}

	.guide-stage__signal--top {
		top: var(--iotsharp-space-12);
		left: var(--iotsharp-space-12);
	}

	.guide-stage__panel {
		right: var(--iotsharp-space-8);
		bottom: var(--iotsharp-space-16);
		width: calc(100% - var(--iotsharp-space-32));
		padding: var(--iotsharp-space-16);
	}
}

@media (prefers-reduced-motion: reduce) {
	.guide-stage__portrait {
		transition: none;
	}
}
</style>
