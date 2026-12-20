using System.Diagnostics;
using NotchPeninsula.Plugins;

namespace NotchPeninsula
{
    public partial class ConsoleWindow
    {
        // 「全局快捷键」卡片的命中几何：绘制（DrawHotkeyCard）、悬停（OnMouseMove）、
        // 点击（落点重算）三处共用，避免任何一处改了 y 值对不上。
        private bool HitMediaHotkeyToggle(int x, int y, bool anyPopupOpen)
            => !anyPopupOpen && x >= WIDTH - 80 && x <= WIDTH - 30
               && y >= HOTKEY_CARD_Y + 12 && y <= HOTKEY_CARD_Y + 32;

        private int HitMediaHotkeyRow(int x, int y, bool anyPopupOpen)
        {
            if (anyPopupOpen || x < HOTKEY_BOX_X || x > HOTKEY_BOX_RIGHT) return -1;
            for (int i = 0; i < MediaHotkeys.Count; i++)
            {
                float rowTop = HOTKEY_CARD_Y + MediaHotkeyHeadHeight + i * HOTKEY_ROW_H + 4;
                if (y >= rowTop && y <= rowTop + HOTKEY_BOX_H) return i;
            }
            return -1;
        }

        private bool HitIslandHotkeyToggle(int x, int y)
            => x >= WIDTH - 80 && x <= WIDTH - 30
               && y >= TITLE_BAR_HEIGHT + ISLAND_HOTKEY_CARD_Y + 16
               && y <= TITLE_BAR_HEIGHT + ISLAND_HOTKEY_CARD_Y + 36;

        private bool HitIslandHotkeyBox(int x, int y)
        {
            float top = TITLE_BAR_HEIGHT + ISLAND_HOTKEY_CARD_Y + HOTKEY_HEAD_H + 4;
            return x >= HOTKEY_BOX_X && x <= HOTKEY_BOX_RIGHT && y >= top && y <= top + HOTKEY_BOX_H;
        }

        // 「静默模式」快捷键卡（交互页最下面）：几何与 DrawSilentHotkeyCard 严格同源。
        private bool HitSilentHotkeyToggle(int x, int y)
            => x >= WIDTH - 80 && x <= WIDTH - 30
               && y >= TITLE_BAR_HEIGHT + SILENT_HOTKEY_CARD_Y + 16
               && y <= TITLE_BAR_HEIGHT + SILENT_HOTKEY_CARD_Y + 36;

        private bool HitSilentHotkeyBox(int x, int y)
        {
            float top = TITLE_BAR_HEIGHT + SILENT_HOTKEY_CARD_Y + HOTKEY_HEAD_H + 4;
            return x >= HOTKEY_BOX_X && x <= HOTKEY_BOX_RIGHT && y >= top && y <= top + HOTKEY_BOX_H;
        }

        // 点击判定读的是 hover 状态，而 hover 只由 WM_MOUSEMOVE 维护：
        // 光标从别的窗口移进来、或窗口刚弹出就点，MOVE 可能压根没到过这里 ——
        // 命中项还是 -1，于是「点了录制框什么都没发生」。落点坐标就在手上，就地重算一次。
        private void SyncHotkeyHoverFromPoint(int x, int y)
        {
            if (_selectedTab == 2)
            {
                bool anyPopupOpen = _dropdownOpen || _matchModeDropdownOpen || _appDropdownOpen;
                bool toggle = HitMediaHotkeyToggle(x, y, anyPopupOpen);
                int row = HitMediaHotkeyRow(x, y, anyPopupOpen);
                if (toggle == _hotkeyToggleHovered && row == _hoveredHotkeyRow) return;
                _hotkeyToggleHovered = toggle;
                _hoveredHotkeyRow = row;
                Render();
            }
            else if (_selectedTab == 3)
            {
                bool toggle = HitIslandHotkeyToggle(x, y);
                bool box = HitIslandHotkeyBox(x, y);
                bool silentToggle = HitSilentHotkeyToggle(x, y);
                bool silentBox = HitSilentHotkeyBox(x, y);
                if (toggle == _islandHotkeyToggleHovered && box == _islandHotkeyHovered
                    && silentToggle == _silentHotkeyToggleHovered && silentBox == _silentHotkeyHovered) return;
                _islandHotkeyToggleHovered = toggle;
                _islandHotkeyHovered = box;
                _silentHotkeyToggleHovered = silentToggle;
                _silentHotkeyHovered = silentBox;
                Render();
            }
        }

        // 同一个坑的另一处：「导出诊断包」也读 hover，所以点击前同样要用落点重算一次。
        private void SyncExportHoverFromPoint(int x, int y)
        {
            bool exportHovered = x >= EXPORT_BTN_X && x <= EXPORT_BTN_X + EXPORT_BTN_W
                              && y >= EXPORT_BTN_Y && y <= EXPORT_BTN_Y + EXPORT_BTN_H;
            bool cacheHovered = x >= CACHE_BTN_X && x <= CACHE_BTN_X + CACHE_BTN_W
                             && y >= CACHE_BTN_Y && y <= CACHE_BTN_Y + CACHE_BTN_H;
            if (exportHovered == _aboutExportHovered && cacheHovered == _cacheCleanHovered) return;

            _aboutExportHovered = exportHovered;
            _cacheCleanHovered = cacheHovered;
            Render();
        }

        // 清理解包缓存：单文件发布每换一次 exe 就在 %TEMP%\.net\<名>\ 下多解包一份，
        // 旧的从不回收（实测 80 个目录 / 1.5GB）。删这个量级要一两秒，放后台线程；
        // 线程里只改字段 + PostMessage 回 UI 线程重绘（同 RefreshMonitorOptions 那套铁律）。
        private void CleanRuntimeCache()
        {
            if (_cacheCleaning) return;

            if (RuntimeCache.Root() == null)
            {
                _cacheCleanFailed = true;
                _cacheCleanHint = "当前不是单文件运行，没有解包缓存";
                Render();
                return;
            }

            _cacheCleaning = true;
            _cacheCleanFailed = false;
            _cacheCleanHint = "";
            _aboutExportHint = "";      // 同一行提示，先撤掉另一条
            Render();

            System.Threading.Tasks.Task.Run(() =>
            {
                bool ok = true;
                string hint;
                try
                {
                    var (dirs, bytes) = RuntimeCache.Clean();
                    hint = dirs == 0
                        ? "没有旧解包可清理"
                        : $"已清理 {dirs} 个 · {RuntimeCache.FormatSize(bytes)}";
                }
                catch (Exception ex)
                {
                    ok = false;
                    hint = "清理失败：" + ex.Message;
                    Logger.Error("[缓存] 清理解包缓存失败", ex);
                }

                _cacheCleanFailed = !ok;
                _cacheCleanHint = hint;
                _cacheCleaning = false;

                var inst = _instance;
                if (inst != null && inst._hwnd != IntPtr.Zero)
                    Win32.PostMessage(inst._hwnd, WM_ASYNC_RERENDER, IntPtr.Zero, IntPtr.Zero);
            });
        }

        // 导出诊断包：同步执行（读注册表 + 打 zip，几十毫秒），完成后用资源管理器选中文件 ——
        // 用户下一步就是把它拖进聊天窗口，省掉「文件在哪」这一问。
        private void ExportDiagnostics()
        {
            if (_aboutExporting) return;

            _aboutExporting = true;
            _aboutExportHint = "";
            try
            {
                string zip = Diagnostics.ExportBundle();

                try
                {
                    Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{zip}\"")
                    {
                        UseShellExecute = true
                    });
                }
                catch
                {
                    // 打不开资源管理器（安全软件拦截 / 极简系统）不算失败：包已经生成好了
                }
            }
            catch (Exception ex)
            {
                _aboutExportHint = "导出失败：" + ex.Message;
                Logger.Error("[诊断] 导出诊断包失败", ex);
            }
            finally
            {
                _aboutExporting = false;
                Render();
            }
        }

        // 手动检测更新：点下去由 UpdateManager 立刻弹窗，结论直接写进那个窗。
        // 连点时第二次直接忽略（上一次还在跑，窗已经在那儿了）。
        private void StartManualUpdateCheck() => UpdateManager.StartManualCheck();

        // 切页签：所有页内瞬时提示都在这里清掉。
        // 提示是「这一次操作的结论」，离开这一页再回来还挂着，会让人以为刚才又失败了一次。
        private void SwitchTab(int tab)
        {
            if (tab < 0 || tab > 10 || tab == _selectedTab) return;

            _selectedTab = tab;
            _dropdownOpen = false;
            // 模态弹窗只认它自己的按钮：切页签不能把「加载失败」这类结论顺手带走。
            // （实际点侧栏时已在 OnLeftButtonDown 最前面被拦下，这里是兜底。）
            if (!IsConfirmDialogOpen) CloseMarketDialog();
            CloseAllDropdowns();
            _marketCategoryOpen = false;
            _marketSearchFocused = false;
            ClearTransientHints();

            if (tab == 6) RefreshPluginView();
            else
            {
                ClosePluginSettings();
                if (tab == 7)
                {
                    if (_marketSourceDaozai)
                    {
                        if (_marketDaozaiError.Length > 0 && !_marketDaozaiFetching) _marketDaozaiTriedFetch = false;
                        EnsureDaozaiData();
                    }
                    else
                    {
                        if (_marketError.Length > 0 && !_marketFetching) _marketTriedFetch = false;   // 上次拉取失败：这次重试
                        EnsureMarketData();
                    }
                    PluginUpdateWatcher.RefreshNow();   // 顺手让后台提醒的计数跟上
                }
            }

            BeginPageFade();   // 页签真的换了：卡片自上而下依次淡入
            Render();
        }

        private void ClearTransientHints()
        {
            _pluginHint = "";
            _pluginHintIsError = false;

            _marketHint = "";
            _marketHintIsError = false;
            _marketHintDeadline = 0;      // 定时器下次 tick 会自己停

            // _marketPending* 不在这里清：那是后台安装任务的结论，还没被弹窗消费掉，
            // 切页签顺手清掉就等于「装失败了你刚好换了一页，所以没提醒你」。

            _aboutExportHint = "";
            _cacheCleanHint = "";
            _hotkeyHint = "";
            _islandHotkeyHint = "";
            _silentHotkeyHint = "";
            _fontHint = "";
            _soundHint = "";
            _jsCompatHint = "";
            _jsDeclOpen = false;
            _jsDeclHoverClose = false;
        }

        private void SelectPersonalizeOption(DropdownKind kind, int option)
        {
            switch (kind)
            {
                case DropdownKind.Theme:
                    Renderer.ThemeMode = option;
                    Renderer.ApplyThemeColors();
                    Program.SaveSetting("ThemeMode", option);
                    NotchWindow.RequestAcrylicRebuild();
                    break;
                case DropdownKind.Material:
                    if (Renderer.MediaBackgroundNeedsAcrylic) break;
                    // option 是显示顺序下标，换算回内部材质号（液态玻璃是 4；旧版液态玻璃已下线）。
                    Renderer.IslandMaterialIndex = MaterialOrder[Math.Clamp(option, 0, MaterialOrder.Length - 1)];
                    Renderer.ApplyThemeColors();
                    Program.SaveSetting("IslandAcrylic", Renderer.IslandAcrylic ? 1 : 0);
                    Program.SaveSetting("IslandLiquidGlass", 0);   // 旧版液态玻璃下线：旧键只保留清理
                    Program.SaveSetting("IslandPluginBackground", Renderer.IslandPluginBackground ? 1 : 0);
                    Program.SaveSetting("IslandMaterialIndex", Renderer.IslandMaterialIndex);
                    Program.SaveSetting("ThemeMode", Renderer.ThemeMode);
                    NotchWindow.RequestAcrylicRebuild();
                    break;
                case DropdownKind.RhythmColor:
                    Renderer.MediaRhythmColor = (Renderer.MediaRhythmColorMode)option;
                    Program.SaveSetting(Renderer.MediaRhythmColorKey, option);
                    break;
                case DropdownKind.SpectrumColor:
                    Renderer.SpectrumColorMode = (Renderer.MediaSpectrumColorMode)option;
                    Program.SaveSetting(Renderer.SpectrumColorModeKey, option);
                    break;
                case DropdownKind.Opacity:
                    if (Renderer.MediaBackgroundNeedsAcrylic)
                    {
                        Renderer.ImmersiveCoverOpacity = option;
                        Program.SaveSetting(Renderer.ImmersiveCoverOpacityKey, Renderer.ImmersiveCoverOpacity);
                        break;
                    }
                    Renderer.BgOpacityLevel = option;
                    Renderer.ApplyThemeColors();
                    Program.SaveSetting(Renderer.BgOpacityKey, option);
                    break;
            }
        }

        private bool HandlePassthroughDropdownClick(int x, int y)
        {
            if (_passthroughDropdownOpen)
            {
                int option = HitPassthroughOption(x, y);
                CloseAllDropdowns();
                if (option >= 0)
                {
                    Renderer.FullPassthroughSelected = option == 1;
                    Program.SaveSetting("FullPassthrough", option);
                }
                Render();
                return true;
            }

            if (!PassthroughDropdownBox.Contains(x, y)) return false;
            CloseAllDropdowns();
            _passthroughDropdownOpen = true;
            Render();
            return true;
        }

        private bool HandlePersonalizeClick(IntPtr hwnd, int x, int y)
        {
            bool immersiveHit = HitImmersiveToggle(x, y);
            bool rhythmHit = HitRhythmToggle(x, y);
            bool hideCaptureHit = HitHideCaptureToggle(x, y);
            if (_personalizeDropdownOpen == DropdownKind.None && hideCaptureHit)
            {
                Renderer.HideIslandFromCapture = !Renderer.HideIslandFromCapture;
                Program.SaveSetting("HideIslandFromCapture", Renderer.HideIslandFromCapture ? 1 : 0);
                Render();
                return true;
            }
            if (_personalizeDropdownOpen == DropdownKind.None && (immersiveHit || rhythmHit))
            {
                if (immersiveHit)
                {
                    Renderer.IslandImmersiveMode = !Renderer.IslandImmersiveMode;
                    Program.SaveSetting("IslandImmersiveMode", Renderer.IslandImmersiveMode ? 1 : 0);
                }
                else
                {
                    Renderer.MediaRhythmEnabled = !Renderer.MediaRhythmEnabled;
                    Program.SaveSetting(Renderer.MediaRhythmEnabledKey, Renderer.MediaRhythmEnabled ? 1 : 0);
                }
                Program.SaveSetting("ThemeMode", Renderer.ThemeMode);
                Renderer.ApplyThemeColors();
                NotchWindow.RequestAcrylicRebuild();
                Render();
                return true;
            }

            if (_personalizeDropdownOpen != DropdownKind.None)
            {
                var open = _personalizeDropdownOpen;
                int option = HitPersonalizeOption(x, y);
                if (option >= 0)
                {
                    CloseAllDropdowns();
                    SelectPersonalizeOption(open, option);
                    Render();
                }
                else
                {
                    CloseDropdownAndOpenHit(x, y, open);
                }
                return true;
            }

            var trigger = HitDropdownTrigger(x, y);
            if (trigger != DropdownKind.None)
            {
                OpenDropdown(trigger);
                _hoveredGlassParamIndex = _hoveredGlassParamLevel = -1;
                _hoveredGlassReset = false;
                Render();
                return true;
            }

            int index = HitGlassTrack(x, y);
            if (index >= 0)
            {
                _draggedGlassParam = _hoveredGlassParamIndex = index;
                _hoveredGlassParamLevel = GlassLevelAt(index, x);
                Win32.SetCapture(hwnd);
                ApplyGlassLevel(index, _hoveredGlassParamLevel);
                Render();
                return true;
            }

            return HandleAdaptivePersonalizeClick(hwnd, x, y);
        }

        // 鼠标左键按下：整窗点击分派。
        // 打开系统「通知」隐私设置页（桌面应用访问通知的开关所在）。
        private static void OpenNotificationPrivacySettings()
        {
            try
            {
                Process.Start(new ProcessStartInfo("ms-settings:privacy-notifications") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                Logger.Warn($"[设置] 打开系统通知权限设置失败：{ex.Message}");
            }
        }

        private void OnLeftButtonDown(IntPtr hwnd, int clickX, int clickY)
        {
            // 分镜 / 新手引导覆盖层最优先：它在最上层，下面的界面一律不响应。
            if (IntroOverlayActive) { IntroOverlayClick(clickX, clickY); return; }

            // 弹窗是模态的：期间任何点击只归弹窗，不让下层先吃一口。
            // 之前只在 `_selectedTab == 6/7` 分支里判，导致点弹窗时侧栏切页、顶栏最小化 / 关闭
            // 这些更靠前的分支照样能命中 —— 表现就是「弹窗还开着，后面的界面却动了」。
            // 放在最前面：连按钮 hover 的落点重算都不做，那些属于被盖住的那一层。
            // 顶栏的「最小化 / 关闭」永远可用（用户定稿）：弹窗是模态的，但把这两颗键一起关进去
            // 就等于「弹窗开着时连窗口都关不掉」。命中区与顶栏绘制 / hover 同一套几何，不读 hover 状态
            //（模态期间 hover 被刻意压掉了，读它反而点不动）。
            if (clickY <= TITLE_BAR_HEIGHT)
            {
                if (clickX >= WIDTH - 46 && clickX <= WIDTH)
                {
                    if (_backdropHwnd != IntPtr.Zero)
                    {
                        Win32.DestroyWindow(_backdropHwnd);
                        _backdropHwnd = IntPtr.Zero;
                    }
                    Win32.DestroyWindow(hwnd);
                    return;
                }
                if (clickX >= WIDTH - 92 && clickX < WIDTH - 46)
                {
                    MinimizeToTaskbar();
                    return;
                }
            }

            if (IsConfirmDialogOpen)
            {
                HandleConfirmDialogClick();
                return;
            }

            // 详情 / 评分弹窗同样是模态：它没关之前，点弹窗外的任何地方都吞掉 ——
            // 侧栏切页、顶栏最小化 / 关闭、底下列表行都不该被点到。
            // 退出只有一个途径：弹窗右上角的 ❌（或它自己的按钮）。
            if (_marketDialog != MarketDialog.None)
            {
                var dlgOpen = GetCurrentDialogRect();
                if (dlgOpen.Width <= 0f || !dlgOpen.Contains(clickX, clickY)) return;
            }

            if (clickX >= CONTENT_L && clickY > ContentBottom)
                return;

            // 通知权限提示条：整条可点，跳系统设置页
            if (_permNoticeVisible && _introStage == 0 && !PermNoticeBlockedByModal
                && PermNoticeRect.Contains(clickX, clickY))
            {
                HideNotificationPermissionNotice();
                OpenNotificationPrivacySettings();
                Render();
                return;
            }

            if (SidebarToggleRect.Contains(clickX, clickY))
            {
                SidebarCollapsed = !SidebarCollapsed;
                Program.SaveSetting(SidebarCollapsedSetting, SidebarCollapsed ? 1 : 0);
                CloseAllDropdowns();
                SyncHoverFromCursor();
                Render();
                return;
            }

            SyncHotkeyHoverFromPoint(clickX, clickY);
            SyncExportHoverFromPoint(clickX, clickY);
            int clickedTab = HitSidebarTab(clickX, clickY);
            int clickedAboutLink = HitAboutLink(clickX, clickY);

            // 「显示内容」列表的 ≡ 把手：长按拖动排序。短按吃掉这次点击，不触发行的显隐切换。
            if (TryStartDisplayDrag(clickX, clickY)) return;

            if (_hotkeyRecordingIndex >= 0 && _hoveredHotkeyRow != _hotkeyRecordingIndex)
                CancelHotkeyRecording();

            if (_islandHotkeyRecording && !_islandHotkeyHovered)
                CancelIslandHotkeyRecording();

            if (_silentHotkeyRecording && !_silentHotkeyHovered)
                CancelSilentHotkeyRecording();

            if (_closeHovered)
            {
                if (_backdropHwnd != IntPtr.Zero)
                {
                    Win32.DestroyWindow(_backdropHwnd);
                    _backdropHwnd = IntPtr.Zero;
                }
                Win32.DestroyWindow(hwnd);
            }
            else if (_minHovered)
            {
                MinimizeToTaskbar();
            }
            else if (clickY <= TITLE_BAR_HEIGHT)
            {
                Win32.ReleaseCapture();
                Win32.SendMessage(hwnd, Win32.WM_NCLBUTTONDOWN, Win32.HTCAPTION, 0);
            }
            else if (_selectedTab == 3 && clickedTab < 0 && HandlePassthroughDropdownClick(clickX, clickY))
            {
                return;
            }
            else if (_selectedTab == 5 && clickedTab < 0 && HandlePersonalizeClick(hwnd, clickX, clickY))
            {
                return;
            }
            else if (_selectedTab == 10 && clickedTab < 0 && HandleJsCompatClick(clickX, clickY))
            {
                return;
            }
            else if (_dropdownOpen && _hoveredDropdownIndex == -1)
            {
                CloseDropdownAndOpenHit(clickX, clickY, DropdownKind.Platform); // 点外部收起；点到别的下拉框则切换过去
            }
            else if (_monitorDropdownOpen && _hoveredMonitorDropdownIndex == -1)
            {
                // 展开着某个下拉时点到另一个下拉的框：收起当前的，直接展开落点上的那个。
                CloseDropdownAndOpenHit(clickX, clickY, DropdownKind.Monitor);
            }
            else if (_toastModeDropdownOpen && _hoveredToastModeIndex == -1)
            {
                CloseDropdownAndOpenHit(clickX, clickY, DropdownKind.ToastMode);
            }
            else if (_toastSoundDropdownOpen && _hoveredToastSoundIndex == -1)
            {
                CloseDropdownAndOpenHit(clickX, clickY, DropdownKind.ToastSound);
            }
            else if (_soundVolumeDropdownOpen && _hoveredSoundVolumeIndex == -1)
            {
                CloseDropdownAndOpenHit(clickX, clickY, DropdownKind.Volume);
            }
            else if (_soundVolumeDropdownOpen && _hoveredSoundVolumeIndex != -1)
            {
                ApplyToastSoundVolume(_hoveredSoundVolumeIndex);
                _soundVolumeDropdownOpen = false;
                Render();
            }
            else if (_matchModeDropdownOpen && _hoveredMatchModeIndex == -1)
            {
                CloseDropdownAndOpenHit(clickX, clickY, DropdownKind.MatchMode);
            }
            else if (_appDropdownOpen && _hoveredAppIndex == -1)
            {
                CloseDropdownAndOpenHit(clickX, clickY, DropdownKind.App);
            }
            else if (_sceneDropdownOpen && _hoveredSceneIndex == -1)
            {
                CloseDropdownAndOpenHit(clickX, clickY, DropdownKind.Scene);
            }
            else if (_selectedTab == 1 && _displayModeDropdownOpen)
            {
                int option = HitDisplayModeOption(clickX, clickY);
                if (option < 0)
                {
                    CloseDropdownAndOpenHit(clickX, clickY, DropdownKind.DisplayMode);
                    return;
                }

                CloseAllDropdowns();
                var mode = (IslandDisplayMode)option;
                if (Renderer.DisplayMode != mode)
                {
                    Renderer.DisplayMode = mode;
                    Program.SaveSetting("DisplayMode", option);
                    // U9：切模式的瞬间不动画（气泡直接就位 / 直接消失）
                    SilentMode.SyncLiveWindowGates(instant: true);
                    Program.SaveSetting("StandbyActive", mode == IslandDisplayMode.Standby ? 1 : 0);
                }
                Render();
            }
            else if (_selectedTab == 1 && !_monitorDropdownOpen && !_sceneDropdownOpen
                && DisplayModeDropdownBox.Contains(clickX, clickY))
            {
                OpenDropdown(DropdownKind.DisplayMode);
                Render();
            }
            else if (_monitorDropdownHovered) { _monitorDropdownOpen = true; Render(); }
            else if (_monitorDropdownOpen && _hoveredMonitorDropdownIndex != -1)
            {
                // 用户显式选了某块屏：下标 + 记忆值 + 硬件 ID 一起写，
                // 这样注销/登录导致枚举顺序重排后还能认回同一块物理显示器。
                Program.SaveTargetMonitor(_hoveredMonitorDropdownIndex);
                _monitorDropdownOpen = false;
                Render();
            }
            // 待机显示内容下拉：点中某一项就把它存成待机场景（空串 = 空白，其余是内置键 / 插件 Key）。
            // 普通模式这个下拉是置灰的（待机专属），静默模式整行换成了标题 —— 都不该能点开。
            else if (_selectedTab == 1 && Renderer.StandbyModeOnly && _sceneDropdownOpen
                && _hoveredSceneIndex >= 0 && _hoveredSceneIndex < _sceneChoices.Length)
            {
                var choice = _sceneChoices[_hoveredSceneIndex];
                // 隐藏着的插件组件不在宿主快照里，待机会画不出东西：选中时先把它放回显示列表。
                if (!choice.IsBuiltin && choice.Key.Length > 0)
                    PluginManager.Instance.SetDisplayed(choice.Key, true);
                Renderer.StandbySceneKey = choice.Key;
                Program.SaveSetting("StandbySceneKey", Renderer.StandbySceneKey);
                _sceneDropdownOpen = false;
                Render();
            }
            else if (_selectedTab == 1 && Renderer.StandbyModeOnly && _sceneDropdownHovered)
            {
                OpenSceneDropdown();
            }
            else if (_selectedTab == 1 && _hoveredStyleIndex != -1)
            {
                Renderer.NotchStyle = _hoveredStyleIndex;
                Program.SaveSetting("NotchStyle", _hoveredStyleIndex);
                Render();
            }
            else if (_selectedTab == 1 && _standbyToggleHovered)
            {
                Renderer.StandbyToggleByDoubleClick = !Renderer.StandbyToggleByDoubleClick;
                Program.SaveSetting("StandbyToggleByDoubleClick",
                    Renderer.StandbyToggleByDoubleClick ? 1 : 0);
                Render();
            }
            else if (_selectedTab == 1 && _pageScrollbarHovered)
            {
                float pageMax = GetDisplayPageMaxScroll();
                GetPageScrollbarLayout(out float top, out float trackH);
                float contentH = TITLE_BAR_HEIGHT + DISPLAY_CARD_Y + DISPLAY_CARD_H + 6f;
                float thumbH = Math.Max(24f, trackH * HEIGHT / contentH);
                float travel = Math.Max(1f, trackH - thumbH);
                float ratio = Math.Clamp((clickY - top - thumbH / 2f) / travel, 0f, 1f);
                _displayPageScroll = ratio * pageMax;
                NotifyScrolled();   // 滚动条显形（停手后自动淡出）
                SyncHoverFromCursor();
                Render();
            }
            else if (_selectedTab == 1 && _listScrollbarHovered)
            {
                GetDisplayListLayout(out int visibleRows, out int maxFirstRow);
                if (maxFirstRow > 0 && visibleRows > 0)
                {
                    GetListScrollbarLayout(out float top, out float trackH);
                    float thumbH = Math.Max(18f,
                        trackH * visibleRows / CurrentDisplayList.Count);
                    float travel = Math.Max(1f, trackH - thumbH);
                    float ratio = Math.Clamp((clickY - top - thumbH / 2f) / travel, 0f, 1f);
                    _displayScroll = (int)Math.Round(ratio * maxFirstRow);
                }
                NotifyScrolled();   // 滚动条显形（停手后自动淡出）
                SyncHoverFromCursor();
                Render();
            }
            else if (clickedTab >= 0 && _selectedTab != clickedTab)
            {
                SwitchTab(clickedTab);
            }
            else if (_toastModeDropdownHovered) { _toastModeDropdownOpen = true; Render(); }
            else if (_toastModeDropdownOpen && _hoveredToastModeIndex != -1)
            {
                ApplyToastContentMode(_hoveredToastModeIndex);
                _toastModeDropdownOpen = false;
                Render();
            }
            // 消息提示音：开关 / 下拉 / 音量下拉 / 两个按钮
            else if (_soundToggleHovered)
            {
                ToastSoundConfig.IsEnabled = !ToastSoundConfig.IsEnabled;
                Program.SaveSetting("ToastSoundEnabled", ToastSoundConfig.IsEnabled ? 1 : 0);
                if (!ToastSoundConfig.IsEnabled)
                {
                    ToastSoundPlayer.ClearQueue();
                    CloseAllDropdowns();
                }
                Render();
            }
            // 行 4 的四个控件都要求父开关「消息提示音」已打开
            else if (_toastSoundDropdownHovered && ToastSoundConfig.IsRowEnabled)
            {
                CloseAllDropdowns();
                ToastSoundConfig.RefreshBuiltins();
                _toastSoundDropdownOpen = true;
                // 绘制与命中都不再抢回选中项（那是「滚不动」的元凶）。
                ScrollToastSoundMenuToSelected();
                Render();
            }
            else if (_toastSoundDropdownOpen && _hoveredToastSoundIndex != -1)
            {
                ApplyToastSound(_hoveredToastSoundIndex);
                _toastSoundDropdownOpen = false;
                Render();
            }
            else if (_soundVolumeDropdownHovered && ToastSoundConfig.IsSourceReady)
            {
                CloseAllDropdowns();
                _soundVolumeDropdownOpen = true;
                Render();
            }
            else if (_soundPreviewHovered && ToastSoundConfig.IsSourceReady) { PreviewToastSound(); }
            else if (_soundResetHovered && ToastSoundConfig.IsSourceReady) { ResetToastSound(); }
            else if (_selectedTab == 2 && _matchModeDropdownHovered)
            {
                CloseAllDropdowns();
                _matchModeDropdownOpen = true;
                Render();
            }
            else if (_selectedTab == 2 && _matchModeDropdownOpen && _hoveredMatchModeIndex != -1)
            {
                bool manual = _hoveredMatchModeIndex == 1;

                // 切到「手动」时先接管**当前正在展示的那个会话**：手动匹配是靠 App 白名单过滤的，
                // 一个都没选就切过去 = 岛体立刻空掉（"怎么什么都没了"）。这里把当前会话的 App
                // 写进白名单，切换瞬间画面不动，之后用户再自己改。
                if (manual && MediaController.Instance is { } mc)
                {
                    string current = mc.CurrentAppId;
                    if (!string.IsNullOrEmpty(current)
                        && !string.Equals(current, MediaController.ManualSessionAppId, StringComparison.OrdinalIgnoreCase))
                    {
                        MediaController.ManualSessionAppId = current;
                        Program.SaveSetting("ManualSessionAppId", current);
                    }
                }

                MediaController.IsManualSessionMatch = manual;
                Program.SaveSetting("ManualSessionMatch", MediaController.IsManualSessionMatch ? 1 : 0);
                _matchModeDropdownOpen = false;
                _ = MediaController.Instance?.ForceRefresh();
                Render();
            }
            else if (_selectedTab == 2 && _appDropdownHovered)
            {
                _appOptions = MediaController.Instance?.GetAvailableAppIds() ?? Array.Empty<string>();
                CloseAllDropdowns();
                _appDropdownOpen = true;
                Render();
            }
            else if (_selectedTab == 2 && _appDropdownOpen && _hoveredAppIndex != -1 && _hoveredAppIndex < _appOptions.Length)
            {
                MediaController.ManualSessionAppId = _appOptions[_hoveredAppIndex];
                Program.SaveSetting("ManualSessionAppId", MediaController.ManualSessionAppId);
                _appDropdownOpen = false;
                _ = MediaController.Instance?.ForceRefresh();
                Render();
            }
            else if (_selectedTab == 5 && (_hoveredMinusIndex != -1 || _hoveredPlusIndex != -1 || _hoveredResetIndex != -1))
            {
                int updateIdx;
                if (_hoveredResetIndex != -1)
                {
                    updateIdx = _hoveredResetIndex;
                    float[] defaultVals = { 125f, 29f, 250f, 35f, 260f, 55f, 1.0f, 12f };
                    _customValues[updateIdx] = defaultVals[updateIdx];

                    if (Renderer.IsToastFullMode)
                    {
                        if (updateIdx == 4 && _customValues[4] < Renderer.FULL_TOAST_MIN_WIDTH) _customValues[4] = Renderer.FULL_TOAST_MIN_WIDTH;
                        if (updateIdx == 5 && _customValues[5] < Renderer.FULL_TOAST_MIN_HEIGHT) _customValues[5] = Renderer.FULL_TOAST_MIN_HEIGHT;
                    }
                }
                else
                {
                    updateIdx = _hoveredMinusIndex != -1 ? _hoveredMinusIndex : _hoveredPlusIndex;
                    float delta = _hoveredPlusIndex != -1 ? (updateIdx == 6 ? 0.05f : 5f) : (updateIdx == 6 ? -0.05f : -5f);
                    if (updateIdx == 7)
                        _customValues[updateIdx] = Math.Clamp(_customValues[updateIdx] + delta, 0f, 28f);
                    else
                    {
                        float minLimit = updateIdx == 6 ? 0.5f : 20f;
                        // 上上限：尺寸/DPI 是渲染画布的直接乘数，原本只有下限 ——
                        // 一路点 + 能把画布和每帧上传量放大一个数量级（见 MEMORY 里的负载审计）。
                        float maxLimit = updateIdx == 6 ? 3.0f : (updateIdx == 3 || updateIdx == 5 ? 600f : 1200f);
                        // 完整模式下，消息通知最小尺寸必须能容纳应用名
                        if (Renderer.IsToastFullMode)
                        {
                            if (updateIdx == 4) minLimit = Renderer.FULL_TOAST_MIN_WIDTH;
                            if (updateIdx == 5) minLimit = Renderer.FULL_TOAST_MIN_HEIGHT;
                        }
                        _customValues[updateIdx] = Math.Clamp(_customValues[updateIdx] + delta, minLimit, maxLimit);
                    }
                }

                UpdateValueString(updateIdx);

                if (updateIdx == 0) { Renderer.STANDBY_WIDTH = _customValues[0]; Program.SaveSetting("Custom_StandbyW", _customValues[0]); }
                else if (updateIdx == 2) { Renderer.MEDIA_WIDTH = _customValues[2]; Program.SaveSetting("Custom_MediaW", _customValues[2]); }
                else if (updateIdx == 3) { Renderer.MEDIA_HEIGHT = _customValues[3]; Program.SaveSetting("Custom_MediaH", _customValues[3]); }
                else if (updateIdx == 4) { Renderer.TOAST_WIDTH = _customValues[4]; Program.SaveSetting("Custom_ToastW", _customValues[4]); }
                else if (updateIdx == 5) { Renderer.TOAST_HEIGHT = _customValues[5]; Program.SaveSetting("Custom_ToastH", _customValues[5]); }
                else if (updateIdx == 6) { Renderer.GLOBAL_DPI = _customValues[6]; Program.SaveSetting("Custom_Dpi", _customValues[6]); }
                else if (updateIdx == 7) { Renderer.NOTCH_BOTTOM_RADIUS = _customValues[7]; Program.SaveSetting("Custom_NotchBottomR", _customValues[7]); }

                Render();
            }
            else if (_selectedTab == 5 && Renderer.IslandLiquidRust && _hoveredGlassReset)
            {
                ResetGlassDefaults();
                _hoveredGlassReset = false;   // 一次性动作：留着会连点两下又按一遍
                Render();
            }
            else if (_cacheCleanHovered)
            {
                CleanRuntimeCache();
            }
            else if (_aboutExportHovered)
            {
                ExportDiagnostics();
            }
            else if (clickedAboutLink >= 0)
            {
                string? url = AboutLinks[clickedAboutLink].Url;
                if (url == null)
                {
                    // 「检测更新」不再直接甩浏览器：真的去查一次，结果照「发现新版本」那套弹窗说话
                    // （有新版 = 前往下载；已最新 / 查不到 = 同样式的小弹窗给结论）。
                    StartManualUpdateCheck();
                }
                else
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo
                        {
                            FileName = url,
                            UseShellExecute = true
                        });
                    }
                    catch { /* 防止没装浏览器的极端环境崩溃 */ }
                }
            }
            else if (_selectedTab == 0 && AdminHelper.IsRunningAsAdmin && _elevatedRadioHovered)
            {
                // 提权自启：切换偏好并按新方式重建自启（管理员专属）。
                bool next = !AdminHelper.ElevatedAutoStartRequested;
                NotchWindow.SetElevatedAutoStart(next, false);
                _isAutoStartEnabled = NotchWindow.IsAutoStartEnabled();
                Render();
            }
            else if (_toggleHovered)
            {
                bool newState = !_isAutoStartEnabled;
                NotchWindow.ToggleAutoStart(newState, false);
                _isAutoStartEnabled = NotchWindow.IsAutoStartEnabled();
                Render();
            }
            else if (_selectedTab == 0 && _toastCaptureHovered >= 0)
            {
                // 通知获取方式：默认数据库直读，另一个是原来的 WinRT 轮询；切换即时生效并持久化。
                ToastCaptureConfig.SetMode(_toastCaptureHovered);
                if (ToastCaptureConfig.UseDatabase) HideNotificationPermissionNotice();
                else UpdateNotificationPermissionNotice(forceShow: false);
                Render();
            }
            else if (_toastPermHovered)
            {
                // 未打包桌面进程没有包身份：必须由用户在系统隐私设置里允许「桌面应用访问通知」
                OpenNotificationPrivacySettings();
            }
            else if (_toastToggleHovered)
            {
                // 切换状态
                NotchWindow.IsToastEnabled = !NotchWindow.IsToastEnabled;
                // 保存设置
                Program.SaveSetting("ToastEnabled", NotchWindow.IsToastEnabled ? 1 : 0);
                Render();
            }
            else if (_awarenessToggleHovered)
            {
                SystemAwareness.UserEnabled = !SystemAwareness.UserEnabled;
                Program.SaveSetting("SystemAwarenessEnabled", SystemAwareness.UserEnabled ? 1 : 0);
                if (!SystemAwareness.UserEnabled) SystemAwareness.Clear();
                Render();
            }
            else if (_topmostToggleHovered)
            {
                NotchWindow.IsTopmostEnabled = !NotchWindow.IsTopmostEnabled;
                Program.SaveSetting("TopmostEnabled", NotchWindow.IsTopmostEnabled ? 1 : 0);
                // 直接调用底层 API 热重载层级，无需重启和重建画布
                Win32.SetWindowPos(NotchWindow.InstanceHandle, NotchWindow.IsTopmostEnabled ? Win32.HWND_TOPMOST : Win32.HWND_NOTOPMOST, 0, 0, 0, 0, Win32.SWP_NOMOVE_NOSIZE);
                Render();
            }
            else if (_fontPickHovered)
            {
                PickCustomFont();
            }
            else if (_fontResetHovered)
            {
                ResetCustomFont();
            }
            else if (_selectedTab == 0 && _animLevelHovered >= 0)
            {
                // 开场动画选项：只改开场分镜，立刻生效并持久化；其它动画保持默认、不受影响。
                AnimationProfile.IntroLevel = _animLevelHovered;
                Program.SaveSetting(AnimationProfile.SettingKey, AnimationProfile.IntroLevel);
                Render();
            }
            else if (_mediaToggleHovered)
            {
                MediaController.IsMediaControlEnabled = !MediaController.IsMediaControlEnabled;
                // 保存媒体控制开关 (转换为0/1)
                Program.SaveSetting("MediaControl", MediaController.IsMediaControlEnabled ? 1 : 0);

                _ = MediaController.Instance?.ForceRefresh();
                Render();
            }
            else if (_selectedTab == 2 && _mediaLiveToggleHovered)
            {
                bool enabled = !MediaLiveWindowController.IsEnabled;
                // 控制器自己负责收回 / 恢复：关掉时立即注销气泡并把媒体还给岛内。
                MediaLiveWindowController.SetEnabled(enabled);
                Program.SaveSetting("MediaLiveWindow", enabled ? 1 : 0);
                Render();
            }
            else if (_selectedTab == 2 && _lyricToggleHovered)
            {
                MediaController.IsLyricsEnabled = !MediaController.IsLyricsEnabled;
                Program.SaveSetting("LyricsEnabled", MediaController.IsLyricsEnabled ? 1 : 0);
                Render();
            }
            else if (_selectedTab == 2 && _transToggleHovered)
            {
                MediaController.IsTranslationEnabled = !MediaController.IsTranslationEnabled;
                Program.SaveSetting("TranslationEnabled", MediaController.IsTranslationEnabled ? 1 : 0);
                Render();
            }
            else if (_selectedTab == 2 && _scanToggleHovered)
            {
                MediaController.IsLyricScanEnabled = !MediaController.IsLyricScanEnabled;
                Program.SaveSetting("LyricScanEnabled", MediaController.IsLyricScanEnabled ? 1 : 0);
                Render();
            }
            else if (_selectedTab == 2 && (_lyricMinusHovered || _lyricPlusHovered || _lyricResetHovered))
            {
                if (_lyricResetHovered) MediaController.LyricDelayOffset = 0f;
                else if (_lyricMinusHovered) MediaController.LyricDelayOffset -= 0.1f;
                else if (_lyricPlusHovered) MediaController.LyricDelayOffset += 0.1f;

                // 避免浮点数精度爆炸，固定为 1 位小数
                MediaController.LyricDelayOffset = (float)Math.Round(MediaController.LyricDelayOffset, 1);
                Program.SaveSetting("LyricDelayOffset", MediaController.LyricDelayOffset);
                Render();
            }
            else if (_selectedTab == 2 && _dsousRefreshHovered)
            {
                // 后台拉取；失败只在卡片上写一行（不弹窗、不打断），已有规则照常生效。
                _ = DeadSessionRules.RefreshAsync(manual: true);
                Render();
            }
            else if (_selectedTab == 2 && _hotkeyToggleHovered)
            {
                _hotkeyHint = "";
                MediaHotkeys.SetEnabled(!MediaHotkeys.IsEnabled);
                // 开启时若有键位被别的程序占着，把原因挂到卡片副标题上：
                if (MediaHotkeys.IsEnabled) _hotkeyHint = MediaHotkeys.LastError;
                Render();
            }
            else if (_selectedTab == 2 && _hoveredHotkeyRow >= 0)
            {
                _hotkeyHint = "";
                // 两边一起挂起：录制期间按到任意一组已注册的组合都不该真的生效。
                MediaHotkeys.SuspendRegistration();
                IslandHotkey.SuspendRegistration();
                SilentHotkey.SuspendRegistration();
                _hotkeyRecordingIndex = _hoveredHotkeyRow;
                _captureLiveMods = 0;
                // 客户区键盘消息录不到系统级组合，先挂低层钩子（装不上就靠下面的 WM_KEYDOWN 兜底）。
                BeginKeyCapture();
                Render();
            }
            else if (_selectedTab == 3 && _islandHotkeyToggleHovered)
            {
                _islandHotkeyHint = "";
                IslandHotkey.SetEnabled(!IslandHotkey.IsEnabled);
                // 开启时若有键位被别的程序占着，把原因挂到卡片副标题上：
                if (IslandHotkey.IsEnabled) _islandHotkeyHint = IslandHotkey.LastError;
                Render();
            }
            else if (_selectedTab == 3 && _islandHotkeyHovered)
            {
                _islandHotkeyHint = "";
                MediaHotkeys.SuspendRegistration();
                IslandHotkey.SuspendRegistration();
                SilentHotkey.SuspendRegistration();
                _islandHotkeyRecording = true;
                _captureLiveMods = 0;
                BeginKeyCapture();
                Render();
            }
            // 「静默模式」快捷键卡：与上面那张同一套交互（开关 / 录制框）。
            else if (_selectedTab == 3 && _silentHotkeyToggleHovered)
            {
                _silentHotkeyHint = "";
                SilentHotkey.SetEnabled(!SilentHotkey.IsEnabled);
                if (SilentHotkey.IsEnabled) _silentHotkeyHint = SilentHotkey.LastError;
                Render();
            }
            else if (_selectedTab == 3 && _silentHotkeyHovered)
            {
                _silentHotkeyHint = "";
                MediaHotkeys.SuspendRegistration();
                IslandHotkey.SuspendRegistration();
                SilentHotkey.SuspendRegistration();
                _silentHotkeyRecording = true;
                _captureLiveMods = 0;
                BeginKeyCapture();
                Render();
            }
            else if (_autoHideToggleHovered)
            {
                // 总开关：只翻转自己，不改写下面三个模式的偏好。
                NotchWindow.IsAutoHideEnabled = !NotchWindow.IsAutoHideEnabled;
                Program.SaveSetting("AutoHide", NotchWindow.IsAutoHideEnabled ? 1 : 0);
                Render();
            }
            else if (_focusHideToggleHovered && NotchWindow.IsAutoHideEnabled)
            {
                // 需总开关已开启（穿透模式不影响）。
                NotchWindow.IsFocusAutoHideEnabled = !NotchWindow.IsFocusAutoHideEnabled;
                Program.SaveSetting("FocusAutoHide", NotchWindow.IsFocusAutoHideEnabled ? 1 : 0);
                Render();
            }
            else if (_pauseHideToggleHovered && NotchWindow.IsAutoHideEnabled)
            {
                NotchWindow.IsPauseAutoHideEnabled = !NotchWindow.IsPauseAutoHideEnabled;
                Program.SaveSetting("PauseAutoHide", NotchWindow.IsPauseAutoHideEnabled ? 1 : 0);
                Render();
            }
            else if (_fsHideToggleHovered && NotchWindow.IsAutoHideEnabled)
            {
                // 需总开关已开启（穿透模式不影响）。
                NotchWindow.IsFullscreenAutoHideEnabled = !NotchWindow.IsFullscreenAutoHideEnabled;
                Program.SaveSetting("FullscreenAutoHide", NotchWindow.IsFullscreenAutoHideEnabled ? 1 : 0);
                Render();
            }
            else if (_mediaExpToggleHovered)
            {
                Renderer.MediaInteractionMode = Renderer.MediaInteractionMode == 1 ? 0 : 1;
                if (Renderer.MediaInteractionMode == 0) NotchWindow.CloseMediaPanel();
                Program.SaveSetting("MediaInteractionMode", Renderer.MediaInteractionMode);
                Render();
            }
            else if (_appLaunchToggleHovered)
            {
                // 双击封面跳转开关：关掉后双击封面完全不消费、不做事；
                MediaController.IsAppLaunchEnabled = !MediaController.IsAppLaunchEnabled;
                Program.SaveSetting("MediaAppLaunchEnabled", MediaController.IsAppLaunchEnabled ? 1 : 0);
                Render();
            }
            else if (_selectedTab == 3 && PassthroughToggleBox.Contains(clickX, clickY))
            {
                Renderer.PassthroughModeEnabled = !Renderer.PassthroughModeEnabled;
                Program.SaveSetting("PassthroughMode", Renderer.PassthroughModeEnabled ? 1 : 0);
                Renderer.ApplyThemeColors(); // 立刻刷新基底色
                Render();
            }
            else if (_mspWikiHovered)
            {
                // 「实验性」标签右边的外链图标 → MSP 接入文档（wiki）
                // 人读：https://github.com/GEORGEWWWU/NotchPeninsula/wiki/MSP-接入文档
                try
                {
                    Process.Start(new ProcessStartInfo
                    {
                        FileName = "https://github.com/GEORGEWWWU/NotchPeninsula/wiki/MSP-%E6%8E%A5%E5%85%A5%E6%96%87%E6%A1%A3",
                        UseShellExecute = true
                    });
                }
                catch { /* 防止没装浏览器的极端环境崩溃 */ }
            }
            else if (_mspToggleHovered)
            {
                // MSP 接入（实验性）：立刻生效不用重启 —— 打开失败时 Enable 会把开关拨回来，
                // 所以这里读 IsEnabled 拿到的就是真实状态，界面不撒谎。
                MspNotchBridge.Enable(!MspNotchBridge.IsEnabled);
                Program.SaveSetting("MspEnabled", MspNotchBridge.IsEnabled ? 1 : 0);
                Render();
            }
            else if (_pageAnimToggleHovered)
            {
                // 切换页动画：只影响「切页签时的卡片交错出场」，与开场分镜无关。
                AnimationProfile.PageSwitchAnim = !AnimationProfile.PageSwitchAnim;
                Program.SaveSetting(AnimationProfile.PageSwitchKey, AnimationProfile.PageSwitchAnim ? 1 : 0);
                Render();
            }
            else if (_dropdownHovered)
            {
                _dropdownOpen = true; Render();
            }
            else if (_dropdownOpen && _hoveredDropdownIndex != -1)
            {
                _selectedPlatformIndex = _hoveredDropdownIndex;
                MediaController.TargetPlatform = _platforms[_selectedPlatformIndex].Id;

                // 保存目标媒体平台字符串
                Program.SaveSetting("TargetPlatform", MediaController.TargetPlatform);

                _ = MediaController.Instance?.ForceRefresh();
                _dropdownOpen = false;
                Render();
            }
            // ---- 显示内容列表（普通模式；静默清单在 tab 9）----
            else if (_selectedTab == 1 && !Renderer.StandbyModeOnly && !Renderer.SilentActive
                && (_hoveredDisplayRow != -1 || _hoveredDisplayMoveUp != -1 || _hoveredDisplayMoveDown != -1))
            {
                var displayItems = PluginManager.Instance.DisplayItems;

                if (_hoveredDisplayRow != -1 && _hoveredDisplayRow < displayItems.Count)
                {
                    var item = displayItems[_hoveredDisplayRow];
                    PluginManager.Instance.SetDisplayed(item.Key, !item.IsShown);
                }
                else
                {
                    int rowIdx = _hoveredDisplayMoveUp != -1 ? _hoveredDisplayMoveUp : _hoveredDisplayMoveDown;
                    if (rowIdx >= 0 && rowIdx < displayItems.Count)
                    {
                        int delta = _hoveredDisplayMoveUp != -1 ? -1 : 1;
                        // 排序两套模式共用同一份 _order —— 静默列表直接复用普通模式的顺序。
                        PluginManager.Instance.MoveDisplay(displayItems[rowIdx].Key, delta);
                    }
                }

                Render();
            }
            // 静默模式设置页右上角「去切换」→ 显示设置（显示模式下拉框在那儿）
            else if (_selectedTab == 9 && _silentSwitchHovered)
            {
                SwitchTab(1);
            }
            // 「消息通知」卡 → 通用设置（总开关在那儿，这里是跟随而不是独立勾选）
            else if (_selectedTab == 9 && _silentToastHovered)
            {
                SwitchTab(0);
            }
            // 「媒体」卡 → 切换「媒体是否作为重要信息」（默认开启），落注册表并立即同步气泡挂起状态
            else if (_selectedTab == 9 && _silentMediaHovered)
            {
                bool next = !SilentMode.MediaImportantEnabled;
                SilentMode.MediaImportantEnabled = next;
                Program.SaveSetting("SilentMediaImportant", next ? 1 : 0);
                // 开关关 → 媒体气泡立即从屏上撤下（挂起），开 → 恢复；别等退场动画。
                try { SilentMode.SyncLiveWindowGates(); }
                catch (Exception ex) { Logger.Error("[静默模式] 同步媒体气泡挂起失败", ex); }
                Render();   // 点击即刻反馈：别等鼠标移走触发 hover 重算才画新状态
            }
            // ---- 静默模式设置（tab 9）：勾选 / 上下排序（排序与普通模式共用同一份顺序）----
            else if (_selectedTab == 9
                && (_hoveredSilentRow != -1 || _hoveredSilentMoveUp != -1 || _hoveredSilentMoveDown != -1))
            {
                var items = PluginManager.Instance.SilentDisplayItems;
                if (_hoveredSilentRow != -1 && _hoveredSilentRow < items.Count)
                {
                    var item = items[_hoveredSilentRow];
                    if (!item.IsBuiltin) PluginManager.Instance.SetSilentDisplayed(item.Key, !item.IsShown);
                }
                else
                {
                    int rowIdx = _hoveredSilentMoveUp != -1 ? _hoveredSilentMoveUp : _hoveredSilentMoveDown;
                    if (rowIdx >= 0 && rowIdx < items.Count)
                        PluginManager.Instance.MoveDisplay(items[rowIdx].Key, _hoveredSilentMoveUp != -1 ? -1 : 1);
                }
                Render();
            }
            // ---- 实况窗管理（tab 8）----
            else if (_selectedTab == 8)
            {
                if (_liveWindowMediaHovered)
                {
                    // 媒体开关在「媒体设置」，这里只做入口，不重复一份状态。
                    SwitchTab(2);
                }
                else if (_liveWindowHoverRow >= 0)
                {
                    var owners = LiveWindowHost.KnownPluginOwners;
                    if (_liveWindowHoverRow < owners.Count)
                    {
                        string owner = owners[_liveWindowHoverRow];
                        // 显示清单里没勾选的插件：这一行是置灰的，点了不做事（先让它能被看到，再要求启用）。
                        if (LiveWindowHost.IsOwnerAllowedByDisplay(owner))
                        {
                            LiveWindowHost.SetOwnerEnabled(owner, !LiveWindowHost.IsOwnerEnabled(owner));
                            Render();
                        }
                    }
                }
            }
            // ---- 我的插件交互（tab 6）----
            else if (_selectedTab == 6)
            {
                if (_settingsPluginId != null)
                {
                    HandlePluginSettingsClick(clickX, clickY);
                }
                else if (IsConfirmDialogOpen)
                {
                    HandleConfirmDialogClick();
                }
                else if (HandlePluginNotifyClick(clickX, clickY))
                {
                    // 「更新提醒」卡：4 个渠道开关 / 逐条忽略，已在内部处理并重绘
                }
                else if (_hoveredPluginAction != -1)
                {
                    switch (_hoveredPluginAction)
                    {
                        case 0: ImportPlugin(); break;
                        case 1: PluginManager.Instance.OpenPluginsFolder(); break;
                        case 2:
                            // 直接从插件页跳市场，省得用户自己找到左栏去切页签
                            ResetPluginHover();
                            SwitchTab(7);
                            break;
                    }
                }
                else if (_hoveredPluginToggle != -1)
                {
                    var pe = GetPluginAt(_hoveredPluginToggle);
                    if (pe != null)
                    {
                        bool ok = PluginManager.Instance.SetEnabled(pe, !pe.IsEnabled);
                        ResetPluginHover();
                        RefreshPluginView();
                        // 开关点了没反应是最糟的反馈：加载失败必须当场说清楚。
                        if (!ok) { _pluginHint = "启用失败"; _pluginHintIsError = true; ReportPluginLoadFailure(pe.Failure, pe.FriendlyName, "启用失败"); }
                        else Render();
                    }
                }
                else if (_hoveredPluginReload != -1)
                {
                    var pe = GetPluginAt(_hoveredPluginReload);
                    if (pe != null)
                    {
                        bool ok = PluginManager.Instance.Reload(pe);
                        ResetPluginHover();
                        RefreshPluginView();
                        if (!ok) { _pluginHint = "重载失败"; _pluginHintIsError = true; ReportPluginLoadFailure(pe.Failure, pe.FriendlyName, "重载失败"); }
                        else Render();
                    }
                }
                else if (_hoveredPluginRemove != -1)
                {
                    var pe = GetPluginAt(_hoveredPluginRemove);
                    if (pe != null) OpenUninstallDialog(pe, fromMarket: false);
                }
            }
            // ---- 插件市场交互（tab 7）----
            else if (_selectedTab == 7)
            {
                if (IsConfirmDialogOpen)
                {
                    HandleConfirmDialogClick();
                }
                else if (_marketDialogIndex != -1)
                {
                    var mp = GetMarketAt(_marketDialogIndex);
                    if (mp == null) { CloseMarketDialog(true); }
                    else if (_hoveredDialogClose)
                    {
                        CloseMarketDialog(true);
                    }
                    else if (_marketDialog == MarketDialog.Detail
                             && (_hoveredDialogButton == 0
                                 || HitDialogButton(GetCurrentDialogRect(), clickX, clickY) == 0))
                    {
                        // 详情弹窗的安装按钮：没装（或已装但被禁用）才真的执行；
                        // 「已安装」保持绿色，但点击不产生任何动作。
                        var local = MatchLocalPlugin(mp);
                        bool disabled = local != null && PluginManager.Instance.IsDisabled(local);
                        if ((local == null || disabled) && _marketBusyId.Length == 0)
                        {
                            if (_marketSearchFocused) _marketSearchFocused = false;
                            StartMarketInstall(mp);
                        }
                    }
                    else if (_marketDialog == MarketDialog.Rate
                             && _rateMine <= 0 && !_rateLoading && _rateStars > 0)
                    {
                        SubmitRating(mp, _rateStars);
                    }
                    else
                    {
                        // 点弹窗内部其它位置：不关。点弹窗外部：也不关。
                        // 统一规矩是「只能点弹窗上的按钮退出」，点空白糊掉是最容易把内容一起糊没的路径。
                    }
                }
                else if (_marketCategoryOpen)
                {
                    if (_hoveredMarketCategoryIndex >= 0 && _hoveredMarketCategoryIndex < MarketCategories.Length)
                    {
                        string key = MarketCategories[_hoveredMarketCategoryIndex].Key;
                        _marketCategoryOpen = false;
                        if (!string.Equals(key, _marketCategoryKey, StringComparison.OrdinalIgnoreCase))
                        {
                            _marketCategoryKey = key;
                            RefreshMarketFilter();
                        }
                    }
                    else
                    {
                        _marketCategoryOpen = false;
                    }
                    Render();
                }
                else if (_marketSortOpen)                     // 排序菜单展开：选中或点空处关闭
                {
                    if (_hoveredMarketSortIndex >= 0 && _hoveredMarketSortIndex < MarketSortOptions.Length)
                    {
                        _marketSortOpen = false;
                        if (_hoveredMarketSortIndex != _marketSortIndex)
                        {
                            _marketSortIndex = _hoveredMarketSortIndex;
                            RefreshMarketFilter();
                        }
                    }
                    else
                    {
                        _marketSortOpen = false;
                    }
                    Render();
                }
                else if (_hoveredMarketSortIndex == -2)       // 排序下拉按钮
                {
                    _marketSortOpen = true;
                    _marketCategoryOpen = false;
                    _marketSearchFocused = false;
                    Render();
                }
                else if (_hoveredMarketCategoryIndex == -2)   // 分类按钮
                {
                    _marketCategoryOpen = true;
                    _marketSortOpen = false;
                    _marketSearchFocused = false;
                    Render();
                }
                else if (_hoveredMarketUpdateAll)             // 一键更新全部：逐个进安装队列
                {
                    if (_marketSearchFocused) _marketSearchFocused = false;
                    StartUpdateAll();                          // 队列推进挂在渲染入口（KickUpdateAllQueue）
                    Render();
                }
                else if (_hoveredMarketRefresh)               // 刷新按钮：重新拉取市场数据
                {
                    if (_marketSearchFocused) _marketSearchFocused = false;
                    if (!MarketActiveFetching)                // 拉取中点了也不重入
                    {
                        if (_marketSourceDaozai)
                        {
                            _marketDaozaiTriedFetch = false;
                            _marketDaozaiError = "";
                        }
                        else
                        {
                            _marketTriedFetch = false;        // 放开 EnsureMarketData 的幂等闸
                            _marketError = "";
                        }
                        _marketScroll = 0;
                        if (_marketSourceDaozai) EnsureDaozaiData(); else EnsureMarketData();
                    }
                    Render();
                }
                else if (_hoveredMarketSource >= 0)           // 来源切换：NPS 原生（默认） / 岛仔兼容
                {
                    bool wantDaozai = _hoveredMarketSource == 1;
                    if (wantDaozai != _marketSourceDaozai)
                    {
                        _marketSourceDaozai = wantDaozai;
                        _marketCategoryKey = "all";
                        _marketSearch = "";
                        _marketSearchCaret = _marketSearchSelAnchor = 0;
                        _marketSortIndex = 0;
                        _marketScroll = 0;
                        _marketPlugins = wantDaozai ? _marketDaozaiPlugins : _marketNativePlugins;
                        RefreshMarketFilter();
                        if (wantDaozai) EnsureDaozaiData(); else EnsureMarketData();
                        _marketHint = "";
                        _marketHintIsError = false;
                    }
                    Render();
                }
                else if (_hoveredMarketChk)                   // 「只看已安装」复选框
                {
                    _marketOnlyInstalled = !_marketOnlyInstalled;
                    RefreshMarketFilter();
                    Render();
                }
                else if (IsInMarketSearchBox())               // 搜索框：聚焦，交给 WM_CHAR / IME 输入
                {
                    //    用户能看到光标却打不出字。
                    if (_hwnd != IntPtr.Zero) Win32.SetFocus(_hwnd);
                    if (TryGetCursorClientPos(out int sx, out _)) _marketSearchCaret = MarketSearchIndexAtX(sx);
                    _marketSearchSelAnchor = _marketSearchCaret;
                    _marketSearchViewFrozen = MarketSearchViewStart();
                    _marketSearchDragging = true;
                    _marketSearchFocused = true;
                    Render();
                }
                else if (_hoveredMarketInstall != -1)
                {
                    if (_marketSearchFocused) { _marketSearchFocused = false; Render(); }
                    var mp = GetMarketAt(_hoveredMarketInstall);
                    if (mp != null) StartMarketInstall(mp);
                }
                else if (_hoveredMarketUninstall != -1)
                {
                    // 不要一边弹确认、一边直接执行。
                    if (_marketSearchFocused) { _marketSearchFocused = false; }
                    var mp = GetMarketAt(_hoveredMarketUninstall);
                    if (mp != null) UninstallMarketPlugin(mp);   // 内部会刷新列表 + Render
                }
                else if (_hoveredMarketDetail != -1)
                {
                    if (_marketSearchFocused) { _marketSearchFocused = false; Render(); }
                    // 详情按钮 = 官网插件市场的对应插件详情页（plugins.php?id=...）。
                    // 本地详情弹窗只剩「岛上的推荐通知」那一条入口在用。
                    var mp = GetMarketAt(_hoveredMarketDetail);
                    if (mp != null) OpenMarketPluginPage(mp);
                    Render();
                }
                else
                {
                    // 点空白：退出搜索聚焦
                    if (_marketSearchFocused) { _marketSearchFocused = false; Render(); }
                }
            }
        }
    }
}
