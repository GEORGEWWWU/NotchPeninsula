using System.Text;
using System.Text.Json;

namespace NotchPeninsula
{
    /// <summary>求值时用到的全部事实，由 MediaController 每拍采集一次。</summary>
    internal sealed class SessionFacts
    {
        public string AppId = "";
        public bool SmtcPresent;
        public bool SmtcPlaying;
        public string MediaTitle = "";
        public bool ViewKnown;
        public bool ViewVisible = true;
        public bool ExtActive;
        public bool ExtPlaying;
        public IReadOnlyList<SessionValidity.WindowSnapshot> Windows = Array.Empty<SessionValidity.WindowSnapshot>();
    }

    /// <summary>
    /// 在线规则求值器：读 <see cref="DeadSessionRules.CurrentJson"/>，按 apps[].match 找段、
    /// rules 顺序求值，用 confirmTicks 做迟滞，没命中走 defaults.fallback。
    ///
    /// <para>客户端只提供事实 + 解释规则，不内置任何 App 的判定逻辑。</para>
    /// </summary>
    internal static class DeadSessionEngine
    {
        private readonly record struct RuleState(string Raw, int Streak, string Committed);

        private static readonly object Gate = new();
        private static readonly Dictionary<string, RuleState> States = new(StringComparer.OrdinalIgnoreCase);

        private static string _parsedJson = "";
        private static JsonDocument? _parsed;

        internal static void Reset(string? appId = null)
        {
            lock (Gate)
            {
                if (string.IsNullOrEmpty(appId)) States.Clear();
                else States.Remove(appId);
            }
        }

        /// <summary>
        /// 返回 true = 规则给出了结论；false = 没有匹配的 App 段或 fallback 为 legacy，
        /// 调用方继续走客户端内置兜底。
        /// </summary>
        internal static bool TryGetVerdict(SessionFacts facts, out string verdict)
        {
            verdict = "";
            JsonDocument? doc = Parsed();
            if (doc == null) return false;

            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("apps", out JsonElement apps) || apps.ValueKind != JsonValueKind.Array)
                return false;

            // 身份匹配：同一 App 段内取「最长命中」（最具体），并支持 appIdEquals 精确匹配。
            // 纯子串匹配本身是 appIdContains 的语义，但多个 App 段互相包含时，
            // 只取第一个命中会误选到更宽的那段——所以这里按命中长度取最优。
            JsonElement app = default;
            int bestMatch = -1;

            foreach (JsonElement candidate in apps.EnumerateArray())
            {
                if (!candidate.TryGetProperty("match", out JsonElement match)) continue;

                if (match.TryGetProperty("appIdEquals", out JsonElement equals))
                {
                    foreach (JsonElement exact in equals.EnumerateArray())
                    {
                        string? text = exact.GetString();
                        if (string.IsNullOrEmpty(text)) continue;
                        if (string.Equals(facts.AppId, text, StringComparison.OrdinalIgnoreCase))
                        {
                            bestMatch = int.MaxValue;
                            app = candidate;
                            break;
                        }
                    }
                    if (bestMatch == int.MaxValue) break;
                }

                if (!match.TryGetProperty("appIdContains", out JsonElement keys)) continue;
                foreach (JsonElement key in keys.EnumerateArray())
                {
                    string? text = key.GetString();
                    if (string.IsNullOrEmpty(text)) continue;
                    if (!facts.AppId.Contains(text, StringComparison.OrdinalIgnoreCase)) continue;
                    if (text.Length > bestMatch)
                    {
                        bestMatch = text.Length;
                        app = candidate;
                    }
                }
            }

            if (bestMatch < 0) return false;

            int defaultTicks = 2;
            string fallback = "legacy";
            if (root.TryGetProperty("defaults", out JsonElement defaults))
            {
                if (defaults.TryGetProperty("confirmTicks", out JsonElement dct) && dct.TryGetInt32(out int dt)) defaultTicks = dt;
                if (defaults.TryGetProperty("fallback", out JsonElement dfb)) fallback = dfb.GetString() ?? "legacy";
            }

            string raw = "";
            int confirm = defaultTicks;

            if (app.TryGetProperty("rules", out JsonElement rules) && rules.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement rule in rules.EnumerateArray())
                {
                    if (!rule.TryGetProperty("when", out JsonElement when)) continue;
                    if (!Evaluate(when, facts)) continue;

                    raw = rule.TryGetProperty("verdict", out JsonElement v) ? v.GetString() ?? "" : "";
                    confirm = rule.TryGetProperty("confirmTicks", out JsonElement c) && c.TryGetInt32(out int cc)
                        ? cc : defaultTicks;
                    break;
                }
            }

            if (raw.Length == 0)
            {
                if (fallback == "legacy") return false;
                raw = fallback;
            }

            string appOnUnknown = "alive";
            if (app.TryGetProperty("onUnknown", out JsonElement ou)) appOnUnknown = ou.GetString() ?? "alive";

            lock (Gate)
            {
                States.TryGetValue(facts.AppId, out RuleState state);
                int streak = string.Equals(raw, state.Raw, StringComparison.Ordinal) ? state.Streak + 1 : 1;
                string committed = string.IsNullOrEmpty(state.Committed) ? "pending" : state.Committed;
                if (confirm <= 0 || streak >= confirm) committed = raw;
                States[facts.AppId] = new RuleState(raw, streak, committed);
                verdict = committed == "unknown" ? appOnUnknown : committed;
            }

            return true;
        }

        // ---- 规则解析 ----

        private static JsonDocument? Parsed()
        {
            string json = DeadSessionRules.CurrentJson;
            if (json.Length == 0) return null;

            lock (Gate)
            {
                if (ReferenceEquals(_parsed, null) || !string.Equals(json, _parsedJson, StringComparison.Ordinal))
                {
                    _parsed?.Dispose();
                    try { _parsed = JsonDocument.Parse(json); _parsedJson = json; }
                    catch { _parsed = null; _parsedJson = ""; }
                }
                return _parsed;
            }
        }

        // ---- 条件求值 ----

        private static bool Evaluate(JsonElement node, SessionFacts facts)
        {
            if (node.ValueKind != JsonValueKind.Object) return false;

            if (node.TryGetProperty("all", out JsonElement all))
            {
                foreach (JsonElement child in all.EnumerateArray())
                    if (!Evaluate(child, facts)) return false;
                return true;
            }

            if (node.TryGetProperty("any", out JsonElement any))
            {
                foreach (JsonElement child in any.EnumerateArray())
                    if (Evaluate(child, facts)) return true;
                return false;
            }

            if (node.TryGetProperty("not", out JsonElement not)) return !Evaluate(not, facts);

            if (!node.TryGetProperty("fact", out JsonElement factElement)) return false;
            string fact = factElement.GetString() ?? "";

            switch (fact)
            {
                case "smtc.present": return CompareBool(node, facts.SmtcPresent);
                case "smtc.playing": return CompareBool(node, facts.SmtcPlaying);
                case "view.player.known": return CompareBool(node, facts.ViewKnown);
                case "view.player.visible": return CompareBool(node, facts.ViewVisible);
                case "ext.active": return CompareBool(node, facts.ExtActive);
                case "ext.playing": return CompareBool(node, facts.ExtPlaying);

                case "win.any":
                case "win.count":
                {
                    bool hasWhere = node.TryGetProperty("where", out JsonElement where);
                    int count = 0;
                    foreach (var window in facts.Windows)
                        if (!hasWhere || MatchWindow(window, where, facts.MediaTitle)) count++;
                    return fact == "win.any" ? CompareBool(node, count > 0) : CompareInt(node, count);
                }

                default:
                    // 不认识的事实一律 false（fail-closed）
                    return false;
            }
        }

        private static bool MatchWindow(SessionValidity.WindowSnapshot window, JsonElement where, string mediaTitle)
        {
            if (where.ValueKind != JsonValueKind.Object) return false;

            if (where.TryGetProperty("visible", out JsonElement visible) && visible.GetBoolean() != window.Visible) return false;
            if (where.TryGetProperty("foreground", out JsonElement foreground) && foreground.GetBoolean() != window.Foreground) return false;
            if (where.TryGetProperty("iconic", out JsonElement iconic) && iconic.GetBoolean() != window.Iconic) return false;
            if (where.TryGetProperty("titleNonEmpty", out JsonElement nonEmpty) && nonEmpty.GetBoolean() != (window.Title.Length > 0)) return false;
            if (where.TryGetProperty("blankTitle", out JsonElement blank) && blank.GetBoolean() != (window.Title.Length == 0)) return false;
            if (where.TryGetProperty("titleContainsAny", out JsonElement contains) && !ContainsAny(window.Title, contains)) return false;
            if (where.TryGetProperty("titleNotContainsAny", out JsonElement notContains) && ContainsAny(window.Title, notContains)) return false;
            if (where.TryGetProperty("classContainsAny", out JsonElement classes) && !ContainsAny(window.Class, classes)) return false;
            if (where.TryGetProperty("minWidth", out JsonElement minWidth) && window.Width < minWidth.GetInt32()) return false;
            if (where.TryGetProperty("minHeight", out JsonElement minHeight) && window.Height < minHeight.GetInt32()) return false;

            if (where.TryGetProperty("titleMatchesMedia", out JsonElement matches) && matches.GetBoolean())
            {
                string want = Normalize(mediaTitle);
                if (want.Length == 0) return false;
                if (!Normalize(window.Title).Contains(want, StringComparison.Ordinal)) return false;
            }

            // role 等尚未支持的条件：不匹配（而不是整体放行），避免误判。
            if (where.TryGetProperty("role", out _)) return false;

            return true;
        }

        private static bool ContainsAny(string haystack, JsonElement needles)
        {
            foreach (JsonElement needle in needles.EnumerateArray())
            {
                string? text = needle.GetString();
                if (!string.IsNullOrEmpty(text) && haystack.Contains(text, StringComparison.OrdinalIgnoreCase)) return true;
            }
            return false;
        }

        private static bool CompareBool(JsonElement node, bool actual)
        {
            bool expected = true;
            if (node.TryGetProperty("value", out JsonElement value)) expected = value.GetBoolean();
            bool equal = expected == actual;
            string op = node.TryGetProperty("op", out JsonElement opElement) ? opElement.GetString() ?? "eq" : "eq";
            return op == "ne" ? !equal : equal;
        }

        private static bool CompareInt(JsonElement node, int actual)
        {
            int expected = 0;
            if (node.TryGetProperty("value", out JsonElement value)) expected = value.GetInt32();
            string op = node.TryGetProperty("op", out JsonElement opElement) ? opElement.GetString() ?? "eq" : "eq";
            return op switch
            {
                "ne" => actual != expected,
                "gt" => actual > expected,
                "gte" => actual >= expected,
                "lt" => actual < expected,
                "lte" => actual <= expected,
                _ => actual == expected,
            };
        }

        private static string Normalize(string text)
        {
            var sb = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                if (char.IsWhiteSpace(c) || char.IsPunctuation(c) || char.IsSymbol(c)) continue;
                sb.Append(char.ToLowerInvariant(c));
            }
            return sb.ToString();
        }
    }
}
