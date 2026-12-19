using System.Diagnostics;
using System.IO;
using NotchPeninsula.JsCompat;
using SkiaSharp;

namespace NotchPeninsula
{
    /// <summary>
    /// 设置中心「岛仔插件兼容」页（重写版）。
    ///
    /// <para><b>排布原则：</b>页头只放标题和一句说明，操作按钮单独一行，插件列表
    /// <b>一个插件一张卡片</b> —— 之前所有插件挤在一张大卡里，条数少时下面会拖出一大片空卡片，
    /// 看起来像罩了层玻璃（那其实是窗口半透明底透出的桌面模糊）。</para>
    ///
    /// <para>配置子页在 <c>ConsoleWindow.JsConfig.cs</c>；点卡片本身或「配置」都能进去。</para>
    /// </summary>
    public partial class ConsoleWindow
    {
        private const float JS_ACTION_H = 28f;
        private const float JS_CARD_H = 66f;
        private const float JS_CARD_GAP = 8f;
        private const float JS_SWITCH_W = 42f;
        private const float JS_SWITCH_H = 20f;
        private const float JS_BTN_GAP = 8f;

        private string _jsCompatHint = "";
        private bool _jsCompatHintIsError;
        private int _jsCompatHoverCard = -1;
        private int _jsCompatHoverButton = -1;
        private int _jsCompatHoverLink = -1;
        private bool _jsCompatHoverDecl;
        private bool _jsDeclOpen;
        private bool _jsDeclHoverClose;

        // ---- 几何 ----

        // 整个内容列左右各留 16：卡片、页头文字、操作按钮都对齐这条列宽，
        // 不再像之前那样贴到内容区边缘（右侧也只到 28，视觉上是「顶到边」）。
        private float JsLeft => CONTENT_L + 16f;
        private float JsRight => WIDTH - CONTENT_RM - 16f;

        private float JsPageTop => TITLE_BAR_HEIGHT + CARD_TOP_Y;
        private float JsActionsTop => JsPageTop + 54f;
        private float JsListTop => JsActionsTop + JS_ACTION_H + 18f;

        private static readonly (string Text, float Width)[] JsActionButtons =
        [
            ("打开目录", 92f),
            ("导入", 64f),
            ("岛仔插件市场", 112f),
        ];

        private SKRect JsActionRect(int index)
        {
            float x = JsLeft;
            for (int i = 0; i < index; i++) x += JsActionButtons[i].Width + JS_BTN_GAP;
            return new SKRect(x, JsActionsTop, x + JsActionButtons[index].Width, JsActionsTop + JS_ACTION_H);
        }

        // 页头右上角的两个外链按钮（与标题同一行，右对齐）。
        private static readonly (string Text, float Width, string Url)[] JsLinkButtons =
        [
            ("岛仔Github", 96f, "https://github.com/Renly1994/xiaotang-daozai"),
            ("岛仔插件Github", 128f, "https://github.com/Renly1994/xiaotang-daozai-plugins"),
        ];

        private SKRect JsLinkRect(int index)
        {
            float total = 0f;
            for (int i = 0; i < JsLinkButtons.Length; i++)
                total += JsLinkButtons[i].Width + (i > 0 ? JS_BTN_GAP : 0f);
            float x = JsRight - total;
            for (int i = 0; i < index; i++) x += JsLinkButtons[i].Width + JS_BTN_GAP;
            return new SKRect(x, JsPageTop, x + JsLinkButtons[index].Width, JsPageTop + JS_ACTION_H);
        }

        // 标题行「实验性」徽章右侧的「声明」按钮（点开弹窗）。
        private SKRect JsDeclButtonRect
        {
            get
            {
                float titleW = _uiTextPaint.MeasureText("岛仔插件兼容");
                float badgeW = _badgeTextPaint.MeasureText("实验性") + BADGE_PAD_X * 2f;
                float left = JsLeft + titleW + 8f + badgeW + 12f;
                return new SKRect(left, JsPageTop + 2f, left + 60f, JsPageTop + 26f);
            }
        }

        private SKRect JsGlobalSwitchRect => new(JsRight - JS_SWITCH_W, JsActionsTop + 4f,
            JsRight, JsActionsTop + 4f + JS_SWITCH_H);

        private SKRect JsCardRect(int index)
        {
            float top = JsListTop + index * (JS_CARD_H + JS_CARD_GAP);
            return new SKRect(JsLeft, top, JsRight, top + JS_CARD_H);
        }

        private static SKRect JsCardSwitchRect(SKRect card)
            => new(card.Right - 16f - JS_SWITCH_W, card.MidY - JS_SWITCH_H / 2f,
                card.Right - 16f, card.MidY + JS_SWITCH_H / 2f);

        private static SKRect JsCardRemoveRect(SKRect card)
        {
            var sw = JsCardSwitchRect(card);
            return new SKRect(sw.Left - 10f - 48f, card.MidY - 13f, sw.Left - 10f, card.MidY + 13f);
        }

        private static SKRect JsCardConfigRect(SKRect card)
        {
            var rm = JsCardRemoveRect(card);
            return new SKRect(rm.Left - JS_BTN_GAP - 56f, card.MidY - 13f, rm.Left - JS_BTN_GAP, card.MidY + 13f);
        }

        private int JsVisibleCards()
        {
            float avail = ContentBottom - JsListTop;
            return Math.Max(0, (int)((avail + JS_CARD_GAP) / (JS_CARD_H + JS_CARD_GAP)));
        }

        /// <summary>
        /// 岛仔风格的胶囊按钮：整圆角 + 无描边，主按钮是实心强调色，普通按钮是一层很淡的填充。
        /// 设置页里满地都是方角按钮会很吵，胶囊和小圆角卡片更搭。
        /// </summary>
        private void DrawJsPill(SKCanvas canvas, SKRect rect, string text,
            bool primary = false, bool hovered = false, bool danger = false, bool disabled = false)
        {
            float radius = rect.Height / 2f;

            if (disabled)
            {
                _dynamicFillPaint.Color = Overlay(8);
                canvas.DrawRoundRect(rect, radius, radius, _dynamicFillPaint);
                _subTextPaint.Color = Neutral(90);
            }
            else if (primary)
            {
                _dynamicFillPaint.Color = AccentText.WithAlpha(hovered ? (byte)255 : (byte)225);
                canvas.DrawRoundRect(rect, radius, radius, _dynamicFillPaint);
                _subTextPaint.Color = OnAccent;
            }
            else
            {
                _dynamicFillPaint.Color = Overlay(hovered ? (byte)28 : (byte)16);
                canvas.DrawRoundRect(rect, radius, radius, _dynamicFillPaint);
                _subTextPaint.Color = danger ? DangerText : _fgColor;
            }

            _subTextPaint.TextSize = 12f;
            float w = _subTextPaint.MeasureText(text);
            canvas.DrawText(text, rect.MidX - w / 2f, rect.MidY + 4.2f, _subTextPaint);
            _subTextPaint.TextSize = 11.5f;
            _subTextPaint.Color = SecondaryText;
        }

        // ---- 渲染 ----

        private void RenderTabJsCompat(SKCanvas canvas)
        {
            // 这页不再铺不透明底：整块内容区直接吃窗口的全局半透明亚克力底（_bgPaint），
            // 与其它页签保持同一套材质。卡片本身是半透明叠层，层次交给背后的模糊底。

            if (JsConfigOpen) { RenderJsConfigPage(canvas); DrawJsDropOverlay(canvas); DrawJsErrorModal(canvas); return; }

            DrawJsHeader(canvas);

            var entries = JsCompatService.Instance.Entries;
            int visible = JsVisibleCards();
            int shown = Math.Min(entries.Count, visible);

            if (entries.Count == 0)
            {
                var empty = new SKRect(JsLeft, JsListTop, JsRight, JsListTop + 82f);
                DrawSettingsCard(canvas, empty);
                _subTextPaint.Color = SecondaryText;
                canvas.DrawText("还没有岛仔插件。点「导入」选一个 .islandpkg，或直接把包拖进来。",
                    JsLeft + 16f, JsListTop + 34f, _subTextPaint);
                DrawJsDropOverlay(canvas);
                DrawJsErrorModal(canvas);
                DrawJsDeclarationModal(canvas);
                return;
            }

            for (int i = 0; i < shown; i++)
                DrawJsCard(canvas, entries[i], JsCardRect(i), i);

            if (entries.Count > shown)
            {
                _subTextPaint.Color = SecondaryText;
                canvas.DrawText($"还有 {entries.Count - shown} 个未显示",
                    JsLeft + 16f, JsCardRect(Math.Max(0, shown - 1)).Bottom + 16f, _subTextPaint);
            }

            DrawJsConfirmRemove(canvas);
            DrawJsDropOverlay(canvas);
            DrawJsErrorModal(canvas);
            DrawJsDeclarationModal(canvas);
        }

        private void DrawJsHeader(SKCanvas canvas)
        {
            var service = JsCompatService.Instance;
            var entries = service.Entries;
            int enabled = 0;
            foreach (var e in entries) if (e.Enabled) enabled++;

            // 标题和「实验性」徽章共用一条中心线：各自按自己的字体度量落基线，
            // 不要一个用基线、一个用矩形顶，否则差个几像素会很明显。
            const string title = "岛仔插件兼容";
            float titleCenterY = JsPageTop + 14f;
            var titleMetrics = _uiTextPaint.FontMetrics;
            float titleBaseline = titleCenterY - (titleMetrics.Ascent + titleMetrics.Descent) / 2f;

            _uiTextPaint.Color = _fgColor;
            canvas.DrawText(title, JsLeft, titleBaseline, _uiTextPaint);
            DrawInlineBadge(canvas, JsLeft + _uiTextPaint.MeasureText(title) + 8f, titleCenterY, "实验性");
            DrawJsPill(canvas, JsDeclButtonRect, "声明", hovered: _jsCompatHoverDecl);

            for (int i = 0; i < JsLinkButtons.Length; i++)
                DrawJsPill(canvas, JsLinkRect(i), JsLinkButtons[i].Text, hovered: _jsCompatHoverLink == i);

            _subTextPaint.Color = SecondaryText;
            canvas.DrawText($"针对岛仔插件的兼容层，拓宽插件系统能力 · 已安装 {entries.Count} · 启用 {enabled}",
                JsLeft, JsPageTop + 40f, _subTextPaint);

            for (int i = 0; i < JsActionButtons.Length; i++)
            {
                DrawJsPill(canvas, JsActionRect(i), JsActionButtons[i].Text,
                    primary: i == 1, hovered: _jsCompatHoverButton == i);
            }

            var sw = JsGlobalSwitchRect;
            const string label = "总开关";
            float labelW = _subTextPaint.MeasureText(label);
            _subTextPaint.Color = SecondaryText;
            canvas.DrawText(label, sw.Left - 10f - labelW, sw.MidY + 4f, _subTextPaint);
            DrawSettingsSwitch(canvas, sw, service.GlobalEnabled, false);

            if (_jsCompatHint.Length > 0)
            {
                _subTextPaint.Color = _jsCompatHintIsError ? DangerText : SecondaryText;
                DrawTextWithEmoji(canvas, _jsCompatHint, _subTextPaint,
                    JsRight - JsLeft - 280f, JsRight,
                    JsPageTop + 40f, rightAlign: true);
                _subTextPaint.Color = SecondaryText;
            }
        }

        private void DrawJsCard(SKCanvas canvas, JsCompatEntry entry, SKRect card, int index)
        {
            DrawSettingsCard(canvas, card);

            // 总开关关闭：下面整列置灰（标题、按钮、开关都变灰），并隐藏「运行中 / 已停用」等状态文字。
            bool globalOff = !JsCompatService.Instance.GlobalEnabled;
            bool hasError = entry.Package.LoadError.Length > 0 || entry.LastError.Length > 0;
            _uiTextPaint.Color = globalOff ? Neutral(95) : entry.Enabled ? _fgColor : SecondaryText;
            canvas.DrawText(TruncateText(entry.Name, _uiTextPaint, card.Width - 320f),
                card.Left + 16f, card.Top + 27f, _uiTextPaint);

            string state = entry.Package.LoadError.Length > 0 ? "加载失败"
                : !entry.Package.IsScript ? "不支持"
                : entry.LastError.Length > 0 ? "运行异常"
                : !entry.Enabled ? "已停用"
                : "运行中";
            string version = entry.Package.Version.Length > 0 ? $"v{entry.Package.Version} · " : "";

            if (globalOff)
            {
                _subTextPaint.Color = Neutral(95);
                string onlyVer = version.TrimEnd(' ', '·');
                if (onlyVer.Length > 0)
                    canvas.DrawText(TruncateText(onlyVer, _subTextPaint, card.Width - 320f),
                        card.Left + 16f, card.Top + 47f, _subTextPaint);
            }
            else
            {
                _subTextPaint.Color = hasError ? DangerText : SecondaryText;
                canvas.DrawText(TruncateText(version + state, _subTextPaint, card.Width - 320f),
                    card.Left + 16f, card.Top + 47f, _subTextPaint);
            }
            _subTextPaint.Color = SecondaryText;

            DrawJsPill(canvas, JsCardConfigRect(card), "配置", hovered: _jsCompatHoverCard == index && !globalOff, disabled: globalOff);
            DrawJsPill(canvas, JsCardRemoveRect(card), "移除", danger: true, disabled: globalOff);
            DrawSettingsSwitch(canvas, JsCardSwitchRect(card), entry.Enabled, false, enabled: !globalOff);
        }

        // ---- 交互 ----

        private bool IsJsCompatControlHovered(int x, int y)
        {
            if (_jsErrorTitle.Length > 0)
            {
                _jsErrorHoverClose = JsErrorCloseRect.Contains(x, y);
                _jsErrorHoverFolder = JsErrorFolderRect.Contains(x, y);
                return true;
            }

            if (_jsDeclOpen)
            {
                _jsDeclHoverClose = JsDeclCloseRect.Contains(x, y);
                return true;
            }

            if (_jsConfirmRemoveId.Length > 0)
            {
                _jsConfirmHoverCancel = JsConfirmCancelRect.Contains(x, y);
                _jsConfirmHoverDelete = JsConfirmDeleteRect.Contains(x, y);
                return true;
            }

            if (JsConfigOpen)
            {
                if (_jsSourceModalId.Length > 0)
                {
                    _jsSourceHoverPick = JsSourcePickRect.Contains(x, y);
                    _jsSourceHoverRevoke = JsSourceRevokeRect.Contains(x, y);
                    _jsSourceHoverCancel = JsSourceCancelRect.Contains(x, y);
                    return true;
                }

                _jsSourceHoverRow = JsHasSourceSection && JsSourceCardRect().Contains(x, y);
                if (_jsSourceHoverRow) return true;

                _jsConfigBackHovered = JsConfigBackRect.Contains(x, y);
                _jsConfigSaveHovered = JsConfigSaveButtonRect.Contains(x, y);
                if (_jsConfigBackHovered || _jsConfigSaveHovered) return true;

                // 字段行：整行可点（开关 / 色板 / 图标 / 按钮各自在行内），顺手刷新 hover 下标
                _jsConfigHoveredRow = -1;
                var fields = JsConfigFields();
                for (int i = 0; i < fields.Count; i++)
                {
                    if (!fields[i].Value.Contains(x, y)) continue;
                    _jsConfigHoveredRow = i;
                    return true;
                }

                // 行内展开区（条目列表 / 条目表单）：也是可点区域
                if (_jsListKey.Length > 0 && y >= _jsListBlockTop && y <= _jsListBlockTop + _jsListBlockH)
                    return true;

                return false;
            }

            // 顺带刷新 hover 索引（这个函数本来就跟着鼠标移动调用），按钮高亮才有反馈
            _jsCompatHoverButton = -1;
            _jsCompatHoverCard = -1;
            _jsCompatHoverLink = -1;
            _jsCompatHoverDecl = false;

            for (int i = 0; i < JsActionButtons.Length; i++)
                if (JsActionRect(i).Contains(x, y)) { _jsCompatHoverButton = i; return true; }

            for (int i = 0; i < JsLinkButtons.Length; i++)
                if (JsLinkRect(i).Contains(x, y)) { _jsCompatHoverLink = i; return true; }

            if (JsDeclButtonRect.Contains(x, y)) { _jsCompatHoverDecl = true; return true; }

            if (JsGlobalSwitchRect.Contains(x, y)) return true;

            var entries = JsCompatService.Instance.Entries;
            int shown = Math.Min(entries.Count, JsVisibleCards());
            for (int i = 0; i < shown; i++)
            {
                var card = JsCardRect(i);
                if (!card.Contains(x, y)) continue;
                if (JsCardConfigRect(card).Contains(x, y)) { _jsCompatHoverCard = i; return true; }
                return JsCardRemoveRect(card).Contains(x, y) || JsCardSwitchRect(card).Contains(x, y);
            }
            return false;
        }

        /// <summary>拖入时的落点提示：整页高亮 + 一句「松开就能导入」。</summary>
        private void DrawJsDropOverlay(SKCanvas canvas)
        {
            if (!_jsDropHovering) return;

            var zone = GetPluginDropZone();
            _dynamicFillPaint.Color = AccentText.WithAlpha(36);
            _dynamicStrokePaint.Color = AccentText;
            _dynamicStrokePaint.StrokeWidth = 2f;
            canvas.DrawRoundRect(zone, 8, 8, _dynamicFillPaint);
            canvas.DrawRoundRect(zone, 8, 8, _dynamicStrokePaint);
            _dynamicStrokePaint.StrokeWidth = 1.5f;

            const string dropHint = "松开鼠标以导入岛仔插件（.islandpkg / .zip）";
            float hintW = _uiTextPaint.MeasureText(dropHint);
            float hintX = zone.MidX - hintW / 2f;
            float hintY = zone.MidY + 5f;
            _dynamicFillPaint.Color = AccentFill(false);
            canvas.DrawRoundRect(new SKRect(hintX - 14, hintY - 22, hintX + hintW + 14, hintY + 10), 6, 6, _dynamicFillPaint);
            _uiTextPaint.Color = OnAccent;
            canvas.DrawText(dropHint, hintX, hintY, _uiTextPaint);
            _uiTextPaint.Color = _fgColor;
        }

        // ---- 加载失败弹窗 ----

        // 插件加载/运行失败时，光在列表里写一行红字太容易被忽略：
        // 用户点「导入」之后没反应，得能立刻看到到底哪一步错了。
        private string _jsErrorTitle = "";
        private string _jsErrorBody = "";
        private bool _jsErrorHoverClose, _jsErrorHoverFolder;

        private SKRect JsErrorCardRect
        {
            get
            {
                float cx = (CONTENT_L + WIDTH - CONTENT_RM) / 2f;
                float cy = (TITLE_BAR_HEIGHT + ContentBottom) / 2f;
                return new SKRect(cx - 230f, cy - 96f, cx + 230f, cy + 96f);
            }
        }

        private SKRect JsErrorFolderRect
        {
            get { var r = JsErrorCardRect; return new SKRect(r.Right - 16f - 84f - 8f - 108f, r.Bottom - 16f - 30f, r.Right - 16f - 84f - 8f, r.Bottom - 16f); }
        }

        private SKRect JsErrorCloseRect
        {
            get { var r = JsErrorCardRect; return new SKRect(r.Right - 16f - 84f, r.Bottom - 16f - 30f, r.Right - 16f, r.Bottom - 16f); }
        }

        private void ShowJsError(string title, string body)
        {
            _jsErrorTitle = title;
            _jsErrorBody = body.Length > 0 ? body : "没有更多信息，详情见「导出诊断包」里的日志。";
            _jsErrorHoverClose = _jsErrorHoverFolder = false;
            Render();
        }

        private void CloseJsError()
        {
            _jsErrorTitle = "";
            _jsErrorBody = "";
            Render();
        }

        private void DrawJsErrorModal(SKCanvas canvas)
        {
            if (_jsErrorTitle.Length == 0) return;

            _dynamicFillPaint.Color = new SKColor(0, 0, 0, 168);
            canvas.DrawRect(new SKRect(CONTENT_L, TITLE_BAR_HEIGHT, WIDTH - CONTENT_RM + 4f, ContentBottom + 4f),
                _dynamicFillPaint);

            var card = JsErrorCardRect;
            _dynamicFillPaint.Color = new SKColor(0x2C, 0x2C, 0x2E);
            canvas.DrawRoundRect(card, 12f, 12f, _dynamicFillPaint);

            _uiTextPaint.Color = DangerText;
            canvas.DrawText(_jsErrorTitle, card.Left + 20f, card.Top + 34f, _uiTextPaint);

            // 报错正文按宽度折行：JS 的异常消息经常一整行长句，硬画会被卡片裁掉
            _subTextPaint.Color = SecondaryText;
            float y = card.Top + 60f;
            float bottom = JsErrorFolderRect.Top - 14f;
            foreach (string line in WrapJsText(_jsErrorBody, _subTextPaint, card.Width - 40f))
            {
                if (y > bottom) break;
                canvas.DrawText(line, card.Left + 20f, y, _subTextPaint);
                y += 18f;
            }

            DrawJsPill(canvas, JsErrorFolderRect, "插件目录", hovered: _jsErrorHoverFolder);
            DrawJsPill(canvas, JsErrorCloseRect, "知道了", primary: true, hovered: _jsErrorHoverClose);
        }

        /// <summary>按像素宽度折行（中文按字符切，英文尽量在空格处断）。</summary>
        private List<string> WrapJsText(string text, SKPaint paint, float maxWidth)
        {
            var lines = new List<string>();
            if (maxWidth <= 10f) return lines;

            foreach (string paragraph in text.Replace("\r\n", "\n").Split('\n'))
            {
                string rest = paragraph.Trim();
                if (rest.Length == 0) { lines.Add(""); continue; }

                int guard = 0;
                while (rest.Length > 0 && guard++ < 40)
                {
                    int take = rest.Length;
                    if (paint.MeasureText(rest) > maxWidth)
                    {
                        take = 1;
                        while (take < rest.Length && paint.MeasureText(rest[..(take + 1)]) <= maxWidth) take++;
                        int space = rest.LastIndexOf(' ', Math.Min(take, rest.Length - 1));
                        if (space > take / 2) take = space;
                    }

                    lines.Add(rest[..take].TrimEnd());
                    rest = rest[take..].TrimStart();
                }
            }
            return lines;
        }

        /// <summary>弹窗里的点击（模态）。</summary>
        private bool HandleJsErrorClick(int x, int y)
        {
            if (JsErrorCloseRect.Contains(x, y) || !JsErrorCardRect.Contains(x, y))
            {
                CloseJsError();
                return true;
            }

            if (JsErrorFolderRect.Contains(x, y))
            {
                OpenJsCompatFolder();
                return true;
            }

            return true;
        }

        // ---- 岛仔兼容声明弹窗 ----

        private SKRect JsDeclCardRect
        {
            get
            {
                float cx = (CONTENT_L + WIDTH - CONTENT_RM) / 2f;
                float cy = (TITLE_BAR_HEIGHT + ContentBottom) / 2f;
                float halfW = MathF.Min(310f, (WIDTH - CONTENT_RM - CONTENT_L) / 2f - 12f);
                float halfH = MathF.Min(245f, (ContentBottom - TITLE_BAR_HEIGHT) / 2f - 10f);
                return new SKRect(cx - halfW, cy - halfH, cx + halfW, cy + halfH);
            }
        }

        private SKRect JsDeclCloseRect
        {
            get
            {
                var r = JsDeclCardRect;
                return new SKRect(r.Right - 16f - 84f, r.Bottom - 16f - 30f, r.Right - 16f, r.Bottom - 16f);
            }
        }

        private static readonly (string Text, bool Heading)[] JsDeclarationBlocks =
        [
            ("本灵动岛内置岛仔插件兼容层，对接源项目「岛仔（Daozai）」及其插件仓库（原创代码采用 MIT License）。NPS 对岛仔插件的兼容为第三方独立互操作实现，仅依据公开的插件约定与 SDK 文档实现：不反编译、不修改、不干扰岛仔本体，不复制其核心代码。MIT 许可声明按原项目保留，品牌标识各归其权利人（MIT 不授予服务商标使用权）；本实现与岛仔官方无关，不代表任何官方合作或认证，按「现状」提供，不构成法律意见。", false),
            ("加载时机", true),
            ("与原生 DLL 插件一致：启动时扫描 plugins\\js 加载一次；在设置页导入 / 删除（含插件市场安装 / 卸载、拖入插件包）时即时热重载受影响的插件；不做后台周期轮询，也不监听目录变化。脚本的 Jint 预解析产物随包缓存，重载换包时自动重建。", false),
            ("已知限制", true),
            ("受兼容层实现所限，以下情况可能无法正常工作：", false),
            ("1. 岛仔的外观插件无法正常使用，且暂无修复计划。", false),
            ("2. 部分依赖岛仔特殊 API 的插件可能无法正常工作。", false),
            ("遇到上述问题时，兼容层会记录日志并提示插件加载失败。欢迎在本项目 Github Issue、QQ 群反馈问题，我们会评估并尝试兼容。", false),
        ];

        private void DrawJsDeclarationModal(SKCanvas canvas)
        {
            if (!_jsDeclOpen) return;

            _dynamicFillPaint.Color = new SKColor(0, 0, 0, 168);
            canvas.DrawRect(new SKRect(CONTENT_L, TITLE_BAR_HEIGHT, WIDTH - CONTENT_RM + 4f, ContentBottom + 4f),
                _dynamicFillPaint);

            var card = JsDeclCardRect;
            _dynamicFillPaint.Color = new SKColor(0x2C, 0x2C, 0x2E);
            canvas.DrawRoundRect(card, 12f, 12f, _dynamicFillPaint);

            float left = card.Left + 20f;
            float maxW = card.Width - 40f;
            _uiTextPaint.Color = _fgColor;
            float y = card.Top + 34f;
            canvas.DrawText("岛仔插件兼容声明", left, y, _uiTextPaint);

            y += 26f;
            float bottom = JsDeclCloseRect.Top - 12f;
            foreach (var (text, heading) in JsDeclarationBlocks)
            {
                if (heading)
                {
                    y += 4f;
                    _subTextPaint.Color = _fgColor;
                }
                else _subTextPaint.Color = SecondaryText;

                float lineH = heading ? 19f : 17f;
                foreach (string line in WrapJsText(text, _subTextPaint, maxW))
                {
                    if (y > bottom) break;
                    canvas.DrawText(line, left, y, _subTextPaint);
                    y += lineH;
                }
                y += heading ? 4f : 5f;
            }
            _subTextPaint.Color = SecondaryText;

            DrawJsPill(canvas, JsDeclCloseRect, "知道了", primary: true, hovered: _jsDeclHoverClose);
        }

        // ---- 移除确认弹窗 ----

        private SKRect JsConfirmCardRect
        {
            get
            {
                float cx = (CONTENT_L + WIDTH - CONTENT_RM) / 2f;
                float cy = (TITLE_BAR_HEIGHT + ContentBottom) / 2f;
                return new SKRect(cx - 210f, cy - 84f, cx + 210f, cy + 84f);
            }
        }

        private SKRect JsConfirmCancelRect
        {
            get
            {
                var r = JsConfirmCardRect;
                return new SKRect(r.Right - 16f - 84f - 8f - 84f, r.Bottom - 16f - 30f,
                    r.Right - 16f - 84f - 8f, r.Bottom - 16f);
            }
        }

        private SKRect JsConfirmDeleteRect
        {
            get
            {
                var r = JsConfirmCardRect;
                return new SKRect(r.Right - 16f - 84f, r.Bottom - 16f - 30f, r.Right - 16f, r.Bottom - 16f);
            }
        }

        /// <summary>
        /// 删除确认：压暗整页 + 居中小卡 + 「取消 / 删除」。
        /// 删除是不可撤销的（包文件、设置、storage 都得清），必须先问一次。
        /// </summary>
        private void DrawJsConfirmRemove(SKCanvas canvas)
        {
            if (_jsConfirmRemoveId.Length == 0) return;

            var service = JsCompatService.Instance;
            string name = _jsConfirmRemoveId;
            foreach (var e in service.Entries)
                if (string.Equals(e.Id, _jsConfirmRemoveId, StringComparison.OrdinalIgnoreCase)) { name = e.Name; break; }

            // 遮罩：只压内容区，标题栏和侧栏保持原样（整窗变暗会像卡死）
            _dynamicFillPaint.Color = new SKColor(0, 0, 0, 168);
            canvas.DrawRect(new SKRect(CONTENT_L, TITLE_BAR_HEIGHT, WIDTH - CONTENT_RM + 4f, ContentBottom + 4f),
                _dynamicFillPaint);

            var card = JsConfirmCardRect;
            _dynamicFillPaint.Color = new SKColor(0x2C, 0x2C, 0x2E);
            canvas.DrawRoundRect(card, 12f, 12f, _dynamicFillPaint);

            _uiTextPaint.Color = _fgColor;
            canvas.DrawText("删除插件？", card.Left + 20f, card.Top + 36f, _uiTextPaint);

            _subTextPaint.Color = SecondaryText;
            canvas.DrawText($"「{name}」的包文件会从插件目录彻底删除，", card.Left + 20f, card.Top + 64f, _subTextPaint);
            canvas.DrawText("它的设置和运行数据也会一起清掉，无法撤销。", card.Left + 20f, card.Top + 84f, _subTextPaint);

            DrawJsPill(canvas, JsConfirmCancelRect, "取消", hovered: _jsConfirmHoverCancel);

            var del = JsConfirmDeleteRect;
            _dynamicFillPaint.Color = new SKColor(0xD9, 0x4A, 0x3F).WithAlpha(_jsConfirmHoverDelete ? (byte)255 : (byte)224);
            canvas.DrawRoundRect(del, del.Height / 2f, del.Height / 2f, _dynamicFillPaint);
            _subTextPaint.Color = SKColors.White;
            _subTextPaint.TextSize = 12f;
            float tw = _subTextPaint.MeasureText("删除");
            canvas.DrawText("删除", del.MidX - tw / 2f, del.MidY + 4.2f, _subTextPaint);
            _subTextPaint.TextSize = 11.5f;
            _subTextPaint.Color = SecondaryText;
        }

        /// <summary>返回 true = 这次点击被本页消费。</summary>
        private bool HandleJsCompatClick(int x, int y)
        {
            // 错误弹窗比确认弹窗更「上层」：它可能是导入失败后紧接着弹出来的
            if (_jsErrorTitle.Length > 0) return HandleJsErrorClick(x, y);

            // 声明弹窗：模态，点「知道了」或卡片外任意处关闭
            if (_jsDeclOpen)
            {
                if (JsDeclCloseRect.Contains(x, y) || !JsDeclCardRect.Contains(x, y))
                {
                    _jsDeclOpen = false;
                    _jsDeclHoverClose = false;
                    Render();
                }
                return true;
            }

            // 确认弹窗是模态：只认它自己的两个按钮，其它点击一律吃掉
            if (_jsConfirmRemoveId.Length > 0)
            {
                if (JsConfirmCancelRect.Contains(x, y))
                {
                    _jsConfirmRemoveId = "";
                    Render();
                    return true;
                }

                if (JsConfirmDeleteRect.Contains(x, y))
                {
                    string id = _jsConfirmRemoveId;
                    _jsConfirmRemoveId = "";
                    var (ok, msg) = JsCompatService.Instance.Remove(id);
                    // 移除成功不弹提示（列表里少了一张卡就是反馈）；只有失败才在页内报错。
                    if (!ok) SetJsCompatHint(msg, true);
                    else Render();
                    return true;
                }

                return true;
            }

            if (JsConfigOpen) return HandleJsConfigClick(x, y);

            var service = JsCompatService.Instance;

            for (int i = 0; i < JsActionButtons.Length; i++)
            {
                if (!JsActionRect(i).Contains(x, y)) continue;
                switch (i)
                {
                    case 0: OpenJsCompatFolder(); break;
                    case 1: ImportJsCompatPackage(); break;
                    case 2:
                        OpenMarketDaozaiSource();
                        break;
                }
                return true;
            }

            if (JsGlobalSwitchRect.Contains(x, y))
            {
                service.GlobalEnabled = !service.GlobalEnabled;
                Render();   // 不再弹「已打开/已关闭」提示：总开关本身与下方置灰就是反馈
                return true;
            }

            for (int i = 0; i < JsLinkButtons.Length; i++)
            {
                if (!JsLinkRect(i).Contains(x, y)) continue;
                OpenJsLink(JsLinkButtons[i].Url);
                return true;
            }

            if (JsDeclButtonRect.Contains(x, y))
            {
                _jsDeclOpen = true;
                _jsDeclHoverClose = false;
                Render();
                return true;
            }

            // 总开关关闭时下面整列置灰 = 不可操作（配置 / 移除 / 单插件开关都等总开关打开后再点）。
            if (!service.GlobalEnabled) return true;

            var entries = service.Entries;
            int shown = Math.Min(entries.Count, JsVisibleCards());
            for (int i = 0; i < shown; i++)
            {
                var card = JsCardRect(i);
                if (!card.Contains(x, y)) continue;

                var entry = entries[i];

                if (JsCardSwitchRect(card).Contains(x, y))
                {
                    service.SetEnabled(entry.Id, !entry.Enabled);
                    SetJsCompatHint(entry.Enabled ? $"已停用 {entry.Name}" : $"已启用 {entry.Name}");
                    return true;
                }

                if (JsCardRemoveRect(card).Contains(x, y))
                {
                    // 删之前先问一句：包文件、设置、数据一起清掉，误点代价太大
                    _jsConfirmRemoveId = entry.Id;
                    Render();
                    return true;
                }

                // 加载失败 / 运行异常：点卡片就把具体原因摊开，别让用户对着一行红字猜
                if (entry.Package.LoadError.Length > 0)
                {
                    ShowJsError($"{entry.Name} 加载失败",
                        $"{entry.Package.LoadError}\n包：{Path.GetFileName(entry.Package.SourcePath)}");
                    return true;
                }

                if (entry.LastError.Length > 0)
                {
                    ShowJsError($"{entry.Name} 运行异常", entry.LastError);
                    return true;
                }

                if (!entry.Package.IsScript)
                {
                    ShowJsError($"{entry.Name} 不能在兼容层运行",
                        $"这个包的运行时是「{entry.Package.Runtime}」，不是 JS 脚本：\n" +
                        "材质外观（appearance.material）和资源清单（assets）由岛仔自己的渲染器处理，" +
                        "NPS 没有对应的管线，所以只列出来、不加载。");
                    return true;
                }

                // 只有「配置」按钮进设置子页：点卡片空白不该跳页（那只是「看一眼这一行」）
                if (!JsCardConfigRect(card).Contains(x, y)) return true;

                if (entry.Package.Settings.Count == 0)
                {
                    SetJsCompatHint($"{entry.Name} 没有可配置项");
                    return true;
                }

                BeginJsConfig(entry);
                Render();
                return true;
            }

            return false;
        }

        // ---- 提示自动消失 ----
        // 提示是「这一次操作的结论」，一直挂着会被当成常驻状态（尤其是导入失败那种红字）。
        // 换页时 ClearTransientHints 也会清；这里再加一条计时，停在原地 6 秒也会自己退场。
        private static readonly IntPtr JS_HINT_TIMER_ID = new IntPtr(0x4A53);   // "JS"
        private const int JS_HINT_MS = 6000;
        private bool _jsHintTimerOn;
        private long _jsHintDeadline;

        private void SetJsCompatHint(string text, bool error = false)
        {
            _jsCompatHint = text;
            _jsCompatHintIsError = error;
            _jsHintDeadline = Environment.TickCount64 + JS_HINT_MS;
            if (!_jsHintTimerOn && _hwnd != IntPtr.Zero &&
                Win32.SetTimer(_hwnd, JS_HINT_TIMER_ID, 500, IntPtr.Zero) != IntPtr.Zero)
                _jsHintTimerOn = true;
            Render();
        }

        private bool TickJsCompatHint(IntPtr timerId)
        {
            if (timerId != JS_HINT_TIMER_ID || !_jsHintTimerOn) return false;
            if (Environment.TickCount64 < _jsHintDeadline) return true;

            _jsCompatHint = "";
            _jsCompatHintIsError = false;
            if (_hwnd != IntPtr.Zero) Win32.KillTimer(_hwnd, JS_HINT_TIMER_ID);
            _jsHintTimerOn = false;
            Render();
            return true;
        }

        /// <summary>跳到插件市场并切到「岛仔兼容」来源（筛选口径与点市场里来源胶囊一致）。</summary>
        private void OpenMarketDaozaiSource()
        {
            if (!_marketSourceDaozai)
            {
                _marketSourceDaozai = true;
                _marketCategoryKey = "all";
                _marketSearch = "";
                _marketSearchCaret = _marketSearchSelAnchor = 0;
                _marketSortIndex = 0;
                _marketScroll = 0;
                _marketPlugins = _marketDaozaiPlugins;
                RefreshMarketFilter();
                _marketHint = "";
                _marketHintIsError = false;
            }
            if (_marketDaozaiError.Length > 0 && !_marketDaozaiFetching) _marketDaozaiTriedFetch = false;
            SwitchTab(7);
            EnsureDaozaiData();
            Render();
        }

        private void OpenJsCompatFolder()
        {
            try
            {
                Directory.CreateDirectory(JsCompatService.Instance.RootDir);
                Process.Start(new ProcessStartInfo
                {
                    FileName = "explorer.exe",
                    Arguments = $"\"{JsCompatService.Instance.RootDir}\"",
                    UseShellExecute = true,
                });
                SetJsCompatHint("已打开插件目录");
            }
            catch (Exception ex)
            {
                Logger.Warn($"[JsCompat] 打开目录失败: {ex.Message}");
                SetJsCompatHint("打开目录失败：" + ex.Message, true);
            }
        }

        /// <summary>打开页头的岛仔 GitHub 链接（默认浏览器）。失败只在页内提示，不弹窗打断。</summary>
        private void OpenJsLink(string url)
        {
            try
            {
                Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Logger.Warn($"[JsCompat] 打开链接失败: {ex.Message}");
                SetJsCompatHint("打开链接失败：" + ex.Message, true);
            }
        }

        private void ImportJsCompatPackage()
        {
            try
            {
                string? picked = ShowOpenFileDialog(_hwnd, "选择岛仔插件包",
                    "岛仔插件包 (*.islandpkg;*.zip)\0*.islandpkg;*.zip\0所有文件 (*.*)\0*.*\0");
                if (picked == null) return;

                var (ok, msg) = JsCompatService.Instance.Import(picked);
                SetJsCompatHint(msg, !ok);
                if (!ok) ShowJsError("导入失败", msg + "\n" + Path.GetFileName(picked));
            }
            catch (Exception ex)
            {
                Logger.Error("[JsCompat] 导入异常", ex);
                SetJsCompatHint("导入失败：" + ex.Message, true);
            }
        }
    }
}
