<div align="center">

<img src="./NPS_NotchPeninsula-logo.ico" alt="NotchPeninsula" width="180" />

<h1>NotchPeninsula</h1>

<p>专为 Windows 而生的刘海屏/灵动岛组件，极致内存占用与性能</p>

![Windows](https://img.shields.io/badge/Windows-10%2F11-0078D6?logo=windows\&logoColor=white)
![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4?logo=dotnet&logoColor=white)
![C#](https://img.shields.io/badge/C%23-14.0-239120?logo=csharp&logoColor=white)
![NAudio](https://img.shields.io/badge/NAudio-2.2-5C2D91)
![SkiaSharp](https://img.shields.io/badge/SkiaSharp-2.88-8A2BE2)
![Version](https://img.shields.io/github/v/release/GEORGEWWWU/NotchPeninsula?style=flat-square&label=Version&color=2ea44f)
![License](https://img.shields.io/badge/License-Apache%202.0-green.svg)

<p>

  <a href="https://nps.georgewu.top/">官方网站</a> &nbsp; | &nbsp;
  <a href="https://github.com/GEORGEWWWU/NotchPeninsula/wiki">进阶玩法</a> &nbsp; | &nbsp;
  <a href="https://github.com/GEORGEWWWU/NotchPeninsula/releases/latest">下载地址</a> &nbsp; | &nbsp;
  想获取最新测试版？加入
  <a href="https://qm.qq.com/cgi-bin/qm/qr?k=i70z7rbl-VWpejQugvlXeARDUjwP7sIW\&jump_from=webapi\&authKey=b6Pj6zLuuCINDhafPJRttePdy3D45vvtWzcZ109LWoWYXkcKo8bNWI7fMhr+yV87" target="\_blank">QQ交流群：1080730621</a>

</p>

<img width="100%" alt="NotchPeninsula 项目展示组件展示" src="https://github.com/user-attachments/assets/88150409-d532-486b-8b92-853aebab1165" />
<img width="80%" alt="全新沉浸模式" src="https://github.com/user-attachments/assets/c39e91e9-80a6-4273-ba92-486a09b6b744" />
<img width="100%" alt="NotchPeninsula 封面 1 3 0 效果" src="https://github.com/user-attachments/assets/b80857fa-58a5-4379-8f1c-cf75db704ab1" />

</div>

## 🆕 第三代灵动岛

经过前两代灵动岛，NSD、NPS（本项目）的迭代，我决定用 Rust 做第三代灵动岛，弥补以前的遗憾，以及实现那些看似触手可及的功能。

**第三代灵动岛 Wacisland 使用 Rust + D3D11 开发， 延续了 "极致性能、极低内存占用" 的核心理念，100% GPU硬件加速，彻底告别 WebView 内存膨胀与 CPU 软件渲染卡顿。**

🔗 项目链接：[https://github.com/GEORGEWWWU/Wacisland](https://github.com/GEORGEWWWU/Wacisland)

👉 Wacisland 已经进入稳定阶段，并正准备开放插件市场，若您需要更流畅的体验和更低的资源占用，可以试试 Wacisland 。

**当然，NotchPeninsula 作为第二代灵动岛，它拥有强大的插件系统，并兼容岛仔 JS 插件，本项目也会一直维护、优化，欢迎体验！**

## 项目概览

NotchPeninsula 是面向 Win 10/11 的「刘海屏」桌面小组件，基于 Win32 + SkiaSharp + NAudio：在桌面顶部生成一条轻量透明悬浮区域，集中承载系统媒体、通知与音频可视化。

- 媒体状态、歌词（译文 / 逐字）与实时频谱
- Windows Toast 通知（缩略 / 紧凑 / 完整三档）与提示音
- 蓝牙 / 2.4G / 有线外设电量常驻显示，设备插拔即时感知
- 待机 / 静默模式、自动隐藏、置顶、鼠标穿透、自动更新
- 可安装第三方 DLL 插件，支持组件、详情页、提醒与自定义窗口
- MSP 接入（实验性）：外部程序可弹通知、查询并控制媒体
- 首次启动引导向导，常用项一次配好

## 功能特性

| 模块 | 说明 |
| --- | --- |
| **媒体控制** | 自动接管系统媒体会话，播放暂停 / 上下曲 / 拖动时间轴；音乐模式联网取歌词与封面，视频模式不联网；频谱颜色跟随封面取色（无封面时按背景明暗取色） |
| **实况窗** | 主岛左侧的圆形进度气泡，媒体可收进实况窗（封面旋转 + 进度环）；插件也能注册，在「实况窗管理」逐个开关 |
| **沉浸模式** | 专辑封面作为岛体背景：主岛折叠态、展开面板、实况窗详情页与通知期间都生效 |
| **歌词** | 支持译文与逐字歌词，岛宽随歌词自适应，展开面板内超长歌词横向滚动；可接 Just Solo LyricServer 获取时间轴与服务端频谱 |
| **音频可视化** | WASAPI Loopback 捕获系统输出，5 组频段平滑渲染，跟随系统默认输出设备 |
| **通知** | 监听 Toast 通知（默认数据库直读，可切回轮询），图标自动取应用 logo，点击唤回应用，可选提示音；USB / 2.4G / 蓝牙设备插拔 1~2 秒内在岛上弹感知条（插入与拔出都报，同一接收器的多个节点合并成一条） |
| **时间 / 硬件** | 时间日期与 CPU / 内存占用，在「显示内容」里勾选、长按 ≡ 拖拽排序；蓝牙 / 2.4G / 有线外设电量常驻岛体最右（待机态与媒体态都显示，展开面板时不占位；读不到电量的设备不占位） |
| **全局快捷键** | 媒体五动作、唤出 / 隐藏、切换静默模式；出厂全部关闭，录制期间自动挂起已注册热键 |
| **插件系统** | DLL 放入 `plugins` 即自动加载；开放组件、详情页、定时刷新、提醒、自定义窗口五类扩展点，支持文件拖放与 AutoWidth，详见[开发文档](./NPS_PluginsAPI.md)。岛仔 JS 插件同样支持：只在启动、导入或删除时加载 / 热重载，不做后台周期扫描或目录监听 |
| **外观** | 深色 / 浅色 / 跟随系统，实体 / 亚克力 / 液态玻璃（D3D12 重制版），不透明度、刘海样式、圆角、尺寸、DPI 缩放、字体替换、多显示器；打开设置时播放品牌开场分镜，动画档位分「效果为主 / 默认 / 性能为主」三档 |
| **自动隐藏 / 静默** | 焦点离开 / 暂停 / 全屏三种模式自由组合；静默模式下只有插件上报重要信息时才弹出，信息结束即隐藏；折叠态媒体支持右键展开（双击封面仍跳转应用） |
| **MSP（实验性）** | 注册为本机 MSP 节点 `notchpeninsula`，可 ping、弹通知、查询与控制媒体，[详见文档](https://github.com/GEORGEWWWU/NotchPeninsula/wiki/MSP-%E6%8E%A5%E5%85%A5%E6%96%87%E6%A1%A3) |

### 歌词 / 译文 / 封面获取顺序

**「逐字歌词」打开时（默认）—— 走两个落月源：**

- **网易云音乐播放时**：主歌词 / 译文取**落月 API（网易云）**；逐字先用它自己的，**没有才向落月 API（QQ 音乐）借**（借之前会校验两边歌词确实是同一版本）
- **其他播放器**：**落月 API（QQ 音乐） → 落月 API（网易云）** 依次兜底
- 两档落月都拿不到时，由**网易云官方歌词 → LRCLIB** 收尾（LRCLIB 只有整行歌词，逐字回退软件模拟卡拉 OK 效果）
- **封面**：上面各档顺带给出 → QQ 音乐（直连兜底） → 该程序自身的应用图标

**「逐字歌词」关闭时：**

- **主歌词**：落月 API（QQ 音乐） → QQ 音乐官方歌词 → 落月 API（网易云） → 网易云 → LRCLIB
- **译文**：落月 API（QQ 音乐） → QQ 音乐官方歌词 → 落月 API（网易云） → 网易云
- **封面**：落月 API（QQ 音乐） → 落月 API（网易云） → 网易云官方 → QQ 音乐（直连兜底） → 该程序自身的应用图标

> **封面优先级**：SMTC 会话缩略图 → 在线封面（按歌名 / 歌手精确匹配）→ 应用图标。SMTC 先给 1 秒，1 秒内没等到才走在线封面；在线封面失败才用图标。**沉浸背景只用前两者，不用图标**（图标常有黑底 / 透明边，铺开会把岛压黑）；但没有封面时，实况窗进度环会改用应用图标的主色取色 —— 也就是「无封面时沉浸模式只保留这一圈颜色」。
>
> **视频模式**不联网；**PotPlayer 放视频时**缩略图是画面截图而非封面，跳过会话缩略图直接用应用图标。
>
> **B站 PC 客户端**关掉视频后不注销 SMTC 会话，岛体会在约半秒后自行忽略这个「僵尸会话」（判据是该进程是否还有标题匹配的**可见**窗口），重新打开视频立刻恢复。
>
> **用网易云音乐播放、且「逐字歌词」关闭时走「网易优先」**：`落月 API（网易云） → 网易云 → 落月 API（QQ 音乐） → QQ 音乐官方歌词 → LRCLIB`。

## 使用方式

### 启动

直接运行程序，驻留托盘，界面默认在屏幕顶部中央。首次启动会先跑横版引导向导（主题、材质、目标显示器、显示模式、开机自启），异常时自动跳过，不挡启动。

> [!TIP]
> 想重跑引导：删除注册表 `HKEY_CURRENT_USER\SOFTWARE\NotchPeninsula` 下的 `OnboardedVersion` 值即可。**别删整个键**，那会丢掉全部设置。

### 设置入口

右键托盘图标：打开设置 / 唤回灵动岛 / 开机自启 / 退出。设置窗口按左侧导航分 8～10 个页签（静默模式设置、实况窗管理按状态出现）：

- **个性化中心**：主题、材质、折叠态高度、圆角、通知尺寸、视觉比例、动画档位；液态玻璃（D3D12 重制版）可调折射、深度、色散、模糊、铺展、高光、边缘光、描边与抓屏刷新，修改参数立即重算玻璃。岛体渲染和画面提交跟随目标显示器当前设置的刷新率。
- **通用设置**：开机自启、窗口置顶、系统通知（获取方式默认「数据库」直读 `wpndatabase.db`，性能更优；可切「轮询」更稳定）与提示音、MSP 接入、灵动岛字体。
- **显示设置**：显示形态、目标显示器、显示模式、待机内容 / 静默设置、显示内容（勾选、长按 ≡ 拖拽排序）。
- **实况窗管理**：逐插件开关（默认全部启用；关闭后内容只留在主岛）；「媒体」一行只作状态提示，开关在媒体设置里（媒体实况窗默认关闭）。
- **静默模式设置**：切换入口、通知 / 媒体是否算重要信息、插件重要信息清单。
- **媒体设置**：媒体控制、目标平台与匹配方式、使用实况窗展示媒体、歌词 / 译文 / 逐字、延迟补偿、全局快捷键；底部「死会话自动识别系统」卡片可一键更新判定规则（启动时也会静默更新）。
- **交互设置**：自动隐藏、媒体交互方式、双击封面跳转、鼠标穿透、唤出与静默快捷键。
- **我的插件**：导入 / 启用 / 禁用 / 热重载 / 卸载，支持拖入 DLL / ZIP 安装（设置窗任意页面拖入会自动跳到本页）。岛仔 JS 插件在导入 / 删除时即时热重载，其余时间只在启动时扫描一次。
- **岛仔插件兼容**：岛仔 JS 插件总开关与逐插件启停、导入 / 移除、拖入插件包、打开插件目录与插件市场入口；标题右侧的「声明」按钮弹出兼容声明（来源与独立实现声明、加载时机、已知限制与反馈渠道）。
- **插件市场**：分类、搜索、只看已安装、排序、下载 / 更新 / 卸载；存在更新时支持一键更新全部，并在侧栏显示待更新角标。
- **关于软件**：版本信息与相关链接。

> 「媒体交互方式」是折叠态媒体区的展开总闸：开启后左键留给双击跳转、右键展开；关闭则左键单击展开。

### 权限要求

项目监听系统通知：默认「数据库」模式只读系统通知库 `wpndatabase.db`（文件变化才增量查询，无需系统通知隐私权限）；若不可用会自动回退「轮询」模式，也可在「通用设置 → 系统消息通知 → 通知获取方式」手动切回。轮询模式使用 `UserNotificationListener`，需在「设置 → 隐私和安全性 → 通知」中允许本应用访问通知，关掉后 Toast 监听将无法显示消息。

## 开发动态

> 下面每格数据都由 shields.io 直接读取本仓库，**打开或刷新页面即为最新值**。

<table align="center">
  <tr>
    <td align="center"><b>最新版本</b><br />
      <img src="https://img.shields.io/github/v/release/GEORGEWWWU/NotchPeninsula?style=flat-square&label=&color=2ea44f" alt="最新版本" /></td>
    <td align="center"><b>累计提交</b><br />
      <img src="https://img.shields.io/github/commit-activity/t/GEORGEWWWU/NotchPeninsula?style=flat-square&label=" alt="累计提交" /></td>
    <td align="center"><b>提交频率</b><br />
      <img src="https://img.shields.io/github/commit-activity/m/GEORGEWWWU/NotchPeninsula?style=flat-square&label=&color=007ec6" alt="提交频率" /></td>
    <td align="center"><b>最近提交</b><br />
      <img src="https://img.shields.io/github/last-commit/GEORGEWWWU/NotchPeninsula?style=flat-square&label=" alt="最近提交" /></td>
  </tr>
  <tr>
    <td align="center"><b>贡献者</b><br />
      <img src="https://img.shields.io/github/contributors/GEORGEWWWU/NotchPeninsula?style=flat-square&label=&color=8957e5" alt="贡献者" /></td>
    <td align="center"><b>Star</b><br />
      <img src="https://img.shields.io/github/stars/GEORGEWWWU/NotchPeninsula?style=flat-square&label=&color=dfb317" alt="Star" /></td>
    <td align="center"><b>Fork</b><br />
      <img src="https://img.shields.io/github/forks/GEORGEWWWU/NotchPeninsula?style=flat-square&label=" alt="Fork" /></td>
    <td align="center"><b>待处理 Issue</b><br />
      <img src="https://img.shields.io/github/issues/GEORGEWWWU/NotchPeninsula?style=flat-square&label=&color=f0883e" alt="待处理 Issue" /></td>
  </tr>
  <tr>
    <td align="center"><b>待处理 PR</b><br />
      <img src="https://img.shields.io/github/issues-pr/GEORGEWWWU/NotchPeninsula?style=flat-square&label=&color=2ea44f" alt="待处理 PR" /></td>
    <td align="center"><b>下载总量</b><br />
      <img src="https://img.shields.io/github/downloads/GEORGEWWWU/NotchPeninsula/total?style=flat-square&label=&color=8957e5" alt="下载总量" /></td>
    <td align="center"><b>仓库体积</b><br />
      <img src="https://img.shields.io/github/repo-size/GEORGEWWWU/NotchPeninsula?style=flat-square&label=&color=blueviolet" alt="仓库体积" /></td>
    <td align="center"><b>主要语言</b><br />
      <img src="https://img.shields.io/github/languages/top/GEORGEWWWU/NotchPeninsula?style=flat-square&label=&color=239120" alt="主要语言" /></td>
  </tr>
</table>

<div align="center">

</div>

### Star 趋势

![NotchPeninsula 的 GitHub Star 累计趋势](./docs/star-history.svg)

图表每天更新，按当前仍保留的 Star 的标星日期累计。已取消的 Star 不计入历史曲线。

## 项目结构

```text
NotchPeninsula/
├── Core/                                 # 程序骨架与系统底层
│   ├── Program.cs                        # 程序入口，单例启动与配置读写
│   ├── NotchWindow.cs                    # 主窗口逻辑、动画、托盘、消息队列调度
│   ├── LiveWindowHost.cs                 # 实况窗宿主：注册、布局、动画、命中、右键展开态
│   ├── MediaLiveWindow.cs                # 内置媒体实况窗：3 秒预览 → 收进左侧、封面旋转
│   ├── NotchWindow.Acrylic.cs            # 原生背板同步及 Windows 10 亚克力兼容路径
│   ├── Win32.cs                          # Win32 API 封装
│   ├── HotkeyText.cs                     # 快捷键键名格式化与合法性校验（三组全局热键共用）
│   ├── IslandHotkey.cs                   # 「隐藏 / 唤出灵动岛」全局快捷键（单键位）
│   ├── SilentHotkey.cs                   # 「切换静默模式」全局快捷键（单键位，出厂未绑定）
│   ├── SilentMode.cs                     # 静默模式的重要信息登记表 + 显示模式三态枚举
│   ├── SystemSettingManager.cs           # 系统音量控制
│   ├── brightness.cs                     # 屏幕亮度控制
│   ├── IslandBackdrop.cs                 # Windows 10 亚克力的 GDI 兼容背板
│   ├── NativeAcrylic.cs                  # Windows Composition 宿主及岛体轮廓裁切
│   ├── DxgiBackdrop.cs                   # 液态玻璃的 DXGI 桌面采集
│   ├── IslandDropTarget.cs               # 岛体 OLE 拖入目标（让插件详情页也能接文件拖放）
│   ├── DataResources.cs                  # data\ 内置资源解析（磁盘优先、嵌入兜底）
│   ├── UpdateManager.cs                  # GitHub 版本检测与更新弹窗
│   ├── AcrylicClipGeometry.cs            # 原生亚克力的 D2D 轮廓几何
│   ├── AppIdentity.cs                    # 应用身份与图标资源
│   ├── Diagnostics.cs                    # 崩溃留档与诊断包导出
│   ├── KeyboardCapture.cs                # 快捷键录制的低级键盘钩子
│   ├── LiveWindowDemo.cs                 # 实况窗演示数据源
│   ├── MonitorIdentity.cs                # 显示器硬件 ID 解析（按物理屏记忆目标）
│   ├── RuntimeCache.cs                   # 单文件解包路径缓存
│   ├── AnimationProfile.cs               # 动画档位（效果 / 默认 / 性能）与时长换算
│   ├── AdminHelper.cs                    # 管理员权限判定与提权重启
│   ├── DeviceBattery.cs                  # 外设电量服务：快照、宽限合并、后台探测与刷新节流
│   ├── DeviceBattery.Platform.cs         # 平台层：SetupDi 设备属性 / 系统电池 / 蓝牙
│   ├── DeviceBattery.HidSession.cs       # HID 会话：接口枚举、feature input 报文读写
│   ├── DeviceBattery.Protocol.cs         # 协议编排：先标准电量，再按 VID 走厂商协议
│   ├── DeviceBattery.Parsers.*.cs        # 各厂商解析器（罗技 / 雷蛇 / 雷柏 / Compx / 键盘类等）
│   ├── DeviceBattery.ProtocolTable.g.cs  # 生成的 VID/PID → 协议表
│   ├── BluetoothBattery.cs               # 蓝牙外设电量（DEVPKEY_Bluetooth_Battery）
│   ├── XInputBattery.cs                  # Xbox 手柄电量
│   ├── SystemAwareness.DeviceLink.cs     # 设备插拔感知：SetupAPI 差集 + 容器归并 + 插拔确认
│   └── Logger.cs                         # 日志
├── Render/                               # 渲染与字体
│   ├── Renderer.cs                       # 岛体渲染主流程：尺寸/主题/模式参数 + Draw() 主流程
│   ├── Renderer.Layout.cs                # 岛体内容布局：按「显示内容」顺序表混排 / 穿透唤醒按钮
│   ├── Renderer.Battery.cs               # 岛体最右的外设电量格（待机态与媒体态都常驻）
│   ├── Renderer.Plugin.cs                # 插件行绘制与详情页（命中、预算、顺序表）
│   ├── Renderer.Toast.cs                 # 通知 Toast 绘制
│   ├── AwMorph.cs                        # 感知条形变与图标过渡（morphicons）
│   ├── Renderer.Media.cs                 # 媒体/歌词/逐字/时间轴/硬件统计
│   ├── Renderer.MediaWidget.cs           # 媒体控制模块绘制：折叠态内联行、展开面板、歌词与按钮
│   ├── Renderer.MediaFloatingPanel.cs    # 实况窗里复用原有媒体展开面板的浮层桥
│   ├── LiveWindowRenderer.cs             # 实况窗绘制：气泡/进度环/细胞分裂/展开面板
│   ├── Renderer.Paint.cs                 # 画笔池、字体、矢量路径与图标资源
│   ├── GlassMaterial.cs                  # 液态玻璃色调、高光与采样设置
│   ├── FontConfig.cs                     # 灵动岛字体统一配置中心
│   ├── IslandOutline.cs                  # 刘海 / 灵动岛轮廓几何
│   ├── LiquidGlass.cs                    # 液态玻璃档位设置与抓屏节拍（合成见 LiquidRust/）
│   ├── LiquidRust/                       # 液态玻璃重制版（D3D12 合成）
│   │   ├── LiquidRustRenderer.cs         # 玻璃合成入口：多槽成品缓存、纹理上传、金字塔与回读
│   │   ├── LiquidRustMaterial.cs         # 9 档材质参数（折射/深度/色散/模糊/铺展/高光/边缘光/描边/抓屏刷新）
│   │   ├── D3D12Context.cs               # D3D12 设备/队列/栅栏与初始化状态
│   │   ├── D3D12Context.Pipeline.cs      # 根签名 / PSO / SRV 堆 / 绘制提交
│   │   └── D3D12Context.Pyramid.cs       # 模糊金字塔 mip 链
│   ├── Renderer.ImmersiveArtwork.cs      # 沉浸封面的模糊底图与缓存
│   ├── Renderer.MediaRhythm.cs           # 律动背景、封面调色板与频谱强调色
│   ├── Renderer.ToastFont.cs             # 通知字号档位
│   └── LyricsFont.cs                     # 歌词字体
├── Media/                                # 媒体、音频与歌词
│   ├── MediaController.cs                # 媒体会话识别、歌词 / 译文 / 封面获取与逐字歌词
│   ├── MediaLogoProvider.cs              # 媒体平台身份判定（AUMID 关键字归类）
│   ├── SessionValidity.cs                # 僵尸会话判定（客户端关掉视频却不注销 SMTC 时判它失效）
│   ├── AppIconProvider.cs                # 按会话 AUMID 取应用自身图标（视频模式封面 / 音乐模式兜底）
│   ├── MediaAppLauncher.cs               # 双击媒体控制 → 跳回对应应用（窗口激活 + AUMID 兜底）
│   ├── MediaHotkey.cs                    # 全局快捷键：注册 / 注销、键位持久化、录制期挂起
│   ├── JustSoloLyricClient.cs            # Just Solo LyricServer 歌词客户端
│   ├── AudioAnalyzer.cs                  # WASAPI Loopback 音频频谱分析
│   ├── Audio.cs                          # NAudio 音频底层适配
│   ├── ToastSoundConfig.cs               # 通知提示音配置与校验（动态扫描 data\sound）
│   ├── MediaController.ExternalSource.cs # 外部媒体源（插件提供时间轴）接入
│   └── ToastSoundPlayer.cs               # 通知提示音播放队列
├── UI/                                   # 自绘窗口
│   ├── ConsoleWindow.cs                  # 设置窗口：状态字段、构造、窗口生命周期、消息泵、渲染主流程
│   ├── ConsoleWindow.Render.cs           # 设置窗口绘制：侧边栏、各页签、下拉浮层与控件绘制
│   ├── ConsoleWindow.WndProc.cs          # 设置窗口悬停命中（整窗热区）
│   ├── ConsoleWindow.Click.cs            # 设置窗口点击分派（顺序敏感的 if/else 链）
│   ├── ConsoleWindow.Backdrop.cs         # 亚克力/云母材质与窗口壳（材质窗、圆角、最小化）
│   ├── ConsoleWindow.Plugin.cs           # 我的插件页与设置项辅助逻辑
│   ├── ConsoleWindow.PluginDrop.cs       # 我的插件页：把 DLL / ZIP 直接拖进来即导入
│   ├── ConsoleWindow.Market.cs           # 插件市场：API 拉取、分类/搜索过滤、下载安装、详情
│   ├── ConsoleWindow.Settings.cs         # 尺寸/通知内容/字体等设置项的读写
│   ├── ConsoleWindow.Intro.cs            # 窗口内覆盖层：品牌分镜与内嵌引导的阶段、供帧、命中
│   ├── BrandIntro.cs                     # 品牌开场分镜：五段连续动画、拉出揭示与收尾放大转场
│   ├── ConsoleWindow.Paint.cs            # 设置窗口画笔池
│   ├── OnboardingWindow.cs               # 首次启动引导向导（独立 STA 线程 + 看门狗，写同一份设置）
│   ├── ConsoleWindow.Controls.cs         # 设置窗控件绘制（按钮 / 下拉 / 输入）
│   ├── ConsoleWindow.DisplayDrag.cs      # 显示模式拖拽排序
│   ├── ConsoleWindow.PluginLayout.cs     # 我的插件 / 市场页布局
│   ├── ConsoleWindow.PluginSettings.cs   # 插件设置子页
│   ├── ConsoleWindow.Sidebar.cs          # 侧栏折叠与动画
│   ├── ConsoleWindow.Size.cs             # 设置窗尺寸与等比缩放
│   ├── ConsoleWindow.StyleGlass.cs       # 刘海样式页的迷你岛体预览
│   └── TrayMenuWindow.cs                 # 托盘菜单
├── Notify/                               # 消息通知通道
│   ├── Toast.cs                          # 系统 Toast 监听 + 本地 HTTP 推送接口
│   ├── ToastCaptureConfig.cs             # 通知捕获方式（默认数据库直读 / 轮询）设置
│   ├── ToastDatabaseSource.cs            # wpndatabase.db 增量只读监听（winsqlite3，照 Wacisland 思路）
│   ├── ToastIconProvider.cs              # 通知图标解析（内置别名 / 链接 / base64 / 本地路径）
│   ├── ToastAvatarProbe.cs               # 从通知库取 QQ 等头像
│   └── AppActivator.cs                   # 通过 AUMID 激活应用
├── Plugin/                               # 插件系统
│   ├── PluginApi.cs                      # 插件 API 契约（接口与数据模型，只定义不实现）
│   ├── LiveWindowApi.cs                  # 实况窗注册契约（ILiveWindow / LiveWindowVisual / 默认三行文字）
│   ├── PluginLoader.cs                   # 插件来源发现（扫描 plugins 目录与 plugin.json）
│   ├── PluginManager.cs                  # 插件生命周期：加载 / 卸载 / 热重载 / 启用禁用 / 影子拷贝
│   ├── PluginHost.cs                     # 宿主能力实现：注册表、刷新调度、详情页、设置持久化、内置内容伪 Id
│   ├── PluginWindow.cs                   # 插件自有窗口（分层窗口 + SkiaSharp + 鼠标键盘 + 文件拖放）
│   ├── WidgetLayout.cs                   # 布局引擎：测量 → 排列 → 产出 rect 快照
│   ├── DropPayload.cs                    # 从 OLE IDataObject 读出拖入的文件路径
│   ├── MediaSessionSource.cs             # 插件实现的自定义媒体会话源
│   ├── PluginTone.cs                     # 插件内容逐元素明暗自适应
│   ├── WidgetKit.cs                      # AutoWidth 布局盒子与组件辅助
│   └── PluginDataBridge.cs               # 插件只读数据桥（媒体状态快照 / 系统通知 → 插件）
├── JsCompat/                             # 岛仔 JS 插件兼容层（Jint）
│   ├── JsCompatService.cs                # 兼容层生命周期：启动扫描、导入/删除热重载、刷新循环与预解析缓存
│   ├── JsCompatWidget.cs                 # 岛仔组件上岛绘制
│   ├── JsCompatConfigWindow.cs           # 兼容层设置子窗
│   ├── IslandPackage.cs                  # .islandpkg / 目录包解析与清单校验
│   ├── IslandRuntime.cs                  # Jint 执行器：预解析脚本复用、超时与内存限额
│   ├── IslandCanvas.cs                   # 岛仔画布节点解析
│   ├── IslandInputs.cs                   # 画布输入与授权状态
│   └── Images.cs                         # 画布图片缓存（按文件时间失效、有容量上限）
├── Msp/                                  # MSP（Model Sensing Protocol）原生接入
│   ├── MspNotchBridge.cs                 # 把灵动岛暴露为本机 MSP 节点（被调用 + 广播 + 订阅对端通知）
│   └── MspPluginRegistry.cs              # 插件 MSP 工具 / 信号登记
├── data/image/                           # 通知内置图标（qq / windows）
├── data/sound/                           # 内置提示音（*.wav + sound.json 显示名覆盖）
├── NPS_PluginsAPI.md                     # 插件开发文档
├── build.ps1                             # 一键发布为单文件 exe
├── NPS_NotchPeninsula-logo.ico           # 应用图标
├── NotchPeninsula.csproj                 # .NET 项目配置
├── NotchPeninsula.slnx                   # 解决方案文件
├── msvcp140.dll                          # VC++ 运行库（随程序分发）
├── vcruntime140.dll                      # VC++ 运行库（随程序分发）
├── LICENSE                               # Apache 2.0
└── README.md                             # 项目说明
```

> 目录只是物理分类，**所有源码仍在 `namespace NotchPeninsula` 下**（C# 命名空间与文件夹无关）。
> 移动/重命名文件不会影响类型引用，插件 DLL 也不受影响。

## 构建与运行

**环境**：Windows 10 1809（build 17763）及以上 / Windows 11（Win7 未适配），.NET 10 SDK；原生亚克力需要 Windows 11。

```bash
dotnet restore
dotnet build -c Release
dotnet publish -c Release -r win-x64 --self-contained false
```

推荐用打包脚本（清理 `bin` / `obj` / `publish` 后发布为单文件）：

```powershell
.\build.ps1            # 产物：publish\NotchPeninsula.exe
.\build.ps1 -Clean     # 仅清理
.\build.ps1 -Force     # 跳过运行检查，强制打包
```

运行产物即可，程序驻留托盘；目标机需自备 .NET 10 Desktop Runtime。

### 原生亚克力维护约束

- Windows 11 原生亚克力走独立背板窗口 + Composition `CreateHostBackdropBrush`，必须保留刘海 / 灵动岛轮廓裁切；**禁止用 GDI、DXGI 或抓屏替代，也禁止把抓屏作为失败兜底**，初始化失败只保留色调并记录异常。
- 仅「液态玻璃」启用桌面采集（DXGI 优先、必要时 GDI）；主岛与实况窗面板由 **D3D12 重制版合成器**统一合成（模糊金字塔 + 折射/色散 + 回读），抓屏背板只在背板版本变化时重算，切换材质或调整玻璃参数时释放 / 作废旧缓存。旧版纯 CPU 光栅合成已下线。
- NVIDIA 录制浮窗运行期间改用遮罩擦除防止玻璃采到自身，关闭浮窗后自动恢复；不影响置顶、自动隐藏与 OBS 窗口捕获。
- 核对材质以实际运行的 EXE、启动参数与同一次日志为准：原生宿主会记录「已建立 Windows Composition 背板宿主」，液态玻璃会记录 DXGI 或 GDI 后端。

## 兼容性与说明

- 仅支持 Windows 10 1809（build 17763）及以上 / Windows 11，不支持 macOS / Linux。
- 系统通知捕获默认直读系统通知库 `wpndatabase.db`（只读、文件变化才增量查询，不依赖 WinRT 隐私开关与包身份）；数据库不可用时自动回退 `UserNotificationListener` 轮询（未打包无法订阅 `NotificationChanged`，会返回 0x80070490），也可在「设置 → 通用设置 → 系统消息通知 → 通知获取方式」手动切换。轮询模式需在「设置 → 隐私和安全性 → 通知」中允许桌面应用访问通知，设置页标题右侧提供「获取通知权限」入口。
- 无音频输出设备、或其他软件启用 WASAPI 独占模式时，频谱可能空白或静止。
- 外设电量只显示设备自己上报的读数：蓝牙读系统缓存的设备属性（与「设置 → 蓝牙和其他设备」同源），2.4G / 有线先试 HID 标准 Battery Strength，再按 VID 走厂商协议。接收器本身不上报电量的型号不会显示，也不会用猜测值填充。
- 设备插拔感知以设备树差集为准：插入约 1~2 秒、拔出约 2~3 秒出感知条；同一接收器枚举出的键盘 / 鼠标 / 输入设备多个节点会合并成一条，不会一次弹好几条。
- 动画档位选「性能为主」时不播开场分镜，打开设置直接进界面。

## 岛仔插件兼容功能声明

> 软件内「设置 → 岛仔插件兼容」页标题右侧的「**声明**」按钮可随时弹出本声明；下面的 GitHub / QQ 群入口也在该页页头提供。

本灵动岛内置岛仔插件兼容层，对接的源项目为 **[岛仔（Daozai）](https://github.com/Renly1994/xiaotang-daozai)** —— 一款用 Rust 构建的 Windows 桌面灵动岛，具体插件仓库为 **[岛仔插件仓库](https://github.com/Renly1994/xiaotang-daozai-plugins)**，原创代码采用 MIT License 授权，感兴趣的话可以去仓库看看。

NPS 对岛仔插件的兼容为**第三方独立互操作实现**，仅依据其公开的插件约定与 SDK 文档（仓库内 `docs/plugins/sdk-v1-design.md` 等）实现，不反编译、不修改、不干扰岛仔本体，不复制其核心代码。MIT 许可声明按原项目保留，品牌标识各归其权利人（MIT 不授予服务商标使用权）。本兼容实现与岛仔官方无关，不代表任何官方合作或认证。本兼容层按“现状”提供，不构成法律意见。

**加载时机**：与原生 DLL 插件一致 —— 启动时扫描 `plugins\js` 加载一次；在设置页导入 / 删除（含插件市场安装 / 卸载、拖入插件包）时即时热重载受影响的插件；不做后台周期轮询，也不监听目录变化。脚本的 Jint 预解析产物随包缓存，重载换包时自动重建。

本灵动岛插件系统对岛仔 JS 插件的兼容可能存在以下问题：

1. 岛仔的外观插件无法正常使用，且暂无修复计划；
2. 部分依赖岛仔特殊 API 的插件可能无法正常工作。

遇到以上问题时，本灵动岛插件系统会记录日志并提示插件加载失败。欢迎在本项目 GitHub Issue 或 QQ 群反馈问题，我们会评估并尝试兼容。
