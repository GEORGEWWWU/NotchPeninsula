using System.IO;
using System.Text.Json;
using NotchPeninsula.Plugins;

namespace NotchPeninsula
{
    /// <summary>
    /// 插件市场的一条插件（服务端 api.php 返回的一项）。
    /// <para>
    /// 从 <see cref="ConsoleWindow"/> 里搬出来的唯一原因：市场页和后台更新提醒必须用**同一份**数据模型、
    /// 同一套版本判据。分两处各写一份解析，只要有一边改了字段或比较口径，就会出现
    /// 「弹了提醒，市场页却没显示更新」这种最难解释的分裂。
    /// </para>
    /// </summary>
    internal sealed class MarketPlugin
    {
        public string Id = "";
        public string Name = "";
        public string Author = "";
        public string Desc = "";
        public string Version = "";
        public string MinNpsVersion = ""; // 插件要求的最低宿主版本（空 = 不限制）
        public string Updated = "";
        public string Category = "";      // market API 的 category（theme/media/utility/dev）
        public int Downloads;
        public bool Official;
        public double Rating;             // 平均分（0 = 还没人评）
        public int RatingCount;
        public string FileName = "";      // 主文件名（NpsMediaMixer.dll / NpsSettingsHub.zip）
        public string FileUrl = "";       // 绝对下载地址
        public bool IsZip;                // zip = 目录型插件包，解压成 plugins/<id>/ 安装
        public string Tags = "";          // 标签（" · " 连接，详情弹窗里显示）
        public bool IsDaozai;             // 岛仔兼容来源（JS 兼容层，走 JsCompatService 安装/卸载）
        public string Sha256 = "";        // 岛仔 catalog 的包校验值
        public List<string> DaozaiFiles = new();   // 岛仔插件目录根层的文件名单（直接落成 plugins/js/<id>/ 目录，不打 zip）
    }

    /// <summary>
    /// 插件市场的纯逻辑层：拉取地址、JSON 解析、版本比较、与本地插件的身份匹配、可更新判据。
    /// 不碰 UI、不碰窗口句柄，市场页与后台提醒线程共用。
    /// </summary>
    internal static class MarketFeed
    {
        public const string ApiUrl = "https://nps.georgewu.top/admin/api.php";
        public const string ApiBase = "https://nps.georgewu.top";

        public static List<MarketPlugin> Parse(string json)
        {
            var list = new List<MarketPlugin>();
            using var doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("plugins", out var plugins) || plugins.ValueKind != JsonValueKind.Array)
                return list;

            foreach (var p in plugins.EnumerateArray())
            {
                var mp = new MarketPlugin
                {
                    Id = p.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                    Name = p.TryGetProperty("name", out var name) ? ConsoleWindow.StripInvisible(name.GetString() ?? "") : "",
                    Author = p.TryGetProperty("author", out var author) ? ConsoleWindow.StripInvisible(author.GetString() ?? "") : "",
                    Desc = p.TryGetProperty("desc", out var desc) ? ConsoleWindow.StripInvisible(desc.GetString() ?? "") : "",
                    Version = p.TryGetProperty("version", out var ver) ? ver.GetString() ?? "" : "",
                    MinNpsVersion = p.TryGetProperty("minNpsVersion", out var minVer)
                                    && minVer.ValueKind == JsonValueKind.String
                        ? minVer.GetString() ?? "" : "",
                    Updated = p.TryGetProperty("updated", out var upd) ? upd.GetString() ?? "" : "",
                    Official = p.TryGetProperty("official", out var off) && off.ValueKind == JsonValueKind.True,
                    Category = p.TryGetProperty("category", out var cat) ? cat.GetString() ?? "" : "",
                };
                if (p.TryGetProperty("downloads", out var dl) && dl.TryGetInt32(out int dlc)) mp.Downloads = dlc;
                if (p.TryGetProperty("rating", out var rt) && rt.TryGetDouble(out double rtv)) mp.Rating = rtv;
                if (p.TryGetProperty("ratingCount", out var rc) && rc.TryGetInt32(out int rcv)) mp.RatingCount = rcv;
                if (p.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array)
                {
                    var parts = new List<string>();
                    foreach (var t in tags.EnumerateArray())
                    {
                        string s = ConsoleWindow.StripInvisible(t.GetString() ?? "");
                        if (s.Length > 0) parts.Add(s);
                    }
                    mp.Tags = string.Join(" · ", parts);
                }

                if (p.TryGetProperty("files", out var files) && files.ValueKind == JsonValueKind.Array)
                {
                    foreach (var f in files.EnumerateArray())
                    {
                        string fn = f.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
                        string url = f.TryGetProperty("url", out var u) ? u.GetString() ?? "" : "";
                        if (fn.Length == 0 || url.Length == 0) continue;
                        if (!PluginManager.IsSupportedImportFile(fn)) continue;
                        mp.FileName = fn;
                        mp.FileUrl = url.StartsWith("http", StringComparison.OrdinalIgnoreCase) ? url : ApiBase + url;
                        mp.IsZip = PluginManager.IsPluginPackage(fn);
                        break;
                    }
                }

                if (mp.Id.Length > 0 && mp.FileUrl.Length > 0) list.Add(mp);
            }
            return list;
        }

        public static int CompareVersions(string a, string b)
        {
            bool oa = Version.TryParse(a.TrimStart('v', 'V'), out var va);
            bool ob = Version.TryParse(b.TrimStart('v', 'V'), out var vb);
            if (oa && ob) return va!.CompareTo(vb);
            return string.CompareOrdinal(a, b);
        }

        // ---- 最低 NPS 版本 ----

        /// <summary>把服务端版本号变成可比较的 Version；空值 / 坏值都按「无限制」处理。</summary>
        public static bool TryParseNpsVersion(string? raw, out Version version)
        {
            version = new Version(0, 0);
            if (string.IsNullOrWhiteSpace(raw)) return false;

            string s = raw.Trim().TrimStart('v', 'V');
            int cut = s.IndexOfAny(new[] { '-', '+', ' ' });   // 去掉 -beta / +build 之类的后缀
            if (cut >= 0) s = s[..cut];
            if (s.Length == 0 || !Version.TryParse(s, out var parsed)) return false;

            version = parsed!;
            return true;
        }

        public static string FormatNpsVersion(Version v)
            => v.Build >= 0 ? v.ToString(3) : v.ToString(2);

        public static Version CurrentNpsVersion =>
            typeof(ConsoleWindow).Assembly.GetName().Version ?? new Version(0, 0);

        /// <summary>当前宿主版本是否低于插件声明的最低版本。</summary>
        public static bool IsNpsTooOld(MarketPlugin mp, out Version required)
        {
            required = new Version(0, 0);
            return TryParseNpsVersion(mp.MinNpsVersion, out required)
                   && CurrentNpsVersion.CompareTo(required) < 0;
        }

        // ---- 市场插件 ↔ 本地已安装插件 ----

        /// <summary>
        /// 市场插件 ↔ 本地已安装插件。只认「完整身份键相等」，外加一条很窄的
        /// 「版本 / 日期尾巴」规则（weather ↔ Weather_20261115093058），<b>绝不再做无边界互相包含</b>。
        ///
        /// <para>
        /// 旧实现最后有一档「归一化互相包含」，weather 会命中 weather-liquid-glass：
        /// 只装液态玻璃时原版天气也显示已安装，点「更新」还会把被误认的那一个卸载掉
        /// （2.3.2 实证：日志里先卸载 Weather_*.dll，30 秒后才加载 Weather-Liquid-Glass）。
        /// </para>
        /// </summary>
        public static PluginEntry? MatchLocal(MarketPlugin mp)
        {
            var entries = PluginManager.Instance.Entries;
            if (entries.Count == 0) return null;

            // ① 插件自报 Id 完整相等：最权威
            foreach (var e in entries)
                if (!string.IsNullOrEmpty(e.Id) && string.Equals(e.Id, mp.Id, StringComparison.OrdinalIgnoreCase))
                    return e;

            // ② 身份键精确相交。键来自 Id（含反向域名尾段）、目录名、DLL / 包名、显示名。
            var marketKeys = new HashSet<string>(StringComparer.Ordinal);
            AddIdentityKeys(marketKeys, mp.Id);
            AddIdentityKeys(marketKeys, Path.GetFileNameWithoutExtension(mp.FileName));
            AddIdentityKeys(marketKeys, mp.Name);

            foreach (var e in entries)
            {
                var localKeys = new HashSet<string>(StringComparer.Ordinal);
                AddLocalIdentityKeys(localKeys, e);

                if (localKeys.Overlaps(marketKeys)) return e;

                // ③ 版本尾巴别名：weather ↔ Weather_20261115093058、MessagePush ↔ MessagePush-v1.6.31-upload。
                //    尾巴必须以 v+数字或 4 位以上纯数字开头；weather + liquidglass 不在此列。
                foreach (string lk in localKeys)
                {
                    foreach (string mk in marketKeys)
                    {
                        if (IsVersionedAlias(lk, mk) || IsVersionedAlias(mk, lk)) return e;
                    }
                }
            }

            return null;
        }

        private static void AddLocalIdentityKeys(HashSet<string> keys, PluginEntry e)
        {
            AddIdentityKeys(keys, e.Id);

            if (!string.IsNullOrEmpty(e.Key))
            {
                int slash = e.Key.IndexOf('/');
                if (slash > 0) AddIdentityKeys(keys, e.Key[..slash]);   // 目录型：目录名 = 市场安装目录 id
                int lastSlash = e.Key.LastIndexOf('/');
                if (lastSlash >= 0 && lastSlash + 1 < e.Key.Length)
                    AddIdentityKeys(keys, Path.GetFileNameWithoutExtension(e.Key[(lastSlash + 1)..]));
            }

            AddIdentityKeys(keys, Path.GetFileNameWithoutExtension(e.DllPath));
            if (e.IsFolderLayout && !string.IsNullOrEmpty(e.RootDir))
                AddIdentityKeys(keys, Path.GetFileName(e.RootDir));
            AddIdentityKeys(keys, e.CachedName);
            AddIdentityKeys(keys, e.FriendlyName);
        }

        private static void AddIdentityKeys(HashSet<string> keys, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;

            string raw = NormalizeKey(value);
            if (raw.Length > 0) keys.Add(raw);

            // 反向域名插件 Id：com.zzjjack.weather → weather
            // 只认字母开头的尾段：NpsMediaCdp.v1.4.1 这类版本尾巴（尾段是数字）不该进身份键。
            int dot = value.LastIndexOf('.');
            if (dot >= 0 && dot + 1 < value.Length && !char.IsDigit(value[dot + 1]))
            {
                string tail = NormalizeKey(value[(dot + 1)..]);
                if (tail.Length >= 4) keys.Add(tail);
            }
        }

        /// <summary>
        /// true = <paramref name="longer"/> 就是 <paramref name="shorter"/> 加一条版本 / 日期尾巴。
        /// 只接受「v + 数字」或「4 位以上纯数字」，防止把同前缀的另一个插件当成版本。
        /// </summary>
        private static bool IsVersionedAlias(string longer, string shorter)
        {
            if (shorter.Length < 4 || longer.Length <= shorter.Length) return false;
            if (!longer.StartsWith(shorter, StringComparison.Ordinal)) return false;

            int start = shorter.Length;
            if (longer[start] == 'v')
                return longer.Length > start + 1 && char.IsDigit(longer[start + 1]);

            int digits = 0;
            for (int i = start; i < longer.Length && char.IsDigit(longer[i]); i++) digits++;
            return digits >= 4 && digits == longer.Length - start;
        }

        public static string NormalizeKey(string? s)
        {
            if (string.IsNullOrEmpty(s)) return "";
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char c in s)
            {
                if (c is '-' or '_' or ' ' or '.') continue;
                sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }

        // 「是否可更新」的判据不在这里：它要同时处理岛仔兼容插件（JsCompatService）与
        // NPS 原生插件，统一放在 ConsoleWindow.IsUpdatable（由市场页与后台提醒共用）。
    }
}
