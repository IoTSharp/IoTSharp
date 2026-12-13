<template>
	<div class="landing-page">
		<div class="landing-page__grid" aria-hidden="true"></div>
		<div class="landing-page__glow landing-page__glow--top" aria-hidden="true"></div>
		<div class="landing-page__glow landing-page__glow--bottom" aria-hidden="true"></div>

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

				<div class="hero-console" aria-label="IoTSharp 控制平面预览">
					<div class="hero-console__topbar"><div class="hero-console__window-dots"><i></i><i></i><i></i></div><span>iotsharp / operations</span><strong><span class="live-dot"></span> LIVE</strong></div>
					<div class="hero-console__body">
						<div class="hero-console__rail">
							<span class="rail-mark">IS</span>
							<span class="rail-item is-active"><el-icon><Odometer /></el-icon></span><span class="rail-item"><el-icon><Connection /></el-icon></span><span class="rail-item"><el-icon><SetUp /></el-icon></span><span class="rail-item"><el-icon><Cpu /></el-icon></span>
						</div>
						<div class="hero-console__content">
							<div class="console-heading"><div><small>OPERATIONS OVERVIEW</small><strong>现场运行总览</strong></div><span>v{{ versionText }}</span></div>
							<div class="console-metrics">
								<div><small>在线设备</small><strong>128</strong><span class="metric-up">+12.4%</span></div>
								<div><small>采集吞吐</small><strong>2.4<span>k/s</span></strong><span class="metric-up">稳定</span></div>
								<div><small>边缘节点</small><strong>06</strong><span class="metric-warn">1 待确认</span></div>
							</div>
							<div class="console-chart">
								<div class="console-chart__label"><span>TELEMETRY FLOW</span><small>最近 24 小时</small></div>
								<svg viewBox="0 0 500 122" role="img" aria-label="遥测流量趋势示意图" preserveAspectRatio="none"><defs><linearGradient id="flowFill" x1="0" x2="0" y1="0" y2="1"><stop offset="0" stop-color="#61e1c1" stop-opacity=".34" /><stop offset="1" stop-color="#61e1c1" stop-opacity="0" /></linearGradient></defs><path class="chart-fill" d="M0 95 C32 88 46 94 70 78 S108 80 129 67 S171 71 191 47 S230 53 252 58 S291 32 315 47 S356 44 382 31 S418 40 439 18 S474 31 500 9 V122 H0 Z" /><path class="chart-line" d="M0 95 C32 88 46 94 70 78 S108 80 129 67 S171 71 191 47 S230 53 252 58 S291 32 315 47 S356 44 382 31 S418 40 439 18 S474 31 500 9" /><circle cx="439" cy="18" r="4" class="chart-point" /></svg>
								<div class="console-chart__axis"><span>00:00</span><span>06:00</span><span>12:00</span><span>18:00</span><span>现在</span></div>
							</div>
							<div class="console-status-row"><span><i class="status-dot status-dot--good"></i> MQTT / connected</span><span><i class="status-dot status-dot--good"></i> RuleChain / healthy</span><span><i class="status-dot status-dot--accent"></i> Release / observing</span></div>
						</div>
					</div>
				</div>
			</section>

			<section class="signal-strip" aria-label="平台摘要"><div><strong>01</strong><span>统一控制平面</span></div><div><strong>04</strong><span>协议与运行边界</span></div><div><strong>∞</strong><span>从设备到业务现场</span></div><div class="signal-strip__note">为真实生产场景保留清晰的模型、权限和证据。</div></section>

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
import { CircleCheckFilled, Connection, Cpu, DataLine, DocumentChecked, Monitor, Odometer, SetUp, SwitchButton, TopRight } from '@element-plus/icons-vue';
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
.landing-page { --landing-ink: #e9f7f3; --landing-muted: #9bb9b5; --landing-dim: #6e8c89; --landing-deep: #061b22; --landing-line: rgba(141, 195, 185, 0.2); --landing-accent: #61e1c1; --landing-orange: #eab07a; min-height: 100vh; overflow: hidden; position: relative; background: #06171e; color: var(--landing-ink); font-family: 'Barlow', 'Segoe UI Variable Text', 'Segoe UI', 'PingFang SC', 'Microsoft YaHei', sans-serif; }
.landing-page__grid { position: absolute; inset: 0; background-image: linear-gradient(rgba(87, 157, 151, 0.055) 1px, transparent 1px), linear-gradient(90deg, rgba(87, 157, 151, 0.055) 1px, transparent 1px); background-size: 48px 48px; mask-image: linear-gradient(to bottom, black 0, transparent 67%); pointer-events: none; }
.landing-page__glow { position: absolute; border-radius: 50%; filter: blur(12px); pointer-events: none; }
.landing-page__glow--top { width: 570px; height: 570px; top: -320px; right: -100px; background: rgba(36, 139, 132, 0.24); }
.landing-page__glow--bottom { width: 480px; height: 480px; top: 1880px; left: -260px; background: rgba(32, 89, 119, 0.2); }
.landing-section { scroll-margin-top: 76px; }
.demo-section__actions { display: flex; flex-wrap: wrap; gap: 12px; margin-top: 28px; }
.demo-section__actions .button { margin-top: 0; }
.landing-header { position: sticky; z-index: 10; top: 0; border-bottom: 1px solid rgba(151, 215, 202, 0.14); background: rgba(5, 24, 30, 0.82); backdrop-filter: blur(18px); }
.landing-header__inner { display: flex; width: min(1180px, calc(100% - 48px)); min-height: 76px; margin: 0 auto; align-items: center; gap: 34px; }
.landing-brand { display: inline-flex; min-width: 214px; align-items: center; gap: 13px; color: inherit; text-decoration: none; }
.landing-brand__logo { display: block; width: 144px; height: auto; }
.landing-brand :deep(.app-logo) { --app-logo-text: #eefaf7; --app-logo-subtext: #9cc4bd; }
.landing-brand :deep(.app-logo__wordmark), .landing-footer__brand :deep(.app-logo__wordmark) { gap: 0; font-family: 'Barlow Semi Condensed', 'Segoe UI', sans-serif; font-size: 25px; letter-spacing: 0.01em; }
.landing-brand__descriptor { padding-left: 13px; border-left: 1px solid rgba(169, 209, 200, 0.26); color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: 9px; letter-spacing: 0.12em; }
.landing-nav { display: flex; align-items: center; gap: 25px; flex: 1; }
.landing-nav a, .header-login { color: var(--landing-muted); font-size: 13px; font-weight: 550; text-decoration: none; transition: color 160ms ease; }
.landing-nav a:hover, .landing-nav a:focus-visible { color: var(--landing-accent); }
.landing-header__actions { display: flex; align-items: center; gap: 10px; }
.landing-header__actions :deep(.theme-picker__trigger) { border-color: rgba(148, 210, 198, 0.2); background: rgba(255, 255, 255, 0.045); color: var(--landing-muted); }
.landing-header__actions :deep(.theme-picker__trigger:hover) { border-color: var(--landing-accent); background: rgba(97, 225, 193, 0.08); color: var(--landing-ink); }
.demo-chip { display: inline-flex; height: 30px; align-items: center; gap: 7px; padding: 0 10px; border: 1px solid rgba(97, 225, 193, 0.3); border-radius: 999px; color: var(--landing-accent); font-family: 'IBM Plex Mono', monospace; font-size: 9px; letter-spacing: 0.04em; }
.demo-chip__dot, .live-dot, .release-board__status i, .demo-credentials__live i { width: 6px; height: 6px; border-radius: 50%; background: var(--landing-accent); box-shadow: 0 0 0 4px rgba(97, 225, 193, 0.1); }
.header-login { display: inline-flex; min-height: 36px; align-items: center; padding: 0 16px; border: 1px solid rgba(97, 225, 193, 0.35); border-radius: 4px; color: var(--landing-ink); }
.header-login:hover { border-color: var(--landing-accent); background: rgba(97, 225, 193, 0.1); }
main, .landing-footer { position: relative; z-index: 1; }
.landing-hero { display: grid; width: min(1180px, calc(100% - 48px)); min-height: 670px; margin: 0 auto; grid-template-columns: minmax(0, 0.91fr) minmax(480px, 1.09fr); align-items: center; gap: 62px; padding: 84px 0 72px; }
.section-kicker { display: inline-flex; align-items: center; gap: 10px; color: var(--landing-accent); font-family: 'IBM Plex Mono', monospace; font-size: 10px; letter-spacing: 0.11em; }
.section-kicker span { color: var(--landing-orange); }
.landing-hero h1 { max-width: 660px; margin: 23px 0 0; color: var(--landing-ink); font-family: 'Barlow Semi Condensed', 'Segoe UI', sans-serif; font-size: clamp(52px, 6vw, 84px); font-weight: 600; letter-spacing: -0.045em; line-height: 0.99; }
.landing-hero h1 em, h2 em { color: var(--landing-accent); font-style: normal; }
.landing-hero__lead { max-width: 570px; margin: 28px 0 0; color: var(--landing-muted); font-size: 18px; line-height: 1.7; }
.landing-hero__actions { display: flex; flex-wrap: wrap; gap: 12px; margin-top: 34px; }
.button { display: inline-flex; min-height: 48px; align-items: center; justify-content: center; gap: 12px; padding: 0 20px; border-radius: 4px; font-size: 13px; font-weight: 650; text-decoration: none; transition: transform 180ms ease, background 180ms ease, border-color 180ms ease; }
.button:hover { transform: translateY(-2px); }
.button--primary { background: var(--landing-accent); color: #073027; box-shadow: 0 10px 28px rgba(97, 225, 193, 0.16); }
.button--primary:hover { background: #a3f5df; }
.button--quiet { border: 1px solid var(--landing-line); color: var(--landing-ink); }
.button--quiet:hover { border-color: var(--landing-accent); background: rgba(97, 225, 193, 0.08); }
.hero-proof { display: flex; flex-wrap: wrap; gap: 17px; margin-top: 35px; color: var(--landing-dim); font-size: 11px; }
.hero-proof span { display: inline-flex; align-items: center; gap: 6px; }
.hero-proof .el-icon { color: var(--landing-accent); font-size: 13px; }
.hero-console { position: relative; border: 1px solid rgba(131, 205, 192, 0.25); border-radius: 8px; background: rgba(11, 42, 49, 0.9); box-shadow: 0 35px 90px rgba(0, 0, 0, 0.28), inset 0 1px 0 rgba(255, 255, 255, 0.08); transform: perspective(1400px) rotateY(-4deg) rotateX(1deg); transition: transform 500ms ease; }
.hero-console:hover { transform: perspective(1400px) rotateY(0) rotateX(0) translateY(-3px); }
.hero-console__topbar { display: grid; grid-template-columns: 80px 1fr auto; min-height: 42px; align-items: center; padding: 0 15px; border-bottom: 1px solid rgba(131, 205, 192, 0.15); color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: 9px; letter-spacing: 0.06em; }
.hero-console__window-dots { display: flex; gap: 5px; }
.hero-console__window-dots i { width: 6px; height: 6px; border-radius: 50%; background: rgba(218, 238, 232, 0.25); }
.hero-console__window-dots i:first-child { background: #e9a878; }
.hero-console__topbar strong { display: inline-flex; align-items: center; gap: 7px; color: var(--landing-accent); font-size: 8px; font-weight: 500; }
.hero-console__body { display: grid; grid-template-columns: 52px 1fr; min-height: 435px; }
.hero-console__rail { display: flex; flex-direction: column; align-items: center; gap: 20px; padding: 18px 0; border-right: 1px solid rgba(131, 205, 192, 0.13); }
.rail-mark { display: grid; width: 26px; height: 26px; place-items: center; border: 1px solid rgba(97, 225, 193, 0.6); border-radius: 4px; color: var(--landing-accent); font-family: 'IBM Plex Mono', monospace; font-size: 9px; }
.rail-item { display: grid; width: 26px; height: 26px; place-items: center; border-radius: 4px; color: #6f9693; font-size: 14px; }
.rail-item.is-active { color: var(--landing-accent); background: rgba(97, 225, 193, 0.11); }
.hero-console__content { padding: 27px 27px 22px; }
.console-heading { display: flex; align-items: end; justify-content: space-between; gap: 20px; }
.console-heading div { display: grid; gap: 7px; }
.console-heading small, .console-chart__label span, .demo-credentials__header small { color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: 8px; letter-spacing: 0.11em; }
.console-heading strong { color: var(--landing-ink); font-family: 'Barlow Semi Condensed', sans-serif; font-size: 26px; font-weight: 550; }
.console-heading > span { padding: 5px 8px; border: 1px solid rgba(131, 205, 192, 0.18); border-radius: 3px; color: var(--landing-muted); font-family: 'IBM Plex Mono', monospace; font-size: 9px; }
.console-metrics { display: grid; grid-template-columns: repeat(3, 1fr); gap: 10px; margin-top: 26px; }
.console-metrics > div { display: grid; gap: 7px; padding: 15px 13px 13px; border: 1px solid rgba(131, 205, 192, 0.15); border-radius: 4px; background: rgba(255, 255, 255, 0.025); }
.console-metrics small { color: var(--landing-dim); font-size: 10px; }
.console-metrics strong { color: #effdfa; font-family: 'Barlow Semi Condensed', sans-serif; font-size: 27px; font-weight: 500; letter-spacing: -0.02em; }
.console-metrics strong span { margin-left: 3px; color: var(--landing-muted); font-family: inherit; font-size: 14px; }
.metric-up, .metric-warn { font-family: 'IBM Plex Mono', monospace; font-size: 8px; }
.metric-up { color: var(--landing-accent); }
.metric-warn { color: var(--landing-orange); }
.console-chart { margin-top: 17px; padding: 16px 14px 10px; border: 1px solid rgba(131, 205, 192, 0.15); border-radius: 4px; background: rgba(3, 18, 25, 0.26); }
.console-chart__label { display: flex; justify-content: space-between; }
.console-chart__label small { color: var(--landing-dim); font-size: 9px; }
.console-chart svg { display: block; width: 100%; height: 122px; margin-top: 15px; overflow: visible; }
.chart-fill { fill: url(#flowFill); }
.chart-line { fill: none; stroke: var(--landing-accent); stroke-linecap: round; stroke-width: 2; }
.chart-point { fill: var(--landing-accent); stroke: rgba(97, 225, 193, 0.28); stroke-width: 7; }
.console-chart__axis { display: flex; justify-content: space-between; color: #5e7e7b; font-family: 'IBM Plex Mono', monospace; font-size: 8px; }
.console-status-row { display: flex; flex-wrap: wrap; justify-content: space-between; gap: 10px; margin-top: 18px; color: #8fb1ad; font-family: 'IBM Plex Mono', monospace; font-size: 8px; }
.status-dot { display: inline-block; width: 5px; height: 5px; margin-right: 5px; border-radius: 50%; }
.status-dot--good { background: var(--landing-accent); }
.status-dot--accent { background: var(--landing-orange); }
.signal-strip { display: grid; width: min(1180px, calc(100% - 48px)); min-height: 100px; margin: 0 auto; grid-template-columns: 145px 185px 190px 1fr; align-items: center; border-top: 1px solid var(--landing-line); border-bottom: 1px solid var(--landing-line); }
.signal-strip > div { display: grid; gap: 5px; padding: 0 23px; border-right: 1px solid var(--landing-line); }
.signal-strip strong { color: var(--landing-accent); font-family: 'Barlow Semi Condensed', sans-serif; font-size: 28px; font-weight: 500; }
.signal-strip span { color: var(--landing-muted); font-size: 11px; }
.signal-strip__note { color: var(--landing-dim) !important; font-size: 12px !important; line-height: 1.6; }
.landing-section { width: min(1180px, calc(100% - 48px)); margin: 0 auto; padding: 152px 0; }
.section-intro h2 { margin: 22px 0 0; color: var(--landing-ink); font-family: 'Barlow Semi Condensed', sans-serif; font-size: clamp(42px, 5vw, 65px); font-weight: 550; letter-spacing: -0.035em; line-height: 1.01; }
.section-intro p { max-width: 490px; margin: 24px 0 0; color: var(--landing-muted); font-size: 15px; line-height: 1.8; }
.capability-grid { display: grid; grid-template-columns: repeat(3, 1fr); gap: 13px; margin-top: 57px; }
.capability-card { min-height: 350px; padding: 25px 24px 22px; border: 1px solid var(--landing-line); border-radius: 5px; background: linear-gradient(150deg, rgba(14, 54, 60, 0.75), rgba(8, 30, 37, 0.62)); }
.capability-card--2 { background: linear-gradient(150deg, rgba(12, 55, 58, 0.83), rgba(8, 31, 38, 0.62)); }
.capability-card--3 { background: linear-gradient(150deg, rgba(34, 52, 53, 0.85), rgba(13, 29, 36, 0.62)); }
.capability-card__top { display: flex; align-items: center; justify-content: space-between; color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: 10px; }
.capability-card__top .el-icon { display: grid; width: 34px; height: 34px; place-items: center; border: 1px solid rgba(97, 225, 193, 0.35); border-radius: 4px; color: var(--landing-accent); font-size: 17px; }
.capability-card h3 { margin: 54px 0 0; color: var(--landing-ink); font-family: 'Barlow Semi Condensed', sans-serif; font-size: 28px; font-weight: 550; }
.capability-card p { min-height: 52px; margin: 11px 0 18px; color: var(--landing-muted); font-size: 12px; line-height: 1.65; }
.capability-card ul { display: grid; gap: 9px; margin: 0; padding: 17px 0 20px; border-top: 1px solid var(--landing-line); list-style: none; }
.capability-card li { display: flex; align-items: center; gap: 8px; color: #b2cbc7; font-family: 'IBM Plex Mono', monospace; font-size: 10px; }
.capability-card li span { width: 4px; height: 4px; border-radius: 50%; background: var(--landing-accent); }
.card-link, .text-link { display: inline-flex; align-items: center; gap: 6px; color: var(--landing-accent); font-size: 11px; font-weight: 600; text-decoration: none; }
.card-link:hover, .text-link:hover { color: #b1f7e6; }
.edge-section { display: grid; grid-template-columns: 1.04fr 0.96fr; gap: 80px; align-items: center; padding-top: 134px; }
.edge-diagram { position: relative; min-height: 470px; }
.diagram-orbit { position: absolute; border: 1px solid rgba(97, 225, 193, 0.2); border-radius: 50%; transform: rotate(-28deg); }
.diagram-orbit--one { inset: 43px 32px 49px 17px; }
.diagram-orbit--two { inset: 96px 74px 101px 62px; border-color: rgba(234, 176, 122, 0.24); transform: rotate(39deg); }
.diagram-lines { position: absolute; inset: 0; }
.diagram-lines span { position: absolute; top: 50%; left: 50%; width: 43%; height: 1px; transform-origin: left center; background: linear-gradient(90deg, rgba(97, 225, 193, 0.55), transparent); }
.diagram-lines span:nth-child(1) { transform: rotate(-28deg); }.diagram-lines span:nth-child(2) { transform: rotate(37deg); }.diagram-lines span:nth-child(3) { transform: rotate(144deg); }.diagram-lines span:nth-child(4) { transform: rotate(205deg); }
.diagram-core { position: absolute; top: 50%; left: 50%; display: grid; width: 122px; height: 122px; place-content: center; transform: translate(-50%, -50%); border: 1px solid rgba(97, 225, 193, 0.7); border-radius: 50%; background: radial-gradient(circle, rgba(97, 225, 193, 0.18), rgba(6, 30, 36, 0.95) 68%); box-shadow: 0 0 0 17px rgba(97, 225, 193, 0.045), 0 0 60px rgba(97, 225, 193, 0.17); text-align: center; }
.diagram-core span { color: var(--landing-accent); font-family: 'IBM Plex Mono', monospace; font-size: 25px; font-weight: 600; }.diagram-core small { color: var(--landing-muted); font-family: 'IBM Plex Mono', monospace; font-size: 8px; line-height: 1.4; }
.diagram-node { position: absolute; display: grid; min-width: 116px; gap: 4px; padding: 11px 12px; border: 1px solid rgba(131, 205, 192, 0.2); border-radius: 4px; background: rgba(11, 42, 49, 0.8); box-shadow: 0 14px 30px rgba(0, 0, 0, 0.18); }.diagram-node span { color: var(--landing-orange); font-family: 'IBM Plex Mono', monospace; font-size: 8px; }.diagram-node strong { color: var(--landing-ink); font-family: 'Barlow Semi Condensed', sans-serif; font-size: 16px; font-weight: 550; }.diagram-node small { color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: 8px; }
.diagram-node--a { top: 31px; left: 31px; }.diagram-node--b { top: 49px; right: 17px; }.diagram-node--c { right: 0; bottom: 38px; }.diagram-node--d { bottom: 26px; left: 25px; }
.edge-section__copy { padding-bottom: 12px; }.edge-facts { display: grid; gap: 13px; margin-top: 32px; }.edge-facts div { display: grid; grid-template-columns: 120px 1fr; align-items: center; padding-top: 13px; border-top: 1px solid var(--landing-line); }.edge-facts strong { color: var(--landing-accent); font-family: 'IBM Plex Mono', monospace; font-size: 11px; }.edge-facts span { color: var(--landing-muted); font-family: 'IBM Plex Mono', monospace; font-size: 9px; }
.release-section { display: grid; grid-template-columns: 0.82fr 1.18fr; align-items: center; gap: 105px; }.release-board { border: 1px solid rgba(131, 205, 192, 0.24); border-radius: 6px; background: rgba(12, 41, 47, 0.82); box-shadow: 0 25px 60px rgba(0, 0, 0, 0.2); }
.release-board__head { display: flex; align-items: center; justify-content: space-between; padding: 17px 19px; border-bottom: 1px solid var(--landing-line); color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: 8px; letter-spacing: 0.07em; }.release-board__status { display: inline-flex; align-items: center; gap: 7px; color: var(--landing-accent); }.release-board__status i { display: inline-block; width: 5px; height: 5px; box-shadow: 0 0 0 3px rgba(97, 225, 193, 0.11); }
.release-board__timeline { display: grid; padding: 12px 19px 6px; }.timeline-item { position: relative; display: grid; grid-template-columns: 26px 1fr auto; align-items: center; gap: 12px; min-height: 76px; border-bottom: 1px solid rgba(131, 205, 192, 0.1); }.timeline-item:last-child { border-bottom: 0; }.timeline-marker { display: grid; width: 22px; height: 22px; place-items: center; border: 1px solid rgba(141, 195, 185, 0.28); border-radius: 50%; color: var(--landing-dim); font-size: 12px; }.timeline-item--done .timeline-marker { border-color: rgba(97, 225, 193, 0.56); color: var(--landing-accent); }.timeline-item--active .timeline-marker { border-color: var(--landing-orange); box-shadow: 0 0 0 4px rgba(234, 176, 122, 0.1); }.timeline-item--active .timeline-marker i { width: 6px; height: 6px; border-radius: 50%; background: var(--landing-orange); }.timeline-item div { display: grid; gap: 5px; }.timeline-item strong { color: var(--landing-ink); font-size: 13px; font-weight: 600; }.timeline-item small, .timeline-item b { color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: 8px; font-weight: 400; }.timeline-item b { color: var(--landing-muted); }
.release-board__footer { display: flex; gap: 21px; padding: 15px 19px; border-top: 1px solid var(--landing-line); color: var(--landing-muted); font-family: 'IBM Plex Mono', monospace; font-size: 8px; }.release-board__footer span { display: inline-flex; align-items: center; gap: 6px; }.release-board__footer .el-icon { color: var(--landing-accent); font-size: 13px; }
.demo-section { display: grid; width: min(1180px, calc(100% - 48px)); margin: 0 auto; grid-template-columns: 1fr 0.8fr; align-items: center; gap: 84px; padding: 60px 64px; border: 1px solid rgba(97, 225, 193, 0.26); border-radius: 6px; background: radial-gradient(circle at 82% 15%, rgba(97, 225, 193, 0.19), transparent 39%), linear-gradient(122deg, #0e3e43, #0b2931 64%, #0d2531); box-shadow: 0 30px 80px rgba(0, 0, 0, 0.18); }.section-kicker--light { color: #a4f0dd; }.section-kicker--light span { color: #f0c090; }.demo-section h2 { margin: 21px 0 0; color: #effdfa; font-family: 'Barlow Semi Condensed', sans-serif; font-size: clamp(38px, 4.2vw, 57px); font-weight: 550; letter-spacing: -0.035em; line-height: 1.02; }.demo-section p { max-width: 480px; margin: 22px 0 0; color: rgba(222, 247, 240, 0.72); font-size: 13px; line-height: 1.8; }.button--light { margin-top: 28px; background: #e6fff7; color: #0b4e40; }.button--light:hover { background: #ffffff; }
.demo-credentials { padding: 26px 25px 23px; border: 1px solid rgba(155, 226, 211, 0.25); border-radius: 5px; background: rgba(4, 26, 32, 0.46); }.demo-credentials__header { display: flex; align-items: center; gap: 11px; padding-bottom: 18px; border-bottom: 1px solid rgba(155, 226, 211, 0.18); }.demo-credentials__lock { display: grid; width: 34px; height: 34px; place-items: center; border: 1px solid rgba(97, 225, 193, 0.4); border-radius: 4px; color: var(--landing-accent); }.demo-credentials__header div { display: grid; gap: 4px; }.demo-credentials__header strong { color: var(--landing-ink); font-family: 'Barlow Semi Condensed', sans-serif; font-size: 21px; font-weight: 550; }.demo-credentials__live { display: inline-flex; align-items: center; gap: 6px; margin-left: auto; color: var(--landing-accent); font-family: 'IBM Plex Mono', monospace; font-size: 8px; }.demo-credentials__live i { display: inline-block; width: 5px; height: 5px; box-shadow: 0 0 0 3px rgba(97, 225, 193, 0.1); }.credential-row { display: grid; grid-template-columns: 42px 1fr; align-items: center; gap: 10px; padding: 15px 0 0; }.credential-row span { color: var(--landing-dim); font-size: 11px; }.credential-row code { color: #d8f7ed; font-family: 'IBM Plex Mono', monospace; font-size: 11px; }.demo-credentials > p { margin: 20px 0 0; color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: 9px; line-height: 1.65; }
.ecosystem-section { display: grid; grid-template-columns: 0.8fr 1.2fr; align-items: start; gap: 83px; padding-bottom: 142px; }.ecosystem-section__heading p { max-width: 390px; }.ecosystem-grid { display: grid; grid-template-columns: repeat(2, 1fr); gap: 12px; padding-top: 9px; }.ecosystem-card { min-height: 161px; padding: 20px 19px; border: 1px solid var(--landing-line); border-radius: 4px; background: rgba(9, 36, 44, 0.6); color: inherit; text-decoration: none; transition: border-color 180ms ease, background 180ms ease, transform 180ms ease; }.ecosystem-card:hover { border-color: rgba(97, 225, 193, 0.58); background: rgba(13, 55, 60, 0.76); transform: translateY(-3px); }.ecosystem-card--2 { background: rgba(14, 38, 47, 0.66); }.ecosystem-card--3 { background: rgba(21, 39, 45, 0.7); }.ecosystem-card--4 { background: rgba(12, 47, 53, 0.72); }.ecosystem-card__top { display: flex; justify-content: space-between; color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: 8px; letter-spacing: 0.08em; }.ecosystem-card__top .el-icon { color: var(--landing-accent); font-size: 14px; }.ecosystem-card strong { display: block; margin-top: 30px; color: var(--landing-ink); font-family: 'Barlow Semi Condensed', sans-serif; font-size: 26px; font-weight: 550; }.ecosystem-card p { margin: 7px 0 0; color: var(--landing-muted); font-size: 11px; line-height: 1.55; }
.landing-footer { border-top: 1px solid var(--landing-line); background: rgba(4, 19, 25, 0.86); }.landing-footer__main, .landing-footer__bottom { display: flex; width: min(1180px, calc(100% - 48px)); margin: 0 auto; }.landing-footer__main { min-height: 180px; align-items: center; justify-content: space-between; gap: 40px; }.landing-footer__brand { display: grid; gap: 12px; }.landing-footer__brand .landing-brand__logo { width: 132px; }.landing-footer__brand p { margin: 0; color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: 9px; line-height: 1.6; }.landing-footer__nav { display: flex; flex-wrap: wrap; gap: 21px; }.landing-footer__nav a { display: inline-flex; align-items: center; gap: 5px; color: var(--landing-muted); font-size: 11px; text-decoration: none; }.landing-footer__nav a:hover { color: var(--landing-accent); }.landing-footer__nav .el-icon { font-size: 12px; }.landing-footer__meta { display: grid; gap: 7px; color: var(--landing-dim); font-family: 'IBM Plex Mono', monospace; font-size: 8px; text-align: right; }.landing-footer__bottom { justify-content: space-between; gap: 20px; padding: 16px 0 22px; border-top: 1px solid rgba(131, 205, 192, 0.1); color: #54716f; font-family: 'IBM Plex Mono', monospace; font-size: 8px; }
@media (max-width: 980px) { .landing-header__inner { gap: 18px; }.landing-brand { min-width: auto; }.landing-brand__descriptor { display: none; }.landing-nav { gap: 14px; }.landing-hero { grid-template-columns: 1fr; gap: 58px; padding-top: 70px; }.landing-hero__copy { max-width: 730px; }.hero-console { max-width: 720px; }.signal-strip { grid-template-columns: repeat(3, 1fr); }.signal-strip__note { display: none !important; }.edge-section, .release-section, .ecosystem-section { grid-template-columns: 1fr; gap: 40px; }.edge-diagram { min-height: 420px; max-width: 620px; }.release-section .section-intro { max-width: 620px; }.ecosystem-section { gap: 42px; } }
@media (max-width: 700px) { .landing-header__inner, .landing-hero, .signal-strip, .landing-section, .landing-footer__main, .landing-footer__bottom { width: min(100% - 32px, 560px); }.landing-header__inner { min-height: 64px; }.landing-nav { display: none; }.landing-header__actions { margin-left: auto; }.demo-chip { display: none; }.landing-hero { min-height: auto; padding: 58px 0 55px; }.landing-hero h1 { font-size: clamp(47px, 13vw, 68px); }.landing-hero__lead { font-size: 15px; }.hero-console { transform: none; }.hero-console__body { grid-template-columns: 42px 1fr; min-height: 360px; }.hero-console__content { padding: 21px 16px 18px; }.console-heading strong { font-size: 21px; }.console-metrics { gap: 6px; }.console-metrics > div { padding: 10px 8px; }.console-metrics strong { font-size: 22px; }.console-status-row { display: grid; gap: 7px; }.signal-strip { grid-template-columns: repeat(3, 1fr); min-height: 87px; }.signal-strip > div { padding: 0 10px; }.signal-strip strong { font-size: 23px; }.signal-strip span { font-size: 9px; }.landing-section { padding: 100px 0; }.section-intro h2 { font-size: 43px; }.capability-grid, .ecosystem-grid { grid-template-columns: 1fr; }.capability-card { min-height: 0; }.edge-diagram { min-height: 350px; transform: scale(0.82); transform-origin: center left; margin-right: -70px; }.diagram-node--a { left: 4px; }.diagram-node--b { right: 0; }.release-board__footer { gap: 10px; }.release-board__footer span { font-size: 7px; }.demo-section { width: min(100% - 32px, 560px); grid-template-columns: 1fr; gap: 33px; padding: 36px 24px; }.demo-section h2 { font-size: 42px; }.ecosystem-section { padding-bottom: 100px; }.landing-footer__main { display: grid; gap: 30px; padding: 38px 0; }.landing-footer__meta { text-align: left; }.landing-footer__bottom { display: grid; gap: 8px; } }
@media (prefers-reduced-motion: reduce) { .hero-console, .button, .ecosystem-card { transition: none; } }
</style>
