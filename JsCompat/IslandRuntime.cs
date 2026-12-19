using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jint;
using Jint.Runtime;

namespace NotchPeninsula.JsCompat;

/// <summary>岛仔 <c>status</c> 输出的精简模型（只保留能画出来的字段）。</summary>
public sealed class IslandStatus
{
    public string State = "";
    public string Label = "";
    public string Summary = "";
    public string Alert = "";
    public string Note = "";
    public double? ProgressPct;
    public List<(string Label, string Value)> Metrics = new();
    public List<(string Text, string Value)> Items = new();
    public double[] Series = Array.Empty<double>();
    public string[] Tags = Array.Empty<string>();
}

/// <summary>一次 refresh 的结果快照。渲染线程只读，绝不回写 —— 靠换引用发布。</summary>
public sealed class IslandOutput
{
    public string Card = "";
    public string PinnedText = "";
    public string PinnedValue = "";
    public string PinnedIcon = "";
    public long? NextRefreshUnixMs;

    public string NoticeId = "";
    public string NoticeTitle = "";
    public string NoticeBody = "";

    public IslandStatus? Status;
    public IslandCanvas? Canvas;
    public IslandCanvas? PinnedCanvas;
    public JsonNode? Storage;

    public string Error = "";
    public double DurationMs;
    public string RawJson = "";

    public bool HasVisual => Card.Length > 0 || PinnedText.Length > 0 || Status != null || Canvas != null || PinnedCanvas != null;
    public bool HasNotice => NoticeTitle.Length > 0;
}

/// <summary>
/// 岛仔脚本执行器。每次调用新建一个 Jint 引擎 —— 这正好对应岛仔「每次从头运行、变量不留」
/// 的语义，省掉了「重置全局作用域」这种最容易留脏状态的操作。
///
/// <para><b>限额：</b>岛仔是 30ms / 4MiB。这里放到 800ms / 8MiB：Jint 是托管解释器，
/// 首次运行还要吃一层 JIT 预热；把硬限制卡在 30ms 只会让「第一次刷新必然失败」。
/// 实际耗时每轮都记下来，超过 30ms 会落一条 Warn —— 保证能力上限一致，但不误杀。</para>
/// </summary>
public static class IslandRuntime
{
    public const int TimeoutMs = 800;
    public const long MemoryLimitBytes = 8 * 1024 * 1024;
    public const int MaxStatements = 500_000;

    private static int _warmed;

    /// <summary>预热：把 Jint 的解析 / 编译路径先跑一遍，避免第一个真实插件吃 300ms 冷启动。</summary>
    public static void Warmup()
    {
        if (Interlocked.Exchange(ref _warmed, 1) != 0) return;
        try { Execute("function refresh(){return null}", "{}", out _, out _); }
        catch { }
    }

    /// <summary>执行脚本入口，返回输出的 JSON 文本（脚本直接 return 字符串也接受）。</summary>
    /// <summary>
    /// 岛仔的 QuickJS 环境自带 <c>console</c>，并把输出送进宿主日志。Jint 没有这个东西，
    /// 3 个市集插件（期货、服务面板等）在 refresh 里直接 console.log，缺了就是「console is not defined」直接崩。
    ///
    /// <para>这里给一个只收集前 20 条的轻量实现，执行完由 <see cref="LogConsole"/> 落到 DEBUG 日志，
    /// 既不打断脚本，也不会刷屏。</para>
    /// </summary>
    private const string ConsolePrelude = """
        (function () {
            var logs = [];
            function push(tag) {
                return function () {
                    if (logs.length >= 20) return;
                    try {
                        var parts = [];
                        for (var i = 0; i < arguments.length; i++) {
                            try { parts.push(String(arguments[i])); } catch (e) { parts.push('?'); }
                        }
                        logs.push(tag + parts.join(' '));
                    } catch (e) { }
                };
            }
            globalThis.console = {
                log: push(''), info: push(''), debug: push(''),
                warn: push('[warn] '), error: push('[error] ')
            };
            globalThis.__nps_logs = logs;
        })();
        """;

    private static void LogConsole(Engine engine)
    {
        try
        {
            var value = engine.Evaluate("JSON.stringify(globalThis.__nps_logs || [])");
            string json = value.IsNull() || value.IsUndefined() ? "" : value.AsString();
            if (json.Length <= 2) return;
            Logger.Debug($"[JsCompat:console] {json}");
        }
        catch { }
    }

    /// <summary>预解析 / 预分析脚本（Jint 的 Prepared 可跨引擎复用且线程安全）。
    /// 失败返回 false，调用方退回每次直接执行原文本。</summary>
    internal static bool TryPrepare(string script, out Jint.Prepared<Acornima.Ast.Script> prepared)
    {
        try
        {
            prepared = Engine.PrepareScript(script, "island.js", false);
            return true;
        }
        catch (Exception ex)
        {
            Logger.Debug($"[JsCompat] 脚本预解析失败，回退逐次解析：{ex.Message}");
            prepared = default;
            return false;
        }
    }

    public static string Execute(string script, string inputJson, out double elapsedMs, out string error)
        => Execute(script, prepared: null, inputJson, out elapsedMs, out error);

    public static string Execute(string script, Jint.Prepared<Acornima.Ast.Script>? prepared, string inputJson,
        out double elapsedMs, out string error)
    {
        var sw = Stopwatch.StartNew();
        error = "";
        try
        {
            var engine = new Engine(o =>
            {
                o.TimeoutInterval(TimeSpan.FromMilliseconds(TimeoutMs));
                o.LimitMemory(MemoryLimitBytes);
                o.MaxStatements(MaxStatements);
                o.Strict(false);
            });

            engine.SetValue("__nps_input", inputJson);
            engine.Execute(ConsolePrelude);   // 岛仔的 QuickJS 环境自带 console，Jint 没有
            // 有预解析产物就直接复用（省掉每轮重新 parse + 静态分析）；否则按原文执行
            if (prepared is { } p) engine.Execute(p);
            else engine.Execute(script);

            // 入口按全局函数名调用（岛仔 SDK v1 的约定）。没有 refresh 就当「本帧不显示」。
            engine.Execute(
                "globalThis.__nps_out = (typeof refresh === 'function') ? JSON.stringify(refresh(JSON.parse(__nps_input))) : null;");

            var value = engine.Evaluate("globalThis.__nps_out");
            LogConsole(engine);

            sw.Stop();
            elapsedMs = sw.Elapsed.TotalMilliseconds;
            return value.IsNull() || value.IsUndefined() ? "" : value.AsString();
        }
        catch (StatementsCountOverflowException)
        {
            sw.Stop();
            elapsedMs = sw.Elapsed.TotalMilliseconds;
            error = "脚本执行步数超限（疑似死循环）";
            return "";
        }
        catch (TimeoutException)
        {
            sw.Stop();
            elapsedMs = sw.Elapsed.TotalMilliseconds;
            error = $"脚本执行超过 {TimeoutMs}ms";
            return "";
        }
        catch (MemoryLimitExceededException)
        {
            sw.Stop();
            elapsedMs = sw.Elapsed.TotalMilliseconds;
            error = "脚本内存超过 8 MiB";
            return "";
        }
        catch (JavaScriptException ex)
        {
            sw.Stop();
            elapsedMs = sw.Elapsed.TotalMilliseconds;
            error = ex.Message;
            return "";
        }
        catch (Exception ex)
        {
            sw.Stop();
            elapsedMs = sw.Elapsed.TotalMilliseconds;
            error = $"{ex.GetType().Name}: {ex.Message}";
            return "";
        }
    }

    /// <summary>把脚本返回的 JSON 解析成渲染用的快照。解析失败只记错误，不抛。</summary>
    public static IslandOutput Parse(string rawJson, double elapsedMs, string error,
        Func<string, string?>? resolveAsset = null)
    {
        var output = new IslandOutput { RawJson = rawJson, DurationMs = elapsedMs, Error = error };
        if (error.Length > 0 || rawJson.Length == 0) return output;

        JsonNode? node;
        try { node = JsonNode.Parse(rawJson); }
        catch (JsonException ex)
        {
            output.Error = "返回值不是合法 JSON：" + ex.Message;
            return output;
        }

        if (node is not JsonObject root)
        {
            // 直接 return "一句话" 也当作 card 处理 —— 岛仔脚本里很常见。
            if (node is JsonValue v && v.TryGetValue<string>(out var plain)) output.Card = plain;
            return output;
        }

        output.Card = Text(root["card"]);
        output.Storage = root["storage"];
        output.NextRefreshUnixMs = Long(root["next_refresh_at"]) is long sec and > 0 ? sec * 1000 : null;

        if (root["pinned"] is JsonObject pinned)
        {
            output.PinnedText = Text(pinned["text"]);
            output.PinnedValue = Text(pinned["value"]);
            output.PinnedIcon = Text(pinned["icon"]);
            output.PinnedCanvas = IslandCanvas.Parse(pinned["canvas"], resolveAsset);
        }

        if (root["notice"] is JsonObject notice)
        {
            output.NoticeId = Text(notice["id"]);
            output.NoticeTitle = Text(notice["title"]);
            output.NoticeBody = Text(notice["body"]);
        }

        if (root["status"] is JsonObject status) output.Status = ParseStatus(status);
        output.Canvas = IslandCanvas.Parse(root["canvas"], resolveAsset);
        return output;
    }

    private static IslandStatus ParseStatus(JsonObject o)
    {
        var s = new IslandStatus
        {
            State = Text(o["state"]),
            Label = Text(o["label"]),
            Summary = Text(o["summary"]),
            Alert = Text(o["alert"]),
            Note = Text(o["note"]),
        };

        if (Double(o["progress_pct"]) is double pct) s.ProgressPct = Math.Clamp(pct, 0, 100);

        if (o["metrics"] is JsonArray metrics)
        {
            foreach (var m in metrics.OfType<JsonObject>().Take(6))
                s.Metrics.Add((Text(m["label"]), Text(m["value"])));
        }

        if (o["items"] is JsonArray items)
        {
            foreach (var item in items.OfType<JsonObject>().Take(8))
            {
                string text = FirstText(item, "text", "subject", "name", "title", "label");
                string value = FirstText(item, "value", "detail", "change", "price", "when");
                if (text.Length == 0) continue;
                s.Items.Add((text, value));
            }
        }

        if (o["series"] is JsonArray series)
        {
            var pts = new List<double>();
            foreach (var p in series)
            {
                if (Double(p) is double d) pts.Add(d);
                if (pts.Count >= 48) break;
            }
            s.Series = pts.ToArray();
        }

        if (o["tags"] is JsonArray tags)
            s.Tags = tags.Select(t => Text(t)).Where(t => t.Length > 0).Take(4).ToArray();

        return s;
    }

    private static string FirstText(JsonObject o, params string[] names)
    {
        foreach (var name in names)
        {
            string v = Text(o[name]);
            if (v.Length > 0) return v;
        }
        return "";
    }

    internal static string Text(JsonNode? n)
    {
        if (n is null) return "";
        if (n is JsonValue v)
        {
            if (v.TryGetValue<string>(out var s)) return s;
            if (v.TryGetValue<bool>(out var b)) return b ? "true" : "false";
            if (v.TryGetValue<double>(out var d)) return d.ToString("0.####");
        }
        return n is JsonObject or JsonArray ? n.ToJsonString() : "";
    }

    private static double? Double(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<double>(out var d)) return d;
            if (v.TryGetValue<string>(out var s) && double.TryParse(s, out var parsed)) return parsed;
        }
        return null;
    }

    private static long? Long(JsonNode? n)
    {
        if (n is JsonValue v)
        {
            if (v.TryGetValue<long>(out var l)) return l;
            if (v.TryGetValue<double>(out var d)) return (long)d;
            if (v.TryGetValue<string>(out var s) && long.TryParse(s, out var parsed)) return parsed;
        }
        return null;
    }
}
