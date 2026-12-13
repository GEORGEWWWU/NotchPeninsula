using System;
using System.Collections.Generic;
using System.Threading;

namespace NotchPeninsula
{
    /// <summary>外设电量：系统、蓝牙、Xbox 手柄、2.4G / 有线 HID 四条通路，供岛体常驻显示。</summary>
    internal enum BatteryTransport
    {
        System,       // 本机电池
        Bluetooth,    // 经典蓝牙 / BLE，走 Windows 的 DEVPKEY_Bluetooth_Battery
        Wireless24G   // 2.4G 接收器 / 有线无线一体的 HID 设备
    }

    internal readonly record struct BatteryDevice(
        string Id, string Name, int Percent, bool Charging, BatteryTransport Transport);

    /// <summary>
    /// 外设电量服务。
    ///
    /// <para>四条通路：
    /// ① 本机电池 <c>GetSystemPowerStatus</c>；
    /// ② 蓝牙：Windows 聚合属性 <c>DEVPKEY_Bluetooth_Battery</c>（不建 GATT 连接）；
    /// ③ Xbox 手柄：XInput 的电池接口；
    /// ④ 2.4G / 有线 HID：按 772 条协议表逐接口匹配，走各族私有协议（见
    ///    DeviceBattery.Families / .Indep / .Hidpp）。</para>
    ///
    /// <para>探测在后台线程做（一个接口最长几百毫秒，一轮可能一两秒），
    /// 渲染线程只读快照，绝不阻塞出帧。</para>
    /// </summary>
    internal static unsafe partial class DeviceBattery
    {
        private const long ProbeIntervalMs = 15_000;    // 与上游一致：15s 一轮
        private const long EmptyRetryMs = 3_000;        // 一个都没读到：快些重试
        private const int RetainMissingMs = 300_000;    // 休眠/离线的读数保留 5 分钟
        private const int HidTransientMissLimit = 10;   // 连续漏这么多次才移除（接收器偶尔忙）

        private static readonly object Sync = new();
        private static BatteryDevice[] _snapshot = Array.Empty<BatteryDevice>();
        private static readonly Dictionary<string, int> _missCounts = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, long> _lastSeenMs = new(StringComparer.OrdinalIgnoreCase);

        private static long _lastProbeMs = long.MinValue / 2;
        private static volatile bool _probing;
        private static int _revision;

        /// <summary>快照版本号：渲染侧据此判断「这次要不要重算宽度」。</summary>
        public static int Revision
        {
            get { lock (Sync) return _revision; }
        }

        public static BatteryDevice[] Snapshot()
        {
            lock (Sync) return _snapshot;
        }

        /// <summary>
        /// 常驻显示的那一台：优先电量最低且未充电的（≤25% 时才抢位），否则取排序后的第一台。
        /// 排序固定为「本机 → 2.4G → 蓝牙」，同名再按名字，避免每轮抖动。
        /// </summary>
        public static BatteryDevice? Primary()
        {
            var list = Snapshot();
            if (list.Length == 0) return null;

            BatteryDevice? low = null;
            foreach (var d in list)
            {
                if (d.Charging || d.Percent > 25) continue;
                if (low == null || d.Percent < low.Value.Percent) low = d;
            }
            return low ?? list[0];
        }

        /// <summary>设备树变化时（WM_DEVICECHANGE）立即重扫，不等 15s 周期。</summary>
        public static void RequestRefresh() => _lastProbeMs = long.MinValue / 2;

        /// <summary>
        /// 渲染线程每帧调用：到点就丢一个后台探测任务。已经在探测时直接返回，不排队。
        /// </summary>
        public static void Tick()
        {
            if (_probing) return;

            bool empty;
            lock (Sync) empty = _snapshot.Length == 0;

            long now = Environment.TickCount64;
            if (now - _lastProbeMs < (empty ? EmptyRetryMs : ProbeIntervalMs)) return;

            _lastProbeMs = now;
            _probing = true;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                try
                {
                    var fresh = CollectAll();
                    lock (Sync)
                    {
                        var merged = MergeWithGrace(_snapshot, fresh);
                        bool first = _revision == 0;
                        if (first || !SameAs(_snapshot, merged))
                        {
                            _snapshot = merged;
                            _revision++;
                            // 首轮一定要留痕：读不到设备时也能从日志确认「确实扫过一遍」，
                            // 而不是探测根本没跑起来。
                            Logger.Info($"[外设电量] {(first ? "首轮" : "更新")} {merged.Length} 台：{Describe(merged)}");
                        }
                    }
                }
                catch (Exception ex)
                {
                    Logger.Debug($"[外设电量] 探测失败：{ex.Message}");
                }
                finally { _probing = false; }
            });
        }

        /// <summary>启动时先扫一轮：别等第一次上岛才去打开一堆 HID 句柄。</summary>
        public static void WarmUp()
        {
            RequestRefresh();
            Tick();
        }

        // ── 一轮完整采集 ────────────────────────────────────────
        private static BatteryDevice[] CollectAll()
        {
            var seen = new Dictionary<string, BatteryDevice>(StringComparer.OrdinalIgnoreCase);
            var scores = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            // 本机电池：台式机没有就不占位
            var sys = ProbeSystemBattery();
            if (sys != null) Add(sys.Value, 0);

            foreach (var d in ProbeBluetoothBatteries()) Add(d, 0);
            foreach (var d in XInputBattery.Collect()) Add(d, 0);

            ProbeHidProtocols(Add);

            var list = new List<BatteryDevice>(seen.Count);
            foreach (var pair in seen)
            {
                _lastSeenMs[pair.Key] = Environment.TickCount64;
                list.Add(pair.Value);
            }

            list.Sort(static (a, b) =>
            {
                int ra = Rank(a.Transport), rb = Rank(b.Transport);
                return ra != rb ? ra.CompareTo(rb) : string.CompareOrdinal(a.Name, b.Name);
            });
            return list.ToArray();

            // 同名设备只留一台（双模键鼠会同时出现在蓝牙与 2.4G 两条通路）；
            // 同一个 key 有多个来源时按优先级打分取高的。
            void Add(BatteryDevice d, int baseScore)
            {
                string key = NameKey(d.Name);
                if (key.Length == 0) return;

                int score = baseScore + 100
                            + (d.Charging ? 40 : 0)
                            + (d.Transport == BatteryTransport.Wireless24G ? 20 : 0);

                if (scores.TryGetValue(key, out int old) && old >= score) return;
                scores[key] = score;
                seen[key] = d;
            }
        }

        private static int Rank(BatteryTransport t) => t switch
        {
            BatteryTransport.System => 0,
            BatteryTransport.Wireless24G => 1,
            _ => 2
        };

        /// <summary>同名设备只留一台（双模键鼠会同时出现在蓝牙与 2.4G 两条通路）。</summary>
        private static string NameKey(string s)
        {
            var sb = new System.Text.StringBuilder(s.Length);
            foreach (char c in s)
                if (char.IsLetterOrDigit(c)) sb.Append(char.ToLowerInvariant(c));
            return sb.ToString();
        }

        /// <summary>
        /// 漏掉的设备不能立刻从岛上撤掉：2.4G 鼠标微休眠、接收器忙、蓝牙耳机短暂待机
        /// 都会漏一轮。5 分钟内视为「休眠 / 离线」，之后才真正移除。
        /// </summary>
        private static BatteryDevice[] MergeWithGrace(BatteryDevice[] previous, BatteryDevice[] fresh)
        {
            var result = new List<BatteryDevice>(fresh.Length + 2);
            var freshKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var d in fresh)
            {
                string key = NameKey(d.Name);
                freshKeys.Add(key);
                _missCounts.Remove(key);
                result.Add(d);
            }

            long now = Environment.TickCount64;
            foreach (var prev in previous)
            {
                string key = NameKey(prev.Name);
                if (freshKeys.Contains(key)) continue;

                _lastSeenMs.TryGetValue(key, out long last);
                _missCounts.TryGetValue(key, out int miss);
                miss++;

                bool retain = now - last <= RetainMissingMs && miss <= (RetainMissingMs / 3000);
                if (prev.Transport == BatteryTransport.Wireless24G && miss <= HidTransientMissLimit) retain = true;

                if (retain)
                {
                    _missCounts[key] = miss;
                    result.Add(prev);
                    freshKeys.Add(key);
                }
                else
                {
                    _missCounts.Remove(key);
                    _lastSeenMs.Remove(key);
                }
            }

            result.Sort(static (a, b) =>
            {
                int ra = Rank(a.Transport), rb = Rank(b.Transport);
                return ra != rb ? ra.CompareTo(rb) : string.CompareOrdinal(a.Name, b.Name);
            });
            return result.ToArray();
        }

        private static bool SameAs(BatteryDevice[] a, BatteryDevice[] b)
        {
            if (a.Length != b.Length) return false;
            for (int i = 0; i < a.Length; i++)
                if (a[i] != b[i]) return false;
            return true;
        }

        /// <summary>日志用的一行摘要：名字 + 电量 + 通路，排查「为什么没显示」时一眼能看出卡在哪条通路。</summary>
        private static string Describe(BatteryDevice[] devices)
        {
            if (devices.Length == 0) return "（未读到任何外设电量）";

            var sb = new System.Text.StringBuilder(64);
            foreach (var d in devices)
            {
                if (sb.Length > 0) sb.Append(" · ");
                sb.Append(d.Name).Append(' ').Append(d.Percent).Append('%');
                sb.Append(d.Transport switch
                {
                    BatteryTransport.System => "（本机）",
                    BatteryTransport.Bluetooth => "（蓝牙）",
                    _ => "（2.4G）"
                });
            }
            return sb.ToString();
        }

        /// <summary>设备名去掉「Hands-Free / Receiver / Wireless Mouse」这类尾巴，感知条与岛上都更好读。</summary>
        private static string CleanName(string raw, string fallback)
        {
            string s = (raw ?? "").Trim();
            foreach (string suffix in new[]
                     {
                         " Hands-Free AG Audio", " Hands-Free HF Audio", " Hands-Free AG", " Hands-Free HF",
                         " Hands-Free", " Avrcp Transport", " Stereo", " Wireless Receiver", " USB Receiver",
                         " 2.4G Receiver", " Gaming Mouse", " Wireless Mouse", " Wireless Device"
                     })
            {
                if (s.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) && s.Length > suffix.Length)
                    s = s[..^suffix.Length].Trim();
            }
            return s.Length == 0 || s.Equals("HID-compliant device", StringComparison.OrdinalIgnoreCase)
                ? fallback : s;
        }
    }
}
