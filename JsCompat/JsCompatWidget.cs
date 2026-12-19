using NotchPeninsula.Plugins;
using SkiaSharp;

namespace NotchPeninsula.JsCompat;

/// <summary>
/// 岛仔插件在 NPS 岛上的组件。
///
/// <para><b>只读快照：</b>Layout / Draw / HitTest 全部从 <see cref="JsCompatEntry.Output"/> 读，
/// 后台线程换引用发布。渲染线程上没有任何锁、没有任何 JS —— 脚本慢不会让岛掉帧。</para>
///
/// <para><b>折叠态：</b>一律只显示插件名。岛仔的 <c>card</c> / <c>pinned</c> 各有排版意图，
/// 塞进 NPS 的一行里必然要裁要和邻居抢宽度，统一成名字后岛上的排布稳定可预测；
/// 具体内容（card / status / canvas）全部在详情页里看。</para>
/// </summary>
public sealed class JsCompatWidget : IAutoWidthWidget
{
    // 折叠态只显示插件名：所有岛仔插件统一用同一个字号。
    private const float CardTextSize = 15f;

    private readonly JsCompatEntry _entry;
    private IPluginHost? _host;
    private JsCompatDetailPage? _detail;

    // 渲染线程专用画笔：稳态每帧只改属性，不分配。字体面每帧现取（宿主换字体会 Dispose 旧的）。
    private static readonly SKPaint CardPaint = new() { IsAntialias = true };

    public JsCompatWidget(JsCompatEntry entry) => _entry = entry;

    public string Id => "jscompat." + Safe(_entry.Id);

    public string DisplayName => _entry.Name;

    public bool WidthVaries => true;

    public IDetailPage? DetailPage => _detail ??= new JsCompatDetailPage(_entry);

    /// <summary>
    /// 折叠态一律只显示插件名（和这一版之前一致）。
    ///
    /// <para>试过「按插件注册的 pinned 内容渲染」，结果岛上每一格宽窄不一、和邻居抢位置，
    /// 反而更乱 —— 常驻内容还是留到点开的详情页里看。</para>
    /// </summary>
    public Box? Layout(float availableHeight)
    {
        if (_entry.Retired || !_entry.Enabled || !_entry.DisplayShown || !JsCompatService.Instance.GlobalEnabled) return null;
        return WidgetKit.Text(Clip(_entry.Name, 20), CardTextSize, TextWeight.Normal);
    }

    public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
    {
        var content = WidgetKit.ContentRect(rect);
        byte alpha = frame.Alpha;

        var paint = CardPaint;
        paint.Typeface = FontConfig.Normal;
        paint.TextSize = CardTextSize;
        paint.Color = frame.Theme.TextColor.WithAlpha(alpha);
        paint.TextAlign = SKTextAlign.Left;

        string name = Clip(_entry.Name, 20);
        if (name.Length == 0) return;

        // 按字形度量把这一行垂直居中到折叠态槽位里（不要用固定 0.36×字号 的拍脑袋基线，
        // 否则换字体 / 改字号后名字会偏高或偏低，和对齐的相邻插件不在一条线上）。
        var fm = paint.FontMetrics;
        float baseline = content.MidY + frame.TextOffsetY - (fm.Ascent + fm.Descent) * 0.5f;
        canvas.DrawText(Ellipsize(name, paint, content.Width), content.Left,
            baseline, paint);
    }

    public WidgetHit HitTest(float x, float y, SKRect rect)
        => !_entry.Retired && rect.Contains(x, y) ? new WidgetHit("open") : WidgetHit.None;

    public void OnLeftClick(string? action, float x, float y) => OpenDetail();

    public bool AcceptsRightClick => true;

    public void OnRightClick() => OpenDetail();

    public void OnActivate(IPluginHost host) => _host = host;

    public void OnDeactivate() { }

    private void OpenDetail()
    {
        if (_entry.Retired)
        {
            // 退休的组件现在会被宿主摘掉，正常走不到这里；留着这条是为了兜住
            // 「摘除失败」的情况，并且**必须留痕** —— 静默 return 正是「右键没反应」的元凶之一。
            Logger.Warn($"[JsCompat] {_entry.Id} 已退休，忽略这次展开");
            return;
        }

        if (_host == null)
        {
            Logger.Warn($"[JsCompat] {_entry.Id} 没有宿主句柄（OnActivate 没跑到），无法展开详情页");
            return;
        }

        // **不再因为「还没有输出」而静默 return**：新导入的插件脚本可能还没跑完，或者跑失败了，
        // 那恰恰是用户最想看到原因的时刻。面板里本来就会画出错误 / 「这个插件没有 status 输出」。
        // 以前这一行直接 return，表现就是「右键点了跟没点一样」。
        if (_entry.Output.Status == null && _entry.Output.Canvas == null && _entry.Output.Error.Length == 0)
            Logger.Info($"[JsCompat] {_entry.Id} 暂时没有输出，仍然展开详情页（面板显示空态）");

        try { _host.OpenDetailPage(Id); }
        catch (Exception ex) { Logger.Warn($"[JsCompat] 打开详情页失败: {ex.Message}"); }
    }

    private static string Safe(string id)
    {
        var sb = new System.Text.StringBuilder(id.Length);
        foreach (char c in id) sb.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        return sb.ToString();
    }

    private static string FirstLine(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        int cut = text.IndexOfAny(new[] { '\n', '\r' });
        string line = cut >= 0 ? text[..cut] : text;
        return line.Trim();
    }

    private static string Clip(string text, int max)
        => text.Length <= max ? text : text[..Math.Max(1, max - 1)] + "…";

    internal static string Ellipsize(string text, SKPaint paint, float maxWidth)
    {
        if (maxWidth <= 0f) return "";
        if (paint.MeasureText(text) <= maxWidth) return text;
        if (paint.MeasureText("…") > maxWidth) return "";

        int lo = 0, hi = text.Length - 1;
        while (hi - lo > 1)
        {
            int mid = (lo + hi) >> 1;
            if (paint.MeasureText(string.Concat(text.AsSpan(0, mid), "…")) <= maxWidth) lo = mid;
            else hi = mid;
        }
        return lo == 0 ? "…" : string.Concat(text.AsSpan(0, lo), "…");
    }
}

/// <summary>
/// <c>status</c> 的详情页。照岛仔的结构化字段重排一遍：标题 / 状态 / 摘要 / 进度 /
/// 指标 / 列表 / 迷你曲线 / 备注。
///
/// <para>排版按固定设计尺寸做，再由宿主给的 rect 等比缩放 —— 展开弹簧动画期间不会每帧重排。</para>
/// </summary>
public sealed class JsCompatDetailPage : IDetailPage
{
    /// <summary>状态页（非画布）的设计宽度。</summary>
    private const float W = 340f;
    private const float Pad = 16f;
    private const float TitleBaseline = 30f;
    private const float SummaryLineH = 17f;
    private const float ItemRowH = 22f;

    /// <summary>标题行高度：画布从这条线下面开始画。</summary>
    private const float HeaderH = 44f;

    /// <summary>
    /// 画布四周的留白。**必须 ≥ 岛体底部圆角半径（20）的一半以上**：
    /// 之前只留 10px，日历卡片正好压到岛体圆角上，右下/左下角被啃掉一块，
    /// 看起来就是「内容被切了一点」。16px 在 20 半径下已经只剩 0.4px 的侵入。
    /// </summary>
    private const float CanvasPad = 16f;

    private readonly JsCompatEntry _entry;

    // 详情页只在展开期间绘制；同样是每帧改属性、不分配。
    private static readonly SKPaint DetailPaint = new() { IsAntialias = true };

    // 画布页：滚动偏移（按节点 id）。鼠标坐标反算走 LayoutCanvas + 传入 rect，不缓存绘制态。
    private readonly Dictionary<string, float> _scroll = new(StringComparer.Ordinal);

    // 指针位置（详情页局部坐标）：用于画布 hover 效果
    private float _mouseX, _mouseY;
    private bool _mouseIn;

    public JsCompatDetailPage(JsCompatEntry entry) => _entry = entry;

    /// <summary>
    /// 尺寸随内容变：**必须开**。
    ///
    /// <para>默认 false = 只在展开那一刻测一次。第一次打开时插件可能还没跑完（Output 还是空的，
    /// 面板按 340×128 定死），之后画布出来了也不会重测 —— 表现就是内容永远比面板大一圈、
    /// 底下被切掉一条。开着它宿主每帧读一次宽高，画布尺寸一变（换筛选、插件改版面）岛体跟着长。</para>
    ///
    /// <para>代价只是每帧两次纯算术调用（MeasureWidth/Height 不分配、不碰 JS），不影响帧率。</para>
    /// </summary>
    public bool ResizeWithContent => true;

    /// <summary>画布页按「画布宽 + 两侧留白」给面板宽度，让画布能 1:1 显示（和岛仔一致）。</summary>
    private float DesignW => _entry.Output.Canvas is { } c
        ? Math.Clamp(c.Width + CanvasPad * 2f, 260f, 520f)
        : W;

    // 纯算术、不分配、不落日志：宿主每帧都会问一次。
    public float MeasureWidth() => DesignW;

    public float MeasureHeight() => MeasureHeightCore();

    private float MeasureHeightCore()
    {
        var output = _entry.Output;
        // 画布状态页：标题行 + 画布（按面板宽等比）+ 上下留白
        if (output.Canvas is { } c)
            return Math.Clamp(HeaderH + (DesignW - CanvasPad * 2f) * c.Height / Math.Max(1f, c.Width) + CanvasPad,
                140f, 480f);

        var status = output.Status;
        if (status == null) return 128f;

        float h = 46f;
        if (status.Summary.Length > 0) h += status.Summary.Length > 60 ? 2 * SummaryLineH : SummaryLineH;
        if (status.ProgressPct.HasValue) h += 34f;
        if (status.Metrics.Count > 0) h += (float)Math.Ceiling(status.Metrics.Count / 2.0) * 38f;
        if (status.Items.Count > 0) h += status.Items.Count * ItemRowH + 8f;
        if (status.Series.Length > 1) h += 56f;
        if (status.Note.Length > 0) h += 20f;
        if (status.Tags.Length > 0) h += 22f;
        h += Pad;
        return Math.Clamp(h, 96f, 460f);
    }

    private void DrawCanvasPage(SKCanvas canvas, SKRect rect, WidgetFrame frame, IslandCanvas model)
    {
        // 按设计尺寸排版，再整体缩放 —— 和 BilibiliDetailPage 同一套口径：**缩放上限 1**。
        LayoutCanvas(rect, model, out float scale, out float pageTx, out float pageTy, out _);
        if (scale <= 0f) return;

        canvas.Save();
        canvas.ClipRect(rect);
        canvas.Translate(pageTx, pageTy);
        canvas.Scale(scale);

        byte alpha = frame.Alpha;
        var paint = DetailPaint;
        paint.Style = SKPaintStyle.Fill;
        paint.StrokeWidth = 1f;
        paint.Typeface = FontConfig.SemiBold;
        paint.TextSize = 15f;
        paint.Color = frame.Theme.TextColor.WithAlpha(alpha);
        paint.TextAlign = SKTextAlign.Left;

        var status = _entry.Output.Status;
        string title = status != null && status.Label.Length > 0 ? status.Label : _entry.Name;
        canvas.DrawText(JsCompatWidget.Ellipsize(title, paint, DesignW - Pad - 100f), Pad, 26f, paint);

        string stateLabel = status != null ? StateLabel(status.State) : "";
        if (stateLabel.Length > 0)
        {
            paint.TextSize = 10.5f;
            paint.Typeface = FontConfig.Normal;
            paint.Color = StateColor(status!.State, frame.Theme.SubTextColor).WithAlpha(alpha);
            float w = paint.MeasureText(stateLabel);
            canvas.DrawText(stateLabel, DesignW - Pad - w, 26f, paint);
        }

        LayoutCanvas(rect, model, out _, out _, out _, out var target);

        // 指针 → 画布设计坐标，交给 IslandCanvas 判 hover（票券 hover.lift、胶囊 hover.fill）
        SKPoint? pointer = null;
        if (_mouseIn && TryToCanvas(model, _mouseX, _mouseY, rect, out float hx, out float hy))
            pointer = new SKPoint(hx, hy);

        model.Draw(canvas, target, frame.Theme, alpha, _scroll, pointer);

        canvas.Restore();
    }

    /// <summary>鼠标在详情页里移动：记下位置，下一帧画 hover 态。</summary>
    public void OnMouseMove(float x, float y)
    {
        _mouseX = x;
        _mouseY = y;
        _mouseIn = true;
    }

    public void OnMouseLeave() => _mouseIn = false;

    /// <summary>
    /// 画布页布局：设计尺寸 → 宿主 rect 的映射。Draw 和 HitTest 都走这里，
    /// **不能只靠 Draw 里缓存的变换** —— 详情页不一定每帧重绘，缓存的变换可能是动画中间态的。
    /// </summary>
    private void LayoutCanvas(SKRect rect, IslandCanvas model, out float scale, out float tx, out float ty, out SKRect target)
    {
        float designH = MeasureHeight();

        // 缩放**只由宽度驱动，且连续**。
        //
        // 三条实测依据（log 里 rect 的真实取值）：
        //   · 定型时 rect == 设计尺寸（432x260 = 432x260）→ 定型后根本不需要缩放；
        //   · 展开起点 rect 是 988x40 —— **高度只有 40**，若按高度拟合会缩到 15%，内容先变成
        //     一个小点再放大，「闪两下」就是这么来的；
        //   · 弹簧过冲会把宽度压到 361（< 432）—— 不跟着收，内容就被 rect 两边各裁 35px，
        //     过冲回弹时又放回来，看着就是「被截了一下」。
        //
        // 所以：宽度 > 设计 → 1（不放大，988 那一帧内容居中即可）；宽度 < 设计 → 等比收到刚好放下。
        // 跟着单帧矩形连续变化，不做「定型判定」也不做取整 —— 任何阈值切换都会变成一次跳变。
        scale = rect.Width > 1f ? Math.Min(1f, rect.Width / DesignW) : 1f;

        tx = rect.Left + (rect.Width - DesignW * scale) / 2f;
        ty = rect.Top;   // 顶部对齐：展开过程中内容原地不动，面板从上往下撑开

        target = new SKRect(CanvasPad, HeaderH, DesignW - CanvasPad, designH - CanvasPad);
    }

    /// <summary>画布页有没有可滚的地方：有才拦滚轮，别把宿主其它滚轮语义吃掉。</summary>
    public bool WantsWheel => _entry.Output.Canvas?.HasScroll == true;

    /// <summary>滚轮：按节点 scroll.content 限制范围，一格 34px（岛仔手感接近行高）。</summary>
    public void OnWheel(int delta, float x, float y)
    {
        var model = _entry.Output.Canvas;
        if (model == null || delta == 0) return;

        foreach (var area in model.ScrollAreas())
        {
            float max = Math.Max(0f, area.Content - area.ViewSize);
            if (max <= 0f) continue;

            _scroll.TryGetValue(area.Id, out float cur);
            float step = delta / 120f * 34f;
            _scroll[area.Id] = Math.Clamp(cur - step, 0f, max);
            return;   // 详情页只有一个列表，滚它就行
        }
    }

    /// <summary>详情页局部坐标 → 画布设计坐标（用传入 rect 现算，不读绘制缓存）。</summary>
    private bool TryToCanvas(IslandCanvas model, float x, float y, SKRect rect, out float cx, out float cy)
    {
        cx = cy = 0f;
        LayoutCanvas(rect, model, out float scale, out float tx, out float ty, out var target);
        if (scale <= 0.001f) return false;

        float dx = ((rect.Left + x) - tx) / scale;
        float dy = ((rect.Top + y) - ty) / scale;

        float s = Math.Min(target.Width / Math.Max(1f, model.Width), target.Height / Math.Max(1f, model.Height));
        if (s <= 0.001f) return false;

        float ox = target.Left + (target.Width - model.Width * s) / 2f;
        float oy = target.Top + (target.Height - model.Height * s) / 2f;

        cx = (dx - ox) / s;
        cy = (dy - oy) / s;
        return true;
    }

    public WidgetHit HitTest(float x, float y, SKRect rect)
    {
        if (_entry.Output.Canvas is { } model && TryToCanvas(model, x, y, rect, out float cx, out float cy)
            && model.HitTest(cx, cy, _scroll) is { Length: > 0 } action)
            return new WidgetHit(action);

        // 画布空白处照样能点开（和以前一致）
        return rect.Contains(x, y) ? new WidgetHit("open") : WidgetHit.None;
    }

    /// <summary>画布上的可点区域（筛选胶囊 / 票券 / 恢复最近）→ 带 action 重跑一次插件。</summary>
    public void OnAction(string? action, float x, float y)
    {
        if (string.IsNullOrEmpty(action) || action == "open") return;

        // 岛仔的 hit 也可以写成 { open: "https://..." }：点开链接（只放行 http/https）
        if (action.StartsWith("open:", StringComparison.Ordinal))
        {
            string url = action[5..];
            if (url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)
                || url.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
            {
                try { System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(url) { UseShellExecute = true }); }
                catch (Exception ex) { Logger.Warn($"[JsCompat] 打开链接失败: {ex.Message}"); }
            }
            return;
        }

        JsCompatService.Instance.InvokeAction(_entry.Id, action);
    }

    public void Draw(SKCanvas canvas, SKRect rect, WidgetFrame frame)
    {
        // 画布页单独走一套：直接按宿主给的 rect 排版，不参与「设计尺寸 → 等比缩放」，
        // 否则 header 和画布会各自按不同基准落位、互相压住。
        if (_entry.Output.Canvas is { } canvasModel)
        {
            DrawCanvasPage(canvas, rect, frame, canvasModel);
            return;
        }

        float designH = MeasureHeight();
        // 和画布页同一口径：只按宽度连续缩（高度在展开动画里从 40 起跳，按它拟合会缩成一小团）。
        float scale = rect.Width > 1f ? Math.Min(1f, rect.Width / W) : 1f;
        if (scale <= 0f) return;

        canvas.Save();
        canvas.ClipRect(rect);
        canvas.Translate(rect.MidX - W * scale / 2f, rect.Top + Math.Max(0f, (rect.Height - designH * scale) / 2f));
        canvas.Scale(scale);

        byte alpha = frame.Alpha;
        var paint = DetailPaint;
        paint.Style = SKPaintStyle.Fill;
        paint.StrokeWidth = 1f;
        var output = _entry.Output;
        var status = output.Status;

        float y = TitleBaseline;

        // 下面整段都假定 status 非空：is null + 提前 return 是编译器唯一能可靠追踪的写法
        // （早先写的是 == null，再加上 411/414 两处多余的 status != null 判断，
        //   可空流分析在合并分支时把状态算回了「可能为空」，于是 427 行报 CS8602）。
        if (status is null)
        {
            paint.TextSize = 13.5f;
            paint.Typeface = FontConfig.SemiBold;
            paint.Color = frame.Theme.TextColor.WithAlpha(alpha);
            canvas.DrawText(_entry.Name, Pad, y, paint);

            paint.TextSize = 11.5f;
            paint.Typeface = FontConfig.Normal;
            paint.Color = frame.Theme.SubTextColor.WithAlpha(alpha);
            string msg = output.Error.Length > 0 ? output.Error : "这个插件没有 status 输出";
            canvas.DrawText(JsCompatWidget.Ellipsize(msg, paint, W - Pad * 2), Pad, y + 22, paint);
            canvas.Restore();
            return;
        }

        // ── 标题 + 状态标签 ──
        paint.TextSize = 15f;
        paint.Typeface = FontConfig.SemiBold;
        paint.Color = frame.Theme.TextColor.WithAlpha(alpha);
        string title = status.Label.Length > 0 ? status.Label : _entry.Name;
        canvas.DrawText(JsCompatWidget.Ellipsize(title, paint, W - Pad * 2 - 60), Pad, y, paint);

        string stateLabel = StateLabel(status.State);
        if (stateLabel.Length > 0)
        {
            paint.TextSize = 10.5f;
            paint.Typeface = FontConfig.Normal;
            paint.Color = StateColor(status.State, frame.Theme.SubTextColor).WithAlpha(alpha);
            float w = paint.MeasureText(stateLabel);
            canvas.DrawText(stateLabel, W - Pad - w, y, paint);
        }

        y += 8f;

        // ── 摘要 ──
        if (status.Summary.Length > 0)
        {
            paint.TextSize = 11.5f;
            paint.Typeface = FontConfig.Normal;
            paint.Color = frame.Theme.SubTextColor.WithAlpha(alpha);
            foreach (var line in Wrap(status.Summary, paint, W - Pad * 2, 2))
            {
                y += SummaryLineH;
                canvas.DrawText(line, Pad, y, paint);
            }
        }

        // ── 进度 ──
        if (status.ProgressPct.HasValue)
        {
            y += 14f;
            float barW = W - Pad * 2;
            var track = new SKRect(Pad, y, Pad + barW, y + 6f);
            paint.Color = frame.Theme.SubTextColor.WithAlpha((byte)(alpha * 0.25f));
            canvas.DrawRoundRect(track, 3, 3, paint);
            paint.Color = StateColor(status.State, frame.Theme.TextColor).WithAlpha(alpha);
            canvas.DrawRoundRect(new SKRect(Pad, y, Pad + barW * (float)(status.ProgressPct.Value / 100.0), y + 6f), 3, 3, paint);
            y += 8f;
        }

        // ── 指标：两列 ──
        if (status.Metrics.Count > 0)
        {
            y += 10f;
            float colW = (W - Pad * 2) / 2f;
            for (int i = 0; i < status.Metrics.Count; i++)
            {
                int col = i % 2, row = i / 2;
                float x = Pad + col * colW;
                float top = y + row * 38f;

                paint.TextSize = 10.5f;
                paint.Typeface = FontConfig.Normal;
                paint.Color = frame.Theme.SubTextColor.WithAlpha(alpha);
                canvas.DrawText(status.Metrics[i].Label, x, top + 12, paint);

                paint.TextSize = 14f;
                paint.Typeface = FontConfig.SemiBold;
                paint.Color = frame.Theme.TextColor.WithAlpha(alpha);
                canvas.DrawText(JsCompatWidget.Ellipsize(status.Metrics[i].Value, paint, colW - 8), x, top + 30, paint);
            }
            y += (float)Math.Ceiling(status.Metrics.Count / 2.0) * 38f;
        }

        // ── 列表 ──
        if (status.Items.Count > 0)
        {
            float rowTop = y + 4f;
            paint.TextSize = 11.5f;
            for (int i = 0; i < status.Items.Count; i++)
            {
                float top = rowTop + i * ItemRowH;
                if (i > 0)
                {
                    paint.Color = frame.Theme.SubTextColor.WithAlpha((byte)(alpha * 0.12f));
                    canvas.DrawRect(Pad, top + 1, W - Pad * 2, 0.6f, paint);
                }

                paint.Typeface = FontConfig.Normal;
                paint.Color = frame.Theme.TextColor.WithAlpha(alpha);
                canvas.DrawText(JsCompatWidget.Ellipsize(status.Items[i].Text, paint, W - Pad * 2 - 76), Pad, top + ItemRowH * 0.68f, paint);

                string value = status.Items[i].Value;
                if (value.Length > 0)
                {
                    paint.Typeface = FontConfig.SemiBold;
                    paint.Color = frame.Theme.SubTextColor.WithAlpha(alpha);
                    float w = paint.MeasureText(value);
                    canvas.DrawText(value, W - Pad - w, top + ItemRowH * 0.68f, paint);
                }
            }
            y = rowTop + status.Items.Count * ItemRowH;
        }

        // ── 迷你曲线 ──
        if (status.Series.Length > 1)
        {
            y += 12f;
            DrawSeries(canvas, new SKRect(Pad, y, W - Pad, y + 40f), status.Series, StateColor(status.State, frame.Theme.TextColor).WithAlpha(alpha));
            y += 44f;
        }

        // ── 备注 / 标签 ──
        if (status.Note.Length > 0)
        {
            y += 6f;
            paint.TextSize = 10.5f;
            paint.Typeface = FontConfig.Normal;
            paint.Color = frame.Theme.SubTextColor.WithAlpha(alpha);
            canvas.DrawText(JsCompatWidget.Ellipsize(status.Note, paint, W - Pad * 2), Pad, y + 12, paint);
            y += 18f;
        }

        if (status.Tags.Length > 0)
        {
            y += 6f;
            float x = Pad;
            paint.TextSize = 10f;
            foreach (var tag in status.Tags)
            {
                float tw = paint.MeasureText(tag) + 14f;
                if (x + tw > W - Pad) break;
                paint.Color = frame.Theme.SubTextColor.WithAlpha((byte)(alpha * 0.16f));
                canvas.DrawRoundRect(new SKRect(x, y, x + tw, y + 16f), 8, 8, paint);
                paint.Color = frame.Theme.SubTextColor.WithAlpha(alpha);
                canvas.DrawText(tag, x + 7f, y + 11.5f, paint);
                x += tw + 6f;
            }
        }

        canvas.Restore();
    }

    private static void DrawSeries(SKCanvas canvas, SKRect rect, double[] pts, SKColor color)
    {
        double min = pts.Min(), max = pts.Max();
        if (Math.Abs(max - min) < 0.0001) { max = min + 1; }

        using var path = new SKPath();
        for (int i = 0; i < pts.Length; i++)
        {
            float x = rect.Left + rect.Width * i / (pts.Length - 1);
            float t = (float)((pts[i] - min) / (max - min));
            float y = rect.Bottom - rect.Height * t;
            if (i == 0) path.MoveTo(x, y); else path.LineTo(x, y);
        }

        using var paint = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 1.6f,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            Color = color,
        };
        canvas.DrawPath(path, paint);
    }

    private static string StateLabel(string state) => state switch
    {
        "normal" => "正常",
        "warn" or "warning" => "注意",
        "alert" or "error" => "异常",
        "idle" => "空闲",
        "loading" => "加载中",
        _ => "",
    };

    private static SKColor StateColor(string state, SKColor fallback) => state switch
    {
        "alert" or "error" => new SKColor(0xE5, 0x6B, 0x5E),
        "warn" or "warning" => new SKColor(0xE0, 0xA4, 0x4C),
        "normal" => new SKColor(0x4C, 0xC3, 0x8A),
        _ => fallback,
    };

    private static List<string> Wrap(string text, SKPaint paint, float maxWidth, int maxLines)
    {
        var lines = new List<string>(maxLines);
        if (maxWidth <= 0f || text.Length == 0) return lines;

        int start = 0;
        while (start < text.Length && lines.Count < maxLines)
        {
            int lo = 0, hi = text.Length - start;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) >> 1;
                if (paint.MeasureText(text.Substring(start, mid)) <= maxWidth) lo = mid;
                else hi = mid - 1;
            }
            if (lo == 0) lo = 1;
            string line = text.Substring(start, lo);
            start += lo;
            if (lines.Count == maxLines - 1 && start < text.Length)
                line = JsCompatWidget.Ellipsize(line + text[start..], paint, maxWidth);
            lines.Add(line);
        }
        return lines;
    }
}
