using System.IO;
using System.IO.Compression;   // ZipFile.ExtractToDirectory：UseWPF 工程的隐式 using 里没有它
using System.Text.Json;
using SkiaSharp;
using NotchPeninsula.Plugins;
using ComTypes = System.Runtime.InteropServices.ComTypes;

namespace NotchPeninsula
{
    public partial class ConsoleWindow
    {
        // ---- 插件中心：把 DLL 或插件包（ZIP）拖进来即安装 ----
        //
        // 两种来源分开收：dll 走既有的 Import（单个文件复制到 plugins 根目录），
        // zip 当「插件包」装进 plugins\<名字>\ 子目录 —— 带附属文件的插件
        //（比如 NpsMediaCdp 需要 dll + helper exe）只能这样整包装。

        private readonly List<string> _pluginDropDlls = new();

        private readonly List<string> _pluginDropZips = new();

        private bool _pluginDropHovering;

        // 拖到「JS 插件兼容」页的 zip：按岛仔插件导入（装进 plugins\js），不跳页签、不进插件中心
        private bool _jsDropMode;

        private bool _jsDropHovering;

        private Win32.IDropTarget? _pluginDropTarget;

        private string _pluginHint = "";

        private bool _pluginHintIsError;

        private SKRect GetPluginDropZone()
            => new SKRect(CONTENT_L, TITLE_BAR_HEIGHT + CARD_TOP_Y, WIDTH - CONTENT_RM, ContentBottom);

        // 登记 / 注销

        private void SetupPluginDropTarget()
        {
            try
            {
                if (_pluginDropTarget != null || _hwnd == IntPtr.Zero) return;

                if (!Win32.EnsureOleInitialized())
                {
                    Logger.Warn("[PluginCenter] OLE 不可用，拖入安装插件已禁用");
                    return;
                }

                var target = new ConsoleDropTarget(this);
                int hr = Win32.RegisterDragDrop(_hwnd, target);
                if (hr != 0)
                {
                    Logger.Warn($"[PluginCenter] RegisterDragDrop 失败：0x{hr:X8}，拖入 DLL 已禁用");
                    return;
                }

                _pluginDropTarget = target;
                Logger.Info("[PluginCenter] 拖放目标已就绪（插件中心可拖入 DLL / ZIP）");
            }
            catch (Exception ex)
            {
                Logger.Error("[PluginCenter] 拖放登记异常", ex);
            }
        }

        private void RevokePluginDropTarget()
        {
            if (_pluginDropTarget == null) return;
            _pluginDropTarget = null;
            try { Win32.RevokeDragDrop(_hwnd); } catch { /* 窗口已销毁 */ }
        }

        internal bool HandlePluginDragEnter(ComTypes.IDataObject? dataObj, Win32.POINT screenPt)
        {
            _pluginHint = "";          // 新一次拖入开始，上一次的结果提示先清掉
            _pluginDropDlls.Clear();
            _pluginDropZips.Clear();

            var files = DropPayload.ReadFileDrop(dataObj);
            foreach (var f in files)
            {
                if (string.IsNullOrWhiteSpace(f)) continue;

                if (PluginManager.IsPluginDll(f)) _pluginDropDlls.Add(f);
                else if (PluginManager.IsPluginPackage(f)) _pluginDropZips.Add(f);
            }
            if (_pluginDropDlls.Count == 0 && _pluginDropZips.Count == 0) return false;

            // JS 兼容页：zip 落在这一页 = 「导入岛仔插件」，装进 plugins\js，不跳页签。
            // 只有包根目录带 plugin.json 的才算岛仔包；普通原生插件包仍然走下面插件中心那套。
            if (_selectedTab == 10 && _pluginDropZips.Count > 0 && _pluginDropDlls.Count == 0
                && _jsConfirmRemoveId.Length == 0 && !JsConfigOpen
                && _pluginDropZips.TrueForAll(NotchPeninsula.JsCompat.IslandPackage.LooksLikeIslandPackage))
            {
                _jsDropMode = true;
                return UpdateJsDropHover(screenPt);
            }

            // 任意页签拖入都自动跳到插件中心：拖 DLL 进来就是奔着导入去的，
            // 不然用户得先松手、再自己切页签。切页签的收尾跟点侧栏走同一套。
            if (_selectedTab != 6)
            {
                // 模态弹窗开着就别抢页签：结论还没被确认，跳走就等于把它吃掉。
                if (IsConfirmDialogOpen) return false;

                _selectedTab = 6;
                CloseMarketDialog();
                _marketCategoryOpen = false;
                _marketSearchFocused = false;
                CloseAllDropdowns();
                Render();   // 悬停态可能不变（false→false），SetPluginDropHovering 不会替这里重绘
            }

            return UpdatePluginDropHover(screenPt);
        }

        internal bool HandlePluginDragOver(Win32.POINT screenPt)
        {
            if (_pluginDropDlls.Count == 0 && _pluginDropZips.Count == 0) return false;
            return _jsDropMode ? UpdateJsDropHover(screenPt) : UpdatePluginDropHover(screenPt);
        }

        internal void HandlePluginDragLeave()
        {
            _pluginDropDlls.Clear();
            _pluginDropZips.Clear();
            _jsDropMode = false;
            SetPluginDropHovering(false);
            SetJsDropHovering(false);
        }

        internal bool HandlePluginDrop(Win32.POINT screenPt)
        {
            bool jsMode = _jsDropMode;
            bool accepted = jsMode
                ? _pluginDropZips.Count > 0 && UpdateJsDropHover(screenPt)
                : (_pluginDropDlls.Count > 0 || _pluginDropZips.Count > 0) && UpdatePluginDropHover(screenPt);

            var dlls = _pluginDropDlls.ToList();
            var zips = _pluginDropZips.ToList();
            _pluginDropDlls.Clear();
            _pluginDropZips.Clear();
            _jsDropMode = false;
            SetPluginDropHovering(false);   // 松手即收官：高亮立刻开始淡出，不必等下一次状态轮询
            SetJsDropHovering(false);

            if (!accepted) return false;

            if (jsMode) { ImportJsCompatZips(zips); return true; }

            if (dlls.Count > 0) ImportPluginDlls(dlls);
            if (zips.Count > 0) ImportPluginZips(zips);
            return true;
        }

        // ---- 拖到 JS 兼容页：导入岛仔插件 ----

        private bool UpdateJsDropHover(Win32.POINT screenPt)
        {
            bool hover = false;
            if (_selectedTab == 10 && TryScreenToClientDips(screenPt, out float x, out float y))
                hover = GetPluginDropZone().Contains(x, y);

            SetJsDropHovering(hover);
            return hover;
        }

        private void SetJsDropHovering(bool hover)
        {
            if (_jsDropHovering == hover) return;
            _jsDropHovering = hover;
            Render();
        }

        /// <summary>把拖进来的包逐个导入岛仔插件目录（走 <see cref="NotchPeninsula.JsCompat.JsCompatService.Import"/>）。</summary>
        private void ImportJsCompatZips(List<string> zips)
        {
            try
            {
                int okCount = 0;
                string lastMsg = "";
                foreach (string path in zips)
                {
                    var (ok, msg) = NotchPeninsula.JsCompat.JsCompatService.Instance.Import(path);
                    lastMsg = msg;
                    if (ok) okCount++;
                    Logger.Info($"[JsCompat] 拖入导入 {Path.GetFileName(path)}：{(ok ? "成功" : "失败")} — {msg}");
                }

                bool allOk = okCount == zips.Count;
                SetJsCompatHint(allOk
                    ? $"已导入 {zips.Count} 个 JS 插件"
                    : (lastMsg.Length > 0 ? lastMsg : "导入失败"), !allOk);

                // 拖进来没成功要立刻说清原因，只留一行红字太容易被当成"没反应"
                if (!allOk)
                    ShowJsError("导入失败",
                        (lastMsg.Length > 0 ? lastMsg : "这个包没能装进来") + $"\n成功 {okCount} / {zips.Count}");
            }
            catch (Exception ex)
            {
                Logger.Error("[JsCompat] 拖入导入异常", ex);
                SetJsCompatHint("导入失败：" + ex.Message, true);
            }
        }

        // 悬停判定与动画

        private bool TryScreenToClientDips(Win32.POINT screenPt, out float x, out float y)
        {
            x = 0; y = 0;
            if (_hwnd == IntPtr.Zero) return false;
            if (!Win32.GetWindowRect(_hwnd, out var rect)) return false;
            x = (screenPt.x - rect.Left) / _dpiScale;
            y = (screenPt.y - rect.Top) / _dpiScale;
            return true;
        }

        private bool UpdatePluginDropHover(Win32.POINT screenPt)
        {
            bool hover = false;
            if (_selectedTab == 6 && TryScreenToClientDips(screenPt, out float x, out float y))
                hover = GetPluginDropZone().Contains(x, y);

            SetPluginDropHovering(hover);
            return hover;
        }

        private void SetPluginDropHovering(bool hover)
        {
            if (_pluginDropHovering == hover) return;
            _pluginDropHovering = hover;
            Render();   // 静态反馈：状态一变就立刻重绘，没有动画、也不需要定时器
        }

        // 导入

        private void ImportPluginDlls(List<string> dlls)
        {
            try
            {
                var mgr = PluginManager.Instance;
                int okCount = 0;
                string lastMsg = "";
                string lastFailed = "";
                PluginFailureKind lastFailure = PluginFailureKind.Other;

                foreach (var path in dlls)
                {
                    var (ok, msg, failure) = mgr.Import(path);
                    lastMsg = msg;
                    if (ok) okCount++;
                    else { lastFailure = failure; lastFailed = Path.GetFileName(path); }
                    Logger.Info($"[PluginCenter] 拖入导入 {Path.GetFileName(path)}：{(ok ? "成功" : "失败")} — {msg}");
                }

                // 卡片头只说结论，原因交给弹窗（一行小字塞不下，也读不清）
                _pluginHint = okCount == dlls.Count ? "" : "导入失败";
                _pluginHintIsError = okCount != dlls.Count;

                ResetPluginHover();
                RefreshPluginView();
                if (okCount != dlls.Count) ReportPluginLoadFailure(lastFailure, lastFailed, render: false);
                Render();
            }
            catch (Exception ex)
            {
                Logger.Error("[PluginCenter] 拖入导入插件异常", ex);
            }
        }

        // ---- 拖入 ZIP：当「插件包」整包装进 plugins\<名字>\ ----

        private void ImportPluginZips(List<string> zips)
        {
            try
            {
                int okCount = 0;
                string lastMsg = "";
                string lastFailed = "";
                PluginFailureKind lastFailure = PluginFailureKind.Other;

                foreach (string path in zips)
                {
                    var (ok, msg, failure) = InstallPluginPackage(path);
                    lastMsg = msg;
                    if (ok) okCount++;
                    else { lastFailure = failure; lastFailed = Path.GetFileName(path); }
                    Logger.Info($"[PluginCenter] 拖入安装 {Path.GetFileName(path)}：{(ok ? "成功" : "失败")} — {msg}");
                }

                _pluginHint = okCount == zips.Count ? "" : "安装失败";
                _pluginHintIsError = okCount != zips.Count;

                ResetPluginHover();
                RefreshPluginView();
                if (okCount != zips.Count) ReportPluginLoadFailure(lastFailure, lastFailed, render: false);
                Render();
            }
            catch (Exception ex)
            {
                Logger.Error("[PluginCenter] 拖入安装插件包异常", ex);
            }
        }

        /// <summary>
        /// 把一个 zip 当插件包装进 <c>plugins\&lt;名字&gt;\</c>。按钮「导入插件」选中 zip 时也走这里。
        /// 与「导入单个 dll」的区别：包里的<b>所有文件</b>（dll、附属 exe、说明）一起落进同一个子目录 ——
        /// 宿主按「与目录同名」或 plugin.json 指定的 dll 加载它，插件要用的附属文件就躺在旁边。
        /// </summary>
        private (bool Ok, string Message, PluginFailureKind Failure) InstallPluginPackage(string zipPath)
        {
            string? extractDir = null;

            try
            {
                if (!PluginManager.IsPluginPackage(zipPath))
                    return (false, PluginManager.SupportedImportHint, PluginFailureKind.UnsupportedFile);

                extractDir = Path.Combine(Path.GetTempPath(), "NotchPeninsula", "drop",
                    "x_" + Guid.NewGuid().ToString("N")[..8]);
                if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
                ZipFile.ExtractToDirectory(zipPath, extractDir);

                // 压缩时多套一层文件夹很常见（选中文件夹右键压缩），所以要往下找真正装着 dll 的那层
                string root = FindPackageRoot(extractDir);
                if (root.Length == 0) return (false, "包内没有找到 .dll", PluginFailureKind.NotAPlugin);

                string name = ResolvePackageName(root, zipPath);
                string target = Path.Combine(PluginManager.Instance.PluginsRoot, name);

                // 同一个插件可能还装在另一个目录里（插件改过 Id / 目录名，或用户手工复制过）。
                // 只按「目标目录同名」找旧版本的话，旧目录永远匹配不上 —— 装完就是新旧两份并存，
                // 用户看到的是「新版装上了，旧版还留着」。所以按「插件 Id / 主 dll 名」把其它副本一并卸掉。
                string packageId = ReadPackagePluginId(root);
                string mainDll = FindSingleDllName(root);
                foreach (var dup in PluginManager.Instance.FindOtherCopies(target, packageId, mainDll))
                {
                    Logger.Info($"[PluginCenter] 安装 {Path.GetFileName(zipPath)}：先移除同一插件的旧副本 "
                        + $"{dup.Key}（{dup.RootDir}）");
                    PluginManager.Instance.Remove(dup);
                }

                // 同名旧版本先卸掉：不卸会一直占着文件，覆盖会失败
                var old = PluginManager.Instance.Entries.FirstOrDefault(e =>
                    string.Equals(e.RootDir, target, StringComparison.OrdinalIgnoreCase));
                if (old != null) PluginManager.Instance.Remove(old);

                if (Directory.Exists(target)) Directory.Delete(target, true);
                Directory.CreateDirectory(target);

                foreach (string f in Directory.GetFiles(root, "*", SearchOption.AllDirectories))
                {
                    string dst = Path.Combine(target, Path.GetFileName(f));
                    if (!string.Equals(f, dst, StringComparison.OrdinalIgnoreCase)) File.Copy(f, dst, true);
                }

                PluginManager.Instance.Refresh();
                var fresh = PluginManager.Instance.Entries.FirstOrDefault(e =>
                    string.Equals(e.RootDir, target, StringComparison.OrdinalIgnoreCase));
                if (fresh == null) return (false, "包内未找到可加载的插件", PluginFailureKind.NotAPlugin);

                return PluginManager.Instance.LoadAfterInstall(fresh)
                    ? (true, "", PluginFailureKind.None)
                    : (false, "已安装但加载失败：" + fresh.Error, fresh.Failure);
            }
            catch (Exception ex)
            {
                return (false, ex.Message, PluginFailureKind.Other);
            }
            finally
            {
                try
                {
                    if (extractDir != null && Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
                }
                catch { /* 临时目录删不掉不影响安装结果 */ }
            }
        }

        /// <summary>找到包内真正放着 dll 的那一层（先看根，再看一层子目录，都没有才往深里找）。</summary>
        private static string FindPackageRoot(string dir)
        {
            if (Directory.GetFiles(dir, "*.dll").Length > 0) return dir;

            foreach (string sub in Directory.GetDirectories(dir))
            {
                if (Directory.GetFiles(sub, "*.dll").Length > 0) return sub;
            }

            // 多套了两三层（foo/bar/plugin.dll）也认：用户压缩时怎么套是他的自由，不该让他重新打包。
            foreach (string sub in Directory.GetDirectories(dir))
            {
                string deep = FindPackageRoot(sub);
                if (deep.Length > 0) return deep;
            }
            return "";
        }

        /// <summary>装进哪个目录名：优先 plugin.json 的 id，其次 dll 文件名，最后退回 zip 名。</summary>
        private static string ResolvePackageName(string root, string zipPath)
        {
            string id = ReadPackagePluginId(root);
            if (id.Length > 0) return SanitizeDirName(id);

            var dlls = Directory.GetFiles(root, "*.dll");
            if (dlls.Length > 0) return Path.GetFileNameWithoutExtension(dlls[0]);

            return SanitizeDirName(Path.GetFileNameWithoutExtension(zipPath));
        }

        /// <summary>读包内 plugin.json 声明的插件 Id；没有这个文件 / 读坏了就返回空串。</summary>
        private static string ReadPackagePluginId(string root)
        {
            string manifest = Path.Combine(root, "plugin.json");
            if (!File.Exists(manifest)) return "";

            try
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(manifest));
                return doc.RootElement.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
            }
            catch { return ""; /* 清单坏了不致命：目录名还有 dll / zip 名两条退路 */ }
        }

        /// <summary>
        /// 包内只有一个 dll 时返回它的文件名，多个（带依赖）返回空串 —— 多 dll 的包不拿文件名判重，
        /// 否则可能把恰好同名的依赖当成「同一个插件」。
        /// </summary>
        private static string FindSingleDllName(string root)
        {
            var dlls = Directory.GetFiles(root, "*.dll");
            return dlls.Length == 1 ? Path.GetFileName(dlls[0]) : "";
        }

        private static string SanitizeDirName(string name)
        {
            foreach (char c in Path.GetInvalidFileNameChars()) name = name.Replace(c, '_');
            return name.Length > 0 ? name : "Plugin";
        }
    }

internal sealed class ConsoleDropTarget : Win32.IDropTarget
{
    private readonly ConsoleWindow _window;

    internal ConsoleDropTarget(ConsoleWindow window) => _window = window;

    public int DragEnter(ComTypes.IDataObject dataObj, uint grfKeyState, Win32.POINT pt, ref uint pdwEffect)
    {
        pdwEffect = Win32.DROPEFFECT_NONE;
        if (_window.HandlePluginDragEnter(dataObj, pt)) pdwEffect = Win32.DROPEFFECT_COPY;
        return 0;
    }

    public int DragOver(uint grfKeyState, Win32.POINT pt, ref uint pdwEffect)
    {
        pdwEffect = Win32.DROPEFFECT_NONE;
        if (_window.HandlePluginDragOver(pt)) pdwEffect = Win32.DROPEFFECT_COPY;
        return 0;
    }

    public int DragLeave()
    {
        _window.HandlePluginDragLeave();
        return 0;
    }

    public int Drop(ComTypes.IDataObject dataObj, uint grfKeyState, Win32.POINT pt, ref uint pdwEffect)
    {
        pdwEffect = Win32.DROPEFFECT_NONE;
        if (_window.HandlePluginDrop(pt)) pdwEffect = Win32.DROPEFFECT_COPY;
        return 0;
    }
}
}