using SkiaSharp;
using System.Text.Json;

namespace NotchPeninsula.Plugins;

public interface INotchPlugin
{
    string Id { get; }
    string DisplayName { get; }
    string Version { get; }

    string Author => "";

    void Initialize(IPluginHost host);
}

// ---- 命中模型 ----

/// <summary>命中小结果。Action 由 widget 自定义（如 "toggle" / "next" / "detail"）；未命中返回 None。</summary>
public readonly record struct WidgetHit(string? Action)
{
    public static readonly WidgetHit None = new(null);
    public bool IsHit => Action != null;
}

// ---- 主题 / 渲染上下文 ----

public readonly record struct RenderTheme(
    SKColor TextColor,
    SKColor SubTextColor,
    SKColor BackgroundColor,
    float GlobalDpi,
    float NotchBottomRadius);

public readonly record struct WidgetFrame(
    RenderTheme Theme,
    byte Alpha,
    float TextOffsetY,
    float[]? Bars,
    bool IsHovered);

/// <summary>
/// 宿主每帧发布的岛体几何快照（逻辑像素 + 宿主窗口句柄）。
/// 插件窗口要贴着岛体背后显示时，用 <see cref="HostHwnd"/> 取屏幕矩形，再按
/// <see cref="Left"/> / <see cref="TopOffset"/> / <see cref="Width"/> / <see cref="Height"/> 换算。
/// </summary>
public sealed record IslandGeometry(
    float Left,
    float TopOffset,
    float Width,
    float Height,
    float TopRadiusX,
    float TopRadiusY,
    float BottomRadius,
    float StyleProgress,
    float Dpi,
    IntPtr HostHwnd)
{
    public static readonly IslandGeometry Empty = new(0f, 0f, 0f, 0f, 0f, 0f, 0f, 0f, 1f, IntPtr.Zero);

    public bool IsValid => Width > 0f && Height > 0f && HostHwnd != IntPtr.Zero;
}

// ---- 数据来源 ----

// ---- 五种「页」 ----

public interface IWidget
{
    string Id { get; }
    string DisplayName { get; }
    IDetailPage? DetailPage { get; }

    bool AcceptsFileDropWhenCollapsed => false;

    /// <summary>
    /// <b>老协议</b>：插件自己上报折叠态宽度（逻辑像素，完整显示内容所需）。
    ///
    /// <para>
    /// 实现了 <see cref="IAutoWidthWidget"/> 的插件不必实现本成员 —— 宿主走 AutoWidth 路径，
    /// 根本不会调到这里；给个默认实现只是免得新插件写一个永远返回 0 的空方法。
    /// </para>
    ///
    /// <para>
    /// <b>兼容性：</b>已编译的旧插件自带本成员实现，宿主调用时优先用它的，行为与加默认实现之前完全一致。
    /// 宿主也不会对旧插件的返回值做任何加工（不取整、不加留白、不量化、不压缩）。
    /// </para>
    /// </summary>
    float MeasureWidth(float availableHeight) => 0f;

    void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame);

    WidgetHit HitTest(float x, float y, SKRect rect);

    void OnLeftClick(string? action, float x, float y);

    void OnRightClick();

    bool AcceptsRightClick => false;

    bool AcceptsDoubleClick => false;

    void OnLeftDoubleClick(float x, float y) { }

    void OnRightDoubleClick(float x, float y) { }

    void OnActivate(IPluginHost host);
    void OnDeactivate();
}

public interface IDetailPage
{
    /// <summary>
    /// 详情页想要的宽度（逻辑像素）。
    ///
    /// <para><b>返回 0 / 负数 / NaN = 「不指定」</b>，宿主用自己的默认宽度（350）。不想管尺寸的插件
    /// 连这个方法都不用写 —— 默认实现就是这个语义，不要为了「有实现」而随手 return 一个数。</para>
    ///
    /// <para>展开期间随时改都行：宿主每帧读一次（<see cref="ResizeWithContent"/>）或收到
    /// <c>host.InvalidateDetailPageSize()</c> 时重读，岛体会跟着弹簧动画变形，不会跳。</para>
    /// </summary>
    float MeasureWidth() => 0f;

    /// <summary>
    /// 详情页想要的高度（逻辑像素）。返回 0 / 负数 / NaN = 「不指定」→ 宿主默认高度（130）。
    /// 宿主只做保护性裁剪：宽 180~1000、高 48~480。
    /// </summary>
    float MeasureHeight() => 0f;

    void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame);
    WidgetHit HitTest(float x, float y, SKRect rect);
    void OnAction(string? action, float x, float y);

    // ---- 鼠标事件 ----

    void OnMouseDown(float x, float y) { }

    void OnMouseMove(float x, float y) { }

    void OnMouseUp(float x, float y) { }

    void OnMouseLeave() { }

    /// <summary>是否想接管滚轮。返回 false 时宿主不派发，避免吃掉岛体其它滚轮语义。</summary>
    bool WantsWheel => false;

    /// <summary>滚轮：delta 为 Windows 的 120 分之一单位（正=向上）。x/y 是详情页局部坐标。</summary>
    void OnWheel(int delta, float x, float y) { }

    // ---- 双击 / 右键透传 ----

    bool AcceptsRightClick => false;

    void OnRightClick(float x, float y) { }

    bool AcceptsDoubleClick => false;

    void OnLeftDoubleClick(float x, float y) { }

    void OnRightDoubleClick(float x, float y) { }

    bool OnFilesDragEnter(int count) => false;

    void OnFilesDragOver(float x, float y) { }

    void OnFilesDragLeave() { }

    void OnFilesDrop(string[] paths) { }

    TimeSpan AutoCollapseDelay => TimeSpan.Zero;

    /// <summary>
    /// 尺寸会随内容变化（例如媒体面板有没有时间轴）：true 时宿主在展开期间每帧重测宽高，
    /// 主岛展开态和实况窗浮层都会跟着变。默认 false（只在展开那一刻测一次）。
    ///
    /// <para>只是偶尔变一次（切换 Tab、折叠一段内容）就别开这个：省下每帧两次调用，
    /// 改完内容调一次 <c>host.InvalidateDetailPageSize()</c> 让宿主重测即可。</para>
    /// </summary>
    bool ResizeWithContent => false;
}

public interface ISecondaryWidget
{
    string Id { get; }
    void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame);
}

public interface ISettingsPage
{
    string Title { get; }
    IReadOnlyList<SettingControl> Controls { get; }
}

public interface ICustomSettingsPage
{
    float MeasureHeight();
    void Draw(SKCanvas canvas, SKRect rect, RenderTheme theme);
    void OnMouseDown(float x, float y);
    void OnMouseMove(float x, float y);
    void OnMouseUp(float x, float y);
}

public interface IPluginWindow
{
    void SetDraw(Action<SKCanvas, int, int>? draw);
    void SetMouse(Action<float, float>? down, Action<float, float>? move, Action<float, float>? up);
    void SetKey(Action<char>? key);

    void SetFilesDrop(Action<string[]>? onFiles);

    void SetDragHover(Action<int>? onEnter, Action<float, float>? onOver, Action? onLeave);

    bool StartDragFiles(IReadOnlyList<string> paths, bool allowMove = false);

    void RequestRedraw();
    void Close();
}

public abstract record SettingControl(string Key, string Label);

public sealed record ToggleSetting(string Key, string Label, bool DefaultValue)
    : SettingControl(Key, Label);

public sealed record ChoiceSetting(string Key, string Label, string[] Options, int DefaultIndex)
    : SettingControl(Key, Label);

public sealed record NumberSetting(string Key, string Label, float Min, float Max, float Step, float Default)
    : SettingControl(Key, Label);

public sealed class ReminderData
{
    public string Title { get; init; } = "";
    public string Body { get; init; } = "";
    /// <summary>来源标签（可选）：通知左上角那一栏。不给就是「插件提醒」（插件既有行为不变）。</summary>
    public string? Source { get; init; }
    public string? IconPath { get; init; }
    /// <summary>可选头像：写法与 <see cref="IconPath"/> 完全相同。**优先级高于 IconPath** —— 给了头像就画头像，
    /// IconPath 只在没有头像（解析失败也算没有）时才出场；两者都没有才回退到宿主兜底图标。</summary>
    public string? AvatarPath { get; init; }
    public TimeSpan Duration { get; init; } = TimeSpan.FromSeconds(4);
    public Action? OnClick { get; init; }
}

// ---- 主机（插件反向拿服务与注册页） ----

public interface IPluginHost
{
    void RegisterWidget(IWidget widget);
    void RegisterSecondaryWidget(ISecondaryWidget widget);
    void RegisterSettingsPage(ISettingsPage page);

    /// <summary>
    /// 注册一个实况窗（主岛左侧漂浮的圆形气泡）。
    ///
    /// <para>
    /// 实况窗独立于主岛：只在主岛左边显示，不会重复出现在岛内组件行；由插件或宿主内置注册，
    /// 不提供 HTTP / MSP 注册入口。返回的句柄 Dispose 即注销（气泡向右退出消失）；
    /// 插件卸载时宿主也会自动注销该插件的全部实况窗并回调一次 <see cref="ILiveWindow.OnRemoved"/>，
    /// 同时把它在「实况窗管理」里的开关记录一起删掉（更新安装会保留原有开关状态）。
    /// 同一插件内 <see cref="ILiveWindow.Id"/> 重复注册视为原地替换，不会重播生成动画。
    /// </para>
    /// <para>
    /// 用户在「设置 → 实况窗管理」里关掉本插件时，已显示的气泡会被挂起并回调
    /// <see cref="ILiveWindow.OnHostEnabledChanged"/>(false)，插件应把内容放回主岛组件行；
    /// 此时再注册返回的是空句柄。重新打开后挂起的窗口恢复并回调 (true)。
    /// </para>
    /// </summary>
    IDisposable RegisterLiveWindow(ILiveWindow window);

    /// <summary>
    /// 上报本插件当前是否有「重要信息」—— 例如正在下载、正在录屏、有待确认的提醒。
    ///
    /// <para><b>只影响「静默模式」</b>（设置 → 显示设置 → 显示模式 → 静默模式）：静默模式平时把岛整块收走，
    /// 只有「在静默模式设置里勾选了 且 上报了重要信息」的插件才会让岛出现。普通 / 待机模式完全不看这个状态。</para>
    ///
    /// <para><b>勾选 ≠ 一定显示</b>：勾了但没上报 = 岛不出现；没勾但上报了 = 也不出现。两个条件缺一不可。</para>
    ///
    /// <para><paramref name="useImportantPresentation"/> 决定出现时用什么形态：默认 <c>false</c> = 折叠态组件
    /// （和普通模式那个widget一样），<c>true</c> = 用本插件的详情页（自定义页面）。</para>
    ///
    /// <para>随时可调、线程不限（内部加锁）。状态一直保持到下一次上报或插件卸载；插件卸载时宿主动清空。
    /// 老宿主没有这个成员，接口默认实现为空 —— 插件源码不用改也能在旧宿主上编译运行。</para>
    /// </summary>
    void SetImportantInformation(bool hasImportant, bool useImportantPresentation = false) { }

    /// <summary>
    /// 按应用的实际 logo（AUMID 四级解析，宿主统一缓存：AUMID 路径 / shell:AppsFolder / 进程 exe / 词元兜底，
    /// 失败指数退避重试）。返回的是独立 Copy，归调用方所有；取不到（解析中 / 落空）返回 null ——
    /// 插件侧先画占位、后续刷新时再取（解析完成后宿主缓存会命中）。
    ///
    /// <para>通知图标走这里而不是让宿主推位图：省掉 PNG 编解码和跨程序集拷贝，
    /// 两端共享同一份宿主缓存，总内存更低。默认实现为空（返回 null）：老宿主上插件退回占位图。</para>
    /// </summary>
    SKBitmap? GetAppLogo(string? aumid) => null;

    /// <summary>
    /// 请求宿主禁用本插件 —— 等同用户在插件中心把开关关掉（会被记入禁用列表，重启后不再加载）。
    ///
    /// <para>典型用法：组件自带的「关闭组件」菜单项。插件只把自己内部的停用状态写进设置是不够的，
    /// 插件中心那条仍然显示「运行中 / 开关开着」，两边对不上。调这个方法后宿主会：
    /// 记下禁用状态 → 卸载插件（<see cref="INotchPlugin"/> 的 Dispose）→ 插件中心开关变灰。</para>
    ///
    /// <para>⚠️ 必须在<b>别的线程</b>上调用（如 <c>ThreadPool.QueueUserWorkItem</c>）：
    /// 宿主卸载时会等插件自己的窗口线程退出，在窗口线程里同步调用就是「自己等自己」。</para>
    ///
    /// <para>默认实现为空：老宿主没有这个成员时插件仍可编译，调用无效果。</para>
    /// </summary>
    void DisableSelf() { }

    // 主题（当前帧快照）
    RenderTheme CurrentTheme { get; }

    /// <summary>
    /// 当前背景材质：0=实体，1=亚克力，2=液态玻璃，3=插件背景。
    /// 默认实现给老插件 / 老宿主兜底；插件背景类插件应轮询或配合定时刷新监听 3。
    /// </summary>
    int BackgroundMaterialIndex => 0;

    /// <summary>
    /// 当前岛体几何快照。插件背景窗口用它继承宿主背景的大小、位置和圆角。
    /// 默认实现为空，老宿主上调用方需要自行判断 <see cref="IslandGeometry.IsValid"/>。
    /// </summary>
    IslandGeometry CurrentIslandGeometry => IslandGeometry.Empty;

    /// <summary>在岛上显示公开提醒。宿主 MSP 启用时，订阅方可收到提醒的标题和正文。</summary>
    void PostReminder(ReminderData reminder);

    /// <summary>仅在岛上显示提醒，保留普通提醒的样式、图标、时长和点击回调。
    /// 不触发公开提醒事件，不经宿主通用 MSP 广播，宿主日志不记录提醒内容。</summary>
    void ShowReminder(ReminderData reminder) => throw new NotSupportedException("当前宿主不支持仅显示提醒。");

    string GetSetting(string key, string fallback);
    void SetSetting(string key, string value);

    // 设置变更事件（主机写入设置后触发，插件订阅以即时响应）
    event Action? SettingsChanged;

    // 刷新调度（插件主动刷新的核心能力）
    IDisposable ScheduleRefresh(TimeSpan interval, Action callback);

    // 交互调度
    void RequestRedraw();
    void OpenDetailPage(string widgetId);

    bool TryOpenDetailPage(string widgetId);

    void CloseDetailPage();

    /// <summary>
    /// 收起「实况窗详情页」—— 实况窗气泡左右键展开的那块浮动面板（没有展开时是空操作）。
    ///
    /// <para>岛内详情页用 <see cref="CloseDetailPage"/>；实况窗面板在岛外、走的是另一套
    /// 面板生命周期，所以单独给一个入口。同一个 <see cref="IDetailPage"/> 实例可能既在岛内
    /// 展开、又被实况窗复用，插件分不清当前是哪种 —— 关闭动作里把两个都调一遍即可，
    /// 没开着的那个自然是空操作。</para>
    ///
    /// <para>默认实现为空：旧宿主没有这个成员时，插件源码不用改也能编译；
    /// 运行时若宿主确实不支持，调用会抛 <see cref="MissingMethodException"/>，插件侧按需 try/catch。</para>
    /// </summary>
    void CloseLiveWindowDetailPage() { }

    bool ToggleDetailPage(string widgetId);

    /// <summary>
    /// 让宿主重测当前详情页的宽高（<see cref="IDetailPage.MeasureWidth"/> /
    /// <see cref="IDetailPage.MeasureHeight"/>）。
    ///
    /// <para>只在「内容变了、尺寸该跟着变」的时候调一次就够：展开期间宿主会在下一帧重读，
    /// 岛体用弹簧动画过渡到新尺寸。没有展开的详情页时是空操作。</para>
    ///
    /// <para>默认实现为空：老宿主没有这个成员时插件源码仍可编译；运行时宿主不支持会抛
    /// <see cref="MissingMethodException"/>，插件侧按需 try/catch。</para>
    /// </summary>
    void InvalidateDetailPageSize() { }

    // 布局调度
    void InvalidateWidgetLayout();

    float GetPluginRowBudget();

    /// <summary>
    /// <b>AutoWidth 插件的额度</b>：指定组件在本帧折叠态那一行里真正能占的槽位宽度。
    ///
    /// <para>
    /// 已经扣掉原生内容、排在它前面的组件，以及它自己与前者之间的槽间距 —— 拿到多少就能占多少，
    /// 不用再减 16 或再算一遍前面谁占了多宽。内容长度可选的组件（一言、天气提示语）应该在
    /// <c>Layout</c> 之前用它挑内容：盒子宽度超过它，宿主本帧就会把这个组件整体隐藏。
    /// </para>
    ///
    /// <para>
    /// 返回值语义：<c>0</c> = 本位置没空间了（原生吃满 / 本帧插件行被通知或详情页接管）；
    /// <c>PositiveInfinity</c> = 宿主还没跑过首帧，无从判断；其余为逻辑像素。
    /// 渲染线程与后台线程调用都安全。
    /// </para>
    /// </summary>
    float GetSlotBudget(string widgetId);

    // 窗口
    IPluginWindow CreateWindow(string title, int width, int height);

    bool StartFileDrag(IReadOnlyList<string> paths, bool allowMove = false);

    /// <summary>
    /// 注册「卸载时允许宿主帮忙删除的目录」—— 插件自己建的数据目录。
    /// 最多注册一个，重复调用只认第一次（第二份会被忽略并在日志里留一条）。
    /// 宿主绝不会擅自删除：卸载时会弹窗把路径摆给用户看，用户点了「删除」才递归删掉，
    /// 点「保留」就只卸载插件、目录原样留在磁盘上。
    /// </summary>
    void RegisterUninstallDirectory(string path);

    /// <summary>
    /// 注册「卸载前要执行的操作」—— 插件自己清理宿主看不见的东西（注册表项、外部进程、临时文件……）。
    /// 只在用户**真正卸载这个插件**时执行一次：禁用、重载、程序退出都不执行，也不弹任何窗。
    /// 执行时机是「插件实例还活着、文件还没删」，所以里面可以正常用自己的资源；
    /// 抛异常只会记一条日志，不会挡住卸载。重复注册以最后一次为准。
    /// </summary>
    void RegisterUninstallAction(Action action);

    // ---- MSP 接入（实验性）----
    //
    // 插件**拿不到** MspNode。工具注册与信号发布都经过宿主，原因有三个：
    //   · 工具名要统一加前缀 notchpeninsula_<id>_<tool>，且要按 MSP 的文法
    //     ^[a-z0-9_-]+$ 规范化 —— 这一步只该有一处；
    //   · 插件能在运行中装卸，而撤销要同时「从清单摘掉 + 宿主不再承认」；
    //   · 将来要加白名单 / 限流 / 审计，改宿主的入口即可，插件代码不用动。
    // 三个方法都返回 IDisposable，插件停用或卸载时宿主也会自己摘（双保险）。

    /// <summary>
    /// 注册一个 MSP 工具。对端看到的完整名字是 <c>notchpeninsula_&lt;插件id&gt;_&lt;tool&gt;</c>。
    ///
    /// <paramref name="handler"/> **原样**交给 SDK，所以 inputSchema 由 SDK 从委托签名生成 ——
    /// 参数名、带默认值的参数（自动成为可选）都会出现在对端的清单里。
    /// 想要精确控制 schema 就传 <paramref name="inputSchema"/> 覆盖。
    /// </summary>
    /// <example>
    /// <code>
    /// _regs.Add(host.RegisterMspTool("current", "查询当前天气",
    ///     (string location, int days = 1) => new { location, days }));
    /// </code>
    /// </example>
    IDisposable RegisterMspTool(string tool, string description, Delegate handler, JsonElement? inputSchema = null);

    /// <summary>
    /// 扫 <paramref name="instance"/> 上所有 <c>[MspTool]</c> 标了的方法并一次注册（语法糖入口）。
    /// 名字取 attribute 的 <c>Name</c>，没写就用方法名。
    /// </summary>
    /// <example>
    /// <code>
    /// public void Initialize(IPluginHost host) => _regs.Add(host.RegisterMspToolsFrom(this));
    ///
    /// [MspTool("history", Description = "查询最近 N 天的天气")]
    /// private object History(string location, int days = 7) => new { location, days };
    /// </code>
    /// </example>
    IDisposable RegisterMspToolsFrom(object instance);

    /// <summary>
    /// 声明一条本插件会发布的信息。插件只给末段动作名，宿主补成
    /// <c>plugin.&lt;插件id&gt;.&lt;action&gt;</c>，所以插件无法冒充别家域或宿主自己的 notify.*。
    /// </summary>
    IDisposable DeclareMspSignal(string action, string description);

    /// <summary>
    /// 以插件身份发布一条信号。<paramref name="path"/> 是**完整路径**（要合 MSP 的路径文法）。
    /// MSP 未启动时静默丢弃并记 debug 日志 —— 插件不必自己判断开关状态。
    /// </summary>
    void PublishMspSignal(string path, object? payload);
}
