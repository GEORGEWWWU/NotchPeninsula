using SkiaSharp;
using NotchPeninsula.Plugins;

namespace NotchPeninsula
{
    /// <summary>
    /// 设置-插件页顶部的「更新提醒」卡：4 个渠道开关 + 当前可更新插件的逐条「忽略」。
    ///
    /// <para>
    /// 悬停高亮不接 WndProc 那套 hover 字段：这里每帧直接读一次光标位置判高亮，
    /// 点击在同一套几何上再判一次（<see cref="HandlePluginNotifyClick"/>）。
    /// 卡片控件少、又是纯勾选 / 按钮，没必要再加一整串状态变量。
    /// </para>
    /// </summary>
    public partial class ConsoleWindow
    {
        private static readonly string[] PluginNotifyChannelLabels = { "系统通知", "内置提醒", "菜单横幅", "侧栏角标" };

        private const float PluginNotifyPadTop = 12f;
        private const float PluginNotifySwitchRowH = 22f;
        private const float PluginNotifyRowH = 24f;
        private const float PluginNotifyChkSlotW = 96f;
        private const float PluginNotifyChkBoxSize = 16f;
        private const float PluginNotifyIgnoreBtnW = 50f;

        /// <summary>「更新提醒」卡顶部（紧跟插件页顶部操作卡）。</summary>
        private float PluginNotifyCardTop => TITLE_BAR_HEIGHT + CARD_TOP_Y + PluginTopCardH + CARD_GAP;

        /// <summary>最多列 3 条可更新插件，再多就只报总数。</summary>
        private int PluginNotifyRows => Math.Min(PluginUpdateWatcher.Count, 3);

        private float PluginNotifyCardH => PluginNotifyPadTop + PluginNotifySwitchRowH
            + (PluginNotifyRows > 0 ? 8f + PluginNotifyRows * PluginNotifyRowH : 0f)
            + PluginNotifyPadTop * 0.5f;

        private float PluginNotifyRowsTop => PluginNotifyCardTop + PluginNotifyPadTop + PluginNotifySwitchRowH + 8f;

        private SKRect PluginNotifyChkBox(int i)
        {
            float x = CONTENT_TEXT_X + i * PluginNotifyChkSlotW;
            float y = PluginNotifyCardTop + PluginNotifyPadTop + 3f;
            return new SKRect(x, y, x + PluginNotifyChkBoxSize, y + PluginNotifyChkBoxSize);
        }

        /// <summary>整格（勾选框 + 文案）都能点，比只点 16px 的方块宽容。</summary>
        private SKRect PluginNotifyChkHit(int i)
        {
            float x = CONTENT_TEXT_X + i * PluginNotifyChkSlotW;
            float y = PluginNotifyCardTop + PluginNotifyPadTop;
            return new SKRect(x - 2f, y, x + PluginNotifyChkSlotW - 8f, y + PluginNotifySwitchRowH);
        }

        private SKRect PluginNotifyIgnoreBtn(int i)
        {
            float right = WIDTH - CONTENT_TEXT_RM;
            float top = PluginNotifyRowsTop + i * PluginNotifyRowH + 2f;
            return new SKRect(right - PluginNotifyIgnoreBtnW, top, right, top + 20f);
        }

        // ---- 渠道开关读写 ----

        private static bool PluginNotifyChannelOn(int i) => i switch
        {
            0 => PluginUpdateWatcher.NotifySystem,
            1 => PluginUpdateWatcher.NotifyInApp,
            2 => PluginUpdateWatcher.NotifyMenu,
            3 => PluginUpdateWatcher.NotifyBadge,
            _ => false,
        };

        private static string PluginNotifyChannelKey(int i) => i switch
        {
            0 => "PluginNotifySystem",
            1 => "PluginNotifyInApp",
            2 => "PluginNotifyMenu",
            _ => "PluginNotifyBadge",
        };

        private static void SetPluginNotifyChannel(int i, bool on)
        {
            switch (i)
            {
                case 0: PluginUpdateWatcher.NotifySystem = on; break;
                case 1: PluginUpdateWatcher.NotifyInApp = on; break;
                case 2: PluginUpdateWatcher.NotifyMenu = on; break;
                case 3: PluginUpdateWatcher.NotifyBadge = on; break;
            }
            Program.SaveSetting(PluginNotifyChannelKey(i), on ? 1 : 0);
            Logger.Info($"[插件更新] 渠道 {PluginNotifyChannelLabels[i]} → {(on ? "开" : "关")}");
        }

        // ---- 绘制 ----

        private void DrawPluginNotifyCard(SKCanvas canvas)
        {
            var card = new SKRect(CONTENT_L, PluginNotifyCardTop, WIDTH - CONTENT_RM, PluginNotifyCardTop + PluginNotifyCardH);
            DrawSettingsCard(canvas, card);

            bool hasCursor = TryGetCursorClientPos(out int mx, out int my);

            for (int i = 0; i < PluginNotifyChannelLabels.Length; i++)
            {
                bool on = PluginNotifyChannelOn(i);
                bool hovered = hasCursor && PluginNotifyChkHit(i).Contains(mx, my);
                var box = PluginNotifyChkBox(i);
                DrawSettingsCheckBox(canvas, box, on, hovered);

                _uiTextPaint.Color = hovered ? _fgColor : SecondaryText;
                float y = box.MidY - (_uiTextPaint.FontMetrics.Ascent + _uiTextPaint.FontMetrics.Descent) / 2f;
                canvas.DrawText(PluginNotifyChannelLabels[i], box.Right + 7f, y, _uiTextPaint);
            }
            _uiTextPaint.Color = _fgColor;

            int rows = PluginNotifyRows;
            if (rows == 0)
            {
                // 没东西可更新时给一句状态，别让这张卡看起来「空的」。
                _subTextPaint.Color = SecondaryText;
                canvas.DrawText("当前没有可更新的插件", CONTENT_TEXT_X, PluginNotifyCardTop + PluginNotifyPadTop + 42f, _subTextPaint);
                return;
            }

            int total = PluginUpdateWatcher.Count;
            string hint = total > rows ? $"可更新 {total} 个（点右侧「忽略」不再提醒）" : "点右侧「忽略」不再提醒";
            _subTextPaint.Color = SecondaryText;
            DrawTextWithEmoji(canvas, hint, _subTextPaint,
                WIDTH - CONTENT_TEXT_RM - (CONTENT_TEXT_X + PluginNotifyChkSlotW * 4f) - 8f,
                WIDTH - CONTENT_TEXT_RM, PluginNotifyCardTop + PluginNotifyPadTop + 15f, rightAlign: true);

            for (int i = 0; i < rows; i++)
            {
                var mp = PluginUpdateWatcher.PendingAt(i);
                if (mp == null) continue;
                string name = string.IsNullOrWhiteSpace(mp.Name) ? mp.Id : mp.Name;
                string tail = string.IsNullOrWhiteSpace(mp.Version) ? "" : $"  v{mp.Version}";

                float btnLeft = WIDTH - CONTENT_TEXT_RM - PluginNotifyIgnoreBtnW;
                float maxW = btnLeft - CONTENT_TEXT_X - _subTextPaint.MeasureText(tail) - 16f;
                float rowY = PluginNotifyRowsTop + i * PluginNotifyRowH + 14f;

                _subTextPaint.Color = _fgColor;
                canvas.DrawText(TruncateText(name, _subTextPaint, MathF.Max(40f, maxW)), CONTENT_TEXT_X, rowY, _subTextPaint);
                _subTextPaint.Color = SecondaryText;
            }

            // 按钮统一画在名称之上（名字太长时也不会压到按钮）
            for (int i = 0; i < rows; i++)
            {
                bool hovered = hasCursor && PluginNotifyIgnoreBtn(i).Contains(mx, my);
                DrawSettingsButton(canvas, PluginNotifyIgnoreBtn(i), "忽略", hovered);
            }
        }

        // ---- 点击 ----

        /// <summary>返回 true = 这次点击已被「更新提醒」卡消费。</summary>
        private bool HandlePluginNotifyClick(float x, float y)
        {
            for (int i = 0; i < PluginNotifyChannelLabels.Length; i++)
            {
                if (!PluginNotifyChkHit(i).Contains(x, y)) continue;
                SetPluginNotifyChannel(i, !PluginNotifyChannelOn(i));
                Render();
                return true;
            }

            int rows = PluginNotifyRows;
            for (int i = 0; i < rows; i++)
            {
                if (!PluginNotifyIgnoreBtn(i).Contains(x, y)) continue;
                string id = PluginUpdateWatcher.PendingAt(i)?.Id ?? "";
                if (id.Length == 0) return false;
                PluginManager.Instance.SetUpdateIgnored(id, true);
                PluginUpdateWatcher.IgnorePending(id);
                Render();
                return true;
            }

            return false;
        }
    }
}
