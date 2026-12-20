using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace NotchPeninsula
{
    class Program
    {
        public static bool _isDebugMode = false;

        [DllImport("user32.dll")]
        static extern bool SetProcessDpiAwarenessContext(IntPtr dpiContext);

        // 启动时极速加载配置，只在栈上操作，不产生多余GC
        public static void LoadSettings()
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(@"SOFTWARE\NotchPeninsula");
                if (key != null)
                {
                    ConsoleWindow.SidebarCollapsed = key.GetValue(ConsoleWindow.SidebarCollapsedSetting) is 1;
                    FontConfig.Restore(key.GetValue("CustomFontPath", "") as string);

                    NotchWindow.IsAutoHideEnabled = (int)key.GetValue("AutoHide", 0) != 0;
                    // 穿透模式不参与判定。
                    NotchWindow.IsFocusAutoHideEnabled =
                        (int)key.GetValue("FocusAutoHide", NotchWindow.IsAutoHideEnabled ? 1 : 0) != 0;
                    // 与设置面板显示的状态一一对应。
                    NotchWindow.IsPauseAutoHideEnabled = (int)key.GetValue("PauseAutoHide", 0) != 0;
                    NotchWindow.IsFullscreenAutoHideEnabled = (int)key.GetValue("FullscreenAutoHide", 0) != 0;
                    MediaController.IsMediaControlEnabled = (int)key.GetValue("MediaControl", 1) != 0;
                    MediaController.TargetPlatform = (string)key.GetValue("TargetPlatform", "other") ?? "other";
                    MediaController.IsManualSessionMatch = (int)key.GetValue("ManualSessionMatch", 0) != 0;
                    MediaController.ManualSessionAppId = (string)key.GetValue("ManualSessionAppId", "") ?? "";
                    MediaController.IsLyricsEnabled = (int)key.GetValue("LyricsEnabled", 1) != 0;
                    MediaController.IsTranslationEnabled = (int)key.GetValue("TranslationEnabled", 1) != 0;
                    bool legacyScan = (int)key.GetValue("KaraokeEnabled", 1) != 0
                                      || (int)key.GetValue("WordByWordEnabled", 0) != 0;
                    MediaController.IsLyricScanEnabled = (int)key.GetValue("LyricScanEnabled", legacyScan ? 1 : 0) != 0;
                    // 一律以注册表里的值为准。
                    MediaController.IsAppLaunchEnabled = (int)key.GetValue("MediaAppLaunchEnabled", 0) != 0;
                    // 实况窗展示媒体（默认关）：启动只落开关状态，真正的注册等检测到媒体后由控制器走 3 秒预览。
                    MediaLiveWindowController.SetEnabled((int)key.GetValue("MediaLiveWindow", 0) != 0);
                    MediaController.LyricDelayOffset = Convert.ToSingle(key.GetValue("LyricDelayOffset", 0f));
                    // 通知捕获方式：缺省 0=数据库直读（老版本升级也自动走数据库），1=轮询。
                    ToastCaptureConfig.Load((int)key.GetValue(ToastCaptureConfig.SettingKey, ToastCaptureConfig.Database));
                    NotchWindow.IsToastEnabled = (int)key.GetValue("ToastEnabled", 1) != 0;
                    // 设置页切页动画（卡片交错出场，默认开）
                    AnimationProfile.PageSwitchAnim = (int)key.GetValue(AnimationProfile.PageSwitchKey, 1) != 0;
                    // 插件更新提醒的 4 个渠道开关（默认全开，见设置-插件页）。
                    PluginUpdateWatcher.NotifySystem = (int)key.GetValue("PluginNotifySystem", 1) != 0;
                    PluginUpdateWatcher.NotifyInApp = (int)key.GetValue("PluginNotifyInApp", 1) != 0;
                    PluginUpdateWatcher.NotifyMenu = (int)key.GetValue("PluginNotifyMenu", 1) != 0;
                    PluginUpdateWatcher.NotifyBadge = (int)key.GetValue("PluginNotifyBadge", 1) != 0;
                    SystemAwareness.UserEnabled = (int)key.GetValue("SystemAwarenessEnabled", 0) != 0;
                    // P5：感知内置项逐项显隐（缺省全开）
                    foreach (var cat in SystemAwareness.BuiltinCategories)
                        SystemAwareness.SetCategoryEnabledSilent(cat.Key,
                            (int)key.GetValue("AwarenessBuiltin_" + cat.Key, 1) != 0);
                    // 设置页开场动画：0 完整 / 1 默认 / 2 性能（只控制开场分镜，不影响其它动画）。
                    AnimationProfile.IntroLevel = (int)key.GetValue(AnimationProfile.SettingKey, AnimationProfile.Default);
                    // 提权自启偏好（仅管理员运行时生效）：普通运行忽略此值，维持 HKCU\Run。
                    AdminHelper.ElevatedAutoStartRequested = (int)key.GetValue("ElevatedAutoStart", 0) != 0;
                    // 自启对账（后台做）：补建丢失的提权任务 / 清掉多余的 Run 项。
                    // schtasks 是外部进程，不能卡在启动路径上。
                    if (AdminHelper.IsRunningAsAdmin)
                        Task.Run(NotchWindow.ReconcileAutoStart);
                    // 「推荐安装网易酷狗时间轴插件」：用户点过拒收就永久静默。
                    NotchWindow.IsTimelinePluginTipDismissed =
                        (int)key.GetValue("TimelinePluginTipDismissed", 0) != 0;
                    // MSP 接入（实验性）：默认关闭 —— 打开它会监听一个本地端口，让本机任何 MSP
                    // 程序都能弹通知、读控系统媒体，属于对外暴露的接口面。
                    MspNotchBridge.IsEnabled = (int)key.GetValue("MspEnabled", 0) != 0;
                    NotchWindow.IsTopmostEnabled = (int)key.GetValue("TopmostEnabled", 1) != 0;
                    int toastContentMode = (int)key.GetValue("ToastContentMode", 1); // 0=缩略, 1=紧凑, 2=完整
                    Renderer.IsToastFullMode = toastContentMode == 2;
                    Renderer.IsToastCompactMode = toastContentMode == 1;

                    // 通知字号由宿主自己恢复：调节入口（设置页 / 插件）只负责把值写进来，
                    // 数据源就是注册表这一份，入口不在也不影响已保存的字号。
                    Renderer.RestoreToastFontSizes(key);

                    // 不会带着坏配置启动。
                    ToastSoundConfig.RefreshBuiltins();
                    ToastSoundConfig.Restore(
                        (int)key.GetValue("ToastSoundIndex", 0),
                        key.GetValue("ToastSoundKey", "") as string ?? "",
                        key.GetValue("ToastSoundPath", "") as string ?? "",
                        (int)key.GetValue("ToastSoundEnabled", 0) != 0,
                        (int)key.GetValue("ToastSoundVolume", ToastSoundConfig.DefaultVolumePercent));

                    // 读取个性化参数（注册表可能被旧版本/手改写坏：一律夹到安全范围。
                    // 视觉比例原本只有下限没有上限，点到 5x 时画布 10000×1100、每帧约 44MB，
                    // 常驻合成负载被放大一到两个数量级 —— 这里和设置页的加减按钮一起封顶。）
                    Renderer.STANDBY_WIDTH = Math.Clamp(Convert.ToSingle(key.GetValue("Custom_StandbyW", 125f)), 20f, 1200f);
                    Renderer.MEDIA_WIDTH = Math.Clamp(Convert.ToSingle(key.GetValue("Custom_MediaW", 250f)), 20f, 1200f);
                    Renderer.MEDIA_HEIGHT = Math.Clamp(
                        Convert.ToSingle(key.GetValue("Custom_MediaH", key.GetValue("Custom_BaseH", 35f))), 20f, 600f);
                    Renderer.TOAST_WIDTH = Math.Clamp(Convert.ToSingle(key.GetValue("Custom_ToastW", 260f)), 20f, 1200f);
                    Renderer.TOAST_HEIGHT = Math.Clamp(Convert.ToSingle(key.GetValue("Custom_ToastH", 55f)), 20f, 600f);
                    Renderer.GLOBAL_DPI = Math.Clamp(Convert.ToSingle(key.GetValue("Custom_Dpi", 1.0f)), 0.5f, 3.0f);
                    Renderer.NOTCH_BOTTOM_RADIUS = Math.Clamp(Convert.ToSingle(key.GetValue("Custom_NotchBottomR", 12f)), 0f, 28f);
                    Renderer.ThemeMode = (int)key.GetValue("ThemeMode", 0);
                    Renderer.NotchStyle = (int)key.GetValue("NotchStyle", 0);
                    Renderer.MediaInteractionMode = (int)key.GetValue("MediaInteractionMode", 1);
                    Renderer.StandbyDisplayMode = (int)key.GetValue("StandbyDisplayMode", 2);
                    // 待机显示内容：新键存插件 Key（空串 = 空白）。
                    // 老键 StandbyScene 存的是 1/2/3 的场景号，只在没写过新键时用于迁移。
                    string? savedSceneKey = key.GetValue("StandbySceneKey") as string;
                    Renderer.StandbySceneKey = savedSceneKey ?? ((int)key.GetValue("StandbyScene", 1) switch
                    {
                        2 => "",
                        3 => Plugins.BuiltinWidgets.Media,
                        _ => Plugins.BuiltinWidgets.Clock
                    });
                    // 迁移结果立刻写回新键：之后启动不再依赖老键，「自动选中」就固定下来了。
                    if (savedSceneKey == null)
                        Program.SaveSetting("StandbySceneKey", Renderer.StandbySceneKey);
                    Renderer.StandbyToggleByDoubleClick =
                        (int)key.GetValue("StandbyToggleByDoubleClick", 0) != 0;
                    // 显示模式三态：新键 DisplayMode（0 待机 / 1 普通 / 2 静默）。
                    // 老配置只有 StandbyActive（1 = 待机，0 = 普通）：没写过新键时按它迁移一次，
                    // 之后一切以 DisplayMode 为准（静默模式是老版本没有的形态）。
                    if (key.GetValue("DisplayMode") is int savedDisplayMode)
                    {
                        Renderer.DisplayMode = (IslandDisplayMode)Math.Clamp(savedDisplayMode, 0, 2);
                    }
                    else
                    {
                        Renderer.DisplayMode = (int)key.GetValue("StandbyActive", 0) != 0
                            ? IslandDisplayMode.Standby
                            : IslandDisplayMode.Regular;
                    }
                    // 静默模式启动：首帧就把缩放落到 0。
                    // Renderer.SilentScale 初值是 1，渲染线程第一帧会先按满尺寸画一次，
                    // 再被 TickSilentScale 从 1 缩到 0（0.5s）—— 用户看到的就是「启动闪一下」。
                    // 启动时没有任何重要信息 = 本来就该什么都不显示，直接置 0；
                    // 真有内容（媒体在播 / 插件加载即上报）会由第一帧 TickSilentScale 立刻放到 1。
                    if (Renderer.SilentActive) Renderer.SilentScale = 0f;
                    // 显示器拔插过之后注册表里可能留着越界下标（原来选的是第 2 块，现在只剩 1 块）。
                    // 旧版会就地夹紧并把 0 写回 TargetMonitorIndex —— 但显示器经常只是暂时不在
                    //（KVM/显示器 OSD 切走了输入源、重启后副屏还没唤醒），写回 0 会把用户选的屏
                    // 永久冲掉，显示器回来后岛就永远落在主屏了。
                    // 现在：偏好原样保留在 TargetMonitorIndex 里；本次启动先用记忆值
                    //（TargetMonitorIndex_Remembered，仍越界则 0）兜底，显示器回来后
                    // NotchWindow.UpdateMonitorBounds 会自动恢复。
                    //
                    // 更关键的是：下标不是身份。注销再登录 / KVM 切输入源之后 Screen.AllScreens
                    // 的枚举顺序会整体重排，同一个下标会落到另一块物理屏上（用户看到的就是
                    // 「岛自己跑去别的显示器，选回来下次登录又漂走」）。所以这里优先按
                    // TargetMonitorHardwareId 还原用户真正选的那块屏。
                    int loadedMonitor = (int)key.GetValue("TargetMonitorIndex", 0);
                    int monitorCount = System.Windows.Forms.Screen.AllScreens.Length;
                    int rememberedMonitor = (int)key.GetValue("TargetMonitorIndex_Remembered", -1);
                    string savedMonitorId = key.GetValue("TargetMonitorHardwareId") as string ?? "";
                    int byHardwareId = MonitorIdentity.IndexOfHardwareId(savedMonitorId);
                    if (byHardwareId >= 0)
                    {
                        Renderer.TargetMonitorIndex = byHardwareId;
                        Renderer.RememberedMonitorIndex = byHardwareId;
                        // 顺序重排过：把下标改写成当前枚举里的位置。插件（灵动岛调校）
                        // 读的就是这个下标，跟着变即可，不需要宿主额外通知它。
                        if (byHardwareId != loadedMonitor)
                        {
                            Program.SaveSetting("TargetMonitorIndex", byHardwareId);
                            if (rememberedMonitor != byHardwareId)
                                Program.SaveSetting("TargetMonitorIndex_Remembered", byHardwareId);
                            Logger.Info($"[显示器] 按硬件 ID 还原目标显示器：下标 {loadedMonitor} → {byHardwareId}（{savedMonitorId}）");
                        }
                    }
                    else if (string.IsNullOrEmpty(savedMonitorId)
                             && monitorCount > 0 && loadedMonitor >= 0 && loadedMonitor < monitorCount)
                    {
                        // 老配置（还没记过硬件 ID）：只能先按旧下标走，
                        // 同时把当前这块屏的身份补记下来，之后就靠硬件 ID 认屏了。
                        Renderer.TargetMonitorIndex = loadedMonitor;
                        Renderer.RememberedMonitorIndex = loadedMonitor;
                        if (rememberedMonitor != loadedMonitor)
                            Program.SaveSetting("TargetMonitorIndex_Remembered", loadedMonitor);
                        string? hwid = MonitorIdentity.HardwareIdOfIndex(loadedMonitor);
                        if (!string.IsNullOrEmpty(hwid)) Program.SaveSetting("TargetMonitorHardwareId", hwid);
                    }
                    else
                    {
                        // 有硬件 ID 但此刻解析不到（目标屏还没唤醒 / 被 KVM 切走了）：
                        // 绝不能退回去用注册表里的裸下标 —— 它在这个进程里可能指向完全
                        // 另一块屏。先落到记忆值或主屏，只在内存里兜底，不写注册表；
                        // 目标屏一上线，UpdateMonitorBounds 会按硬件 ID 自己纠正回来。
                        int fallback = (monitorCount > 0 && rememberedMonitor >= 0 && rememberedMonitor < monitorCount)
                            ? rememberedMonitor
                            : MonitorIdentity.PrimaryIndex();
                        if (fallback < 0) fallback = 0;
                        Renderer.TargetMonitorIndex = fallback;
                        Renderer.RememberedMonitorIndex = rememberedMonitor;
                        Logger.Info($"[显示器] 目标屏暂时解析不到（{savedMonitorId}），本次先兜底到下标 {fallback}");
                    }

                    // 枚举顺序在各次进程之间会浮动，把这份清单打出来，排查时才有据可依。
                    var allScreens = System.Windows.Forms.Screen.AllScreens;
                    for (int mi = 0; mi < allScreens.Length; mi++)
                    {
                        var sc = allScreens[mi];
                        Logger.Info($"[显示器] [{mi}] {sc.DeviceName} primary={sc.Primary} bounds={sc.Bounds} hwid={MonitorIdentity.HardwareIdOfDevice(sc.DeviceName)}");
                    }
                    Renderer.SolidBgOpacity = (int)key.GetValue("BgOpacityLevel", 4);
                    Renderer.AcrylicBgOpacity = (int)key.GetValue("BgOpacityAcrylic", 4);
                    // 旧索引代表 0/25/50/75/100%，按最接近的百分比换到新档位。
                    Renderer.ImmersiveCoverOpacity = key.GetValue(Renderer.ImmersiveCoverOpacityKey) is int immersiveLevel
                        ? immersiveLevel
                        : key.GetValue("ImmersiveCoverOpacity") switch
                        {
                            0 => 0,
                            2 or 3 => 3,
                            4 => 4,
                            _ => Renderer.DefaultImmersiveCoverOpacity
                        };
                    bool legacyGlass = (int)key.GetValue("IslandLiquidGlass2", 0) != 0;
                    bool glass = legacyGlass || (int)key.GetValue("IslandLiquidGlass", 0) != 0;
                    bool acrylic = (int)key.GetValue("IslandAcrylic", 0) != 0;
                    bool pluginBackground = (int)key.GetValue("IslandPluginBackground", 0) != 0;
                    Renderer.IslandImmersiveMode = (int)key.GetValue("IslandImmersiveMode", 0) != 0;
                    // 截图隐藏岛：默认关；只在液态玻璃重制版下生效（材质切换时会钳制）。
                    Renderer.HideIslandFromCapture = (int)key.GetValue("HideIslandFromCapture", 0) != 0;
                    Renderer.MediaRhythmEnabled = (int)key.GetValue(Renderer.MediaRhythmEnabledKey, 0) != 0;
                    Renderer.MediaRhythmColor = (Renderer.MediaRhythmColorMode)(int)key.GetValue(Renderer.MediaRhythmColorKey, 0);
                    Renderer.LoadMediaPersonalizeSettings(key);
                    int savedMaterial = (int)key.GetValue("IslandMaterialIndex", -1);
                    // 旧版液态玻璃（2）与旧命名的「液态玻璃重制版」（4）统一为新版液态玻璃（4）：
                    // 启动时直接把注册表改写成统一后的结果，之后所有材质判断只认 4。
                    bool unifiedToNewGlass = savedMaterial == 2 || savedMaterial == 4 || (savedMaterial < 0 && glass);
                    if (unifiedToNewGlass)
                    {
                        SaveSetting("IslandMaterialIndex", 4);
                        SaveSetting("IslandLiquidGlass", 0);
                        SaveSetting("IslandLiquidGlass2", 0);
                        SaveSetting("IslandAcrylic", 0);
                        SaveSetting("IslandPluginBackground", 0);
                        SaveSetting("ThemeMode", 2);
                        savedMaterial = 4;
                    }
                    Renderer.IslandMaterialIndex = savedMaterial >= 0 && savedMaterial <= 4
                        ? savedMaterial
                        : pluginBackground ? 3 : glass ? 4 : acrylic ? 1 : 0;
                    // 液态玻璃下主题固定「自动」（见 Renderer.ThemeMode / IslandMaterialIndex）：
                    // 注册表里的旧值顺手改写，下次启动读到的就是钳制后的结果。
                    if (Renderer.IslandGlassFamily) SaveSetting("ThemeMode", 2);

                    for (int i = 0; i < GlassMaterial.Keys.Length; i++)
                        GlassMaterial.SetLevel(i, (int)key.GetValue(GlassMaterial.Keys[i], GlassMaterial.DefaultLevel(i)));
                    // 新版液态玻璃的默认参数改过一次（折射偏低/深度最低/…/抓屏刷新 0ms）：
                    // 旧默认值（全是「标准」）落过盘的，按修订号一次性迁到新默认；之后用户自己调的值照常保留。
                    const int LiquidRustDefaultsRev = 1;
                    bool resetGlassDefaults = (int)key.GetValue("LiquidRustDefaultsRev", 0) < LiquidRustDefaultsRev;
                    for (int i = 0; i < LiquidRustMaterial.Keys.Length; i++)
                    {
                        int level = resetGlassDefaults
                            ? LiquidRustMaterial.DefaultLevel(i)
                            : (int)key.GetValue(LiquidRustMaterial.Keys[i], LiquidRustMaterial.DefaultLevel(i));
                        LiquidRustMaterial.SetLevel(i, level);
                        if (resetGlassDefaults) SaveSetting(LiquidRustMaterial.Keys[i], LiquidRustMaterial.GetLevel(i));
                    }
                    if (resetGlassDefaults) SaveSetting("LiquidRustDefaultsRev", LiquidRustDefaultsRev);

                    // 本来就开着的，沿用注册表里的勾选状态。
                    // 不勾的话升级后媒体会整个消失。
                    if ((int)key.GetValue("CompositeMode_Enabled", 0) != 0)
                    {
                        Renderer.CompShowDateTime = (int)key.GetValue("Composite_ShowDateTime", 1) != 0;
                        Renderer.CompShowHardware = (int)key.GetValue("Composite_ShowHardware", 1) != 0;
                        Renderer.CompShowMedia = (int)key.GetValue("Composite_ShowMedia", 1) != 0;
                    }
                    else
                    {
                        Renderer.CompShowDateTime = Renderer.StandbyDisplayMode == 0;
                        Renderer.CompShowHardware = Renderer.StandbyDisplayMode == 2;
                        Renderer.CompShowMedia = true;

                        Program.SaveSetting("CompositeMode_Enabled", 1);
                    }

                    Renderer.FullPassthroughSelected = (int)key.GetValue("FullPassthrough", 0) != 0;
                    Renderer.PassthroughModeEnabled = (int)key.GetValue("PassthroughMode", 0) != 0;

                    MediaHotkeys.Load(key);
                    IslandHotkey.Load(key);
                    SilentHotkey.Load(key);

                    // 「从哪切走就回哪」要跨重启：上次是待机进静默的，这次退出静默仍回待机。
                    Renderer.SilentReturnMode = (IslandDisplayMode)Math.Clamp(
                        (int)key.GetValue("SilentReturnMode", (int)IslandDisplayMode.Regular), 0, 2);

                    // 媒体是否作为重要信息（静默模式下媒体在播时让岛出现）。默认开启。
                    SilentMode.MediaImportantEnabled = (int)key.GetValue("SilentMediaImportant", 1) != 0;

                    Renderer.ApplyThemeColors(); // 启动时注入颜色
                }

                //（每次系统主题变化触发 N 次重绘）。
                SubscribeSystemPreferenceChanged();
            }
            catch (Exception ex)
            {
                Logger.Error("加载注册表配置失败，将使用默认值", ex);
            }
        }

        /// <summary>
        /// 把「用户选中的显示器」一次性写全：当前下标、记忆值、硬件 ID（身份）。
        /// 任何入口改显示器都该走这里，只写 TargetMonitorIndex 会在枚举顺序重排后指向别的屏。
        /// </summary>
        public static void SaveTargetMonitor(int index)
        {
            Renderer.TargetMonitorIndex = index;
            Renderer.RememberedMonitorIndex = index;
            SaveSetting("TargetMonitorIndex", index);
            SaveSetting("TargetMonitorIndex_Remembered", index);
            string? hwid = MonitorIdentity.HardwareIdOfIndex(index);
            // 必须覆盖写：万一这次没解析出身份，留着上一块屏的硬件 ID 会让用户的新选择
            // 被旧屏拉回去（下一次解析仍认旧屏）。
            SaveSetting("TargetMonitorHardwareId", hwid ?? "");
            Logger.Info($"[显示器] 用户选择目标显示器 → 下标 {index}（{hwid}）");
            // 关键：拓扑没变，NotchWindow 里按拓扑签名缓存的硬件 ID 解析结果不会自动失效。
            // 不作废就会在下一帧把 TargetMonitorIndex 改回旧屏，表现成「选完瞬间跳回」。
            NotchWindow.OnTargetMonitorPreferenceChanged();
        }

        /// <summary>读回用户选中的那块屏的硬件 ID（身份），没存过返回空串。</summary>
        public static string SavedTargetMonitorHardwareId()
        {
            try
            {
                using var key = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"SOFTWARE\NotchPeninsula");
                return key?.GetValue("TargetMonitorHardwareId") as string ?? "";
            }
            catch { return ""; }
        }

        /// <summary>当前下标指向的屏，是否就是用户选中的那一块（以硬件 ID 为准）。</summary>
        public static bool IsTargetMonitor(int index)
        {
            string saved = SavedTargetMonitorHardwareId();
            if (string.IsNullOrEmpty(saved)) return true;   // 老配置没有身份，无从校验，按兼容处理
            string? cur = MonitorIdentity.HardwareIdOfIndex(index);
            return !string.IsNullOrEmpty(cur) && string.Equals(cur, saved, StringComparison.OrdinalIgnoreCase);
        }

        private static bool _systemPreferenceSubscribed;

        private static void SubscribeSystemPreferenceChanged()
        {
            if (_systemPreferenceSubscribed) return;
            _systemPreferenceSubscribed = true;
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        }

        private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
        {
            //    那时读的必须是切回之后的实时值。
            Renderer.InvalidateSystemThemeCache();

            if (Renderer.ThemeMode == 2)
            {
                Renderer.ApplyThemeColors();
                NotchWindow.RequestAcrylicRebuild();   // 跟系统的明暗变了，亚克力色调跟着换
            }
        }

        // 暴露出保存配置的方法，供控制台UI调用
        public static void SaveSetting(string name, object value)
        {
            try
            {
                using var key = Registry.CurrentUser.CreateSubKey(@"SOFTWARE\NotchPeninsula");
                key?.SetValue(name, value);
            }
            catch (Exception ex)
            {
                Logger.Error($"保存配置 {name} 失败", ex);
            }
        }

        private static void InstallCrashLogger()
        {
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
            {
                try
                {
                    Exception? ex = e.ExceptionObject as Exception;
                    string detail = ex != null
                        ? $"{ex.GetType().Name}: {ex.Message}{Environment.NewLine}{ex.StackTrace}"
                        : e.ExceptionObject?.ToString() ?? "(null)";

                    Logger.Error($"[崩溃] 未处理异常，进程即将退出（IsTerminating={e.IsTerminating}）{Environment.NewLine}{detail}");
                    Logger.Flush(500);   // 日志是异步写的：先冲干净，崩溃文件里才有最后几行

                    // app.log 会被轮转冲掉，崩溃另存一份独立的、带完整异常链与末尾日志的文件
                    Diagnostics.WriteCrash("未处理异常", ex, e.IsTerminating);
                }
                catch
                {
                    // 记日志本身绝不能再抛
                }
            };

            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                e.SetObserved();   // 已记录在案，别让 finalizer 再抛一次
                Logger.Error("[崩溃] 未观察的 Task 异常", e.Exception);
                Logger.Flush(500);
                Diagnostics.WriteCrash("未观察的 Task 异常", e.Exception, terminating: false);
            };
        }

        [STAThread]
        static void Main(string[] args)
        {
            InstallCrashLogger();

            using (Mutex mutex = new Mutex(true, "Local\\NotchPeninsula_SingleInstanceMutex", out bool createdNew))
            {
                if (!createdNew)
                {
                    // 已有一个实例在跑：如果这次是被 Toast 按钮 / nps:// 协议唤起的，
                    // 把动作广播给那个实例，然后极速退出（不初始化任何东西）。
                    int code = PluginUpdateWatcher.ActionFromArgs(args);
                    if (code != 0) PluginUpdateWatcher.BroadcastAction(code);
                    return;
                }

                // 支持多屏幕不同缩放自动适应
                SetProcessDpiAwarenessContext(new IntPtr(-4));

                // 让「几笔卡住的调用」再也吃不掉整池。
                int minWorkers = Math.Max(16, Environment.ProcessorCount * 2);
                ThreadPool.GetMinThreads(out int curWorkers, out int curIo);
                if (curWorkers < minWorkers) ThreadPool.SetMinThreads(minWorkers, curIo);

                if (args.Length > 0 && args[0] == "-debug")
                {
                    _isDebugMode = true;
                    Logger.Debug("调试模式已启用");
                }

                // 在实例化任何窗口和媒体控制器之前，先将配置注入内存
                LoadSettings();

                // 仅供验收：把分镜每帧的「间隔 / 绘制 / 提交」记下来，播完汇总成一条日志。
                if (Array.Exists(args, a => string.Equals(a, "-introtrace", StringComparison.OrdinalIgnoreCase)))
                    ConsoleWindow.EnableIntroTrace();

                // 仅供验收：跑一遍品牌分镜的离屏基准（单帧耗时分布 + 每帧分配量），输出后直接退出。
                if (Array.Exists(args, a => string.Equals(a, "-introbench", StringComparison.OrdinalIgnoreCase)))
                {
                    BrandIntro.Benchmark(1008f, 630f);
                    Logger.Shutdown();
                    Environment.Exit(0);
                }

                // 首次安装（升级不算）需要在设置窗口内跑一遍新手引导：
                // 这里只判定，真正的分镜 + 引导由设置窗口自己播，不另开窗口、也不阻塞启动。
                bool needOnboarding = OnboardingWindow.ShouldShowEmbedded(args);

                // 试验包或显式启动参数选中亚克力，保留用户保存的形态。
                if (!Renderer.MediaBackgroundNeedsAcrylic && NativeAcrylic.ShouldSelectAtStartup(args))
                {
                    Renderer.IslandMaterialIndex = 1;
                    Renderer.ApplyThemeColors();
                }

                // 启动时异步静默检测更新，不阻塞主线程
                UpdateManager.StartSilentCheck();

                // 插件更新提醒：注册协议动作消息 + 后台定时检查（首查 2 分钟，此后每 6 小时）。
                PluginUpdateWatcher.EnsureActionMessage();
                PluginUpdateWatcher.Start();
                // 本进程自己就是被协议唤起的那一个（NPS 没在跑）：等窗口起来后再执行动作，
                // 避免在 NotchWindow / 渲染器还没建好时就去开设置窗。
                int startupAction = PluginUpdateWatcher.ActionFromArgs(args);
                if (startupAction != 0)
                {
                    // 用线程池定时器而不是 WinForms Timer：后者要靠消息泵，这里没有独立的 WinForms 循环。
                    // 到点后 HandleAction 会自己把动作切回 UI 线程（见 ConsoleWindow.RunOnUi）。
                    System.Threading.Timer? actionTimer = null;
                    actionTimer = new System.Threading.Timer(_ =>
                    {
                        actionTimer?.Dispose();
                        PluginUpdateWatcher.HandleAction(startupAction);
                    }, null, 1200, System.Threading.Timeout.Infinite);
                }

                // 死会话规则：先同步读缓存 / 内置兜底（毫秒级），再后台静默拉一次。
                // 失败不弹窗、不打扰：规则更新是「锦上添花」，不能拖慢或打断启动。
                DeadSessionRules.Initialize();
                DeadSessionRules.StartSilentRefresh();

                var window = new NotchWindow();
                window.WindowClicked += async (s, e) =>
                {
                    if (window.isToastActive)
                    {
                        Logger.Debug($"窗口点击：X={e.X}, Y={e.Y}");
                        if (window.CurrentToast == null) return;

                            try
                            {
                                var toast = window.CurrentToast;

                                // 通知自带启动协议时优先交给应用自己（QQ 是 ntqq-notification://…）。
                                // 后台那趟扫描可能还没跑到，点击时现补一刀，几十毫秒。
                                if (string.IsNullOrEmpty(toast.LaunchUri))
                                {
                                    string? late = ToastAvatarProbe.TryResolveLaunchNow(toast.Title, toast.Body);
                                    if (!string.IsNullOrEmpty(late)) toast.LaunchUri = late;
                                }

                                var (ok, msg) = await AppActivator.active_app(
                                    toast.Aumid, toast.AppName, toast.Title, toast.LaunchUri,
                                    toast.ConversationName);

                                if (ok) window.clicked_info = true;
                                else Logger.Warn($"[AppActivator] 唤醒失败：{msg}");
                            }
                        catch (Exception ex)
                        {
                            Logger.Error("[AppActivator] 异步唤醒异常", ex);
                        }
                    }
                };
                // 原生 MSP 接入（实验性，默认关）：失败不致命，MSP 起不来不该拖垮灵动岛本体。
                if (MspNotchBridge.IsEnabled)
                {
                    try { MspNotchBridge.Start(); }
                    catch (Exception ex) { Logger.Error("[MSP] 节点启动失败", ex); }
                }
                else
                {
                    Logger.Info("[MSP] 未启用（设置 → 通用设置 → MSP 接入）");
                }

#if DEBUG
                // 实况窗视觉验收开关：Release 不编译演示代码，正常用户永远看不到这些气泡。
                if (Environment.GetEnvironmentVariable("NPS_LIVE_DEMO") == "1") LiveWindowDemo.Start();
#endif

                // 系统感知采样线程：关闭时线程阻塞等待开关，不采样；打开后 700ms 一轮且只采已启用分项。
                SystemAwareness.Start();

                // 外设电量先扫一轮（后台线程）：探测要打开一堆 HID 句柄，别留到第一次上岛。
                DeviceBattery.WarmUp();

                // 首次安装：把设置窗口打开，分镜与新手引导都在窗口内部播放。
                // 延迟一拍（等岛窗口先稳定），性能档会自动跳过动画直接进引导。
                if (needOnboarding)
                {
                    try { ConsoleWindow.ShowOnboarding(); }
                    catch (Exception ex) { Logger.Error("[引导] 打开内嵌引导失败（不影响使用）", ex); }
                }

                // 仅供实机验收：-introcheck 启动后 6 秒自动打开一次设置，走与托盘完全相同的路径。
                // 正常启动不会命中这段。
                try
                {
                    if (Array.Exists(args, a => string.Equals(a, "-introcheck", StringComparison.OrdinalIgnoreCase)))
                    {
                        // 两次打开：验证「每次打开都播」而不是只播一次。
                        var first = new System.Windows.Forms.Timer { Interval = 6000 };
                        first.Tick += (s, e) => { first.Stop(); first.Dispose(); ConsoleWindow.Toggle(); };
                        first.Start();

                        var second = new System.Windows.Forms.Timer { Interval = 26000 };
                        second.Tick += (s, e) => { second.Stop(); second.Dispose(); ConsoleWindow.Toggle(); };
                        second.Start();
                    }
                }
                catch (Exception ex) { Logger.Error("[验收] introcheck 定时器启动失败", ex); }

                window.Run();
                SystemAwareness.Stop();

                // 走到这里说明消息循环是自己结束的（收到 WM_QUIT），而不是被 Environment.Exit 硬杀的。
                // 这一行必须留着：否则「正常退出」和「退出时被强杀」在 app.log 里长得一模一样
                //（都以「SystemSettingsManager 已释放资源」收尾），出事时根本无从分辨。
                Logger.Info("消息循环已退出，进程正常收尾");

                // 消息循环自己结束（注销 / 关机，或托盘「退出」投来的 WM_CLOSE）时补一次下线。
                try { MspNotchBridge.Stop(); } catch (Exception ex) { Logger.Error("[MSP] 节点停止失败", ex); }

                // 日志走异步写盘：进程结束前必须收尾，否则最后几行会留在队列里丢掉。
                Logger.Shutdown();
            }; // 离开作用域时，Mutex 的 Dispose() 被自动调用，绝无句柄泄露
        }
    }
}
