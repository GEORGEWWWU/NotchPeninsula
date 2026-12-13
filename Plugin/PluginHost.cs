using Microsoft.Win32;
using System.IO;
using System.Text.Json;

using SkiaSharp;

namespace NotchPeninsula.Plugins;

public static class BuiltinWidgets
{
    public const string Clock = "builtin.clock";        // 时间日期
    public const string Hardware = "builtin.hardware";  // CPU / RAM 占用
    public const string Media = "builtin.media";        // 媒体控制器
    public const string Toast = "builtin.toast";        // 消息通知（只出现在静默模式设置里，不参与岛内顺序）

    // P5：系统感知内置项。电量是常驻组件（岛上一直显示），其余三项只在事件发生时弹感知条，
    // 统一由「通用设置 → 系统感知通知」那一个总开关控制，不再各占一行「显示内容」。
    public const string AwarenessVolume = "builtin.aware.volume";
    public const string AwarenessInput = "builtin.aware.input";
    public const string AwarenessDevice = "builtin.aware.device";
    public const string AwarenessPower = "builtin.aware.power";

    /// <summary>只以感知条形式出现的三项：没有常驻形态，不进「显示内容」清单。</summary>
    public static readonly string[] AwarenessEventOnly =
        { AwarenessVolume, AwarenessInput, AwarenessDevice };

    public static bool IsAwarenessEventOnly(string id)
        => !string.IsNullOrEmpty(id)
        && Array.Exists(AwarenessEventOnly, x => string.Equals(x, id, StringComparison.OrdinalIgnoreCase));

    public static readonly string[] Default = { Clock, Hardware, Media, AwarenessPower };

    public static bool IsBuiltin(string id)
        => string.Equals(id, Clock, StringComparison.OrdinalIgnoreCase)
        || string.Equals(id, Hardware, StringComparison.OrdinalIgnoreCase)
        || string.Equals(id, Media, StringComparison.OrdinalIgnoreCase)
        || IsAwarenessBuiltin(id);

    /// <summary>是否系统感知内置项（对应 Category：volume/input/device/power）。</summary>
    public static bool IsAwarenessBuiltin(string id)
        => !string.IsNullOrEmpty(id) && id.StartsWith("builtin.aware.", StringComparison.OrdinalIgnoreCase);

    /// <summary>builtin.aware.xxx 的 xxx 部分 = SystemAwareness 的分类键。</summary>
    public static string AwarenessCategory(string id)
        => IsAwarenessBuiltin(id) && id.Length > "builtin.aware.".Length
            ? id["builtin.aware.".Length..].ToLowerInvariant()
            : "";
}

public sealed class PluginHost
{
    private const string RegistryBase = @"SOFTWARE\NotchPeninsula";

    private readonly object _lock = new();

    private readonly List<IWidget> _widgets = new();
    private readonly List<ISecondaryWidget> _secondaryWidgets = new();
    private readonly List<(string PluginId, ISettingsPage Page)> _settingsPages = new();
    private readonly List<(string Id, string DisplayName, string Version)> _plugins = new();

    // 组件 -> 所属插件 的反查表
    private readonly Dictionary<string, string> _widgetPluginMap = new();
    private readonly Dictionary<string, string> _secondaryWidgetPluginMap = new();

    // 每个插件登记的资源，卸载时统一释放
    private readonly Dictionary<string, List<IDisposable>> _refreshes = new();
    private readonly Dictionary<string, Action?> _settingsHandlers = new();

    private readonly Dictionary<string, List<IPluginWindow>> _windows = new();

    // 实况窗按插件记账：卸载时要整批交给 LiveWindowHost.RemoveOwner，不能只靠插件自己 Dispose。
    // 句柄的 Dispose 负责把自己从账本里摘掉 —— 插件主动注销时账本不留脏条目。
    private readonly Dictionary<string, List<(ILiveWindow Window, IDisposable Handle)>> _liveWindows = new();

    // 插件登记的「卸载时可由宿主帮忙删除的数据目录」：每个插件最多一个。
    // 只存路径，删不删由用户在卸载弹窗里决定 —— 宿主从不自作主张。
    private readonly Dictionary<string, string> _uninstallDirs = new(StringComparer.OrdinalIgnoreCase);

    // 插件登记的「卸载前操作」：卸载那一刻由宿主代跑（插件自己清注册表 / 外部进程之类宿主看不见的东西）。
    private readonly Dictionary<string, Action> _uninstallActions = new(StringComparer.OrdinalIgnoreCase);

    private readonly HashSet<string> _unregistering = new(StringComparer.OrdinalIgnoreCase);

    private readonly List<IPluginWindow> _pendingWindowClose = new();

    private int _windowCloseAttempts;

    private int _widgetsVersion;

    private string? _activeDetailWidgetId;
    private IDetailPage? _activeDetailPage;

    public event Action? DetailPageChanged;

    private readonly List<string> _pluginOrder = new();
    private string[] _contentOrderArr = Array.Empty<string>();

    private readonly HashSet<string> _hiddenPlugins = new(StringComparer.OrdinalIgnoreCase);

    public IReadOnlyList<string> ContentOrder { get { lock (_lock) return _contentOrderArr; } }

    public void SetHiddenPlugins(IReadOnlyCollection<string> hiddenIds)
    {
        var next = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var id in hiddenIds)
            if (!string.IsNullOrEmpty(id)) next.Add(id);

        lock (_lock)
        {
            if (next.SetEquals(_hiddenPlugins)) return; // 没变就别惊动渲染侧

            _hiddenPlugins.Clear();
            foreach (var id in next) _hiddenPlugins.Add(id);

            _widgetsVersion++; // 组件集合变了 → 让渲染侧下一帧重建排序快照
        }
    }

    public bool TryGetWidgetPlugin(string widgetId, out string pluginId)
    {
        lock (_lock) return _widgetPluginMap.TryGetValue(widgetId, out pluginId!);
    }

    public IReadOnlyList<IWidget> Widgets
    {
        get
        {
            lock (_lock)
            {
                if (_widgets.Count == 0) return Array.Empty<IWidget>();
                if (_pluginOrder.Count == 0 && _hiddenPlugins.Count == 0) return _widgets.ToArray();

                // 按插件顺序输出，同一插件内部保持其注册顺序
                var ordered = new IWidget[_widgets.Count];
                int n = 0;
                foreach (var pid in _pluginOrder)
                {
                    if (_hiddenPlugins.Contains(pid)) continue; // 被隐藏的插件：组件留着，但不参与排布
                    foreach (var w in _widgets)
                        if (_widgetPluginMap.TryGetValue(w.Id, out var p) && string.Equals(p, pid, StringComparison.OrdinalIgnoreCase))
                            ordered[n++] = w;
                }

                foreach (var w in _widgets)
                {
                    if (_widgetPluginMap.TryGetValue(w.Id, out var p)
                        && (ContainsIgnoreCase(_pluginOrder, p) || _hiddenPlugins.Contains(p))) continue;
                    ordered[n++] = w;
                }

                if (n == ordered.Length) return ordered;
                var trimmed = new IWidget[n];
                Array.Copy(ordered, trimmed, n);
                return trimmed;
            }
        }
    }

    private static bool ContainsIgnoreCase(List<string> list, string value)
    {
        for (int i = 0; i < list.Count; i++)
            if (string.Equals(list[i], value, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    public void SetPluginOrder(IReadOnlyList<string> order)
    {
        lock (_lock)
        {
            _pluginOrder.Clear();
            for (int i = 0; i < order.Count; i++)
            {
                var id = order[i];
                if (string.IsNullOrEmpty(id) || ContainsIgnoreCase(_pluginOrder, id)) continue;
                _pluginOrder.Add(id);
            }
            _contentOrderArr = _pluginOrder.ToArray(); // 渲染侧读取的零分配快照
            _widgetsVersion++; // 让渲染侧下一帧重建排序快照（仍然零稳态分配）
        }
    }

    public IReadOnlyList<ISecondaryWidget> SecondaryWidgets { get { lock (_lock) return _secondaryWidgets.ToArray(); } }
    public IReadOnlyList<(string PluginId, ISettingsPage Page)> SettingsPages { get { lock (_lock) return _settingsPages.ToArray(); } }
    public IReadOnlyList<(string Id, string DisplayName, string Version)> Plugins { get { lock (_lock) return _plugins.ToArray(); } }

    public int WidgetsVersion { get { lock (_lock) return _widgetsVersion; } }

    public void RegisterPlugin(string id, string displayName, string version = "")
    {
        lock (_lock)
        {
            var idx = _plugins.FindIndex(p => p.Id == id);
            if (idx >= 0) _plugins[idx] = (id, displayName, version);
            else _plugins.Add((id, displayName, version));
        }
    }

    public void RegisterWidget(IWidget widget)
    {
        ReplaceDuplicateWidget(widget);
        lock (_lock) { _widgets.Add(widget); _widgetsVersion++; }
    }

    public void RegisterWidget(string pluginId, IWidget widget)
    {
        ReplaceDuplicateWidget(widget);
        lock (_lock)
        {
            _widgets.Add(widget);
            _widgetPluginMap[widget.Id] = pluginId;
            _widgetsVersion++;
        }

        // 别持着宿主锁进插件代码。
        try { widget.OnActivate(CreateScopedHost(pluginId)); }
        catch (Exception ex) { Logger.Error($"[PluginHost] 组件 OnActivate 异常: {widget.Id}", ex); }
    }

    /// <summary>
    /// 同 Id 的旧实例先摘掉。
    ///
    /// <para>必须做：宿主按 <c>Id</c> 找组件（<c>FirstOrDefault</c>），重复登记时**旧实例排在前面**，
    /// 右键 / 详情页请求会被它整个吞掉 —— 插件在 <c>OnRightClick</c> 里发现自己的条目已失效就
    /// 直接 return，而宿主看到「插件声明了 AcceptsRightClick 且回调成功」就不再往下走，
    /// 表现就是**右键完全没反应、详情页永远展不开**。JS 兼容层的「删除 → 重新导入」正好会
    /// 产生这种重复（旧条目退休后宿主没有反注册 API，新条目又登记了一遍）。</para>
    /// </summary>
    private void ReplaceDuplicateWidget(IWidget widget)
    {
        IWidget? dup = null;
        lock (_lock)
        {
            foreach (var w in _widgets)
            {
                if (ReferenceEquals(w, widget)) continue;
                if (string.Equals(w.Id, widget.Id, StringComparison.OrdinalIgnoreCase)) { dup = w; break; }
            }
        }
        if (dup == null) return;

        Logger.Warn($"[PluginHost] 组件 Id 重复（{widget.Id}），旧实例已被替换");
        // 传 dup.Id 而不是 widget.Id：两边大小写不敏感相等，行为完全一样，
        // 但这里要表达的是「摘掉刚找到的那个旧实例」，写 dup 读起来不用回头去比对参数。
        UnregisterWidget(dup.Id);
    }

    /// <summary>
    /// 摘掉一个组件（宿主内部用）。JS 兼容层在包被删除 / 退休时调它，
    /// 否则退休的组件会一直占着同一个 Id 变成「僵尸」，把后来重新导入的同名插件的右键吞掉。
    /// </summary>
    internal bool UnregisterWidget(string widgetId)
    {
        if (string.IsNullOrEmpty(widgetId)) return false;

        List<IWidget>? removed = null;
        bool detailInvalidated = false;
        lock (_lock)
        {
            for (int i = _widgets.Count - 1; i >= 0; i--)
            {
                if (!string.Equals(_widgets[i].Id, widgetId, StringComparison.OrdinalIgnoreCase)) continue;
                (removed ??= new List<IWidget>(1)).Add(_widgets[i]);
                _widgets.RemoveAt(i);
            }
            if (removed == null) return false;

            _widgetPluginMap.Remove(widgetId);
            if (string.Equals(_activeDetailWidgetId, widgetId, StringComparison.OrdinalIgnoreCase))
            {
                _activeDetailWidgetId = null;
                _activeDetailPage = null;
                detailInvalidated = true;
            }
            _widgetsVersion++;
        }

        // 渲染线程此后一帧都画不到这些组件，回调怎么释放都安全。
        try { Renderer.InvalidatePluginSnapshot(); }
        catch (Exception ex) { Logger.Error("[PluginHost] 失效插件渲染快照失败", ex); }

        foreach (var w in removed)
        {
            try { w.OnDeactivate(); }
            catch (Exception ex) { Logger.Error($"[PluginHost] 组件 OnDeactivate 异常: {w.Id}", ex); }
        }

        if (detailInvalidated) DetailPageChanged?.Invoke();
        return true;
    }

    public string? GetWidgetPluginId(string widgetId)
    {
        lock (_lock) return _widgetPluginMap.TryGetValue(widgetId, out var p) ? p : null;
    }

    /// <summary>
    /// 实况窗右键展开时用：插件一般不再单独为实况窗注册详情页，直接复用该插件组件原有的详情页。
    /// 取该插件第一个「有详情页」的组件；没有就返回 null（右键改走 OnExpand）。
    /// </summary>
    public IDetailPage? FindPrimaryDetailPage(string pluginId)
    {
        if (string.IsNullOrEmpty(pluginId)) return null;

        List<IWidget>? candidates = null;
        lock (_lock)
        {
            foreach (var w in _widgets)
            {
                if (_widgetPluginMap.TryGetValue(w.Id, out var p)
                    && string.Equals(p, pluginId, StringComparison.OrdinalIgnoreCase))
                    (candidates ??= new List<IWidget>(1)).Add(w);
            }
        }
        if (candidates == null) return null;

        // 锁外读插件属性（DetailPage 是插件代码，不能占着宿主锁调）。
        foreach (var w in candidates)
        {
            try
            {
                var page = w.DetailPage;
                if (page != null) return page;
            }
            catch (Exception ex)
            {
                Logger.Error($"[PluginHost] 读取组件详情页失败（实况窗复用）: {w.Id}", ex);
            }
        }
        return null;
    }

    /// <summary>
    /// 静默模式的「自定义页面」展示用：取该插件第一个**带详情页**的组件 Id。
    /// 没有详情页就返回 null —— 调用方退回折叠态（等同于 useImportantPresentation = false 的效果）。
    /// </summary>
    public string? FindPrimaryDetailWidgetId(string pluginId)
    {
        if (string.IsNullOrEmpty(pluginId)) return null;

        List<IWidget>? candidates = null;
        lock (_lock)
        {
            foreach (var w in _widgets)
            {
                if (_widgetPluginMap.TryGetValue(w.Id, out var p)
                    && string.Equals(p, pluginId, StringComparison.OrdinalIgnoreCase))
                    (candidates ??= new List<IWidget>(1)).Add(w);
            }
        }
        if (candidates == null) return null;

        // 锁外读插件属性（DetailPage 是插件代码，不能占着宿主锁调）。
        foreach (var w in candidates)
        {
            try
            {
                if (w.DetailPage != null) return w.Id;
            }
            catch (Exception ex)
            {
                Logger.Error($"[PluginHost] 读取组件详情页失败（静默模式自定义页面）: {w.Id}", ex);
            }
        }
        return null;
    }

    /// <summary>设置页「实况窗」一栏用的插件显示名；取不到就退回 Id。</summary>
    public string GetPluginDisplayName(string pluginId)
    {
        if (string.IsNullOrEmpty(pluginId)) return "";
        lock (_lock)
        {
            foreach (var p in _plugins)
            {
                if (!string.Equals(p.Id, pluginId, StringComparison.OrdinalIgnoreCase)) continue;
                return string.IsNullOrWhiteSpace(p.DisplayName) ? p.Id : p.DisplayName;
            }
        }
        return pluginId;
    }

    public void RegisterSecondaryWidget(ISecondaryWidget widget)
    {
        lock (_lock) { _secondaryWidgets.Add(widget); _widgetsVersion++; }
    }

    public void RegisterSecondaryWidget(string pluginId, ISecondaryWidget widget)
    {
        lock (_lock)
        {
            _secondaryWidgets.Add(widget);
            _secondaryWidgetPluginMap[widget.Id] = pluginId;
            _widgetsVersion++;
        }
    }

    // ---- 实况窗（主岛左侧气泡）----
    //
    // 插件不直接碰 LiveWindowHost：一来要按插件记账、卸载时整批回收；二来 LiveWindowHost.Register
    // 会读 window.Id（插件代码），不能持着 _lock 调插件。

    public IDisposable RegisterLiveWindow(string pluginId, ILiveWindow window)
    {
        if (window == null) return NullDisposable.Instance;
        if (string.IsNullOrEmpty(pluginId)) pluginId = "builtin";

        lock (_lock)
        {
            if (_unregistering.Contains(pluginId))
            {
                Logger.Debug($"[PluginHost] 插件 {pluginId} 正在卸载，已拒绝其新的实况窗登记");
                return NullDisposable.Instance;
            }
        }

        // 别持着宿主锁进插件代码（Register 内部会读 window.Id）。
        var inner = LiveWindowHost.Register(pluginId, window);
        if (inner == null) return NullDisposable.Instance;

        var handle = new LiveWindowHandle(this, pluginId, inner);
        bool unloading;
        lock (_lock)
        {
            // 上面那次检查与本段之间可能已经开始卸载：卸载流程已经扫过账本，得自己补注销。
            unloading = _unregistering.Contains(pluginId);
            if (!unloading)
            {
                if (!_liveWindows.TryGetValue(pluginId, out var list))
                    _liveWindows[pluginId] = list = new List<(ILiveWindow, IDisposable)>(1);
                list.Add((window, handle));
            }
        }

        if (unloading)
        {
            handle.Dispose();
            Logger.Debug($"[PluginHost] 插件 {pluginId} 开始卸载后仍登记了实况窗，已立即撤销");
            return NullDisposable.Instance;
        }
        return handle;
    }

    private void ForgetLiveWindow(string pluginId, IDisposable handle)
    {
        lock (_lock)
        {
            if (!_liveWindows.TryGetValue(pluginId, out var list)) return;
            for (int i = 0; i < list.Count; i++)
            {
                if (!ReferenceEquals(list[i].Handle, handle)) continue;
                list.RemoveAt(i);
                break;
            }
            if (list.Count == 0) _liveWindows.Remove(pluginId);
        }
    }

    public void RegisterSettingsPage(string pluginId, ISettingsPage page)
    {
        lock (_lock) _settingsPages.Add((pluginId, page));
    }

    // ---- 卸载目录登记 ----

    public void RegisterUninstallDirectory(string pluginId, string path)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(path)) return;

        string full;
        try { full = Path.GetFullPath(path.Trim()); }
        catch (Exception ex) { Logger.Warn($"[PluginHost] {pluginId} 的卸载目录无法规范化，已忽略：{path} — {ex.Message}"); return; }

        lock (_lock)
        {
            if (_uninstallDirs.ContainsKey(pluginId))
            {
                // 「最多注册一个」：第二次起一律忽略。覆盖会让先注册的那份悄悄失去删除机会。
                Logger.Warn($"[PluginHost] {pluginId} 重复注册卸载目录，已忽略第二份：{full}");
                return;
            }
            _uninstallDirs[pluginId] = full;
        }
        Logger.Info($"[PluginHost] {pluginId} 注册卸载目录：{full}");
    }

    public string? GetUninstallDirectory(string pluginId)
    {
        if (string.IsNullOrEmpty(pluginId)) return null;
        lock (_lock) return _uninstallDirs.TryGetValue(pluginId, out var dir) ? dir : null;
    }

    /// <summary>插件卸载时清掉登记：重新加载会再注册一次，留着旧值会把第二次注册挡在门外。</summary>
    public void ClearUninstallDirectory(string pluginId)
    {
        if (string.IsNullOrEmpty(pluginId)) return;
        lock (_lock) _uninstallDirs.Remove(pluginId);
    }

    // ---- 卸载前操作 ----

    public void RegisterUninstallAction(string pluginId, Action action)
    {
        if (string.IsNullOrEmpty(pluginId) || action == null) return;
        // 后注册覆盖先注册：插件运行中换掉清理目标是合理需求，不像目录那样只能认第一次。
        lock (_lock) _uninstallActions[pluginId] = action;
        Logger.Info($"[PluginHost] {pluginId} 注册了卸载前操作");
    }

    /// <summary>
    /// 执行并摘掉插件登记的卸载前操作。异常只记日志 —— 清理失败不能把卸载卡住，
    /// 否则用户点「卸载」会既不成功也不报错。
    /// </summary>
    public void RunUninstallAction(string pluginId)
    {
        if (string.IsNullOrEmpty(pluginId)) return;

        Action? action;
        lock (_lock)
        {
            if (!_uninstallActions.TryGetValue(pluginId, out action)) return;
            _uninstallActions.Remove(pluginId);   // 先摘再跑：万一它自己抛错，也不会留着下次再跑一遍
        }

        try { action(); }
        catch (Exception ex) { Logger.Error($"[PluginHost] {pluginId} 的卸载前操作抛出异常", ex); }
    }

    /// <summary>卸载收尾时兜底清掉：委托会带着插件程序集的引用，留着会让加载上下文退不掉。</summary>
    public void ClearUninstallAction(string pluginId)
    {
        if (string.IsNullOrEmpty(pluginId)) return;
        lock (_lock) _uninstallActions.Remove(pluginId);
    }

    public void InvalidateWidgetLayout()
    {
        lock (_lock) _widgetsVersion++;
    }

    public float GetPluginRowBudget() => Renderer.GetPluginRowBudget();

    /// <summary>
    /// 插件改了内容、详情页尺寸该跟着变：让渲染侧下一帧重读 MeasureWidth / MeasureHeight。
    /// 岛内详情页和实况窗浮动面板都走这一条，插件不用区分自己现在开在哪。
    /// </summary>
    public void InvalidateDetailPageSize()
    {
        Renderer.RequestDetailPageResize();
        try { LiveWindowHost.RequestPanelResize(); }
        catch (Exception ex) { Logger.Error("[PluginHost] 请求重测实况窗面板尺寸异常", ex); }
    }

    public float GetSlotBudget(string widgetId) => Renderer.GetPluginRowRemainingForWidget(widgetId);

    public float GetPluginRowBudgetFor(string pluginId) => Renderer.GetPluginRowRemaining(pluginId);

    public IPluginHost CreateScopedHost(string pluginId) => new ScopedPluginHost(this, pluginId);

    public RenderTheme CurrentTheme => Renderer.GetCurrentTheme();
    public int BackgroundMaterialIndex => Renderer.IslandMaterialIndex;
    public IslandGeometry CurrentIslandGeometry => Renderer.CurrentIslandGeometry;

    // ---- MSP 插件接口（实验性）----
    //
    // 这几个方法的 pluginId 都由 ScopedPluginHost 绑定，插件自己传不进来 ——
    // 所以「谁注册的」在类型上就不会记错。
    public IDisposable RegisterMspTool(
        string pluginId, string tool, string description, Delegate handler, JsonElement? inputSchema = null)
        => MspPluginRegistry.RegisterTool(pluginId, tool, description, handler, inputSchema);

    public IDisposable RegisterMspToolsFrom(string pluginId, object instance)
        => MspPluginRegistry.RegisterToolsFrom(pluginId, instance);

    public IDisposable DeclareMspSignal(string pluginId, string action, string description)
        => MspPluginRegistry.DeclareSignal(pluginId, action, description);

    public void PublishMspSignal(string path, object? payload)
        => MspPluginRegistry.PublishSignal(path, payload);

    // ---- 刷新调度 ----
    public IDisposable ScheduleRefresh(string pluginId, TimeSpan interval, Action callback)
    {
        var handle = new RefreshHandle(interval, callback);

        lock (_lock)
        {
            if (_unregistering.Contains(pluginId))
            {
                handle.Dispose();
                Logger.Debug($"[PluginHost] 插件 {pluginId} 正在卸载，已忽略其新的刷新登记");
                return handle;
            }

            if (!_refreshes.TryGetValue(pluginId, out var list))
                _refreshes[pluginId] = list = new List<IDisposable>();
            list.Add(handle);
        }
        return handle;
    }

    internal void SetUnregistering(string pluginId, bool value)
    {
        if (string.IsNullOrEmpty(pluginId)) return;
        lock (_lock)
        {
            if (value) _unregistering.Add(pluginId);
            else _unregistering.Remove(pluginId);
        }
    }

    // ---- 提醒（接现有 Toast 流） ----
    internal event Action<ToastData>? ReminderDisplayRequested;
    public event Action<ToastData>? ReminderPosted;

    public void PostReminder(ReminderData reminder) => PresentReminder(reminder, publish: true, pluginId: null);

    internal void ShowReminder(ReminderData reminder, string pluginId) =>
        PresentReminder(reminder, publish: false, pluginId: pluginId);

    private void PresentReminder(ReminderData reminder, bool publish, string? pluginId)
    {
        var duration = reminder.Duration;
        if (duration <= TimeSpan.Zero) duration = TimeSpan.FromSeconds(4);
        else if (duration < TimeSpan.FromSeconds(1)) duration = TimeSpan.FromSeconds(1);
        else if (duration > TimeSpan.FromSeconds(60)) duration = TimeSpan.FromSeconds(60);

        var onClick = reminder.OnClick;
        if (!publish && onClick is { } privateClick)
        {
            onClick = () =>
            {
                try { privateClick(); }
                catch (Exception) { Logger.Warn($"[PluginHost] 插件 {pluginId} 的私密提醒点击回调失败"); }
            };
        }

        var toast = new ToastData
        {
            // 来源标签：调用方给了就用它（MSP 接入用它标出对端节点 id / 调用方给的 kind），
            // 没给则保持原文案 —— 插件调用方的显示一个字节都不变。
            AppName = string.IsNullOrWhiteSpace(reminder.Source) ? "插件提醒" : DetachString(reminder.Source),
            Title = DetachString(reminder.Title),
            Body = DetachString(reminder.Body),
            ProcessName = "PluginReminder",
            NotificationId = (uint)Environment.TickCount,
            Duration = duration,
            OnClick = onClick
        };
        string iconSpec = DetachString(reminder.IconPath);
        string avatarSpec = DetachString(reminder.AvatarPath);

        if (publish)
            Logger.Info($"[PluginHost] 插件提醒已投递: {toast.Title} — {toast.Body}");
        else
            Logger.Info($"[PluginHost] 插件 {pluginId} 已投递私密提醒");

        ReminderDisplayRequested?.Invoke(toast);
        if (publish)
            ReminderPosted?.Invoke(toast);

        // 头像优先级最高：先起它的解析，让它在预览窗口里更早到位；没头像时才轮得到 icon。
        ToastIconProvider.ResolveInBackground(avatarSpec, bmp => toast.Avatar = bmp, logDetails: publish);
        ToastIconProvider.ResolveInBackground(iconSpec, bmp => toast.CustomIcon = bmp, logDetails: publish);
    }

    internal static string DetachString(string? s)
        => string.IsNullOrEmpty(s) ? string.Empty : new string(s.ToCharArray());

    // ---- 设置持久化 ----
    public string GetSetting(string pluginId, string key, string fallback)
    {
        try
        {
            using var reg = Registry.CurrentUser.CreateSubKey(RegistryBase);
            return reg?.GetValue(PrefixedKey(pluginId, key)) as string ?? fallback;
        }
        catch { return fallback; }
    }

    public void SetSetting(string pluginId, string key, string value)
    {
        try
        {
            using var reg = Registry.CurrentUser.CreateSubKey(RegistryBase);
            reg?.SetValue(PrefixedKey(pluginId, key), value);
        }
        catch (Exception ex) { Logger.Error($"保存插件设置失败: {pluginId}.{key}", ex); }

        Action? handler;
        lock (_lock) _settingsHandlers.TryGetValue(pluginId, out handler);
        handler?.Invoke();
    }

    internal void AddSettingsHandler(string pluginId, Action? handler)
    {
        lock (_lock)
        {
            _settingsHandlers.TryGetValue(pluginId, out var cur);
            _settingsHandlers[pluginId] = cur + handler;
        }
    }

    internal void RemoveSettingsHandler(string pluginId, Action? handler)
    {
        lock (_lock)
        {
            _settingsHandlers.TryGetValue(pluginId, out var cur);
            var next = cur - handler;
            if (next == null) _settingsHandlers.Remove(pluginId);
            else _settingsHandlers[pluginId] = next;
        }
    }

    private static string PrefixedKey(string pluginId, string key) => $"Plugin.{pluginId}.{key}";

    // ---- 注销（热卸载 / 热重载的核心） ----
    public void UnregisterPlugin(string pluginId)
    {
        List<IDisposable>? refreshes = null;
        List<IPluginWindow>? windows = null;
        List<IWidget>? removedWidgets = null;
        List<(ILiveWindow Window, IDisposable Handle)>? liveWindows = null;
        bool detailInvalidated = false;
        lock (_lock)
        {
            if (_activeDetailWidgetId != null)
            {
                bool ownsActive = _widgetPluginMap.TryGetValue(_activeDetailWidgetId, out var ap)
                                  && string.Equals(ap, pluginId, StringComparison.OrdinalIgnoreCase);
                bool widgetGone = !_widgets.Any(w => string.Equals(w.Id, _activeDetailWidgetId, StringComparison.OrdinalIgnoreCase));
                if (ownsActive || widgetGone)
                {
                    _activeDetailWidgetId = null;
                    _activeDetailPage = null;
                    detailInvalidated = true;
                }
            }

            foreach (var w in _widgets.Where(w => _widgetPluginMap.TryGetValue(w.Id, out var p) && p == pluginId).ToArray())
            {
                _widgets.Remove(w);
                _widgetPluginMap.Remove(w.Id);
                (removedWidgets ??= new List<IWidget>(1)).Add(w);   // 留到锁外做「组件被停用」回调
            }
            foreach (var w in _secondaryWidgets.Where(w => _secondaryWidgetPluginMap.TryGetValue(w.Id, out var p) && p == pluginId).ToArray())
            {
                _secondaryWidgets.Remove(w);
                _secondaryWidgetPluginMap.Remove(w.Id);
            }
            _settingsPages.RemoveAll(p => p.PluginId == pluginId);
            _plugins.RemoveAll(p => p.Id == pluginId);
            _settingsHandlers.Remove(pluginId);
            _widgetsVersion++;
            if (_refreshes.TryGetValue(pluginId, out var list))
            {
                refreshes = list;
                _refreshes.Remove(pluginId);
            }
            if (_windows.TryGetValue(pluginId, out var winList))
                windows = winList;
            if (_liveWindows.TryGetValue(pluginId, out var liveList))
            {
                liveWindows = liveList;
                _liveWindows.Remove(pluginId);
            }
        }

        // 渲染线程此后一帧都画不到这些组件，回调怎么释放都安全。
        if (removedWidgets != null)
        {
            Renderer.InvalidatePluginSnapshot();

            foreach (var w in removedWidgets)
            {
                try { w.OnDeactivate(); }
                catch (Exception ex) { Logger.Error($"[PluginHost] 组件 OnDeactivate 异常: {w.Id}", ex); }
            }
        }

        // 卸载的插件不再有资格让岛出现：残留的「重要信息」必须当场清掉，
        // 否则静默模式下岛会被一个已经不存在的插件永远钉在屏上。
        SilentMode.Clear(pluginId);

        if (refreshes != null)
            foreach (var r in refreshes)
                try { r.Dispose(); } catch { }

        // MSP：把该插件注册的工具/信号从清单里摘掉。
        // 放在锁外：它会推清单（可能触发对端 I/O），不该占着 _lock。
        try { MspPluginRegistry.RemovePlugin(pluginId); }
        catch (Exception ex) { Logger.Warn($"[PluginHost] 摘除 {pluginId} 的 MSP 接口失败: {ex.Message}"); }

        // 实况窗：先让宿主把窗与插件对象断开（之后渲染线程再不会回调插件），
        // 再清账本。RemoveOwner 会同步回调一次 OnRemoved，所以必须留在锁外。
        try { LiveWindowHost.RemoveOwner(pluginId); }
        catch (Exception ex) { Logger.Error($"[PluginHost] 注销 {pluginId} 的实况窗失败", ex); }

        if (liveWindows != null)
            foreach (var (_, handle) in liveWindows)
                try { handle.Dispose(); } catch { }

        if (windows != null)
        {
            foreach (var w in windows.ToArray())
            {
                try
                {
                    if (w is PluginWindow pw0) pw0.DetachPluginCallbacks();

                    if (w is PluginWindow pw && pw.TryDestroyNow()) continue;

                    w.Close();
                    ScheduleWindowCloseRetry(w);
                }
                catch { /* 单个窗口关不掉不影响其余资源回收，重试队列会继续尝试 */ }
            }
        }

        if (detailInvalidated) DetailPageChanged?.Invoke();
    }

    private void ScheduleWindowCloseRetry(IPluginWindow window)
    {
        lock (_lock)
        {
            if (window is PluginWindow pw && pw.IsDestroyed) return;
            if (!_pendingWindowClose.Contains(window)) _pendingWindowClose.Add(window);
        }
    }

    internal void DrainPendingWindowClose()
    {
        if (_pendingWindowClose.Count == 0) return;

        IPluginWindow[] batch;
        lock (_lock) batch = _pendingWindowClose.ToArray();

        foreach (var w in batch)
        {
            _windowCloseAttempts++;
            try
            {
                if (w is PluginWindow pw && pw.IsDestroyed)
                {
                    lock (_lock) _pendingWindowClose.Remove(w);
                    continue;
                }
                if (w is PluginWindow pw2 && pw2.TryDestroyNow())
                {
                    lock (_lock) _pendingWindowClose.Remove(w);
                    continue;
                }
                w.Close();
            }
            catch (Exception ex)
            {
                Logger.Debug($"[PluginHost] 重试关闭插件窗口失败：{ex.GetType().Name}");
            }
        }

        if (_windowCloseAttempts >= 36000 && _pendingWindowClose.Count > 0)
        {
            IPluginWindow[] giveUp;
            lock (_lock)
            {
                giveUp = _pendingWindowClose.ToArray();
                _pendingWindowClose.Clear();
            }
            _windowCloseAttempts = 0;

            foreach (var w in giveUp)
            {
                try { w.Close(); } catch { }
                ForgetWindowAccounting(w);
            }
            Logger.Warn($"[PluginHost] {giveUp.Length} 个插件窗口长时间无法销毁，已停止重试并注销记账（它们的插件回调早已切断）");
        }
    }

    private void ForgetWindowAccounting(IPluginWindow window)
    {
        lock (_lock)
        {
            _pendingWindowClose.Remove(window);
            foreach (var kv in _windows)
            {
                if (!kv.Value.Remove(window)) continue;
                if (kv.Value.Count == 0) _windows.Remove(kv.Key);
                return;
            }
        }
    }

    // ---- 交互调度：详情页（右键展开） ----

    public IDetailPage? ActiveDetailPage { get { lock (_lock) return _activeDetailPage; } }

    public string? ActiveDetailWidgetId { get { lock (_lock) return _activeDetailWidgetId; } }

    public bool HasActiveDetailPage { get { lock (_lock) return _activeDetailPage != null; } }

    /// <summary>
    /// 启动宽限期内、且当前不是普通模式时，忽略插件主动打开详情页的请求。
    ///
    /// <para>原因：待机 / 静默模式下岛体是「胶囊态」，插件在 Initialize 里自动弹详情页会把岛撑成大面板，
    /// 把静默模式顶开（用户看到的是「一启动岛就杵在那里、不隐藏」）。宽限期很短（3 秒），
    /// 之后插件自己开、用户点开都照常。</para>
    /// </summary>
    private static bool AutoDetailSuppressed
    {
        get
        {
            if (Renderer.RegularActive) return false;
            // 静默模式自己声明了「用自定义页面展示」的，走 SyncSilentPresentation 那条路要放行。
            if (NotchWindow.InStartupGrace) return true;
            // 待机 / 静默模式下，插件自己弹的详情页一律压掉；只有紧挨用户手势（点击 / 右键）的那次放行。
            return Environment.TickCount - Renderer.LastUserInputMs > 600;
        }
    }

    public bool OpenDetailPage(string widgetId)
    {
        if (string.IsNullOrEmpty(widgetId)) return false;

        if (AutoDetailSuppressed)
        {
            Logger.Info($"[PluginHost] 待机 / 静默模式，忽略插件自动展开详情页: {widgetId}");
            return false;
        }

        IWidget? target;
        lock (_lock)
            target = _widgets.FirstOrDefault(w => string.Equals(w.Id, widgetId, StringComparison.OrdinalIgnoreCase));
        if (target == null) return false;

        IDetailPage? page;
        try { page = target.DetailPage; }
        catch (Exception ex)
        {
            Logger.Error($"[PluginHost] 读取组件详情页失败: {widgetId}", ex);
            return false;
        }
        if (page == null) return false;

        lock (_lock)
        {
            if (ReferenceEquals(_activeDetailPage, page)
                && string.Equals(_activeDetailWidgetId, widgetId, StringComparison.OrdinalIgnoreCase)) return true;
            _activeDetailWidgetId = widgetId;
            _activeDetailPage = page;
        }
        Logger.Info($"[PluginHost] 已展开插件详情页: {widgetId}");
        DetailPageChanged?.Invoke();
        return true;
    }

    public void CloseDetailPage()
    {
        bool had;
        lock (_lock)
        {
            had = _activeDetailPage != null;
            _activeDetailWidgetId = null;
            _activeDetailPage = null;
        }
        if (!had) return;
        Logger.Info("[PluginHost] 已收起插件详情页");
        DetailPageChanged?.Invoke();
    }

    /// <summary>收起实况窗气泡展开的浮动详情页（没有展开时什么也不做）。</summary>
    public void CloseLiveWindowDetailPage()
    {
        try { LiveWindowHost.ClosePanel(); }
        catch (Exception ex) { Logger.Error("[PluginHost] 收起实况窗详情页异常", ex); }
    }

    public bool ToggleDetailPage(string widgetId)
    {
        if (string.IsNullOrEmpty(widgetId)) return false;

        bool closed = false;
        lock (_lock)
        {
            // 已展开的正是它 → 收起
            if (_activeDetailPage != null
                && string.Equals(_activeDetailWidgetId, widgetId, StringComparison.OrdinalIgnoreCase))
            {
                _activeDetailWidgetId = null;
                _activeDetailPage = null;
                closed = true;
            }
        }

        if (closed)
        {
            Logger.Info($"[PluginHost] 已收起插件详情页: {widgetId}");
            DetailPageChanged?.Invoke();
            return true;
        }
        return OpenDetailPage(widgetId);
    }

    // ---- 窗口 ----
    public IPluginWindow CreateWindow(string pluginId, string title, int width, int height)
    {
        var win = new PluginWindow(this, pluginId, title, width, height);
        win.Show();   // Show() 内部会调 AttachWindow 完成登记
        return win;
    }

    public bool StartFileDrag(IReadOnlyList<string> paths, bool allowMove = false)
        => NotchWindow.StartFileDragOnIsland(paths, allowMove);

    internal void AttachWindow(string pluginId, IPluginWindow window)
    {
        lock (_lock)
        {
            if (_unregistering.Contains(pluginId))
            {
                Logger.Debug($"[PluginHost] 插件 {pluginId} 正在卸载，已拒绝其新窗口的登记");
                if (!_pendingWindowClose.Contains(window)) _pendingWindowClose.Add(window);
                return;
            }

            if (!_windows.TryGetValue(pluginId, out var list))
                _windows[pluginId] = list = new List<IPluginWindow>(1);
            if (!list.Contains(window)) list.Add(window);
        }
    }

    internal void DetachWindow(string pluginId, IPluginWindow window)
    {
        lock (_lock)
        {
            if (_pendingWindowClose.Contains(window)) _pendingWindowClose.Remove(window);

            if (!_windows.TryGetValue(pluginId, out var list)) return;
            list.Remove(window);
            if (list.Count == 0) _windows.Remove(pluginId);
        }
    }

    private sealed class LiveWindowHandle : IDisposable
    {
        private readonly PluginHost _host;
        private readonly string _pluginId;
        private readonly IDisposable _inner;
        private int _disposed;

        public LiveWindowHandle(PluginHost host, string pluginId, IDisposable inner)
        {
            _host = host;
            _pluginId = pluginId;
            _inner = inner;
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 1) return;

            _host.ForgetLiveWindow(_pluginId, this);
            // 注销会触发插件 OnRemoved 回调，异常只记日志，别让插件的 Dispose 把调用方带崩。
            try { _inner.Dispose(); }
            catch (Exception ex) { Logger.Error($"[PluginHost] 注销实况窗失败: {_pluginId}", ex); }
        }
    }

    // 登记被拒（卸载中 / 窗口无效）时给插件一个空句柄：插件照常 Dispose，不必写 null 判断。
    private sealed class NullDisposable : IDisposable
    {
        public static readonly NullDisposable Instance = new();
        public void Dispose() { }
    }

    private sealed class RefreshHandle : IDisposable
    {
        private readonly System.Timers.Timer _timer;
        private readonly Action _callback;
        private int _disposed;
        private int _running;

        public RefreshHandle(TimeSpan interval, Action callback)
        {
            _callback = callback;
            _timer = new System.Timers.Timer(Math.Max(interval.TotalMilliseconds, 100.0));
            _timer.Elapsed += OnElapsed;
            _timer.AutoReset = true;
            _timer.Start();
        }

        private void OnElapsed(object? sender, System.Timers.ElapsedEventArgs e)
        {
            // 防重入：上次回调未跑完则跳过本次
            if (System.Threading.Interlocked.Exchange(ref _running, 1) == 1) return;
            try { _callback(); }
            catch (Exception ex) { Logger.Error("插件刷新回调异常", ex); }
            finally { System.Threading.Interlocked.Exchange(ref _running, 0); }
        }

        public void Dispose()
        {
            if (System.Threading.Interlocked.Exchange(ref _disposed, 1) == 1) return;
            _timer.Stop();
            _timer.Elapsed -= OnElapsed;
            _timer.Dispose();
        }
    }
}

public sealed class ScopedPluginHost : IPluginHost
{
    private readonly PluginHost _host;
    private readonly string _pluginId;

    internal ScopedPluginHost(PluginHost host, string pluginId)
    {
        _host = host;
        _pluginId = pluginId;
    }

    public void RegisterWidget(IWidget widget) => _host.RegisterWidget(_pluginId, widget);
    public void RegisterSecondaryWidget(ISecondaryWidget widget) => _host.RegisterSecondaryWidget(_pluginId, widget);
    public void RegisterSettingsPage(ISettingsPage page) => _host.RegisterSettingsPage(_pluginId, page);
    public IDisposable RegisterLiveWindow(ILiveWindow window) => _host.RegisterLiveWindow(_pluginId, window);

    public RenderTheme CurrentTheme => _host.CurrentTheme;
    public int BackgroundMaterialIndex => _host.BackgroundMaterialIndex;
    public IslandGeometry CurrentIslandGeometry => _host.CurrentIslandGeometry;
    public void PostReminder(ReminderData reminder) => _host.PostReminder(reminder);
    public void ShowReminder(ReminderData reminder) => _host.ShowReminder(reminder, _pluginId);
    public string GetSetting(string key, string fallback) => _host.GetSetting(_pluginId, key, fallback);
    public void SetSetting(string key, string value) => _host.SetSetting(_pluginId, key, value);
    public event Action? SettingsChanged
    {
        add => _host.AddSettingsHandler(_pluginId, value);
        remove => _host.RemoveSettingsHandler(_pluginId, value);
    }
    public IDisposable ScheduleRefresh(TimeSpan interval, Action callback) => _host.ScheduleRefresh(_pluginId, interval, callback);
    public void RequestRedraw() { /* 常驻 60FPS 渲染下为空操作，事件驱动化预留 */ }
    public void InvalidateWidgetLayout() => _host.InvalidateWidgetLayout();
    public float GetPluginRowBudget() => _host.GetPluginRowBudgetFor(_pluginId);

    public float GetSlotBudget(string widgetId) => _host.GetSlotBudget(widgetId);
    public void OpenDetailPage(string widgetId) => _host.OpenDetailPage(widgetId);
    public bool TryOpenDetailPage(string widgetId) => _host.OpenDetailPage(widgetId);
    public void CloseDetailPage() => _host.CloseDetailPage();

    public void CloseLiveWindowDetailPage() => _host.CloseLiveWindowDetailPage();
    public bool ToggleDetailPage(string widgetId) => _host.ToggleDetailPage(widgetId);
    public void InvalidateDetailPageSize() => _host.InvalidateDetailPageSize();
    public IPluginWindow CreateWindow(string title, int width, int height) => _host.CreateWindow(_pluginId, title, width, height);
    public bool StartFileDrag(IReadOnlyList<string> paths, bool allowMove = false) => _host.StartFileDrag(paths, allowMove);
    public void RegisterUninstallDirectory(string path) => _host.RegisterUninstallDirectory(_pluginId, path);
    public void RegisterUninstallAction(Action action) => _host.RegisterUninstallAction(_pluginId, action);

    // MSP 插件接口：pluginId 由这里绑定，插件侧看不到也传不进来。
    public IDisposable RegisterMspTool(string tool, string description, Delegate handler, JsonElement? inputSchema = null)
        => _host.RegisterMspTool(_pluginId, tool, description, handler, inputSchema);
    public IDisposable RegisterMspToolsFrom(object instance) => _host.RegisterMspToolsFrom(_pluginId, instance);
    public IDisposable DeclareMspSignal(string action, string description)
        => _host.DeclareMspSignal(_pluginId, action, description);
    public void PublishMspSignal(string path, object? payload) => _host.PublishMspSignal(path, payload);

    // 静默模式：插件 Id 由这里绑定，插件只报「有没有重要信息」。
    public void SetImportantInformation(bool hasImportant, bool useImportantPresentation = false)
        => SilentMode.Report(_pluginId, hasImportant, useImportantPresentation);

    // 插件自请求禁用（组件自带「关闭组件」菜单等）：等同插件中心关掉开关。
    public void DisableSelf() => PluginManager.Instance.DisableById(_pluginId);

    // 应用实际 logo（四级解析 + 宿主统一缓存，岛内 Toast 同源）。返回独立 Copy 归插件所有。
    public SKBitmap? GetAppLogo(string? aumid) => AppIconProvider.Get(aumid);
}
