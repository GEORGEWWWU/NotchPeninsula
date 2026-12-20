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

    // PSO/root signature 按 (w,h) 缓存：岛体与实况窗面板会交替两种尺寸，各留一槽避免每帧重建；
    // 槽数封顶防动画期无限增长（淘汰最久未用的那套并释放）。
    private sealed class PipelineCache
    {
        public int W, H;
        public long LastUse;
        public IntPtr Root, Glass, PyrRoot, First, Down, Blit;
        public bool Valid => Root != IntPtr.Zero && Glass != IntPtr.Zero && PyrRoot != IntPtr.Zero
            && First != IntPtr.Zero && Down != IntPtr.Zero && Blit != IntPtr.Zero;
    }
    private const int PipelineCacheCap = 3;
    private static readonly List<PipelineCache> _pipelines = new();

    private static void ReleasePipelines(PipelineCache c)
    {
        foreach (IntPtr p in new[] { c.Blit, c.Down, c.First, c.PyrRoot, c.Glass, c.Root })
            if (p != IntPtr.Zero) Marshal.Release(p);
        c.Root = c.Glass = c.PyrRoot = c.First = c.Down = c.Blit = IntPtr.Zero;
    }

    private static PipelineCache? GetPipelines(int w, int h)
    {
        for (int i = 0; i < _pipelines.Count; i++)
        {
            var c = _pipelines[i];
            if (c.W == w && c.H == h && c.Valid)
            {
                c.LastUse = Environment.TickCount64;
                return c;
            }
        }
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
            ReleasePipelines(next);
            _lastError = D3D12Context.DebugState;
            return null;
        }
        if (_pipelines.Count >= PipelineCacheCap)
        {
            int oldest = 0;
            for (int i = 1; i < _pipelines.Count; i++)
                if (_pipelines[i].LastUse < _pipelines[oldest].LastUse) oldest = i;
            ReleasePipelines(_pipelines[oldest]);
            _pipelines.RemoveAt(oldest);
        }
        next.LastUse = Environment.TickCount64;
        _pipelines.Add(next);
        return next;
    }
    internal static string DebugState => string.IsNullOrEmpty(_lastError) ? D3D12Context.DebugState : _lastError;

    // ── 可复用的大缓冲：帧间只覆写，不再每次合成都 new 几 MB 的 LOH ──
    private static byte[] _content = Array.Empty<byte>();
    private static byte[] _pixels = Array.Empty<byte>();
    private static SKBitmap? _srcBitmap;
    private static SKBitmap? _scaledBitmap;
    private static int _scaledW, _scaledH;

    private static byte[] EnsureBuf(byte[] buf, int need)
    {
        if (buf.Length < need) return new byte[need];
        // 展开态结束后把过大的旧缓冲缩回去（>4 倍且 >1MB），别长期占着
        if (buf.Length > need * 4 && buf.Length > (1 << 20)) return new byte[need];
        return buf;
    }

    private static void ReleaseBuffers()
    {
        InvalidateResults();
        _content = Array.Empty<byte>();
        _pixels = Array.Empty<byte>();
        _srcBitmap?.Dispose();
        _srcBitmap = null;
        _scaledBitmap?.Dispose();
        _scaledBitmap = null;
        _scaledW = _scaledH = 0;
    }

    /// <summary>
    /// 作废成品缓存（保留 D3D12 设备 / PSO / 复用缓冲）。
    /// 玻璃参数（材质档位）一变必须调用：缓存键只看背板版本与几何，不看材质数值，
    /// 不清就会继续贴旧参数合成出来的位图，要等挪岛 / 桌面变化才更新。
    /// </summary>
    internal static void InvalidateResults()
    {
        foreach (var s in _results)
        {
            s.Result?.Dispose();
            s.Result = null;
        }
        _results.Clear();
        _glassLumOk = false;
    }

    private static void Invalidate()
    {
        // 释放缓存位图与复用缓冲（GPU 设备保留，避免反复初始化）
        ReleaseBuffers();
        _lastError = "";
    }

    /// <summary>
    /// src 是桌面抓屏在画布中的源矩形；w/h 是折射结果的像素尺寸；
    /// radiusTop/radiusBottom 是岛体上下圆角（px）。返回 BGRA8888 的合成位图。
    /// </summary>
    // ── 成品缓存：多槽 LRU（岛体 + 面板各一槽互相不顶掉），淘汰时释放旧位图 ──
    private sealed class ResultSlot
    {
        public int Ver;
        public SKRect Src;
        public float W, H, RT, RB, Flare;
        public SKBitmap? Result;
        public long LastUse;
    }
    // 合成结果缓存容量：岛体 + 实况窗气泡 + 面板弹出态 + 悬停态至少 4 种几何会交替出现，
    // 容量只留 2 会立刻互相顶掉 → 每帧都全量重合成（玻璃卡顿的主因之一）。每槽约 0.5~1MB。
    private const int ResultCacheCap = 4;
    private static readonly List<ResultSlot> _results = new();

    private static ResultSlot? FindResult(int version, SKRect src, float w, float h,
        float radiusTop, float radiusBottom, float flare)
    {
        for (int i = 0; i < _results.Count; i++)
        {
            var s = _results[i];
            if (s.Result == null || s.Ver != version) continue;
            if (MathF.Abs(s.W - w) < 0.5f && MathF.Abs(s.H - h) < 0.5f
                && MathF.Abs(s.RT - radiusTop) < 0.5f && MathF.Abs(s.RB - radiusBottom) < 0.5f
                && MathF.Abs(s.Flare - flare) < 0.5f
                && MathF.Abs(s.Src.Left - src.Left) < 0.5f && MathF.Abs(s.Src.Top - src.Top) < 0.5f
                && MathF.Abs(s.Src.Right - src.Right) < 0.5f && MathF.Abs(s.Src.Bottom - src.Bottom) < 0.5f)
            {
                s.LastUse = Environment.TickCount64;
                return s;
            }
        }
        return null;
    }

    private static void StoreResult(int version, SKRect src, float w, float h,
        float radiusTop, float radiusBottom, float flare, SKBitmap result)
    {
        if (_results.Count >= ResultCacheCap)
        {
            int oldest = 0;
            for (int i = 1; i < _results.Count; i++)
                if (_results[i].LastUse < _results[oldest].LastUse) oldest = i;
            _results[oldest].Result?.Dispose();
            _results.RemoveAt(oldest);
        }
        _results.Add(new ResultSlot
        {
            Ver = version, Src = src, W = w, H = h,
            RT = radiusTop, RB = radiusBottom, Flare = flare,
            Result = result, LastUse = Environment.TickCount64,
        });
    }

    /// <summary>
    /// 作废当前这张合成结果。材质切换（插件背景 ↔ 液态玻璃重制版）必须调用：
    /// 缓存键里只有「背板版本 + 几何」，窗口没动、桌面也没动时它会一直复用上一张，
    /// 而上一张可能是切换瞬间「岛体还在捕获里」的那一帧 —— 表现就是玻璃里永久带着岛体自身（重影）。
    /// </summary>
    internal static void InvalidateComposeCache()
    {
        // 只丢引用、不 Dispose：本方法由 UI 线程（材质切换）调用，而渲染线程可能正拿着
        // 上一次返回的位图在画，直接 Dispose 会崩。材质切换是低频操作，交给 GC 回收即可。
        _results.Clear();
    }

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
        if (FindResult(version, src, w, h, radiusTop, radiusBottom, flare) is { Result: { } hit })
            return hit;
        int iw = Math.Max(1, (int)MathF.Round(w));
        int ih = Math.Max(1, (int)MathF.Round(h));
        try
        {
            if (!D3D12Context.EnsureInit()) { _lastError = D3D12Context.DebugState; return null; }

            // 1) content：只读 src 覆盖的那一小块背板（不再整张背板读一遍进内存）
            int need = iw * ih * 4;
            _content = EnsureBuf(_content, need);
            _pixels = EnsureBuf(_pixels, need);
            byte[] content = _content, pixels = _pixels;
            int rx = Math.Max(0, (int)MathF.Floor(src.Left));
            int ry = Math.Max(0, (int)MathF.Floor(src.Top));
            int rw = Math.Min(backdrop.Width - rx, (int)MathF.Ceiling(src.Right) - rx);
            int rh = Math.Min(backdrop.Height - ry, (int)MathF.Ceiling(src.Bottom) - ry);
            if (rw < 1 || rh < 1) return null;
            if (_srcBitmap == null || _srcBitmap.Width != rw || _srcBitmap.Height != rh)
            {
                _srcBitmap?.Dispose();
                _srcBitmap = new SKBitmap(rw, rh, SKColorType.Bgra8888, SKAlphaType.Premul);
            }
            var source = _srcBitmap;
            if (source.GetPixels() == IntPtr.Zero) return null;
            if (!backdrop.ReadPixels(source.Info, source.GetPixels(), source.RowBytes, rx, ry)) return null;
            if (_scaledBitmap == null || _scaledW != iw || _scaledH != ih)
            {
                _scaledBitmap?.Dispose();
                _scaledBitmap = new SKBitmap(iw, ih, SKColorType.Bgra8888, SKAlphaType.Premul);
                _scaledW = iw; _scaledH = ih;
            }
            var scaled = _scaledBitmap;
            if (scaled.GetPixels() == IntPtr.Zero) return null;
            using (var canvas = new SKCanvas(scaled))
            {
                canvas.Clear(SKColors.Transparent);
                canvas.DrawBitmap(source,
                    new SKRect(src.Left - rx, src.Top - ry, src.Right - rx, src.Bottom - ry),
                    new SKRect(0, 0, iw, ih));
            }
            // 行距比 iw*4 宽时整块拷贝会按 content 长度截断错行，按行搬。
            int srcRow = scaled.RowBytes;
            if (srcRow * ih == need) Marshal.Copy(scaled.GetPixels(), content, 0, need);
            else
                for (int y = 0; y < ih; y++)
                    Marshal.Copy(IntPtr.Add(scaled.GetPixels(), y * srcRow), content, y * iw * 4, iw * 4);

            var pipes = GetPipelines(iw, ih);
            if (pipes == null) return null;
            IntPtr rootSig = pipes.Root, glassPso = pipes.Glass, pyrRoot = pipes.PyrRoot;
            IntPtr psoFirst = pipes.First, psoDown = pipes.Down, blitPso = pipes.Blit;
            IntPtr srvHeap = IntPtr.Zero, tex = IntPtr.Zero;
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
                if (result.GetPixels() == IntPtr.Zero) { result.Dispose(); return null; }
                Marshal.Copy(pixels, 0, result.GetPixels(), need);

                // 与画布转储同档位：NPS_RUST_DUMP=1 为 2s 节流，=2 为 300ms 高频档。
                string dumpMode = Environment.GetEnvironmentVariable("NPS_RUST_DUMP") ?? "";
                int rustDumpIntervalMs = dumpMode == "1" ? 2000 : dumpMode == "2" ? 300 : int.MaxValue;
                if (rustDumpIntervalMs != int.MaxValue
                    && Environment.TickCount64 - _lastDumpMs >= rustDumpIntervalMs)
                {
                    _lastDumpMs = Environment.TickCount64;
                    Dump($"rust_content_{iw}x{ih}.png", content, iw, ih);
                    Dump($"rust_out_{iw}x{ih}.png", pixels, iw, ih);
                    Logger.Info($"[液态玻璃] 转储 {iw}x{ih} src=({src.Left:F1},{src.Top:F1},{src.Right:F1},{src.Bottom:F1}) "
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
                StoreResult(version, src, w, h, radiusTop, radiusBottom, flare, result);
                return result;
            }
            finally
            {
                pyramid?.Dispose();
                if (tex != IntPtr.Zero) Marshal.Release(tex);
                if (srvHeap != IntPtr.Zero) Marshal.Release(srvHeap);
            }
        }
        catch (Exception ex)
        {
            Invalidate();
            _lastError = "[液态玻璃] " + ex.Message;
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
