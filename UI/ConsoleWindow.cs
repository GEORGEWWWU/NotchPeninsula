using System.Diagnostics;
using System.Drawing.Imaging;
using System.IO;
using System.Runtime.InteropServices;
using SkiaSharp;
using NotchPeninsula.Plugins;

namespace NotchPeninsula
{
    public partial class ConsoleWindow
    {
        private static ConsoleWindow? _instance;

        // 建窗时是否压掉 WS_VISIBLE：要播品牌分镜时先藏，等覆盖层首帧画好再现身。
        private static bool SuppressShowOnCreate;

        private readonly IntPtr _hwnd;

        /// <summary>
        /// 设置中心窗口的句柄：没开、已隐藏、或最小化时返回 <see cref="IntPtr.Zero"/>。
        /// 检查更新弹窗用它做「相对设置窗居中」—— 只按屏幕居中会让弹窗落得比设置窗低一截（用户实测）。
        /// </summary>
        internal static IntPtr LiveHwnd
        {
            get
            {
                var win = _instance;
                if (win == null || win._hwnd == IntPtr.Zero) return IntPtr.Zero;
                return Win32.IsWindowVisible(win._hwnd) && !Win32.IsIconic(win._hwnd)
                    ? win._hwnd : IntPtr.Zero;
            }
        }

        /// <summary>
        /// 后台线程请求重绘的唯一入口：只 PostMessage，不直接碰渲染 / GDI（同 WM_ASYNC_RERENDER 的铁律）。
        /// 窗口没开、已销毁、或消息队列没建好时静默跳过。
        /// </summary>
        internal static void RequestRepaint()
        {
            var win = _instance;
            if (win == null || win._hwnd == IntPtr.Zero) return;
            Win32.PostMessage(win._hwnd, WM_ASYNC_RERENDER, IntPtr.Zero, IntPtr.Zero);
        }

        private static readonly Win32.WndProc _staticWndProc = StaticWndProc;
        private static bool _classRegistered = false;

        private const int DefaultWidth = 1008;

        private float WIDTH => _scaledWidth / _dpiScale;
        private float HEIGHT => _scaledHeight / _dpiScale;

        private const int TITLE_BAR_HEIGHT = 36;
        private const float TitleBarCenterY = TITLE_BAR_HEIGHT / 2f;
        private const float TitleBarIconSize = 16f;

        // ---- 内容区横向边界（窗口右侧那一列）----
        // 想各挪十几像素得改上百处）。
        private float CONTENT_L => SidebarWidth + 4f;          // 卡片左边界（与侧栏之间留一点缝）
        private float CONTENT_TEXT_X => CONTENT_L + 16f;     // 卡片内文字左缩进（= CONTENT_L + 16）
        private const float CONTENT_RM = 12f;               // 内容区右边和底边的统一外边距
        private float ContentBottom => HEIGHT - CONTENT_RM;
        private const float CONTENT_TEXT_RM = 28f;     // 卡片内文字右缩进（距窗口右边）

        //   DeleteObject → DeleteDC
        // 也要先于 hBitmap 释放。
        private IntPtr _memDc = IntPtr.Zero;
        private IntPtr _hBitmap = IntPtr.Zero;
        private IntPtr _oldBitmap = IntPtr.Zero;
        private IntPtr _pBits = IntPtr.Zero;
        private SKSurface? _renderSurface;

        private readonly object _renderLock = new object();

        // 插件中心行内按钮（渲染与鼠标命中必须使用同一组坐标）

        private const float DISPLAY_ROW_H = 33f;

        private const float DISPLAY_ITEM_H = 30f;

        private const float DISPLAY_FIRST_ROW_Y = 36f;
        private const int DISPLAY_MAX_ROWS = 10;
        private const float DISPLAY_CARD_Y = CARD_TOP_Y;

        // 「显示内容」列表卡片撑满右栏到底边（下沿只留一点白）。
        // 以前按真实行数收短，条数少时右栏下方会空出一大块，和左边卡片不齐。
        private float DISPLAY_CARD_H
        {
            get
            {
                float full = ContentBottom - (TITLE_BAR_HEIGHT + DISPLAY_CARD_Y) - 6f;
                return Math.Max(0f, full);
            }
        }
        private float DisplayListScrollbarX => WIDTH - CONTENT_RM - 7f;
        private float DisplayPageScrollbarX => WIDTH - CONTENT_RM - 3f;

        // ---- 页签 8：实况窗管理（侧边栏「显示设置」下面一项）----
        private const float LW_INTRO_CARD_H = 62f;
        private const float LW_MEDIA_CARD_H = 76f;
        private const float LW_CARD_HEADER_H = 34f;
        private const float LW_ROW_H = 40f;

        private static float LiveWindowMediaCardTop => TITLE_BAR_HEIGHT + CARD_TOP_Y + LW_INTRO_CARD_H + CARD_GAP;

        private static float LiveWindowPluginCardTop => TITLE_BAR_HEIGHT + CARD_TOP_Y;

        private static float LiveWindowPluginRowTop => LiveWindowPluginCardTop + LW_CARD_HEADER_H;
        private int _liveWindowScroll;
        private const float LiveWindowCardBottomPadding = 10f;
        private int LiveWindowVisibleRows
            => Math.Max(0, (int)((ContentBottom - LiveWindowPluginRowTop - LiveWindowCardBottomPadding) / LW_ROW_H));

        private float GetLiveWindowCardBottom(int visibleRows)
            => visibleRows >= LiveWindowVisibleRows ? ContentBottom
                : LiveWindowPluginRowTop + Math.Max(1, visibleRows) * LW_ROW_H + LiveWindowCardBottomPadding;

        private float DISPLAY_ITEM_L => RightColumnLeft + 6f;

        private const int DISPLAY_WHEEL_STEP_ROWS = 3;

        // ---- 卡片纵向间距：全设置窗唯一来源 ----
        // 新增卡片一律写「上一张卡底 + CARD_GAP」，不要再摊数字。
        // （之前 10 / 12 / 14 三种间距混用，卡片疏密不齐，视觉上像随手摆的。）
        private const float CARD_GAP = 10f;

        private const float CARD_TOP_Y = 12f;      // 每页首张卡的顶部偏移

        private const float TOGGLE_CARD_H = 62f;   // 单行开关卡（DrawToggleCard / 字体卡）高度

        // 媒体页首卡是双行（媒体控制 + 使用实况窗展示媒体）：多出来的一行高度。
        // 媒体页后续卡片全部按 CARD_GAP 往下推，这里只写一次，避免几处硬编码跟着漂。
        // 50 而不是 38：首行有副标题，行距太小两行会挤在一起（实测 38 时副标题贴着下一行标题）。
        private const float MEDIA_LIVE_ROW_DY = 50f;

        private const float STYLE_CARD_Y = CARD_TOP_Y;

        private const float STYLE_CARD_H = 118f;   // = 选项高 90 + 上下内边距各 14

        private const float STYLE_OPT_Y = STYLE_CARD_Y + 14f;

        private const float STYLE_OPT_W = 150f;

        private const float STYLE_OPT_H = 90f;

        // 两选项框整组在卡内水平居中。
        private const float STYLE_GROUP_W = STYLE_OPT_W * 2f + CARD_GAP;

        private float STYLE_OPT_X => CONTENT_L + ((LeftColumnRight - CONTENT_L) - STYLE_GROUP_W) / 2f;   // 227

        private const float ROW_H = 38f;

        private const float ROW_LABEL_DY = 25f;

        private const float SEG_H = 30f;

        private const float DISPLAY_OPTIONS_CARD_Y = STYLE_CARD_Y + STYLE_CARD_H + CARD_GAP;
        private const float DISPLAY_OPTIONS_EXTRA_PAD = 5f;
        private const float MONITOR_ROW_Y = DISPLAY_OPTIONS_CARD_Y + DISPLAY_OPTIONS_EXTRA_PAD;

        private const float MONITOR_DD_W = 160f;

        private const float MONITOR_DD_H = 32f;

        private const float MODE_ROW_Y = MONITOR_ROW_Y + 44f;

        // 显示页控件右缘：与卡片文字同一右缩进（WIDTH - CONTENT_TEXT_RM）。
        // 之前用 WIDTH - CONTENT_RM（顶着卡片边线），比开关 / 列表箭头凸出一截，整行看起来偏右。
        private float DISPLAY_CTRL_RIGHT => LeftColumnRight - 16f;

        private const float MODE_DD_W = MONITOR_DD_W;
        private const float MODE_DD_H = MONITOR_DD_H;

        private const float SCENE_ROW_Y = MODE_ROW_Y + 44f;

        private float SCENE_SEG_W => MathF.Min(240f, DISPLAY_CTRL_RIGHT - CONTENT_TEXT_X - 100f);

        private const float SCENE_DD_H = 32f;                                   // 和其它下拉框统一高度

        private float SCENE_SEG_X => DISPLAY_CTRL_RIGHT - SCENE_SEG_W;     // 332

        private const float TOGGLE_ROW_Y = SCENE_ROW_Y + 33f;

        private const float DISPLAY_PAGE_WHEEL_STEP = 48f;

        private const int DISPLAY_WHEEL_CARRY_STEPS = 2;

        private int _displayWheelCarry;

        private bool ScrollDisplayPage(float pageMax, float px)
        {
            if (pageMax <= 0f) return false;
            float target = Math.Clamp(_displayPageScroll - px, 0f, pageMax);
            if (Math.Abs(target - _displayPageScroll) <= 0.5f) return false;
            _displayPageScroll = target;
            return true;
        }

        private static int Sign(int v) => v > 0 ? 1 : v < 0 ? -1 : 0;

        private float DISPLAY_ITEM_R => WIDTH - CONTENT_RM;

        private const float DISPLAY_MOVE_PAD_R = 12f;   // 排序箭头槽右缩进：让箭头图形右缘落在 DISPLAY_CTRL_RIGHT（572）

        private float DISPLAY_MOVE_DOWN_X => DISPLAY_ITEM_R - DISPLAY_MOVE_PAD_R - SORT_TRI_W;          // 562（槽 562..580）

        private float DISPLAY_MOVE_UP_X => DISPLAY_MOVE_DOWN_X - SORT_TRI_W - 8f;                      // 536（槽 536..554）

        /// <summary>长按拖动把手：在上下箭头左边再让一格（槽 510..528），与箭头同宽、同高。</summary>
        private float DISPLAY_DRAG_X => DISPLAY_MOVE_UP_X - SORT_TRI_W - 8f;                           // 510

        /// <summary>长按多久才进入拖动（毫秒）。短按只当作普通点击，不会误触排序。</summary>
        private const int DISPLAY_DRAG_HOLD_MS = 180;

        private static readonly IntPtr DISPLAY_DRAG_TIMER_ID = new IntPtr(0x4E44); // "ND"

        private const float SORT_TRI_W = 18f;             // 上下箭头槽的点击宽度（箭头本身只占槽中心 11×8）

        // 动画一拍的间隔。15 而不是 16：系统默认 tick 是 15.625ms，16ms 会被向上取整成 2 个 tick
        // （≈31ms → 32FPS）；15 落在 1 个 tick 内，动画期间抬了 timeBeginPeriod 就是 ~15ms。
        private const int ANIM_TICK_MS = 15;
        // 分镜期节拍：严格 60Hz，用 Stopwatch 的小数毫秒绝对时间表排帧（16.666…ms）。
        // 以前是固定 16ms = 62.5fps，和 60Hz 刷新对不齐，每 24 帧左右就多一帧被 DWM 丢掉 ——
        // 匀速运动里隔一会儿顿一下。整窗只画一层深色底 + 几个字，60fps 的单核占用是可接受的。
        private const double INTRO_TICK_HZ = 60.0;

        private const float DISPLAY_HOVER_EASE = 0.35f;   // 每拍向目标靠拢的比例（指数缓出）

        // 动画帧消息：后台节拍线程 Post，UI 线程处理（**不再用 SetTimer / WM_TIMER 驱动动画**）。
        private const int WM_ANIM_TICK = 0x8000 + 0x53;

        private static readonly IntPtr SCROLLBAR_TIMER_ID = new IntPtr(0x4E52); // "NR"

        private const int SCROLLBAR_HOLD_MS = 800;    // 停手后保持满不透明度的时长
        private const int SCROLLBAR_FADE_MS = 260;    // 随后淡出的时长
        private const int SCROLLBAR_TICK_MS = 60;     // 淡出一拍的间隔

        // ---- 侧边栏页签：几何 + 滑动动画 ----

        // 页签列不再是一张固定表：用不到的页签整行收起，后面的整体上移，把高度还给侧栏。
        private const float SIDEBAR_TAB_TOP = 10f;    // 第一个页签相对标题栏的偏移
        private const float SIDEBAR_TAB_STEP = 38f;   // 页签行距（行高 36 + 2）

        private const float TAB_ROW_H = 36f;          // 页签行高

        private const float SidebarButtonInset = 10f;
        private const float SidebarIconCenterX = 30f;

        // 折叠途中两端插值（不再按布尔二选一）：左缘 10 ⇄ 12、右缘 SidebarWidth−6 ⇄ 左缘+36。
        private float TabButtonLeft => SidebarExpandedTabLeft
            + (SidebarCollapsedTabLeft - SidebarExpandedTabLeft) * SidebarCollapseT;
        private float TabButtonRight => SidebarCollapsedTabLeft + TAB_ROW_H
            + ((SidebarWidth - 6f) - (SidebarCollapsedTabLeft + TAB_ROW_H)) * (1f - SidebarCollapseT);

        private const float TAB_BAR_DY = 8f;          // 蓝色竖条相对行首的上下内缩（竖条高 = 36 - 2×8）

        private static float TAB_SLIDE_MS => AnimationProfile.Duration(200f);      // 选中块滑动的时长（太长就不跟手）

        private const float TAB_SLIDE_STRETCH = 10f;  // 蓝条滑动途中两端各外扩的像素（中点最强、两端归零）→ 拉丝感

        /// <summary>
        /// 静默模式是否算「在用」：正处在静默模式里，或者开过「切换静默模式」快捷键
        /// （后者在普通模式下也用得上，页面得留着让他能改键 / 关掉）。
        /// </summary>
        private static bool UsesSilentMode => Renderer.SilentActive || SilentHotkey.IsEnabled;

        /// <summary>页签是否出现在侧栏。实况窗管理和静默模式设置按使用情况显示。</summary>
        private static bool IsSidebarTabVisible(int tab) => tab switch
        {
            8 => LiveWindowHost.UsesLiveWindows,
            9 => UsesSilentMode,
            _ => tab >= 0 && tab < SidebarLabels.Length
        };

        private bool _sidebarLiveWindowTabShown;

        /// <summary>上一帧侧栏是否画了「静默模式设置」那一行：静默状态一变就得重画侧栏。</summary>
        private static bool _sidebarSilentTabShown;

        /// <summary>页签行首（相对标题栏）。不可见页签不占位，它后面的整体上移一行。</summary>
        private static float TabRowY(int index)
        {
            float top = SIDEBAR_TAB_TOP;
            foreach (int tab in SidebarOrder)
            {
                if (!IsSidebarTabVisible(tab)) continue;
                if (tab == index) return top;
                top += SIDEBAR_TAB_STEP;
            }
            return SIDEBAR_TAB_TOP;   // 收起的页签正常不会被问到，给个安全值
        }

        /// <summary>侧边栏命中（画布 DIP 坐标）。绘制 / 悬停 / 光标三处都走它，别再各写一遍区间。</summary>
        private int HitSidebarTab(int x, int y)
        {
            if (x < TabButtonLeft || x > TabButtonRight) return -1;
            float top = TITLE_BAR_HEIGHT + SIDEBAR_TAB_TOP;
            foreach (int tab in SidebarOrder)
            {
                if (!IsSidebarTabVisible(tab)) continue;
                if (y >= top && y <= top + TAB_ROW_H) return tab;
                top += SIDEBAR_TAB_STEP;
            }
            return -1;
        }

        /// <summary>当前页签被收起时（退出静默模式、实况窗全部关掉）落到一个还存在的页上。</summary>
        private void EnsureSelectedTabVisible()
        {
            if (IsSidebarTabVisible(_selectedTab)) return;
            // 静默模式 → 显示设置（模式在那儿切）；实况窗 → 媒体设置（开关在那儿）。
            SwitchTab(_selectedTab == 9 ? 1 : 2);
        }

        private long _scrollBarShownAt;

        private bool _scrollBarTimerOn;

        private void NotifyScrolled()
        {
            _scrollBarShownAt = Environment.TickCount64;
            if (_hwnd == IntPtr.Zero || _scrollBarTimerOn) return;
            if (Win32.SetTimer(_hwnd, SCROLLBAR_TIMER_ID, SCROLLBAR_TICK_MS, IntPtr.Zero) != IntPtr.Zero)
                _scrollBarTimerOn = true;
        }

        private float ScrollBarAlpha()
        {
            if (_scrollBarShownAt == 0) return 0f;
            long since = Environment.TickCount64 - _scrollBarShownAt;
            if (since <= SCROLLBAR_HOLD_MS) return 1f;
            return Math.Max(0f, 1f - (since - SCROLLBAR_HOLD_MS) / (float)SCROLLBAR_FADE_MS);
        }

        private bool TickScrollBarFade()
        {
            bool showing = ScrollBarAlpha() > 0f;
            if (showing) Render();
            return showing;
        }

        // 通用设置页卡片顺序（提示音并入通知卡之后）：

        private const float CARD_PAD_RIGHT = CONTENT_TEXT_RM;   // 卡片内右对齐控件的基准（与文字右边界同源）

        //   · 行 1「系统消息通知」行首 156 = 首卡 + 两张单行开关卡（各带一个 CARD_GAP）
        //   · 分隔线放在每一对行之间（行带 2026-10-24 由 62 压到 54，整卡收 38）

        private const float TOPMOST_CARD_Y = CARD_TOP_Y + TOGGLE_CARD_H + CARD_GAP;          // 84 灵动岛置顶

        private const float TOAST_ROW1_Y = CARD_TOP_Y;     // 12（首卡之下两张单行开关卡各带一个 CARD_GAP）

        private const float TOAST_CAPTURE_ROW_Y = TOAST_ROW1_Y + 54f;   // 通知获取方式：数据库 / 轮询
        private const float TOAST_CAPTURE_ROW_H = 58f;
        private const float TOAST_CAPTURE_SEG_W = 150f;
        private const float TOAST_CAPTURE_SEG_H = 28f;
        private float ToastCaptureSegX => WIDTH - CONTENT_TEXT_RM - TOAST_CAPTURE_SEG_W;
        private float ToastCaptureSegY => TITLE_BAR_HEIGHT + TOAST_CAPTURE_ROW_Y + 7f;

        private const float TOAST_ROW2_Y = TOAST_CAPTURE_ROW_Y + TOAST_CAPTURE_ROW_H;

        // 分隔线以下两行（消息通知内容 / 消息提示音）的内容整体下移：
        // 贴着分隔线显得顶对齐（上隙 ~11px、下隙 ~18px）。只动文本与右侧控件，
        // 分隔线 / 卡片 / 行距骨架不动；命中矩形引用同一常量，与绘制天然同步。
        private const float SEP_ROW_CONTENT_DY = 4f;

        private const float TOAST_SEP_Y = TOAST_ROW2_Y + 4f;

        // 行内纵向锚点（全页唯一真源，第五次返工后定稿）
        //  ── 返工史（前四轮都错在「拿什么当对齐参照」）
        // 错：框内文字在框里本身偏下，把行外标签也拖下去了。
        // 错：26 是两行行（标题+副标题）的标题基线，

        private const float ROW_ANCHOR_Y = 30f;

        private const float TEXT_INK_MID_OFFSET = 5.5f;

        private const float ROW_SUB_OFFSET = 20f;

        private const float ROW_TEXT_BASELINE_SINGLE = ROW_ANCHOR_Y + TEXT_INK_MID_OFFSET;   // = 35.5

        private const float ROW_TEXT_BASELINE = ROW_ANCHOR_Y + TEXT_INK_MID_OFFSET - ROW_SUB_OFFSET / 2f;   // = 25.5

        private const float ROW_DROPDOWN_TOP = 14f;

        // ---- 下拉框内文排版：绘制与「框要多宽才不截断」共用同一组量 ----
        // 左内边距（文字起点离框左沿）
        private const float DROPDOWN_TEXT_PAD_L = 12f;

        // 右侧箭头预留宽度（箭头本身 + 箭头与文字之间的空隙）
        private const float DROPDOWN_CHEVRON_AREA = 26f;

        // 文本右缘到「会被截断」之间至少留出的余量（量出来的只是步进宽，留点余量给抗锯齿）
        private const float DROPDOWN_TEXT_ROOM = 4f;

        // 量标签宽度专用画笔：字体字号与正文同源，但不借 _uiTextPaint ——
        // 那支画笔的 TextSize 会被分段控件临时改小，拿它量出来的就不是正文的宽度了。
        private static readonly SKPaint _dropdownMeasurePaint = new SKPaint
        {
            TextSize = UI_TEXT_SIZE,
            Typeface = SKTypeface.FromFamilyName(UI_TEXT_FONT)
        };

        private const float TOAST_ROW2_TITLE_Y = TOAST_ROW2_Y + ROW_TEXT_BASELINE + SEP_ROW_CONTENT_DY;

        private const float TOAST_ROW2_DESC_Y = TOAST_ROW2_TITLE_Y + ROW_SUB_OFFSET;

        private const float TOAST_MODE_ROW_Y = TOAST_ROW2_Y + ROW_DROPDOWN_TOP + SEP_ROW_CONTENT_DY;

        private const float TOAST_MODE_ROW_H = 32f;

        private const float TOAST_MODE_CTRL_W = 110f;

        private float TOAST_MODE_CTRL_X => WIDTH - CARD_PAD_RIGHT - TOAST_MODE_CTRL_W;

        private const float SOUND_ROW3_Y = TOAST_ROW2_Y + 54f;

        private const float SOUND_SEP_Y = SOUND_ROW3_Y + 4f;

        private const float TOGGLE_TRACK_H = 20f;

        private const float SOUND_TOGGLE_ROW_Y = SOUND_ROW3_Y + ROW_ANCHOR_Y - TOGGLE_TRACK_H / 2f + SEP_ROW_CONTENT_DY;

        private const float TOAST_TOGGLE_ROW_Y = TOAST_ROW1_Y + ROW_ANCHOR_Y - TOGGLE_TRACK_H / 2f;

        private const float SOUND_ROW_H = 32f;

        private const float SOUND_BOX_Y = SOUND_ROW3_Y + ROW_TEXT_BASELINE + ROW_SUB_OFFSET + SEP_ROW_CONTENT_DY + 9f;

        private const float TOAST_CARD_BOTTOM = SOUND_BOX_Y + SOUND_ROW_H + 10f;

        // 系统感知开关：通知卡下方的独立附加卡（右列），与左列 MSP / 字体卡同节奏。
        private const float AWARENESS_CARD_Y = TOAST_CARD_BOTTOM + CARD_GAP;

        private const float SOUND_BTN_H = 26f;

        private const float SOUND_BTN_Y = SOUND_BOX_Y + (SOUND_ROW_H - SOUND_BTN_H) / 2f;

        private const float SOUND_BTN_GAP = 6f;

        private const float SOUND_BTN_W = 46f;

        private float SOUND_RESET_X => WIDTH - CARD_PAD_RIGHT - SOUND_BTN_W;

        private float SOUND_PREVIEW_X => SOUND_RESET_X - SOUND_BTN_GAP - SOUND_BTN_W;

        private float SOUND_CTRL_X => RightColumnText;

        // 来源框（提示音来源 / 应用）吃掉「音量框左侧」剩下的整段宽度：用户定稿 ——
        // Telegram 这种长名字要整段显示出来，不再固定 135 宽截成「Telegr…」。
        private float SOUND_CTRL_W => MathF.Max(96f, SOUND_VOL_X - 12f - SOUND_CTRL_X);

        // 音量框宽度：按「最宽档位标签」实测算出来，不再手调数字。
        // 58 时「100%」被截成「10…」；上一版「中心不动」补到 72 仍然差一点 ——
        // 13.5px 微软雅黑下「100%」本身就有 35.8px，加 12 左边距 + 26 箭头预留已经要 73.8。
        // 现在 字号 / 字体（UI_TEXT_FONT、UI_TEXT_SIZE）或档位表（VolumeOptions）一变，
        // 这个框就跟着重新量，不用再回来补数字。
        private static readonly float SOUND_VOL_W = MeasureVolumeBoxWidth();

        // 音量框靠右贴住「试听」按钮（左留 12），把整行右侧收紧；左侧剩下的宽度全给来源框。
        private float SOUND_VOL_X => SOUND_PREVIEW_X - 12f - SOUND_VOL_W;

        private static float MeasureVolumeBoxWidth()
        {
            float widest = 0f;
            foreach (int percent in ToastSoundConfig.VolumeOptions)
                widest = MathF.Max(widest, _dropdownMeasurePaint.MeasureText($"{percent}%"));
            return MathF.Ceiling(DROPDOWN_TEXT_PAD_L + widest + DROPDOWN_CHEVRON_AREA + DROPDOWN_TEXT_ROOM);
        }

        // MSP 接入（实验性）：通知卡之后，与本页同一节奏（卡高 62 + 间隙 10）。
        // 本页内容底边 = FONT_CARD_Y + 62，必须 ≤ HEIGHT - TITLE_BAR_HEIGHT（现 548 ≤ 628）。
        private const float MSP_CARD_Y = TOPMOST_CARD_Y + TOGGLE_CARD_H + CARD_GAP;

        // 标题后面的「实验性」小标签（目前只有 MSP 卡用）：位置跟着标题文字走，见 DrawInlineBadge
        private const float BADGE_H = 15f;

        private const float BADGE_PAD_X = 7f;

        private const float BADGE_RADIUS = 3f;

        private const float BADGE_GAP_X = 8f;

        // 「实验性」标签右边那枚外链图标（点击打开 MSP 接入 wiki）：
        // 位置跟着「MSP 接入」标题文字 + 标签宽度走，所以抽成一处，绘制与命中同源。
        private const string MspCardTitle = "MSP 接入";
        private const string MspBadgeText = "实验性";
        private const float MSP_WIKI_ICON = 15f;
        private const float MSP_WIKI_GAP = 8f;

        private float MspRowInkMidY => TITLE_BAR_HEIGHT + MSP_CARD_Y + ROW_TEXT_BASELINE - TEXT_INK_MID_OFFSET;

        private SKRect MspWikiIconRect()
        {
            // 命中区比图标本身大一圈，好点
            const float pad = 3f;
            float left = CONTENT_TEXT_X + _uiTextPaint.MeasureText(MspCardTitle) + BADGE_GAP_X
                + _badgeTextPaint.MeasureText(MspBadgeText) + BADGE_PAD_X * 2f + MSP_WIKI_GAP;
            float cy = MspRowInkMidY;
            return SKRect.Create(left, cy - MSP_WIKI_ICON / 2f - pad,
                MSP_WIKI_ICON + pad * 2f, MSP_WIKI_ICON + pad * 2f);
        }

        private const float FONT_CARD_Y = MSP_CARD_Y + TOGGLE_CARD_H + CARD_GAP;

        // 动画选项卡：字体卡下方，左列最后一张。三档分段（完整 / 默认 / 性能），只管开场分镜。
        private const float ANIM_CARD_Y = FONT_CARD_Y + TOGGLE_CARD_H + CARD_GAP;
        private const float ANIM_SEG_W = 240f;   // 三格各 80px：完整 / 默认 / 性能
        private const float ANIM_SEG_H = 30f;
        private float AnimSegX => LeftColumnRight - 16f - ANIM_SEG_W;
        private static readonly string[] AnimLevelLabels = ["完整", "默认", "性能"];

        // 提权自启：内嵌在「开机自启」卡标题行的一枚圆形单选（开关左侧），仅管理员运行时可见。
        private const float ELEVATED_RADIO_D = 13f;      // 圆点直径
        private const float ELEVATED_RADIO_GAP = 8f;     // 圆点到文字
        private const string ElevatedRadioLabel = "管理员提权";
        private const float ELEVATED_LABEL_W = 62f;      // 标签估算宽（命中用，绘制按实测）
        // 开关在 cardRight-16-42；单选放在它左边 14px 处。
        private float ElevatedRadioCx => LeftColumnRight - 16f - 42f - 14f - ELEVATED_RADIO_D / 2f;
        private float ElevatedRadioCy => TITLE_BAR_HEIGHT + CARD_TOP_Y + ROW_ANCHOR_Y;

        private const float FONT_BTN_H = 26f;          // 按钮高度

        private const float FONT_BTN_Y = FONT_CARD_Y + ROW_ANCHOR_Y - FONT_BTN_H / 2f;

        private const float FONT_RESET_W = 56f;        // [重置] 按钮宽度

        private const float FONT_PICK_W = 78f;         // [选择字体] 按钮宽度

        private float FONT_RESET_X => LeftColumnRight - 16f - FONT_RESET_W;

        private float FONT_PICK_X => FONT_RESET_X - 10 - FONT_PICK_W;

        // 交互设置页卡片（大卡与单行开关卡混排，间距同一来源）：

        private const float AUTOHIDE_CARD_Y = CARD_TOP_Y;

        private const float AUTOHIDE_CARD_H = 248f;   // 总开关 + 三行模式 + 两条内分隔线

        private const float MEDIA_EXP_CARD_Y = CARD_TOP_Y;   // 12

        private const float APP_LAUNCH_CARD_Y = MEDIA_EXP_CARD_Y + TOGGLE_CARD_H + CARD_GAP;   // 84

        private const float PASS_CARD_Y = AUTOHIDE_CARD_Y + AUTOHIDE_CARD_H + CARD_GAP;        // 270
        // 穿透卡只有一行（标题 + 副标题），62 会多出一截空底 —— 收成 56，
        // 底边正好和右栏最后一张「静默模式」卡（246 + 80 = 326）齐平。
        private const float PASS_CARD_H = 56f;
        private const float PASS_ROW_DY = 0f;

        private const float ISLAND_HOTKEY_CARD_Y = APP_LAUNCH_CARD_Y + TOGGLE_CARD_H + CARD_GAP;     // 156

        private const float ISLAND_HOTKEY_CARD_H = HOTKEY_HEAD_H + HOTKEY_ROW_H;                     // 80

        // 「切换静默模式」快捷键：紧贴「唤出灵动岛」卡，结构与它同源（标题 + 开关 + 一行键位框）。
        // 246 + 80 + 36（标题栏）= 362，窗口高 692 —— 下面留白很长，但两栏底边是齐的。
        private const float SILENT_HOTKEY_CARD_Y = ISLAND_HOTKEY_CARD_Y + ISLAND_HOTKEY_CARD_H + CARD_GAP;  // 246

        private const float SILENT_HOTKEY_CARD_H = HOTKEY_HEAD_H + HOTKEY_ROW_H;                     // 80

        // ---- 卡片高度：由卡内内容决定 ----
        // 卡高 = 最后一行内容的下沿 + CARD_BOTTOM_PAD。左右两栏各排各的，不再拿对面那一列的
        // 高度当自己的高度（旧版媒体页左卡被拉到和右卡一样高，底下空出一大块）。
        private const float CARD_BOTTOM_PAD = 10f;

        // 文字行的下沿比基线再低一点：字形最低点大约落在基线下方 3~4 DIP。
        private const float TEXT_INK_BOTTOM = 4f;

        // 媒体设置页卡片顺序（合并后）：

        private const float MediaCardTop = TITLE_BAR_HEIGHT + CARD_TOP_Y;
        private const float MediaRowStart = CARD_TOP_Y + 4f;
        private const float PlatformBoxY = MediaCardTop + 18f;
        private const float PlatformMenuY = PlatformBoxY + 34f;
        private float PlatformBoxX => WIDTH - 140f;
        private float LeftColumnRight => (CONTENT_L + WIDTH - CONTENT_RM - CARD_GAP) / 2f;
        private float RightColumnLeft => LeftColumnRight + CARD_GAP;
        private float RightColumnText => RightColumnLeft + 16f;
        // 媒体设置页右栏首卡：标题基线 / 副标题基线都按「选项框顶 + 偏移」算，
        // 与左栏开关行（标题基线 = 开关中心 −6、副标题 +20）严格同一条水平线。
        private const float MEDIA_BOX_LABEL_DY = 11.5f;    // 框顶 → 标题基线（左栏 row1 77.5 = 框顶 66 + 11.5）
        private const float MEDIA_BOX_SUB_DY = 31.5f;      // 框顶 → 副标题基线（= 标题 +20）

        // 左栏首卡：媒体控制 + 使用实况窗展示媒体（两行开关，第二行带副标题）
        private const float MediaTopLeftRow2Y = MediaRowStart + MEDIA_LIVE_ROW_DY;
        private float MediaTopLeftCardH =>
            MediaTopLeftRow2Y + ROW_TEXT_BASELINE + ROW_SUB_OFFSET + TEXT_INK_BOTTOM + CARD_BOTTOM_PAD;
        // 右栏首卡：目标媒体平台 + 匹配方式（两行下拉，按第二行选项框的下沿算）
        private float MediaTopRightCardH =>
            (MATCH_ROW_Y - MediaCardTop) + MATCH_BOX_H + CARD_BOTTOM_PAD;

        // 第二排两张卡各自紧跟自己那一列的首卡，中间只留一个 CARD_GAP。
        // ⚠️ 首卡高度统一取两栏较大值（用户要求）：以前左右各按自己的内容算高，
        //    底边差 7.5px，一眼就能看出没对齐。内容仍然各自靠上排，多出来的只是底部留白。
        private float MediaTopCardH => MathF.Max(MediaTopLeftCardH, MediaTopRightCardH);

        private float LYRIC_CARD_Y => MediaCardTop + MediaTopCardH + CARD_GAP;


        private const float MATCH_BOX_W = 110f;        // 两个选项框宽度

        private const float MATCH_BOX_H = 32f;

        private float MATCH_MODE_X => WIDTH - 260f;       // 左框：自动匹配 / 手动选择软件

        private float MATCH_APP_X => WIDTH - 140f;        // 右框：手动模式下的目标软件

        // 选项框顶 = 第 2 行锚点 −16（32 高的框上下各 16 → 框中心 = 左栏第二个开关中心 132）。
        // 原来是 +76（框中心 140），比左栏开关低 8px，两栏第二行看着不齐。
        private const float MATCH_ROW_Y = MediaCardTop + 68f;

        private const float MATCH_MENU_Y = MATCH_ROW_Y + MATCH_BOX_H + 2f;  // 下拉菜单顶部（= 选项框底 +2）

        private float MATCH_MENU_RIGHT => WIDTH - 30f;   // 软件菜单右边界

        private const float APP_MENU_W = 280f;         // 软件菜单宽度

        private float HOTKEY_CARD_Y => MediaCardTop + MediaTopCardH + CARD_GAP;

        private const float MediaLyricsTopInset = 12f;
        private const float MediaHotkeyHeadHeight = 40f;

        // 歌词卡：三行开关 + 一行延迟补偿，行距 34；内容顶端比卡顶低 21（= 33 − 顶部内缩 12）。
        private const float LYRIC_CARD_TOP_INSET = 33f;
        private const float LYRIC_TOGGLE1_DY = 33f;
        private const float LYRIC_TOGGLE2_DY = 67f;
        private const float LYRIC_TOGGLE3_DY = 101f;
        private const float LYRIC_DELAY_DY = 133f;
        private const float LYRIC_BTN_H = 24f;
        private float LyricCardContentTop => LYRIC_CARD_Y - LYRIC_CARD_TOP_INSET + MediaLyricsTopInset;

        // 内容到「延迟补偿」按钮行就结束了，卡高也到此为止（旧版借的是右边键位卡的 206）。
        private float LyricCardHeight =>
            (LYRIC_DELAY_DY + LYRIC_BTN_H - LYRIC_CARD_TOP_INSET + MediaLyricsTopInset) + CARD_BOTTOM_PAD;

        // 全局快捷键卡：头部（标题 + 副标题 + 开关）+ 每行一个键位框，按最后一行键位框的下沿算高。
        private float MediaHotkeyCardHeight =>
            MediaHotkeyHeadHeight + (MediaHotkeys.Count - 1) * HOTKEY_ROW_H + 4f + HOTKEY_BOX_H + CARD_BOTTOM_PAD;

        // ---- 死会话自动识别系统卡（媒体页左栏第三张，歌词卡下面） ----
        // 媒体页不做整页滚动，卡片高度必须固定；窗口最小时（896×560）这一张也能完整落在内容区内。
        private const float DSOUS_CARD_H = 112f;
        private const float DSOUS_BTN_W = 96f;
        private const float DSOUS_BTN_H = 26f;

        private float DSOUS_CARD_Y => LYRIC_CARD_Y + LyricCardHeight + CARD_GAP;

        private SKRect DSOUS_BTN_RECT => new(
            LeftColumnRight - 16f - DSOUS_BTN_W, DSOUS_CARD_Y + 14f,
            LeftColumnRight - 16f, DSOUS_CARD_Y + 14f + DSOUS_BTN_H);

        // 卡片头部留白：标题 + 副标题 + 总开关整体下移 4px，顶部留一点呼吸
        private const float HOTKEY_HEAD_H = 48f;

        private const float HOTKEY_ROW_H = 32f;

        private const float HOTKEY_BOX_W = 148f;

        private const float HOTKEY_BOX_H = 24f;

        private float HOTKEY_BOX_RIGHT => WIDTH - CONTENT_TEXT_RM;

        private float HOTKEY_BOX_X => HOTKEY_BOX_RIGHT - HOTKEY_BOX_W;

        private bool _minHovered = false;

        private bool _closeHovered = false;

        private static SKBitmap? _appIconBitmap;

        private static Icon? _appSysIcon;

        private static string _appTitleWithVersion = "NotchPeninsula";
        private static float _titleTextInkMidY;

        // 侧边栏与通用设置状态

        private int _selectedTab = 0;

        private int _hoveredTab = -1;

        private bool _isAutoStartEnabled;

        private bool _elevatedRadioHovered = false;   // 「管理员提权」单选（仅 Admin 可见）

        private bool _toggleHovered = false;

        private bool _toastToggleHovered = false;

        private bool _toastPermHovered = false;   // 「获取通知权限」黄标（跳系统通知隐私设置）
        private int _toastCaptureHovered = -1;    // 通知获取方式分段（0 数据库 / 1 轮询 / -1 无）

        private bool _awarenessToggleHovered = false;

        private bool _topmostToggleHovered = false;

        private bool _mspToggleHovered = false; // 「MSP 接入（实验性）」
        private bool _mspWikiHovered = false;   // 「实验性」标签右边的外链图标

        private bool _fontPickHovered = false;

        private bool _fontResetHovered = false;

        private int _animLevelHovered = -1;  // 动画档位分段（-1 = 无）

        private string _fontHint = ""; // 加载失败时在卡片副标题上直接提示，避免弹窗打断操作
        // 交互设置状态

        private bool _autoHideToggleHovered = false;

        private bool _focusHideToggleHovered = false; // 「当焦点离开时自动隐藏岛」——自动隐藏卡片的第二行

        private bool _pauseHideToggleHovered = false; // 「暂停播放后自动隐藏」——自动隐藏卡片的第三行

        private bool _fsHideToggleHovered = false;    // 「全屏自动隐藏」——自动隐藏卡片的第四行

        private bool _mediaExpToggleHovered = false;

        private bool _appLaunchToggleHovered = false;

        private bool _passToggleHovered = false;

        // 媒体设置状态

        private bool _mediaToggleHovered = false;

        private bool _mediaLiveToggleHovered = false;   // 「使用实况窗展示媒体」开关

        private int _liveWindowHoverRow = -1;   // 实况窗管理页：插件行悬停
        private bool _liveWindowMediaHovered = false;   // 实况窗管理页：媒体行悬停

        private bool _dropdownOpen = false;

        private bool _dropdownHovered = false;

        private int _hoveredDropdownIndex = -1;

        private int _selectedPlatformIndex = 0;

        private bool _matchModeDropdownOpen = false;

        private bool _matchModeDropdownHovered = false;

        private int _hoveredMatchModeIndex = -1;

        private bool _appDropdownOpen = false;

        private bool _appDropdownHovered = false;

        private int _hoveredAppIndex = -1;

        private string[] _appOptions = [];

        private static readonly string[] _matchModeOptions = ["自动匹配", "手动选择软件"];
        // 消息通知内容状态（缩略/完整）

        private bool _toastModeDropdownOpen = false;

        private bool _toastModeDropdownHovered = false;

        private int _hoveredToastModeIndex = -1;

        private int _selectedToastModeIndex = 0; // 0=缩略, 1=紧凑, 2=完整

        private static readonly string[] _toastModeOptions = ["缩略", "紧凑", "完整"];

        private float _savedToastW = -1f; // 切到完整模式前的用户消息宽度快照

        private float _savedToastH = -1f; // 切到完整模式前的用户消息高度快照

        private bool _toastSoundDropdownOpen = false;

        private bool _toastSoundDropdownHovered = false;

        private int _hoveredToastSoundIndex = -1;

        private int _dropdownScroll = 0;

        private const float DROPDOWN_ROW_H = 26f;

        // 下拉面板的上下内边距：第一行 / 最后一行不再贴着面板边缘。
        private const float DROPDOWN_PAD_Y = 4f;

        /// <summary>下拉面板总高度（含上下内边距）。</summary>
        private static float DropdownHeight(int rows) => rows * DROPDOWN_ROW_H + DROPDOWN_PAD_Y * 2f;

        /// <summary>
        /// y 命中的是面板里的第几行（面板顶端为 menuTop，可见 visibleRows 行，未命中返回 -1）。
        /// 绘制、悬停、点击三处共用这一份：内边距只在这里定义一次，不会三边对不上。
        /// </summary>
        private static int DropdownRowAt(float menuTop, int visibleRows, float y)
        {
            float inner = y - menuTop - DROPDOWN_PAD_Y;
            if (inner < 0f) return -1;
            int row = (int)(inner / DROPDOWN_ROW_H);
            return row >= 0 && row < visibleRows ? row : -1;
        }

        private void GetToastSoundMenuLayout(out float menuTop, out int visibleRows, out int maxFirstRow)
        {
            int total = ToastSoundConfig.OptionCount;
            menuTop = TITLE_BAR_HEIGHT + SOUND_BOX_Y + SOUND_ROW_H + 2f;
            int maxRows = Math.Max(1, (int)((ContentBottom - menuTop - DROPDOWN_PAD_Y * 2f) / DROPDOWN_ROW_H));
            visibleRows = Math.Min(total, maxRows);
            maxFirstRow = Math.Max(0, total - visibleRows);
        }

        private void GetVolumeMenuLayout(out float menuTop, out int visibleRows, out bool upward)
        {
            float boxTop = TITLE_BAR_HEIGHT + SOUND_BOX_Y;
            float above = boxTop - 2f - TITLE_BAR_HEIGHT - 12f;
            float below = ContentBottom - (boxTop + SOUND_ROW_H + 2f);
            int total = VolumeOptionLabels.Length;
            upward = above >= DropdownHeight(total) || above >= below;
            float space = upward ? above : below;
            int maxRows = Math.Max(1, (int)((space - DROPDOWN_PAD_Y * 2f) / DROPDOWN_ROW_H));
            visibleRows = Math.Min(total, maxRows);
            menuTop = upward ? boxTop - 2f - DropdownHeight(visibleRows) : boxTop + SOUND_ROW_H + 2f;
        }

        private void ScrollToastSoundMenuToSelected()
        {
            GetToastSoundMenuLayout(out _, out int visible, out int maxFirst);
            _dropdownScroll = maxFirst <= 0
                ? 0
                : Math.Clamp(ToastSoundConfig.SelectedIndex - visible / 2, 0, maxFirst);
        }

        private void SyncHoverFromCursor()
        {
            if (!Win32.GetCursorPos(out var pt) || !Win32.GetWindowRect(_hwnd, out var rect))
                return;
            OnMouseMove((int)((pt.x - rect.Left) / _dpiScale), (int)((pt.y - rect.Top) / _dpiScale), false);
        }

        private bool _soundVolumeDropdownOpen = false;

        private bool _soundVolumeDropdownHovered = false;

        private int _hoveredSoundVolumeIndex = -1;

        private bool _soundToggleHovered = false;

        private string _soundHint = "";

        private bool _soundResetHovered = false;

        private bool _soundPreviewHovered = false;

        private bool _lyricToggleHovered = false;

        private bool _transToggleHovered = false;

        private bool _scanToggleHovered = false;

        private bool _lyricMinusHovered = false;

        private bool _lyricPlusHovered = false;

        private bool _lyricResetHovered = false;

        // ---- 媒体设置页「死会话自动识别系统」卡片 ----

        private bool _dsousRefreshHovered = false;

        // ---- 媒体设置页「全局快捷键」卡片 ----

        private bool _hotkeyToggleHovered = false;

        private int _hoveredHotkeyRow = -1;

        private int _hotkeyRecordingIndex = -1;

        // 录制中「当前已按住的修饰键」（由 KeyboardCapture 投递，只影响框里的实时文案）。
        // 两个录制入口（媒体键位 / 唤出灵动岛）共用一份 —— 同时只可能有一个在录。
        private uint _captureLiveMods;

        private string _hotkeyHint = "";

        // ---- 交互设置页「唤出灵动岛」卡片（单键位） ----

        private bool _islandHotkeyToggleHovered = false;

        private bool _islandHotkeyHovered = false;

        private bool _islandHotkeyRecording = false;

        private string _islandHotkeyHint = "";

        // ---- 交互设置页「静默模式」卡片（单键位，与上面那张同源） ----

        private bool _silentHotkeyToggleHovered = false;

        private bool _silentHotkeyHovered = false;

        private bool _silentHotkeyRecording = false;

        private string _silentHotkeyHint = "";

        // 关于页交互状态

        private int _hoveredLinkIndex = -1;

        // 「导出诊断包」按钮：常驻在侧边栏左下角（页签最底一行到 388，下面整片空白）。
        // 绘制 / 悬停 / 点击三处共用这套几何。
        // 收起后的方形按钮沿原图标中心布置。
        private const float SidebarToolRowHeight = 28f;
        private const float CollapsedSidebarToolSize = 32f;
        // 折叠途中同样插值：宽度 96 ⇄ 32、x 10 ⇄ 14（图标中心 30）、高 28 ⇄ 32。
        private float EXPORT_BTN_X => SidebarButtonInset
            + (SidebarIconCenterX - CollapsedSidebarToolSize / 2f - SidebarButtonInset) * SidebarCollapseT;
        private float EXPORT_BTN_W => 96f + (CollapsedSidebarToolSize - 96f) * SidebarCollapseT;
        private float EXPORT_BTN_H => SidebarToolRowHeight + (CollapsedSidebarToolSize - SidebarToolRowHeight) * SidebarCollapseT;
        private float EXPORT_BTN_Y => HEIGHT - SidebarButtonInset - (SidebarToolRowHeight + EXPORT_BTN_H) / 2f;

        private bool _aboutExportHovered = false;
        private bool _aboutExporting = false;
        private string _aboutExportHint = "";

        // 「清理解包缓存」：与导出诊断包同宽，叠在它上面 —— 侧栏页签之下就这么点空地。
        // 单文件发布每次换 exe 都会在 %TEMP%\.net\<名>\ 下多解包一份，旧的从不回收，
        // 没有这个入口用户根本不知道那 1.4GB 是谁占的。
        private float CACHE_BTN_X => EXPORT_BTN_X;
        private float CACHE_BTN_W => EXPORT_BTN_W;
        private float CACHE_BTN_H => EXPORT_BTN_H;
        private float CACHE_BTN_Y => EXPORT_BTN_Y - SidebarToolRowHeight - 6f;

        // 后台清理线程只写这三个，UI 线程读来画（同 WM_ASYNC_RERENDER 那套铁律）
        private volatile bool _cacheCleanHovered = false;
        private volatile bool _cacheCleaning = false;
        private volatile bool _cacheCleanFailed = false;
        private volatile string _cacheCleanHint = "";

        // 显示设置
        // 「显示内容」列表的悬停行：-1 = 没悬停任何行。
        private int _hoveredDisplayRow = -1;

        private int _hoveredDisplayMoveUp = -1;

        private int _hoveredDisplayMoveDown = -1;

        /// <summary>悬停/按住的是哪一行的拖动把手（-1 = 没有）。</summary>
        private int _hoveredDisplayDrag = -1;

        /// <summary>长按把手后正在拖动的行；-1 = 没在拖。</summary>
        private int _displayDragRow = -1;

        /// <summary>已经按下把手、还在等长按判定的行；-1 = 没有。</summary>
        private int _displayDragPendingRow = -1;

        /// <summary>拖动中的插入目标行（只在跨行时重排，避免每个像素都写一次设置）。</summary>
        private int _displayDragTargetRow = -1;

        /// <summary>正在拖动的条目 key（重排按 key 找，避免滚动/重排后下标漂移）。</summary>
        private string? _displayDragKey;

        private bool _displayDragActive;

        private int _displayScroll = 0;

        private int _displayHoverRow = -1;

        private readonly float[] _displayHoverAnim = new float[24];

        // 动画节拍线程的状态：_animWant = 还有动画没跑完，表退出后置 null 好让下一次能重新拉起。
        private readonly object _animSync = new();

        private Thread? _animThread;

        private bool _animWant;

        // 侧边栏：选中块（背景方块 + 蓝色竖条）的滑动位置。

        private float _tabSlideFromY, _tabSlideToY;   // 行首坐标（相对标题栏）的起点 / 终点

        private float _tabSlideT = 1f;                // 0 → 1

        private long _tabSlideStarted;

        private int _tabSlideDst = -1;                // 已经为哪个页签起过滑

        /// <summary>
        /// 显示设置页（tab 1）的「显示内容」数据源：永远是常驻清单。
        /// 静默模式那份清单在独立的「静默模式设置」页（tab 9），两页各用各的。
        /// </summary>
        private static IReadOnlyList<PluginManager.DisplayItem> CurrentDisplayList
            => PluginManager.Instance.DisplayItems;

        private void GetDisplayListLayout(out int visibleRows, out int maxFirstRow)
        {
            // 可视行数按**卡片实际高度**算，而不是写死 MAX_ROWS ——
            // 卡片被限制在窗口剩余空间里，行数超出的部分交给列表内部滚动。
            // 卡片现在撑满右栏，可视行数就按卡片能放下多少算（不再被 MAX_ROWS 截到 10，
            // 否则下面明明还有空间、第 11 行以后却只能靠滚轮找）。
            int fitRows = Math.Max(1, (int)((DISPLAY_CARD_H - DISPLAY_FIRST_ROW_Y) / DISPLAY_ROW_H));
            int maxRows = fitRows;
            int total = CurrentDisplayList.Count;
            visibleRows = Math.Min(total, maxRows);
            maxFirstRow = Math.Max(0, total - visibleRows);
        }

        private float GetDisplayPageMaxScroll()
            => Math.Max(0f, TITLE_BAR_HEIGHT + DISPLAY_CARD_Y + DISPLAY_CARD_H - ContentBottom);

        private void GetPageScrollbarLayout(out float trackTop, out float trackH)
        {
            trackTop = TITLE_BAR_HEIGHT + 6f;
            trackH = ContentBottom - trackTop;
        }

        private void GetListScrollbarLayout(out float trackTop, out float trackH)
        {
            GetDisplayListLayout(out int visibleRows, out _);
            float contentCardY = TITLE_BAR_HEIGHT + DISPLAY_CARD_Y - _displayPageScroll;
            trackTop = contentCardY + DISPLAY_FIRST_ROW_Y - 4f;
            trackH = Math.Max(0f, visibleRows * DISPLAY_ROW_H - 4f);
        }

        private bool TryGetCursorClientPos(out int x, out int y)
        {
            x = 0; y = 0;
            if (!Win32.GetCursorPos(out var pt) || !Win32.GetWindowRect(_hwnd, out var rect))
                return false;
            x = (int)((pt.x - rect.Left) / _dpiScale);
            y = (int)((pt.y - rect.Top) / _dpiScale);
            return true;
        }

        private int _hoveredStyleIndex = -1;

        private float _displayPageScroll;

        private bool _wheelPriorityList;

        private bool _pageScrollbarHovered;

        private bool _listScrollbarHovered;

        private bool _displayModeDropdownHovered;
        private bool _displayModeDropdownOpen;
        private int _hoveredDisplayModeIndex = -1;

        // 静默模式设置页（tab 9）列表的悬停项：行本体 / ∧ / ∨
        private int _hoveredSilentRow = -1;

        private int _hoveredSilentMoveUp = -1;

        private int _hoveredSilentMoveDown = -1;

        // 静默模式设置页右上角「去切换」按钮（点了跳到显示设置去换模式）
        private bool _silentSwitchHovered;

        // 静默模式设置页「消息通知」卡（整卡可点，跳到通用设置）
        private bool _silentToastHovered;
        private bool _silentMediaHovered;   // 静默页「媒体」卡（媒体是否作为重要信息），整卡点击切换

        // 显示模式下拉框的标签：下标与 IslandDisplayMode 一一对应（0 待机 / 1 普通 / 2 静默）。
        private static readonly string[] DisplayModeLabels = ["待机模式", "普通模式", "静默模式"];

        // ---- 待机显示内容下拉（空白 + 内置项 + 插件按名称排序）----
        private bool _sceneDropdownOpen;

        private bool _sceneDropdownHovered;

        private int _hoveredSceneIndex = -1;

        private int _sceneScroll;

        private SceneChoice[] _sceneChoices = [];

        private string[] _sceneOptionLabels = [];

        private bool[] _sceneBuiltinFlags = [];

        private sealed class SceneChoice
        {
            public string Key = "";
            public string Name = "";
            public bool IsBuiltin;
        }

        // 每次展开时现算：显示设置列表里的全部项目 → 空白置顶，内置项跟在后面，
        // 插件按名称排（内置保持显示列表里的顺序，跟下面的列表对得上）。
        private void BuildSceneChoices()
        {
            var builtins = new List<SceneChoice>();
            var plugins = new List<SceneChoice>();
            foreach (var item in PluginManager.Instance.DisplayItems)
            {
                var choice = new SceneChoice { Key = item.Key, Name = item.Name, IsBuiltin = item.IsBuiltin };
                if (item.IsBuiltin) builtins.Add(choice);
                else plugins.Add(choice);
            }

            plugins.Sort((a, b) => StringComparer.CurrentCultureIgnoreCase.Compare(a.Name, b.Name));

            var list = new List<SceneChoice>(builtins.Count + plugins.Count + 1)
            {
                new SceneChoice { Key = "", Name = "空白" }
            };
            list.AddRange(builtins);
            list.AddRange(plugins);
            _sceneChoices = list.ToArray();
            // 统一下拉面板只吃「文字 + 内置标记」这两份数组，避免渲染时再做映射。
            _sceneOptionLabels = list.Select(c => c.Name).ToArray();
            _sceneBuiltinFlags = list.Select(c => c.IsBuiltin).ToArray();
        }

        // 折叠态显示的名字：内置键 / 插件 Key 都要能翻回可读名字。
        private static string CurrentStandbySceneName()
        {
            string key = Renderer.StandbySceneKey;
            if (string.IsNullOrEmpty(key)) return "空白";
            foreach (var item in PluginManager.Instance.DisplayItems)
                if (string.Equals(item.Key, key, StringComparison.OrdinalIgnoreCase))
                    return item.Name;
            return key;
        }

        // 待机选中的第三方插件加载失败时，下拉框要说清楚是「插件坏了」还是「选了个不存在的东西」——
        // 只把 Key（DLL 文件名）原样印出来，用户只会以为下拉框坏了。
        private const string StandbySceneFailText = "加载失败";

        /// <summary>
        /// 待机选中的第三方插件是不是**加载失败**；失败时给出还能显示的名字（加载失败前缓存过的
        /// 显示名优先，退到 DLL 文件名），用来在下拉框里代替裸 Key。
        /// </summary>
        private static bool TryGetStandbySceneFailure(out string name)
        {
            name = "";
            string key = Renderer.StandbySceneKey;
            if (string.IsNullOrEmpty(key) || BuiltinWidgets.IsBuiltin(key)) return false;

            var entry = PluginManager.Instance.Find(key);
            // 被禁用的插件状态是 NotLoaded（不是 Failed），但同样一个组件都不会画 ——
            // Renderer.ResolveStandbyPluginId 已经把两种都当「不渲染」，这里却只认 Failed，
            // 结果禁用后下拉框只剩裸 DLL 文件名、没有「加载失败」提示（与那边注释自相矛盾）。
            if (entry == null || (entry.State != PluginState.Failed && entry.State != PluginState.NotLoaded)) return false;

            name = entry.FriendlyName;
            return true;
        }

        private void GetSceneMenuLayout(out float menuTop, out int visibleRows, out int maxFirstRow)
        {
            int total = _sceneChoices.Length;
            menuTop = TITLE_BAR_HEIGHT + SCENE_ROW_Y + (ROW_H - SCENE_DD_H) / 2f + SCENE_DD_H + 2f - _displayPageScroll;
            int maxRows = Math.Max(1, (int)((ContentBottom - menuTop - DROPDOWN_PAD_Y * 2f) / DROPDOWN_ROW_H));
            visibleRows = Math.Min(total, maxRows);
            maxFirstRow = Math.Max(0, total - visibleRows);
        }

        private void ScrollSceneMenuToSelected()
        {
            GetSceneMenuLayout(out _, out int visible, out int maxFirst);
            int idx = Array.FindIndex(_sceneChoices, c =>
                string.Equals(c.Key, Renderer.StandbySceneKey, StringComparison.OrdinalIgnoreCase));
            _sceneScroll = idx < 0 || maxFirst <= 0 ? 0 : Math.Clamp(idx - visible / 2, 0, maxFirst);
        }

        private void OpenSceneDropdown()
        {
            CloseAllDropdowns();
            BuildSceneChoices();
            ScrollSceneMenuToSelected();
            _sceneDropdownOpen = true;
            Render();
        }

        // 显示页下拉框的落点判定（与绘制坐标同源）。点击落在别的下拉框上时用来「切换」而不是只收起。
        private bool HitSceneDropdownBox(int x, int y)
        {
            float sy = TITLE_BAR_HEIGHT + SCENE_ROW_Y + (ROW_H - SCENE_DD_H) / 2f - _displayPageScroll;
            return x >= SCENE_SEG_X && x <= SCENE_SEG_X + SCENE_SEG_W
                && y >= sy && y <= sy + SCENE_DD_H;
        }

        private bool HitMonitorDropdownBox(int x, int y)
        {
            float mdY = TITLE_BAR_HEIGHT + MONITOR_ROW_Y + (ROW_H - MONITOR_DD_H) / 2f - _displayPageScroll;
            float mdX = DISPLAY_CTRL_RIGHT - MONITOR_DD_W;
            return x >= mdX && x <= DISPLAY_CTRL_RIGHT && y >= mdY && y <= mdY + MONITOR_DD_H;
        }

        private SKRect DisplayModeDropdownBox
        {
            get
            {
                float y = TITLE_BAR_HEIGHT + MODE_ROW_Y + (ROW_H - MODE_DD_H) / 2f - _displayPageScroll;
                return new SKRect(DISPLAY_CTRL_RIGHT - MODE_DD_W, y, DISPLAY_CTRL_RIGHT, y + MODE_DD_H);
            }
        }

        private int HitDisplayModeOption(int x, int y)
        {
            var box = DisplayModeDropdownBox;
            return x >= box.Left && x < box.Right
                ? DropdownRowAt(box.Bottom + 2f, DisplayModeLabels.Length, y)
                : -1;
        }

        // ---- 下拉切换：展开着 A 时点到 B 的框，收起 A 并展开 B ----
        // 只靠「点外部收起」那条分支会把这一下直接吃掉，表现为第二下点了没反应。
        private enum DropdownKind { None, ToastMode, ToastSound, Volume, Platform, MatchMode, App, Monitor, DisplayMode, Scene, Theme, Material, Opacity, RhythmColor, SpectrumColor }

        private DropdownKind HitDropdownTrigger(int x, int y)
        {
            if (_selectedTab == 0)
            {
                if (x >= TOAST_MODE_CTRL_X && x <= TOAST_MODE_CTRL_X + TOAST_MODE_CTRL_W
                    && y >= TITLE_BAR_HEIGHT + TOAST_MODE_ROW_Y
                    && y <= TITLE_BAR_HEIGHT + TOAST_MODE_ROW_Y + TOAST_MODE_ROW_H)
                    return DropdownKind.ToastMode;
                if (ToastSoundConfig.IsRowEnabled
                    && x >= SOUND_CTRL_X && x <= SOUND_CTRL_X + SOUND_CTRL_W
                    && y >= TITLE_BAR_HEIGHT + SOUND_BOX_Y
                    && y <= TITLE_BAR_HEIGHT + SOUND_BOX_Y + SOUND_ROW_H)
                    return DropdownKind.ToastSound;
                if (ToastSoundConfig.IsSourceReady
                    && x >= SOUND_VOL_X && x <= SOUND_VOL_X + SOUND_VOL_W
                    && y >= TITLE_BAR_HEIGHT + SOUND_BOX_Y
                    && y <= TITLE_BAR_HEIGHT + SOUND_BOX_Y + SOUND_ROW_H)
                    return DropdownKind.Volume;
            }
            else if (_selectedTab == 1)
            {
                if (HitMonitorDropdownBox(x, y)) return DropdownKind.Monitor;
                if (DisplayModeDropdownBox.Contains(x, y)) return DropdownKind.DisplayMode;
                // 待机显示内容下拉只在待机模式可点（普通 / 静默模式下是置灰状态）。
                if (Renderer.StandbyModeOnly && HitSceneDropdownBox(x, y)) return DropdownKind.Scene;
            }
            else if (_selectedTab == 2)
            {
                if (x >= PlatformBoxX && x <= PlatformBoxX + 110
                    && y >= PlatformBoxY && y <= PlatformBoxY + 32)
                    return DropdownKind.Platform;
                bool matchEnabled = MediaController.TargetPlatform == "other";
                if (matchEnabled
                    && x >= MATCH_MODE_X && x <= MATCH_MODE_X + MATCH_BOX_W
                    && y >= MATCH_ROW_Y && y <= MATCH_ROW_Y + MATCH_BOX_H)
                    return DropdownKind.MatchMode;
                if (matchEnabled && MediaController.IsManualSessionMatch
                    && x >= MATCH_APP_X && x <= MATCH_APP_X + MATCH_BOX_W
                    && y >= MATCH_ROW_Y && y <= MATCH_ROW_Y + MATCH_BOX_H)
                    return DropdownKind.App;
            }
            else if (_selectedTab == 5)
            {
                if (y < TITLE_BAR_HEIGHT || y >= ContentBottom) return DropdownKind.None;
                if (!Renderer.IslandGlassFamily && PersonalizeDropdownBox(DropdownKind.Theme).Contains(x, y))
                    return DropdownKind.Theme;
                if (!Renderer.MediaBackgroundNeedsAcrylic && PersonalizeDropdownBox(DropdownKind.Material).Contains(x, y))
                    return DropdownKind.Material;
                if (PersonalizeDropdownBox(DropdownKind.RhythmColor).Contains(x, y))
                    return DropdownKind.RhythmColor;
                if (ShowOpacityCard && PersonalizeDropdownBox(DropdownKind.Opacity).Contains(x, y))
                    return DropdownKind.Opacity;
                if (PersonalizeDropdownBox(DropdownKind.SpectrumColor).Contains(x, y))
                    return DropdownKind.SpectrumColor;
            }
            return DropdownKind.None;
        }

        private void OpenDropdown(DropdownKind kind)
        {
            switch (kind)
            {
                case DropdownKind.ToastMode: _toastModeDropdownOpen = true; break;
                case DropdownKind.ToastSound:
                    ToastSoundConfig.RefreshBuiltins();
                    ScrollToastSoundMenuToSelected();
                    _toastSoundDropdownOpen = true;
                    break;
                case DropdownKind.Volume: _soundVolumeDropdownOpen = true; break;
                case DropdownKind.Platform: _dropdownOpen = true; break;
                case DropdownKind.MatchMode: _matchModeDropdownOpen = true; break;
                case DropdownKind.App:
                    _appOptions = MediaController.Instance?.GetAvailableAppIds() ?? Array.Empty<string>();
                    _appDropdownOpen = true;
                    break;
                case DropdownKind.Theme:
                case DropdownKind.Material:
                case DropdownKind.RhythmColor:
                case DropdownKind.Opacity:
                case DropdownKind.SpectrumColor:
                    _personalizeDropdownOpen = kind;
                    break;
                case DropdownKind.Monitor: _monitorDropdownOpen = true; break;
                case DropdownKind.DisplayMode: _displayModeDropdownOpen = true; break;
                case DropdownKind.Scene:
                    BuildSceneChoices();
                    ScrollSceneMenuToSelected();
                    _sceneDropdownOpen = true;
                    break;
            }
        }

        /// <summary>收起当前下拉；若落点正好在另一个下拉的框上，顺手把它展开。</summary>
        private void CloseDropdownAndOpenHit(int x, int y, DropdownKind closing)
        {
            CloseAllDropdowns();
            DropdownKind hit = HitDropdownTrigger(x, y);
            if (hit != DropdownKind.None && hit != closing) OpenDropdown(hit);
            Render();
        }

        private bool _standbyToggleHovered;

        private bool _standbyRowHovered;   // 「双击空白切换待机模式」整行悬停：只用于显示右侧蓝字提示

        private bool _monitorDropdownOpen = false;

        private bool _monitorDropdownHovered = false;

        private int _hoveredMonitorDropdownIndex = -1;

        private bool _isHoveringDisabledArea = false;

        private static readonly IntPtr _hCursorHand = Win32.LoadCursor(IntPtr.Zero, Win32.IDC_HAND);

        private static string[] _monitorOptions = GetInitialMonitorOptions();

        private static string[] GetInitialMonitorOptions()
        {
            try
            {
                var screens = Screen.AllScreens;
                string[] opts = new string[screens.Length];
                for (int i = 0; i < screens.Length; i++)
                    opts[i] = screens[i].Primary ? $"显示器 {i + 1} (主)" : $"显示器 {i + 1}";
                return opts;
            }
            catch
            {
                return ["显示器 1 (主)"];
            }
        }
        // 个性化中心状态

        private int _hoveredMinusIndex = -1;

        private int _hoveredPlusIndex = -1;

        private int _hoveredResetIndex = -1;

        private float[] _customValues = new float[8];

        private static readonly float[] _defaultCustomValues = [125f, 29f, 250f, 35f, 260f, 55f, 1.0f, 12f];

        private readonly string[] _valStrCache = new string[8];

        private int _hoveredGlassParamIndex = -1;
        private int _hoveredGlassParamLevel = -1;
        private bool _hoveredGlassReset;
        // DPI 缩放相关

        private float _dpiScale = 1f;

        private int _scaledWidth;

        private int _scaledHeight;
        // 预设媒体平台数组

        private static readonly (string Id, string Name)[] _platforms = [
            ("other", "自动媒体"),
            ("browser", "浏览器媒体"),
            ("netease", "网易云音乐"),
            ("qqmusic", "QQ音乐"),
            ("kugou", "酷狗音乐"),
            ("spotify", "Spotify"),
            ("applemusic", "Apple Music"),
            ("echomusic", "Echo Music"),
            ("lxmusic", "LX Music")
        ];

        // 统一下拉面板只吃名字数组；与 _platforms 同序，选中下标直接复用。
        private static readonly string[] _platformNames = _platforms.Select(p => p.Name).ToArray();

        public static void Toggle()
        {
            // 建窗时先不给 WS_VISIBLE：构造函数末尾会画一帧设置界面，窗口一现身就先闪它。
            // 分镜要播时由这里先画好覆盖层首帧，再显式 ShowWindow。
            SuppressShowOnCreate = BrandIntro.Available;

            if (_instance == null)
            {
                _instance = new ConsoleWindow();
                SuppressShowOnCreate = false;
                // 构造函数用 WS_VISIBLE 建窗、末尾还会画一帧设置界面，窗口会先亮一下。
                // 立刻藏起来，等分镜首帧进了缓冲区再现身 —— 开头就不会先闪设置界面。
                Win32.ShowWindow(_instance._hwnd, Win32.SW_HIDE);
                _instance.StartIntroOverlay(withOnboarding: false);
                // 通知访问权限未开：把提示塞进首帧，与设置界面一起现身
                _instance.UpdateNotificationPermissionNotice(forceShow: true);
                _instance.Render();
                Win32.ShowWindow(_instance._hwnd, Win32.SW_RESTORE);
                Win32.SetForegroundWindow(_instance._hwnd);
                return;
            }
            else
            {
                _instance._isAutoStartEnabled = NotchWindow.IsAutoStartEnabled();
                _instance._elevatedRadioHovered = false;
                // 上次关窗到现在显示器可能拔插过：开窗就把列表与越界下标重新对齐，
                // 免得设置页显示「未知」或指向一块已经不存在的屏。
                _instance.RefreshMonitorOptions(retry: false);
                // 先把分镜首帧画进缓冲区再让窗口现身：否则会先闪一下设置界面，
                // 而且首帧要读字体，窗口会白亮一两秒。
                _instance.StartIntroOverlay(withOnboarding: false);
                _instance.UpdateNotificationPermissionNotice(forceShow: true);
                _instance.Render();   // 性能档不播分镜时也要先有一帧内容再现身
                // 窗口标题当成标题栏文字画在左上角。
                Win32.ShowWindow(_instance._hwnd, Win32.SW_RESTORE);
                _instance.ShowBackdrop();
                Win32.SetForegroundWindow(_instance._hwnd);
                _instance.ReapplyBackdropMaterial();
            }
        }

        /// <summary>
        /// 首次安装：打开设置窗口并在窗口内播放「品牌分镜 → 新手引导」。
        /// 全程不另开窗口，分镜播完自动接力进引导；引导走完 / 跳过即回到正常设置界面。
        /// </summary>
        public static void ShowOnboarding()
        {
            SuppressShowOnCreate = BrandIntro.Available;
            if (_instance == null) _instance = new ConsoleWindow();
            SuppressShowOnCreate = false;

            // 与 Toggle 同序：先藏起来 → 画好分镜首帧（含字体预热）→ 再现身。
            Win32.ShowWindow(_instance._hwnd, Win32.SW_HIDE);
            _instance.StartIntroOverlay(withOnboarding: true);
            _instance.Render();
            Win32.ShowWindow(_instance._hwnd, Win32.SW_RESTORE);
            _instance.ShowBackdrop();
            Win32.SetForegroundWindow(_instance._hwnd);
            _instance.ReapplyBackdropMaterial();
        }

        public static void ShowTab(int tab)
        {
            if (_instance == null)
            {
                // 与 Toggle 同序：先不给 WS_VISIBLE，画好分镜首帧再显式现身。
                SuppressShowOnCreate = BrandIntro.Available;
                _instance = new ConsoleWindow();
                SuppressShowOnCreate = false;
                Win32.ShowWindow(_instance._hwnd, Win32.SW_HIDE);
                _instance.SelectTab(tab);
                // 新建实例这条支路以前直接 return，导致「右键岛直达某页」永远看不到分镜。
                _instance.StartIntroOverlay(withOnboarding: false);
                _instance.UpdateNotificationPermissionNotice(forceShow: true);
                _instance.Render();
                Win32.ShowWindow(_instance._hwnd, Win32.SW_RESTORE);
                Win32.SetForegroundWindow(_instance._hwnd);
                return;
            }
            _instance.SelectTab(tab);
            Toggle();
        }

        private void SelectTab(int tab)
        {
            if (tab < 0 || tab > 6) return;
            SwitchTab(tab);   // 与点侧栏走同一套：提示清理、浮层收起都在里面
        }

        private ConsoleWindow()
        {
            _instance = this;
            // 规则更新的状态可能从后台线程变化：订阅后统一走 RequestRepaint（只 PostMessage）。
            DeadSessionRules.StatusChanged -= RequestRepaint;
            DeadSessionRules.StatusChanged += RequestRepaint;
            _isAutoStartEnabled = NotchWindow.IsAutoStartEnabled();
            // 生命周期跟窗口走：WM_DESTROY 里退订。
            Renderer.StandbyActiveChanged += OnStandbyActiveChanged;
            _customValues[0] = Renderer.STANDBY_WIDTH;
            _customValues[2] = Renderer.MEDIA_WIDTH;
            _customValues[3] = Renderer.MEDIA_HEIGHT;
            _customValues[4] = Renderer.TOAST_WIDTH;
            _customValues[5] = Renderer.TOAST_HEIGHT;
            _customValues[6] = Renderer.GLOBAL_DPI;
            _customValues[7] = Renderer.NOTCH_BOTTOM_RADIUS;

            // 匹配目前加载的媒体平台索引
            for (int i = 0; i < _platforms.Length; i++)
            {
                if (_platforms[i].Id == MediaController.TargetPlatform)
                {
                    _selectedPlatformIndex = i; break;
                }
            }

            // 消息通知内容模式（0=缩略, 1=完整）
            _selectedToastModeIndex = Renderer.IsToastFullMode ? 2 : (Renderer.IsToastCompactMode ? 1 : 0);

            ToastSoundConfig.RefreshBuiltins();
            if (ToastSoundConfig.SelectedIndex == ToastSoundConfig.CustomIndex)
                ToastSoundConfig.IsUsableFile(ToastSoundConfig.CustomPath, out _soundHint);

            // 提前拉一次市场数据：侧栏「插件市场」的更新角标不等你进市场页才有数。
            // EnsureMarketData 自带幂等闸（_marketTriedFetch），后进市场页不会重复拉。
            EnsureMarketData();

            if (!_classRegistered)
            {
                // 标题与图标统一走 AppIdentity（与更新弹窗 / 引导窗同一串标题、同一枚 logo）。
                _appTitleWithVersion = AppIdentity.WindowTitle;

                _titleTextInkMidY = MeasureInkMidY(_titleTextPaint, _appTitleWithVersion);

                IntPtr appIconHandle = AppIdentity.IconHandle;
                try
                {
                    // 系统级小图标只作「高清 logo 读不出来」时的兜底位图来源；
                    // 窗口类图标已经由 AppIdentity 提供，这里不再重复设 hIcon。
                    _appSysIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);

                    using (var iconStream = DataResources.OpenRead("NPS_NotchPeninsula-logo.ico"))
                        if (iconStream != null) _appIconBitmap = SKBitmap.Decode(iconStream);

                    // 兜底：如果外部文件丢失或解码失败，用系统图标转存
                    if (_appIconBitmap == null && _appSysIcon != null)
                    {
                        using var bmp = _appSysIcon.ToBitmap();
                        using var ms = new MemoryStream();
                        bmp.Save(ms, ImageFormat.Png);
                        ms.Position = 0;
                        _appIconBitmap = SKBitmap.Decode(ms);
                    }
                }
                catch (Exception ex)
                {
                    Logger.Error("解析高清图标失败", ex);
                }

                var wc = new Win32.WNDCLASS
                {
                    lpfnWndProc = _staticWndProc,
                    hInstance = System.Diagnostics.Process.GetCurrentProcess().MainModule?.BaseAddress ?? IntPtr.Zero,
                    lpszClassName = "NotchConsoleClass",
                    hCursor = Win32.LoadCursor(IntPtr.Zero, Win32.IDC_ARROW),
                    hIcon = appIconHandle
                };
                Win32.RegisterClass(ref wc);
                _classRegistered = true;
            }

            var workArea = Screen.FromPoint(Cursor.Position).WorkingArea;
            var bounds = SetInitialGeometry(workArea, Win32.GetDpiForSystem());
            IntPtr hInstance = System.Diagnostics.Process.GetCurrentProcess().MainModule?.BaseAddress ?? IntPtr.Zero;

            // 采用“双窗口”结构：
            if (!NativeAcrylic.IsSupported)
            {
                _backdropHwnd = Win32.CreateWindowEx(
                    Win32.WS_EX_TOOLWINDOW | Win32.WS_EX_NOACTIVATE,
                    "NotchConsoleClass", string.Empty,
                    Win32.WS_POPUP | Win32.WS_VISIBLE,
                    bounds.Left, bounds.Top,
                    _scaledWidth, _scaledHeight,
                    IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero
                );
                ApplyRoundedRegion(_backdropHwnd);
            }

            Renderer.InvalidateSystemThemeCache();
            ApplyAppearance(Renderer.SystemIsLightTheme);
            if (!NativeAcrylic.IsSupported) TryEnableBackdropMaterial();
            ApplyBackdropPalette();

            _hwnd = Win32.CreateWindowEx(
                Win32.WS_EX_LAYERED | Win32.WS_EX_APPWINDOW,
                "NotchConsoleClass", AppIdentity.WindowTitle,
                Win32.WS_POPUP | (SuppressShowOnCreate ? 0 : Win32.WS_VISIBLE)
                    | Win32.WS_MINIMIZEBOX | WsThickFrame,
                bounds.Left, bounds.Top,
                _scaledWidth, _scaledHeight,
                IntPtr.Zero, IntPtr.Zero, hInstance, IntPtr.Zero
            );

            ApplyWindowTheme(_hwnd);

            uint actualDpi = Win32.GetDpiForWindow(_hwnd);
            if (actualDpi > 0 && _monitorScale != actualDpi / 96f)
            {
                bounds = SetInitialGeometry(workArea, actualDpi);
                Win32.SetWindowPos(_hwnd, IntPtr.Zero, bounds.Left, bounds.Top,
                    bounds.Width, bounds.Height, Win32.SWP_NOACTIVATE | Win32.SWP_NOZORDER);
                ApplyRoundedRegion(_backdropHwnd);
            }
            SyncBackdropToContent();

            SetupPluginDropTarget();

            for (int i = 0; i < 8; i++)
            {
                UpdateValueString(i);
            }

            RefreshMonitorOptions(retry: false);

            Render();
        }

        // 目标显示器列表只是快照，只在窗口创建与拓扑变化时重算。
        // .NET 的 Screen.AllScreens 自带缓存，靠 SystemEvents.DisplaySettingsChanging 失效，
        // 而 WM_DISPLAYCHANGE 与那个事件谁先到没有保证 ⇒ 拓扑变化时补一次延迟重算，保证最终态正确。
        private void RefreshMonitorOptions(bool retry)
        {
            System.Threading.Tasks.Task.Run(() =>
            {
                if (retry)
                {
                    try { System.Threading.Thread.Sleep(800); } catch { }
                }
                RefreshMonitorOptionsCore();
            });
        }

        private void RefreshMonitorOptionsCore()
        {
            string[] opts;
            try
            {
                var screens = Screen.AllScreens;
                if (screens.Length == 0) return;   // 枚举不到就保留上一次的列表，别把下拉清空
                opts = new string[screens.Length];
                for (int i = 0; i < screens.Length; i++)
                    opts[i] = screens[i].Primary ? $"显示器 {i + 1} (主)" : $"显示器 {i + 1}";
            }
            catch (Exception ex)
            {
                Logger.Error("枚举目标显示器失败，保留上一次的列表", ex);
                return;
            }

            _monitorOptions = opts;

            // 拔掉显示器后原下标可能越界：仅在内存里夹紧兜底（优先用记忆值，其次主屏 ——
            // 别再用 0，顺序重排后 0 早就不是主屏了），绝不写回注册表。
            if (Renderer.TargetMonitorIndex < 0 || Renderer.TargetMonitorIndex >= opts.Length)
            {
                int fb = Renderer.RememberedMonitorIndex;
                if (fb < 0 || fb >= opts.Length) fb = MonitorIdentity.PrimaryIndex();
                if (fb < 0 || fb >= opts.Length) fb = 0;
                Renderer.TargetMonitorIndex = fb;
            }
            else if (Renderer.TargetMonitorIndex != Renderer.RememberedMonitorIndex
                     && Program.IsTargetMonitor(Renderer.TargetMonitorIndex))
            {
                // 只有确认当前下标就是用户选的那块屏时才刷新记忆值；
                // 否则会把「临时兜底的屏」记成偏好，下次启动又错上加错。
                Renderer.RememberedMonitorIndex = Renderer.TargetMonitorIndex;
                Program.SaveSetting("TargetMonitorIndex_Remembered", Renderer.TargetMonitorIndex);
            }

            var inst = _instance;
            if (inst != null && inst._hwnd != IntPtr.Zero)
                Win32.PostMessage(inst._hwnd, WM_ASYNC_RERENDER, IntPtr.Zero, IntPtr.Zero);
        }

        private const int WM_ASYNC_RERENDER = 0x8000 + 0x52;

        private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            try
            {
                if (_instance != null)
                {
                    bool initializingContent = _instance._hwnd == IntPtr.Zero;
                    bool rebuildingBackdrop = _instance._backdropRebuilding && hwnd != _instance._hwnd;
                    if (initializingContent || rebuildingBackdrop
                        || hwnd == _instance._hwnd || hwnd == _instance._backdropHwnd)
                        return _instance.InstanceWndProc(hwnd, msg, wParam, lParam);
                }
                return Win32.DefWindowProc(hwnd, msg, wParam, lParam);
            }
            catch (Exception ex)
            {
                // 记下来、吞掉，窗口继续活着：坏的顶多是这一次交互。
                Logger.Error($"窗口过程处理消息 0x{msg:X4} 时异常，已忽略", ex);
                return IntPtr.Zero;
            }
        }

        private IntPtr InstanceWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
        {
            // 一律走材质窗分支。
            // 所以判据取两个句柄的并集，且重建期间只认内容窗：
            bool isBackdropWindow =
                (hwnd == _backdropHwnd && _backdropHwnd != IntPtr.Zero)
                || (_backdropRebuilding && hwnd != _hwnd);
            if (isBackdropWindow)
            {
                switch (msg)
                {
                    case Win32.WM_PAINT:
                        IntPtr backdropDc = Win32.BeginPaint(hwnd, out var backdropPs);
                        if (backdropDc != IntPtr.Zero)
                            Win32.EndPaint(hwnd, ref backdropPs);
                        return IntPtr.Zero;
                    case Win32.WM_NCHITTEST:
                        return (IntPtr)Win32.HTTRANSPARENT;
                }
                return Win32.DefWindowProc(hwnd, msg, wParam, lParam);
            }

            switch (msg)
            {
                case Win32.WM_MOVE:
                    // 拖动中材质窗照样跟随（不跟就会漏出桌面），只是不再重申 Z 序。
                    SyncBackdropToContent(keepZOrder: _dragMoving);
                    break;

                case Win32.WM_ENTERSIZEMOVE:
                    BeginDragMove();
                    break;

                case Win32.WM_EXITSIZEMOVE:
                    RememberWindowSize();
                    EndDragMove();
                    break;

                // 最小化 / 还原：材质窗跟着内容窗一起藏 / 亮。
                case Win32.WM_SYSCOMMAND:
                    if ((Win32.Low32(wParam) & 0xFFF0) == Win32.SC_MINIMIZE)
                    {
                        MinimizeToTaskbar();
                        return IntPtr.Zero;
                    }
                    break;

                case WmNcCalcSize:
                    return IntPtr.Zero;

                case WmGetMinMaxInfo:
                    ApplyTrackLimits(hwnd, lParam);
                    return IntPtr.Zero;

                case Win32.WM_NCHITTEST:
                    if (TryHitResizeBorder(hwnd, lParam, out int hit))
                        return (IntPtr)hit;
                    break;

                case WmWindowPosChanging:
                    if (_hwnd != IntPtr.Zero)
                        ConstrainWindowPosition(hwnd, lParam);
                    break;

                case WmSizing:
                    ConstrainSizingRect(hwnd, Win32.Low32(wParam), lParam);
                    return (IntPtr)1;

                case WmDpiChanged:
                    if (_hwnd != IntPtr.Zero)
                        ApplyMonitorDpi(wParam, lParam);
                    return IntPtr.Zero;

                case Win32.WM_SIZE:
                    if (Win32.Low32(wParam) == Win32.SIZE_MINIMIZED)
                    {
                        _backdropMinimized = true;
                        HideBackdrop();
                    }
                    else if (_hwnd != IntPtr.Zero)
                    {
                        if (_backdropMinimized)
                        {
                            _backdropMinimized = false;
                            CenterRestoredWindow();
                            ShowBackdrop();
                            // 从最小化回来同样要走一次「重新显示并归位」，否则宿主窗可能停在
                            // 「已显示但没有合成内容」的状态，表现为窗口背后直接透出桌面。
                            SyncBackdropToContent(forceRestack: true);
                            ReapplyBackdropMaterial();
                        }
                        RefreshWindowGeometry();
                    }
                    break;

                case Win32.WM_ACTIVATE:
                    if ((Win32.Low32(wParam) & 0xFFFF) != Win32.WA_INACTIVE && _hwnd != IntPtr.Zero)
                    {
                        ShowBackdrop();
                        // 失焦再回来是亚克力最容易掉的时候：宿主窗看着还在、Z 序也对，
                        // 但 DWM 已经把它的合成内容丢了。当场强制重新显示并归位一次，
                        // 150ms 后定时器再补一次（DWM 有时要等这一帧之后才认账）。
                        if (!_dragMoving) SyncBackdropToContent(forceRestack: true);
                        ReapplyBackdropMaterial();
                        _backdropRepairPass = 0;
                        Win32.SetTimer(hwnd, BACKDROP_REFRESH_TIMER_ID, 150, IntPtr.Zero);
                        // 从系统设置页回来：权限若已开启就撤掉提示；仍未开启且已消失就重新提示
                        if (UpdateNotificationPermissionNotice(forceShow: false)) Render();
                    }
                    else
                    {
                        //    收工并保留原键位 —— 别把半截状态挂在那儿。
                        if (_hotkeyRecordingIndex >= 0) CancelHotkeyRecording();
                        if (_islandHotkeyRecording) CancelIslandHotkeyRecording();
                        if (_silentHotkeyRecording) CancelSilentHotkeyRecording();
                    }
                    break;

                case WM_ANIM_TICK:
                    // 动画帧（后台节拍线程 Post）：没有动画在跑时不会有任何空转。
                    if (!TickDisplayHoverAnim()) StopDisplayHoverAnim();
                    return IntPtr.Zero;

                case Win32.WM_TIMER:
                    // 拖动期间暂停定时器事务（滚动条淡出 / 材质补修都会 Render 或重贴材质，
                    // 插进拖动帧就是卡顿来源）。周期定时器松手后照常继续，等价于「拖动期间冻结」。
                    if (_dragMoving) return IntPtr.Zero;
                    if (wParam == BACKDROP_REFRESH_TIMER_ID)
                    {
                        Win32.KillTimer(hwnd, BACKDROP_REFRESH_TIMER_ID);
                        RepairBackdropAfterActivate();
                        // 150ms 那一次有时赶在 DWM 稳定之前，300~800ms 之间再补一枪。
                        // 两枪都是一次 SetWindowPos，画面不动，但能把「掉过就再也不回来」捞回来。
                        if (_backdropRepairPass < 1)
                        {
                            _backdropRepairPass++;
                            Win32.SetTimer(hwnd, BACKDROP_REFRESH_TIMER_ID, 600, IntPtr.Zero);
                        }
                        return IntPtr.Zero;
                    }
                    if (wParam == DISPLAY_DRAG_TIMER_ID)
                    {
                        Win32.KillTimer(hwnd, DISPLAY_DRAG_TIMER_ID);
                        ActivateDisplayDrag();
                        return IntPtr.Zero;
                    }
                    if (wParam == SCROLLBAR_TIMER_ID)
                    {
                        if (!TickScrollBarFade())
                        {
                            Win32.KillTimer(hwnd, SCROLLBAR_TIMER_ID);
                            _scrollBarTimerOn = false;
                        }
                        return IntPtr.Zero;
                    }
                    if (TickMarketHint(wParam)) return IntPtr.Zero;
                    if (TickJsCompatHint(wParam)) return IntPtr.Zero;
                    if (TickNotificationPermissionNotice(wParam)) return IntPtr.Zero;
                    break;

                case Win32.WM_IME_SETCONTEXT:
                {
                    long ctx = lParam.ToInt64() & ~(long)unchecked((uint)Win32.ISC_SHOWUICOMPOSITIONWINDOW);
                    return Win32.DefWindowProc(hwnd, msg, wParam, (IntPtr)ctx);
                }

                case Win32.WM_IME_STARTCOMPOSITION:
                case Win32.WM_IME_COMPOSITION:
                case Win32.WM_IME_ENDCOMPOSITION:
                    if (HandleMarketIme((int)msg, lParam)) return IntPtr.Zero;
                    break;

                case Win32.WM_SETTINGCHANGE:
                {
                    Renderer.InvalidateSystemThemeCache();
                    bool light = Renderer.SystemIsLightTheme;
                    if (light != _isLightAppearance)
                    {
                        ApplyAppearance(light);
                        ApplyWindowTheme(_hwnd);
                        ApplyBackdropPalette();
                    }

                    _consoleAdvancedEffectsEnabled = null;
                    SyncBackdropToContent(keepZOrder: _dragMoving);
                    ReapplyBackdropMaterial();
                    Render();
                    break;
                }

                case Win32.WM_DWMCOMPOSITIONCHANGED:
                    // DWM 重新合成会让材质窗的内容失效（表现为窗口背后直接透出桌面）。
                    // 这里不重建任何东西，只把宿主窗重新显示并归位一次。
                    if (_hwnd != IntPtr.Zero && !_dragMoving)
                    {
                        SyncBackdropToContent(forceRestack: true);
                        ReapplyBackdropMaterial();
                        Render();
                    }
                    break;

                case Win32.WM_DISPLAYCHANGE:
                    // 显示器拔插 / 分辨率变化：列表与越界下标都要重算。
                    // 立刻算一次 + 800ms 后补一次，躲开 .NET Screen.AllScreens 的缓存失效时序。
                    RefreshMonitorOptions(retry: false);
                    RefreshMonitorOptions(retry: true);
                    break;

                case Win32.WM_MOUSEMOVE:
                {
                    // 拖动窗口时跳过悬停重绘，避免分层窗口重复定位。
                    if (_dragMoving) break;
                    TrackSidebarMouseLeave(hwnd);
                    int point = Win32.Low32(lParam);
                    int mouseX = (int)((short)(point & 0xFFFF) / _dpiScale);
                    int mouseY = (int)((short)((point >> 16) & 0xFFFF) / _dpiScale);
                    // 引导覆盖层在跑：悬停只喂给引导，别让后面的界面重算 hover。
                    if (IntroOverlayActive)
                    {
                        IntroOverlayHover(mouseX, mouseY);
                        break;
                    }
                    OnMouseMove(mouseX, mouseY, (Win32.Low32(wParam) & 0x0001) != 0);
                    if (mouseX >= CONTENT_L && mouseY >= TITLE_BAR_HEIGHT && mouseX < WIDTH && mouseY < HEIGHT)
                        ApplySettingsCursor(mouseX, mouseY, defaultToArrow: true);
                    break;
                }

                case Win32.WM_MOUSELEAVE:
                    _trackingSidebarMouse = false;
                    if (!_dragMoving && _draggedGlassParam < 0 && _draggedMediaSlider < 0 && _draggedSpectrumSlider < 0)
                        OnMouseMove(-1, -1, false);
                    break;

                case Win32.WM_LBUTTONDOWN:
                {
                    int lp = Win32.Low32(lParam);
                    OnLeftButtonDown(hwnd,
                        (int)((short)(lp & 0xFFFF) / _dpiScale),
                        (int)((short)((lp >> 16) & 0xFFFF) / _dpiScale));
                    break;
                }

                case Win32.WM_CAPTURECHANGED:
                    if (_draggedGlassParam >= 0 || _draggedMediaSlider >= 0 || _draggedSpectrumSlider >= 0)
                    {
                        _draggedGlassParam = -1;
                        _draggedMediaSlider = -1;
                        _draggedSpectrumSlider = -1;
                        SyncHoverFromCursor();
                        Render();
                    }
                    break;

                case Win32.WM_LBUTTONUP:
                    // 长按拖动排序的收尾（没在拖时 EndDisplayDrag 什么都不做）。
                    EndDisplayDrag();
                    if (TryGetCursorClientPos(out int releasedX, out int releasedY)
                        && IsSettingsControlHovered(releasedX, releasedY))
                        Render();
                    break;

                case Win32.WM_MOUSEWHEEL:
                    // 弹窗是模态的：滚轮也不该滚到下面的列表 / 页面
                    if (IsConfirmDialogOpen) break;
                    if (_toastSoundDropdownOpen)
                    {
                        int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                        GetToastSoundMenuLayout(out _, out _, out int maxFirst);
                        if (maxFirst > 0)
                        {
                            int target = Math.Clamp(_dropdownScroll - delta / 120 * 3, 0, maxFirst);
                            if (target != _dropdownScroll)
                            {
                                _dropdownScroll = target;
                                NotifyScrolled();   // 浮层侧那条滚动条也显形（停手后自动淡出）
                                SyncHoverFromCursor();
                                Render();
                            }
                        }
                        return IntPtr.Zero; // 吞掉，别让滚轮穿透到下层
                    }

                    // 待机显示内容下拉展开时同理：滚轮只滚它自己
                    if (_selectedTab == 1 && _sceneDropdownOpen)
                    {
                        int delta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                        GetSceneMenuLayout(out _, out _, out int maxFirst);
                        if (maxFirst > 0)
                        {
                            int target = Math.Clamp(_sceneScroll - delta / 120 * 3, 0, maxFirst);
                            if (target != _sceneScroll)
                            {
                                _sceneScroll = target;
                                NotifyScrolled();
                                SyncHoverFromCursor();
                                Render();
                            }
                        }
                        return IntPtr.Zero; // 吞掉，别让滚轮穿透到下层
                    }

                    // 光标在卡片外 → 只滚整页。
                    if (_selectedTab == 1)
                    {
                        float pageMax = GetDisplayPageMaxScroll();
                        _displayPageScroll = Math.Clamp(_displayPageScroll, 0f, pageMax);
                        GetDisplayListLayout(out _, out int displayMaxFirst);

                        int wheelDelta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                        int steps = wheelDelta / 120;            // 本格滚轮的方向与格数（向上为正）
                        int rows = steps * DISPLAY_WHEEL_STEP_ROWS;
                        float px = steps * DISPLAY_PAGE_WHEEL_STEP;

                        bool moved;

                        // 卡片里且列表还能滚：列表优先。滚得动就清掉接力累计。
                        if (_wheelPriorityList && displayMaxFirst > 0 && steps != 0)
                        {
                            int target = Math.Clamp(_displayScroll - rows, 0, displayMaxFirst);
                            if (target != _displayScroll)
                            {
                                _displayScroll = target;
                                _displayWheelCarry = 0;          // 列表自己动了，累计从头开始
                                moved = true;
                            }
                            else
                            {
                                //（用户改主意往下看了，重新从头计）。
                                _displayWheelCarry = Sign(_displayWheelCarry) == Math.Sign(steps)
                                    ? _displayWheelCarry + steps
                                    : steps;

                                if (Math.Abs(_displayWheelCarry) >= DISPLAY_WHEEL_CARRY_STEPS)
                                {
                                    // 越过阈值：接力给整页，并把这次滚轮的动量整个用掉。
                                    _displayWheelCarry = 0;
                                    moved = ScrollDisplayPage(pageMax, px);
                                }
                                else
                                {
                                    moved = false;           // 还在缓冲区内：什么都不动
                                }
                            }
                        }
                        else
                        {
                            _displayWheelCarry = 0;
                            moved = ScrollDisplayPage(pageMax, px);
                        }

                        if (moved)
                        {
                            // 滚动后光标下的行号与控件位置都变了，必须重算悬停，
                            // 否则紧接着的点击会拿旧下标命中错误的条目。
                            NotifyScrolled();   // 滚动条显形（停手后自动淡出）
                            SyncHoverFromCursor();
                            Render();
                        }
                        return IntPtr.Zero;
                    }

                    if (_selectedTab == 5)
                    {
                        if (_personalizeDropdownOpen != DropdownKind.None) return IntPtr.Zero;
                        int steps = (short)((wParam.ToInt64() >> 16) & 0xFFFF) / 120;
                        if (steps != 0 && ScrollPersonalizePage(steps * PERSONALIZE_WHEEL_STEP))
                        {
                            NotifyScrolled();
                            SyncHoverFromCursor();
                            Render();
                        }
                        return IntPtr.Zero;
                    }

                    if (_selectedTab == 10)
                    {
                        // JS 插件兼容：只有进了配置子页才有内容可滚
                        if (!JsConfigOpen) return IntPtr.Zero;

                        int steps = (short)((wParam.ToInt64() >> 16) & 0xFFFF) / 120;
                        if (steps != 0)
                        {
                            float max = JsConfigMaxScroll();
                            float target = Math.Clamp(_jsConfigScroll - steps * 56f, 0f, max);
                            if (Math.Abs(target - _jsConfigScroll) > 0.01f)
                            {
                                _jsConfigScroll = target;
                                SyncHoverFromCursor();
                                Render();
                            }
                        }
                        return IntPtr.Zero;
                    }

                    if (_selectedTab == 9)
                    {
                        int steps = (short)((wParam.ToInt64() >> 16) & 0xFFFF) / 120;
                        int max = Math.Max(0, PluginManager.Instance.SilentDisplayItems.Count - SilentListVisibleRows());
                        _silentListScroll = Math.Clamp(_silentListScroll - steps * 3, 0, max);
                        SyncHoverFromCursor();
                        Render();
                        return IntPtr.Zero;
                    }

                    if (_selectedTab == 8)
                    {
                        int steps = (short)((wParam.ToInt64() >> 16) & 0xFFFF) / 120;
                        int max = Math.Max(0, LiveWindowHost.KnownPluginOwners.Count - LiveWindowVisibleRows);
                        _liveWindowScroll = Math.Clamp(_liveWindowScroll - steps * 3, 0, max);
                        SyncHoverFromCursor();
                        Render();
                        return IntPtr.Zero;
                    }

                    if (_selectedTab == 6 || _selectedTab == 7)
                    {
                        if (_marketDialog != MarketDialog.None) return IntPtr.Zero;   // 弹窗打开：吞掉滚轮

                        int wheelDelta = (short)((wParam.ToInt64() >> 16) & 0xFFFF);
                        int steps = wheelDelta / 120 * 3;
                        bool moved;

                        if (_selectedTab == 6 && _settingsPluginId != null)
                        {
                            int sTarget = Math.Clamp(_settingsScroll - steps, 0, GetSettingsMaxScroll());
                            moved = sTarget != _settingsScroll;
                            _settingsScroll = sTarget;
                        }
                        else if (_selectedTab == 7)
                        {
                            GetMarketListLayout(out _, out int marketMaxFirst);
                            int mTarget = Math.Clamp(_marketScroll - steps * PluginColumns, 0, marketMaxFirst);
                            moved = mTarget != _marketScroll;
                            _marketScroll = mTarget;
                        }
                        else
                        {
                            GetPluginListLayout(out _, out int pluginMaxFirst);
                            int pTarget = Math.Clamp(_pluginScroll - steps * PluginColumns, 0, pluginMaxFirst);
                            moved = pTarget != _pluginScroll;
                            _pluginScroll = pTarget;
                        }

                        if (moved)
                        {
                            NotifyScrolled();   // 滚动条显形（停手后自动淡出）
                            SyncHoverFromCursor();
                            Render();
                        }
                        return IntPtr.Zero; // 吞掉，别让滚轮穿透到下层
                    }
                    break;

                case Win32.WM_PAINT:
                    return IntPtr.Zero;

                case Win32.WM_CHAR:
                    if (HandleJsConfigKey(-1, (char)(wParam.ToInt64() & 0xFFFF))) return IntPtr.Zero;
                    if (HandleMarketSearchKey(-1, (char)(wParam.ToInt64() & 0xFFFF))) return IntPtr.Zero;
                    break;

                case Win32.WM_KEYDOWN:
                    // 分镜 / 引导期间按键归覆盖层（ESC 跳过、回车下一步）。
                    if (IntroOverlayKey(Win32.Low32(wParam))) return IntPtr.Zero;
                    if (HandleHotkeyRecording(Win32.Low32(wParam))) return IntPtr.Zero;
                    if (HandleIslandHotkeyRecording(Win32.Low32(wParam))) return IntPtr.Zero;
                    if (HandleSilentHotkeyRecording(Win32.Low32(wParam))) return IntPtr.Zero;
                    if (HandleJsConfigKey(Win32.Low32(wParam), '\0')) return IntPtr.Zero;
                    if (HandleMarketSearchKey(Win32.Low32(wParam), '\0')) return IntPtr.Zero;
                    break;

                // 录制期按键走低层钩子投递（能拿到 Win 组合与被系统抢先的键）。
                case KeyboardCapture.WM_CAPTURED_KEY:
                    if (HandleCapturedKey((int)Win32.Low32(wParam), (uint)Win32.Low32(lParam)))
                        return IntPtr.Zero;
                    break;

                // 只按了修饰键：把「Ctrl + …」实时画到录制框里（不改键位，也不结束录制）。
                case KeyboardCapture.WM_CAPTURE_STATE:
                    if (_hotkeyRecordingIndex >= 0 || _islandHotkeyRecording || _silentHotkeyRecording)
                    {
                        _captureLiveMods = (uint)Win32.Low32(lParam);
                        Render();
                        return IntPtr.Zero;
                    }
                    break;

                // 钩子自身到期被释放：录制态必须一起收掉，不然界面停在那儿按什么都没反应。
                case KeyboardCapture.WM_CAPTURE_ABORT:
                    if (_hotkeyRecordingIndex >= 0 || _islandHotkeyRecording || _silentHotkeyRecording)
                    {
                        if (_hotkeyRecordingIndex >= 0) CancelHotkeyRecording();
                        if (_islandHotkeyRecording) CancelIslandHotkeyRecording();
                        if (_silentHotkeyRecording) CancelSilentHotkeyRecording();
                        _hotkeyHint = "录制超时，请重新点按键框";
                        Render();
                        return IntPtr.Zero;
                    }
                    break;

                case Win32.WM_SYSKEYDOWN:
                    if (HandleHotkeyRecording(Win32.Low32(wParam))) return IntPtr.Zero;
                    if (HandleIslandHotkeyRecording(Win32.Low32(wParam))) return IntPtr.Zero;
                    if (HandleSilentHotkeyRecording(Win32.Low32(wParam))) return IntPtr.Zero;
                    break;
                case WM_ASYNC_RERENDER:
                    // 拖动中不重绘（EndDragMove 收尾时会补一帧，这里丢了不会留下过期画面）。
                    if (_dragMoving) return IntPtr.Zero;
                    Render();
                    return IntPtr.Zero;

                case Win32.WM_DESTROY:
                    // 钩子挂在 UI 线程上，窗口没了必须摘掉：否则键盘会一直卡在「按下没反应」。
                    KeyboardCapture.Stop();
                    RevokePluginDropTarget();
                    DisposeNativeConsoleBackdrop();
                    if (_backdropHwnd != IntPtr.Zero)
                    {
                        IntPtr backdrop = _backdropHwnd;
                        _backdropHwnd = IntPtr.Zero;
                        Win32.DestroyWindow(backdrop);
                    }
                    DisposeRenderBuffer();
                    // 分镜用的 logo 与内嵌引导状态随窗口一起释放。
                    _permNoticeTimerOn = false;   // 窗口销毁后系统定时器已随之消失
                    _permNoticeVisible = false;
                    _introLogo?.Dispose();
                    _introLogo = null;
                    _introStage = 0;
                    _onboarding = null;
                    // 节拍线程只认 _animWant，收到 false 就自己收工；_hwnd 已销毁，它 Post 到死句柄上也无害。
                    StopDisplayHoverAnim();
                    _marketHintTimerOn = false;   // 定时器随窗口一起消失，只是把标志归位：市场提示的自动消失
                    _scrollBarTimerOn = false;    // 同上：滚动条的淡出表
                    _scrollBarShownAt = 0;        // 下次打开窗口时滚动条从隐藏开始
                    Renderer.StandbyActiveChanged -= OnStandbyActiveChanged;
                    _instance = null;
                    break;

                case Win32.WM_SETCURSOR:
                    // 拖动中光标归系统拖动循环管：窗口追不上鼠标时，鼠标会短暂落到客户区，
                    // 这里再塞一个手型光标就和系统的移动光标抢起来了（看着像多出一个指针）。
                    if (_dragMoving) break;
                    if ((Win32.Low32(lParam) & 0xFFFF) == 1) // 1 代表 HTCLIENT (客户区)
                    {
                        if (TryGetCursorClientPos(out int curX, out int curY))
                        {
                            if (!IsConfirmDialogOpen && HitSidebarTab(curX, curY) >= 0)
                            {
                                Win32.SetCursor(_hCursorHand);
                                return (IntPtr)1;
                            }
                            if (ApplySettingsCursor(curX, curY))
                                return (IntPtr)1;
                        }
                    }
                    break;
            }
            return Win32.DefWindowProc(hwnd, msg, wParam, lParam);
        }

        private void Render(bool resizing = false)
        {
            // 移动中延迟普通重绘，尺寸变化则必须上传与新尺寸匹配的位图。
            if (_dragMoving && !resizing) return;

            bool showsLiveWindowTab = IsSidebarTabVisible(8);
            if (_sidebarLiveWindowTabShown != showsLiveWindowTab)
            {
                _sidebarLiveWindowTabShown = showsLiveWindowTab;
                _hoveredTab = _hoveredTab >= 0 && TryGetCursorClientPos(out int x, out int y)
                    ? HitSidebarTab(x, y) : -1;
            }

            // 页签刚被收起来（退出静默模式 / 实况窗全关）：先换到一个还存在的页，
            // 否则画布左边没有对应行、正文却还是那一页的内容。
            EnsureSelectedTabVisible();

            lock (_renderLock)
            {
                RenderCore();
            }
        }

        private unsafe void RenderCore()
        {
            // 侧栏宽度动画先推进：这一帧所有依赖 SidebarWidth 的几何（卡片左缘、页签块、工具键）
            // 都拿到同一个中间值，不会出现「卡片用了新宽度、侧栏还在旧宽度」的错拍。
            TickSidebarWidthAnim();

            var surface = _renderSurface;
            if (surface == null)
            {
                if (!EnsureRenderBuffer()) return;
                surface = _renderSurface!;
            }

            var canvas = surface.Canvas;
            canvas.ResetMatrix();          // surface 是复用的：必须把上一帧的矩阵 / 裁剪状态清干净
            canvas.Scale(_dpiScale);
            canvas.Clear(SKColors.Transparent);
            float cornerRadius = 8f;
            var windowRect = new SKRect(0, 0, WIDTH, HEIGHT);

            canvas.DrawRoundRect(windowRect, cornerRadius, cornerRadius, _bgPaint);

            // 分镜整窗覆盖：下面的设置界面一个像素都看不见，整块内容绘制直接跳过。
            // 分镜期（尤其是全称拉出那几帧）不再被侧栏 / 卡片 / 大量文字拖着重画。
            if (IntroCoversFullWindow)
            {
                long drawStart = _introTrace ? Stopwatch.GetTimestamp() : 0;

                DrawIntroOverlay(canvas);
                canvas.DrawRoundRect(new SKRect(0.5f, 0.5f, WIDTH - 0.5f, HEIGHT - 0.5f),
                    cornerRadius, cornerRadius, _globalBorderPaint);
                canvas.Flush();

                long submitStart = _introTrace ? Stopwatch.GetTimestamp() : 0;
                UpdateLayeredContentWindow();

                if (_introTrace) NoteIntroFrame(drawStart, submitStart);
                return;
            }

            canvas.Save();
            using var outline = new SKRoundRect(windowRect, cornerRadius, cornerRadius);
            canvas.ClipRoundRect(outline, SKClipOperation.Intersect, true);

            DrawSidebarToggle(canvas);
            float textX = 58f;
            if (_appIconBitmap != null)
            {
                var iconRect = SKRect.Create(textX, TitleBarCenterY - TitleBarIconSize / 2,
                    TitleBarIconSize, TitleBarIconSize);
                canvas.DrawBitmap(_appIconBitmap, iconRect, _hqSamplingOpts);
                textX += TitleBarIconSize + 8f;
            }

            canvas.DrawText(_appTitleWithVersion, textX, TitleBarCenterY - _titleTextInkMidY, _titleTextPaint);

            if (_minHovered) canvas.DrawRect(WIDTH - 92, 0, 46, TITLE_BAR_HEIGHT, _hoverMinPaint);
            if (_closeHovered) canvas.DrawRect(WIDTH - 46, 0, 46, TITLE_BAR_HEIGHT, _hoverClosePaint);

            canvas.DrawLine(WIDTH - 92 + 18, TitleBarCenterY, WIDTH - 92 + 28, TitleBarCenterY, _iconPaint);
            float cx = WIDTH - 46 + 23; float cy = TitleBarCenterY;
            _iconPaint.Color = _closeHovered ? SKColors.White : _fgColor;
            canvas.DrawLine(cx - 5, cy - 5, cx + 5, cy + 5, _iconPaint);
            canvas.DrawLine(cx + 5, cy - 5, cx - 5, cy + 5, _iconPaint);
            _iconPaint.Color = _fgColor;

            RenderSidebar(canvas);

            // 后台安装 / 更新的结论要在这一帧就消费掉：页内容与弹窗都得用刷新后的状态。
            // 放在页签分派之前、且不分页签 —— 用户在别的页签时失败也必须当场看见。
            ApplyPendingMarketResult();
            // 一键更新的队列推进也挂在这里：后台任务装完一份就 Post 一帧，
            // 帧里接着踢下一条。放渲染入口而不是 WM_ASYNC_RERENDER，是拖动期丢掉的
            // 重绘消息不至于把队列卡死（EndDragMove 补的那一帧会继续走）。
            KickUpdateAllQueue();

            canvas.Save();
            // 即使工作区过小，页内绘制也保留一致的右侧和底部外边距。
            canvas.ClipRect(new SKRect(CONTENT_L, TITLE_BAR_HEIGHT, WIDTH - CONTENT_RM + 0.5f, ContentBottom + 0.5f));
            if (_selectedTab == 0) RenderTabGeneral(canvas);
            else if (_selectedTab == 1) RenderTabDisplay(canvas);
            else if (_selectedTab == 2) RenderTabMedia(canvas);
            else if (_selectedTab == 3) RenderTabInteraction(canvas);
            else if (_selectedTab == 4) RenderTabAbout(canvas);
            else if (_selectedTab == 5) RenderTabPersonalize(canvas);
            else if (_selectedTab == 6) RenderTabPlugins(canvas);
            else if (_selectedTab == 7) RenderTabMarket(canvas);
            else if (_selectedTab == 8) RenderTabLiveWindows(canvas);
            else if (_selectedTab == 9) RenderTabSilentMode(canvas);
            else if (_selectedTab == 10) RenderTabJsCompat(canvas);
            canvas.Restore();

            // 页内容之上的全局提示（通知权限）：画在弹窗之前，模态弹窗打开时自动被盖住。
            DrawNotificationPermissionNotice(canvas);

            // 弹窗统一画在页内容之上，不分页签：只画在 6、7 会变成
            // 「模态已经拦下所有点击、画面上却什么都没有」的假死。
            RenderPluginDialogs(canvas);

            canvas.Restore();

            RenderDropdowns(canvas);
            DrawSidebarTooltip(canvas);

            // 窗口内的品牌分镜 / 新手引导：盖在设置内容之上（含侧栏与标题栏）。
            DrawIntroOverlay(canvas);

            canvas.DrawRoundRect(new SKRect(0.5f, 0.5f, WIDTH - 0.5f, HEIGHT - 0.5f), cornerRadius, cornerRadius, _globalBorderPaint);

            canvas.Flush();
            UpdateLayeredContentWindow();
        }

        private bool EnsureRenderBuffer()
        {
            IntPtr screenDc = Win32.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return false;

            try
            {
                _memDc = Win32.CreateCompatibleDC(screenDc);
                if (_memDc == IntPtr.Zero) return false;

                var bmi = new Win32.BITMAPINFO
                {
                    bmiHeader = new Win32.BITMAPINFOHEADER
                    {
                        biSize = (uint)Marshal.SizeOf<Win32.BITMAPINFOHEADER>(),
                        biWidth = _scaledWidth,
                        biHeight = -_scaledHeight,
                        biPlanes = 1,
                        biBitCount = 32,
                        biCompression = 0
                    }
                };

                _hBitmap = Win32.CreateDIBSection(screenDc, ref bmi, Win32.DIB_RGB_COLORS, out _pBits, IntPtr.Zero, 0);
                if (_hBitmap == IntPtr.Zero || _pBits == IntPtr.Zero)
                {
                    if (_hBitmap != IntPtr.Zero) { Win32.DeleteObject(_hBitmap); _hBitmap = IntPtr.Zero; }
                    Win32.DeleteDC(_memDc);
                    _memDc = IntPtr.Zero;
                    return false;
                }

                _oldBitmap = Win32.SelectObject(_memDc, _hBitmap);

                var info = new SKImageInfo(_scaledWidth, _scaledHeight, SKColorType.Bgra8888, SKAlphaType.Premul);
                _renderSurface = SKSurface.Create(info, _pBits, _scaledWidth * 4);
                if (_renderSurface == null)
                {
                    Win32.SelectObject(_memDc, _oldBitmap);
                    Win32.DeleteObject(_hBitmap);
                    Win32.DeleteDC(_memDc);
                    _hBitmap = IntPtr.Zero; _memDc = IntPtr.Zero; _oldBitmap = IntPtr.Zero; _pBits = IntPtr.Zero;
                    return false;
                }

                return true;
            }
            catch (Exception ex)
            {
                DisposeRenderBuffer();
                Logger.Error("[ConsoleWindow] 创建渲染缓冲失败", ex);
                return false;
            }
            finally
            {
                _ = Win32.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        private void DisposeRenderBuffer()
        {
            _renderSurface?.Dispose();
            _renderSurface = null;

            if (_memDc != IntPtr.Zero && _oldBitmap != IntPtr.Zero)
                Win32.SelectObject(_memDc, _oldBitmap);

            if (_hBitmap != IntPtr.Zero) { Win32.DeleteObject(_hBitmap); _hBitmap = IntPtr.Zero; }
            if (_memDc != IntPtr.Zero) { Win32.DeleteDC(_memDc); _memDc = IntPtr.Zero; }
            _oldBitmap = IntPtr.Zero;
            _pBits = IntPtr.Zero;
        }

        private void UpdateLayeredContentWindow()
        {
            if (_memDc == IntPtr.Zero) return;

            IntPtr screenDc = Win32.GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return;

            try
            {
                var ptSrc = new Win32.POINT(0, 0);
                var ptDst = new Win32.POINT(0, 0);
                Win32.GetWindowRect(_hwnd, out var rect);
                ptDst.x = rect.Left;
                ptDst.y = rect.Top;

                var size = new Win32.SIZE(_scaledWidth, _scaledHeight);
                var blend = new Win32.BLENDFUNCTION
                {
                    BlendOp = Win32.AC_SRC_OVER,
                    BlendFlags = 0,
                    SourceConstantAlpha = 255,
                    AlphaFormat = Win32.AC_SRC_ALPHA
                };

                Win32.UpdateLayeredWindow(_hwnd, screenDc, ref ptDst, ref size, _memDc, ref ptSrc, 0, ref blend, Win32.ULW_ALPHA);
            }
            finally
            {
                _ = Win32.ReleaseDC(IntPtr.Zero, screenDc);
            }
        }

        public static void UpdateAutoStartState(bool enable)
        {
            if (_instance != null && _instance._isAutoStartEnabled != enable)
            {
                _instance._isAutoStartEnabled = enable;
                _instance.Render();
            }
        }

        private static void OnStandbyActiveChanged()
        {
            if (_instance == null || _instance._hwnd == IntPtr.Zero) return;
            // 显示设置页整页都跟着模式变；另外「静默模式设置」那一行是否出现在侧栏也由它决定，
            // 所以在别的页签上也得重画一帧，否则侧栏会停在旧的样子上。
            if (_instance._selectedTab == 1 || _sidebarSilentTabShown != UsesSilentMode)
                _instance.Render();
        }
    }
}
