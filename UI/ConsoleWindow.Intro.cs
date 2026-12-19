using System;
using System.Collections.Generic;
using System.Diagnostics;
using SkiaSharp;

namespace NotchPeninsula
{
    public partial class ConsoleWindow
    {
        // 窗口内覆盖层：品牌分镜与新手引导都画在设置窗口自己的画布上，
        // 不再另开全屏 / 独立窗口。
        //
        // 阶段：0 = 无；1 = 品牌分镜；2 = 新手引导。
        private int _introStage;
        private long _introStartTicks;          // 本阶段开始的单调时钟（Environment.TickCount64）
        private long _introStartTs;             // 品牌分镜开始的 Stopwatch 时间戳（亚毫秒级推进动画进度）
        private bool _introWithOnboarding;      // 分镜播完后是否接力进入新手引导
        private OnboardingWindow? _onboarding;  // 内嵌形态的引导（阶段 2 使用）
        private SKImage? _introLogo;            // 分镜用的 logo（懒建一次，随窗口释放）
        private SKSurface? _introZoomSurface;   // 收尾放大用的离屏画布（懒建，收场即释放）
        private int _introZoomW, _introZoomH;
        private SKRoundRect? _introClipRr;      // 覆盖层圆角裁切形状（尺寸不变时复用）
        private float _introClipW, _introClipH;

        // ── 真机逐帧追踪（-introtrace）────────────────────────────────
        // 离屏基准只能量到 Skia 的绘制耗时，量不到 UpdateLayeredWindow 的整窗提交与
        // DWM 合成；「某一帧顿一下」只能在这条链路上抓。播放结束时汇总成一条日志，
        // 把「间隔 / 绘制 / 提交」三个数分开列，慢在哪一环一目了然。
        private static bool _introTrace;
        private readonly List<(float T, int Gap, int Draw, int Submit)> _introTraceRows = new(720);
        private long _introTracePrevMs;

        internal static void EnableIntroTrace() => _introTrace = true;

        private void NoteIntroFrame(long drawStartTs, long submitStartTs)
        {
            long endTs = Stopwatch.GetTimestamp();
            double drawMs = (submitStartTs - drawStartTs) * 1000.0 / Stopwatch.Frequency;
            double submitMs = (endTs - submitStartTs) * 1000.0 / Stopwatch.Frequency;

            long now = Environment.TickCount64;
            int gap = _introTracePrevMs == 0 ? 0 : (int)(now - _introTracePrevMs);
            _introTracePrevMs = now;

            float t = BrandIntro.Seconds <= 0
                ? 1f
                : (float)Math.Clamp((Stopwatch.GetTimestamp() - _introStartTs)
                                    / (BrandIntro.Seconds * Stopwatch.Frequency), 0, 1);
            _introTraceRows.Add((t, gap, (int)Math.Round(drawMs), (int)Math.Round(submitMs)));
        }

        private void FlushIntroTrace()
        {
            if (!_introTrace || _introTraceRows.Count == 0) { _introTraceRows.Clear(); return; }

            int n = _introTraceRows.Count;
            var gaps = new int[n];
            var draws = new int[n];
            var subs = new int[n];
            for (int i = 0; i < n; i++)
            {
                gaps[i] = _introTraceRows[i].Gap;
                draws[i] = _introTraceRows[i].Draw;
                subs[i] = _introTraceRows[i].Submit;
            }
            Array.Sort(gaps);
            Array.Sort(draws);
            Array.Sort(subs);

            static int Pick(int[] a, double q) => a[Math.Min(a.Length - 1, (int)(a.Length * q))];

            Logger.Info($"[分镜帧迹] {n} 帧 · 间隔 p50 {Pick(gaps, 0.5)} / p95 {Pick(gaps, 0.95)} / 峰 {gaps[n - 1]}ms · " +
                        $"绘制 p50 {Pick(draws, 0.5)} / p95 {Pick(draws, 0.95)} / 峰 {draws[n - 1]}ms · " +
                        $"提交 p50 {Pick(subs, 0.5)} / p95 {Pick(subs, 0.95)} / 峰 {subs[n - 1]}ms");

            // 按间隔排最慢的几帧，同时列出绘制与提交：能直接分清是「画得慢」还是「排帧慢」。
            var rows = new List<(float T, int Gap, int Draw, int Submit)>(_introTraceRows);
            rows.Sort((a, b) => b.Gap.CompareTo(a.Gap));
            int shown = 0;
            for (int k = 0; k < rows.Count && shown < 8; k++)
            {
                var r = rows[k];
                if (r.Gap <= 25 && r.Draw <= 25) break;
                shown++;
                Logger.Info($"[分镜帧迹]   慢 #{shown} t={r.T:0.000} 间隔 {r.Gap}ms 绘制 {r.Draw}ms 提交 {r.Submit}ms");
            }

            _introTraceRows.Clear();
        }

        // 只要当前档位要播（完整 6s / 默认 3.5s），每次打开设置界面都播一遍；
        // 性能档不播开场，其余动画照常。用户随时可点击或按 ESC 跳过。

        /// <summary>当前是否有覆盖层在显示（分镜 / 引导）。</summary>
        private bool IntroOverlayActive => _introStage != 0;

        /// <summary>
        /// 分镜阶段整窗被不透明深色底盖住，设置界面一个像素都看不见 ——
        /// 渲染可以整段跳过设置内容，只画分镜。这是分镜期帧率的关键。
        /// </summary>
        private bool IntroCoversFullWindow => _introStage == 1;

        /// <summary>分镜期的供帧节拍走 60Hz 专用排程（与 ANIM_TICK_MS 的 15ms 悬停节拍分开）。</summary>
        private volatile bool _introTickSlow;

        /// <summary>引导进行中：此时点击 / 键盘归引导，设置界面一律不响应。</summary>
        private bool OnboardingOverlayActive => _introStage == 2;

        /// <summary>
        /// 打开设置时调用：播放窗口内品牌分镜；<paramref name="withOnboarding"/> 为真时
        /// 分镜结束后接力进入新手引导（首次启动走这条）。
        /// 性能档不播分镜，需要引导时直接进引导。
        /// </summary>
        internal void StartIntroOverlay(bool withOnboarding)
        {
            // 每次打开设置都播（效果档 15s / 默认档 8s）；性能档不播。
            // 残留兜底：万一上一轮覆盖层因窗口异常关闭没走到收尾，这里按超时强行清掉，
            // 否则「已经在播」会把这个实例永久锁死，之后每次打开都看不到动画。
            if (_introStage != 0)
            {
                double budgetMs = (BrandIntro.Seconds + 8.0) * 1000.0;
                if (Environment.TickCount64 - _introStartTicks < budgetMs) return;   // 真在播，别叠加
                _introStage = 0;
                _onboarding?.DisposeEmbedded();
                _onboarding = null;
            }

            bool playBrand = BrandIntro.Available;
            if (!playBrand && !withOnboarding) return;

            BrandIntro.WarmUp(WIDTH, HEIGHT);   // 先把字体 / 字形 / 度量烧热，别让窗口先亮出设置界面

            _introWithOnboarding = withOnboarding;

            if (playBrand)
            {
                _introStage = 1;
                _introStartTicks = Environment.TickCount64;
                _introStartTs = Stopwatch.GetTimestamp();
                _introTickSlow = true;
                _introTracePrevMs = 0;
                _introTraceRows.Clear();
                EnsureIntroLogo();
                Logger.Info($"[品牌分镜] 设置窗口内开始播放（{BrandIntro.Seconds:0.#}s，档位 {AnimationProfile.IntroLevel}，logo={(_introLogo != null ? "有" : "缺")}）");
            }
            else
            {
                Logger.Info($"[品牌分镜] 本次未播（档位 {AnimationProfile.IntroLevel}，available={BrandIntro.Available}）");
                BeginOnboardingStage();
            }

            StartDisplayHoverAnim();   // 借设置窗口既有的 15ms 节拍供帧
            Render();
        }

        private void EnsureIntroLogo()
        {
            if (_introLogo != null || _appIconBitmap == null) return;
            try { _introLogo = SKImage.FromBitmap(_appIconBitmap); }
            catch (Exception ex) { Logger.Debug($"[品牌分镜] logo 不可用：{ex.Message}"); }
        }

        /// <summary>收尾放大用的离屏画布：按物理像素开，只在放大段用到的那几帧存在。</summary>
        private void EnsureIntroZoomSurface(float w, float h)
        {
            int pw = (int)MathF.Ceiling(w * _dpiScale);
            int ph = (int)MathF.Ceiling(h * _dpiScale);
            if (pw <= 0 || ph <= 0) return;
            if (_introZoomSurface != null && _introZoomW == pw && _introZoomH == ph) return;

            _introZoomSurface?.Dispose();
            _introZoomSurface = SKSurface.Create(new SKImageInfo(pw, ph,
                SKColorType.Bgra8888, SKAlphaType.Premul));
            _introZoomW = pw;
            _introZoomH = ph;
        }

        private void BeginOnboardingStage()
        {
            try
            {
                _onboarding = OnboardingWindow.CreateEmbedded();
            }
            catch (Exception ex)
            {
                Logger.Error("[引导] 内嵌引导创建失败，直接跳过", ex);
                EndIntroOverlay();
                return;
            }

            _introStage = 2;
            _introStartTicks = Environment.TickCount64;
            _introTickSlow = false;   // 引导要跟随鼠标 / 输入，恢复 66fps
            StartDisplayHoverAnim();
        }

        private void EndIntroOverlay()
        {
            if (_introStage == 0) return;
            FlushIntroTrace();       // 只有开了 -introtrace 才会留下汇总日志
            _introStage = 0;
            _introTickSlow = false;
            _onboarding?.DisposeEmbedded();
            _onboarding = null;
            _introWithOnboarding = false;

            // 放大用的离屏画布 2.5MB，收场就还回去；下次打开设置再按当时尺寸建。
            _introZoomSurface?.Dispose();
            _introZoomSurface = null;
            _introZoomW = _introZoomH = 0;

            Render();
        }

        /// <summary>用户点了「跳过 / 关闭」：分镜直接收场（需要引导时进引导），引导则算完成。</summary>
        private void SkipIntroOverlay()
        {
            switch (_introStage)
            {
                case 1:
                    if (_introWithOnboarding) BeginOnboardingStage();
                    else EndIntroOverlay();
                    break;
                case 2:
                    EndIntroOverlay();
                    break;
            }
        }

        /// <summary>覆盖层每帧推进。返回 true 表示还需要继续供帧。</summary>
        private bool TickIntroOverlay()
        {
            if (_introStage == 0) return false;

            if (_introStage == 1)
            {
                double secs = BrandIntro.Seconds;
                if (secs <= 0 || Stopwatch.GetTimestamp() - _introStartTs >= secs * Stopwatch.Frequency)
                {
                    if (_introWithOnboarding) BeginOnboardingStage();
                    else EndIntroOverlay();
                    return _introStage != 0;
                }
                return true;
            }

            if (_onboarding != null)
            {
                _onboarding.TickEmbedded();
                if (_onboarding.IsFinished) { EndIntroOverlay(); return false; }
                return true;
            }

            EndIntroOverlay();
            return false;
        }

        /// <summary>在 RenderCore 末尾调用：把覆盖层画在整个客户区之上（含标题栏与侧栏）。</summary>
        private void DrawIntroOverlay(SKCanvas canvas)
        {
            if (_introStage == 0) return;

            float w = WIDTH, h = HEIGHT;
            canvas.Save();
            // 圆角裁切形状每帧复用：这条路径在动画里每帧都要走，没必要每秒分配 30 个 SKRoundRect。
            if (_introClipRr == null || MathF.Abs(_introClipW - w) > 0.5f || MathF.Abs(_introClipH - h) > 0.5f)
            {
                _introClipRr?.Dispose();
                _introClipRr = new SKRoundRect(new SKRect(0, 0, w, h), 8f, 8f);
                _introClipW = w;
                _introClipH = h;
            }
            canvas.ClipRoundRect(_introClipRr, SKClipOperation.Intersect, true);

            if (_introStage == 1)
            {
                float t = BrandIntro.Seconds <= 0
                    ? 1f
                    : (float)Math.Clamp((Stopwatch.GetTimestamp() - _introStartTs)
                                        / (BrandIntro.Seconds * Stopwatch.Frequency), 0, 1);

                // 收尾放大段走离屏 + 整张缩放：缩放矩阵下逐字绘制会让每个字形重新采样，
                // 一帧 40ms，放大那 0.7 秒看起来就是卡住。位图缩放几毫秒就够。
                if (BrandIntro.InZoomPass(t))
                {
                    EnsureIntroZoomSurface(w, h);
                    if (_introZoomSurface != null)
                    {
                        BrandIntro.DrawZoomPass(canvas, w, h, t, AdminHelper.IsRunningAsAdmin,
                            _introLogo, _introZoomSurface, _dpiScale);
                    }
                    else
                    {
                        BrandIntro.DrawBackdrop(canvas, w, h, BrandIntro.FadeAlpha(t));
                        BrandIntro.Draw(canvas, w, h, t, AdminHelper.IsRunningAsAdmin, _introLogo);
                    }
                }
                else
                {
                    BrandIntro.DrawBackdrop(canvas, w, h, BrandIntro.FadeAlpha(t));
                    BrandIntro.Draw(canvas, w, h, t, AdminHelper.IsRunningAsAdmin, _introLogo);
                }
            }
            else if (_onboarding != null)
            {
                // 底层压暗，让引导卡片成为唯一的焦点。
                using var dim = new SKPaint { IsAntialias = true, Color = new SKColor(0, 0, 0, 96) };
                canvas.DrawRect(new SKRect(0, 0, w, h), dim);

                float cardW = OnboardingWindow.EmbeddedCardW;
                float cardH = OnboardingWindow.EmbeddedCardH;
                const float pad = 40f;
                float availW = w - pad * 2f;
                float availH = h - TITLE_BAR_HEIGHT - pad * 2f;
                float scale = MathF.Min(1f, MathF.Min(availW / cardW, availH / cardH));
                float ox = (w - cardW * scale) / 2f;
                float oy = TITLE_BAR_HEIGHT + pad + (availH - cardH * scale) / 2f;

                _onboarding.RenderEmbedded(canvas, ox, oy, scale);
            }

            canvas.Restore();
        }

        /// <summary>覆盖层命中：把窗口坐标反变换成卡片局部坐标后交给引导。返回 true 表示已消费。</summary>
        private bool IntroOverlayClick(int x, int y)
        {
            if (_introStage == 0) return false;

            if (_introStage == 1)
            {
                // 分镜：任意点击都算跳过
                SkipIntroOverlay();
                return true;
            }

            if (_onboarding == null) { EndIntroOverlay(); return true; }

            var (ox, oy, scale) = OnboardingCardPlacement();
            if (scale <= 0f) return true;
            float lx = (x - ox) / scale;
            float ly = (y - oy) / scale;

            if (_onboarding.ClickEmbedded(lx, ly)) Render();
            return true;   // 引导期间点击一律不外泄
        }

        /// <summary>覆盖层悬停：只有引导阶段需要。返回 true 表示已消费。</summary>
        private bool IntroOverlayHover(int x, int y)
        {
            if (_introStage != 2 || _onboarding == null) return _introStage != 0;

            var (ox, oy, scale) = OnboardingCardPlacement();
            if (scale <= 0f) return true;
            if (_onboarding.HoverEmbedded((x - ox) / scale, (y - oy) / scale)) Render();
            return true;
        }

        /// <summary>覆盖层键盘：ESC 跳过 / 回车下一步。返回 true 表示已消费。</summary>
        private bool IntroOverlayKey(int vk)
        {
            if (_introStage == 0) return false;

            if (_introStage == 1)
            {
                if (vk == Win32.VK_ESCAPE || vk == Win32.VK_RETURN || vk == Win32.VK_SPACE)
                {
                    SkipIntroOverlay();
                    return true;
                }
                return true;   // 分镜期间其它键也吞掉，别漏到设置界面
            }

            _onboarding?.KeyEmbedded(vk);
            Render();
            return true;
        }

        /// <summary>引导卡片在窗口里的落位（与绘制同一套算式）。</summary>
        private (float Ox, float Oy, float Scale) OnboardingCardPlacement()
        {
            float w = WIDTH, h = HEIGHT;
            float cardW = OnboardingWindow.EmbeddedCardW;
            float cardH = OnboardingWindow.EmbeddedCardH;
            const float pad = 40f;
            float availW = w - pad * 2f;
            float availH = h - TITLE_BAR_HEIGHT - pad * 2f;
            float scale = MathF.Min(1f, MathF.Min(availW / cardW, availH / cardH));
            float ox = (w - cardW * scale) / 2f;
            float oy = TITLE_BAR_HEIGHT + pad + (availH - cardH * scale) / 2f;
            return (ox, oy, scale);
        }
    }
}
