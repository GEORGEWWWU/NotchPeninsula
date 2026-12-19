using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32;
using SkiaSharp;

namespace NotchPeninsula
{
    /// <summary>
    /// 直接监听 Windows 通知数据库 <c>%LOCALAPPDATA%\Microsoft\Windows\Notifications\wpndatabase.db</c>
    /// （思路照搬 Wacisland <c>src/toast.rs</c>）：不依赖 WinRT 的 UserNotificationListener.GetNotificationsAsync 快照。
    ///
    /// 做法：
    ///   · 动态调用系统自带 winsqlite3.dll，只读打开 wpndatabase.db；低内存 PRAGMA（cache_size=-64、mmap_size=0），
    ///     查完立刻 sqlite3_release_memory；
    ///   · 后台线程每 300ms 只看 db / db-wal 的 (长度, 修改时间)，变了才按 Id &gt; lastId 增量查
    ///     Notification(Type='toast') JOIN NotificationHandler / HandlerAssets；
    ///   · Payload 里就是 Toast 的原始 XML：解析标题 / 正文 / 头像 / launch，再按 AUMID 补齐应用名；
    ///   · 应用图标仍走原有路线（AUMID → AppIconProvider / ToastAppIconFallback），头像直接用 Payload 的图片源
    ///     （走原共享缓存 ToastIconProvider，属主不归单条通知）。
    /// 覆盖不了的（库不存在 / winsqlite3 不可用 / 持续读失败）会通过 onFatal 通知上层回退轮询。
    /// </summary>
    internal sealed class ToastDatabaseSource : IDisposable
    {
        private const int SQLITE_OK = 0;
        private const int SQLITE_ROW = 100;
        private const int SQLITE_OPEN_READONLY = 0x0000_0001;

        private const int CheckIntervalMs = 300;
        private const int QueryFailFatalAfter = 20;     // 连续查库失败这么多次判不可用，回退轮询
        private const int QueryFailLogEvery = 20;       // 失败日志节流（每 20 次一条 WARN）

        private const string LogTag = "[通知数据库]";

        private readonly Action<ToastData> _onToast;
        private readonly Action _onActivity;
        private readonly Action<int, long> _onSnapshot;
        private readonly Action<string> _onFatal;

        private readonly ManualResetEventSlim _initSignal = new(false);
        private readonly CancellationTokenSource _cts = new();
        private Thread? _thread;

        private bool _started;
        private string _initError = "";
        private string _dbPath = "";
        private string _walPath = "";
        private long _lastId;
        private FileStamp _lastDbStamp;
        private FileStamp _lastWalStamp;
        private int _failStreak;
        private long _lastFailLogMs;
        private int _emitted;

        private readonly record struct FileStamp(long Length, long WriteTicks);

        private readonly record struct RawToastRow(
            long Id, string PrimaryId, string AssetDisplayName,
            string AssetIconUri, string AssetLaunchArgs, string Payload);

        internal ToastDatabaseSource(Action<ToastData> onToast, Action onActivity,
            Action<int, long> onSnapshot, Action<string> onFatal)
        {
            _onToast = onToast;
            _onActivity = onActivity;
            _onSnapshot = onSnapshot;
            _onFatal = onFatal;
        }

        /// <summary>启动后台线程并等首轮基线完成。失败返回 false 并给原因。</summary>
        internal bool Start(out string error)
        {
            _thread = new Thread(Run)
            {
                IsBackground = true,
                Name = "NPS-ToastDatabase",
            };
            _thread.Start();

            if (!_initSignal.Wait(3000))
            {
                error = "读取通知数据库超时";
                Dispose();
                return false;
            }
            if (!_started)
            {
                error = _initError.Length > 0 ? _initError : "通知数据库不可用";
                Dispose();
                return false;
            }
            error = "";
            return true;
        }

        private void Run()
        {
            bool signaled = false;
            try
            {
                string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                _dbPath = Path.Combine(local, "Microsoft", "Windows", "Notifications", "wpndatabase.db");
                _walPath = _dbPath + "-wal";

                if (!File.Exists(_dbPath))
                {
                    FailInit("找不到 wpndatabase.db");
                    signaled = true;
                    return;
                }

                if (!Sqlite.TryQueryMaxId(_dbPath, out long maxId, out string err))
                {
                    FailInit("查询通知数据库失败：" + err);
                    signaled = true;
                    return;
                }

                _lastId = maxId;
                _lastDbStamp = Stamp(_dbPath);
                _lastWalStamp = Stamp(_walPath);
                _started = true;
                _initSignal.Set();
                signaled = true;

                Logger.Info($"{LogTag} 监听已启动（wpndatabase.db，基线 Id={maxId}）");

                bool needBaselineReset = false;

                while (!_cts.IsCancellationRequested)
                {
                    _onActivity();

                    if (!NotchWindow.IsToastEnabled)
                    {
                        // 功能关着就不取通知；重新打开后按最新基线算，别把关闭期间的历史补弹出来
                        needBaselineReset = true;
                        Thread.Sleep(CheckIntervalMs);
                        continue;
                    }

                    if (needBaselineReset)
                    {
                        needBaselineReset = false;
                        RefreshBaseline();
                        _failStreak = 0;
                        Thread.Sleep(CheckIntervalMs);
                        continue;
                    }

                    var dbStamp = Stamp(_dbPath);
                    var walStamp = Stamp(_walPath);
                    if (dbStamp != _lastDbStamp || walStamp != _lastWalStamp)
                    {
                        if (!Sqlite.TryQueryNewToasts(_dbPath, _lastId, out var rows, out string qerr))
                        {
                            _failStreak++;
                            long nowMs = Environment.TickCount64;
                            if (_failStreak == 1 || _failStreak % QueryFailLogEvery == 0)
                            {
                                if (nowMs - _lastFailLogMs >= 5000 || _failStreak == 1)
                                {
                                    _lastFailLogMs = nowMs;
                                    Logger.Warn($"{LogTag} 读取新增通知失败（连续第 {_failStreak} 次）：{qerr}，将重试");
                                }
                            }

                            if (_failStreak >= QueryFailFatalAfter)
                            {
                                // 不更新 stamp：若库只是暂时被锁，下一轮还能重试到；持续失败则交给上层回退轮询
                                Logger.Warn($"{LogTag} 通知数据库持续不可用（连续 {_failStreak} 次），通知捕获改用轮询");
                                _onFatal?.Invoke("通知数据库持续不可用：" + qerr);
                                return;
                            }
                            Thread.Sleep(QueryRetryDelayMs(_failStreak));
                            continue;
                        }

                        // 查询成功才推进 stamp / 水位线：被锁/半写时下一拍仍会重查同一条
                        _lastDbStamp = dbStamp;
                        _lastWalStamp = walStamp;
                        _failStreak = 0;

                        if (rows.Count > 0)
                        {
                            EmitRows(rows);
                        }
                        else
                        {
                            // 文件变了（比如只读/写别的表、通知被清除）：同步一下水位线避免回退重放
                            if (Sqlite.TryQueryMaxId(_dbPath, out long curMax, out _) && curMax > _lastId)
                                _lastId = curMax;
                            _onSnapshot(0, _lastId);
                        }
                    }

                    Thread.Sleep(CheckIntervalMs);
                }
            }
            catch (Exception ex)
            {
                if (!signaled)
                {
                    FailInit($"{ex.GetType().Name}: {ex.Message}");
                }
                else
                {
                    Logger.Warn($"{LogTag} 监听线程异常退出：{ex.GetType().Name}: {ex.Message}");
                    if (!_cts.IsCancellationRequested) _onFatal?.Invoke(ex.Message);
                }
            }
            finally
            {
                if (!signaled)
                {
                    _initSignal.Set();
                }
            }
        }

        private static int QueryRetryDelayMs(int streak) => streak switch
        {
            <= 1 => 150,
            <= 5 => 300,
            _ => 600,
        };

        private void FailInit(string error)
        {
            _initError = error;
            if (!_initSignal.IsSet) _initSignal.Set();
        }

        private void RefreshBaseline()
        {
            if (Sqlite.TryQueryMaxId(_dbPath, out long maxId, out _))
                _lastId = maxId;
            _lastDbStamp = Stamp(_dbPath);
            _lastWalStamp = Stamp(_walPath);
            Logger.Info($"{LogTag} 已按当前通知库重置基线（Id={_lastId}）");
        }

        private void EmitRows(List<RawToastRow> rows)
        {
            foreach (var row in rows)
            {
                if (row.Id <= _lastId) continue;
                _lastId = row.Id;

                var toast = BuildToast(row);
                if (toast == null) continue;

                _emitted++;
                _onSnapshot(_emitted, _lastId);

                Logger.Info($"{LogTag} 捕获系统通知 -> 应用: {toast.AppName} ({toast.Aumid}), "
                    + $"标题: {toast.Title}, 内容: {toast.Body}, ID: {row.Id}");

                try { _onToast(toast); }
                catch (Exception ex) { Logger.Warn($"{LogTag} 上岛回调异常：{ex.GetType().Name}: {ex.Message}"); }
            }
        }

        private ToastData? BuildToast(RawToastRow row)
        {
            var parsed = ToastPayloadParser.Parse(row.Payload);
            if (parsed.Texts.Count == 0) return null;

            string title = parsed.Texts[0];
            string body = parsed.Texts.Count > 1 ? string.Join(" ", parsed.Texts.Skip(1)) : "";
            if (title.Length == 0 && body.Length == 0) return null;

            string primaryId = row.PrimaryId.Trim();
            string regName = "", regIcon = "";
            if (primaryId.Length > 0)
                (regName, regIcon) = LookupAumidRegistry(primaryId);

            string appName = FriendlyAppName(primaryId, row.AssetDisplayName, regName);

            string launch = parsed.Launch;
            if (launch.Length == 0) launch = row.AssetLaunchArgs;
            string launchUri = "";
            if (!string.IsNullOrWhiteSpace(launch)
                && (launch.Contains("://", StringComparison.Ordinal)
                    || string.Equals(parsed.ActivationType, "protocol", StringComparison.OrdinalIgnoreCase)))
                launchUri = launch.Trim();

            var toast = new ToastData
            {
                AppName = appName,
                Title = title,
                Body = body,
                ConversationName = parsed.Texts.Count > 1 ? ToastData.NormalizeText(parsed.Texts[1]) : "",
                Aumid = primaryId,
                LaunchUri = launchUri,
                NotificationId = (uint)Math.Max(0, Math.Min(int.MaxValue, row.Id)),
                ProcessName = primaryId.Length > 0 ? primaryId : appName,
            };

            // 头像：Payload 里 <image src="..."> 直接解（原来轮询模式只能靠 ToastAvatarProbe 回扫库才能拿到）
            if (!string.IsNullOrWhiteSpace(parsed.ImageSrc))
            {
                try
                {
                    var avatar = ToastIconProvider.Resolve(parsed.ImageSrc);
                    if (avatar != null) toast.Avatar = avatar;
                }
                catch (Exception ex)
                {
                    Logger.Debug($"{LogTag} 头像解析失败（{parsed.ImageSrc}）：{ex.GetType().Name}: {ex.Message}");
                }
            }

            // 应用图标：优先通知自带的 IconUri，其余仍走原来的 AUMID 图标路线（ResolveQuick + 后台 AppIconProvider）
            SKBitmap? icon = null;
            try
            {
                string iconUri = !string.IsNullOrWhiteSpace(row.AssetIconUri) ? row.AssetIconUri : regIcon;
                if (!string.IsNullOrWhiteSpace(iconUri))
                    icon = ToastIconProvider.Resolve(iconUri);
            }
            catch (Exception ex)
            {
                Logger.Debug($"{LogTag} IconUri 解析失败（{row.AssetIconUri}）：{ex.GetType().Name}: {ex.Message}");
            }
            if (icon != null)
            {
                toast.CustomIcon = icon;
                toast.OwnsCustomIcon = false;   // ToastIconProvider 共享缓存所有
            }
            try { ToastAppIconFallback.ResolveInBackground(toast); } catch { }

            return toast;
        }

        private static FileStamp Stamp(string path)
        {
            try
            {
                var fi = new FileInfo(path);
                return fi.Exists ? new FileStamp(fi.Length, fi.LastWriteTimeUtc.Ticks) : default;
            }
            catch
            {
                return default;
            }
        }

        private static (string Name, string Icon) LookupAumidRegistry(string primaryId)
        {
            if (primaryId.Trim().Length == 0) return ("", "");
            string sub = @"Software\Classes\AppUserModelId\" + primaryId.Trim();
            string name = ReadReg(Registry.CurrentUser, sub, "DisplayName");
            if (name.Length == 0) name = ReadReg(Registry.LocalMachine, sub, "DisplayName");
            string icon = ReadReg(Registry.CurrentUser, sub, "IconUri");
            if (icon.Length == 0) icon = ReadReg(Registry.LocalMachine, sub, "IconUri");
            return (name, icon);
        }

        private static string ReadReg(RegistryKey root, string subKey, string valueName)
        {
            try
            {
                using var key = root.OpenSubKey(subKey, writable: false);
                return key?.GetValue(valueName) as string ?? "";
            }
            catch
            {
                return "";
            }
        }

        private static string FriendlyAppName(string primaryId, string assetName, string regName)
        {
            string asset = assetName?.Trim() ?? "";
            if (asset.Length > 0 && !asset.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase))
                return asset;

            string reg = regName?.Trim() ?? "";
            if (reg.Length > 0 && !reg.StartsWith("@", StringComparison.Ordinal))
                return reg;

            string raw = primaryId?.Trim() ?? "";
            if (raw.Length == 0) return "系统通知";

            string lower = raw.ToLowerInvariant();
            if (lower.Contains("wechat") || lower.Contains("weixin")) return "微信";
            if (lower.Contains("tencent.qq") || lower.EndsWith("\\qq.exe") || lower == "qq") return "QQ";
            if (lower.Contains("telegram")) return "Telegram";
            if (lower.Contains("sechealthui")) return "Windows 安全中心";
            if (lower.Contains("microsoft.windows.shell") || lower.Contains("explorer")) return "Windows";
            if (lower.Contains("msedge")) return "Edge";
            if (lower.Contains("chrome")) return "Chrome";
            if (lower.Contains("discord")) return "Discord";
            if (lower.Contains("cloudmusic")) return "网易云音乐";

            // 同级规则照 Wac：取最后一段路径/包标识，去掉 .exe，'_' 前截断，再取 '.' 后短名
            string tail = raw;
            int cut = tail.LastIndexOfAny(['\\', '/', '!']);
            if (cut >= 0) tail = tail[(cut + 1)..];
            if (tail.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)) tail = tail[..^4];
            int us = tail.IndexOf('_');
            if (us >= 0) tail = tail[..us];
            int dot = tail.LastIndexOf('.');
            string shortName = (dot >= 0 ? tail[(dot + 1)..] : tail).Trim();
            if (shortName.Length == 0 || shortName.StartsWith('{')) return "系统通知";
            return shortName;
        }

        public void Dispose()
        {
            try { _cts.Cancel(); } catch { }
            try { _thread?.Join(300); } catch { }
            _initSignal.Dispose();
            _cts.Dispose();
        }

        // ── Toast Payload（原始 XML）解析：照 Wacisland parse_toast_xml ──

        private readonly record struct ParsedToast(
            List<string> Texts, string ImageSrc, bool ImageCircle,
            string Launch, string ActivationType);

        private static class ToastPayloadParser
        {
            internal static ParsedToast Parse(string? xml)
            {
                var texts = new List<string>();
                string launch = "", activationType = "";
                string? avatarSrc = null, fallbackImg = null;
                bool avatarCircle = true;

                xml ??= "";

                int pos = xml.IndexOf("<toast", StringComparison.OrdinalIgnoreCase);
                if (pos >= 0)
                {
                    int end = xml.IndexOf('>', pos);
                    if (end > pos)
                    {
                        string tag = xml.Substring(pos, end - pos);
                        launch = Attr(tag, "launch");
                        activationType = Attr(tag, "activationType");
                    }
                }

                int cursor = 0;
                while (true)
                {
                    int start = xml.IndexOf("<text", cursor, StringComparison.OrdinalIgnoreCase);
                    if (start < 0) break;
                    cursor = start + 5;
                    int tagEnd = xml.IndexOf('>', cursor);
                    if (tagEnd < 0) break;
                    if (tagEnd > 0 && xml[tagEnd - 1] == '/') { cursor = tagEnd + 1; continue; }
                    cursor = tagEnd + 1;
                    int close = xml.IndexOf("</text>", cursor, StringComparison.OrdinalIgnoreCase);
                    if (close < 0) break;
                    string inner = Unescape(xml.Substring(cursor, close - cursor).Trim());
                    if (inner.Length > 0) texts.Add(inner);
                    cursor = close + 7;
                }

                int imgCursor = 0;
                while (true)
                {
                    int start = xml.IndexOf("<image", imgCursor, StringComparison.OrdinalIgnoreCase);
                    if (start < 0) break;
                    int tagEnd = xml.IndexOf('>', start + 6);
                    if (tagEnd < 0) break;
                    string tag = xml.Substring(start + 6, tagEnd - start - 6);
                    imgCursor = tagEnd + 1;
                    string src = Attr(tag, "src");
                    if (src.Length == 0) continue;
                    string placement = Attr(tag, "placement");
                    string crop = Attr(tag, "hint-crop");
                    if (string.Equals(placement, "appLogoOverride", StringComparison.OrdinalIgnoreCase))
                    {
                        avatarSrc = src;
                        avatarCircle = !string.Equals(crop, "none", StringComparison.OrdinalIgnoreCase);
                        break;
                    }
                    if (fallbackImg == null
                        && !string.Equals(placement, "hero", StringComparison.OrdinalIgnoreCase))
                        fallbackImg = src;
                }

                return new ParsedToast(texts, avatarSrc ?? fallbackImg ?? "", avatarCircle, launch, activationType);
            }

            private static string Attr(string tag, string attr)
            {
                string? v = AttrWith(tag, attr, '"');
                if (v != null) return v;
                return AttrWith(tag, attr, '\'') ?? "";
            }

            private static string? AttrWith(string tag, string attr, char quote)
            {
                string needle = attr + "=" + quote;
                int at = 0;
                while (true)
                {
                    at = tag.IndexOf(needle, at, StringComparison.OrdinalIgnoreCase);
                    if (at < 0) return null;
                    int prev = at - 1;
                    if (prev < 0 || char.IsWhiteSpace(tag[prev]))
                    {
                        int valStart = at + needle.Length;
                        int valEnd = tag.IndexOf(quote, valStart);
                        if (valEnd < 0) return null;
                        return Unescape(tag.Substring(valStart, valEnd - valStart));
                    }
                    at += needle.Length;
                }
            }

            private static string Unescape(string s) => s
                .Replace("&amp;", "&")
                .Replace("&lt;", "<")
                .Replace("&gt;", ">")
                .Replace("&quot;", "\"")
                .Replace("&apos;", "'")
                .Replace("&#39;", "'");
        }

        // ── winsqlite3 只读访问：照 Wac WinSqlite（动态加载 + 低内存 PRAGMA + release_memory） ──

        private static class Sqlite
        {
            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_open_v2", CallingConvention = CallingConvention.Cdecl)]
            private static extern int sqlite3_open_v2(byte[] filename, out IntPtr db, int flags, IntPtr vfs);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_close", CallingConvention = CallingConvention.Cdecl)]
            private static extern int sqlite3_close(IntPtr db);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_prepare_v2", CallingConvention = CallingConvention.Cdecl)]
            private static extern int sqlite3_prepare_v2(IntPtr db, byte[] sql, int nByte, out IntPtr stmt, out IntPtr tail);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_step", CallingConvention = CallingConvention.Cdecl)]
            private static extern int sqlite3_step(IntPtr stmt);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_finalize", CallingConvention = CallingConvention.Cdecl)]
            private static extern int sqlite3_finalize(IntPtr stmt);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_int64", CallingConvention = CallingConvention.Cdecl)]
            private static extern long sqlite3_column_int64(IntPtr stmt, int col);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_text", CallingConvention = CallingConvention.Cdecl)]
            private static extern IntPtr sqlite3_column_text(IntPtr stmt, int col);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_column_bytes", CallingConvention = CallingConvention.Cdecl)]
            private static extern int sqlite3_column_bytes(IntPtr stmt, int col);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_busy_timeout", CallingConvention = CallingConvention.Cdecl)]
            private static extern int sqlite3_busy_timeout(IntPtr db, int ms);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_exec", CallingConvention = CallingConvention.Cdecl)]
            private static extern int sqlite3_exec(IntPtr db, byte[] sql, IntPtr callback, IntPtr arg, out IntPtr errmsg);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_errmsg", CallingConvention = CallingConvention.Cdecl)]
            private static extern IntPtr sqlite3_errmsg(IntPtr db);

            [DllImport("winsqlite3.dll", EntryPoint = "sqlite3_release_memory", CallingConvention = CallingConvention.Cdecl)]
            private static extern int sqlite3_release_memory(int n);

            private static bool Open(string path, out IntPtr db, out string error)
            {
                db = IntPtr.Zero;
                error = "";
                try
                {
                    byte[] pathBytes = Encoding.UTF8.GetBytes(path + "\0");
                    int rc = sqlite3_open_v2(pathBytes, out db, SQLITE_OPEN_READONLY, IntPtr.Zero);
                    if (rc != SQLITE_OK || db == IntPtr.Zero)
                    {
                        error = $"打开失败 rc={rc}";
                        if (db != IntPtr.Zero) { sqlite3_close(db); db = IntPtr.Zero; }
                        return false;
                    }
                    sqlite3_busy_timeout(db, 150);
                    try
                    {
                        byte[] pragma = Encoding.ASCII.GetBytes("PRAGMA cache_size=-64;PRAGMA mmap_size=0;\0");
                        sqlite3_exec(db, pragma, IntPtr.Zero, IntPtr.Zero, out _);
                    }
                    catch { }
                    return true;
                }
                catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException
                    or BadImageFormatException or TypeInitializationException)
                {
                    error = "winsqlite3.dll 不可用";
                    return false;
                }
            }

            private static void Close(IntPtr db)
            {
                if (db == IntPtr.Zero) return;
                try { sqlite3_close(db); } catch { }
                try { sqlite3_release_memory(int.MaxValue); } catch { }
            }

            private static string ErrorOf(IntPtr db, int rc)
            {
                string msg = "";
                try
                {
                    if (db != IntPtr.Zero)
                    {
                        IntPtr p = sqlite3_errmsg(db);
                        if (p != IntPtr.Zero) msg = Marshal.PtrToStringUTF8(p) ?? "";
                    }
                }
                catch { }
                return msg.Length > 0 ? $"rc={rc} {msg}" : $"rc={rc}";
            }

            internal static bool TryQueryMaxId(string dbPath, out long maxId, out string error)
            {
                maxId = 0;
                error = "";
                if (!Open(dbPath, out IntPtr db, out error)) return false;
                IntPtr stmt = IntPtr.Zero;
                try
                {
                    byte[] sql = Encoding.UTF8.GetBytes(
                        "SELECT COALESCE(MAX(Id), 0) FROM Notification WHERE Type = 'toast'\0");
                    int rc = sqlite3_prepare_v2(db, sql, -1, out stmt, out _);
                    if (rc != SQLITE_OK || stmt == IntPtr.Zero)
                    {
                        error = "查询最大 Id： " + ErrorOf(db, rc);
                        return false;
                    }
                    rc = sqlite3_step(stmt);
                    if (rc == SQLITE_ROW)
                    {
                        maxId = sqlite3_column_int64(stmt, 0);
                        return true;
                    }
                    error = "查询最大 Id 无结果： " + ErrorOf(db, rc);
                    return false;
                }
                catch (Exception ex)
                {
                    error = $"{ex.GetType().Name}: {ex.Message}";
                    return false;
                }
                finally
                {
                    if (stmt != IntPtr.Zero) try { sqlite3_finalize(stmt); } catch { }
                    Close(db);
                }
            }

            internal static bool TryQueryNewToasts(string dbPath, long afterId,
                out List<RawToastRow> rows, out string error)
            {
                rows = new List<RawToastRow>();
                error = "";
                if (!Open(dbPath, out IntPtr db, out error)) return false;
                IntPtr stmt = IntPtr.Zero;
                try
                {
                    string sqlText =
                        "SELECT n.Id, COALESCE(h.PrimaryId, ''), " +
                        "COALESCE((SELECT a.AssetValue FROM HandlerAssets a WHERE a.HandlerId = n.HandlerId AND a.AssetKey = 'DisplayName' LIMIT 1), ''), " +
                        "COALESCE((SELECT a.AssetValue FROM HandlerAssets a WHERE a.HandlerId = n.HandlerId AND a.AssetKey = 'IconUri' LIMIT 1), ''), " +
                        "COALESCE((SELECT a.AssetValue FROM HandlerAssets a WHERE a.HandlerId = n.HandlerId AND a.AssetKey = 'LaunchArgs' LIMIT 1), ''), " +
                        "COALESCE(CAST(n.Payload AS TEXT), '') " +
                        "FROM Notification n " +
                        "LEFT JOIN NotificationHandler h ON n.HandlerId = h.RecordId " +
                        $"WHERE n.Type = 'toast' AND n.Id > {afterId} " +
                        "ORDER BY n.Id ASC LIMIT 8\0";
                    byte[] sql = Encoding.UTF8.GetBytes(sqlText);
                    int rc = sqlite3_prepare_v2(db, sql, -1, out stmt, out _);
                    if (rc != SQLITE_OK || stmt == IntPtr.Zero)
                    {
                        error = "查询新增通知：" + ErrorOf(db, rc);
                        return false;
                    }

                    while (true)
                    {
                        rc = sqlite3_step(stmt);
                        if (rc == SQLITE_ROW)
                        {
                            rows.Add(new RawToastRow(
                                sqlite3_column_int64(stmt, 0),
                                ColumnText(stmt, 1),
                                ColumnText(stmt, 2),
                                ColumnText(stmt, 3),
                                ColumnText(stmt, 4),
                                ColumnText(stmt, 5)));
                        }
                        else if (rc == SQLITE_OK || rc == 101) // SQLITE_DONE
                        {
                            break;
                        }
                        else
                        {
                            error = "遍历新增通知：" + ErrorOf(db, rc);
                            return false;
                        }
                    }
                    return true;
                }
                catch (Exception ex)
                {
                    error = $"{ex.GetType().Name}: {ex.Message}";
                    return false;
                }
                finally
                {
                    if (stmt != IntPtr.Zero) try { sqlite3_finalize(stmt); } catch { }
                    Close(db);
                }
            }

            private static string ColumnText(IntPtr stmt, int col)
            {
                try
                {
                    IntPtr ptr = sqlite3_column_text(stmt, col);
                    if (ptr == IntPtr.Zero) return "";
                    int len = sqlite3_column_bytes(stmt, col);
                    if (len <= 0) return "";
                    byte[] buf = new byte[len];
                    Marshal.Copy(ptr, buf, 0, len);
                    return Encoding.UTF8.GetString(buf);
                }
                catch
                {
                    return "";
                }
            }
        }
    }
}
