using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using NotchPeninsula.JsCompat;
using SkiaSharp;

namespace NotchPeninsula
{
    /// <summary>
    /// 「岛仔插件兼容」页里的设置子页：不弹窗，直接在内容区把插件清单里的
    /// <c>settings</c> schema 画成一张表单，右上角一个「返回」回到插件列表。
    ///
    /// <para>控件按类型给最省事但够用的形态：switch 是开关、choice 点一下循环切换、
    /// 其余（text / date / number / color / icon / list）点一下进编辑态，用键盘直接改。
    /// 保存写 <c>_state\&lt;id&gt;.settings.json</c> 并立刻触发一次 refresh。</para>
    /// </summary>
    public partial class ConsoleWindow
    {
        private const float JSCFG_ROW_H = 46f;
        private const float JSCFG_VALUE_W = 240f;

        private string _jsConfigId = "";
        private string _jsConfigFocusKey = "";
        private bool _jsConfigBackHovered;
        private bool _jsConfigSaveHovered;
        private int _jsConfigHoveredRow = -1;
        private readonly Dictionary<string, string> _jsConfigValues = new(StringComparer.Ordinal);

        // ---- list 类型的条目编辑器（照岛仔「添加新日子」的流程：列表 → 单条表单）----
        private string _jsListKey = "";
        private IslandSettingDef? _jsListDef;
        private int _jsListIndex = -1;                       // -1 = 列表视图，>=0 = 正在改第 N 条
        private string _jsListFocus = "";                    // 条目视图里正在编辑的字段
        private readonly List<Dictionary<string, string>> _jsListItems = new();

        // 标签列宽：外层字段和条目表单各算一份（两组的标签长度不一样），
        // 渲染 / 点击共用同一份值，避免「看到的」和「能点的」错位。
        private float _jsFieldLabelW = JS_FIELD_LABEL_W;
        private float _jsItemLabelW = JS_FIELD_LABEL_W;

        // choice 字段的行内下拉（岛仔的选项是竖排两行带勾，不是「点一下循环下一个」）
        private string _jsChoiceKey = "";
        private float _jsChoiceBlockTop, _jsChoiceBlockH;
        private const float JS_CHOICE_ROW_H = 34f;

        // 输入光标：所有可输入字段共用一个下标（切字段时按点击位置或文本末尾重设）
        private int _jsCaret;

        // 只读数据源弹窗（permissions["source.read"] = "file" 的插件才有）
        private string _jsSourceModalId = "";
        private bool _jsSourceHoverRow, _jsSourceHoverPick, _jsSourceHoverRevoke, _jsSourceHoverCancel;

        // 移除插件前的确认弹窗
        private string _jsConfirmRemoveId = "";
        private bool _jsConfirmHoverCancel;
        private bool _jsConfirmHoverDelete;

        // 内容滚动：字段和行内展开区一起滚，页头（标题 / 返回 / 保存）固定。
        private float _jsConfigScroll;
        private float _jsListBlockTop;                       // 展开区顶边（JsConfigFields 顺带算出来）
        private float _jsListBlockH;

        private JsCompatEntry? JsConfigEntry
        {
            get
            {
                if (_jsConfigId.Length == 0) return null;
                foreach (var e in JsCompatService.Instance.Entries)
                    if (string.Equals(e.Id, _jsConfigId, StringComparison.OrdinalIgnoreCase)) return e;
                return null;
            }
        }

        private bool JsConfigOpen => JsConfigEntry != null;

        private void BeginJsConfig(JsCompatEntry entry)
        {
            _jsConfigId = entry.Id;
            _jsSourceModalId = "";
            _jsConfigFocusKey = "";
            _jsConfigScroll = 0f;
            _jsChoiceKey = "";
            _jsConfigValues.Clear();

            var values = JsCompatService.Instance.GetSettingValues(entry);
            foreach (var def in entry.Package.Settings)
                _jsConfigValues[def.Key] = NodeToText(values[def.Key], def);
        }

        private void CloseJsConfig()
        {
            _jsConfigId = "";
            _jsSourceModalId = "";
            _jsConfigFocusKey = "";
            _jsConfigScroll = 0f;
            _jsChoiceKey = "";
            _jsConfigValues.Clear();
            _jsConfigHoveredRow = -1;
            ExitJsList();   // 未保存的条目草稿一起丢掉
            Render();
        }

        private static string NodeToText(JsonNode? node, IslandSettingDef def)
        {
            if (node == null) return def.Default;
            if (node is JsonValue v)
            {
                if (v.TryGetValue<string>(out var s)) return s;
                if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
                if (v.TryGetValue<double>(out var d)) return d.ToString("0.####", CultureInfo.InvariantCulture);
            }
            return node.ToJsonString();
        }

        // ---- 布局 ----

        private float JsConfigTopY => TITLE_BAR_HEIGHT + CARD_TOP_Y;

        // 返回 / 保存并排放右上角：保存靠左、返回靠右，比之前塞在卡片底部好找。
        // 官方设置页的节奏：返回在左上角，保存落在内容末尾的右下角。
        // 按钮不要贴内容列边缘：左上角和右下角各留 14px 呼吸
        private const float JS_BTN_INSET = 14f;

        private SKRect JsConfigBackRect => new(JsLeft + JS_BTN_INSET, JsConfigTopY + 14f,
            JsLeft + JS_BTN_INSET + 76f, JsConfigTopY + 14f + 30f);

        // 固定在右下角：内容滚起来时它不该跟着跑。
        private SKRect JsConfigSaveButtonRect
            => new(JsRight - JS_BTN_INSET - 92f, ContentBottom - 52f,
                   JsRight - JS_BTN_INSET, ContentBottom - 52f + 32f);

        // 内容区底边收在固定「保存」按钮上方：滚动的字段不再钻到按钮下面被挡住（长配置页最后一行尤其明显）。
        private float JsConfigContentBottom => ContentBottom - 60f;

        /// <summary>内容可滚动的最大偏移（0 = 不需要滚）。</summary>
        private float JsConfigMaxScroll()
        {
            if (JsConfigEntry == null) return 0f;

            float saved = _jsConfigScroll;
            _jsConfigScroll = 0f;
            var fields = JsConfigFields();
            float bottom = fields.Count == 0 ? JsConfigRowsTop + 60f : fields[^1].Card.Bottom;

            // 展开区（条目列表 / 条目表单）可能比最后一个字段还往下伸，别漏掉它的高度
            if (_jsListKey.Length > 0 && _jsListBlockH > 0f)
                bottom = Math.Max(bottom, _jsListBlockTop + _jsListBlockH);

            if (_jsChoiceKey.Length > 0 && _jsChoiceBlockH > 0f)
                bottom = Math.Max(bottom, _jsChoiceBlockTop + _jsChoiceBlockH);

            if (JsHasSourceSection)
                bottom = Math.Max(bottom, JsSourceBlockRect().Bottom);

            _jsConfigScroll = saved;

            return Math.Max(0f, bottom + 14f - JsConfigContentBottom);
        }

        /// <summary>行内展开区的高度：列表视图 = 条目行 + 新增按钮；条目视图 = 字段行 + 按钮。</summary>
        private float JsListExpandHeight()
        {
            var def = _jsListDef;
            if (def == null) return 0f;

            if (_jsListIndex < 0)
            {
                float rows = _jsListItems.Count == 0 ? 44f : _jsListItems.Count * (JSCFG_ITEM_H + 6f);
                return rows + 42f;
            }

            float h = 0f;
            foreach (var f in JsListItemFields(def)) h += JsConfigFieldHeight(f) + 6f;
            return h + 44f;
        }

        private float JsConfigRowsTop => JsConfigTopY + 66f + 12f;

        // 横向布局（对齐岛仔官方设置页）：label 在左、控件在右，一个字段一行 44px。
        // 之前 label 在上、控件在下，每个字段 62px，一眼只能看四五个，还显得很空。
        // 列宽不是固定值：按这一页最长的 label 现算（见 JsLabelColumnWidth），
        // 否则「常驻日子（最近的那一天，或填写名称）」这种会被截成「常驻日子（最近…」。
        private const float JS_FIELD_LABEL_W = 112f;      // 最小列宽
        private const float JS_LABEL_INLINE_MAX = 300f;    // 标签超过这个宽度就改成「标签在上、控件在下」两行
        private const float JSCFG_ITEM_H = 42f;
        private const float WEEKDAY_W = 26f;
        private const float WEEKDAY_GAP = 5f;
        private const float JS_LINE_H = 18f;              // 多行文本的行高
        private const float JS_MULTI_HEAD = 30f;          // 多行文本：标签行高度
        private const float JS_PILL_GAP = 6f;
        private const int JS_SEGMENT_MAX = 4;             // 选项多于这个数才退回下拉

        /// <summary>
        /// 选项少（≤4）就把所有选项摊成一行胶囊 —— 和岛仔一样，一眼看到全部可选、当前项高亮。
        /// 以前「点一下切下一个」在 2 个选项时还行，3 个以上就变成瞎猜。
        /// </summary>
        private bool JsChoiceSegmented(IslandSettingDef def)
            => def.Choices.Count is > 0 and <= JS_SEGMENT_MAX;

        private float JsPillWidth(string label)
        {
            _subTextPaint.TextSize = 11.5f;
            return _subTextPaint.MeasureText(label) + 22f;
        }

        private List<SKRect> JsChoicePills(IslandSettingDef def, SKRect area)
        {
            var list = new List<SKRect>(def.Choices.Count);
            float x = area.Left;
            foreach (var (label, _) in def.Choices)
            {
                float w = JsPillWidth(label);
                list.Add(new SKRect(x, area.MidY - 13f, x + w, area.MidY + 13f));
                x += w + JS_PILL_GAP;
            }
            return list;
        }

        private void DrawJsChoicePills(SKCanvas canvas, IslandSettingDef def, SKRect area, string value, bool hovered)
        {
            var pills = JsChoicePills(def, area);
            for (int i = 0; i < pills.Count; i++)
            {
                var r = pills[i];
                bool on = string.Equals(def.Choices[i].Value, value, StringComparison.OrdinalIgnoreCase);

                _dynamicFillPaint.Color = on ? AccentText.WithAlpha(40) : Overlay(hovered ? (byte)22 : (byte)14);
                canvas.DrawRoundRect(r, r.Height / 2f, r.Height / 2f, _dynamicFillPaint);

                _subTextPaint.Color = on ? AccentText : _fgColor;
                _subTextPaint.TextSize = 11.5f;
                string label = def.Choices[i].Label;
                float tw = _subTextPaint.MeasureText(label);
                canvas.DrawText(label, r.MidX - tw / 2f, r.MidY + 4f, _subTextPaint);
            }
            _subTextPaint.Color = SecondaryText;
        }

        private int JsHitChoicePill(IslandSettingDef def, SKRect area, float x, float y)
        {
            var pills = JsChoicePills(def, area);
            for (int i = 0; i < pills.Count; i++)
                if (pills[i].Contains(x, y)) return i;
            return -1;
        }

        private static bool JsIsMultiline(IslandSettingDef def)
            => def.Multiline || def.Type.Equals("textarea", StringComparison.OrdinalIgnoreCase);

        /// <summary>长标签（比如插件作者写的一整句说明）不能挤在左列里：改成上下排，标签占一整行。</summary>
        private bool JsLabelStacked(IslandSettingDef def)
        {
            if (JsIsMultiline(def)) return true;
            string label = def.Label.Length > 0 ? def.Label : def.Key;
            float oldSize = _uiTextPaint.TextSize;
            _uiTextPaint.TextSize = 13f;
            float w = _uiTextPaint.MeasureText(label);
            _uiTextPaint.TextSize = oldSize;
            return w > JS_LABEL_INLINE_MAX;
        }

        /// <summary>字段当前文本。条目表单里同名字段读条目的值，别把外层字段的值串进来。</summary>
        private string JsFieldText(IslandSettingDef def)
        {
            if (_jsListKey.Length > 0 && _jsListIndex >= 0 && _jsListItems.Count > 0)
            {
                var item = _jsListItems[Math.Clamp(_jsListIndex, 0, _jsListItems.Count - 1)];
                if (item.TryGetValue(def.Key, out var iv)) return iv;
            }
            return _jsConfigValues.TryGetValue(def.Key, out var v) ? v : def.Default;
        }

        /// <summary>
        /// 字段行高。多行文本（岛仔 <c>multiline: true</c>，比如课表的「课程时间设置」）
        /// 必须按行数长高 —— 只画一行会把 5 段作息挤成一条省略号，等于没显示。
        /// 最多 6 行，再多也不该把整页撑爆。
        /// </summary>
        private float JsConfigFieldHeight(IslandSettingDef def)
        {
            if (JsIsMultiline(def))
            {
                int lines = 1;
                foreach (char c in JsFieldText(def)) if (c == '\n') lines++;
                return JS_MULTI_HEAD + Math.Clamp(lines, 2, 6) * JS_LINE_H + 12f;
            }
            if (JsLabelStacked(def)) return JS_MULTI_HEAD + 28f + 12f;
            return def.Type.Equals("icon", StringComparison.OrdinalIgnoreCase) ? 56f : 44f;
        }

        /// <summary>控件至少要占多宽：列宽让出去的时候不能把色板 / 图标格里挤成一条。</summary>
        private float JsMinControlWidth(IslandSettingDef def)
        {
            string t = def.Type.ToLowerInvariant();
            if (JsIsMultiline(def)) return 260f;
            if (def.IsSwitch) return 60f;
            if (t == "color") return JsSwatches.Length * (SWATCH_D + SWATCH_GAP) - SWATCH_GAP + 12f;
            if (t == "weekdays") return 7 * (WEEKDAY_W + WEEKDAY_GAP) - WEEKDAY_GAP;
            if (t == "icon") return ICON_COLS * ICON_CELL_W;
            if (t == "choice" && JsChoiceSegmented(def))
            {
                float w = 0f;
                foreach (var (label, _) in def.Choices) w += JsPillWidth(label) + JS_PILL_GAP;
                return w;
            }
            return 180f;
        }

        /// <summary>
        /// 标签列宽度：**这一组字段的最长标签**说了算，上限受「最宽的控件」约束。
        ///
        /// <para>设置项的名字是插件作者写的（「常驻日子（最近的那一天，或填写名称）」这种很长），
        /// 固定 112px 必然截断。这里一次算好，渲染 / 点击 / 布局全都用同一个值。</para>
        /// </summary>
        private float JsLabelColumnWidth(IReadOnlyList<IslandSettingDef> fields, float cardWidth)
        {
            _uiTextPaint.TextSize = 13f;
            float wanted = 0f, widestControl = 0f;
            foreach (var f in fields)
            {
                string label = f.Label.Length > 0 ? f.Label : f.Key;
                if (!JsLabelStacked(f)) wanted = Math.Max(wanted, _uiTextPaint.MeasureText(label));
                widestControl = Math.Max(widestControl, JsMinControlWidth(f));
            }

            float avail = cardWidth - 32f - widestControl;
            float width = Math.Clamp(wanted + 12f, JS_FIELD_LABEL_W, Math.Max(JS_FIELD_LABEL_W, avail));
            _uiTextPaint.TextSize = 13.5f;   // 还原默认字号，别把后面的标题画小
            return width;
        }

        /// <summary>字段右侧控件的矩形。渲染和点击都走这里，绝不让两边各算一遍。</summary>
        private SKRect JsFieldControlRect(SKRect card, IslandSettingDef def, float labelW = JS_FIELD_LABEL_W)
        {
            bool stackedLabel = JsLabelStacked(def) && !JsIsMultiline(def);
            float left = card.Left + 16f + (stackedLabel ? 0f : labelW);
            float right = card.Right - 16f;
            float midY = stackedLabel ? card.Top + JS_MULTI_HEAD + 14f : card.MidY;
            string t = def.Type.ToLowerInvariant();

            // 多行文本跟岛仔一样：标签占上面一行，输入框铺满整个行宽
            if (JsIsMultiline(def))
                return new SKRect(card.Left + 16f, card.Top + JS_MULTI_HEAD, card.Right - 16f, card.Bottom - 12f);

            if (def.IsSwitch)
                return new SKRect(card.Right - 16f - 44f, midY - 11f, card.Right - 16f, midY + 11f);

            if (t == "color")
                return new SKRect(left, midY - 13f, left + (JsSwatches.Length * (SWATCH_D + SWATCH_GAP) - SWATCH_GAP + 4f), midY + 13f);

            if (t == "weekdays")
                return new SKRect(left, midY - 13f, left + (7 * (WEEKDAY_W + WEEKDAY_GAP) - WEEKDAY_GAP), midY + 13f);

            // 选项摊开成胶囊行：宽度按最长的那几个选项量出来
            if (t == "choice" && JsChoiceSegmented(def))
            {
                float segW = 0f;
                foreach (var (label, _) in def.Choices) segW += JsPillWidth(label) + JS_PILL_GAP;
                return new SKRect(left, midY - 13f, left + Math.Max(60f, segW - JS_PILL_GAP), midY + 13f);
            }

            if (t == "icon")
                return new SKRect(left, (stackedLabel ? card.Top + JS_MULTI_HEAD - 2f : card.Top + 6f), left + (ICON_COLS * ICON_CELL_W), card.Top + Math.Max(28f, card.Height - 6f));

            // 输入类控件：从标签列右侧开始，最多铺到 480（比原来的 300 宽，长值不至于一进来就被省略）
            float w = Math.Min(Math.Max(120f, right - left), 480f);
            return new SKRect(left, midY - 14f, left + w, midY + 14f);
        }

        /// <summary>字段卡片布局：渲染 / 点击 / 布局三处共用。</summary>
        private List<(IslandSettingDef Def, SKRect Card, SKRect Value)> JsConfigFields()
        {
            var list = new List<(IslandSettingDef, SKRect, SKRect)>();
            var entry = JsConfigEntry;
            if (entry == null) return list;

            float y = JsConfigRowsTop - _jsConfigScroll;
            _jsListBlockTop = 0f;
            _jsListBlockH = 0f;
            _jsChoiceBlockTop = 0f;
            _jsChoiceBlockH = 0f;

            float labelW = JsLabelColumnWidth(entry.Package.Settings, JsRight - JsLeft);
            _jsFieldLabelW = labelW;

            foreach (var def in entry.Package.Settings)
            {
                float h = JsConfigFieldHeight(def);
                var card = new SKRect(JsLeft, y, JsRight, y + h);
                list.Add((def, card, JsFieldControlRect(card, def, labelW)));
                y += h + 6f;

                // 正在行内展开的 list：在它下面腾出空间（条目列表 / 条目表单）
                if (_jsListKey.Length > 0 && string.Equals(def.Key, _jsListKey, StringComparison.Ordinal))
                {
                    _jsListBlockTop = y;
                    _jsListBlockH = JsListExpandHeight();
                    y += _jsListBlockH + 6f;
                }

                // 展开中的 choice 下拉
                if (_jsChoiceKey.Length > 0 && string.Equals(def.Key, _jsChoiceKey, StringComparison.Ordinal)
                    && def.Choices.Count > 0)
                {
                    _jsChoiceBlockTop = y;
                    _jsChoiceBlockH = def.Choices.Count * JS_CHOICE_ROW_H + 10f;
                    y += _jsChoiceBlockH + 6f;
                }
            }
            return list;
        }

        /// <summary>字段行：左边 label，右边控件。开关 / 颜色 / 图标都在这条横线上。</summary>
        private void DrawJsFieldRow(SKCanvas canvas, IslandSettingDef def, SKRect card, SKRect value, int index)
        {
            DrawSettingsCard(canvas, card);

            _uiTextPaint.Color = _fgColor;
            _uiTextPaint.TextSize = 13f;
            string label = def.Label.Length > 0 ? def.Label : def.Key;
            if (JsIsMultiline(def))
                canvas.DrawText(label, card.Left + 16f, card.Top + 21f, _uiTextPaint);   // 多行项：标签单独占一行
            else if (JsLabelStacked(def))
                // 超长标签：单独占一整行（按卡片宽度截断），控件排到下一行，不再挤到控件上面
                canvas.DrawText(TruncateText(label, _uiTextPaint, card.Width - 32f),
                    card.Left + 16f, card.Top + 21f, _uiTextPaint);
            else
                // 列宽已经按最长标签算过，正常不会截；只有极端长的一句才留个省略号兜底
                canvas.DrawText(TruncateText(label, _uiTextPaint, _jsFieldLabelW - 6f),
                    card.Left + 16f, card.MidY + 4.5f, _uiTextPaint);
            _uiTextPaint.TextSize = 13.5f;

            DrawJsConfigValue(canvas, def, value, index);
        }

        // ---- 渲染 ----

        private void RenderJsConfigPage(SKCanvas canvas)
        {
            var entry = JsConfigEntry;
            if (entry == null)
            {
                _jsConfigId = "";
                RenderTabJsCompat(canvas);
                return;
            }

            float topY = JsConfigTopY;
            var head = new SKRect(JsLeft, topY, JsRight, topY + 66f);
            DrawSettingsCard(canvas, head);

            _uiTextPaint.Color = _fgColor;
            canvas.DrawText($"{entry.Name} · 设置", JsLeft + 102f, topY + 32f, _uiTextPaint);

            _subTextPaint.Color = SecondaryText;
            canvas.DrawText("点右边的值直接改，改完点右下角「保存」", JsLeft + 102f, topY + 52f, _subTextPaint);

            DrawJsPill(canvas, JsConfigBackRect, "‹ 返回", hovered: _jsConfigBackHovered);

            var fields = JsConfigFields();
            if (fields.Count == 0)
            {
                var empty = new SKRect(JsLeft, JsConfigRowsTop, JsRight, JsConfigRowsTop + 60f);
                DrawSettingsCard(canvas, empty);
                _subTextPaint.Color = SecondaryText;
                canvas.DrawText("这个插件没有可配置项。", JsLeft + 16f, JsConfigRowsTop + 34f, _subTextPaint);

                // 没有设置项、但有数据源的插件（比如只读一份 JSON 的那种）也要能授权
                if (JsHasSourceSection)
                {
                    canvas.Save();
                    canvas.ClipRect(new SKRect(CONTENT_L, JsConfigRowsTop - 8f, WIDTH - CONTENT_RM, JsConfigContentBottom));
                    RenderJsSourceSection(canvas);
                    canvas.Restore();
                }
                DrawJsSourceModal(canvas);
                return;
            }

            // 内容跟着滚：裁到内容区，滚上去的卡片不会压到标题栏上
            canvas.Save();
            canvas.ClipRect(new SKRect(CONTENT_L, JsConfigRowsTop - 8f, WIDTH - CONTENT_RM, JsConfigContentBottom));

            for (int i = 0; i < fields.Count; i++)
            {
                var (def, card, value) = fields[i];
                if (card.Top > JsConfigContentBottom) break;
                DrawJsFieldRow(canvas, def, card, value, i);

                // list 字段正在展开：紧跟着它画条目列表 / 条目表单
                if (_jsListKey.Length > 0 && string.Equals(def.Key, _jsListKey, StringComparison.Ordinal) && _jsListDef != null)
                    RenderJsListInline(canvas, _jsListDef);

                // choice 字段正在展开：紧跟着它画下拉选项
                if (_jsChoiceKey.Length > 0 && string.Equals(def.Key, _jsChoiceKey, StringComparison.Ordinal))
                    RenderJsChoiceInline(canvas, def);
            }

            canvas.Restore();
            DrawJsScrollBar(canvas);

            // 数据来源分区：跟着滚动走，所以画在滚动裁剪里
            if (JsHasSourceSection)
            {
                canvas.Save();
                canvas.ClipRect(new SKRect(CONTENT_L, JsConfigRowsTop - 8f, WIDTH - CONTENT_RM, JsConfigContentBottom));
                RenderJsSourceSection(canvas);
                canvas.Restore();
            }

            // 条目表单自己带「保存 / 删除」：这时外层那个固定「保存」要藏起来，
            // 否则两个按钮会叠在同一处（截图里那两条蓝按钮就是这么来的）。
            bool editingItem = _jsListKey.Length > 0 && _jsListIndex >= 0;
            if (!editingItem)
                DrawJsPill(canvas, JsConfigSaveButtonRect, "保存", primary: true, hovered: _jsConfigSaveHovered);

            DrawJsSourceModal(canvas);
        }

        // ---- 只读数据源 ----

        /// <summary>这个插件要不要显示「数据来源」分区：清单里声明了 <c>source.read = "file"</c> 才有。</summary>
        private bool JsHasSourceSection
            => string.Equals(JsConfigEntry?.Package.SourceRead, "file", StringComparison.OrdinalIgnoreCase);

        /// <summary>分区位置：接在最后一个字段（含行内展开区）下面，跟着滚动一起动。</summary>
        private SKRect JsSourceBlockRect()
        {
            var fields = JsConfigFields();
            float y = fields.Count == 0 ? JsConfigRowsTop : fields[^1].Card.Bottom + 6f;
            if (_jsListKey.Length > 0 && _jsListBlockH > 0f)
                y = Math.Max(y, _jsListBlockTop + _jsListBlockH);
            if (_jsChoiceKey.Length > 0 && _jsChoiceBlockH > 0f)
                y = Math.Max(y, _jsChoiceBlockTop + _jsChoiceBlockH);

            y += 16f;
            return new SKRect(JsLeft, y, JsRight, y + 64f);
        }

        private SKRect JsSourceCardRect()
        {
            var b = JsSourceBlockRect();
            return new SKRect(b.Left, b.Top + 18f, b.Right, b.Top + 18f + 44f);
        }

        private void RenderJsSourceSection(SKCanvas canvas)
        {
            if (!JsHasSourceSection) return;
            var entry = JsConfigEntry;
            if (entry == null) return;

            var block = JsSourceBlockRect();
            var card = JsSourceCardRect();

            _subTextPaint.Color = SecondaryText;
            canvas.DrawText("数据来源", block.Left + 4f, block.Top + 11f, _subTextPaint);

            DrawSettingsCard(canvas, card);
            if (_jsSourceHoverRow)
            {
                _dynamicFillPaint.Color = Overlay(10);
                canvas.DrawRoundRect(card, SettingsCardRadius, SettingsCardRadius, _dynamicFillPaint);
            }

            string path = JsCompatService.Instance.GetSourcePath(entry.Id);
            string name = path.Length > 0 ? Path.GetFileName(path) : "";

            _uiTextPaint.Color = _fgColor;
            _uiTextPaint.TextSize = 13f;
            // 授权过就两行（名称 + 文件名），没授权就一行居中
            canvas.DrawText("只读数据源", card.Left + 16f,
                name.Length > 0 ? card.Top + 19f : card.MidY + 4.5f, _uiTextPaint);
            _uiTextPaint.TextSize = 13.5f;

            float right = card.Right - 16f;
            float pillW = 96f;
            var pill = new SKRect(right - pillW, card.MidY - 14f, right, card.MidY + 14f);
            DrawJsPill(canvas, pill, name.Length > 0 ? "更换…" : "选择文件…", hovered: _jsSourceHoverRow);

            if (name.Length > 0)
            {
                _subTextPaint.Color = SecondaryText;
                float avail = pill.Left - 8f - (card.Left + 16f);
                canvas.DrawText(TruncateText(name, _subTextPaint, Math.Max(40f, avail)),
                    card.Left + 16f, card.Top + 34f, _subTextPaint);
            }
        }

        private SKRect JsSourceModalCardRect
        {
            get
            {
                float cx = (CONTENT_L + WIDTH - CONTENT_RM) / 2f;
                float cy = (TITLE_BAR_HEIGHT + ContentBottom) / 2f;
                return new SKRect(cx - 215f, cy - 112f, cx + 215f, cy + 112f);
            }
        }

        private SKRect JsSourcePickRect
        {
            get { var r = JsSourceModalCardRect; return new SKRect(r.Left + 20f, r.Top + 118f, r.Left + 20f + 186f, r.Top + 118f + 32f); }
        }

        private SKRect JsSourceRevokeRect
        {
            get { var p = JsSourcePickRect; return new SKRect(p.Right + 8f, p.Top, p.Right + 8f + 78f, p.Bottom); }
        }

        private SKRect JsSourceCancelRect
        {
            get { var r = JsSourceModalCardRect; return new SKRect(r.Right - 16f - 84f, r.Bottom - 16f - 30f, r.Right - 16f, r.Bottom - 16f); }
        }

        /// <summary>「只读数据源」弹窗：说明 + 选文件 / 取消授权 / 取消。</summary>
        private void DrawJsSourceModal(SKCanvas canvas)
        {
            if (_jsSourceModalId.Length == 0) return;

            var service = JsCompatService.Instance;
            JsCompatEntry? entry = null;
            foreach (var e in service.Entries)
                if (string.Equals(e.Id, _jsSourceModalId, StringComparison.OrdinalIgnoreCase)) { entry = e; break; }
            if (entry == null) { _jsSourceModalId = ""; return; }

            _dynamicFillPaint.Color = new SKColor(0, 0, 0, 168);
            canvas.DrawRect(new SKRect(CONTENT_L, TITLE_BAR_HEIGHT, WIDTH - CONTENT_RM + 4f, ContentBottom + 4f),
                _dynamicFillPaint);

            var card = JsSourceModalCardRect;
            _dynamicFillPaint.Color = new SKColor(0x2C, 0x2C, 0x2E);
            canvas.DrawRoundRect(card, 12f, 12f, _dynamicFillPaint);

            _uiTextPaint.Color = _fgColor;
            canvas.DrawText("只读数据源", card.Left + 20f, card.Top + 34f, _uiTextPaint);

            // 正文一律 11.5：插件名只靠颜色和字重区分，不放大字号
            // （同一段说明文字里混三种字号，看着就是没排过版）
            _subTextPaint.TextSize = 11.5f;
            _subTextPaint.Typeface = FontConfig.SemiBold;
            _subTextPaint.Color = _fgColor;
            canvas.DrawText(entry.Name, card.Left + 20f, card.Top + 62f, _subTextPaint);
            _subTextPaint.Typeface = FontConfig.Normal;
            _subTextPaint.Color = SecondaryText;
            canvas.DrawText("仅在插件和所属页面均开启时刷新。", card.Left + 20f, card.Top + 84f, _subTextPaint);

            string path = service.GetSourcePath(entry.Id);
            string name = path.Length > 0 ? Path.GetFileName(path) : "";
            canvas.DrawText(name.Length > 0 ? "当前：" + name : "尚未选择文件",
                card.Left + 20f, card.Top + 106f, _subTextPaint);

            DrawJsPill(canvas, JsSourcePickRect, "选择并授权读取文件…", primary: true, hovered: _jsSourceHoverPick);
            if (name.Length > 0)
                DrawJsPill(canvas, JsSourceRevokeRect, "取消授权", hovered: _jsSourceHoverRevoke);

            canvas.DrawText("只读你选中的本地 UTF-8 文件，插件只能读到内容、不能写。",
                card.Left + 20f, JsSourcePickRect.Bottom + 20f, _subTextPaint);

            DrawJsPill(canvas, JsSourceCancelRect, "取消", hovered: _jsSourceHoverCancel);
        }

        /// <summary>弹窗里的点击（模态：返回 true = 吃掉）。</summary>
        private bool HandleJsSourceModalClick(int x, int y)
        {
            if (JsSourceCancelRect.Contains(x, y) || !JsSourceModalCardRect.Contains(x, y))
            {
                _jsSourceModalId = "";
                Render();
                return true;
            }

            if (JsSourcePickRect.Contains(x, y))
            {
                PickJsSource(_jsSourceModalId);
                return true;
            }

            if (JsSourceRevokeRect.Contains(x, y)
                && JsCompatService.Instance.GetSourcePath(_jsSourceModalId).Length > 0)
            {
                JsCompatService.Instance.SetSourcePath(_jsSourceModalId, "");
                SetJsCompatHint("已取消数据源授权");
                _jsSourceModalId = "";
                Render();
                return true;
            }

            return true;
        }

        /// <summary>选一个本地文件并授权给这个插件（只记路径，不复制内容）。</summary>
        private void PickJsSource(string id)
        {
            try
            {
                string? picked = ShowOpenFileDialog(_hwnd, "选择数据源文件（只读）",
                    "数据文件 (*.json;*.ics;*.csv;*.txt)\0*.json;*.ics;*.csv;*.txt\0所有文件 (*.*)\0*.*\0");
                if (picked == null) return;

                if (JsCompatService.Instance.SetSourcePath(id, picked))
                {
                    SetJsCompatHint("已授权读取 " + Path.GetFileName(picked));
                    _jsSourceModalId = "";
                }
                else SetJsCompatHint("授权失败：写不进插件状态目录", true);
            }
            catch (Exception ex)
            {
                Logger.Error("[JsCompat] 选择数据源失败", ex);
                SetJsCompatHint("选择数据源失败：" + ex.Message, true);
            }
        }

        /// <summary>内容超出时右侧画一条细滚动条：否则用户根本不知道还能往下滚。</summary>
        private void DrawJsScrollBar(SKCanvas canvas)
        {
            float viewH = JsConfigContentBottom - JsConfigRowsTop;
            if (viewH <= 0f) return;

            float maxScroll = JsConfigMaxScroll();
            if (maxScroll <= 0.5f) return;

            float contentH = viewH + maxScroll;
            float trackX = WIDTH - CONTENT_RM - 3f;
            float trackTop = JsConfigRowsTop;
            float thumbH = Math.Max(30f, viewH * viewH / contentH);
            float t = Math.Clamp(_jsConfigScroll / maxScroll, 0f, 1f);
            float thumbTop = trackTop + (viewH - thumbH) * t;

            _dynamicFillPaint.Color = Overlay(14);
            canvas.DrawRoundRect(new SKRect(trackX, trackTop, trackX + 3f, trackTop + viewH), 1.5f, 1.5f, _dynamicFillPaint);

            _dynamicFillPaint.Color = Overlay(90);
            canvas.DrawRoundRect(new SKRect(trackX, thumbTop, trackX + 3f, thumbTop + thumbH), 1.5f, 1.5f, _dynamicFillPaint);
        }

        private static int CountListItems(string json)
        {
            if (string.IsNullOrWhiteSpace(json)) return 0;
            try { return JsonNode.Parse(json) is JsonArray arr ? arr.Count : 0; }
            catch { return 0; }
        }

        private void DrawJsConfigValue(SKCanvas canvas, IslandSettingDef def, SKRect rect, int index)
        {
            bool focused = _jsConfigFocusKey == def.Key;

            if (def.IsSwitch)
            {
                bool on = _jsConfigValues.TryGetValue(def.Key, out var v)
                          && v.Equals("true", StringComparison.OrdinalIgnoreCase);
                DrawSettingsSwitch(canvas, rect, on, _jsConfigHoveredRow == index);
                return;
            }

            string text = _jsConfigValues.TryGetValue(def.Key, out var raw) ? raw : def.Default;

            string type = def.Type.ToLowerInvariant();
            if (type == "color") { DrawJsSwatches(canvas, rect, text); return; }
            if (type == "icon") { DrawJsIconGrid(canvas, rect, text); return; }
            if (type == "weekdays") { DrawJsWeekdays(canvas, rect, text); return; }

            // list 类型（我的日子的「日子」列表）在岛仔那边是一个按钮，点开去管理条目。
            // 这里同样画成按钮：点一下才进入编辑态，平时不占一行输入框。
            if (def.Type.Equals("list", StringComparison.OrdinalIgnoreCase) && !focused)
            {
                int count = CountListItems(text);
                // 列表按钮只取冒号前的短名（如「月排班表：日期 | 排班 | …」→「月排班表」），
                // 不能把整句标签塞进按钮 —— 那会变成一条横向溢出的长条把控件撑爆。
                string fullLabel = def.Label.Length > 0 ? def.Label : def.Key;
                int colon = fullLabel.IndexOfAny(['：', ':']);
                string noun = (colon > 0 ? fullLabel[..colon] : fullLabel).Trim();
                if (noun.Length > 12) noun = noun[..12] + "…";
                bool open = string.Equals(_jsListKey, def.Key, StringComparison.Ordinal);

                // 展开时按钮变成「收起」：同一个位置点第二下就收回去，不用去找别的地方
                string caption = open ? $"收起{noun}"
                    : count > 0 ? $"+ 编辑{noun}（{count}）"
                    : $"+ 添加{noun}";

                DrawJsPill(canvas, rect, caption, hovered: _jsConfigHoveredRow == index);
                return;
            }

            DrawControlSurface(canvas, rect, _jsConfigHoveredRow == index, focused: focused);

            // 多行文本：一行一段全画出来（岛仔的「课程时间设置」是 5 段作息，挤成一条等于没显示）
            if (JsIsMultiline(def))
            {
                _subTextPaint.Color = focused ? _fgColor : SecondaryText;
                int maxLines = Math.Max(1, (int)((rect.Height - 10f) / JS_LINE_H));
                float ly = rect.Top + 6f + 12f;
                int drawn = 0;
                foreach (var line in text.Replace("\r\n", "\n").Split('\n'))
                {
                    if (drawn++ >= maxLines) break;
                    canvas.DrawText(TruncateText(line, _subTextPaint, rect.Width - 20f), rect.Left + 10f, ly, _subTextPaint);
                    ly += JS_LINE_H;
                }
                if (focused) DrawJsCaret(canvas, text, rect, _jsCaret, true);
                _subTextPaint.Color = SecondaryText;
                return;
            }

            if (def.Type.Equals("choice", StringComparison.OrdinalIgnoreCase) && def.Choices.Count > 0)
            {
                // ≤4 个选项：全部摊开成胶囊（岛仔的样子，一眼看到所有可选）
                if (JsChoiceSegmented(def))
                {
                    DrawJsChoicePills(canvas, def, rect, text, _jsConfigHoveredRow == index);
                    return;
                }

                string label = text;
                foreach (var (l, value) in def.Choices)
                    if (string.Equals(value, text, StringComparison.OrdinalIgnoreCase)) { label = l; break; }
                text = label + "  ▾";
            }

            // 单位跟着值走（岛仔 number 字段的 unit：课前提醒 20 → 「20 分钟」）
            if (def.Unit.Length > 0) text = text.Length > 0 ? text + " " + def.Unit : def.Unit;

            if (text.Length == 0) text = "—";

            _subTextPaint.Color = focused ? _fgColor : SecondaryText;
            float avail = rect.Width - 20f;
            string shown = TruncateText(text, _subTextPaint, avail);
            canvas.DrawText(shown, rect.Left + 10f, rect.MidY + 4f, _subTextPaint);

            if (focused) DrawJsCaret(canvas, text, rect, _jsCaret, false);

            _subTextPaint.Color = SecondaryText;
        }

        /// <summary>
        /// choice 的行内下拉：把每个选项摊开成一行，当前选中项打底色 + 右侧圆点。
        ///
        /// <para>岛仔的选项是这个样子（「明天首节 / 课程与地点」竖排两条）；以前我们做成
        /// 「点一下切到下一个」，选项多了根本不知道点了几次、也看不到还有哪些可选。</para>
        /// </summary>
        private void RenderJsChoiceInline(SKCanvas canvas, IslandSettingDef def)
        {
            if (def.Choices.Count == 0 || _jsChoiceBlockH <= 0f) return;

            var card = new SKRect(JsLeft, _jsChoiceBlockTop, JsRight, _jsChoiceBlockTop + _jsChoiceBlockH);
            DrawSettingsCard(canvas, card);

            string cur = _jsConfigValues.TryGetValue(def.Key, out var v) ? v : def.Default;
            for (int i = 0; i < def.Choices.Count; i++)
            {
                var row = JsChoiceRowRect(i);
                bool on = string.Equals(def.Choices[i].Value, cur, StringComparison.OrdinalIgnoreCase);

                if (on)
                {
                    _dynamicFillPaint.Color = AccentText.WithAlpha(30);
                    canvas.DrawRoundRect(row, 8f, 8f, _dynamicFillPaint);
                }

                _subTextPaint.Color = on ? AccentText : _fgColor;
                canvas.DrawText(TruncateText(def.Choices[i].Label, _subTextPaint, row.Width - 40f),
                    row.Left + 12f, row.MidY + 4f, _subTextPaint);

                if (on)
                {
                    _dynamicFillPaint.Color = AccentText;
                    canvas.DrawCircle(row.Right - 16f, row.MidY, 4f, _dynamicFillPaint);
                }
            }

            _subTextPaint.Color = SecondaryText;
        }

        private SKRect JsChoiceRowRect(int index)
            => new(JsLeft + 12f, _jsChoiceBlockTop + 5f + index * JS_CHOICE_ROW_H,
                   JsRight - 12f, _jsChoiceBlockTop + 5f + (index + 1) * JS_CHOICE_ROW_H - 2f);

        // ---- 交互 ----

        private bool HandleJsConfigClick(int x, int y)
        {
            var entry = JsConfigEntry;
            if (entry == null) return false;

            // 数据源弹窗是模态：只认它自己的按钮
            if (_jsSourceModalId.Length > 0) return HandleJsSourceModalClick(x, y);

            if (JsHasSourceSection && JsSourceCardRect().Contains(x, y))
            {
                _jsSourceModalId = entry.Id;
                _jsSourceHoverPick = _jsSourceHoverRevoke = _jsSourceHoverCancel = false;
                Render();
                return true;
            }

            var fields = JsConfigFields();

            // 展开区最先判：它的「收起 / 删除」可能正好落在顶部返回或底部保存的矩形里，
            // 先判外层按钮的话，点「收起」会变成点「保存」（这就是「收起也保存了」的原因）。
            if (_jsListKey.Length > 0 && HandleJsListInlineClick(x, y)) return true;

            // choice 下拉展开时：点哪一行就选哪个，点别处收起
            if (_jsChoiceKey.Length > 0 && _jsChoiceBlockH > 0f
                && y >= _jsChoiceBlockTop && y <= _jsChoiceBlockTop + _jsChoiceBlockH)
            {
                var target = entry.Package.Settings.FirstOrDefault(
                    d => string.Equals(d.Key, _jsChoiceKey, StringComparison.Ordinal));
                if (target != null)
                {
                    for (int i = 0; i < target.Choices.Count; i++)
                    {
                        if (!JsChoiceRowRect(i).Contains(x, y)) continue;
                        _jsConfigValues[target.Key] = target.Choices[i].Value;
                        break;
                    }
                }
                _jsChoiceKey = "";
                Render();
                return true;
            }

            if (JsConfigBackRect.Contains(x, y)) { CloseJsConfig(); return true; }

            bool editingItem = _jsListKey.Length > 0 && _jsListIndex >= 0;
            if (!editingItem && JsConfigSaveButtonRect.Contains(x, y)) { SaveJsConfig(entry); return true; }

            for (int i = 0; i < fields.Count; i++)
            {
                var (def, card, valueRect) = fields[i];
                if (!valueRect.Contains(x, y)) continue;

                if (def.IsSwitch)
                {
                    bool on = _jsConfigValues.TryGetValue(def.Key, out var v)
                              && v.Equals("true", StringComparison.OrdinalIgnoreCase);
                    _jsConfigValues[def.Key] = on ? "false" : "true";
                    _jsConfigFocusKey = "";
                }
                else if (def.Type.Equals("color", StringComparison.OrdinalIgnoreCase))
                {
                    int hit = JsHitSwatch(valueRect, x, y);
                    if (hit >= 0) _jsConfigValues[def.Key] = JsSwatches[hit].Name;
                    _jsConfigFocusKey = "";
                }
                else if (def.Type.Equals("icon", StringComparison.OrdinalIgnoreCase))
                {
                    int hit = JsHitIcon(valueRect, x, y);
                    if (hit >= 0) _jsConfigValues[def.Key] = JsIcons[hit].Name;
                    _jsConfigFocusKey = "";
                }
                else if (def.Type.Equals("weekdays", StringComparison.OrdinalIgnoreCase))
                {
                    int hit = JsHitWeekday(valueRect, x, y);
                    if (hit >= 0) _jsConfigValues[def.Key] = JsToggleWeekday(
                        _jsConfigValues.TryGetValue(def.Key, out var wd) ? wd : def.Default, hit + 1);
                    _jsConfigFocusKey = "";
                }
                else if (def.Type.Equals("list", StringComparison.OrdinalIgnoreCase))
                {
                    // 同一个字段再点一次 = 收起（行内展开的常规直觉）
                    if (string.Equals(_jsListKey, def.Key, StringComparison.Ordinal))
                        ExitJsList();
                    else
                        EnterJsList(def);

                    Render();
                    return true;
                }
                else if (def.Type.Equals("choice", StringComparison.OrdinalIgnoreCase) && def.Choices.Count > 0)
                {
                    if (JsChoiceSegmented(def))
                    {
                        int pill = JsHitChoicePill(def, valueRect, x, y);
                        if (pill >= 0) _jsConfigValues[def.Key] = def.Choices[pill].Value;
                        _jsConfigFocusKey = "";
                    }
                    else
                    {
                        // 选项多才用下拉：点开，自己挑；再点一次收回
                        _jsChoiceKey = string.Equals(_jsChoiceKey, def.Key, StringComparison.Ordinal) ? "" : def.Key;
                        _jsConfigFocusKey = "";
                    }
                }
                else
                {
                    // 已经是这个字段：再点一次只挪光标，不退出编辑（多行文本要能点中间改）
                    _jsConfigFocusKey = def.Key;
                    string curText = _jsConfigValues.TryGetValue(def.Key, out var cv2) ? cv2 : def.Default;
                    _jsCaret = JsCaretAt(curText, valueRect, x, y, JsIsMultiline(def));
                }

                Render();
                return true;
            }

            // 点在页内其它地方：结束输入（光标跟着消失），但别穿透到下层
            _jsConfigFocusKey = "";
            Render();
            return true;
        }

        /// <summary>这个 key 是不是多行字段（Shift+回车要插换行而不是提交）。</summary>
        private bool IsJsMultilineKey(string key)
        {
            var entry = JsConfigEntry;
            if (entry == null || key.Length == 0) return false;
            foreach (var def in entry.Package.Settings)
                if (string.Equals(def.Key, key, StringComparison.Ordinal)) return JsIsMultiline(def);
            return false;
        }

        /// <summary>配置页的键盘输入：WM_CHAR 走这里，WM_KEYDOWN 处理退格 / 方向键 / 回车 / Esc。</summary>
        private bool HandleJsConfigKey(int vk, char ch)
        {
            if (_jsListKey.Length > 0) return HandleJsListKey(vk, ch);

            if (!JsConfigOpen || _jsConfigFocusKey.Length == 0) return false;

            _jsConfigValues.TryGetValue(_jsConfigFocusKey, out var cur);
            cur ??= "";

            if (!JsEditKey(vk, ch, cur, IsJsMultilineKey(_jsConfigFocusKey), out string? updated, out bool commit))
                return false;

            if (updated != null) _jsConfigValues[_jsConfigFocusKey] = updated;
            if (commit) _jsConfigFocusKey = "";
            Render();
            return true;
        }

        /// <summary>
        /// 所有可输入字段共用的编辑逻辑（光标插入 / 退格 / 删除 / 方向键 / Home / End /
        /// 多行 Shift+回车换行 / 回车 Esc 结束）。**按光标编辑，不是只会在末尾追加** ——
        /// 「课程时间设置」这种 5 行文本以前只能从屁股后面删，改不了中间。
        /// </summary>
        private bool JsEditKey(int vk, char ch, string cur, bool multiline, out string? updated, out bool commit)
        {
            updated = null;
            commit = false;
            int caret = Math.Clamp(_jsCaret, 0, cur.Length);

            switch (vk)
            {
                case 8:    // Backspace
                    if (caret > 0) { updated = cur[..(caret - 1)] + cur[caret..]; _jsCaret = caret - 1; }
                    return true;
                case 46:   // Delete
                    if (caret < cur.Length) updated = cur[..caret] + cur[(caret + 1)..];
                    return true;
                case 37:   // ←
                    _jsCaret = Math.Max(0, caret - 1);
                    return true;
                case 39:   // →
                    _jsCaret = Math.Min(cur.Length, caret + 1);
                    return true;
                case 36:   // Home
                    _jsCaret = multiline && caret > 0 ? cur.LastIndexOf('\n', caret - 1) + 1 : 0;
                    return true;
                case 35:   // End
                    _jsCaret = multiline ? JsLineEnd(cur, caret) : cur.Length;
                    return true;
                case 38:   // ↑
                    if (multiline) _jsCaret = JsMoveLine(cur, caret, -1);
                    return true;
                case 40:   // ↓
                    if (multiline) _jsCaret = JsMoveLine(cur, caret, 1);
                    return true;
                case 13:   // Enter
                    // 多行字段：Shift+回车插换行（课表的作息表按行分开），单独回车结束编辑
                    if (multiline && (Win32.GetAsyncKeyState(Win32.VK_SHIFT) & 0x8000) != 0)
                    {
                        updated = cur[..caret] + "\n" + cur[caret..];
                        _jsCaret = caret + 1;
                        return true;
                    }
                    commit = true;
                    return true;
                case 27:   // Esc
                    commit = true;
                    return true;
            }

            if (vk < 0 && ch >= 32 && ch != 127)
            {
                updated = cur[..caret] + ch + cur[caret..];
                _jsCaret = caret + 1;
                return true;
            }
            return false;
        }

        /// <summary>点击位置 → 光标下标（按前缀宽度逐字累加，短字符串够用）。</summary>
        private int JsCaretAt(string text, SKRect rect, float x, float y, bool multiline)
        {
            _subTextPaint.TextSize = 11.5f;
            if (!multiline)
                return JsPrefixAt(text, 0, text.Length, x - (rect.Left + 10f));

            string[] lines = text.Replace("\r\n", "\n").Split('\n');
            int lineIdx = (int)Math.Floor((y - (rect.Top + 6f)) / JS_LINE_H);
            lineIdx = Math.Clamp(lineIdx, 0, lines.Length - 1);

            int start = 0;
            for (int i = 0; i < lineIdx; i++) start += lines[i].Length + 1;
            int col = JsPrefixAt(lines[lineIdx], 0, lines[lineIdx].Length, x - (rect.Left + 10f));
            return Math.Min(start + col, text.Length);
        }

        private int JsPrefixAt(string text, int from, int count, float px)
        {
            if (px <= 0f) return from;
            float acc = 0f;
            for (int i = 0; i < count; i++)
            {
                float w = _subTextPaint.MeasureText(text[from + i].ToString());
                if (acc + w / 2f > px) return from + i;
                acc += w;
            }
            return from + count;
        }

        /// <summary>画光标：单行在中间，多行按行高落在对应行上。</summary>
        private void DrawJsCaret(SKCanvas canvas, string text, SKRect rect, int caret, bool multiline)
        {
            _subTextPaint.TextSize = 11.5f;
            float cx = rect.Left + 10f;
            float cy;

            if (!multiline)
            {
                cx += _subTextPaint.MeasureText(text[..Math.Clamp(caret, 0, text.Length)]);
                cy = rect.MidY - 8f;
            }
            else
            {
                string[] lines = text.Replace("\r\n", "\n").Split('\n');
                int start = 0, line = 0;
                while (line < lines.Length - 1 && caret > start + lines[line].Length)
                {
                    start += lines[line].Length + 1;
                    line++;
                }
                cx += _subTextPaint.MeasureText(lines[line][..Math.Clamp(caret - start, 0, lines[line].Length)]);
                cy = rect.Top + 6f + line * JS_LINE_H;
            }

            _dynamicFillPaint.Color = AccentText;
            canvas.DrawRect(cx, cy, 1.5f, 16f, _dynamicFillPaint);
        }

        private static int JsLineEnd(string text, int caret)
        {
            int idx = caret >= text.Length ? -1 : text.IndexOf('\n', caret);
            return idx < 0 ? text.Length : idx;
        }

        private static int JsMoveLine(string text, int caret, int dir)
        {
            int lineStart = caret <= 0 ? 0 : text.LastIndexOf('\n', caret - 1) + 1;
            int col = caret - lineStart;

            if (dir < 0)
            {
                if (lineStart == 0) return caret;
                int prevEnd = lineStart - 1;
                int prevStart = prevEnd == 0 ? 0 : text.LastIndexOf('\n', prevEnd - 1) + 1;
                return Math.Min(prevStart + col, prevEnd);
            }

            int nextStart = caret >= text.Length ? -1 : text.IndexOf('\n', caret);
            if (nextStart < 0) return caret;
            int nextEnd = text.IndexOf('\n', nextStart + 1);
            if (nextEnd < 0) nextEnd = text.Length;
            return Math.Min(nextStart + 1 + col, nextEnd);
        }

        // ---- list 条目编辑器 ----

        /// <summary>
        /// 进入条目编辑：按 schema 里的 <c>item</c> 生成每条的字段（不硬编码「我的日子」）。
        /// 字段定义缺失时退回 name/date 两列，至少不崩。
        /// </summary>
        private void EnterJsList(IslandSettingDef def)
        {
            _jsListDef = def;
            _jsListKey = def.Key;
            _jsListIndex = -1;
            _jsListFocus = "";
            _jsListItems.Clear();

            string json = _jsConfigValues.TryGetValue(def.Key, out var raw) ? raw : def.Default;
            try
            {
                if (JsonNode.Parse(json) is JsonArray arr)
                {
                    foreach (var node in arr)
                    {
                        var item = new Dictionary<string, string>(StringComparer.Ordinal);
                        if (node is JsonObject obj)
                            foreach (var field in JsListItemFields(def))
                                item[field.Key] = obj[field.Key] is { } v ? NodeToText(v, field) : field.Default;
                        _jsListItems.Add(item);
                    }
                }
            }
            catch { }
        }

        private static List<IslandSettingDef> JsListItemFields(IslandSettingDef def)
        {
            if (def.Item.Count > 0) return def.Item;
            return
            [
                new IslandSettingDef { Key = "name", Label = "名称", Type = "text" },
                new IslandSettingDef { Key = "date", Label = "日期", Type = "date" },
            ];
        }

        /// <summary>按 <c>_jsConfigValues</c> 里的值重新解析条目，丢弃内存里的草稿。</summary>
        private void ReloadJsListItems()
        {
            var def = _jsListDef;
            if (def == null) return;

            _jsListItems.Clear();

            string json = _jsConfigValues.TryGetValue(def.Key, out var raw) ? raw : def.Default;
            try
            {
                if (JsonNode.Parse(json.Length == 0 ? "[]" : json) is JsonArray arr)
                {
                    foreach (var node in arr)
                    {
                        if (node is not JsonObject obj) continue;
                        var item = new Dictionary<string, string>(StringComparer.Ordinal);
                        foreach (var field in JsListItemFields(def))
                            item[field.Key] = obj[field.Key] is { } v ? NodeToText(v, field) : field.Default;
                        _jsListItems.Add(item);
                    }
                }
            }
            catch { }
        }

        /// <summary>把条目列表回写成 JSON 存进设置值（**不落盘**）。</summary>
        private void WriteBackJsList()
        {
            var def = _jsListDef;
            if (def == null) return;

            var arr = new JsonArray();
            foreach (var item in _jsListItems)
            {
                var obj = new JsonObject();
                foreach (var field in JsListItemFields(def))
                {
                    string value = item.TryGetValue(field.Key, out var v) ? v : field.Default;
                    if (field.IsSwitch) obj[field.Key] = value.Equals("true", StringComparison.OrdinalIgnoreCase);
                    else obj[field.Key] = value;
                }
                arr.Add(obj);
            }

            _jsConfigValues[def.Key] = arr.ToJsonString();
        }

        /// <summary>
        /// 条目列表「立即生效」：回写 + 直接落盘 + 触发一次 refresh。
        ///
        /// <para>岛仔的条目编辑是一张行内表单，点「保存」当场生效；用户不会想到
        /// 「先点完成、再跑回上一页点保存」这两步。所以完成 / 删除 / 返回都走这里。</para>
        /// </summary>
        private bool CommitJsList()
        {
            WriteBackJsList();

            var entry = JsConfigEntry;
            if (entry == null) return false;
            return PersistJsConfig(entry, null);
        }

        /// <summary>
        /// 收起展开区 = **丢弃这次没保存的改动**。
        ///
        /// <para>不回写、不落盘：列表和条目都以 <c>_jsConfigValues</c> 里的旧值为准，
        /// 下次展开会重新解析。只有显式点「保存」才写回（<see cref="CommitJsList"/>）。</para>
        /// </summary>
        private void ExitJsList()
        {
            _jsListKey = "";
            _jsListDef = null;
            _jsListIndex = -1;
            _jsListFocus = "";
            _jsListItems.Clear();
        }

        // ---- 行内展开区（对齐岛仔：点「+ 添加日子」就在设置页原地长出来）----

        private const float JSCFG_INDENT = 20f;   // 缩进：一眼能看出这块属于上面那个字段

        private static string ftype0(IslandSettingDef def) => def.Type.ToLowerInvariant();

        private SKRect JsItemRowRect(int index)
        {
            float top = _jsListBlockTop + index * (JSCFG_ITEM_H + 6f);
            return new SKRect(JsLeft + JSCFG_INDENT, top, JsRight, top + JSCFG_ITEM_H);
        }

        private SKRect JsItemAddRect()
        {
            float top = _jsListBlockTop + Math.Max(1, _jsListItems.Count) * (JSCFG_ITEM_H + 6f) + 2f;
            return new SKRect(JsLeft + JSCFG_INDENT, top, JsLeft + JSCFG_INDENT + 92f, top + 30f);
        }

        private SKRect JsItemCollapseRect()
        {
            // 挨着「+ 新增」放左边：右侧留给外层那个固定「保存」，两个按钮不能叠在一起
            var add = JsItemAddRect();
            return new SKRect(add.Right + 8f, add.Top, add.Right + 8f + 72f, add.Bottom);
        }

        private static SKRect JsItemDeleteRect(SKRect row)
            => new(row.Right - 62f, row.MidY - 13f, row.Right - 6f, row.MidY + 13f);

        /// <summary>条目表单的字段卡片（按 item schema 依次排下去）。</summary>
        private SKRect JsItemFieldCard(int index, IslandSettingDef def)
        {
            float y = _jsListBlockTop;
            var fields = _jsListDef == null ? new List<IslandSettingDef>() : JsListItemFields(_jsListDef);
            for (int i = 0; i < index && i < fields.Count; i++)
                y += JsConfigFieldHeight(fields[i]) + 6f;

            return new SKRect(JsLeft + JSCFG_INDENT, y, JsRight, y + JsConfigFieldHeight(def));
        }

        private SKRect JsItemActionRect()
        {
            float y = _jsListBlockTop;
            if (_jsListDef != null)
                foreach (var f in JsListItemFields(_jsListDef)) y += JsConfigFieldHeight(f) + 6f;
            y += 8f;

            return new SKRect(JsRight - JS_BTN_INSET - 84f, y, JsRight - JS_BTN_INSET, y + 30f);
        }

        private SKRect JsItemDeleteButtonRect(out SKRect back)
        {
            var save = JsItemActionRect();
            back = new SKRect(JsLeft + JSCFG_INDENT, save.Top, JsLeft + JSCFG_INDENT + 76f, save.Bottom);
            return new SKRect(save.Left - 8f - 76f, save.Top, save.Left - 8f, save.Bottom);
        }

        /// <summary>上移 / 下移：岛仔的条目表单也是这三件套（上移、下移、删除）。</summary>
        private SKRect JsItemMoveRect(int dir, out SKRect del)
        {
            del = JsItemDeleteButtonRect(out _);
            var down = new SKRect(del.Left - 8f - 56f, del.Top, del.Left - 8f, del.Bottom);
            var up = new SKRect(down.Left - 8f - 56f, del.Top, down.Left - 8f, del.Bottom);
            return dir < 0 ? up : down;
        }

        private void RenderJsListInline(SKCanvas canvas, IslandSettingDef def)
        {
            // 左侧一条竖线：把这块和上面的字段行连起来，避免看起来像另一张卡
            _dynamicFillPaint.Color = Overlay(30);
            canvas.DrawRect(JsLeft + 8f, _jsListBlockTop + 2f, 1.5f, Math.Max(0f, _jsListBlockH - 10f), _dynamicFillPaint);

            if (_jsListIndex < 0) RenderJsListRowsInline(canvas, def);
            else RenderJsListItemInline(canvas, def);
        }

        private void RenderJsListRowsInline(SKCanvas canvas, IslandSettingDef def)
        {
            var fields = JsListItemFields(def);

            if (_jsListItems.Count == 0)
            {
                var row = JsItemRowRect(0);
                DrawSettingsCard(canvas, row);
                _subTextPaint.Color = SecondaryText;
                canvas.DrawText("还没有条目，点下面「+ 新增」加一条。", row.Left + 14f, row.MidY + 4f, _subTextPaint);
            }

            for (int i = 0; i < _jsListItems.Count; i++)
            {
                var row = JsItemRowRect(i);
                DrawSettingsCard(canvas, row);

                var item = _jsListItems[i];
                string caption = item.TryGetValue(fields[0].Key, out var nm) && nm.Length > 0 ? nm : $"第 {i + 1} 条";
                string sub = fields.Count > 1 && item.TryGetValue(fields[1].Key, out var second) ? second : "";

                _uiTextPaint.Color = _fgColor;
                _uiTextPaint.TextSize = 13f;
                canvas.DrawText(TruncateText(caption, _uiTextPaint, row.Width - 200f), row.Left + 14f, row.Top + 18f, _uiTextPaint);
                _uiTextPaint.TextSize = 13.5f;

                if (sub.Length > 0)
                {
                    _subTextPaint.Color = SecondaryText;
                    canvas.DrawText(TruncateText(sub, _subTextPaint, row.Width - 200f), row.Left + 14f, row.Top + 33f, _subTextPaint);
                }

                DrawJsPill(canvas, JsItemDeleteRect(row), "删除", danger: true);
            }

            DrawJsPill(canvas, JsItemAddRect(), "+ 新增", primary: true, hovered: _jsConfigSaveHovered);
            DrawJsPill(canvas, JsItemCollapseRect(), "收起", hovered: _jsConfigBackHovered);
        }

        private void RenderJsListItemInline(SKCanvas canvas, IslandSettingDef def)
        {
            if (_jsListItems.Count == 0) { _jsListIndex = -1; RenderJsListRowsInline(canvas, def); return; }
            var item = _jsListItems[Math.Clamp(_jsListIndex, 0, _jsListItems.Count - 1)];
            var fields = JsListItemFields(def);
            _jsItemLabelW = JsLabelColumnWidth(fields, JsRight - (JsLeft + JSCFG_INDENT));

            for (int i = 0; i < fields.Count; i++)
            {
                var field = fields[i];
                var card = JsItemFieldCard(i, field);
                var rect = JsFieldControlRect(card, field, _jsItemLabelW);
                DrawSettingsCard(canvas, card);

                _uiTextPaint.Color = _fgColor;
                _uiTextPaint.TextSize = 13f;
                string label = field.Label.Length > 0 ? field.Label : field.Key;
                canvas.DrawText(TruncateText(label, _uiTextPaint, _jsItemLabelW - 8f),
                    card.Left + 14f, card.MidY + 4.5f, _uiTextPaint);
                _uiTextPaint.TextSize = 13.5f;

                item.TryGetValue(field.Key, out string? value);
                value ??= field.Default;

                string ftype = ftype0(field);
                bool focused = _jsListFocus == field.Key;

                if (field.IsSwitch)
                {
                    DrawSettingsSwitch(canvas, rect, value.Equals("true", StringComparison.OrdinalIgnoreCase), false);
                }
                else if (ftype == "color")
                {
                    DrawJsSwatches(canvas, rect, value);
                }
                else if (ftype == "icon")
                {
                    DrawJsIconGrid(canvas, rect, value);
                }
                else if (ftype == "weekdays")
                {
                    DrawJsWeekdays(canvas, rect, value);
                }
                else if (field.Type.Equals("choice", StringComparison.OrdinalIgnoreCase) && field.Choices.Count > 0)
                {
                    if (JsChoiceSegmented(field))
                    {
                        DrawJsChoicePills(canvas, field, rect, value, false);
                    }
                    else
                    {
                        string shown = value;
                        foreach (var (l, v) in field.Choices)
                            if (string.Equals(v, value, StringComparison.OrdinalIgnoreCase)) { shown = l; break; }
                        DrawControlSurface(canvas, rect, _jsConfigHoveredRow == i, focused: focused);
                        _subTextPaint.Color = SecondaryText;
                        canvas.DrawText(TruncateText(shown, _subTextPaint, rect.Width - 20f), rect.Left + 10f, rect.MidY + 4f, _subTextPaint);
                    }
                }
                else
                {
                    DrawControlSurface(canvas, rect, _jsConfigHoveredRow == i, focused: focused);
                    _subTextPaint.Color = focused ? _fgColor : SecondaryText;
                    string shownText = value.Length > 0 ? value : "—";
                    if (field.Unit.Length > 0 && value.Length > 0) shownText += " " + field.Unit;
                    string shown = TruncateText(shownText, _subTextPaint, rect.Width - 20f);
                    canvas.DrawText(shown, rect.Left + 10f, rect.MidY + 4f, _subTextPaint);
                    if (focused) DrawJsCaret(canvas, value, rect, _jsCaret, JsIsMultiline(field));
                    _subTextPaint.Color = SecondaryText;
                }
            }

            DrawJsPill(canvas, JsItemDeleteButtonRect(out var back), "删除", danger: true);
            DrawJsPill(canvas, JsItemMoveRect(-1, out _), "上移");
            DrawJsPill(canvas, JsItemMoveRect(1, out _), "下移");
            DrawJsPill(canvas, back, "收起", hovered: _jsConfigBackHovered);
            DrawJsPill(canvas, JsItemActionRect(), "保存", primary: true, hovered: _jsConfigSaveHovered);
        }

        /// <summary>点完条目 / 列表的入口：返回 true 表示这次点击被展开区吃掉了。</summary>
        private bool HandleJsListInlineClick(int x, int y)
        {
            var def = _jsListDef;
            if (def == null) return false;

            var fields = JsListItemFields(def);

            if (_jsListIndex < 0)
            {
                if (JsItemCollapseRect().Contains(x, y)) { ExitJsList(); Render(); return true; }

                if (JsItemAddRect().Contains(x, y))
                {
                    var item = new Dictionary<string, string>(StringComparer.Ordinal);
                    string today = DateTime.Now.ToString("yyyy-MM-dd");
                    foreach (var f in fields)
                        item[f.Key] = f.Type.Equals("date", StringComparison.OrdinalIgnoreCase) && f.Default.Length == 0
                            ? today : f.Default;

                    _jsListItems.Add(item);
                    _jsListIndex = _jsListItems.Count - 1;
                    _jsListFocus = "";
                    Render();
                    return true;
                }

                for (int i = 0; i < _jsListItems.Count; i++)
                {
                    var row = JsItemRowRect(i);
                    if (!row.Contains(x, y)) continue;

                    if (JsItemDeleteRect(row).Contains(x, y))
                    {
                        _jsListItems.RemoveAt(i);
                        _jsListIndex = -1;
                        Render();
                        return true;
                    }

                    _jsListIndex = i;
                    _jsListFocus = "";
                    Render();
                    return true;
                }
                return false;
            }

            // 条目表单
            if (_jsListItems.Count == 0) { _jsListIndex = -1; Render(); return true; }
            var current = _jsListItems[Math.Clamp(_jsListIndex, 0, _jsListItems.Count - 1)];
            _jsItemLabelW = JsLabelColumnWidth(fields, JsRight - (JsLeft + JSCFG_INDENT));

            for (int i = 0; i < fields.Count; i++)
            {
                var field = fields[i];
                var rect = JsFieldControlRect(JsItemFieldCard(i, field), field, _jsItemLabelW);
                if (!rect.Contains(x, y)) continue;

                current.TryGetValue(field.Key, out string? value);
                value ??= field.Default;

                if (field.IsSwitch)
                    current[field.Key] = value.Equals("true", StringComparison.OrdinalIgnoreCase) ? "false" : "true";
                else if (ftype0(field) == "color")
                {
                    int hit = JsHitSwatch(rect, x, y);
                    if (hit >= 0) current[field.Key] = JsSwatches[hit].Name;
                }
                else if (ftype0(field) == "icon")
                {
                    int hit = JsHitIcon(rect, x, y);
                    if (hit >= 0) current[field.Key] = JsIcons[hit].Name;
                }
                else if (ftype0(field) == "weekdays")
                {
                    int hit = JsHitWeekday(rect, x, y);
                    if (hit >= 0) current[field.Key] = JsToggleWeekday(value, hit + 1);
                }
                else if (field.Type.Equals("choice", StringComparison.OrdinalIgnoreCase) && field.Choices.Count > 0)
                {
                    if (JsChoiceSegmented(field))
                    {
                        int pill = JsHitChoicePill(field, rect, x, y);
                        if (pill >= 0) current[field.Key] = field.Choices[pill].Value;
                    }
                    else
                    {
                        int idx = 0;
                        for (int c = 0; c < field.Choices.Count; c++)
                            if (string.Equals(field.Choices[c].Value, value, StringComparison.OrdinalIgnoreCase)) { idx = c; break; }
                        current[field.Key] = field.Choices[(idx + 1) % field.Choices.Count].Value;
                    }
                }
                else
                {
                    _jsListFocus = field.Key;
                    _jsCaret = JsCaretAt(value, rect, x, y, JsIsMultiline(field));
                }

                Render();
                return true;
            }

            var del = JsItemDeleteButtonRect(out var back);

            if (JsItemMoveRect(-1, out _).Contains(x, y) || JsItemMoveRect(1, out _).Contains(x, y))
            {
                int dir = JsItemMoveRect(-1, out _).Contains(x, y) ? -1 : 1;
                int from = Math.Clamp(_jsListIndex, 0, _jsListItems.Count - 1);
                int to = from + dir;
                if (to >= 0 && to < _jsListItems.Count)
                {
                    var moved = _jsListItems[from];
                    _jsListItems.RemoveAt(from);
                    _jsListItems.Insert(to, moved);
                    _jsListIndex = to;
                }
                Render();
                return true;
            }

            if (del.Contains(x, y))
            {
                _jsListItems.RemoveAt(Math.Clamp(_jsListIndex, 0, _jsListItems.Count - 1));
                _jsListIndex = -1;
                _jsListFocus = "";
                Render();
                return true;
            }

            if (back.Contains(x, y))
            {
                // 收起这一条 = 取消：把草稿丢掉，按已保存的值重新解析一遍再回列表
                _jsListIndex = -1;
                _jsListFocus = "";
                ReloadJsListItems();
                Render();
                return true;
            }

            if (JsItemActionRect().Contains(x, y))
            {
                _jsListFocus = "";
                CommitJsList();
                _jsListIndex = -1;
                SetJsCompatHint("已保存");
                Render();
                return true;
            }

            return true;
        }

        private bool HandleJsListKey(int vk, char ch)
        {
            if (_jsListIndex < 0 || _jsListFocus.Length == 0) return false;
            if (_jsListItems.Count == 0) return false;

            var item = _jsListItems[Math.Clamp(_jsListIndex, 0, _jsListItems.Count - 1)];
            item.TryGetValue(_jsListFocus, out string? cur);
            cur ??= "";

            bool multiline = false;
            foreach (var f in JsListItemFields(_jsListDef!))
                if (string.Equals(f.Key, _jsListFocus, StringComparison.Ordinal)) { multiline = JsIsMultiline(f); break; }

            if (!JsEditKey(vk, ch, cur, multiline, out string? updated, out bool commit)) return false;

            if (updated != null) item[_jsListFocus] = updated;
            if (commit) _jsListFocus = "";
            Render();
            return true;
        }

        // ---- 色板 / 图标选择器 ----
        // 两张表都是静态只读，渲染时只读不建对象；色板 9 个、图标 16 个足够覆盖岛仔插件的取值。

        private static readonly (string Name, SKColor Color)[] JsSwatches =
        [
            ("red", new SKColor(0xE8, 0x47, 0x3B)),
            ("orange", new SKColor(0xE8, 0x82, 0x3B)),
            ("yellow", new SKColor(0xE8, 0xB3, 0x4D)),
            ("green", new SKColor(0x47, 0xA7, 0x6A)),
            ("teal", new SKColor(0x3B, 0xA7, 0xA0)),
            ("blue", new SKColor(0x4C, 0x9A, 0xFF)),
            ("purple", new SKColor(0x8B, 0x6B, 0xE8)),
            ("pink", new SKColor(0xE8, 0x6B, 0xA0)),
            ("gray", new SKColor(0x8A, 0x8A, 0x8A)),
        ];

        private static readonly (string Name, string Glyph)[] JsIcons =
        [
            ("flag", "\uE7C1"), ("calendar", "\uE787"), ("clock", "\uE823"), ("timer", "\uE916"),
            ("star", "\uE735"), ("heart", "\uEB51"), ("bell", "\uEA8F"), ("gift", "\uEB05"),
            ("cake", "\uE9F3"), ("cup", "\uE7A9"), ("coin", "\uE8C7"), ("note", "\uE70B"),
            ("music", "\uE8D6"), ("mail", "\uE715"), ("cloud", "\uE753"), ("chart", "\uE9D2"),
        ];

        private const float SWATCH_D = 18f;
        private const float SWATCH_GAP = 10f;
        private float JsSwatchRowWidth => JsSwatches.Length * (SWATCH_D + SWATCH_GAP) - SWATCH_GAP + 4f;

        private const float ICON_CELL_W = 28f;
        private const float ICON_CELL_H = 26f;
        private const int ICON_COLS = 8;
        private float JsIconGridWidth => ICON_COLS * ICON_CELL_W;
        private float JsIconGridHeight => (float)Math.Ceiling(JsIcons.Length / (double)ICON_COLS) * ICON_CELL_H;

        // 星期多选：值是逗号分隔的 1..7（1 = 周一），和市集插件里 "1,2,3,4,5" 的写法一致。
        private static readonly string[] WeekdayLabels = ["一", "二", "三", "四", "五", "六", "日"];

        private static bool[] ParseWeekdays(string value)
        {
            var set = new bool[7];
            if (string.IsNullOrWhiteSpace(value)) return set;
            foreach (var part in value.Split(',', StringSplitOptions.RemoveEmptyEntries))
                if (int.TryParse(part.Trim(), out int d) && d >= 1 && d <= 7) set[d - 1] = true;
            return set;
        }

        private static string JsToggleWeekday(string value, int day)
        {
            var set = ParseWeekdays(value);
            set[day - 1] = !set[day - 1];

            var picked = new List<int>();
            for (int i = 0; i < 7; i++) if (set[i]) picked.Add(i + 1);
            return string.Join(",", picked);
        }

        private void DrawJsWeekdays(SKCanvas canvas, SKRect area, string value)
        {
            var set = ParseWeekdays(value);

            for (int i = 0; i < 7; i++)
            {
                var cell = new SKRect(
                    area.Left + i * (WEEKDAY_W + WEEKDAY_GAP), area.Top,
                    area.Left + i * (WEEKDAY_W + WEEKDAY_GAP) + WEEKDAY_W, area.Bottom);

                _dynamicFillPaint.Color = set[i] ? AccentText.WithAlpha(46) : Overlay(12);
                canvas.DrawRoundRect(cell, 6f, 6f, _dynamicFillPaint);

                _subTextPaint.Color = set[i] ? AccentText : SecondaryText;
                _subTextPaint.TextSize = 11.5f;
                float w = _subTextPaint.MeasureText(WeekdayLabels[i]);
                canvas.DrawText(WeekdayLabels[i], cell.MidX - w / 2f, cell.MidY + 4f, _subTextPaint);
                _subTextPaint.TextSize = 11.5f;
                _subTextPaint.Color = SecondaryText;
            }
        }

        private static int JsHitWeekday(SKRect area, float x, float y)
        {
            if (y < area.Top - 4f || y > area.Bottom + 4f) return -1;
            for (int i = 0; i < 7; i++)
            {
                float left = area.Left + i * (WEEKDAY_W + WEEKDAY_GAP);
                if (x >= left && x <= left + WEEKDAY_W) return i;
            }
            return -1;
        }

        private void DrawJsSwatches(SKCanvas canvas, SKRect area, string value)
        {
            float cx = area.Left + 2f, cy = area.MidY;

            for (int i = 0; i < JsSwatches.Length; i++)
            {
                var (name, color) = JsSwatches[i];
                _dynamicFillPaint.Color = color;
                canvas.DrawCircle(cx + SWATCH_D / 2f, cy, SWATCH_D / 2f, _dynamicFillPaint);

                if (string.Equals(value, name, StringComparison.OrdinalIgnoreCase))
                {
                    _dynamicStrokePaint.Color = _fgColor;
                    _dynamicStrokePaint.StrokeWidth = 2f;
                    canvas.DrawCircle(cx + SWATCH_D / 2f, cy, SWATCH_D / 2f + 3f, _dynamicStrokePaint);
                    _dynamicStrokePaint.StrokeWidth = 1f;
                }

                cx += SWATCH_D + SWATCH_GAP;
            }
        }

        // 图标字体只解析一次：每帧 FromFamilyName 会反复创建 native 字形对象，
        // 缓存成静态字段，保证稳态渲染零分配。
        private static SKTypeface? _jsIconTypeface;
        private static SKTypeface JsIconTypeface =>
            _jsIconTypeface ??= SKTypeface.FromFamilyName("Segoe MDL2 Assets") ?? SKTypeface.Default;

        private void DrawJsIconGrid(SKCanvas canvas, SKRect area, string value)
        {
            var paint = _uiTextPaint;
            paint.Typeface = JsIconTypeface;
            paint.TextAlign = SKTextAlign.Center;
            paint.TextSize = 13f;

            for (int i = 0; i < JsIcons.Length; i++)
            {
                var (name, glyph) = JsIcons[i];
                int col = i % ICON_COLS, row = i / ICON_COLS;
                var cell = new SKRect(
                    area.Left + col * ICON_CELL_W,
                    area.Top + row * ICON_CELL_H,
                    area.Left + col * ICON_CELL_W + ICON_CELL_W - 4f,
                    area.Top + row * ICON_CELL_H + ICON_CELL_H - 4f);

                bool selected = string.Equals(value, name, StringComparison.OrdinalIgnoreCase);
                _dynamicFillPaint.Color = selected ? AccentText.WithAlpha(46) : Overlay(12);
                canvas.DrawRoundRect(cell, 6f, 6f, _dynamicFillPaint);

                paint.Color = selected ? AccentText : SecondaryText;
                canvas.DrawText(glyph, cell.MidX, cell.MidY + 5f, paint);
            }

            paint.TextAlign = SKTextAlign.Left;
            paint.TextSize = 13.5f;
            paint.Typeface = FontConfig.Normal;
            paint.Color = _fgColor;
        }

        private static int JsHitSwatch(SKRect area, float x, float y)
        {
            if (y < area.Top - 6f || y > area.Bottom + 6f) return -1;
            for (int i = 0; i < JsSwatches.Length; i++)
            {
                float left = area.Left + 2f + i * (SWATCH_D + SWATCH_GAP);
                if (x >= left - 3f && x <= left + SWATCH_D + 3f) return i;
            }
            return -1;
        }

        private static int JsHitIcon(SKRect area, float x, float y)
        {
            for (int i = 0; i < JsIcons.Length; i++)
            {
                int col = i % ICON_COLS, row = i / ICON_COLS;
                var cell = new SKRect(
                    area.Left + col * ICON_CELL_W,
                    area.Top + row * ICON_CELL_H,
                    area.Left + col * ICON_CELL_W + ICON_CELL_W - 4f,
                    area.Top + row * ICON_CELL_H + ICON_CELL_H - 4f);
                if (cell.Contains(x, y)) return i;
            }
            return -1;
        }

        /// <summary>把当前编辑值落盘。hint 为 null 时不弹提示（条目编辑里用）。</summary>
        private bool PersistJsConfig(JsCompatEntry entry, string? hint)
        {
            var values = new JsonObject();
            foreach (var def in entry.Package.Settings)
            {
                string raw = _jsConfigValues.TryGetValue(def.Key, out var v) ? v : def.Default;

                if (def.IsSwitch)
                {
                    // 必须是字符串：插件普遍写 settings.x === "true"，给布尔值就永远读到 false
                    values[def.Key] = raw.Equals("true", StringComparison.OrdinalIgnoreCase) ? "true" : "false";
                }
                else if (def.Type.Equals("number", StringComparison.OrdinalIgnoreCase)
                         && double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var n))
                    values[def.Key] = n;
                else if (def.Type.Equals("list", StringComparison.OrdinalIgnoreCase))
                {
                    // 存「JSON 文本」而不是数组：插件那边是 JSON.parse(settings.days || "[]")
                    values[def.Key] = raw.Length == 0 ? "[]" : raw;
                }
                else
                    values[def.Key] = raw;
            }

            bool ok = JsCompatService.Instance.SaveSettingValues(entry.Id, values);
            if (hint != null)
                SetJsCompatHint(ok ? hint : "保存失败，日志里有详细信息", !ok);
            return ok;
        }

        private void SaveJsConfig(JsCompatEntry entry)
        {
            // 列表展开着就要先把内存里的条目写回设置值，否则列表里的增删不会被带上
            if (_jsListKey.Length > 0) WriteBackJsList();

            PersistJsConfig(entry, $"{entry.Name} 的设置已保存");
            CloseJsConfig();
        }
    }
}
