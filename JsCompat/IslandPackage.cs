using System.IO;
using System.Globalization;
using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace NotchPeninsula.JsCompat;

/// <summary>岛仔清单里的一个设置项（当前只用来生成默认值 / 展示，暂无编辑 UI）。</summary>
public sealed class IslandSettingDef
{
    public string Key = "";
    public string Label = "";
    public string Type = "string";
    public string Default = "";

    /// <summary>多行文本（岛仔的 <c>text</c> + <c>multiline: true</c>，比如课表的时间段）。</summary>
    public bool Multiline;

    /// <summary>数值单位（岛仔的 <c>unit: "分钟"</c>），只用于显示。</summary>
    public string Unit = "";

    // 设置项编辑窗要用的元数据（岛仔 settings schema）
    public int MaxItems;
    public List<(string Label, string Value)> Choices = new();
    /// <summary>list 类型每个条目的字段定义。</summary>
    public List<IslandSettingDef> Item = new();

    public bool IsSwitch => Type.Equals("switch", StringComparison.OrdinalIgnoreCase)
        || Type.Equals("boolean", StringComparison.OrdinalIgnoreCase)
        || Type.Equals("bool", StringComparison.OrdinalIgnoreCase);
}

/// <summary>
/// 清单 <c>network.sources[]</c> 里的一个数据源。
///
/// <para><b>抓取由宿主负责，脚本不直接联网</b>：岛仔把 URL 写在清单里，宿主按周期取回文本，
/// 再通过 <c>input.sources[key]</c> 交给脚本（<c>{ status, text }</c>）。兼容层必须照做，
/// 否则行情 / 汇率 / GitHub 这类插件永远拿不到数据。</para>
/// </summary>
public sealed class IslandNetworkSource
{
    public string Key = "";
    public string Url = "";
}

/// <summary>
/// 一个岛仔插件包。两种来源：解开的目录（作者本地开发）或 .islandpkg / .zip（集市下载）。
///
/// <para>包本身不落盘解包：zip 只在扫描时把 <c>plugin.json</c>、入口脚本和根目录的 data JSON
/// 读进内存。这样既不会在用户磁盘上拉出一堆文件，也不会踩到 zip 路径穿越。</para>
/// </summary>
public sealed class IslandPackage
{
    public const long MaxArchiveBytes = 4 * 1024 * 1024;      // 岛仔正式包上限 832K/1376K，这里放宽 3 倍
    public const int MaxEntryBytes = 512 * 1024;              // 单个脚本 / 数据文件上限
    public const int MaxDataFiles = 16;

    public string Id = "";
    public string Name = "";
    public string Version = "";
    public string Owner = "";
    public string Entry = "main.js";
    public int Api = 1;
    public int RefreshSeconds = 60;
    public string[] Capabilities = Array.Empty<string>();

    // ---- network：宿主代取数据源（20 个市集插件里有 19 个依赖它）----
    public List<IslandNetworkSource> NetworkSources = new();
    public List<string> NetworkHosts = new();

    /// <summary>
    /// <c>permissions["source.read"]</c>：插件要读什么数据源。
    /// <list type="bullet">
    /// <item><c>file</c>：由用户授权一个本地 UTF-8 文件，宿主读出来交给 <c>input.source</c>。</item>
    /// <item><c>loopback</c>：本地桥接程序（本机回环）提供，宿主这边暂时拿不到，留给用户手工放 _source。</item>
    /// <item>空：不需要数据源。</item>
    /// </list>
    /// </summary>
    public string SourceRead = "";
    public int NetworkMinRefreshSeconds;
    public bool HasNetwork => NetworkSources.Count > 0;
    public List<IslandSettingDef> Settings = new();
    /// <summary>岛仔脚本包的 runtime：老包不写，市集里的包写 "js"。</summary>
    public bool IsScript => Runtime.Length == 0
        || Runtime.Equals("script", StringComparison.OrdinalIgnoreCase)
        || Runtime.Equals("js", StringComparison.OrdinalIgnoreCase)
        || Runtime.Equals("javascript", StringComparison.OrdinalIgnoreCase)
        || Runtime.Equals("quickjs", StringComparison.OrdinalIgnoreCase);
    public string Runtime = "";
    public string SourcePath = "";
    public string Script = "";
    /// <summary>包根目录下除 plugin.json 外的 JSON，键是文件名：脚本通过 <c>input.data[文件名]</c> 读。</summary>
    public Dictionary<string, JsonNode?> Data = new(StringComparer.Ordinal);
    /// <summary>加载失败时的原因（此时该条目只在设置页显示一行红字）。</summary>
    public string LoadError = "";

    /// <summary>源文件 / 目录的修改时间：同一个 id 有多份时用它挑最新的一份。</summary>
    public DateTime Stamp;

    public string ShortCapabilities
    {
        get
        {
            if (Capabilities.Length == 0) return IsScript ? "card" : Runtime;
            return string.Join(" / ", Capabilities);
        }
    }

    /// <summary>
    /// NPS 的真实安装目录。
    ///
    /// <para><b>不要用 <see cref="AppContext.BaseDirectory"/>：</b>单文件 + IncludeAllContentForSelfExtract
    /// 时它指向 <c>%TEMP%\.net\NotchPeninsula\&lt;随机哈希&gt;\</c> 的解包目录 —— 插件包会跟着哈希一起消失，
    /// 用户每次更新都得重新导入。<see cref="Environment.ProcessPath"/> 永远是真 exe。</para>
    /// </summary>
    public static string AppDir
    {
        get
        {
            try
            {
                var exe = Environment.ProcessPath;
                if (!string.IsNullOrEmpty(exe))
                {
                    var dir = Path.GetDirectoryName(exe);
                    if (!string.IsNullOrEmpty(dir)) return dir;
                }
            }
            catch { }
            return AppContext.BaseDirectory;
        }
    }

    public static string RootDir => Path.Combine(AppDir, "plugins", "js");

    /// <summary>
    /// 只读清单里的 id（不解析整包）。导入前用它判断「这是不是同一个插件的新版本」，
    /// 读不出来就返回空串（当作新插件处理）。
    /// </summary>
    public static string PeekId(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                string manifest = Path.Combine(path, "plugin.json");
                if (!File.Exists(manifest)) return "";
                var node = JsonNode.Parse(File.ReadAllText(manifest)) as JsonObject;
                return node == null ? "" : Str(node, "id");
            }

            using var zip = ZipFile.OpenRead(path);
            var entry = zip.Entries.FirstOrDefault(
                e => e.FullName.Replace('\\', '/').TrimStart('/').Equals("plugin.json", StringComparison.OrdinalIgnoreCase));
            if (entry == null) return "";

            using var stream = entry.Open();
            using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, true);
            var doc = JsonNode.Parse(reader.ReadToEnd()) as JsonObject;
            return doc == null ? "" : Str(doc, "id");
        }
        catch { return ""; }
    }

    /// <summary>
    /// 这个 zip 是不是岛仔插件包（根目录有 <c>plugin.json</c>）。
    ///
    /// <para>拖放用：拖到「JS 插件兼容」页的 zip，只有长得像岛仔包的才按 JS 插件导入；
    /// 否则（普通原生插件包）还是走插件中心那套，别把人家装错地方。</para>
    /// </summary>
    public static bool LooksLikeIslandPackage(string path)
    {
        try
        {
            using var zip = ZipFile.OpenRead(path);
            foreach (var entry in zip.Entries)
            {
                if (entry.FullName.Replace('\\', '/').TrimStart('/').Equals("plugin.json", StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }
        catch { return false; }
    }

    /// <summary>扫描插件目录：每个子目录（带 plugin.json）或 .islandpkg / .zip 都是一个候选。</summary>
    public static List<IslandPackage> Scan(string? root = null)
    {
        root ??= RootDir;
        var list = new List<IslandPackage>();
        try
        {
            if (!Directory.Exists(root))
            {
                Directory.CreateDirectory(root);
                return list;
            }

            foreach (var dir in Directory.EnumerateDirectories(root))
            {
                string name = Path.GetFileName(dir);
                if (name.StartsWith('_') || name.StartsWith('.')) continue;   // _state / _data 之类
                if (!File.Exists(Path.Combine(dir, "plugin.json"))) continue;
                list.Add(LoadDirectory(dir));
            }

            foreach (var file in Directory.EnumerateFiles(root))
            {
                string ext = Path.GetExtension(file);
                if (!ext.Equals(".islandpkg", StringComparison.OrdinalIgnoreCase)
                    && !ext.Equals(".zip", StringComparison.OrdinalIgnoreCase)) continue;
                list.Add(LoadArchive(file));
            }
        }
        catch (Exception ex)
        {
            Logger.Warn($"[JsCompat] 扫描插件目录失败: {ex.GetType().Name}: {ex.Message}");
        }

        // 同一个 id 存在多份（导入同名包会带时间后缀、用户手工复制过）时只留最新的一份。
        // 以前直接 ToDictionary 会抛「An item with the same key has already been added」——
        // 那是导入失败时弹给用户看的英文报错，根因就在这里。
        if (list.Count > 1)
        {
            var byId = new Dictionary<string, IslandPackage>(StringComparer.OrdinalIgnoreCase);
            var deduped = new List<IslandPackage>(list.Count);
            foreach (var pkg in list)
            {
                if (pkg.Id.Length == 0) { deduped.Add(pkg); continue; }
                if (byId.TryGetValue(pkg.Id, out var kept))
                {
                    if (pkg.Stamp <= kept.Stamp) continue;
                    deduped.Remove(kept);
                }
                byId[pkg.Id] = pkg;
                deduped.Add(pkg);
            }
            list = deduped;
        }

        list.Sort((a, b) =>
        {
            int c = string.Compare(a.Name, b.Name, StringComparison.CurrentCultureIgnoreCase);
            return c != 0 ? c : string.Compare(a.Id, b.Id, StringComparison.OrdinalIgnoreCase);
        });
        return list;
    }

    private static IslandPackage LoadDirectory(string dir)
    {
        var pkg = new IslandPackage { SourcePath = dir };
        try { pkg.Stamp = Directory.GetLastWriteTimeUtc(dir); } catch { }
        try
        {
            string manifestPath = Path.Combine(dir, "plugin.json");
            ApplyManifest(pkg, File.ReadAllText(manifestPath));

            string? entryPath = ResolveWithin(dir, pkg.Entry);
            if (entryPath == null || !File.Exists(entryPath))
            {
                pkg.LoadError = $"找不到入口脚本 {pkg.Entry}";
                return pkg;
            }

            pkg.Script = ReadCapped(entryPath, MaxEntryBytes, out bool truncated);
            if (truncated) pkg.LoadError = "入口脚本超过 512 KiB，已按上限截断";

            foreach (var json in Directory.EnumerateFiles(dir, "*.json"))
            {
                if (Path.GetFileName(json).Equals("plugin.json", StringComparison.OrdinalIgnoreCase)) continue;
                if (pkg.Data.Count >= MaxDataFiles) break;
                string text = ReadCapped(json, MaxEntryBytes, out _);
                try { pkg.Data[Path.GetFileName(json)] = JsonNode.Parse(text); }
                catch { /* 数据文件坏了不该连累脚本本身 */ }
            }
        }
        catch (Exception ex)
        {
            pkg.LoadError = $"{ex.GetType().Name}: {ex.Message}";
        }
        return pkg;
    }

    private static IslandPackage LoadArchive(string file)
    {
        var pkg = new IslandPackage { SourcePath = file };
        try { pkg.Stamp = File.GetLastWriteTimeUtc(file); } catch { }
        try
        {
            var info = new FileInfo(file);
            if (info.Length > MaxArchiveBytes)
            {
                pkg.LoadError = $"包体积 {info.Length / 1024} KiB 超过上限 4 MiB";
                return pkg;
            }

            using var zip = ZipFile.OpenRead(file);
            var map = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var entry in zip.Entries)
            {
                if (map.Count > 512) { pkg.LoadError = "包内条目过多"; return pkg; }
                if (entry.FullName.Contains("..", StringComparison.Ordinal)) continue;   // 路径穿越，直接忽略
                if (entry.FullName.EndsWith('/')) continue;
                map[entry.FullName.Replace('\\', '/')] = entry;
            }

            if (!map.TryGetValue("plugin.json", out var manifestEntry))
            {
                pkg.LoadError = "包根目录缺少 plugin.json";
                return pkg;
            }
            ApplyManifest(pkg, ReadEntry(manifestEntry));

            string entryName = pkg.Entry.Replace('\\', '/').TrimStart('/');
            if (!map.TryGetValue(entryName, out var scriptEntry))
            {
                pkg.LoadError = $"包内找不到入口脚本 {pkg.Entry}";
                return pkg;
            }
            pkg.Script = ReadEntry(scriptEntry, MaxEntryBytes, out bool truncated);
            if (truncated) pkg.LoadError = "入口脚本超过 512 KiB，已按上限截断";

            foreach (var (name, entry) in map)
            {
                if (pkg.Data.Count >= MaxDataFiles) break;
                if (name.Contains('/') || !name.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) continue;
                if (name.Equals("plugin.json", StringComparison.OrdinalIgnoreCase)) continue;
                try { pkg.Data[name] = JsonNode.Parse(ReadEntry(entry, MaxEntryBytes, out _)); }
                catch { }
            }
        }
        catch (InvalidDataException)
        {
            pkg.LoadError = "不是有效的 ZIP / islandpkg";
        }
        catch (Exception ex)
        {
            pkg.LoadError = $"{ex.GetType().Name}: {ex.Message}";
        }
        return pkg;
    }

    private static void ApplyManifest(IslandPackage pkg, string json)
    {
        var node = JsonNode.Parse(json) as JsonObject
                   ?? throw new InvalidDataException("plugin.json 不是对象");

        pkg.Id = Str(node, "id");
        pkg.Name = Str(node, "name");
        pkg.Version = Str(node, "version");
        pkg.Owner = Str(node, "owner");
        pkg.Runtime = Str(node, "runtime");
        pkg.Entry = Str(node, "entry");
        if (string.IsNullOrWhiteSpace(pkg.Entry)) pkg.Entry = "main.js";

        pkg.Api = Int(node, "api", 1);
        pkg.RefreshSeconds = Math.Clamp(Int(node, "refreshSeconds", 60), 5, 86400);

        if (node["capabilities"] is JsonArray caps)
            pkg.Capabilities = caps.Select(c => c?.GetValue<string>() ?? "").Where(s => s.Length > 0).ToArray();

        if (node["permissions"] is JsonObject perms && perms["source.read"] is JsonValue sr
            && sr.TryGetValue<string>(out var sourceRead))
            pkg.SourceRead = sourceRead.Trim().ToLowerInvariant();

        if (node["network"] is JsonObject net)
        {
            pkg.NetworkMinRefreshSeconds = Int(net, "minRefreshSeconds", 0);

            if (net["hosts"] is JsonArray hosts)
                foreach (var h in hosts)
                    if (h?.GetValue<string>() is { Length: > 0 } host)
                        pkg.NetworkHosts.Add(host);

            if (net["sources"] is JsonArray sources)
                foreach (var item in sources.OfType<JsonObject>())
                {
                    string key = Str(item, "key");
                    string url = Str(item, "url");
                    if (key.Length == 0 || url.Length == 0) continue;
                    pkg.NetworkSources.Add(new IslandNetworkSource { Key = key, Url = url });
                }
        }

        if (node["settings"] is JsonArray settings)
        {
            foreach (var s in settings.OfType<JsonObject>())
            {
                string key = Str(s, "key");
                if (key.Length == 0) continue;
                var def = new IslandSettingDef
                {
                    Key = key,
                    Label = Str(s, "label"),
                    Type = Str(s, "type"),
                    Default = NodeToString(s["default"]),
                    MaxItems = Int(s, "maxItems", 0),
                    Multiline = s["multiline"] is JsonValue mv && mv.TryGetValue<bool>(out var ml) && ml,
                    Unit = Str(s, "unit"),
                };

                if (s["choices"] is JsonArray choices)
                {
                    foreach (var c in choices.OfType<JsonObject>())
                    {
                        string value = Str(c, "value");
                        def.Choices.Add((Str(c, "label") is { Length: > 0 } l ? l : value, value));
                    }
                }

                if (s["item"] is JsonArray itemFields)
                {
                    foreach (var f in itemFields.OfType<JsonObject>())
                    {
                        string fk = Str(f, "key");
                        if (fk.Length == 0) continue;
                        def.Item.Add(new IslandSettingDef
                        {
                            Key = fk,
                            Label = Str(f, "label"),
                            Type = Str(f, "type"),
                            Default = NodeToString(f["default"]),
                            Multiline = f["multiline"] is JsonValue mv2 && mv2.TryGetValue<bool>(out var ml2) && ml2,
                            Unit = Str(f, "unit"),
                        });
                    }
                }

                pkg.Settings.Add(def);
            }
        }

        if (string.IsNullOrWhiteSpace(pkg.Id))
            throw new InvalidDataException("清单缺少 id");
        if (string.IsNullOrWhiteSpace(pkg.Name)) pkg.Name = pkg.Id;
    }

    private static string Str(JsonObject o, string name)
        => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";

    private static int Int(JsonObject o, string name, int fallback)
        => o[name] is JsonValue v && v.TryGetValue<int>(out var i) ? i : fallback;

    private static string NodeToString(JsonNode? n)
    {
        if (n is null) return "";
        if (n is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s;
            if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            if (v.TryGetValue<double>(out var d)) return d.ToString("0.####");
            return v.ToJsonString();
        }
        return n.ToJsonString();
    }

    private static string ReadEntry(ZipArchiveEntry entry)
        => ReadEntry(entry, MaxEntryBytes, out _);

    private static string ReadEntry(ZipArchiveEntry entry, int cap, out bool truncated)
    {
        using var stream = entry.Open();
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, true);
        var buffer = new char[cap];
        int read = reader.ReadBlock(buffer, 0, cap);
        truncated = !reader.EndOfStream;
        return new string(buffer, 0, read);
    }

    private static string ReadCapped(string path, int cap, out bool truncated)
    {
        using var stream = File.OpenRead(path);
        using var reader = new StreamReader(stream, System.Text.Encoding.UTF8, true);
        var buffer = new char[cap];
        int read = reader.ReadBlock(buffer, 0, cap);
        truncated = !reader.EndOfStream;
        return new string(buffer, 0, read);
    }

    /// <summary>
    /// 包内相对路径 → 本机绝对路径（<c>image</c> 图元、自定义图标这类外部资源用）。
    ///
    /// <para>目录形态直接指过去；zip 形态按需把这一个文件解到
    /// <c>_state\assets\&lt;id&gt;\&lt;包时间戳&gt;\...</c>，同一个包不会反复解。
    /// 越界（<c>..</c> / 绝对路径）一律拒绝。</para>
    /// </summary>
    public string? ResolveAsset(string relative)
    {
        if (string.IsNullOrWhiteSpace(relative)) return null;
        string rel = relative.Replace('\\', '/').TrimStart('/');
        if (rel.Length == 0 || rel.Contains("..") || Path.IsPathRooted(rel)) return null;

        try
        {
            if (Directory.Exists(SourcePath))
            {
                string? direct = ResolveWithin(SourcePath, rel);
                return direct != null && File.Exists(direct) ? direct : null;
            }

            if (!File.Exists(SourcePath)) return null;

            string cacheDir = Path.Combine(IslandPackage.RootDir, "_state", "assets",
                SanitizeId(Id), Stamp.Ticks.ToString(CultureInfo.InvariantCulture));
            string? target = ResolveWithin(cacheDir, rel);
            if (target == null) return null;
            if (File.Exists(target)) return target;

            using var zip = ZipFile.OpenRead(SourcePath);
            var entry = zip.Entries.FirstOrDefault(
                e => e.FullName.Replace('\\', '/').Equals(rel, StringComparison.OrdinalIgnoreCase));
            if (entry == null || entry.Length > 4 * 1024 * 1024) return null;

            Directory.CreateDirectory(Path.GetDirectoryName(target)!);
            entry.ExtractToFile(target, true);
            return target;
        }
        catch (Exception ex)
        {
            Logger.Debug($"[JsCompat] 解出资源失败 {relative}: {ex.Message}");
            return null;
        }
    }

    private static string SanitizeId(string id)
    {
        var sb = new System.Text.StringBuilder(id.Length);
        foreach (char c in id) sb.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        return sb.Length == 0 ? "pkg" : sb.ToString();
    }

    private static string? ResolveWithin(string root, string relative)
    {
        try
        {
            string full = Path.GetFullPath(Path.Combine(root, relative));
            string rootFull = Path.GetFullPath(root) + Path.DirectorySeparatorChar;
            return full.StartsWith(rootFull, StringComparison.OrdinalIgnoreCase) ? full : null;
        }
        catch { return null; }
    }
}
