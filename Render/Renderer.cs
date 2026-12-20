using SkiaSharp;

namespace NotchPeninsula
{
    public static partial class Renderer
    {
        // 1. 布局核心参数 (改为无锁动态变量)
        private static volatile float _standbyWidth = 125f;

        private static volatile float _mediaWidth = 250f;

        private static volatile float _mediaHeight = 35f;

        private static volatile float _toastWidth = 260f;

        private static volatile float _toastHeight = 55f;

        private static volatile float _globalDpi = 1.0f;

        private static volatile float _notchBottomRadius = 12f;

        public static float STANDBY_WIDTH { get => _standbyWidth; set => _standbyWidth = value; }

        public static float MEDIA_WIDTH { get => _mediaWidth; set => _mediaWidth = value; }

        public static float MEDIA_HEIGHT { get => _mediaHeight; set => _mediaHeight = value; }

        public static float TOAST_WIDTH { get => _toastWidth; set => _toastWidth = value; }

        public static float TOAST_HEIGHT { get => _toastHeight; set => _toastHeight = value; }

        public static bool IsToastFullMode = false;

        public static bool IsToastCompactMode = false;
        // 紧凑模式下右侧双行信息预留宽度

        public static readonly float COMPACT_RIGHT_WIDTH = 90f;

        public static readonly float FULL_TOAST_MIN_WIDTH = 300f;

        public static readonly float FULL_TOAST_MIN_HEIGHT = 72f;

        public static float GLOBAL_DPI { get => _globalDpi; set => _globalDpi = value; }

        public static float NOTCH_BOTTOM_RADIUS { get => _notchBottomRadius; set => _notchBottomRadius = value; }

        private static int _themeMode = 0; // 0=黑, 1=白, 2=跟随系统
        private static long _lastGlassErrorMs = -5000;

        // 「截图隐藏岛」常驻开关：开启后岛体永远不进任何截图/录屏，抓屏线程因此
        // 无需「临时隐身 28ms + 等 DWM 重合成 + 恢复」这套动作，读屏直接从 ~60ms 降到 ~8ms，
        // 抓屏刷新也才能真正拉到 0ms（不限速）。默认关，用户主动开启才生效。
        private static volatile bool _hideIslandFromCapture;
        // 已确认贴上 WDA_EXCLUDEFROMCAPTURE 的窗口句柄。任何主动撤销隐藏的地方都必须清空它，
        // 否则缓存会让「切走再切回」时不再重贴，岛体又回到抓屏里。
        private static IntPtr _captureAffinityHwnd;

        // affinity 切换与「窗口上屏」必须互斥。
        // SetWindowDisplayAffinity 会让 DWM 重建这个窗口的捕获版本；如果渲染线程此刻正好
        // 在 UpdateLayeredWindow 提交一整张画布，两者在 DWM 侧撞车，切换的那一帧就丢了 ——
        // 屏幕上表现为岛体「闪一下」。抓屏线程每秒要切两次，所以这个丢帧会反复出现。
        // 临界区只包 API 调用本身（不含任何 Sleep），渲染线程最多多等一次切换的耗时。
        internal static readonly object CaptureAffinityLock = new();
        public static bool HideIslandFromCapture
        {
            get => _hideIslandFromCapture;
            set
            {
                var v = value && OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);
                if (_hideIslandFromCapture == v) return;
                _hideIslandFromCapture = v;
                // 立刻把 affinity 落到窗口：开→常驻隐藏，关→恢复可见。
                var hwnd = NotchWindow.InstanceHandle;
                if (hwnd != IntPtr.Zero)
                {
                    bool ok;
                    lock (CaptureAffinityLock)
                        ok = Win32.SetWindowDisplayAffinity(hwnd, v ? Win32.WDA_EXCLUDEFROMCAPTURE : Win32.WDA_NONE);
                    _captureAffinityHwnd = ok && v ? hwnd : IntPtr.Zero;
                    Logger.Info($"[截图隐藏岛] affinity 设置 {v}→{ok} hwnd={hwnd}");
                }
                else
                {
                    _captureAffinityHwnd = IntPtr.Zero;
                    Logger.Warn("[截图隐藏岛] hwnd 为空，affinity 未设置");
                }
                NotchWindow.RequestAcrylicRebuild();
            }
        }

        // Older Windows 10 builds interpret EXCLUDEFROMCAPTURE as a black
        // capture region. The legacy eraser handles those builds instead.
        internal static bool SetCaptureHide(bool hide)
        {
            // 常驻隐藏下 hide=true 仍然真调 API 并把结果回报给调用方：
            // 抓屏线程靠这个返回值判断「不隐身抓到的那帧能不能当干净背板」。
            // 一旦 affinity 贴不上（被策略禁止 / 老系统），那帧里岛体还在，
            // 必须退回临时隐身流程 —— 之前无脑 return true 会让岛体被当成桌面拍进玻璃。
            // hide=false 绝不能撤掉常驻状态（切材质时才由统一入口恢复可见）。
            if (_hideIslandFromCapture && IslandLiquidRust)
            {
                if (!hide) return true;
                var persistentHwnd = NotchWindow.InstanceHandle;
                if (persistentHwnd == IntPtr.Zero) return false;
                // 抓屏线程每轮都会来问一次。句柄没变**不等于**亲和性还在：DWM 重启、显示模式切换、
                // 别的程序重设亲和性都会把它悄悄清掉，而缓存还认为「已贴上」→ 抓屏又把岛体拍进玻璃，
                // 这就是「有时玻璃里出现岛体自身」的来源。所以每轮都问一次真实值（一个 syscall）。
                if (persistentHwnd == _captureAffinityHwnd && IsAffinityPinned(persistentHwnd)) return true;
                bool pinned;
                lock (CaptureAffinityLock)
                    pinned = Win32.SetWindowDisplayAffinity(persistentHwnd, Win32.WDA_EXCLUDEFROMCAPTURE);
                if (pinned)
                {
                    _captureAffinityHwnd = persistentHwnd;
                    return true;
                }
                _captureAffinityHwnd = IntPtr.Zero;
                return false;
            }
            if (hide && (!IslandGlassFamily || !OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041)))
                return false;
            var hwnd = NotchWindow.InstanceHandle;
            if (hwnd == IntPtr.Zero) return false;
            bool ok;
            lock (CaptureAffinityLock)
                ok = Win32.SetWindowDisplayAffinity(hwnd, hide ? Win32.WDA_EXCLUDEFROMCAPTURE : Win32.WDA_NONE);
            return ok;
        }

        internal static void EnsureVisibleInCapture()
        {
            if (!_hideIslandFromCapture || !IslandLiquidRust) SetCaptureHide(false);
        }

        /// <summary>句柄当前的抓屏排除亲缘性是否真的是「排除」。</summary>
        private static bool IsAffinityPinned(IntPtr hwnd)
        {
            lock (CaptureAffinityLock)
                return Win32.GetWindowDisplayAffinity(hwnd, out uint affinity)
                       && affinity == Win32.WDA_EXCLUDEFROMCAPTURE;
        }

        public static int ThemeMode
        {
            get => _themeMode;
            set
            {
                // 液态玻璃下主题恒为「自动」：玻璃上的文字黑白必须跟着玻璃背景亮度走，
                // 手选黑/白只会让玻璃上出现和背景完全无关的固定色（用户看到的正是「设了不生效」）。
                if (IslandGlassFamily) value = 2;
                if (_themeMode == value) return;
                _themeMode = value;
                InvalidateSystemThemeCache();
            }
        }

        // 虽然只在主题变更时调用，但同样白读。
        // 缓存失效点（只有这三种，够了）：
        private static bool _systemIsLightTheme;

        private static bool _systemThemeCached;

        public static bool SystemIsLightTheme
        {
            get
            {
                if (_systemThemeCached) return _systemIsLightTheme;

                bool light = false;
                try
                {
                    using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(
                        @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
                    light = key?.GetValue("AppsUseLightTheme") is int val && val == 1;
                }
                catch
                {
                }

                _systemIsLightTheme = light;
                _systemThemeCached = true;
                return light;
            }
        }

        public static void InvalidateSystemThemeCache()
        {
            _systemThemeCached = false;
        }

        public static int NotchStyle { get; set; } = 0; // 0=经典刘海, 1=灵动岛

        public static int StandbyDisplayMode { get; set; } = 0; // 旧「待机显示内容」（0=时间日期, 1=空白, 2=硬件占用）：已被显示设置的复选框取代，只用于老配置迁移

        // 待机显示内容：空串 = 空白；内置项用 BuiltinWidgets.* 键；其余是插件 Key（设置页下拉里选的就是它）。
        public static string StandbySceneKey { get; set; } = Plugins.BuiltinWidgets.Clock;

        // ---- 显示模式（三态）----
        //   Standby = 待机模式：岛体收成胶囊，只画「待机显示内容」选中的那一项；
        //   Regular = 普通模式：按「显示内容」列表常驻；
        //   Silent  = 静默模式：平时整块退场，只有插件上报「重要信息」时才出现（内容见 SilentMode）。
        // 新键 DisplayMode 持久化；老配置只有 StandbyActive（0/1），Program 启动时迁移。
        public static IslandDisplayMode DisplayMode
        {
            get => _displayMode;
            set
            {
                if (_displayMode == value) return;
                // 「从哪切走就回哪」：进静默之前记下当时的模式，退出静默（快捷键）时回到它。
                if (value == IslandDisplayMode.Silent && _displayMode != IslandDisplayMode.Silent)
                    _silentReturnMode = _displayMode;
                _displayMode = value;
                try { StandbyActiveChanged?.Invoke(); }
                catch (Exception ex) { Logger.Error("[Renderer] StandbyActiveChanged 事件处理异常", ex); }
            }
        }
        private static IslandDisplayMode _displayMode = IslandDisplayMode.Regular;

        /// <summary>进入静默模式之前的模式（退出静默时回到它）。启动时由 Program 从注册表还原。</summary>
        public static IslandDisplayMode SilentReturnMode
        {
            get => _silentReturnMode == IslandDisplayMode.Silent ? IslandDisplayMode.Regular : _silentReturnMode;
            set => _silentReturnMode = value == IslandDisplayMode.Silent ? IslandDisplayMode.Regular : value;
        }
        private static IslandDisplayMode _silentReturnMode = IslandDisplayMode.Regular;

        /// <summary>
        /// 岛体是否处于「胶囊态」—— 待机与静默都算，普通模式为 false。
        /// 布局 / 尺寸 / 折叠渲染一律看它，所以静默模式和待机共享同一套胶囊外壳。
        /// </summary>
        public static bool StandbyActive
        {
            get => _displayMode != IslandDisplayMode.Regular;
            set => DisplayMode = value ? IslandDisplayMode.Standby : IslandDisplayMode.Regular;
        }

        /// <summary>严格「待机模式」语义：按 <see cref="StandbySceneKey"/> 画单一场景、屏蔽实况窗。</summary>
        public static bool StandbyModeOnly => _displayMode == IslandDisplayMode.Standby;

        /// <summary>静默模式：内容由「勾选 + 重要信息」共同决定。</summary>
        public static bool SilentActive => _displayMode == IslandDisplayMode.Silent;

        /// <summary>普通模式：唯一允许「待机显示内容」下拉的形态。</summary>
        public static bool RegularActive => _displayMode == IslandDisplayMode.Regular;

        // 诊断：背板为空只报一次（玻璃模式下背板为空 = 玻璃层整帧不画）

        // 「内容整体不可见」诊断的日志节流
        private static long _alphaDiagMs;

        public static event Action? StandbyActiveChanged;

        public static bool StandbyToggleByDoubleClick { get; set; } = false;

        // 材质编号与设置页及引导页一致：0 实体，1 亚克力，4 液态玻璃（Rust），3 插件背景（宿主不画背景）。
        // 旧版液态玻璃的内部号 2 已下线，setter 里一律折算成 4，任何调用点都无法再把旧材质激活。
        private static volatile int _materialIndex;
        private static volatile bool _islandImmersiveMode;
        public static bool IslandImmersiveMode
        {
            get => _islandImmersiveMode;
            set
            {
                _islandImmersiveMode = value;
                if (IslandGlassFamily) ThemeMode = 2;
            }
        }


        internal static bool MediaBackgroundNeedsAcrylic => IslandImmersiveMode || MediaRhythmEnabled;

        public static int IslandMaterialIndex
        {
            get => MediaBackgroundNeedsAcrylic ? 1 : _materialIndex;
            set
            {
                int previous = _materialIndex;
                _materialIndex = value == 2 ? 4 : Math.Clamp(value, 0, 4);
                // 切到玻璃系材质的同时把主题钉死为「自动」（设置页里该控件也随之置灰）。
                if (IslandGlassFamily) ThemeMode = 2;
                // 材质真的换了：玻璃合成缓存 + 背板全部作废。
                // 重制版的合成结果按「背板版本 + 几何」缓存，窗口/桌面都没动时会一直复用上一张；
                // 而切换那一瞬间抓到的背板很可能还带着岛体自身（亲和性/DWM 重合成还没生效），
                // 于是玻璃里会永久叠着一层岛体（用户实测：插件背景 → 重制版后一直重影）。
                // 作废缓存 + 让抓屏线程重抓一帧，是唯一能自愈的入口。
                if (previous != _materialIndex)
                {
                    LiquidRustRenderer.InvalidateComposeCache();
                    IslandBackdrop.Expire();
                }
                // 「截图隐藏岛」设置跨材质切换保留；只在重制版下真正生效。
                // 切走时恢复窗口可见（否则岛体永久不可见但设置页看不到开关），
                // 切回来时重新应用隐藏，用户无需再点一次。
                if (!IslandLiquidRust && _hideIslandFromCapture)
                {
                    var hwnd = NotchWindow.InstanceHandle;
                    if (hwnd != IntPtr.Zero)
                        lock (CaptureAffinityLock) Win32.SetWindowDisplayAffinity(hwnd, Win32.WDA_NONE);
                    _captureAffinityHwnd = IntPtr.Zero;
                }
                else if (IslandLiquidRust && _hideIslandFromCapture)
                {
                    var hwnd = NotchWindow.InstanceHandle;
                    bool pinned;
                    if (hwnd != IntPtr.Zero)
                        lock (CaptureAffinityLock)
                            pinned = Win32.SetWindowDisplayAffinity(hwnd, Win32.WDA_EXCLUDEFROMCAPTURE);
                    else pinned = false;
                    if (pinned) _captureAffinityHwnd = hwnd;
                }
            }
        }

        public static bool IslandAcrylic => IslandMaterialIndex == 1;
        public static bool IslandPluginBackground => IslandMaterialIndex == 3;
        public static bool IslandLiquidRust => IslandMaterialIndex == 4;
        // 液态玻璃（仅 D3D12 重制版）的背板抓屏、隐身、主题自动跟随与设置页准入。
        public static bool IslandGlassFamily => IslandLiquidRust;

        // 每帧发布给插件的岛体几何（引用赋值天然原子；插件只读快照）。
        private static Plugins.IslandGeometry? _publishedIslandGeometry;
        public static Plugins.IslandGeometry CurrentIslandGeometry
            => _publishedIslandGeometry ?? Plugins.IslandGeometry.Empty;

        internal static void PublishIslandGeometry(Plugins.IslandGeometry geometry)
            => _publishedIslandGeometry = geometry;

        // 亚克力背板：已模糊好的桌面截图，由 NotchWindow 每帧喂进来（只允许渲染线程读写）
        public static SKImage? AcrylicBackdrop { get; set; }

        // 背板上「本轮胶囊」对应的源矩形（图像像素坐标）——
        // 背板抓的是整个画布框，所以胶囊变大变小时只挪源矩形，不用重抓，避免闪烁
        public static SKRect AcrylicBackdropSrc { get; set; }

        // ---- 画布逻辑坐标 → 背板图像坐标的映射（本帧有效）----
        // 实况窗的详情页面板画在岛外，但和岛体吃同一张背板 / 同一套材质；
        // 映射基准就是「岛体 canvas 矩形 ↔ AcrylicBackdropSrc」，唯一真源，面板只是同一个线性换算。
        private static bool _backdropMapValid;
        private static float _backdropMapCanvasLeft, _backdropMapCanvasW, _backdropMapCanvasH;
        private static SKRect _backdropMapSrc;

        /// <summary>背板抓屏覆盖的画布 X 区间（岛体矩形；LiveWindowRenderer 玻璃采样夹取用）。</summary>
        public static float BackdropCoverLeft => _backdropMapCanvasLeft;
        public static float BackdropCoverRight => _backdropMapCanvasLeft + _backdropMapCanvasW;

        internal static void UpdateBackdropCanvasMapping(bool valid, float canvasLeft,
            float canvasW, float canvasH, SKRect src)
        {
            _backdropMapValid = valid && canvasW > 1f && canvasH > 1f
                                && src.Width > 2f && src.Height > 2f;
            if (!_backdropMapValid) return;
            _backdropMapCanvasLeft = canvasLeft;
            _backdropMapCanvasW = canvasW;
            _backdropMapCanvasH = canvasH;
            _backdropMapSrc = src;
        }

        /// <summary>把画布逻辑矩形换算成当前背板上的源矩形；面板材质 / 玻璃合成用。</summary>
        internal static bool TryCanvasToBackdrop(SKRect canvasRect, out SKRect src)
        {
            src = default;
            if (!_backdropMapValid) return false;
            // 气泡可移动到背板抓屏区域之外（静默下气泡组滑行 / 居中）——部分出界时
            // SKImage 采样越界的部分会发黑（用户实测「右半是黑的」）。
            // 不完全落在覆盖区内就放弃玻璃取样，调用方退回纯色涂层；气泡回到覆盖区后玻璃自动恢复。
            float coverLeft = _backdropMapCanvasLeft;
            float coverRight = _backdropMapCanvasLeft + _backdropMapCanvasW;
            if (canvasRect.Left < coverLeft || canvasRect.Right > coverRight) return false;
            float kx = _backdropMapSrc.Width / _backdropMapCanvasW;
            float ky = _backdropMapSrc.Height / _backdropMapCanvasH;
            src = new SKRect(
                _backdropMapSrc.Left + (canvasRect.Left - _backdropMapCanvasLeft) * kx,
                _backdropMapSrc.Top + canvasRect.Top * ky,
                _backdropMapSrc.Left + (canvasRect.Right - _backdropMapCanvasLeft) * kx,
                _backdropMapSrc.Top + canvasRect.Bottom * ky);
            return src.Width >= 4f && src.Height >= 2f;
        }

        // ---- 实况窗面板的明暗快照 ----
        // 抓屏线程会把「实况窗面板」这块从背板里抹掉（不然玻璃会采到自己的输出），
        // 于是面板区域的背板像素是空的 —— 逐元素明暗在那里永远是同一个值（整片白 / 整片黑）。
        // 所以面板展开期间改用「面板出现之前的最后一张背板」：那时这块还是纯桌面。
        // 只在面板不可见时按 400ms 刷新一次，成本是 1.7MB 内存 + 一次像素拷贝。
        public static SKImage? PanelToneBackdrop { get; private set; }
        private static SKBitmap? _panelSnapBitmap;
        private static SKRect _panelSnapSrc;
        private static float _panelSnapCanvasLeft, _panelSnapCanvasW, _panelSnapCanvasH;
        private static bool _panelSnapValid;
        private static long _panelSnapMs = long.MinValue;

        internal static void SnapshotPanelToneBackdrop(SKImage? image)
        {
            if (image == null || !_backdropMapValid) return;
            long now = Environment.TickCount64;
            if (now - _panelSnapMs < 400) return;
            _panelSnapMs = now;

            try
            {
                // 复用同一张位图（尺寸不变就不重新分配整幅 1.7MB+ 的内存）
                bool resized = _panelSnapBitmap == null || _panelSnapBitmap.Width != image.Width
                               || _panelSnapBitmap.Height != image.Height;
                var bmp = resized
                    ? new SKBitmap(new SKImageInfo(image.Width, image.Height, SKColorType.Bgra8888, SKAlphaType.Premul))
                    : _panelSnapBitmap!;
                if (!image.ReadPixels(bmp.Info, bmp.GetPixels(), bmp.RowBytes, 0, 0))
                {
                    if (resized) bmp.Dispose();
                    return;
                }
                bmp.NotifyPixelsChanged();
                if (resized)
                {
                    // 读成功才换掉旧位图（先放旧 image 再放旧位图，避免读到已释放像素）
                    PanelToneBackdrop?.Dispose();
                    _panelSnapBitmap?.Dispose();
                    _panelSnapBitmap = bmp;
                }

                // 旧 wrapper 先放掉再按同一像素重建引用（位图本体不释放）
                PanelToneBackdrop?.Dispose();
                PanelToneBackdrop = SKImage.FromBitmap(bmp);
                _panelSnapSrc = _backdropMapSrc;
                _panelSnapCanvasLeft = _backdropMapCanvasLeft;
                _panelSnapCanvasW = _backdropMapCanvasW;
                _panelSnapCanvasH = _backdropMapCanvasH;
                _panelSnapValid = true;
            }
            catch (Exception ex) { Logger.Error("[Renderer] 面板明暗快照失败", ex); }
        }

        /// <summary>用面板快照的映射把画布矩形换算成图像坐标（映射随快照一起冻结）。</summary>
        internal static bool TryCanvasToPanelSnapshot(SKRect canvasRect, out SKRect src)
        {
            src = default;
            if (!_panelSnapValid || _panelSnapCanvasW < 1f || _panelSnapCanvasH < 1f) return false;
            float kx = _panelSnapSrc.Width / _panelSnapCanvasW;
            float ky = _panelSnapSrc.Height / _panelSnapCanvasH;
            src = new SKRect(
                _panelSnapSrc.Left + (canvasRect.Left - _panelSnapCanvasLeft) * kx,
                _panelSnapSrc.Top + canvasRect.Top * ky,
                _panelSnapSrc.Left + (canvasRect.Right - _panelSnapCanvasLeft) * kx,
                _panelSnapSrc.Top + canvasRect.Bottom * ky);
            return src.Width >= 4f && src.Height >= 2f;
        }

        /// <summary>当前材质的背景涂层色（亚克力 / 实体那层色调）：实况窗详情页面板直接复用。</summary>
        internal static SKColor MaterialCoatColor => _bgPaint.Color;

        public static int TargetMonitorIndex { get; set; } = 0; // 目标显示器索引
        // 最近一次有效目标显示器的记忆值（注册表键 TargetMonitorIndex_Remembered）。
        // 目标显示器只是暂时不在（KVM 切走输入源、重启后副屏未唤醒）时，用它兜底；
        // 等显示器回来后按 TargetMonitorIndex 里保留的用户偏好自动恢复。
        public static int RememberedMonitorIndex { get; set; } = -1;

        // ---- 实体和亚克力的背景透明度分别保存 ----
        // 档位 0..4 = 0% / 25% / 50% / 75% / 100%，数值越大涂层越厚（越不透明）。
        // 纯色：alpha 0..255；亚克力：alpha 0..140（上限压到 55%，保住"奶感"）。
        private static int _opacitySolid = 4;
        private static int _opacityAcrylic = 4;

        public static int SolidBgOpacity
        {
            get => _opacitySolid;
            set => _opacitySolid = Math.Clamp(value, 0, 4);
        }

        public static int AcrylicBgOpacity
        {
            get => _opacityAcrylic;
            set => _opacityAcrylic = Math.Clamp(value, 0, 4);
        }

        internal const string ImmersiveCoverOpacityKey = "ImmersiveCoverOpacityLevel";
        internal const int DefaultImmersiveCoverOpacity = 2;
        internal static readonly int[] ImmersiveCoverOpacityPercents = [0, 10, 25, 60, 100];
        private static volatile int _immersiveCoverOpacity = DefaultImmersiveCoverOpacity;

        internal static int ImmersiveCoverOpacity
        {
            get => _immersiveCoverOpacity;
            set => _immersiveCoverOpacity = Math.Clamp(value, 0, ImmersiveCoverOpacityPercents.Length - 1);
        }

        /// <summary>当前材质的纯色叠层档位。</summary>
        public static int BgOpacityLevel
        {
            get => IslandAcrylic ? _opacityAcrylic : _opacitySolid;
            set
            {
                if (IslandAcrylic) _opacityAcrylic = Math.Clamp(value, 0, 4);
                else _opacitySolid = Math.Clamp(value, 0, 4);
            }
        }

        /// <summary>当前材质的透明度设置键。</summary>
        public static string BgOpacityKey =>
            IslandAcrylic ? "BgOpacityAcrylic" : "BgOpacityLevel";

        //    「待机显示内容」，勾多个就是多模块并排。
        public static bool CompositeModeEnabled => true;

        public static bool CompShowDateTime { get; set; } = true;  // 显示时间日期

        public static bool CompShowHardware { get; set; } = true;  // 显示硬件占用

        public static bool CompShowMedia { get; set; } = true;     // 显示媒体控制器(含频谱)

        public static volatile bool PassthroughModeEnabled = false; // 穿透模式总开关
        internal static volatile bool FullPassthroughSelected;
        internal static bool FullPassthroughActive => PassthroughModeEnabled && FullPassthroughSelected;

        /// <summary>
        /// 媒体内容已交给左侧实况窗显示：岛体不再画媒体（避免「左边显示、右边重复」）。
        /// 由内置的 <c>MediaLiveWindowController</c> 在切换时置位，媒体结束 / 开关关闭时复位。
        /// </summary>
        public static volatile bool SuppressMediaInIsland = false;

        public static float PassthroughAlpha = 1.0f; // 穿透动画平滑插值

        public static volatile bool FileDragInProgress = false;

        public static float IslandBaseY { get; set; } = 0f;

        public static float FullHideAlpha = 1.0f;

        /// <summary>
        /// 静默模式进出时的整体缩放（1 = 正常，0 = 缩到中心消失）。
        ///
        /// <para>静默模式的显隐不走「上下滑出」，而是<b>从岛体中心放大 / 缩回中心</b>：
        /// 由 NotchWindow 用弹簧驱动（0.50s、带 6% overshoot，所以出现时是「跳出」的手感；
        /// toast 弹出也走这一条），这里只承接结果 —— 渲染线程在整岛绘制前按它围绕中心缩放。其它模式恒为 1。</para>
        ///
        /// <para>⚠️ 这个值有两套阈值，别混用：<b>0.5</b> = 「半程」，决定气泡贴岛缘还是居中、
        /// 退场吸回还是原地缩；<b>0.02</b> = 「彻底缩没」，决定窗口要不要鼠标穿透 / 滑出收尾。
        /// 完整口径见 Core/LiveWindowHost.cs 顶部的「动画总表」。</para>
        /// </summary>
        public static volatile float SilentScale = 1.0f;

        // 手动「隐藏灵动岛」（交互设置页的全局快捷键翻转）。只活在本次运行里：
        // 不落注册表 —— 万一那组键被别的程序占着，重启还能把岛找回来。
        public static volatile bool IslandHidden = false;

        /// <summary>
        /// 最近一次「用户真的按了鼠标」的时刻（TickCount64）。插件在待机 / 静默模式下自动展开详情页时，
        /// 宿主用它区分「用户点开的」和「插件自己弹的」—— 只有紧挨着手势的那次才放行。
        /// </summary>
        public static volatile int LastUserInputMs;

        /// <summary>静默模式完全隐藏时，窗口是否应该设置 WS_EX_TRANSPARENT（由渲染线程置、UI 线程应用）。</summary>
        public static volatile bool WantSilentClickThrough;

        // 媒体交互状态：0=直接交互，1=展开交互(默认)
        public static int MediaInteractionMode = 1;

        // ---- 折叠态媒体区的展开入口（唯一真源） ----
        public static bool MediaExpandByRightClick => MediaInteractionMode == 1 && MediaController.IsAppLaunchEnabled;

        public static bool MediaExpandByLeftClick => MediaInteractionMode == 1 && !MediaController.IsAppLaunchEnabled;

        public const float MAX_ISLAND_WIDTH = 1920f;

        /// <summary>
        /// 岛体实际可用的宽度上限（逻辑像素）：目标显示器工作区宽度与 <see cref="MAX_ISLAND_WIDTH"/> 取小。
        /// 屏幕就是天花板 —— 1366 / 1600 这类窄屏上，拿 1920 当预算基准会让岛体直接出界。
        /// 由 <c>NotchWindow</c> 在显示器拓扑 / DPI 变化时更新。
        /// </summary>
        public static float IslandWidthCap { get; set; } = MAX_ISLAND_WIDTH;

        // 媒体控制器的长度完全放开，因此删掉了两个上限常量：

        // 动态计算最大边界，防止因刘海变大导致出界。
        // 加上 IslandWidthCap（按工作区收窄后的可用宽）与实况窗浮层面板需求：
        // 窗口必须能横向容纳「整条可用工作区」和「展开的实况窗详情面板」，
        // 否则面板会被窗口边界裁掉（窗口外不渲染）。
        public static float WINDOW_WIDTH => Math.Max(1200f,
            Math.Max(IslandWidthCap,
                Math.Max(LiveWindowHost.RequiredWindowWidth,
                    Math.Max(MAX_ISLAND_WIDTH,
                        Math.Max(ActiveDetailWidth, Math.Max(STANDBY_WIDTH, Math.Max(MEDIA_WIDTH, TOAST_WIDTH))))))) + 80f;

        public static float MAX_WINDOW_HEIGHT => Math.Max(
            Math.Max(220f, Math.Max(ActiveDetailHeight, Math.Max(TOAST_HEIGHT, MEDIA_HEIGHT)) + 45f),
            // 实况窗详情页：RequiredWindowHeight 已含面板高度，额外留出动画余量。
            // （窗口多出来的那块是透明的，不影响显示；抓屏高度靠它才能盖住面板底部）。
            LiveWindowHost.RequiredWindowHeight > 0f ? LiveWindowHost.RequiredWindowHeight + 72f : 0f);

        public const int OUTER_R = 14;

        public const int INNER_R = 12;

        public static void Draw(SKCanvas canvas, MediaController media, bool isHovered, float currentWidth, float currentHeight, float startupProgress = 1f, float[]? bars = null, ToastData? toast = null, float styleProgress = 0f, float transitionAlpha = 1f)
        {
            if (!System.Threading.Monitor.TryEnter(_renderLock)) return;
            try
            {
                // 本帧频谱留给 LiveWindowRenderer 用：实况窗详情页复用的就是主岛那块媒体面板，
                // 右边那组律动条必须和岛内是同一份数据。
                _lastBars = bars;

                canvas.Clear(SKColors.Transparent);

                SetHitTestHeight(currentHeight);

                // 每帧清空插件命中区，仅当本帧实际绘制插件行时才重新填充
                InvalidatePluginHitAreas();

                // 时间轴几何与原生热区一起在帧首作废（只清渲染线程自己的草稿，
                // 输入侧读的是上一条完整帧的快照，见 NativeHitZones 的说明）。
                InvalidateNativeHitZones();

                // 岛体物理左边界（背景形状 / 裁剪范围以它为准）
                float islandLeft = (WINDOW_WIDTH - currentWidth) / 2f;
                // 岛体物理右边界（背景形状 / 裁剪范围以它为准）
                float islandRight = islandLeft + currentWidth;
                float pluginReserve = toast == null && !CompositeModeEnabled ? GetPluginRowReserve() : 0f;
                string? nativeBuiltinId = CompositeModeEnabled ? null : GetNativeBuiltinId(media.IsActive && !SuppressMediaInIsland);
                int nativeOrderIndex = OrderIndexOf(nativeBuiltinId);
                float rightGroupW = 0f;
                float leftPluginBlock = 0f;
                float rightPluginBlock = pluginReserve;
                if (pluginReserve > 0f)
                {
                    MeasurePluginSides(nativeOrderIndex, out float leftGroupW, out rightGroupW);
                    leftPluginBlock = leftGroupW > 0f ? leftGroupW + PLUGIN_GAP : 0f;
                    rightPluginBlock = rightGroupW > 0f ? rightGroupW + PLUGIN_GAP : 0f;
                    // 有原生内容时，限制插件占用宽度以保留原生区域。
                    if (nativeBuiltinId != null)
                    {
                        float totalBlock = leftPluginBlock + rightPluginBlock;
                        float maxBlock = Math.Max(0f, currentWidth - MIN_NATIVE_AREA);
                        if (totalBlock > maxBlock + 0.5f) // 0.5px 容差：稳态下不会触发，别被浮点误差误判
                        {
                            float k = maxBlock / totalBlock;
                            leftPluginBlock *= k;
                            rightPluginBlock *= k;
                        }
                    }
                }
                float left = islandLeft + leftPluginBlock;
                float right = islandRight - rightPluginBlock;
                _compositeMediaRight = CompositeModeEnabled || pluginReserve > 0f ? right : -1f;

                float topY = IslandOutline.CapsuleOffset * styleProgress;

                // 实况窗：独立于主岛、画在岛体左侧，每帧先算布局与动画（插件 GetVisual 也在这里被调）。
                LiveWindowHost.Tick(topY, islandLeft, currentWidth, currentHeight);

                canvas.Save();
                // 整个画布向下平移，让内部所有元素自动完美适应居中
                canvas.Translate(0, topY);

                // 静默模式：整块岛围绕自身中心缩放（出现 = 从中心跳出放大，退场 = 缩回中心）。
                // 缩放与上面的 Translate 同属这一层 Save，末尾那一次 Restore 会把两者一起回滚，
                // 所以不需要新增 Save/Restore（新增反而会和 EndContents 的成对关系打架）。
                float silentScale = SilentScale;
                bool silentScaling = silentScale < 0.999f;
                if (silentScaling)
                {
                    float scaleCx = (islandLeft + islandRight) / 2f;
                    float scaleCy = currentHeight / 2f;
                    canvas.Translate(scaleCx, scaleCy);
                    canvas.Scale(silentScale, silentScale);
                    canvas.Translate(-scaleCx, -scaleCy);
                }

                // 图层只在「整块岛要淡出」时才需要：透明组的作用就是给内部所有像素乘一个 alpha。
                // 稳态 alpha=255 时这层是个恒等变换，但它仍然要为整张画布（2000×265，150% 缩放后
                // 3000×398 ≈ 4.8MB）开一层离屏、清空、再合成一遍 —— 每帧一次纯属白做。
                // 淡入淡出 / 穿透 / 隐藏动画期间照旧开层，观感完全不变。
                byte layerAlpha = (byte)(255 * PassthroughAlpha * FullHideAlpha);
                bool useLayer = layerAlpha < 255;
                if (useLayer)
                {
                    _layerPaint.Color = SKColors.White.WithAlpha(layerAlpha);
                    canvas.SaveLayer(_layerPaint);
                }

                _bgPath.Rewind();

                // 自动把四个圆角调到最大，动态计算插值半径
                // 限制灵动岛展开后的最大圆角为 20f，防止变成大圆球
                var (rTopX, rTopY, rBottom) = IslandOutline.Create(currentHeight, styleProgress);

                float w = 0.70710678f;

                _bgPath.MoveTo(islandLeft + rTopX, 0);
                _bgPath.ConicTo(islandLeft, 0, islandLeft, rTopY, w);
                _bgPath.LineTo(islandLeft, currentHeight - rBottom);
                _bgPath.ConicTo(islandLeft, currentHeight, islandLeft + rBottom, currentHeight, w);
                _bgPath.LineTo(islandRight - rBottom, currentHeight);
                _bgPath.ConicTo(islandRight, currentHeight, islandRight, currentHeight - rBottom, w);
                _bgPath.LineTo(islandRight, rTopY);
                _bgPath.ConicTo(islandRight, 0, islandRight - rTopX, 0, w);
                _bgPath.Close();

                // 发布给插件背景窗口：逻辑几何 + 宿主 HWND，插件据此贴到岛体背后。
                PublishIslandGeometry(new Plugins.IslandGeometry(
                    islandLeft, topY, currentWidth, currentHeight,
                    rTopX, rTopY, rBottom, styleProgress, GLOBAL_DPI, NotchWindow.InstanceHandle));

                // 插件背景：宿主背板 / 涂层一笔不画，内容、裁剪和命中照常走下面的流程。
                bool immersive = IslandImmersiveMode;
                bool rhythm = MediaRhythmEnabled;
                int material = immersive || rhythm ? 1 : _materialIndex;
                bool skipBackground = material == 3;
                bool rust = material == 4;
                bool acrylic = material == 1;
                int coverGeneration = media.CoverGeneration;
                // 沉浸模式：封面就是这块岛的「底」。实况窗接管媒体（SuppressMediaInIsland）、
                // 详情页打开、或者正在弹通知时，主岛仍然要拿同一张封面做背景 / 律动取色 ——
                // 通知只是内容换了一行，没理由把整块岛的沉浸底抽掉。
                bool mediaBackgroundVisible = (toast == null && IsMediaBackgroundVisible(media))
                    || (immersive && media.IsActive && media.ImmersiveArtwork != null);
                var cover = mediaBackgroundVisible ? media.ImmersiveArtwork : null;
                float rhythmFade = UpdateMediaRhythmFade(rhythm, mediaBackgroundVisible);
                int rhythmOpacity = rhythmFade > 0f ? MediaBackgroundOpacityPercent : 0;
                byte coverAlpha = UpdateImmersiveCoverFade(immersive, cover != null, coverGeneration);
                if (coverAlpha == 0 && (!immersive || media.ImmersiveArtwork == null || ImmersiveCoverOpacity == 0))
                    ClearImmersiveArtwork();
                bool rhythmUnderTint = acrylic && coverAlpha == 0;
                var backdrop = acrylic || rust ? AcrylicBackdrop : null;
                var source = AcrylicBackdropSrc;
                var destination = new SKRect(islandLeft, 0f, islandRight, currentHeight);
                // 映射覆盖区扩展为「岛体 ∪ 气泡包围盒 ∪ 实况窗面板」（画布坐标）：
                // 气泡与展开面板都在岛体左右外侧，玻璃采样它们下方的桌面 —— src 按岛体比例线性外推（映射是线性的）。
                float mapL = islandLeft, mapR = islandRight;
                var liveFrame = LiveWindowHost.Frame;
                if (liveFrame.PanelVisible)
                {
                    if (liveFrame.PanelRect.Width >= 1f)
                    {
                        mapL = MathF.Min(mapL, liveFrame.PanelRect.Left);
                        mapR = MathF.Max(mapR, liveFrame.PanelRect.Right);
                    }
                    if (liveFrame.PanelRevealRect.Width >= 1f)
                    {
                        mapL = MathF.Min(mapL, liveFrame.PanelRevealRect.Left);
                        mapR = MathF.Max(mapR, liveFrame.PanelRevealRect.Right);
                    }
                }
                for (int i = 0; i < liveFrame.Count; i++)
                {
                    var r = liveFrame.Items[i].Rect;
                    if (liveFrame.Items[i].Alpha < 16 || r.Width < 1f) continue;
                    mapL = MathF.Min(mapL, r.Left);
                    mapR = MathF.Max(mapR, r.Right);
                }
                // 与抓屏侧同口径的 48px 余量：气泡右缘贴覆盖区边缘时，模糊 filter 的采样半径
                // 会超出背板位图 → 边缘外发黑（日志实锤 cover=[955,1045] 恰贴气泡右缘）。
                mapL -= 48f;
                mapR += 48f;
                float kxMap = currentWidth > 1f ? source.Width / currentWidth : 0f;
                var mappedSrc = new SKRect(
                    source.Left - (islandLeft - mapL) * kxMap,
                    source.Top,
                    source.Right + (mapR - islandRight) * kxMap,
                    source.Bottom);
                UpdateBackdropCanvasMapping(backdrop != null, mapL, mapR - mapL, currentHeight, mappedSrc);

                if (skipBackground)
                {
                    // 没有背板也照常建主题色亮度网格，文字 / 插件逐元素取色不受影响。
                    BeginToneGrid(canvas, null, destination, source, 0);
                }
                else
                {
                    bool glassDrawn = false;
                    if (backdrop != null)
                    {
                        float flare = Math.Max(0f, -rTopX);
                        var acrylicSource = source;
                        acrylicSource.Inflate(flare * source.Width / Math.Max(1f, currentWidth), 0f);
                        canvas.Save();
                        canvas.ClipPath(_bgPath, SKClipOperation.Intersect, true);
                        var expanded = new SKRect(islandLeft - flare, 0f, islandRight + flare, currentHeight);
                        SKBitmap? refracted = null;
                        if (rust)
                        {
                            try
                            {
                                float topRadius = flare > 0f ? 0f : Math.Max(1f, rTopY);
                                float bottomRadius = Math.Max(1f, rBottom);
                                refracted = LiquidRustRenderer.Compose(backdrop, GlassMaterial.BackdropVersion, acrylicSource, expanded.Width, currentHeight,
                                    topRadius, bottomRadius, flare);
                            }
                            catch (Exception ex)
                            {
                                long now = Environment.TickCount64;
                                if (now - _lastGlassErrorMs >= 5000)
                                {
                                    _lastGlassErrorMs = now;
                                    Logger.Error("[液态玻璃] 折射合成失败，使用原始背板", ex);
                                }
                            }
                        }
                        if (rust && refracted == null && Environment.TickCount64 - _lastGlassErrorMs >= 5000)
                        {
                            _lastGlassErrorMs = Environment.TickCount64;
                            Logger.Warn("[液态玻璃] 合成返回空：" + LiquidRustRenderer.DebugState);
                        }
                        if (refracted != null)
                        {
                            canvas.DrawBitmap(refracted, expanded, _acrylicPaint);
                            glassDrawn = true;
                        }
                        else
                        {
                            // src 越界夹取：窗口长高时抓屏图像滞后，出界采样发黑（详情页黑层同源）。
                            // 夹回位图范围并按同一比例收缩目标矩形，缺口由下方涂层兜底。
                            float imgR2 = backdrop.Width, imgB2 = backdrop.Height;
                            float sL2 = MathF.Max(0f, acrylicSource.Left), sT2 = MathF.Max(0f, acrylicSource.Top);
                            float sR2 = MathF.Min(imgR2, acrylicSource.Right), sB2 = MathF.Min(imgB2, acrylicSource.Bottom);
                            if (sR2 - sL2 >= 1f && sB2 - sT2 >= 1f)
                            {
                                float sw2 = acrylicSource.Width, sh2 = acrylicSource.Height;
                                float eL = expanded.Left + (sL2 - acrylicSource.Left) / sw2 * expanded.Width;
                                float eR = expanded.Right - (acrylicSource.Right - sR2) / sw2 * expanded.Width;
                                float eT = expanded.Top + (sT2 - acrylicSource.Top) / sh2 * expanded.Height;
                                float eB = expanded.Bottom - (acrylicSource.Bottom - sB2) / sh2 * expanded.Height;
                                canvas.DrawImage(backdrop, new SKRect(sL2, sT2, sR2, sB2),
                                    new SKRect(eL, eT, eR, eB), _acrylicPaint);
                            }
                        }
                        canvas.Restore();
                    }

                    if (rhythmUnderTint && rhythmOpacity > 0)
                        DrawMediaRhythm(canvas, cover, media.IsPlaying, bars, rhythmOpacity, rhythmFade);

                    BeginToneGrid(canvas, backdrop, destination, source, material);
                    if (rust && ThemeMode == 2)
                    {
                        bool hasGlassTone = glassDrawn && LiquidRustRenderer.HasLuminance;
                        UpdateGlassTextTone(hasGlassTone ? LiquidRustRenderer.GlassLuminance
                            : (int)MathF.Round(ToneGridAverage * 255f), hasGlassTone || (backdrop != null && PluginToneReady));
                    }
                    if (rust && !glassDrawn)
                        GlassMaterial.DrawCoating(canvas, _bgPath, _paletteIsLight, 1f, GlassMaterial.BackdropReady,
                            interactiveIsland: FullHideAlpha >= 0.99f
                                && (!PassthroughModeEnabled || NotchWindow._isPassthroughAwake));
                    else if (rust && ThemeMode != 2)
                        GlassMaterial.DrawManualThemeTint(canvas, _bgPath, _paletteIsLight);
                    // Rust 玻璃已画时不能掉进 !rust 的实体底分支——否则白色 _bgPaint 会整块盖掉玻璃。
                    else if (!rust)
                    {
                        // DWM 背板与前景 HWND 分开合成。零色调时给前景保留最小的命中 alpha。
                        bool needsAcrylicHitArea = acrylic && NativeAcrylic.IsSupported && _bgPaint.Color.Alpha == 0
                            && FullHideAlpha >= 0.99f && (!PassthroughModeEnabled || NotchWindow._isPassthroughAwake);
                        canvas.DrawPath(_bgPath, needsAcrylicHitArea ? _nativeAcrylicHitPaint : _bgPaint);
                    }
                }

                if (cover != null && coverAlpha > 0)
                    DrawImmersiveArtwork(canvas, cover, coverAlpha, coverGeneration);

                if (!rhythmUnderTint && rhythmOpacity > 0)
                {
                    // 叠加封面或恢复原材质时，在新背景上保留律动，同时保留亚克力叠色原有的衰减。
                    float acrylicTransmission = 1f - (AcrylicTintMaxAlpha * AcrylicBgOpacity / 4) / 255f;
                    DrawMediaRhythm(canvas, cover, media.IsPlaying, bars, rhythmOpacity,
                        acrylic ? rhythmFade : rhythmFade * acrylicTransmission,
                        blobTransmission: acrylic ? acrylicTransmission : 1f);
                }

                canvas.Save();
                canvas.ClipPath(_bgPath, SKClipOperation.Intersect, true);

                byte alpha = (byte)(255 * startupProgress * transitionAlpha);
                // 诊断：启动淡入早已结束、内容却仍近乎全透明 —— 只可能是状态机在反复重置
                // （每次状态切换都把 _stateChangeTime 刷成「现在」，transitionAlpha 就永远起不来）。
                // 这一档的表现正是「岛还在，里面的文字和组件全都不显示」，留一行证据便于对时间点。
                if (alpha < 8 && startupProgress > 0.99f)
                {
                    long tA = Environment.TickCount64;
                    if (tA - _alphaDiagMs >= 2000)
                    {
                        _alphaDiagMs = tA;
                        Logger.Warn($"[渲染] 内容透明度只有 {alpha}/255"
                            + $"（startupProgress={startupProgress:F2} transitionAlpha={transitionAlpha:F2}"
                            + $" PassthroughAlpha={PassthroughAlpha:F2} FullHideAlpha={FullHideAlpha:F2}），"
                            + "岛内元素会整体不可见");
                    }
                }
                float textOffsetY = 0f;

                // 仅恢复原版代码中软件刚启动时的位移，不影响状态切换
                if ((!media.IsActive || SuppressMediaInIsland) && startupProgress < 1f)
                {
                    textOffsetY = (1f - startupProgress) * 15f;
                }

                SKColor currentA = _currentTextColor.WithAlpha(alpha);
                SKColor subA = _currentSubTextColor.WithAlpha(alpha);

                _titlePaint.Color = currentA;
                _bodyPaint.Color = subA;
                _textPaint.Color = currentA;
                _timePaint.Color = currentA;
                _datePaint.Color = subA;
                _mediaIconPaint.Color = currentA;
                _barPaint.Color = currentA;
                _highQualitySampling.Color = SKColors.White.WithAlpha(alpha); // 同步作用于图片图标
                // Toast 消息通知
                if (toast != null)
                {
                    InvalidateDetailHitArea();
                    DrawToastLayer(canvas, toast, left, right, currentHeight);
                    EndContents(canvas, useLayer);   // 裁切 + 透明层
                    canvas.Restore();                // Translate
                    LiveWindowRenderer.Draw(canvas);
                    return;
                }

                // 插件详情页（右键展开）
                var detailPage = Plugins.PluginManager.Instance.Host.ActiveDetailPage;
                if (detailPage != null && !_detailBroken)
                {
                    DrawDetailPage(canvas, detailPage, left, currentHeight, currentWidth, alpha, textOffsetY, bars,
                        _pluginMouseX, _pluginMouseY - topY);
                    EndContents(canvas, useLayer);   // 1. 裁切 2. 透明层
                    canvas.Restore();                // 3. 恢复最外层的 Translate 画布平移
                    LiveWindowRenderer.Draw(canvas);
                    return;
                }

                // 媒体控制与待机状态
                if (media.IsActive)
                    UpdateMediaState(media);
                UpdateClockCache();

                // 自定义组合模式 / 原生布局
                if (!SuppressMediaInIsland && (!SilentActive || SilentMode.MediaImportantEnabled) && IsMediaPanelShowing(media, currentHeight))
                    DrawMediaControl(canvas, media, isHovered, bars,
                        new MediaBlockGeometry(left, left, right), currentHeight, textOffsetY, alpha);
                else if (CompositeModeEnabled)
                    DrawCompositeLayout(canvas, media, isHovered, bars, left, currentWidth, currentHeight, topY, textOffsetY, alpha);
                else
                    DrawNativeLayout(canvas, media, isHovered, bars, left, right,
                        currentHeight, textOffsetY, alpha);

                // ---- 插件组件行（非组合模式） ----
                if (!CompositeModeEnabled && pluginReserve > 0f)
                {
                    if (leftPluginBlock > 0f)
                    {
                        // 插件行只跟着边缘一起平移，不会自己额外挪动。
                        //    插件是随岛体长大从两侧滑入的。
                        var leftOrder = Plugins.PluginManager.Instance.Host.ContentOrder;
                        canvas.Save();
                        canvas.ClipRect(new SKRect(islandLeft, 0f, left, currentHeight));
                        float lx = islandLeft + PLUGIN_GAP;
                        for (int i = 0; i < nativeOrderIndex && i < leftOrder.Count; i++)
                        {
                            string item = leftOrder[i];
                            if (Plugins.BuiltinWidgets.IsBuiltin(item)) continue;
                            lx = DrawPluginWidgets(canvas, item, lx, currentHeight, alpha, textOffsetY, bars, _pluginMouseX, _pluginMouseY - topY);
                        }
                        canvas.Restore();
                    }
                    if (rightGroupW > 0f)
                    {
                        canvas.Save();
                        canvas.ClipRect(new SKRect(right, 0f, islandRight, currentHeight));
                        DrawPluginWidgets(canvas, null, islandRight - rightGroupW, currentHeight, alpha, textOffsetY, bars, _pluginMouseX, _pluginMouseY - topY);
                        canvas.Restore();
                    }
                }

                EndContents(canvas, useLayer);   // 1. 裁切 2. 透明层：本体内部渲染到此彻底完结，任何阴影/遮罩随之消失
                // 独立于本体之外，绘制隐形物理热区与极速渐变唤醒按钮。
                // 手动隐藏时连唤醒按钮一起收掉：此时「唤回」只认全局快捷键与托盘菜单，
                // 屏幕上不该再留一颗亮着的小圆（那就不叫隐藏了）。
                if (!IslandHidden && !FullPassthroughActive
                    && ((PassthroughModeEnabled && PassthroughAlpha < 0.99f) || FullHideAlpha < 0.99f))
                    DrawWakeButton(canvas, currentHeight);

                canvas.Restore(); // 3. 恢复最外层的 Translate 画布平移

                // 实况窗画在主岛之上（画布已回基线）：气泡在岛体左侧，右键展开的面板也由它接管。
                LiveWindowRenderer.Draw(canvas);
            }
            finally
            {
                // 本帧的命中几何到此才是完整的：整体发布给输入线程。
                PublishHitZones();
                Monitor.Exit(_renderLock);
            }
        }

        /// <summary>
        /// 收尾岛体内部的「裁切层 + 透明层」。两个 Restore 是否成对取决于本帧有没有开透明层
        /// （见 Draw 里 useLayer 的说明）—— 稳态 alpha=255 时那层是恒等的，直接跳过。
        /// </summary>
        private static void EndContents(SKCanvas canvas, bool layered)
        {
            canvas.Restore();          // ClipPath 裁切
            if (layered) canvas.Restore();   // 透明层
        }

    }
}
