using System;
using System.Threading;
using static NotchPeninsula.DeviceBattery;

namespace NotchPeninsula
{
    internal static partial class FamilyProbe
    {
        // ── 中颖（Sinowealth）──────────────────────────────────────
        // 65 字节 Feature：00 00 00 02 02 <page> <cmd>，应答是 03 00 <pct> <charging>
        // 或 A1/A2 开头的厂商帧（在 buf[i-5] 处带来源标记）。
        private static bool ProbeSinowealth(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 64) return false;

            int flen = s.FeatureLen <= 128 ? s.FeatureLen : 65;

            var frame = new byte[65];
            frame[3] = 0x02;
            frame[4] = 0x02;
            frame[5] = 0x00;   // page
            frame[6] = 0x83;   // cmd

            // 64 字节的集合没有 report id 位，要少发一个字节
            ReadOnlySpan<byte> send = flen == 64 ? frame.AsSpan(1) : frame.AsSpan(0, flen);
            if (!s.SetFeature(send)) return false;

            Thread.Sleep(90);

            var resp = new byte[Math.Max(flen, 65)];
            if (!s.GetFeature(0x00, resp)) return false;

            return ParseSinowealth(row, resp.AsSpan(0, flen), ref r);
        }

        private static bool ParseSinowealth(ProtoRow row, ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            if (buf.Length >= 4 && buf[0] == 0x03 && buf[1] == 0x00 && buf[2] <= 100)
            {
                r.Percent = buf[2];
                r.Power = buf[3] != 0 ? ProtoPower.Charging : ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }

            for (int i = 5; i < buf.Length; i++)
            {
                if (buf[i] != 0x83 || buf[i - 1] != 0x00 || buf[i - 2] != 0x02) continue;
                if (buf[i - 5] != 0xA1 && buf[i - 5] != 0xA2) continue;
                if (i + 2 >= buf.Length || buf[i + 2] > 100) continue;

                r.Percent = buf[i + 2];
                r.Power = buf[i + 1] != 0 ? ProtoPower.Charging : ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }
            return false;
        }

        // ── Compx（瑞昱 / 络达接收器）──────────────────────────────
        // 17 字节定长帧：08 04 … <校验>，校验 = (0x55 - 前 16 字节之和) & 0xFF。
        // A 变体走中断写（部分设备只认控制写），B 变体走 Feature 写 + 异步 notify 读。
        private static bool ProbeCompx(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            var frame = new byte[17];
            frame[0] = 0x08;
            frame[1] = 0x04;
            frame[16] = CrcCompx(frame);

            if (row.Tx == ProtoTx.Feature)
            {
                // B 变体：Feature 写 + 同集合读（复合接收器的 notify 在兄弟集合上，
                // 这条通路拿不到时宁可放弃，也不要往错误的集合发命令）
                if (s.FeatureLen < 17) return false;

                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (attempt > 0) Thread.Sleep(50);
                    if (s.SetFeature(frame)) break;
                    if (attempt == 2) return false;
                }

                var resp = new byte[Math.Max(s.InputLen, 17)];
                for (int i = 0; i < 6; i++)
                {
                    int n = s.ReadInput(resp, 150);
                    if (n < 17) continue;
                    if (ParseCompx(row, resp.AsSpan(0, n), ref r)) return true;
                }
                return false;
            }

            // A 变体：TX_OUTPUT_INTR 反而优先走控制写（上游如此）
            var buffer = new byte[Math.Max(Math.Max(s.InputLen, 17), 17)];
            for (int attempt = 0; attempt < 2; attempt++)
            {
                bool sent = row.Tx == ProtoTx.OutputIntr
                    ? s.WriteControl(frame)
                    : s.WriteInterrupt(frame);
                if (!sent) return false;

                int tries = row.Tx == ProtoTx.OutputIntr ? 4 : 4;
                int timeout = row.Tx == ProtoTx.OutputIntr ? 120 : 150;
                for (int i = 0; i < tries; i++)
                {
                    int n = s.ReadInput(buffer, timeout);
                    if (n <= 0) break;
                    if (ParseCompx(row, buffer.AsSpan(0, n), ref r)) return true;
                }
            }
            return false;
        }

        private static bool ParseCompx(ProtoRow row, ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            if (buf.Length < 17) return false;
            if (buf[0] != 0x08 && buf[0] != 0x09) return false;
            if (buf[1] != 0x04) return false;

            byte expect = CrcCompx(buf);
            if (buf[16] != expect)
            {
                // 少数固件在应答里把首字节换成 0x08 再加回原值，三种都认
                var copy = buf[..17].ToArray();
                copy[0] = 0x08;
                bool okA = buf[16] == CrcCompx(copy);
                int sum = 0;
                for (int i = 0; i < 16; i++) sum += copy[i];
                bool okB = buf[16] == unchecked((byte)(0x55 - (sum + buf[0])));
                if (!okA && !okB) return false;
            }

            if (buf[6] > 100) return false;

            r.Percent = buf[6];
            r.Power = buf[7] != 0 ? ProtoPower.Charging : ProtoPower.Discharging;
            r.VoltageMv = buf[8] << 8 | buf[9];
            r.Valid = true;
            return true;
        }

        // ── ATK / Nordic ──────────────────────────────────────────
        private static bool ProbeAtk(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.AtkPhantomV8k: return AtkPhantom(row, s, ref r);
                case ProtoVariant.AtkV54l15V64b: return AtkV54l15(row, s, ref r);
                case ProtoVariant.AtkV52840V17b: return AtkV52840(row, s, ref r);
                case ProtoVariant.AtkMouseinfo: return AtkMouseInfo(row, s, ref r);
                case ProtoVariant.AtkHoltek: return AtkHoltek(row, s, ref r);
                default: return false;
            }
        }

        private static void BuildAtkPhantom(Span<byte> frame, int cmd)
        {
            frame.Clear();
            frame[0] = 0x08;
            frame[2] = 0x72;
            frame[3] = 0x02;
            frame[4] = 0x00;
            frame[5] = 0x01;
            frame[6] = (byte)cmd;
            frame[7] = 0x01;
            frame[1] = CrcSum(frame, 2, 7);
        }

        private static bool AtkPhantom(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.InputLen != 64 || s.OutputLen != 64 || !s.CanRead) return false;

            var frame = new byte[64];
            var resp = new byte[64];

            BuildAtkPhantom(frame, 0x07);
            if (!s.WriteInterrupt(frame)) return false;

            int pct = -1;
            for (int i = 0; i < 6; i++)
            {
                int n = s.ReadInput(resp, 150);
                if (n < 8) continue;
                var d = resp.AsSpan(0, n);
                if (d[0] != 0x08 && n >= 9 && d[1] == 0x08) d = d[1..];
                if (d.Length < 8 || d[0] != 0x08 || d[1] != 0x72 || d[2] != 0x00) continue;
                if (d[5] != 0x07 || d[6] == 0 || d[6] > d.Length - 7) continue;
                pct = d[7];
                break;
            }
            if (pct is < 0 or > 100) return false;

            r.Percent = pct;
            r.Power = ProtoPower.Discharging;
            r.Valid = true;

            BuildAtkPhantom(frame, 0x0F);
            if (!s.WriteInterrupt(frame)) return true;

            for (int i = 0; i < 2; i++)
            {
                int n = s.ReadInput(resp, 120);
                if (n < 8) return true;
                var d = resp.AsSpan(0, n);
                if (d[0] != 0x08 && n >= 9 && d[1] == 0x08) d = d[1..];
                if (d.Length < 8 || d[0] != 0x08 || d[5] != 0x0F) continue;
                if (d[7] != 0) r.Power = pct >= 100 ? ProtoPower.Full : ProtoPower.Charging;
                return true;
            }
            return true;
        }

        private static bool AtkV54l15(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 64);
            if (olen < 8) return false;

            var frame = new byte[olen];
            ReadOnlySpan<byte> body = [0x08, 0x7D, 0x72, 0x02, 0x00, 0x01, 0x07, 0x01];
            body.CopyTo(frame);

            if (!s.WriteControl(frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 64)];
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 120);
                if (n <= 0) continue;
                var d = resp.AsSpan(0, n);
                if (d[0] == 0x00 && n >= 9 && d[1] == 0x72) d = d[1..];
                if (d.Length < 8 || d[1] != 0x72 || d[5] != 0x07 || d[7] > 100) continue;

                r.Percent = d[7];
                r.Power = ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }
            return false;
        }

        private static bool AtkV52840(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 17);
            if (olen < 17) return false;

            var frame = new byte[olen];
            frame[0] = 0x08;
            frame[1] = 0x04;
            frame[16] = 0x49;
            if (!s.WriteControl(frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 17)];
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 120);
                if (n < 17) continue;
                if (resp[0] != 0x08 || resp[1] != 0x04 || resp[6] > 100) continue;

                r.Percent = resp[6];
                
                if (resp[7] != 0) r.Conn = ProtoConn.Wired;
                r.Power = resp[7] != 0
                    ? (resp[6] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                    : ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }
            return false;
        }

        private static bool AtkMouseInfo(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 64);
            if (olen < 4 || !s.CanRead) return false;

            bool wired = row.Has(ProtoFlags.Wired);
            var resp = new byte[Math.Max(s.InputLen, 64)];

            foreach (int rid in new[] { 0x0B, 0x08, 0x06 })
            {
                var frame = new byte[olen];
                frame[0] = (byte)rid;
                frame[1] = 0x13;
                if (!s.WriteInterrupt(frame)) continue;

                bool got = false;
                for (int i = 0; i < 4; i++)
                {
                    int n = s.ReadInput(resp, 160);
                    if (n < 20) continue;
                    var d = resp.AsSpan(0, n);
                    if (n >= 21 && d[1] == 0x13) d = d[1..];
                    if (d.Length < 20 || d[0] != 0x13 || d[2] != 0x00 || d[17] > 100) continue;

                    if (!wired && d[17] == 0 && d[19] == 0)
                    {
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }

                    r.Percent = d[17];
                    r.Power = d[18] == 1 ? ProtoPower.Full
                            : d[16] == 1 ? ProtoPower.Charging
                            : ProtoPower.Discharging;
                    r.Valid = true;
                    got = true;
                    break;
                }
                if (got) return true;
            }
            return false;
        }

        private static bool AtkHoltek(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 8) return false;

            int flen = Math.Min(s.FeatureLen, 65);
            int off = flen >= 9 ? 1 : 0;
            bool wired = row.Has(ProtoFlags.Wired);

            var frame = new byte[Math.Max(flen, 9)];
            frame[off] = 0x82;

            ReadOnlySpan<byte> send = frame.AsSpan(0, flen);
            if (!s.SetFeature(send)) return false;

            var resp = new byte[Math.Max(flen, 65)];
            bool parsed = false;
            for (int i = 0; i < 6 && !parsed; i++)
            {
                int n = s.ReadInput(resp, 180);
                if (n >= 10) parsed = ParseAtkHoltek(resp.AsSpan(0, n), wired, ref r);
            }

            if (!parsed)
            {
                Thread.Sleep(20);
                if (!s.GetFeature(0x00, resp)) return false;
                parsed = ParseAtkHoltek(resp.AsSpan(0, flen), wired, ref r);
            }
            return parsed;
        }

        private static bool ParseAtkHoltek(ReadOnlySpan<byte> buf, bool wired, ref ProtoReading r)
        {
            var d = buf;
            if (d.Length >= 2 && d[0] == 0x00 && d[1] == 0x82) d = d[1..];
            if (d.Length < 10 || d[0] != 0x82) return false;

            if (!wired && d[9] == 0)
            {
                r.Asleep = true;
                r.Power = ProtoPower.Sleeping;
                r.Valid = true;
                return true;
            }

            int raw = d[8];
            int level = raw & 0x7F;
            if (level == 0 || level > 100) return false;

            r.Percent = level;
            r.Power = (raw & 0x80) != 0
                ? (level >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        // ── 解析（被动 / 单测入口）────────────────────────────────
        private static bool ParseAtk(ProtoRow row, ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            return row.Variant switch
            {
                ProtoVariant.AtkHoltek => ParseAtkHoltek(f, row.Has(ProtoFlags.Wired), ref r),
                ProtoVariant.AtkV54l15V64b => ParseAtk54l15(f, ref r),
                ProtoVariant.AtkPhantomV8k => ParseAtkPhantom(f, ref r),
                _ => false
            };
        }

        private static bool ParseAtk54l15(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var d = buf;
            if (d.Length >= 2 && d[1] == 0x72 && d[0] == 0x00) d = d[1..];
            if (d.Length < 8 || d[1] != 0x72 || d[5] != 0x07 || d[7] > 100) return false;
            r.Percent = d[7];
            r.Power = ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseAtkPhantom(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var d = buf;
            if (d.Length >= 2 && d[0] == 0x00 && d[1] == 0x08) d = d[1..];
            if (d.Length < 8 || d[0] != 0x08 || d[1] != 0x72 || d[2] != 0x00) return false;
            if (d[5] != 0x07 || d[6] == 0 || d[6] > d.Length - 7 || d[7] > 100) return false;
            r.Percent = d[7];
            r.Power = ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }
    }
}
