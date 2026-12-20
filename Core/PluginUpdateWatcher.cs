using System.Net.Http;
using NotchPeninsula.Plugins;

namespace NotchPeninsula
{
    /// <summary>
    /// 插件更新提醒的后台大脑：定时拉一次插件市场，与本地已装插件比对，
    /// 命中后按用户勾选的渠道（系统通知 / 内置提醒 / 菜单横幅 / 侧栏角标）分发。
    ///
    /// <para>
    /// 线程约定：拉取与比对在线程池上做，任何 UI 动作都只允许走
    /// <see cref="ConsoleWindow.OpenMarketTab"/> / <see cref="NotchWindow.ShowPluginUpdateReminder"/>
    /// 这类内部会切回 UI 线程的入口，绝不在这里直接摸窗口句柄。
    /// </para>
    /// </summary>
    internal static class PluginUpdateWatcher
    {
        // ── 4 个渠道开关（设置-插件页；默认全开，启动时由 Program.LoadSettings 注入）──
        public static bool NotifySystem = true;   // Windows 系统通知（WinRT Toast）
        public static bool NotifyInApp = true;    // NPS 内置提醒（岛内 Toast）
        public static bool NotifyMenu = true;     // 右键菜单横幅
        public static bool NotifyBadge = true;    // 侧栏「插件市场」角标

        private const int FirstDelayMs = 2 * 60 * 1000;         // 启动后 2 分钟首查
        private const int PeriodMs = 6 * 60 * 60 * 1000;        // 之后每 6 小时

        private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromSeconds(15) };
        private static readonly object _gate = new();

        private static System.Threading.Timer? _timer;
        private static bool _started;
        private static int _fetching;

        private static List<MarketPlugin> _pending = new();
        private static int _count;

        // 已经提醒过的「插件 Id@版本」：同一批同一版本只提醒一次。
        // 版本再涨（市场发了新版）会重新提醒，这正是我们要的。
        private static readonly HashSet<string> _notified = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>当前可提醒（可更新且未忽略）的插件数。</summary>
        public static int Count => Volatile.Read(ref _count);

        /// <summary>右键菜单横幅用的数字（渠道关掉就是 0，横幅自然不出现）。</summary>
        public static int MenuCount => NotifyMenu ? ConsoleWindow.CurrentUpdateCount : 0;

        /// <summary>侧栏角标用的数字。</summary>
        public static int BadgeCount => NotifyBadge ? ConsoleWindow.CurrentUpdateCount : 0;

        public static IReadOnlyList<MarketPlugin> Pending
        {
            get { lock (_gate) return _pending.ToArray(); }
        }

        /// <summary>待提醒数量（不分配数组，绘制时用这个）。</summary>
        public static int PendingCount => Count;

        /// <summary>取第 i 条待提醒插件；越界返回 null（不分配数组）。</summary>
        public static MarketPlugin? PendingAt(int index)
        {
            lock (_gate) return index >= 0 && index < _pending.Count ? _pending[index] : null;
        }

        /// <summary>数量变了就发一次（菜单横幅 / 角标 / 设置页据此重画）。</summary>
        public static event Action? Changed;

        public static void Start()
        {
            if (_started) return;
            _started = true;
            EnsureActionMessage();
            _timer = new System.Threading.Timer(_ => { _ = RefreshAsync(notify: true); }, null, FirstDelayMs, PeriodMs);
            Logger.Info($"[插件更新] 后台检查已启动：启动后 {FirstDelayMs / 60000} 分钟首查，此后每 {PeriodMs / 3600000} 小时一次");
        }

        /// <summary>立刻查一次（用户进市场页 / 点刷新时调用）。不重复弹提醒。</summary>
        public static void RefreshNow()
        {
            _ = RefreshAsync(notify: false);
        }

        /// <summary>用户刚把某个插件设为「忽略更新」：立刻从待提醒列表里摘掉，计数同步。</summary>
        public static void IgnorePending(string id)
        {
            if (string.IsNullOrWhiteSpace(id)) return;

            int old;
            lock (_gate)
            {
                old = _count;
                _pending.RemoveAll(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
                _count = _pending.Count;
            }
            if (_count != old) RaiseChanged();
        }

        private static async Task RefreshAsync(bool notify)
        {
            if (Interlocked.Exchange(ref _fetching, 1) == 1) return;
            try
            {
                // 每个周期留一行：出问题时能一眼看出「没检查」还是「检查了但没结果」。
                Logger.Info("[插件更新] 开始检查插件市场…");

                string json = await _http.GetStringAsync(MarketFeed.ApiUrl);
                var market = MarketFeed.Parse(json);

                var fresh = new List<MarketPlugin>();
                foreach (var mp in market)
                {
                    if (!ConsoleWindow.IsNotifiable(mp)) continue;
                    fresh.Add(mp);
                }

                int old;
                lock (_gate)
                {
                    old = _count;
                    _pending = fresh;
                    _count = fresh.Count;
                }

                Logger.Info($"[插件更新] 检查完成：市场 {market.Count} 个，可提醒 {_count} 个");

                if (_count != old) RaiseChanged();
                if (notify && _count > 0) Dispatch(fresh);
            }
            catch (Exception ex)
            {
                // 失败不打扰：只写日志，下个周期自己重试。
                Logger.Warn("[插件更新] 检查失败：" + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _fetching, 0);
            }
        }

        private static void Dispatch(List<MarketPlugin> list)
        {
            var newOnes = new List<MarketPlugin>();
            foreach (var mp in list)
                if (_notified.Add(mp.Id + "@" + mp.Version)) newOnes.Add(mp);
            if (newOnes.Count == 0) return;   // 这批已经提醒过，别每 6 小时骚扰一次

            int n = list.Count;
            string names = string.Join("、", newOnes.Take(3).Select(m => string.IsNullOrWhiteSpace(m.Name) ? m.Id : m.Name));
            if (newOnes.Count > 3) names += " 等";
            Logger.Info($"[插件更新] 发现 {n} 个可更新插件（新增提醒 {newOnes.Count} 个）：{names}");

            // 渠道①：系统通知。失败（精简单 / 组策略禁用通知）就退回内置提醒。
            if (NotifySystem && NotchWindow.IsToastEnabled && SystemToast.ShowUpdateToast(n, names))
                return;

            // 渠道②：内置提醒（岛内）。受 NPS「系统消息通知」总开关约束，关掉时这里也不弹。
            if (NotifyInApp && NotchWindow.IsToastEnabled)
                NotchWindow.ShowPluginUpdateReminder(n, names);
        }

        private static void RaiseChanged()
        {
            try { Changed?.Invoke(); }
            catch (Exception ex) { Logger.Error("[插件更新] Changed 事件处理异常", ex); }

            // 设置窗开着的话补一帧：角标 / 横幅数字来自这里。
            ConsoleWindow.RequestRerender();
        }

        // ── 对外动作（托盘横幅 / Toast 按钮 / 协议唤起共用）──

        public static void OpenMarket() => ConsoleWindow.OpenMarketTab();

        public static void UpdateAll() => ConsoleWindow.StartUpdateAllFromWatcher();

        // ── 协议唤起：Toast 按钮走 nps://，第二个进程用广播消息把动作交给已运行的实例 ──

        public const int ActionOpenMarket = 1;
        public const int ActionUpdateAll = 2;

        private static uint _actionMessageId;

        public static void EnsureActionMessage()
        {
            if (_actionMessageId != 0) return;
            _actionMessageId = Win32.RegisterWindowMessage("NotchPeninsula_PluginUpdateAction");
        }

        public static bool IsActionMessage(uint msg)
            => _actionMessageId != 0 && msg == _actionMessageId;

        public static void HandleAction(int code)
        {
            if (code == 0) return;
            Logger.Info($"[插件更新] 收到外部动作：{code}");
            if (code == ActionOpenMarket) OpenMarket();
            else if (code == ActionUpdateAll) UpdateAll();
        }

        /// <summary>第二个进程把动作广播给已运行的实例（HWND_BROADCAST 覆盖所有顶层窗口）。</summary>
        public static void BroadcastAction(int code)
        {
            EnsureActionMessage();
            if (_actionMessageId == 0) return;
            Win32.PostMessage(Win32.HWND_BROADCAST, _actionMessageId, (IntPtr)code, IntPtr.Zero);
        }

        /// <summary>解析 "nps:market" / "nps:update-all" 这类协议尾串。</summary>
        public static int ParseAction(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return 0;
            string s = raw.Trim().ToLowerInvariant();
            if (s.Contains("update-all", StringComparison.Ordinal)) return ActionUpdateAll;
            if (s.Contains("market", StringComparison.Ordinal)) return ActionOpenMarket;
            return 0;
        }

        /// <summary>进程启动参数里的 --nps-action=…（Toast 按钮 / 协议唤起）。</summary>
        public static int ActionFromArgs(string[] args)
        {
            foreach (string a in args)
            {
                const string flag = "--nps-action=";
                if (a.StartsWith(flag, StringComparison.OrdinalIgnoreCase))
                    return ParseAction(a[flag.Length..]);
            }
            return 0;
        }
    }
}
