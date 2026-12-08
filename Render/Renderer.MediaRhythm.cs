using System.Diagnostics;
using SkiaSharp;

namespace NotchPeninsula;

public static partial class Renderer
{
    internal const string MediaRhythmEnabledKey = "MediaRhythmEnabled";
    internal const string MediaRhythmColorKey = "MediaRhythmColor";
    internal enum MediaRhythmColorMode { Artwork, White, Black, Pink }

    private static int MediaBackgroundOpacityPercent => ImmersiveCoverOpacityPercents[ImmersiveCoverOpacity];

    /// <summary>沉浸封面档位对应的不透明度百分比（实况窗详情页也要按同一档铺封面）。</summary>
    internal static int ImmersiveCoverOpacityPercent => MediaBackgroundOpacityPercent;

    private static volatile bool _mediaRhythmEnabled;
    private static volatile MediaRhythmColorMode _mediaRhythmColor;
    internal static bool MediaRhythmEnabled
    {
        get => _mediaRhythmEnabled;
        set
        {
            _mediaRhythmEnabled = value;
            if (IslandGlassFamily) ThemeMode = 2;
        }
    }

    internal static MediaRhythmColorMode MediaRhythmColor
    {
        get => _mediaRhythmColor;
        set => _mediaRhythmColor = (MediaRhythmColorMode)Math.Clamp((int)value, 0, (int)MediaRhythmColorMode.Pink);
    }

    private static readonly SKColor MediaSpectrumPink = new(130, 88, 97);
    private static readonly SKColor[] RhythmPinkPalette = [MediaSpectrumPink];
    private static readonly SKColor[] RhythmWhitePalette = [SKColors.White];
    private static readonly SKColor[] RhythmBlackPalette = [SKColors.Black];
    private static readonly SKPaint RhythmPaint = new()
    {
        IsAntialias = true,
        MaskFilter = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 0.12f)
    };
    private static readonly SKPaint RhythmFadePaint = new();
    private static readonly SKPath RhythmBlob = new();
    private static SKBitmap? _rhythmSampledArtwork;
    private static SKColor[] _rhythmArtworkPalette = RhythmPinkPalette;
    private static SKColor[]? _rhythmShaderPalette;
    private static SKShader[] _rhythmShaders = [];
    private static long _rhythmLastFrame;
    private static float _rhythmPhase;
    private static float _rhythmBass;
    private static MediaBackgroundFade _mediaRhythmFade;

    private static float UpdateMediaRhythmFade(bool enabled, bool mediaVisible)
    {
        if (!mediaVisible)
        {
            _mediaRhythmFade = default;
            return 0f;
        }

        long now = Stopwatch.GetTimestamp();
        _mediaRhythmFade = _mediaRhythmFade.Retarget(enabled, now);
        return _mediaRhythmFade.OpacityAt(now);
    }

    private static void DrawMediaRhythm(SKCanvas canvas, SKBitmap? artwork, bool playing,
        float[]? bars, int opacity, float layerOpacity, float blobTransmission = 1f)
    {
        if (opacity == 0) return;
        var palette = MediaRhythmColor switch
        {
            MediaRhythmColorMode.White => RhythmWhitePalette,
            MediaRhythmColorMode.Black => RhythmBlackPalette,
            MediaRhythmColorMode.Pink => RhythmPinkPalette,
            _ => GetRhythmArtworkPalette(artwork)
        };
        if (!ReferenceEquals(palette, _rhythmShaderPalette))
        {
            RhythmPaint.Shader = null;
            foreach (var shader in _rhythmShaders) shader.Dispose();
            _rhythmShaders = palette.Select(color => SKShader.CreateRadialGradient(
                SKPoint.Empty, 1.15f, [color, color.WithAlpha(198), color.WithAlpha(0)],
                [0f, 0.42f, 1f], SKShaderTileMode.Clamp)).ToArray();
            _rhythmShaderPalette = palette;
        }

        long now = Stopwatch.GetTimestamp();
        float dt = Math.Min(0.05f, (float)Stopwatch.GetElapsedTime(_rhythmLastFrame, now).TotalSeconds);
        _rhythmLastFrame = now;
        // 第一根频谱柱对应约 80 Hz，第二根仅为低频补充。
        float bass = playing && bars is { Length: > 1 }
            ? Math.Clamp(bars[0] * 0.85f + bars[1] * 0.15f, 0f, 1f)
            : 0f;
        _rhythmBass += (bass - _rhythmBass) * (1f - MathF.Exp(-dt * (bass > _rhythmBass ? 24f : 7f)));
        _rhythmPhase = (_rhythmPhase + dt * ((playing ? 0.65f : 0f) + _rhythmBass * 3f)) % MathF.Tau;

        // 低档保留柔和的叠色，高档给流体留足强度，避免再被上层的亚克力色调压暗。
        float strength = opacity / 100f;
        float blobAlpha = (150f + _rhythmBass * 78f) * strength * (0.45f + 0.55f * strength) * blobTransmission;

        var bounds = _bgPath.Bounds;
        canvas.Save();
        canvas.ClipPath(_bgPath, SKClipOperation.Intersect, true);
        // 淡入淡出作用于整个律动层，避免重叠色团随独立 alpha 改变叠加亮度。
        bool fadeLayer = layerOpacity < 1f;
        if (fadeLayer)
        {
            RhythmFadePaint.Color = SKColors.White.WithAlpha((byte)MathF.Round(255f * layerOpacity));
            canvas.SaveLayer(bounds, RhythmFadePaint);
        }
        const int blobCount = 5;
        Span<SKPoint> points = stackalloc SKPoint[12];
        for (int i = 0; i < blobCount; i++)
        {
            float phase = _rhythmPhase + i * 1.7f;
            // 两端各有一个色团，按轮廓完整边界布置，覆盖刘海向外伸出的倒角。
            float x = bounds.Left + bounds.Width * (i / (blobCount - 1f) + MathF.Sin(phase) * 0.055f);
            float y = bounds.MidY + bounds.Height * (MathF.Cos(phase) * 0.17f
                - (i == 0 || i == blobCount - 1 ? 0.24f : 0f));
            float scale = 1f + _rhythmBass * 0.32f;
            float radiusX = bounds.Width * (0.31f + MathF.Sin(phase) * 0.04f) * scale;
            float radiusY = Math.Max(16f, bounds.Height * 0.78f) * scale;

            for (int j = 0; j < points.Length; j++)
            {
                float angle = j * MathF.Tau / points.Length;
                float radius = 1f + 0.16f * MathF.Sin(angle * 3f + phase)
                    + 0.12f * MathF.Cos(angle * 2f - phase * 2f) * (1f + _rhythmBass);
                points[j] = new SKPoint(MathF.Cos(angle) * radius, MathF.Sin(angle) * radius);
            }

            RhythmBlob.Rewind();
            RhythmBlob.MoveTo((points[^1].X + points[0].X) / 2f, (points[^1].Y + points[0].Y) / 2f);
            for (int j = 0; j < points.Length; j++)
            {
                var p = points[j];
                var q = points[(j + 1) % points.Length];
                RhythmBlob.QuadTo(p.X, p.Y, (p.X + q.X) / 2f, (p.Y + q.Y) / 2f);
            }
            RhythmBlob.Close();
            RhythmPaint.Shader = _rhythmShaders[i % _rhythmShaders.Length];
            RhythmPaint.Color = SKColors.White.WithAlpha((byte)MathF.Round(blobAlpha));
            canvas.Save();
            canvas.Translate(x, y);
            canvas.Scale(radiusX, radiusY);
            canvas.DrawPath(RhythmBlob, RhythmPaint);
            canvas.Restore();
        }
        if (fadeLayer) canvas.Restore();
        canvas.Restore();
    }

    private static SKColor[] GetRhythmArtworkPalette(SKBitmap? artwork)
    {
        if (ReferenceEquals(artwork, _rhythmSampledArtwork)) return _rhythmArtworkPalette;
        _rhythmSampledArtwork = artwork;
        _rhythmArtworkPalette = RhythmPinkPalette;
        if (artwork == null || artwork.Width == 0 || artwork.Height == 0)
            return _rhythmArtworkPalette;

        using var sample = artwork.Resize(new SKImageInfo(24, 24), SKFilterQuality.Low);
        if (sample == null) return _rhythmArtworkPalette;

        // 统计相近颜色并按占比和饱和度排序，避免同一色系的几个灰阶挤掉其他主色。
        var bins = new Dictionary<int, (int Count, int Red, int Green, int Blue)>();
        foreach (var pixel in sample.Pixels)
        {
            if (pixel.Alpha < 128) continue;
            int key = (pixel.Red >> 5) << 6 | (pixel.Green >> 5) << 3 | (pixel.Blue >> 5);
            var bin = bins.GetValueOrDefault(key);
            bins[key] = (bin.Count + 1, bin.Red + pixel.Red, bin.Green + pixel.Green, bin.Blue + pixel.Blue);
        }
        var candidates = bins.Values.Select(bin => (
            Color: new SKColor((byte)(bin.Red / bin.Count), (byte)(bin.Green / bin.Count), (byte)(bin.Blue / bin.Count)),
            bin.Count))
            .OrderByDescending(bin => bin.Count * (96 + Math.Max(bin.Color.Red, Math.Max(bin.Color.Green, bin.Color.Blue))
                - Math.Min(bin.Color.Red, Math.Min(bin.Color.Green, bin.Color.Blue))));
        var palette = new List<SKColor>(4);
        foreach (var candidate in candidates)
        {
            var color = candidate.Color;
            if (palette.Any(other => ColorDistanceSquared(color, other) < 42 * 42)) continue;
            palette.Add(color);
            if (palette.Count == 4) break;
        }

        // 纯色封面没有足够主色时，从原色生成明暗变化。
        if (palette.Count == 0) return _rhythmArtworkPalette;
        var primary = palette[0];
        if (palette.Count < 3)
            palette.Add(new SKColor((byte)((primary.Red + 255) / 2), (byte)((primary.Green + 255) / 2), (byte)((primary.Blue + 255) / 2)));
        if (palette.Count < 3)
            palette.Add(new SKColor((byte)(primary.Red / 2), (byte)(primary.Green / 2), (byte)(primary.Blue / 2)));
        return _rhythmArtworkPalette = palette.ToArray();
    }

    private static SKBitmap? _accentSource;
    private static int _accentGeneration = -1;
    private static SKColor _accentBase = MediaSpectrumPink;

    /// <summary>
    /// 沉浸封面的「强调色」，频谱小条用。
    /// 不用调色板里饱和度最高的那一档 —— 那经常只是封面里一小块口红/logo 的颜色，
    /// 大面积是米色/暖灰时就会挑出一个完全不相干的粉。这里取整张封面的平均色，
    /// 保留它的色相，再把饱和度抬到能看清的程度。
    /// </summary>
    /// <param name="generation">
    /// 封面代次（<see cref="MediaController.CoverGeneration"/>）。不能只用 bitmap 引用做缓存键：
    /// 播放器可能复用同一个 SKBitmap 实例来装不同封面，引用没变、颜色却该变了 ——
    /// 那就会表现为「所有歌都是同一个颜色」。
    /// </param>
    internal static SKColor ImmersiveAccentColor(SKBitmap? artwork, int generation, byte alpha)
    {
        if (artwork == null) return NeutralAccent.WithAlpha(alpha);
        if (generation != _accentGeneration || !ReferenceEquals(artwork, _accentSource))
        {
            _accentGeneration = generation;
            _accentSource = artwork;
            _accentBase = ComputeAccentBase(artwork);
            // 一首歌一行：颜色不对时能直接看到是「采样失败 / 灰度兜底 / 色相算错」哪一档。
            var center = artwork.GetPixel(artwork.Width / 2, artwork.Height / 2);
            Logger.Debug($"[频谱取色] gen={generation} 图={artwork.Width}x{artwork.Height}"
                + $" {artwork.ColorType}/{artwork.AlphaType}"
                + $" 中心=({center.Red},{center.Green},{center.Blue},{center.Alpha})"
                + $" → RGB({_accentBase.Red},{_accentBase.Green},{_accentBase.Blue})");
        }
        return _accentBase.WithAlpha(alpha);
    }

    private static SKBitmap? _logoAccentSource;
    private static SKColor _logoAccentBase = MediaSpectrumPink;

    /// <summary>
    /// 应用图标（logo）的主色：实况窗进度环在「SMTC / 在线封面都没有」时用它。
    /// 不能直接沿用封面的中心取色 —— 图标中间经常是透明留白或白色音符，中心取样会落到
    /// 灰白 / 透明上，环就变成一圈灰。这里按「占比 × 彩度」挑一档，得到的基本是品牌色。
    /// </summary>
    internal static SKColor LogoAccentColor(SKBitmap? artwork, byte alpha)
    {
        if (artwork == null) return NeutralAccent.WithAlpha(alpha);
        if (!ReferenceEquals(artwork, _logoAccentSource))
        {
            _logoAccentSource = artwork;
            _logoAccentBase = ComputeLogoAccentBase(artwork);
            Logger.Debug($"[进度环取色] 应用图标 {artwork.Width}x{artwork.Height}"
                + $" → RGB({_logoAccentBase.Red},{_logoAccentBase.Green},{_logoAccentBase.Blue})");
        }
        return _logoAccentBase.WithAlpha(alpha);
    }

    private static SKColor ComputeLogoAccentBase(SKBitmap artwork)
    {
        try
        {
            using var sample = artwork.Resize(new SKImageInfo(24, 24), SKFilterQuality.Low);
            if (sample == null) return NeutralAccent;

            var bins = new Dictionary<int, (int Count, int Red, int Green, int Blue)>();
            foreach (var pixel in sample.Pixels)
            {
                if (pixel.Alpha < 128) continue;   // 透明留白不参与
                int key = (pixel.Red >> 5) << 6 | (pixel.Green >> 5) << 3 | (pixel.Blue >> 5);
                var bin = bins.GetValueOrDefault(key);
                bins[key] = (bin.Count + 1, bin.Red + pixel.Red, bin.Green + pixel.Green, bin.Blue + pixel.Blue);
            }
            if (bins.Count == 0) return NeutralAccent;

            SKColor best = NeutralAccent;
            int bestScore = -1;
            foreach (var bin in bins.Values)
            {
                var color = new SKColor((byte)(bin.Red / bin.Count), (byte)(bin.Green / bin.Count), (byte)(bin.Blue / bin.Count));
                int chroma = Math.Max(color.Red, Math.Max(color.Green, color.Blue))
                             - Math.Min(color.Red, Math.Min(color.Green, color.Blue));
                // 与律动调色板同一口径：占比为主、彩度加成，大面积白底不会盖掉品牌色。
                int score = bin.Count * (96 + chroma);
                if (score <= bestScore) continue;
                bestScore = score;
                best = color;
            }
            return best;
        }
        catch
        {
            return NeutralAccent;
        }
    }

    // 没有封面 / 真的是灰度图时用的银灰，而不是粉色：粉色只该在「调色板里确实有粉」时出现。
    private static readonly SKColor NeutralAccent = new(208, 208, 214);

    private static SKColor ComputeAccentBase(SKBitmap artwork)
    {
        try
        {
            int w = artwork.Width, h = artwork.Height;
            if (w <= 0 || h <= 0) return NeutralAccent;

            // 直接取封面中心像素作为强调色：日志里中心读得到 (222,175,148)，
            // 但任何「先平均再转 HSL」的路径都会变成 (1,1,1)。这里不再做平均/转换，
            // 拿到的就是封面上真实存在的颜色，最坏也只是偏灰，不会黑。
            var center = artwork.GetPixel(w / 2, h / 2);
            if (center.Alpha >= 8 && center.Red + center.Green + center.Blue >= 60)
                return center;

            // 中心恰好是透明/黑色：退到四分之一处再试一次。
            var q = artwork.GetPixel(w / 4, h / 4);
            if (q.Alpha >= 8 && q.Red + q.Green + q.Blue >= 60)
                return q;

            return NeutralAccent;
        }
        catch
        {
            return NeutralAccent;
        }
    }

    private static int ColorDistanceSquared(SKColor a, SKColor b)
    {
        int r = a.Red - b.Red, g = a.Green - b.Green, bDistance = a.Blue - b.Blue;
        return r * r + g * g + bDistance * bDistance;
    }
}
