using System;
using System.Collections.Generic;

namespace NotchPeninsula
{
    internal static unsafe partial class DeviceBattery
    {
        private const int ReadTimeoutMs = 160;
        private const int ListenWindowMs = 900;

        // 失败退避：同一个接口连续失败时按 30/60/120/240/300 秒递进，避免每次轮询都去敲
        // 一个根本不应答的接口（既费时又可能让设备卡住）。
        private static readonly int[] BackoffSeconds = [30, 60, 120, 240, 300];
        private static readonly Dictionary<string, int> _failStreak = new(StringComparer.OrdinalIgnoreCase);
        private static readonly Dictionary<string, long> _nextAttemptMs = new(StringComparer.OrdinalIgnoreCase);

        /// <summary>
        /// 扫一遍所有 HID 接口，按协议表匹配并读出电量。
        /// </summary>
        private static void ProbeHidProtocols(Action<BatteryDevice, int> add)
        {
            var ifaces = EnumerateHidInterfaces();
            if (ifaces.Length == 0) return;

            var sessions = new Dictionary<string, HidSession>(StringComparer.OrdinalIgnoreCase);
            long now = Environment.TickCount64;

            try
            {
                foreach (var iface in ifaces)
                {
                    string groupKey = iface.GroupKey + ":" + iface.InterfaceNum;
                    if (_nextAttemptMs.TryGetValue(groupKey, out long next) && now < next) continue;

                    ProtoReading reading;
                    try
                    {
                        reading = TryRows(iface, ifaces, sessions);
                    }
                    catch (Exception ex)
                    {
                        Logger.Debug($"[外设电量] {iface} 探测异常：{ex.Message}");
                        reading = default;
                    }

                    if (reading.Valid && reading.Percent is >= 0 and <= 100)
                    {
                        ResetBackoff(groupKey);
                        add(ToBatteryDevice(reading, iface), 0);
                    }
                    else
                    {
                        BumpBackoff(groupKey, now);
                    }
                }
            }
            finally
            {
                foreach (var s in sessions.Values) s.Dispose();
            }
        }

        /// <summary>两遍扫描：pass0 精确 PID，pass1 通配（0xFFFF 的行必须最后试）。</summary>
        private static ProtoReading TryRows(HidIface iface, HidIface[] all, Dictionary<string, HidSession> sessions)
        {
            for (int pass = 0; pass < 2; pass++)
            {
                foreach (var row in DeviceBatteryTable.Rows)
                {
                    if ((row.Pid == 0xFFFF) != (pass == 1)) continue;
                    if (!ProtocolMatcher.Matches(row, iface, all)) continue;

                    HidSession? session = null;
                    if (!sessions.TryGetValue(iface.Path, out session))
                    {
                        session = HidSession.Open(iface);
                        if (session == null) return default;
                        sessions[iface.Path] = session;
                    }

                    var reading = FamilyProbe.Read(row, iface, session, all);
                    if (reading.Valid && reading.Percent is >= 0 and <= 100) return reading;

                    // 只是「休眠 / 离线」也算有效信息：链路在，只是没电量
                    if (reading.Valid && (reading.Asleep || reading.Offline)) return reading;
                }
            }
            return default;
        }

        private static void ResetBackoff(string key)
        {
            _failStreak.Remove(key);
            _nextAttemptMs.Remove(key);
        }

        private static void BumpBackoff(string key, long now)
        {
            _failStreak.TryGetValue(key, out int streak);
            streak = Math.Min(streak + 1, BackoffSeconds.Length);
            _failStreak[key] = streak;
            _nextAttemptMs[key] = now + BackoffSeconds[streak - 1] * 1000L;
        }

        private static BatteryDevice ToBatteryDevice(ProtoReading reading, HidIface iface)
        {
            string name = PickName(reading, iface);
            int percent = reading.Percent;
            if (percent < 0) percent = 0;

            var transport = reading.Conn switch
            {
                ProtoConn.Bt => BatteryTransport.Bluetooth,
                _ => BatteryTransport.Wireless24G
            };

            return new BatteryDevice($"{iface.Vid:X4}:{iface.Pid:X4}:{NameKey(name)}",
                name, percent, reading.IsCharging, transport);
        }

        /// <summary>名字优先级：表里的型号名（更可读）→ 产品字符串 → 厂商 + PID。</summary>
        private static string PickName(ProtoReading reading, HidIface iface)
        {
            string product = CleanName(iface.Product, "");
            bool generic = product.Length == 0 ||
                           product.Equals("2.4G Wireless Receiver", StringComparison.OrdinalIgnoreCase) ||
                           product.Equals("USB Input Device", StringComparison.OrdinalIgnoreCase) ||
                           product.Equals("HID Keyboard Device", StringComparison.OrdinalIgnoreCase) ||
                           product.Equals("HID-compliant mouse", StringComparison.OrdinalIgnoreCase);

            string name = generic ? reading.Name : product;
            if (string.IsNullOrWhiteSpace(name)) name = reading.Name;
            if (string.IsNullOrWhiteSpace(name)) name = reading.Brand + " 外设";
            return CleanName(name, "外设");
        }
    }
}
