using System;
using System.Threading;
using static NotchPeninsula.DeviceBattery;

namespace NotchPeninsula
{
    internal static partial class FamilyProbe
    {
        private static bool WritePreferControl(DeviceBattery.HidSession s, ReadOnlySpan<byte> frame)
            => s.WriteControl(frame) || s.WriteInterrupt(frame);

        // ══ 华硕 ROG ═══════════════════════════════════════════
        // 三套帧：Avnera 耳机走 Feature + 电压曲线；键盘走 12 01 请求；
        // 鼠标/接收器走 12 07 请求（同一套解析，字段位置差 1 字节）。
        private static bool ProbeAsus(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.RogAvneraHs: return RogAvnera(iface, s, ref r);
                case ProtoVariant.RogKbV1201: return RogKb(row, iface, s, ref r);
                case ProtoVariant.RogOmniKb: return RogOmniKb(s, ref r);
                default: return RogGeneric(row, s, ref r);
            }
        }

        private static bool RogAvnera(HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 64) return false;

            int flen = Math.Min(s.FeatureLen, 64);
            byte[] request = iface.Pid == 0x1963
                ? [0xFF, 0x07, 0x00, 0xFD, 0x04, 0x0C, 0xF1, 0x02, 0x01]
                : [0xFF, 0x08, 0x00, 0xFD, 0x04, 0x12, 0xF1, 0x03, 0x52, 0x01];

            var frame = new byte[flen];
            request.CopyTo(frame, 0);
            if (!s.SetFeature(frame)) return false;

            var resp = new byte[flen];
            int wait = iface.Pid == 0x1963 ? 50 : 35;

            for (int i = 0; i < 4; i++)
            {
                Thread.Sleep(wait);
                if (!s.GetFeature(0xFF, resp)) continue;
                if (ParseRogAvnera(resp, iface.Pid, ref r)) return true;
            }
            return false;
        }

        private static bool ParseRogAvnera(ReadOnlySpan<byte> buf, ushort pid, ref ProtoReading r)
        {
            if (buf.Length < 13 || buf[0] != 0xFF) return false;

            int mv = buf[11] | buf[12] << 8;
            r.VoltageMv = mv;

            if (pid == 0x1963)
            {
                if (buf[1] != 0x12 || buf[3] != 0xFE) return false;
                if (buf[9] == 0x0A) return false;          // pending
                if (mv == 0)
                {
                    r.Offline = true;
                    r.Power = ProtoPower.Offline;
                    r.Valid = true;
                    return true;
                }
                if (mv is < 2500 or > 4500) return false;

                ReadOnlySpan<int> mvTable = [3320, 3500, 3600, 3700, 3800, 3900, 4000, 4150];
                ReadOnlySpan<int> pctTable = [0, 8, 20, 35, 55, 70, 85, 100];
                int pct = Interpolate(mv, mvTable, pctTable);
                pct = ClampPercent((pct + 24) / 25 * 25);

                r.Percent = pct;
                r.Power = buf[9] == 0x05
                    ? (pct >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                    : ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }

            if (buf[1] == 0x00)
            {
                r.Offline = true;
                r.Power = ProtoPower.Offline;
                r.Valid = true;
                return true;
            }
            if (buf[1] != 0x1B) return false;
            if (mv is < 2500 or > 5000) return false;

            bool charging = buf[9] == 0x0A || pid == 0x18D7;
            if (charging) mv -= 160;

            int level = mv >= 4100 ? 100 : mv >= 3800 ? 75 : mv >= 3700 ? 50 : mv >= 3500 ? 25 : 10;
            r.Percent = level;
            r.Estimated = true;
            r.Power = charging
                ? (level >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool RogKb(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 65);
            if (olen < 64 || !s.CanRead) return false;

            var frame = new byte[olen];
            var resp = new byte[Math.Max(s.InputLen, 64)];

            foreach (int rid in new[] { 0x00, row.ReportId })
            {
                Array.Clear(frame, 0, frame.Length);
                frame[0] = (byte)rid;
                frame[1] = 0x12;
                frame[2] = 0x01;

                if (!s.WriteInterrupt(frame)) continue;

                for (int i = 0; i < 6; i++)
                {
                    int n = s.ReadInput(resp, 260);
                    if (n < 3) continue;
                    if (resp[1] == 0xFF && resp[2] == 0xAA) break;    // 键盘在睡
                    if (ParseRogKb(resp.AsSpan(0, n), iface.Pid, ref r)) return true;
                }
                if (rid == 0x00 && row.ReportId == 0x00) break;
            }
            return false;
        }

        private static bool RogOmniKb(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 64);
            if (olen < 3) return false;

            var frame = new byte[olen];
            frame[0] = 0x02;
            frame[1] = 0x12;
            frame[2] = 0x01;
            if (!s.WriteInterrupt(frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 64)];
            for (int i = 0; i < 5; i++)
            {
                int n = s.ReadInput(resp, 220);
                if (n < 3) continue;
                if (resp[1] == 0xFF && resp[2] == 0xAA) break;
                if (ParseRogKb(resp.AsSpan(0, n), 0, ref r)) return true;
            }
            return false;
        }

        private static bool ParseRogKb(ReadOnlySpan<byte> buf, ushort pid, ref ProtoReading r)
        {
            var p = buf;
            if (p.Length < 3) return false;
            if (!(p[0] == 0x12 && p[1] == 0x01) && p.Length > 3 && p[1] == 0x12 && p[2] == 0x01)
                p = p[1..];
            if (p.Length < 9) return false;
            if (p[0] != 0x12 || p[1] != 0x01) return false;
            if (p[5] == 0xFF && p[6] == 0xAA) return false;

            bool falchion = pid is 0x193C or 0x193E or 0x1B04;
            int pct = p[5];
            int charging = p[8];

            if (falchion) pct = p[10] is > 0 and <= 100 ? p[10] : p[5] <= 10 ? p[5] * 10 : p[5];
            else if (pid == 0x1ACE && pct <= 10 && p[10] > 10 && p[10] <= 100) pct = p[10];

            if (pct > 100) return false;
            if (pct == 0 && charging == 0) return false;

            r.Percent = pct;
            r.Power = charging == 1
                ? (pct >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool RogGeneric(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = s.OutputLen is > 0 and <= 128 ? s.OutputLen : (row.ReportId == 0 ? 65 : 64);
            if (olen < 3) return false;

            var frame = new byte[olen];
            frame[0] = row.ReportId;
            frame[1] = 0x12;
            frame[2] = 0x07;
            if (!s.WriteInterrupt(frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 65)];
            for (int i = 0; i < 6; i++)
            {
                int n = s.ReadInput(resp, 200);
                if (n < 3) continue;
                if (resp[1] == 0xFF && resp[2] == 0xAA) break;
                if (ParseRog(resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool ParseRog(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var p = buf;
            if (p.Length >= 4 && !(p[0] == 0x12 && p[1] == 0x07) && p[1] == 0x12 && p[2] == 0x07)
                p = p[1..];

            bool shifted = p.Length >= 3 && p[0] != 0x12 && p[1] == 0x12 && p[2] == 0x07;
            if (shifted) p = p[1..];
            if (p.Length < 10 || p[0] != 0x12 || p[1] != 0x07) return false;
            if (p[4] == 0xFF && p[5] == 0xAA) return false;

            int pct = p[4];
            int charging = shifted ? (p.Length > 10 ? p[10] : 0) : p[9];

            int mvBe = p.Length > 8 ? (p[7] << 8 | p[8]) : 0;
            int mvLe = p.Length > 8 ? (p[8] << 8 | p[7]) : 0;
            int mv = mvBe is >= 2500 and <= 5000 ? mvBe : mvLe is >= 2500 and <= 5000 ? mvLe : 0;
            r.VoltageMv = mv;

            if (pct <= 4 && charging == 0)
            {
                if (mv == 0) return false;
                pct = ClampPercent(pct * 25);
                r.Estimated = true;
            }
            if (pct > 100) return false;

            r.Percent = pct;
            r.Power = charging == 1
                ? (pct >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        // ══ 海盗船 ═════════════════════════════════════════════
        private static bool ProbeCorsair(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            return row.Variant switch
            {
                ProtoVariant.CorsairVoidElite => CorsairVoidElite(s, ref r),
                ProtoVariant.CorsairLegacyNxp => CorsairLegacyNxp(s, ref r),
                _ => CorsairBragi(row, iface, s, ref r)
            };
        }

        private static bool CorsairBragi(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 64);
            if (olen < 64 || !s.CanRead) return false;

            ushort pid = iface.Pid;
            bool hsV2 = row.Variant == ProtoVariant.CorsairHeadsetV2;
            bool wiredHs = pid is 0x0A69 or 0x0A3D or 0x0A62;
            bool virtuoso = pid is 0x0A40 or 0x0A3E or 0x0A3D or 0x0A64 or 0x0A62;
            int off = olen >= 65 ? 1 : 0;

            var frame = new byte[olen];
            var resp = new byte[Math.Max(s.InputLen, 64)];

            // 部分耳机要先用三条属性写把 DSP 唤醒，否则完全不回帧
            if (hsV2 && pid is 0x2A08 or 0x2A02 or 0x0A97 or 0x0A40)
            {
                foreach (var (target, prop) in new[] { (0x08, 0x13), (0x08, 0x12), (0x09, 0x12) })
                {
                    BuildCorsairBragi(frame, target, prop);
                    s.WriteInterrupt(frame);
                    s.ReadInput(resp, 80);
                }
            }

            int[] routes = [wiredHs ? 0x08 : 0x09, wiredHs ? 0x09 : 0x08];
            int routeCount = pid is 0x0A3E or 0x0A3D or 0x0A64 or 0x0A62 ? 2 : 1;

            int usedRoute = -1;
            for (int i = 0; i < routeCount && usedRoute < 0; i++)
            {
                int route = routes[i];

                for (int fmt = 0; fmt < 2; fmt++)
                {
                    if (hsV2 && fmt == 0) continue;   // HS V2 只认带 0x02 头的格式

                    Array.Clear(frame, 0, frame.Length);
                    if (fmt == 0)
                    {
                        frame[off] = (byte)route;
                        frame[off + 1] = 0x02;
                        frame[off + 2] = 0x0F;
                    }
                    else BuildCorsairBragi(frame, route, 0x0F);

                    if (!s.WriteInterrupt(frame)) continue;

                    for (int n = 0; n < 6; n++)
                    {
                        int len = s.ReadInput(resp, 140);
                        if (len <= 0) continue;
                        if (!ParseCorsairBragi(resp.AsSpan(0, len), out int raw)) continue;
                        if (raw <= 0 || raw > 1000) continue;

                        r.Percent = ClampPercent(RoundDiv((uint)raw, 10));
                        r.Power = ProtoPower.Discharging;
                        r.Valid = true;
                        usedRoute = route;
                        break;
                    }
                    if (usedRoute >= 0) break;
                }
            }

            if (usedRoute < 0) return false;

            if (virtuoso)
            {
                BuildCorsairBragi(frame, usedRoute, 0x10);
                if (s.WriteInterrupt(frame))
                {
                    for (int n = 0; n < 4; n++)
                    {
                        int len = s.ReadInput(resp, 120);
                        if (len <= 0) continue;
                        if (!ParseCorsairBragi(resp.AsSpan(0, len), out int raw)) continue;
                        if (raw == 1) r.Power = r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging;
                        else if (raw == 2) r.Power = ProtoPower.Discharging;
                        break;
                    }
                }
            }
            return true;
        }

        private static void BuildCorsairBragi(Span<byte> frame, int target, int prop)
        {
            frame.Clear();
            frame[0] = 0x02;
            frame[1] = (byte)target;
            frame[2] = 0x02;
            frame[3] = (byte)prop;
        }

        private static bool ParseCorsairBragi(ReadOnlySpan<byte> buf, out int raw)
        {
            raw = 0;
            var d = buf;
            if (d.Length >= 3 && d[0] == 0x00 && d[1] == 0x01) d = d[2..];
            if (d.Length < 6 || d[0] != 0x01) return false;

            if (d[1] == 0x02 && d[2] == 0x00)
            {
                raw = d[3] | d[4] << 8;
                return true;
            }
            if (d[2] == 0x02 && d[3] == 0x00)
            {
                raw = d[4] | d[5] << 8;
                return true;
            }
            return false;
        }

        private static bool CorsairVoidElite(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 64);
            if (olen < 2 || !s.CanRead) return false;

            var frame = new byte[olen];
            frame[0] = 0xC9;
            frame[1] = 0x64;

            bool sent = s.WriteControl(frame) || s.WriteInterrupt(frame);
            if (!sent && olen >= 3)
            {
                frame[0] = 0x00;
                frame[1] = 0xC9;
                frame[2] = 0x64;
                sent = s.WriteControl(frame) || s.WriteInterrupt(frame);
            }
            if (!sent) return false;

            var resp = new byte[Math.Max(s.InputLen, 64)];
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 180);
                if (n < 5) continue;
                if (ParseCorsairVoidElite(resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool ParseCorsairVoidElite(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var d = buf;
            if (d.Length >= 3 && d[0] == 0x00 && d[1] == 0x64) d = d[2..];
            if (d.Length < 5 || d[0] != 0x64 || d[3] != 0xB1) return false;

            if (d[4] == 0)
            {
                r.Offline = true;
                r.Power = ProtoPower.Offline;
                r.Valid = true;
                return true;
            }

            int pct = d[2] & 0x7F;
            if (pct > 100) return false;

            r.Percent = pct;
            r.Power = d[4] is 4 or 5
                ? (pct >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool CorsairLegacyNxp(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 64);
            if (olen < 64 || !s.CanRead) return false;

            var frame = new byte[olen];
            frame[0] = 0x0E;
            frame[1] = 0x50;
            if (!s.WriteInterrupt(frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 64)];
            for (int t = 0; t < 3; t++)
            {
                int n = s.ReadInput(resp, 180);
                if (n < 7) continue;
                if (ParseCorsairLegacy(resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool ParseCorsairLegacy(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var p = buf;
            if (p.Length > 7 && p[0] == 0x0E) p = p[1..];
            if (p.Length < 7) return false;

            int pct = p[4] switch
            {
                2 => 100,
                3 => 90,
                4 => 60,
                5 => 30,
                6 => 5,
                7 => 10,
                _ => -1
            };
            if (pct < 0) return false;

            r.Percent = pct;
            r.Estimated = true;
            r.Power = p[5] switch
            {
                2 or 3 => pct >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                _ => p[4] == 2 ? ProtoPower.Full : ProtoPower.Discharging
            };
            r.Valid = true;
            return true;
        }

        // ══ 钢 Series ══════════════════════════════════════════
        private static bool ProbeSteelSeries(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.SsArctis1: return SsArctis1(s, ref r);
                case ProtoVariant.SsArctis7: return SsArctis7(iface, s, ref r);
                case ProtoVariant.SsArctis9: return SsArctis9(s, ref r);
                case ProtoVariant.SsProWireless: return SsProWireless(s, ref r);
                case ProtoVariant.SsApexPro: return SsApexPro(s, ref r);
                default: return SsGeneric(row, s, ref r);
            }
        }

        private static bool SsArctis1(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 8) return false;
            int rlen = Math.Min(s.OutputLen, 31);

            var frame = new byte[rlen];
            frame[0] = 0x06;
            frame[1] = 0x12;
            if (!WritePreferControl(s, frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 32)];
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 150);
                if (n < 4) continue;
                if (resp[2] == 0x01)
                {
                    r.Offline = true;
                    r.Power = ProtoPower.Offline;
                    r.Valid = true;
                    return true;
                }
                if (resp[3] > 100) continue;
                r.Percent = resp[3];
                r.Power = ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }
            return false;
        }

        private static bool SsArctis7(HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 8) return false;
            var resp = new byte[Math.Max(s.InputLen, 32)];

            if (iface.Pid == 0x12AD)
            {
                var link = new byte[Math.Min(s.OutputLen, 31)];
                link[0] = 0x06;
                link[1] = 0x14;
                if (!WritePreferControl(s, link)) return false;

                bool linked = false;
                for (int i = 0; i < 4; i++)
                {
                    int n = s.ReadInput(resp, 140);
                    if (n < 3 || resp[0] != 0x06 || resp[1] != 0x14) continue;
                    linked = resp[2] == 0x03;
                    break;
                }
                if (!linked) return false;
            }

            var frame = new byte[Math.Min(s.OutputLen, 31)];
            frame[0] = 0x06;
            frame[1] = 0x18;
            if (!WritePreferControl(s, frame)) return false;

            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 150);
                if (n < 4 || resp[0] != 0x06 || resp[1] != 0x18) continue;
                if (resp[2] == 0) continue;
                r.Percent = ClampPercent(resp[2]);
                r.Power = ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }
            return false;
        }

        private static bool SsArctis9(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 8) return false;
            int rlen = Math.Min(s.OutputLen, 64);

            var frame = new byte[rlen];
            frame[1] = 0x20;
            if (!WritePreferControl(s, frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 64)];
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 150);
                if (n < 5) continue;
                var d = resp.AsSpan(0, n);
                if (d[0] == 0x00 && d[1] == 0xAA) d = d[2..];
                if (d.Length < 5 || d[0] != 0xAA || d[1] != 0x01) continue;

                int raw = Math.Clamp((int)d[3], 0x64, 0x9A);
                r.Percent = (raw - 0x64) * 100 / 0x36;
                r.Power = d[4] == 0x01
                    ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                    : ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }
            return false;
        }

        private static bool SsProWireless(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 31) return false;
            int rlen = Math.Min(s.OutputLen, 31);
            var resp = new byte[Math.Max(s.InputLen, 32)];

            var probe = new byte[rlen];
            probe[0] = 0x41;
            probe[1] = 0xAA;
            if (!WritePreferControl(s, probe)) return false;

            bool online = false;
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 140);
                if (n < 2 || resp[0] is not (0x02 or 0x04)) continue;
                online = resp[0] == 0x04;
                break;
            }
            if (!online) return false;

            var frame = new byte[rlen];
            frame[0] = 0x40;
            frame[1] = 0xAA;
            if (!WritePreferControl(s, frame)) return false;

            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 150);
                if (n < 2) continue;
                int step = n >= 2 && resp[0] == 0x00 && resp[1] <= 4 ? resp[1] : resp[0];
                if (step > 4) continue;
                r.Percent = step * 25;
                r.Estimated = true;
                r.Power = ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }
            return false;
        }

        private static bool SsApexPro(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || !s.CanRead) return false;
            var resp = new byte[Math.Max(s.InputLen, 64)];

            var probe = new byte[64];
            probe[1] = 0xBC;
            if (!WritePreferControl(s, probe)) return false;

            bool linked = false;
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 140);
                if (n < 3) continue;
                var d = resp.AsSpan(0, n);
                if (d[0] == 0x00 && d[1] == 0xBC) d = d[1..];
                if (d.Length < 2 || d[0] != 0xBC) continue;
                linked = d[1] == 0x01;
                break;
            }
            if (!linked) return false;

            var frame = new byte[64];
            frame[1] = 0xD2;
            if (!WritePreferControl(s, frame)) return false;

            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 150);
                if (n < 2) continue;
                if (ParseSsAerox(resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool SsGeneric(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64) return false;

            var frame = new byte[64];
            switch (row.Variant)
            {
                case ProtoVariant.SsNovaElite: frame[1] = 0xB0; frame[0] = 0x01; break;
                case ProtoVariant.SsNovaPro: frame[0] = 0x06; frame[1] = 0xB0; break;
                case ProtoVariant.SsRival3: frame[0] = 0x00; frame[1] = 0xAA; frame[2] = 0x01; break;
                case ProtoVariant.SsAerox: frame[1] = 0xD2; break;
                default: frame[1] = 0xB0; break;
            }

            if (!WritePreferControl(s, frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 64)];
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 150);
                if (n < 3) continue;
                if (ParseSteelSeries(row, resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool ParseSteelSeries(ProtoRow row, ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.SsAerox:
                case ProtoVariant.SsApexPro:
                    return ParseSsAerox(buf, ref r);

                case ProtoVariant.SsRival3:
                {
                    var d = buf;
                    if (d.Length >= 3 && d[0] == 0x00 && d[1] == 0xAA) d = d[2..];
                    if (d.Length >= 4 && d[0] == 0xAA)
                    {
                        if (d[1] > 100) return false;
                        r.Percent = d[1];
                        r.Power = d[3] != 0
                            ? (d[1] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                            : ProtoPower.Discharging;
                        r.Valid = true;
                        return true;
                    }
                    if (buf.Length == 3 && buf[0] <= 100)
                    {
                        r.Percent = buf[0];
                        r.Power = buf[2] != 0 ? ProtoPower.Charging : ProtoPower.Discharging;
                        r.Valid = true;
                        return true;
                    }
                    return false;
                }

                case ProtoVariant.SsNova7:
                {
                    var d = buf;
                    if (d.Length < 4 || d[0] != 0xB0) return false;
                    if (d[1] != 0x03 || d[3] == 0) return false;
                    int pct = d[2] <= 4 ? d[2] * 25 : ClampPercent(d[2]);
                    r.Percent = pct;
                    r.Estimated = d[2] <= 4;
                    r.Power = d[3] is 1 or 2
                        ? (pct >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.SsNova5:
                {
                    var d = buf;
                    if (d.Length < 5 || d[0] != 0xB0 || d[1] == 0x02 || d[3] > 100) return false;
                    r.Percent = d[3];
                    r.Power = d[4] == 1
                        ? (d[3] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.SsArctis7Plus:
                {
                    var d = buf;
                    if (d.Length < 4 || d[0] != 0xB0 || d[1] == 0x01 || d[2] > 4) return false;
                    r.Percent = d[2] * 25;
                    r.Estimated = true;
                    r.Power = d[3] == 1
                        ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.SsNovaPro:
                {
                    if (buf.Length < 16 || buf[0] != 0x06) return false;
                    if (buf[15] == 1 || buf[6] > 8) return false;
                    r.Percent = ClampPercent(RoundDiv((uint)buf[6] * 100, 8));
                    r.Estimated = true;
                    r.Power = buf[15] == 2
                        ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.SsNovaElite:
                {
                    if (buf.Length < 16 || buf[0] != 0x01 || buf[1] != 0xB0) return false;
                    if (buf[14] == 1 || buf[6] > 100) return false;
                    r.Percent = buf[6];
                    r.Power = buf[15] == 2
                        ? (buf[6] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.SsGamebuds:
                {
                    var d = buf;
                    if (d.Length < 7 || d[0] != 0xB0) return false;
                    int a = d[3] == 0x03 && d[5] <= 100 ? d[5] : -1;
                    int b = d[4] == 0x03 && d[6] <= 100 ? d[6] : -1;
                    int pct = a < 0 ? b : b < 0 ? a : Math.Min(a, b);
                    if (pct < 0)
                    {
                        r.Offline = true;
                        r.Power = ProtoPower.Offline;
                        r.Valid = true;
                        return true;
                    }
                    r.Percent = pct;
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.SsArctis1:
                    if (buf.Length < 4) return false;
                    r.Percent = ClampPercent(buf[3] > 100 ? 100 : buf[3]);
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.SsArctis7:
                    if (buf.Length < 4 || buf[0] != 0x06 || buf[1] != 0x18 || buf[2] == 0) return false;
                    r.Percent = ClampPercent(buf[2]);
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.SsArctis9:
                    return SsArctis9Frame(buf, ref r);

                case ProtoVariant.SsProWireless:
                {
                    int step = buf.Length >= 2 && buf[0] == 0x00 && buf[1] <= 4 ? buf[1] : buf[0];
                    if (step > 4) return false;
                    r.Percent = step * 25;
                    r.Estimated = true;
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                default:
                    return false;
            }
        }

        private static bool SsArctis9Frame(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var d = buf;
            if (d.Length >= 3 && d[0] == 0x00 && d[1] == 0xAA) d = d[2..];
            if (d.Length < 5 || d[0] != 0xAA || d[1] != 0x01) return false;
            int raw = Math.Clamp((int)d[3], 0x64, 0x9A);
            r.Percent = (raw - 0x64) * 100 / 0x36;
            r.Power = d[4] == 0x01
                ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseSsAerox(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var d = buf;
            if (d.Length >= 3 && d[0] == 0x00 && d[1] == 0xD2) d = d[2..];
            if (d.Length < 2 || d[0] != 0xD2) return false;

            int raw = d[1];
            int value = raw & 0x7F;
            int pct = value is >= 1 and <= 21 ? (value - 1) * 5 : value;
            if (pct < 0 || pct > 100) return false;

            r.Percent = pct;
            r.Estimated = value is >= 1 and <= 21;
            r.Power = (raw & 0x80) != 0
                ? (pct >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        // ══ HyperX ═════════════════════════════════════════════
        private static bool ProbeHyperX(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.HxKingston: return HxKingston(s, ref r);
                case ProtoVariant.HxFlight: return HxFlight(s, ref r);
                case ProtoVariant.HxAlphaWireless: return HxAlphaWireless(s, ref r);
                case ProtoVariant.HxCloud3s: return HxCloud3s(s, ref r);
                case ProtoVariant.HxAiroha: return HxAiroha(row, s, ref r);
                default: return HxGen(row, s, ref r);
            }
        }

        private static bool HxKingston(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 62);
            if (olen < 15 || !s.CanRead) return false;

            var frame = new byte[olen];
            ReadOnlySpan<byte> body = [0x06, 0x00, 0x02, 0x00, 0x9A, 0x00, 0x00, 0x68, 0x4A, 0x8E, 0x0A, 0x00, 0x00, 0x00, 0xBB];
            body.CopyTo(frame);
            frame[15] = 0x02;

            var resp = new byte[Math.Max(s.InputLen, 62)];
            if (!s.WriteInterrupt(frame)) return false;
            Thread.Sleep(100);

            int pct = -1;
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 200);
                if (n < 8) continue;
                if (resp[0] != 0x0B || resp[2] != 0xBB) continue;
                if (resp[3] == 0x02 && resp[7] <= 100) { pct = resp[7]; break; }
            }
            if (pct < 0) return false;

            r.Percent = pct;
            r.Power = ProtoPower.Discharging;
            r.Valid = true;

            frame[15] = 0x03;
            if (!s.WriteInterrupt(frame)) return true;
            Thread.Sleep(100);
            int n2 = s.ReadInput(resp, 200);
            if (n2 >= 8 && resp[0] == 0x0B && resp[2] == 0xBB && resp[3] == 0x03 && resp[4] <= 2)
            {
                r.Power = resp[4] == 2 ? ProtoPower.Full
                        : resp[4] == 1 ? ProtoPower.Charging
                        : ProtoPower.Discharging;
            }
            return true;
        }

        private static bool HxFlight(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 20);
            if (olen < 3) return false;

            var frame = new byte[olen];
            frame[0] = 0x21;
            frame[1] = 0xFF;
            frame[2] = 0x05;
            if (!s.WriteInterrupt(frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 20)];
            for (int i = 0; i < 5; i++)
            {
                int n = s.ReadInput(resp, 700);
                if (n < 15) continue;
                if (ParseHxFlight(resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool ParseHxFlight(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            if (buf.Length is not (15 or 20) || buf[0] != 0x21) return false;

            int mv = buf[3] << 8 | buf[4];
            r.VoltageMv = mv;
            if (mv == 0 || mv > 4700) return false;

            int pct;
            if (mv >= 4116) { r.Percent = 100; r.Power = ProtoPower.Full; r.Valid = true; return true; }
            if (mv >= 4096) { r.Percent = 100; r.Power = ProtoPower.Full; r.Valid = true; return true; }

            if (buf[3] == 0x0F)
            {
                ReadOnlySpan<int> raw = [20, 50, 70, 100, 120, 130];
                ReadOnlySpan<int> pcts = [70, 75, 80, 85, 90, 95];
                pct = Lookup(buf[4], raw, pcts, 100);
            }
            else if (buf[3] == 0x0E)
            {
                ReadOnlySpan<int> raw = [90, 120, 149, 160, 170, 180, 190, 200, 210, 220, 240];
                ReadOnlySpan<int> pcts = [10, 15, 20, 25, 30, 35, 40, 45, 50, 55, 60];
                pct = Lookup(buf[4], raw, pcts, 65);
            }
            else
            {
                ReadOnlySpan<int> mvs = [3300, 3648, 3700, 3750, 3800, 3850, 3900, 3940, 3975];
                ReadOnlySpan<int> pcts = [0, 5, 15, 30, 50, 70, 85, 95, 100];
                pct = Interpolate(mv, mvs, pcts);
            }

            r.Percent = ClampPercent(pct);
            r.Estimated = true;
            r.Power = ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool HxAlphaWireless(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 31);
            if (olen < 3) return false;

            var frame = new byte[olen];
            frame[0] = 0x21;
            frame[1] = 0xBB;
            frame[2] = 0x0B;
            if (!WritePreferControl(s, frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 31)];
            int pct = -1;
            for (int i = 0; i < 5; i++)
            {
                int n = s.ReadInput(resp, 200);
                if (n < 4 || resp[0] != 0x21 || resp[1] != 0xBB) continue;
                if (resp[2] == 0x0B && resp[3] <= 100) { pct = resp[3]; break; }
            }
            if (pct < 0) return false;

            r.Percent = pct;
            r.Power = ProtoPower.Discharging;
            r.Valid = true;

            frame[2] = 0x0C;
            if (!WritePreferControl(s, frame)) return true;
            int len2 = s.ReadInput(resp, 200);
            if (len2 >= 4 && resp[0] == 0x21 && resp[1] == 0xBB && resp[2] == 0x0C && resp[3] <= 1)
            {
                r.Power = resp[3] == 1
                    ? (pct >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                    : ProtoPower.Discharging;
            }
            return true;
        }

        private static bool HxCloud3s(DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 64);
            if (olen < 6) return false;

            var frame = new byte[olen];
            ReadOnlySpan<byte> head = [0x0C, 0x02, 0x03, 0x01, 0x00, 0x06];
            head.CopyTo(frame);
            if (!WritePreferControl(s, frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 64)];
            int pct = -1;
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 150);
                if (n < 7 || resp[0] != 0x0C || resp[6] == 0xFF) continue;
                if (resp[5] == 0x06 && resp[6] <= 100) { pct = resp[6]; break; }
            }
            if (pct < 0) return false;

            r.Percent = pct;
            r.Power = ProtoPower.Discharging;
            r.Valid = true;

            frame[5] = 0x48;
            if (!WritePreferControl(s, frame)) return true;
            int len2 = s.ReadInput(resp, 150);
            if (len2 >= 7 && resp[0] == 0x0C && resp[5] == 0x48 && resp[6] != 0xFF)
            {
                r.Power = resp[6] is 1 or 2
                    ? (pct >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                    : ProtoPower.Discharging;
            }
            return true;
        }

        private static bool HxAiroha(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 64);
            if (olen < 7 || !s.CanRead) return false;
            int off = olen >= 65 ? 1 : 0;

            var resp = new byte[Math.Max(s.InputLen, 64)];

            foreach (ReadOnlySpan<byte> body in new[]
                     {
                         new byte[] { 0x05, 0x5A, 0x03, 0x00, 0xD6, 0x0C, 0x00 },
                         new byte[] { 0x05, 0x5A, 0x02, 0x00, 0xCF, 0x30 }
                     })
            {
                var frame = new byte[olen];
                body.CopyTo(frame.AsSpan(off));

                if (!s.WriteInterrupt(frame)) continue;

                for (int i = 0; i < 4; i++)
                {
                    int n = s.ReadInput(resp, 200);
                    if (n < 9) continue;
                    if (ParseHxAiroha(resp.AsSpan(0, n), ref r)) return true;
                }
            }
            return false;
        }

        private static bool ParseHxAiroha(ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            var d = buf;
            if (d.Length >= 2 && d[0] != 0x05 && d[1] == 0x05) d = d[1..];
            if (d.Length < 9 || d[0] != 0x05 || d[6] != 0x00) return false;

            int race = d[4] | d[5] << 8;
            if (d[1] == 0x5B && race == 0x30CF)
            {
                if (d[8] > 100) return false;
                r.Percent = d[8];
                r.Power = d[7] != 0
                    ? (d[8] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                    : ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }
            if (d[1] == 0x5D && race == 0x0CD6)
            {
                if (d[8] > 100) return false;
                r.Percent = d[8];
                r.Power = ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }
            return false;
        }

        private static bool HxGen(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            int olen = Math.Min(s.OutputLen, 64);
            if (olen < 4) return false;

            var frame = new byte[olen];
            switch (row.Variant)
            {
                case ProtoVariant.HxGen1: frame[0] = 0x06; frame[1] = 0xFF; frame[2] = 0xBB; frame[3] = 0x02; break;
                case ProtoVariant.HxGen2: frame[0] = 0x66; frame[1] = 0x89; break;
                default: frame[0] = 0x50; frame[1] = 0x02; break;
            }

            if (!WritePreferControl(s, frame)) return false;

            var resp = new byte[Math.Max(s.InputLen, 64)];
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 120);
                if (n < 4) continue;
                if (ParseHyperX(row, resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool ParseHyperX(ProtoRow row, ReadOnlySpan<byte> buf, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.HxKingston:
                    if (buf.Length < 8 || buf[0] != 0x0B || buf[2] != 0xBB) return false;
                    if (buf[3] == 0x02 && buf[7] <= 100)
                    {
                        r.Percent = buf[7];
                        r.Power = ProtoPower.Discharging;
                        r.Valid = true;
                        return true;
                    }
                    if (buf[3] == 0x03 && buf[4] <= 2)
                    {
                        r.Power = buf[4] == 2 ? ProtoPower.Full
                                : buf[4] == 1 ? ProtoPower.Charging
                                : ProtoPower.Discharging;
                        r.Asleep = true;
                        r.Valid = true;
                        return true;
                    }
                    return false;

                case ProtoVariant.HxFlight:
                    return ParseHxFlight(buf, ref r);

                case ProtoVariant.HxAlphaWireless:
                    if (buf.Length < 4 || buf[0] != 0x21 || buf[1] != 0xBB) return false;
                    if (buf[2] == 0x0B && buf[3] <= 100)
                    {
                        r.Percent = buf[3];
                        r.Power = ProtoPower.Discharging;
                        r.Valid = true;
                        return true;
                    }
                    if (buf[2] == 0x0C && buf[3] <= 1)
                    {
                        r.Power = buf[3] == 1 ? ProtoPower.Charging : ProtoPower.Discharging;
                        r.Asleep = true;
                        r.Valid = true;
                        return true;
                    }
                    return false;

                case ProtoVariant.HxCloud3s:
                    if (buf.Length < 7 || buf[0] != 0x0C || buf[6] == 0xFF) return false;
                    if (buf[5] == 0x06 && buf[6] <= 100)
                    {
                        r.Percent = buf[6];
                        r.Power = ProtoPower.Discharging;
                        r.Valid = true;
                        return true;
                    }
                    if (buf[5] == 0x48)
                    {
                        r.Power = buf[6] is 1 or 2 ? ProtoPower.Charging : ProtoPower.Discharging;
                        r.Asleep = true;
                        r.Valid = true;
                        return true;
                    }
                    return false;

                case ProtoVariant.HxAiroha:
                    return ParseHxAiroha(buf, ref r);

                case ProtoVariant.HxGen1:
                    if (buf.Length < 8 || buf[0] != 0x06 || buf[1] != 0xFF || buf[2] != 0xBB) return false;
                    if (buf[3] == 0x02 && buf[7] <= 100)
                    {
                        r.Percent = buf[7];
                        r.VoltageMv = buf[5] | buf[6] << 8;
                        r.Power = ProtoPower.Discharging;
                        r.Valid = true;
                        return true;
                    }
                    if (buf[3] == 0x03)
                    {
                        r.Power = buf[4] is 1 or 2 ? ProtoPower.Charging : ProtoPower.Discharging;
                        r.Asleep = true;
                        r.Valid = true;
                        return true;
                    }
                    return false;

                case ProtoVariant.HxGen2:
                    if (buf.Length < 5 || buf[0] != 0x66 || buf[1] != 0x89) return false;
                    if ((buf[2] == 0 && buf[3] == 0) || buf[4] > 100) return false;
                    r.Percent = buf[4];
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                default:   // GEN3_HASTE2 / ALPHA2
                    if (buf.Length < 4 || buf[0] != 0x51 || buf[1] != 0x02) return false;
                    if (buf[2] > 100) return false;
                    r.Percent = buf[2];
                    if (row.Variant == ProtoVariant.HxAlpha2)
                    {
                        r.Power = buf.Length >= 7 && (buf[6] & 0x80) != 0
                            ? (buf[2] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                            : ProtoPower.Discharging;
                    }
                    else
                    {
                        r.Power = buf[3] == 2 ? ProtoPower.Full
                                : buf[3] == 1 ? ProtoPower.Charging
                                : ProtoPower.Discharging;
                        if (buf.Length >= 8) r.VoltageMv = buf[6] | buf[7] << 8;
                    }
                    r.Valid = true;
                    return true;
            }
        }

        // ── 通用查表 ─────────────────────────────────────────
        private static int Lookup(int key, ReadOnlySpan<int> keys, ReadOnlySpan<int> values, int fallback)
        {
            for (int i = 0; i < keys.Length && i < values.Length; i++)
                if (keys[i] == key) return values[i];
            return fallback;
        }

        private static int Interpolate(int value, ReadOnlySpan<int> xs, ReadOnlySpan<int> ys)
        {
            if (xs.Length == 0 || ys.Length != xs.Length) return 0;
            if (value <= xs[0]) return ys[0];
            if (value >= xs[^1]) return ys[^1];

            for (int i = 1; i < xs.Length; i++)
            {
                if (value > xs[i]) continue;
                int span = Math.Max(1, xs[i] - xs[i - 1]);
                float frac = (value - xs[i - 1]) / (float)span;
                return (int)MathF.Round(ys[i - 1] + frac * (ys[i] - ys[i - 1]));
            }
            return ys[^1];
        }
    }
}
