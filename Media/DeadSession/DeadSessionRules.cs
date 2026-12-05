using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace NotchPeninsula
{
    internal enum DeadSessionRuleOrigin
    {
        Embedded,   // exe 内置兜底：永远都在
        Cache,      // 上次成功拉取的本地缓存
        Network     // 本次刚从服务器拉的
    }

    /// <summary>给设置页展示的只读快照。跨线程读取安全。</summary>
    internal sealed class DeadSessionRuleStatus
    {
        public string Version { get; init; } = "";
        public DeadSessionRuleOrigin Origin { get; init; }
        /// <summary>规则文件真正「换掉」的时间（内置 / 缓存为加载时间，在线为下载时间）。</summary>
        public DateTime? UpdatedLocal { get; init; }
        /// <summary>最近一次检查服务器的时间（含 304）。</summary>
        public DateTime? CheckedLocal { get; init; }
        public bool Busy { get; init; }
        /// <summary>最近一次失败原因；空串表示没出错。失败不会清掉已有规则。</summary>
        public string LastError { get; init; } = "";

        public bool HasRules => Version.Length > 0;
    }

    /// <summary>
    /// 死会话判定规则的在线更新。
    ///
    /// 三层冗余（从下往上）：
    ///   1. **内置兜底**：`data/dead-session/v1.json` 编进 exe，断网、服务器挂、装完就没网都能判；
    ///   2. **磁盘缓存**：每次成功拉取写 `%LOCALAPPDATA%\NotchPeninsula\nps-dsous\v1.json`，
    ///      重启后先读它，不依赖网络；
    ///   3. **在线更新**：启动时静默拉一次 + 用户点「更新数据源」，失败只在日志里留一行。
    ///
    /// 失败绝不删除已有规则：拉不到 / 格式不对 / 版本不兼容都继续用上一份。
    /// 这样服务器改了规则，客户端**不用发新版本 NPS** 就能生效。
    /// </summary>
    internal static class DeadSessionRules
    {
        /// <summary>规则地址。可用环境变量 NPS_DSOUS_RULES_URL 临时指向镜像 / 测试服。</summary>
        public const string DefaultEndpoint = "https://api.georgewu.top/nps-dsous/v1/rules";

        private const int MaxDocBytes = 128 * 1024;
        private const string CacheFolderName = "nps-dsous";
        private const string CacheFileName = "v1.json";
        private const string MetaFileName = "v1.meta.json";
        private const string EmbeddedPath = "data/dead-session/v1.json";

        private static readonly Regex VersionPattern =
            new(@"^\d{4}\.\d{2}\.\d{2}\.\d+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);

        private static readonly HttpClient _http = new()
        {
            Timeout = TimeSpan.FromSeconds(5)
        };

        private static readonly object _gate = new();

        /// <summary>状态变化通知。UI 在构造函数里挂上重绘；无 UI（测试 / 命令行）时没有订阅者。</summary>
        internal static event Action? StatusChanged;

        private static string _json = "";
        private static string _etag = "";
        private static DeadSessionRuleStatus _status = new();
        private static bool _initialized;
        private static int _refreshing;

        /// <summary>当前生效的规则原文；引擎解析用。没有规则时为空串。</summary>
        internal static string CurrentJson
        {
            get { lock (_gate) return _json; }
        }

        internal static DeadSessionRuleStatus Status
        {
            get { lock (_gate) return _status; }
        }

        internal static string Endpoint
        {
            get
            {
                try
                {
                    string? env = Environment.GetEnvironmentVariable("NPS_DSOUS_RULES_URL");
                    if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
                }
                catch { }
                return DefaultEndpoint;
            }
        }

        /// <summary>
        /// 同步加载：缓存优先，其次内置兜底。只读几个文件，毫秒级，不碰网络。
        /// 在 UI 起来之前调用，设置页第一帧就有版本号可显示。
        /// </summary>
        internal static void Initialize()
        {
            if (_initialized) return;
            _initialized = true;

            try
            {
                if (TryLoadCache(out string json, out string version, out DateTime updated))
                {
                    Apply(json, version, DeadSessionRuleOrigin.Cache, updated, "");
                    Logger.Debug($"[死会话] 规则已从缓存加载：v{version}");
                    return;
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"[死会话] 读取本地缓存失败：{ex.Message}");
            }

            try
            {
                if (TryLoadEmbedded(out string json, out string version))
                {
                    Apply(json, version, DeadSessionRuleOrigin.Embedded, DateTime.Now, "");
                    Logger.Debug($"[死会话] 使用内置规则：v{version}");
                    return;
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"[死会话] 读取内置规则失败：{ex.Message}");
            }

            Logger.Debug("[死会话] 没有可用规则（内置文件缺失）——判定继续走旧的硬编码逻辑");
        }

        /// <summary>
        /// 启动时的静默更新：不阻塞主线程、不弹窗、失败只记一行 Debug。
        /// </summary>
        internal static void StartSilentRefresh()
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    await RefreshAsync(manual: false).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    // RefreshAsync 自己会吞异常，这里只是最后一道保险
                    Logger.Debug($"[死会话] 启动更新异常：{ex.Message}");
                }
            });
        }

        /// <summary>
        /// 拉取规则。manual = true 时把失败原因显示在卡片上；false 时除了「版本变了」不刷日志。
        /// 并发点击只跑一次。
        /// </summary>
        internal static async Task RefreshAsync(bool manual)
        {
            if (Interlocked.Exchange(ref _refreshing, 1) == 1) return;

            SetBusy(true);
            try
            {
                string endpoint = Endpoint;
                string? etag;
                lock (_gate) etag = _etag;

                using var response = await SendWithOneRetryAsync(endpoint, etag).ConfigureAwait(false);

                if (response.StatusCode == HttpStatusCode.NotModified)
                {
                    MarkChecked();
                    Logger.Debug("[死会话] 规则未变化（304）");
                    return;
                }

                response.EnsureSuccessStatusCode();

                byte[] bytes = await ReadCappedAsync(response, MaxDocBytes).ConfigureAwait(false);
                string json = Encoding.UTF8.GetString(bytes);

                if (!TryValidate(json, out string version, out string error))
                {
                    SetError(error, manual);
                    if (manual) Logger.Debug($"[死会话] 服务器规则被拒：{error}");
                    return;
                }

                string newEtag = response.Headers.ETag?.ToString() ?? "";
                string signature = FirstHeader(response, "X-Rules-Signature");
                string sha = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

                string? previous;
                lock (_gate) previous = _status.Version;

                SaveCache(json, version, newEtag, sha, signature);

                Apply(json, version, DeadSessionRuleOrigin.Network, DateTime.Now, "");
                MarkChecked();
                _etag = newEtag;

                if (!string.Equals(previous, version, StringComparison.Ordinal))
                    Logger.Info($"[死会话] 规则已更新：v{version}（{endpoint}）");
                else
                    Logger.Debug($"[死会话] 规则已刷新：v{version}");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or IOException)
            {
                SetError(FriendlyError(ex), manual);
                if (manual) Logger.Debug($"[死会话] 更新失败：{ex.Message}");
            }
            catch (Exception ex)
            {
                SetError("更新失败", manual);
                Logger.Debug($"[死会话] 更新异常：{ex.Message}");
            }
            finally
            {
                SetBusy(false);
                Interlocked.Exchange(ref _refreshing, 0);
                NotifyChanged();
            }
        }

        private static async Task<HttpResponseMessage> SendWithOneRetryAsync(string endpoint, string? etag)
        {
            Exception? last = null;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, endpoint);
                    request.Headers.TryAddWithoutValidation("User-Agent",
                        "NotchPeninsula/" + (typeof(DeadSessionRules).Assembly.GetName().Version?.ToString(3) ?? "0.0.0"));
                    if (!string.IsNullOrEmpty(etag))
                        request.Headers.TryAddWithoutValidation("If-None-Match", etag);

                    var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead)
                        .ConfigureAwait(false);

                    // 5xx 值得立刻重试一次；4xx 是配置问题，重试没意义。
                    if ((int)response.StatusCode >= 500 && attempt == 0)
                    {
                        response.Dispose();
                        await Task.Delay(350).ConfigureAwait(false);
                        continue;
                    }

                    return response;
                }
                catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
                {
                    last = ex;
                    if (attempt == 0) await Task.Delay(350).ConfigureAwait(false);
                }
            }

            throw last ?? new HttpRequestException("请求失败");
        }

        private static async Task<byte[]> ReadCappedAsync(HttpResponseMessage response, int cap)
        {
            await using var stream = await response.Content.ReadAsStreamAsync().ConfigureAwait(false);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[16 * 1024];

            while (true)
            {
                int read = await stream.ReadAsync(chunk).ConfigureAwait(false);
                if (read <= 0) break;
                if (buffer.Length + read > cap)
                    throw new InvalidDataException("规则文件超过 128 KB");
                buffer.Write(chunk, 0, read);
            }

            return buffer.ToArray();
        }

        // ---- 校验 ----

        /// <summary>
        /// 只做「不敢用」级别的结构校验：schema / 版本格式 / apps 结构 / minHostVersion。
        /// 具体事实与条件语义由服务器校验；客户端这里宁可少拒，也别因为一条新事实就整份弃用。
        /// </summary>
        private static bool TryValidate(string json, out string version, out string error)
        {
            version = "";
            error = "";

            if (json.Length == 0)
            {
                error = "规则为空";
                return false;
            }
            if (Encoding.UTF8.GetByteCount(json) > MaxDocBytes)
            {
                error = "规则超过 128 KB";
                return false;
            }

            JsonDocument doc;
            try { doc = JsonDocument.Parse(json); }
            catch { error = "不是合法 JSON"; return false; }

            using (doc)
            {
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object)
                {
                    error = "根节点不是对象";
                    return false;
                }

                if (!root.TryGetProperty("schema", out var schema) || schema.ValueKind != JsonValueKind.Number
                    || !schema.TryGetInt32(out int schemaNo) || schemaNo != 1)
                {
                    error = "不支持的规则 schema";
                    return false;
                }

                if (!root.TryGetProperty("version", out var versionEl) || versionEl.ValueKind != JsonValueKind.String)
                {
                    error = "缺少版本号";
                    return false;
                }

                version = versionEl.GetString() ?? "";
                if (!VersionPattern.IsMatch(version))
                {
                    error = "版本号格式不对";
                    version = "";
                    return false;
                }

                if (root.TryGetProperty("minHostVersion", out var minEl) && minEl.ValueKind == JsonValueKind.String)
                {
                    string min = minEl.GetString() ?? "";
                    if (TryParseHostVersion(min, out var required)
                        && TryParseHostVersion(CurrentHostVersion(), out var host)
                        && Compare(required, host) > 0)
                    {
                        error = $"需要 NPS {min} 以上";
                        version = "";
                        return false;
                    }
                }

                if (!root.TryGetProperty("apps", out var apps) || apps.ValueKind != JsonValueKind.Array
                    || apps.GetArrayLength() == 0)
                {
                    error = "apps 为空";
                    return false;
                }

                foreach (var app in apps.EnumerateArray())
                {
                    if (app.ValueKind != JsonValueKind.Object) { error = "apps 结构不对"; return false; }
                    if (!app.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String) { error = "app 缺少 id"; return false; }
                    if (!app.TryGetProperty("rules", out var rules) || rules.ValueKind != JsonValueKind.Array
                        || rules.GetArrayLength() == 0) { error = "app 缺少 rules"; return false; }
                }
            }

            return true;
        }

        private static string CurrentHostVersion()
        {
            try
            {
                var v = typeof(DeadSessionRules).Assembly.GetName().Version;
                return v == null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
            }
            catch { return "0.0.0"; }
        }

        private static bool TryParseHostVersion(string text, out (int A, int B, int C) version)
        {
            version = (0, 0, 0);
            string[] parts = text.Split('.');
            if (parts.Length != 3) return false;
            if (!int.TryParse(parts[0], out int a) || !int.TryParse(parts[1], out int b) || !int.TryParse(parts[2], out int c))
                return false;
            version = (a, b, c);
            return true;
        }

        private static int Compare((int A, int B, int C) left, (int A, int B, int C) right)
            => left.A != right.A ? left.A.CompareTo(right.A)
             : left.B != right.B ? left.B.CompareTo(right.B)
             : left.C.CompareTo(right.C);

        // ---- 内置兜底 / 缓存 ----

        private static bool TryLoadEmbedded(out string json, out string version)
        {
            json = "";
            version = "";
            string? text = DataResources.ReadAllText(EmbeddedPath);
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (!TryValidate(text, out version, out _)) return false;
            json = text;
            return true;
        }

        private static bool TryLoadCache(out string json, out string version, out DateTime updated)
        {
            json = "";
            version = "";
            updated = DateTime.MinValue;

            string path = Path.Combine(CacheDirectory, CacheFileName);
            if (!File.Exists(path)) return false;

            string text = File.ReadAllText(path, Encoding.UTF8);
            if (!TryValidate(text, out version, out _)) return false;

            json = text;
            try { updated = File.GetLastWriteTime(path); } catch { updated = DateTime.Now; }

            string metaPath = Path.Combine(CacheDirectory, MetaFileName);
            if (File.Exists(metaPath))
            {
                try
                {
                    using var meta = JsonDocument.Parse(File.ReadAllText(metaPath, Encoding.UTF8));
                    if (meta.RootElement.TryGetProperty("etag", out var et)
                        && et.ValueKind == JsonValueKind.String)
                        _etag = et.GetString() ?? "";
                }
                catch { }
            }

            return true;
        }

        private static void SaveCache(string json, string version, string etag, string sha256, string signature)
        {
            try
            {
                Directory.CreateDirectory(CacheDirectory);

                WriteAtomic(Path.Combine(CacheDirectory, CacheFileName), json);

                var meta = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["version"] = version,
                    ["etag"] = etag,
                    ["sha256"] = sha256,
                    ["signature"] = signature,
                    ["endpoint"] = Endpoint,
                    ["fetchedAt"] = DateTimeOffset.Now.ToString("O")
                }, new JsonSerializerOptions { WriteIndented = true });

                WriteAtomic(Path.Combine(CacheDirectory, MetaFileName), meta);
            }
            catch (Exception ex)
            {
                // 缓存写失败不影响本次生效；下次启动退回内置 / 旧缓存
                Logger.Debug($"[死会话] 写缓存失败：{ex.Message}");
            }
        }

        private static void WriteAtomic(string path, string content)
        {
            string tmp = path + ".tmp";
            File.WriteAllText(tmp, content, new UTF8Encoding(false));
            try
            {
                // .NET Core 3.0+ 的 File.Move(overwrite:true) 在 Windows / Unix 上都可用；
                // 仍然兜一层：目标被占用或文件系统不支持覆盖时，退回删除后移动。
                File.Move(tmp, path, overwrite: true);
            }
            catch (Exception)
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
                File.Move(tmp, path);
            }
        }

        private static string CacheDirectory
        {
            get
            {
                try
                {
                    // 便携 / 测试用：显式指定缓存目录，不写用户配置目录
                    string? env = Environment.GetEnvironmentVariable("NPS_DSOUS_CACHE_DIR");
                    if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
                }
                catch { }

                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "NotchPeninsula", CacheFolderName);
            }
        }

        // ---- 状态 ----

        private static void Apply(string json, string version, DeadSessionRuleOrigin origin, DateTime updated, string error)
        {
            lock (_gate)
            {
                _json = json;
                _status = new DeadSessionRuleStatus
                {
                    Version = version,
                    Origin = origin,
                    UpdatedLocal = updated,
                    CheckedLocal = _status.CheckedLocal,
                    Busy = _status.Busy,
                    LastError = error
                };
            }
        }

        private static void SetBusy(bool busy)
        {
            lock (_gate)
            {
                _status = new DeadSessionRuleStatus
                {
                    Version = _status.Version,
                    Origin = _status.Origin,
                    UpdatedLocal = _status.UpdatedLocal,
                    CheckedLocal = _status.CheckedLocal,
                    Busy = busy,
                    LastError = _status.LastError
                };
            }
            NotifyChanged();
        }

        private static void NotifyChanged()
        {
            try { StatusChanged?.Invoke(); }
            catch { /* UI 订阅者出错不能影响更新流程 */ }
        }

        /// <summary>
        /// 记录失败。manual = true 才把原因挂到卡片上；启动自动更新失败只留日志，
        /// 卡片继续显示正常状态（用户点按钮时才会得到明确提示）。
        /// </summary>
        private static void SetError(string error, bool manual)
        {
            lock (_gate)
            {
                _status = new DeadSessionRuleStatus
                {
                    Version = _status.Version,
                    Origin = _status.Origin,
                    UpdatedLocal = _status.UpdatedLocal,
                    CheckedLocal = DateTime.Now,
                    Busy = _status.Busy,
                    LastError = manual ? error : ""
                };
            }
        }

        private static void MarkChecked()
        {
            lock (_gate)
            {
                _status = new DeadSessionRuleStatus
                {
                    Version = _status.Version,
                    Origin = _status.Origin,
                    UpdatedLocal = _status.UpdatedLocal,
                    CheckedLocal = DateTime.Now,
                    Busy = _status.Busy,
                    LastError = ""
                };
            }
        }

        private static string FirstHeader(HttpResponseMessage response, string name)
        {
            return response.Headers.TryGetValues(name, out var values)
                ? values.FirstOrDefault() ?? ""
                : "";
        }

        private static string FriendlyError(Exception ex) => ex switch
        {
            TaskCanceledException => "连接超时",
            HttpRequestException { StatusCode: { } status } => $"服务器 {(int)status}",
            HttpRequestException => "网络不可用",
            IOException => "读取失败",
            _ => "更新失败"
        };
    }
}
