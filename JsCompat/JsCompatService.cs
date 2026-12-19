using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using NotchPeninsula.Plugins;

namespace NotchPeninsula.JsCompat;

/// <summary>一个已安装的岛仔插件的运行时状态。Output 是渲染线程唯一读的东西。</summary>
public sealed class JsCompatEntry
{
    public IslandPackage Package = null!;
    public JsCompatWidget? Widget;
    public volatile IslandOutput Output = new();
    public volatile bool Enabled = true;
    /// <summary>「显示内容」里的勾选：关掉只是不显示，插件仍照常运行（和普通插件一致）。</summary>
    public volatile bool DisplayShown = true;
    public long NextRunTick;
    public string LastError = "";
    public string LastNoticeId = "";
    public string StoragePath = "";
    public double LastDurationMs;

    /// <summary>Jint 预解析产物：绑定到当前 <see cref="Package"/> 实例，只在后台刷新线程读写；
    /// 包被热重载替换后 <see cref="PreparedFor"/> 引用不再相等，下一轮自动重新准备。</summary>
    internal Jint.Prepared<Acornima.Ast.Script>? Prepared;
    internal IslandPackage? PreparedFor;

    /// <summary>
    /// 包已经从插件目录删掉了。宿主没有反注册组件的 API，条目只能留在 <c>_retired</c> 里，
    /// 所以折叠态 / 详情页都要认这个标志 —— 否则「移除」之后岛上还挂着那一行名字。
    /// </summary>
    public volatile bool Retired;

    /// <summary>
    /// 网络数据源缓存：key → 最近一次抓取结果。
    /// 抓取在后台线程池跑，脚本只读这里，绝不联网。
    /// </summary>
    public readonly Dictionary<string, SourceState> SourceCache = new(StringComparer.Ordinal);
    public readonly object SourceLock = new();

    public string Id => Package.Id;
    public string Name => Package.Name;
    public bool Loaded => Package.LoadError.Length == 0 && Package.IsScript;
}

/// <summary>某个数据源最近一次的抓取结果。status 取 ready / error / pending。</summary>
public sealed class SourceState
{
    public volatile string Status = "";
    public volatile string Text = "";
    public long LastFetchTick;
    public volatile bool Inflight;
}

/// <summary>
/// 岛仔插件兼容层的大脑：扫描目录、按周期串行跑脚本、保存 storage、把结果快照交给组件。
///
/// <para><b>线程模型：</b>只有一个后台线程按 200ms 节拍串行执行所有脚本。渲染线程永远不碰 Jint，
/// 只读 <see cref="JsCompatEntry.Output"/> 这个不可变快照 —— 一次脚本超时不会掉帧，更不会卡住岛。</para>
///
/// <para><b>不做的事：</b>不提供内置集市、不下载、不解析远程清单；插件包只能由用户手动放进
/// <c>plugins\js</c> 或用设置页的「导入」选一个本地文件。</para>
/// </summary>
public sealed class JsCompatService
{
    public static JsCompatService Instance { get; } = new();

    private const string GlobalEnabledKey = "JsCompatEnabled";

    private readonly object _lock = new();
    private readonly List<JsCompatEntry> _entries = new();
    private readonly List<JsCompatEntry> _retired = new();
    private readonly HashSet<string> _firedNotices = new(StringComparer.OrdinalIgnoreCase);
    // 详情页 / 常驻条上的点击：入队交给后台线程带 action 跑一次（绝不渲染线程跑 JS）
    // 连点合并：同一个包只保留「最后一个」动作。排队执行会让点 5 下等 5 轮，
    // 手感就是「越点越迟钝」；合并后最多补一轮，且用的是最后那次意图。
    private readonly Dictionary<string, string> _pendingActions = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _actionLock = new();

    /// <summary>叫醒后台刷新线程：点击 / 保存设置时把 200ms 的睡眠打断，别让用户干等。</summary>
    private readonly AutoResetEvent _wake = new(false);

    private Thread? _worker;
    private volatile bool _running;
    private bool _initialized;
    private bool _globalEnabled = true;

    public bool GlobalEnabled
    {
        get => _globalEnabled;
        set
        {
            if (_globalEnabled == value) return;
            _globalEnabled = value;
            Program.SaveSetting(GlobalEnabledKey, value ? 1 : 0);
            foreach (var e in Snapshot()) e.NextRunTick = 0;   // 重新打开时立刻补一轮
            Wake();
            InvalidateLayout();
        }
    }

    public string RootDir => IslandPackage.RootDir;

    /// <summary>每个包在宿主侧的 pluginId，同时充当「显示内容」里的 Key。</summary>
    public static string WidgetPluginId(string packageId) => "jscompat." + Sanitize(packageId);

    public bool IsCompatKey(string? key)
        => !string.IsNullOrEmpty(key)
           && key.StartsWith("jscompat.", StringComparison.OrdinalIgnoreCase)
           && Snapshot().Any(e => string.Equals(WidgetPluginId(e.Id), key, StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// 这个 key 是不是「包已经不在了、但条目还留着」的退休插件。
    ///
    /// <para>宿主清顺序表里的死 key 时要用：包被删掉后 <see cref="IsCompatKey"/> 会返回 false，
    /// 但只要条目还在 <c>_retired</c> 里（用户可能马上重新导入同一个 id），就不该把它的位置忘掉。</para>
    /// </summary>
    public bool HasRetiredKey(string? key)
    {
        if (string.IsNullOrEmpty(key)) return false;
        lock (_lock)
            return _retired.Any(e => string.Equals(WidgetPluginId(e.Id), key, StringComparison.OrdinalIgnoreCase));
    }

    public bool TryGetDisplay(string key, out string name, out bool enabled, out bool shown)
    {
        foreach (var e in Snapshot())
        {
            if (!string.Equals(WidgetPluginId(e.Id), key, StringComparison.OrdinalIgnoreCase)) continue;
            name = e.Name;
            enabled = e.Enabled;      // 总开关：关掉的整行不出现在「显示内容」里
            shown = e.DisplayShown;   // 勾选状态：关掉只是不显示内容
            return true;
        }
        name = "";
        enabled = false;
        shown = false;
        return false;
    }

    /// <summary>「显示内容」里勾选 / 取消：不影响插件运行，只控制上不上岛。</summary>
    public void SetDisplayByKey(string key, bool shown)
    {
        foreach (var e in Snapshot())
        {
            if (!string.Equals(WidgetPluginId(e.Id), key, StringComparison.OrdinalIgnoreCase)) continue;
            e.DisplayShown = shown;
            SaveShownIds();
            InvalidateLayout();
            return;
        }
    }

    /// <summary>
    /// 用户在详情页点了画布上的可点区域：带 <c>action.id</c> 重新跑一次 refresh。
    ///
    /// <para>岛仔模型里 action 只是「本次 refresh 的额外输入」，不是回调 —— 所以这里不维护
    /// 交互状态，只把 action 丢给后台队列，让脚本自己算出新一帧。</para>
    /// </summary>
    public void InvokeAction(string packageId, string actionId)
    {
        if (string.IsNullOrEmpty(packageId) || string.IsNullOrEmpty(actionId)) return;
        lock (_actionLock) _pendingActions[packageId] = actionId;

        // 立即把这一包的下一轮提前，队列下一拍就能处理到（不用等 worker 睡满 200ms）。
        foreach (var e in Snapshot())
            if (string.Equals(e.Id, packageId, StringComparison.OrdinalIgnoreCase))
            {
                e.NextRunTick = 0;
                break;
            }

        Wake();   // 直接打断节拍，点击到出画面不再有最多 200ms 的空等
    }

    /// <summary>叫醒后台线程（队列有空、线程已退出时都无害）。</summary>
    private void Wake()
    {
        try { _wake.Set(); } catch (ObjectDisposedException) { }
    }

    private bool TryTakeAction(out string packageId, out string action)
    {
        lock (_actionLock)
        {
            packageId = action = "";
            if (_pendingActions.Count == 0) return false;

            foreach (var pair in _pendingActions)
            {
                packageId = pair.Key;
                action = pair.Value;
                break;
            }
            _pendingActions.Remove(packageId);
            return true;
        }
    }

    private void SyncDisplayKeys()
    {
        try
        {
            var keys = Snapshot()
                .Where(e => e.Package.LoadError.Length == 0 && e.Package.IsScript)
                .Select(e => WidgetPluginId(e.Id))
                .ToList();
            PluginManager.Instance.SyncJsCompatDisplayKeys(keys);
        }
        catch (Exception ex) { Logger.Warn($"[JsCompat] 同步显示清单失败: {ex.Message}"); }
    }
    private static string StateDir => Path.Combine(IslandPackage.RootDir, "_state");

    public IReadOnlyList<JsCompatEntry> Entries
    {
        get { lock (_lock) return _entries.ToArray(); }
    }

    private JsCompatEntry[] Snapshot()
    {
        lock (_lock) return _entries.ToArray();
    }

    // ---- 生命周期 ----

    public void Initialize()
    {
        if (_initialized) return;
        _initialized = true;

        // 默认**关闭**：兼容层是实验性能力，不该在用户没同意之前就跑别人的脚本。
        // 想用的时候到「设置 → 岛仔插件兼容」把总开关打开（打开后立刻补一轮刷新）。
        _globalEnabled = ReadSetting(GlobalEnabledKey, 0) != 0;

        Directory.CreateDirectory(RootDir);
        Directory.CreateDirectory(StateDir);
        // 本地数据源目录：需要桥接数据的插件，把 <id>.json 放这里就是它的 input.source
        try { Directory.CreateDirectory(Path.Combine(RootDir, "_source")); } catch { }

        IslandRuntime.Warmup();

        var loaded = ReadEnabledIds();
        var shown = ReadShownIds();
        bool hasShownFile = File.Exists(ShownFile);
        foreach (var pkg in IslandPackage.Scan())
        {
            var entry = CreateEntry(pkg);
            entry.Enabled = loaded.Contains(pkg.Id) || !File.Exists(EnabledFile);   // 首次安装默认启用
            entry.DisplayShown = !hasShownFile || shown.Contains(pkg.Id);            // 首次安装默认勾选
            lock (_lock) _entries.Add(entry);
            RegisterWidget(entry);
            entry.NextRunTick = 0;
        }

        Logger.Info($"[JsCompat] 已加载 {_entries.Count} 个岛仔插件（总开关 {(_globalEnabled ? "开" : "关")}）");

        _running = true;
        _worker = new Thread(WorkerLoop)
        {
            IsBackground = true,
            Name = "JsCompat",
            Priority = ThreadPriority.BelowNormal,
        };
        _worker.Start();

        SaveEnabledIds();
        SyncDisplayKeys();
    }

    public void Shutdown()
    {
        _running = false;
        Wake();
        try { _worker?.Join(800); } catch { }
        _worker = null;
    }

    /// <summary>
    /// 重新扫描目录（热重载入口）：只在「导入 / 删除」这类显式动作时由调用方触发，
    /// 另有启动 <see cref="Initialize"/> 时扫描一次；没有周期轮询。
    /// 已有的按 Id 原地替换包并清掉预解析脚本，新增的注册组件，删掉的退休摘除。
    /// </summary>
    public void Rescan()
    {
        var packages = IslandPackage.Scan();
        var byId = packages.Where(p => p.Id.Length > 0).ToDictionary(p => p.Id, StringComparer.OrdinalIgnoreCase);

        foreach (var entry in Snapshot())
        {
            if (byId.TryGetValue(entry.Id, out var pkg))
            {
                entry.Package = pkg;
                entry.NextRunTick = 0;   // 脚本变没变由 RunEntry 的 PreparedFor 引用比较兜底，换了会自动重准备
                byId.Remove(entry.Id);
            }
            else if (PackageGone(entry.Package.SourcePath))
            {
                Retire(entry);
            }
            else
            {
                // 包还在磁盘上，只是这一轮没扫出来（正在复制 / 被杀软占着 / 清单读失败）。
                // 以前这里一律按「删掉了」处理 —— 一次瞬时读失败就把插件永久从岛上摘掉，
                // 而且退休的组件还留在宿主登记里变成僵尸，把后来重新导入的同名插件的右键吞掉。
                Logger.Warn($"[JsCompat] {entry.Id} 这一轮没扫到（{entry.Package.SourcePath} 仍在），保留原登记");
            }
        }

        foreach (var pkg in byId.Values)
        {
            if (Revive(pkg)) continue;   // 优先复活同 Id 的退休条目，绝不产生第二个同 Id 组件

            var entry = CreateEntry(pkg);
            entry.Enabled = true;
            entry.DisplayShown = true;
            lock (_lock) _entries.Add(entry);
            RegisterWidget(entry);
            entry.NextRunTick = 0;
        }

        SaveEnabledIds();
        SyncDisplayKeys();
        Wake();
        InvalidateLayout();
    }

    /// <summary>包文件 / 包目录是否真的从磁盘上消失了（读不出来 ≠ 被删）。</summary>
    private static bool PackageGone(string? sourcePath)
    {
        if (string.IsNullOrEmpty(sourcePath)) return true;
        try { return !File.Exists(sourcePath) && !Directory.Exists(sourcePath); }
        catch { return false; }   // 判不了就当它还在，别误摘
    }

    /// <summary>
    /// 退休：包没了 → 条目挪进 <c>_retired</c>，**并把组件从宿主登记里摘掉**。
    ///
    /// <para>以前只打 <c>Retired</c> 标志、组件继续留在宿主的 <c>_widgets</c> 里（当时的理由是
    /// 「宿主没有反注册 API」）。代价是重新导入同一个 id 时会登记出**第二个同 Id 组件**，
    /// 宿主按 Id 找组件永远命中排在前面的僵尸 → 右键被它吞掉、详情页永远展不开。
    /// 现在宿主补了 <c>UnregisterWidget</c>，这里直接摘干净。</para>
    /// </summary>
    private void Retire(JsCompatEntry entry)
    {
        lock (_lock)
        {
            _entries.Remove(entry);
            _retired.Add(entry);
        }
        entry.Retired = true;
        entry.Output = new IslandOutput();

        if (entry.Widget != null)
        {
            try { PluginManager.Instance.Host.UnregisterWidget(entry.Widget.Id); }
            catch (Exception ex) { Logger.Warn($"[JsCompat] 摘除组件失败 {entry.Id}: {ex.Message}"); }
            entry.Widget = null;
        }

        InvalidateLayout();
        Logger.Info($"[JsCompat] 退休 {entry.Id}：包已不在插件目录，组件已从宿主摘除");
    }

    /// <summary>同 Id 的退休条目复活（重新导入 / 撤销删除）。返回 true = 已接管，不必再新建。</summary>
    private bool Revive(IslandPackage pkg)
    {
        JsCompatEntry? found = null;
        lock (_lock)
        {
            for (int i = _retired.Count - 1; i >= 0; i--)
            {
                if (!string.Equals(_retired[i].Id, pkg.Id, StringComparison.OrdinalIgnoreCase)) continue;
                found = _retired[i];
                _retired.RemoveAt(i);
                _entries.Add(found);
                break;
            }
        }
        if (found == null) return false;

        found.Package = pkg;
        found.Retired = false;
        found.Output = new IslandOutput();
        found.Enabled = true;
        found.DisplayShown = true;
        found.LastError = "";
        found.LastNoticeId = "";
        found.NextRunTick = 0;
        RegisterWidget(found);
        Logger.Info($"[JsCompat] 复活 {pkg.Id}：沿用原条目重新登记组件");
        return true;
    }

    public void SetEnabled(string id, bool enabled)
    {
        var entry = Snapshot().FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return;
        entry.Enabled = enabled;
        entry.NextRunTick = 0;
        if (!enabled) entry.Output = new IslandOutput();
        SaveEnabledIds();
        Wake();
        try { PluginManager.Instance.NotifyDisplayChanged(); } catch { }
        InvalidateLayout();
    }

    /// <summary>
    /// 导入一个本地 .islandpkg / .zip：复制进插件目录，然后重扫。
    ///
    /// <para><b>同 id 自动更新</b>：先把包里 <c>plugin.json</c> 的 id 读出来，插件目录里已经有
    /// 同一个 id 的包（文件或目录形态都算）就先删掉，再放新的进去 —— 拖新版本进来就是「更新」，
    /// 而不是多出一份重名的、扫描时撞 key。</para>
    /// </summary>
    public (bool Ok, string Message) Import(string path)
    {
        try
        {
            string ext = Path.GetExtension(path);
            if (!ext.Equals(".islandpkg", StringComparison.OrdinalIgnoreCase)
                && !ext.Equals(".zip", StringComparison.OrdinalIgnoreCase))
                return (false, "只接受 .islandpkg / .zip 格式的插件包");

            if (!File.Exists(path)) return (false, "找不到这个文件");

            Directory.CreateDirectory(RootDir);

            // 同 id 的旧版本先清掉（含带时间后缀的副本），否则扫描时会出现同一个 id 两份
            string incomingId = IslandPackage.PeekId(path);
            if (incomingId.Length > 0) RemoveById(incomingId, keep: path);

            string target = Path.Combine(RootDir, Path.GetFileName(path));
            if (File.Exists(target) && !SamePath(target, path))
                target = Path.Combine(RootDir,
                    $"{Path.GetFileNameWithoutExtension(path)}_{DateTime.Now:HHmmss}{ext}");

            if (!SamePath(target, path)) File.Copy(path, target, true);

            Logger.Info($"[JsCompat] 导入 {incomingId}：{path} → {target}");
            Rescan();
            return (true, "已导入 " + Path.GetFileName(target));
        }
        catch (Exception ex)
        {
            Logger.Error("[JsCompat] 导入插件包失败", ex);
            return (false, FriendlyError(ex, "导入失败"));
        }
    }

    /// <summary>把插件目录里所有同 id 的包删掉（<paramref name="keep"/> 指向的那个文件跳过）。</summary>
    private void RemoveById(string id, string keep)
    {
        var packages = IslandPackage.Scan();

        // 扫描已经按 id 去重了，但磁盘上可能还躺着同 id 的其它副本：这里按 id 再扫一遍目录
        foreach (var pkg in packages)
        {
            if (!string.Equals(pkg.Id, id, StringComparison.OrdinalIgnoreCase)) continue;
            DeletePackageFile(pkg.SourcePath, keep);
        }

        // 目录形态：名字未必等于 id，逐个读清单确认
        try
        {
            foreach (string dir in Directory.EnumerateDirectories(RootDir))
            {
                string name = Path.GetFileName(dir);
                if (name.StartsWith('_') || name.StartsWith('.')) continue;
                if (!string.Equals(IslandPackage.PeekId(dir), id, StringComparison.OrdinalIgnoreCase)) continue;
                if (SamePath(dir, keep)) continue;
                Directory.Delete(dir, true);
                Logger.Info($"[JsCompat] 更新 {id}：已删除旧目录 {name}");
            }
        }
        catch (Exception ex) { Logger.Warn($"[JsCompat] 清理旧版本目录失败: {ex.Message}"); }

        // 文件形态：同 id 的其它 zip（带时间后缀的副本）
        try
        {
            foreach (string file in Directory.EnumerateFiles(RootDir))
            {
                if (SamePath(file, keep)) continue;
                string ext = Path.GetExtension(file);
                if (!ext.Equals(".islandpkg", StringComparison.OrdinalIgnoreCase)
                    && !ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.Equals(IslandPackage.PeekId(file), id, StringComparison.OrdinalIgnoreCase)) continue;
                DeletePackageFile(file, keep);
            }
        }
        catch (Exception ex) { Logger.Warn($"[JsCompat] 清理旧版本包失败: {ex.Message}"); }
    }

    private static void DeletePackageFile(string path, string keep)
    {
        try
        {
            if (SamePath(path, keep)) return;
            if (File.Exists(path)) { File.Delete(path); Logger.Info($"[JsCompat] 更新同 id 插件：已删除旧包 {Path.GetFileName(path)}"); }
            else if (Directory.Exists(path)) { Directory.Delete(path, true); }
        }
        catch (Exception ex) { Logger.Warn($"[JsCompat] 删除旧版本失败 {path}: {ex.Message}"); }
    }

    private static bool SamePath(string a, string b)
    {
        try { return string.Equals(Path.GetFullPath(a), Path.GetFullPath(b), StringComparison.OrdinalIgnoreCase); }
        catch { return false; }
    }

    /// <summary>把 .NET 的异常翻成人话：设置页那一行提示不该出现英文堆栈腔。</summary>
    private static string FriendlyError(Exception ex, string prefix) => ex switch
    {
        UnauthorizedAccessException => prefix + "：没有权限写入插件目录",
        DirectoryNotFoundException or FileNotFoundException => prefix + "：文件已经被移动或删除",
        InvalidDataException => prefix + "：不是有效的插件包（压缩包损坏或格式不对）",
        System.Text.Json.JsonException => prefix + "：包里的 plugin.json 不是合法的 JSON",
        IOException io when (io.HResult & 0xFFFF) == 32 => prefix + "：包文件正被占用，关掉占用它的程序再试",
        IOException => prefix + "：读写文件失败（磁盘或占用问题）",
        _ => prefix + "：出了点问题，详情见「导出诊断包」里的日志",
    };

    /// <summary>
    /// 移除 = **真删除**：包文件 / 包目录、宿主侧的 storage 一起清掉，然后重扫。
    ///
    /// <para>以前是「文件挪进 _removed 留后悔药、目录只取消登记」，用户点「移除」在列表里
    /// 看不出任何变化（下次扫描又回来了），等于没删。现在按用户直觉办事：
    /// 删掉 plugins\js 下的那一份。只删插件目录内的东西，目录之外的路径一律不碰。</para>
    /// </summary>
    public (bool Ok, string Message) Remove(string id)
    {
        var entry = Snapshot().FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return (false, "没有这个插件");

        try
        {
            string src = entry.Package.SourcePath;
            bool outside = !string.IsNullOrEmpty(src) && !IsInsideRoot(src);

            if (!outside)
            {
                if (File.Exists(src)) File.Delete(src);
                else if (Directory.Exists(src)) Directory.Delete(src, true);
            }

            // storage 一起清：同一个包重新装回来时不该带着旧数据复活
            try
            {
                if (entry.StoragePath.Length > 0 && File.Exists(entry.StoragePath)) File.Delete(entry.StoragePath);
                string settings = Path.Combine(StateDir, Sanitize(entry.Id) + ".settings.json");
                if (File.Exists(settings)) File.Delete(settings);
                if (File.Exists(SourceStateFile(entry.Id))) File.Delete(SourceStateFile(entry.Id));
            }
            catch (Exception ex) { Logger.Warn($"[JsCompat] 清理 {id} 的状态文件失败: {ex.Message}"); }

            Rescan();

            // 包在插件目录之外：磁盘上那份我们不碰，但登记必须真的摘掉。
            // 以前这里只靠 Rescan（它看文件还在就保留），等于「移除」什么都没做。
            if (outside && Snapshot().Any(e => ReferenceEquals(e, entry))) Retire(entry);

            Logger.Info($"[JsCompat] 移除 {id}：已删除 {src}（包在目录外={outside}）");
            return outside
                ? (true, $"已移除 {entry.Name}（包不在插件目录里，只摘掉了这条登记）")
                : (true, "已删除 " + entry.Name);
        }
        catch (Exception ex)
        {
            Logger.Error("[JsCompat] 移除插件失败", ex);
            return (false, FriendlyError(ex, "删除失败"));
        }
    }

    /// <summary>路径是否落在 <c>plugins\js</c> 里面（删除前必须过这一关）。</summary>
    private bool IsInsideRoot(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string root = Path.GetFullPath(RootDir) + Path.DirectorySeparatorChar;
            return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }
    }

    private JsCompatEntry CreateEntry(IslandPackage pkg)
        => new()
        {
            Package = pkg,
            StoragePath = Path.Combine(StateDir, Sanitize(pkg.Id) + ".storage.json"),
        };

    private void RegisterWidget(JsCompatEntry entry)
    {
        // 清单读不出来（Id 为空）的包不该上岛：注册一个 "jscompat." 的空组件只会占位、抢预算，
        // 还会把「加载失败」这件事藏起来 —— 那一行在设置页里本来就有红字说明。
        if (entry.Id.Length == 0)
        {
            Logger.Warn($"[JsCompat] 跳过注册：包清单读不出 id（{entry.Package.SourcePath}）");
            return;
        }

        try
        {
            var widget = new JsCompatWidget(entry);
            entry.Widget = widget;
            PluginManager.Instance.Host.RegisterWidget(WidgetPluginId(entry.Id), widget);
        }
        catch (Exception ex)
        {
            Logger.Error($"[JsCompat] 注册组件失败: {entry.Id}", ex);
        }
    }

    private void InvalidateLayout()
    {
        try { PluginManager.Instance.Host.InvalidateWidgetLayout(); } catch { }
    }

    // ---- 后台刷新 ----

    private void WorkerLoop()
    {
        while (_running)
        {
            try
            {
                // 点击优先：action 刷新是用户在等的，先跑完再走周期。
                while (TryTakeAction(out string actionId, out string action))
                {
                    var target = Snapshot().FirstOrDefault(
                        e => string.Equals(e.Id, actionId, StringComparison.OrdinalIgnoreCase));
                    if (target is { Enabled: true } && target.Loaded) RunEntry(target, action);
                }

                long now = Environment.TickCount64;
                foreach (var entry in Snapshot())
                {
                    if (!_running) break;
                    if (!entry.Enabled || !_globalEnabled) continue;
                    if (entry.Package.LoadError.Length > 0 || !entry.Package.IsScript) continue;
                    if (now < entry.NextRunTick) continue;
                    RunEntry(entry);
                }
            }
            catch (Exception ex)
            {
                Logger.Error("[JsCompat] 刷新循环异常", ex);
            }

            // 200ms 节拍；但点击（InvokeAction）/ 改设置会 Set 这个事件，把这一拍立刻打断。
            // 之前是死睡 200ms，点一下票券最坏要等满一拍才跑脚本 —— 手感就是「点了没反应，过一会儿才动」。
            try { _wake.WaitOne(200); } catch (ObjectDisposedException) { return; }
        }
    }

    private void RunEntry(JsCompatEntry entry, string? actionId = null)
    {
        var pkg = entry.Package;

        // 先把该抓的数据源派出去（异步、不阻塞），本轮用已有缓存；抓回来会立刻重算一帧。
        EnsureSources(entry);

        var input = BuildInput(entry, actionId);
        if (!ReferenceEquals(entry.PreparedFor, pkg))
        {
            entry.PreparedFor = pkg;
            entry.Prepared = IslandRuntime.TryPrepare(pkg.Script, out var prepared) ? prepared : null;
        }
        string raw = IslandRuntime.Execute(pkg.Script, entry.Prepared, input.ToJsonString(),
            out double ms, out string error);
        // 画布里的 image 图元要按包内相对路径解析：把解析器带下去，图片在后台线程就解码好
        var output = IslandRuntime.Parse(raw, ms, error, pkg.ResolveAsset);
        entry.LastDurationMs = ms;

        if (error.Length > 0)
        {
            entry.LastError = error;
            Logger.Warn($"[JsCompat] {pkg.Name} 刷新失败（{ms:F0}ms）：{error}");
            // 失败保留上一帧画面 —— 岛仔是「作废这次结果」，NPS 这边宁可留着旧数据也别闪成空白。
            // 但**必须把错误写进快照**：否则 Output 一直是空的，组件的 OpenDetail 会因为
            // 「没有 status / canvas / error」直接 return —— 右键一点反应都没有，
            // 用户只会以为右键坏了，而真相是脚本报错。
            var prev = entry.Output;
            entry.Output = new IslandOutput
            {
                Card = prev.Card,
                PinnedText = prev.PinnedText,
                PinnedValue = prev.PinnedValue,
                PinnedIcon = prev.PinnedIcon,
                Status = prev.Status,
                Canvas = prev.Canvas,
                PinnedCanvas = prev.PinnedCanvas,
                Storage = prev.Storage,
                DurationMs = ms,
                Error = error,
            };
            entry.NextRunTick = Environment.TickCount64 + Math.Max(pkg.RefreshSeconds, 15) * 1000L;
            InvalidateLayout();
            return;
        }

        entry.LastError = "";
        entry.Output = output;

        SaveStorage(entry, output.Storage);
        if (output.HasNotice) FireNotice(entry, output);
        else entry.LastNoticeId = "";

        long interval = pkg.RefreshSeconds * 1000L;
        if (output.NextRefreshUnixMs is long next)
            interval = Math.Clamp(next - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), 1000, 86_400_000);
        entry.NextRunTick = Environment.TickCount64 + interval;

        InvalidateLayout();
    }

    // ---- 只读数据源（permissions["source.read"] = "file"）----
    //
    // 用户在设置页选中一个本地 UTF-8 文件后，这里只记**路径**（不复制内容）：
    // 文件变了下一轮刷新就能读到新版，用户也不用在 NOS 里留一份副本。

    private static string SourceStateFile(string id) => Path.Combine(StateDir, Sanitize(id) + ".source.json");

    /// <summary>用户授权过的数据源文件路径；没有授权返回空串。</summary>
    public string GetSourcePath(string id)
    {
        try
        {
            var node = LoadJson(SourceStateFile(id)) as JsonObject;
            string path = node?["path"]?.GetValue<string>() ?? "";
            return path.Length > 0 && File.Exists(path) ? path : path;   // 路径照给，读不到交给 BuildSource 判 offline
        }
        catch { return ""; }
    }

    /// <summary>授权 / 取消授权。传空串 = 取消。</summary>
    public bool SetSourcePath(string id, string path)
    {
        try
        {
            Directory.CreateDirectory(StateDir);
            string file = SourceStateFile(id);
            if (path.Length == 0)
            {
                if (File.Exists(file)) File.Delete(file);
            }
            else
            {
                File.WriteAllText(file, new JsonObject { ["path"] = path }.ToJsonString());
            }

            foreach (var e in Snapshot())
                if (string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase)) e.NextRunTick = 0;
            Wake();
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"[JsCompat] 保存数据源授权失败 {id}: {ex.Message}");
            return false;
        }
    }

    /// <summary>当前生效的设置值（文件里的优先，缺的用清单默认值）。</summary>
    public JsonObject GetSettingValues(JsCompatEntry entry)
    {
        var settings = new JsonObject();
        var saved = LoadJson(Path.Combine(StateDir, Sanitize(entry.Id) + ".settings.json")) as JsonObject;
        foreach (var def in entry.Package.Settings)
        {
            JsonNode? value = saved?[def.Key] ?? DefaultNode(def);
            settings[def.Key] = NormalizeSetting(def, value?.DeepClone());
        }
        return settings;
    }

    /// <summary>设置项编辑窗保存：落文件 + 立刻补一轮刷新。失败返回 false（窗口保留现场）。</summary>
    public bool SaveSettingValues(string id, JsonObject values)
    {
        var entry = Snapshot().FirstOrDefault(e => string.Equals(e.Id, id, StringComparison.OrdinalIgnoreCase));
        if (entry == null) return false;

        try
        {
            Directory.CreateDirectory(StateDir);
            File.WriteAllText(Path.Combine(StateDir, Sanitize(id) + ".settings.json"), values.ToJsonString());
            entry.NextRunTick = 0;   // 让用户点完保存马上看到新画面
            Wake();
            InvalidateLayout();
            return true;
        }
        catch (Exception ex)
        {
            Logger.Warn($"[JsCompat] 保存设置失败 {id}: {ex.Message}");
            return false;
        }
    }

    private JsonObject BuildInput(JsCompatEntry entry, string? actionId = null)
    {
        var settings = GetSettingValues(entry);

        var now = DateTimeOffset.Now;
        var tz = TimeZoneInfo.Local;
        var input = new JsonObject
        {
            ["settings"] = settings,
            ["today"] = now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            ["storage"] = LoadJson(entry.StoragePath),
            ["now"] = now.ToUnixTimeMilliseconds(),
            ["tz"] = new JsonObject
            {
                ["offset_minutes"] = (int)tz.GetUtcOffset(now).TotalMinutes,
                ["name"] = tz.Id,
            },
            ["data"] = BuildData(entry.Package),
            ["sources"] = BuildSources(entry),
            // 宿主是否支持「常驻条侧边画布」：我们支持 pinned.canvas，直接告诉插件是
            ["supports_pinned_side_canvas"] = true,

            // 宿主注入的本地输入（岛仔 SDK 的 inputState / devices / source）。
            // 一律通用：谁读谁拿，读不到就不给，插件自己走「未知态」。
            ["inputState"] = IslandInputs.BuildState(),
        };

        var devices = IslandInputs.BuildDevices();
        if (devices != null) input["devices"] = devices;

        var source = IslandInputs.BuildSource(entry.Package, GetSourcePath(entry.Id));
        if (source != null) input["source"] = source;

        // 岛仔的 action 长这样：{ id: "filter-holidays" }
        if (!string.IsNullOrEmpty(actionId))
            input["action"] = new JsonObject { ["id"] = actionId };

        return input;
    }

    // ---- 网络数据源（清单 network.sources：宿主代取，脚本不联网）----

    /// <summary>单个数据源的响应上限。超过就判失败 —— 截断的 JSON 解析不了，不如明确报错。</summary>
    private const int MaxSourceChars = 1024 * 1024;

    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            AutomaticDecompression = System.Net.DecompressionMethods.All,
            ConnectTimeout = TimeSpan.FromSeconds(5),
            AllowAutoRedirect = true,
            MaxAutomaticRedirections = 3,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        })
        {
            Timeout = TimeSpan.FromSeconds(8),
        };
        client.DefaultRequestHeaders.TryAddWithoutValidation(
            "User-Agent", "NotchPeninsula/JsCompat (+https://github.com/GEORGEWWWU/NotchPeninsula)");
        return client;
    }

    /// <summary>只允许 https，且 host 必须在清单 <c>network.hosts</c> 白名单里。</summary>
    private static bool IsSourceAllowed(IslandPackage pkg, string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
        if (uri.Scheme != Uri.UriSchemeHttps) return false;
        if (pkg.NetworkHosts.Count == 0) return true;

        foreach (var host in pkg.NetworkHosts)
            if (string.Equals(host, uri.Host, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    /// <summary>按周期把过期 / 未抓过的源派出去。调用方是后台刷新线程，这里绝不等待。</summary>
    private void EnsureSources(JsCompatEntry entry)
    {
        var pkg = entry.Package;
        if (!pkg.HasNetwork) return;

        long now = Environment.TickCount64;
        // 取插件刷新周期与清单下限的较大值，最低 30s：别把别人的接口打爆
        long interval = Math.Max(pkg.RefreshSeconds, Math.Max(30, pkg.NetworkMinRefreshSeconds)) * 1000L;

        foreach (var src in pkg.NetworkSources)
        {
            if (!IsSourceAllowed(pkg, src.Url))
            {
                Logger.Warn($"[JsCompat] {pkg.Name} 的数据源被白名单拒绝：{src.Url}");
                continue;
            }

            SourceState state;
            lock (entry.SourceLock)
            {
                if (!entry.SourceCache.TryGetValue(src.Key, out state!))
                {
                    state = new SourceState();
                    entry.SourceCache[src.Key] = state;
                }
            }

            if (state.Inflight) continue;
            if (state.LastFetchTick != 0 && now - state.LastFetchTick < interval) continue;

            state.Inflight = true;
            _ = FetchSourceAsync(entry, src, state);
        }
    }

    private async Task FetchSourceAsync(JsCompatEntry entry, IslandNetworkSource src, SourceState state)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(8));
            using var resp = await Http
                .GetAsync(src.Url, HttpCompletionOption.ResponseHeadersRead, cts.Token)
                .ConfigureAwait(false);

            if (!resp.IsSuccessStatusCode)
            {
                state.Text = "";
                state.Status = "error";
                Logger.Warn($"[JsCompat] {entry.Package.Name} 数据源 {src.Key} 返回 {(int)resp.StatusCode}");
                return;
            }

            await using var stream = await resp.Content.ReadAsStreamAsync(cts.Token).ConfigureAwait(false);
            using var reader = new StreamReader(stream, Encoding.UTF8);

            var buffer = new char[MaxSourceChars];
            int total = 0, read;
            while (total < MaxSourceChars
                   && (read = await reader.ReadAsync(buffer.AsMemory(total, MaxSourceChars - total), cts.Token)
                       .ConfigureAwait(false)) > 0)
            {
                total += read;
            }

            if (total >= MaxSourceChars)
            {
                state.Text = "";
                state.Status = "error";
                Logger.Warn($"[JsCompat] {entry.Package.Name} 数据源 {src.Key} 超过 {MaxSourceChars} 字符，已判失败");
                return;
            }

            state.Text = new string(buffer, 0, total);
            state.Status = "ready";
        }
        catch (Exception ex)
        {
            state.Text = "";
            state.Status = "error";
            Logger.Warn($"[JsCompat] {entry.Package.Name} 数据源 {src.Key} 抓取失败：{ex.GetType().Name}: {ex.Message}");
        }
        finally
        {
            state.LastFetchTick = Environment.TickCount64;
            state.Inflight = false;

            // 数据到位：让这一包马上重算一帧（否则要等下一个刷新周期才用上）
            entry.NextRunTick = 0;
            InvalidateLayout();
        }
    }

    private JsonObject BuildSources(JsCompatEntry entry)
    {
        var obj = new JsonObject();
        foreach (var src in entry.Package.NetworkSources)
        {
            SourceState? state;
            lock (entry.SourceLock) entry.SourceCache.TryGetValue(src.Key, out state);

            string status = state?.Status is { Length: > 0 } s ? s : "pending";
            string text = state?.Text ?? "";

            obj[src.Key] = new JsonObject
            {
                ["status"] = status,
                ["text"] = text,
                ["bytes"] = Encoding.UTF8.GetByteCount(text),
            };
        }
        return obj;
    }

    /// <summary>
    /// list 设置给脚本时必须是**字符串**。
    ///
    /// <para>岛仔插件是这么读的：<c>JSON.parse(settings.days || "[]")</c>。
    /// 如果传数组过去，<c>JSON.parse([])</c> 等价于 <c>JSON.parse("")</c>，
    /// 直接抛「Unexpected end of JSON input」——「我的日子」就是这么变成「运行异常」的。</para>
    /// </summary>
    private static JsonNode? NormalizeSetting(IslandSettingDef def, JsonNode? node)
    {
        if (node is JsonArray arr && def.Type.Equals("list", StringComparison.OrdinalIgnoreCase))
            return JsonValue.Create(arr.ToJsonString());

        // 旧版本把开关存成了布尔 true/false，插件读 settings.x === "true" 永远是 false
        // （「显示节假日」开了却不显示，就是这么来的）。读的时候顺手迁移成字符串。
        if (def.IsSwitch && node is JsonValue v && v.TryGetValue<bool>(out var b))
            return JsonValue.Create(b ? "true" : "false");

        return node;
    }

    private static JsonNode? DefaultNode(IslandSettingDef def)
    {
        // 岛仔的开关值是字符串 "true"/"false"（插件写 settings.x === "true"）
        if (def.IsSwitch)
            return def.Default.Equals("true", StringComparison.OrdinalIgnoreCase) ? "true" : "false";
        if (def.Type.Equals("number", StringComparison.OrdinalIgnoreCase) && double.TryParse(def.Default, out var n))
            return n;
        return def.Default;
    }

    private static JsonObject BuildData(IslandPackage pkg)
    {
        var data = new JsonObject();
        foreach (var (name, node) in pkg.Data) data[name] = node?.DeepClone();
        return data;
    }

    private void FireNotice(JsCompatEntry entry, IslandOutput output)
    {
        string key = entry.Id + "\u001f" + output.NoticeId + "\u001f" + output.NoticeTitle;
        if (entry.LastNoticeId == output.NoticeId && _firedNotices.Contains(key)) return;
        entry.LastNoticeId = output.NoticeId;
        _firedNotices.Add(key);
        if (_firedNotices.Count > 256) _firedNotices.Clear();

        try
        {
            PluginManager.Instance.Host.PostReminder(new ReminderData
            {
                Title = output.NoticeTitle,
                Body = output.NoticeBody,
                Source = entry.Name,
                Duration = TimeSpan.FromSeconds(6),
            });
        }
        catch (Exception ex)
        {
            Logger.Warn($"[JsCompat] 提醒投递失败: {ex.GetType().Name}: {ex.Message}");
        }
    }

    // ---- 持久化 ----

    private static string EnabledFile => Path.Combine(StateDir, "enabled.json");
    private static string ShownFile => Path.Combine(StateDir, "shown.json");

    private HashSet<string> ReadEnabledIds()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (LoadJson(EnabledFile) is JsonArray arr)
            foreach (var item in arr) if (item is JsonValue v && v.TryGetValue<string>(out var s)) set.Add(s);
        return set;
    }

    private HashSet<string> ReadShownIds()
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (LoadJson(ShownFile) is JsonArray arr)
            foreach (var item in arr) if (item is JsonValue v && v.TryGetValue<string>(out var s)) set.Add(s);
        return set;
    }

    private void SaveShownIds()
    {
        try
        {
            Directory.CreateDirectory(StateDir);
            var arr = new JsonArray();
            foreach (var e in Snapshot()) if (e.DisplayShown) arr.Add(e.Id);
            File.WriteAllText(ShownFile, arr.ToJsonString());
        }
        catch (Exception ex) { Logger.Warn($"[JsCompat] 保存显示状态失败: {ex.Message}"); }
    }

    private void SaveEnabledIds()
    {
        try
        {
            Directory.CreateDirectory(StateDir);
            var arr = new JsonArray();
            foreach (var e in Snapshot()) if (e.Enabled) arr.Add(e.Id);
            File.WriteAllText(EnabledFile, arr.ToJsonString());
        }
        catch (Exception ex) { Logger.Warn($"[JsCompat] 保存启用状态失败: {ex.Message}"); }
    }

    private void SaveStorage(JsCompatEntry entry, JsonNode? storage)
    {
        try
        {
            Directory.CreateDirectory(StateDir);
            File.WriteAllText(entry.StoragePath, storage?.ToJsonString() ?? "null");
        }
        catch (Exception ex) { Logger.Warn($"[JsCompat] 保存 storage 失败 {entry.Id}: {ex.Message}"); }
    }

    private static JsonNode? LoadJson(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var text = File.ReadAllText(path);
            return string.IsNullOrWhiteSpace(text) ? null : JsonNode.Parse(text);
        }
        catch { return null; }
    }

    internal static string Sanitize(string id)
    {
        var sb = new System.Text.StringBuilder(id.Length);
        foreach (char c in id)
            sb.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        return sb.ToString();
    }

    private static int ReadSetting(string key, int fallback)
    {
        try
        {
            using var reg = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"SOFTWARE\NotchPeninsula");
            return reg?.GetValue(key) is int i ? i : fallback;
        }
        catch { return fallback; }
    }
}
