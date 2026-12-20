using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.Win32;
using System.Windows.Threading;
using NotchPeninsula.JsCompat;

namespace NotchPeninsula.Plugins;

public enum PluginState
{
    NotLoaded,
    Loaded,
    Failed
}

/// <summary>
/// 加载失败的具体原因。把「装不上」拆成用户看得懂、也能自己动手的那几种 ——
/// 全都弹同一句「不兼容」等于什么都没说。
/// </summary>
public enum PluginFailureKind
{
    None,
    /// <summary>程序集里找不到 INotchPlugin 实现：多半是插件自带了一份宿主接口副本，或根本不是 NPS 插件。</summary>
    NotAPlugin,
    /// <summary>不是合法的 .NET 程序集 / 位数不匹配（AnyCPU 以外的 x86 插件等）/ 文件损坏。</summary>
    BadImage,
    /// <summary>缺依赖文件：插件包没解全，或依赖的 dll 没一起放进来。</summary>
    MissingDependency,
    /// <summary>引用了当前宿主里不存在的类型或成员：按旧版 API 编译的插件。</summary>
    HostMismatch,
    /// <summary>构造实例或 Initialize 抛了异常。</summary>
    InitFailed,
    /// <summary>导入的文件既不是 .dll 也不是 .zip：插件入口只认这两种格式。</summary>
    UnsupportedFile,
    Other,
}

public sealed class PluginEntry
{
    public string Key { get; init; } = "";
    public string DllPath { get; set; } = "";
    public bool IsFolderLayout { get; init; }
    public string RootDir { get; init; } = "";

    public string Id { get; internal set; } = "";
    public string DisplayName { get; set; } = "";
    public string Version { get; internal set; } = "";
    public string Author { get; internal set; } = "";
    public PluginState State { get; internal set; } = PluginState.NotLoaded;
    public string? Error { get; internal set; }

    /// <summary>加载失败的归类（<see cref="PluginFailureKind.None"/> = 没失败过）。错误原文仍在 <see cref="Error"/>。</summary>
    public PluginFailureKind Failure { get; internal set; } = PluginFailureKind.None;

    internal string CachedName { get; set; } = "";

    public bool IsEnabled => State == PluginState.Loaded;

    internal INotchPlugin? Instance;
    internal PluginLoadContext? Context;
    internal string? ShadowDir;

    public string FriendlyName
    {
        get
        {
            if (!string.IsNullOrWhiteSpace(DisplayName)) return DisplayName;
            if (!string.IsNullOrWhiteSpace(CachedName)) return CachedName;
            return Path.GetFileNameWithoutExtension(DllPath);
        }
    }
}

public sealed class PluginManager
{
    public const string MarketplaceUrl = "https://nps.georgewu.top/market";

    /// <summary>
    /// 插件导入只认 .dll / .zip：单文件插件直接给 dll，带附属文件的插件打包成 zip。
    /// 拖入、文件选择框、市场安装三条入口都走这里，别再各写一份扩展名判断。
    /// </summary>
    public static bool IsSupportedImportFile(string? path)
        => path != null
           && (path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
               || path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase));

    public static bool IsPluginDll(string? path)
        => path != null && path.EndsWith(".dll", StringComparison.OrdinalIgnoreCase);

    public static bool IsPluginPackage(string? path)
        => path != null && path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);

    public const string SupportedImportHint = "仅支持导入 .dll 或 .zip 插件";

    private const string RegistryBase = @"SOFTWARE\NotchPeninsula";
    private const string DisabledListValue = "Plugins_Disabled";
    // 「忽略更新」清单：只影响提醒 / 一键更新，不影响市场页手动点单条「更新」。
    private const string UpdateIgnoredListValue = "Plugins_UpdateIgnored";
    private const string OrderListValue = "Plugins_Order";
    private const string HiddenListValue = "Plugins_Hidden";
    private const string SilentHiddenListValue = "Plugins_SilentHidden";
    private const string NameCacheValue = "Plugins_Names";
    private const string NoPluginError = "DLL 中未找到 INotchPlugin 的实现";

    private static readonly Lazy<PluginManager> _lazy = new(() => new PluginManager());
    public static PluginManager Instance => _lazy.Value;

    private readonly PluginHost _host = new();
    private readonly List<PluginEntry> _entries = new();

    // 分批加载状态：Initialize 不再一口气做完，每个插件一个消息回合
    private Dispatcher? _uiDispatcher;
    private volatile bool _loadBatchRunning;
    private int _loadBatchTotal;
    private readonly Stopwatch _loadBatchClock = new();
    private readonly HashSet<string> _disabled = new(StringComparer.OrdinalIgnoreCase);
    // 用户勾了「忽略更新」的插件（按市场 Id 记）：不提醒、不进一键更新。
    private readonly HashSet<string> _updateIgnored = new(StringComparer.OrdinalIgnoreCase);
    // 插件照常运行（不卸载、不禁用），下次启动也保持不显示。
    private readonly HashSet<string> _hidden = new(StringComparer.OrdinalIgnoreCase);

    // 静默模式的显示列表：这里存的是「静默模式下不显示」的插件 Key。
    // 与 _hidden（普通模式的勾选）完全独立 —— 两套模式各有各的勾选，排序共用 _order。
    private readonly HashSet<string> _silentHidden = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<string> _order = new();
    private readonly List<string> _rawOrder = new();
    private bool _orderMigrated;

    /// <summary>
    /// 更新安装（同一个 Id 换新文件）时，旧版在「显示顺序」里的位置先记在这里，等新版加载成功后原样插回去。
    ///
    /// <para>
    /// 为什么需要它：市场 / 拖入 zip 的更新路径是「先 Remove 旧版（Remove 会把旧 Key 从顺序表里删掉）→
    /// Refresh 发现新目录 → LoadAfterInstall」。等到加载成功时，旧版的位置信息已经没了，
    /// 新 Key 只能被 EnsureOrder 追加到末尾 —— 用户看到的就是「更新一次，插件跑到最后」。
    /// 这里按插件 Id 记账（Key 会随目录 / dll 名变化，Id 才稳定），新版加载成功时恢复。
    /// </para>
    /// </summary>
    private readonly Dictionary<string, (int Index, bool Hidden)> _pendingOrderSlots =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    private readonly Dictionary<string, string> _nameCache = new(StringComparer.OrdinalIgnoreCase);

    public PluginHost Host => _host;

    // 有了这个序号就能只在真变了的时候重建一次。
    private int _changeVersion;

    private readonly object _displayItemsLock = new();
    private IReadOnlyList<DisplayItem>? _displayItemsCache;
    private int _displayItemsVersion = -1;
    private IReadOnlyList<DisplayItem>? _silentDisplayItemsCache;
    private int _silentDisplayItemsVersion = -1;

    // 静默模式聚合快照：按显示顺序列出「勾选了 + 正在上报重要信息」的插件 Id。
    // 每次都重建数组（只在版本变化时），数组本身不再修改，所以渲染线程可以直接遍历。
    private string[] _silentImportantIds = Array.Empty<string>();
    private int _silentSnapshotRevision = -1;
    private int _silentSnapshotChange = -1;

    public int ChangeVersion => System.Threading.Volatile.Read(ref _changeVersion);
    public string PluginsRoot { get; }
    public IReadOnlyList<PluginEntry> Entries { get { lock (_lock) return _entries.ToArray(); } }

    public event Action? Changed;

    public IReadOnlyList<string> Order { get { lock (_lock) return _order.ToArray(); } }

    /// <summary>兼容层改了启用状态时调用：让「显示内容」等缓存快照失效。</summary>
    public void NotifyDisplayChanged() => RaiseChanged();

    private PluginManager()
    {
        PluginsRoot = Path.Combine(GetAppDirectory(), "plugins");
        LoadDisabledList();
        LoadHiddenList();
        LoadSilentHiddenList();
        LoadOrderList();
        LoadNameCache();
        LoadUpdateIgnoredList();
    }

    // ---- 生命周期 ----

    public void Initialize()
    {
        try
        {
            CleanShadowRoot();
            Directory.CreateDirectory(PluginsRoot);
            Refresh();
        }
        catch (Exception ex)
        {
            Logger.Error("[PluginManager] 初始化失败", ex);
            return;
        }

        var todo = new List<PluginEntry>();
        foreach (var e in Entries)
            if (!_disabled.Contains(e.Key) && e.State != PluginState.Loaded)
                todo.Add(e);

        // 逐帧加载：一次把 8 个插件的「影子拷贝 + 程序集加载 + JIT + 插件自己的 Initialize」
        // 连着做完，UI 线程会好几秒不响应消息 —— 观感就是「启动时岛体整体卡住」。
        // 这里改成每个插件占一个消息回合（Background 优先级），回合之间消息循环能照常跑，
        // 拖拽 / 悬停 / 窗口动画都不会被整段吃掉。
        var disp = Dispatcher.FromThread(Thread.CurrentThread);
        if (disp == null || todo.Count == 0)
        {
            // 非 UI 线程（或没有待加载项）：保持原来的同步语义，调用方拿到的就是最终状态
            foreach (var e in todo) Load(e);
            FinishLoadBatch(0);
            return;
        }

        _uiDispatcher = disp;
        _loadBatchRunning = true;
        _loadBatchClock.Restart();
        _loadBatchTotal = todo.Count;

        void Step(int i)
        {
            if (!_loadBatchRunning) return;
            if (i >= todo.Count)
            {
                FinishLoadBatch(_loadBatchClock.ElapsedMilliseconds);
                return;
            }

            var e = todo[i];
            long t0 = Environment.TickCount64;
            try
            {
                if (!_disabled.Contains(e.Key) && e.State != PluginState.Loaded) Load(e);
            }
            catch (Exception ex) { Logger.Error($"[PluginManager] 加载 {e.Key} 抛异常", ex); }

            long cost = Environment.TickCount64 - t0;
            // 只记慢的：单个插件超过 40ms 就会让这一帧明显掉帧，值得留证据
            if (cost >= 40)
                Logger.Info($"[PluginManager] {e.Key} 加载耗时 {cost}ms（{i + 1}/{todo.Count}）");

            _uiDispatcher?.BeginInvoke(DispatcherPriority.Background, new Action(() => Step(i + 1)));
        }

        _uiDispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => Step(0)));
    }

    /// <summary>批量加载收尾：去重、排序、同步给宿主、打总耗时。</summary>
    private void FinishLoadBatch(long totalMs)
    {
        if (_loadBatchRunning) _loadBatchRunning = false;
        try
        {
            // 历史遗留：同一个插件装在两个目录（插件改过 Id / 目录名，或手工复制过）。
            // 不收敛的话两份都会加载，插件中心和组件都会出现重复项；这里只留版本新的那份。
            DedupeInstalledCopies();

            EnsureOrder();
            PushOrderToHost();
            PruneLiveWindowOwners();
        }
        catch (Exception ex) { Logger.Error("[PluginManager] 加载收尾失败", ex); }

        Logger.Info($"[PluginManager] 初始化完成，共发现 {Entries.Count} 个插件，已加载 "
            + $"{Entries.Count(x => x.State == PluginState.Loaded)} 个"
            + (totalMs > 0 ? $"（{_loadBatchTotal} 个插件分批加载共 {totalMs}ms）" : ""));
        RaiseChanged();
    }

    /// <summary>
    /// 实况窗管理页按插件 Id 记账：这次没加载起来的插件（已卸载 / 加载失败）从名单里清掉，
    /// 别让管理页永远挂着一行已经没有气泡的插件。只清显示名单，禁用选择保留（见 LiveWindowHost）。
    /// </summary>
    private void PruneLiveWindowOwners()
    {
        try
        {
            var liveOwnerIds = new List<string>(_host.Plugins.Count);
            foreach (var p in _host.Plugins) liveOwnerIds.Add(p.Id);
            LiveWindowHost.PruneKnownOwners(liveOwnerIds);
        }
        catch (Exception ex) { Logger.Warn($"[PluginManager] 清理实况窗开关名单失败：{ex.Message}"); }
    }

    public void Refresh()
    {
        var sources = PluginLoader.Discover(PluginsRoot);
        lock (_lock)
        {
            var existing = new Dictionary<string, PluginEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var e in _entries) existing[e.Key] = e;

            var fresh = new List<PluginEntry>(sources.Count);
            foreach (var s in sources)
            {
                if (existing.TryGetValue(s.Key, out var e))
                {
                    e.DllPath = s.DllPath;
                    fresh.Add(e);
                }
                else
                {
                    fresh.Add(new PluginEntry
                    {
                        Key = s.Key,
                        DllPath = s.DllPath,
                        IsFolderLayout = s.IsFolderLayout,
                        RootDir = s.RootDir
                    });
                }
            }
            _entries.Clear();
            _entries.AddRange(fresh);

            foreach (var e in _entries)
                if (string.IsNullOrEmpty(e.CachedName) && _nameCache.TryGetValue(e.Key, out var cached))
                    e.CachedName = cached;
        }
    }

    public PluginEntry? Find(string key)
    {
        lock (_lock) return _entries.FirstOrDefault(e => string.Equals(e.Key, key, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// 按插件的 <see cref="PluginEntry.Id"/>（INotchPlugin.Id，不是目录 Key）找条目。
    ///
    /// <para>插件侧只知道自己声明的 Id，拿不到宿主的目录 Key —— <c>IPluginHost.DisableSelf</c>
    /// 这类「插件请求宿主做事」的入口都走这个。</para>
    /// </summary>
    public PluginEntry? FindById(string id)
    {
        if (string.IsNullOrEmpty(id)) return null;
        lock (_lock)
            return _entries.FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
    }

    public bool IsDisabled(PluginEntry? e)
    {
        if (e == null || string.IsNullOrEmpty(e.Key)) return false;
        // 两个判据都要看：_disabled 是「用户按下过禁用」（重启后 Initialize 据此跳过它），
        // State 是「这一次到底跑起来没有」（刚导入还没 Load、加载失败都算）。只看 _disabled
        // 就会出现「插件在跑、市场页却写已禁用」—— 与插件页按 State 显示的「运行中」正好打架。
        lock (_lock)
        {
            if (_disabled.Contains(e.Key)) return true;
            return e.State != PluginState.Loaded;
        }
    }

    /// <summary>插件登记的「卸载时可删的数据目录」（插件没注册就是 null）。</summary>
    public string? GetUninstallDirectory(PluginEntry? e)
        => e == null || string.IsNullOrEmpty(e.Id) ? null : _host.GetUninstallDirectory(e.Id);

    public sealed class DisplayItem
    {
        public string Key { get; init; } = "";
        public string Name { get; init; } = "";
        public bool IsShown { get; init; }
        public bool IsBuiltin { get; init; }

        /// <summary>岛仔 JS 插件：显示内容里打一个「JS」标签，和内置项的「内置」区分开。</summary>
        public bool IsJsCompat { get; init; }
    }

    public IReadOnlyList<DisplayItem> DisplayItems => BuildDisplayItems(silent: false);

    /// <summary>
    /// 静默模式设置里的列表（设置页「静默模式设置」下面那张卡片）。
    ///
    /// <para>顺序与普通模式共用 <see cref="_order"/>（排序当然是直接复用的），
    /// 勾选状态来自独立的 <see cref="_silentHidden"/> —— 两套模式互不影响。</para>
    ///
    /// <para>内置项（时间日期 / 资源占用 / 媒体控制器）在静默模式下**恒为未勾选且不可交互**：
    /// 它们没有「重要信息」的概念，勾了也永远不会显示，列出来只为让用户看到完整列表。</para>
    /// </summary>
    public IReadOnlyList<DisplayItem> SilentDisplayItems => BuildDisplayItems(silent: true);

    private IReadOnlyList<DisplayItem> BuildDisplayItems(bool silent)
    {
        // 系统感知总开关决定「电量 / 电源」这一行出不出现，必须并进缓存版本，
        // 否则总开关一关，设置页还拿着旧列表继续显示那一行。
        // 岛仔兼容总开关也并进版本：关掉后「显示设置」里不能再留任何岛仔插件的行。
        int version = unchecked(ChangeVersion * 4 + (SystemAwareness.UserEnabled ? 2 : 0)
                                + (JsCompatService.Instance.GlobalEnabled ? 1 : 0));
        lock (_displayItemsLock)
        {
            var cached = silent ? _silentDisplayItemsCache : _displayItemsCache;
            int cachedVersion = silent ? _silentDisplayItemsVersion : _displayItemsVersion;
            if (cached != null && cachedVersion == version) return cached;
        }

        IReadOnlyList<DisplayItem> built;
        lock (_lock)
        {
            var list = new List<DisplayItem>(_order.Count + BuiltinWidgets.Default.Length);
            foreach (var key in _order)
            {
                // 岛仔 JS 插件：它们不在插件表里（宿主内置运行器直接注册组件），
                // 但既然进了 _order，就必须在「显示内容」里有一行可勾选 / 可排序。
                if (JsCompatService.Instance.IsCompatKey(key))
                {
                    if (silent) continue;
                    if (!JsCompatService.Instance.GlobalEnabled) continue;   // 总开关关闭：折叠态 / 显示设置都不出现岛仔插件
                    if (!JsCompatService.Instance.TryGetDisplay(key, out string compatName, out bool compatEnabled, out bool compatShown)) continue;
                    // 和普通插件一致：总开关关掉的不出现在「显示内容」里（要重新启用去 JS 插件兼容页）。
                    if (!compatEnabled) continue;
                    list.Add(new DisplayItem
                    {
                        Key = key,
                        Name = compatName,
                        IsShown = compatShown,
                        IsBuiltin = false,
                        IsJsCompat = true
                    });
                    continue;
                }

                if (BuiltinWidgets.IsBuiltin(key))
                {
                    // 事件型感知项（铃声 / 输入法 / 设备）没有常驻形态：它们归「系统感知通知」总开关，
                    // 不出现在「显示内容」里，否则勾上以后用户会以为岛上该一直显示点什么。
                    if (silent || BuiltinWidgets.IsAwarenessEventOnly(key)) continue;
                    if (HiddenByAwarenessMaster(key)) continue;
                    list.Add(new DisplayItem
                    {
                        Key = key,
                        Name = BuiltinName(key),
                        IsShown = IsBuiltinDisplayed(key),
                        IsBuiltin = true
                    });
                    continue;
                }

                var e = FindEntryByKeyOrId(key);
                if (e == null || string.IsNullOrEmpty(e.Key)) continue;
                if (e.State != PluginState.Loaded) continue;
                if (IgnoresDisplayOrder(e)) continue;
                // 静默模式只列「声明过重要信息能力」的插件（调用过 SetImportantInformation 的），
                // 普通插件（一言 / 天气 / 时间轴……）不会出现在这里。
                if (silent && !SilentMode.IsDeclared(e.Id)) continue;
                list.Add(new DisplayItem
                {
                    Key = e.Key,
                    Name = e.FriendlyName,
                    IsShown = silent ? !_silentHidden.Contains(e.Key) : !_hidden.Contains(e.Key)
                });
            }

            // 消息通知不再进列表：它在静默模式设置页是一张单独的卡（跟随通用设置的总开关），
            // 见 ConsoleWindow.RenderTabSilentMode。
            if (!silent)
            {
                foreach (var b in BuiltinWidgets.Default)
                    if (!HiddenByAwarenessMaster(b) && !list.Any(x => string.Equals(x.Key, b, StringComparison.OrdinalIgnoreCase)))
                        list.Add(new DisplayItem
                        {
                            Key = b,
                            Name = BuiltinName(b),
                            IsShown = IsBuiltinDisplayed(b),
                            IsBuiltin = true
                        });
            }

            built = list;
        }

        lock (_displayItemsLock)
        {
            if (silent)
            {
                _silentDisplayItemsCache = built;
                _silentDisplayItemsVersion = version;
            }
            else
            {
                _displayItemsCache = built;
                _displayItemsVersion = version;
            }
        }
        return built;
    }

    /// <summary>
    /// 普通模式「显示设置」里这个插件是否启用（勾选）。内置项看自己的开关。
    ///
    /// <para>未勾选 = 它的内容不该出现在岛上 —— 实况窗气泡同样不能冒出来，
    /// 见 <c>LiveWindowHost.IsOwnerAllowedByDisplay</c>。</para>
    /// </summary>
    public bool IsDisplayed(string key)
    {
        if (string.IsNullOrEmpty(key)) return true;
        if (BuiltinWidgets.IsBuiltin(key)) return IsBuiltinDisplayed(key);
        lock (_lock)
        {
            var e = FindEntryByKeyOrId(key);
            if (e == null) return true;   // 已卸载 / 未加载：别顺手把谁挂起
            return !_hidden.Contains(e.Key);
        }
    }

    /// <summary>
    /// 静默模式下这个插件是否被勾选（允许在静默模式出现）。勾选 ≠ 一定显示：
    /// 还要它当前上报了重要信息，见 <see cref="SilentImportantPluginIds"/>。
    ///
    /// <para><b>没声明过「重要信息」的插件＝没在静默清单里＝不放行</b>（用户定稿 U10B）：
    /// 清单里根本列不出它，用户也就无从勾选；它的实况窗气泡同样不能在静默模式下冒出来。</para>
    /// </summary>
    public bool IsSilentShown(string key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        if (BuiltinWidgets.IsBuiltin(key)) return false;   // 内置项在静默模式不适用
        lock (_lock)
        {
            var e = FindEntryByKeyOrId(key);
            if (e == null) return false;
            // 没调用过 SetImportantInformation（连 false 都没报过）= 不在静默清单里 → 不放行。
            if (!SilentMode.IsDeclared(e.Id)) return false;
            return !_silentHidden.Contains(e.Key);
        }
    }

    /// <summary>切换静默模式列表的勾选。内置项 / 未加载的插件直接忽略（列表里它们本来就置灰）。</summary>
    public void SetSilentDisplayed(string key, bool shown)
    {
        if (string.IsNullOrEmpty(key) || BuiltinWidgets.IsBuiltin(key)) return;

        PluginEntry? e;
        lock (_lock) e = FindEntryByKeyOrId(key);
        if (e == null || string.IsNullOrEmpty(e.Key)) return;
        if (e.State != PluginState.Loaded) return;

        bool changed;
        lock (_lock)
            changed = shown ? _silentHidden.Remove(e.Key) : _silentHidden.Add(e.Key);
        if (!changed) return;

        SaveSilentHiddenList();
        RaiseChanged();   // 快照失效 → 静默模式下一帧按新勾选重算
        // 勾选是重要信息总开关：静默模式下同步到实况窗（未勾选 → 气泡挂起；重新勾选 → 恢复）。
        try { SilentMode.SyncLiveWindowGates(); }
        catch (Exception ex) { Logger.Error("[静默模式] 同步实况窗挂起状态失败", ex); }
    }

    /// <summary>
    /// 静默模式当前要展示的插件 Id（按显示顺序），只含「勾选了 **且** 正在上报重要信息」的。
    /// 返回的是不可变快照数组，渲染线程可以放心持有 / 遍历。
    /// </summary>
    public IReadOnlyList<string> SilentImportantPluginIds => BuildSilentSnapshot();

    /// <summary>同上的数量：NotchWindow 每帧用它判断「岛该不该退场」，不产生分配。</summary>
    public int SilentImportantCount => BuildSilentSnapshot().Length;

    /// <summary>
    /// 静默模式下要求「用自定义页面展示」的插件 Id（第一个满足条件的）。
    /// 宿主据此自动展开该插件的详情页；没有就用折叠态（默认）。
    /// </summary>
    public string? SilentPresentationPluginId
    {
        get
        {
            var ids = BuildSilentSnapshot();
            for (int i = 0; i < ids.Length; i++)
                if (SilentMode.UsesPresentation(ids[i])) return ids[i];
            return null;
        }
    }

    private string[] BuildSilentSnapshot()
    {
        int revision = SilentMode.Revision;
        int version = ChangeVersion;

        lock (_displayItemsLock)
        {
            if (_silentSnapshotRevision == revision && _silentSnapshotChange == version)
                return _silentImportantIds;
        }

        var list = new List<string>(4);
        lock (_lock)
        {
            foreach (var key in _order)
            {
                if (BuiltinWidgets.IsBuiltin(key)) continue;

                var e = FindEntryByKeyOrId(key);
                if (e == null || string.IsNullOrEmpty(e.Id)) continue;
                if (e.State != PluginState.Loaded) continue;
                if (IgnoresDisplayOrder(e)) continue;
                if (_silentHidden.Contains(e.Key)) continue;          // 没勾选
                if (!SilentMode.IsImportant(e.Id)) continue;          // 没上报重要信息
                list.Add(e.Id);
            }
        }

        var snapshot = list.ToArray();
        lock (_displayItemsLock)
        {
            _silentImportantIds = snapshot;
            _silentSnapshotRevision = revision;
            _silentSnapshotChange = version;
        }
        return snapshot;
    }

    private static bool IgnoresDisplayOrder(PluginEntry e)
    {
        const string marker = "taskbarwidget";
        return ContainsMarker(e.Key, marker) || ContainsMarker(e.Id, marker);
    }

    private static bool ContainsMarker(string? value, string marker)
        => !string.IsNullOrEmpty(value) && value.Contains(marker, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 系统感知总开关关掉时，「电量 / 电源」这一行整行隐藏（不是把它取消勾选）：
    /// 它是唯一有常驻形态的感知项，总开关关着岛上永远不会画它，留着勾选框只会误导。
    /// 分类本身的勾选值原样保留，重开总开关就恢复原样。
    /// </summary>
    private static bool HiddenByAwarenessMaster(string key)
        => !SystemAwareness.UserEnabled
           && string.Equals(BuiltinWidgets.AwarenessCategory(key), "power", StringComparison.OrdinalIgnoreCase);

    private static string BuiltinName(string key)
    {
        if (string.Equals(key, BuiltinWidgets.Clock, StringComparison.OrdinalIgnoreCase)) return "时间日期";
        if (string.Equals(key, BuiltinWidgets.Hardware, StringComparison.OrdinalIgnoreCase)) return "资源占用检测";
        if (BuiltinWidgets.IsAwarenessBuiltin(key))
        {
            string cat = BuiltinWidgets.AwarenessCategory(key);
            foreach (var c in NotchPeninsula.SystemAwareness.BuiltinCategories)
                if (string.Equals(c.Key, cat, StringComparison.OrdinalIgnoreCase)) return c.Name;
            return "系统感知";
        }
        return "媒体控制器(含频谱)";
    }

    public void SetDisplayed(string key, bool shown)
    {
        if (string.IsNullOrEmpty(key)) return;

        // JS 插件：勾选直接落到兼容层自己的启用表（包也留着，只是不参与排布）
        if (JsCompatService.Instance.IsCompatKey(key))
        {
            JsCompatService.Instance.SetDisplayByKey(key, shown);
            RaiseChanged();
            return;
        }

        if (BuiltinWidgets.IsBuiltin(key))
        {
            if (BuiltinWidgets.IsAwarenessBuiltin(key))
            {
                NotchPeninsula.SystemAwareness.SetCategoryEnabled(BuiltinWidgets.AwarenessCategory(key), shown);
                RaiseChanged();
                return;
            }
            if (string.Equals(key, BuiltinWidgets.Clock, StringComparison.OrdinalIgnoreCase))
            {
                Renderer.CompShowDateTime = shown;
                Program.SaveSetting("Composite_ShowDateTime", shown ? 1 : 0);
            }
            else if (string.Equals(key, BuiltinWidgets.Hardware, StringComparison.OrdinalIgnoreCase))
            {
                Renderer.CompShowHardware = shown;
                Program.SaveSetting("Composite_ShowHardware", shown ? 1 : 0);
            }
            else
            {
                Renderer.CompShowMedia = shown;
                Program.SaveSetting("Composite_ShowMedia", shown ? 1 : 0);
            }
            RaiseChanged();
            return;
        }

        var e = Find(key);
        if (e == null) return;

        if (shown)
        {
            if (e.State != PluginState.Loaded) { SetEnabled(e, true); return; }
            if (!_hidden.Remove(e.Key)) return; // 本来就显示着，什么都不用做
        }
        else
        {
            if (!_hidden.Add(e.Key)) return;
        }

        SaveHiddenList();
        PushOrderToHost(); // 立即重排/收起，灵动岛下一帧生效
        RaiseChanged();
        // 勾选 = 「这个插件的内容要不要出现」的总开关：普通模式下同步到实况窗
        //（撤勾选 → 气泡挂起；重新勾选 → 恢复），与静默页同一套逻辑。
        try { SilentMode.SyncLiveWindowGates(); }
        catch (Exception ex) { Logger.Error("[显示设置] 同步实况窗挂起状态失败", ex); }
    }

    /// <summary>
    /// 把 JS 插件包登记进显示顺序：新增的追加到末尾，已经不在的摘掉。
    /// 调用方是兼容层（扫描 / 导入 / 移除之后），宿主不需要知道 JS 包的生命周期。
    /// </summary>
    public void SyncJsCompatDisplayKeys(IReadOnlyList<string> keys)
    {
        bool changed = false;
        lock (_lock)
        {
            // 兼容层可能比插件分批加载更早跑完（NotchWindow 里两个 Initialize 紧挨着）。
            // 那时 _order 还是空的、保存的顺序全躺在 _rawOrder 里没迁移 —— 直接往空表里追加
            // 再 SaveOrderList()，等于把注册表里那份完整顺序覆盖成「只有 JS 插件」。
            // 所以先把保存的顺序迁进来，追加才发生在正确的位置上。
            if (EnsureOrderLocked()) changed = true;

            foreach (var key in keys)
            {
                if (string.IsNullOrEmpty(key) || ContainsOrder(key)) continue;
                _order.Add(key);
                changed = true;
            }

            for (int i = _order.Count - 1; i >= 0; i--)
            {
                string key = _order[i];
                // 用前缀判，不要用 IsCompatKey：包已经被删掉的 key 在兼容层那边查不到，
                // 用 IsCompatKey 会 continue 掉，顺序表里的死 key 永远清不掉。
                if (!LooksLikeCompatKey(key)) continue;
                if (keys.Any(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase))) continue;
                // 这一次没扫到 ≠ 被删了（包正被复制 / 清单瞬时读失败）：兼容层还留着条目就不动它。
                if (JsCompatService.Instance.IsCompatKey(key)
                    || JsCompatService.Instance.HasRetiredKey(key)) continue;
                _order.RemoveAt(i);
                changed = true;
            }
        }

        if (!changed) return;
        SaveOrderList();
        PushOrderToHost();
        RaiseChanged();
    }

    public bool CanMoveDisplay(string key, int delta)
    {
        if (string.IsNullOrEmpty(key)) return false;
        lock (_lock)
        {
            int idx = IndexOfOrder(key);
            return idx >= 0 && FindMoveTargetLocked(idx, delta) >= 0;
        }
    }

    public bool MoveDisplay(string key, int delta)
    {
        if (string.IsNullOrEmpty(key)) return false;

        lock (_lock)
        {
            int idx = IndexOfOrder(key);
            if (idx < 0) return false;

            int target = FindMoveTargetLocked(idx, delta);
            if (target < 0) return false;

            string moving = _order[idx];
            _order[idx] = _order[target];
            _order[target] = moving;
        }

        SaveOrderList();
        PushOrderToHost(); // 顺序变化 → 重新按新顺序输出组件，灵动岛下一帧即生效
        RaiseChanged();
        return true;
    }

    private int IndexOfOrder(string key)
        => _order.FindIndex(x => string.Equals(x, key, StringComparison.OrdinalIgnoreCase));

    private int FindMoveTargetLocked(int idx, int delta)
    {
        for (int t = idx + delta; t >= 0 && t < _order.Count; t += delta)
            if (IsListedLocked(_order[t])) return t;
        return -1;
    }

    private bool IsListedLocked(string key)
        => BuiltinWidgets.IsBuiltin(key) || JsCompatService.Instance.IsCompatKey(key) || IsListedPluginLocked(key);

    private bool IsListedPluginLocked(string key)
    {
        var e = FindEntryByKeyOrId(key);
        return e != null && e.State == PluginState.Loaded && !IgnoresDisplayOrder(e);
    }

    private static bool IsBuiltinDisplayed(string id)
    {
        if (string.Equals(id, BuiltinWidgets.Clock, StringComparison.OrdinalIgnoreCase)) return Renderer.CompShowDateTime;
        if (string.Equals(id, BuiltinWidgets.Hardware, StringComparison.OrdinalIgnoreCase)) return Renderer.CompShowHardware;
        if (BuiltinWidgets.IsAwarenessBuiltin(id))
            return NotchPeninsula.SystemAwareness.IsCategoryEnabled(BuiltinWidgets.AwarenessCategory(id));
        return Renderer.CompShowMedia; // 媒体控制器
    }

    private void EnsureOrder()
    {
        bool changed;
        lock (_lock) changed = EnsureOrderLocked();
        if (changed) SaveOrderList();
    }

    /// <summary>把 <c>_rawOrder</c>（注册表里保存的顺序）迁进 <c>_order</c>，补齐内置项与新插件。调用方必须已持 <c>_lock</c>。</summary>
    private bool EnsureOrderLocked()
    {
        bool changed = false;
        if (!_orderMigrated)
        {
                _orderMigrated = true;
                foreach (var raw in _rawOrder)
                {
                    if (Plugins.BuiltinWidgets.IsBuiltin(raw))
                    {
                        if (!ContainsOrder(raw)) { _order.Add(raw); changed = true; }
                        continue;
                    }

                    // 岛仔 JS 插件的 Key（jscompat.<包 id>）不经过插件表，FindEntryByKeyOrId 永远返回 null。
                    // 以前这里直接 continue → 每次启动都把它从保存的位置上摘掉，等兼容层扫完
                    // 再由 SyncJsCompatDisplayKeys 追加到末尾 —— 用户看到的就是「JS 插件每次开机换位置」。
                    if (LooksLikeCompatKey(raw))
                    {
                        if (!ContainsOrder(raw)) { _order.Add(raw); changed = true; }
                        continue;
                    }

                    var matched = FindEntryByKeyOrId(raw);
                    if (matched == null || string.IsNullOrEmpty(matched.Key)) continue;
                    if (ContainsOrder(matched.Key)) continue;
                    _order.Add(matched.Key);
                    changed = true;
                }
                _rawOrder.Clear();
            }

            var missingBuiltin = new List<string>(Plugins.BuiltinWidgets.Default.Length);
            foreach (var b in Plugins.BuiltinWidgets.Default)
                if (!ContainsOrder(b)) missingBuiltin.Add(b);
            if (missingBuiltin.Count > 0)
            {
                _order.InsertRange(0, missingBuiltin);
                changed = true;
            }

            // 事件型感知项改用总开关后不再常驻清单：把顺序里残留的旧条目摘掉，
            // 否则清单里会留一行看不见的空位，拖动时还会莫名跳过一格。
            foreach (var gone in Plugins.BuiltinWidgets.AwarenessEventOnly)
            {
                if (_order.RemoveAll(x => string.Equals(x, gone, StringComparison.OrdinalIgnoreCase)) > 0)
                    changed = true;
            }

            // ③ 新发现的插件追加到末尾
            foreach (var e in _entries)
            {
                if (string.IsNullOrEmpty(e.Key)) continue;
                if (ContainsOrder(e.Key)) continue;
                _order.Add(e.Key);
                changed = true;
            }

        return changed;
    }

    /// <summary>
    /// 只看前缀判断「这是个岛仔 JS 插件的显示 Key」。
    ///
    /// <para>不能用 <c>JsCompatService.IsCompatKey</c>：那个还要查兼容层当前扫到的包，
    /// 而顺序迁移发生在兼容层初始化**之前**，那时它一个包都没扫到。</para>
    /// </summary>
    private static bool LooksLikeCompatKey(string? key)
        => !string.IsNullOrEmpty(key) && key.StartsWith("jscompat.", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 更新安装前调用：把旧版在显示顺序里的位置按插件 Id 记下（旧 Key 马上会被 Remove 删掉，必须先记）。
    /// 同一个 Id 已经记过就保留第一份 —— 多个旧副本并存时，通常只有一个真的在顺序表里。
    /// </summary>
    private void RememberDisplaySlotForUpdate(PluginEntry e)
    {
        if (e == null || string.IsNullOrEmpty(e.Id) || string.IsNullOrEmpty(e.Key)) return;

        lock (_lock)
        {
            if (_pendingOrderSlots.ContainsKey(e.Id)) return;

            int index = IndexOfOrder(e.Key);
            bool hidden = _hidden.Contains(e.Key);
            if (index < 0 && !hidden) return;   // 本来就不在顺序里：加载成功时追加到末尾即可
            _pendingOrderSlots[e.Id] = (index, hidden);
        }
    }

    /// <summary>
    /// 新版加载成功后调用：把旧版占的显示位置 / 隐藏状态原样还给新版（按 Id 记账，见 <see cref="_pendingOrderSlots"/>）。
    /// 没有记账时什么都不做，交给 <see cref="EnsureOrder"/> 追加。
    /// </summary>
    private void RestoreDisplaySlotFromUpdate(PluginEntry loaded)
    {
        if (loaded == null || string.IsNullOrEmpty(loaded.Id) || string.IsNullOrEmpty(loaded.Key)) return;

        (int Index, bool Hidden) slot;
        lock (_lock)
        {
            if (!_pendingOrderSlots.TryGetValue(loaded.Id, out slot)) return;
            _pendingOrderSlots.Remove(loaded.Id);
        }

        bool orderChanged = false;
        bool hiddenChanged = false;

        lock (_lock)
        {
            if (!ContainsOrder(loaded.Key))
            {
                int index = slot.Index < 0 ? _order.Count : Math.Clamp(slot.Index, 0, _order.Count);
                _order.Insert(index, loaded.Key);
                orderChanged = true;
            }

            if (slot.Hidden && _hidden.Add(loaded.Key))
                hiddenChanged = true;
        }

        if (orderChanged) SaveOrderList();
        if (hiddenChanged) SaveHiddenList();
    }

    private PluginEntry? FindEntryByKeyOrId(string value)
    {
        foreach (var e in _entries)
            if (string.Equals(e.Key, value, StringComparison.OrdinalIgnoreCase)) return e;
        foreach (var e in _entries)
            if (!string.IsNullOrEmpty(e.Id) && string.Equals(e.Id, value, StringComparison.OrdinalIgnoreCase)) return e;
        return null;
    }

    private void PushOrderToHost()
    {
        string[] ids;
        string[] hiddenIds;
        lock (_lock)
        {
            var list = new List<string>(_order.Count);
            var hidden = new List<string>(_hidden.Count);
            foreach (var item in _order)
            {
                if (Plugins.BuiltinWidgets.IsBuiltin(item)) { list.Add(item); continue; }

                // JS 插件的 Key 就是它在宿主侧的 pluginId，直接进顺序表
                if (JsCompatService.Instance.IsCompatKey(item)) { list.Add(item); continue; }

                var e = FindEntryByKeyOrId(item);
                if (e != null && !string.IsNullOrEmpty(e.Id))
                {
                    if (_hidden.Contains(e.Key)) hidden.Add(e.Id);
                    else list.Add(e.Id);
                }
            }
            ids = list.ToArray();
            hiddenIds = hidden.ToArray();
        }
        _host.SetPluginOrder(ids);
        _host.SetHiddenPlugins(hiddenIds);
    }

    private void LoadOrderList()
    {
        try
        {
            using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RegistryBase);
            if (key?.GetValue(OrderListValue) is not string raw || string.IsNullOrWhiteSpace(raw)) return;
            lock (_lock)
            {
                foreach (var item in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (ContainsRawOrder(item)) continue;
                    _rawOrder.Add(item);
                }
            }
        }
        catch (Exception ex)
        {
            Logger.Error("[PluginManager] 读取插件显示顺序失败", ex);
        }
    }

    private bool ContainsRawOrder(string value)
    {
        for (int i = 0; i < _rawOrder.Count; i++)
            if (string.Equals(_rawOrder[i], value, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private bool ContainsOrder(string key)
    {
        for (int i = 0; i < _order.Count; i++)
            if (string.Equals(_order[i], key, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    private void SaveOrderList()
    {
        try
        {
            string raw;
            lock (_lock)
            {
                // 顺序还没从注册表迁移进内存时（兼容层先跑完 / 启动早期就有人动顺序），
                // 这时候的 _order 是个残缺表 —— 直接写回去就等于把用户保存的顺序清掉。
                // 先补完迁移再写，宁可多写一次也不能覆盖成半成品。
                if (!_orderMigrated) EnsureOrderLocked();
                raw = string.Join(";", _order);
            }
            using var key = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RegistryBase);
            key?.SetValue(OrderListValue, raw);
            Logger.Info($"[PluginManager] 显示顺序已保存：{raw}");
        }
        catch (Exception ex)
        {
            Logger.Error("[PluginManager] 保存插件显示顺序失败", ex);
        }
    }

    // ---- 加载 / 卸载 / 热重载 ----

    public bool Load(PluginEntry e) => Load(e, dedupSameId: false);

    /// <summary>
    /// 安装插件包之后加载：和 <see cref="Import"/> 一样，同一个 Id 的旧副本自动移除。
    /// 拖入 zip 的安装路径原来调 <see cref="Load(PluginEntry)"/>（不去重），同一插件装在两个目录时会留下旧版。
    /// </summary>
    public bool LoadAfterInstall(PluginEntry e) => Load(e, dedupSameId: true);

    private bool Load(PluginEntry e, bool dedupSameId)
    {
        if (e.State == PluginState.Loaded) return true;

        string? shadow = null;
        PluginLoadContext? ctx = null;

        // 失败归因要看「走到哪一步」：程序集读不出来和 Initialize 抛异常是两类问题，
        // 异常类型本身区分不了（Initialize 里什么都可能抛），所以用阶段做第一判据。
        var stage = LoadStage.Assembly;

        if (e.Context != null)
        {
            var staleShadow = e.ShadowDir;
            try { Teardown(e); }
            catch (Exception ex) { Logger.Warn($"[PluginManager] 重载前清理旧上下文失败: {e.Key} — {ex.Message}"); }
            e.ShadowDir = null;
            e.Id = "";
            TryDeleteDir(staleShadow);
        }

        try
        {
            e.Error = null;
            shadow = CreateShadowCopy(e);
            ctx = new PluginLoadContext(shadow);
            var dllInShadow = Path.Combine(shadow, Path.GetFileName(e.DllPath));
            var asm = ctx.LoadFromAssemblyPath(dllInShadow);

            var pluginType = FindPluginType(asm);
            if (pluginType == null)
            {
                ctx.Unload();
                TryDeleteDir(shadow);
                e.State = PluginState.Failed;
                e.Error = NoPluginError;
                e.Failure = PluginFailureKind.NotAPlugin;
                RaiseChanged();
                return false;
            }

            stage = LoadStage.Instance;
            var plugin = (INotchPlugin)Activator.CreateInstance(pluginType)!;
            e.Context = ctx;
            e.ShadowDir = shadow;
            e.Instance = plugin;

            e.Id = PluginHost.DetachString(plugin.Id);
            e.DisplayName = PluginHost.DetachString(plugin.DisplayName);
            e.Version = PluginHost.DetachString(plugin.Version);
            e.Author = PluginHost.DetachString(ReadAuthor(plugin, asm));

            CacheName(e);

        // 会把新版本刚登记进来的组件 / 设置页一并摘掉。
            if (dedupSameId) RemoveSameIdDuplicates(e);

            _host.RegisterPlugin(e.Id, e.DisplayName, e.Version);
            stage = LoadStage.Init;
            plugin.Initialize(_host.CreateScopedHost(e.Id));

            // 插件若实现了外部媒体会话源（见 Plugin/MediaSessionSource.cs），交给媒体链路。
            // 纯增量：媒体链路只在「当前会话是网易云 / 酷狗且 SMTC 给不出时间轴」时才去读它。
            if (plugin is IMediaSessionSource mediaSource)
            {
                MediaController.RegisterExternalSource(mediaSource);
            }
            else
            {
                // 留一条线索：插件明明实现了却走到这里，几乎都是「它自己那份接口定义遮蔽了宿主的」——
                // 比如把宿主专用的接口文件（host/MediaSessionSource.cs）一起编进了插件 dll，
                // 那样两边是不同的 Type，判等必然是 false，而且静默跳过、没有任何报错。
                Logger.Debug($"[PluginManager] {plugin.Id} 未实现 IMediaSessionSource，跳过外部媒体源登记");
            }

            e.State = PluginState.Loaded;
            // 加载成功就等于「用户要它跑」。重装 / 重载一个已禁用的插件只走到这里（不经过 SetEnabled），
            // 不摘掉 _disabled 会同时坏两件事：市场页按 _disabled 判「已禁用」与实际运行状态自相矛盾；
            // 下次启动 Initialize 又按 _disabled 把它跳过 —— 重装完看着好好的，重启就没了。
            ClearDisabled(e.Key);
            // 更新安装：旧版占的显示顺序位置 / 隐藏状态在这里还给新版（按 Id 记账），
            // 没有记账时再由 EnsureOrder 追加到末尾。
            RestoreDisplaySlotFromUpdate(e);
            // 新加载的插件若还没有顺序位置，追加到末尾并同步给宿主
            EnsureOrder();
            PushOrderToHost();
            Logger.Info($"[PluginManager] 已加载 {plugin.Id} v{plugin.Version} ({plugin.DisplayName})");
            RaiseChanged();
            return true;
        }
        catch (Exception ex)
        {
            if (ex is ReflectionTypeLoadException rtle)
                foreach (var le in rtle.LoaderExceptions)
                    if (le != null) Logger.Error($"[PluginManager] 类型加载失败: {le.Message}");

            // 失败清理：把已经建起来的加载上下文与影子目录收干净。
            if (e.Context != null)
            {
                try { Teardown(e); } catch { }
            }
            else
            {
                try { ctx?.Unload(); } catch { }
            }
            TryDeleteDir(e.ShadowDir ?? shadow);
            e.ShadowDir = null;

            e.State = PluginState.Failed;
            e.Error = ex.Message;
            e.Failure = stage is LoadStage.Instance or LoadStage.Init
                ? PluginFailureKind.InitFailed
                : ClassifyLoadException(ex);
            Logger.Error($"[PluginManager] 加载失败: {e.Key} ({e.Failure})", ex);
            RaiseChanged();
            return false;
        }
    }

    private enum LoadStage { Assembly, Instance, Init }

    /// <summary>
    /// 把加载期异常翻成用户能行动的几类。只看异常链，不猜 —— 猜错比不分类更糟。
    /// </summary>
    private static PluginFailureKind ClassifyLoadException(Exception ex)
    {
        for (Exception? cur = ex; cur != null; cur = cur.InnerException)
        {
            switch (cur)
            {
                case BadImageFormatException:
                    return PluginFailureKind.BadImage;

                case ReflectionTypeLoadException rtle:
                {
                    // 加载类型时缺文件 → 依赖没齐；否则就是类型/成员对不上（旧版 API）
                    foreach (Exception? le in rtle.LoaderExceptions)
                        if (le is FileNotFoundException or FileLoadException) return PluginFailureKind.MissingDependency;
                    return PluginFailureKind.HostMismatch;
                }

                case FileNotFoundException:
                case FileLoadException:
                    return PluginFailureKind.MissingDependency;

                case TypeLoadException:
                case MissingMethodException:
                case MissingFieldException:
                case MissingMemberException:
                    return PluginFailureKind.HostMismatch;
            }
        }

        return PluginFailureKind.Other;
    }

    /// <summary>
    /// 找出「同一个插件的其它安装副本」：不同目录，且已知 Id 相同、或（Id 不可用时）主 dll 文件名相同。
    ///
    /// <para>
    /// 装新包前用它把历史遗留的旧目录一并摘掉。拖入 zip 的安装原来只按「目标目录同名」找旧版本：
    /// 插件的 <b>Id / 目录名改过</b>之后（比如 mediacdp → zzjjack.mediacdp），旧目录永远匹配不上，
    /// 于是新旧两份并存 —— 用户看到的就是「安装不会替换旧版，旧版还留着」。
    /// </para>
    ///
    /// <para>
    /// 文件名只是 Id 的兜底，不能反过来当判据：两个毫无关系的插件都可能叫 <c>plugin.dll</c>，
    /// 按文件名认副本会把别人的插件移进回收站。所以只有「Id 对不上」时才用文件名 ——
    /// 包内没有 plugin.json（Id 未知），或这一份自己没加载成功（e.Id 为空，宿主根本拿不到它的 Id）。
    /// 两边 Id 都已知且不同 ⇒ 这是另一个插件，跳过。命中文件名兜底时打 WARN，误删可从 _recycle 找回。
    /// </para>
    /// </summary>
    public IReadOnlyList<PluginEntry> FindOtherCopies(string exceptRootDir, string? pluginId, string? mainDllName)
    {
        bool idKnown = !string.IsNullOrEmpty(pluginId);
        var list = new List<PluginEntry>();
        foreach (var e in Entries)
        {
            if (!string.IsNullOrEmpty(exceptRootDir)
                && string.Equals(e.RootDir, exceptRootDir, StringComparison.OrdinalIgnoreCase)) continue;

            if (idKnown && string.Equals(e.Id, pluginId, StringComparison.OrdinalIgnoreCase))
            {
                list.Add(e);
                continue;
            }

            // Id 已知且候选也已知 ⇒ 两者不同 = 另一个插件，只是 dll 恰好同名，绝不能当副本卸掉。
            if (idKnown && !string.IsNullOrEmpty(e.Id)) continue;

            if (!string.IsNullOrEmpty(mainDllName)
                && string.Equals(Path.GetFileName(e.DllPath), mainDllName, StringComparison.OrdinalIgnoreCase))
            {
                Logger.Warn($"[PluginManager] 按主 dll 文件名认定旧副本：{e.Key}（{e.RootDir}）"
                    + (idKnown ? "，它的 Id 未知（没加载成功）" : "，包内没有 plugin.json 声明 Id")
                    + $"；若确认不是同一插件，可从 {Path.Combine(PluginsRoot, "_recycle")} 恢复");
                list.Add(e);
            }
        }
        return list;
    }

    /// <summary>
    /// 同一个插件 Id 装在多个目录里时只保留一份：版本号高的优先；版本相同则保留目录名与 Id 相同的那份，
    /// 再不然保留文件更新的那份。其余移入 <c>_recycle</c>（和「卸载」同一条路，可逆）。
    ///
    /// <para>
    /// 这类重复几乎都是历史遗留（插件改过目录名 + 旧安装路径只替换同名目录）。安装路径已改为先摘掉
    /// 同插件的其它副本，这里给「已经装重复的机器」兜底，启动时自己收敛回一份。
    /// </para>
    /// </summary>
    private void DedupeInstalledCopies()
    {
        var groups = new Dictionary<string, List<PluginEntry>>(StringComparer.OrdinalIgnoreCase);
        foreach (var e in Entries)
        {
            if (string.IsNullOrEmpty(e.Id)) continue;
            if (!groups.TryGetValue(e.Id, out var list)) groups[e.Id] = list = new List<PluginEntry>();
            list.Add(e);
        }

        foreach (var kv in groups)
        {
            var list = kv.Value;
            if (list.Count < 2) continue;

            PluginEntry keep = list[0];
            foreach (var cand in list.Skip(1))
                if (PreferOver(cand, keep, kv.Key)) keep = cand;

            bool removedAny = false;
            foreach (var dup in list)
            {
                if (ReferenceEquals(dup, keep)) continue;
                Logger.Info($"[PluginManager] 同一插件 {kv.Key} 装了多份，保留 {keep.Key}，移除旧副本 {dup.Key}（{dup.RootDir}）");
                Remove(dup);
                removedAny = true;
            }

            // 同 Id 的两份在宿主里共用同一份登记：移除旧副本时 `UnregisterPlugin(id)` 会把登记在
            // 这个 Id 下的组件 / 设置页一并摘掉 —— 包括刚留下的这份。所以收敛完必须把留下的重新加载一次，
            // 否则它是「已加载但一个组件都没有」的状态，比重复还难懂。
            if (removedAny && keep.State == PluginState.Loaded)
            {
                Logger.Info($"[PluginManager] 重新加载 {keep.Key}（收敛重复安装后补登记）");
                Reload(keep);
            }
        }
    }

    /// <summary>两份同 Id 安装里谁留下：版本高的优先，其次目录名与 Id 相同，最后文件新的。</summary>
    private static bool PreferOver(PluginEntry cand, PluginEntry keep, string id)
    {
        int cmp = CompareVersionStrings(cand.Version, keep.Version);
        if (cmp != 0) return cmp > 0;

        bool candCanonical = Path.GetFileName(cand.RootDir).Length > 0
            && string.Equals(Path.GetFileName(cand.RootDir), id, StringComparison.OrdinalIgnoreCase);
        bool keepCanonical = Path.GetFileName(keep.RootDir).Length > 0
            && string.Equals(Path.GetFileName(keep.RootDir), id, StringComparison.OrdinalIgnoreCase);
        if (candCanonical != keepCanonical) return candCanonical;

        return SafeWriteTime(cand.DllPath) > SafeWriteTime(keep.DllPath);
    }

    private static int CompareVersionStrings(string a, string b)
        => Version.TryParse(a, out var va) && Version.TryParse(b, out var vb)
            ? va.CompareTo(vb)
            : string.CompareOrdinal(a, b);

    private static DateTime SafeWriteTime(string path)
    {
        try { return File.GetLastWriteTimeUtc(path); } catch { return DateTime.MinValue; }
    }

    private void RemoveSameIdDuplicates(PluginEntry loaded)
    {
        List<PluginEntry>? dups = null;
        lock (_lock)
        {
            foreach (var x in _entries)
            {
                if (ReferenceEquals(x, loaded)) continue;                                              // 就是自己
                if (string.Equals(x.Key, loaded.Key, StringComparison.OrdinalIgnoreCase)) continue;    // 同一个文件
                if (string.IsNullOrEmpty(x.Id)) continue;
                if (!string.Equals(x.Id, loaded.Id, StringComparison.OrdinalIgnoreCase)) continue;
                (dups ??= new List<PluginEntry>()).Add(x);
            }
        }
        if (dups == null) return;

        bool relocated = false;
        foreach (var dup in dups)
        {
            int pos;
            lock (_lock) pos = IndexOfOrder(dup.Key);

            Logger.Info($"[PluginManager] 导入同 Id 插件 {loaded.Id}，自动移除旧版本 {dup.Key}");
            Remove(dup); // 卸载 + 文件移入 _recycle + 摘掉顺序/隐藏项

            lock (_lock)
            {
                if (pos < 0 || ContainsOrder(loaded.Key)) continue;
                _order.Insert(Math.Min(pos, _order.Count), loaded.Key);
                relocated = true;
            }
        }
        if (relocated) SaveOrderList();
    }

    public void Unload(PluginEntry e)
    {
        var shadow = e.ShadowDir;
        e.ShadowDir = null;

        var weak = Teardown(e);
        if (weak != null)
        {
            Renderer.InvalidatePluginSnapshot();
            WaitForUnload(weak, e.Key);
        }

        TryDeleteDir(shadow);
        Logger.Info($"[PluginManager] 已卸载 {e.Key}");
        RaiseChanged();
    }

    public void ShutdownAll()
    {
        // 分批加载还没走完就退出：先掐断后续投递，免得退出过程中又把插件拉起来
        _loadBatchRunning = false;

        foreach (var e in Entries)
        {
            if (e.Context == null) continue;
            try
            {
                var shadow = e.ShadowDir;
                Teardown(e);          // Dispose 插件 + 注销宿主登记 + ctx.Unload + 清空字段
                e.ShadowDir = null;
                TryDeleteDir(shadow);
            }
            catch (Exception ex) { Logger.Error($"[PluginManager] 退出卸载 {e.Key} 失败", ex); }
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private WeakReference? Teardown(PluginEntry e)
    {
        var instance = e.Instance;
        var ctx = e.Context;
        var id = e.Id;

        e.Instance = null;
        e.Context = null;
        e.State = PluginState.NotLoaded;
        e.Error = null;

        // 正是日志里「加载上下文暂未被回收」的根因。
        if (!string.IsNullOrEmpty(id)) _host.SetUnregistering(id, true);
        try
        {
            if (instance is IDisposable disposable)
            {
                try { disposable.Dispose(); }
                catch (Exception ex) { Logger.Error($"[PluginManager] 插件 Dispose 异常: {e.Key}", ex); }
            }

            // 反登记外部媒体源：插件实例持有 CDP 连接与轮询状态，热重载时旧实例会被换掉，
            // 不摘掉的话媒体链路会一直拿着一个已经作废的源。
            if (instance is IMediaSessionSource mediaSource)
                MediaController.UnregisterExternalSource(mediaSource);

            if (!string.IsNullOrEmpty(id)) _host.UnregisterPlugin(id);
            if (!string.IsNullOrEmpty(id)) _host.ClearUninstallDirectory(id);   // 重新加载会再注册一份
            if (!string.IsNullOrEmpty(id)) _host.ClearUninstallAction(id);      // 委托拖着插件程序集，不清退不掉上下文
        }
        finally
        {
            if (!string.IsNullOrEmpty(id)) _host.SetUnregistering(id, false);
        }

        if (ctx == null) return null;

        var weak = new WeakReference(ctx, trackResurrection: true);
        ctx.Unload();
        return weak;
    }

    private static void WaitForUnload(WeakReference weak, string key)
    {
        for (int i = 0; i < 10 && weak.IsAlive; i++)
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            Thread.Sleep(10);
        }

        // 没退订的事件、没结束的线程或定时器、闭包捕获。
        if (weak.IsAlive)
        {
            Logger.Warn($"[PluginManager] {key} 的加载上下文暂未被回收：宿主侧引用已全部摘除，"
                + "多半是插件自己还握着静态状态 / 未退订的事件 / 未结束的线程或定时器（不影响重新加载）");
        }
    }

    public bool Reload(PluginEntry e)
    {
        Unload(e);
        e.Id = "";
        e.Version = "";
        e.DisplayName = "";
        e.Author = "";
        Refresh();
        var fresh = Find(e.Key) ?? e;
        // 重载是「重装式」操作：按 Id 收敛一次，和启动 / 安装两条路同一个不变量（同 Id 只留一份）。
        // 不去重的话，若在启动之后又冒出第二份同 Id 副本，重载只会把它自己重新登记一遍，
        // 副本仍挂着 —— 组件的重复项就是这么来的。
        return Load(fresh, dedupSameId: true);
    }

    /// <summary>
    /// 启用 / 禁用。返回值 = 「要的终态达成了没有」：禁用恒为 true，启用则等于这次加载的结果。
    /// 以前这里是 void，调用方没法知道 Load 又失败了 —— 用户点「启用」看着没反应，也没人告诉他为什么。
    /// </summary>
    public bool SetEnabled(PluginEntry e, bool enabled)
    {
        bool ok = true;
        if (enabled)
        {
            _disabled.Remove(e.Key);
            SaveDisabledList();

            if (_hidden.Remove(e.Key)) SaveHiddenList();

            Refresh();
            var fresh = Find(e.Key) ?? e;
            if (fresh.State != PluginState.Loaded) ok = Load(fresh);
            PushOrderToHost();
        }
        else
        {
            _disabled.Add(e.Key);
            SaveDisabledList();
            var cur = Find(e.Key) ?? e;
            Unload(cur);
        }
        RaiseChanged();
        return ok;
    }

    /// <summary>
    /// 插件自己请求禁用（<see cref="IPluginHost.DisableSelf"/> 的宿主实现）。
    ///
    /// <para>等价于用户在插件中心关掉这个开关：记入禁用列表（重启后不再加载）→ 卸载插件。
    /// 卸载会同步等插件自己的窗口线程退出，所以调用方必须在<b>别的线程</b>上发起，
    /// 不能站在插件窗口线程上直接调（那是「自己等自己」）。</para>
    ///
    /// <para>这里统一切回 UI 调度线程执行：<see cref="SetEnabled"/> 会走
    /// Refresh / Load / Unload，和插件中心按钮同一条路径，不能在任意后台线程上跑。</para>
    /// </summary>
    public void DisableById(string id)
    {
        var e = FindById(id);
        if (e == null)
        {
            Logger.Warn($"[PluginManager] DisableById 找不到插件：{id}");
            return;
        }

        void Do()
        {
            try { SetEnabled(e, false); }
            catch (Exception ex) { Logger.Error($"[PluginManager] 插件自请求禁用失败：{id}", ex); }
        }

        var disp = _uiDispatcher;
        if (disp != null && !disp.CheckAccess())
            disp.BeginInvoke(DispatcherPriority.Normal, new Action(Do));
        else
            Do();
    }

    // ---- 导入 / 移除 / 打开目录 ----

    public (bool Ok, string Message, PluginFailureKind Failure) Import(string dllPath)
    {
        try
        {
            if (!IsPluginDll(dllPath))
                return (false, SupportedImportHint, PluginFailureKind.UnsupportedFile);

            if (!File.Exists(dllPath)) return (false, "文件不存在", PluginFailureKind.Other);

            Directory.CreateDirectory(PluginsRoot);
            var target = Path.Combine(PluginsRoot, Path.GetFileName(dllPath));
            if (File.Exists(target))
                target = Path.Combine(PluginsRoot,
                    $"{Path.GetFileNameWithoutExtension(dllPath)}_{DateTime.Now:yyyyMMddHHmmss}.dll");

            File.Copy(dllPath, target, false);
            Refresh();

            var e = Find(Path.GetFileName(target));
            if (e == null)
            {
                TryDelete(target);
                return (false, "导入失败：无法识别插件", PluginFailureKind.NotAPlugin);
            }

            if (Load(e, dedupSameId: true)) return (true, $"已导入并加载：{e.FriendlyName}", PluginFailureKind.None);

            if (e.Error == NoPluginError)
            {
                TryDelete(target);
                lock (_lock) _entries.Remove(e);
                RaiseChanged();
                return (false, "所选 DLL 不是合法的 NotchPeninsula 插件", PluginFailureKind.NotAPlugin);
            }
            return (false, $"已导入但加载失败：{e.Error}", e.Failure);
        }
        catch (Exception ex)
        {
            Logger.Error("[PluginManager] 导入插件失败", ex);
            return (false, $"导入失败：{ex.Message}", PluginFailureKind.Other);
        }
    }

    /// <summary>
    /// 用户真正卸载插件（不是更新安装的「移除旧副本」）：连它在「实况窗管理」里的开关记录一起删掉，
    /// 管理页那一行才会随卸载消失。必须在 <see cref="Remove"/> 之前调用 —— Remove 之后实例与 Id 都没了，
    /// 宿主就不知道该删哪一行。
    /// <para>
    /// 更新安装走的是 <see cref="Remove"/> 的替换路径，那里同一 Id 的新版马上会重新加载、重新登记，
    /// 开关记录必须保留，所以不能把清理塞进 Remove 里。
    /// </para>
    /// </summary>
    public void Uninstall(PluginEntry e)
    {
        if (e == null) return;
        if (!string.IsNullOrEmpty(e.Id)) LiveWindowHost.ForgetOwner(e.Id);
        Remove(e);
    }

    public void Remove(PluginEntry e)
    {
        // 插件登记的卸载前操作先跑：这一刻实例还活着、它自己的资源都拿得到，Unload 之后就没机会了。
        // 禁用 / 重载 / 退出都不走这里，所以「只在真正卸载时执行一次」是成立的。
        _host.RunUninstallAction(e.Id);

        // 先把旧版占的显示顺序位置按 Id 记下来：下面会把旧 Key 从顺序表里删掉，
        // 等新版加载成功再原样插回去（更新后不该跑到列表末尾）。
        RememberDisplaySlotForUpdate(e);

        Unload(e);

        lock (_lock)
        {
            _order.RemoveAll(x => string.Equals(x, e.Key, StringComparison.OrdinalIgnoreCase));
            _rawOrder.RemoveAll(x => string.Equals(x, e.Key, StringComparison.OrdinalIgnoreCase));
        }
        SaveOrderList();

        if (_hidden.Remove(e.Key)) SaveHiddenList();
        ClearDisabled(e.Key);   // 文件都进回收站了，禁用清单里再留着这个 key 只会越积越长

        try
        {
            var recycle = Path.Combine(PluginsRoot, "_recycle", DateTime.Now.ToString("yyyyMMdd_HHmmss_fff"));
            Directory.CreateDirectory(recycle);

            if (e.IsFolderLayout && Directory.Exists(e.RootDir))
                Directory.Move(e.RootDir, Path.Combine(recycle, Path.GetFileName(e.RootDir)));
            else if (File.Exists(e.DllPath))
                File.Move(e.DllPath, Path.Combine(recycle, Path.GetFileName(e.DllPath)));

            Logger.Info($"[PluginManager] 已移入回收站: {e.Key} → {recycle}");
        }
        catch (Exception ex)
        {
            Logger.Error("[PluginManager] 移除插件文件失败", ex);
        }
        Refresh();
        PushOrderToHost();
        RaiseChanged();
    }

    public void OpenPluginsFolder()
    {
        try
        {
            Directory.CreateDirectory(PluginsRoot);
            Process.Start(new ProcessStartInfo(PluginsRoot) { UseShellExecute = true });
        }
        catch (Exception ex) { Logger.Error("[PluginManager] 打开插件目录失败", ex); }
    }

    public void OpenMarketplace()
    {
        try { Process.Start(new ProcessStartInfo(MarketplaceUrl) { UseShellExecute = true }); }
        catch (Exception ex) { Logger.Error("[PluginManager] 打开插件市场失败", ex); }
    }

    // ---- 内部工具 ----

    private static string ReadAuthor(INotchPlugin plugin, Assembly asm)
    {
        try
        {
            string declared = plugin.Author;
            if (!string.IsNullOrWhiteSpace(declared)) return declared.Trim();
        }
        catch (Exception ex)
        {
            Logger.Warn($"[PluginManager] 读取插件作者失败，改用程序集元数据: {ex.Message}");
        }

        try { return asm.GetCustomAttribute<AssemblyCompanyAttribute>()?.Company?.Trim() ?? ""; }
        catch { return ""; }
    }

    private static Type? FindPluginType(Assembly asm)
    {
        foreach (var t in asm.GetTypes())
            if (!t.IsAbstract && !t.IsInterface && typeof(INotchPlugin).IsAssignableFrom(t))
                return t;
        return null;
    }

    private string CreateShadowCopy(PluginEntry e)
    {
        var dir = Path.Combine(ShadowRoot, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);

        if (e.IsFolderLayout && Directory.Exists(e.RootDir))
        {
            foreach (var file in Directory.GetFiles(e.RootDir))
            {
                var ext = Path.GetExtension(file).ToLowerInvariant();
                if (ext is ".dll" or ".json" or ".pdb" or ".config" or ".xml" or ".txt")
                    File.Copy(file, Path.Combine(dir, Path.GetFileName(file)), true);
            }
        }
        File.Copy(e.DllPath, Path.Combine(dir, Path.GetFileName(e.DllPath)), true);
        return dir;
    }

    private static string ShadowRoot => Path.Combine(Path.GetTempPath(), "NotchPeninsula", "plugins");

    private static void CleanShadowRoot()
    {
        TryDeleteDir(ShadowRoot);
    }

    private static void TryDeleteDir(string? dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
        try { Directory.Delete(dir, true); } catch { /* 文件被占用时忽略，留待下次启动清理 */ }
    }

    private static void TryDelete(string file)
    {
        try { if (File.Exists(file)) File.Delete(file); } catch { }
    }

    private void RaiseChanged()
    {
        System.Threading.Interlocked.Increment(ref _changeVersion);
        try { Changed?.Invoke(); } catch (Exception ex) { Logger.Error("[PluginManager] Changed 事件处理异常", ex); }
    }

    // ---- 启用状态持久化（禁用清单） ----

    private void LoadDisabledList()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryBase);
            var raw = key?.GetValue(DisabledListValue) as string;
            if (string.IsNullOrWhiteSpace(raw)) return;
            foreach (var item in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                _disabled.Add(item);
        }
        catch (Exception ex) { Logger.Error("[PluginManager] 读取插件禁用清单失败", ex); }
    }

    /// <summary>从禁用清单里摘掉一个 key（加载成功时调用）。清单真变了才落盘，避免每次加载都写注册表。</summary>
    private void ClearDisabled(string key)
    {
        if (string.IsNullOrEmpty(key)) return;
        bool removed;
        lock (_lock) removed = _disabled.Remove(key);
        if (removed) SaveDisabledList();
    }

    private void SaveDisabledList()
    {
        try
        {
            // 市场安装在后台线程也会走到这里，先拿快照再落盘：边序列化边被 UI 线程改会抛集合已修改。
            string raw;
            lock (_lock) raw = string.Join(";", _disabled);
            using var key = Registry.CurrentUser.CreateSubKey(RegistryBase);
            key?.SetValue(DisabledListValue, raw);
        }
        catch (Exception ex) { Logger.Error("[PluginManager] 保存插件禁用清单失败", ex); }
    }

    // ---- 忽略更新（只作用于提醒与一键更新，市场页手动「更新」照常可用） ----

    private void LoadUpdateIgnoredList()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryBase);
            var raw = key?.GetValue(UpdateIgnoredListValue) as string;
            if (string.IsNullOrWhiteSpace(raw)) return;
            foreach (var item in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                _updateIgnored.Add(item);
        }
        catch (Exception ex) { Logger.Error("[PluginManager] 读取忽略更新清单失败", ex); }
    }

    private void SaveUpdateIgnoredList()
    {
        try
        {
            string raw;
            lock (_lock) raw = string.Join(";", _updateIgnored);
            using var key = Registry.CurrentUser.CreateSubKey(RegistryBase);
            key?.SetValue(UpdateIgnoredListValue, raw);
        }
        catch (Exception ex) { Logger.Error("[PluginManager] 保存忽略更新清单失败", ex); }
    }

    /// <summary>该市场插件是否被用户勾了「忽略更新」。</summary>
    public bool IsUpdateIgnored(string key)
    {
        if (string.IsNullOrWhiteSpace(key)) return false;
        lock (_lock) return _updateIgnored.Contains(key);
    }

    /// <summary>设置 / 取消「忽略更新」，立即落盘，并让市场计数与后台提醒重新算一次。</summary>
    public void SetUpdateIgnored(string key, bool ignored)
    {
        if (string.IsNullOrWhiteSpace(key)) return;
        bool changed;
        lock (_lock)
        {
            changed = ignored ? _updateIgnored.Add(key) : _updateIgnored.Remove(key);
        }
        if (!changed) return;
        SaveUpdateIgnoredList();
        Logger.Info($"[插件更新] 忽略清单变更：{key} → {(ignored ? "忽略" : "跟随提醒")}");
        RaiseChanged();
    }

    /// <summary>忽略清单快照（设置页要按它画勾选）。</summary>
    public IReadOnlyCollection<string> UpdateIgnoredKeys
    {
        get { lock (_lock) return _updateIgnored.ToArray(); }
    }

    private void LoadNameCache()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryBase);
            var raw = key?.GetValue(NameCacheValue) as string;
            if (string.IsNullOrWhiteSpace(raw)) return;
            foreach (var line in raw.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                int tab = line.IndexOf('\t');
                if (tab <= 0) continue;
                string k = line[..tab].Trim();
                string v = line[(tab + 1)..].Trim();
                if (k.Length > 0 && v.Length > 0) _nameCache[k] = v;
            }
        }
        catch (Exception ex) { Logger.Error("[PluginManager] 读取插件显示名缓存失败", ex); }
    }

    private void SaveNameCache()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryBase);
            var sb = new System.Text.StringBuilder();
            foreach (var kv in _nameCache)
                sb.Append(kv.Key).Append('\t').Append(kv.Value).Append('\n');
            key?.SetValue(NameCacheValue, sb.ToString());
        }
        catch (Exception ex) { Logger.Error("[PluginManager] 保存插件显示名缓存失败", ex); }
    }

    private void CacheName(PluginEntry e)
    {
        if (string.IsNullOrEmpty(e.Key) || string.IsNullOrWhiteSpace(e.DisplayName)) return;
        e.CachedName = e.DisplayName;
        lock (_lock)
        {
            if (_nameCache.TryGetValue(e.Key, out var old) && string.Equals(old, e.DisplayName, StringComparison.Ordinal))
                return; // 名字没变，不写注册表
            _nameCache[e.Key] = e.DisplayName;
        }
        SaveNameCache();
    }

    private void LoadHiddenList()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryBase);
            var raw = key?.GetValue(HiddenListValue) as string;
            if (string.IsNullOrWhiteSpace(raw)) return;
            foreach (var item in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                _hidden.Add(item);
        }
        catch (Exception ex) { Logger.Error("[PluginManager] 读取插件隐藏清单失败", ex); }
    }

    private void SaveHiddenList()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryBase);
            key?.SetValue(HiddenListValue, string.Join(";", _hidden));
        }
        catch (Exception ex) { Logger.Error("[PluginManager] 保存插件隐藏清单失败", ex); }
    }

    // ---- 静默模式的显示清单（勾选状态，排序共用主清单） ----

    private void LoadSilentHiddenList()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RegistryBase);
            var raw = key?.GetValue(SilentHiddenListValue) as string;
            if (string.IsNullOrWhiteSpace(raw)) return;
            foreach (var item in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                _silentHidden.Add(item);
        }
        catch (Exception ex) { Logger.Error("[PluginManager] 读取静默模式显示清单失败", ex); }
    }

    private void SaveSilentHiddenList()
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RegistryBase);
            key?.SetValue(SilentHiddenListValue, string.Join(";", _silentHidden));
        }
        catch (Exception ex) { Logger.Error("[PluginManager] 保存静默模式显示清单失败", ex); }
    }

    private static string GetAppDirectory()
    {
        var exe = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exe) &&
            !Path.GetFileNameWithoutExtension(exe).Equals("dotnet", StringComparison.OrdinalIgnoreCase))
        {
            var dir = Path.GetDirectoryName(exe);
            if (!string.IsNullOrEmpty(dir)) return dir;
        }
        return AppContext.BaseDirectory;
    }
}

internal sealed class PluginLoadContext : AssemblyLoadContext
{
    private readonly string _dir;

    public PluginLoadContext(string dir) : base($"plugin:{Path.GetFileName(dir)}", isCollectible: true)
    {
        _dir = dir;
    }

    protected override Assembly? Load(AssemblyName assemblyName)
    {
        bool alreadyShared = Default.Assemblies.Any(a =>
            string.Equals(a.GetName().Name, assemblyName.Name, StringComparison.OrdinalIgnoreCase));
        if (alreadyShared) return null;

        var path = Path.Combine(_dir, assemblyName.Name + ".dll");
        if (File.Exists(path)) return LoadFromAssemblyPath(path);
        return null;
    }
}
