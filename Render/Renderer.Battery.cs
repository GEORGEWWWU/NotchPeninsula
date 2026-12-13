using System;
using SkiaSharp;

namespace NotchPeninsula
{
    /// <summary>
    /// 岛内常驻电量：待机态与媒体态都贴着岛体最右侧显示「电池图形 + 百分比」。
    ///
    /// <para>数据来自 <see cref="DeviceBattery"/>：本机电池、蓝牙外设、2.4G 无线外设。
    /// 一台都读不到时整块不出现、也不占宽 —— 不拿假数据占位。</para>
    ///
    /// <para>开关复用「显示内容 → 电量 / 电源」这一内置项（<c>SystemAwareness</c> 的 power 分类）。</para>
    /// </summary>
    public static partial class Renderer
    {
        private const float BAT_ICON_W = 23f;      // 电池外形宽（不含正极）
        private const float BAT_ICON_H = 11.5f;
        private const float BAT_NUB_W = 1.8f;      // 正极
        private const float BAT_NUB_H = 4.5f;
        private const float BAT_GAP = 5f;          // 图形与百分比之间
        private const float BAT_END = 2f;          // 百分比右端与内容右缘
        private const float BAT_LEAD = 12f;        // 与日期之间的空隙
        private const float BAT_TEXT_SIZE = 12f;

        private static readonly SKPaint _batPaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1.3f };
        private static readonly SKPaint _batFillPaint = new() { IsAntialias = true, Style = SKPaintStyle.Fill };

        private static string _batText = "";
        private static float _batTextW;

        // 主设备缓存：快照没变就不重算 —— BatteryVisible / 宽度 / 绘制每帧都要问一次。
        private static int _batDeviceRevision = -1;
        private static BatteryDevice? _batDeviceCache;

        /// <summary>当前要显示的那一台设备；读数变了就换（后台探测每轮可能换人）。</summary>
        private static BatteryDevice? CurrentDevice()
        {
            DeviceBattery.Tick();      // 到点就在后台扫一轮；已有任务在跑时直接返回
            int revision = DeviceBattery.Revision;
            if (revision != _batDeviceRevision)
            {
                _batDeviceRevision = revision;
                _batDeviceCache = DeviceBattery.Primary();
                _batText = "";          // 换了设备，百分比文本要重算
            }
            return _batDeviceCache;
        }

        /// <summary>
        /// 有可显示的设备 + 系统感知总开关开着 + 「电量 / 电源」内置项勾着 + 不在静默模式，才常驻显示。
        /// 总开关关掉时整块内容消失（设置页里对应那一行也随之隐藏）。
        /// </summary>
        public static bool BatteryVisible
        {
            get
            {
                if (SilentActive) return false;
                if (!SystemAwareness.UserEnabled) return false;
                if (!SystemAwareness.IsCategoryEnabled("power")) return false;
                return CurrentDevice() != null;
            }
        }

        /// <summary>待机态岛宽的额外预算：图形 + 间距 + 百分比，不含与日期的间隙。</summary>
        public static float BatteryBlockWidth
        {
            get
            {
                var dev = CurrentDevice();
                return dev == null ? 0f : MeasureBatteryContent(dev.Value);
            }
        }

        /// <summary>电量块与日期之间的空隙（调用方决定要不要让位）。</summary>
        public static float BatteryLeadGap => BAT_LEAD;

        private static float MeasureBatteryContent(BatteryDevice dev)
        {
            string s = dev.Percent + "%";
            if (!string.Equals(s, _batText, StringComparison.Ordinal))
            {
                _batText = s;
                _batPaint.Typeface = _semiBoldTypeface;
                _batPaint.TextSize = BAT_TEXT_SIZE;
                _batPaint.Style = SKPaintStyle.Fill;
                _batTextW = _batPaint.MeasureText(s);
                _batPaint.Style = SKPaintStyle.Stroke;
            }
            return BAT_ICON_W + BAT_NUB_W + BAT_GAP + _batTextW + BAT_END;
        }

        /// <summary>
        /// 画在 <paramref name="right"/> 左侧并右对齐。返回整块占用的宽度（含 BAT_END，不含 BAT_LEAD），
        /// 调用方据此把日期往左让位。返回 0 表示没有可画的东西。
        /// </summary>
        internal static float DrawBattery(SKCanvas canvas, float right, float centerY, byte alpha)
        {
            // 总开关 / 「电量 / 电源」内置项任一关掉就不画：
            // 总开关关掉时设置页里那一行也整行隐藏，岛上再挂着电量就对不上账了。
            if (!SystemAwareness.UserEnabled) return 0f;
            if (!SystemAwareness.IsCategoryEnabled("power")) return 0f;
            var maybe = CurrentDevice();
            if (maybe == null) return 0f;
            var dev = maybe.Value;

            float blockW = MeasureBatteryContent(dev);
            float textW = _batTextW;

            float textLeft = right - BAT_END - textW;
            float iconRight = textLeft - BAT_GAP;
            float iconLeft = iconRight - BAT_ICON_W - BAT_NUB_W;

            // 低电量警示红；充电中统一走绿色填充，扫一眼就知道在补电。
            bool low = dev.Percent <= 20 && !dev.Charging;
            SKColor ink = low ? new SKColor(255, 69, 58) : _currentTextColor;
            byte a = alpha;

            _batPaint.Color = ink.WithAlpha(a);
            _batPaint.Style = SKPaintStyle.Stroke;
            _batPaint.StrokeWidth = 1.3f;
            var body = new SKRect(iconLeft, centerY - BAT_ICON_H / 2f, iconLeft + BAT_ICON_W, centerY + BAT_ICON_H / 2f);
            canvas.DrawRoundRect(body, 3f, 3f, _batPaint);

            // 正极：贴在外形右侧中央
            _batFillPaint.Color = ink.WithAlpha(a);
            canvas.DrawRoundRect(new SKRect(body.Right + 0.6f, centerY - BAT_NUB_H / 2f,
                body.Right + 0.6f + BAT_NUB_W, centerY + BAT_NUB_H / 2f), 0.8f, 0.8f, _batFillPaint);

            // 内部电量条：按百分比填充，左右各留 1.8 内边距
            if (dev.Percent > 0)
            {
                float innerL = body.Left + 1.8f;
                float innerR = body.Right - 1.8f;
                float fillW = (innerR - innerL) * Math.Clamp(dev.Percent / 100f, 0f, 1f);
                if (fillW > 0.5f)
                {
                    _batFillPaint.Color = (dev.Charging ? new SKColor(74, 222, 128) : ink).WithAlpha(a);
                    canvas.DrawRoundRect(new SKRect(innerL, body.Top + 1.8f, innerL + fillW, body.Bottom - 1.8f),
                        1.2f, 1.2f, _batFillPaint);
                }
            }

            if (textW > 0f)
            {
                _batPaint.Typeface = _semiBoldTypeface;
                _batPaint.TextSize = BAT_TEXT_SIZE;
                _batPaint.Style = SKPaintStyle.Fill;
                DrawToneText(canvas, _batText, textLeft, centerY + 4.2f, _batPaint, a);
                _batPaint.Style = SKPaintStyle.Stroke;
            }

            return blockW;
        }
    }
}
