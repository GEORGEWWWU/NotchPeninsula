using System.Collections.Generic;
using System.Diagnostics;
using SkiaSharp;

namespace NotchPeninsula
{
    public static partial class Renderer
    {
        private const float TOAST_TEXT_MARGIN = 8f;

        private const float TOAST_FULL_MODE_RIGHT_RESERVE = 36f;

        // 四档字号的可调接口与默认值在 Renderer.ToastFont.cs；
        // 下面所有行高 / 块高都由那几个属性推导，运行时改字号无需重编译。

        // 头像与图标是两个尺寸档：头像大 5px，且圆角取自身的 50%（正方形头像 → 正圆）。
        private const float TOAST_ICON_SIZE = 28f;

        private const float TOAST_AVATAR_SIZE = TOAST_ICON_SIZE + 5f;

        private const float TOAST_ICON_RADIUS = 4f;

        // ── 右侧操作按钮（如「拒收」）──
        // 几何只在这里定义一份：绘制与 NotchWindow 的命中判定都走 GetToastActionRect。
        private const float TOAST_ACTION_W = 40f;
        private const float TOAST_ACTION_H = 22f;
        private const float TOAST_ACTION_RIGHT_PAD = 12f;
        private const float TOAST_ACTION_GAP = 8f;

        private const float ToastActionReserve = TOAST_ACTION_RIGHT_PAD + TOAST_ACTION_W + TOAST_ACTION_GAP;

        /// <summary>右侧操作按钮当前是否悬停（WndProc 写、渲染线程读）。</summary>
        public static volatile bool ToastActionHovered;

        /// <summary>右侧操作按钮的命中区（逻辑坐标，right = 岛体右缘）。</summary>
        public static SKRect GetToastActionRect(float right, float height)
        {
            float x2 = right - TOAST_ACTION_RIGHT_PAD;
            float x1 = x2 - TOAST_ACTION_W;
            float y2 = height / 2f + TOAST_ACTION_H / 2f;
            return new SKRect(x1, y2 - TOAST_ACTION_H, x2, y2);
        }

        public static float GetToastAutoWidth(ToastData? toast = null)
        {
            float maxTextW = IsToastFullMode
                ? Math.Max(_cachedToastTitleWidth, Math.Max(_cachedToastBodyWidth, _cachedToastAppNameWidth))
                : Math.Max(_cachedToastTitleWidth, _cachedToastBodyWidth);
            float w = maxTextW + 68f;
            if (IsToastFullMode) w += TOAST_FULL_MODE_RIGHT_RESERVE;
            if (IsToastCompactMode) w += Math.Max(COMPACT_RIGHT_WIDTH, _cachedToastCompactRightWidth);
            // 有操作按钮时给右侧让出整个按钮区，否则正文会压到按钮底下。
            if (!string.IsNullOrEmpty(toast?.ActionLabel)) w += ToastActionReserve;
            w += TOAST_TEXT_MARGIN;
            return Math.Min(Math.Max(TOAST_WIDTH, w), IslandWidthCap);
        }

        private static uint _lastToastId = 0;

        private static string _cachedToastSender = "";

        private static string _cachedToastBody = "";

        private static string _cachedToastAppName = "";

        private static readonly List<(string Text, SKTypeface Type, float X)> _cachedToastSenderRuns = new();

        private static readonly List<(string Text, SKTypeface Type, float X)> _cachedToastBodyRuns = new();

        private static readonly List<(string Text, SKTypeface Type, float X)> _cachedToastAppNameRuns = new();

        private static float _cachedToastTitleWidth = 0f;

        private static float _cachedToastBodyWidth = 0f;

        private static float _cachedToastAppNameWidth = 0f;

        private static float _cachedToastCompactRightWidth = 0f;

        /// <summary>头像取短边居中的正方形源区，避免非正方形头像被拉到圆形里变形。</summary>
        private static SKRect SquareSrcOf(SKBitmap bmp)
        {
            float side = Math.Min(bmp.Width, bmp.Height);
            float x = (bmp.Width - side) / 2f;
            float y = (bmp.Height - side) / 2f;
            return new SKRect(x, y, x + side, y + side);
        }

        /// <summary>预设图标：没带 icon / 头像的来源，按名字挑一张内置图（目前只有 QQ）。</summary>
        internal static SKBitmap? ResolvePresetIcon(ToastData toast)
        {
            if (toast.ProcessName.Contains("QQ", StringComparison.OrdinalIgnoreCase) ||
                toast.AppName.Contains("QQ", StringComparison.OrdinalIgnoreCase))
                return _qqIcon;

            return null;
        }

        internal static SKBitmap? ResolveToastVisual(ToastData toast, out bool isAvatar, bool includeDefaultApp = false)
        {
            var avatar = toast.Avatar;
            isAvatar = avatar != null;
            return avatar ?? toast.CustomIcon ?? ResolvePresetIcon(toast) ?? _defaultToastIcon
                ?? (includeDefaultApp ? _defaultAppIcon : null);
        }

        internal static void DrawSharedToastIcon(SKCanvas canvas, ToastData toast, SKRect rect, SKPaint paint)
        {
            if (toast.IconsReleased) return;
            var bitmap = ResolveToastVisual(toast, out bool isAvatar, includeDefaultApp: true);
            if (bitmap == null || bitmap.Handle == IntPtr.Zero) return;

            float radius = rect.Width * (isAvatar ? 0.5f : (float)TOAST_ICON_RADIUS / TOAST_ICON_SIZE);
            canvas.Save();
            try
            {
                using var clip = new SKRoundRect(rect, radius, radius);
                canvas.ClipRoundRect(clip, SKClipOperation.Intersect, true);
                if (isAvatar) canvas.DrawBitmap(bitmap, SquareSrcOf(bitmap), rect, paint);
                else canvas.DrawBitmap(bitmap, rect, paint);
            }
            finally { canvas.Restore(); }
        }

        private static void DrawToastLayer(SKCanvas canvas, ToastData toast, float left, float right, float currentHeight)
        {
            if (toast.Awareness != null)
            {
                AwBeginAwarenessFrame();
                if (toast.AwarenessBatch is { Count: > 0 })
                    DrawAwarenessBatch(canvas, toast.AwarenessBatch, left, right, currentHeight);
                else
                    DrawAwarenessLayer(canvas, toast.Awareness, left, right, currentHeight);
                return;
            }

            // 整帧用一份字号快照：改字号的那一帧也不会出现「行高按新值、字形按旧值」。
            float senderSize = ToastSenderSize;
            float bodySize = ToastBodySize;
            float appSize = ToastAppSize;
            float metaSize = ToastMetaSize;

            // 字号每帧显式落定：Toast 与媒体组件共用这几支画笔，
            // 不显式赋值就会沿用别处（如媒体歌词 14.5 / 12.5）留下的字号。
            _titlePaint.TextSize = senderSize;
            _bodyPaint.TextSize = bodySize;
            _compactTimePaint.TextSize = metaSize;
            _compactAppPaint.TextSize = metaSize;

            if (_lastToastId != toast.NotificationId)
            {
                _lastToastId = toast.NotificationId;
                _cachedToastSender = !string.IsNullOrEmpty(toast.Title) ? toast.Title : (!string.IsNullOrEmpty(toast.AppName) ? toast.AppName : "通知");
                _cachedToastBody = toast.Body ?? "";
                _cachedToastAppName = string.IsNullOrEmpty(toast.AppName) ? (string.IsNullOrEmpty(toast.ProcessName) ? "系统通知" : toast.ProcessName) : toast.AppName;

                // 只在接收到新消息时分配一次内存
                BuildTextRuns(_cachedToastSender, _titlePaint, _boldTypeface, _cachedToastSenderRuns, out _cachedToastTitleWidth);
                BuildTextRuns(_cachedToastBody, _bodyPaint, _normalTypeface, _cachedToastBodyRuns, out _cachedToastBodyWidth);
                // 应用名是「小字」档，量宽度时临时切到 appSize，量完复原
                _bodyPaint.TextSize = appSize;
                BuildTextRuns(_cachedToastAppName, _bodyPaint, _normalTypeface, _cachedToastAppNameRuns, out _cachedToastAppNameWidth);
                _bodyPaint.TextSize = bodySize;

                _cachedToastCompactRightWidth = Math.Max(
                    _compactTimePaint.MeasureText("现在"),
                    _compactAppPaint.MeasureText(string.IsNullOrEmpty(_cachedToastAppName) ? "通知" : _cachedToastAppName));
            }

            EnsureIconsLoaded();
            var targetIcon = ResolveToastVisual(toast, out bool isAvatar);
            // 头像：大 5px + 50% 圆角（正圆）；图标维持原尺寸与原圆角。
            float iconSize = isAvatar ? TOAST_AVATAR_SIZE : TOAST_ICON_SIZE;
            float iconRadius = isAvatar ? iconSize * 0.5f : TOAST_ICON_RADIUS;
            float toastIconX = left + 14f;
            float toastIconY = (currentHeight - iconSize) / 2f;
            var iconRect = new SKRect(toastIconX, toastIconY, toastIconX + iconSize, toastIconY + iconSize);

            // 直接绘制位图，逻辑极其精简
            if (targetIcon != null)
            {
                canvas.Save();
                _clipPath.Rewind();
                _clipPath.AddRoundRect(iconRect, iconRadius, iconRadius);
                canvas.ClipPath(_clipPath, SKClipOperation.Intersect, true);

                // 头像按短边居中裁成正方形再画，免得非正方形头像被拉变形。
                if (isAvatar) canvas.DrawBitmap(targetIcon, SquareSrcOf(targetIcon), iconRect, _highQualitySampling);
                else canvas.DrawBitmap(targetIcon, iconRect, _highQualitySampling);
                canvas.Restore();
            }
            else
            {
                var defaultAppIcon = GetDefaultAppIcon();
                if (defaultAppIcon != null)
                {
                    canvas.Save();
                    _clipPath.Rewind();
                    _clipPath.AddRoundRect(iconRect, 4, 4);
                    canvas.ClipPath(_clipPath, SKClipOperation.Intersect, true);
                    canvas.DrawBitmap(defaultAppIcon, iconRect, _highQualitySampling);
                    canvas.Restore();
                }
                else
                {
                    canvas.DrawRoundRect(iconRect, 4, 4, _fallbackIconPaint);
                }
            }

            bool hasAction = !string.IsNullOrEmpty(toast.ActionLabel);
            // 右侧「现在 / 应用名 / 操作按钮」的统一起点：有按钮时整块右栏都让到按钮左侧。
            float rightTextEdge = hasAction
                ? Math.Min(right - 16f, right - TOAST_ACTION_RIGHT_PAD - TOAST_ACTION_W - TOAST_ACTION_GAP)
                : right - 16f;

            float toastTextX = toastIconX + iconSize + 10f;
            float toastMaxTextRight = rightTextEdge;
            if (IsToastFullMode) toastMaxTextRight -= 36f; // 完整模式右上角需预留“现在”的空间

            float compactNowWidth = 0f, compactAppW = 0f, compactRightLeft = 0f;
            if (IsToastCompactMode)
            {
                compactNowWidth = _compactTimePaint.MeasureText("现在");
                string compactAppName0 = string.IsNullOrEmpty(_cachedToastAppName) ? "通知" : _cachedToastAppName;
                compactAppW = _compactAppPaint.MeasureText(compactAppName0);
                compactRightLeft = rightTextEdge - Math.Max(compactNowWidth, compactAppW);
            }

            // 应用名 → 标题用固定行距；标题 → 正文的行距随字号放大而增加，
            // 这样正文调大时不会被标题压住（算法见 Renderer.ToastFont.cs）。
            float baseSpacing = ToastBaseLineSpacing;
            float bodyGap = ToastBodyLineGap(senderSize, bodySize, appSize, IsToastFullMode, TOAST_HEIGHT);
            // 新增的行距不要全靠居中平分：留一部分给正文单独下移，符合「字大了往下让一点」的观感。
            float gapBias = (bodyGap - ToastBaseLineSpacing) * ToastLineGapBodyBias;

            // 三行文本参数（完整模式）或两行文本参数（缩略模式）
            float totalTextHeight, line1Y, line2Y, line3Y;
            if (IsToastFullMode)
            {
                totalTextHeight = (appSize + 0.5f) + senderSize + bodySize + baseSpacing + bodyGap;
                float toastTextY = (currentHeight - totalTextHeight) / 2f + gapBias;
                line1Y = toastTextY + appSize - 1.5f;                        // 应用名（小字灰度）
                line2Y = line1Y + appSize + 0.5f + baseSpacing;              // 发送者（粗体）
                line3Y = line2Y + senderSize + bodyGap;                      // 消息主体
            }
            else
            {
                totalTextHeight = senderSize + bodySize + bodyGap;
                float toastTextY = (currentHeight - totalTextHeight) / 2f + gapBias;
                line1Y = toastTextY + senderSize - 2f;
                line2Y = line1Y + senderSize + bodyGap;
                line3Y = 0f;
            }

            if (IsToastFullMode)
            {
                // 渲染应用名（小字），右上角同排悬浮“现在”
                // 应用名用【真裁切】收口（不再盖遮罩层）
                canvas.Save();
                canvas.ClipRect(new SKRect(0, 0, toastMaxTextRight, currentHeight), SKClipOperation.Intersect, true);
                _bodyPaint.TextSize = appSize;
                // 元素级明暗：整行按自己那一块底色的黑白走
                _bodyPaint.Color = ToneText(_cachedToastAppName, toastTextX, line1Y, _bodyPaint, 255, false);
                foreach (var run in _cachedToastAppNameRuns)
                {
                    _bodyPaint.Typeface = run.Type;
                    canvas.DrawText(run.Text, toastTextX + run.X, line1Y, _bodyPaint);
                }
                canvas.Restore();
                _bodyPaint.Typeface = _normalTypeface; // 重置

                // 「现在」跟正文同色但字号走小字档，量宽/绘制都按 metaSize
                _bodyPaint.TextSize = metaSize;
                float nowWidth = _bodyPaint.MeasureText("现在");
                DrawToneText(canvas, "现在", rightTextEdge - nowWidth, line1Y, _bodyPaint, 255);
                _bodyPaint.TextSize = bodySize; // 复原
            }

            // 发送者 / 正文同样用真裁切收口 —— 不再叠渐变或纯色层（那层在亚克力 / 低透明度下会露出来）
            float textClipRight = IsToastCompactMode ? compactRightLeft : toastMaxTextRight;
            canvas.Save();
            canvas.ClipRect(new SKRect(0, 0, textClipRight, currentHeight), SKClipOperation.Intersect, true);

            // 完整模式在第2行，缩略模式在第1行
            float senderY = IsToastFullMode ? line2Y : line1Y;
            _titlePaint.Color = ToneText(_cachedToastSender, toastTextX, senderY, _titlePaint, 255, false);
            foreach (var run in _cachedToastSenderRuns)
            {
                _titlePaint.Typeface = run.Type;
                canvas.DrawText(run.Text, toastTextX + run.X, senderY, _titlePaint);
            }
            _titlePaint.Typeface = _boldTypeface; // 重置

            // 渲染内容主体（缩略模式在第2行，完整模式在第3行）
            float bodyY = IsToastFullMode ? line3Y : line2Y;
            _bodyPaint.Color = ToneText(_cachedToastBody, toastTextX, bodyY, _bodyPaint, 255, false);
            foreach (var run in _cachedToastBodyRuns)
            {
                _bodyPaint.Typeface = run.Type;
                canvas.DrawText(run.Text, toastTextX + run.X, bodyY, _bodyPaint);
            }
            _bodyPaint.Typeface = _normalTypeface; // 重置

            canvas.Restore();   // 结束文字裁切

            if (IsToastCompactMode)
            {
                string compactAppName = string.IsNullOrEmpty(_cachedToastAppName) ? "通知" : _cachedToastAppName;
                DrawToneText(canvas, "现在", rightTextEdge - compactNowWidth, line1Y, _compactTimePaint, 255);
                DrawToneText(canvas, compactAppName, rightTextEdge - compactAppW, line2Y, _compactAppPaint, 255);
            }

            // 右侧操作按钮：「拒收」这类一次性动作。画在岛体右缘内侧，和文字裁切区完全分开。
            if (hasAction)
            {
                var actionRect = GetToastActionRect(right, currentHeight);
                var originalBg = _tagBgPaint.Color;
                _tagBgPaint.Color = ToneColor(actionRect, ToastActionHovered ? (byte)70 : (byte)28, sub: true);
                canvas.DrawRoundRect(actionRect, actionRect.Height / 2f, actionRect.Height / 2f, _tagBgPaint);
                _tagBgPaint.Color = originalBg;

                _tagTextPaint.Color = _currentTextColor;
                float aw = _tagTextPaint.MeasureText(toast.ActionLabel);
                DrawToneText(canvas, toast.ActionLabel, actionRect.MidX - aw / 2f,
                    actionRect.MidY + _tagTextPaint.TextSize * 0.35f, _tagTextPaint, 255);
                _tagTextPaint.Color = _currentTextColor;   // 与 ApplyThemeColors 的默认值一致
            }
        }

        // ═════════════════════════ 系统感知条 ═════════════════════════
        // 单行紧凑布局：图标 + 单行文案，或图标 + 进度条 + 百分比。
        // 纯展示，不参与命中测试；专用画笔避免污染 Toast / 媒体的共享画笔。

        /// <summary>感知条专用高度：单行内容，比普通 Toast 更扁；不随 TOAST_HEIGHT 设置变化。</summary>
        public const float AWARENESS_HEIGHT = 40f;

        private const float AW_ICON_BOX = 18f;      // 图标绘制区：24×24 图标等比缩进这个方框
        private const float AW_ICON_STROKE = 1.6f;  // 24 单位坐标系下的描边宽度
        // 岛体是胶囊形，端部半圆的半径 = AWARENESS_HEIGHT / 2 = 20。
        // 左右留白必须大于这个半径，否则图标 / 文案会压在弧线上，看着就是「贴边没留白」。
        private const float AW_ICON_LEFT = 30f;     // 左留白：20 的弧 + 10 的空气
        private const float AW_TEXT_GAP = 14f;      // 图标到内容的间距
        private const float AW_RIGHT_PAD = 32f;     // 右留白：同理，文案右端离弧线还有 12
        private const float AW_BAR_W = 92f;
        private const float AW_BAR_H = 5f;
        private const float AW_PCT_GAP = 10f;       // 进度条与百分比的间距
        private const float AW_TEXT_SIZE = 13f;
        private const float AW_BASELINE_DY = 4.5f;  // 单行文本基线相对垂直中心的偏移
        private const float AW_MIN_W = 186f;        // 宽度下限：扣掉 94 的固定占位后仍容得下短文案

        // 图标 path 取自 Lucide（ISC），与 morphicons 图标库同源：24×24 viewBox、stroke 2、round cap/join。
        // 形变过程由 AwMorph 运行时按 morphicons 算法现算，这里只给静态终点。

        // 音量四档：1=低（仅主体）2=中（+1 条声波）3=高（+2 条声波）。
        private const string AW_BODY =
            "M 11 4.702 a 0.705 0.705 0 0 0 -1.203 -0.498 L 6.413 7.587 A 1.4 1.4 0 0 1 5.416 8 H 3 a 1 1 0 0 0 -1 1 v 6 a 1 1 0 0 0 1 1 h 2.416 a 1.4 1.4 0 0 1 0.997 0.413 l 3.383 3.384 A 0.705 0.705 0 0 0 11 19.298 z";
        private const string AW_ARC1 = "M 16 9 a 5 5 0 0 1 0 6";
        private const string AW_ARC2 = "M 19.364 18.364 a 9 9 0 0 0 0 -12.728";

        private static readonly AwMorphIcon _awTier1Icon = new("vol1", AW_BODY);
        private static readonly AwMorphIcon _awTier2Icon = new("vol2", AW_BODY, AW_ARC1);
        private static readonly AwMorphIcon _awTier3Icon = new("vol3", AW_BODY, AW_ARC1, AW_ARC2);
        // volume-x：喇叭主体 + 两条交叉斜杠
        private static readonly AwMorphIcon _awMutedIcon = new("mute", AW_BODY, "m 22 9 -6 6", "m 16 9 6 6");
        // keyboard：外框 + 键位 + 空格线
        private static readonly AwMorphIcon _awKeyboardIcon = new("keyboard",
            "M 4 4 h 16 a 2 2 0 0 1 2 2 v 12 a 2 2 0 0 1 -2 2 H 4 a 2 2 0 0 1 -2 -2 V 6 a 2 2 0 0 1 2 -2 z",
            "M 6 8 h 0.01", "M 10 8 h 0.01", "M 14 8 h 0.01", "M 18 8 h 0.01",
            "M 8 12 h 0.01", "M 12 12 h 0.01", "M 16 12 h 0.01", "M 7 16 h 10");
        // usb：两圆点 + 主干 + 箭头与支线
        private static readonly AwMorphIcon _awUsbIcon = new("usb",
            "M 9 7 a 1 1 0 1 0 2 0 a 1 1 0 1 0 -2 0",
            "M 3 20 a 1 1 0 1 0 2 0 a 1 1 0 1 0 -2 0",
            "M 4.7 19.3 L 19 5",
            "m 21 3 -3 1 2 2 Z", "M 9.26 7.68 L 5 12 l 2 5", "m 10 14 5 2 3.5 -3.5", "m 18 12 1 -1 1 1 -1 1 Z");
        // wifi：圆点 + 三条弧
        private static readonly AwMorphIcon _awWifiIcon = new("wifi",
            "M 12 20 h 0.01",
            "M 2 8.82 a 15 15 0 0 1 20 0",
            "M 5 12.859 a 10 10 0 0 1 14 0",
            "M 8.5 16.429 a 5 5 0 0 1 7 0");
        // battery-charging：框体 + 正极 + 闪电
        private static readonly AwMorphIcon _awPowerIcon = new("power",
            "M 14.856 6 H 16 a 2 2 0 0 1 2 2 v 8 a 2 2 0 0 1 -2 2 h -2.935",
            "M 22 14 v -4",
            "M 5.14 18 H 4 a 2 2 0 0 1 -2 -2 V 8 a 2 2 0 0 1 2 -2 h 2.936",
            "m 11 7 -3 5 h 4 l -3 5");

        // 图标描边笔：静态图标与形变帧共用，颜色每帧按底色重设。
        private static readonly SKPaint _awIconPaint = new SKPaint
        {
            Style = SKPaintStyle.Stroke, StrokeWidth = AW_ICON_STROKE,
            StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round,
            IsAntialias = true, Color = SKColors.White
        };
        private static readonly SKPaint _awTextPaint = new SKPaint
        {
            IsAntialias = true, Color = SKColors.White, TextSize = AW_TEXT_SIZE
        };
        private static readonly SKPaint _awBarBgPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        private static readonly SKPaint _awBarPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };

        /// <summary>充电强调色：只替换图标与进度填充，其余元素仍按底色自动黑 / 白。</summary>
        private static readonly SKColor AW_CHARGE_GREEN = new SKColor(74, 222, 128);

        private static string AwarenessPrimaryText(SystemAwarenessEvent e) => e.Kind switch
        {
            SystemAwarenessKind.InputMethod => e.Detail,
            SystemAwarenessKind.Usb or SystemAwarenessKind.Wifi when !string.IsNullOrEmpty(e.Detail)
                => $"{e.Title} \"{e.Detail}\"",
            SystemAwarenessKind.DeviceLink when !string.IsNullOrEmpty(e.Detail)
                => $"{e.Title} · {e.Detail}",
            _ => e.Title
        };

        // 百分比按整数值缓存：稳定态每帧复用同一字符串，不再逐帧分配。
        private static int _awPctValue = int.MinValue;
        private static string _awPctText = "0%";

        private static string AwarenessPercent(SystemAwarenessEvent e)
        {
            int pct = (int)MathF.Round(Math.Clamp(e.Progress, 0f, 1f) * 100f);
            if (pct != _awPctValue)
            {
                _awPctValue = pct;
                _awPctText = $"{pct}%";
            }
            return _awPctText;
        }

        // 批内横排时每条之间的分隔线宽（视觉分组，不占文本可用宽）
        private const float AW_ITEM_DIVIDER = 1f;

        private static void DrawAwarenessLayer(SKCanvas canvas, SystemAwarenessEvent e, float left, float right, float currentHeight,
            bool first = true, bool last = true)
        {
            float cy = currentHeight / 2f;
            bool charging = e.Kind == SystemAwarenessKind.Power && e.Title.Contains("充电", StringComparison.Ordinal);

            // 图标：按脚下底色选黑 / 白，充电保留绿色强调；
            // 岛体尺寸动画停稳后，再用 morphicons spring 曲线播放一遍形变。
            // 横排时每一段都保留完整的左右留白 —— 否则中间条的文字会贴到图标和分隔线上。
            float iconLeft = left + AW_ICON_LEFT;
            SKColor iconColor = charging
                ? AW_CHARGE_GREEN
                : ToneColor(new SKRect(iconLeft, cy - AW_ICON_BOX / 2f,
                    iconLeft + AW_ICON_BOX, cy + AW_ICON_BOX / 2f), 255);
            DrawAwarenessIcon(canvas, e, iconColor, iconLeft + AW_ICON_BOX / 2f, cy,
                Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency);

            float contentX = iconLeft + AW_ICON_BOX + AW_TEXT_GAP;
            float contentRight = right - AW_RIGHT_PAD;
            _awTextPaint.Typeface = _semiBoldTypeface;
            _awTextPaint.TextSize = AW_TEXT_SIZE;
            float baseline = cy + AW_BASELINE_DY;

            if (e.Progress >= 0f)
            {
                // 有进度：进度条 + 右端百分比（音量 / 静音 / 电源）。
                string pct = AwarenessPercent(e);
                float pctW = _awTextPaint.MeasureText(pct);
                float barW = Math.Max(0f, Math.Min(AW_BAR_W, contentRight - pctW - AW_PCT_GAP - contentX));
                float barY = cy - AW_BAR_H / 2f;

                // 底槽与填充共用一次底色判定，两者黑白始终一致，不会出现「黑槽白条」。
                SKColor barInk = ToneColor(new SKRect(contentX, barY, contentX + barW, barY + AW_BAR_H), 255);
                _awBarBgPaint.Color = barInk.WithAlpha(52);
                canvas.DrawRoundRect(contentX, barY, barW, AW_BAR_H, AW_BAR_H / 2f, AW_BAR_H / 2f, _awBarBgPaint);

                float fillW = barW * Math.Clamp(e.Progress, 0f, 1f);
                if (fillW > 0.5f)
                {
                    _awBarPaint.Color = charging ? AW_CHARGE_GREEN : barInk;
                    canvas.DrawRoundRect(contentX, barY, fillW, AW_BAR_H, AW_BAR_H / 2f, AW_BAR_H / 2f, _awBarPaint);
                }
                // 百分比按自己脚下的底色选黑 / 白，浅色亚克力下自动变深字。
                DrawToneText(canvas, pct, contentRight - pctW, baseline, _awTextPaint, 255);
            }
            else
            {
                // 无进度：单行文案（输入法 / U 盘 / Wi-Fi），超长截断，按底色自动黑 / 白。
                // 可用宽度按「已扣掉左右留白」的内容区算，再窄也只截文字、不侵占留白。
                string text = FitAwarenessText(AwarenessPrimaryText(e), _awTextPaint,
                    Math.Max(0f, contentRight - contentX));
                DrawToneText(canvas, text, contentX, baseline, _awTextPaint, 255);
            }
        }

        // ── 图标形变：morphicons 运行时 any→any，spring 曲线，岛体停稳后播放一遍 ──
        // snappy 是 morphicons 的默认预设：k=420、c=30 → ζ≈0.732，欠阻尼、带轻微回弹。
        // 阻尼振荡用到的四个量全部预算好，运行时只剩 Exp / Cos / Sin 三次三角函数。
        private static readonly double AW_WN = Math.Sqrt(420.0);
        private static readonly double AW_ZETA = 30.0 / (2.0 * Math.Sqrt(420.0));
        private static readonly double AW_DECAY = AW_ZETA * AW_WN;
        private static readonly double AW_WD = AW_WN * Math.Sqrt(1.0 - AW_ZETA * AW_ZETA);

        /// <summary>形变路径：每帧 Rewind 复用，不逐帧分配。</summary>
        private static readonly SKPath _awMorphPath = new();

        /// <summary>一条感知条上某个事件的形变状态。横排时多条各自独立，互不打断。</summary>
        private sealed class AwAnimSlot
        {
            // 用「事件内容」而不是对象引用做键：万一上层每帧重建事件对象，
            // 槽位也不会被反复丢弃（那会让形变永远停在起点帧，UI 表现就是「一直是上一个图标」）。
            public SystemAwarenessKind Kind;
            public int Tier;
            public long TriggeredAt;

            public AwMorphIcon From = null!;
            public bool Started;
            public double CreatedSec;
            public double StartSec;
            public long Frame;
        }

        private static readonly List<AwAnimSlot> _awSlots = new();
        private static long _awFrameSeq;

        // 等岛体尺寸弹簧停稳只是观感，不能当硬闸门：它一旦一直为真，形变就永远不开始。
        // 所以给两道兜底——等不到就强制起播，起播后再慢也必须在 AW_MORPH_MAX 内落定。
        private const double AW_START_WAIT_MAX = 0.15;
        private const double AW_MORPH_MAX = 0.6;

        /// <summary>上一次真正画出来的图标：下一次形变就从它出发（any→any 的起点）。</summary>
        private static AwMorphIcon? _awShownIcon;

        /// <summary>
        /// 每帧开头清掉过期槽位（换事件 / 岛已收起）。
        /// 保留「上一帧」的槽位：清理发生在绘制之前，把上一帧的也删掉的话，
        /// 每个事件每帧都会重建槽位、形变永远停在起点帧 —— UI 表现就是「一直是上一个图标」。
        /// </summary>
        private static void AwBeginAwarenessFrame()
        {
            _awFrameSeq++;
            for (int i = _awSlots.Count - 1; i >= 0; i--)
                if (_awSlots[i].Frame < _awFrameSeq - 1) _awSlots.RemoveAt(i);
        }

        private static AwAnimSlot AwSlotFor(SystemAwarenessEvent e, AwMorphIcon target, double nowSec)
        {
            foreach (var slot in _awSlots)
            {
                if (slot.Kind != e.Kind || slot.Tier != e.VolumeTier || slot.TriggeredAt != e.TriggeredAt) continue;
                slot.Frame = _awFrameSeq;
                return slot;
            }

            var created = new AwAnimSlot
            {
                Kind = e.Kind,
                Tier = e.VolumeTier,
                TriggeredAt = e.TriggeredAt,
                // 首次上岛没有「上一次的图标」，就从目标自身出发（等同直接画静止形态）。
                From = _awShownIcon ?? target,
                CreatedSec = nowSec,
                Frame = _awFrameSeq
            };
            _awSlots.Add(created);
            Logger.Debug($"[感知图标] {created.From.Name} → {target.Name}（{e.Kind} tier={e.VolumeTier}）");
            return created;
        }

        /// <summary>morphicons snappy 弹簧进度：从静止起步，t 为已过秒数。</summary>
        private static float AwSpringProgress(double seconds)
        {
            // 性能档：形变瞬时到位，直接落终点（图标仍是目标形态，不丢内容）。
            if (!AnimationProfile.AnimationsEnabled) return 1f;
            double x = 1.0 - Math.Exp(-AW_DECAY * seconds)
                * (Math.Cos(AW_WD * seconds) + (AW_DECAY / AW_WD) * Math.Sin(AW_WD * seconds));
            return (float)Math.Clamp(x, 0.0, 1.0);
        }

        /// <summary>事件图标的静止形态（= 形变终点）。</summary>
        private static AwMorphIcon AwarenessStaticIcon(SystemAwarenessEvent e) => e.Kind switch
        {
            SystemAwarenessKind.Volume or SystemAwarenessKind.Muted => TierIcon(Math.Clamp(e.VolumeTier, 0, 3)),
            SystemAwarenessKind.InputMethod => _awKeyboardIcon,
            SystemAwarenessKind.Usb or SystemAwarenessKind.DeviceLink => _awUsbIcon,
            SystemAwarenessKind.Wifi => _awWifiIcon,
            _ => _awPowerIcon
        };

        /// <summary>画图标：形变中走运行时 any→any 形变，其余情况直接画静止形态。</summary>
        private static void DrawAwarenessIcon(SKCanvas canvas, SystemAwarenessEvent e, SKColor color,
            float cx, float cy, double nowSec)
        {
            float scale = AW_ICON_BOX / 24f;
            AwMorphIcon target = AwarenessStaticIcon(e);
            var slot = AwSlotFor(e, target, nowSec);

            // 等岛体尺寸动画停稳再起播（观感），但最多等 AW_START_WAIT_MAX。
            if (!slot.Started)
            {
                if (!NotchWindow.IslandResizeAnimating || nowSec - slot.CreatedSec >= AW_START_WAIT_MAX)
                {
                    slot.Started = true;
                    slot.StartSec = nowSec;
                }
            }

            bool animate = AnimationProfile.AnimationsEnabled && !ReferenceEquals(slot.From, target);
            float t = 0f;
            if (animate && slot.Started) t = AwSpringProgress(nowSec - slot.StartSec);
            // 兜底：弹簧再怎么算，也不能让图标停在起点形态上（那等于「跨类型一直是上一个图标」）。
            if (animate && nowSec - slot.CreatedSec >= AW_MORPH_MAX) t = 1f;
            if (!animate || t >= 0.9995f)
            {
                _awShownIcon = target;
                DrawIconStatic(canvas, target, color, cx, cy, scale);
                return;
            }

            // 中心按 t 在「起点图标」与「目标图标」的包围盒中点之间移动，
            // 与 morphicons 把每个形状各自居中再叠合的做法一致。
            AwMorph.BuildPath(_awMorphPath, AwMorph.Plan(slot.From, target), t);
            _awIconPaint.Color = color;
            canvas.Save();
            canvas.Translate(
                cx - (slot.From.MidX + (target.MidX - slot.From.MidX) * t) * scale,
                cy - (slot.From.MidY + (target.MidY - slot.From.MidY) * t) * scale);
            canvas.Scale(scale);
            canvas.DrawPath(_awMorphPath, _awIconPaint);
            canvas.Restore();
        }

        private static AwMorphIcon TierIcon(int tier) => tier switch
        {
            1 => _awTier1Icon,
            2 => _awTier2Icon,
            3 => _awTier3Icon,
            _ => _awMutedIcon
        };

        /// <summary>静止形态：整图标只做一次画布变换，逐子路径描边。</summary>
        private static void DrawIconStatic(SKCanvas canvas, AwMorphIcon icon, SKColor color,
            float cx, float cy, float scale)
        {
            _awIconPaint.Color = color;
            canvas.Save();
            canvas.Translate(cx - icon.MidX * scale, cy - icon.MidY * scale);
            canvas.Scale(scale);
            foreach (var part in icon.Parts) canvas.DrawPath(part, _awIconPaint);
            canvas.Restore();
        }

        // 截断结果缓存：稳定态下每帧二分测量纯属浪费，文本与可用宽都没变就复用上次结果。
        private static string _awFitText = "";
        private static float _awFitWidth = float.NaN;
        private static string _awFitResult = "";

        /// <summary>
        /// 按可用宽截断文案，超长补省略号；结果按「文本 + 可用宽」缓存。
        /// 感知条字号与字重固定，所以画笔本身不必进缓存键。
        /// </summary>
        private static string FitAwarenessText(string text, SKPaint paint, float maxWidth)
        {
            if (maxWidth == _awFitWidth && string.Equals(text, _awFitText, StringComparison.Ordinal))
                return _awFitResult;

            string result;
            if (maxWidth <= 0f)
            {
                result = "";
            }
            else if (paint.MeasureText(text) <= maxWidth)
            {
                result = text;
            }
            else
            {
                const string ellipsis = "…";
                float ellipsisW = paint.MeasureText(ellipsis);
                int lo = 0, hi = text.Length;
                while (lo < hi)
                {
                    int mid = (lo + hi + 1) / 2;
                    if (paint.MeasureText(text[..mid]) + ellipsisW <= maxWidth) lo = mid;
                    else hi = mid - 1;
                }
                result = text[..lo] + ellipsis;
            }

            _awFitText = text;
            _awFitWidth = maxWidth;
            _awFitResult = result;
            return result;
        }

        /// <summary>感知条宽度口径：图标 + 内容 + 左右留白，与 DrawAwarenessLayer 的布局一致。</summary>
        public static float GetAwarenessWidth(SystemAwarenessEvent e)
        {
            _awTextPaint.Typeface = _semiBoldTypeface;
            _awTextPaint.TextSize = AW_TEXT_SIZE;
            float contentW;
            if (e.Progress >= 0f)
            {
                contentW = AW_BAR_W + AW_PCT_GAP + _awTextPaint.MeasureText(AwarenessPercent(e));
            }
            else
            {
                contentW = _awTextPaint.MeasureText(AwarenessPrimaryText(e));
            }
            float w = AW_ICON_LEFT + AW_ICON_BOX + AW_TEXT_GAP + contentW + AW_RIGHT_PAD;
            return Math.Min(Math.Max(AW_MIN_W, w), IslandWidthCap);
        }

        /// <summary>整批感知条的宽度：逐条按单条口径累加并夹到岛宽上限，与 NotchWindow 的分批预算一致。</summary>
        public static float GetAwarenessToastWidth(ToastData toast)
        {
            if (toast.AwarenessBatch is { Count: > 0 } batch)
            {
                float total = 0f;
                foreach (var e in batch) total += GetAwarenessWidth(e);
                return Math.Min(total, IslandWidthCap);
            }
            return toast.Awareness != null ? GetAwarenessWidth(toast.Awareness) : AW_MIN_W;
        }

        /// <summary>把一批感知事件横排成一条：按各自单条宽度比例分配区段，逐格绘制。</summary>
        private static void DrawAwarenessBatch(SKCanvas canvas, List<SystemAwarenessEvent> batch,
            float left, float right, float currentHeight)
        {
            if (batch.Count == 0) return;
            if (batch.Count == 1)
            {
                DrawAwarenessLayer(canvas, batch[0], left, right, currentHeight);
                return;
            }

            float total = left;
            var weights = new float[batch.Count];
            float sum = 0f;
            for (int i = 0; i < batch.Count; i++)
            {
                weights[i] = Math.Max(AW_MIN_W, GetAwarenessWidth(batch[i]));
                sum += weights[i];
            }
            float span = right - left;

            for (int i = 0; i < batch.Count; i++)
            {
                float segLeft = i == 0 ? left : left + span * (sum > 0 ? Accum(weights, i) / sum : 0f);
                float segRight = i == batch.Count - 1
                    ? right
                    : left + span * (sum > 0 ? Accum(weights, i + 1) / sum : 0f);

                DrawAwarenessLayer(canvas, batch[i], segLeft, segRight, currentHeight,
                    first: i == 0, last: i == batch.Count - 1);

                // 中间条之间画一道淡分隔线
                if (i < batch.Count - 1)
                {
                    float x = (segRight - AW_ITEM_DIVIDER / 2f);
                    var ink = ToneColor(new SKRect(x, 6f, x + AW_ITEM_DIVIDER, currentHeight - 12f), 255);
                    _awBarBgPaint.Color = ink.WithAlpha(40);
                    canvas.DrawRect(x, 9f, AW_ITEM_DIVIDER, currentHeight - 18f, _awBarBgPaint);
                }
            }
        }

        private static float Accum(float[] weights, int count)
        {
            float s = 0f;
            for (int i = 0; i < count; i++) s += weights[i];
            return s;
        }

    }
}
