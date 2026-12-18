# Windows 原生界面对齐验收

外观和交互基线是实际发布的 Flutter Windows 版 [v0.17.8](https://github.com/RoaycL/Viora/releases/tag/v0.17.8)，提交 `bff4dbf6e10d79bee4f220e919477af76dce3feb`。仓库截图是视觉锚点，遇到差异以该提交的 Windows 分支代码和同状态下的旧版实画为准。Windows 有 2240 设计宽度、最小 0.6 缩放，默认 1600×900、最小 960×540；不套用电视顶部导航的设计。原生的本地文件与调试入口不是重画首页的依据。

在同分辨率、系统缩放、主题、窗口状态和合成内容下，留存**旧版和原生**的 1600×900、960×540 对照截图；另测 125% DPI 及全屏。还没有功能或数据的状态不以假卡片、占位按钮或硬编码海报冒充。检查键鼠焦点、点击、返回，及它们对现有播放流程的影响。

| 场景 | 旧版对照 | 达标要求 |
| --- | --- | --- |
| 主窗口与导航 | [首页](screenshots/home.jpg)；`lib/app/window_frame.dart`、`lib/app/shell.dart`、`lib/ui/nav/side_nav_rail.dart` | 同样的悬浮窄栏、展开不推内容、应用标题栏、时钟与搜索、图标顺序、鼠标/键盘反馈。 |
| 首页和片库 | [首页内容](screenshots/home_rows.jpg)；`lib/features/home/home_page.dart`、`home_hero.dart`、`lib/features/library/library_page.dart` | 背景贯穿、渐隐、Hero、相同海报比例和布局；空首页、已有服务器、加载及错误分别对照。 |
| 详情与片源 | [详情](screenshots/detail.jpg)；`lib/features/detail/item_detail_page.dart` 等 | 大标题、元信息、主要按钮和版本/剧集放在相同位置；保持返回时的标签和焦点。 |
| 设置 | [设置](screenshots/settings_sync.jpg)；`lib/features/settings/settings_page.dart` | 左侧分类和右侧内容、标题层级、圆角背景、行高、开关和确认弹窗一致。 |
| 播放器 | [播放](screenshots/player_none.jpg)、[片源](screenshots/player_sources.jpg)；`lib/features/player/player_osd.dart`、`player_page.dart` | 视频铺满，顶底渐隐；关闭、标题、时钟、原版顺序的按钮，时间/细进度线、悬停、菜单、倍速、字幕、全屏和小窗对照。同样的 5 秒隐去和暂停/菜单状态。 |

第一批播放器代码只对齐整窗画布、顶栏和控制层尺寸/计时。仍用原生系统传输栏保持实际播放操作；不能把这一批算作旧版完整播放器界面。还需原版的自绘控制栏、所有状态和功能对照。已有 Windows x64 便携包是功能预览，不是外观候选。后续发布和卸载 Flutter 须另验收，不从一次局部截图或 CI 通过推断。
