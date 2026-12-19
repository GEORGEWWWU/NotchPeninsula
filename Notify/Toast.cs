using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Diagnostics;
using SkiaSharp;

namespace NotchPeninsula
{
    public class ToastNotificationListener : IDisposable
    {
        private UserNotificationListener? _listener;
        private uint _lastNotificationId;
        private bool _initialized;

        // 轮询诊断的"上一次状态"。
        private string _lastPollDiag = "";

        // 心跳诊断用于区分无新通知和轮询停滞。
        // 按轮次计：兜底 1s 时约 30s 一条，兜底 5s 时约 2.5 分钟一条。
        private const int HeartbeatRounds = 30;
        private const long SlowPollWarnMs = 3000;    // 单次取快照超过这个耗时就在日志里点出来（60s 节流）
        private long _lastSlowPollWarnMs;
        private int _pollRounds;
        private int _lastSnapshotCount = -1;
        private uint _lastSnapshotMaxId;

        // 水位线辅助：记录已接受快照里最大的通知创建时间（UTC ticks），用于识别「通知中心清空 / ID 计数器重置」后的新通知。
        private long _lastAcceptedCreationTicks;
        private long _emptyObservedUtcTicks;
        // 最近一次真实读到「至少一条通知」的时间：读到非空 = 权限确实可用，用来压掉未打包场景 GetAccessStatus 的假阴性误报。
        private static long _lastSnapshotNonEmptyMs;

        private long _lastSnapshotUtcTicks;
        private long _lastPollAttemptUtcTicks;
        public long LastSnapshotUtcTicks => System.Threading.Volatile.Read(ref _lastSnapshotUtcTicks);
        public long LastPollAttemptUtcTicks => System.Threading.Volatile.Read(ref _lastPollAttemptUtcTicks);

        private const int SeenIdCapacity = 512;
        private readonly HashSet<uint> _seenIds = new();
        private readonly Queue<uint> _seenIdOrder = new();

        private const int PollTimeoutMs = 8000;        // 单次取快照超时
        private const int RecoverRetryMs = 60_000;     // 判定失效后，每 60s 重连一次
        private const int RecoverFailLogMinutes = 10;  // 重连连续失败时，最多每 10 分钟落一条 WARN
        private int _pollInFlight;                     // 0/1：同一时刻只允许一个取快照调用在飞
        private bool _pollSuspended;                   // 通道已判死：常规轮询暂停，只试重连
        private DateTime _nextRecoverUtc;
        private DateTime _lastRecoverFailLogUtc;
        private int _recoverAttempts;

        // ---- 自适应轮询（2026-11-29 引入，2026-12-19 按可用性验收调整）----
        // 本机实测单次取快照 3.0~3.9s，以前每 2s 催一次 + 慢快照按 cost+2s 退避，
        // 一轮拖到 5~8s 才看到新通知（最大体验损耗）。现在：
        //   · NotificationChanged 能订阅（有包身份）就「事件立即取 + 5s 兜底」；
        //   · 订阅不上（未打包必然抛 0x80070490）就走「1s 兜底 + 1s 定时器」循环：
        //     in-flight 保护保证同一时刻只有一个 GetNotificationsAsync 在飞，取完下一拍立刻再取，
        //     不再按 cost 退避；实际延迟 ≈ 单次快照耗时 + ≤1s 间隔。
        private const int PollFallbackIdleMs = 5_000;    // 事件可用：兜底间隔
        private const int PollFallbackActiveMs = 1_000;  // 事件不可用：1s 连续轮询
        private int _fallbackPollMs = PollFallbackActiveMs;
        private long _nextPollDueTicks;          // Environment.TickCount64
        private volatile bool _pollKicked;       // NotificationChanged 来过，允许提前取
        private bool _notificationEventHooked;
        // 运行时环境标记：未打包进程订阅 NotificationChanged 必抛 0x80070490，记一次后续不再尝试/刷日志
        private static bool _eventUnsupportedByEnvironment;

        private System.Net.HttpListener? _httpListener;

        // 数据库直读模式（默认）：后台线程盯 wpndatabase.db/-wal；_usingDatabase=true 时定时轮询空转。
        private ToastDatabaseSource? _dbSource;
        private volatile bool _usingDatabase;

        public event Action<ToastData>? OnToastDetected;

        /// <summary>
        /// 当前进程是否拥有系统通知访问权限。未打包桌面进程依赖用户在
        /// 「设置 → 隐私和安全性 → 通知」里打开「允许桌面应用访问通知」；查询失败按已授权处理，避免误报。
        /// </summary>
        public static bool IsNotificationAccessAllowed()
        {
            // 数据库直读不依赖 WinRT 隐私权限：只要数据库监听活着就视为可用，不弹权限提示条。
            if (ToastCaptureConfig.UseDatabase && ToastCaptureConfig.DatabaseActive) return true;

            // 真实读到过至少一条通知 = 访问权限确实可用：覆盖未打包场景 GetAccessStatus 的假阴性，
            // 避免打开设置页时下面这条提示误报。60s 内有效（轮询正常时会被持续刷新）。
            long evidence = System.Threading.Volatile.Read(ref _lastSnapshotNonEmptyMs);
            if (evidence > 0 && Environment.TickCount64 - evidence <= 60_000) return true;

            try
            {
                return UserNotificationListener.Current.GetAccessStatus() == UserNotificationListenerAccessStatus.Allowed;
            }
            catch (Exception ex)
            {
                Logger.Debug($"[通知权限] 查询访问权限失败：{ex.GetType().Name}: {ex.Message}");
                return true;   // 查不出来就不提醒，别误报
            }
        }
        
        public async Task<(bool Success, string Message)> InitializeAsync()
        {
            StartHttpServer(); // 启动本地Http服务
            ToastCaptureConfig.Changed += OnCaptureModeChanged;

            if (ToastCaptureConfig.UseDatabase)
            {
                if (TryStartDatabaseCapture(out string dbError))
                    return (true, "通知数据库监听已启动");
                Logger.Warn($"[通知数据库] 启动失败（{dbError}），自动回退轮询");
            }
            return await InitializeWinRtAsync(resetBaseline: false).ConfigureAwait(false);
        }

        private bool TryStartDatabaseCapture(out string error)
        {
            StopDatabaseCapture();
            var src = new ToastDatabaseSource(
                onToast: toast =>
                {
                    Volatile.Write(ref _lastSnapshotUtcTicks, DateTime.UtcNow.Ticks);
                    if (!string.IsNullOrEmpty(toast.Title) || !string.IsNullOrEmpty(toast.Body))
                        Volatile.Write(ref _lastSnapshotNonEmptyMs, Environment.TickCount64);
                    OnToastDetected?.Invoke(toast);
                },
                onActivity: () => Volatile.Write(ref _lastPollAttemptUtcTicks, DateTime.UtcNow.Ticks),
                onSnapshot: (count, maxId) =>
                {
                    _lastSnapshotCount = count;
                    _lastSnapshotMaxId = (uint)Math.Clamp(maxId, 0, uint.MaxValue);
                    Volatile.Write(ref _lastSnapshotUtcTicks, DateTime.UtcNow.Ticks);
                    if (count > 0) Volatile.Write(ref _lastSnapshotNonEmptyMs, Environment.TickCount64);
                },
                onFatal: OnDatabaseFatal);

            if (!src.Start(out error))
            {
                src.Dispose();
                ToastCaptureConfig.DatabaseActive = false;
                return false;
            }
            _dbSource = src;
            _usingDatabase = true;
            ToastCaptureConfig.DatabaseActive = true;
            return true;
        }

        private void StopDatabaseCapture()
        {
            _usingDatabase = false;
            ToastCaptureConfig.DatabaseActive = false;
            var src = System.Threading.Interlocked.Exchange(ref _dbSource, null);
            if (src != null)
            {
                try { src.Dispose(); } catch { }
            }
        }

        private void OnDatabaseFatal(string error)
        {
            if (!_usingDatabase) return;
            _ = Task.Run(async () =>
            {
                if (!_usingDatabase) return;
                StopDatabaseCapture();
                Logger.Warn($"[通知数据库] 数据库不可用，自动回退轮询：{error}");
                var (ok, msg) = await InitializeWinRtAsync(resetBaseline: true).ConfigureAwait(false);
                if (!ok) Logger.Warn($"[通知轮询] 回退初始化失败：{msg}");
            });
        }

        private void OnCaptureModeChanged()
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    if (ToastCaptureConfig.UseDatabase)
                    {
                        if (_usingDatabase) return;
                        if (TryStartDatabaseCapture(out string err))
                        {
                            Logger.Info("[通知捕获] 已切换到数据库直读");
                            return;
                        }
                        Logger.Warn($"[通知数据库] 启动失败（{err}），自动回退轮询");
                    }
                    else
                    {
                        if (!_usingDatabase)
                        {
                            // 已经在轮询：无需重建基线
                            return;
                        }
                        StopDatabaseCapture();
                        Logger.Info("[通知捕获] 已切换到轮询");
                    }
                    var (ok, msg) = await InitializeWinRtAsync(resetBaseline: true).ConfigureAwait(false);
                    if (!ok) Logger.Warn($"[通知轮询] 切换后初始化失败：{msg}");
                }
                catch (Exception ex)
                {
                    Logger.Warn($"[通知捕获] 切换模式异常：{ex.GetType().Name}: {ex.Message}");
                }
            });
        }

        private async Task<(bool Success, string Message)> InitializeWinRtAsync(bool resetBaseline)
        {
            try
            {
                _listener ??= UserNotificationListener.Current;
                if (resetBaseline)
                {
                    _initialized = false;
                    _lastNotificationId = 0;
                    _lastAcceptedCreationTicks = 0;
                    _emptyObservedUtcTicks = 0;
                    _pollSuspended = false;
                    _recoverAttempts = 0;
                    _lastPollDiag = "";
                    _seenIds.Clear();
                    _seenIdOrder.Clear();
                }

                // 必须在第一次 await 之前挂事件：await 之后续体会落到线程池（MTA），
                // 而 UserNotificationListener 是 STA 亲和的对象，从 MTA 订阅会抛 COMException
                // （本机实测就是这样，导致事件驱动从未生效、只能靠定时轮询）。
                HookNotificationEvent();
                
                var accessStatus = await _listener.RequestAccessAsync().AsTask().ConfigureAwait(false);
                
                if (accessStatus == UserNotificationListenerAccessStatus.Allowed)
                {
                    var (timedOut, notifications, error) = await GetSnapshotAsync(PollTimeoutMs).ConfigureAwait(false);
                    if (timedOut)
                    {
                        LogPollDiag($"初始化取快照超时（>{PollTimeoutMs} ms），先启动轮询，交由重连逻辑处理", true);
                    }
                    else if (error != null)
                    {
                        // 启动首轮失败：保持 _initialized=false，下一轮成功时按基线处理、不把历史通知当新通知弹上岛
                        Logger.Warn($"[通知轮询] 初始化取快照异常：{error.GetType().Name}: {error.Message}");
                    }
                    else if (notifications != null)
                    {
                        // 把启动时已存在的 ID 都记为"见过"：否则它们会被回退护栏误判成"从未见过的新 ID"。
                        RememberSeenIds(notifications);
                        if (notifications.Count > 0)
                        {
                            _lastNotificationId = notifications.Max(n => n.Id);
                            _lastAcceptedCreationTicks = MaxCreationTicks(notifications);
                            _lastSnapshotCount = notifications.Count;
                            _lastSnapshotMaxId = _lastNotificationId;
                            System.Threading.Volatile.Write(ref _lastSnapshotNonEmptyMs, Environment.TickCount64);
                            System.Threading.Volatile.Write(ref _lastSnapshotUtcTicks, DateTime.UtcNow.Ticks);
                        }
                        else
                        {
                            _lastSnapshotCount = 0;
                            _emptyObservedUtcTicks = DateTime.UtcNow.Ticks;
                        }
                        _initialized = true;
                    }

                    // 初始化这一枪已经取过快照了；下一次交给兜底轮询，除非期间有事件。
                    _nextPollDueTicks = Environment.TickCount64 + _fallbackPollMs;
                    return (true, "通知访问权限已获取");
                }
                else
                {
                    return (false, $"无法获取通知访问权限: {accessStatus}，请前往 设置 > 隐私和安全性 > 通知 允许此应用访问通知");
                }
            }
            catch (Exception ex)
            {
                return (false, $"初始化失败: {ex.Message}");
            }
        }

        private void StartHttpServer()
        {
            System.Net.HttpListener? listener = null;
            try
            {
                listener = new System.Net.HttpListener();
                listener.Prefixes.Add("http://127.0.0.1:47300/api/activities/");
                listener.Start();

                _httpListener = listener;

                byte[] okRes = System.Text.Encoding.UTF8.GetBytes("{\"ok\":true}");

                Task.Run(async () =>
                {
                    while (listener.IsListening)
                    {
                        System.Net.HttpListenerContext? ctx = null;
                        try
                        {
                            ctx = await listener.GetContextAsync();
                            if (ctx.Request.HttpMethod == "POST")
                            {
                                string rawJson;
                                using (var reader = new System.IO.StreamReader(ctx.Request.InputStream))
                                    rawJson = await reader.ReadToEndAsync();

                                using var doc = ParseBody(rawJson);
                                var root = doc.RootElement;

                                string appName = root.TryGetProperty("kind", out var k) ? k.GetString() ?? "手机消息" : "手机消息";
                                string title = root.TryGetProperty("title", out var t) ? t.GetString() ?? "" : "";
                                string body = root.TryGetProperty("subtitle", out var s) ? s.GetString() ?? "" : "";

                                string iconSpec = ReadStringProp(root, "icon", "iconUrl");

                                // 头像与图标是两条独立通道：有头像时头像出场，预设 icon 只在没头像时才显示。
                                string avatarSpec = ReadStringProp(root, "avatar", "avatarUrl", "avatar_url", "head");

                                Logger.Info($"[HTTP接口] 收到发送端消息推送到灵动岛 -> 类型: {appName}, 标题: {title}, 内容: {body}, "
                                          + $"头像: {ToastIconProvider.Describe(avatarSpec)}, 图标: {ToastIconProvider.Describe(iconSpec)}");

                                var toast = new ToastData
                                {
                                    AppName = appName,
                                    Title = title,
                                    Body = body,
                                    ProcessName = "PostForwarder",
                                    // 赋予动态 ID，强制让 Renderer 更新文本缓存
                                    NotificationId = (uint)Environment.TickCount
                                };

                                OnToastDetected?.Invoke(toast);

                                // 先起头像的解析：它优先级最高，让它在预览窗口里更早到位。
                                ToastIconProvider.ResolveInBackground(avatarSpec, bmp => toast.Avatar = bmp);
                                ToastIconProvider.ResolveInBackground(iconSpec, bmp => toast.CustomIcon = bmp);
                            }

                            ctx.Response.StatusCode = 200;
                            ctx.Response.ContentType = "application/json";
                            ctx.Response.ContentLength64 = okRes.Length;
                            await ctx.Response.OutputStream.WriteAsync(okRes, 0, okRes.Length);
                        }
                        catch (Exception ex)
                        {
                            if (listener.IsListening) Logger.Error("[HTTP接口] 消息解析或处理异常", ex);
                            else Logger.Debug($"[HTTP接口] 监听已停止，接收循环退出：{ex.GetType().Name}");

                            try { if (ctx != null) ctx.Response.StatusCode = 500; } catch { }
                        }
                        finally
                        {
                            try { ctx?.Response.Close(); } catch { }
                        }
                    }
                });

                Logger.Info("[HTTP接口] 本地 47300 端口监听已启动，等待接收手机消息...");
            }
            catch (Exception ex)
            {
                Logger.Error("[HTTP接口] 端口监听启动失败 (可能被占用)", ex);
                try { listener?.Close(); } catch { }
                _httpListener = null;
            }
        }

        public void Dispose()
        {
            ToastCaptureConfig.Changed -= OnCaptureModeChanged;
            StopDatabaseCapture();
            // 先摘事件：NotificationChanged 是系统级回调，留着会继续往已关闭的实例里投递。
            if (_notificationEventHooked && _listener != null)
            {
                try { _listener.NotificationChanged -= OnNotificationChanged; } catch { }
                _notificationEventHooked = false;
            }

            var listener = System.Threading.Interlocked.Exchange(ref _httpListener, null);
            if (listener != null)
            {
                try { listener.Stop(); } catch { }
                try { listener.Close(); } catch { }
                Logger.Info("[HTTP接口] 本地监听已停止");
            }
            _listener = null;
        }

        // 事件只负责「叫醒」：真正的取数仍走 FetchLatestNotificationAsync（in-flight 保护不会并发）。
        private void OnNotificationChanged(UserNotificationListener sender, UserNotificationChangedEventArgs args)
        {
            _pollKicked = true;
            // 不在事件回调里同步再调同一个 WinRT API（有重入风险）：丢到线程池立刻发起一轮，
            // 不等下一拍定时器，立刻发起一轮。取数本身多快取决于系统通知平台。
            System.Threading.ThreadPool.QueueUserWorkItem(static state =>
            {
                var self = (ToastNotificationListener)state!;
                _ = self.FetchLatestNotificationAsync();
            }, this);
        }

        private void HookNotificationEvent()
        {
            if (_notificationEventHooked || _eventUnsupportedByEnvironment || _listener == null) return;
            try
            {
                _listener.NotificationChanged += OnNotificationChanged;
                _notificationEventHooked = true;
                _fallbackPollMs = PollFallbackIdleMs;
            }
            catch (Exception ex)
            {
                // 订阅失败不算致命：退回短间隔定时轮询。
                _fallbackPollMs = PollFallbackActiveMs;
                if (ex.HResult == unchecked((int)0x80070490))
                {
                    // 未打包桌面进程没有包身份是预期状态：NotificationChanged 不可用，只试这一次，不打 WARN 刷日志
                    _eventUnsupportedByEnvironment = true;
                    Logger.Info("[通知轮询] 当前进程无包身份，NotificationChanged 事件不可用（0x80070490），改用定时轮询");
                }
                else
                {
                    Logger.Warn($"[通知轮询] 订阅 NotificationChanged 失败（0x{ex.HResult:X8}），改用定时轮询：{ex.GetType().Name}: {ex.Message}");
                }
            }
        }

        // 解析 HTTP 请求体。**先按合法 JSON 直接解析**：标准转义（\uXXXX / \n / \"）必须原样交给
        // 解析器 —— 以前无条件把每个反斜杠翻倍，于是 Python json.dumps 默认转义的「MSP测试」
        // 会变成字面文本 MSP\u6d4b\u8bd5。只有解析失败（发送端发了 \N 这类非法转义）才退回
        // 原来那套暴力修复；仍然失败就往上抛记 500，与修复前对待坏输入的行为完全一致。
        private static System.Text.Json.JsonDocument ParseBody(string rawJson)
        {
            try
            {
                return System.Text.Json.JsonDocument.Parse(rawJson);
            }
            catch (System.Text.Json.JsonException)
            {
                string repaired = rawJson.Replace("\\", "\\\\").Replace("\\\\\"", "\\\"");
                return System.Text.Json.JsonDocument.Parse(repaired);
            }
        }

        private static string ReadStringProp(System.Text.Json.JsonElement root, params string[] names)
        {
            try
            {
                foreach (string name in names)
                {
                    if (root.TryGetProperty(name, out var v) && v.ValueKind == System.Text.Json.JsonValueKind.String
                        && !string.IsNullOrWhiteSpace(v.GetString()))
                        return v.GetString()!;
                }
                return string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private void LogPollDiag(string diag, bool isError = false)
        {
            if (diag == _lastPollDiag) return;
            _lastPollDiag = diag;
            if (isError) Logger.Warn($"[通知轮询] {diag}");
            else Logger.Info($"[通知轮询] {diag}");
        }

        private void RememberSeenId(uint id)
        {
            if (!_seenIds.Add(id)) return;
            _seenIdOrder.Enqueue(id);
            while (_seenIdOrder.Count > SeenIdCapacity) _seenIds.Remove(_seenIdOrder.Dequeue());
        }

        private void RememberSeenIds(IReadOnlyList<UserNotification>? list)
        {
            if (list == null) return;
            for (int i = 0; i < list.Count; i++)
            {
                uint id;
                try { id = list[i].Id; } catch { continue; }
                RememberSeenId(id);
            }
        }

        /// <summary>通知创建时间（UTC ticks）；个别通知读取会抛（已被系统撤走），失败返回 0。</summary>
        private static long SafeCreationTicks(UserNotification notification)
        {
            try { return notification.CreationTime.UtcDateTime.Ticks; }
            catch { return 0; }
        }

        private static long MaxCreationTicks(IReadOnlyList<UserNotification> list)
        {
            long max = 0;
            for (int i = 0; i < list.Count; i++)
            {
                long t = SafeCreationTicks(list[i]);
                if (t > max) max = t;
            }
            return max;
        }

        private static UserNotification PickNewestByCreation(IReadOnlyList<UserNotification> list)
        {
            UserNotification best = list[0];
            long bestTicks = SafeCreationTicks(best);
            for (int i = 1; i < list.Count; i++)
            {
                long t = SafeCreationTicks(list[i]);
                if (t > bestTicks) { bestTicks = t; best = list[i]; }
            }
            return best;
        }

        private async Task<(bool TimedOut, IReadOnlyList<UserNotification>? Result, Exception? Error)> GetSnapshotAsync(int timeoutMs)
        {
            var listener = _listener;
            if (listener == null) return (false, null, null);

            try
            {
                var op = listener.GetNotificationsAsync(NotificationKinds.Toast);
                var opTask = op.AsTask();
                var finished = await Task.WhenAny(opTask, Task.Delay(timeoutMs)).ConfigureAwait(false);
                if (finished != opTask)
                {
                    // 超时：先取消底层 WinRT 操作再放手。以前只是把 Task 搁置不管，
                    // 慢的时候会留一串还在飞的系统调用，通知平台那边一直有活干。
                    try { op.Cancel(); } catch { }
                    _ = opTask.ContinueWith(static t => _ = t.Exception,
                        CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
                    return (true, null, null);
                }
                return (false, await opTask.ConfigureAwait(false), null);
            }
            catch (Exception ex)
            {
                return (false, null, ex);
            }
        }

        private async Task TryRecoverAsync()
        {
            _nextRecoverUtc = DateTime.UtcNow.AddMilliseconds(RecoverRetryMs);
            _recoverAttempts++;

            var listener = _listener;
            if (listener == null) return;

            UserNotificationListenerAccessStatus access;
            try { access = listener.GetAccessStatus(); }
            catch (Exception ex)
            {
                access = UserNotificationListenerAccessStatus.Unspecified;
                Logger.Warn($"[通知轮询] 重连前读取访问权限失败：{ex.GetType().Name}: {ex.Message}");
            }

            if (access != UserNotificationListenerAccessStatus.Allowed)
            {
                try
                {
                    var accessTask = listener.RequestAccessAsync().AsTask();
                    var done = await Task.WhenAny(accessTask, Task.Delay(PollTimeoutMs)).ConfigureAwait(false);
                    if (done != accessTask) { LogRecoverFailure($"重新申请访问权限超时（>{PollTimeoutMs} ms）"); return; }
                    access = await accessTask.ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    LogRecoverFailure($"重新申请访问权限异常：{ex.GetType().Name}: {ex.Message}");
                    return;
                }
            }

            var (timedOut, notifications, error) = await GetSnapshotAsync(PollTimeoutMs).ConfigureAwait(false);
            if (timedOut) { LogRecoverFailure($"重连后取快照仍超时（>{PollTimeoutMs} ms）"); return; }
            if (error != null) { LogRecoverFailure($"重连后取快照异常：{error.GetType().Name}: {error.Message}"); return; }
            if (notifications == null) { LogRecoverFailure("重连后仍未取到快照"); return; }

            uint maxId = notifications.Count > 0 ? notifications.Max(n => n.Id) : 0;
            _initialized = true;
            _lastSnapshotCount = notifications.Count;
            _lastSnapshotMaxId = maxId;
            System.Threading.Volatile.Write(ref _lastSnapshotUtcTicks, DateTime.UtcNow.Ticks);

            RememberSeenIds(notifications);
            if (notifications.Count > 0)
            {
                // 重连后以当前快照为新基线：断链期间积压的通知不补弹，只保证后续新通知正常捕获
                _lastNotificationId = maxId;
                _lastAcceptedCreationTicks = MaxCreationTicks(notifications);
                _emptyObservedUtcTicks = 0;
                System.Threading.Volatile.Write(ref _lastSnapshotNonEmptyMs, Environment.TickCount64);
            }
            else
            {
                _lastNotificationId = 0;
                _lastAcceptedCreationTicks = 0;
                _emptyObservedUtcTicks = DateTime.UtcNow.Ticks;
                _seenIds.Clear();
                _seenIdOrder.Clear();
            }

            _pollSuspended = false;
            _lastPollDiag = "";   // 恢复后允许再落一条诊断（正常运行时的"快照为空/未前进"）
            Logger.Info($"[通知轮询] 重连成功（access={access}，第 {_recoverAttempts} 次尝试），水位线重置为 {_lastNotificationId}，恢复轮询");
            _recoverAttempts = 0;
        }

        private void LogRecoverFailure(string reason)
        {
            var now = DateTime.UtcNow;
            if (now - _lastRecoverFailLogUtc < TimeSpan.FromMinutes(RecoverFailLogMinutes))
            {
                Logger.Debug($"[通知轮询] 重连失败：{reason}");
                return;
            }
            _lastRecoverFailLogUtc = now;
            Logger.Warn($"[通知轮询] 重连失败（第 {_recoverAttempts} 次）：{reason}；通道仍不可用，{RecoverRetryMs / 1000}s 后重试");
        }

        public async Task<(ToastData? Data, string? Message)> FetchLatestNotificationAsync()
        {
            // 先记"发起时刻"：渲染循环里的看门狗靠它判"轮询还在不在跑"（哪怕这一轮取不到数据）。
            System.Threading.Volatile.Write(ref _lastPollAttemptUtcTicks, DateTime.UtcNow.Ticks);

            // 数据库直读模式：不碰 WinRT 轮询（后台 ToastDatabaseSource 线程负责捕获并回调上岛）。
            if (_usingDatabase) return (null, null);

            // 自适应节流：没到点、也没事件，就让这一轮空转。定时器每 1s 敲一次、
            // 兜底也是 1s：in-flight 串行下取完下一拍就继续取（见字段区说明）。
            long gateTicks = Environment.TickCount64;
            bool kicked = _pollKicked;
            if (!kicked && gateTicks < System.Threading.Volatile.Read(ref _nextPollDueTicks))
                return (null, null);

            if (_listener == null)
            {
                LogPollDiag("监听器未初始化，本轮没有取通知", true);
                return (null, "监听器未初始化");
            }
            if (NotchWindow.IsToastEnabled == false)
            {
                LogPollDiag("通知监听已被禁用（设置里关掉了系统消息通知）");
                return (null, "通知监听已被禁用");
            }
            if (++_pollRounds % HeartbeatRounds == 0)
            {
                var snapshotTicks = LastSnapshotUtcTicks;
                var agoText = snapshotTicks == 0
                    ? "从未"
                    : $"{(DateTime.UtcNow - new DateTime(snapshotTicks, DateTimeKind.Utc)).TotalSeconds:F0} 秒前";
                Logger.Info($"[通知轮询] 心跳：上次读到快照 {agoText}，count={_lastSnapshotCount}，maxId={_lastSnapshotMaxId}，"
                          + $"通道状态={(_pollSuspended ? $"已失效(重连中，第 {_recoverAttempts} 次)" : "正常")}");
            }

            if (_pollSuspended)
            {
                if (DateTime.UtcNow >= _nextRecoverUtc) await TryRecoverAsync().ConfigureAwait(false);
                return (null, "通知通道疑似失效，等待重连");
            }

            if (System.Threading.Interlocked.CompareExchange(ref _pollInFlight, 1, 0) != 0)
            {
                LogPollDiag("上一次取快照仍未返回，本轮跳过");
                return (null, null);   // 保留 _pollKicked：这一轮取完下一拍立刻补取事件带来的新通知
            }
            _pollKicked = false;

            int nextDelayMs = _fallbackPollMs;
            try
            {
                long startedTicks = Environment.TickCount64;
                var (timedOut, notifications, error) = await GetSnapshotAsync(PollTimeoutMs).ConfigureAwait(false);

                if (timedOut)
                {
                    LogPollDiag($"取快照超时（>{PollTimeoutMs} ms）：判定通知通道失效，转入重连", true);
                    _pollSuspended = true;
                    await TryRecoverAsync().ConfigureAwait(false);
                    return (null, "取快照超时");
                }
                if (error != null) throw error;

                _lastSnapshotCount = notifications?.Count ?? -1;
                _lastSnapshotMaxId = notifications is { Count: > 0 } ? notifications.Max(n => n.Id) : 0;
                System.Threading.Volatile.Write(ref _lastSnapshotUtcTicks, DateTime.UtcNow.Ticks);

                long cost = Environment.TickCount64 - startedTicks;
                if (cost > SlowPollWarnMs && Environment.TickCount64 - _lastSlowPollWarnMs >= 60_000)
                {
                    _lastSlowPollWarnMs = Environment.TickCount64;
                    Logger.Warn($"[通知轮询] 本次取快照耗时 {cost} ms（60s 内同类只记一条）"
                        + $"（发起线程={System.Threading.Thread.CurrentThread.GetApartmentState()}）");
                }

                if (notifications == null || notifications.Count == 0)
                {
                    // 这里必须区分两种"空"：通知中心本来就空（正常），
                    UserNotificationListenerAccessStatus access;
                    try { access = _listener.GetAccessStatus(); }
                    catch (Exception ex) { access = UserNotificationListenerAccessStatus.Unspecified; Logger.Warn($"[通知轮询] 读取访问权限失败：{ex.GetType().Name}: {ex.Message}"); }

                    LogPollDiag(
                        access == UserNotificationListenerAccessStatus.Allowed
                            ? "快照为空（通知中心当前没有通知），访问权限正常"
                            : $"快照为空且访问权限异常（GetAccessStatus={access}），通知会被静默丢弃",
                        access != UserNotificationListenerAccessStatus.Allowed);

                    // 成功的空快照 = 通知中心已清空：水位线归零、清空已见 ID；记下观察时刻，
                    // 之后只把「创建时间晚于这一刻」的通知当新通知（防止瞬时假空恢复后把旧历史重新弹上岛）。
                    if (notifications != null)
                    {
                        bool hadState = _initialized && (_lastNotificationId != 0 || _seenIds.Count > 0);
                        _emptyObservedUtcTicks = DateTime.UtcNow.Ticks;
                        _lastAcceptedCreationTicks = 0;
                        if (_initialized)
                        {
                            _lastNotificationId = 0;
                            _seenIds.Clear();
                            _seenIdOrder.Clear();
                        }
                        if (hadState) Logger.Info("[通知轮询] 通知中心已清空：水位线与已见 ID 已重置，等待新通知");
                    }
                    return (null, null);
                }

                Volatile.Write(ref _lastSnapshotNonEmptyMs, Environment.TickCount64);

                // 单趟扫描：每轮只读 Id（轻量投影属性），顺便记已见 + 找最大 ID 对应通知。
                // 不再对整份列表跑 LINQ / 逐条读 CreationTime；AppInfo / Toast XML 只在「确实有新通知」时解析那一条。
                uint maxId = 0;
                UserNotification? latestNotif = null;
                for (int i = 0; i < notifications.Count; i++)
                {
                    var n = notifications[i];
                    uint id;
                    try { id = n.Id; } catch { continue; }
                    RememberSeenId(id);
                    if (id > maxId) { maxId = id; latestNotif = n; }
                }
                if (latestNotif == null || maxId == 0)
                {
                    LogPollDiag("快照里没有有效通知 ID，本轮忽略", true);
                    return (null, null);
                }

                if (!_initialized)
                {
                    _lastNotificationId = maxId;
                    _lastAcceptedCreationTicks = SafeCreationTicks(latestNotif);
                    _emptyObservedUtcTicks = 0;
                    _initialized = true;
                    return (null, "首次初始化完成");
                }

                UserNotification? candidate = null;

                if (_emptyObservedUtcTicks > 0)
                {
                    // 通知中心清空后的第一份非空快照（少见）：逐条比创建时间，只把晚于清空观察时刻的当新通知
                    long emptyAt = _emptyObservedUtcTicks;
                    _emptyObservedUtcTicks = 0;
                    var newestNotif = PickNewestByCreation(notifications);
                    long newestCreated = SafeCreationTicks(newestNotif);
                    bool fresh = newestCreated > emptyAt;
                    long maxCreated = MaxCreationTicks(notifications);
                    _lastNotificationId = maxId;
                    if (maxCreated > _lastAcceptedCreationTicks) _lastAcceptedCreationTicks = maxCreated;
                    if (fresh)
                    {
                        LogPollDiag($"通知中心清空后检测到新通知 maxId={maxId}", false);
                        candidate = newestNotif;
                    }
                    else
                    {
                        LogPollDiag("通知中心清空后首次快照只有旧通知（瞬时假空重放），不重复上岛", false);
                        return (null, null);
                    }
                }
                else if (maxId > _lastNotificationId)
                {
                    _lastNotificationId = maxId;
                    long created = SafeCreationTicks(latestNotif);
                    if (created > _lastAcceptedCreationTicks) _lastAcceptedCreationTicks = created;
                    candidate = latestNotif;
                }
                else if (maxId < _lastNotificationId)
                {
                    // 未观察到空的 ID 回退（少见）：计数器被重置。凭创建时间区分新通知 / 旧历史重放，
                    // 水位线一律跟随当前 maxId，避免旧水位线太高 + 低 ID 被 _seenIds 命中长期吞通知。
                    var newestNotif = PickNewestByCreation(notifications);
                    long newestCreated = SafeCreationTicks(newestNotif);
                    bool fresh = newestCreated > _lastAcceptedCreationTicks;
                    Logger.Info($"[通知轮询] 通知 ID 回退（maxId={maxId} < 水位线={_lastNotificationId}），"
                        + $"最新创建时间{(fresh ? "晚于" : "不晚于")}已接受基线，按{(fresh ? "新通知上岛" : "旧历史重放忽略")}处理并重置水位线");
                    _lastNotificationId = maxId;
                    long maxCreated = MaxCreationTicks(notifications);
                    if (maxCreated > _lastAcceptedCreationTicks) _lastAcceptedCreationTicks = maxCreated;
                    if (fresh) candidate = newestNotif;
                }
                else
                {
                    // maxId 与水位线相同：通常没新通知（每轮只比一个 uint）；只有创建时间比基线更新才算新通知
                    long created = SafeCreationTicks(latestNotif);
                    if (created > _lastAcceptedCreationTicks)
                    {
                        _lastAcceptedCreationTicks = created;
                        candidate = latestNotif;
                        Logger.Info($"[通知轮询] maxId={maxId} 与水位线相同但创建时间更新，按新通知上岛");
                    }
                    else
                    {
                        LogPollDiag($"快照未前进：maxId={maxId}，已记录水位线={_lastNotificationId}，本轮忽略");
                    }
                }

                if (candidate != null)
                {
                    var toastData = ExtractToastData(candidate);
                    if (toastData != null)
                    {
                        toastData.NotificationId = candidate.Id;
                        toastData.InternalNotification = candidate;
                        OnToastDetected?.Invoke(toastData);
                        return (toastData, null);
                    }
                }

                return (null, null);
            }
            catch (Exception ex)
            {
                LogPollDiag($"获取通知异常：{ex.GetType().Name}: {ex.Message}", true);
                return (null, $"获取通知失败: {ex.Message}");
            }
            finally
            {
                System.Threading.Volatile.Write(ref _nextPollDueTicks, Environment.TickCount64 + nextDelayMs);
                System.Threading.Interlocked.Exchange(ref _pollInFlight, 0);
            }
        }
        
        private ToastData? ExtractToastData(UserNotification notification)
        {
            // WinRT 投影访问器会对个别通知抛 TargetInvocationException（常见：通知在读到它之前
            // 已被系统/应用撤走）。外层 Message 永远是那句模板话，真因全在 InnerException ——
            // 逐段取数、逐段兜底，一个访问器炸掉不再连带丢掉整条通知可用的部分。
            string appName = "系统通知";
            string aumid = "";

            try
            {
                var appInfo = notification.AppInfo;
                appName = appInfo?.DisplayInfo?.DisplayName ?? appName;
                aumid = appInfo?.AppUserModelId ?? "";
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Toast] 读应用信息失败：{DescribeException(ex)}（ID: {notification.Id}），应用名用占位");
            }

            ToastData toast;
            try
            {
                var visual = notification.Notification?.Visual;

                if (visual == null)
                {
                    Logger.Warn($"[Toast] 提取失败：通知没有 Visual 内容（应用: {appName}, ID: {notification.Id}）");
                    return null;
                }

                var textElements = visual.GetBinding("ToastGeneric")?.GetTextElements();

                if (textElements == null || textElements.Count == 0)
                {
                    Logger.Warn($"[Toast] 提取失败：ToastGeneric 里没有文本元素（应用: {appName}, ID: {notification.Id}）");
                    return null;
                }

                toast = new ToastData
                {
                    AppName = appName,
                    Title = textElements[0]?.Text ?? "",
                    Body = string.Join(" ", textElements.Skip(1).Select(t => t.Text)),
                    // 单独留一份第 2 段：手机连接转发的微信通知里它就是会话名，
                    // 拼进 Body 之后就再也拆不干净了（名字本身可能带空格）。
                    ConversationName = textElements.Count > 1
                        ? ToastData.NormalizeText(textElements[1]?.Text) : "",
                    Aumid = aumid,
                    InternalNotification = notification,
                    NotificationId = notification.Id,
                    ProcessName = aumid.Length > 0 ? aumid : appName
                };
            }
            catch (Exception ex)
            {
                Logger.Warn($"[Toast] 提取异常：{DescribeException(ex)}（ID: {notification.Id}）");
                return null;
            }

            // 【本机修复】上游按「微信 / WeChat」文本匹配把整条通知无条件丢弃（return null）。
            // 手机连接（Phone Link）转发来的通知标题就是手机上的 App 名——「微信」「企业微信」——
            // 因此所有手机微信消息都被误杀，连正文都没机会读。现按用户要求彻底移除该过滤：
            // 手机转发与桌面端微信一视同仁全部放行，只留一行 INFO 便于日后排查。
            if (toast.Title.Contains("微信") || toast.Title.Contains("WeChat") ||
                toast.Body.Contains("微信") || toast.Body.Contains("WeChat"))
            {
                Logger.Info($"[Toast] 微信类通知已放行 -> 应用: {appName}, 标题: {toast.Title}, ID: {notification.Id}");
            }

            Logger.Info($"[Toast] 捕获系统通知 -> 应用: {appName} ({aumid}), 标题: {toast.Title}, 内容: {toast.Body}, ID: {notification.Id}");

            // 应用图标必须趁快照新鲜时就地取：InternalNotification 随时可能被系统撤走，
            // 拖到后台再读 AppInfo 大概率扑空 —— 这就是「部分应用图标读不到」的来源。
            try
            {
                var logo = Plugins.PluginDataBridge.TryGetAppLogo(toast);
                if (logo != null)
                {
                    toast.CustomIcon = logo;
                    toast.OwnsCustomIcon = true;   // 就地解码的私有位图：退场由宿主 Dispose
                }
                else
                {
                    // DisplayInfo 没给 logo（不少应用如此，尤其 AUMID 不带「!」段的）：
                    // 退到 AppIconProvider 的四级解析（shell:AppsFolder / 进程 exe 图标）。
                    ToastAppIconFallback.ResolveInBackground(toast);
                }
            }
            catch { }

            // toast 里的头像（QQ 聊天通知带的好友/群头像）WinRT 读不到，去通知库里取证；后台做，不挡轮询。
            ToastAvatarProbe.ResolveInBackground(toast);

            return toast;
        }

        // 把 TargetInvocationException 这类包装异常剥到内层真因，附上传入侧最上面几帧堆栈。
        private static string DescribeException(Exception ex)
        {
            var parts = new List<string>();
            for (var e = (Exception?)ex; e != null && parts.Count < 5; e = e.InnerException)
                parts.Add($"{e.GetType().Name}: {e.Message}");

            string frames = ex.InnerException?.StackTrace ?? ex.StackTrace ?? "";
            string top = string.Join(" | ", frames.Split('\n')
                .Select(l => l.Trim())
                .Where(l => l.StartsWith("   于 ") || l.StartsWith("at "))
                .Take(3));

            return top.Length > 0
                ? string.Join(" <- ", parts) + " @ " + top
                : string.Join(" <- ", parts);
        }

        public async Task ClearAllNotificationsAsync()
        {
            try
            {
                if (_listener != null)
                {
                    var notifications = await _listener.GetNotificationsAsync(NotificationKinds.Toast).AsTask().ConfigureAwait(false);
                    if (notifications != null)
                    {
                        for (int i = 0; i < notifications.Count; i++)
                        {
                            try
                            {
                                _listener.RemoveNotification(notifications[i].Id);
                            }
                            catch { }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"ClearNotifications error: {ex.Message}");
            }
        }

        public void RemoveNotificationById(uint notificationId)
        {
            if (_listener != null)
            {
                try
                {
                    _listener.RemoveNotification(notificationId);
                }
                catch (Exception ex)
                {
                    Debug.WriteLine($"删除通知失败: {ex.Message}");
                }
            }
        }
    }
    
    public class ToastData
    {
        private string _appName = "";
        private string _title = "";
        private string _body = "";

        public string AppName { get => _appName; set => _appName = NormalizeText(value); }
        public string Title { get => _title; set => _title = NormalizeText(value); }
        public string Body { get => _body; set => _body = NormalizeText(value); }
        public string Aumid { get; set; } = "";

        /// <summary>
        /// 通知自带的应用启动协议（QQ 是 <c>ntqq-notification://externalCommand?subcmd=openExternalWindow...</c>）。
        /// 由 <see cref="ToastAvatarProbe"/> 在查头像的同一趟里顺带填上。
        /// 点通知时优先用它交回给应用自己 —— QQ 关到托盘后窗口是「隐藏」态，
        /// 外部 ShowWindow 硬拽出来的只是一个不接收输入的僵界面，必须让 QQ 自己开。
        /// </summary>
        public string LaunchUri { get; set; } = "";

        /// <summary>
        /// ToastGeneric 的第 2 段文本。手机连接转发通知里它是「会话名 / 发送者」
        /// （微信通知：text[1]=周陀螺，text[2]=消息正文），上游把 text[1..] 全拼进 Body 了，
        /// 点岛要跳到对应会话时得留一份没被拼过的原文。其它通知该字段可能只是副标题，用不用由调用方判断。
        /// </summary>
        public string ConversationName { get; set; } = "";

        public uint NotificationId { get; set; }
        public UserNotification? InternalNotification { get; set; }
        public string ProcessName { get; set; } = "";

        public TimeSpan Duration { get; set; } = TimeSpan.FromSeconds(4);

        /// <summary>非 null = 系统感知事件条（专用绘制，不展示通知头像/按钮）。单条时的事件。</summary>
        public SystemAwarenessEvent? Awareness { get; set; }

        /// <summary>同一批横排展示的感知事件（≥1 条）。非 null 时优先于 <see cref="Awareness"/>。</summary>
        public List<SystemAwarenessEvent>? AwarenessBatch { get; set; }

        public Action? OnClick { get; set; }

        /// <summary>
        /// 右侧操作按钮的文字（如「拒收」）。空串 = 不画按钮。
        /// 命中区与绘制几何见 <see cref="Renderer.GetToastActionRect"/>。
        /// </summary>
        public string ActionLabel { get; set; } = "";

        /// <summary>右侧操作按钮的点击回调。点它不会触发 <see cref="OnClick"/>。</summary>
        public Action? OnAction { get; set; }

        public static string NormalizeText(string? text)
        {
            if (string.IsNullOrEmpty(text)) return "";
            var sb = new System.Text.StringBuilder(text.Length);
            bool pendingSpace = false;
            foreach (char c in text)
            {
                if (char.IsControl(c) || char.IsWhiteSpace(c))
                {
                    pendingSpace = sb.Length > 0;
                    continue;
                }
                if (pendingSpace) { sb.Append(' '); pendingSpace = false; }
                sb.Append(c);
            }
            return sb.ToString();
        }

        private SKBitmap? _customIcon;
        internal volatile bool IconsReleased;

        public SKBitmap? CustomIcon
        {
            get => Volatile.Read(ref _customIcon);
            set => Volatile.Write(ref _customIcon, value);
        }

        /// <summary>
        /// true = CustomIcon 是这条通知私有的就地解码 logo，展示结束由宿主 Dispose；
        /// false = 来自 ToastIconProvider 共享缓存（或插件 / HTTP 通道）——那些位图
        /// 归缓存统一管，按单条通知的生命周期去删会把别的通知还在用的图删掉，只断引用。
        /// </summary>
        public bool OwnsCustomIcon { get; set; }

        private SKBitmap? _avatar;

        /// <summary>
        /// 消息头像（如 QQ 消息带的好友 / 群头像）。优先级高于 <see cref="CustomIcon"/>：
        /// 只要有头像就画头像，预设图标只在没有头像时才出场。渲染线程无锁读。
        /// </summary>
        public SKBitmap? Avatar
        {
            get => Volatile.Read(ref _avatar);
            set => Volatile.Write(ref _avatar, value);
        }
    }
    
    /// <summary>
    /// DisplayInfo 没有 logo 时的兜底：借 <see cref="AppIconProvider"/> 拿应用图标。
    /// 先<b>同步</b>快解（缓存 / AUMID 即路径 / shell:AppsFolder / 进程 exe 直配，有进程快照
    /// 250ms 预算）——在提取阶段就完成，图标随首帧一起出现，不会先闪一下默认图；
    /// 快解没中再转后台轮询，晚到就把 CustomIcon 顶上。拿到的都是 Copy，归这条通知私有，
    /// 退场随 OwnsCustomIcon 释放。
    /// </summary>
    internal static class ToastAppIconFallback
    {
        public static void ResolveInBackground(ToastData toast)
        {
            string aumid = toast.Aumid;
            if (string.IsNullOrWhiteSpace(aumid)) return;

            // 同步快解：调用点在轮询后台线程的提取阶段，这一两三百毫秒发生在通知上屏之前
            try
            {
                var quick = AppIconProvider.ResolveQuick(aumid);
                if (quick != null)
                {
                    if (toast.CustomIcon == null)
                    {
                        toast.CustomIcon = quick;
                        toast.OwnsCustomIcon = true;
                        Logger.Info($"[Toast图标] 应用 logo 快解成功（首帧无闪）: {aumid}");
                        return;
                    }
                    quick.Dispose();
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"[Toast图标] 快解异常: {ex.GetType().Name}: {ex.Message}");
            }

            _ = Task.Run(() =>
            {
                try
                {
                    for (int i = 0; i < 10; i++)   // ≈3s：覆盖通知展示期，拿到就还来得及换图
                    {
                        if (toast.CustomIcon != null) return;

                        var bmp = AppIconProvider.Get(aumid);
                        if (bmp != null)
                        {
                            if (toast.CustomIcon == null)
                            {
                                toast.CustomIcon = bmp;
                                toast.OwnsCustomIcon = true;
                                Logger.Info($"[Toast图标] 应用 logo 经 AppIconProvider 解析成功: {aumid}");
                            }
                            else bmp.Dispose();   // 晚到一步：已经有人先挂上了，这份 Copy 立即释放
                            return;
                        }
                        Thread.Sleep(300);
                    }
                    Logger.Debug($"[Toast图标] 兜底解析 3s 内没拿到，沿用预设/默认图: {aumid}");
                }
                catch (Exception ex)
                {
                    Logger.Debug($"[Toast图标] 兜底解析异常: {ex.GetType().Name}: {ex.Message}");
                }
            });
        }
    }

    public class ToastMessage
    {
        public string Title { get; set; } = "";
        public ObservableCollection<string> Bodies { get; set; } = new ObservableCollection<string>();
    }
}
