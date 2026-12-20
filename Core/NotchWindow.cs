using System.Diagnostics;
using System.Runtime.InteropServices;
using SkiaSharp;
using Microsoft.Win32;
using Timer = System.Timers.Timer;
using static NotchPeninsula.Logger;
using System.Windows.Threading;
using NotchPeninsula.Plugins;

namespace NotchPeninsula
{
    public class WindowClickEventArgs : EventArgs
    {
        
        public int X { get; set; }
        public int Y { get; set; }
        public bool IsLeftButton { get; set; } = true;
        public string? HitTarget { get; set; }
    }

    public partial class NotchWindow
    {
        public bool clicked_info =true;
        public bool isToastActive;
        public event EventHandler<WindowClickEventArgs>? WindowClicked;

        public static bool IsToastEnabled = true;
        public static bool IsTopmostEnabled = true; // 默认开启置顶

        // 时间轴插件的推荐提示（网易云 / 酷狗 / 哔哩哔哩）：用户点过「拒收」后落注册表，之后不再弹。
        public static bool IsTimelinePluginTipDismissed = false;
        private const string TimelinePluginMarketId = "mediacdp";          // 市场里「网易酷狗时间轴获取」的插件 id
        private const string BilibiliPluginMarketId = "bilibilicdp";       // 市场里「哔哩哔哩时间轴获取」的插件 id
        private const string TimelinePluginTipDismissedKey = "TimelinePluginTipDismissed";

        // 当前这次「正在播放」已经提示过的播放器：暂停 / 停止后再播放会重新提示；
        // 用户点过「拒收」才是永久静默。
        private string _timelineTipPlayingAppId = "";
        public static IntPtr InstanceHandle { get; private set; } // 暴露给设置面板调用的句柄
        private readonly IntPtr _hwnd;
        private readonly IntPtr _ownerHwnd;   // 只做「不进任务栏/Alt-Tab」的隐藏 owner，见构造函数注释
        private readonly MediaController _media;
        private bool _isHovered = false;
        private bool _isTrackingMouse = false;
        // 光标停在实况窗（气泡/展开面板）上：主岛的 hover 高亮不该跟着亮起来。
        private bool _isOverLiveWindow = false;

        // ---- 渲染线程 ----
        private Thread? _renderThread;
        private readonly AutoResetEvent _passthroughFrameRequested = new(false);
        private volatile bool _passthroughHoverHidden;
        private readonly Win32.WndProc _wndProcDelegate;

        private IslandDropTarget? _islandDropTarget;

        // 动画引擎核心状态
        private bool _isAnimating = false;

        /// <summary>
        /// 岛体宽高弹簧是否还在跑。媒体收进实况窗时用它排队：用户要求岛主动画优先，
        /// 先把岛体收短、弹簧跑完，再让左侧气泡出现，两个动画不叠在一起。
        /// 只在渲染线程写；读侧（<see cref="MediaLiveWindowController"/>）每帧读上一帧的值即可。
        /// </summary>
        internal static bool IslandResizeAnimating { get; private set; }
        private float _currentWidth = Renderer.STANDBY_WIDTH;
        private float _startWidth = Renderer.STANDBY_WIDTH;
        private float _targetWidth = Renderer.STANDBY_WIDTH;
        private float _currentHeight = Renderer.MEDIA_HEIGHT;
        private float _startHeight = Renderer.MEDIA_HEIGHT;
        private float _targetHeight = Renderer.MEDIA_HEIGHT;
        // 形态弹簧动画状态
        private float _currentStyleProgress = Renderer.NotchStyle;
        private float _startStyleProgress = Renderer.NotchStyle;
        private float _targetStyleProgress = Renderer.NotchStyle;
        private bool _isStyleAnimating = false;
        // 动画起点一律用 Stopwatch 时间戳（单调、亚毫秒）：DateTime.Now 会被系统校时回拨，
        // 差值变负 ⇒ 动画进度卡在起点，内容层会一直停在全透明。
        private long _styleAnimStartTs;

        // Toast 状态控制
        private ToastData? _currentToast = new ToastData();
        public ToastData? CurrentToast => _currentToast;
        private DateTime _toastEndTime;
        private uint _awarenessToastId;   // 系统感知事件条专用 ID 段，避开真实通知的 NotificationId
        private long _animStartTs;
        private readonly IntPtr _hCursorArrow;
        private readonly SystemSettingsManager audio;
        private readonly IntPtr _hCursorHand;
        private bool _isCursorOverIcon = false;

        private void SetIslandCursor(bool overIcon)
        {
            if (_isCursorOverIcon == overIcon) return;
            _isCursorOverIcon = overIcon;
            Win32.SetCursor(overIcon ? _hCursorHand : _hCursorArrow);
        }

        private void TrackIslandMouse(IntPtr hwnd)
        {
            if (_isTrackingMouse) return;
            var tracking = new Win32.TRACKMOUSEEVENT
            {
                cbSize = (uint)Marshal.SizeOf<Win32.TRACKMOUSEEVENT>(),
                dwFlags = Win32.TME_LEAVE,
                hwndTrack = hwnd
            };
            _isTrackingMouse = Win32.TrackMouseEvent(ref tracking);
            _isHovered = true;
            CancelPanelCollapse();
        }
        private ToastNotificationListener? _listener;
        private Timer? _pollingTimer;
        private readonly Dispatcher _dispatcher;
        private readonly DateTime _appStartTime = DateTime.Now;

        /// <summary>
        /// 启动宽限期（应用启动后 3 秒内为 true）。渲染循环每帧刷新一次。
        /// 非普通模式下用它压住插件 Initialize 阶段的「自动打开详情页」——那些调用会把胶囊态撑成大面板。
        /// </summary>
        public static volatile bool InStartupGrace = true;

        private const double StartupGraceSeconds = 3.0;
        private readonly AudioAnalyzer _audioAnalyzer;
        private float[] _currentBars = new float[AudioAnalyzer.MaxBands]; // 用于渲染线程的平滑过渡
        private readonly float[] _spectrumBars = new float[AudioAnalyzer.MaxBands]; // 频谱映射复用缓冲（仅 RenderLoop 单线程内写入并当帧消费）
        private bool _wasUsingSoloSpectrum; // 上一帧是否在用 LyricServer 频谱，用于感知独占播放结束
        private readonly System.Windows.Forms.NotifyIcon _notifyIcon; // 托盘与自启常量
        private System.Drawing.Icon? _trayIcon;
        // 既回收不掉也 Dispose 不了，所以提成字段。
        private Timer? _audioWatchTimer;
        private volatile bool _shuttingDown;
        private const string AppName = "NotchPeninsula";
        private static bool _isSyncingState = false; // 防重入锁，性能消耗几乎为 0
        public static bool IsAutoHideEnabled = false;

        public static bool IsAutoHideEffective => IsAutoHideEnabled;

        public static bool IsFocusAutoHideEnabled = false;

        public static bool IsFocusAutoHideEffective => IsAutoHideEffective && IsFocusAutoHideEnabled;

        public static bool IsPauseAutoHideEnabled = false;

        public static bool IsPauseAutoHideEffective => IsAutoHideEffective && IsPauseAutoHideEnabled;

        public static bool IsFullscreenAutoHideEnabled = false;

        public static bool IsFullscreenAutoHideEffective => IsAutoHideEffective && IsFullscreenAutoHideEnabled;

        // ---- 全屏检测（「全屏自动隐藏」专用） ----
        // 轻量化的三个关键：
        // 探测与消费都在渲染循环线程上，所以缓存不需要加锁。
        private static bool _isFullscreenCached;
        private static DateTime _fullscreenProbeAt = DateTime.MinValue;
        private const double FullscreenProbeIntervalSeconds = 0.8;

        private static void TickFullscreenProbe()
        {
            if (!IsFullscreenAutoHideEffective) { _isFullscreenCached = false; return; }

            var now = DateTime.UtcNow;
            if ((now - _fullscreenProbeAt).TotalSeconds < FullscreenProbeIntervalSeconds) return;
            _fullscreenProbeAt = now;

            _isFullscreenCached = false;
            try
            {
                if (Win32.SHQueryUserNotificationState(out int state) != 0) return;

                _isFullscreenCached = state == Win32.QUNS_BUSY                    // 全屏应用 / 演示文稿设置
                                   || state == Win32.QUNS_RUNNING_D3D_FULL_SCREEN // 独占模式全屏 D3D
                                   || state == Win32.QUNS_PRESENTATION_MODE;      // 演示文稿模式
            }
            catch { _isFullscreenCached = false; }
        }

        private static bool IsFullscreenHideActive => IsFullscreenAutoHideEffective && _isFullscreenCached;

        private bool CanAutoHideNow
        {
            get
            {
                if (IsFullscreenHideActive) return true;  // 全屏优先：播放中也要让位
                if (_media.IsActive) return IsPauseAutoHideEffective && !_media.IsPlaying;
                return IsFocusAutoHideEffective;          // 无媒体会话 → 「焦点离开时自动隐藏」说了算
            }
        }

        private bool HasAnyExpanded
            => _isManuallyExpanded || Renderer.IsMediaExpanded || Renderer.HasActiveDetailPage
               || LiveWindowHost.HasOpenPanel;
        // ---- 弹簧动画引擎（三处共用） ----
        //（峰值在 t≈0.154s），即「Q 弹」的来源。
        private const double SpringFrequency = 2.65;
        private const double SpringDecay = 10.8;
        // 性能档压到极小值 → 一帧内必然越过 duration，直接落终点；其余档保持 0.450。
        // 岛体动画时长**不跟随动画档位**（用户定稿）：性能档一度把它压到 0.0001s，
        // 于是岛体宽高 / 位移在一帧内瞬跳，内容重排看起来就是「岛上内容一卡一卡的」，
        // 还会和「全屏自动隐藏」的隐身时序打架（进全屏后画面停在最后一帧，退出全屏才恢复）。
        // 档位只负责设置窗口动效与品牌分镜，岛体恒定走默认档的节奏。
        private static double SpringDurationSeconds => 0.450;

        private static double SpringEase(double elapsedSeconds)
            => 1.0 - Math.Cos(SpringFrequency * elapsedSeconds * 2.0 * Math.PI) * Math.Exp(-SpringDecay * elapsedSeconds);

        // Y轴动画引擎状态
        private float _currentY = 0f;
        private float _targetY = 0f;
        private float _startY = 0f;
        private bool _isYAnimating = false;
        private long _yAnimStartTs;
        private bool _isManuallyExpanded = false; // 用户是否点击了尾巴展开
        // 落到岛体之外，被兜底轮询误判：
        //     —— 用户看到的是「抽一下又回去了」。
        private bool _suppressOutsideCollapse = false;

        // ---- 岛外左键按下：输入事件侧登记，渲染线程下一帧消费 ----
        // 逐帧"瞄一眼 GetAsyncKeyState"只在采样点正好落在按下与抬起之间时才成立。
        // 全屏无边框游戏把 DWM 提交拖到 200ms 一帧时（见 [渲染卡顿]），一次 50~120ms 的点击
        // 会被整段跨过去，面板就再也收不回来，只能等 3 秒的空闲计时器 —— 这就是
        // 「游戏里右键展开后左键点游戏收不回去」的成因。
        // 所以按下沿改由 WM_INPUT（事件，不丢）登记，渲染线程下一帧只管消费。
        private static volatile bool _outsideLeftPressPending;
        private bool _rawMouseSinkOn;   // 只在有展开态时挂着：否则每一条鼠标移动都会来敲一次窗口过程
        private bool _rawMouseSinkUnavailable; // 注册过一次失败就不再反复试

        // ---- 展开面板统一管理 ----

        private static readonly PanelCollapseTimer _mediaPanelCollapse = new(MediaCollapseDelayMs);
        private static readonly PanelCollapseTimer _detailPanelCollapse = new(DetailCollapseDelayMs);
        private static readonly PanelCollapseTimer _livePanelCollapse = new(900);
        private static string? _detailCollapseWidgetId;

        private const int MediaCollapseDelayMs = 3000;
        private const int DetailCollapseDelayMs = 900;

        private sealed class PanelCollapseTimer
        {
            private readonly int _delayMs;
            private DateTime _deadline = DateTime.MinValue;

            public PanelCollapseTimer(int delayMs) => _delayMs = delayMs;

            public void Schedule(int? delayMs = null)
                => _deadline = DateTime.Now.AddMilliseconds(delayMs ?? _delayMs);

            public void Cancel() => _deadline = DateTime.MinValue;

            public bool Tick()
            {
                if (_deadline == DateTime.MinValue || DateTime.Now < _deadline) return false;
                _deadline = DateTime.MinValue;
                return true;
            }
        }
        public static bool _isPassthroughAwake = false; // 本体是否已被唤醒并锁定交互
        // 用于跟踪内容状态，实现 0.3s 叠化过渡
        private int _lastDisplayState = -1;
        private long _stateChangedAtTs;

        // 状态切换诊断：_rawFlipCount 计原始变化（含抖动），每秒最多一行日志
        private int _rawFlipCount;
        private long _stateStatMs;
        private long _alphaZeroLogMs;

        // 画布栈深度异常的日志节流
        private long _canvasDepthLogMs;
        private long _canvasDumpMs = -10000;
        // DPI 缩放相关
        private float _dpiScale = 1f;
        private int _scaledWidth;
        private int _scaledHeight;
        // 系统 DPI 与窗口目标尺寸的缓存。两者每帧都要用，但：
        //   · GetDpiForSystem() 是一次 user32 P/Invoke（每次几十~上百纳秒，144fps 下每秒 144 次）；
        //   · Renderer.WINDOW_WIDTH / MAX_WINDOW_HEIGHT 各含 LiveWindowHost 的两把锁
        //     （RequiredWindowWidth / RequiredWindowHeight），每帧两次就是四次加解锁。
        // 这两个值的变化都是「用户改设置 / 插拔显示器」级别的事件，不需要逐帧重取。
        // DPI 每 500ms 复核一次（系统 DPI 变更必然伴随 WM_DPICHANGED，500ms 只会让
        // 重建缓冲最多晚半秒，肉眼不可见）；窗口尺寸依赖的 IslandWidthCap / 详情页 / 实况窗
        // 面板宽度都是低频变化，按 100ms 复核足够。
        private const int DpiProbeIntervalMs = 500;
        private const int WindowSizeProbeIntervalMs = 100;
        private long _nextDpiProbeMs;
        private long _nextWindowSizeProbeMs;
        private float _cachedSystemDpi = 96f;
        private float _cachedWindowWidth;
        private float _cachedWindowHeight;
        // 持久化零拷贝渲染缓冲
        private IntPtr _memDc;
        private IntPtr _hBitmap;
        private IntPtr _oldBitmap;
        private IntPtr _pBits;
        private SKSurface? _renderSurface;
        // 极速无锁防重入标记
        private int _isRendering = 0;
        private volatile bool _needsBufferResize = false; // 显存重建标记
        private static int _cachedMonitorIndex = -1;
        private static int _cachedMonitorX = 0;
        private static int _cachedMonitorY = 0;
        private static int _cachedMonitorWidth = 1920;
        private static int _cachedMonitorHeight = 1080;
        // 缓存矩形对应的是哪一块屏（设备名）。只比下标不够：顺序一变，同一个下标就指向
        // 另一块物理屏了，岛体看着就会「自己跳过去」，而且下标没变、没人会去纠正它。
        private static string _cachedMonitorDevice = "";
        private static int _islandRefreshRateHz = 60;
        private long _nextRefreshRateCheckMs;

        internal static int IslandRefreshRateHz => Volatile.Read(ref _islandRefreshRateHz);

        // 显示器拓扑签名（设备名 + 矩形）。只比数量不够：注销/登录之后数量可能不变，
        // 但枚举顺序整体重排，同一个下标已经指向另一块屏了。
        private static string _lastMonitorSignature = "";

        // 当前拓扑下「用户选的那块屏」解析结果，按拓扑签名缓存，避免每帧读注册表：
        // -2 = 还没解析过；-1 = 有硬件 ID 但此刻不在线；-3 = 老配置，根本没有硬件 ID。
        private static int _resolvedTargetIndex = -2;
        private static string _resolvedTargetHwid = "";

        private static string MonitorSignature(System.Windows.Forms.Screen[] screens)
        {
            var sb = new System.Text.StringBuilder(screens.Length * 40);
            foreach (var s in screens)
                sb.Append(s.DeviceName).Append(':').Append(s.Bounds).Append('|');
            return sb.ToString();
        }

        private void UpdateMonitorBounds()
        {
            var screens = System.Windows.Forms.Screen.AllScreens;
            if (screens.Length == 0) return;   // 枚举不到就沿用上一次的矩形，别把岛体甩出屏幕

            // 目标显示器只认硬件 ID（哪一块物理屏），下标只是它此刻的坐标换算。
            // 注册表里的裸下标一律不再直接拿来定位：它只是「某一次进程的枚举顺序」，
            // 注销重登 / 切输入源之后同一个数字会落到另一块屏上 —— 这正是
            // 「岛自己跑去别的显示器」「设置里选完立刻又跳回」的根源。
            string signature = MonitorSignature(screens);
            if (signature != _lastMonitorSignature)
            {
                _lastMonitorSignature = signature;
                _resolvedTargetIndex = -2;
            }

            if (_resolvedTargetIndex == -2)
            {
                _resolvedTargetHwid = "";
                try
                {
                    using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\NotchPeninsula");
                    _resolvedTargetHwid = key?.GetValue("TargetMonitorHardwareId") as string ?? "";
                }
                catch { /* 读不到就按没有硬件 ID 处理，下面的下标逻辑还能用 */ }

                _resolvedTargetIndex = string.IsNullOrEmpty(_resolvedTargetHwid)
                    ? -3                                            // 老配置：没有身份，只能按下标
                    : MonitorIdentity.IndexOfHardwareId(_resolvedTargetHwid);
            }

            int byHardwareId = _resolvedTargetIndex >= 0 ? _resolvedTargetIndex : -1;
            if (byHardwareId >= 0)
            {
                if (byHardwareId != Renderer.TargetMonitorIndex)
                {
                    Renderer.TargetMonitorIndex = byHardwareId;
                    Renderer.RememberedMonitorIndex = byHardwareId;
                    Program.SaveSetting("TargetMonitorIndex", byHardwareId);
                    Program.SaveSetting("TargetMonitorIndex_Remembered", byHardwareId);
                    Logger.Info($"[显示器] 按硬件 ID 还原目标显示器：下标 → {byHardwareId}（{screens[byHardwareId].DeviceName}，{screens[byHardwareId].Bounds}，{_resolvedTargetHwid}）");
                }
            }
            else if (_resolvedTargetIndex == -1)
            {
                // 有身份但解析不到 = 目标屏暂时不在线（KVM 切走输入源、副屏还没唤醒）。
                // 此时保持原位，什么都不改：把岛甩到别的屏上才是用户眼里的「自己跳过去」。
                if (_cachedMonitorIndex >= 0 && _cachedMonitorIndex < screens.Length)
                {
                    Logger.Info($"[显示器] 目标显示器暂时不在线（{_resolvedTargetHwid}），岛体保持在 {screens[_cachedMonitorIndex].DeviceName}");
                    UpdateIslandWidthCap();
                    return;
                }
                // 首次就没解析到（开机那几秒目标屏还没唤醒）：本次先落到记忆值 / 主屏，
                // 只在内存里兜底、不写注册表；等它上线后上面的分支会自己纠正回来。
            }

            int want = Renderer.TargetMonitorIndex;
            int fallback = Renderer.RememberedMonitorIndex >= 0 && Renderer.RememberedMonitorIndex < screens.Length
                ? Renderer.RememberedMonitorIndex
                : MonitorIdentity.PrimaryIndex();          // 主屏，不是 0 —— 0 早就不能代表主屏了
            if (fallback < 0) fallback = 0;
            int idx = want >= 0 && want < screens.Length ? want : fallback;
            if (idx != want) Renderer.TargetMonitorIndex = idx;

            // 只有确认当前下标就是用户选的那块屏（硬件 ID 对得上）时才刷新记忆值；
            // 否则会把「临时兜底的屏」记成偏好，下次启动又错上加错。
            if (byHardwareId >= 0 && idx == byHardwareId && Renderer.RememberedMonitorIndex != idx)
            {
                Renderer.RememberedMonitorIndex = idx;
                Program.SaveSetting("TargetMonitorIndex_Remembered", idx);
            }

            if (idx != _cachedMonitorIndex)
                Logger.Info($"[显示器] 岛体目标屏 → 下标 {idx}（{screens[idx].DeviceName}，{screens[idx].Bounds}）");

            _cachedMonitorX = screens[idx].Bounds.X;
            _cachedMonitorY = screens[idx].Bounds.Y;
            _cachedMonitorWidth = screens[idx].Bounds.Width;
            _cachedMonitorHeight = screens[idx].Bounds.Height;
            _cachedMonitorIndex = idx;
            _cachedMonitorDevice = screens[idx].DeviceName;
            _nextRefreshRateCheckMs = 0;
            UpdateIslandWidthCap();
        }

        /// <summary>
        /// 缓存矩形要不要重算。除了下标变化，还必须看**这个下标现在还指着同一块屏吗**：
        /// 枚举顺序一变，下标没变但已指向别的显示器，岛体就会停在错误的位置上且永远不自愈。
        /// </summary>
        private bool NeedsMonitorRefresh()
        {
            if (_cachedMonitorIndex < 0) return true;
            if (_cachedMonitorIndex != Renderer.TargetMonitorIndex) return true;
            try
            {
                var screens = System.Windows.Forms.Screen.AllScreens;
                if (_cachedMonitorIndex >= screens.Length) return true;
                return !string.Equals(_cachedMonitorDevice, screens[_cachedMonitorIndex].DeviceName, StringComparison.Ordinal);
            }
            catch { return false; }
        }

        /// <summary>
        /// 用户在设置里主动换了目标显示器：作废所有按「拓扑签名」缓存的解析结果。
        /// 手动换屏并不改变拓扑，若不作废，UpdateMonitorBounds 会继续拿着旧硬件 ID，
        /// 把刚写好的 Renderer.TargetMonitorIndex 又改回旧屏并回写注册表 ——
        /// 用户看到的就是「选完立刻跳回去」。Onboarding 阶段窗口还没建也能安全调用。
        /// </summary>
        public static void OnTargetMonitorPreferenceChanged()
        {
            _resolvedTargetIndex = -2;   // 强制下次重读注册表里的 TargetMonitorHardwareId
            _resolvedTargetHwid = "";
            _lastMonitorSignature = "";
            _cachedMonitorIndex = -1;    // 让下一帧 NeedsMonitorRefresh() 必为真
            // 背板手里还拿着旧屏坐标，换屏后必须重抓，避免玻璃残影
            IslandBackdrop.SetTarget(0, 0, 0, 0);
            IslandBackdrop.Expire();
        }

        /// <summary>
        /// 按目标显示器的可用宽度收窄岛体上限：屏幕就是天花板，不能拿 1920 当死基准。
        /// 枚举不到屏幕、或算出非正数时保持原值 —— 这类失败绝不能把上限写成 0，那会让插件全部消失。
        /// </summary>
        private void UpdateIslandWidthCap()
        {
            try
            {
                var screens = System.Windows.Forms.Screen.AllScreens;
                if (screens.Length == 0) return;
                int idx = _cachedMonitorIndex;
                if (idx < 0 || idx >= screens.Length) idx = 0;
                float dpi = _dpiScale > 0.01f ? _dpiScale : 1f;
                float logical = screens[idx].WorkingArea.Width / dpi;
                if (!(logical > 0f)) return;
                Renderer.IslandWidthCap = Math.Min(Renderer.MAX_ISLAND_WIDTH, logical);
            }
            catch { /* 拿不到就沿用当前值，一次枚举失败不该改布局 */ }
        }


        private const string OwnerClassName = "NotchPeninsulaOwnerClass";
        private static readonly Win32.WndProc _ownerWndProc = Win32.DefWindowProc; // 必须持有引用，否则被 GC 后回调直接崩

        private static void RegisterOwnerClass(IntPtr hInstance)
        {
            var wc = new Win32.WNDCLASS
            {
                lpfnWndProc = _ownerWndProc,
                hInstance = hInstance,
                lpszClassName = OwnerClassName
            };
            Win32.RegisterClass(ref wc);   // 已注册过会返回 0（ERROR_CLASS_ALREADY_EXISTS），无所谓
        }

        public NotchWindow()
        {
            _instanceForExit = this; // 托盘"退出"回调需要一条静态可达的引用链
            _liveInstance = this;
            audio = new SystemSettingsManager();
            _dispatcher = Dispatcher.CurrentDispatcher;
            _media = new MediaController();
            _audioAnalyzer = new AudioAnalyzer();
            _wndProcDelegate = WndProcSafe;

            var wc = new Win32.WNDCLASS
            {
                style = Win32.CS_DBLCLKS,
                lpfnWndProc = _wndProcDelegate,
                hInstance = System.Diagnostics.Process.GetCurrentProcess().MainModule?.BaseAddress ?? IntPtr.Zero,
                lpszClassName = "NotchPeninsulaClass",
                hCursor = Win32.LoadCursor(IntPtr.Zero, Win32.IDC_ARROW)
            };

            _hCursorArrow = Win32.LoadCursor(IntPtr.Zero, Win32.IDC_ARROW);
            _hCursorHand = Win32.LoadCursor(IntPtr.Zero, Win32.IDC_HAND);

            if (Win32.RegisterClass(ref wc) == 0)
                throw new Exception($"注册窗口类失败！错误码: {Marshal.GetLastWin32Error()}");

            // 隐藏 owner 窗：只为把岛体挤出任务栏 / Alt-Tab。
            // ⚠️ 岛体**不能再带 WS_EX_TOOLWINDOW**：OBS 等捕获端枚举窗口时直接跳过该扩展样式
            //    （obs-studio libobs/util/windows/window-helpers.c 的 check_window_valid），
            //    表现就是「窗口捕获列表里根本没有 NotchPeninsula」。
            //    owner 用独立的类 + DefWindowProc，**绝不能**复用 NotchPeninsulaClass ——
            //    那边的 WndProc 收到 WM_DESTROY 会把整个程序关掉。
            RegisterOwnerClass(wc.hInstance);
            _ownerHwnd = Win32.CreateWindowEx(
                Win32.WS_EX_TOOLWINDOW, OwnerClassName, "NotchPeninsulaOwner",
                Win32.WS_POPUP, 0, 0, 0, 0, IntPtr.Zero, IntPtr.Zero, wc.hInstance, IntPtr.Zero);

            _cachedSystemDpi = Win32.GetDpiForSystem();
            _cachedWindowWidth = Renderer.WINDOW_WIDTH;
            _cachedWindowHeight = Renderer.MAX_WINDOW_HEIGHT;
            _dpiScale = (_cachedSystemDpi / 96f) * Renderer.GLOBAL_DPI;
            _scaledWidth = (int)(_cachedWindowWidth * _dpiScale);
            _scaledHeight = (int)(_cachedWindowHeight * _dpiScale);

            UpdateMonitorBounds();
            int x = LayoutLeftX;
            int y = _cachedMonitorY;

            // 动态判定是否追加置顶属性
            int exStyle = Win32.WS_EX_LAYERED;
            if (IsTopmostEnabled) exStyle |= Win32.WS_EX_TOPMOST;

            _hwnd = Win32.CreateWindowEx(
                exStyle,
                "NotchPeninsulaClass", "NotchPeninsula",
                Win32.WS_POPUP | Win32.WS_VISIBLE,
                x, y, _scaledWidth, _scaledHeight, // 传入缩放后的尺寸
                _ownerHwnd, IntPtr.Zero, wc.hInstance, IntPtr.Zero
            );

            InitRenderBuffer();

            if (_hwnd == IntPtr.Zero)
                throw new Exception($"创建窗口失败！错误码: {Marshal.GetLastWin32Error()}");
            else Info($"窗口创建成功，句柄: {_hwnd}");
            InstanceHandle = _hwnd;
            // 启动时 Program 读注册表设 HideIslandFromCapture 时窗口还没建好，affinity 落不了地；
            // 这里补一次应用，否则「截图隐藏岛」开着但截图里仍看得到岛。
            if (Renderer.HideIslandFromCapture && Renderer.IslandLiquidRust)
            {
                bool ok = Renderer.SetCaptureHide(true);
                Info($"[截图隐藏岛] 启动补贴 affinity→{ok} hwnd={_hwnd}");
            }
            SetupIslandDropTarget();

            _renderThread = new Thread(RenderThreadLoop)
            {
                IsBackground = true,
                Name = "NPS-Render",
                Priority = ThreadPriority.AboveNormal
            };
            // Windows 11 启动后也可以切到原生亚克力，先为 Composition 宿主准备 STA。
            if (NativeAcrylic.IsSupported) _renderThread.SetApartmentState(ApartmentState.STA);
            _renderThread.Start();
            _topmostTimer = new System.Threading.Timer(
                _ => EnsureTopmostAlive(), null, TOPMOST_KEEPALIVE_MS, TOPMOST_KEEPALIVE_MS);

            // 1. 先实例化托盘对象，防止闭包捕获到未初始化的变量
            _notifyIcon = new System.Windows.Forms.NotifyIcon();

            // 2. 最后再给托盘对象的各项属性赋值
            _trayIcon = System.Drawing.Icon.ExtractAssociatedIcon(Process.GetCurrentProcess().MainModule!.FileName);
            _notifyIcon.Icon = _trayIcon;
            _notifyIcon.Text = "NotchPeninsula";

            // 右键弹自绘菜单；左键沿用系统默认行为（这里不接管）
            _notifyIcon.MouseUp += (s, e) =>
            {
                if (e.Button != System.Windows.Forms.MouseButtons.Right) return;

                Win32.GetCursorPos(out var pt);
                TrayMenuWindow.Show(pt.x, pt.y, ConsoleWindow.Toggle, RequestWakeIsland, ExitApplication);
            };

            _notifyIcon.Visible = true;
            Debug($"初始音量读取完成，当前音量：{audio.Volume:F2}");
            audio.VolumeSink = _media.TrySyncVolumeToJustSolo;
            PluginManager.Instance.Host.ReminderDisplayRequested += OnPluginReminder;
            PluginManager.Instance.Initialize();

            // 岛仔（Daozai）JS 插件兼容层：扫 plugins\js，按周期在后台串行跑脚本，
            // 结果以只读快照交给岛内组件。必须在插件宿主初始化之后（组件注册要用 Host）。
            try { JsCompat.JsCompatService.Instance.Initialize(); }
            catch (Exception ex) { Logger.Error("[JsCompat] 初始化失败", ex); }

            _ = InitializeListenerAsync();

            MediaHotkeys.Attach(_hwnd);
            IslandHotkey.Attach(_hwnd);
            SilentHotkey.Attach(_hwnd);
            _audioWatchTimer = new Timer(500);
            _audioWatchTimer.Elapsed += OnAudioWatchTick;
            _audioWatchTimer.Start();
        }

        // ---- 渲染线程主体 ----
        private const int FrameIdleWarnMs = 120;

        private long _lastFrameEndMs = -1;
        private long _lastPauseLogMs;

        // ---- 整帧跳过与上传去重的状态（见 RenderLoop 3.5 与 UpdateWindow）----
        private bool _invisibleFrameUploaded;   // 已经提交过一帧全透明底
        private long _invisibleSinceMs;         // 进入不可见状态的时间戳（0 = 当前可见）
        private bool _invisibleCaptureStopped;  // 不可见期间已把抓屏目标清空
        private long _lastRenderErrorLogMs;
        private long _lastBufferRetryMs;

        // 岛体彻底不可见时隐藏窗口，退出桌面合成。
        private bool _islandWindowHidden;

        private byte[]? _uploadBaseline;        // 上一次真正提交给 DWM 的像素（用于跳过重复上传）
        private int _uploadBaseW, _uploadBaseH, _uploadBaseX, _uploadBaseY;
        private long _uploadBaseTick;
        private long _lastUploadWarnMs;

        private const int UploadKeepAliveMs = 2000;   // 静止画面也至少每 2s 重推一次（DWM 重置后能自愈）

        private void RenderThreadLoop()
        {
            try { RunRenderThread(); }
            finally
            {
                ReleaseNativeBackdrop();
                Renderer.AcrylicBackdrop = null;
                _acrylicOwned?.Dispose();
                GlassMaterial.BackdropReady = false;
            }
        }

        private void RunRenderThread()
        {
            var clock = Stopwatch.StartNew();
            long nextTick = 0;

            IntPtr frameTimer = Win32.CreateHighResTimer();
            IntPtr passthroughInterrupt = _passthroughFrameRequested.SafeWaitHandle.DangerousGetHandle();
            if (frameTimer == IntPtr.Zero)
                Warn("[渲染] 高精度定时器创建失败，帧节拍退回普通等待");

            while (!_shuttingDown)
            {
                long frameStart = clock.ElapsedMilliseconds;
                if (_lastFrameEndMs >= 0)
                {
                    long idle = frameStart - _lastFrameEndMs;
                    if (idle >= FrameIdleWarnMs && frameStart - _lastPauseLogMs >= 1000)
                    {
                        _lastPauseLogMs = frameStart;
                        Warn($"[渲染停顿] 距上一帧 {idle}ms，而本帧自身并不慢 —— "
                            + "不是渲染线程被占用（那会同时出现 [渲染卡顿]），而是它迟迟没被调度");
                    }
                }

                try
                {
                    if (_acrylicDispatcher != null) NativeAcrylic.PumpMessages();
                    RenderLoop();   // 内部自带帧内分段计时，超阈值写 [渲染卡顿]
                }
                catch (Exception ex)
                {
                    // 捕获单帧异常，允许渲染循环继续。
                    // 限频记录，下一帧继续跑；根因仍然靠日志里的异常链排查。
                    long nowEx = Environment.TickCount64;
                    if (nowEx - _lastRenderErrorLogMs >= 5000)
                    {
                        _lastRenderErrorLogMs = nowEx;
                        Error("[渲染] 单帧异常，已跳过该帧继续运行", ex);
                    }
                }

                long frameEnd = clock.ElapsedMilliseconds;
                _lastFrameEndMs = frameEnd;

                // 定期读取当前模式，覆盖分辨率不变、只切换刷新率的情况。
                if (frameEnd >= _nextRefreshRateCheckMs)
                {
                    _nextRefreshRateCheckMs = frameEnd + 2000;
                    Volatile.Write(ref _islandRefreshRateHz, Win32.GetDisplayRefreshRate(_cachedMonitorDevice));
                }

                long framePeriod = (long)Math.Round((double)Stopwatch.Frequency / IslandRefreshRateHz);
                nextTick += framePeriod;
                long now = clock.ElapsedTicks;
                // 保留短时等待误差的补偿，落后整帧时才重置排程。
                if (now - nextTick >= framePeriod) nextTick = now;
                long remainTicks;
                while (!_shuttingDown && (remainTicks = nextTick - clock.ElapsedTicks) > 0)
                {
                    var wait = TimeSpan.FromTicks((long)Math.Ceiling(remainTicks * (double)TimeSpan.TicksPerSecond / Stopwatch.Frequency));
                    if (Win32.WaitTimer(frameTimer, wait, passthroughInterrupt,
                            out bool interrupted))
                    {
                        if (!interrupted) continue;
                    }
                    else if (!_passthroughFrameRequested.WaitOne((int)Math.Ceiling(wait.TotalMilliseconds)))
                    {
                        continue;
                    }

                    // 悬停切换直接唤醒渲染线程，不受前景帧率上限约束。
                    nextTick = clock.ElapsedTicks;
                    break;
                }
            }

            Win32.CloseTimer(frameTimer);
        }

        private const int TOPMOST_KEEPALIVE_MS = 5000;
        private const int TopmostMinReassertMs = 15000;   // 真正重设 TOPMOST 的最小间隔
        private System.Threading.Timer? _topmostTimer;
        private int _topmostKeepAliveRunning;
        private long _lastTopmostReassertMs;

        private void EnsureTopmostAlive()
        {
            if (_shuttingDown || !IsTopmostEnabled || _hwnd == IntPtr.Zero) return;
            // 窗口已被隐藏（岛体完全不可见）：没必要往一个不参与合成的窗口上压 Z 序。
            if (_islandWindowHidden) return;
            if (Interlocked.Exchange(ref _topmostKeepAliveRunning, 1) == 1) return;

            try
            {
                IntPtr foreground = Win32.GetForegroundWindow();
                if (foreground != IntPtr.Zero && foreground != _hwnd)
                {
                    _ = Win32.GetWindowThreadProcessId(foreground, out uint pid);
                    if (pid == (uint)Environment.ProcessId) return;
                }

                // 已经压在 Z 序最顶就别再 SetWindowPos：每次调用都会让 DWM 重新合成一遍，
                // 而前台是别的程序时这个检查每 5 秒就会跑一次。
                if (Win32.IsTopOfZOrder(_hwnd)) return;

                // 不在最顶不一定是「掉了」：全屏窗口 / 别的 TOPMOST 压在上面是正常状态。
                // 以前每 2 秒硬顶一次，等于每 2 秒逼 DWM 重排一次顶层带；现在压到 15 秒一次。
                long nowMs = Environment.TickCount64;
                if (nowMs - _lastTopmostReassertMs < TopmostMinReassertMs) return;
                _lastTopmostReassertMs = nowMs;

                Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0,
                    Win32.SWP_NOMOVE_NOSIZE | Win32.SWP_NOACTIVATE);
            }
            catch (Exception ex)
            {
                Debug($"置顶保活异常（忽略）: {ex.Message}");
            }
            finally
            {
                Interlocked.Exchange(ref _topmostKeepAliveRunning, 0);
            }
        }

        private void OnAudioWatchTick(object? sender, System.Timers.ElapsedEventArgs e)
        {
            audio.RefreshFromSystem();
            ReclaimIdleMemory();
        }

        private const long IdleReclaimIntervalTicks = TimeSpan.TicksPerMinute * 10;

        // 低于这个私有字节数就不做「压缩 GC」：它会把所有托管线程停住几十到上百毫秒，
        // 而空闲时的定期全量压缩，用户看到的就是「每隔十分钟卡一下」。
        private const long IdleReclaimMinPrivateBytes = 180L * 1024 * 1024;

        private long _lastIdleReclaimTicks;

        private void ReclaimIdleMemory()
        {
            long now = DateTime.UtcNow.Ticks;
            if (now - _lastIdleReclaimTicks < IdleReclaimIntervalTicks) return;
            if (_shuttingDown || _currentToast != null || _isHovered || _media.IsPlaying) return;

            _lastIdleReclaimTicks = now;

            long privateBytes;
            try { using var proc = Process.GetCurrentProcess(); privateBytes = proc.PrivateMemorySize64; }
            catch { return; }

            if (privateBytes < IdleReclaimMinPrivateBytes) return;

            GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
        }

        private static bool _exitStarted;   // 托盘「退出」只走一遍：重复触发不能把收尾跑第二遍

        private static void ExitApplication()
        {
            if (_exitStarted) return;
            _exitStarted = true;

            try
            {
                if (_instanceForExit?._notifyIcon != null)
                {
                    _instanceForExit._notifyIcon.Visible = false;
                    _instanceForExit._notifyIcon.Dispose();
                }
            }
            catch (Exception ex)
            {
                Error("释放托盘图标失败", ex);
            }

            // MSP 节点先下线：撤下 ~/.msp/nodes 里的声明文件，此后不再接对端调用；
            // 不撤的话对端要等 30 秒租约过期才发现我们走了。Stop() 幂等。
            try { MspNotchBridge.Stop(); } catch (Exception ex) { Error("停止 MSP 节点失败", ex); }
            SystemAwareness.Stop();

            try { _instanceForExit?.ShutdownResources(); }
            catch (Exception ex) { Error("释放窗口资源失败", ex); }

            Info("程序退出");
            _instanceForExit?._audioAnalyzer.Dispose(); // 停掉看门狗并释放捕获/COM 订阅
            // 退出路径上补一次，别把释放全推给进程终止。
            try { _instanceForExit?.audio.Dispose(); } catch (Exception ex) { Error("释放系统音量管理器失败", ex); }

            // 收尾做完了，接下来要让进程「自己」结束，绝不能在这里硬杀。
            // 这一句原本是 Environment.Exit(0)，而它跑在托盘菜单的窗口过程里（Execute ← 鼠标消息 ←
            // DispatchMessage），等于在 user32 的栈帧上做 ExitProcess：WM_DESTROY 永远不会来，
            // 注销热键 / 撤销拖放目标 / 停抓屏线程 / MagUninitialize 全部被跳过。进程于是带着一个还在
            // 全屏 BitBlt 的线程、没释放的抓屏后端，以及还握着 SetCapture 的菜单窗口被强杀，
            // Windows 把这判成 fail-fast，每次退出都弹「发生快速异常检测失败……进程立即终止」（0xC0000409）。
            // 改成投一记 WM_CLOSE：窗口正常销毁 → WM_DESTROY 收尾 → PostQuitMessage → Run() 返回
            //   → Main 正常 return，CLR 才会按部就班地关掉 COM、跑终结器、收线程。
            var win = _instanceForExit;
            if (win != null && win._hwnd != IntPtr.Zero)
                Win32.PostMessage(win._hwnd, (uint)Win32.WM_CLOSE, IntPtr.Zero, IntPtr.Zero);
            else
                Win32.PostQuitMessage(0);   // 窗口已经不在了，直接结束消息循环
        }

        private void ShutdownResources()
        {
            _shuttingDown = true;
            _passthroughFrameRequested.Set();

            // 等渲染线程退出后才能释放它读写的 SKSurface 和 DIB。
            bool renderThreadAlive = false;
            try
            {
                var t = _renderThread;
                if (t != null && !t.Join(3000))
                {
                    renderThreadAlive = true;
                    Warn("[渲染线程] 退出前未在 3s 内收尾，跳过 GDI/Skia 缓冲释放（交给进程终止，避免释放仍在使用中的 DIB）");
                }
            }
            catch { }

            if (!renderThreadAlive) _passthroughFrameRequested.Dispose();

            // 后台抓屏线程（NPS-Backdrop）：必须在 Environment.Exit 之前显式停掉。
            // 退出走托盘「退出」时不经过 WM_DESTROY，WM_DESTROY 那条 ShutdownIslandBackdrop 不会跑；
            // 这两条线程不停，Environment.Exit 拆除阶段会把它们从 unsafe 抓屏途中强杀 ⇒ 未处理异常
            // ⇒ Fail Fast，每次退出都弹。这里补一次，与 WM_DESTROY 那次幂等。
            try { ShutdownIslandBackdrop(); }
            catch (Exception ex) { Error("停止背板抓屏线程失败", ex); }

            // 1b) 置顶保活定时器
            try { _topmostTimer?.Dispose(); _topmostTimer = null; } catch { }

            // 2) 系统音量看门狗
            try
            {
                if (_audioWatchTimer != null)
                {
                    _audioWatchTimer.Elapsed -= OnAudioWatchTick;
                    _audioWatchTimer.Stop();
                    _audioWatchTimer.Dispose();
                    _audioWatchTimer = null;
                }
            }
            catch { }

            // 3) 通知轮询
            try
            {
                if (_pollingTimer != null)
                {
                    _pollingTimer.Elapsed -= OnPollingTick;
                    _pollingTimer.Stop();
                    _pollingTimer.Dispose(); // 与上面两个定时器同款收尾：只 Stop 不 Dispose 会留下未释放的定时器资源
                    _pollingTimer = null;
                }
            }
            catch { }

            try
            {
                if (_listener != null)
                {
                    _listener.OnToastDetected -= OnToastDetected;
                    _listener.Dispose();
                    _listener = null;
                }
            }
            catch { }

            // 渲染线程已经退出才允许释放它用过的缓冲（它没退出 = 这些指针还可能在被读/写）
            if (!renderThreadAlive)
            {
                try
                {
                    _renderSurface?.Dispose();
                    _renderSurface = null;
                    if (_memDc != IntPtr.Zero && _oldBitmap != IntPtr.Zero) Win32.SelectObject(_memDc, _oldBitmap);
                    if (_hBitmap != IntPtr.Zero) Win32.DeleteObject(_hBitmap);
                    if (_memDc != IntPtr.Zero) Win32.DeleteDC(_memDc);
                    _hBitmap = _memDc = _oldBitmap = IntPtr.Zero;
                }
                catch { }
            }

            // 7) 托盘图标句柄
            try { _trayIcon?.Dispose(); } catch { }
            _trayIcon = null;

            try { _media.Shutdown(); } catch { }

            try { JsCompat.JsCompatService.Instance.Shutdown(); } catch { }

            try { Plugins.PluginManager.Instance.ShutdownAll(); }
            catch (Exception ex) { Logger.Error("释放插件失败", ex); }
        }

        private static NotchWindow? _instanceForExit;

        private static NotchWindow? _liveInstance;

        /// <summary>
        /// UI 线程的 Dispatcher（窗口还没建时为 null）。
        /// 后台线程（插件更新检查、协议进程广播）要动设置窗必须经它切回去。
        /// </summary>
        public static System.Windows.Threading.Dispatcher? UiDispatcher => _liveInstance?._dispatcher;

        // 抓屏线程发布新背板后用它把渲染线程从等待里立刻叫醒：
        // 不叫的话新背景要白等到下一个刷新周期（60Hz 最多 16.7ms），
        // 而这一项正好是「0ms 档看起来还是不跟手」的主要来源。
        // 6ms 节流：0ms 档背板可能每 2ms 就更新一次，不限制会把渲染线程打成几百 fps。
        private static long _lastBackdropWakeMs;

        internal static void RequestBackdropFrame()
        {
            long now = Environment.TickCount64;
            if (now - _lastBackdropWakeMs < 6) return;
            _lastBackdropWakeMs = now;
            _liveInstance?._passthroughFrameRequested.Set();
        }

        // 这帧要上屏的背板是什么时候交付的（0 = 本帧没有新背板）。
        private long _backdropPublishMs;
        #region 监听
        private async System.Threading.Tasks.Task InitializeListenerAsync()
        {
            var listener = new ToastNotificationListener();
            _listener = listener;
            var (ok, msg) = await listener.InitializeAsync();

            if (_shuttingDown)
            {
                try { listener.Dispose(); } catch { }
                return;
            }

            if (!ok) { Error($"监听失败：{msg}"); return; }
            listener.OnToastDetected += OnToastDetected;
            Info("通知监听已启动");

            _pollingTimer = new Timer(1000) { AutoReset = true };   // 1s 节拍：配合 1s 兜底尽快发现新通知
            _pollingTimer.Elapsed += OnPollingTick;
            _pollingTimer.Start();
        }

        private void OnPollingTick(object? sender, System.Timers.ElapsedEventArgs e) => _ = _listener?.FetchLatestNotificationAsync();

        // ---- 通知轮询看门狗 ----
        private long _watchdogLastCheckTicks;
        private long _watchdogLastWarnTicks;

        /// 只看一件事：轮询还有没有在发起调用。判据用"发起时刻"而不是"取到数据的时刻"——
        private void TickPollingWatchdog()
        {
            long nowTicks = DateTime.UtcNow.Ticks;
            if (nowTicks - _watchdogLastCheckTicks < TimeSpan.TicksPerSecond * 10) return;   // 10s 抽检一次
            _watchdogLastCheckTicks = nowTicks;

            var listener = _listener;
            if (listener == null || !IsToastEnabled) return;   // 通知功能没开：不适用

            long lastAttemptTicks = listener.LastPollAttemptUtcTicks;
            if (lastAttemptTicks == 0) return;                 // 还没跑过第一轮，谈不上停摆

            double silentSeconds = (nowTicks - lastAttemptTicks) / (double)TimeSpan.TicksPerSecond;
            if (silentSeconds < 30) return;

            if (nowTicks - _watchdogLastWarnTicks >= TimeSpan.TicksPerMinute * 5)
            {
                _watchdogLastWarnTicks = nowTicks;
                Warn($"[通知轮询] 看门狗：轮询已 {silentSeconds:F0} 秒没有任何一次触发（定时器疑似停摆），正尝试重启轮询定时器");
            }

            try
            {
                var timer = _pollingTimer;
                if (timer != null) { timer.Stop(); timer.Start(); }
            }
            catch (Exception ex)
            {
                Error("[通知轮询] 看门狗重启轮询定时器失败", ex);
            }
        }

        private static void PlayToastSound()
        {
            try
            {
                if (!IsToastEnabled) return;              // 通知总开关关闭 → 提示音一起静默
                if (!ToastSoundConfig.IsEnabled) return;  // 提示音自己的开关关闭（默认关）

                // 音源有两种可能：磁盘上的文件，或 exe 内嵌资源
                var src = ToastSoundConfig.ResolveCurrentSource();
                if (!src.IsValid) return;

                if (src.Path.Length > 0)
                    ToastSoundPlayer.Enqueue(src.Path, ToastSoundConfig.VolumePercent);
                else
                    ToastSoundPlayer.EnqueueResource(src.ResourceName, ToastSoundConfig.VolumePercent);
            }
            catch (Exception ex)
            {
                Error("[提示音] 投递异常", ex);
            }
        }

        /// <summary>
        /// 插件更新提醒（内置提醒渠道）：在岛上弹一条，点正文去插件市场，点「全部更新」直接开跑。
        /// 线程无关 —— 后台检查线程直接调它，内部投递到 UI 线程。
        /// </summary>
        public static void ShowPluginUpdateReminder(int count, string names)
        {
            var win = _liveInstance;
            if (win == null || count <= 0) return;
            win.ShowPluginUpdateReminderCore(count, names);
        }

        private void ShowPluginUpdateReminderCore(int count, string names)
        {
            if (!_dispatcher.CheckAccess()) { _dispatcher.BeginInvoke(() => ShowPluginUpdateReminderCore(count, names)); return; }
            if (!IsToastEnabled) return;

            var toast = new ToastData
            {
                AppName = "插件更新",
                Title = $"{count} 个插件可更新",
                Body = (string.IsNullOrWhiteSpace(names) ? "点击打开插件市场" : names + " 有新版本"),
                ProcessName = "PluginUpdate",
                NotificationId = (uint)Environment.TickCount,
                Duration = TimeSpan.FromSeconds(10),
                OnClick = () => ConsoleWindow.OpenMarketTab(),
                ActionLabel = "全部更新",
                OnAction = () => ConsoleWindow.StartUpdateAllFromWatcher(),
            };
            ShowLocalToast(toast);
        }

        private void OnToastDetected(ToastData toast)
        {
            if (toast == null) return;
            clicked_info = false;
            if (!_dispatcher.CheckAccess()) { _dispatcher.BeginInvoke(() => OnToastDetected(toast)); return; }

            try { Plugins.PluginDataBridge.PublishNotification(toast); } catch { }

            // 上一条还没展示完就被顶掉：它的私有图标在这里回收，否则要等 GC 兜底
            if (_currentToast != null) ReleaseToastIcons(_currentToast);

            _currentToast = toast;
            _toastEndTime = DateTime.Now.Add(toast.Duration);
            Renderer.ToastActionHovered = false;
            PlayToastSound();
        }

        private void OnPluginReminder(ToastData toast)
        {
            if (toast == null) return;
            if (!_dispatcher.CheckAccess()) { _dispatcher.BeginInvoke(() => OnPluginReminder(toast)); return; }
            if (!IsToastEnabled) return;

            if (_currentToast != null) ReleaseToastIcons(_currentToast);

            _currentToast = toast;
            _toastEndTime = DateTime.Now.Add(toast.Duration);   // 同上：插件提醒可自定义展示时长
            clicked_info = false;
            Renderer.ToastActionHovered = false;
            PlayToastSound();
        }

        // ---- 时间轴插件推荐（网易云 / 酷狗 / 哔哩哔哩）----
        // 这三家的 SMTC 进度经常是 0，时间轴只能靠插件从页面里读。
        // 每次进入「正在播放」提示一次；暂停 / 停止后再播放会再次提示。只有点「拒收」才永久静默。

        private void TickTimelinePluginTip()
        {
            if (!IsToastEnabled || IsTimelinePluginTipDismissed) return;

            string appId = _media.CurrentAppId;
            bool bilibili = MediaController.IsBilibiliAppId(appId);
            bool neteaseKugou = MediaController.IsNeteaseOrKugou(appId);
            bool playing = _media.IsActive && _media.IsPlaying && (bilibili || neteaseKugou);

            // 暂停 / 停止 / 切走：清掉本次播放的记账，下一次再播还能提示。
            if (!playing)
            {
                _timelineTipPlayingAppId = "";
                return;
            }

            if (_currentToast != null) return;   // 已有消息在展示：等它退场，先不记账
            if (string.Equals(_timelineTipPlayingAppId, appId, StringComparison.OrdinalIgnoreCase)) return;

            _timelineTipPlayingAppId = appId;    // 本次播放已处理，避免每帧重复弹
            if (IsTimelinePluginInstalled(bilibili)) return;

            string appName = bilibili ? "哔哩哔哩" : MediaController.NeteaseKugouDisplayName(appId);
            if (appName.Length == 0) return;

            string pluginName = bilibili ? "哔哩哔哩时间轴获取插件" : "网易酷狗时间轴获取插件";
            string marketId = bilibili ? BilibiliPluginMarketId : TimelinePluginMarketId;

            var toast = new ToastData
            {
                AppName = "插件推荐",
                Title = $"检测到使用了{appName}",
                Body = $"为了更好的播放进度匹配，推荐安装「{pluginName}」，点击查看详情",
                ProcessName = "TimelinePluginTip",
                NotificationId = (uint)Environment.TickCount,
                Duration = TimeSpan.FromSeconds(10),
                // 点正文 → 打开插件市场并定位到对应插件的详情弹窗
                OnClick = () => ConsoleWindow.ShowMarketPluginDetail(marketId),
                // 点右侧「拒收」→ 只记偏好，不触发上面的跳转
                ActionLabel = "拒收",
                OnAction = () =>
                {
                    IsTimelinePluginTipDismissed = true;
                    Program.SaveSetting(TimelinePluginTipDismissedKey, 1);
                    Logger.Info("[时间轴插件推荐] 已拒收，之后不再提示");
                },
            };
            ShowLocalToast(toast);
        }

        /// <summary>
        /// 本机是否已有对应的时间轴插件（按插件 id / 名称 / 文件名任一匹配）。
        /// <paramref name="bilibili"/> 区分推荐对象：B 站看 bilibilicdp，网易云 / 酷狗看 mediacdp。
        /// </summary>
        private static bool IsTimelinePluginInstalled(bool bilibili)
        {
            foreach (var e in PluginManager.Instance.Entries)
            {
                string dll = System.IO.Path.GetFileNameWithoutExtension(e.DllPath);

                if (bilibili)
                {
                    if (e.Id.Contains("bilibilicdp", StringComparison.OrdinalIgnoreCase)) return true;
                    if (e.Key.Contains("bilibilicdp", StringComparison.OrdinalIgnoreCase)) return true;
                    if (e.FriendlyName.Contains("哔哩哔哩时间轴", StringComparison.Ordinal)) return true;
                    if (dll.Contains("bilibilicdp", StringComparison.OrdinalIgnoreCase)) return true;
                    continue;
                }

                if (e.Id.Contains("mediacdp", StringComparison.OrdinalIgnoreCase)) return true;
                if (e.Key.Contains("mediacdp", StringComparison.OrdinalIgnoreCase)) return true;
                if (e.FriendlyName.Contains("时间轴获取", StringComparison.Ordinal)) return true;

                if (dll.Contains("mediacdp", StringComparison.OrdinalIgnoreCase)
                    || dll.Contains("media-cdp", StringComparison.OrdinalIgnoreCase)) return true;
            }

            // 插件是分批加载的：媒体先响起来时对应插件可能还没进 Entries，推荐会误弹。
            // 「装过了就不用推荐」按磁盘为准 —— 扫插件目录的 dll 文件名（跳过回收站，那里是已卸载的）。
            try
            {
                string root = PluginManager.Instance.PluginsRoot;
                if (System.IO.Directory.Exists(root))
                {
                    foreach (string path in System.IO.Directory.EnumerateFiles(root, "*.dll", System.IO.SearchOption.AllDirectories))
                    {
                        if (path.Contains("_recycle", StringComparison.OrdinalIgnoreCase)) continue;
                        string name = System.IO.Path.GetFileNameWithoutExtension(path);
                        if (bilibili)
                        {
                            if (name.Contains("bilibilicdp", StringComparison.OrdinalIgnoreCase)) return true;
                        }
                        else if (name.Contains("mediacdp", StringComparison.OrdinalIgnoreCase)
                                 || name.Contains("media-cdp", StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
            }
            catch
            {
                // 目录读不到就维持「没装」：最坏也只是多弹一次推荐，不能影响播放主流程。
            }

            return false;
        }

        /// <summary>宿主自己的提示（不是系统通知 / 插件提醒）：上屏但不转发给插件数据桥。</summary>
        private void ShowLocalToast(ToastData toast)
        {
            if (toast == null) return;
            // Tick 跑在渲染线程：投递到 UI 线程再改 Toast 状态，和系统通知 / 插件提醒走同一把线程约束。
            if (!_dispatcher.CheckAccess()) { _dispatcher.BeginInvoke(() => ShowLocalToast(toast)); return; }
            if (!IsToastEnabled) return;

            if (_currentToast != null) ReleaseToastIcons(_currentToast);

            _currentToast = toast;
            _toastEndTime = DateTime.Now.Add(toast.Duration);
            clicked_info = false;
            Renderer.ToastActionHovered = false;
            PlayToastSound();
        }

        // 通知退场（展示超时 / 被新通知顶替 / 点击回调退场）统一在这回收图标位图：
        // 只 Dispose 这条通知「私有」的就地解码 logo（OwnsCustomIcon）；
        // CustomIcon/Avatar 若来自 ToastIconProvider 共享缓存，位图归缓存管
        //（24 条 FIFO + 逐出保留），这里只断引用 —— 否则会删掉别的通知还在用的图。
        private static void ReleaseToastIcons(ToastData toast)
        {
            SKBitmap? owned;
            lock (toast)
            {
                owned = toast.OwnsCustomIcon ? toast.CustomIcon : null;
                toast.CustomIcon = null;
                toast.Avatar = null;
                toast.OwnsCustomIcon = false;
                toast.IconsReleased = true;
            }
            try { owned?.Dispose(); }
            catch (Exception ex) { Logger.Debug($"[Toast] 私有图标释放失败: {ex.Message}"); }
        }

        private bool HitWakeButton(int mx, int my)
        {
            // 手动隐藏期间没有唤醒按钮可点（Renderer 那边也不画），别凭空留一块热区。
            if (Renderer.IslandHidden || Renderer.FullPassthroughActive) return false;

            float x = Renderer.WakeButtonX;
            float y = 12f * _currentStyleProgress + (_currentHeight - Renderer.WAKE_BTN_SIZE) / 2f;
            return mx >= x && mx <= x + Renderer.WAKE_BTN_SIZE
                   && my >= y && my <= y + Renderer.WAKE_BTN_SIZE;
        }

        #endregion

        public void Run()
        {
            while (Win32.GetMessage(out var msg, IntPtr.Zero, 0, 0) > 0)
            {
                Win32.TranslateMessage(ref msg);
                Win32.DispatchMessage(ref msg);
            }
        }

        private static string GetCurrentExePath()
        {
            try
            {
                using var process = Process.GetCurrentProcess();
                using var module = process.MainModule;
                if (!string.IsNullOrEmpty(module?.FileName)) return module!.FileName;
            }
            catch
            {
                // 拿不到就退回环境变量给的路径（两者都拿不到才算失败）
            }

            return Environment.ProcessPath ?? string.Empty;
        }

        private static string NormalizeRunValue(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
                return string.Empty;

            value = value.Trim();

            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            {
                value = value.Substring(1, value.Length - 2);
            }

            return value.Trim();
        }

        // 开机自启逻辑：普通运行写 HKCU\Run；管理员运行且勾选「提权自启」时改用
        // schtasks /RL HIGHEST 计划任务，并清掉 HKCU\Run，避免两套自启同时存在。
        public static void ToggleAutoStart(bool enable, bool sourceIsTray = false)
        {
            // 防重入锁
            if (_isSyncingState) return;
            _isSyncingState = true;

            try
            {
                bool useElevated = AdminHelper.IsRunningAsAdmin && AdminHelper.ElevatedAutoStartRequested;

                using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true);

                if (enable && useElevated)
                {
                    // 提权自启：建最高权限登录任务，并清掉 HKCU\Run。
                    bool ok = AdminHelper.SetElevatedAutoStart(true);
                    key?.DeleteValue(AppName, false);
                    Info(ok ? "已设置提权开机自启（schtasks /RL HIGHEST）" : "提权开机自启创建失败，已回退普通自启");
                    if (!ok)
                    {
                        string exePath = GetCurrentExePath();
                        if (!string.IsNullOrEmpty(exePath)) key?.SetValue(AppName, $"\"{exePath}\"");
                    }
                }
                else if (enable)
                {
                    // 普通自启：写 HKCU\Run。但已经存在提权任务时不要再写，
                    // 否则登录时两条链路各起一个实例抢单实例互斥量（提权那个可能抢输）。
                    bool taskInCharge = AdminHelper.ElevatedAutoStartRequested
                                        && AdminHelper.IsElevatedAutoStartEnabled();
                    if (taskInCharge)
                    {
                        key?.DeleteValue(AppName, false);
                        Info("开机自启由提权计划任务负责（schtasks）");
                    }
                    else
                    {
                        string exePath = GetCurrentExePath();
                        if (!string.IsNullOrEmpty(exePath))
                        {
                            key?.SetValue(AppName, $"\"{exePath}\"");
                            Info($"已设置开机自启，路径: {exePath}");
                        }
                    }
                    if (AdminHelper.IsRunningAsAdmin && !taskInCharge) AdminHelper.SetElevatedAutoStart(false);
                }
                else
                {
                    // 关自启：两条链路都清掉，确保托盘勾选态跟随真实状态。
                    key?.DeleteValue(AppName, false);
                    if (AdminHelper.IsRunningAsAdmin) AdminHelper.SetElevatedAutoStart(false);
                    else if (AdminHelper.IsElevatedAutoStartEnabled())
                        Logger.Warn("[自启] 计划任务仍在：当前不是管理员，删不掉它，需要以管理员身份运行再关一次");
                    Info("已取消开机自启");
                }
            }
            catch (Exception ex)
            {
                Error("修改开机自启失败", ex);
            }

            // 极速双向同步逻辑
            if (!sourceIsTray)
            {
                // 设置面板改的 → 把自绘托盘菜单的 对齐，
                // 这样下次右键弹出（或菜单正开着）看到的就是真实状态
                TrayMenuWindow.SyncAutoStart(enable);
            }
            else
            {
                ConsoleWindow.UpdateAutoStartState(enable);
            }

            _isSyncingState = false; // 解锁
        }

        /// <summary>切换「提权自启」偏好：写注册表，并在自启已开时按新方式重建；否则只记偏好。</summary>
        public static void SetElevatedAutoStart(bool enable, bool sourceIsTray = false)
        {
            if (AdminHelper.ElevatedAutoStartRequested == enable && !sourceIsTray) return;
            AdminHelper.ElevatedAutoStartRequested = enable;
            Program.SaveSetting("ElevatedAutoStart", enable ? 1 : 0);

            // 自启当前开着 → 立即按新偏好重建，保证「提权」勾选后真实生效。
            if (IsAutoStartEnabled())
                ToggleAutoStart(true, sourceIsTray);
            else if (!sourceIsTray)
                TrayMenuWindow.SyncAutoStart(false);
        }

        public static bool IsAutoStartEnabled()
        {
            // 提权自启走计划任务。但「任务不存在」不等于「没开自启」：
            // 任务创建失败时会回退写 HKCU\Run，所以两条链路任一在跑就都算开着，
            // 否则勾上「管理员提权」会让「开机自启」开关显示成关闭（两个按钮互相打架）。
            // 任务存在与否与当前是不是管理员无关：非管理员运行也要能看出「自启其实开着」。
            if (AdminHelper.ElevatedAutoStartRequested && AdminHelper.IsElevatedAutoStartEnabled())
                return true;

            try
            {
                using var key = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", false);
                string? rawValue = key?.GetValue(AppName) as string;
                string exePath = GetCurrentExePath();
                bool enabled = !string.IsNullOrEmpty(exePath) && string.Equals(NormalizeRunValue(rawValue), exePath, StringComparison.OrdinalIgnoreCase);

                if (!enabled && !string.IsNullOrWhiteSpace(rawValue))
                {
                    try
                    {
                        using var writeKey = Registry.CurrentUser.OpenSubKey(@"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true);
                        writeKey?.DeleteValue(AppName, false);
                    }
                    catch (Exception ex)
                    {
                        Error("清理残留开机自启值失败", ex);
                    }
                }
                return enabled;
            }
            catch
            {
                return false;
            }
        }

        /// <summary>
        /// 启动对账：修「提权偏好开着、自启也开着，但计划任务根本没建出来」这种半残状态
        /// （例如任务被系统/安全软件清掉，或当初创建那一步失败）。管理员运行时调用。
        /// </summary>
        public static void ReconcileAutoStart()
        {
            try
            {
                if (!AdminHelper.IsRunningAsAdmin) return;

                using var key = Registry.CurrentUser.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run", true);
                bool runSet = !string.IsNullOrEmpty(key?.GetValue(AppName) as string);

                if (!AdminHelper.ElevatedAutoStartRequested)
                {
                    // 偏好是「普通自启」：任务若残留就是多余的，删掉免得登录起两个。
                    if (AdminHelper.IsElevatedAutoStartEnabled())
                    {
                        AdminHelper.SetElevatedAutoStart(false);
                        Logger.Info("[自启] 对账：已清理多余的提权任务（当前偏好为普通自启）");
                    }
                    return;
                }

                if (!runSet && !AdminHelper.IsElevatedAutoStartEnabled())
                    return;   // 自启本来就关着，不用管

                if (AdminHelper.IsElevatedAutoStartEnabled())
                {
                    // 任务在，Run 就不该留（登录会起两份）。
                    if (runSet) key?.DeleteValue(AppName, false);
                    Logger.Debug("[自启] 对账：提权任务已存在，Run 项已清理");
                    return;
                }

                bool ok = AdminHelper.SetElevatedAutoStart(true);
                if (ok)
                {
                    key?.DeleteValue(AppName, false);
                    Logger.Info("[自启] 对账：补建提权任务成功，已改由计划任务负责开机自启");
                }
                else
                {
                    Logger.Warn("[自启] 对账：补建提权任务失败，维持 HKCU\\Run（登录后为普通权限）");
                }
            }
            catch (Exception ex)
            {
                Logger.Warn($"[自启] 对账失败：{ex.Message}");
            }
        }

        private unsafe void RenderLoop()
        {
            if (_shuttingDown) return;

            if (System.Threading.Interlocked.Exchange(ref _isRendering, 1) == 1) return;

            try
            {
                // 本帧统一的时间快照。DateTime.Now 每次都要做时区 / 夏令时换算，
                // 稳态下一帧要调三处（toast 过期、启动宽限、启动淡入）—— 取一次就够，
                // 同一帧内用同一个「现在」，三个判定之间也不会互相错开几毫秒。
                DateTime frameNow = DateTime.Now;

                // 它自己的诊断日志也一起哑了，从外部完全看不出原因。
                TickPollingWatchdog();

                // 而下面重建底层显存缓冲的判断恰好依赖这两个值。
                Renderer.RefreshDetailPageState();
                if (Renderer.ConsumeDetailCloseRequest()) PluginManager.Instance.Host.CloseDetailPage();

                // 实时追踪目标尺寸，动态安全重建底层显存画布
                long probeNow = Environment.TickCount64;
                if (probeNow >= _nextDpiProbeMs)
                {
                    _nextDpiProbeMs = probeNow + DpiProbeIntervalMs;
                    _cachedSystemDpi = Win32.GetDpiForSystem();
                }
                if (probeNow >= _nextWindowSizeProbeMs)
                {
                    _nextWindowSizeProbeMs = probeNow + WindowSizeProbeIntervalMs;
                    _cachedWindowWidth = Renderer.WINDOW_WIDTH;
                    _cachedWindowHeight = Renderer.MAX_WINDOW_HEIGHT;
                }
                float currentTargetDpi = (_cachedSystemDpi / 96f) * Renderer.GLOBAL_DPI;
                int targetScaledWidth = (int)(_cachedWindowWidth * currentTargetDpi);
                int targetScaledHeight = (int)(_cachedWindowHeight * currentTargetDpi);

                if (Math.Abs(_dpiScale - currentTargetDpi) > 0.01f || _scaledWidth != targetScaledWidth || _scaledHeight != targetScaledHeight || _needsBufferResize)
                {
                    _dpiScale = currentTargetDpi;
                    _scaledWidth = targetScaledWidth;
                    _scaledHeight = targetScaledHeight;
                    UpdateIslandWidthCap();   // 换缩放档位后逻辑宽度跟着变，上限要重算

                    _renderSurface?.Dispose();
                    if (_memDc != IntPtr.Zero && _oldBitmap != IntPtr.Zero)
                    {
                        Win32.SelectObject(_memDc, _oldBitmap);
                    }
                    Win32.DeleteObject(_hBitmap);
                    Win32.DeleteDC(_memDc);
                    InitRenderBuffer(); // 重新向系统申请足够大尺寸的内存
                    _needsBufferResize = false;
                }

                // 判断当前 Toast 是否处于激活期
                isToastActive = _currentToast != null && frameNow < _toastEndTime;

                // 实时穿透与 0% 透明度智能判定
                if (Renderer.PassthroughModeEnabled)
                {
                    Win32.GetCursorPos(out var pt);
                    bool isOverNotch = IsOverIslandScreenPoint(pt);

                    if (Renderer.FullPassthroughActive
                        || (_isPassthroughAwake && !isOverNotch && (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0))
                        _isPassthroughAwake = false;

                    if (Renderer.FileDragInProgress && (Win32.GetAsyncKeyState(0x01) & 0x8000) == 0)
                        Renderer.FileDragInProgress = false;

                    _passthroughHoverHidden = ShouldHideForPassthrough(isOverNotch);
                    // 分层窗口只有 alpha 为零的像素才会穿透。首帧清空本体，离开时仍可渐显。
                    Renderer.PassthroughAlpha = PassthroughFrameAlpha(Renderer.PassthroughAlpha, _passthroughHoverHidden);
                }
                else
                {
                    Renderer.PassthroughAlpha = 1.0f;
                    _passthroughHoverHidden = false;
                    _isPassthroughAwake = false;
                }
                if (!isToastActive && _currentToast != null)
                {
                    ReleaseToastIcons(_currentToast);
                    _currentToast = null;
                    clicked_info = true;
                    Renderer.ToastActionHovered = false;
                }

                // 系统感知事件：没有 Toast 在展示时取整批上岛，横排展示；复用同一套计时 / 淡出管线。
                if (_currentToast == null && SystemAwareness.HasPending)
                {
                    var batch = SystemAwareness.TakeBatch();
                    if (batch != null && batch.Count > 0)
                    {
                        // 按岛宽上限累加，放不下的退回溢出批，下一轮优先出队（FIFO）。
                        float budget = Renderer.IslandWidthCap;
                        var shown = new List<SystemAwarenessEvent>();
                        var spilled = new List<SystemAwarenessEvent>();
                        float used = 0f;
                        foreach (var ev in batch)
                        {
                            float w = Renderer.GetAwarenessWidth(ev);
                            // 至少保留一条（超窄屏也不会饿死）；其余按预算截断。
                            if (shown.Count > 0 && used + w > budget) spilled.Add(ev);
                            else { shown.Add(ev); used += w; }
                        }
                        if (spilled.Count > 0) SystemAwareness.PushBackOverflow(spilled);

                        var first = shown[0];
                        // 独立 ID 段：避免与 NotificationId=0 的真实通知共用绘制缓存键。
                        _awarenessToastId++;
                        _currentToast = new ToastData
                        {
                            Title = first.Title,
                            Body = first.Detail,
                            AppName = "系统感知",
                            Awareness = first,
                            AwarenessBatch = shown.Count > 1 ? shown : null,
                            NotificationId = 0xF0000000u | _awarenessToastId,
                            Duration = first.Duration
                        };
                        _toastEndTime = DateTime.Now.Add(first.Duration);
                        clicked_info = true;
                        Renderer.ToastActionHovered = false;
                    }
                }

                // 网易云 / 酷狗播放且未装时间轴插件时，推荐一次（已有通知时不抢屏）。
                TickTimelinePluginTip();

                TickPanelCollapse();
                TickRightDoubleClickPending();
                // 媒体 → 实况窗的切换时序（3 秒后在左侧出现，开关关闭 / 媒体结束时收回）。
                MediaLiveWindowController.Tick(_media);

                // 没有待办时只是一次 Count 判断，稳态零开销。
                PluginManager.Instance.Host.DrainPendingWindowClose();

                // 展开态期间才挂原始输入：挂上之后每条鼠标移动都会进一次窗口过程，不展开就别挂。
                SetRawMouseSink(HasAnyExpanded || Renderer.PassthroughModeEnabled);

                if (!_media.IsDragging
                    && (HasAnyExpanded || _suppressOutsideCollapse))
                {
                    // ① 事件侧已经确认「岛外按下了左键」（WM_INPUT 登记，见 OnRawMouseInput）。
                    //    渲染线程这一帧是不是刚好跑起来都无所谓，事件不会丢。
                    bool eventOutsidePress = _outsideLeftPressPending;
                    _outsideLeftPressPending = false;

                    // ② 逐帧采样：仍然留着兜底（原始输入注册失败、或被别的程序顶掉时靠它）。
                    bool leftDown = (Win32.GetAsyncKeyState(0x01) & 0x8000) != 0;

                    if (_suppressOutsideCollapse && !leftDown) _suppressOutsideCollapse = false;

                    Win32.GetCursorPos(out var expPt);
                    bool isOverIsland = IsOverIslandScreenPoint(expPt) || IsOverLiveWindowScreenPoint(expPt);

                    if (!isOverIsland && !_suppressOutsideCollapse
                        && (eventOutsidePress || leftDown) && !Renderer.HasActiveDetailPage)
                    {
                        Logger.Debug($"[展开态] 岛外左键 → 收起"
                            + $"（来源={(eventOutsidePress ? "原始输入" : "逐帧采样")}）");
                        CollapseAllExpanded();
                    }
                }
                else
                {
                    // 没有展开态就别留残值：否则下一次展开会被上一次的按下沿当场收掉。
                    _outsideLeftPressPending = false;
                }

                InStartupGrace = (frameNow - _appStartTime).TotalSeconds < StartupGraceSeconds;

                TickFullscreenProbe();
                SyncSilentPresentation();
                // 登记表一变（插件首次声明 / 撤销重要信息）就重算一次气泡门控，见 SyncSilentGatesOnReport。
                SyncSilentGatesOnReport();

                // 三项都在它内部合成，所以这里不再重复写。
                // 手动隐藏（交互设置页的全局快捷键）与自动隐藏共用同一条退场动画，
                // 区别是它不看设置里的三个开关，按下就必须藏。
                //
                // 静默模式是个例外：它不用「上下滑出」，而是从岛体中心放大 / 缩回中心（见 TickSilentScale）。
                // 消息提醒期间岛必须在屏上（silentHiding 置假），但它照样走「中心放大」这段动画。
                bool silentHide = SilentMode.ShouldHideIsland;
                bool silentHiding = silentHide && !isToastActive;   // 消息期间岛必须在屏上
                // toast 也走「中心放大」这一套（用户定稿）：不再瞬间满尺寸 ——
                // 放大 / 缩小的时长、缓动、过冲与静默模式下岛的出现 / 消失完全同一组参数。
                TickSilentScale(silentHiding);

                // 静默模式「缩没了」之后才允许滑出屏幕：那只是收尾（避免空窗口挡住鼠标），不是动画本体。
                bool silentSlidOut = silentHiding && Renderer.SilentScale < 0.02f;

                bool shouldHide = (Renderer.IslandHidden || CanAutoHideNow || silentSlidOut)
                    && !_media.IsDragging && !HasAnyExpanded && !isToastActive;

                float currentTopY = 12f * _currentStyleProgress;
                float settledHeight = Math.Min(_currentHeight, _targetHeight);

                // 唤醒按钮（与穿透睡眠态同一颗）。
                bool slideOutHide = Renderer.IslandBaseY <= 0.5f;
                float slideOutY = -((settledHeight + currentTopY - 4) * _dpiScale);

                float expectedTargetY;
                if (Renderer.SilentActive)
                {
                    // 静默模式：窗口**永远钉在顶部**，动画只有「缩向中心」这一种 —— 不滑出、不上移。
                    // 缩到 0 之后靠 WS_EX_TRANSPARENT 让窗口不吃鼠标（见下面的 SetClickThrough），
                    // 而不是把窗口挪出屏幕：那正是「还会看到上移」的来源。
                    expectedTargetY = 0f;
                }
                else
                {
                    expectedTargetY = shouldHide && slideOutHide ? slideOutY : 0f;
                }
                _silentWindowSlidOut = silentSlidOut;

                // 完全缩没 = 屏幕上什么都看不到 → 让整个窗口鼠标穿透，不挡下层程序。
                // ⚠️ SetWindowLongPtr 会同步发 WM_STYLECHANGED 给窗口线程，渲染线程直接调会和
                //    UI 线程的 Render()（持 _renderLock）撞成死锁 —— 所以只置意愿 + PostMessage。
                bool silentInvisible = Renderer.SilentActive && silentHiding && Renderer.SilentScale < 0.02f
                                       && !LiveWindowHost.HasVisibleBubble;
                Renderer.WantSilentClickThrough = silentInvisible;
                bool clickThrough = silentInvisible || Renderer.FullPassthroughActive;
                if (clickThrough != _requestedClickThrough)
                {
                    _requestedClickThrough = clickThrough;
                    if (_hwnd != IntPtr.Zero)
                        Win32.PostMessage(_hwnd, WM_APPLY_CLICK_THROUGH, IntPtr.Zero, IntPtr.Zero);
                }

                if (Math.Abs(expectedTargetY - _targetY) > 0.1f)
            {
                _startY = _currentY;
                _targetY = expectedTargetY;
                _yAnimStartTs = Stopwatch.GetTimestamp();
                _isYAnimating = true;
            }

            if (_isYAnimating)
            {
                double elapsedY = (Stopwatch.GetTimestamp() - _yAnimStartTs) / (double)Stopwatch.Frequency;

                if (elapsedY >= SpringDurationSeconds)
                {
                    _isYAnimating = false;
                    _currentY = _targetY;
                }
                else
                {
                    _currentY = (float)(_startY + (_targetY - _startY) * SpringEase(elapsedY));
                }
            }

            // 「滑出屏幕」隐藏时，窗口实际停在目标屏上边缘之外。单屏时这块在屏幕外，
            // 但多屏、且目标屏上方还有一块屏时，整块岛会画在上面那块屏的底部 ——
            // 就是用户反馈的「双屏时收缩到 2 屏底下」。这里先判定「已经完全滑出目标屏」，
            // 再确认那块区域是否真的被别的显示器接住；只有会被看见时才隐藏窗口。
            // 单屏不隐藏：保持原来「留 4px 唤醒条」的行为，避免把唤回路径一起改掉。
            bool slidOutOfTarget = shouldHide && slideOutHide && _currentY <= slideOutY + 2f;
            bool slidOutVisibleElsewhere = false;
            if (slidOutOfTarget)
            {
                int winTop = _cachedMonitorY + (int)_currentY;
                int winLeft = LayoutLeftX;
                int aboveH = _cachedMonitorY - winTop;
                if (aboveH > 0)
                {
                    var above = new System.Drawing.Rectangle(winLeft, winTop, _scaledWidth, aboveH);
                    foreach (var s in System.Windows.Forms.Screen.AllScreens)
                    {
                        if (s.Bounds.IntersectsWith(above)) { slidOutVisibleElsewhere = true; break; }
                    }
                }
            }

                float targetFullHide = shouldHide && !slideOutHide ? 0f : 1f;
                // 显隐一律走缓动（不跟动画档位）：瞬跳会让「全透明帧已上屏」和「窗口隐藏」
                // 挤在同一帧里完成，与全屏自动隐藏的滑出/隐身时序抢跑 —— 用户实测的
                // 「进全屏后岛体卡住、退出全屏才恢复」就是这个时序错位。
                Renderer.FullHideAlpha += (targetFullHide - Renderer.FullHideAlpha) * 0.18f;
                if (Renderer.FullHideAlpha < 0.01f) Renderer.FullHideAlpha = 0f;
                if (Renderer.FullHideAlpha > 0.99f) Renderer.FullHideAlpha = 1f;

                // 二维 (X轴宽度与Y轴高度) 弹簧动画逻辑
                // 媒体已交给左侧实况窗时，主岛按「没有媒体」处理：不重复显示、宽度退回普通内容。
                bool currentActive = _media.IsActive && !Renderer.SuppressMediaInIsland;

                int currentDisplayState = isToastActive ? 3 : (currentActive ? (Renderer.IsMediaExpanded ? 2 : 1) : 0);
                long stateNowTs = Stopwatch.GetTimestamp();
                long stateNowMs = Environment.TickCount64;

                // 原始变化计数（含抖动）：每秒最多一行，用来区分「状态源在抖」与「叠化计时坏了」
                if (currentDisplayState != _lastDisplayState) _rawFlipCount++;
                if (_rawFlipCount > 0 && stateNowMs - _stateStatMs >= 1000)
                {
                    _stateStatMs = stateNowMs;
                    Logger.Warn($"[状态] 近 1s 状态变化 {_rawFlipCount} 次"
                        + $"（当前={currentDisplayState} 已确认={_lastDisplayState}"
                        + $" · 媒体激活={currentActive} 面板展开={Renderer.IsMediaExpanded} 通知={isToastActive}）");
                    _rawFlipCount = 0;
                }

                if (currentDisplayState != _lastDisplayState)
                {
                    _lastDisplayState = currentDisplayState;
                    // ⚠️ 状态源抖动（toast 边界、媒体 IsActive 在两次 SMTC 采样之间跳变）会把
                    //    _stateChangedAtTs 反复刷成「现在」，于是 300ms 淡入永远从 0 重来 ——
                    //    内容整块停在全透明，而布局宽度、命中区照常发布，观感就是
                    //    「岛的位置有空壳、点得到，但什么都不显示」。
                    //    距上次切换还不足一个淡入周期时保留旧计时器，让 alpha 接着往上走。
                    double sinceLastSwitchMs = (stateNowTs - _stateChangedAtTs) * 1000.0 / Stopwatch.Frequency;
                    if (sinceLastSwitchMs >= 300.0) _stateChangedAtTs = stateNowTs;
                }
                double sinceSwitchMs = (stateNowTs - _stateChangedAtTs) * 1000.0 / Stopwatch.Frequency;
                // 状态切换始终叠化 300ms：性能档曾经的「直接显示」会让新内容在一帧内顶掉旧内容，
                // 与媒体元数据的更新节奏错开时就是肉眼可见的跳帧。
                float transitionAlpha = (float)Math.Clamp(sinceSwitchMs / 300.0, 0, 1);

                // 叠化进度起不来 = 内容整块全透明（布局与命中不受影响，看着就是「宽度在、什么都不显示」）。
                if (transitionAlpha < 0.031f && stateNowMs - _alphaZeroLogMs >= 2000)
                {
                    _alphaZeroLogMs = stateNowMs;
                    Logger.Warn($"[状态] 叠化进度只有 {transitionAlpha:F3}"
                        + $"（距上次切换 {sinceSwitchMs:F1}ms，状态={currentDisplayState}，"
                        + $"媒体激活={currentActive} 面板展开={Renderer.IsMediaExpanded} 通知={isToastActive}）");
                }

                float detailW = 0f, detailH = 0f;
                bool detailOpen = !isToastActive && Renderer.TryGetDetailPageSize(out detailW, out detailH);

                float nativeWidth = currentActive
                    ? (Renderer.IsMediaExpanded ? Renderer.MEDIA_EXPANDED_WIDTH : Renderer.MEDIA_WIDTH)
                    : Renderer.STANDBY_WIDTH;
                if (currentActive && !Renderer.IsMediaExpanded && !Renderer.CompositeModeEnabled)
                {
                    float textWidth = (!string.IsNullOrEmpty(_media.CurrentLyric) && MediaController.IsLyricsEnabled)
                        ? Renderer.MeasureCurrentLyricWidth(_media.CurrentLyric)
                        : (string.IsNullOrEmpty(_media.Artist)
                            ? Renderer.MeasureCurrentLyricWidth(_media.Title)
                            : Renderer.MeasureCurrentLyricWidth(_media.Artist) + Renderer.MeasureCurrentLyricWidth(_media.Title) + 15f); // 15f 为 " - " 符号的预估宽度补偿

                    if (Renderer.IsTranslationLineVisible(_media))
                        textWidth = Math.Max(textWidth, Renderer.MeasureLyricTranslationWidth(_media.CurrentLyricTranslation));

                    // （表现为「多出来的插件在灵动岛上就直接不显示」、
                    nativeWidth = Math.Max(nativeWidth, textWidth + 115f);
                }
                nativeWidth = Math.Min(nativeWidth, Renderer.IslandWidthCap); // 岛体总长上限（默认 1920，窄屏按工作区收窄）

                // 待机态与媒体内联态最右侧都常驻一格电量：岛宽必须把这一格算进去，
                // 否则日期 / 歌词 / 播放按钮会被挤到电量底下。展开面板与组合模式自己排版，不加。
                if (Renderer.BatteryVisible
                    && !Renderer.IsMediaExpanded
                    && !Renderer.CompositeModeEnabled
                    && (currentActive || Renderer.StandbyDisplayMode == 0))
                {
                    float batW = Renderer.BatteryBlockWidth;
                    if (batW > 0f) nativeWidth += batW + Renderer.BatteryLeadGap;
                }

                // 插件贴上去只会把面板和岛体一起撑宽，见下面的分支。
                bool mediaPanel = currentActive && Renderer.IsMediaExpanded;

                float pluginReserve = 0f;
                if (mediaPanel)
                {
                    Renderer.SetPluginRowBudget(0f);
                }
                else if (Renderer.CompositeModeEnabled)
                {
                    Renderer.SetPluginRowBudget(Renderer.IslandWidthCap - Renderer.GetCompositeNativeWidth(_media));
                }
                else if (!isToastActive && !detailOpen)
                {
                    Renderer.SetPluginRowBudget(Renderer.IslandWidthCap - nativeWidth);
                    pluginReserve = Renderer.GetPluginRowReserve();
                }
                else
                {
                    Renderer.SetPluginRowBudget(0f);
                }

                float expectedTargetWidth;
                float expectedTargetHeight;
                if (detailOpen)
                {
                    expectedTargetWidth = detailW;
                    expectedTargetHeight = detailH;
                }
                else if (isToastActive)
                {
                    bool isAwareness = _currentToast?.Awareness != null;
                    expectedTargetWidth = isAwareness
                        ? Renderer.GetAwarenessToastWidth(_currentToast!)
                        : Renderer.GetToastAutoWidth(_currentToast);
                    // 感知条是单行紧凑内容，用自己的高度口径，不跟随可调的 TOAST_HEIGHT。
                    expectedTargetHeight = isAwareness
                        ? Renderer.AWARENESS_HEIGHT
                        : Renderer.TOAST_HEIGHT;
                }
                else if (Renderer.SilentActive)
                {
                    if (mediaPanel)
                    {
                        // 静默模式下右键把媒体展开：尺寸必须切到普通展开态那一套，
                        // 否则布局还在按折叠行算宽高，媒体面板会被裁成一条窄胶囊。
                        expectedTargetWidth = nativeWidth;   // = MEDIA_EXPANDED_WIDTH
                        expectedTargetHeight = Renderer.GetExpandedHeight(_media);
                    }
                    else
                    {
                        // 静默模式：内容 = 媒体（在播时上岛）+ 静默插件清单，宽度按实际内容量。
                        // 组合模式按勾选算的 GetCompositeWidth 可能不含媒体项 —— 媒体会被裁成一条窄胶囊。
                        // 宽度口径必须与 DrawSilentContent 一致（MeasureSilentContentWidth），+32 = 左右各 16px 边距。
                        float silentTotal = Renderer.MeasureSilentContentWidth(_media, out _);
                        expectedTargetWidth = Math.Max(60f, silentTotal + 32f);
                        expectedTargetHeight = Renderer.MEDIA_HEIGHT;
                    }
                }
                else
                {
                    expectedTargetWidth = Renderer.CompositeModeEnabled && !mediaPanel
                        ? Renderer.GetCompositeWidth(_media)
                        : nativeWidth + pluginReserve;

                    expectedTargetHeight = currentActive && Renderer.IsMediaExpanded
                        ? Renderer.GetExpandedHeight(_media)
                        : Renderer.MEDIA_HEIGHT;
                }

                // 现在预留一律用未缩放值，边界只跟着岛体边缘平滑移动。

                // 形态(刘海/灵动岛) 弹簧物理插值引擎
                float expectedStyleTarget = Renderer.NotchStyle;
                if (Math.Abs(expectedStyleTarget - _targetStyleProgress) > 0.001f)
                {
                    _startStyleProgress = _currentStyleProgress;
                    _targetStyleProgress = expectedStyleTarget;
                    _styleAnimStartTs = Stopwatch.GetTimestamp();
                    _isStyleAnimating = true;
                }

                if (_isStyleAnimating)
                {
                    double elapsedS = (Stopwatch.GetTimestamp() - _styleAnimStartTs) / (double)Stopwatch.Frequency;

                    if (elapsedS >= SpringDurationSeconds)
                    {
                        _isStyleAnimating = false;
                        _currentStyleProgress = _targetStyleProgress;
                    }
                    else
                    {
                        _currentStyleProgress = (float)(_startStyleProgress + (_targetStyleProgress - _startStyleProgress) * SpringEase(elapsedS));
                    }
                }

                if (Math.Abs(expectedTargetWidth - _targetWidth) > 0.1f || Math.Abs(expectedTargetHeight - _targetHeight) > 0.1f)
            {
                _startWidth = _currentWidth;
                _targetWidth = expectedTargetWidth;

                _startHeight = _currentHeight;
                _targetHeight = expectedTargetHeight;

                _animStartTs = Stopwatch.GetTimestamp();
                _isAnimating = true;
            }

            if (_isAnimating)
            {
                double elapsed = (Stopwatch.GetTimestamp() - _animStartTs) / (double)Stopwatch.Frequency;

                    if (elapsed >= SpringDurationSeconds)
                    {
                        _isAnimating = false;
                        _currentWidth = _targetWidth;
                        _currentHeight = _targetHeight;
                    }
                    else
                    {
                        double spring = SpringEase(elapsed);

                    _currentWidth = (float)(_startWidth + (_targetWidth - _startWidth) * spring);
                    _currentHeight = (float)(_startHeight + (_targetHeight - _startHeight) * spring);
                }
            }

            // 供 MediaLiveWindowController 判断「岛体是不是已经收完」：实况窗气泡要等这一步。
            IslandResizeAnimating = _isAnimating;

            // ---- 3. 其它效果 (淡入/音频柱) ----
            double uptime = (frameNow - _appStartTime).TotalSeconds;
            float startupProgress = 1f;
            if (uptime < 0.6)
            {
                double t = uptime / 0.6;
                double invT = 1.0 - t;
                startupProgress = (float)(1.0 - (invT * invT * invT));
            }

            bool useSoloSpectrum = _media.TryGetSoloSpectrum(out float[] soloBands) && soloBands.Length >= 12;
            if (_wasUsingSoloSpectrum && !useSoloSpectrum)
                _audioAnalyzer.EnsureCaptureAlive(); // LyricServer 频谱刚结束，让它立即复核本地采集
            _wasUsingSoloSpectrum = useSoloSpectrum;

            int bandCount = Renderer.SpectrumBandCount;
            float[] targetBars = useSoloSpectrum
                ? MapSoloSpectrum(soloBands, bandCount)
                : MapLocalSpectrum(_audioAnalyzer.GetBars(), bandCount);
            float sensitivity = Renderer.SpectrumSensitivityFactor;
            float threshold = Renderer.SpectrumThresholdNorm;
            float decay = Renderer.SpectrumDecayFactor;
            for (int i = 0; i < AudioAnalyzer.MaxBands; i++)
            {
                float target = 0f;
                if (i < bandCount)
                {
                    float scaled = targetBars[i] * sensitivity;
                    if (threshold > 0.001f)
                        scaled = scaled <= threshold ? 0f : (scaled - threshold) / (1f - threshold);
                    target = Math.Clamp(scaled, 0f, 1f);
                }

                if (target > _currentBars[i])
                {
                    _currentBars[i] += (target - _currentBars[i]) * 0.75f;
                }
                else
                {
                    _currentBars[i] += (target - _currentBars[i]) * decay;
                }
            }

            // 完全透明后保留 500ms 渲染缓冲，再跳过不可见帧。
            bool frameInvisible = Renderer.PassthroughAlpha <= 0.001f && Renderer.FullHideAlpha <= 0.001f;
            if (frameInvisible)
            {
                long nowInvisible = Environment.TickCount64;
                if (_invisibleSinceMs == 0) _invisibleSinceMs = nowInvisible;
                if (_invisibleFrameUploaded && nowInvisible - _invisibleSinceMs >= 500)
                {
                    // 抓屏线程也一起停：不可见时没必要每 160~250ms 回读一次屏幕。
                    if (!_invisibleCaptureStopped)
                    {
                        _invisibleCaptureStopped = true;
                        IslandBackdrop.SetTarget(0, 0, 0, 0);
                        IslandBackdrop.ClearMask();
                    }
                    // 最后一帧全透明已经提交上屏，窗口本身也没必要留着：
                    // 全宽顶层分层窗口即使像素全透明，DWM 仍要为它保留合成表面并参与每次合成。
                    SetIslandWindowHidden(true);
                    return;
                }
            }
            else
            {
                _invisibleSinceMs = 0;
                _invisibleFrameUploaded = false;
                _invisibleCaptureStopped = false;
            }

            // 岛体已经完全滑出目标屏：窗口要是还留着，多屏环境下就会在上方那块屏的底部
            // 露出整块岛（用户反馈的双屏问题）。先隐藏再返回 —— 这一帧本来也无内容可画。
            if (slidOutOfTarget)
            {
                // 只有「上面还有屏接住它」时才需要隐藏；单屏保持原来的 4px 唤醒条行为。
                if (slidOutVisibleElsewhere)
                    SetIslandWindowHidden(true, allowWhenSlidOut: true);
                return;
            }

            // 要回到屏上了：先显示，再走本帧的绘制/上传。
            if (_islandWindowHidden) SetIslandWindowHidden(false);

            // ---- 4. 渲染调用更新 ----
            long tFrameStart = Environment.TickCount64;
            long tLyricDone = tFrameStart, tDrawDone = tFrameStart;

            var canvas = _renderSurface?.Canvas;
            if (canvas == null)
            {
                // GDI/DIB 或 SKSurface 创建失败（驱动 TDR / DWM 重置后常见）：限频重试，
                RetryInitRenderBuffer();
                return;
            }
            // 不再在这里清画布：Renderer.Draw 进入后第一件事就是 Clear。
            // 同一帧清两遍等于对 2000×265（150% 下 3000×398）的画布多抹 2~4MB 内存。

            // 亚克力背板：与胶囊同口径抓一次（几何没变就什么都不做），本帧绘制直接用
            SyncIslandBackdrop();

            // 实况窗要「不出屏」：窗口比屏幕宽，content x=0 可能落在屏幕外，把可见范围喂给宿主。
            float viewLeft = (_scaledWidth - _cachedMonitorWidth) / 2f / _dpiScale;
            LiveWindowHost.SetViewport(viewLeft, viewLeft + _cachedMonitorWidth / _dpiScale);

            // 存档矩阵状态，避免缩放无限叠加。
            // 关键是「回滚到基线」而不是「Restore 一次」：Draw 内部有多级 save（图层 / 裁切 / 平移），
            // 其中任何一级被插件多弹一次，单次 Restore 就会把这次的 Scale 留在画布上，下一帧再叠一遍，
            // 几帧之后岛内所有内容都画到窗口外 —— 观感就是「岛还在，里面什么都不显示」。
            int saveBase = canvas.SaveCount;
            canvas.Save();
            try
            {
                // 让底层 C++ 引擎接管坐标放大
                canvas.Scale(_dpiScale);

                _media.UpdateLyrics(); // 更新歌词
                tLyricDone = Environment.TickCount64;

                Renderer.Draw(canvas, _media, _isHovered && !_isOverLiveWindow, _currentWidth, _currentHeight, startupProgress, _currentBars, _currentToast, _currentStyleProgress, transitionAlpha);
                tDrawDone = Environment.TickCount64;

                // NPS_RUST_DUMP=1：整幅画布转储（2s 节流）；=2：300ms 高频档，抓展开过渡的瞬时状态。
                string dumpMode = Environment.GetEnvironmentVariable("NPS_RUST_DUMP") ?? "";
                int dumpIntervalMs = dumpMode == "1" ? 2000 : dumpMode == "2" ? 300 : int.MaxValue;
                if (dumpIntervalMs != int.MaxValue
                    && Environment.TickCount64 - _canvasDumpMs >= dumpIntervalMs)
                {
                    _canvasDumpMs = Environment.TickCount64;
                    var peek = _renderSurface?.PeekPixels();
                    if (peek != null)
                    {
                        var pi = peek.Info;
                        using var bmp = new SKBitmap(pi);
                        peek.ReadPixels(bmp.Info, bmp.GetPixels(), bmp.RowBytes, 0, 0);
                        using var img = SKImage.FromBitmap(bmp);
                        using var data = img.Encode(SKEncodedImageFormat.Png, 100);
                        string dir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                        using var fs = System.IO.File.Create(System.IO.Path.Combine(dir, "NotchPeninsula", "rust_canvas.png"));
                        data.SaveTo(fs);
                    }
                }
            }
            finally
            {
                // 正常情况栈深应只剩这次 canvas.Save()；不等就说明有 save/restore 没配对（宿主或插件），
                // 留一行证据，然后无条件回卷 —— 谁的错都不能把画布状态带进下一帧。
                int nowDepth = canvas.SaveCount;
                if (nowDepth != saveBase + 1)
                {
                    long tDepth = Environment.TickCount64;
                    if (tDepth - _canvasDepthLogMs >= 2000)
                    {
                        _canvasDepthLogMs = tDepth;
                        Logger.Warn($"[渲染] 画布栈深度异常：期望 {saveBase + 1}，实际 {nowDepth}"
                            + "（Draw 内部有 save/restore 未配对，已强制回卷）");
                    }
                }
                try { canvas.RestoreToCount(saveBase); } catch { }
            }

            // 完全隐藏且动画已停 → 整帧都是全透明的，画了也白画，更别提那次
            // UpdateLayeredWindow 还要往 DWM 传一整张画布（540×450 约 1MB，60fps 就是 58MB/s）。
            // ⚠️ 只在 FullHideAlpha 落到 0 且滑出动画结束时才跳过：这两个条件都意味着
            //    「这一帧和上一帧一样、且屏幕上什么都看不见」，恢复时它会重新 >0，上屏自然继续。
            // 这几类帧的像素必然在变（动画 / 叠化 / 启动淡入 / 悬停展开），
            // 拿过去比一整张画布（1.8~4MB 逐字节）纯属白读 —— 直接提交，
            // 把「像素没变就别传」那项优化留给真正可能静止的帧。
            // 感知条动画图标逐帧变化：必须直接提交，否则会被 CanSkipUpload 的像素比较判为静止而跳过。
            bool awarenessAnimating = _currentToast?.Awareness != null && isToastActive;
            bool visiblyMoving = _isAnimating || _isYAnimating || _isStyleAnimating
                                 || startupProgress < 1f || transitionAlpha < 1f
                                 || awarenessAnimating;

            if (Renderer.FullHideAlpha > 0f || _isYAnimating) UpdateWindow(visiblyMoving);
            else HideNativeBackdrop();
            // 量化「背板可用 → 上屏」：这一项大说明瓶颈在渲染排程而不是抓屏。
            if (_backdropPublishMs > 0)
            {
                IslandBackdrop.NoteShownOnScreen(_backdropPublishMs);
                _backdropPublishMs = 0;
            }
            // 不可见帧只需要这一帧全透明底；之后整帧跳过（见 3.5）。
            _invisibleFrameUploaded = frameInvisible;

            // 只有「岛体真的卡住了」才会出现这一行，平时完全静音。
            long tFrameEnd = Environment.TickCount64;
            long frameMs = tFrameEnd - tFrameStart;
            if (frameMs >= FrameStallLogMs && tFrameEnd - _lastStallLogTick >= 1000)
            {
                _lastStallLogTick = tFrameEnd;
                Warn($"[渲染卡顿] 单帧 {frameMs}ms —— 歌词/采样 {tLyricDone - tFrameStart}ms"
                    + $" · 绘制 {tDrawDone - tLyricDone}ms · 提交 {tFrameEnd - tDrawDone}ms");
            }
            }
            finally
            {
                // 渲染安全结束，释放标记，允许下一帧进入
                System.Threading.Interlocked.Exchange(ref _isRendering, 0);
            }
        }

        private const long FrameStallLogMs = 120;

        private long _lastStallLogTick;

        // 写入后当帧立即被消费，不存在跨线程/跨帧共享。
        private float[] MapSoloSpectrum(float[] bands, int bandCount)
        {
            if (bandCount == 4)
            {
                _spectrumBars[0] = Math.Max(bands[0], Math.Max(bands[1], bands[2]));
                _spectrumBars[1] = Math.Max(bands[3], Math.Max(bands[4], bands[5]));
                _spectrumBars[2] = Math.Max(bands[6], Math.Max(bands[7], bands[8]));
                _spectrumBars[3] = Math.Max(bands[9], Math.Max(bands[10], bands[11]));
            }
            else if (bandCount == 6)
            {
                for (int i = 0; i < 6; i++)
                    _spectrumBars[i] = Math.Max(bands[i * 2], bands[i * 2 + 1]);
            }
            else
            {
                _spectrumBars[0] = Math.Max(bands[0], bands[1]);
                _spectrumBars[1] = Math.Max(bands[2], Math.Max(bands[3], bands[4]));
                _spectrumBars[2] = Math.Max(bands[5], bands[6]);
                _spectrumBars[3] = Math.Max(bands[7], Math.Max(bands[8], bands[9]));
                _spectrumBars[4] = Math.Max(bands[10], bands[11]);
            }
            return _spectrumBars;
        }

        private float[] MapLocalSpectrum(float[] raw, int bandCount)
        {
            if (bandCount == 6)
            {
                for (int i = 0; i < 6; i++) _spectrumBars[i] = raw[i];
            }
            else if (bandCount == 4)
            {
                _spectrumBars[0] = raw[0];
                _spectrumBars[1] = Math.Max(raw[1], raw[2]);
                _spectrumBars[2] = Math.Max(raw[3], raw[4]);
                _spectrumBars[3] = raw[5];
            }
            else
            {
                _spectrumBars[0] = raw[0];
                _spectrumBars[1] = raw[1];
                _spectrumBars[2] = Math.Max(raw[2], raw[3]);
                _spectrumBars[3] = raw[4];
                _spectrumBars[4] = raw[5];
            }
            return _spectrumBars;
        }

        /// <summary>
        /// 岛体窗口左上角在屏幕上的 X：目标屏水平居中，加上 Temp_IslandDx 的位移。
        /// 位移项供截图编排把岛摆到指定像素，未设置时为 0，等同居中。
        /// 窗口位置与 UpdateLayeredWindow 的目标点必须用同一个值，否则输入命中区与画面错位。
        /// </summary>
        private int LayoutLeftX
            => _cachedMonitorX + (_cachedMonitorWidth - _scaledWidth) / 2 + _tempIslandDx;

        /// <summary>截图编排用的整窗纵向位移，0 表示贴在目标屏顶边。</summary>
        private static readonly int _tempIslandDy = ReadTempIslandOffset("Temp_IslandDy");

        private static readonly int _tempIslandDx = ReadTempIslandOffset("Temp_IslandDx");

        private static int ReadTempIslandOffset(string name)
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"SOFTWARE\NotchPeninsula");
                return key?.GetValue(name) is int v ? v : 0;
            }
            catch { return 0; }
        }

        /// <param name="likelyChanged">
        /// 本帧画面确定在变（动画 / 叠化 / 悬停）时为 true：跳过整画布逐字节比较直接提交。
        /// 传错只会多传一次，不会少传 —— 静态帧仍然走比较，行为与原来一致。
        /// </param>
        private void UpdateWindow(bool likelyChanged = false)
        {
            if (_hwnd == IntPtr.Zero || _memDc == IntPtr.Zero || _pBits == IntPtr.Zero) return;

            var ptSrc = new Win32.POINT(0, 0);
            var ptDst = new Win32.POINT { x = 0, y = 0 };

            if (NeedsMonitorRefresh()) UpdateMonitorBounds();
            ptDst.x = LayoutLeftX;
            ptDst.y = _cachedMonitorY + (int)(Renderer.IslandBaseY * _dpiScale) + (int)_currentY + _tempIslandDy;

            var size = new Win32.SIZE(_scaledWidth, _scaledHeight);

            PresentNativeBackdrop(ptDst.x, ptDst.y);

            // 像素与窗口位置都没变就不提交：UpdateLayeredWindow 每次都会整张上传（没有脏矩形），
            // 静止画面下这是纯浪费。2s 强制重推一次，DWM 被重置/切换后能自愈。
            if (!likelyChanged && CanSkipUpload(ptDst.x, ptDst.y, _scaledWidth, _scaledHeight)) return;

            IntPtr screenDc = Win32.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return;

            // 从取到 DC 到归还之间不许有裸异常路径：
            try
            {
                var blend = new Win32.BLENDFUNCTION
                {
                    BlendOp = Win32.AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = Win32.AC_SRC_ALPHA
                };

                // 直接提交已经画好的 _memDc
                // 与抓屏线程的 affinity 切换互斥：两件事同时落到 DWM 会让它重建捕获版本时
                // 撞掉这一帧（屏幕上岛体闪一下）。临界区只有这一次 API 调用，抓屏线程最多等这么久。
                bool shown;
                lock (Renderer.CaptureAffinityLock)
                    shown = Win32.UpdateLayeredWindow(_hwnd, screenDc, ref ptDst, ref size, _memDc, ref ptSrc, 0, ref blend, Win32.ULW_ALPHA);
                if (!shown)
                {
                    long nowFail = Environment.TickCount64;
                    if (nowFail - _lastUploadWarnMs >= 5000)
                    {
                        _lastUploadWarnMs = nowFail;
                        Warn($"[渲染] UpdateLayeredWindow 失败（错误码={Marshal.GetLastWin32Error()}），下一帧重试");
                    }
                    return;   // 失败时不动基准图，保证下一帧一定重试
                }

                SaveUploadBaseline(ptDst.x, ptDst.y, _scaledWidth, _scaledHeight);
            }
            finally
            {
                Win32.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        /// <summary>
        /// 岛体彻底不可见时把窗口真正隐藏 / 恢复时再请出来。
        /// 只做「意图 + 异步投递」：真正的 ShowWindow 由窗口所属线程执行（见 Win32.ShowWindowAsync）。
        /// </summary>
        /// <param name="allowWhenSlidOut">
        /// 岛体刚滑出目标屏时也允许隐藏：此时画布还没被标成全透明（island 只是移到了屏幕上方），
        /// 不能等 <see cref="_invisibleFrameUploaded"/>。
        /// </param>
        private void SetIslandWindowHidden(bool hide, bool allowWhenSlidOut = false)
        {
            if (_hwnd == IntPtr.Zero || hide == _islandWindowHidden) return;

            if (hide)
            {
                // 必须确认全透明的那一帧已经提交上屏，否则隐藏后会留下最后一帧的残影。
                // 滑出场景例外：整块岛已经在屏幕上方，没有需要擦掉的残影。
                if (!allowWhenSlidOut && !_invisibleFrameUploaded) return;
                _islandWindowHidden = true;
                // 隐藏期间不会再上传也不需要帧比对：放掉整幅基线缓冲（3~5MB），恢复时自然重传一帧
                _uploadBaseline = null;
                _uploadBaseW = _uploadBaseH = 0;
                Win32.ShowWindowAsync(_hwnd, Win32.SW_HIDE);
                Debug("[窗口] 岛体完全不可见 → 隐藏窗口（退出 DWM 合成）");
            }
            else
            {
                _islandWindowHidden = false;
                Win32.ShowWindowAsync(_hwnd, Win32.SW_SHOWNOACTIVATE);
                // 隐藏过的顶层窗口再显示时可能落到别的 TOPMOST 窗口下面，补一次置顶。
                Win32.SetWindowPos(_hwnd, Win32.HWND_TOPMOST, 0, 0, 0, 0,
                    Win32.SWP_NOMOVE | Win32.SWP_NOSIZE | Win32.SWP_NOACTIVATE | Win32.SWP_ASYNCWINDOWPOS);
                Debug("[窗口] 岛体恢复可见 → 显示窗口");
            }
        }

        /// <summary>本帧像素与窗口位置都和上次提交的一致 → 跳过这次整表上传。</summary>
        private unsafe bool CanSkipUpload(int x, int y, int w, int h)
        {
            var baseline = _uploadBaseline;
            if (baseline == null || _uploadBaseW != w || _uploadBaseH != h
                || _uploadBaseX != x || _uploadBaseY != y) return false;
            if (Environment.TickCount64 - _uploadBaseTick >= UploadKeepAliveMs) return false;
            int bytes = w * h * 4;
            if (baseline.Length != bytes || _pBits == IntPtr.Zero) return false;
            fixed (byte* bp = baseline)
            {
                return new ReadOnlySpan<byte>((void*)_pBits, bytes)
                    .SequenceEqual(new ReadOnlySpan<byte>(bp, bytes));
            }
        }

        /// <summary>记下这一帧真正提交出去的像素，供下一帧比较。</summary>
        private unsafe void SaveUploadBaseline(int x, int y, int w, int h)
        {
            int bytes = w * h * 4;
            if (bytes <= 0 || _pBits == IntPtr.Zero) return;
            if (_uploadBaseline == null || _uploadBaseline.Length != bytes) _uploadBaseline = new byte[bytes];
            fixed (byte* bp = _uploadBaseline)
            {
                Buffer.MemoryCopy((void*)_pBits, bp, bytes, bytes);
            }
            _uploadBaseW = w;
            _uploadBaseH = h;
            _uploadBaseX = x;
            _uploadBaseY = y;
            _uploadBaseTick = Environment.TickCount64;
        }

        private void InvalidateUploadBaseline() => _uploadBaseline = null;

        private void RaiseWindowClicked(int x, int y, string? hitTarget = null)
        {
            WindowClicked?.Invoke(this, new WindowClickEventArgs
            {
                X = x,
                Y = y,
                IsLeftButton = true,
                HitTarget = hitTarget
            });
        }

        internal void NotifyDragExit()
        {
            if (IsCursorOverIslandNow())
            {
                CancelPanelCollapse();
                return;
            }

            RequestPanelCollapse();

            // 到这里刻意不去动 _isHovered，原因很关键：
            // 悬停标志交给系统消息自己维护，这里只负责面板折叠时序。

            _isTrackingMouse = false;
        }

        private bool ShouldHideForPassthrough(bool isOverIsland)
            => isOverIsland && !_isPassthroughAwake && _currentY >= -5f && !isToastActive
                && !Renderer.FileDragInProgress && !HasAnyExpanded;

        private static float PassthroughFrameAlpha(float alpha, bool hidden)
        {
            if (hidden) return 0f;
            float restoredAlpha = alpha + (1f - alpha) * 0.18f;
            return restoredAlpha > 0.99f ? 1f : restoredAlpha;
        }

        private void NotifyPassthroughPointerChanged()
        {
            if (!Renderer.PassthroughModeEnabled || _shuttingDown || !Win32.GetCursorPos(out var point)) return;
            bool hidden = ShouldHideForPassthrough(IsOverIslandScreenPoint(point));
            if (hidden == _passthroughHoverHidden) return;

            _passthroughHoverHidden = hidden;
            _passthroughFrameRequested.Set();
        }

        private bool IsCursorOverIslandNow()
        {
            return Win32.GetCursorPos(out var pt) && IsOverIslandScreenPoint(pt);
        }

        /// <summary>
        /// 屏幕坐标是否落在岛体（当前可见的胶囊）矩形内。
        /// 穿透判定、展开态「岛外点击」判定、拖放收尾三处用的是同一套换算，别再各抄一份。
        /// </summary>
        private bool IsOverIslandScreenPoint(Win32.POINT pt)
        {
            float left = (Renderer.WINDOW_WIDTH - _currentWidth) / 2f;
            float topY = 12f * _currentStyleProgress;

            float x = (pt.x - _cachedMonitorX - (_cachedMonitorWidth - _scaledWidth) / 2) / _dpiScale;
            float y = (pt.y - _cachedMonitorY - Renderer.IslandBaseY * _dpiScale - _currentY) / _dpiScale;

            return x >= left && x <= left + _currentWidth && y >= topY && y <= topY + _currentHeight;
        }

        /// <summary>
        /// 屏幕坐标是否落在实况窗（气泡 / 展开面板）上。坐标系与 <see cref="IsOverIslandScreenPoint"/>
        /// 的区别：实况窗几何用的是「含 topY 的画布坐标」，转换时不能再减 topY。
        /// </summary>
        private bool IsOverLiveWindowScreenPoint(Win32.POINT pt)
        {
            float x = (pt.x - _cachedMonitorX - (_cachedMonitorWidth - _scaledWidth) / 2) / _dpiScale;
            float y = (pt.y - _cachedMonitorY - Renderer.IslandBaseY * _dpiScale - _currentY) / _dpiScale;
            return LiveWindowHost.HitAny(x, y);
        }

        /// <summary>
        /// 在有展开态或开启穿透时接收原始鼠标输入，使岛外点击和穿透悬停都能及时响应。
        /// </summary>
        private void SetRawMouseSink(bool on)
        {
            if (_rawMouseSinkOn == on || _hwnd == IntPtr.Zero || _rawMouseSinkUnavailable) return;
            _rawMouseSinkOn = on;

            var dev = new Win32.RAWINPUTDEVICE
            {
                usUsagePage = 1,   // Generic Desktop Controls
                usUsage = 2,       // Mouse
                dwFlags = on ? Win32.RIDEV_INPUTSINK : Win32.RIDEV_REMOVE,
                hwndTarget = on ? _hwnd : IntPtr.Zero
            };

            if (Win32.RegisterRawInputDevices(new[] { dev }, 1, (uint)Marshal.SizeOf<Win32.RAWINPUTDEVICE>()))
                return;

            // 注册不上（极罕见）就认了：保持当前状态别再每帧重试，逐帧采样那条路还在。
            _rawMouseSinkUnavailable = true;
            Logger.Warn($"[岛外点击] 原始鼠标输入{(on ? "注册" : "注销")}失败"
                + $"（错误码 {Marshal.GetLastWin32Error()}），退回逐帧采样");
        }

        /// <summary>
        /// 原始输入里筛出「岛体之外按下了左键」，登记一个待消费的标记。
        /// 判据与逐帧采样完全一致，区别只在于触发时机：这里是按下那一刻，不是下一帧。
        /// 真正收面板的动作仍然交给渲染线程那一帧做，免得两边同时改宽度动画的状态。
        /// </summary>
        private void OnRawMouseInput(IntPtr lParam)
        {
            NotifyPassthroughPointerChanged();
            if (!HasAnyExpanded || _suppressOutsideCollapse || _media.IsDragging) return;

            uint size = (uint)Marshal.SizeOf<Win32.RAWINPUTMOUSE>();
            if (Win32.GetRawInputData(lParam, Win32.RID_INPUT, out var raw, ref size,
                    (uint)Marshal.SizeOf<Win32.RAWINPUTHEADER>()) != size) return;

            if (raw.header.dwType != Win32.RIM_TYPEMOUSE) return;
            if ((raw.mouse.usButtonFlags & Win32.RI_MOUSE_LEFT_BUTTON_DOWN) == 0) return;

            if (!Win32.GetCursorPos(out var pt) || IsOverIslandScreenPoint(pt) || IsOverLiveWindowScreenPoint(pt)) return;

            _outsideLeftPressPending = true;
        }

        private void SetupIslandDropTarget()
        {
            try
            {
                if (!Win32.EnsureOleInitialized())
                {
                    Logger.Warn("[NotchWindow] OLE 不可用，详情页拖放已禁用");
                    return;
                }

                var target = new IslandDropTarget(this);
                int hr = Win32.RegisterDragDrop(_hwnd, target);
                if (hr != 0)
                {
                    Logger.Warn($"[NotchWindow] 岛体 RegisterDragDrop 失败：0x{hr:X8}，详情页拖放已禁用");
                    return;
                }

                _islandDropTarget = target;
                Logger.Info("[NotchWindow] 岛体拖放目标已就绪（详情页可接收拖入 / 发起拖出）");
            }
            catch (Exception ex)
            {
                Logger.Error("[NotchWindow] 岛体拖放登记异常", ex);
            }
        }

        private void RevokeIslandDropTarget()
        {
            if (_islandDropTarget == null) return;
            _islandDropTarget = null;
            try { Win32.RevokeDragDrop(_hwnd); } catch { /* 窗口已销毁 */ }
        }

        internal bool TryScreenToIslandLogical(Win32.POINT screenPt, out float x, out float y)
        {
            x = y = 0f;
            if (Renderer.FullPassthroughActive || _hwnd == IntPtr.Zero || _dpiScale <= 0f) return false;

            var p = new Win32.POINT(screenPt.x, screenPt.y);
            if (!Win32.ScreenToClient(_hwnd, ref p)) return false;

            x = p.x / _dpiScale;
            y = p.y / _dpiScale - 12f * _currentStyleProgress;
            return true;
        }

        internal void KeepAliveForDrop()
        {
            _isHovered = true;
            CancelPanelCollapse();
        }

        public static bool StartFileDragOnIsland(IReadOnlyList<string> paths, bool allowMove = false)
        {
            var hwnd = InstanceHandle;
            if (hwnd == IntPtr.Zero || paths == null || paths.Count == 0) return false;

            var valid = new List<string>(paths.Count);
            foreach (var p in paths)
            {
                if (string.IsNullOrWhiteSpace(p)) continue;
                try
                {
                    if (System.IO.File.Exists(p) || System.IO.Directory.Exists(p)) valid.Add(p);
                }
                catch { /* 路径含非法字符等，跳过这一条即可 */ }
            }
            if (valid.Count == 0) return false;

            if (!Win32.EnsureOleInitialized()) return false;

            DragOutState.Enter(hwnd);   // 标记「从岛体发起」，免得刚拖出去就被岛体自己接回来
            try
            {
                var data = new System.Windows.Forms.DataObject();
                data.SetData(System.Windows.Forms.DataFormats.FileDrop, valid.ToArray());

                uint allowed = allowMove
                    ? Win32.DROPEFFECT_COPY | Win32.DROPEFFECT_MOVE
                    : Win32.DROPEFFECT_COPY;

                int hr = Win32.DoDragDrop(data, new FileDropSource(), allowed, out uint effect);
                return hr == 0 /* S_OK */ && effect != 0;
            }
            catch (Exception ex)
            {
                Logger.Error("[NotchWindow] 岛体发起拖出失败", ex);
                return false;
            }
            finally
            {
                DragOutState.Exit();

                // 这里补一次真实判定把它掰回来。
                _liveInstance?.NotifyDragExit();
            }
        }

        private IntPtr WndProcSafe(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                return WndProc(hwnd, msg, wParam, lParam);
            }
            catch (Exception ex)
            {
                Logger.Error($"窗口过程处理消息 0x{msg:X4} 时异常，已忽略", ex);
                return IntPtr.Zero;
            }
        }

        private IntPtr WndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            // 插件更新提醒的协议动作（Toast 按钮 / nps:// 唤起）：第二个进程广播过来，这里接手。
            if (PluginUpdateWatcher.IsActionMessage(msg))
            {
                PluginUpdateWatcher.HandleAction(Win32.Low32(wParam));
                return IntPtr.Zero;
            }

            switch (msg)
            {
                case Win32.WM_HOTKEY:
                    MediaHotkeys.Handle(Win32.Low32(wParam));
                    IslandHotkey.Handle(Win32.Low32(wParam));
                    SilentHotkey.Handle(Win32.Low32(wParam));
                    return (IntPtr)0;

                case Win32.WM_DESTROY:
                    MediaHotkeys.Detach();
                    IslandHotkey.Detach();
                    SilentHotkey.Detach();
                    SetRawMouseSink(false);     // 窗口要没了，原始输入先摘掉
                    RevokeIslandDropTarget();
                    LiveWindowHost.Reset();     // 实况窗引用一并摘掉，别再回调解载中的插件
                    // 通知渲染线程停止向正在销毁的窗口提交帧。
                    _shuttingDown = true;
                    ShutdownIslandBackdrop();   // 停掉后台抓屏线程并释放它自己的 GDI 资源
                    Win32.PostQuitMessage(0);   // 走正常退出：让 GetMessage 返回 0，Run() 收尾后 Main 返回
                    break;

                case Win32.WM_INPUT:
                    // 原始鼠标输入：登记穿透悬停切换或岛外左键按下。
                    // 必须继续走到 DefWindowProc —— 系统要靠它做每次原始输入的收尾清理。
                    OnRawMouseInput(lParam);
                    break;

                case Win32.WM_ACTIVATE:
                    // 岛体丢了前台 = 用户点到别的窗口上去了（全屏游戏里「点回游戏」就是这一条）。
                    // 这是事件驱动的，跟渲染帧率无关，所以它才是「点一下别处就收起来」的主路径；
                    // 逐帧采样和 WM_INPUT 都只是兜底（岛体本来就没在前台时它们才用得上）。
                    if ((Win32.Low32(wParam) & 0xFFFF) == Win32.WA_INACTIVE
                        && HasAnyExpanded && !_media.IsDragging)
                    {
                        Logger.Debug("[展开态] 岛体失焦 → 收起（点到了别的窗口）");
                        CollapseAllExpanded();
                    }
                    break;

                case Win32.WM_DISPLAYCHANGE:
                    // 显示器拔插 / 分辨率变化：作废缓存的显示器矩形，
                    // 下一帧 UpdateWindow 会重算并顺手夹紧越界的目标下标。
                    _cachedMonitorIndex = -1;
                    // 拓扑刚变化时，抓屏线程手里还拿着上一轮的桌面坐标：先整体作废，
                    // 别把旧矩形喂给 BitBlt。上传基准也一起作废（窗口位置会变）。
                    InvalidateUploadBaseline();
                    IslandBackdrop.SetTarget(0, 0, 0, 0);
                    IslandBackdrop.Expire();
                    break;

                case Win32.WM_SETCURSOR:
                    if ((short)(Win32.Low32(lParam) & 0xffff) == Win32.HTCLIENT)
                    {
                        Win32.SetCursor(_isCursorOverIcon ? _hCursorHand : _hCursorArrow);
                        return (IntPtr)1;
                    }
                    break;

                case Win32.WM_MOUSEWHEEL:
                    {
                        // 详情页里的画布列表（岛仔的票券 / 课程表）要能滚：滚轮消息只有悬停在本窗口时
                        // 才会来（Windows 10 起「滚动非活动窗口」默认开启），所以这里直接按命中矩形转发。
                        if (!Renderer.HasActiveDetailPage) break;
                        if (!Win32.GetCursorPos(out var wheelPt)) break;
                        if (!Win32.ScreenToClient(hwnd, ref wheelPt)) break;

                        int wheelDelta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                        if (wheelDelta == 0) break;

                        float wheelX = wheelPt.x / _dpiScale;
                        float wheelY = wheelPt.y / _dpiScale - 12f * _currentStyleProgress;
                        if (Renderer.DispatchDetailPageWheel(wheelDelta, wheelX, wheelY)) return IntPtr.Zero;
                        break;
                    }

                case Win32.WM_MOUSEMOVE:
                    {
                        NotifyPassthroughPointerChanged();
                        TrackIslandMouse(hwnd);

                        // 统一提炼坐标，大括号隔离作用域，彻底告别编译报错
                        int mx = (int)((short)(Win32.Low32(lParam) & 0xFFFF) / _dpiScale);
                        int my = (int)((short)((Win32.Low32(lParam) >> 16) & 0xFFFF) / _dpiScale);

                        // 实况窗是主岛之外的独立层：先吃悬停，避免气泡 / 展开面板把岛内媒体高亮带出来。
                        LiveWindowHost.SetMouse(mx, my);
                        if (LiveWindowHost.HasOpenPanel && LiveWindowHost.HitPanel(mx, my))
                        {
                            _isOverLiveWindow = true;
                            Renderer.UpdatePluginMouse(-1f, -1f);
                            LiveWindowHost.DispatchPanelMouseMove(mx, my);
                            CancelLivePanelCollapse();
                            SetIslandCursor(true);
                            break;
                        }
                        if (LiveWindowHost.HitBubble(mx, my, out _))
                        {
                            _isOverLiveWindow = true;
                            Renderer.UpdatePluginMouse(-1f, -1f);
                            CancelLivePanelCollapse();
                            SetIslandCursor(true);
                            break;
                        }
                        _isOverLiveWindow = false;
                        if (LiveWindowHost.HasOpenPanel) RequestLivePanelCollapse();

                        // 记录鼠标逻辑坐标，供插件组件的悬停判定使用
                        Renderer.UpdatePluginMouse(mx, my);
                        float hitTopY = 12f * _currentStyleProgress;

                        if (Renderer.HasActiveDetailPage) Renderer.DispatchDetailPageMouseMove(mx, my - hitTopY);

                        if ((Renderer.PassthroughModeEnabled && !_isPassthroughAwake) || Renderer.FullHideAlpha < 0.99f)
                        {
                            if (HitWakeButton(mx, my))
                            {
                                SetIslandCursor(true);
                                break; // 击中唤醒按钮，直接切小手并短路
                            }
                            else
                            {
                                SetIslandCursor(false);
                                break; // 处于睡眠态时，绝对阻断底层媒体控制器的幽灵 Hover
                            }
                        }

                        if (Renderer.HasActiveDetailPage)
                        {
                            SetIslandCursor(false);
                            break;
                        }

                        if (_media.IsDragging)
                        {
                            _media.DragTo(Renderer.TimelineRatio(mx));
                            SetIslandCursor(true);
                            break;
                        }

                        if (_isHovered && _currentToast != null)
                        {
                            // 右侧操作按钮（「拒收」）单独判定：画与点用的是同一份几何。
                            float toastRight = (Renderer.WINDOW_WIDTH + _currentWidth) / 2f;
                            Renderer.ToastActionHovered = !string.IsNullOrEmpty(_currentToast.ActionLabel)
                                && Renderer.GetToastActionRect(toastRight, Renderer.TOAST_HEIGHT).Contains(mx, my - hitTopY);
                            SetIslandCursor(true);
                        }
                        else if (_isHovered && _media.IsActive && _currentToast == null)
                        {
                            if (Renderer.IsMediaExpanded)
                            {
                                // 只有面板真的画着时才判按钮：展开动画 / 被实况窗接管期间没有可见控件。
                                int hoveredBtn = Renderer.IsMediaPanelShowing(_media)
                                    ? Renderer.HitExpandedButton(mx, my - hitTopY, _currentHeight)
                                    : -1;
                                Renderer.HoveredExpandedButton = hoveredBtn;
                                SetIslandCursor(hoveredBtn != -1
                                    || (Renderer.IsMediaPanelShowing(_media) && Renderer.HitTimeline(mx, my - hitTopY)));
                            }
                            else
                            {
                                if (Renderer.MediaExpandByLeftClick)
                                {
                                    // 媒体模块整块就是「点下去会展开」的热区 → 给小手。
                                    SetIslandCursor(Renderer.HitMediaZone(mx)
                                        && my >= hitTopY && my <= hitTopY + _currentHeight);
                                }
                                else if (Renderer.MediaExpandByRightClick)
                                {
                                    // 两种口径在这里保持一致。
                                    SetIslandCursor(false);
                                }
                                else
                                {
                                    float right = Renderer.GetMediaRight(Renderer.WINDOW_WIDTH, _currentWidth, _currentToast != null);
                                    SetIslandCursor(Renderer.MediaInlineControlsShown
                                        && Renderer.HitInlineButton(mx, my - hitTopY, right, _currentHeight) != -1);
                                }
                            }
                        }
                        else
                        {
                            SetIslandCursor(false);
                            Renderer.ToastActionHovered = false;
                        }
                        break;
                    }

                case Win32.WM_LBUTTONUP:
                    _suppressOutsideCollapse = false;
                    {
                        int ux = (int)((short)(Win32.Low32(lParam) & 0xFFFF) / _dpiScale);
                        int uy = (int)((short)((Win32.Low32(lParam) >> 16) & 0xFFFF) / _dpiScale);
                        if (LiveWindowHost.HasOpenPanel && LiveWindowHost.HitPanel(ux, uy))
                        {
                            LiveWindowHost.DispatchPanelMouseUp(ux, uy);
                            return (IntPtr)0;
                        }
                    }
                    // 免得被下面媒体拖动分支的 return 漏掉。
                    if (Renderer.HasActiveDetailPage)
                    {
                        int ux = (int)((short)(Win32.Low32(lParam) & 0xFFFF) / _dpiScale);
                        int uy = (int)((short)((Win32.Low32(lParam) >> 16) & 0xFFFF) / _dpiScale);
                        Renderer.DispatchDetailPageMouseUp(ux, uy - 12f * _currentStyleProgress);
                    }
                    if (_media.IsDragging)
                    {
                        _media.EndDrag();
                        Win32.ReleaseCapture();
                        if (!_isHovered) RequestPanelCollapse();
                        return (IntPtr)0;
                    }
                    break;

                case Win32.WM_MOUSELEAVE:
                    {
                        NotifyPassthroughPointerChanged();
                        _isTrackingMouse = false;
                        _isHovered = false;
                        _isCursorOverIcon = false;
                        _isOverLiveWindow = false;
                        LiveWindowHost.SetMouse(-1f, -1f);
                        LiveWindowHost.DispatchPanelMouseLeave();
                        if (LiveWindowHost.HasOpenPanel) RequestLivePanelCollapse();
                        Renderer.ToastActionHovered = false;
                        Renderer.HoveredExpandedButton = -1;
                        // 鼠标离开灵动岛，清空插件组件悬停状态
                        Renderer.UpdatePluginMouse(-1f, -1f);
                        if (_media.IsDragging)
                        {
                            if ((Win32.GetAsyncKeyState(0x01) & 0x8000) != 0) break;
                            _media.EndDrag();
                            Win32.ReleaseCapture();
                        }
                        if (Renderer.HasActiveDetailPage) Renderer.DispatchDetailPageMouseLeave();

                        // 所以这里判定等价于「鼠标真的离开了灵动岛」，不用轮询。
                        RequestPanelCollapse();
                        break;
                    }

                case Win32.WM_DEVICECHANGE:
                    // 设备树变了（拔 / 插 / 就绪态翻转）：让感知采样立刻重查一次。
                    // 挂在轮询上会漏 —— 用户拔完一两秒就插回去，两次采样都看不到「不在」的中间态。
                    if (Win32.Low32(wParam) == Win32.DBT_DEVNODES_CHANGED
                        || Win32.Low32(wParam) == 0x8000)   // DBT_DEVICEARRIVAL
                    {
                        SystemAwareness.RequestDeviceRescan();
                        // 电量也跟着重扫：插上一只鼠标就该马上看到它的电量，不用等 45s 周期。
                        DeviceBattery.RequestRefresh();
                    }
                    break;

                case WM_APPLY_CLICK_THROUGH:
                    {
                        bool want = Renderer.WantSilentClickThrough || Renderer.FullPassthroughActive;
                        if (want != _windowClickThrough)
                        {
                            // 成功才记下状态：SetClickThrough 失败时保持旧值，下一次意愿变化
                            // 还会再试一遍。先赋值的话失败就永久不同步了（窗口实际没穿透，
                            // 标志却说已经穿透），鼠标会在「看不见的岛」上继续被吃掉。
                            if (Win32.SetClickThrough(_hwnd, want))
                            {
                                _windowClickThrough = want;
                                Logger.Info($"[灵动岛] 窗口鼠标穿透 = {want}");
                            }
                        }
                        return (IntPtr)0;
                    }

                case Win32.WM_LBUTTONDBLCLK:
                    {
                        Renderer.LastUserInputMs = Environment.TickCount;
                        // → 跳回正在放媒体的那个应用。
                        // 一次干净的双击直接跳转。
                        // · 展开态：封面那一格双击 → 跳转。
                        int dx = (int)((short)(Win32.Low32(lParam) & 0xFFFF) / _dpiScale);
                        int dy = (int)((short)((Win32.Low32(lParam) >> 16) & 0xFFFF) / _dpiScale);

                        if ((Renderer.PassthroughModeEnabled && !_isPassthroughAwake) || Renderer.FullHideAlpha < 0.99f) break;

                        // 实况窗展开的详情页是主岛之外的独立浮动面板：双击落在它上面就交给面板页自己处理，
                        // 并且无论页面用不用都要消费掉 —— 否则会继续落到下面「双击空白切换待机模式」的分支
                        //（面板画在岛体下方，IsBlankAt 会把它当成岛内空白）。
                        if (LiveWindowHost.ContainsPanelPoint(dx, dy))
                        {
                            LiveWindowHost.DispatchPanelDoubleClick(false, dx, dy);
                            return (IntPtr)0;
                        }

                        // 气泡本体同样画在岛体之外，IsBlankAt 会把它算成岛内空白：
                        // 双击气泡（不是详情面板）必须在这里消费掉，不能触发待机模式切换。
                        if (LiveWindowHost.HitBubble(dx, dy, out _)) return (IntPtr)0;

                        // 它主动声明要双击，语义比宿主的内置手势更明确）。
                        {
                            float dblTopY = 12f * _currentStyleProgress;
                            if (_isHovered && _currentToast == null)
                            {
                                if (Renderer.HasActiveDetailPage)
                                {
                                    if (Renderer.DispatchDetailPageDoubleClick(false, dx, dy - dblTopY)) return (IntPtr)0;
                                }
                                else if (Renderer.DispatchPluginDoubleClick(false, dx, dy - dblTopY))
                                {
                                    return (IntPtr)0;
                                }
                            }
                        }

                        bool launchEnabled = MediaController.IsAppLaunchEnabled;
                        bool onCover = Renderer.HitMediaLaunchZone(dx, dy);

                        Logger.Info($"媒体跳转[诊断]：双击 ({dx},{dy}) 开关={launchEnabled} 悬停={_isHovered} "
                            + $"媒体激活={_media.IsActive} 通知={_currentToast != null} "
                            + $"详情页={Renderer.HasActiveDetailPage} 面板={Renderer.IsMediaPanelShowing(_media)} "
                            + $"命中封面={onCover}");

                        if (launchEnabled && _isHovered && _media.IsActive
                            && _currentToast == null
                            && !Renderer.HasActiveDetailPage
                            && onCover)
                        {
                            _media.OpenCurrentApp();
                            return (IntPtr)0; // 消费掉：别再让第二下点到底下的播放按钮上
                        }

                        if (Renderer.StandbyToggleByDoubleClick && !Renderer.SilentActive && _isHovered
                            && _currentToast == null
                            && !Renderer.HasActiveDetailPage)
                        {
                            // 进入 / 退出的命中区：
                            //   · 非待机态：双击空白进入；
                            bool onBlank = Renderer.IsBlankAt(dx, dy, _currentHeight);
                            bool hitsToggleZone = Renderer.StandbyModeOnly
                                && string.Equals(Renderer.StandbySceneKey, Plugins.BuiltinWidgets.Media, StringComparison.OrdinalIgnoreCase)
                                ? Renderer.HitMediaZone(dx) || onBlank
                                : onBlank;

                            if (hitsToggleZone)
                            {
                                // 待机 ↔ 普通（静默模式在上面已排除，双击切换对它无意义）。
                                // DisplayMode 才是唯一真源：只写旧键的话重启会读回旧的 DisplayMode。
                                var next = Renderer.StandbyModeOnly
                                    ? IslandDisplayMode.Regular
                                    : IslandDisplayMode.Standby;
                                Renderer.DisplayMode = next;
                                Program.SaveSetting("DisplayMode", (int)next);
                                Program.SaveSetting("StandbyActive", next == IslandDisplayMode.Standby ? 1 : 0);
                                Logger.Info($"[待机模式] {(next == IslandDisplayMode.Standby ? "进入" : "退出")}"
                                    + $"（双击 {dx},{dy}，场景={(Renderer.StandbySceneKey.Length == 0 ? "空白" : Renderer.StandbySceneKey)}）");
                                return (IntPtr)0;
                            }
                        }
                        break;
                    }

                case Win32.WM_LBUTTONDOWN:
                    {
                        Renderer.LastUserInputMs = Environment.TickCount;
                        // Windows can deliver the first click before WM_MOUSEMOVE,
                        // particularly when the animated HWND moves under a still pointer.
                        TrackIslandMouse(hwnd);
                        int cx = (int)((short)(Win32.Low32(lParam) & 0xFFFF) / _dpiScale);
                        int cy = (int)((short)((Win32.Low32(lParam) >> 16) & 0xFFFF) / _dpiScale);
                        float hitTopY = 12f * _currentStyleProgress;

                        // 实况窗独立层优先：展开面板吃自己的点击。
                        if (LiveWindowHost.HasOpenPanel && LiveWindowHost.HitPanel(cx, cy))
                        {
                            LiveWindowHost.DispatchPanelMouseDown(cx, cy);
                            LiveWindowHost.DispatchPanelClick(cx, cy);
                            return (IntPtr)0;
                        }
                        // 气泡左键 = 和右键同一个展开入口：展开/收起详情面板由宿主统一处理，
                        // 插件不用再实现「展开按钮 / OnExpand」这类东西。
                        if (LiveWindowHost.HitBubble(cx, cy, out var liveClickId) && liveClickId != null)
                        {
                            LiveWindowHost.TogglePanel(liveClickId);
                            CancelLivePanelCollapse();
                            return (IntPtr)0;
                        }

                        // 完美对齐渲染中心点，精准拦截唤醒点击
                        if (Renderer.PassthroughModeEnabled && !_isPassthroughAwake && HitWakeButton(cx, cy))
                        {
                            _isPassthroughAwake = true;
                            if (_currentY < -5f)
                            {
                                _isManuallyExpanded = true;
                                _suppressOutsideCollapse = true;
                            }
                            return (IntPtr)0;
                        }

                        if (Renderer.FullHideAlpha < 0.99f && HitWakeButton(cx, cy))
                        {
                            _isManuallyExpanded = true;
                            return (IntPtr)0;
                        }

                        RaiseWindowClicked(cx, cy, "main-window");

                        // 「点击已隐藏的岛体把它唤回来」。
                        // 此时点击不该被当成「唤醒」而莫名锁上手动展开），
                        // 会导致那两种模式下「藏得下去、点不回来」。
                        if (CanAutoHideNow && _currentY < -5f)
                        {
                            _isManuallyExpanded = true;
                            _suppressOutsideCollapse = true;
                            return (IntPtr)0;
                        }

                        // 系统感知事件条纯展示：点它不该触发插件 / 媒体等的点击逻辑。
                        if (_isHovered && _currentToast?.Awareness != null
                            && cy >= hitTopY && cy <= hitTopY + Renderer.TOAST_HEIGHT)
                            return (IntPtr)0;

                        if (_isHovered && _currentToast != null
                            && cy >= hitTopY && cy <= hitTopY + Renderer.TOAST_HEIGHT)
                        {
                            var toast = _currentToast;
                            float toastRight = (Renderer.WINDOW_WIDTH + _currentWidth) / 2f;
                            bool onAction = !string.IsNullOrEmpty(toast.ActionLabel)
                                && Renderer.GetToastActionRect(toastRight, Renderer.TOAST_HEIGHT).Contains(cx, cy - hitTopY);
                            // 点「拒收」不触发正文的跳转：两个回调互斥。
                            var toastClick = onAction ? toast.OnAction : toast.OnClick;
                            if (toastClick != null)
                            {
                                ReleaseToastIcons(toast);
                                _currentToast = null;
                                _toastEndTime = default;
                                Renderer.ToastActionHovered = false;
                                try { toastClick(); }
                                catch (Exception ex) { Logger.Error("[NotchWindow] 通知点击回调异常", ex); }
                                return (IntPtr)0;
                            }
                        }

                        // 插件详情页展开时：岛内左键优先交给详情页。
                        if (_isHovered && Renderer.HasActiveDetailPage)
                        {
                            Renderer.DispatchDetailPageMouseDown(cx, cy - hitTopY);
                            Renderer.DispatchDetailPageClick(cx, cy - hitTopY);
                            return (IntPtr)0;
                        }

                        if (_isHovered && _currentToast == null && Renderer.DispatchPluginLeftClick(cx, cy - hitTopY))
                        {
                            return (IntPtr)0;
                        }

                        if (_isHovered && _media.IsActive && _currentToast == null)
                        {

                            // 命中时间轴：进入拖动并锁住鼠标，同时消费这次点击
                            // （不能落到下面「点媒体区就展开」的那条分支）
                            if (Renderer.IsMediaExpanded && Renderer.HitTimeline(cx, cy - hitTopY)
                                && _media.BeginDrag(Renderer.TimelineRatio(cx)))
                            {
                                Win32.SetCapture(hwnd);
                                return (IntPtr)0;
                            }

                            // 「不提供展开入口」的口径一致。
                            if (Renderer.IsMediaExpanded)
                            {
                                // 面板没画出来时（高度还没长够 / 已被实况窗接管）不能命中不可见的按钮。
                                if (Renderer.IsMediaPanelShowing(_media))
                                {
                                    switch (Renderer.HitExpandedButton(cx, cy - hitTopY, _currentHeight))
                                    {
                                        case 0: _media.Previous(); break;
                                        case 1: _media.TogglePlayPause(); break;
                                        case 2: _media.Next(); break;
                                    }
                                }
                            }
                            else if (Renderer.MediaInteractionMode == 0)
                            {
                                // 与绘制共用门禁：折叠态按钮只在岛内真的画着时才能点。
                                // 媒体收进左侧实况窗 / 待机显示别的内容 / 通知顶替时岛内没有按钮，
                                // 以前这里仍按旧锚点判命中 —— 双击切待机的第一下会落到「看不见的下一首」。
                                if (Renderer.MediaInlineControlsShown)
                                {
                                    // 与「悬停不显示控件」保持一致。
                                    float right = Renderer.GetMediaRight(Renderer.WINDOW_WIDTH, _currentWidth, _currentToast != null);
                                    switch (Renderer.HitInlineButton(cx, cy - hitTopY, right, _currentHeight))
                                    {
                                        case 0: _media.Previous(); break;
                                        case 1: _media.TogglePlayPause(); break;
                                        case 2: _media.Next(); break;
                                    }
                                }
                            }
                            else if (Renderer.MediaExpandByLeftClick && Renderer.HitMediaZone(cx))
                            {
                                // 折叠态左键单击展开：入口跟着
                                // 右键分支（左键整块留给双击跳转）。
                                ExpandPanel(Plugins.BuiltinWidgets.Media);
                                // 被兜底轮询判成「岛外点击」把面板当场收走。
                                _suppressOutsideCollapse = true;
                                Logger.Info($"媒体展开：折叠态左键单击 ({cx},{cy}) 命中媒体区 → 已展开媒体面板"
                                    + "（跳转关闭，右键仍打开设置）");
                                return (IntPtr)0;
                            }

                            // 跳转关掉时由上面那条分支展开。
                        }
                        break;
                    }

                case Win32.WM_RBUTTONDOWN:
                    Renderer.LastUserInputMs = Environment.TickCount;
                    TrackIslandMouse(hwnd);
                    if (_isHovered)
                    {
                        int rx = (int)((short)(Win32.Low32(lParam) & 0xFFFF) / _dpiScale);
                        int ry = (int)((short)((Win32.Low32(lParam) >> 16) & 0xFFFF) / _dpiScale);

                        // 右键实况窗 = 原有的展开态（复用详情页，从气泡长出来，主岛不变形）。
                        if (LiveWindowHost.HasOpenPanel && LiveWindowHost.HitPanel(rx, ry))
                        {
                            LiveWindowHost.ClosePanel();
                            CancelLivePanelCollapse();
                            return (IntPtr)0;
                        }
                        if (LiveWindowHost.HitBubble(rx, ry, out var liveRightId) && liveRightId != null)
                        {
                            LiveWindowHost.TogglePanel(liveRightId);
                            CancelLivePanelCollapse();
                            return (IntPtr)0;
                        }

                        HandleIslandRightClick(rx, ry, 12f * _currentStyleProgress, fromDoubleClickTimeout: false);
                    }
                    break;

                case Win32.WM_RBUTTONDBLCLK:
                    {
                        Renderer.LastUserInputMs = Environment.TickCount;
                        if (_isHovered)
                        {
                            int bx = (int)((short)(Win32.Low32(lParam) & 0xFFFF) / _dpiScale);
                            int by = (int)((short)((Win32.Low32(lParam) >> 16) & 0xFFFF) / _dpiScale);
                            float bTopY = 12f * _currentStyleProgress;
                            if (ConsumeRightDoubleClick(bx, by - bTopY)) return (IntPtr)0;
                            // 它们没挂待定，所以要走另一条路重新命中一次。
                            if (Renderer.DispatchPassthroughRightDoubleClick(bx, by - bTopY)) return (IntPtr)0;
                        }
                        break;
                    }
            }

            return Win32.DefWindowProc(hwnd, msg, wParam, lParam);
        }

        // 而是先挂一个与系统双击判定窗口同源的截止时间：
        private static DateTime _rightDblDeadline = DateTime.MinValue;
        private static bool _rightDblOnDetail;
        private static string? _rightDblWidgetId;
        private static float _rightDblLx, _rightDblLy;
        private static int _rightDblRx, _rightDblRy;
        private static float _rightDblTopY;

        private static void ScheduleRightDoubleClick(bool onDetail, int rx, int ry, float rtY,
            string? widgetId, float lx, float ly)
        {
            _rightDblOnDetail = onDetail;
            _rightDblWidgetId = widgetId;
            _rightDblLx = lx;
            _rightDblLy = ly;
            _rightDblRx = rx;
            _rightDblRy = ry;
            _rightDblTopY = rtY;
            _rightDblDeadline = DateTime.Now.AddMilliseconds(Win32.GetDoubleClickTime() + 30);
        }

        private static void ClearRightDoubleClickPending()
        {
            _rightDblDeadline = DateTime.MinValue;
            _rightDblOnDetail = false;
            _rightDblWidgetId = null;
        }

        private static bool ConsumeRightDoubleClick(float x, float y)
        {
            if (_rightDblDeadline == DateTime.MinValue) return false;

            bool onDetail = _rightDblOnDetail;
            string? widgetId = _rightDblWidgetId;
            float lx = _rightDblLx, ly = _rightDblLy;
            ClearRightDoubleClickPending();

            if (onDetail)
            {
                Logger.Info($"[插件] 右键双击透传 → 详情页 ({x:F0},{y:F0})");
                return Renderer.DispatchDetailPageDoubleClick(true, x, y);
            }
            if (widgetId != null)
            {
                Logger.Info($"[插件] 右键双击透传 → 组件 {widgetId}");
                return Renderer.DispatchWidgetDoubleClick(true, widgetId, lx, ly);
            }
            return false;
        }

        private static void TickRightDoubleClickPending()
        {
            if (_rightDblDeadline == DateTime.MinValue || DateTime.Now < _rightDblDeadline) return;

            bool onDetail = _rightDblOnDetail;
            string? widgetId = _rightDblWidgetId;
            int rx = _rightDblRx, ry = _rightDblRy;
            float rtY = _rightDblTopY;
            ClearRightDoubleClickPending();

            if (onDetail)
            {
                ClosePanelsNow(forceCloseDetail: true);
                return;
            }
            if (widgetId == null) return;

            // 两条默认路径都能原样走到，不必在这里各写一份。
            _liveInstance?.HandleIslandRightClick(rx, ry, rtY, fromDoubleClickTimeout: true);
        }

        private void HandleIslandRightClick(int rx, int ry, float rtY, bool fromDoubleClickTimeout)
        {
            if (_currentToast == null)
            {
                // 否则选了那一档的详情页就彻底没有关闭入口了。
                if (Renderer.HasActiveDetailPage)
                {
                    if (!fromDoubleClickTimeout && Renderer.DetailPageAcceptsRightClick
                        && Renderer.DispatchDetailPageRightClick(rx, ry - rtY))
                        return;

                    if (!fromDoubleClickTimeout && Renderer.DetailPageAcceptsDoubleClick)
                    {
                        ScheduleRightDoubleClick(onDetail: true, rx, ry, rtY, widgetId: null, lx: 0f, ly: 0f);
                        return;
                    }

                    ClosePanelsNow(forceCloseDetail: true);
                    return;
                }

                if (!fromDoubleClickTimeout
                    && Renderer.TryHitRightClickWidget(rx, ry - rtY, out var rcWidgetId, out float rcLx, out float rcLy,
                        out bool rcRight, out bool rcDouble))
                {
                    if (rcRight && Renderer.DispatchWidgetRightClick(rcWidgetId)) return;

                    if (rcDouble)
                    {
                        ScheduleRightDoubleClick(onDetail: false, rx, ry, rtY, rcWidgetId, rcLx, rcLy);
                        return;
                    }
                }

                string? detailWidget = Renderer.DispatchPluginRightClick(rx, ry - rtY);

                if (detailWidget != null)
                {
                    ExpandPanel(detailWidget);
                    return;
                }
            }

            // 静默模式：双击封面仍然是「跳转应用」（那条路径不动），右键这里单独给「展开 / 收起」——
            // 和普通模式那条「跳转开关打开才允许右键展开」的门禁解耦：静默模式下媒体行
            // 点不开就只能看着，所以右键一律允许切换。
            if (_currentToast == null
                && Renderer.SilentActive
                && SilentMode.MediaImportantEnabled
                && Renderer.HitMediaZone(rx))
            {
                if (Renderer.IsMediaExpanded)
                {
                    CloseMediaPanel();
                    Logger.Info($"媒体面板：静默模式再次右键 ({rx},{ry}) → 收起");
                }
                else
                {
                    ExpandPanel(Plugins.BuiltinWidgets.Media);
                    _suppressOutsideCollapse = true;
                    Logger.Info($"媒体展开：静默模式折叠态右键 ({rx},{ry}) 命中媒体区 → 已展开媒体面板");
                }
                return;
            }

            // 后来细化为「入口跟着跳转开关走」）：
            if (_currentToast == null
                && Renderer.MediaExpandByRightClick
                && !Renderer.IsMediaExpanded
                && Renderer.HitMediaZone(rx))
            {
                ExpandPanel(Plugins.BuiltinWidgets.Media);
                _suppressOutsideCollapse = true;
                Logger.Info($"媒体展开：折叠态右键 ({rx},{ry}) 命中媒体区 → 已展开媒体面板"
                    + "（跳转开启时的入口；展开态右键仍打开设置）");
                return;
            }

            // 按「右键落在哪块原生内容上」直达对应设置页签：
            int targetTab = Renderer.NativeRightClickTab(rx);
            if (targetTab >= 0) ConsoleWindow.ShowTab(targetTab);
            else ConsoleWindow.Toggle();
        }

        internal static void ExpandPanel(string componentId)
        {
            _mediaPanelCollapse.Cancel();
            _detailPanelCollapse.Cancel();

            if (string.Equals(componentId, Plugins.BuiltinWidgets.Media, StringComparison.OrdinalIgnoreCase))
            {
                if (Renderer.HasActiveDetailPage) PluginManager.Instance.Host.CloseDetailPage();
                Renderer.IsMediaExpanded = true;
            }
            else
            {
                Renderer.IsMediaExpanded = false;
                PluginManager.Instance.Host.OpenDetailPage(componentId);
            }
        }

        public static void CloseMediaPanel()
        {
            _mediaPanelCollapse.Cancel();
            Renderer.IsMediaExpanded = false;
        }

        // ---- 静默模式：插件要求「自定义页面」时自动展开 / 收起详情页 ----
        // 渲染循环每帧调一次：只在「要展示的页面」变了的时候动一下，不做任何 IO。
        // 默认形态是折叠态组件；只有插件上报 useImportantPresentation = true 才走这条路。
        private string? _silentPresentationWidgetId;

        /// <summary>
        /// 上一次做门控同步时的 <see cref="SilentMode.Revision"/>。
        ///
        /// <para>U10B 之后「没声明过重要信息 = 静默清单里没有它 = 不放行气泡」，
        /// 而插件往往是先注册气泡、后调 <c>SetImportantInformation</c> —— 声明那一刻必须重算门控，
        /// 否则气泡会一直挂在那里（没人再调 SyncLiveWindowGates）。这里按登记表版本号兜住。</para>
        /// </summary>
        private int _silentGateRevision = -1;

        private void SyncSilentGatesOnReport()
        {
            int revision = SilentMode.Revision;
            if (revision == _silentGateRevision) return;
            _silentGateRevision = revision;
            try { SilentMode.SyncLiveWindowGates(); }
            catch (Exception ex) { Logger.Error("[静默模式] 重要信息变化后同步实况窗门控失败", ex); }
        }

        private void SyncSilentPresentation()
        {
            string? wantWidget = null;
            if (Renderer.SilentActive)
            {
                string? pluginId = Plugins.PluginManager.Instance.SilentPresentationPluginId;
                if (pluginId != null)
                    wantWidget = Plugins.PluginManager.Instance.Host.FindPrimaryDetailWidgetId(pluginId);
            }

            if (string.Equals(wantWidget, _silentPresentationWidgetId, StringComparison.OrdinalIgnoreCase)) return;

            string? previous = _silentPresentationWidgetId;
            _silentPresentationWidgetId = wantWidget;

            // 只收掉「我们自己开的那一个」：用户手动打开的别的详情页不碰。
            if (previous != null && string.Equals(
                    Plugins.PluginManager.Instance.Host.ActiveDetailWidgetId, previous,
                    StringComparison.OrdinalIgnoreCase))
            {
                Plugins.PluginManager.Instance.Host.CloseDetailPage();
            }

            if (wantWidget != null)
            {
                // 宿主可能因为「非普通模式 + 插件自动展开」把它压掉：没打开成功就不记，
                // 下一帧再试（否则会以为已经展示了，永远不再打开）。
                if (Plugins.PluginManager.Instance.Host.OpenDetailPage(wantWidget))
                {
                    _silentPresentationWidgetId = wantWidget;
                    Logger.Info($"[静默模式] 用插件自定义页面展示：{wantWidget}");
                }
                else
                {
                    _silentPresentationWidgetId = null;
                }
            }
        }

        public void RequestWakeIsland()
        {
            // 手动隐藏的岛被「唤出」时顺手解除标记：否则它亮一下又会自己藏回去
            // （HasAnyExpanded 一松，shouldHide 立刻成立）。
            Renderer.IslandHidden = false;
            _isManuallyExpanded = true;
            _suppressOutsideCollapse = true;
            _isPassthroughAwake = !Renderer.FullPassthroughActive;
        }

        // 全局快捷键「唤出灵动岛」：显 → 藏，藏 → 显。
        public static void ToggleIslandVisibility()
        {
            if (Renderer.IslandHidden)
            {
                _liveInstance?.RequestWakeIsland();
            }
            else
            {
                // 先收起展开态：留着媒体面板 / 插件详情页会让 shouldHide 恒为 false，
                // 「隐藏」当场失效。收起顺带把 _isManuallyExpanded 归位。
                Renderer.IslandHidden = true;
                _liveInstance?.CollapseAllExpanded();
            }
        }

        // 全局快捷键「切换静默模式」：非静默 → 静默；静默 → 回到切走之前的那个模式。
        // 与设置页点分段器是同一套持久化（DisplayMode 是新键，StandbyActive 是给旧版本回退用的）。
        public static void ToggleSilentMode()
        {
            IslandDisplayMode next;
            if (Renderer.SilentActive)
            {
                next = Renderer.SilentReturnMode;   // 从哪切走就回哪（待机进的就回待机）
            }
            else
            {
                next = IslandDisplayMode.Silent;
                Program.SaveSetting("SilentReturnMode", (int)Renderer.DisplayMode);
            }

            Renderer.DisplayMode = next;
            Program.SaveSetting("DisplayMode", (int)next);
            Program.SaveSetting("StandbyActive", next == IslandDisplayMode.Standby ? 1 : 0);
            // 进/出静默：同步实况窗挂起状态（未勾选插件的重要信息气泡在静默下撤下）。
            // 用户定稿 U9：切模式的瞬间不动画 —— 气泡直接就位 / 直接消失，不再「呼吸一次」。
            SilentMode.SyncLiveWindowGates(instant: true);

            // 进静默时岛要立刻退场：收起所有展开态（媒体面板 / 详情页），
            // 否则 HasAnyExpanded 会一直把 shouldHide 顶住，观感就是「按了没反应」。
            if (next == IslandDisplayMode.Silent)
            {
                _liveInstance?.CollapseAllExpanded();
                Renderer.IslandHidden = false;   // 手动隐藏态先解掉，交给静默模式统一判断显隐
            }

            Logger.Info($"[静默模式] 快捷键 → {next}"
                + (next == IslandDisplayMode.Silent ? "（有重要信息才会出现）" : ""));
        }

        // ---- 静默模式：整体缩放（出现 = 从中心跳出放大，退场 = 缩回中心）----
        // 与上下滑出共用同一套弹簧（带 overshoot），所以「跳」的手感和别处一致。
        private float _silentScale = 1f;
        private float _silentScaleFrom = 1f;
        private float _silentScaleTo = 1f;
        private long _silentScaleStartTs;
        private bool _silentScaleAnimating;
        private bool _silentWindowSlidOut;   // 已经缩没（保留字段给日志 / 兼容）
        private bool _requestedClickThrough; // 渲染线程发布的穿透意愿
        private bool _windowClickThrough;    // 窗口线程成功应用的穿透状态

        // 渲染线程 → UI 线程：应用「静默完全隐藏时的鼠标穿透」。
        private const int WM_APPLY_CLICK_THROUGH = 0x8000 + 0x61;

        /// <summary>静默缩放动画时长（岛的出现 / 消失统一 0.5s，toast 也走这一条）。</summary>
        /// <remarks>参数与语义的完整口径见 Core/LiveWindowHost.cs 顶部的「动画总表」。</remarks>
        private static double SilentScaleDurationSeconds => 0.50;   // 同上：岛体不跟动画档位

        /// <summary>
        /// 启动首帧还没落地：这一帧直接把缩放写成目标值，不播放大 / 缩小动画。
        /// 静默模式启动时没有任何重要信息 → 岛<b>一帧都不要出现</b>（否则会先满尺寸闪一下再缩没）。
        /// </summary>
        private bool _silentScaleBootPending = true;

        /// <summary>
        /// 每帧更新 <see cref="Renderer.SilentScale"/>：静默模式下岛只有「中心放大 / 缩回中心」这一种动画。
        /// </summary>
        /// <param name="hidden">静默模式当前没有重要信息（且没有消息提醒）→ 缩到中心。</param>
        private void TickSilentScale(bool hidden)
        {
            if (!Renderer.SilentActive)
            {
                // 切出静默：立刻复位，否则岛会带着上一轮的缩小值出场。
                _silentScaleBootPending = false;   // 启动不是静默的话，以后再进静默要正常播动画
                if (_silentScale != 1f || Renderer.SilentScale != 1f)
                {
                    _silentScale = 1f;
                    _silentScaleFrom = 1f;
                    _silentScaleTo = 1f;
                    _silentScaleAnimating = false;
                    Renderer.SilentScale = 1f;
                }
                return;
            }

            float target = hidden ? 0f : 1f;

            if (_silentScaleBootPending)
            {
                _silentScaleBootPending = false;
                _silentScale = target;
                _silentScaleFrom = target;
                _silentScaleTo = target;
                _silentScaleAnimating = false;
                Renderer.SilentScale = target;
                return;
            }

            if (Math.Abs(target - _silentScaleTo) > 0.0001f)
            {
                _silentScaleFrom = _silentScale;
                _silentScaleTo = target;
                _silentScaleStartTs = Stopwatch.GetTimestamp();
                _silentScaleAnimating = true;
            }

            if (_silentScaleAnimating)
            {
                // 静默缩放独立节奏 0.5s：比岛体弹簧慢半拍，所有静默动画统一「放大 / 缩小」语义；
                // toast 出现也走这一条（用户定稿：放大 / 缩小参数全站一致）。
                double elapsed = (Stopwatch.GetTimestamp() - _silentScaleStartTs) / (double)Stopwatch.Frequency;
                if (elapsed >= SilentScaleDurationSeconds)
                {
                    _silentScale = _silentScaleTo;
                    _silentScaleAnimating = false;
                }
                else
                {
                    double k = SpringEase(elapsed);
                    // 放大允许 6% 过冲（「跳出」那一下）；缩小钳到 0，别把岛翻过来画。
                    _silentScale = Math.Clamp(
                        (float)(_silentScaleFrom + (_silentScaleTo - _silentScaleFrom) * k), 0f, 1.06f);
                }
            }

            Renderer.SilentScale = _silentScale;
        }

        private static void RequestPanelCollapse()
        {
            if (Renderer.IsMediaExpanded) _mediaPanelCollapse.Schedule();
            if (Renderer.HasActiveDetailPage)
            {
                int? delay = Renderer.ActiveDetailCollapseDelayMs;

                if (delay != Renderer.CollapseNever)
                {
                    _detailPanelCollapse.Schedule(delay);
                    _detailCollapseWidgetId = PluginManager.Instance.Host.ActiveDetailWidgetId;
                }
            }
        }

        private static void CancelPanelCollapse()
        {
            _mediaPanelCollapse.Cancel();
            _detailPanelCollapse.Cancel();
            _detailCollapseWidgetId = null;
        }

        private static void RequestLivePanelCollapse()
        {
            int delay = LiveWindowHost.PanelCollapseDelayMs;
            if (delay >= 0) _livePanelCollapse.Schedule(delay);
        }

        private static void CancelLivePanelCollapse() => _livePanelCollapse.Cancel();

        private static void TickPanelCollapse()
        {
            if (_mediaPanelCollapse.Tick()) Renderer.IsMediaExpanded = false;
            if (_livePanelCollapse.Tick()) LiveWindowHost.ClosePanel();

            if (!_detailPanelCollapse.Tick()) return;

            string? scheduled = _detailCollapseWidgetId;
            _detailCollapseWidgetId = null;

            // 这里必须再确认一次「插件此刻是否要求永不收起」：
            if (scheduled != null
                && Renderer.HasActiveDetailPage
                && !Renderer.ActiveDetailKeepsOpen
                && string.Equals(PluginManager.Instance.Host.ActiveDetailWidgetId, scheduled, StringComparison.OrdinalIgnoreCase))
            {
                PluginManager.Instance.Host.CloseDetailPage();
            }
        }

        private static void ClosePanelsNow(bool forceCloseDetail = false)
        {
            CancelPanelCollapse();
            CancelLivePanelCollapse();
            LiveWindowHost.ClosePanel();
            Renderer.IsMediaExpanded = false;

            if (Renderer.HasActiveDetailPage
                && (forceCloseDetail || !Renderer.ActiveDetailKeepsOpen))
            {
                PluginManager.Instance.Host.CloseDetailPage();
            }
        }

        private void CollapseAllExpanded()
        {
            _isManuallyExpanded = false;
            ClosePanelsNow();
        }

        // 零拷贝显存通道
        private void InitRenderBuffer()
        {
            IntPtr screenDc = Win32.GetDC(IntPtr.Zero);
            _memDc = Win32.CreateCompatibleDC(screenDc);

            var bmi = new Win32.BITMAPINFO
            {
                bmiHeader = new Win32.BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf(typeof(Win32.BITMAPINFOHEADER)),
                    biWidth = _scaledWidth,
                    biHeight = -_scaledHeight, // 负数保证从上到下渲染
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            // 申请一块持久的 Windows 内存
            _hBitmap = Win32.CreateDIBSection(screenDc, ref bmi, Win32.DIB_RGB_COLORS, out _pBits, IntPtr.Zero, 0);
            _oldBitmap = Win32.SelectObject(_memDc, _hBitmap);

            var info = new SKImageInfo(_scaledWidth, _scaledHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
            _renderSurface = SKSurface.Create(info, _pBits, _scaledWidth * 4);

            Win32.ReleaseDC(IntPtr.Zero, screenDc);

            // 新缓冲的像素布局变了，上一次上传的基准图作废
            _uploadBaseline = null;

            if (_hBitmap == IntPtr.Zero || _memDc == IntPtr.Zero || _renderSurface == null)
            {
                // 驱动 TDR / DWM 重置 / 内存紧张时 CreateDIBSection 或 SKSurface 会失败。
                // 不能抛 —— 渲染循环看到 surface 为空会走 RetryInitRenderBuffer 限频重试。
                Error($"[渲染] 后备缓冲创建失败（hBitmap={_hBitmap}, memDC={_memDc}, surfaceOk={_renderSurface != null}）");
            }
        }

        /// <summary>后备缓冲创建失败时限频重试，避免渲染线程因分配异常退出。</summary>
        private void RetryInitRenderBuffer()
        {
            long now = Environment.TickCount64;
            if (now - _lastBufferRetryMs < 1000) return;
            _lastBufferRetryMs = now;

            try
            {
                _renderSurface?.Dispose();
                _renderSurface = null;
                if (_memDc != IntPtr.Zero && _oldBitmap != IntPtr.Zero) Win32.SelectObject(_memDc, _oldBitmap);
                if (_hBitmap != IntPtr.Zero) Win32.DeleteObject(_hBitmap);
                if (_memDc != IntPtr.Zero) Win32.DeleteDC(_memDc);
                _hBitmap = _memDc = _oldBitmap = IntPtr.Zero;
                InitRenderBuffer();
            }
            catch (Exception ex)
            {
                if (now - _lastRenderErrorLogMs >= 5000)
                {
                    _lastRenderErrorLogMs = now;
                    Error("[渲染] 重建后备缓冲失败，稍后重试", ex);
                }
            }
        }
    }
}
