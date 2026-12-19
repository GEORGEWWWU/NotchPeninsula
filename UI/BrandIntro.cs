using System;
using System.Collections.Generic;
using System.Diagnostics;
using SkiaSharp;

namespace NotchPeninsula
{
    /// <summary>
    /// 品牌开场分镜（设置窗口内的覆盖层，不是独立全屏窗口）。
    /// 五段连续动画：
    /// ① nps.icon 居中淡入 → ②图标左移到组合位（纯平移，不做九宫格缩放）
    /// → ③全称从图标右缘向右被「抽出来」（裁切窗口位移揭示，末端软边）
    /// → ④高亮 N/P/S、小写 s 生长成大写 S
    /// → ⑤全称收拢成 NPS 简称（只有 N/P/S 滑到简称位并放大，其余字母原地渐隐，图标同步放大）。
    ///
    /// <para>管理员提示语在「全称」阶段就从下方被挤上来完整显示，之后一直留在画面上，
    /// 直到整个覆盖层收尾淡出 —— 不是等切到简称才冒出来。</para>
    ///
    /// <para>这里只有纯绘制：时间轴由调用方（ConsoleWindow.Intro）用单调时钟推进，
    /// 时长取自 <see cref="AnimationProfile.BrandIntroSeconds"/>（性能档为 0，直接不播）。</para>
    /// </summary>
    internal static class BrandIntro
    {
        /// <summary>本档是否要播（性能档为 0 秒，等同于不播）。</summary>
        public static bool Available => AnimationProfile.BrandIntroSeconds > 0;

        public static double Seconds => AnimationProfile.BrandIntroSeconds;

        /// <summary>
        /// 预热：字体对象、字形缓存、文本 blob、布局度量全部在窗口现身之前备好。
        /// 参数是窗口的客户区尺寸（CSS 像素）—— 字形缓存按字号分桶，用错尺寸预热等于没预热。
        /// </summary>
        public static void WarmUp(float w, float h)
        {
            try
            {
                _ = FontConfig.SemiBold;
                _ = FontConfig.Bold;
                _ = FontConfig.Normal;

                if (w < 64f || h < 64f) return;
                if (MathF.Abs(w - _warmW) > 1f || MathF.Abs(h - _warmH) > 1f)
                {
                    ResetBlobs();          // 尺寸变了，旧字号的 blob 不会再命中，先释放
                    _warmW = w;
                    _warmH = h;
                }

                float baseSize = MathF.Min(h * 0.064f, 44f);
                float shortSize = MathF.Min(h * 0.125f, 92f);

                int pw = (int)MathF.Ceiling(w), ph = (int)MathF.Ceiling(h);
                using var surface = SKSurface.Create(new SKImageInfo(pw, ph,
                    SKColorType.Bgra8888, SKAlphaType.Premul));
                if (surface == null) return;
                var c = surface.Canvas;
                c.Clear(SKColors.Transparent);

                // 把每一段动画真正会上屏的字形都先画一遍：大字号字形首次光栅化很贵，
                // 留到播放途中做，正好就是用户看到的那一下「卡」。
                TextPaint.IsAntialias = true;
                TextPaint.Color = SKColors.White;

                TextPaint.Typeface = FontConfig.SemiBold;
                TextPaint.TextSize = baseSize;
                c.DrawText(Blob(FontConfig.SemiBold, baseSize, Word), 8f, ph * 0.35f, TextPaint);
                for (int i = 0; i < Glyphs.Length; i++)
                    c.DrawText(Blob(FontConfig.SemiBold, baseSize, Glyphs[i]), 8f, ph * 0.50f, TextPaint);

                TextPaint.Typeface = FontConfig.Bold;
                TextPaint.TextSize = shortSize;
                c.DrawText(Blob(FontConfig.Bold, shortSize, Short), 8f, ph * 0.70f, TextPaint);
                for (int i = 0; i < Glyphs_Short.Length; i++)
                    c.DrawText(Blob(FontConfig.Bold, shortSize, Glyphs_Short[i]), 8f, ph * 0.85f, TextPaint);

                TextPaint.Typeface = FontConfig.Normal;
                TextPaint.TextSize = NoteSize;
                c.DrawText(Blob(FontConfig.Normal, NoteSize, AdminWord), 8f, ph * 0.20f, TextPaint);

                TextPaint.TextSize = 12f;
                c.DrawText(Blob(FontConfig.Normal, 12f, Hint), 8f, ph * 0.10f, TextPaint);

                // 布局度量也在这里算完，播放途中就不会有第一次 Ensure*Metrics 的停顿。
                EnsureBaseMetrics(baseSize);
                EnsureShortMetrics(shortSize);
                _ = HintWidth();

                c.Flush();
            }
            catch { /* 字体不可用时交给绘制阶段的兜底 */ }
        }

        private static float _warmW = -1f, _warmH = -1f;

        private static readonly SKColor Accent = new(10, 132, 255);
        private static readonly SKColor Ink = new(244, 245, 247);
        private static readonly SKColor InkDim = new(168, 172, 180);

        private static readonly SKPaint Paint = new() { IsAntialias = true };
        private static readonly SKPaint StrokePaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke };
        private static readonly SKPaint TextPaint = new() { IsAntialias = true };

        private const string Word = "NotchPeninsula";
        private const string Short = "NPS";
        private const string AdminWord = "当前以管理员权限运行";
        private const string Hint = "点击或按 ESC 跳过";
        private const float NoteSize = 12.5f;

        // ── 文本 blob 缓存 ──────────────────────────────────────────────
        // SKCanvas.DrawText(string,…) 每次调用都会重建一个 SKTextBlob（托管壳 + native 对象）。
        // 动画里一帧要发十几次，30fps 跑几秒就够填满 Gen0 —— 表现就是「放到某一帧突然顿一下」，
        // 恰好落在全称收尾那几个字母上。按「字重 + 字号 + 内容」缓存后，播放期只剩 native 绘制，
        // 每帧零分配。
        private static readonly Dictionary<(SKTypeface Tf, int SizeQ, string Text), SKTextBlob> Blobs = new();
        private static float _hintWidth = -1f;

        private static SKTextBlob Blob(SKTypeface typeface, float size, string text)
        {
            var key = (typeface, (int)MathF.Round(size * 100f), text);
            if (Blobs.TryGetValue(key, out var blob)) return blob;

            using var font = new SKFont(typeface, size);
            blob = SKTextBlob.Create(text, font)!;
            Blobs[key] = blob;
            return blob;
        }

        private static void ResetBlobs()
        {
            foreach (var blob in Blobs.Values) blob.Dispose();
            Blobs.Clear();
            _hintWidth = -1f;
        }

        private static float HintWidth()
        {
            if (_hintWidth >= 0f) return _hintWidth;
            TextPaint.Typeface = FontConfig.Normal;
            TextPaint.TextSize = 12f;
            _hintWidth = TextPaint.MeasureText(Hint);
            return _hintWidth;
        }

        /// <summary>
        /// 离线基准（仅供验收）：按 30fps 的真实帧序列整段跑一遍，报告单帧耗时分布与托管分配量。
        /// 用来确认播放途中既没有「某一帧突然特别慢」，也没有「每帧都在分配」。
        /// </summary>
        public static void Benchmark(float w, float h)
        {
            if (w < 64f || h < 64f) { Logger.Info("[分镜基准] 尺寸无效"); return; }

            int saved = AnimationProfile.IntroLevel;
            AnimationProfile.IntroLevel = AnimationProfile.Effects;   // 必须走完整版（含全称）
            try
            {
                WarmUp(w, h);

                using var logoSurface = SKSurface.Create(new SKImageInfo(156, 156,
                    SKColorType.Bgra8888, SKAlphaType.Premul));
                logoSurface.Canvas.Clear(SKColors.White);
                using var logo = logoSurface.Snapshot();

                int frames = Math.Max(1, (int)Math.Round(Seconds * 30.0));
                int pw = (int)MathF.Ceiling(w), ph = (int)MathF.Ceiling(h);
                using var surface = SKSurface.Create(new SKImageInfo(pw, ph,
                    SKColorType.Bgra8888, SKAlphaType.Premul));
                if (surface == null) { Logger.Info("[分镜基准] 无法创建离屏画布"); return; }

                var canvas = surface.Canvas;
                using var scratch = SKSurface.Create(new SKImageInfo(pw, ph,
                    SKColorType.Bgra8888, SKAlphaType.Premul));
                var msList = new double[frames];
                var tList = new float[frames];
                var sw = new Stopwatch();

                int gc0 = GC.CollectionCount(0);
                long alloc0 = GC.GetAllocatedBytesForCurrentThread();

                for (int i = 0; i < frames; i++)
                {
                    float t = frames <= 1 ? 1f : (i + 0.5f) / frames;
                    tList[i] = t;
                    canvas.ResetMatrix();
                    canvas.Clear(SKColors.Transparent);

                    sw.Restart();
                    if (InZoomPass(t) && scratch != null)
                    {
                        // 与设置窗口走同一条分支，否则测不到收尾那段的真实开销
                        DrawZoomPass(canvas, w, h, t, true, logo, scratch, 1f);
                    }
                    else
                    {
                        DrawBackdrop(canvas, w, h, FadeAlpha(t));
                        Draw(canvas, w, h, t, true, logo);
                    }
                    canvas.Flush();
                    msList[i] = sw.Elapsed.TotalMilliseconds;
                }

                long alloc = GC.GetAllocatedBytesForCurrentThread() - alloc0;
                int gc = GC.CollectionCount(0) - gc0;

                double sum = 0;
                foreach (var v in msList) sum += v;

                var sorted = (double[])msList.Clone();
                Array.Sort(sorted);
                double p50 = sorted[frames / 2];
                double p95 = sorted[Math.Min(frames - 1, (int)(frames * 0.95))];
                double max = sorted[frames - 1];

                Logger.Info($"[分镜基准] {frames} 帧 {w:0}x{h:0}：均 {sum / frames:0.00}ms · " +
                            $"p50 {p50:0.00} · p95 {p95:0.00} · 峰值 {max:0.00}ms · " +
                            $"分配 {alloc / (double)frames:0} B/帧 · GC0 {gc}");

                // 分段统计：直接看出是哪一段在拖后腿（缩放 / 收拢 / 退场各算各的）。
                (float From, float To, string Name)[] segs =
                {
                    (0f, P0, "①淡入"), (P0, P1, "②拉出"), (P1, P2, "③高亮"),
                    (P2, P3, "④收拢"), (P3, P_EXIT, "⑤驻留"), (P_EXIT, 1.01f, "⑥放大退场")
                };
                foreach (var s in segs)
                {
                    double segSum = 0, segMax = 0;
                    int n = 0;
                    for (int i = 0; i < frames; i++)
                    {
                        if (tList[i] < s.From || tList[i] >= s.To) continue;
                        segSum += msList[i];
                        segMax = Math.Max(segMax, msList[i]);
                        n++;
                    }
                    if (n > 0)
                        Logger.Info($"[分镜基准]   {s.Name}：{n} 帧 · 均 {segSum / n:0.00}ms · 峰 {segMax:0.00}ms");
                }

                // 最慢的五帧：卡顿如果只出现在某个时间点，这里会直接给出 t。
                for (int k = 0; k < 5; k++)
                {
                    int slowest = 0;
                    for (int i = 1; i < frames; i++)
                        if (msList[i] > msList[slowest]) slowest = i;
                    if (msList[slowest] < 1.0) break;
                    Logger.Info($"[分镜基准]   最慢 #{k + 1}：t={tList[slowest]:0.000} · {msList[slowest]:0.00}ms");
                    msList[slowest] = double.MinValue;
                }
            }
            finally
            {
                AnimationProfile.IntroLevel = saved;
            }
        }

        // 段边界（t 归一化）：整体更紧凑，几乎不留「静止等待」的段落
        private const float P0 = 0.10f;   // 图标淡入结束
        private const float P1 = 0.34f;   // 图标左移到位 + 全称拉出完毕（同步）
        private const float P2 = 0.52f;   // 高亮 N/P/S + s 长成 S 结束
        private const float P3 = 0.82f;   // 收拢成 NPS 结束
        private const float P_EXIT = 0.93f;    // 开始整体退场
        private const float P_ADMIN = 0.10f;   // 管理员提示语「挤上来」占用的时间比例

        private static float Clamp01(float t) => t < 0 ? 0 : t > 1 ? 1 : t;
        private static float Lerp(float a, float b, float k) => a + (b - a) * k;
        /// <summary>
        /// 五段共用同一条 smootherstep（首尾速度、加速度都为 0）。
        /// 以前是 ease-out cubic：每段都「最大速度起步 → 急停」，段与段交界处速度从 0 猛跳回 3，
        /// 观感就是一顿一顿。换成一阶、二阶导都连续的曲线后，每个交接点都没有速度 / 加速度突变。
        /// </summary>
        private static float Ease(float t)
        {
            t = Clamp01(t);
            return t * t * t * (t * (t * 6f - 15f) + 10f);
        }

        private const float TextGroupGap = 11f;   // 品牌行与说明行之间的呼吸间隙

        /// <summary>
        /// 两行文字 + 中间分隔线的落位：组内紧凑，整组相对图标垂直居中。
        /// 不再把两行拉开去凑图标高度 —— 那样中间会空一大块。
        /// </summary>
        private static void TextGroup(float cy, float brandSize,
            out float brandBaseline, out float dividerY, out float noteBaseline)
        {
            float brandH = brandSize * 0.86f;
            float noteH = NoteSize * 1.35f;
            float total = brandH + TextGroupGap + noteH;
            float top = cy - total / 2f;

            brandBaseline = top + brandH * 0.80f;
            dividerY = top + brandH + TextGroupGap * 0.5f;
            noteBaseline = top + brandH + TextGroupGap + noteH * 0.78f;
        }

        /// <summary>整层（含深色底）的收尾淡出系数：底和内容一起退，不能底先撤留一片空场。</summary>
        public static float FadeAlpha(float t)
        {
            t = Clamp01(t);
            return t <= P_EXIT ? 1f : 1f - Ease((t - P_EXIT) / (1f - P_EXIT));
        }

        /// <summary>是否已进入收尾放大段（此后整幅画面要按 zoom 变换）。</summary>
        public static bool InZoomPass(float t) => FadeAlpha(t) < 0.9995f;

        private static readonly SKPaint ZoomPaint = new()
        {
            IsAntialias = true,
            FilterQuality = SKFilterQuality.Medium
        };

        /// <summary>
        /// 收尾放大转场：先按 1:1 画进离屏画布，再把整张位图缩放贴回来。
        ///
        /// <para>直接在缩放矩阵下逐字绘制，Skia 会为每个字形重新做一遍缩放采样 / path 化 ——
        /// 实测整窗一帧要 40ms 以上，放大那 0.7 秒直接掉成 15fps。整张位图缩放只是一次双线性采样，
        /// 几毫秒就够，观感一模一样。</para>
        /// </summary>
        public static void DrawZoomPass(SKCanvas canvas, float w, float h, float t, bool adminFinale,
            SKImage? logo, SKSurface scratch, float dpiScale)
        {
            var sc = scratch.Canvas;
            sc.ResetMatrix();
            sc.Scale(dpiScale);          // 离屏画布按物理像素开，坐标仍是逻辑像素
            sc.Clear(SKColors.Transparent);

            float fade = FadeAlpha(t);
            DrawBackdrop(sc, w, h, fade);
            DrawContent(sc, w, h, t, adminFinale, logo);
            sc.Flush();

            using var snap = scratch.Snapshot();
            if (snap == null) return;

            float zoom = 1f + (1f - fade) * 0.22f;
            float dw = w * zoom, dh = h * zoom;
            var dst = new SKRect((w - dw) / 2f, (h - dh) / 2f, (w + dw) / 2f, (h + dh) / 2f);

            ZoomPaint.Color = SKColors.White;   // 只做几何缩放，像素原样搬运
            canvas.DrawImage(snap, dst, ZoomPaint);
        }

        /// <summary>覆盖层底：整块不透明深色，把下面的设置界面完全盖住。</summary>
        public static void DrawBackdrop(SKCanvas canvas, float w, float h, float alpha)
        {
            Paint.Color = new SKColor(16, 17, 20, (byte)Math.Clamp(252 * alpha, 0, 255));
            canvas.DrawRect(new SKRect(0, 0, w, h), Paint);
        }

        /// <summary>
        /// 画第 t（0..1）帧。收尾不是叠化，而是整组「放大 + 淡出」推走 —— 像镜头推进。
        /// </summary>
        public static void Draw(SKCanvas canvas, float w, float h, float t, bool adminFinale, SKImage? logo)
        {
            float fade = FadeAlpha(t);
            float zoom = 1f + (1f - fade) * 0.22f;
            bool scaled = zoom > 1.0005f;

            if (scaled)
            {
                canvas.Save();
                canvas.Scale(zoom, zoom, w / 2f, h / 2f);
            }
            try
            {
                DrawContent(canvas, w, h, t, adminFinale, logo);
            }
            finally
            {
                if (scaled) canvas.Restore();
            }
        }

        /// <summary>画第 t（0..1）帧。logo 由调用方缓存好传进来，避免每帧解码。</summary>
        private static void DrawContent(SKCanvas canvas, float w, float h, float t, bool adminFinale, SKImage? logo)
        {
            t = Clamp01(t);
            float cx = w / 2f, cy = h / 2f;
            float logoSize = MathF.Min(h * 0.22f, 156f);

            // 只有「完整」档才铺全称；默认档直接落到 NPS 缩写，跳过揭字与高亮。
            bool full = AnimationProfile.BrandIntroFull;

            // 全程收尾淡出：最后一段整体退场
            float exitAlpha = FadeAlpha(t);

            if (t < P0)
            {
                float k = Ease(t / P0);
                float s = logoSize * (0.86f + 0.14f * k);
                DrawLogo(canvas, logo, cx - s / 2f, cy - s / 2f, s, k);
                DrawSkipHint(canvas, w, h, 1f);
                return;
            }

            // 组合态的排版基准
            TextPaint.Typeface = FontConfig.SemiBold;
            TextPaint.TextSize = MathF.Min(h * 0.064f, 44f);
            float baseSize = TextPaint.TextSize;
            EnsureBaseMetrics(baseSize);
            float textW = _wordWBase;
            float gap = logoSize * 0.30f;
            float comboCx = cx;                       // 组合整体居中
            float comboW = logoSize + gap + textW;
            float startX = cx - logoSize / 2f;
            float endX = cx - comboW / 2f;            // 组合态 logo 左缘
            float textX = endX + logoSize + gap;      // 组合态文字左缘

            // ── 双行文字 + 分隔线：打包成紧凑一组，整体相对图标垂直居中 ──
            TextGroup(cy, baseSize, out float groupBrandBaseline, out float dividerY, out float noteBaseline);
            // 有管理员说明行时是「品牌行 + 分隔线 + 说明行」两行一组，基线由整组决定；
            // 没有说明行时不能沿用两行组的基线 —— 那样文字会整体偏上（实测 NPS 墨迹中心比图标高 24px）。
            // 此时按字形实际墨迹的上下界，把品牌行垂直居中到图标中心。
            float brandBaseline = adminFinale ? groupBrandBaseline : cy - _inkMidBase;
            // 拉丁字形的左侧留白（bearing）比中文大，说明文字要跟着品牌字的「墨迹」左缘走才对得齐
            float noteX = textX + _inkLeftBase;

            // ── ②③ 图标左移 与 全称向右拉出：同一段时间，同步进行 ──
            // 先画文字、后画图标：图标滑走的过程正好把字头一点点让出来，
            // 看上去就是图标在把全称往右拉。
            if (t < P1)
            {
                float k = Ease((t - P0) / (P1 - P0));
                float iconLeft = Lerp(startX, endX, k);
                if (full) DrawBrandReveal(canvas, textX, brandBaseline, baseSize, k, iconLeft + logoSize);
                DrawLogo(canvas, logo, iconLeft, cy - logoSize / 2f, logoSize, 1f);
                DrawSkipHint(canvas, w, h, 1f);
                return;
            }

            if (full && t < P2)
            {
                float seg = (t - P1) / (P2 - P1);
                float hi = Ease(Clamp01(seg / 0.5f));
                float sGrow = Ease(Clamp01((seg - 0.42f) / 0.42f));

                DrawLogo(canvas, logo, endX, cy - logoSize / 2f, logoSize, 1f);
                DrawBrandText(canvas, textX, brandBaseline, baseSize, 1f, highlight: hi > 0.01f, sGrow: sGrow, highlightT: hi);

                // 第二行说明：固定在文字列左下、与图标底缘齐平，从下方被挤上来
                if (adminFinale)
                {
                    float press = Ease(Clamp01((t - P1) / P_ADMIN));
                    DrawNoteLine(canvas, noteX, noteX + textW, dividerY,
                        noteBaseline + (1f - press) * 14f, press, 1f);
                }

                DrawSkipHint(canvas, w, h, 1f);
                return;
            }

            // ── ⑤ → ⑥ 收拢成 NPS（效果档：逐字形变；默认档：图标直接长成 NPS）──
            float morph = full
                ? Ease(Clamp01((t - P2) / (P3 - P2)))
                : Ease(Clamp01((t - P1) / 0.18f));

            // 简称排版：图标 + NPS 成一列，右侧两行文字仍是紧凑一组
            float shortSize = MathF.Min(h * 0.125f, 92f);
            EnsureShortMetrics(shortSize);
            float shortW = _shortW;
            float shortGap = shortSize * 0.30f;
            float iconFinal = shortSize * 1.34f;
            float shortComboW = iconFinal + shortGap + shortW;
            float shortIconX = cx - shortComboW / 2f;
            float shortTextX = shortIconX + iconFinal + shortGap;

            TextGroup(cy, shortSize, out float finalGroupBrandBase, out float finalDividerY, out float finalNoteBase);
            float finalBrandBase = adminFinale ? finalGroupBrandBase : cy - _inkMidShort;

            // 图标、两行基线、文字列左右缘全部同步插值，任何一处都不许跳变
            float iconX = Lerp(endX, shortIconX, morph);
            float iconDrawSize = Lerp(logoSize, iconFinal, morph);
            float brandBase = Lerp(brandBaseline, finalBrandBase, morph);
            float noteBase = Lerp(noteBaseline, finalNoteBase, morph);
            float dividerLineY = Lerp(dividerY, finalDividerY, morph);
            float colX = Lerp(noteX, shortTextX + _inkLeftShort, morph);
            float colRight = Lerp(noteX + textW, shortTextX + shortW, morph);

            // 图标：位置与尺寸一起插值
            DrawLogo(canvas, logo, iconX, cy - iconDrawSize / 2f, iconDrawSize, exitAlpha);

            // 第一行：其余字母原地渐隐，只有 N/P/S 滑到简称位置并放大。
            // 默认档跳过揭字与高亮：NPS 在形变起点由淡入接管（appear 0→1），不能一帧硬蹦出来。
            float appear = full ? 1f : Ease(Clamp01(morph / 0.28f));
            DrawMorphText(canvas, textX, shortTextX, brandBaseline, finalBrandBase,
                baseSize, shortSize, morph, exitAlpha, hideTail: !full, appear: appear,
                sStartGrow: full ? SGrow : 1f);

            // 第二行：说明文字左对齐 colX（形变期间始终常显，不淡出也不跳位）
            if (adminFinale)
            {
                DrawNoteLine(canvas, colX, colRight, dividerLineY, noteBase, 1f, exitAlpha);
            }

            DrawSkipHint(canvas, w, h, exitAlpha);
        }

        private static float InkLeft(float size, SKTypeface typeface, string text)
        {
            TextPaint.Typeface = typeface;
            TextPaint.TextSize = size;
            var bounds = new SKRect();
            TextPaint.MeasureText(text, ref bounds);
            return bounds.Left;
        }

        // 逐字 advance 缓存：这是装饰性中文大字库，MeasureText 一次不便宜，
        // 每帧四十多次测量足以把 66fps 拖成幻灯片。按字号缓存一次就够。
        private static readonly string[] Glyphs =
            ["N", "o", "t", "c", "h", "P", "e", "n", "i", "n", "s", "u", "l", "a"];
        private static readonly float[] AdvBase = new float[Glyphs.Length];
        /// <summary>每个字符在串里的起点偏移：省掉每帧累加，也保证各处排版同源。</summary>
        private static readonly float[] BasePrefix = new float[Glyphs.Length];
        private static float _advBaseSize = -1f;
        private static float _wordWBase, _inkLeftBase;
        /// <summary>字形墨迹的垂直中点相对基线的偏移（负值 = 基线上方）。用来把单行品牌字与图标居中对齐。</summary>
        private static float _inkMidBase, _inkMidShort;

        /// <summary>高亮段末尾「s 长成 S」的放大倍数；收拢段的起点必须接住同一个值。</summary>
        private const float SGrow = 1.15f;

        private static void EnsureBaseMetrics(float size)
        {
            if (MathF.Abs(_advBaseSize - size) < 0.01f) return;

            TextPaint.Typeface = FontConfig.SemiBold;
            TextPaint.TextSize = size;
            float tx = 0f;
            for (int i = 0; i < Glyphs.Length; i++)
            {
                BasePrefix[i] = tx;
                AdvBase[i] = TextPaint.MeasureText(Glyphs[i]);
                tx += AdvBase[i];
            }

            var bounds = new SKRect();
            _wordWBase = TextPaint.MeasureText(Word, ref bounds);
            _inkLeftBase = bounds.Left;
            _inkMidBase = (bounds.Top + bounds.Bottom) * 0.5f;
            _advBaseSize = size;
        }

        // 简称 NPS 的同款缓存（Bold、大字号，同样按帧测量过贵）
        private static readonly float[] AdvShort = new float[Short.Length];
        private static float _advShortSize = -1f;
        private static float _shortW, _inkLeftShort;

        private static void EnsureShortMetrics(float size)
        {
            if (MathF.Abs(_advShortSize - size) < 0.01f) return;

            TextPaint.Typeface = FontConfig.Bold;
            TextPaint.TextSize = size;
            float tx = 0f;
            for (int i = 0; i < Short.Length; i++)
            {
                AdvShort[i] = TextPaint.MeasureText(Glyphs_Short[i]);
                tx += AdvShort[i];
            }
            _shortW = tx;

            var bounds = new SKRect();
            TextPaint.MeasureText(Short, ref bounds);
            _inkLeftShort = bounds.Left;
            _inkMidShort = (bounds.Top + bounds.Bottom) * 0.5f;
            _advShortSize = size;
        }

        private static readonly string[] Glyphs_Short = ["N", "P", "S"];
        /// <summary>NPS 三个字母在全称串里的下标：N=0、P=5、S=10（原串那位是小写 s）。</summary>
        private static readonly int[] MarkIndex = [0, 5, 10];

        private static void DrawLogo(SKCanvas canvas, SKImage? logo, float x, float y, float size, float alpha)
        {
            if (logo == null || alpha <= 0.02f) return;
            Paint.Color = new SKColor(255, 255, 255, (byte)Math.Clamp(255 * alpha, 0, 255));
            canvas.DrawImage(logo, new SKRect(x, y, x + size, y + size), Paint);
        }

        /// <summary>逐字符绘制品牌串，N/P/S 用强调色，末尾 s 可生长为大写 S。</summary>
        private static void DrawBrandText(SKCanvas canvas, float x, float baseline, float size, float alpha,
            bool highlight, float sGrow, float highlightT = 0f)
        {
            EnsureBaseMetrics(size);

            byte a8 = (byte)Math.Clamp(255 * alpha, 0, 255);
            var ink = new SKColor(Ink.Red, Ink.Green, Ink.Blue, a8);
            var mark = highlight
                ? new SKColor(
                    (byte)(Ink.Red + (Accent.Red - Ink.Red) * highlightT),
                    (byte)(Ink.Green + (Accent.Green - Ink.Green) * highlightT),
                    (byte)(Ink.Blue + (Accent.Blue - Ink.Blue) * highlightT),
                    a8)
                : ink;

            // 字号与字重全程钉死：整串只设一次 paint，S 的放大交给矩阵缩放。
            // 每帧换字号会让 Skia 按新尺寸重新光栅化字形 —— 大字号下这一下就会掉帧。
            //
            // 末尾 S 生长时，它后面的字母必须跟着右移同样的距离：收拢段的补偿用的是生长满量值，
            // 这里按当前生长倍数给 —— 两个分支在 P2 处严丝合缝，不会出现「全称收尾那几个字母横跳」。
            float tailShift = (SGrow - 1f) * Clamp01(sGrow) * AdvBase[10];
            TextPaint.Typeface = FontConfig.SemiBold;
            TextPaint.TextSize = size;

            TextPaint.Color = ink;
            for (int i = 0; i < Word.Length; i++)
            {
                if (i == 0 || i == 5 || i == 10) continue;
                float px = x + BasePrefix[i] + (i > 10 ? tailShift : 0f);
                canvas.DrawText(Blob(FontConfig.SemiBold, size, Glyphs[i]), px, baseline, TextPaint);
            }

            // N/P/S 从揭示段起就用 Bold：它们最终就是 NPS。字重中途切换 = 一帧粗细突变，
            // 放在高亮起步那一刻最容易看出来，索性全程统一。
            TextPaint.Typeface = FontConfig.Bold;
            TextPaint.Color = mark;
            for (int i = 0; i < Word.Length; i++)
            {
                if (i != 0 && i != 5 && i != 10) continue;

                bool isLastS = i == 10;
                string ch = isLastS ? "S" : Glyphs[i];
                float px = x + BasePrefix[i];

                if (isLastS && sGrow > 0.001f)
                {
                    float s = 1f + (SGrow - 1f) * Clamp01(sGrow);
                    canvas.Save();
                    canvas.Scale(s, s, px, baseline);
                    canvas.DrawText(Blob(FontConfig.Bold, size, ch), px, baseline, TextPaint);
                    canvas.Restore();
                }
                else canvas.DrawText(Blob(FontConfig.Bold, size, ch), px, baseline, TextPaint);
            }
        }

        /// <summary>
        /// 全称出场：从图标右缘向右被「抽出」。
        /// 标题的出场起点整体右移（约 3.6 个字号），从 logo 右侧起、边向右揭开边滑回最终位置；
        /// 全程标题起点都在图标右缘之外，所以出现的一定是「N」开头的完整前缀，
        /// 不会在图标左边露出任何东西，也不会先冒出中间的字母。
        /// </summary>
        private static void DrawBrandReveal(SKCanvas canvas, float x, float baseline, float size,
            float k, float occluderRight)
        {
            if (k <= 0.01f) return;

            TextPaint.Typeface = FontConfig.SemiBold;
            TextPaint.TextSize = size;
            // 揭示宽度必须按「字串自身」量：右边界挂在图标右缘 + fullW*k 上时，
            // 文字左缘比图标右缘多出一个 gap，末位一两个字母永远差那一截 ——
            // 抽到「a」就停住、接着一帧整串跳出来，观感就是收尾卡一下。
            float extent = MathF.Max(_wordWBase,
                BasePrefix[Glyphs.Length - 1] + AdvBase[Glyphs.Length - 1]);
            float tx = x + (1f - k) * size * 3.6f;      // 出场起点右移，随进度滑回 x
            float revealRight = tx - 26f + (extent + 26f) * Ease(k);
            const float soft = 26f;                    // 尾端软边宽度

            canvas.Save();
            canvas.ClipRect(new SKRect(occluderRight - 2f, baseline - size * 1.5f,
                revealRight + soft, baseline + size * 0.6f));

            // 两遍：其余字母 SemiBold，N/P/S 用 Bold —— N/P/S 从这一刻起就是最终字重，
            // 后面高亮段不必再换字重，也就没有「一帧字突然变粗」的观感。
            for (int pass = 0; pass < 2; pass++)
            {
                bool wantMark = pass == 1;
                var typeface = wantMark ? FontConfig.Bold : FontConfig.SemiBold;
                TextPaint.Typeface = typeface;
                TextPaint.TextSize = size;

                for (int i = 0; i < Word.Length; i++)
                {
                    if ((i == 0 || i == 5 || i == 10) != wantMark) continue;

                    float px = tx + BasePrefix[i];
                    float a = Clamp01((revealRight + soft - (px + AdvBase[i] * 0.5f)) / soft);
                    if (a <= 0.02f) continue;

                    TextPaint.Color = new SKColor(Ink.Red, Ink.Green, Ink.Blue, (byte)(255 * a));
                    canvas.DrawText(Blob(typeface, size, Glyphs[i]), px, baseline, TextPaint);
                }
            }

            canvas.Restore();
        }

        /// <summary>
        /// 全称 → 简称的形变：
        /// 非标记字母（otch eninsul a）位置钉死不位移、只随 morph 渐隐；
        /// 只有 N / P / S 各自从原位置滑到简称区并放大成大写的 NPS。
        /// </summary>
        private static void DrawMorphText(SKCanvas canvas, float fromX, float toX,
            float fromBaseline, float toBaseline, float fromSize, float toSize, float morph, float alpha,
            bool hideTail = false, float appear = 1f, float sStartGrow = SGrow)
        {
            EnsureBaseMetrics(fromSize);
            EnsureShortMetrics(toSize);

            // 非标记字母：一整趟画完（同字号、同字重），前半程就淡干净，别和 N/P/S 抢视线。
            // 末位 S 在高亮段被放大过，它后面的字母跟着右移了同样的距离，这里补上才不会跳。
            float tailA = hideTail ? 0f : alpha * Clamp01(1f - morph * 1.45f);
            if (tailA > 0.03f)
            {
                float tailShift = (SGrow - 1f) * AdvBase[10];
                TextPaint.Typeface = FontConfig.SemiBold;
                TextPaint.TextSize = fromSize;
                TextPaint.Color = new SKColor(Ink.Red, Ink.Green, Ink.Blue,
                    (byte)Math.Clamp(255 * tailA, 0, 255));
                for (int i = 0; i < Word.Length; i++)
                {
                    if (i == 0 || i == 5 || i == 10) continue;
                    canvas.DrawText(Blob(FontConfig.SemiBold, fromSize, Glyphs[i]),
                        fromX + BasePrefix[i] + (i > 10 ? tailShift : 0f), fromBaseline, TextPaint);
                }
            }

            float markA = alpha * Clamp01(appear);
            if (markA <= 0.02f) return;

            // N / P / S：位置插值 + 矩阵缩放。
            // 字号全程钉在 toSize，放大靠 canvas.Scale —— 换字号会让字形按新尺寸重新光栅化，
            // 收拢段每帧换一次就等于每帧重烧三个大字，那一下卡顿正是这么来的。
            TextPaint.Typeface = FontConfig.Bold;
            TextPaint.TextSize = toSize;
            TextPaint.Color = new SKColor(Accent.Red, Accent.Green, Accent.Blue,
                (byte)Math.Clamp(255 * markA, 0, 255));

            float markBaseline = Lerp(fromBaseline, toBaseline, morph);
            float tx = toX;
            for (int j = 0; j < Glyphs_Short.Length; j++)
            {
                int i = MarkIndex[j];
                float fromDrawSize = fromSize * (j == 2 ? sStartGrow : 1f);
                float scale = Lerp(fromDrawSize, toSize, morph) / toSize;
                float px = Lerp(fromX + BasePrefix[i], tx, morph);

                if (MathF.Abs(scale - 1f) > 0.004f)
                {
                    canvas.Save();
                    canvas.Scale(scale, scale, px, markBaseline);
                    canvas.DrawText(Blob(FontConfig.Bold, toSize, Glyphs_Short[j]), px, markBaseline, TextPaint);
                    canvas.Restore();
                }
                else canvas.DrawText(Blob(FontConfig.Bold, toSize, Glyphs_Short[j]), px, markBaseline, TextPaint);

                tx += AdvShort[j];
            }
        }

        /// <summary>第二行说明：左对齐在文字列左缘，上方一条细横线，随卡片一起加宽。</summary>
        private static void DrawNoteLine(SKCanvas canvas, float x, float right, float dividerY,
            float noteBaseline, float appear, float alpha)
        {
            float a = Clamp01(appear) * alpha;
            if (a <= 0.02f) return;

            StrokePaint.Color = new SKColor(255, 255, 255, (byte)Math.Clamp(28 * a, 0, 255));
            StrokePaint.StrokeWidth = 1f;
            canvas.DrawLine(x, dividerY, x + (right - x) * Clamp01(appear), dividerY, StrokePaint);

            TextPaint.Typeface = FontConfig.Normal;
            TextPaint.TextSize = NoteSize;
            TextPaint.Color = new SKColor(InkDim.Red, InkDim.Green, InkDim.Blue,
                (byte)Math.Clamp(232 * a, 0, 255));
            canvas.DrawText(Blob(FontConfig.Normal, NoteSize, AdminWord), x, noteBaseline, TextPaint);
        }

        private static void DrawSkipHint(SKCanvas canvas, float w, float h, float alpha)
        {
            if (alpha <= 0.02f) return;
            TextPaint.Typeface = FontConfig.Normal;
            TextPaint.TextSize = 12f;
            TextPaint.Color = new SKColor(InkDim.Red, InkDim.Green, InkDim.Blue,
                (byte)Math.Clamp(150 * alpha, 0, 255));
            canvas.DrawText(Blob(FontConfig.Normal, 12f, Hint),
                w / 2f - HintWidth() / 2f, h - 42f, TextPaint);
        }
    }
}
