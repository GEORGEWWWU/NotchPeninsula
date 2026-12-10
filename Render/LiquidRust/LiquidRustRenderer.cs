using System.IO;
using System.Runtime.InteropServices;
using SkiaSharp;

namespace NotchPeninsula;

/// <summary>
/// 液态玻璃重制版的宿主入口。签名与 <see cref="LiquidGlass.Compose"/> 对齐，
/// Renderer 侧调用方无需改动。当前只支持圆角矩形岛体（刘海凹角按既定口径第二步再补）。
/// </summary>
internal static unsafe class LiquidRustRenderer
{
    private static string _lastError = "";
    private static long _lastDumpMs = -10000;

    /// <summary>设 NPS_RUST_DUMP=1 时每 2s 转储一次 content 与合成结果，供实机诊断。</summary>
    private static void Dump(string name, byte[] bgra, int w, int h)
    {
        try
        {
            string dir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "NotchPeninsula");
            using var bmp = new SKBitmap(w, h, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            Marshal.Copy(bgra, 0, bmp.GetPixels(), bgra.Length);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            using var fs = File.Create(Path.Combine(dir, name));
            data.SaveTo(fs);
        }
        catch { /* 转储失败不影响渲染 */ }
    }

    private static volatile int _glassLum;
    private static volatile bool _glassLumOk;

    /// <summary>最近一次 Rust 玻璃成品的中心平均亮度（0..255，BT.601）。自动主题文字黑白的判据。</summary>
    internal static int GlassLuminance => _glassLum;

    /// <summary>亮度是否来自一张真正合成出来的玻璃图（未合成时 _glassLum 是 0，不能当纯黑用）。</summary>
    internal static bool HasLuminance => _glassLumOk;

    // PSO/root signature 只在尺寸变化时重建：每帧 CreateGraphicsPipelineState 会直接掉帧。
    private sealed class PipelineCache
    {
        public int W, H;
        public IntPtr Root, Glass, PyrRoot, First, Down, Blit;
        public bool Valid => Root != IntPtr.Zero && Glass != IntPtr.Zero && PyrRoot != IntPtr.Zero
            && First != IntPtr.Zero && Down != IntPtr.Zero && Blit != IntPtr.Zero;
    }
    private static PipelineCache? _pipelines;

    private static PipelineCache? GetPipelines(int w, int h)
    {
        if (_pipelines is { } c && c.W == w && c.H == h && c.Valid) return c;
        byte[] vs = Shader("glass_vs.cso");
        byte[] ps = Shader("glass_ps.cso");
        byte[] pvs = Shader("pyramid_vs_full.cso");
        byte[] pps0 = Shader("pyramid_fs_down_first.cso");
        byte[] pps1 = Shader("pyramid_fs_down.cso");
        byte[] pblit = Shader("pyramid_fs_blit.cso");
        var next = new PipelineCache
        {
            W = w, H = h,
            Root = D3D12Context.CreateGlassRootSignature(),
            PyrRoot = D3D12Context.CreatePyramidRootSignature(),
        };
        next.Glass = D3D12Context.CreateGlassPipeline(next.Root, vs, ps, D3D12Context.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB);
        next.First = D3D12Context.CreatePipeline(next.PyrRoot, pvs, pps0, D3D12Context.DXGI_FORMAT_R16G16B16A16_FLOAT, false);
        next.Down = D3D12Context.CreatePipeline(next.PyrRoot, pvs, pps1, D3D12Context.DXGI_FORMAT_R16G16B16A16_FLOAT, false);
        next.Blit = D3D12Context.CreatePipeline(next.PyrRoot, pvs, pblit, D3D12Context.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB, false);
        if (!next.Valid)
        {
            foreach (IntPtr p in new[] { next.Blit, next.Down, next.First, next.PyrRoot, next.Glass, next.Root })
                if (p != IntPtr.Zero) Marshal.Release(p);
            _pipelines = null;
            _lastError = D3D12Context.DebugState;
            return null;
        }
        foreach (IntPtr p in new[] { _pipelines?.Blit ?? IntPtr.Zero, _pipelines?.Down ?? IntPtr.Zero,
                                     _pipelines?.First ?? IntPtr.Zero, _pipelines?.PyrRoot ?? IntPtr.Zero,
                                     _pipelines?.Glass ?? IntPtr.Zero, _pipelines?.Root ?? IntPtr.Zero })
            if (p != IntPtr.Zero) Marshal.Release(p);
        _pipelines = next;
        return next;
    }
    internal static string DebugState => string.IsNullOrEmpty(_lastError) ? D3D12Context.DebugState : _lastError;

    private static void Invalidate()
    {
        // 资源全部按帧重建；这里只清错误状态，保留设备以免反复初始化。
        _lastError = "";
    }

    /// <summary>
    /// src 是桌面抓屏在画布中的源矩形；w/h 是折射结果的像素尺寸；
    /// radiusTop/radiusBottom 是岛体上下圆角（px）。返回 BGRA8888 的合成位图。
    /// </summary>
    // 成品缓存（对齐 LiquidGlass.Compose 的 version 口径）：背板版本与几何参数都没变时直接复用，
    // 避免岛体 + 面板两个尺寸交替导致的每帧 D3D12 全管线重建（每秒 100+ 次合成会压出驱动层内存破坏）。
    private static int _cacheVer = -1;
    private static SKRect _cacheSrc;
    private static float _cacheW, _cacheH, _cacheRT, _cacheRB, _cacheFlare;
    private static SKBitmap? _cacheResult;

    internal static SKBitmap? Compose(SKImage backdrop, int version, SKRect src, float w, float h,
        float radiusTop, float radiusBottom, float flare)
    {
        if (backdrop == null || w < 1 || h < 1) return null;
        // src 越界：窗口长高（详情页展开）时背板抓屏图像滞后于绘制侧映射。
        // 越界采样发黑是「面板下半块黑层」的历史根因；但直接放弃合成会让面板退涂层，
        // 展开动画前 140ms 里没有玻璃（观感断档，追抓屏速度 7 版实测无效）。
        // 折中：把 src 夹回背板范围内继续合成 —— 采样内容纵向压缩，但全程保留真实玻璃纹理；
        // 抓屏追上后 src 不再越界，自动恢复精确映射。
        float cl = MathF.Max(0f, src.Left), ct = MathF.Max(0f, src.Top);
        float cr = MathF.Min(backdrop.Width, src.Right), cb = MathF.Min(backdrop.Height, src.Bottom);
        if (cr - cl < 2f || cb - ct < 2f)
        {
            _lastError = $"src({src.Left:F0},{src.Top:F0},{src.Right:F0},{src.Bottom:F0}) 完全超出背板 {backdrop.Width}x{backdrop.Height}";
            return null;
        }
        if (cl != src.Left || ct != src.Top || cr != src.Right || cb != src.Bottom)
        {
            _lastError = $"src 越界夹取 ({src.Left:F0},{src.Top:F0},{src.Right:F0},{src.Bottom:F0})→({cl:F0},{ct:F0},{cr:F0},{cb:F0}) 背板 {backdrop.Width}x{backdrop.Height}";
            src = new SKRect(cl, ct, cr, cb);
        }
        if (version == _cacheVer && _cacheResult != null
            && MathF.Abs(_cacheW - w) < 0.5f && MathF.Abs(_cacheH - h) < 0.5f
            && MathF.Abs(_cacheRT - radiusTop) < 0.5f && MathF.Abs(_cacheRB - radiusBottom) < 0.5f
            && MathF.Abs(_cacheFlare - flare) < 0.5f
            && MathF.Abs(_cacheSrc.Left - src.Left) < 0.5f && MathF.Abs(_cacheSrc.Top - src.Top) < 0.5f
            && MathF.Abs(_cacheSrc.Right - src.Right) < 0.5f && MathF.Abs(_cacheSrc.Bottom - src.Bottom) < 0.5f)
        {
            return _cacheResult;
        }
        int iw = Math.Max(1, (int)MathF.Round(w));
        int ih = Math.Max(1, (int)MathF.Round(h));
        try
        {
            if (!D3D12Context.EnsureInit()) { _lastError = D3D12Context.DebugState; return null; }

            // 1) content：从抓屏按 src 区域缩放到目标尺寸，转 BGRA
            var content = new byte[iw * ih * 4];
            using (var source = new SKBitmap(backdrop.Width, backdrop.Height, SKColorType.Bgra8888, SKAlphaType.Premul))
            {
                if (source.GetPixels() == IntPtr.Zero) return null;
                if (!backdrop.ReadPixels(source.Info, source.GetPixels(), source.RowBytes, 0, 0)) return null;
                using var scaled = new SKBitmap(iw, ih, SKColorType.Bgra8888, SKAlphaType.Premul);
                if (scaled.GetPixels() == IntPtr.Zero) return null;
                using var canvas = new SKCanvas(scaled);
                canvas.Clear(SKColors.Transparent);
                canvas.DrawBitmap(source, src, new SKRect(0, 0, iw, ih));
                // 行距比 iw*4 宽时整块拷贝会按 content 长度截断错行，按行搬。
                int srcRow = scaled.RowBytes;
                if (srcRow * ih == content.Length) Marshal.Copy(scaled.GetPixels(), content, 0, content.Length);
                else
                    for (int y = 0; y < ih; y++)
                        Marshal.Copy(IntPtr.Add(scaled.GetPixels(), y * srcRow), content, y * iw * 4, iw * 4);
            }

            var pipes = GetPipelines(iw, ih);
            if (pipes == null) return null;
            IntPtr rootSig = pipes.Root, glassPso = pipes.Glass, pyrRoot = pipes.PyrRoot;
            IntPtr psoFirst = pipes.First, psoDown = pipes.Down, blitPso = pipes.Blit;
            IntPtr srvHeap = IntPtr.Zero, tex = IntPtr.Zero, pyrTex = IntPtr.Zero;
            D3D12Context.Pyramid? pyramid = null;
            try
            {
                srvHeap = D3D12Context.CreateSrvHeap(5, out var srvCpu, out var srvGpu);
                if (srvHeap == IntPtr.Zero) return null;

                fixed (byte* p = content)
                {
                    if (!D3D12Context.UploadTexture2D(iw, ih, D3D12Context.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB,
                        p, iw * 4, out tex)) return null;
                }
                D3D12Context.CreateSrvTexture2D(tex, D3D12Context.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB, 1, srvCpu);

                pyramid = D3D12Context.Pyramid.Create(iw, ih);
                if (pyramid == null || !pyramid.AttachContent(tex, D3D12Context.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB)
                    || !pyramid.Build(pyrRoot, psoFirst, psoDown)) return null;

                // 单个圆角矩形形状：半径取上下圆角的较大值，按连续圆角映射到超椭圆
                float radius = MathF.Max(radiusTop, radiusBottom);
                float budget = MathF.Min(iw, ih) * 0.5f;
                float r = MathF.Min(radius, budget);
                float smoothing = MathF.Min(0.6f, MathF.Max(0f, budget / MathF.Max(r, 1f) - 1f));
                float extent = r * (1f + 0.42f * smoothing + 0.18f * smoothing * smoothing);
                float exponent = 2f + 0.95f * smoothing + 0.6f * smoothing * smoothing;

                var shape = new float[16];
                shape[0] = iw * 0.5f; shape[1] = ih * 0.5f; shape[2] = iw * 0.5f; shape[3] = ih * 0.5f;
                shape[4] = extent; shape[5] = 0f; shape[6] = 1f; shape[7] = 0f;
                shape[8] = 1f; shape[9] = 1f; shape[10] = exponent; shape[11] = 0f;
                shape[12] = MathF.Max(1f, MathF.Min(LiquidRustMaterial.Value(LiquidRustMaterial.Depth), budget));

                var mat = BuildMaterial(iw, ih);
                var group = new float[12];
                group[0] = 0f; group[1] = 0f; group[2] = iw; group[3] = ih;
                group[4] = BitConverter.Int32BitsToSingle(0);
                group[5] = BitConverter.Int32BitsToSingle(1);
                group[8] = 0f; group[9] = 1f;

                // 三个小上传缓冲常驻缓存（见 EnsureSmallBuffers），帧间只覆写内容。
                if (!EnsureSmallBuffers()) { _lastError = D3D12Context.DebugState; return null; }
                fixed (float* sp = shape) Buffer.MemoryCopy(sp, _shapesMap, SHAPES_CAP, shape.Length * sizeof(float));
                fixed (float* gr = group) Buffer.MemoryCopy(gr, _groupsMap, GROUPS_CAP, group.Length * sizeof(float));
                fixed (float* mt = mat) Buffer.MemoryCopy(mt, _matsMap, MATS_CAP, mat.Length * sizeof(float));

                D3D12Context.CreateSrvBuffer(_shapesBuf, 1, 64, D3D12Context.OffsetSrv(srvCpu, 0));
                D3D12Context.CreateSrvBuffer(_groupsBuf, 1, 48, D3D12Context.OffsetSrv(srvCpu, 1));
                D3D12Context.CreateSrvTexture2D(tex, D3D12Context.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB, 1,
                    D3D12Context.OffsetSrv(srvCpu, 2));
                pyramid.CreateGlassSrv(D3D12Context.OffsetSrv(srvCpu, 3));
                D3D12Context.CreateSrvBuffer(_matsBuf, 1, 144, D3D12Context.OffsetSrv(srvCpu, 4));

                float[] globals =
                [
                    iw, ih, 1f / iw, 1f / ih,
                    1f, pyramid.Levels, 1f, 0f,
                    0f, -1f, 0f, 0f,
                    0f, 0f, 0f, 0f,
                ];
                var pixels = new byte[iw * ih * 4];
                fixed (float* gp = globals) fixed (byte* op = pixels)
                {
                    // 第二个表是初始 content blit 的采样源：必须是槽 2 的 content 纹理，
                    // 传 srvGpu（槽 0）会把 shapes 缓冲当纹理采 → content 全是垃圾 → 玻璃纯白。
                    if (!D3D12Context.DrawContentThenGlass(iw, ih, rootSig, glassPso, pyrRoot, blitPso,
                        srvHeap, srvGpu, D3D12Context.OffsetSrvGpu(srvGpu, 2), gp, 1,
                        D3D12Context.DXGI_FORMAT_B8G8R8A8_UNORM_SRGB,
                        op, iw * 4)) return null;
                }

                var result = new SKBitmap(iw, ih, SKColorType.Bgra8888, SKAlphaType.Premul);
                if (result.GetPixels() == IntPtr.Zero) return null;
                Marshal.Copy(pixels, 0, result.GetPixels(), pixels.Length);

                // 与画布转储同档位：NPS_RUST_DUMP=1 为 2s 节流，=2 为 300ms 高频档。
                string dumpMode = Environment.GetEnvironmentVariable("NPS_RUST_DUMP") ?? "";
                int rustDumpIntervalMs = dumpMode == "1" ? 2000 : dumpMode == "2" ? 300 : int.MaxValue;
                if (rustDumpIntervalMs != int.MaxValue
                    && Environment.TickCount64 - _lastDumpMs >= rustDumpIntervalMs)
                {
                    _lastDumpMs = Environment.TickCount64;
                    Dump($"rust_content_{iw}x{ih}.png", content, iw, ih);
                    Dump($"rust_out_{iw}x{ih}.png", pixels, iw, ih);
                    Logger.Info($"[液态玻璃重制版] 转储 {iw}x{ih} src=({src.Left:F1},{src.Top:F1},{src.Right:F1},{src.Bottom:F1}) "
                        + $"背板 {backdrop.Width}x{backdrop.Height} 输出中心 BGRA=({pixels[(ih / 2 * iw + iw / 2) * 4]},"
                        + $"{pixels[(ih / 2 * iw + iw / 2) * 4 + 1]},{pixels[(ih / 2 * iw + iw / 2) * 4 + 2]},{pixels[(ih / 2 * iw + iw / 2) * 4 + 3]})");
                }

                // 与 LiquidGlass 同口径的成品亮度：中央 1/3..2/3 区域隔行采样，BT.601 加权。
                long sb = 0, sg = 0, sr = 0; int n = 0;
                for (int j = ih / 3; j < ih * 2 / 3; j += 2)
                    for (int i = iw / 3; i < iw * 2 / 3; i += 2)
                    {
                        int p = (j * iw + i) * 4;
                        sb += pixels[p]; sg += pixels[p + 1]; sr += pixels[p + 2];
                        n++;
                    }
                if (n > 0)
                {
                    _glassLum = (int)(((sb / n) * 29 + (sg / n) * 150 + (sr / n) * 77) >> 8);
                    _glassLumOk = true;
                }
                _cacheVer = version;
                _cacheSrc = src;
                _cacheW = w; _cacheH = h;
                _cacheRT = radiusTop; _cacheRB = radiusBottom; _cacheFlare = flare;
                _cacheResult = result;
                return result;
            }
            finally
            {
                pyramid?.Dispose();
                foreach (IntPtr p in new[] { pyrTex, tex, srvHeap })
                    if (p != IntPtr.Zero) Marshal.Release(p);
            }
        }
        catch (Exception ex)
        {
            _lastError = "[液态玻璃重制版] " + ex.Message;
            Invalidate();
            return null;
        }
    }

    /// <summary>
    /// 按 LiquidRustMaterial 的 8 档参数拼 MaterialGpu。色调在 Material::clear() 基础上
    /// 把 lift 0.063 / luminance_mix 0.04 两项提亮归零（用户裁决：clear 在浅色内容上偏白），
    /// 玻璃面 = 纯折射 + 模糊，高光/边缘光不受影响。adaptive=false
    /// → 原版 resolve 的 tau 白化与亮暗翻转整段跳过（与 renderer.rs 的 resolve 一致）。
    /// </summary>
    /// <summary>着色器必须来自嵌入资源：单文件发布后磁盘上没有散文件。</summary>
    private static byte[] Shader(string name)
    {
        string key = "data/shader/" + name;
        using var stream = typeof(LiquidRustRenderer).Assembly.GetManifestResourceStream(key)
            ?? throw new FileNotFoundException("缺少嵌入着色器 " + key);
        using var ms = new MemoryStream();
        stream.CopyTo(ms);
        return ms.ToArray();
    }

    private static float[] BuildMaterial(int w, int h)
    {
        float refr = LiquidRustMaterial.Value(LiquidRustMaterial.Refraction);
        float depth = LiquidRustMaterial.Value(LiquidRustMaterial.Depth);
        float disp = LiquidRustMaterial.Value(LiquidRustMaterial.Dispersion);
        float frost = LiquidRustMaterial.Value(LiquidRustMaterial.Frost);
        float splay = LiquidRustMaterial.Value(LiquidRustMaterial.Splay);
        float spec = LiquidRustMaterial.Value(LiquidRustMaterial.Specular);
        float rim = LiquidRustMaterial.Value(LiquidRustMaterial.Rim);
        float edge = LiquidRustMaterial.Value(LiquidRustMaterial.Edge);

        var m = new float[36];
        m[0] = refr; m[1] = 0f; m[2] = disp; m[3] = frost * 0.5f;
        m[4] = splay; m[5] = spec; m[6] = rim; m[7] = 0.098f;
        m[8] = 0f; m[9] = edge;
        m[12] = 8f; m[13] = 15f * 0.5f; m[14] = 0.02f;
        // clear() 亮暗两面同 tone，lift 与 luminance_mix 归零 → tone() 恒等变换，玻璃面不再提亮
        m[16] = 0f; m[17] = 1f; m[18] = 0f; m[19] = 0f;
        m[20] = 1f; m[21] = 0f;
        m[24] = 0f; m[25] = 1f; m[26] = 0f; m[27] = 0f;
        m[28] = 1f; m[29] = 0f;
        return m;
    }

    /// <summary>原版 resolve 的 tau：按岛体短边像素归一化 + smoothstep，驱动自适应参数。</summary>
    private static float AdaptTau(float minSide)
    {
        float tau = Math.Clamp((minSide - 44f) / (320f - 44f), 0f, 1f);
        return tau * tau * (3f - 2f * tau);
    }

    private static float Smoothstep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    // 形状/分组/材质三个小上传缓冲常驻缓存。此前每帧 Create→Map→写→Release，
    // 两次实机崩溃（AccessViolation in Memmove）都落在这一步，且集中在启动动画的尺寸抖动期；
    // 改为一次创建长期映射、帧间只覆写，写对象先经 ValidateMapped 校验，
    // 指针失效时优雅回退（玻璃短暂消失一帧）而不是进程崩溃。设备重建时按代数失效。
    private static int _smallBufGen = -1;
    private static IntPtr _shapesBuf, _groupsBuf, _matsBuf;
    private static void* _shapesMap, _groupsMap, _matsMap;

    // 上传缓冲容量（UPLOAD 堆一次建成长期复用）。容量不是结构大小：
    // 结构分别是 64B（16 floats）/ 48B（12 floats）/ 144B（36 floats），
    // 缓冲留了 4 倍余量。往映射指针写的字节数可以用容量，
    // 但从托管数组读的字节数只能用数组自身长度 —— 用容量等于越界读托管堆，
    // GC 段边界或数组正好收尾时就 AccessViolation（Memmove），即此前的偶发闪退。
    private const uint SHAPES_CAP = 256;
    private const uint GROUPS_CAP = 192;
    private const uint MATS_CAP = 576;

    private static bool EnsureSmallBuffers()
    {
        if (_shapesBuf != IntPtr.Zero && _smallBufGen == D3D12Context.Generation)
            return D3D12Context.ValidateMapped(_shapesMap, SHAPES_CAP)
                && D3D12Context.ValidateMapped(_groupsMap, GROUPS_CAP)
                && D3D12Context.ValidateMapped(_matsMap, MATS_CAP);

        ReleaseSmallBuffers();
        void* m1 = null, m2 = null, m3 = null;
        _shapesBuf = D3D12Context.CreateUploadBuffer(SHAPES_CAP, &m1);
        _groupsBuf = D3D12Context.CreateUploadBuffer(GROUPS_CAP, &m2);
        _matsBuf = D3D12Context.CreateUploadBuffer(MATS_CAP, &m3);
        _shapesMap = m1; _groupsMap = m2; _matsMap = m3;
        bool ok = _shapesBuf != IntPtr.Zero && _groupsBuf != IntPtr.Zero && _matsBuf != IntPtr.Zero;
        _smallBufGen = ok ? D3D12Context.Generation : -1;
        if (!ok) ReleaseSmallBuffers();
        return ok;
    }

    private static void ReleaseSmallBuffers()
    {
        foreach (IntPtr p in new[] { _shapesBuf, _groupsBuf, _matsBuf })
            if (p != IntPtr.Zero) Marshal.Release(p);
        _shapesBuf = _groupsBuf = _matsBuf = IntPtr.Zero;
        _shapesMap = _groupsMap = _matsMap = null;
        _smallBufGen = -1;
    }
}
