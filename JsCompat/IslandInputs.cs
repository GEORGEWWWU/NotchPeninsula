using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Microsoft.Win32;

namespace NotchPeninsula.JsCompat;

/// <summary>
/// 岛仔脚本的「宿主注入输入」：<c>input.inputState</c> / <c>input.devices</c> / <c>input.source</c>。
///
/// <para><b>都是通用能力，没有按插件特判</b>：谁读这几个字段谁就拿到，读不到就是 undefined，
/// 插件自己会走「未知态」分支（岛仔的插件都写了这条兜底）。</para>
///
/// <list type="bullet">
/// <item><c>inputState</c>：输入语言 / 中英模式 / 大写·数字·滚动锁定（输入状态灯那类插件用）。</item>
/// <item><c>devices</c>：摄像头 / 麦克风正在被哪个程序占用（读 Windows 的
/// <c>CapabilityAccessManager</c> 账本，隐私指示那类插件用）。</item>
/// <item><c>source</c>：用户自己放的本地数据文件
/// <c>plugins\js\_source\&lt;插件 id&gt;.json</c>（需要桥接数据的插件用）。</item>
/// </list>
/// </summary>
internal static class IslandInputs
{
    // ---- 输入状态 ----

    public static JsonObject BuildState()
    {
        var state = new JsonObject
        {
            ["capsLock"] = (Win32.GetKeyState(0x14) & 1) != 0,     // VK_CAPITAL
            ["numLock"] = (Win32.GetKeyState(0x90) & 1) != 0,      // VK_NUMLOCK
            ["scrollLock"] = (Win32.GetKeyState(0x91) & 1) != 0,   // VK_SCROLL
        };

        try
        {
            int langId = GetKeyboardLayout(0).ToInt32() & 0xFFFF;
            if (langId != 0) state["language"] = new CultureInfo(langId).Name;

            string mode = ReadImeMode();
            if (mode.Length > 0) state["mode"] = mode;
        }
        catch (Exception ex)
        {
            Logger.Debug($"[JsCompat] 读取输入状态失败: {ex.Message}");
        }

        return state;
    }

    private const int WM_IME_CONTROL = 0x0283;
    private const int IMC_GETCONVERSIONMODE = 0x0001;
    private const int IME_CMODE_NATIVE = 0x0001;

    /// <summary>
    /// 中英模式：问前台窗口的默认 IME 窗口要 conversion mode。
    /// 走窗口消息而不是 ImmGetContext —— 后台线程拿不到别人的输入上下文，
    /// 发消息问 IME 窗口是跨进程也成立的做法。
    /// </summary>
    private static string ReadImeMode()
    {
        try
        {
            IntPtr foreground = GetForegroundWindow();
            if (foreground == IntPtr.Zero) return "";

            IntPtr imeWnd = ImmGetDefaultIMEWnd(foreground);
            if (imeWnd == IntPtr.Zero) return "";

            // 带超时：目标窗口卡住时 SendMessage 会一直等，后台刷新线程不能被它拖死
            var ok = SendMessageTimeout(imeWnd, WM_IME_CONTROL, (IntPtr)IMC_GETCONVERSIONMODE, IntPtr.Zero,
                SMTO_ABORTIFHUNG, 60, out IntPtr result);
            if (ok == IntPtr.Zero) return "";

            int mode = result.ToInt32();
            if (mode == 0) return "";   // 没有 IME 在用（纯英文键盘）：留给插件显示「—」

            return (mode & IME_CMODE_NATIVE) != 0 ? "native" : "alphanumeric";
        }
        catch { return ""; }
    }

    // ---- 设备占用（摄像头 / 麦克风）----

    private static readonly object DeviceLock = new();
    private static JsonObject? _deviceCache;
    private static long _deviceTick;
    private const int DeviceTtlMs = 4000;   // 4 秒内复用：注册表枚举比脚本本身还贵

    /// <summary>
    /// 摄像头 / 麦克风的占用名单：<c>{ camera: ["app.exe"], microphone: [...] }</c>。
    /// 读不到（注册表没有这一项 / 权限不够）就返回 null —— 让插件走「未知态」，
    /// 绝不编一个「一切正常」骗它。
    /// </summary>
    public static JsonObject? BuildDevices()
    {
        lock (DeviceLock)
        {
            long now = Environment.TickCount64;
            // 必须给副本：同一个 JsonNode 不能同时挂在两个父节点下，
            // 直接返回缓存会让 BuildInput 抛「The node already has a parent」，
            // 那一轮刷新就整个废掉（日志里每 200ms 一条就是这么来的）。
            if (now - _deviceTick < DeviceTtlMs && _deviceCache != null)
                return _deviceCache.DeepClone().AsObject();

            _deviceTick = now;
            List<string>? camera = ReadConsentStore("webcam");
            List<string>? microphone = ReadConsentStore("microphone");
            if (camera == null && microphone == null) { _deviceCache = null; return null; }

            var result = new JsonObject
            {
                ["camera"] = ToArray(camera),
                ["microphone"] = ToArray(microphone),
            };
            _deviceCache = result;
            return result.DeepClone().AsObject();
        }
    }

    private const string ConsentStore =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore";

    /// <summary>
    /// 读某个设备类别的「正在使用」名单。
    /// <c>LastUsedTimeStart != 0 &amp;&amp; LastUsedTimeStop == 0</c> = 此刻正在用。
    /// </summary>
    private static List<string>? ReadConsentStore(string kind)
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey($@"{ConsentStore}\{kind}\NonPackaged");
            if (root == null) return null;

            var names = new List<string>();
            foreach (string key in root.GetSubKeyNames())
            {
                using var sub = root.OpenSubKey(key);
                if (sub == null) continue;

                if (sub.GetValue("LastUsedTimeStop") is not long stop) continue;
                if (sub.GetValue("LastUsedTimeStart") is not long start) continue;
                if (stop != 0 || start == 0) continue;

                names.Add(DeviceName(key));
            }

            names.Sort(StringComparer.OrdinalIgnoreCase);
            return names;
        }
        catch (Exception ex)
        {
            Logger.Debug($"[JsCompat] 读取 {kind} 占用失败: {ex.Message}");
            return null;
        }
    }

    /// <summary>子键名是<em>用 # 代替反斜杠</em>的 exe 全路径，取文件名给人看。</summary>
    private static string DeviceName(string key)
    {
        string path = key.Replace('#', '\\');
        string name = Path.GetFileName(path);
        return name.Length > 0 ? name : path;
    }

    private static JsonArray ToArray(List<string>? names)
    {
        var arr = new JsonArray();
        if (names != null) foreach (string n in names) arr.Add(n);
        return arr;
    }

    // ---- 本地数据文件（input.source）----

    /// <summary>岛仔对数据源的读取上限（SDK 文档：两种来源最多读 128 KiB）。</summary>
    private const int MaxSourceBytes = 128 * 1024;

    /// <summary>
    /// 组出 <c>input.source</c>。形状按岛仔 SDK 的约定，**所有插件通用**：
    /// <code>{ status: "ready" | "offline", text, name, path, bytes, updated_at }</code>
    ///
    /// <para>没有授权（或没放数据）时返回 null —— 字段直接不出现，插件走它自己的
    /// <c>!source → unconfigured</c> 分支。绝不编一个假的 ready 骗它。</para>
    ///
    /// <para><c>source.read = "file"</c> 的插件用用户在设置页授权的那个文件；
    /// 其它插件（loopback 桥接 / 没声明）用 <c>_source\&lt;id&gt;.json</c> 这个手工投放点。</para>
    /// </summary>
    public static JsonObject? BuildSource(IslandPackage pkg, string authorizedPath)
    {
        string path = pkg.SourceRead == "file" && authorizedPath.Length > 0
            ? authorizedPath
            : Path.Combine(IslandPackage.RootDir, "_source", SafeName(pkg.Id) + ".json");

        try
        {
            if (!File.Exists(path))
            {
                // 授权过但文件没了：明确告诉插件 offline，它会显示「数据源不可用」而不是空着
                if (pkg.SourceRead == "file" && authorizedPath.Length > 0)
                    return new JsonObject { ["status"] = "offline", ["name"] = Path.GetFileName(path), ["path"] = path };
                return null;
            }

            var info = new FileInfo(path);
            if (info.Length > MaxSourceBytes) return null;

            string text = File.ReadAllText(path);   // UTF-8（含 BOM 自动识别）
            return new JsonObject
            {
                ["status"] = "ready",
                ["text"] = text,
                ["name"] = info.Name,
                ["path"] = info.FullName,
                ["bytes"] = info.Length,
                ["updated_at"] = new DateTimeOffset(info.LastWriteTimeUtc, TimeSpan.Zero).ToUnixTimeMilliseconds(),
            };
        }
        catch (Exception ex)
        {
            Logger.Warn($"[JsCompat] 读取数据源失败 {pkg.Id}: {ex.Message}");
            return new JsonObject { ["status"] = "offline", ["name"] = Path.GetFileName(path), ["path"] = path };
        }
    }

    private static string SafeName(string id)
    {
        var sb = new System.Text.StringBuilder(id.Length);
        foreach (char c in id) sb.Append(char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_');
        return sb.ToString();
    }

    // ---- P/Invoke ----

    [DllImport("user32.dll")]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("imm32.dll")]
    private static extern IntPtr ImmGetDefaultIMEWnd(IntPtr hWnd);

    private const uint SMTO_ABORTIFHUNG = 0x0002;

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern IntPtr SendMessageTimeout(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam,
        uint flags, uint timeout, out IntPtr result);
}
