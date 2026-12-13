using System;
using System.Threading;
using static NotchPeninsula.DeviceBattery;

namespace NotchPeninsula
{
    internal static partial class FamilyProbe
    {
        /// <summary>
        /// 键盘族。这一族的共同点是「各家都自己发明了一套 20~65 字节的私有帧」，
        /// 所以只能按变体逐条实现；但传输方式只有三种：控制写、intr-or-out 写、Feature 写。
        /// </summary>
        private static bool ProbeKeyboard(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.KbSemicoAa55: return KbSemico(row, iface, s, ref r);
                case ProtoVariant.KbCherryEvision: return KbCherry(s, ref r);
                case ProtoVariant.KbGanssGs3075t: return KbGanss(s, ref r);
                case ProtoVariant.KbEweadnS875: return KbEweadnS875(s, ref r);
                case ProtoVariant.KbRedsquare: return KbRedsquare(s, ref r);
                case ProtoVariant.KbAtkEvision: return KbAtkEvision(row, iface, s, ref r);
                case ProtoVariant.KbLofreeHyzen: return KbLofree(s, ref r);
                case ProtoVariant.KbKeychron: return KbKeychron(s, ref r);
                case ProtoVariant.KbViaRaw: return KbVia(s, ref r);
                case ProtoVariant.KbAtkHfd: return KbAtkHfd(s, ref r);
                case ProtoVariant.KbDurgodV3123: return KbDurgod(s, ref r);
                case ProtoVariant.KbTogarT9: return KbTogar(row, s, ref r);
                case ProtoVariant.KbMchoseBy: return KbMchoseBy(row, iface, s, ref r);
                case ProtoVariant.KbMchoseQhw: return KbMchoseQhw(s, ref r);
                case ProtoVariant.KbMchoseGlw: return KbMchoseGlw(s, ref r);
                case ProtoVariant.KbWobRainy75v2: return KbWobRainy(s, ref r);
                case ProtoVariant.KbWobZen65: return KbWobZen65(iface, s, ref r);
                case ProtoVariant.KbRongyuanF7: return KbRongyuanF7(s, ref r);
                case ProtoVariant.KbLeobogBytech: return KbLeobogBytech(s, ref r);
                case ProtoVariant.KbBytechW8k: return KbBytechW8k(s, ref r);
                case ProtoVariant.KbRongyuanFb: return KbRongyuanFb(s, ref r);
                case ProtoVariant.KbRoyuanFb: return KbRoyuanFb(s, ref r);
                case ProtoVariant.KbKeychronBeacon: return KbKeychronBeacon(s, ref r);
                default: return false;
            }
        }

        private static bool KbSemico(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen is not (64 or 65)) return false;

            bool withRid = s.OutputLen == 65;
            var frame = new byte[s.OutputLen];
            int off = withRid ? 1 : 0;
            if (withRid) frame[0] = 0x00;
            ReadOnlySpan<byte> body = [0xAA, 0x55, 0xCC, 0x33, 0x0E];
            body.CopyTo(frame.AsSpan(off));

            if (!s.WriteInterrupt(frame)) return false;

            int reads = iface.Vid == 0x1A2C ? 6 : 4;
            int timeout = iface.Vid == 0x1A2C ? 600 : 150;
            var resp = new byte[Math.Max(s.InputLen, 64)];

            for (int i = 0; i < reads; i++)
            {
                int n = s.ReadInput(resp, timeout);
                if (n < 5) continue;
                if (ParseKeyboard(row, resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool KbCherry(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 64);
            if (olen < 8 || !s.CanRead) return false;

            var frame = new byte[olen];
            ReadOnlySpan<byte> body = [0x04, 0x72, 0x00, 0x1A, 0x03, 0x00, 0x00, 0x55];
            body.CopyTo(frame);
            if (!s.WriteInterrupt(frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 64)];
            for (int i = 0; i < 5; i++)
            {
                int n = s.ReadInput(resp, 160);
                if (n < 10) continue;
                if (ParseKeyboard(default, resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool KbGanss(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 33);
            if (olen < 27 || !s.CanRead) return false;

            int off = olen >= 33 ? 1 : 0;
            var frame = new byte[olen];
            frame[off] = 0xAA;
            frame[off + 1] = 0x10;
            frame[off + 2] = 0x18;
            if (!s.WriteInterrupt(frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 33)];
            for (int i = 0; i < 5; i++)
            {
                int n = s.ReadInput(resp, 180);
                if (n < 27) continue;
                if (ParseGanssFrame(resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool KbEweadnS875(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 33);
            if (olen < 27 || !s.CanRead) return false;

            int off = olen >= 33 ? 1 : 0;
            var frame = new byte[olen];
            frame[off] = 0xAA;
            frame[off + 1] = 0x10;
            frame[off + 2] = 0x18;
            if (!s.WriteInterrupt(frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 33)];
            for (int i = 0; i < 5; i++)
            {
                int n = s.ReadInput(resp, 180);
                if (n < 27) continue;
                if (ParseEweadnS875(resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool KbRedsquare(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 33);
            if (olen < 7 || !s.CanRead) return false;

            var frame = new byte[olen];
            ReadOnlySpan<byte> body = [0x07, 0x05, 0x01, 0x01, 0x0A, 0x07, 0x8B];
            body.CopyTo(frame);
            if (!s.WriteInterrupt(frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 33)];
            for (int i = 0; i < 5; i++)
            {
                int n = s.ReadInput(resp, 180);
                if (n < 10) continue;
                if (ParseRedsquare(resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool KbAtkEvision(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 64);
            if (olen < 5 || !s.CanRead) return false;

            int[] rids = iface.UsagePage == 0xFFB2 ? [0x05, 0x04] : [0x04];
            var resp = new byte[Math.Max(s.InputLen, 64)];

            foreach (int rid in rids)
            {
                foreach (int seq in new[] { 0x00, 0x01 })
                {
                    var frame = new byte[olen];
                    frame[0] = (byte)rid;
                    frame[1] = (byte)seq;
                    frame[3] = 0x1A;
                    frame[4] = 0x06;
                    if (!s.WriteInterrupt(frame)) continue;

                    for (int i = 0; i < 5; i++)
                    {
                        int n = s.ReadInput(resp, 150);
                        if (n < 9) continue;
                        if (ParseAtkEvisionFrame(resp.AsSpan(0, n), seq, ref r))
                        {
                            if (iface.UsagePage == 0xFFB2 && rid == 0x04) r.Conn = ProtoConn.Wired;
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        private static bool KbLofree(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 64);
            if (olen < 5 || !s.CanRead) return false;

            var frame = new byte[olen];
            var resp = new byte[Math.Max(s.InputLen, 64)];

            frame[0] = 0x04;
            frame[3] = 0x01;
            if (!s.WriteInterrupt(frame)) return false;
            s.ReadInput(resp, 150);

            Array.Clear(frame, 0, frame.Length);
            frame[0] = 0x04;
            frame[3] = 0x1A;
            frame[4] = 0x06;
            if (!s.WriteInterrupt(frame)) return false;

            for (int i = 0; i < 5; i++)
            {
                int n = s.ReadInput(resp, 150);
                if (n < 8) continue;
                if (ParseAtkEvisionFrame(resp.AsSpan(0, n), -1, ref r)) break;
            }

            Array.Clear(frame, 0, frame.Length);
            frame[0] = 0x04;
            frame[3] = 0x02;
            s.WriteInterrupt(frame);
            return r.Valid;
        }

        private static bool KbKeychron(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 64) return false;
            int flen = Math.Min(s.FeatureLen, 64);

            var frame = new byte[flen];
            frame[0] = 0xB3;
            frame[1] = 0x06;
            if (!s.SetFeature(frame)) return false;

            var resp = new byte[flen];
            for (int i = 0; i < 3; i++)
            {
                int n = s.ReadInput(resp, 120);
                if (n < 21) continue;
                if (ParseKeyboard(default, resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool KbVia(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 32) return false;
            int olen = s.OutputLen >= 33 ? 33 : 32;

            var frame = new byte[olen];
            frame[0] = 0x00;
            frame[1] = 0x08;
            frame[2] = 0x00;
            frame[3] = 0x07;
            if (!s.WriteControl(frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 32)];
            for (int i = 0; i < 2; i++)
            {
                int n = s.ReadInput(resp, 150);
                if (n <= 0) continue;
                if (ParseVia(resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool KbAtkHfd(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = s.OutputLen >= 33 ? 33 : 32;
            if (olen < 5 || !s.CanRead) return false;

            int off = olen >= 33 ? 1 : 0;
            var frame = new byte[olen];
            ReadOnlySpan<byte> body = [0x02, 0x96, 0x24];
            body.CopyTo(frame.AsSpan(off));
            if (!s.WriteInterrupt(frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 33)];
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 160);
                if (n < 5) continue;
                if (ParseAtkHfd(resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool KbDurgod(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 8) return false;

            int flen = s.FeatureLen <= 128 ? s.FeatureLen : 9;
            int off = flen >= 9 ? 1 : 0;

            var frame = new byte[Math.Max(flen, 9)];
            frame[off] = 0x82;
            if (!s.SetFeature(frame.AsSpan(0, flen))) return false;

            Thread.Sleep(40);

            var resp = new byte[Math.Max(flen, 9)];
            if (!s.GetFeature(0x00, resp)) return false;
            return ParseDurgod(resp.AsSpan(0, flen), ref r);
        }

        private static bool KbTogar(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen is < 519 or > 520) return false;
            int flen = Math.Min(s.FeatureLen, 520);

            foreach (int rid in new[] { 0x09, 0x06 })
            {
                var frame = new byte[flen];
                frame[0] = (byte)rid;
                frame[1] = 0x87;
                frame[4] = 0x01;
                frame[6] = 0x02;

                Thread.Sleep(25);
                bool sent = false;
                for (int i = 0; i < 3 && !sent; i++)
                {
                    if (i > 0) Thread.Sleep(50);
                    sent = s.SetFeature(frame);
                }
                if (!sent) continue;

                var resp = new byte[flen];
                foreach (int delay in new[] { 30, 35 })
                {
                    Thread.Sleep(delay);
                    if (!s.GetFeature((byte)rid, resp)) continue;
                    if (ParseMchoseBy(resp, true, ref r)) return true;
                }
            }
            return false;
        }

        private static bool KbMchoseBy(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            // 20 字节无线通道
            if (s.OutputLen is >= 20 and <= 32 && s.CanRead)
            {
                var candidates = new List<(byte[] Frame, bool Timed)>
                {
                    (BuildMchoseByWireless(sum: true), false),
                    (BuildMchoseByWireless(sum: false), false)
                };
                if (iface.HasName("LEOBOG")) candidates.Add((BuildLeobogAlt(), true));

                foreach (var (frame, timed) in candidates)
                {
                    if (!s.WriteInterrupt(frame)) continue;
                    var resp = new byte[Math.Max(s.InputLen, 32)];
                    for (int i = 0; i < 5; i++)
                    {
                        int n = s.ReadInput(resp, 200);
                        if (n < 7) continue;
                        if (ParseMchoseBy(resp.AsSpan(0, n), false, ref r)) return true;
                    }
                }
            }
            return false;
        }

        private static byte[] BuildMchoseByWireless(bool sum)
        {
            var frame = new byte[20];
            frame[0] = 0x13;
            frame[1] = 0x4A;
            frame[2] = 0x01;
            frame[8] = sum ? (byte)0 : (byte)0x5E;
            if (sum) frame[19] = CrcSum(frame, 0, 18);
            return frame;
        }

        private static byte[] BuildLeobogAlt()
        {
            var frame = new byte[20];
            frame[0] = 0x13;
            frame[1] = 0xCA;
            frame[19] = 0xDD;
            return frame;
        }

        private static bool KbMchoseQhw(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = s.OutputLen;
            if (olen is < 32 or > 65 || s.InputLen < 32 || !s.CanRead) return false;

            var resp = new byte[Math.Max(s.InputLen, 64)];
            foreach (int cmd in new[] { 0x0904, 0x0900 })
            {
                for (int attempt = 0; attempt < (cmd == 0x0904 ? 3 : 2); attempt++)
                {
                    byte seq = (byte)((s.GetHashCode() & 0x7F) + 1);
                    var frame = new byte[olen];
                    frame[0] = 0x4D;
                    frame[1] = 0x01;
                    frame[2] = 0x03;
                    frame[4] = (byte)(cmd & 0xFF);
                    frame[5] = (byte)(cmd >> 8);
                    frame[7] = seq;
                    frame[8] = CrcXor(frame, 2, 7);

                    if (!s.WriteInterrupt(frame)) continue;

                    bool busy = false;
                    for (int i = 0; i < 4; i++)
                    {
                        int n = s.ReadInput(resp, 180);
                        if (n <= 0) continue;
                        if (resp[0] == 0xFF || (resp[0] == 0x4D && resp[1] == 0xFF)) { busy = true; break; }
                        if (ParseMchoseQhw(resp.AsSpan(0, n), cmd, seq, ref r)) return true;
                    }
                    if (busy) { Thread.Sleep(30); continue; }
                }
            }
            return false;
        }

        private static bool KbMchoseGlw(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = s.OutputLen;
            if (olen is < 64 or > 65 || s.InputLen < 64 || !s.CanRead) return false;

            bool withRid = olen >= 65;
            var resp = new byte[Math.Max(s.InputLen, 128)];

            // step1：读当前档位
            if (!WriteGlw(s, 0x04, 0, withRid)) return false;
            int slot = -1;
            for (int i = 0; i < 3; i++)
            {
                int n = s.ReadInput(resp, 180);
                if (n <= 0) continue;
                if (ParseMchoseGlw(resp.AsSpan(0, n), 0, ref r)) return true;
                slot = ParseGlwSlot(resp.AsSpan(0, n));
                if (slot >= 0) break;
            }
            if (slot < 0) slot = 0;

            int blockOffset = slot * 64;
            int[] offsets = blockOffset != 0 ? [blockOffset, 0] : [0];
            foreach (int off in offsets)
            {
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    if (!WriteGlw(s, 0x04, off, withRid)) break;
                    for (int i = 0; i < 4; i++)
                    {
                        int n = s.ReadInput(resp, 200);
                        if (n < 41) continue;
                        if (ParseMchoseGlw(resp.AsSpan(0, n), off, ref r)) return true;
                    }
                }
            }
            return false;
        }

        private static bool WriteGlw(DeviceBattery.HidSession s, byte cmd, int offset, bool withRid)
        {
            int olen = s.OutputLen;
            var frame = new byte[olen];
            int off = withRid ? 1 : 0;

            var f = frame.AsSpan(off);
            f[0] = 0x55;
            f[1] = cmd;
            f[2] = 0x00;
            f[3] = (byte)(56 + offset);
            f[4] = 56;
            f[5] = (byte)(offset & 0xFF);
            f[6] = (byte)((offset >> 8) & 0xFF);
            f[7] = 0x00;
            return s.WriteInterrupt(frame);
        }

        private static int ParseGlwSlot(ReadOnlySpan<byte> buf)
        {
            for (int i = 0; i < buf.Length - 3; i++)
            {
                if (buf[i] != 0xFA || buf[i + 1] != 0xFB || buf[i + 2] != 0x07) continue;
                return Math.Clamp((int)buf[i + 3], 0, 3);
            }
            return -1;
        }

        private static bool KbWobRainy(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = s.OutputLen;
            if (olen is < 6 or > 260 || !s.CanRead) return false;

            var frame = new byte[olen];
            ReadOnlySpan<byte> body = [0xBE, 0xBB, 0x04, 0xED];
            body.CopyTo(frame.AsSpan(1));
            if (!s.WriteInterrupt(frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 64)];
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 200);
                if (n <= 0) continue;

                // 事件帧：BE 65 05 <state> ED，state=0 表示设备离线
                if (n >= 5 && resp[0] == 0xBE && resp[1] == 0x65 && resp[4] == 0xED)
                {
                    if (resp[3] == 0)
                    {
                        r.Offline = true;
                        r.Power = ProtoPower.Offline;
                        r.Valid = true;
                        return true;
                    }
                    continue;
                }
                if (ParseWobRainy(resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool KbWobZen65(HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = s.OutputLen;
            if (olen is < 32 or > 128 || !s.CanRead) return false;
            if (olen > 128) olen = 65;

            int off = olen is 33 or 65 ? 1 : 0;
            var resp = new byte[Math.Max(s.InputLen, 96)];

            var frame = new byte[olen];
            ReadOnlySpan<byte> body = [0xAA, 0x30, 0x00, 0x00, 0x18];
            body.CopyTo(frame.AsSpan(off));
            if (!s.WriteInterrupt(frame)) return false;

            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 200);
                if (n < 10) continue;
                if (ParseWobZen(resp.AsSpan(0, n), ref r)) return true;
            }

            // RDR 会话握手（部分固件要先握手才会应答）
            Array.Clear(frame, 0, frame.Length);
            frame[off] = 0xAA;
            frame[off + 1] = 0x10;
            frame[off + 4] = 0x18;
            if (!s.WriteInterrupt(frame)) return false;
            s.ReadInput(resp, 150);

            body.CopyTo(frame.AsSpan(off));
            if (!s.WriteInterrupt(frame)) return false;
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 220);
                if (n < 10) continue;
                if (ParseWobZen(resp.AsSpan(0, n), ref r)) return true;
            }

            Array.Clear(frame, 0, frame.Length);
            frame[off] = 0xAA;
            frame[off + 1] = 0x11;
            frame[off + 4] = 0x18;
            s.WriteInterrupt(frame);
            return false;
        }

        private static bool KbRongyuanF7(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 64) return false;
            int flen = s.FeatureLen <= 128 ? s.FeatureLen : 65;
            int off = flen >= 65 ? 1 : 0;

            foreach (int rid in new[] { 0x00, 0x03 })
            {
                var frame = new byte[flen];
                if (off == 1) frame[0] = (byte)rid;
                frame[off] = 0xF7;
                frame[off + 7] = 0x08;

                for (int i = 0; i < 3; i++)
                {
                    Thread.Sleep(45);
                    if (!s.SetFeature(frame)) break;
                    var resp = new byte[flen];
                    if (!s.GetFeature((byte)rid, resp)) continue;
                    if (ParseRongyuanF7(resp.AsSpan(0, flen), ref r)) return true;
                }
            }
            return false;
        }

        private static bool KbLeobogBytech(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 64);
            if (olen < 63 || !s.CanRead) return false;

            var resp = new byte[Math.Max(s.InputLen, 64)];
            foreach (int rid in new[] { 0x00, 0x07 })
            {
                var frame = BuildLeobogBytech(rid);
                ReadOnlySpan<byte> send = olen == 63 ? frame.AsSpan(1) : frame;
                if (!s.WriteInterrupt(send)) continue;

                for (int i = 0; i < 4; i++)
                {
                    int n = s.ReadInput(resp, 200);
                    if (n < 8) continue;
                    if (ParseLeobogBytech(resp.AsSpan(0, n), ref r)) return true;
                }
            }
            return false;
        }

        private static byte[] BuildLeobogBytech(int rid)
        {
            var frame = new byte[64];
            frame[0] = (byte)rid;
            frame[1] = 0x87;
            frame[4] = 0x01;
            frame[63] = CrcSum(frame, 0, 62);
            frame[63] = unchecked((byte)(255 - frame[63]));
            return frame;
        }

        private static bool KbBytechW8k(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = s.OutputLen;
            if (olen is < 19 or > 64 || !s.CanRead) return false;
            bool stripRid = olen == 19;

            foreach (int rid in new[] { 0x00, 0x07 })
            {
                var payload = BuildLeobogBytech(rid);
                bool allAcked = true;

                for (int chunk = 0; chunk < 5; chunk++)
                {
                    int start = chunk * 14;
                    int length = Math.Min(14, 64 - start);
                    int sync = (chunk + 1) & 7;

                    var frame = new byte[olen];
                    int off = stripRid ? 1 : 0;
                    var f = frame.AsSpan(off);
                    f[0] = (byte)rid;
                    f[1] = 0x66;
                    f[2] = (byte)((5 & 0x7F) | ((sync & 4) << 5));
                    f[3] = (byte)(((chunk + 1) & 0x7F) | ((sync & 2) << 6));
                    f[4] = (byte)((length & 0x7F) | ((sync & 1) << 7));
                    payload.AsSpan(start, length).CopyTo(f[5..]);
                    f[5 + length] = CrcSum(f, 1, 4 + length);

                    bool acked = false;
                    for (int attempt = 0; attempt < 2 && !acked; attempt++)
                    {
                        if (!s.WriteInterrupt(frame)) break;

                        var resp = new byte[Math.Max(s.InputLen, 64)];
                        for (int i = 0; i < 6; i++)
                        {
                            int n = s.ReadInput(resp, 100);
                            if (n < 5) continue;
                            if (!TryParseBytechFrame(resp.AsSpan(0, n), out int rt, out int rc, out int rs, out int dl)) continue;

                            if (dl == 0 && rt == 5 && rc == chunk + 1 && rs == sync) { acked = true; break; }
                            if (chunk == 4 && dl > 0 && rc == chunk + 1 && rt is >= 1 and <= 8) { acked = true; break; }
                        }
                    }
                    if (!acked) { allAcked = false; break; }
                }
                if (!allAcked) continue;

                // 收尾数据帧
                var tail = new byte[Math.Max(s.InputLen, 64)];
                long deadline = Environment.TickCount64 + 700;
                while (Environment.TickCount64 < deadline)
                {
                    int n = s.ReadInput(tail, 120);
                    if (n <= 0) continue;
                    if (ParseLeobogBytech(tail.AsSpan(0, n), ref r)) return true;
                }
            }
            return false;
        }

        private static bool TryParseBytechFrame(ReadOnlySpan<byte> buf, out int total, out int current, out int syncOut, out int dataLen)
        {
            total = current = syncOut = dataLen = 0;
            if (buf.Length < 5) return false;

            total = buf[1] & 0x7F;
            syncOut = ((buf[2] >> 5) & 0x04) | ((buf[3] >> 6) & 0x02) | ((buf[4] >> 7) & 0x01);
            current = buf[2] & 0x7F;
            dataLen = buf[3] & 0x7F;
            return true;
        }

        private static bool KbRongyuanFb(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen != 65) return false;

            var frame = new byte[65];
            frame[1] = 0xFD;
            var resp = new byte[65];

            bool step1 = false;
            for (int i = 0; i < 3 && !step1; i++)
            {
                Thread.Sleep(25);
                if (!s.SetFeature(frame)) break;
                if (s.GetFeature(0x00, resp) && resp[0] == 0 && resp[1] <= 1 && resp[3] <= 1 && resp[4] <= 1 && resp[2] <= 100)
                    step1 = true;
            }
            if (!step1) return false;

            if (resp[3] != 0)
            {
                r.Asleep = true;
                r.Power = ProtoPower.Sleeping;
                r.Valid = true;
                return true;
            }

            frame[1] = 0xFB;
            for (int i = 0; i < 3; i++)
            {
                Thread.Sleep(25);
                if (!s.SetFeature(frame)) break;
                if (!s.GetFeature(0x00, resp)) continue;
                if (resp[0] == 0 && resp[1] <= 1 && resp[2] <= 100)
                {
                    r.Percent = resp[2];
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }
            }

            r.Percent = resp[2];
            r.Power = ProtoPower.Discharging;
            r.Valid = resp[2] <= 100;
            return r.Valid;
        }

        private static bool KbRoyuanFb(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen != 65) return false;

            // 65 字节：00 83 00… 0x7C …，0x7C = ~(载荷之和)
            var frame = new byte[65];
            frame[1] = 0x83;
            int sum = 0;
            for (int i = 2; i < 64; i++) sum = unchecked((byte)(sum + frame[i]));
            frame[8] = unchecked((byte)~sum);

            var resp = new byte[65];
            for (int i = 0; i < 3; i++)
            {
                Thread.Sleep(25);
                if (!s.SetFeature(frame)) break;
                if (!s.GetFeature(0x00, resp)) continue;
                if (ParseRoyuanFb(resp.AsSpan(0, 65), ref r)) return true;
            }
            return false;
        }

        private static bool KbKeychronBeacon(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            var resp = new byte[Math.Max(s.InputLen, 64)];
            long deadline = Environment.TickCount64 + 1200;
            while (Environment.TickCount64 < deadline)
            {
                int n = s.ReadInput(resp, 80);
                if (n <= 0) continue;
                if (ParseKeychronBeacon(resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        // ── 纯解析 ───────────────────────────────────────────
        private static bool ParseKeyboard(ProtoRow row, ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.KbSemicoAa55: return ParseSemico(f, ref r);
                case ProtoVariant.KbCherryEvision: return ParseCherry(f, ref r);
                case ProtoVariant.KbGanssGs3075t: return ParseGanssFrame(f, ref r);
                case ProtoVariant.KbEweadnS875: return ParseEweadnS875(f, ref r);
                case ProtoVariant.KbRedsquare: return ParseRedsquare(f, ref r);
                case ProtoVariant.KbAtkEvision:
                case ProtoVariant.KbLofreeHyzen: return ParseAtkEvisionFrame(f, -1, ref r);
                case ProtoVariant.KbKeychron: return ParseKeychron(f, ref r);
                case ProtoVariant.KbViaRaw: return ParseVia(f, ref r);
                case ProtoVariant.KbAtkHfd: return ParseAtkHfd(f, ref r);
                case ProtoVariant.KbDurgodV3123: return ParseDurgod(f, ref r);
                case ProtoVariant.KbTogarT9: return ParseMchoseBy(f, true, ref r);
                case ProtoVariant.KbMchoseBy: return ParseMchoseBy(f, false, ref r);
                case ProtoVariant.KbMchoseQhw: return ParseMchoseQhw(f, 0x0904, 1, ref r) || ParseMchoseQhw(f, 0x0900, 1, ref r);
                case ProtoVariant.KbMchoseGlw: return ParseMchoseGlw(f, 0, ref r);
                case ProtoVariant.KbWobRainy75v2: return ParseWobRainy(f, ref r);
                case ProtoVariant.KbWobZen65: return ParseWobZen(f, ref r);
                case ProtoVariant.KbRongyuanF7: return ParseRongyuanF7(f, ref r);
                case ProtoVariant.KbLeobogBytech:
                case ProtoVariant.KbLeobogV20b: return ParseLeobogBytech(f, ref r);
                case ProtoVariant.KbBytechW8k: return ParseLeobogBytech(f, ref r);
                case ProtoVariant.KbRongyuanFb: return f.Length >= 3 && f[0] == 0 && f[1] <= 1 && f[2] <= 100 && SetSimple(ref r, f[2], ProtoPower.Unknown);
                case ProtoVariant.KbRoyuanFb: return ParseRoyuanFb(f, ref r);
                case ProtoVariant.KbKeychronBeacon: return ParseKeychronBeacon(f, ref r);
                default: return false;
            }
        }

        private static bool SetSimple(ref ProtoReading r, int percent, ProtoPower power)
        {
            if (percent is < 0 or > 100) return false;
            r.Percent = percent;
            r.Power = power;
            r.Valid = true;
            return true;
        }

        private static bool ParseSemico(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var p = buf;
            if (p.Length > 1 && p[0] == 0x00 && p[1] == 0xAA) p = p[1..];
            if (p.Length < 8 || p[0] != 0xAA || p[1] != 0x55 || p[2] != 0xCC || p[3] != 0x33 || p[4] != 0x0E)
                return false;

            int level = p[5];
            if (level > 100) return false;

            int link = p[6];
            if (link == 0)
            {
                r.Offline = true;
                r.Power = ProtoPower.Offline;
                r.Valid = true;
                return true;
            }

            r.Percent = level;
            bool charging = p[7] != 0 || link == 3;
            r.Power = charging
                ? (level >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            if (link == 3) r.Conn = ProtoConn.Wired;
            r.Valid = true;
            return true;
        }

        private static bool ParseCherry(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            if (buf.Length < 10 || buf[0] != 0x04 || buf[3] != 0x1A) return false;
            if (buf[8] == 0)
            {
                r.Offline = true;
                r.Power = ProtoPower.Offline;
                r.Valid = true;
                return true;
            }
            if (buf[8] > 100) return false;
            r.Percent = buf[8];
            r.Power = buf[9] == 1
                ? (buf[8] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseGanssFrame(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var d = buf;
            if (d.Length > 2 && d[0] == 0x00 && d[1] == 0x55) d = d[2..];
            if (d.Length < 27 || d[0] != 0x55 || d[1] != 0x10 || d[2] != 0x18) return false;

            int level = d[25];
            if (level is < 1 or > 100) return false;

            r.Percent = level;
            r.Power = d[26] switch
            {
                1 => ProtoPower.Full,
                2 => level >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                _ => ProtoPower.Discharging
            };
            r.Valid = true;
            return true;
        }

        private static bool ParseEweadnS875(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var d = buf;
            if (d.Length > 2 && d[0] == 0x00 && d[1] == 0x55) d = d[2..];
            if (d.Length < 27 || d[0] != 0x55 || d[1] != 0x10 || d[2] != 0x18) return false;
            if (d[3] != 0 || d[4] != 0 || d[5] != 0 || d[6] > 1 || d[7] != 0) return false;

            var p = d[8..];
            if (p.Length < 19 || p[16] > 2) return false;
            int level = p[17];
            if (level > 100) return false;

            r.Percent = level;
            int charge = p[18];
            r.Power = charge != 0
                ? (level >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseRedsquare(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            if (buf.Length < 10) return false;
            if (buf[0] != 0x07 || buf[1] != 0x05 || buf[2] != 0xA1 || buf[6] != 0x8B) return false;
            if (buf[9] is < 1 or > 100) return false;
            r.Percent = buf[9];
            r.Power = ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseAtkEvisionFrame(ReadOnlySpan<byte> buf, int expectedSeq, ref ProtoReading r)
        {
            var p = buf;
            if (p.Length > 1 && p[0] is 0x04 or 0x05) p = p[1..];
            if (p.Length < 9) return false;

            int rid16 = p[0] | p[1] << 8;
            if (expectedSeq > 0 && rid16 != expectedSeq && !(p[2] == 0x1A && rid16 == 0)) return false;
            if (p[2] is not (0x1A or 0x00)) return false;
            if (p[4] != 0 || p[5] != 0) return false;

            int level = p[7];
            int charge = p[8];
            if (level == 0 && charge == 0) return false;
            if (level > 100 || charge > 3) return false;

            r.Percent = level;
            r.Power = charge switch
            {
                1 or 2 => level >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                3 => ProtoPower.Full,
                _ => ProtoPower.Discharging
            };
            r.Valid = true;
            return true;
        }

        private static bool ParseKeychron(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            if (buf.Length < 21 || buf[0] != 0xB4 || buf[1] != 0x06) return false;
            if (buf[20] > 100) return false;
            r.Percent = buf[20];
            r.Power = ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseVia(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var p = buf;
            if (p.Length > 2 && p[0] == 0x00 && p[1] == 0x08) p = p[2..];
            if (p.Length < 4 || p[0] != 0x08 || p[1] != 0x00 || p[2] != 0x07) return false;
            if (p[3] is < 1 or > 100) return false;
            r.Percent = p[3];
            r.Power = ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseAtkHfd(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var p = buf;
            if (p.Length > 2 && p[0] == 0x00 && p[1] == 0x02) p = p[2..];
            if (p.Length < 5 || p[0] != 0x02) return false;
            if (p[3] is < 1 or > 100) return false;
            r.Percent = p[3];
            r.Power = p[4] != 0
                ? (p[3] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseDurgod(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var p = buf;
            if (p.Length > 2 && p[0] == 0x00 && p[1] == 0x82) p = p[2..];
            if (p.Length < 3 || p[0] != 0x82) return false;

            int level = p[1];
            if (level is < 1 or > 100) return false;

            r.Percent = level;
            r.Power = p[2] switch
            {
                2 => ProtoPower.Full,
                1 => ProtoPower.Charging,
                _ => ProtoPower.Discharging
            };
            r.Valid = true;
            return true;
        }

        private static bool ParseMchoseBy(ReadOnlySpan<byte> buf, bool wired, ref ProtoReading r)
        {
            int bas = buf.Length >= 10 && buf[0] is 0x06 or 0x09 ? 1 : 0;
            var p = buf[bas..];

            if (wired)
            {
                if (p.Length < 10 || p[0] != 0x87 || p[1] != 0x00 || p[2] != 0x00) return false;
                int level = p[7];
                int flags = p[8];
                if (level > 100 || (flags & 0xEC) != 0) return false;
                bool hi = (flags & 0x10) != 0;
                bool lo = (flags & 0x01) != 0;
                r.Percent = level;
                r.Power = hi || lo
                    ? (level >= 100 && lo ? ProtoPower.Full : ProtoPower.Charging)
                    : ProtoPower.Discharging;
                r.Conn = ProtoConn.Wired;
                r.Valid = true;
                return true;
            }

            if (p.Length < 7 || p[0] != 0x4A || p[1] != 0x01 || p[2] != 0x00) return false;
            int dlen = p[3] & 0x0F;
            if (dlen is < 2 or > 14) return false;

            if (bas == 1 && buf.Length >= 20 && buf[19] != 0 && buf[19] != CrcSum(buf, 0, 18)) return false;

            int lvl = p[4];
            int fl = p[5];
            if (lvl > 100) return false;

            bool chg = (fl >> 4) == 1;
            bool full = (fl & 0x0F) == 1;
            r.Percent = lvl;
            r.Power = chg && full && lvl >= 95 ? ProtoPower.Full
                    : chg || full ? ProtoPower.Charging
                    : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseMchoseQhw(ReadOnlySpan<byte> buf, int expectedCmd, byte seq, ref ProtoReading r)
        {
            var p = buf;
            if (p.Length > 1 && p[0] == 0x4D) p = p[1..];
            if (p.Length < 8 || p[0] != 0x01 || p[1] is not (0x03 or 0x01)) return false;

            int dlen = p[2];
            if (dlen == 0 || dlen + 8 > p.Length) return false;
            int cmd = p[3] | p[4] << 8;
            if (cmd != expectedCmd || p[5] != 0x00 || p[6] != seq) return false;
            if (CrcXor(p, 1, 6 + dlen) != p[7 + dlen]) return false;

            if (cmd == 0x0904)
            {
                if (p[7] > 2 || p[8] > 100) return false;
                r.Percent = p[8];
                r.Power = p[7] switch
                {
                    2 => ProtoPower.Full,
                    1 => ProtoPower.Charging,
                    _ => ProtoPower.Discharging
                };
                r.Valid = true;
                return true;
            }

            if (p.Length < 20) return false;
            int link = p[17];
            if (link == 0)
            {
                r.Asleep = true;
                r.Power = ProtoPower.Sleeping;
                r.Valid = true;
                return true;
            }
            if (p[19] > 100 || p[18] > 2) return false;
            r.Percent = p[19];
            r.Power = p[18] switch
            {
                2 => ProtoPower.Full,
                1 => ProtoPower.Charging,
                _ => ProtoPower.Discharging
            };
            r.Valid = true;
            return true;
        }

        private static bool ParseMchoseGlw(ReadOnlySpan<byte> buf, int expectedOffset, ref ProtoReading r)
        {
            // K87S 的被动帧：FA FB 07 <level>
            for (int i = 0; i < buf.Length - 3; i++)
            {
                if (buf[i] != 0xFA || buf[i + 1] != 0xFB || buf[i + 2] != 0x07) continue;
                if (buf[i + 3] is < 1 or > 100) continue;
                r.Percent = buf[i + 3];
                r.Power = ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }

            if (buf.Length < 41) return false;
            var p = buf;
            if (p[0] == 0xAA && p[1] == 0x05)
            {
                int size = p[4] >= 33 ? 56 : p[4];
                int offset = p[5] | p[6] << 8;
                if (offset != expectedOffset) return false;
                if (8 + size > p.Length) return false;

                int sum = 0;
                for (int i = 4; i < 8 + size; i++) sum = unchecked((byte)(sum + p[i]));
                if ((byte)sum != p[3]) return false;

                int raw = p[8 + 32];
                int level = raw & 0x7F;
                if (level is < 1 or > 100) return false;

                r.Percent = level;
                r.Power = (raw & 0x80) != 0
                    ? (level >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                    : ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }
            return false;
        }

        private static bool ParseWobRainy(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var p = buf;
            if (p.Length > 2 && p[0] == 0x00 && p[1] == 0xBE) p = p[2..];
            if (p.Length < 5 || p[0] != 0xBE || p[1] != 0xBB) return false;

            int flen = p[2] switch { 0 or 6 => 6, 10 => 10, 14 => 14, _ => -1 };
            if (flen < 0 || p.Length < flen || p[flen - 1] != 0xED) return false;

            int level = p[3];
            if (level > 100) return false;

            r.Percent = level;
            r.Power = p[4] switch
            {
                1 => ProtoPower.Full,
                2 => level >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                _ => ProtoPower.Discharging
            };
            r.Valid = true;
            return true;
        }

        private static bool ParseWobZen(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var p = buf;
            if (p.Length > 2 && p[0] == 0x00 && p[1] == 0xAA) p = p[2..];
            if (p.Length < 10 || p[0] != 0xAA || p[1] != 0x30 || p[2] != 0x00 || p[3] != 0x00 || p[7] != 0x55)
                return false;
            if (p[8] == 0 && p[9] == 0) return false;
            if (p[8] > 100) return false;

            r.Percent = p[8];
            r.Power = p[9] != 0
                ? (p[8] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseRongyuanF7(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var d = buf;
            if (d.Length > 1 && d[0] is 0x00 or 0x03 && d[1] is 0xFD or 0xFB or 0xF7) d = d[1..];
            if (d.Length < 8) return false;

            if (d[4] == 0x01 && d[6] == 0x01)
            {
                if (d[1] > 100) return false;
                r.Percent = d[1];
                r.Power = d[3] switch
                {
                    4 => ProtoPower.Full,
                    1 => ProtoPower.Charging,
                    _ => ProtoPower.Discharging
                };
                r.Valid = true;
                return true;
            }

            if (d[0] <= 1 && d[5] == 1)
            {
                int level = d[6] == 2 ? d[2] : d[1];
                if (level > 100) return false;
                if (d[3] != 0 || d[4] != 0)
                {
                    r.Asleep = true;
                    r.Power = ProtoPower.Sleeping;
                    r.Valid = true;
                    return true;
                }
                r.Percent = level;
                r.Power = ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }
            return false;
        }

        private static bool ParseLeobogBytech(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var d = buf;
            if (d.Length > 1 && d[0] is 0x00 or 0x07 && d[1] == 0x87) d = d[1..];
            if (d.Length < 8 || d[0] != 0x87 || d[1] != 0x00 || d[3] != 0x01 || d[4] != 0x00) return false;

            int level = d[6];
            int flags = d[7];
            if (level > 100) return false;

            bool full = (flags & 0x0F) != 0;
            bool charging = (flags >> 4) != 0;
            r.Percent = level;
            r.Power = full ? ProtoPower.Full
                    : charging ? ProtoPower.Charging
                    : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseRoyuanFb(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var d = buf;
            if (d.Length > 1 && d[0] == 0x00 && d[1] == 0x83) d = d[1..];
            if (d.Length < 4 || d[0] != 0x83) return false;
            if (d[1] > 100) return false;

            r.Percent = d[1];
            r.Power = d[2] switch
            {
                2 => ProtoPower.Full,
                1 => ProtoPower.Charging,
                _ => ProtoPower.Discharging
            };
            r.Valid = true;
            return true;
        }

        private static bool ParseKeychronBeacon(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            int start = 0;
            if (buf.Length > 0 && buf[0] == 0x0A) start = 1;
            else if (buf.Length > 1 && buf[0] == 0x00 && buf[1] == 0x0A) start = 2;

            for (int i = start; i + 1 < buf.Length; i += 2)
            {
                int usage = buf[i] | buf[i + 1] << 8;
                if (usage == 0) continue;

                if (usage is >= 0x0301 and <= 0x0364)
                {
                    r.Percent = usage - 0x0300;
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }
                if (usage is >= 0x0381 and <= 0x03E4)
                {
                    r.Percent = usage - 0x0380;
                    r.Power = usage == 0x03E4 ? ProtoPower.Full : ProtoPower.Charging;
                    r.Valid = true;
                    return true;
                }
                // 出现既非 0 也不在电量区间的码点：这是媒体键，不能当电量
                return false;
            }
            return false;
        }
    }
}
