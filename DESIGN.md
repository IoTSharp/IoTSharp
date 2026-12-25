---
name: IoTSharp XJETC Ops Acrylic Control Plane
description: 面向物联网接入、规则与边缘运维的高密度控制台设计系统
colors:
  theme-accent: "#087F74"
  theme-tint: "#DCE9EF"
  deep-sea-navigation: "#112C39"
  deep-sea-profile: "#087F74"
  deep-sea-inbox: "#315EB2"
  warm-stone-navigation: "#4E4038"
  warm-stone-profile: "#3C6B4E"
  warm-stone-inbox: "#9A492F"
  night-indigo-navigation: "#11182C"
  night-indigo-profile: "#58D7D1"
  night-indigo-inbox: "#B8A4FC"
  ink: "#163140"
  text: "#163140"
  text-muted: "#516D7A"
  surface: "#FFFFFF"
  page: "#EAF1F4"
  border: "#D5E1E7"
  success: "#157347"
  warning: "#A85D00"
  danger: "#BD3E3E"
  info: "#24566B"
typography:
  display:
    fontFamily: "Segoe UI Variable Display, Segoe UI, PingFang SC, Microsoft YaHei, sans-serif"
    fontSize: "32px"
    fontWeight: 700
    lineHeight: 1.12
    letterSpacing: "normal"
  body:
    fontFamily: "Segoe UI Variable Text, Segoe UI, PingFang SC, Microsoft YaHei, sans-serif"
    fontSize: "14px"
    fontWeight: 400
    lineHeight: 1.55
    letterSpacing: "normal"
  label:
    fontFamily: "Segoe UI Variable Text, Segoe UI, PingFang SC, Microsoft YaHei, sans-serif"
    fontSize: "12px"
    fontWeight: 600
    lineHeight: 1.35
    letterSpacing: "normal"
rounded:
  small: "4px"
  control: "6px"
  panel: "8px"
  pill: "999px"
spacing:
  page-gutter: "24px"
  tablet-gutter: "16px"
  phone-gutter: "12px"
  topbar: "64px"
  nav-expanded: "224px"
  nav-collapsed: "64px"
components:
  button-primary:
    backgroundColor: "{colors.theme-accent}"
    textColor: "{colors.surface}"
    rounded: "{rounded.control}"
    padding: "8px 16px"
  button-quiet:
    backgroundColor: "{colors.theme-tint}"
    textColor: "{colors.ink}"
    rounded: "{rounded.control}"
    padding: "8px 12px"
  input:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.text}"
    rounded: "{rounded.control}"
    padding: "10px 12px"
  card:
    backgroundColor: "{colors.surface}"
    textColor: "{colors.text}"
    rounded: "{rounded.panel}"
    padding: "16px"
---

## Overview

### 产品与体系选择

[产品定位](PRODUCT.md)要求运维人员、实施人员、租户管理员能连续扫描设备状态、采集情况与发布证据，也能在手机上查询和应急。**IoTSharp 沿用 XJETC Ops 的三套区域主题，以 Microsoft Fluent 2 作为空间、对齐与信息层级的主参考**。Vue 3、Vite、Element Plus、Fast Crud 继续负责实现。选择这一组合是因为既有桌面工具栏、Windows 字体、区域配色与高密度表格需要稳定的工作区和键盘操作。无需安装第二套 UI 组件库。

### 六套原文的采用范围

| 官方依据 | 对 IoTSharp 的决定 |
| --- | --- |
| [Fluent 2 Layout](https://fluent2.microsoft.design/layout) | 采用 4px 主节奏，图标等紧密关系用 2/6/10px 微调，按文本基线和控件中心对齐，工作区以 12 份组织。 |
| [Apple HIG Layout](https://developer.apple.com/design/human-interface-guidelines/layout) | 以可用窗口、文字缩放和阅读顺序复核，窄屏优先让操作与状态可见。 |
| [Material 3 典型布局](https://m3.material.io/foundations/layout/canonical-examples/overview) | 列表与详情在窄屏顺序呈现，保留操作入口。其 dp 档位不直接用作本控制台 CSS 断点。 |
| [Carbon Spacing](https://www.carbondesignsystem.com/building-blocks/foundations/spacing/overview) | 参考高密度表格的分组方法和父级控制间隔原则。业务数据面实色，区块之间留出喘息空间。 |
| [Atlassian Spacing](https://atlassian.design/foundations/spacing/) | 令牌命名和用途集中管理，页面只消费语义角色。 |
| [Ant Design Layout](https://ant.design/docs/spec/layout/) | 既有 Element Plus 的 24 份列跨度可等价表达 12 份构图。固定导航、流式主区，不导入第二套栅格 CSS。 |

本文的像素尺寸均为默认缩放下的 CSS px。侧栏、顶栏、重排阈值和工作区密度依据现有布局与实际页面测量确定。各体系官网全站的组件和原生平台约束不作为本项目依赖。

IoTSharp 的界面把平台当作生产现场的控制平面，而不是营销首页或装饰性仪表盘。深色导航轨承载领域边界，浅色工作区承载对象、状态、版本和审计证据。用户在首屏即可知道当前处于接入采集、实时规则、运维发布还是平台治理。

材质采用 XJETC Ops 的克制亚克力语言：渐变只用于导航、顶栏、工作区引导面和主要动作，表格、表单、状态和长时间阅读区域保持实色与高对比度。深海蓝绿、暖岩铜绿和夜间蓝紫三套区域主题分别为导航、工作区、资料、信箱、数据和运维定义颜色角色，切换只改变品牌表达，不改变状态语义。

**Key Characteristics:**
- 深色 224px 导航轨，64px 半透明顶栏，右侧高密度工作区
- 8px 面板、6px 控件、4px 小元素，避免叠卡和过度圆角
- 明确的 Product、Device、Asset、Gateway、EdgeNode、Collection Template 领域语言
- 语义状态分为成功、警告、失败、信息四类

## Colors

主题颜色由 `ClientApp/src/theme/themes.ts` 写入 CSS 变量，默认使用深海蓝绿。区域主题使用深色导航锚点、实色工作面和功能色，避免单一主色贯穿整页。

### Primary
- **动态深色锚点** (`--iotsharp-theme-dark`): 当前主题的主色，承载导航渐变、主要按钮、链接和焦点环。
- **动态浅色陪衬** (`--iotsharp-theme-light`): 当前主题的浅色层，用于选中项、安静背景和主题样本的第二色块。

### Secondary
- **信息蓝** (`#24566B`): 说明性状态、协议提示和非阻塞信息。
- **成功绿** (`#157347`): 在线、已完成、收敛等正向状态。

### Tertiary
- **警告琥珀** (`#A85D00`): 待确认、灰度中、延迟和风险提示。
- **危险红** (`#BD3E3E`): 失败、离线、拒绝和不可逆操作提示。

### Neutral
- **页面底色** (`#EAF1F4`): 工作区背景，随主题由 `--iotsharp-page` 调整。
- **表面白** (`#FFFFFF`): 表格、表单和实体卡片的实色表面。
- **正文** (`#163140`)、**弱正文** (`#415B69`)、**次要文字** (`#516D7A`): 形成清晰的阅读层级。
- **边框** (`#D5E1E7`) 与 **强调边框** (`#C9D5D1`): 轻量分隔，避免重阴影替代结构。

### Named Rules
**The Two-Tone Rule.** 每个主题始终同时展示深色锚点和浅色陪衬。状态含义不随主题切换，颜色也不是传达状态的唯一方式。

### Theme Recipes
主题选择器展示的是完整的色彩配方，而不是单一主色替换。每套主题由以下角色共同决定界面的层次：

- `deep` 与 `dark` 负责导航、入口和主要动作的深色锚点。
- `light` 与 `surface` 负责页面底色、工作面和选中态的柔和陪衬。
- `glow` 负责背景光晕、焦点区和材质过渡。
- `signal` 与 `signalSoft` 负责指标、趋势图和信息卡片的主题化强调。
- `contrast` 负责同一组件内的第二视觉节奏，例如发布/复核或辅助趋势。

运行时由 `ClientApp/src/theme/themes.ts` 将这些角色写入 CSS 变量，登录页、仪表盘、主题选择器和后续控制台组件应优先使用派生变量，避免在局部样式里重新写死蓝色、绿色或固定渐变。成功、警告、失败和信息保留其状态语义，主题只改变组件的品牌表达和层级对比。

## Typography

**Display Font:** Segoe UI Variable Display (with Segoe UI, PingFang SC, Microsoft YaHei fallbacks)
**Body Font:** Segoe UI Variable Text (with Segoe UI, PingFang SC, Microsoft YaHei fallbacks)
**Label/Mono Font:** 使用正文族的 12px/600 标签层，不引入独立代码字体。

**Character:** Windows 11 风格的可读、紧凑和中性字形。中文与英文混排保持同一基线，字号差异来自层级而非装饰性字距。

### Hierarchy
- **Display** (700, `--iotsharp-font-display`，32px) 用于独立入口展示。公共首页的流式大标题仅用 `--iotsharp-fluid-landing-*`。
- **Headline** 使用 `--iotsharp-page-title`，桌面 24px，手机 20px。每页一个 h1，分区依次使用 h2、h3，操作按钮不抢占标题层级。
- **Title** (600, 16–18px, 1.3): 面板标题、导航上下文和表格区标题。
- **Body** (400, 14px, 1.55): 说明、表格内容和操作反馈。
- **Label** (600, 12px, 1.35): 字段名、状态标签和辅助元数据。

### Named Rules
**The Evidence First Rule.** 标题层级先说明对象和状态，再说明操作。不要用大字号制造没有数据支撑的“仪表盘气氛”。

## Layout

工作区以 [defaults.vue](ClientApp/src/layout/main/defaults.vue) 为准。展开导航宽 224，收起宽 64。主区最大宽度 1720，含两侧留边。导航占宽先扣除，剩余空间内主区居中。页签、标题、表格和顶栏菜单按钮共用起始线。沉浸式画布单独使用全部可用空间。

| 视口宽度 | 导航 / 顶栏高 | 单侧留边 | 概览六项指标 | 主体布局 |
| --- | --- | ---: | --- | --- |
| ≤ 767 | 抽屉 / 60 | 12 | 两列，每项占 6/12 | 详情纵排，工具换行，宽表格在内部滚动 |
| 768–1000 | 抽屉 / 64 | 16 | 三列，每项占 4/12 | 活跃与健康并排，实时运行中心占据第二行 |
| 1001–1160 | 侧栏 / 64 | 24 | 三列，每项占 4/12 | 活跃与健康并排，实时运行中心占据第二行 |
| ≥ 1161 | 侧栏 / 64 | 24 | 六列，每项占 2/12 | 活跃、链路、健康并排，趋势和状态详情分主次 |

- 十二份是构图比例。普通两栏、三栏、六栏使用 CSS Grid 等分，列宽为可用宽度扣除全部列槽后除以列数。已有 el-row 的列跨度分别为 12、8、4。禁止在同一层同时叠加 Grid gap 与 el-row gutter。
- 指标和紧密列表间距 8，面板间距 12 或 16，大组之间 24。文本沿起始边对齐，金额和读数使用等宽数字并沿末端对齐，图标在命中区内居中。先呈现对象与状态，再给操作，最后提供采集时间和诊断依据。
- ≤ 480px 时顶栏由菜单和工具共用一行，当前页上下文保留在标签和 h1。≤ 1000px 时登录和初始化页压缩说明区，主要操作优先。短屏允许纵向滚动。常规表格仅在宽 ≥ 768 且高 ≥ 660 时固定列表区并内滚。首页属于公开导览，保留 980、700 两个内容重排点。
- 以可用空间决定换行、堆叠和折叠。允许表格、编辑器与设计画布在内部滚动。禁止用全局 overflow 隐藏越界内容，或把表单、搜索和关键操作缩到不可点击。

## Design Tokens

唯一尺寸源是 [iotsharp-tokens.scss](ClientApp/src/theme/iotsharp-tokens.scss)。[main.ts](ClientApp/src/main.ts) 先加载 Element Plus，再加载 [theme/index.scss](ClientApp/src/theme/index.scss)。[themes.ts](ClientApp/src/theme/themes.ts) 负责区域颜色和深浅模式。深海蓝绿、暖岩铜绿、夜间蓝紫共用几何规则。夜间使用同语义的高对比状态色。

| 用途 | 令牌与规则 |
| --- | --- |
| 间距 | `--iotsharp-space-*` 的常用刻度为 2、4、6、8、10、12、16、20、24、28、32、36、40、44、48、56。64、72、80、96、112、128、144 仅供大区块或插图。子项外距由父级管理。 |
| 语义间隔 | `--iotsharp-gap-icon` 6，`--iotsharp-gap-compact` 8，`--iotsharp-gap-content` 12，`--iotsharp-panel-padding` 16，窄屏 12，`--iotsharp-section-gap` 24。 |
| 字号 | `--iotsharp-font-root` 为浏览器默认字号的 87.5%。label 12、compact 13、body 14、title 16、subtitle 18、metric 20、heading 24、headline 28、display 32 以 rem 缩放。10 仅供图内标注。 |
| 圆角 | `--iotsharp-radius-` 下 detail 2、small 4、control 6、panel 8、shell 12、pill 999。圆形头像和环形图可用 50%。 |
| 控件 | `--iotsharp-control-sm/md/lg` 对应 24/32/40，映射到 Element Plus 各规格。密集桌面工具 36。窄屏的导航按钮、认证操作与主要触控操作使用 `--iotsharp-touch` 44。图标尺寸与点击区域分别控制。 |
| 组件几何 | `--iotsharp-size-*` 保留已有编辑器、图表和专用容器的固有尺寸。流式组件使用 `--iotsharp-fluid-*`。尺寸相同但用途不同，优先使用同用途别名。避免为了单个页面增加一次性数值。 |

新增样式先找语义角色。已有角色不能表达时先记录用途和使用页面，再在尺寸入口登记、修改消费方并添加回归用例。单位为零、百分比布局、fr、内容自适应、无单位行高、描边、SVG 绘图坐标及随数据计算的画布几何按各自语义处理。Element Plus 数值列宽、动态内联表达式和脚本生成样式必须单独审核其计算结果。不得用拼接字符串或包装未登记变量绕过检查。

## Elevation & Depth

系统使用“色调分层 + 低强度阴影”的混合深度。导航和顶栏通过渐变与边界线建立层次。普通面板使用轻阴影，弹层、主题选择器和抽屉使用更高的浮层阴影与 `backdrop-filter`。毛玻璃只用于顶栏和浮层，不用于数据表格、表单或长文本区域。

### Shadow Vocabulary
- **panel** (`0 8px 22px rgba(24, 45, 39, 0.07)`): 普通工作区面板和实体卡片。
- **float** (`0 18px 42px rgba(18, 37, 31, 0.14)`): 主题选择器、抽屉和入口状态卡。
- **focus** (`0 0 0 3px rgba(var(--iotsharp-accent-rgb), 0.1)`): 键盘或输入焦点的附加环。

### Named Rules
**The Acrylic Boundary Rule.** 亚克力只表达“浮在当前上下文之上”的导航工具。业务事实必须落在不透明表面上。

## Shapes

形状语言偏向紧凑、可扫描的办公工具：面板 8px、控件 6px、小元素 4px。状态和筛选标签使用胶囊形 `999px`，仅在表达状态或选择时使用。边框为 1px 中性线，主要按钮和输入控件不使用夸张圆角。移动端入口 shell 可在窄屏去除外层圆角以贴合视口。

## Components

### Buttons
- **Shape:** 6px 控件半径，使用控件规格与对应的语义内距，主要动作保持稳定高度。
- **Primary:** `--iotsharp-accent-gradient` 或当前主题深色锚点，白色文字。用于进入、保存、发布、确认等明确动作。
- **Hover / Focus:** 主题色加深、轻微阴影和 2px 可见焦点环。减少动态效果时保留状态变化。
- **Secondary / Ghost:** 实色浅背景或透明边框，仅用于返回、筛选、取消和次要入口。

### Chips
- **Style:** `999px` 胶囊，成功/警告/危险/信息使用各自的浅色表面和实色文字。
- **State:** 选中主题、在线状态、灰度状态和过滤条件必须同时提供文字或图标语义。

### Cards / Containers
- **Corner Style:** 工作区面板 8px，入口状态卡 8px。禁止卡片套卡片。
- **Background:** 业务数据使用 `--iotsharp-surface`。引导面使用 `--iotsharp-quiet-gradient`。
- **Shadow Strategy:** 普通面板使用 panel 阴影，浮层使用 float 阴影。
- **Border:** 1px `--iotsharp-border`，状态环可使用语义色。
- **Internal Padding:** 默认 16px，窄屏 12px。

### Inputs / Fields
- **Style:** 白色实色表面、1px 边框、6px 半径，字段标签在控件上方。
- **Focus:** 主题色边框 + 3px 半透明焦点环，错误状态另外使用文字说明和危险色。
- **Error / Disabled:** 错误使用危险色和可读文本。禁用态降低对比但不隐藏字段名。

### Navigation
- **Style:** 深色垂直导航轨使用 `--iotsharp-nav-gradient`，菜单按平台领域分组。
- **Default / Hover / Active:** 默认弱白文字，悬停使用低透明主题层，当前项使用浅色陪衬和主题色文字。
- **Mobile:** 不超过 1000px 时变为带遮罩的抽屉。顶栏保留展开/收起按钮和当前页面上下文。

### Theme Picker

主题选择器呈现三套区域主题，每项同时显示导航、工作面、资料和信箱的颜色样本、主题名称和适用描述。选择后即时写入 CSS 变量并保存在本地存储。历史主题 ID 自动回退到深海蓝绿。

## Do's and Don'ts

### Do:
- **Do** 先把 Product、Device、Asset、Gateway、EdgeNode 和 Collection Template 写进页面标题、导航和详情上下文。
- **Do** 把渐变限制在导航、顶栏、入口引导面和主要动作。让表格、表单、状态和告警保持实色。
- **Do** 用状态文字、图标和语义色三者中的至少两种表达成功、告警、失败、离线和审批状态。
- **Do** 在桌面和移动端都保持 24px、16px、12px 三级页边距、可见焦点和可关闭的移动侧栏。
- **Do** 让发布任务、配置版本、OTA、回滚和审计在独立运维上下文中呈现，不塞入实时规则链。

### Don't:
- **Don't** 把 Device 当作业务树、发布范围或 Asset 的替代品。
- **Don't** 在数据密集区域使用透明玻璃、渐变文字或低对比度背景。
- **Don't** 用无意义的 eyebrow、装饰性卡片堆叠、侧边色条或系统默认大标题填充空白。
- **Don't** 新增无法由真实 API、权限和审计证据支撑的演示指标或完成状态。
- **Don't** 让主题切换改变成功、警告、失败和信息的语义颜色。


## 每次前端交付的检查流程

1. 先读 [AGENTS.md](AGENTS.md)、本文件及主题入口，使用 `$frontend-design-review`。列清受影响路由、组件调用方、交互状态与视口。改版前先用可复现数据留基线。只保留脱敏截图。
2. 在 `ClientApp` 目录运行 `npm run test:design` 或 `npm run build`。正常 npm 构建的 prebuild 自动执行 [令牌测试](ClientApp/tests/design-tokens.cjs)。测试扫描 src 内 Vue 样式、常见内联样式、CSS 和 SCSS，检查尺寸字面量、本地覆盖、未知变量和部分任意值类。直接执行 vite build 不触发 npm prebuild。模板中的数值组件参数、脚本拼接和第三方样式另做计算值检查。
3. 在 [design-check.json](design-check.json) 登记受影响的路由、宽度和状态。在 [浏览器测试](ClientApp/tests/design-visual.cjs) 添加路由对应的可见选择器、合成数据及几何断言。新页面必须实际渲染自己的路由。共用外壳改动至少覆盖入口、认证、运行概览、设备健康、租户设置和三套主题。
4. 使用可用的 Playwright 测试环境。Windows 默认使用已安装 Edge，指定其他已装通道可临时设置 PW_CHANNEL。项目或测试运行时需提供 Playwright，必要时为本次命令设置 NODE_PATH。测试使用本地构建产物，拦截数据请求并拒绝外部访问，不连接真实设备和生产 API。
5. 在 `ClientApp` 使用下列命令。每次选取新的输出目录，命令最后可以指定一个或多个清单 ID，省略时全量执行。单批至多 36 个状态，内部超时 140 秒，外层建议 180 秒。超过限制分组运行，Ctrl+C 可取消。

```text
npm run build
npm run test:visual -- dist test-results/design-smoke dashboard-390
npm run test:visual -- dist test-results/design-review
```

6. 打开每张 PNG 和同目录 report.json。核对页眉与主区边线、组内与组间空白、双状态面板的顶边和跨栏位置、标题顺序、按钮可达性、窄屏横向溢出、表格内部滚动、抽屉和弹层遮挡。再测长文本、键盘焦点、字体放大和实际用到的错误、加载、空态。脚本的 passed 仅表示所列断言通过，visualReview 字段提醒另作目视确认。
7. 发现问题先修复公共来源，再复验失败状态和关联路由，不降低阈值。交付时给出截图、修复前后数据、使用的浏览器和未验证范围。合成业务数据仅用于页面验证。未取得实际接口、现场设备或发布证据时分别记录 NOT_RUN、UNKNOWN 或 BLOCKED。
