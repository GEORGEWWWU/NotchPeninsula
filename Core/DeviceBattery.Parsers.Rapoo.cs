using System;
using System.Threading;
using static NotchPeninsula.DeviceBattery;

namespace NotchPeninsula
{
    internal static partial class FamilyProbe
    {
        // ══ 雷柏 ═══════════════════════════════════════════════
        private static bool ProbeRapoo(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.RapooVisionAp: return RapooVision(s, ref r);
                case ProtoVariant.RapooCh315: return RapooCh315(row, s, ref r);
                case ProtoVariant.RapooGen1Ba: return RapooGen1(row, iface, s, ref r);
                default: return RapooPassive(row, s, ref r);
            }
        }

        private static bool RapooGen1(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = s.OutputLen is >= 33 and <= 128 ? s.OutputLen : 33;
            int glen = Math.Max(s.InputLen, 33);

            int target = iface.Pid == 0x186A ? 0xF7
                       : (iface.Pid >> 8) is 0x12 or 0x16 or 0x18 ? 0xA5
                       : 0xFF;

            var frame = new byte[olen];
            frame[0] = 0xBA;
            frame[1] = (byte)target;
            frame[2] = 0xAA;

            var resp = new byte[glen + 8];

            for (int round = 0; round < 2; round++)
            {
                if (round == 1)
                {
                    if (!row.Has(ProtoFlags.Wired) && frame[1] == 0xFF) frame[1] = 0xA5;
                    else break;
                }

                if (!s.WriteInterrupt(frame)) break;
                Thread.Sleep(50);

                for (int i = 0; i < 4; i++)
                {
                    int n = s.GetInputReport(0xBA, resp);
                    if (n >= 3 && ParseRapoo(row, resp.AsSpan(0, n), ref r)) return true;
                }

                for (int i = 0; i < 6; i++)
                {
                    int n = s.ReadInput(resp, 80);
                    if (n >= 3 && ParseRapoo(row, resp.AsSpan(0, n), ref r)) return true;
                }
            }

            if ((iface.Pid >> 8) is 0x40 or 0x41 or 0x44 or 0x45) r.Conn = ProtoConn.Wired;
            return false;
        }

        private static bool RapooVision(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (!s.CanRead || s.OutputLen < 64) return false;

            int olen = Math.Min(s.OutputLen, 64);
            var frame = new byte[olen];
            frame[0] = 0x04;

            var f = frame.AsSpan(1);
            f[2] = 0xAD;    // VIS_GET_BATTERY_LEVEL
            f[3] = 0x06;

            int sum = 0;
            for (int i = 2; i <= 62 && i < f.Length; i++) sum += f[i];
            f[0] = (byte)(sum & 0xFF);
            f[1] = (byte)((sum >> 8) & 0xFF);

            var resp = new byte[Math.Max(s.InputLen, 64)];
            foreach (int timeout in new[] { 300, 120 })
            {
                if (!s.WriteInterrupt(frame)) continue;
                for (int i = 0; i < 3; i++)
                {
                    int n = s.ReadInput(resp, timeout);
                    if (n >= 9 && ParseRapooVision(resp.AsSpan(0, n), ref r)) return true;
                }
            }
            return false;
        }

        private static bool ParseRapooVision(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var d = buf;
            if (d.Length >= 1 && d[0] == 0x04 && d.Length > 3 && d[3] == 0xAD) d = d[1..];
            if (d.Length < 7 || d[2] != 0xAD || d[3] > 56 || d[6] != 0) return false;
            if (d.Length < 7 + d[3]) return false;

            if (d[7] > 100 || d[8] > 1) return false;

            r.Percent = d[7];
            r.Power = d[8] == 1
                ? (d[7] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool RapooCh315(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (!s.CanRead || s.OutputLen < 3) return false;

            int olen = Math.Min(s.OutputLen, 64);
            var resp = new byte[Math.Max(s.InputLen, 32)];

            foreach (int sel in new[] { 1, 2 })
            {
                foreach (int rid in new[] { 0, 1, 2, 4 })
                {
                    var frame = new byte[olen];
                    frame[0] = (byte)rid;
                    frame[1] = 0xAA;
                    frame[2] = (byte)sel;
                    if (!s.WriteInterrupt(frame)) continue;

                    int n = s.ReadInput(resp, 160);
                    if (n >= 5 && ParseRapoo(row, resp.AsSpan(0, n), ref r)) return true;
                }
            }
            return false;
        }

        private static bool RapooPassive(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            var resp = new byte[Math.Max(s.InputLen, 128)];

            // R7 打开后先主动取一帧（零写入）
            if (row.Variant == ProtoVariant.RapooMouseR7)
            {
                int g = s.GetInputReport(0x07, resp);
                if (g >= 9 && ParseRapoo(row, resp.AsSpan(0, g), ref r)) return true;
            }

            int window = row.Variant == ProtoVariant.RapooMouseR7 ? 800 : 250;
            long deadline = Environment.TickCount64 + window;
            while (Environment.TickCount64 < deadline)
            {
                int n = s.ReadInput(resp, 80);
                if (n <= 0) continue;
                if (ParseRapoo(row, resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool ParseRapoo(ProtoRow row, ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.RapooGen1Ba:
                {
                    if (buf.Length >= 7 && buf[0] == 0xBB)
                    {
                        int st = buf[5];
                        if ((st == 1 || st == 2) && buf[6] <= 100)
                        {
                            r.Percent = buf[6];
                            r.Power = st == 2 ? ProtoPower.Charging : ProtoPower.Discharging;
                            r.Valid = true;
                            return true;
                        }
                    }
                    var d = buf;
                    if (d.Length > 1 && d[0] == 0xBA) d = d[1..];
                    if (d.Length < 3 || d[0] != 0x01) return false;
                    if (d[2] > 100) return false;
                    if (d[1] == 2)
                    {
                        r.Percent = d[2];
                        r.Power = ProtoPower.Charging;
                        r.Valid = true;
                        return true;
                    }
                    if (d[1] == 1 && d[2] == 0) return false;
                    r.Percent = d[2];
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.RapooMouseR7:
                {
                    var d = buf;
                    if (d.Length > 1 && d[0] == 0x07) d = d[1..];
                    if (d.Length > 1 && d[0] == 0xB0) d = d[1..];
                    if (d.Length < 8 || d[7] > 100) return false;

                    int status = d[6];
                    r.Percent = d[7];
                    r.Power = status switch
                    {
                        3 => ProtoPower.Full,
                        2 => ProtoPower.Charging,
                        _ => ProtoPower.Discharging
                    };
                    r.Conn = (d[0] & 0x0F) switch
                    {
                        1 => ProtoConn.Bt,
                        2 => ProtoConn.Wired,
                        _ => ProtoConn.Dongle24G
                    };
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.RapooAescoBa:
                {
                    if (buf.Length != 32 || buf[0] != 0xBA || buf[1] != 1 || buf[9] > 100) return false;
                    r.Percent = buf[9];
                    r.Power = (buf[11] >> 6) switch
                    {
                        3 => ProtoPower.Full,
                        2 => ProtoPower.Charging,
                        _ => ProtoPower.Discharging
                    };
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.RapooKbBd:
                {
                    if (buf.Length < 9 || buf[0] != 0xBD || buf[1] != 0x01 || buf[8] > 100) return false;
                    r.Percent = buf[8];
                    r.Power = buf[7] switch
                    {
                        3 => ProtoPower.Full,
                        2 => ProtoPower.Charging,
                        _ => ProtoPower.Discharging
                    };
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.RapooCh315:
                    if (buf.Length >= 5 && buf[2] is 1 or 2 && buf[3] == 1 && buf[4] is > 0 and <= 100)
                    {
                        r.Percent = buf[4];
                        r.Power = ProtoPower.Discharging;
                        r.Valid = true;
                        return true;
                    }
                    if (buf.Length >= 7 && buf[4] is 1 or 2 && buf[5] == 1 && buf[6] is > 0 and <= 100)
                    {
                        r.Percent = buf[6];
                        r.Power = ProtoPower.Discharging;
                        r.Valid = true;
                        return true;
                    }
                    return false;

                default:
                    return ParseRapooVision(buf, ref r);
            }
        }

        // ══ 黑爵 / 前行者 ═══════════════════════════════════════
        private static bool ProbeAjazz(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.AjazzMkbms: return AjazzMkbms(row, s, ref r);
                case ProtoVariant.EweadnV0x30: return Eweadn0x30(row, iface, s, ref r);
                case ProtoVariant.AjazzV0x10: return Ajazz0x10(s, ref r);
                default: return Ajazz0x05(row, s, ref r);
            }
        }

        private static bool AjazzMkbms(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || !s.CanRead) return false;

            int olen = s.OutputLen >= 65 ? 65 : 64;
            int off = olen >= 65 ? 1 : 0;

            var frame = new byte[olen];
            ReadOnlySpan<byte> body = [0x55, 0xAA, 0x80];
            body.CopyTo(frame.AsSpan(off));

            if (!s.WriteInterrupt(frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 64)];
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 180);
                if (n < 40) continue;
                if (ParseAjazz(row, resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static void BuildEweadn(Span<byte> frame, int cmd)
        {
            frame.Clear();
            frame[0] = 0x00;
            frame[1] = (byte)cmd;
            frame[32] = CrcSum(frame, 5, 31);
        }

        private static bool Eweadn0x30(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 32) return false;

            int olen = Math.Min(s.OutputLen, 33);
            int[] order = iface.Vid is 0x249A or 0x248A ? [0x10, 0x30] : [0x30, 0x10];

            var frame = new byte[33];
            var resp = new byte[Math.Max(s.InputLen, 64)];

            foreach (int cmd in order)
            {
                BuildEweadn(frame, cmd);
                ReadOnlySpan<byte> send = olen == 32 ? frame.AsSpan(1) : frame.AsSpan(0, olen);
                if (!s.WriteInterrupt(send)) continue;

                for (int i = 0; i < 5; i++)
                {
                    int n = s.ReadInput(resp, 160);
                    if (n <= 0) break;
                    if (ParseEweadn(resp.AsSpan(0, n), ref r)) return true;
                }
            }
            return false;
        }

        private static bool ParseEweadn(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var d = buf;
            if (d.Length > 1 && d[0] == 0x00 && d[1] is 0x30 or 0x10 or 0xD1 or 0xC1 or 0xC0) d = d[1..];
            if (d.Length < 4 || d[0] != 0xC0) return false;

            if (d[1] == 0)
            {
                r.Asleep = true;
                r.Power = ProtoPower.Sleeping;
                r.Valid = true;
                return true;
            }
            if (d[2] > 100) return false;

            r.Percent = d[2];
            r.Power = d[3] == 1
                ? (d[2] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool Ajazz0x10(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 33) return false;

            int olen = Math.Min(s.OutputLen, 33);
            var frame = new byte[olen];
            frame[0] = 0x10;
            frame[2] = 0x01;
            frame[3] = 0x0B;
            if (!s.WriteControl(frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 33)];
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 120);
                if (n <= 0) continue;
                if (ParseAjazzV0x10(resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool ParseAjazzV0x10(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            if (buf.Length >= 3 && buf[0] == 0xC0 && buf[1] == 0x01 && buf[2] <= 100)
            {
                r.Percent = buf[2];
                r.Power = ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }
            if (buf.Length < 32) return false;
            if (buf[0] != 0x10 || buf[1] != 0x00 || buf[2] != 0x01 || buf[3] != 0x0B) return false;
            if (CrcSum(buf, 4, 30) != buf[31]) return false;
            if (buf[13] > 100) return false;

            r.Percent = buf[13];
            // 这一族的方向是反的：0 表示正在充电
            r.Power = buf[14] == 0
                ? (buf[13] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool Ajazz0x05(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 64);
            if (olen < 4) return false;

            var frame = new byte[olen];
            frame[0] = 0xF7;
            if (!s.WriteControl(frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 64)];
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 120);
                if (n < 4) continue;
                if (ParseAjazz(row, resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool ParseAjazz(ProtoRow row, ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.AjazzMkbms:
                {
                    var d = buf;
                    if (d.Length > 3 && d[0] == 0x00 && d[1] == 0x55 && d[3] == 0x80) d = d[1..];
                    if (d.Length < 6 || d[0] != 0x55 || d[2] != 0x80 || d[3] != 0x20) return false;

                    int flags = d[4];
                    bool full = (flags & 0x40) != 0;
                    int pct = full ? 100 : d[5];
                    if (pct > 100) return false;

                    r.Percent = pct;
                    r.Power = full ? ProtoPower.Full
                            : (flags & 0x80) != 0 ? ProtoPower.Charging
                            : ProtoPower.Discharging;
                    r.Conn = d[6] switch
                    {
                        1 or 3 => ProtoConn.Wired,
                        2 => ProtoConn.Dongle24G,
                        _ => r.Conn
                    };
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.EweadnV0x30:
                    return ParseEweadn(buf, ref r);

                case ProtoVariant.AjazzV0x10:
                    return ParseAjazzV0x10(buf, ref r);

                default:
                    if (buf.Length < 4 || buf[0] != 0x05 || buf[3] > 100) return false;
                    r.Percent = buf[3];
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
            }
        }

        // ══ 杰理 JL_RCSP ═══════════════════════════════════════
        private static bool ProbeJieli(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int rlen = s.OutputLen >= 65 ? 65 : 64;
            if (rlen < 14) return false;

            var frame = new byte[rlen];
            frame[1] = 0xFE;
            frame[2] = 0x01;    // seq
            frame[3] = 0x11;    // target
            frame[5] = 0x02;
            frame[8] = 0x02;
            frame[10] = 0x01;   // TLV: battery
            frame[11] = 0x00;

            ushort crc = Crc16CcittFalse(frame.AsSpan(1, 11));
            frame[12] = (byte)(crc >> 8);
            frame[13] = (byte)(crc & 0xFF);

            if (!WritePreferControl(s, frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 64)];
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 120);
                if (n < 14) continue;
                if (ParseJieliTlv(resp.AsSpan(0, n), 1, out int pct))
                {
                    r.Percent = pct;
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }
            }
            return false;
        }

        private static bool ParseJieli(ProtoRow row, ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            if (!ParseJieliTlv(buf, 1, out int pct)) return false;
            r.Percent = pct;
            r.Power = ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseJieliTlv(ReadOnlySpan<byte> buf, int expectedSeq, out int percent)
        {
            percent = -1;
            if (buf.Length < 14 || buf[1] != 0xFE || buf[2] != expectedSeq) return false;

            int payloadLen = buf[8] | buf[9] << 8;
            if (10 + payloadLen + 2 > buf.Length) return false;

            ushort crc = Crc16CcittFalse(buf.Slice(1, 9 + payloadLen));
            ushort want = (ushort)(buf[10 + payloadLen] << 8 | buf[11 + payloadLen]);
            if (crc != want) return false;

            int at = 10;
            int end = 10 + payloadLen;
            while (at + 2 <= end)
            {
                int type = buf[at];
                int len = buf[at + 1];
                if (len < 0 || at + 2 + len > end) break;
                if (type == 0x01 && len >= 1 && buf[at + 2] <= 100)
                {
                    percent = buf[at + 2];
                    return true;
                }
                at += 2 + len;
            }
            return false;
        }
    }
}
