using System;
using System.Threading;
using static NotchPeninsula.DeviceBattery;

namespace NotchPeninsula
{
    internal static partial class FamilyProbe
    {
        // ── 雷蛇 ────────────────────────────────────────────────
        // 三种完全不同的帧：
        //  ① 91 字节 Feature 帧（鼠标 / 无线键盘），载荷里带 XOR 校验；
        //  ② 64 字节控制写帧（PA 系列耳机），先 E1 唤醒再问 0x21/0x2A；
        //  ③ 64 字节中断写帧（Kitty V3），先问充电再问电量。
        private static bool ProbeRazer(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.RazerBsv2V2020: return RazerBsv2(s, ref r);
                case ProtoVariant.RazerPaHeadset: return RazerPa(row, s, ref r);
                case ProtoVariant.RazerKittyV3: return RazerKitty(row, s, ref r);
                default: return Razer90(row, s, ref r);
            }
        }

        private static bool Razer90(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 90) return false;

            int flen = Math.Min(128, s.FeatureLen == 90 ? 90 : Math.Max(91, s.FeatureLen));
            bool send90 = flen == 90;

            int[] txIds = row.Variant switch
            {
                ProtoVariant.Razer90KbWireless => [0x9F],
                ProtoVariant.Razer90KbWired => [0x3F],
                _ => [0x1F, 0x3F, 0xFF]
            };

            int pct = -1;
            int usedTx = -1;

            for (int round = 0; round < 2 && pct < 0; round++)
            {
                if (round == 1) Thread.Sleep(60);

                foreach (int tx in txIds)
                {
                    var frame = new byte[91];
                    BuildRazer90(frame, tx, 0x80);

                    ReadOnlySpan<byte> send = send90 ? frame.AsSpan(1, 90) : frame;
                    if (!s.SetFeature(send)) break;

                    int status = -1, value = 0;
                    foreach (int wait in new[] { 30, 60, 120, 200 })
                    {
                        Thread.Sleep(wait);
                        var resp = new byte[Math.Max(flen, 91)];
                        if (!s.GetFeature(0x00, resp)) continue;
                        if (!TryParseRazer90(resp, flen, 0x80, tx, out status, out value)) continue;
                        if (status == 0x02) break;
                        if (status == 0x05) break;     // 该 tx_id 不支持
                    }

                    if (status == 0x05) continue;
                    if (status == 0x02)
                    {
                        pct = ClampPercent(RoundDiv((uint)(value * 100), 255));
                        usedTx = tx;
                        break;
                    }
                    if (status == 0x04 && round == 1)
                    {
                        // 两轮都只回 0x04：设备在睡，链路是通的
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }
                }
            }

            if (pct < 0) return false;

            r.Percent = pct;
            r.Power = ProtoPower.Discharging;
            r.Valid = true;

            bool charging = row.Has(ProtoFlags.Wired);
            if (!charging && usedTx >= 0)
            {
                var frame = new byte[91];
                BuildRazer90(frame, usedTx, 0x84);
                ReadOnlySpan<byte> send = send90 ? frame.AsSpan(1, 90) : frame;
                if (s.SetFeature(send))
                {
                    Thread.Sleep(60);
                    var resp = new byte[Math.Max(flen, 91)];
                    if (s.GetFeature(0x00, resp) &&
                        TryParseRazer90(resp, flen, 0x84, usedTx, out int status, out int value) &&
                        status is 0x02 or 0x01 && value != 0)
                        charging = true;
                }
            }

            if (charging)
            {
                r.Power = pct >= 100 ? ProtoPower.Full : ProtoPower.Charging;
                r.Percent = pct;
            }
            return true;
        }

        private static void BuildRazer90(Span<byte> frame, int txId, int cmd)
        {
            frame.Clear();
            // frame[0] 是 report id（0x00），载荷从 frame[1] 起与上游 frame 布局一致
            var f = frame[1..];
            f[1] = (byte)txId;
            f[5] = 0x02;
            f[6] = 0x07;
            f[7] = (byte)cmd;
            f[88] = CrcXor(f, 2, 87);
            f[89] = 0x00;
        }

        private static bool TryParseRazer90(ReadOnlySpan<byte> buf, int len, int cmd, int txId,
            out int status, out int value)
        {
            status = -1;
            value = 0;
            if (len < 90 || buf.Length < len) return false;

            var f = buf[..len];
            if (len >= 91 && f[7] == 0x07 && f[8] == cmd) f = f[1..];

            if (f[2] != 0x00 || f[3] != 0x00 || f[6] != 0x07 || f[7] != cmd || f[1] != txId) return false;

            status = f[0];
            value = f[9];
            return true;
        }

        private static bool RazerBsv2(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 64) return false;

            ReadOnlySpan<byte> request = [0xFF, 0x0A, 0x00, 0xFD, 0x04, 0x12, 0xF1, 0x02, 0x05];

            var frame = new byte[Math.Min(s.FeatureLen, 64)];
            request.CopyTo(frame);
            if (!s.SetFeature(frame)) return false;

            Thread.Sleep(20);

            var resp = new byte[64];
            if (!s.GetFeature(0xFF, resp)) return false;

            ReadOnlySpan<byte> prefix = [0xFF, 0x0F, 0x05, 0xFE, 0x12, 0x04, 0x1F, 0x08, 0x05];
            for (int i = 0; i < prefix.Length; i++)
                if (resp[i] != prefix[i]) return false;

            int state = resp[11];
            int mv = resp[12] << 8 | resp[13];
            int level = resp[14];

            r.VoltageMv = mv;
            if (mv == 0 && level == 0)
            {
                r.Offline = true;
                r.Power = ProtoPower.Offline;
                r.Valid = true;
                return true;
            }

            if (level > 100) return false;

            r.Percent = level;
            r.Valid = true;
            r.Estimated = true;
            r.Power = state switch
            {
                0x06 => ProtoPower.Full,
                0x09 => ProtoPower.Charging,
                _ => ProtoPower.Discharging
            };
            return true;
        }

        private static void BuildRazerPa(Span<byte> frame, int cmdId, int cmdType)
        {
            frame.Clear();
            frame[0] = 0x02;
            frame[1] = 0x80;
            frame[2] = (byte)(cmdType == 2 ? 0x07 : 0x08);
            frame[5] = 0x50;   // 'P'
            frame[6] = 0x41;   // 'A'
            frame[7] = (byte)(cmdType == 2 ? 0x0E : 0x08);
            frame[9] = (byte)cmdType;
            frame[10] = (byte)cmdId;
            frame[11] = (byte)(cmdType == 2 ? 0x01 : 0x00);
        }

        private static bool RazerPa(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 64);
            if (olen < 12) return false;

            var wake = new byte[olen];
            BuildRazerPa(wake, 0xE1, 0x02);
            s.WriteControl(wake);
            Thread.Sleep(15);

            var battery = new byte[olen];
            BuildRazerPa(battery, 0x21, 0x03);
            if (!s.WriteControl(battery)) return false;

            var resp = new byte[Math.Max(s.InputLen, 64)];
            int pct = -1;
            for (int i = 0; i < 4 && pct < 0; i++)
            {
                int n = s.ReadInput(resp, 150);
                if (n <= 0) continue;
                if (TryParseRazerPa(resp.AsSpan(0, n), 0x21, out int val) && val <= 100) pct = val;
            }
            if (pct < 0) return false;

            r.Percent = pct;
            r.Power = ProtoPower.Discharging;
            r.Valid = true;

            var charge = new byte[olen];
            BuildRazerPa(charge, 0x2A, 0x03);
            if (s.WriteControl(charge))
            {
                for (int i = 0; i < 3; i++)
                {
                    int n = s.ReadInput(resp, 120);
                    if (n <= 0) continue;
                    if (TryParseRazerPa(resp.AsSpan(0, n), 0x2A, out int val) && val != 0)
                    {
                        r.Power = pct >= 100 ? ProtoPower.Full : ProtoPower.Charging;
                        break;
                    }
                }
            }
            return true;
        }

        private static bool TryParseRazerPa(ReadOnlySpan<byte> buf, int cmdId, out int value)
        {
            value = 0;
            if (buf.Length < 13) return false;

            int start = buf[0] == 0x02 ? 12 : 11;
            for (int i = Math.Min(start, buf.Length - 4); i >= 11; i--)
            {
                if (buf[i] != cmdId || buf[i + 1] != 0x01) continue;
                value = buf[i + 3];
                return true;
            }
            return false;
        }

        private static void BuildRazerKitty(Span<byte> frame, int cmd, bool wireless)
        {
            frame.Clear();
            frame[0] = 0x02;
            frame[2] = 0x60;
            frame[6] = 0x04;
            frame[9] = (byte)(wireless ? 0x80 : 0x00);
            frame[10] = (byte)cmd;
            frame[62] = CrcXor(frame, 0, 61);
        }

        private static bool RazerKitty(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.InputLen != 64 || s.OutputLen != 64 || s.FeatureLen != 9 || !s.CanRead) return false;

            bool wireless = row.Conn == ProtoConn.Dongle24G;
            int pct = -1;
            bool charging = false;

            // 上游顺序：先问充电（0x2A），再问电量（0x21）
            if (RazerKittyQuery(s, 0x2A, wireless, out int charge, out bool busy) && charge <= 1)
                charging = charge != 0;

            if (!RazerKittyQuery(s, 0x21, wireless, out int level, out busy) || level > 100) return false;
            pct = level;

            r.Percent = pct;
            r.Valid = true;
            r.Power = charging
                ? (pct >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            return true;
        }

        private static bool RazerKittyQuery(DeviceBattery.HidSession s, int cmd, bool wireless,
            out int value, out bool busy)
        {
            value = 0;
            busy = false;
            var frame = new byte[64];
            var resp = new byte[64];

            for (int attempt = 0; attempt < 2; attempt++)
            {
                BuildRazerKitty(frame, cmd, wireless);
                if (!s.WriteInterrupt(frame)) return false;

                for (int i = 0; i < 4; i++)
                {
                    int n = s.ReadInput(resp, 80);
                    if (n != 64) continue;
                    if (resp[0] != 0x02 || resp[2] != 0x60 || resp[10] != cmd) continue;

                    // 忙：应答头是 0x01/0x03，重发一次
                    if (resp[11] != 0x01 || resp[1] != 0x02 || resp[12] != 1)
                    {
                        if (resp[11] == 0x01 || resp[11] == 0x03) busy = true;
                        continue;
                    }

                    value = resp[13];
                    return true;
                }
                if (!busy) return false;
            }
            return false;
        }

        // ── 解析（被动 / 单测入口）────────────────────────────────
        private static bool ParseRazer(ProtoRow row, ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.RazerKittyV3:
                    if (f.Length != 64 || f[0] != 0x02 || f[2] != 0x60 || f[12] != 1) return false;
                    if (f[11] != 0x01 || f[1] != 0x02) return false;
                    if (f[10] == 0x21)
                    {
                        if (f[13] > 100) return false;
                        r.Percent = f[13];
                        r.Power = ProtoPower.Discharging;
                        r.Valid = true;
                        return true;
                    }
                    if (f[10] == 0x2A)
                    {
                        if (f[13] > 1) return false;
                        r.Power = f[13] != 0 ? ProtoPower.Charging : ProtoPower.Discharging;
                        r.Asleep = true;
                        r.Valid = true;
                        return true;
                    }
                    return false;

                case ProtoVariant.RazerPaHeadset:
                    if (!TryParseRazerPa(f, 0x21, out int val) || val > 100) return false;
                    r.Percent = val;
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                default:
                    if (!TryParseRazer90(f, f.Length, 0x80, f.Length >= 2 ? f[1] : -1, out int st, out int v)) return false;
                    if (st != 0x02 || v > 255) return false;
                    r.Percent = ClampPercent(RoundDiv((uint)(v * 100), 255));
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
            }
        }
    }
}
