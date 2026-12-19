using System.Text.Json.Nodes;
using System.Globalization;
using NotchPeninsula.Plugins;
using SkiaSharp;

namespace NotchPeninsula.JsCompat;

/// <summary>
/// 岛仔 <c>canvas</c> 的最小渲染器。
///
/// <para>岛仔的常驻条和状态页大多是画布（rect / text / icon / line / path / group / clip /
/// translate / rotate / opacity / 渐变），不画布就只能看见一行 state 标签。这里实现真正用得上的子集：
/// 够把「我的日子」这类票券式界面画出来，动画（animate / loop / scroll / hover）一律忽略。</para>
/// </summary>
public sealed class IslandCanvas
{
    public float Width = 400f;
    public float Height = 200f;
    public CanvasNode[] Nodes = Array.Empty<CanvasNode>();
    public CanvasBinds? Binds;

    public static IslandCanvas? Parse(JsonNode? node, Func<string, string?>? resolveAsset = null)
    {
        // 多张画布（轮播 / 多页）：先取第一张，后面的版本再做翻页。
        if (node is JsonArray slides)
        {
            foreach (var slide in slides)
                if (slide is JsonObject) { node = slide; break; }
        }

        if (node is not JsonObject obj) return null;
        var canvas = new IslandCanvas
        {
            Width = Num(obj["width"]) ?? 400f,
            Height = Num(obj["height"]) ?? 200f,
            Binds = CanvasBinds.Parse(obj["binds"]),
        };
        canvas.Nodes = ParseNodes(obj["nodes"], resolveAsset);
        return canvas.Nodes.Length == 0 ? null : canvas;
    }

    private static CanvasNode[] ParseNodes(JsonNode? node, Func<string, string?>? resolveAsset)
    {
        if (node is not JsonArray arr) return Array.Empty<CanvasNode>();
        var list = new List<CanvasNode>(arr.Count);
        foreach (var item in arr)
        {
            if (item is JsonObject o && ParseNode(o, resolveAsset) is { } n) list.Add(n);
        }
        return list.ToArray();
    }

    private static CanvasNode? ParseNode(JsonObject o, Func<string, string?>? resolveAsset)
    {
        string text = Str(o["text"]);
        string icon = Str(o["icon"]);
        string path = Str(o["path"]);
        float[]? rect = Floats(o["rect"]);
        float[]? line = Floats(o["line"]);
        float[]? circle = Floats(o["circle"]);   // [x, y, r]：折线图的点、状态灯、进度环都用它
        float[][]? points = ParsePoints(o["points"]);   // 折线 / 面积图：行情、汇率、燃油、AI 监控全靠它

        if (text.Length == 0 && icon.Length == 0 && path.Length == 0 && rect == null && line == null
            && circle == null && points == null && o["group"] is null && o["clip"] is null)
            return null;

        // 岛仔的 text() 辅助函数写的是 { text, at: [x, y], size, ... } ——坐标在 at 里，
        // 不在 x / y 上。只读 x/y 会把所有文字画到 (0,0)，看起来就是「每张卡片左上角一坨字」。
        float[]? at = Floats(o["at"]);

        var n = new CanvasNode
        {
            Text = text.Length > 0 ? text : null,
            Icon = icon.Length > 0 ? icon : null,
            Path = path.Length > 0 ? path : null,
            Rect = rect,
            Line = line,
            Circle = circle,
            Points = points,
            Area = Num(o["area"]),          // 面积图基线 y；纯折线没有这个键
            Cap = Str(o["cap"]),
            Glow = o["glow"] is JsonValue gv && gv.TryGetValue<bool>(out var glow) && glow,
            X = Num(o["x"]) ?? (at is { Length: >= 2 } ? at[0] : 0f),
            Y = Num(o["y"]) ?? (at is { Length: >= 2 } ? at[1] : 0f),
            Size = Num(o["size"]) ?? 11f,
            Align = Str(o["align"]),
            MaxWidth = Num(o["max_width"]),
            Weight = (int)(Num(o["weight"]) ?? 400),
            Radius = Num(o["r"]) ?? 0f,
            Radii = Radii4(o["r"]),
            Fill = ParsePaint(o["fill"]),
            Stroke = Str(o["stroke"]),
            StrokeWidth = Num(o["width"]) ?? 1f,
            Opacity = Num(o["opacity"]) ?? 1f,
            Dash = Floats(o["dash"]),
            Translate = Floats(o["translate"]),
            Rotate = Num(o["rotate"]) ?? 0f,
            Clip = Floats(o["clip"]),
            Group = ParseNodes(o["group"], resolveAsset),
            Image = Str(o["image"]),
            ImageFit = Str(o["fit"]),
            Shadow = Str(o["shadow"]),
        };

        // 图片：包里相对路径（images/wallet.png）→ 本机绝对路径。解析阶段就把图解码一次，
        // 免得渲染线程第一次画的时候去读盘。
        if (n.Image.Length > 0 && resolveAsset != null)
        {
            n.ImagePath = resolveAsset(n.Image);
            if (n.ImagePath != null) n.Bitmap = Images.Get(n.ImagePath);
        }

        // 循环动画：pulse = 呼吸（透明度），flow = 跑马灯（长文本横向滚）
        if (o["loop"] is JsonObject loop)
        {
            n.LoopKind = Str(loop["kind"]);
            n.LoopMs = Num(loop["period_ms"]) ?? 0f;
        }

        // 可滚动区域（岛仔的 http 列表）：{ id, translate, clip, scroll:{axis, content}, group }
        n.Id = Str(o["id"]);
        if (o["hit"] is JsonObject hit) n.HitAction = Str(hit["action"]);
        if (o["hit"] is JsonObject hitOpen && Str(hitOpen["open"]).Length > 0) n.HitAction = "open:" + Str(hitOpen["open"]);

        // 悬浮态（岛仔的 hover）：{ fill, opacity, lift, hint }
        //   fill    —— 指针悬停时换成的底色（最常见，透明热区就靠它显形）
        //   opacity —— 悬停时的不透明度
        //   lift    —— 悬停时向上抬起的像素（配合 animate.ms 做过渡）
        //   hint    —— 悬停提示文字（NPS 的画布没有气泡，先只解析不画）
        if (o["hover"] is JsonObject hover)
        {
            n.HoverFill = ParsePaint(hover["fill"]);
            n.HoverOpacity = Num(hover["opacity"]);
            n.HoverLift = Num(hover["lift"]);
            n.HoverHint = Str(hover["hint"]);
        }
        if (o["animate"] is JsonObject anim) n.AnimateMs = Num(anim["ms"]) ?? 0f;

        if (o["scroll"] is JsonObject sc)
        {
            n.ScrollAxis = Str(sc["axis"]);
            n.ScrollContent = Num(sc["content"]) ?? 0f;
            if (n.ScrollAxis.Length == 0) n.ScrollAxis = "y";
        }

        return n;
    }

    /// <summary>points: [[x, y], [x, y], ...]。少于两个点不成折线，直接当没有。</summary>
    private static float[][]? ParsePoints(JsonNode? node)
    {
        if (node is not JsonArray arr || arr.Count < 2) return null;

        var list = new List<float[]>(arr.Count);
        foreach (var item in arr)
        {
            var xy = Floats(item);
            if (xy is { Length: >= 2 }) list.Add(xy);
        }
        return list.Count >= 2 ? list.ToArray() : null;
    }

    private static CanvasPaint? ParsePaint(JsonNode? node)
    {
        if (node is JsonValue v && v.TryGetValue<string>(out var s)) return new CanvasPaint { Color = s };
        if (node is JsonObject g && g["linear"] is JsonArray)
        {
            return new CanvasPaint
            {
                GradientFrom = Floats(g["linear"] is JsonArray arr && arr.Count > 0 ? arr[0] : null),
                GradientTo = Floats(g["linear"] is JsonArray arr2 && arr2.Count > 1 ? arr2[1] : null),
                Stops = ParseStops(g["stops"]),
            };
        }
        return null;
    }

    private static List<(float At, string Color)> ParseStops(JsonNode? node)
    {
        var list = new List<(float, string)>();
        if (node is not JsonArray arr) return list;
        foreach (var s in arr)
        {
            if (s is not JsonArray pair || pair.Count < 2) continue;
            list.Add((Num(pair[0]) ?? 0f, Str(pair[1])));
        }
        return list;
    }

    private static float[]? Floats(JsonNode? node)
    {
        if (node is not JsonArray arr || arr.Count == 0) return null;
        var list = new float[arr.Count];
        for (int i = 0; i < arr.Count; i++) list[i] = Num(arr[i]) ?? 0f;
        return list;
    }

    private static float? Num(JsonNode? node)
    {
        if (node is JsonValue v)
        {
            if (v.TryGetValue<float>(out var f)) return f;
            if (v.TryGetValue<double>(out var d)) return (float)d;
            if (v.TryGetValue<int>(out var i)) return i;
        }
        return null;
    }

    private static string Str(JsonNode? node)
        => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    /// <summary>把画布等比缩放到目标矩形里居中绘制。</summary>
    public void Draw(SKCanvas canvas, SKRect target, RenderTheme theme, byte alpha,
        IReadOnlyDictionary<string, float>? scrollOffsets = null, SKPoint? pointer = null)
    {
        if (Width <= 0f || Height <= 0f || target.Width <= 0f || target.Height <= 0f) return;

        float scale = Math.Min(target.Width / Width, target.Height / Height);
        float dx = target.Left + (target.Width - Width * scale) / 2f;
        float dy = target.Top + (target.Height - Height * scale) / 2f;

        canvas.Save();
        // 先裁到目标矩形：宿主给的 rect 可能比设计尺寸宽/高，画布内容不能溢出到岛外。
        // 上边留 12px：日历纸的挂环、卡片阴影会画在 y<0 处，硬裁会切掉一条。
        canvas.ClipRect(new SKRect(target.Left - 1f, target.Top - 12f, target.Right + 1f, target.Bottom + 1f));
        canvas.Translate(dx, dy);
        canvas.Scale(scale);

        var ctx = new DrawContext(canvas, theme, alpha, scrollOffsets)
        {
            Pointer = pointer,
            Now = Environment.TickCount64,
            Clock = DateTimeOffset.Now,
            Binds = Binds,
        };
        // 根级可见区 = 画布设计尺寸。指针已经被换算到设计坐标（见 JsCompatDetailPage.TryToCanvas），
        // 所以从画布边界起判才完整：画在画布外（y<0 的挂环 / 阴影溢出）的根节点不该有悬停态。
        // 以前传 null = 「没有 clip」，根节点的可见性检查等于不检查。
        DrawNodes(ctx, Nodes, 0f, 0f, new SKRect(0f, 0f, Width, Height));
        ctx.Dispose();
        canvas.Restore();
    }

    /// <summary>
    /// 命中测试（画布设计坐标）：返回被点中的 <c>hit.action</c>。
    ///
    /// <para>岛仔的可点区域有两种写法：直接挂在 rect 上（筛选胶囊），或者挂在带 translate 的
    /// group 上（票券）。这里倒序递归（后画的在上层），把点击点逐层换算到节点自己的坐标系，
    /// 同时累积祖先的 <c>clip</c> —— 滚出视窗的票券不该还能点中。</para>
    ///
    /// <para><b>⚠️ clip 的坐标系必须逐层跟着换算</b>（2026-12-06 修）：
    /// 祖先 clip 是在「本层坐标系」里定义的，节点自己的 clip 是在「本节点局部坐标、滚动平移之前」
    /// 定义的，滚动又会把子节点整体上移 off —— 少换算任何一步，被裁掉看不见的票券就会隔空吃掉点击。
    /// 真机现象：列表滚过一点后，点顶部的「恢复最近」按钮，却触发了下面那张已经滚出视窗的票券。</para>
    /// </summary>
    public string? HitTest(float x, float y, IReadOnlyDictionary<string, float>? scrollOffsets = null)
        => HitTestNodes(Nodes, x, y, scrollOffsets, null);

    /// <summary>手指级的容差：岛仔的胶囊只有 19px 高，贴着边缘点也要算中。</summary>
    private const float HitSlop = 2f;

    /// <summary>
    /// 两个裁剪区求交。返回 false = **完全没有交集**（该节点及其子树既不可见也不可点）。
    ///
    /// <para>为什么不能直接用 <c>SKRect.Intersect(a, b)</c>：它在无交集时返回的是
    /// <c>SKRect.Empty</c>（0,0,0,0）而不是 null，和「一块真实的可见区」长得一模一样 ——
    /// 后面的边界判定只在点恰好落在 (0,0) 时才拦得住，其余情况全靠运气。</para>
    ///
    /// <para>为什么不用 <c>cur.Intersect(r)</c> 实例版：SkiaSharp 2.88.8 里它返回 <b>void</b>
    /// （只有静态版返回矩形），拿不到「有没有交集」这个信息。</para>
    /// </summary>
    private static bool TryIntersectClip(SKRect a, SKRect b, out SKRect result)
    {
        if (!a.IntersectsWith(b))
        {
            result = default;
            return false;
        }
        result = SKRect.Intersect(a, b);
        return true;
    }

    private static string? HitTestNodes(CanvasNode[] nodes, float px, float py,
        IReadOnlyDictionary<string, float>? scrollOffsets, SKRect? clip)
    {
        for (int i = nodes.Length - 1; i >= 0; i--)
        {
            var n = nodes[i];

            // 点换算到这个节点自己的坐标系（translate 只影响本节点及子树）；
            // 祖先 clip 同样要跟着搬过来，否则拿父空间的矩形去比子空间的点必然错位。
            float lx = px, ly = py;
            SKRect? local = clip;
            if (n.Translate is { Length: >= 2 } t)
            {
                lx -= t[0]; ly -= t[1];
                if (local is { } lc)
                    local = new SKRect(lc.Left - t[0], lc.Top - t[1], lc.Right - t[0], lc.Bottom - t[1]);
            }

            // 本节点自己的 clip 也在局部坐标里（绘制顺序：translate → clip → 滚动平移）
            if (n.Clip is { Length: >= 4 } c)
            {
                var r = new SKRect(c[0], c[1], c[0] + c[2], c[1] + c[3]);
                if (local is { } cur)
                {
                    // 无交集 → 整棵子树直接不可点，也不必把空矩形传给子节点（见 TryIntersectClip）。
                    if (!TryIntersectClip(cur, r, out var merged)) continue;
                    local = merged;
                }
                else local = r;
            }

            // 被裁掉的部分不参与命中：否则滚出列表的票券会盖住上面的按钮。
            // 这里**不加 HitSlop** —— 容差是给手指的，可见性是硬约束。
            if (local is { } view
                && (lx < view.Left || lx > view.Right || ly < view.Top || ly > view.Bottom))
                continue;

            if (n.HitAction.Length > 0 && Bounds(n) is { } b
                && lx >= b.Left - HitSlop && lx <= b.Right + HitSlop
                && ly >= b.Top - HitSlop && ly <= b.Bottom + HitSlop)
                return n.HitAction;

            if (n.Group.Length == 0) continue;

            // 滚动过的列表：内容整体上移了 offset，所以子节点的局部坐标要把 offset 加回去，
            // **clip 也要一起平移** —— 视窗本身不跟着内容走。
            float gx = lx, gy = ly;
            SKRect? childClip = local;
            if (n.Id.Length > 0 && n.ScrollContent > 0f && scrollOffsets != null
                && scrollOffsets.TryGetValue(n.Id, out float off) && off > 0f)
            {
                if (n.ScrollAxis == "x")
                {
                    gx += off;
                    if (childClip is { } h) childClip = new SKRect(h.Left + off, h.Top, h.Right + off, h.Bottom);
                }
                else
                {
                    gy += off;
                    if (childClip is { } v) childClip = new SKRect(v.Left, v.Top + off, v.Right, v.Bottom + off);
                }
            }

            if (HitTestNodes(n.Group, gx, gy, scrollOffsets, childClip) is { } action)
                return action;
        }
        return null;
    }

    /// <summary>节点自身的包围盒（本地坐标，不含 translate —— 由调用方换算）。</summary>
    private static SKRect? Bounds(CanvasNode n)
    {
        if (n.Rect is { Length: >= 4 } r)
            return new SKRect(r[0], r[1], r[0] + r[2], r[1] + r[3]);

        if (n.Circle is { Length: >= 3 } c)
            return new SKRect(c[0] - c[2], c[1] - c[2], c[0] + c[2], c[1] + c[2]);

        if (n.Points is { Length: >= 2 } pts)
        {
            float minX = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxY = float.MinValue;
            foreach (var p in pts)
            {
                minX = Math.Min(minX, p[0]); maxX = Math.Max(maxX, p[0]);
                minY = Math.Min(minY, p[1]); maxY = Math.Max(maxY, p[1]);
            }
            if (n.Area is float baseY) maxY = Math.Max(maxY, baseY);
            return new SKRect(minX, minY, maxX, maxY);
        }

        if (n.Path != null)
            return n.PathBounds;

        // 组自身没有形状：用子节点包围盒的并集（票券就是 path + 文字）。
        if (n.Group.Length > 0)
        {
            SKRect? union = null;
            foreach (var child in n.Group)
            {
                if (Bounds(child) is not { } cb) continue;
                if (child.Translate is { Length: >= 2 } ct) cb = new SKRect(
                    cb.Left + ct[0], cb.Top + ct[1], cb.Right + ct[0], cb.Bottom + ct[1]);
                union = union is { } u ? SKRect.Union(u, cb) : cb;
            }
            return union;
        }

        return null;
    }

    /// <summary>画布里的一个可滚动区域（目前只会有一两个，够用）。</summary>
    public readonly record struct ScrollArea(string Id, string Axis, float ViewSize, float Content);

    /// <summary>收集所有可滚动区域。ViewSize 取 clip 的高（宽），用来算滚动上限。</summary>
    public IReadOnlyList<ScrollArea> ScrollAreas()
    {
        var list = new List<ScrollArea>();
        CollectScroll(Nodes, list);
        return list;
    }

    public bool HasScroll => ScrollAreas().Count > 0;

    private static void CollectScroll(CanvasNode[] nodes, List<ScrollArea> list)
    {
        foreach (var n in nodes)
        {
            if (n.Id.Length > 0 && n.ScrollContent > 0f && n.Clip is { Length: >= 4 })
            {
                bool horizontal = n.ScrollAxis == "x";
                float view = horizontal ? n.Clip[2] : n.Clip[3];
                list.Add(new ScrollArea(n.Id, n.ScrollAxis, view, n.ScrollContent));
            }
            if (n.Group.Length > 0) CollectScroll(n.Group, list);
        }
    }

    private sealed class DrawContext : IDisposable
    {
        public readonly SKCanvas Canvas;
        public readonly RenderTheme Theme;
        public readonly byte Alpha;
        public readonly IReadOnlyDictionary<string, float>? Scroll;
        public readonly SKPaint Paint = new() { IsAntialias = true };

        /// <summary>指针位置（画布设计坐标）。null = 鼠标不在详情页上，悬停态全部回落。</summary>
        public SKPoint? Pointer;
        public long Now;
        public DateTimeOffset Clock;
        public CanvasBinds? Binds;

        public DrawContext(SKCanvas canvas, RenderTheme theme, byte alpha,
            IReadOnlyDictionary<string, float>? scroll)
        {
            Canvas = canvas;
            Theme = theme;
            Alpha = alpha;
            Scroll = scroll;
        }

        public void Dispose() => Paint.Dispose();
    }

    /// <summary>矩形/圆角矩形：四角各自圆角优先，其次统一半径，最后直角。</summary>
    private static void DrawRectShape(SKCanvas canvas, CanvasNode n, SKRect r, SKPaint paint)
    {
        if (n.RoundRect(r) is { } rr) { canvas.DrawRoundRect(rr, paint); return; }
        if (n.Radius > 0f) canvas.DrawRoundRect(r, n.Radius, n.Radius, paint);
        else canvas.DrawRect(r, paint);
    }

    /// <summary>把 <c>r</c> 读成四角圆角；不是数组就返回 null（走单一半径那条路）。</summary>
    private static float[]? Radii4(JsonNode? node)
    {
        if (node is not JsonArray arr || arr.Count == 0) return null;

        var r = new float[4];
        for (int i = 0; i < 4; i++)
        {
            int idx = Math.Min(i, arr.Count - 1);
            r[i] = idx < arr.Count && Num(arr[idx]) is float v ? Math.Max(0f, v) : 0f;
        }
        return r[0] == 0f && r[1] == 0f && r[2] == 0f && r[3] == 0f ? null : r;
    }

    private static void DrawNodes(DrawContext ctx, CanvasNode[] nodes, float ox, float oy, SKRect? visible = null)
    {
        foreach (var n in nodes) DrawNode(ctx, n, ox, oy, visible);
    }

    /// <summary>
    /// 悬停过渡进度：0 = 常态，1 = 完全悬停。按 animate.ms 线性推进，外面再套缓动。
    ///
    /// <para><b>必须先过 clip</b>：被祖先裁掉的部分看不见，就不该有悬停态。
    /// 以前只比 Bounds，列表滚过之后顶部那张「只剩一条边露在外面」的票券照样会抬起 1px，
    /// 看起来就是「鼠标明明在按钮上，后面那张卡却自己动了」。</para>
    /// </summary>
    private static float AdvanceHover(DrawContext ctx, CanvasNode n, float absX, float absY, SKRect? visible)
    {
        bool hovered = false;
        if (ctx.Pointer is { } p && Bounds(n) is { } b)
            hovered = (visible is not { } v
                       || (p.X >= v.Left && p.X <= v.Right && p.Y >= v.Top && p.Y <= v.Bottom))
                   && p.X >= absX + b.Left - HitSlop && p.X <= absX + b.Right + HitSlop
                   && p.Y >= absY + b.Top - HitSlop && p.Y <= absY + b.Bottom + HitSlop;

        float target = hovered ? 1f : 0f;
        float progress = n.HoverProgress;
        if (Math.Abs(target - progress) < 0.001f) { n.HoverTick = ctx.Now; return progress; }

        long last = n.HoverTick == 0 ? ctx.Now - 16 : n.HoverTick;
        n.HoverTick = ctx.Now;
        float dt = Math.Clamp(ctx.Now - last, 0f, 64f);

        float duration = n.AnimateMs > 0f ? n.AnimateMs : 1f;   // 没写 animate = 立刻切换
        float step = dt / duration;
        progress = target > progress ? Math.Min(target, progress + step) : Math.Max(target, progress - step);
        n.HoverProgress = progress;
        return progress;
    }

    private static float Ease(float t) => t * t * (3f - 2f * t);

    /// <summary>悬停底色：纯色底按进度混过去；渐变底不动（换纯色会闪一下，不如不改）。</summary>
    private static void BlendHoverFill(DrawContext ctx, SKPaint paint, CanvasNode n, float hover, byte alpha)
    {
        if (hover <= 0.001f || n.HoverFill == null) return;
        if (n.HoverFill.Stops.Count >= 2 || paint.Shader != null) return;

        var target = ResolveColor(n.HoverFill.Color ?? "$track", ctx.Theme, alpha);
        var baseColor = paint.Color;
        paint.Color = hover >= 0.999f ? target : Blend(baseColor, target, Ease(hover));
    }

    private static void DrawNode(DrawContext ctx, CanvasNode n, float ox, float oy, SKRect? visible)
    {
        var canvas = ctx.Canvas;
        int saved = canvas.Save();

        // 绝对位置（只为悬停判定服务，绘制仍然靠 canvas 变换）
        float absX = ox, absY = oy;
        if (n.Translate is { Length: >= 2 } t) { absX += t[0]; absY += t[1]; }

        // 本节点自己的 clip 建在「滚动平移之前」的局部坐标上（见下面 canvas 的调用顺序），
        // 所以它换算成绝对坐标时**不能**减 scrollOff —— 视窗不跟着内容走。
        if (n.Clip is { Length: >= 4 } clipBox)
        {
            var r = new SKRect(absX + clipBox[0], absY + clipBox[1],
                absX + clipBox[0] + clipBox[2], absY + clipBox[1] + clipBox[3]);
            if (visible is { } cur)
            {
                // 同 HitTestNodes：无交集 → 不画、不悬停，整棵子树一起跳过（见 TryIntersectClip）。
                if (!TryIntersectClip(cur, r, out var merged))
                {
                    canvas.RestoreToCount(saved);
                    return;
                }
                visible = merged;
            }
            else visible = r;
        }

        // 滚动：先按 clip 建视窗，再把内容整体上移。岛仔的列表就是这么滚的。
        float scrollOff = 0f;
        if (n.Id.Length > 0 && n.ScrollContent > 0f && ctx.Scroll != null
            && ctx.Scroll.TryGetValue(n.Id, out scrollOff) && scrollOff > 0f)
        {
            if (n.ScrollAxis == "x") absX -= scrollOff; else absY -= scrollOff;
        }

        float hover = n.HasHover ? AdvanceHover(ctx, n, absX, absY, visible) : 0f;
        float eased = Ease(hover);

        if (n.Translate is { Length: >= 2 }) canvas.Translate(n.Translate[0], n.Translate[1]);
        if (Math.Abs(n.Rotate) > 0.01f) canvas.RotateDegrees(n.Rotate);
        if (n.Clip is { Length: >= 4 })
            canvas.ClipRect(new SKRect(n.Clip[0], n.Clip[1], n.Clip[0] + n.Clip[2], n.Clip[1] + n.Clip[3]));

        if (scrollOff > 0f)
        {
            if (n.ScrollAxis == "x") canvas.Translate(-scrollOff, 0f);
            else canvas.Translate(0f, -scrollOff);
        }

        // hover.lift：悬停时整体抬起几像素（岛仔的票券就是这个手感）
        if (eased > 0f && n.HoverLift is float lift && Math.Abs(lift) > 0.001f)
            canvas.Translate(0f, -lift * eased);

        float opacity = n.Opacity;
        if (eased > 0f && n.HoverOpacity is float hoverOpacity)
            opacity *= 1f + (hoverOpacity - 1f) * eased;
        // loop.pulse：呼吸灯。岛仔用它标「正在计时 / LIVE / 告警」，
        // 一个周期里从 100% 淡到 45% 再回来（余弦，两端自然）。
        if (n.LoopKind == "pulse" && n.LoopMs > 1f)
        {
            float phase = (ctx.Now % (long)n.LoopMs) / n.LoopMs;
            opacity *= 0.45f + 0.55f * (0.5f + 0.5f * MathF.Cos(phase * MathF.PI * 2f));
        }

        byte alpha = (byte)Math.Clamp(ctx.Alpha * opacity, 0, 255);
        var paint = ctx.Paint;
        paint.Style = SKPaintStyle.Fill;
        paint.StrokeWidth = n.StrokeWidth;
        paint.StrokeCap = SKStrokeCap.Round;
        paint.StrokeJoin = SKStrokeJoin.Round;
        paint.Shader = null;
        paint.PathEffect = null;

        // ── 图片：image: "包内相对路径" + rect + fit ──
        if (n.Image.Length > 0 && n.Rect is { Length: >= 4 } ir)
        {
            var bitmap = n.Bitmap ??= n.ImagePath != null ? Images.Get(n.ImagePath) : null;
            if (bitmap != null)
            {
                var dst = new SKRect(ir[0], ir[1], ir[0] + ir[2], ir[1] + ir[3]);
                var src = new SKRect(0, 0, bitmap.Width, bitmap.Height);
                if (dst.Width > 0f && dst.Height > 0f)
                {
                    paint.Style = SKPaintStyle.Fill;
                    paint.Shader = null;
                    paint.PathEffect = null;
                    paint.FilterQuality = SKFilterQuality.High;
                    paint.Color = SKColors.White.WithAlpha(alpha);

                    // fit 语义和 CSS 的 object-fit 一致：contain 保比例缩进框、cover 铺满裁掉多余、fill 拉伸
                    string fit = n.ImageFit.Length > 0 ? n.ImageFit : "contain";
                    if (fit == "fill")
                    {
                        canvas.DrawBitmap(bitmap, src, dst, paint);
                    }
                    else
                    {
                        float scale = fit == "cover"
                            ? Math.Max(dst.Width / bitmap.Width, dst.Height / bitmap.Height)
                            : Math.Min(dst.Width / bitmap.Width, dst.Height / bitmap.Height);

                        float w = bitmap.Width * scale, h = bitmap.Height * scale;
                        var inner = new SKRect(dst.MidX - w / 2f, dst.MidY - h / 2f,
                            dst.MidX + w / 2f, dst.MidY + h / 2f);

                        if (fit == "cover")
                        {
                            int clipDepth = canvas.Save();
                            canvas.ClipRect(dst);
                            canvas.DrawBitmap(bitmap, src, inner, paint);
                            canvas.RestoreToCount(clipDepth);
                        }
                        else canvas.DrawBitmap(bitmap, src, inner, paint);
                    }

                    paint.FilterQuality = SKFilterQuality.Low;
                }
            }

            if (n.Stroke.Length > 0 && n.Fill != null)
            {
                // 少数插件给图片加一个底板描边（例如选中框），照常画
                paint.Style = SKPaintStyle.Stroke;
                paint.Shader = null;
                paint.PathEffect = null;
                paint.Color = ResolveColor(n.Stroke, ctx.Theme, alpha);
                DrawRectShape(canvas, n, new SKRect(ir[0], ir[1], ir[0] + ir[2], ir[1] + ir[3]), paint);
            }

            if (n.Group.Length > 0) DrawNodes(ctx, n.Group, absX, absY, visible);
            canvas.RestoreToCount(saved);
            return;
        }

        // ── 圆：circle: [x, y, r]（状态灯 / 折线点 / 进度环）──
        if (n.Circle is { Length: >= 3 } c && c[2] > 0f)
        {
            float cx = c[0], cy = c[1], rad = c[2];

            // glow：岛仔用它做柔光点（实时价格终点、完成标记）。没有真实高斯，
            // 用两圈递减的透明圆近似，视觉上够用且不改任何绘制状态。
            if (n.Glow)
            {
                string glowColor = n.Fill?.Color ?? "$accent";
                paint.Style = SKPaintStyle.Fill;
                paint.Shader = null;
                paint.Color = ResolveColor(glowColor, ctx.Theme, (byte)Math.Clamp(alpha * 0.18f, 0f, 255f));
                canvas.DrawCircle(cx, cy, rad * 3.2f, paint);
                paint.Color = ResolveColor(glowColor, ctx.Theme, (byte)Math.Clamp(alpha * 0.30f, 0f, 255f));
                canvas.DrawCircle(cx, cy, rad * 1.9f, paint);
            }

            if (n.Fill != null)
            {
                paint.Style = SKPaintStyle.Fill;
                paint.Shader = null;
                paint.Color = ResolveColor(n.Fill.Color ?? "$accent", ctx.Theme, alpha);
                BlendHoverFill(ctx, paint, n, hover, alpha);
                canvas.DrawCircle(cx, cy, rad, paint);
            }

            if (n.Stroke.Length > 0)
            {
                paint.Style = SKPaintStyle.Stroke;
                paint.Shader = null;
                paint.Color = ResolveColor(n.Stroke, ctx.Theme, alpha);
                canvas.DrawCircle(cx, cy, rad, paint);
            }

            canvas.RestoreToCount(saved);
            return;
        }

        // ── 折线 / 面积图：points: [[x,y],...] + area: 基线 y ──
        if (n.Points is { Length: >= 2 } pts)
        {
            paint.Style = SKPaintStyle.Stroke;
            paint.Shader = null;
            paint.StrokeCap = n.Cap switch
            {
                "round" => SKStrokeCap.Round,
                "square" => SKStrokeCap.Square,
                "butt" => SKStrokeCap.Butt,
                _ => SKStrokeCap.Round,
            };

            // 面积：先闭合到基线，用 fill（通常是竖向渐变）铺一层
            if (n.Area is float baseY && n.Fill != null)
            {
                using var areaPath = new SKPath();
                areaPath.MoveTo(pts[0][0], pts[0][1]);
                for (int i = 1; i < pts.Length; i++) areaPath.LineTo(pts[i][0], pts[i][1]);
                areaPath.LineTo(pts[^1][0], baseY);
                areaPath.LineTo(pts[0][0], baseY);
                areaPath.Close();

                ApplyPaint(ctx, paint, n.Fill, alpha, areaPath.Bounds);
                canvas.DrawPath(areaPath, paint);
                if (paint.Shader != null) { paint.Shader.Dispose(); paint.Shader = null; }
            }

            if (n.Stroke.Length > 0)
            {
                using var linePath = new SKPath();
                linePath.MoveTo(pts[0][0], pts[0][1]);
                for (int i = 1; i < pts.Length; i++) linePath.LineTo(pts[i][0], pts[i][1]);

                paint.Style = SKPaintStyle.Stroke;
                paint.Shader = null;
                paint.Color = ResolveColor(n.Stroke, ctx.Theme, alpha);
                canvas.DrawPath(linePath, paint);
            }

            // tips 是悬停提示（鼠标坐标 → 名称/数值），NPS 的画布没有悬停气泡，这里不画
            canvas.RestoreToCount(saved);
            return;
        }

        // ── 矩形（可带圆角 / 渐变 / 描边）──
        if (n.Rect is { Length: >= 4 } && n.Text == null && n.Icon == null && n.Path == null && n.Line == null)
        {
            var r = new SKRect(n.Rect[0], n.Rect[1], n.Rect[0] + n.Rect[2], n.Rect[1] + n.Rect[3]);
            if (n.Fill != null)
            {
                // shadow："md" 这类阴影先单独画一遍（带投影滤镜的形状），
                // 再画本体 —— 岛仔的便签纸 / 日历就是靠这一层立在背景上。
                if (n.ShadowFilter() is { } filter)
                {
                    ApplyPaint(ctx, paint, n.Fill, alpha, r);
                    paint.Shader?.Dispose();
                    paint.Shader = null;
                    paint.Color = SKColors.Black.WithAlpha(alpha);
                    paint.ImageFilter = filter;
                    DrawRectShape(canvas, n, r, paint);
                    paint.ImageFilter = null;
                }

                ApplyPaint(ctx, paint, n.Fill, alpha, r);
                BlendHoverFill(ctx, paint, n, hover, alpha);
                DrawRectShape(canvas, n, r, paint);
                if (paint.Shader != null) { paint.Shader.Dispose(); paint.Shader = null; }
            }
            if (n.Stroke.Length > 0)
            {
                paint.Style = SKPaintStyle.Stroke;
                paint.Shader = null;
                paint.Color = ResolveColor(n.Stroke, ctx.Theme, alpha);
                DrawRectShape(canvas, n, r, paint);
            }
            canvas.RestoreToCount(saved);
            return;
        }

        // ── 图标：映射到 Segoe MDL2，认不出的画一个小圈 ──
        if (n.Icon != null && n.Rect is { Length: >= 4 })
        {
            var r = new SKRect(n.Rect[0], n.Rect[1], n.Rect[0] + n.Rect[2], n.Rect[1] + n.Rect[3]);
            string glyph = IconGlyph(n.Icon);
            string color = n.Stroke.Length > 0 ? n.Stroke : "$text";
            if (glyph.Length > 0)
            {
                paint.Typeface = IconTypeface;
                paint.TextSize = r.Height * 0.95f;
                paint.Color = ResolveColor(color, ctx.Theme, alpha);
                paint.TextAlign = SKTextAlign.Center;
                paint.Style = SKPaintStyle.Fill;
                var fm = paint.FontMetrics;
                canvas.DrawText(glyph, r.MidX, r.MidY - (fm.Ascent + fm.Descent) / 2f, paint);
                paint.TextAlign = SKTextAlign.Left;
            }
            else
            {
                paint.Style = SKPaintStyle.Stroke;
                paint.StrokeWidth = Math.Max(1f, r.Width * 0.09f);
                paint.Color = ResolveColor(color, ctx.Theme, alpha);
                canvas.DrawCircle(r.MidX, r.MidY, r.Width * 0.36f, paint);
            }
            canvas.RestoreToCount(saved);
            return;
        }

        // ── 线 ──
        if (n.Line is { Length: >= 4 })
        {
            paint.Style = SKPaintStyle.Stroke;
            paint.Color = ResolveColor(n.Stroke.Length > 0 ? n.Stroke : "$text", ctx.Theme, alpha);
            if (n.Dash is { Length: >= 2 })
                paint.PathEffect = SKPathEffect.CreateDash(n.Dash.Select(d => Math.Max(0.1f, d)).ToArray(), 0);
            canvas.DrawLine(n.Line[0], n.Line[1], n.Line[2], n.Line[3], paint);
            paint.PathEffect = null;
            canvas.RestoreToCount(saved);
            return;
        }

        // ── 路径 ──
        if (n.Path != null)
        {
            // 缓存：票券每张一个 SVG path，每帧重新 ParseSvgPathData 会直接把岛拖到 20FPS。
            var path = n.CachedPath;
            if (path != null)
            {
                if (n.Fill != null)
                {
                    ApplyPaint(ctx, paint, n.Fill, alpha, path.Bounds);
                    BlendHoverFill(ctx, paint, n, hover, alpha);
                    canvas.DrawPath(path, paint);
                    if (paint.Shader != null) { paint.Shader.Dispose(); paint.Shader = null; }
                }
                if (n.Stroke.Length > 0)
                {
                    paint.Style = SKPaintStyle.Stroke;
                    paint.Shader = null;
                    paint.Color = ResolveColor(n.Stroke, ctx.Theme, alpha);
                    canvas.DrawPath(path, paint);
                }
            }
            canvas.RestoreToCount(saved);
            return;
        }

        // ── 文字 ──
        if (n.Text != null)
        {
            paint.Typeface = n.Weight >= 700 ? FontConfig.Bold : n.Weight >= 600 ? FontConfig.SemiBold : FontConfig.Normal;
            paint.TextSize = Math.Max(1f, n.Size);
            paint.Color = ResolveColor(n.Fill?.Color ?? "$text", ctx.Theme, alpha);
            paint.TextAlign = n.Align switch
            {
                "center" => SKTextAlign.Center,
                "right" => SKTextAlign.Right,
                _ => SKTextAlign.Left,
            };

            string text = n.Text;
            // 岛仔画布占位符：{cash} / {remaining} / {percent} / {thisHour} / {local} …
            // 由画布级 binds 实时求值（counter / countdown / now / progress），每帧更新。
            if (ctx.Binds != null && text.IndexOf('{') >= 0)
                text = ctx.Binds.ResolveText(text, ctx.Clock);

            // loop.flow：跑马灯。max_width 挡不住的超长文本，岛仔会让它从右往左循环滚。
            // 画两遍（本体 + 接在末尾的那一段）就有无缝循环的效果，外边由祖先 clip 收边。
            if (n.LoopKind == "flow" && n.LoopMs > 1f && text.Length > 0)
            {
                float textW = paint.MeasureText(text);
                float span = textW + 32f;                       // 两段之间留 32px 空档
                float phase = (ctx.Now % (long)n.LoopMs) / n.LoopMs;
                float offset = -phase * span;
                canvas.DrawText(text, n.X + offset, n.Y, paint);
                canvas.DrawText(text, n.X + offset + span, n.Y, paint);
                paint.TextAlign = SKTextAlign.Left;
                paint.Typeface = FontConfig.Normal;
                canvas.RestoreToCount(saved);
                return;
            }

            // max_width 只用来「缩短文字」，**不能动对齐**：
            // 岛仔的票券天数是 { at:[196,21.5], align:"right", max_width:34 }，
            // 把 align 改成 Left 就等于从右边界继续往右画，直接溢出到票券外被裁掉。
            if (n.MaxWidth is float maxW && maxW > 0f)
                text = Ellipsize(text, paint, maxW);
            canvas.DrawText(text, n.X, n.Y, paint);
            paint.TextAlign = SKTextAlign.Left;
        }

        // ── 组 ──
        if (n.Group.Length > 0) DrawNodes(ctx, n.Group, absX, absY, visible);

        canvas.RestoreToCount(saved);
    }

    private static void ApplyPaint(DrawContext ctx, SKPaint paint, CanvasPaint fill, byte alpha, SKRect bounds)
    {
        paint.Style = SKPaintStyle.Fill;
        paint.Shader = null;

        if (fill.Stops.Count >= 2 && fill.GradientFrom is { Length: >= 2 } && fill.GradientTo is { Length: >= 2 })
        {
            var colors = new SKColor[fill.Stops.Count];
            var pos = new float[fill.Stops.Count];
            for (int i = 0; i < fill.Stops.Count; i++)
            {
                colors[i] = ResolveColor(fill.Stops[i].Color, ctx.Theme, alpha);
                pos[i] = fill.Stops[i].At;
            }
            paint.Shader = SKShader.CreateLinearGradient(
                new SKPoint(fill.GradientFrom[0], fill.GradientFrom[1]),
                new SKPoint(fill.GradientTo[0], fill.GradientTo[1]),
                colors, pos, SKShaderTileMode.Clamp);
            return;
        }

        paint.Color = ResolveColor(fill.Color ?? "$text", ctx.Theme, alpha);
    }

    private static string Ellipsize(string text, SKPaint paint, float maxWidth)
    {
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

    private static SKColor ResolveColor(string spec, RenderTheme theme, byte alpha)
    {
        SKColor baseColor;
        switch (spec)
        {
            case "$text": baseColor = theme.TextColor; break;
            case "$muted": baseColor = theme.SubTextColor; break;
            case "$bg": baseColor = theme.BackgroundColor; break;
            case "$card": baseColor = Blend(theme.BackgroundColor, theme.TextColor, 0.10f); break;
            case "$track": baseColor = Blend(theme.BackgroundColor, theme.TextColor, 0.18f); break;
            case "$accent": baseColor = new SKColor(0xFF, 0x5A, 0x4E); break;
            default: baseColor = ParseHex(spec, theme.TextColor); break;
        }
        return baseColor.WithAlpha((byte)(baseColor.Alpha * alpha / 255));
    }

    private static SKColor Blend(SKColor from, SKColor to, float t)
        => new(
            (byte)Math.Clamp(from.Red + (to.Red - from.Red) * t, 0, 255),
            (byte)Math.Clamp(from.Green + (to.Green - from.Green) * t, 0, 255),
            (byte)Math.Clamp(from.Blue + (to.Blue - from.Blue) * t, 0, 255),
            (byte)Math.Clamp(from.Alpha + (to.Alpha - from.Alpha) * t, 0, 255));

    private static SKColor ParseHex(string spec, SKColor fallback)
    {
        if (string.IsNullOrEmpty(spec) || spec[0] != '#') return fallback;
        string hex = spec[1..];
        try
        {
            if (hex.Length == 6)
                return new SKColor(Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16), Convert.ToByte(hex[4..6], 16), 255);
            if (hex.Length == 8)   // 岛仔用 #RRGGBBAA
                return new SKColor(Convert.ToByte(hex[..2], 16), Convert.ToByte(hex[2..4], 16),
                    Convert.ToByte(hex[4..6], 16), Convert.ToByte(hex[6..8], 16));
            if (hex.Length == 3)
                return new SKColor(
                    (byte)(Convert.ToByte(hex[..1] + hex[..1], 16)),
                    (byte)(Convert.ToByte(hex[1..2] + hex[1..2], 16)),
                    (byte)(Convert.ToByte(hex[2..3] + hex[2..3], 16)), 255);
        }
        catch { }
        return fallback;
    }

    private static SKTypeface? _iconTypeface;

    private static SKTypeface? IconTypeface => _iconTypeface ??= SKTypeface.FromFamilyName("Segoe MDL2 Assets");

    private static string IconGlyph(string name) => name switch
    {
        "flag" => "\uE7C1",
        "clock" => "\uE823",
        "calendar" => "\uE787",
        "star" => "\uE735",
        "heart" => "\uEB51",
        "bell" => "\uEA8F",
        "mail" => "\uE715",
        "music" => "\uE8D6",
        "chart" => "\uE9D2",
        "coin" => "\uE8C7",
        "cloud" => "\uE753",
        "cup" => "\uE7A9",
        "timer" => "\uE916",
        "gift" => "\uEB05",
        "cake" => "\uE9F3",
        "note" => "\uE70B",
        "check" => "\uE73E",
        "down" => "\uE74A",
        "up" => "\uE74B",
        _ => "",
    };
}

public sealed class CanvasNode
{
    public string Id = "";
    public string HitAction = "";
    public string ScrollAxis = "";
    public float ScrollContent;
    public float[]? Rect;
    public float[]? Line;
    public string? Path;
    public string? Text;
    public string? Icon;
    public float X, Y, Size = 11f;
    public string Align = "";
    public float? MaxWidth;
    public int Weight = 400;
    public float Radius;

    /// <summary>
    /// 四角圆角 <c>r: [左上, 右上, 右下, 左下]</c>。岛仔的「日历纸」就是这么写的：
    /// 红头带 <c>r:[10,10,0,0]</c> 只圆上面两角。以前只认数字，数组被当成 0，
    /// 结果卡片顶边变成一刀切的直角 —— 看着就像「日历上半截被裁了」。
    /// </summary>
    public float[]? Radii;

    // ---- image 图元 ----
    public string Image = "";
    public string ImageFit = "";       // contain | cover | fill
    public string? ImagePath;          // 解析后的本机路径；null = 图不存在，跳过

    /// <summary>解码好的位图。挂在节点上，绘制时不再每帧 stat 文件。</summary>
    public SKBitmap? Bitmap;

    // ---- 循环动画（loop）----
    public string LoopKind = "";       // pulse | flow
    public float LoopMs;

    // ---- 阴影 ----
    public string Shadow = "";         // sm | md | lg

    private SKImageFilter? _shadowFilter;
    private bool _shadowBuilt;

    /// <summary>投影滤镜（每个节点建一次，别每帧 CreateDropShadow）。</summary>
    public SKImageFilter? ShadowFilter()
    {
        if (Shadow.Length == 0) return null;
        lock (_shadowFilterGate)
        {
            if (_shadowBuilt) return _shadowFilter;
            _shadowBuilt = true;
            try
            {
                float dy = Shadow switch { "sm" => 1.5f, "lg" => 4f, _ => 2.5f };
                float sigma = Shadow switch { "sm" => 1.5f, "lg" => 5f, _ => 3f };
                _shadowFilter = SKImageFilter.CreateDropShadowOnly(0f, dy, sigma, sigma,
                    new SKColor(0, 0, 0, 70));
            }
            catch { _shadowFilter = null; }
            return _shadowFilter;
        }
    }

    // 圆角矩形路径只建一次（r 每帧不变）；绘制在渲染线程，加锁防输入线程同时取。
    private SKRoundRect? _roundRect;
    private bool _roundRectBuilt;

    public SKRoundRect? RoundRect(SKRect r)
    {
        if (Radii == null) return null;
        lock (_roundRectGate)
        {
            if (_roundRectBuilt) return _roundRect;
            _roundRectBuilt = true;
            try
            {
                var arr = new[]
                {
                    new SKPoint(Radii[0], Radii[0]), new SKPoint(Radii[1], Radii[1]),
                    new SKPoint(Radii[2], Radii[2]), new SKPoint(Radii[3], Radii[3]),
                };
                var rr = new SKRoundRect();
                rr.SetRectRadii(r, arr);
                _roundRect = rr;
            }
            catch { _roundRect = null; }
            return _roundRect;
        }
    }

    private readonly object _roundRectGate = new();

    /// <summary>阴影滤镜自己的锁：与 <see cref="_roundRectGate"/> 分开，
    /// 两个一次性缓存互不争抢（节点多了以后同一把锁会把阴影初始化和圆角路径初始化串成一条队列）。</summary>
    private readonly object _shadowFilterGate = new();

    public CanvasPaint? Fill;
    public string Stroke = "";
    public float StrokeWidth = 1f;
    public float Opacity = 1f;
    public float[]? Dash;
    public float[]? Translate;
    public float Rotate;
    public float[]? Circle;
    public float[][]? Points;
    public float? Area;
    public string Cap = "";
    public bool Glow;
    public float[]? Clip;
    public CanvasNode[] Group = Array.Empty<CanvasNode>();

    // ---- 悬浮态（岛仔的 hover）----
    public CanvasPaint? HoverFill;
    public float? HoverOpacity;
    public float? HoverLift;
    public string HoverHint = "";
    public float AnimateMs;

    public bool HasHover => HoverFill != null || HoverOpacity != null || HoverLift != null;

    // 悬停过渡进度：只在渲染线程读写
    public float HoverProgress;
    public long HoverTick;

    // SVG path 只解析一次。绘制在渲染线程、命中在输入线程，两边都会读，
    // 所以首次解析要加锁，并把包围盒（值类型）一起缓存 —— 命中测试永远不碰 SKPath 实例。
    private SKPath? _cachedPath;
    private SKRect _cachedBounds;
    private bool _pathParsed;
    private readonly object _pathLock = new();

    public SKPath? CachedPath
    {
        get
        {
            EnsurePath();
            return _cachedPath;
        }
    }

    public SKRect PathBounds
    {
        get
        {
            EnsurePath();
            return _cachedBounds;
        }
    }

    private void EnsurePath()
    {
        if (_pathParsed) return;
        lock (_pathLock)
        {
            if (_pathParsed) return;
            try
            {
                _cachedPath = Path is null ? null : SKPath.ParseSvgPathData(Path);
                _cachedBounds = _cachedPath?.Bounds ?? default;
            }
            catch
            {
                _cachedPath = null;
                _cachedBounds = default;
            }
            _pathParsed = true;
        }
    }
}

public sealed class CanvasPaint
{
    public string? Color;
    public float[]? GradientFrom;
    public float[]? GradientTo;
    public List<(float At, string Color)> Stops = new();
}

/// <summary>
/// 岛仔 canvas 的 <c>binds</c>：文本里的 <c>{name}</c> 占位符在每帧绘制时按当前时间求值。
/// 支持 counter（按秒累加的金额 / 百分比）、countdown（距离目标时间）、now（当前时间格式化）、progress。
/// </summary>
public sealed class CanvasBinds
{
    private readonly List<(string Key, JsonObject Spec)> _items = new();

    public static CanvasBinds? Parse(JsonNode? node)
    {
        if (node is not JsonObject o) return null;
        var binds = new CanvasBinds();
        foreach (var kv in o)
            if (kv.Value is JsonObject spec) binds._items.Add((kv.Key, spec));
        return binds._items.Count > 0 ? binds : null;
    }

    public string ResolveText(string text, DateTimeOffset now)
    {
        if (text.IndexOf('{') < 0) return text;
        var sb = new System.Text.StringBuilder(text.Length + 8);
        int i = 0;
        while (i < text.Length)
        {
            char c = text[i];
            if (c == '{')
            {
                int j = text.IndexOf('}', i + 1);
                if (j > i)
                {
                    string key = text[(i + 1)..j];
                    string? val = Resolve(key, now);
                    if (val != null) { sb.Append(val); i = j + 1; continue; }
                }
            }
            sb.Append(c);
            i++;
        }
        return sb.ToString();
    }

    private string? Resolve(string key, DateTimeOffset now)
    {
        foreach (var (k, spec) in _items)
            if (string.Equals(k, key, StringComparison.Ordinal)) return Compute(spec, now);
        return null;
    }

    private static double NowSeconds(DateTimeOffset now) => now.ToUnixTimeMilliseconds() / 1000.0;

    private static double? Num(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return l;
        }
        return null;
    }

    private static string? Compute(JsonObject spec, DateTimeOffset now)
    {
        double nowSec = NowSeconds(now);

        if (spec["counter"] is JsonObject c)
        {
            double startValue = Num(c["start_value"]) ?? 0;
            double perSec = Num(c["per_second"]) ?? 0;
            double startAt = Num(c["start_at"]) ?? nowSec;
            double until = Num(c["until"]) ?? double.PositiveInfinity;
            double elapsed = Math.Clamp(nowSec - startAt, 0, double.IsInfinity(until) ? double.MaxValue : Math.Max(0, until - startAt));
            double value = startValue + elapsed * perSec;
            int decimals = (int)Math.Clamp(Num(c["decimals"]) ?? 0, 0, 6);
            return value.ToString("F" + decimals, CultureInfo.InvariantCulture);
        }

        if (spec["countdown"] is JsonObject cd)
        {
            double target = Num(cd["target_at"]) ?? nowSec;
            string fmt = cd["format"] is JsonValue fv && fv.TryGetValue<string>(out var fs) && fs.Length > 0 ? fs : "HH:mm:ss";
            int total = (int)Math.Floor(Math.Max(0, target - nowSec));
            int days = total / 86400;
            int hh = fmt.Contains('d') ? (total % 86400) / 3600 : total / 3600;
            int mm = (total % 3600) / 60;
            int ss = total % 60;
            string r = fmt;
            if (r.Contains('d')) r = r.Replace("d", days.ToString(CultureInfo.InvariantCulture));
            r = r.Replace("HH", hh.ToString("00", CultureInfo.InvariantCulture))
                 .Replace("mm", mm.ToString("00", CultureInfo.InvariantCulture))
                 .Replace("ss", ss.ToString("00", CultureInfo.InvariantCulture));
            return r;
        }

        if (spec["now"] is JsonValue nv && nv.TryGetValue<string>(out var nowFmt))
        {
            string r = nowFmt;
            r = r.Replace("yyyy", now.Year.ToString("0000", CultureInfo.InvariantCulture))
                 .Replace("MM", now.Month.ToString("00", CultureInfo.InvariantCulture))
                 .Replace("dd", now.Day.ToString("00", CultureInfo.InvariantCulture))
                 .Replace("HH", now.Hour.ToString("00", CultureInfo.InvariantCulture))
                 .Replace("mm", now.Minute.ToString("00", CultureInfo.InvariantCulture))
                 .Replace("ss", now.Second.ToString("00", CultureInfo.InvariantCulture));
            return r;
        }

        if (spec["progress"] is JsonArray pa && pa.Count >= 2)
        {
            double a = Num(pa[0]) ?? 0, b = Num(pa[1]) ?? 0;
            double ratio = Math.Abs(b - a) < 1e-9 ? 0 : Math.Clamp((nowSec - a) / (b - a), 0, 1);
            return (ratio * 100).ToString("0", CultureInfo.InvariantCulture);
        }

        return null;
    }
}
