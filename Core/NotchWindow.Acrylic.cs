using SkiaSharp;
using System.Numerics;
using Windows.System;

namespace NotchPeninsula
{
    public partial class NotchWindow
    {
        // 渲染线程独占的一份背板引用：只有它能释放，避免和后台线程抢着析构
        private SKImage? _acrylicOwned;
        private NativeAcrylic? _nativeAcrylic;
        private DispatcherQueueController? _acrylicDispatcher;
        private bool _nativeAcrylicFailed;
        private int _lastNativeMaterial = -1;

        private static bool UsesLegacyAcrylic => !NativeAcrylic.IsSupported && Renderer.IslandAcrylic;

        private void PresentNativeBackdrop(int x, int y)
        {
            if (!NativeAcrylic.IsSupported) return;

            int material = Renderer.IslandMaterialIndex;
            if (_lastNativeMaterial != material)
            {
                _lastNativeMaterial = material;
                // 切回亚克力时重新建立 DWM 背板，包括宿主创建成功但没有出图的情况。
                ReleaseNativeBackdrop();
                _nativeAcrylicFailed = false;
            }

            // 透明度档位只调整前景色调，原生背板随岛体的隐藏和穿透动画淡出。
            float opacity = Renderer.FullHideAlpha * Renderer.PassthroughAlpha;
            // 静默模式是「缩向中心」，不走 FullHideAlpha —— 而亚克力背板是 DWM 合成的，
            // 不跟着 Skia 画布一起缩，所以必须自己乘 SilentScale：
            // 否则岛缩没后，原位置会留一块空白的亚克力矩形（实体材质 / 液态玻璃都画在画布里，没这问题）。
            if (Renderer.SilentActive) opacity *= Math.Clamp(Renderer.SilentScale, 0f, 1f);
            if (material != 1 || _nativeAcrylicFailed || opacity <= 0.001f
                || _currentWidth * _dpiScale < 1f || _currentHeight * _dpiScale < 1f)
            {
                HideNativeBackdrop();
                return;
            }

            try
            {
                bool newHost = _nativeAcrylic == null;
                _acrylicDispatcher ??= NativeAcrylic.CreateDispatcher();
                _nativeAcrylic ??= new NativeAcrylic(_hwnd);

                // 与 Renderer.Draw 的胶囊使用同一帧尺寸和逻辑坐标。
                var outline = IslandOutline.Create(_currentHeight, _currentStyleProgress);
                float left = (Renderer.WINDOW_WIDTH - _currentWidth) / 2f * _dpiScale;
                float top = IslandOutline.CapsuleOffset * _currentStyleProgress * _dpiScale;
                var size = new Vector2(_currentWidth, _currentHeight) * _dpiScale;
                float flare = outline.Flare * _dpiScale;
                int leftPx = (int)MathF.Floor(left - flare);
                int topPx = (int)MathF.Floor(top);
                int rightPx = (int)MathF.Ceiling(left + size.X + flare);
                int bottomPx = (int)MathF.Ceiling(top + size.Y);
                var offset = new Vector2(left - leftPx, top - topPx);
                var scaledOutline = new IslandOutline(outline.TopX * _dpiScale, outline.TopY * _dpiScale, outline.Bottom * _dpiScale);
                _nativeAcrylic.Present(_hwnd, x + leftPx, y + topPx, rightPx - leftPx, bottomPx - topPx,
                    offset, size, scaledOutline, _currentStyleProgress == 1f, opacity);
                if (newHost) Logger.Info("[亚克力] 已建立 Windows Composition 背板宿主");
            }
            catch (Exception ex)
            {
                _nativeAcrylicFailed = true;
                Logger.Error("[背景材质] Windows Composition 宿主失败，使用色调兜底", ex);
                ReleaseNativeBackdrop();
            }
        }

        private void ReleaseNativeBackdrop()
        {
            var backdrop = _nativeAcrylic;
            _nativeAcrylic = null;
            try { backdrop?.Dispose(); }
            catch (Exception ex) { Logger.Error("[背景材质] 释放 Composition 宿主失败", ex); }
        }

        private void HideNativeBackdrop()
        {
            _nativeAcrylic?.Hide();
        }

        private bool _acrLogged;
        private bool _legacyCaptureActive;
        private bool _legacyCaptureGlass;
        private float _captureOriginX, _captureOriginY, _captureScale;
        private long _legacyFirstCaptureMs;
        private bool _legacyRefreshedAfterStartup;
        // 背板自愈用：最近一次看到的背板版本号 + 它的时间戳（见 SyncIslandBackdrop）
        private int _lastBackdropVer = -1;
        private long _lastBackdropVerMs;

        // 记录抓屏路径的无效目标。
        private long _backdropSkipMs;
        private string _backdropSkipWhy = "";

        // 额外遮罩（详情页面板 + 实况窗气泡）的 flat 缓冲：渲染线程独占，稳态零分配。
        private static readonly float[] _extraMaskScratch = new float[IslandBackdrop.MaxExtraMaskRects * 4];

        private void LogBackdropSkip(string why)
        {
            long now = Environment.TickCount64;
            if (why == _backdropSkipWhy && now - _backdropSkipMs < 5000) return;
            _backdropSkipWhy = why;
            _backdropSkipMs = now;
            Logger.Warn($"[背板] 跳过抓屏：{why}");
        }

        // 亚克力背板：抓的是【整个画布框 ∩ 屏幕】，不是当前胶囊框。
        // 这样胶囊变大变小（悬停展开 / 待机↔媒体切换）时只挪源矩形，完全不用重抓 —— 尺寸变换期间的闪烁就没了。
        // 渲染线程这里只写「要抓哪块」+「岛体占哪块」+ 取成品，真正的抓屏在 NPS-Backdrop 线程上（屏幕读取要 20ms 量级）。
        private void SyncIslandBackdrop()
        {
            // 显示器拓扑刚变化时（WM_DISPLAYCHANGE 把 _cachedMonitorIndex 置 -1），
            // UpdateWindow 还没跑（它在本帧更后面），但抓取矩形马上要用 _cachedMonitor*。
            // 先在这里重算一次，否则会把旧显示器的坐标喂给抓屏线程。
            if (NeedsMonitorRefresh()) UpdateMonitorBounds();

            bool glass = Renderer.IslandGlassFamily;
            // 预开启状态：岛体可能因「鼠标在实况窗上」淡出，但背板恰恰要在这时候按面板需求高度预抓。
            // 三类入口都必须算进来：① 媒体面板（HasOpenPanel）② 悬停实况窗气泡 ③ 插件详情页
            // （HasActiveDetailPage，走 Renderer.ActiveDetailHeight；右键展开前必有岛体悬停）。
            // 少算任何一类，预抓屏就整段空转，展开动画追不上补抓 → 玻璃断档。
            bool preopen = glass && (LiveWindowHost.HasOpenPanel || _isOverLiveWindow
                || Renderer.HasActiveDetailPage || _isHovered);
            if ((!glass && !UsesLegacyAcrylic) || (Renderer.FullHideAlpha < 0.5f && !preopen))
            {
                if (_legacyCaptureActive)
                {
                    _legacyCaptureActive = false;
                    IslandBackdrop.SetTarget(0, 0, 0, 0);
                    IslandBackdrop.ClearMask();
                    IslandBackdrop.SetMode(false);
                    IslandBackdrop.Expire();
                    Renderer.AcrylicBackdrop = null;
                    _acrylicOwned?.Dispose();
                    _acrylicOwned = null;
                    GlassMaterial.BackdropReady = false;
                    if (_legacyCaptureGlass) LiquidGlass.Invalidate();
                }
                return;
            }
            if (!_legacyCaptureActive || _legacyCaptureGlass != glass)
            {
                IslandBackdrop.SetTarget(0, 0, 0, 0);
                IslandBackdrop.Expire();
                IslandBackdrop.SetMode(glass);
                _acrLogged = false;
                Renderer.AcrylicBackdrop = null;
                _acrylicOwned?.Dispose();
                _acrylicOwned = null;
                GlassMaterial.BackdropReady = false;
                if (_legacyCaptureGlass) LiquidGlass.Invalidate();
                _legacyCaptureGlass = glass;
                _legacyCaptureActive = true;
            }
            if (glass)
            {
                GlassMaterial.SyncCaptureSettings();
                if (IslandBackdrop.TakeGlassWake()) LiquidGlass.Invalidate();
            }

            // 岛体画布比屏幕宽：中心对齐屏幕中心后，画布两侧各挂出屏幕外一截（给展开/滑动留余量）。
            // ⚠️ 抓取矩形必须与屏幕求交，否则会把屏幕外的黑一起抓下来 → 背板全黑 = 亚克力「消失」。
            //    （真凶实证：app.log 出现过 屏幕矩形=(-663,0,4399,483) 背板平均 RGB=(0,0,0)）
            int dstX = _cachedMonitorX + (_cachedMonitorWidth - _scaledWidth) / 2;
            int dstY = _cachedMonitorY + (int)(Renderer.IslandBaseY * _dpiScale) + (int)_currentY;

            // 抓取矩形只认**静态基准位置**，不跟 _currentY（滑动/下沉动画的偏移）。
            // 实测启动时 _currentY 会卡在 500 左右，矩形跟着跑到 (0,510) 抓到屏幕中部，
            // 玻璃拿到的是一块错位画面 —— 看着就是"没渲染，手动点一下才正常"。
            int capBaseY = _cachedMonitorY + (int)(Renderer.IslandBaseY * _dpiScale);
            int capX = Math.Max(_cachedMonitorX, dstX);
            int capY = Math.Max(_cachedMonitorY, capBaseY);
            int capW = Math.Min(_cachedMonitorX + _cachedMonitorWidth, dstX + _scaledWidth) - capX;
            int capH = Math.Min(_cachedMonitorY + _cachedMonitorHeight, capBaseY + _scaledHeight) - capY;
            // 详情页面板展开/收起期间：抓屏高度按「面板完全展开需要的高度」一次到位，
            // 不跟动画中的窗口高度逐帧追赶 —— 旧背板追不上新几何时，玻璃只能退涂层（观感断档）
            // 或越界采样发黑。一次抓到位后，岛体/面板向下生长的部分落在「抓屏时刻还是真桌面」的
            // 图像行上，全程真玻璃；目标矩形不变，抓屏线程也不会反复重抓。
            if (preopen)
            {
                // 展开前就按「完全展开需要的高度」预抓屏 ——
                // 动画 340ms（ease-out 140ms 已完成 80%），事后补抓永远追不上；
                // 提前抓到位，展开第一帧就有玻璃可采样。
                // 高度取三类入口需求的最大值：媒体面板高度 / 插件详情页高度（MAX_WINDOW_HEIGHT 已含
                // ActiveDetailHeight+45）/ 记住的面板高度，避免只按折叠态抓导致越界。
                float panelH = Math.Max(
                    LiveWindowHost.HasOpenPanel ? LiveWindowHost.RequiredWindowHeight
                        : LiveWindowHost.CachedPanelRequiredHeight,
                    Renderer.HasActiveDetailPage ? Renderer.MAX_WINDOW_HEIGHT : 0f);
                float neededH = Math.Max(_currentHeight + 60f, panelH + 64f);
                int rowsNeeded = Math.Min(_cachedMonitorY + _cachedMonitorHeight - capY,
                    (int)MathF.Ceiling(neededH * _dpiScale));
                if (rowsNeeded > capH)
                {
                    capH = rowsNeeded;
                }
            }
            if (glass && IslandBackdrop.DxgiAllowed && DxgiBackdrop.Available)
            {
                float needed = Math.Max(_currentHeight + 60f, LiveWindowHost.RequiredWindowHeight + 64f);
                int rows = Math.Max(120, (int)MathF.Ceiling(needed * _dpiScale));
                int dxgiCap = (rows + 31) / 32 * 32;
                // 预抓屏（上面 preopen 分支）已经按展开后的需求抬高 capH，这里绝不能再压回
                // 折叠态高度 —— 上一版就是被这一刀切回 128，导致详情页面板展开时 src 越界、
                // 玻璃退涂层断档。取最大值：DXGI 只负责抬高下限，不覆盖预抓结果。
                capH = Math.Max(capH, dxgiCap);
            }

            // 交矩形与胶囊尺寸无关 → 胶囊变大变小只挪源矩形，不重抓，尺寸变换期间不闪
            if (capW < 16 || capH < 16)
            {
                LogBackdropSkip($"抓取矩形无效 {capW}x{capH}@({capX},{capY}) 屏幕={_cachedMonitorX},{_cachedMonitorY},{_cachedMonitorWidth}x{_cachedMonitorHeight} dpi={_dpiScale:F2}");
                IslandBackdrop.SetTarget(0, 0, 0, 0);
                IslandBackdrop.ClearMask();
                return;
            }

            // 胶囊在屏幕上的物理矩形：抓屏线程要靠它把岛体自己从背板里抹掉。
            // ⚠️ 遮罩一律记【屏幕物理像素】。换成图像坐标就必须借 LastScale/LastOrigin，
            //    而那两个值在首帧还没产出过图、是默认的 1/12，于是遮罩只有 1/12 大小、位置也不对，
            //    岛体自己原封不动留在背板里；玻璃的源矩形又正好是岛体那块 ⇒ 玻璃采到自己的输出，
            //    45/46 的灰度成了不动点（"无法透过玻璃看到后面，点一下质量档才好"就是这么来的）。
            float left = (Renderer.WINDOW_WIDTH - _currentWidth) / 2f;
            float topY = IslandOutline.CapsuleOffset * _currentStyleProgress;
            float islandX = dstX + left * _dpiScale;
            float islandY = dstY + topY * _dpiScale;
            float islandW = _currentWidth * _dpiScale;
            float islandH = _currentHeight * _dpiScale;

            // 刘海模式顶角向外张开的那两块角料也属于岛体：玻璃会在那里采样，
            // 遮罩必须一起盖住，否则 GDI 那条线会把岛体自己的像素留在背板里（玻璃采到自己上一帧的输出）。
            float flare = IslandOutline.Create(_currentHeight, _currentStyleProgress).Flare * _dpiScale;

            // 先告诉抓屏线程「岛体占哪块」（抓完要把这块抹掉），再给抓取矩形 —— 顺序反了首帧可能抓到没抹的
            IslandBackdrop.SetMask(islandX - flare, islandY, islandX + islandW + flare, islandY + islandH);

            // 实况窗（详情页面板 + 左侧气泡）也要计入遮罩，口径同样是屏幕物理像素。
            {
                var liveFrame = LiveWindowHost.Frame;
                // 面板没展开时先把「面板区域还是纯桌面」的这一帧背板存一份，供面板展开后做逐元素明暗。
                if (!liveFrame.PanelVisible) Renderer.SnapshotPanelToneBackdrop(Renderer.AcrylicBackdrop);
                var extra = _extraMaskScratch;
                int n = 0;
                if (liveFrame.PanelVisible && liveFrame.PanelRect.Width > 1f && liveFrame.PanelRect.Height > 1f)
                {
                    var pr = liveFrame.PanelRect;
                    extra[n++] = dstX + pr.Left * _dpiScale;
                    extra[n++] = dstY + pr.Top * _dpiScale;
                    extra[n++] = dstX + pr.Right * _dpiScale;
                    extra[n++] = dstY + pr.Bottom * _dpiScale;
                }
                for (int i = 0; i < liveFrame.Count && n + 4 <= extra.Length; i++)
                {
                    ref readonly var item = ref liveFrame.Items[i];
                    if (item.Alpha < 16 || item.Rect.Width < 1f || item.Rect.Height < 1f) continue;
                    var r = item.Rect;
                    extra[n++] = dstX + r.Left * _dpiScale;
                    extra[n++] = dstY + r.Top * _dpiScale;
                    extra[n++] = dstX + r.Right * _dpiScale;
                    extra[n++] = dstY + r.Bottom * _dpiScale;
                }
                IslandBackdrop.SetExtraMasks(extra.AsSpan(0, n));
            }

            // 气泡组与实况窗面板包围盒并入抓取矩形（用户实测「滑行中右半黑」）：气泡/面板在岛体左右外侧，
            // 玻璃要采样它们下方的桌面 —— 抓屏区不含它们的话采样出图必发黑。
            {
                var lf = LiveWindowHost.Frame;
                float bL = float.MaxValue, bR = float.MinValue;
                if (lf.PanelVisible)
                {
                    if (lf.PanelRect.Width >= 1f)
                    {
                        bL = MathF.Min(bL, lf.PanelRect.Left);
                        bR = MathF.Max(bR, lf.PanelRect.Right);
                    }
                    if (lf.PanelRevealRect.Width >= 1f)
                    {
                        bL = MathF.Min(bL, lf.PanelRevealRect.Left);
                        bR = MathF.Max(bR, lf.PanelRevealRect.Right);
                    }
                }
                for (int i = 0; i < lf.Count; i++)
                {
                    ref readonly var it = ref lf.Items[i];
                    if (it.Alpha < 16 || it.Rect.Width < 1f) continue;
                    bL = MathF.Min(bL, it.Rect.Left);
                    bR = MathF.Max(bR, it.Rect.Right);
                }
                if (bL <= bR)
                {
                    // 余量 48px：气泡遮罩的「四方向参考边」必须落在真实桌面上 ——
                    // 贴着抓屏边缘的话 hasL/hasR 缺失，FillSoft 会用全图平均色兜底（偏暗 → 遮罩块半边发黑）。
                    // 32px 网格对齐：气泡滑行时抓屏矩形只在跨格时变化，降低重抓频率（缓解卡顿）。
                    float bScrL = dstX + bL * _dpiScale;
                    float bScrR = dstX + bR * _dpiScale;
                    int extL = Math.Max(_cachedMonitorX, ((int)MathF.Floor(bScrL) - 48) & ~31);
                    int extR = Math.Min(_cachedMonitorX + _cachedMonitorWidth, ((int)MathF.Ceiling(bScrR) + 48 + 31) & ~31);
                    if (extL < capX) { capW += capX - extL; capX = extL; }
                    if (extR > capX + capW) capW = extR - capX;
                }
            }

            // 贴图用的源矩形按【实际产出图】的比例与原点换算
            IslandBackdrop.SetTarget(capX, capY, capW, capH);

            var fresh = IslandBackdrop.TakePending();
            if (fresh != null)
            {
                if (fresh.Glass != glass) fresh.Image.Dispose();
                else
                {
                    _acrylicOwned?.Dispose();
                    _acrylicOwned = fresh.Image;
                    _captureOriginX = fresh.X;
                    _captureOriginY = fresh.Y;
                    _captureScale = fresh.Scale;
                    Renderer.AcrylicBackdrop = fresh.Image;
                    GlassMaterial.BackdropReady = glass;
                    GlassMaterial.BackdropVersion = fresh.Version;
                    _backdropPublishMs = fresh.PublishMs;
                    if (!_acrLogged)
                    {
                        _acrLogged = true;
                        Logger.Info($"[{(glass ? "液态玻璃" : "亚克力")}] 渲染侧拿到背板 {fresh.Image.Width}x{fresh.Image.Height}");
                    }
                }
            }

            int version = IslandBackdrop.Version;
            long now = Environment.TickCount64;
            if (!_legacyRefreshedAfterStartup)
            {
                if (_legacyFirstCaptureMs == 0) _legacyFirstCaptureMs = now;
                if (now - _legacyFirstCaptureMs >= 400 && Renderer.FullHideAlpha >= 0.9f
                    && Math.Abs(_currentY) < 0.5f)
                {
                    _legacyRefreshedAfterStartup = true;
                    IslandBackdrop.Expire();
                }
            }

            if (version != _lastBackdropVer)
            {
                _lastBackdropVer = version;
                _lastBackdropVerMs = now;
            }
            else if (now - _lastBackdropVerMs > 15000 && IslandBackdrop.CaptureFailStreak >= 3)
            {
                _lastBackdropVerMs = now;
                Logger.Warn($"[背板] 15 秒没有新背板且抓屏连续失败 {IslandBackdrop.CaptureFailStreak} 次，重建背板");
                IslandBackdrop.Expire();
            }

            Renderer.AcrylicBackdropSrc = new SKRect(
                (islandX - _captureOriginX) * _captureScale, (islandY - _captureOriginY) * _captureScale,
                (islandX + islandW - _captureOriginX) * _captureScale, (islandY + islandH - _captureOriginY) * _captureScale);
        }

        // 设置面板切材质 / 换主题后调用（UI 线程）：标记过期，后台线程下一轮重抓
        public static void RequestAcrylicRebuild()
        {
            if (UsesLegacyAcrylic || Renderer.IslandGlassFamily) IslandBackdrop.Expire();
        }

        private static void ShutdownIslandBackdrop() => IslandBackdrop.Stop();
    }
}
