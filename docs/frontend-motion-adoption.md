# IoTSharp 前端体验改造采用说明

本次以 IoTSharp 现有 Vue 3、Vite、Element Plus 和设计令牌为基线，对指定项目进行用途分析，并把适合控制平面的能力接入运行概览和公开入口。

## 采用结果

| 项目 | 适用价值 | 当前处理 |
| --- | --- | --- |
| [liquid-glass-react](https://github.com/rdev/liquid-glass-react) | 顶栏、主题选择器和浮层的亚克力材质 | 沿用 IoTSharp 已有的 `backdrop-filter` 浮层规则，并保留实色降级。数据表格、告警和表单不使用透明折射。 |
| [motion](https://github.com/motiondivision/motion) | 轻量的 DOM 入场、状态变化和可取消动画 | 运行概览指标使用 `motion/mini` 做一次性入场。动画检查 `prefers-reduced-motion`，卸载时停止播放。 |
| [number-flow](https://github.com/barvian/number-flow) | 设备数量、规则数量和事件数量的连续变化 | 使用 `@number-flow/vue` 绑定真实数值。缺测仍显示占位，0 保留，格式化固定为 `zh-CN`。 |
| [dnd-kit](https://github.com/clauderic/dnd-kit) | 可访问拖放、拖柄和键盘排序 | 已安装 `@dnd-kit/vue` 与 `@dnd-kit/helpers`。暂不把它用于业务指标排序，因为平台排序还需要权限、并发和审计契约。后续适合接入用户可保存的工作台编排。 |
| [animate-ui](https://github.com/imskyleen/animate-ui) | Vue/React 交互配方、状态按钮、列表和过渡规则 | 已安装本机技能。其动效原则用于本次的可取消、减弱动效和状态优先判断，现有 Element Plus 组件继续作为实现基础。 |
| [react-bits](https://github.com/DavidHDev/react-bits) | 背景、文字揭示和交互展示组件 | 已安装本机技能。其视觉组件主要面向 React，IoTSharp 只吸收分层背景、清晰动线和适度动效，避免把营销型组件直接搬进运维工作区。 |
| [magicui](https://github.com/magicuidesign/magicui) | 可组合的展示组件和动效范式 | 已安装本机技能。组件注册机制与当前 Vue/Element Plus 体系不一致，本次不引入第二套组件库。 |
| [bezier-easing](https://github.com/gre/bezier-easing) | 在 JS、SVG 和 CSS 之间复用同一条缓动曲线 | 运行概览使用 `(0.16, 1, 0.3, 1)` 生成 Motion 缓动函数，并在令牌中登记同一 CSS 曲线。 |

## 本次界面变化

- 运行概览六项指标从静态格式化文本改为 NumberFlow。接口返回新数值时保留原指标位置并平滑过渡，`null` 仍显示 `—`。
- 运行概览首次进入时使用一次性指标入场动画。动画只操作 `opacity` 和 `transform`，遵守减弱动效偏好，并在组件卸载时取消。
- 首页控制平面预览把 `LIVE` 改成 `演示图`，并在辅助标签中明确这是静态预览，避免把公开入口的合成画面误读为运行时状态。
- 增加动效令牌，继续由 `ClientApp/src/theme/iotsharp-tokens.scss` 作为唯一尺寸和动效值来源。

## 边界与验证

React 专用项目的源码和组件没有复制到 IoTSharp。IoTSharp 保持 Element Plus 作为组件基础，玻璃效果只用于浮层和导航，业务事实使用不透明表面。拖放要等到出现有明确业务含义的用户可排序对象后再接入。

验证使用 `ClientApp` 的本地合成数据和 `design-check.json`，覆盖运行概览的 390、768、1440 宽度、首页两种宽度、三套主题、主题选择器和登录页。现场接口、真实设备和生产运行状态不属于本次前端视觉验证范围。

## 现场讲解者人物

首页人物采用 Publishing 中 SonnetDB 当前活动人物 `SH-20261113-PLATINUM`。人物档案位于 `D:/source/IoTSharp.Publishing/projects/sonnetdb/blogs/character-profile.md`，当前整身和面部参考由该项目 manifest 管理。本次只复用已审核的主题图，没有重新生成面部，也没有改变 Publishing 中的 canonical 人物档案。

复制到 IoTSharp 首页的两张图如下。

- `ClientApp/public/illustrations/sonnetdb-field-guide-hero.jpg` 来源为 `remote-ado-ef.jpg`，SHA-256 为 `ef408a7710b3d281e6dd2ec516cb260788f192351e44130fd0f0323ccc7a2bb4`
- `ClientApp/public/illustrations/sonnetdb-field-guide-stage.jpg` 来源为 `release-scope.jpg`，SHA-256 为 `9406da05d49703151339649188cd4e4d7259fac2e2b4282a55587f32d80f6b87`

首屏使用横向工作台场景，人物和数据链路同时可见。讲解区使用全身场景，补充 Product、Device、Gateway 和 EdgeNode 的对象边界。两张图都明确作为品牌主题示意图使用，页面不把图中设备、状态或链路当作实时监控证据。
