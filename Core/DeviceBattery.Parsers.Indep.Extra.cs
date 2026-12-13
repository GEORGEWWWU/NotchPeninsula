using System;
using System.Text;
using System.Threading;
using static NotchPeninsula.DeviceBattery;

namespace NotchPeninsula
{
    /// <summary>
    /// 独立厂商族的第二批：有协议行、但请求/解析格式更碎的那些。
    ///
    /// <para>这一批的共同点是「一帧报文里塞着状态机」：同一条 watchdog 帧既可能是电量、
    /// 也可能是链路/充电标志，甚至同一家的两种型号要用两套偏移。所以这里不做通用抽象，
    /// 每家的请求节奏和字节规则各写一份，条件写窄——宁可这轮不报，也不要把 DPI 当电量。</para>
    /// </summary>
    internal static partial class FamilyProbe
    {
        private static int s_jabraSeq = 0x20;
        private static int s_deluxSeq = 1;

        private static bool ProbeIndepExtra(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.IndepMchoseHid4d:
                    return ProbeMchoseHid4d(row, s, ref r);
                case ProtoVariant.IndepMchoseM7:
                    return ProbeMchoseM7(row, s, ref r);
                case ProtoVariant.IndepEposH3pro:
                    return ProbeEposH3pro(row, s, ref r);
                case ProtoVariant.IndepFlydigiV1:
                    return ProbeFlydigiV1(row, s, ref r);
                case ProtoVariant.IndepFinalmouseUlx:
                    return ProbeFinalmouse(row, s, ref r);
                case ProtoVariant.IndepJabraGnp:
                    return ProbeJabra(row, s, ref r);
                case ProtoVariant.IndepTurtlebeachGsi:
                    return ProbeTurtlebeach(row, s, ref r);
                case ProtoVariant.IndepNvidiaShield:
                    return ProbeNvidiaShield(row, s, ref r);
                case ProtoVariant.IndepMoondropGm01:
                    return ProbeMoondrop(row, s, ref r);
                case ProtoVariant.IndepGamesirC2:
                    return ProbeGamesirC2(row, iface, s, ref r);
                case ProtoVariant.IndepGamesirN2l:
                    return ProbeGamesirN2l(row, s, ref r);
                case ProtoVariant.IndepGamesirSn:
                    return ProbeGamesirSn(row, s, ref r);
                case ProtoVariant.IndepMsiVersa:
                    return ProbeMsiVersa(row, s, ref r);
                case ProtoVariant.IndepCmMm712:
                    return ProbeCmMm712(row, s, ref r);
                case ProtoVariant.IndepDeluxM800:
                    return ProbeDeluxM800(row, s, ref r);
                case ProtoVariant.IndepElecomR3:
                    return ProbeElecom(row, s, ref r);
                case ProtoVariant.IndepZebronicsF6:
                    return ProbeZebronics(row, s, ref r);
                case ProtoVariant.IndepCrocirisX7:
                    return ProbeCrociris(row, s, ref r);
                case ProtoVariant.IndepDarkrimShadow:
                    return ProbeDarkrim(row, s, ref r);
                case ProtoVariant.IndepNinjutsoV3:
                    return ProbeNinjutso(row, s, ref r);
                case ProtoVariant.IndepRedragonM690:
                    return ProbeRedragon(row, s, ref r);
                case ProtoVariant.IndepJblFeature:
                    return ProbeJbl(row, s, ref r);
                case ProtoVariant.IndepIkfLinkcodec:
                    return ProbeIkfLinkcodec(row, s, ref r);
                case ProtoVariant.IndepVgnZhou:
                    return ProbeVgnZhou(row, s, ref r);
                case ProtoVariant.IndepVgnSirenV2:
                    return ProbeVgnSiren(row, s, ref r);
                case ProtoVariant.IndepVgnKing:
                    return ProbeVgnKing(row, s, ref r);
                case ProtoVariant.IndepVgnLdms:
                    return ProbeVgnLdms(row, s, ref r);
                case ProtoVariant.IndepAulaSc580:
                    return ProbeAulaSc580(row, s, ref r);
                case ProtoVariant.IndepAulaX5Ultra:
                    return ProbeAulaX5(row, s, ref r);
                case ProtoVariant.IndepHpE1lv:
                    return ProbeHpE1lv(row, s, ref r);
                case ProtoVariant.IndepInphicM9:
                    return ProbeInphicM9(row, s, ref r);
                case ProtoVariant.IndepInphicBykc:
                    return ProbeInphicBykc(row, s, ref r);
                case ProtoVariant.IndepEweadnS9:
                    return ProbeEweadnS9(row, s, ref r);
                case ProtoVariant.IndepEweadnYdx:
                    return ProbeEweadnYdx(row, s, ref r);
                case ProtoVariant.IndepCherryMw5500:
                    return ProbeCherry(row, s, ref r);
                case ProtoVariant.IndepRogPelta:
                    return ProbeRogPelta(row, s, ref r);
                case ProtoVariant.IndepRawmJson:
                    return ProbeRawm(row, s, ref r);
                default:
                    return false;
            }
        }

        /// <summary>
        /// 第二批的纯解析入口。参数里的 <paramref name="row"/> 只为取 VID/PID（有几家
        /// 同一帧在两支产品上偏移不同），不做任何 I/O。
        /// </summary>
        private static bool ParseIndepExtra(ProtoRow row, ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.IndepMchoseHid4d:
                    return ParseMchoseHid4dInfo(row, f, ref r) || ParseMchoseHid4dBatt(f, ref r);
                case ProtoVariant.IndepMchoseM7:
                    return ParseMchoseM7(f, ref r);
                case ProtoVariant.IndepEposH3pro:
                    return ParseEposH3pro(row, f, ref r);
                case ProtoVariant.IndepFlydigiV1:
                    return ParseFlydigiV1(f, ref r);
                case ProtoVariant.IndepFinalmouseUlx:
                case ProtoVariant.IndepJabraGnp:
                case ProtoVariant.IndepTurtlebeachGsi:
                case ProtoVariant.IndepMoondropGm01:
                case ProtoVariant.IndepAulaX5Ultra:
                case ProtoVariant.IndepGamesirN2l:
                case ProtoVariant.IndepRogPelta:
                case ProtoVariant.IndepNinjutsoV3:
                case ProtoVariant.IndepRedragonM690:
                case ProtoVariant.IndepJblFeature:
                case ProtoVariant.IndepInphicM9:
                case ProtoVariant.IndepHpE1lv:
                case ProtoVariant.IndepEweadnS9:
                    // 这些变体的应答必须知道「上一条请求是什么」才能解释，
                    // 只能由各自的请求流程内部处理，被动帧无法单独判定。
                    return false;
                case ProtoVariant.IndepNvidiaShield:
                    return ParseNvidiaShield(f, 0x07, ref r) || ParseNvidiaShield(f, 0x3A, ref r);
                case ProtoVariant.IndepGamesirC2:
                    return ParseGamesirC2(row, f, ref r);
                case ProtoVariant.IndepGamesirSn:
                    return ParseGamesirSn(f, ref r);
                case ProtoVariant.IndepMsiVersa:
                    return ParseMsiVersa(row, f, ref r);
                case ProtoVariant.IndepCmMm712:
                    return ParseCmMm712(f, ref r);
                case ProtoVariant.IndepDeluxM800:
                    return ParseDeluxM800(f, ref r);
                case ProtoVariant.IndepElecomR3:
                    return f.Length >= 2 && f[0] == 0x03 && f[1] is >= 1 and <= 100
                        ? SetPercent(f[1], ProtoPower.Discharging, ref r)
                        : false;
                case ProtoVariant.IndepZebronicsF6:
                    return f.Length >= 6 && f[0] == 0x06 && f[5] is >= 1 and <= 100
                        ? SetPercent(f[5], ProtoPower.Discharging, ref r)
                        : false;
                case ProtoVariant.IndepCrocirisX7:
                    return ParseCrociris(f, ref r);
                case ProtoVariant.IndepDarkrimShadow:
                    return ParseDarkrim(f, ref r);
                case ProtoVariant.IndepIkfLinkcodec:
                    return ParseIkfLinkcodec(f, ref r);
                case ProtoVariant.IndepVgnZhou:
                    return ParseVgnZhou(f, ref r);
                case ProtoVariant.IndepVgnSirenV2:
                    return ParseVgnSiren(row, f, ref r);
                case ProtoVariant.IndepVgnKing:
                    return ParseVgnKing(f, ref r);
                case ProtoVariant.IndepVgnLdms:
                    return ParseVgnLdms(f, ref r);
                case ProtoVariant.IndepAulaSc580:
                    return ParseAulaSc580(f, ref r);
                case ProtoVariant.IndepInphicBykc:
                    return ParseInphicBykc(f, ref r);
                case ProtoVariant.IndepCherryMw5500:
                    return ParseCherryMw5500(f, ref r);
                case ProtoVariant.IndepRawmJson:
                    return ParseRawm(f, ref r);
                default:
                    return false;
            }
        }

        // ── 小工具 ─────────────────────────────────────────────

        private static bool SetPercent(int percent, ProtoPower power, ref ProtoReading r)
        {
            r.Percent = ClampPercent(percent);
            r.Power = power;
            r.Valid = true;
            return true;
        }

        /// <summary>电量 + 充电标志的通用映射：0/1/2 三态，超出范围视为无意义。</summary>
        private static bool SetPercentWithCharge(int percent, int charge, ref ProtoReading r)
        {
            r.Percent = ClampPercent(percent);
            r.Power = charge switch
            {
                1 => r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                2 => ProtoPower.Full,
                _ => ProtoPower.Discharging
            };
            r.Valid = true;
            return true;
        }

        private static byte[] NewResp(DeviceBattery.HidSession s) => new byte[Math.Max(s.InputLen, 512)];

        private static byte[] NewFeatureBuf(DeviceBattery.HidSession s) => new byte[Math.Max(s.FeatureLen, 128)];

        // ── MCHOSE HID4D（4D 01 01 xx … + XOR 校验）────────────

        /// <summary>
        /// 4D 01 01 00 00 09 00 00 xx 帧。应答里电量藏在「VID 两字节」之后的第 11/12 字节，
        /// 没有 VID 时退化成找 00 09 标记再跳 4 字节——CZ 键盘的专用电量帧就是后者。
        /// </summary>
        private static bool ParseMchoseHid4dInfo(ProtoRow row, ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 14) return false;
            if (f[0] == 0xFF || (f[0] == 0x4D && f[1] == 0xFF)) return false;

            int p = -1;
            if (row.Vid != 0)
            {
                byte lo = (byte)(row.Vid & 0xFF), hi = (byte)(row.Vid >> 8);
                for (int i = 0; i + 13 <= f.Length; i++)
                {
                    if (f[i] != lo || f[i + 1] != hi) continue;
                    p = i;
                    break;
                }
            }
            if (p < 0)
            {
                for (int i = 0; i + 17 <= f.Length; i++)
                {
                    if (f[i] != 0x00 || f[i + 1] != 0x09) continue;
                    p = i + 4;
                    break;
                }
            }
            if (p < 0 || p + 13 > f.Length) return false;

            int level = f[p + 12];
            if (level is 0 or > 100) return false;
            return SetPercentWithCharge(level, f[p + 11], ref r);
        }

        /// <summary>CZ 键盘的 04 09 专用电量帧：00 04 09 00 [充电] [电量]。</summary>
        private static bool ParseMchoseHid4dBatt(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 8) return false;
            if (f[0] == 0xFF || (f[0] == 0x4D && f[1] == 0xFF)) return false;

            int p = -1;
            for (int i = 0; i + 6 <= f.Length; i++)
            {
                if (f[i] != 0x04 || f[i + 1] != 0x09) continue;
                p = i + 4;
                break;
            }
            if (p < 0 || p + 2 > f.Length) return false;

            int level = f[p + 1];
            if (level is 0 or > 100) return false;
            return SetPercentWithCharge(level, f[p], ref r);
        }

        private static bool ProbeMchoseHid4d(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 61 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 64);

            ReadOnlySpan<ushort> cmds = [0x0900, 0x0904];
            ReadOnlySpan<int> tries = [5, 3];
            ReadOnlySpan<int> reads = [3, 2];

            var resp = NewResp(s);
            for (int ci = 0; ci < cmds.Length; ci++)
            {
                for (int a = 0; a < tries[ci]; a++)
                {
                    var f = new byte[olen];
                    f[0] = 0x4D; f[1] = 0x01; f[2] = 0x01;
                    f[4] = (byte)(cmds[ci] & 0xFF);
                    f[5] = (byte)(cmds[ci] >> 8);
                    f[8] = CrcXor(f, 2, 7);
                    if (!s.WriteInterrupt(f)) break;

                    bool busy = false;
                    for (int i = 0; i < reads[ci]; i++)
                    {
                        int n = s.ReadInput(resp, 220);
                        if (n <= 0) break;
                        if (resp[0] == 0xFF || (n >= 2 && resp[0] == 0x4D && resp[1] == 0xFF))
                        {
                            busy = true;
                            break;
                        }

                        var span = resp.AsSpan(0, n);
                        bool hit = ci == 0 ? ParseMchoseHid4dInfo(row, span, ref r) : ParseMchoseHid4dBatt(span, ref r);
                        if (hit) return true;
                    }
                    if (busy) Thread.Sleep(30);
                }
            }
            return false;
        }

        // ── MCHOSE M7（F2 私有 Feature，整帧取反）────────────────

        private static bool ParseMchoseM7(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 13) return false;

            const byte expected = 0x06;
            byte inv = (byte)(expected ^ 0xFF);
            int baseIdx;
            if ((f[0] == 0x11 || f[0] == 0x12) && f[1] == inv) baseIdx = 2;
            else if (f[0] == inv) baseIdx = 1;
            else return false;

            if (baseIdx + 11 > f.Length) return false;

            int dlen = Math.Min(f.Length - baseIdx, 62);
            Span<byte> dec = stackalloc byte[62];
            bool allZero = true;
            for (int i = 0; i < dlen; i++)
            {
                dec[i] = (byte)(f[baseIdx + i] ^ 0xFF);
                if (dec[i] != 0) allZero = false;
            }
            if (allZero)
            {
                r.Asleep = true;
                r.Power = ProtoPower.Sleeping;
                return true;
            }

            int level = dec[9];
            if (level is 0 or > 100)
            {
                if (dlen < 13 || dec[12] is 0 or > 100) return false;
                level = dec[12];
            }
            if (!SetPercentWithCharge(level, dec[10], ref r)) return false;
            if (dec[8] == 0x00 && dec[10] != 0) r.Conn = ProtoConn.Wired;
            return true;
        }

        private static bool ProbeMchoseM7(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 20) return false;

            bool mpanda = row.Vid == 0x5253 && row.Pid == 0x1140;
            int attempts = mpanda ? 5 : 4;
            int flen = s.FeatureLen <= 21 ? s.FeatureLen : 21;

            var f = new byte[flen];
            Array.Fill(f, (byte)0xFF);
            f[0] = 0x11;
            f[1] = 0x06 ^ 0xFF;

            var resp = NewFeatureBuf(s);
            for (int a = 0; a < attempts; a++)
            {
                if (mpanda && a > 0) Thread.Sleep(40);
                if (!s.SetFeature(f)) break;
                Thread.Sleep(35);
                if (!s.GetFeature(0x11, resp)) continue;
                int n = s.FeatureLen;
                if (n < 13) continue;
                if (ParseMchoseM7(resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        // ── EPOS H3PRO（107 字节控制写，CRC8/0x07）──────────────

        private static byte Crc8Epos(ReadOnlySpan<byte> data)
        {
            byte crc = 0xFF;
            foreach (byte b in data)
            {
                crc ^= b;
                for (int i = 0; i < 8; i++)
                    crc = (crc & 0x80) != 0 ? (byte)((crc << 1) ^ 0x07) : (byte)(crc << 1);
            }
            return crc;
        }

        private static bool ParseEposH3pro(ProtoRow row, ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 19) return false;
            if (f[0] != 0x01 || f[1] != 0xEB || f[2] != 0xFE) return false;
            if (f[5] != 0x04 || f[6] != 0x00) return false;

            bool wired = row.Has(ProtoFlags.Wired);
            int target = f[7] | (f[8] << 8);
            // 无线下行时 target==1 表示「发射器在、耳机没连上」
            if (!wired && target == 0x0001)
            {
                r.Offline = true;
                r.Power = ProtoPower.Offline;
                return true;
            }
            if (target != (wired ? 0x0000 : 0x0004)) return false;

            int plen = f[9] | (f[10] << 8);
            if (plen < 6) return false;
            if (f[13] != 0x12 || f[14] != 0x00 || f[15] != 0x03 || f[16] != 0x00) return false;
            if (f[17] > 100) return false;

            r.Percent = f[17];
            r.Power = ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ProbeEposH3pro(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 107 || !s.CanRead) return false;

            bool wired = row.Has(ProtoFlags.Wired);
            var f = new byte[107];
            f[0] = 0x01; f[1] = 0xEB; f[2] = 0xFE;
            f[3] = 0x01; f[4] = 0x00;
            f[5] = 0x04; f[6] = 0x00;
            f[7] = wired ? (byte)0x01 : (byte)0x05;
            f[8] = 0x00;
            f[9] = 0x04; f[10] = 0x00;
            f[11] = Crc8Epos(f.AsSpan(13, 4));
            f[12] = 0x00;
            f[13] = 0x12; f[14] = 0x00;
            f[15] = 0x03; f[16] = 0x00;

            // 这条 107 字节的报文两条写通道都有人认：先控制写，失败再中断写
            if (!s.WriteControl(f) && !s.WriteInterrupt(f)) return false;

            var resp = NewResp(s);
            for (int i = 0; i < 6; i++)
            {
                int n = s.ReadInput(resp, 200);
                if (n < 19) continue;
                if (ParseEposH3pro(row, resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        // ── 飞智 V1（05 EC，250ms 窗口内轮询）───────────────────

        private static bool ParseFlydigiV1(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 16) return false;
            if (f[15] != 0xEC || f[3] == 0) return false;

            int raw = f[11];
            // Direwolf 一代在这一字节回 0x00：V1 信息帧根本没有电量字段，
            // 不能把它当成「0%」直接显示成红电池。
            bool direwolf = f[3] == 0x19 && f[12] == 2;
            int state = (raw >> 4) & 0x0F;
            int step = raw & 0x0F;

            int percent;
            if (direwolf && raw == 0)
            {
                if (f[0] != 0x04 || f[1] != 0xFF || f[2] != 0xF0 || f[13] > 1) return false;
                percent = -1;
                r.Power = ProtoPower.Unknown;
            }
            else if (state <= 2 && step <= 5)
            {
                // 高半字节：0=放电 1=充电 2=充满；低半字节 0..5 表示 20% 一档
                percent = state == 2 ? 100 : step * 20;
                if (state == 1 && step == 0) percent = -1;
                r.Power = state switch
                {
                    2 => ProtoPower.Full,
                    1 => ProtoPower.Charging,
                    _ => ProtoPower.Discharging
                };
            }
            else if (raw is >= 98 and <= 114)
            {
                // 部分固件直接给 98..114 的「毫伏档位」编码
                percent = (raw - 98) * 100 / 16;
                r.Power = ProtoPower.Discharging;
            }
            else return false;

            if (percent >= 0) r.Percent = ClampPercent(percent);
            r.Estimated = percent >= 0;
            r.Conn = ((direwolf || f[12] == 0) && f[13] == 1) ? ProtoConn.Wired : ProtoConn.Dongle24G;
            r.Valid = true;
            return true;
        }

        private static bool ProbeFlydigiV1(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 12 || s.OutputLen > 64) return false;
            if (s.InputLen < 16 || !s.CanRead) return false;

            int olen = s.OutputLen;
            var f = new byte[olen];
            f[0] = 0x05; f[1] = 0xEC;

            var resp = NewResp(s);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (!s.WriteInterrupt(f)) continue;

                long deadline = Environment.TickCount64 + 250;
                for (int i = 0; i < 64 && Environment.TickCount64 < deadline; i++)
                {
                    int n = s.ReadInput(resp, 30);
                    if (n <= 0) break;
                    if (ParseFlydigiV1(resp.AsSpan(0, n), ref r)) return true;
                }
            }
            return false;
        }

        // ── Finalmouse ULX（04 02 8x 00 三段式）─────────────────

        /// <summary>返回 0=不匹配 / 1=拿到读数 / 2=「链路在，接着问下一条」。</summary>
        private static int ParseFinalmouse(ReadOnlySpan<byte> f, int cmd, ref ProtoReading r)
        {
            if (f.Length < 4 || f[0] != 0x05) return 0;
            int plen = f[3];
            if (f.Length < 4 + plen) return 0;
            if ((f[2] & 0x7F) != cmd) return 0;

            var p = f[4..];
            if (cmd == 36)
            {
                if (plen < 1) return 0;
                // 0x00 = 接收器在、鼠标睡了
                if (p[0] == 0)
                {
                    r.Asleep = true;
                    r.Power = ProtoPower.Sleeping;
                    return 1;
                }
                return 2;
            }
            if (cmd == 38 && plen >= 3 && p[0] <= 100)
            {
                r.Percent = p[0];
                int mv = p[1] | (p[2] << 8);
                if (mv is >= 2500 and <= 5000) r.VoltageMv = mv;
                r.Power = ProtoPower.Discharging;
                r.Valid = true;
                return 1;
            }
            if (cmd == 5 && plen >= 2)
            {
                int mv = p[0] | (p[1] << 8);
                if (mv == 0 || mv == 0xFFFF) return 0;

                ReadOnlySpan<int> knots = [3000, 3620, 3660, 3740, 3880, 4170, 4380];
                ReadOnlySpan<int> percents = [0, 5, 10, 25, 50, 75, 100];
                int pct = 100;
                if (mv <= knots[0]) pct = 0;
                else if (mv < knots[6])
                {
                    for (int i = 0; i < 6; i++)
                    {
                        if (mv > knots[i + 1]) continue;
                        uint num = (uint)((percents[i + 1] - percents[i]) * (mv - knots[i]));
                        pct = percents[i] + RoundDiv(num, (uint)(knots[i + 1] - knots[i]));
                        break;
                    }
                }

                r.Percent = ClampPercent(pct);
                r.VoltageMv = mv;
                r.Estimated = true;
                r.Power = ProtoPower.Discharging;
                r.Valid = true;
                return 1;
            }
            if (cmd == 37 && plen >= 1)
            {
                if (p[0] == 1) r.Power = ProtoPower.Charging;
                return 1;
            }
            return 0;
        }

        private static int FinalmouseQuery(DeviceBattery.HidSession s, int olen, int cmd, int tries, int timeoutMs, ref ProtoReading r)
        {
            var f = new byte[olen];
            f[0] = 0x04; f[1] = 0x02; f[2] = (byte)(0x80 | cmd);
            if (!s.WriteInterrupt(f)) return 0;

            var resp = NewResp(s);
            for (int i = 0; i < tries; i++)
            {
                int n = s.ReadInput(resp, timeoutMs);
                if (n <= 0) break;
                int pr = ParseFinalmouse(resp.AsSpan(0, n), cmd, ref r);
                if (pr != 0) return pr;
            }
            return 0;
        }

        private static bool ProbeFinalmouse(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 64);

            int first = FinalmouseQuery(s, olen, 36, 6, 60, ref r);
            bool ok = first == 1;
            if (!ok)
            {
                // 36 号回「链路在」时没有电量，换 38（百分比+毫伏）和 5（纯毫伏）再问
                ReadOnlySpan<int> cmds = [38, 5];
                foreach (int cmd in cmds)
                {
                    if (FinalmouseQuery(s, olen, cmd, 8, 65, ref r) != 1) continue;
                    ok = true;
                    break;
                }
            }
            // 拿到电量后再补一条 37 号问充电状态，失败不影响电量
            if (ok && r.Valid) FinalmouseQuery(s, olen, 37, 6, 60, ref r);
            return ok;
        }

        // ── Jabra GNP（05 04 00 seq 46 svc cmd）─────────────────

        private static bool ParseJabra(ReadOnlySpan<byte> f, int seq, int cls, int op, out bool nak, ref ProtoReading r)
        {
            nak = false;
            if (f.Length < 6) return false;
            if (f[0] != 0x05 || f[1] != 0x00 || f[2] != 0x04 || f[3] != seq) return false;
            if ((f[4] & 0xC0) != 0xC0) return false;
            if (f[5] == 0xFE)
            {
                nak = true;
                return false;
            }
            if (f.Length < 7 || f[5] != cls || f[6] != op) return false;

            int flen = f[4] & 0x3F;
            if (flen < 6 || flen + 1 > f.Length) return false;

            int plen = flen - 6;
            var p = f[7..];
            // 0x12/0x02 是电量档：[充电标志, 百分比]
            if (cls != 0x12 || op != 0x02) return false;
            if (plen < 2 || p[1] > 100) return false;

            r.Percent = p[1];
            r.Power = (p[0] & 0x01) != 0
                ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ProbeJabra(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 64);

            // GNP 的序号寄存器跨设备递增即可，不需要和上一轮对齐
            byte seq = (byte)(s_jabraSeq++ & 0xFF);
            if (seq == 0) seq = (byte)(s_jabraSeq++ & 0xFF);

            var f = new byte[olen];
            f[0] = 0x05; f[1] = 0x04; f[2] = 0x00;
            f[3] = seq;
            f[4] = 0x46;                 // FLAG_QUERY | 长度 6
            f[5] = 0x12; f[6] = 0x02;    // 电量服务
            if (!s.WriteInterrupt(f)) return false;

            var resp = NewResp(s);
            for (int i = 0; i < 6; i++)
            {
                int n = s.ReadInput(resp, 220);
                if (n <= 0) continue;
                if (ParseJabra(resp.AsSpan(0, n), seq, 0x12, 0x02, out bool nak, ref r)) return true;
                if (nak) break;
            }
            return false;
        }

        // ── Turtle Beach GSI（RACE 帧里套 JSON 流）──────────────

        /// <summary>
        /// 在拼起来的数据流里找 GSI/KVP 记录：KVP 的 "240" 是电量、"250" 是充电。
        /// 帧边界不可靠（一帧可能只切到半条 JSON），所以每收到一段就整体重扫。
        /// </summary>
        private static bool ParseTurtlebeach(ReadOnlySpan<byte> f, bool allowCharging, ref ProtoReading r)
        {
            if (f.Length < 16) return false;
            string text = Encoding.ASCII.GetString(f);

            for (int i = 0; i + 12 <= text.Length; i++)
            {
                if (text[i] != '{' || text[i + 1] != '"') continue;

                int depth = 0, end = -1;
                bool inStr = false, esc = false;
                for (int j = i; j < text.Length; j++)
                {
                    char c = text[j];
                    if (inStr)
                    {
                        if (esc) esc = false;
                        else if (c == '\\') esc = true;
                        else if (c == '"') inStr = false;
                        continue;
                    }
                    if (c == '"') inStr = true;
                    else if (c == '{') depth++;
                    else if (c == '}')
                    {
                        if (--depth == 0) { end = j + 1; break; }
                    }
                    else if (c < 0x20) break;
                }
                if (end < 0) continue;

                string doc = text[i..end];
                if (!doc.Contains("\"GSI\"", StringComparison.Ordinal) ||
                    !doc.Contains("\"KVP\"", StringComparison.Ordinal)) continue;

                int level = -1;
                if (TurtlebeachKv(doc, "\"240\"", out int v) && v is >= 0 and <= 100) level = v;

                int charge = -1;
                if (allowCharging && TurtlebeachKv(doc, "\"250\"", out int cv) && cv is 0 or 1) charge = cv;

                if (level < 0) continue;
                r.Percent = level;
                r.Power = charge == 1 ? ProtoPower.Charging : ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }
            return false;
        }

        private static bool TurtlebeachKv(string doc, string key, out int value)
        {
            value = 0;
            int i = doc.IndexOf(key, StringComparison.Ordinal);
            if (i < 0) return false;

            int p = i + key.Length;
            while (p < doc.Length && (doc[p] == ' ' || doc[p] == '\t' || doc[p] == ':' ||
                                      doc[p] == '\r' || doc[p] == '\n')) p++;
            if (p >= doc.Length || doc[p] < '0' || doc[p] > '9') return false;

            int v = 0;
            while (p < doc.Length && doc[p] >= '0' && doc[p] <= '9')
            {
                v = v * 10 + (doc[p] - '0');
                if (v > 100000) return false;
                p++;
            }
            value = v;
            return true;
        }

        private static bool TurtlebeachPoll(DeviceBattery.HidSession s, int budget, int sleepMs, bool allowCharging,
            byte[] stream, ref int streamLen, ref ProtoReading r)
        {
            var resp = new byte[Math.Max(s.InputLen, 128)];
            for (int i = 0; i < budget; i++)
            {
                Thread.Sleep(sleepMs);
                int n = s.GetInputReport(0x07, resp);
                if (n < 4 || resp[0] != 0x07 || resp[1] == 0) continue;

                int take = Math.Min(resp[1], n - 3);
                if (streamLen + take <= stream.Length)
                {
                    Array.Copy(resp, 3, stream, streamLen, take);
                    streamLen += take;
                }
                if (ParseTurtlebeach(stream.AsSpan(0, streamLen), allowCharging, ref r)) return true;
            }
            return false;
        }

        private static bool ProbeTurtlebeach(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 62 || s.InputLen < 16) return false;
            int olen = Math.Min(s.OutputLen, 62);

            ReadOnlySpan<byte> sinf =
            [
                0x06, 0x18, 0x00, 0x05, 0x5A, 0x14, 0x00, 0x02, 0x99, 0x48, 0x01, 0xC0, 0x4A,
                0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x61, 0x00, 0x53, 0x49, 0x6E, 0x66
            ];
            ReadOnlySpan<byte> gsi =
            [
                0x06, 0x18, 0x00, 0x05, 0x5A, 0x14, 0x00, 0x02, 0x99, 0x48, 0x01, 0x44, 0x14,
                0x04, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x61, 0x00, 0x53, 0x47, 0x53, 0x49
            ];
            ReadOnlySpan<byte> coapEnable = [0x06, 0x06, 0x00, 0x05, 0x5A, 0x02, 0x00, 0x42, 0x99];
            ReadOnlySpan<byte> coapGsi =
            [
                0x06, 0x0E, 0x00, 0x05, 0x5A, 0x0A, 0x00, 0x02, 0x99, 0x40, 0x01, 0x00, 0x01,
                0xB3, 0x47, 0x53, 0x49
            ];

            bool coapOnly = row.Pid is 0x2250 or 0x2251 or 0x2253;
            bool dualPath = row.Pid == 0x225E;

            var stream = new byte[1024];
            int streamLen = 0;
            var f = new byte[olen];

            if (!coapOnly)
            {
                // Swarm II：SInf 开窗 → GSI → 换新 token 的 GSI（11 01）
                ReadOnlySpan<int> budgets = [8, 10, 5];
                for (int i = 0; i < 3; i++)
                {
                    Array.Clear(f);
                    if (i == 0) sinf.CopyTo(f);
                    else gsi.CopyTo(f);
                    if (i == 2) { f[12] = 0x11; f[13] = 0x01; }
                    if (!s.WriteInterrupt(f)) break;
                    if (TurtlebeachPoll(s, budgets[i], 45, true, stream, ref streamLen, ref r)) return true;
                }
            }

            if (!coapOnly && !dualPath) return false;

            // CoAP-over-RACE：Stealth 700 Gen 3 / Atlas Air。先清掉 4 条旧报文再开通道，
            // 否则会把上一轮的 stream token 当成新应答。
            streamLen = 0;
            var scratch = new byte[Math.Max(s.InputLen, 128)];
            for (int i = 0; i < 4; i++) s.GetInputReport(0x07, scratch);

            Array.Clear(f);
            coapEnable.CopyTo(f);
            if (!s.WriteInterrupt(f)) return false;

            Thread.Sleep(220);
            for (int i = 0; i < 4; i++) s.GetInputReport(0x07, scratch);

            Array.Clear(f);
            coapGsi.CopyTo(f);
            if (!s.WriteInterrupt(f)) return false;

            return TurtlebeachPoll(s, 20, 30, false, stream, ref streamLen, ref r);
        }

        // ── NVIDIA Shield（04 cmd，同一帧两种语义）──────────────

        private static bool ParseNvidiaShield(ReadOnlySpan<byte> f, int cmd, ref ProtoReading r)
        {
            if (f.Length < 15 || f[0] != 0x03 || f[1] != cmd || f[2] != 0x00) return false;

            if (cmd == 0x07)
            {
                if (f[14] > 100) return false;
                r.Percent = f[14];
                r.Power = ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }
            if (cmd != 0x3A) return false;

            // 3A 帧只讲链路/充电，没有百分比
            int conn = f[3], ctype = f[4], state = f[5];
            if (conn > 1 || ctype > 2 || (state > 3 && state != 8)) return false;
            if (conn == 1 && state == 0) return false;

            r.LinkOnline = conn == 1;
            r.Power = conn == 1 && state == 3 ? ProtoPower.Full
                    : conn == 1 && state == 2 ? ProtoPower.Charging
                    : ProtoPower.Discharging;
            return true;
        }

        private static bool ProbeNvidiaShield(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.Iface.IsSystemExclusive) return false;
            if (s.OutputLen < 33 || s.InputLen < 33 || !s.CanRead) return false;

            int olen = Math.Min(s.OutputLen, 33);
            ReadOnlySpan<int> cmds = [0x07, 0x3A];
            ReadOnlySpan<int> timeouts = [150, 120];
            ReadOnlySpan<int> reads = [8, 6];

            var resp = NewResp(s);
            for (int ci = 0; ci < cmds.Length; ci++)
            {
                var f = new byte[olen];
                f[0] = 0x04;
                f[1] = (byte)cmds[ci];
                if (!s.WriteInterrupt(f)) return false;

                for (int i = 0; i < reads[ci]; i++)
                {
                    int n = s.ReadInput(resp, timeouts[ci]);
                    if (n < 15) continue;
                    if (!ParseNvidiaShield(resp.AsSpan(0, n), cmds[ci], ref r)) continue;
                    if (ci == 0) return true;
                    break;
                }
                // 只有 07 拿到电量才需要问 3A
                if (r.Valid) break;
            }
            return r.Valid;
        }

        // ── 水月雨 GM01（4B 80 cmd）────────────────────────────

        /// <summary>返回 0=不匹配 / 1=读数 / 2=链路在（再问 27 号）。</summary>
        private static int ParseMoondrop(ReadOnlySpan<byte> f, int cmd, ref ProtoReading r)
        {
            if (f.Length < 10 || f[0] != 0x4B || f[1] != 0x80 || f[2] != cmd) return 0;

            if (cmd == 0x31)
            {
                if (f[3] != 0x01) return 0;
                if (f[4] == 0)
                {
                    r.Offline = true;
                    r.Power = ProtoPower.Offline;
                    return 1;
                }
                return 2;
            }
            if (cmd == 0x27 && f[3] == 0x06 && f[9] <= 100)
            {
                r.Percent = f[9];
                r.Power = ProtoPower.Discharging;
                r.Valid = true;
                return 1;
            }
            return 0;
        }

        private static bool ProbeMoondrop(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 64);

            var resp = NewResp(s);
            bool linked = false;
            for (int round = 0; round < 2; round++)
            {
                if (round == 1)
                {
                    if (!linked) break;
                    Thread.Sleep(50);
                }

                var f = new byte[olen];
                f[0] = 0x4B; f[1] = 0x80;
                f[2] = round == 0 ? (byte)0x31 : (byte)0x27;
                if (!s.WriteInterrupt(f)) break;

                for (int i = 0; i < 6; i++)
                {
                    int n = s.ReadInput(resp, round == 0 ? 160 : 180);
                    if (n <= 0) break;
                    if (round == 1 && n < 10) continue;

                    int result = ParseMoondrop(resp.AsSpan(0, n), f[2], ref r);
                    if (result == 1) return true;
                    if (round == 0 && result == 2)
                    {
                        linked = true;
                        break;
                    }
                }
            }
            return false;
        }

        // ── GameSir（三套完全不同的报文）────────────────────────

        private static bool ParseGamesirC2(ProtoRow row, ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 37 || f[0] != 0x12) return false;
            if ((f[1] | f[2] | f[3] | f[4]) == 0) return false;

            bool g7 = row.Vid == 0x3537 && row.Pid is 0x10C8 or 0x6701;
            if (g7 && (f.Length != 64 || f[36] > 100)) return false;

            int charge = f[35];
            int level = Math.Min((int)f[36], 100);
            r.Percent = level;
            if (g7)
            {
                // G7 接收器只区分「充电中 / 不充」，没有充满态
                r.Power = charge == 1 ? ProtoPower.Charging
                        : charge == 0 ? ProtoPower.Discharging
                        : ProtoPower.Unknown;
            }
            else
            {
                r.Power = charge switch
                {
                    0 => ProtoPower.Discharging,
                    2 => ProtoPower.Full,
                    _ => ProtoPower.Charging
                };
            }
            r.Valid = true;
            return true;
        }

        private static bool ProbeGamesirC2(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 3 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 64);

            var f = new byte[olen];
            f[0] = 0x0F; f[1] = 0xF2;

            bool g7 = row.Vid == 0x3537 && row.Pid is 0x10C8 or 0x6701;
            if (g7)
            {
                // G7 接收器只认中断写，而且必须发满 64 字节
                if (s.InputLen != 64 || s.OutputLen != 64) return false;
                return IndepQuery(row, s, TxIntrOnly, f, 10, 80, 64, ref r);
            }
            return IndepQuery(row, s, TxIntrOrControl, f, 10, 80, 37, ref r);
        }

        /// <summary>返回 0=不匹配 / 1=读数 / 2=「在充电，但这一帧没有数字」。</summary>
        private static int ParseGamesirN2l(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 20) return 0;
            if (f[1] == 0xF4 && f[2] == 0x00) return 0;
            if (f[1] != 0x01) return 0;

            if (f[19] == 0xFF)
            {
                r.Power = ProtoPower.Charging;
                return 2;
            }
            if (f[19] > 100) return 0;

            r.Percent = f[19];
            r.Power = ProtoPower.Discharging;
            r.Valid = true;
            return 1;
        }

        private static bool ProbeGamesirN2l(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 65 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 65);

            var f = new byte[olen];
            f[0] = 0x00; f[1] = 0x01; f[2] = 0x01;
            if (!s.WriteInterrupt(f)) return false;

            var resp = NewResp(s);
            for (int i = 0; i < 12; i++)
            {
                int n = s.ReadInput(resp, 120);
                if (n < 20) continue;
                // 充电帧只有状态没有百分比，继续扫后面的数字帧
                if (ParseGamesirN2l(resp.AsSpan(0, n), ref r) == 1) return true;
            }
            return false;
        }

        private static bool ParseGamesirSn(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 14 || f[0] != 0x06 || f[2] != 0x0A || f[3] != 0x01) return false;

            int raw = f[13];
            if (raw == 0xFF)
            {
                r.Percent = -1;
                r.Power = ProtoPower.Charging;
                r.Valid = true;
                return true;
            }
            if (raw > 100 || (raw == 0 && f[4] == 0)) return false;

            r.Percent = raw;
            r.Power = ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ProbeGamesirSn(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 32 || s.InputLen < 32 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 32);

            // 这条集合必须声明了 output report id 0x07；没有的话写下去就是噪声
            var f = new byte[olen];
            f[0] = 0x07; f[1] = 0x03; f[2] = 0x0A; f[3] = 0x01;
            return IndepQuery(row, s, TxIntrOrControl, f, 10, 120, 14, ref r);
        }

        // ── MSI Versa / 酷冷 MM712 / DELUX M800 ────────────────

        private static bool ParseMsiVersa(ProtoRow row, ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 10) return false;

            if (row.Pid == 0x1FC6)
            {
                // Versa Pro：0D B0 请求的应答，链路状态在 [7]，电量在 [8]
                var d = f[0] == 0x00 && f.Length >= 11 && f[7] == 0x05 ? f[1..] : f;
                if (d.Length < 10 || d[6] != 0x05 || d[8] is < 1 or > 100) return false;
                r.Percent = d[8];
                r.Power = d[9] == 0x01
                    ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                    : ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }

            var v = f[0] == 0x00 && f.Length >= 16 && f[1] == 0x0F && f[2] == 0x20 ? f[1..] : f;
            if (v.Length < 15 || v[0] != 0x0F || v[1] != 0x20) return false;
            if ((v[14] & 0x7F) > 100) return false;
            if (v[14] == 0)
            {
                r.Asleep = true;
                r.Power = ProtoPower.Sleeping;
                return true;
            }
            r.Percent = v[14] & 0x7F;
            r.Power = (v[14] & 0x80) != 0
                ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ProbeMsiVersa(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 65);
            int off = olen >= 65 ? 1 : 0;

            var f = new byte[olen];
            if (row.Pid == 0x1FC6)
            {
                ReadOnlySpan<byte> pro = [0x0D, 0xB0, 0x01, 0x00, 0x00, 0x00, 0x05];
                pro.CopyTo(f.AsSpan(off));
            }
            else
            {
                f[off] = 0x0F; f[off + 1] = 0x20;
            }
            if (!s.WriteInterrupt(f)) return false;

            var resp = NewResp(s);
            for (int i = 0; i < 6; i++)
            {
                int n = s.ReadInput(resp, 160);
                if (n < 10) continue;
                if (ParseMsiVersa(row, resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool ParseCmMm712(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 12) return false;
            var d = f[0] == 0x00 && f.Length >= 13 && f[1] == 0x47 && f[2] == 0x81 ? f[1..] : f;
            if (d.Length < 12 || d[0] != 0x47 || d[1] != 0x81) return false;
            if (d[10] is < 1 or > 100) return false;

            r.Percent = d[10];
            r.Power = d[11] != 0
                ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ProbeCmMm712(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 4 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 64);
            // 4 字节和 65 字节集合都把 report id 顶到第 0 字节
            int off = olen >= 65 || olen == 4 ? 1 : 0;

            var f = new byte[olen];
            f[off] = 0x46; f[off + 1] = 0x81;
            return IndepQuery(row, s, TxIntrOrControl, f, 6, 160, 12, ref r);
        }

        private static bool ParseDeluxM800(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 20 || f[0] != 0x0C || f[2] != 0x20) return false;
            if (f[18] is < 1 or > 100) return false;

            r.Percent = f[18];
            r.Power = f[19] switch
            {
                2 => ProtoPower.Full,
                1 => r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                _ => ProtoPower.Discharging
            };
            r.Valid = true;
            return true;
        }

        private static bool ProbeDeluxM800(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 33) return false;
            int flen = Math.Min(s.FeatureLen, 33);

            var f = new byte[flen];
            f[0] = 0x0C; f[1] = 0x01; f[2] = 0x20;
            f[4] = (byte)(s_deluxSeq++ & 0xFF);
            return IndepFeature(row, s, f, flen, 0x0C, 4, 50, 20, ref r);
        }

        // ── ELECOM R3 / Zebronics F6（只读一条 Feature/Input）──

        private static bool ProbeElecom(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.InputLen < 2) return false;
            var resp = new byte[Math.Min(s.InputLen, 8)];
            int n = s.GetInputReport(0x03, resp);
            if (n < 2 || resp[0] != 0x03 || resp[1] is < 1 or > 100) return false;
            return SetPercent(resp[1], ProtoPower.Discharging, ref r);
        }

        private static bool ProbeZebronics(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 6) return false;
            var resp = new byte[Math.Min(s.FeatureLen, 8)];
            if (!s.GetFeature(0x06, resp)) return false;
            if (resp.Length < 6 || resp[0] != 0x06 || resp[5] is < 1 or > 100) return false;
            return SetPercent(resp[5], ProtoPower.Discharging, ref r);
        }

        // ── Crociris X7（AA 12，链路 + 电量同帧）────────────────

        private static bool ParseCrociris(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 9) return false;
            var d = f[0] == 0x00 && f.Length >= 10 && f[1] == 0x55 && f[2] == 0x12 ? f[1..] : f;
            if (d.Length < 9 || d[0] != 0x55 || d[1] != 0x12) return false;

            // d[2]=载荷长度 d[3]=结果码(0=OK)；d[7] 低半字节 0=有线 1=2.4G
            if (d[2] < 5 || d[2] > d.Length - 4 || d[3] != 0x00) return false;

            int mode = d[7] & 0x0F;
            if (mode == 0)
            {
                r.Conn = ProtoConn.Wired;
            }
            else if (mode == 1)
            {
                if (d[8] != 1)
                {
                    r.Offline = true;
                    r.Power = ProtoPower.Offline;
                    return true;
                }
            }
            else
            {
                r.Offline = true;
                r.Power = ProtoPower.Offline;
                return true;
            }

            if (d[5] == 0)
            {
                r.Offline = true;
                r.Power = ProtoPower.Offline;
                return true;
            }
            if (d[5] > 100) return false;

            r.Percent = d[5];
            r.Power = d[6] == 1 ? ProtoPower.Full
                    : d[4] == 1 ? ProtoPower.Charging
                    : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ProbeCrociris(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 65);
            int off = olen >= 65 ? 1 : 0;

            var f = new byte[olen];
            f[off] = 0xAA; f[off + 1] = 0x12;

            var resp = NewResp(s);
            for (int attempt = 0; attempt < 2; attempt++)
            {
                var attemptReading = ProtoReading.Create(row, s.Iface);

                if (attempt > 0)
                {
                    // 第二轮先等设备把上一条应答推完；离线帧不算数，必须拿到有效读数
                    Thread.Sleep(60);
                    for (int i = 0; i < 3; i++)
                    {
                        int n = s.ReadInput(resp, 10);
                        if (n <= 0) break;
                        if (!ParseCrociris(resp.AsSpan(0, n), ref attemptReading)) continue;
                        if (attemptReading.Valid || !attemptReading.Offline)
                        {
                            r = attemptReading;
                            return true;
                        }
                    }
                    attemptReading = ProtoReading.Create(row, s.Iface);
                }

                if (!s.WriteInterrupt(f)) return false;
                for (int i = 0; i < 6; i++)
                {
                    int n = s.ReadInput(resp, 160);
                    if (n < 9) continue;
                    if (!ParseCrociris(resp.AsSpan(0, n), ref attemptReading)) continue;
                    if (attemptReading.Valid || !attemptReading.Offline)
                    {
                        r = attemptReading;
                        return true;
                    }
                }
            }
            return false;
        }

        // ── Darkrim Shadow（FE 03 10 … 定长 13 字节）────────────

        private static bool ParseDarkrim(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 12) return false;
            var d = f[0] == 0x00 && f.Length >= 13 && f[1] == 0xFE && f[2] == 0x03 ? f[1..] : f;
            if (d.Length < 12 || d[0] != 0xFE || d[1] != 0x03 || d[2] != 0x10 || d[4] != 0x02) return false;

            int pct = d[11] & 0x7F;
            if (pct is < 1 or > 100) return false;

            r.Percent = pct;
            r.Power = (d[11] & 0x80) != 0
                ? (pct >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ProbeDarkrim(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 65);
            int off = olen >= 65 ? 1 : 0;

            ReadOnlySpan<byte> cmd = [0xFE, 0x03, 0x10, 0x00, 0x01, 0x00, 0x01, 0x02, 0x00, 0x01, 0x00, 0x9B, 0x15];
            var f = new byte[olen];
            cmd.CopyTo(f.AsSpan(off));
            return IndepQuery(row, s, TxIntrOrControl, f, 6, 160, 12, ref r);
        }

        // ── Ninjutso V3（06 12 Feature，充满靠第二条查询）────────

        private static bool ParseNinjutso(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 9 || f[0] != 0x06 || f[8] is < 1 or > 100) return false;
            r.Percent = f[8];
            r.Power = ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ProbeNinjutso(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 16) return false;
            int flen = Math.Min(s.FeatureLen, 16);

            var f = new byte[flen];
            f[0] = 0x06; f[1] = 0x12; f[4] = 0x01;
            var resp = NewFeatureBuf(s);
            bool ok = false;

            if (s.SetFeature(f))
            {
                for (int i = 0; i < 4; i++)
                {
                    Thread.Sleep(30);
                    if (!s.GetFeature(0x06, resp)) continue;
                    if (resp[0] != 0x06 || resp[1] != 0x12) continue;
                    if (!ParseNinjutso(resp.AsSpan(0, s.FeatureLen), ref r)) continue;
                    ok = true;
                    break;
                }
            }
            if (!ok) return false;

            // 0x11 号查询专门回答「是否在充电」：1 = 是
            f[1] = 0x11;
            if (s.SetFeature(f))
            {
                Thread.Sleep(30);
                if (s.GetFeature(0x06, resp) && resp[0] == 0x06 && resp[1] == 0x11 && resp[8] == 1)
                    r.Power = r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging;
            }
            return true;
        }

        // ── Redragon M690（05 80 探链路，05 90 取电量）──────────

        private static bool ProbeRedragon(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 8) return false;
            int flen = Math.Min(s.FeatureLen, 8);

            var f = new byte[flen];
            var resp = NewFeatureBuf(s);

            f[0] = 0x05; f[1] = 0x80;
            bool linked = false;
            if (s.SetFeature(f))
            {
                Thread.Sleep(30);
                if (s.GetFeature(0x05, resp) && resp[0] == 0x05 && resp[1] == 0x80 && resp[2] == 1)
                    linked = true;
            }
            if (!linked) return false;

            f[1] = 0x90;
            if (!s.SetFeature(f)) return false;
            for (int i = 0; i < 3; i++)
            {
                Thread.Sleep(30);
                if (!s.GetFeature(0x05, resp)) continue;
                if (resp[0] != 0x05 || resp[1] != 0x90 || resp[2] != 0x11) continue;
                if (resp[3] is < 1 or > 100) continue;
                return SetPercent(resp[3], ProtoPower.Discharging, ref r);
            }
            return false;
        }

        // ── JBL（68 问连接，49 取电量）──────────────────────────

        private static bool ProbeJbl(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 2) return false;
            var resp = NewFeatureBuf(s);

            if (!s.GetFeature(0x68, resp) || resp[0] != 0x68) return false;
            if (resp[1] != 1)
            {
                r.Offline = true;
                r.Power = ProtoPower.Offline;
                return true;
            }

            if (!s.GetFeature(0x49, resp) || resp[0] != 0x49) return false;
            if (resp[1] is < 1 or > 100) return false;

            // 这条电量是设备按档位估算的，不是实时库仑计
            r.Estimated = true;
            return SetPercent(resp[1], ProtoPower.Discharging, ref r);
        }

        // ── iKF LinkCodec（55 封装里的 FF … AA 应用帧）──────────

        private static bool ParseIkfLinkcodec(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 14) return false;
            var buf = f;
            if (buf[0] != 0x55 && buf.Length >= 15 && buf[1] == 0x55) buf = buf[1..];
            if (buf.Length < 14 || buf[0] != 0x55) return false;

            int total = buf[3] | (buf[4] << 8);
            if (total < 6) return false;

            var payload = buf[5..];
            int avail = Math.Min(payload.Length, total);

            for (int s = 0; s + 5 <= avail;)
            {
                if (payload[s] != 0xFF) { s++; continue; }

                int alen = payload[s + 2];
                int end = s + 3 + alen + 1;
                if (end > avail) break;
                if (payload[end - 1] != 0xAA) { s++; continue; }

                var cmd = payload[(s + 3)..];
                int clen = alen;
                if (clen >= 2 && cmd[0] == 0xFA)
                {
                    cmd = cmd[1..];
                    clen--;
                }

                // 应用层 0x0C 是电量：[左, 右, 仓, 充电标志]
                if (clen >= 4 && cmd[0] == 0x0C)
                {
                    int left = cmd[1], right = cmd[2];
                    int charge = clen >= 5 ? cmd[4] : 0;
                    bool leftOk = left is >= 1 and <= 100;
                    bool rightOk = right is >= 1 and <= 100;

                    int pct = -1;
                    if (leftOk && rightOk) pct = Math.Min(left, right);
                    else if (leftOk) pct = left;
                    else if (rightOk) pct = right;
                    if (pct < 1) return false;

                    r.Percent = pct;
                    r.Power = charge != 0 ? ProtoPower.Charging : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }
                s = end;
            }
            return false;
        }

        private static bool ProbeIkfLinkcodec(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (!s.CanRead) return false;

            ReadOnlySpan<byte> request =
            [
                0x02, 0x55, 0x80, 0x00, 0x06, 0x00, 0xFF, 0x00, 0x02, 0xFA, 0x0C, 0xAA
            ];

            int olen = s.OutputLen is >= 12 and <= 65 ? s.OutputLen : 64;
            var f = new byte[olen];
            request.CopyTo(f);

            bool sent = s.WriteInterrupt(f);
            if (!sent && s.FeatureLen >= 12)
            {
                // iKF 的 HID 封装在部分系统上只开放 Feature 通道，report id 换成 0x03
                int flen = Math.Min(s.FeatureLen, 65);
                var ff = new byte[flen];
                request.CopyTo(ff);
                ff[0] = 0x03;
                sent = s.SetFeature(ff);
            }
            if (!sent) return false;

            var resp = NewResp(s);
            for (int i = 0; i < 6; i++)
            {
                int n = s.ReadInput(resp, 200);
                if (n <= 0) break;
                if (ParseIkfLinkcodec(resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        // ── VGN 四套（Zhou / Siren V2 / King / LDMS）────────────

        private static bool ParseVgnZhou(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 2) return false;
            var d = f;
            if ((f[0] == 0x55 || f[0] == 0x00) && f.Length >= 3 && f[1] == 0x65) d = f[1..];
            if (d.Length < 2 || d[0] != 0x65 || d[1] is 0 or > 100) return false;
            return SetPercent(d[1], ProtoPower.Discharging, ref r);
        }

        private static bool ProbeVgnZhou(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 3 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 64);
            var f = new byte[olen];
            f[0] = 0x55; f[1] = 0x65; f[2] = 0x01;
            return IndepQuery(row, s, TxIntrOrControl, f, 6, 200, -2, ref r);
        }

        private static bool ParseVgnSiren(ProtoRow row, ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 4) return false;
            var d = f[0] == 0x02 && f.Length >= 5 && f[1] == 0x0B ? f[1..] : f;
            if (d.Length < 4 || d[0] != 0x0B || d[1] != 0x01) return false;

            // 只有一个 0..9 的档位（0xFF 表示「最低档」），换算成 10% 一档
            int raw = d[3];
            int pct;
            if (raw == 0xFF) pct = 10;
            else if (raw <= 9) pct = (raw + 1) * 10;
            else return false;

            bool wired = row.Has(ProtoFlags.Wired);
            r.Percent = pct;
            r.Power = wired ? (raw != 9 ? ProtoPower.Charging : ProtoPower.Full) : ProtoPower.Discharging;
            r.Estimated = true;
            r.Valid = true;
            return true;
        }

        private static bool ProbeVgnSiren(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 3 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 64);

            var f = new byte[olen];
            f[0] = 0x02; f[1] = 0x0B; f[2] = 0x01;
            if (!s.WriteInterrupt(f)) return false;

            var resp = NewResp(s);
            for (int i = 0; i < 6; i++)
            {
                int n = s.ReadInput(resp, 200);
                if (n <= 0) break;
                if (ParseVgnSiren(row, resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        private static bool ParseVgnKing(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 17) return false;
            var d = f[0] == 0x20 && f.Length >= 18 ? f[1..] : f;
            if (d.Length < 17) return false;

            var p = d[7..];
            if (p[0] != 0x08 || p[9] is 0 or > 100) return false;

            r.Percent = p[9];
            // bit1 置位 = 未充电（这一位是「电池供电」而不是「充电中」）
            r.Power = (p[8] & 0x02) == 0 ? ProtoPower.Charging : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ProbeVgnKing(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 16 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 64);
            var f = new byte[olen];
            f[0] = 0x20; f[1] = 0x11; f[3] = 0x28; f[4] = 0x01; f[6] = 0x01; f[8] = 0x08;
            return IndepQuery(row, s, TxIntrOrControl, f, 6, 200, -17, ref r);
        }

        private static bool ParseVgnLdms(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 3) return false;
            var d = f[0] == 0xA0 && f.Length >= 4 && f[1] == 0x02 ? f[1..] : f;
            if (d.Length < 3 || d[0] != 0x02 || d[1] != 0x25 || d[2] is 0 or > 100) return false;
            return SetPercent(d[2], ProtoPower.Discharging, ref r);
        }

        private static bool ProbeVgnLdms(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 4 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 33);

            var f = new byte[olen];
            f[0] = 0xA0; f[1] = 0x02; f[2] = 0x25;
            var resp = NewResp(s);

            bool got = false;
            if (s.WriteInterrupt(f))
            {
                for (int i = 0; i < 6; i++)
                {
                    int n = s.ReadInput(resp, 180);
                    if (n <= 0) break;
                    if (ParseVgnLdms(resp.AsSpan(0, n), ref r))
                    {
                        got = true;
                        break;
                    }
                }
            }
            if (!got) return false;

            // 拿到电量后单独问一次地址 0xB4：d[2]==1 表示在充电
            f[2] = 0xB4;
            if (!s.WriteInterrupt(f)) return true;
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 120);
                if (n <= 0) break;
                var d = resp[0] == 0xA0 && n >= 4 && resp[1] == 0x02 ? resp.AsSpan(1) : resp.AsSpan(0, n);
                if (d.Length < 3 || d[0] != 0x02 || d[1] != 0xB4) continue;
                if (d[2] == 1) r.Power = r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging;
                break;
            }
            return true;
        }

        // ── AULA SC580（Feature 0F 30）──────────────────────────

        private static bool ParseAulaSc580(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 16 || f[0] != 0x0F) return false;
            if (f[3] == 0x02)
            {
                r.Offline = true;
                r.Power = ProtoPower.Offline;
                return true;
            }
            if (f[3] != 0x00) return false;  // 0x01 = 设备忙，这轮先不看

            int pct = f[14];
            if (pct is 0 or > 100) return false;
            return SetPercentWithCharge(pct, f[15] != 0 ? 1 : 0, ref r);
        }

        private static bool ProbeAulaSc580(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 33) return false;
            int flen = Math.Min(s.FeatureLen, 33);

            var f = new byte[flen];
            f[0] = 0x0F;
            f[1] = row.Has(ProtoFlags.Wired) ? (byte)0x00 : (byte)0x01;
            f[2] = 0x30;
            f[5] = 0x01;
            if (!s.SetFeature(f)) return false;

            var resp = NewFeatureBuf(s);
            for (int i = 0; i < 4; i++)
            {
                Thread.Sleep(i == 0 ? 20 : 100);
                if (!s.GetFeature(0x0F, resp)) continue;
                if (ParseAulaSc580(resp.AsSpan(0, s.FeatureLen), ref r)) return true;
                // 忙标志清掉之前再问也没用
                if (resp[0] == 0x0F && resp[3] != 0x01) break;
            }
            return false;
        }

        // ── AULA X5 Ultra（0B D0/A0/81 三段确认）───────────────

        /// <summary>返回 true 表示这条应答本身是「对的那条」（不一定带电量）。</summary>
        private static bool ParseAulaX5(ReadOnlySpan<byte> f, int cmd, ref ProtoReading r)
        {
            if (f.Length < 5 || f[0] != 0x0A || f[1] != cmd || f[3] != 0x00) return false;
            var payload = f[4..];

            if (cmd == 0xD0) return payload[0] == 1;
            if (cmd == 0xA0)
            {
                // 接收器同时插着别的 AULA 鼠标，只有独立 VID/PID 才能确认是 X5
                ReadOnlySpan<byte> id = [0xA6, 0x38, 0x08, 0x2F];
                return payload.Length >= 4 && payload[..4].SequenceEqual(id);
            }
            if (cmd != 0x81) return false;
            if (f.Length < 20) return false;

            int pct = payload[14];
            if (pct > 100) return false;
            r.Percent = pct;
            r.Power = payload[15] == 1 ? ProtoPower.Full
                    : payload[13] == 1 ? ProtoPower.Charging
                    : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ProbeAulaX5(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.InputLen != 64 || s.OutputLen != 64 || !s.CanRead) return false;

            ReadOnlySpan<int> cmds = [0xD0, 0xA0, 0x81];
            var f = new byte[64];
            var resp = NewResp(s);

            foreach (int cmd in cmds)
            {
                f[1] = (byte)cmd;
                if (!s.WriteInterruptOnly(f)) return false;

                bool matched = false;
                for (int i = 0; i < 4; i++)
                {
                    int n = s.ReadInput(resp, 120);
                    if (n <= 0) break;
                    if (!ParseAulaX5(resp.AsSpan(0, n), cmd, ref r)) continue;
                    matched = true;
                    break;
                }
                // 三段是「链路 → 型号 → 电量」的串联确认，任一段不对就整体放弃
                if (!matched) return false;
            }
            return r.Valid;
        }

        // ── HP E1LV（8 字节 B5 寄存器）─────────────────────────

        private static bool ParseHpE1lv(ReadOnlySpan<byte> f, bool linkOffline, ref ProtoReading r)
        {
            if (f.Length != 8 || f[0] != 0xB5 || f[1] != 0x05 || f[2] != 0x20 || f[3] != 4) return false;
            if (f[4] > 100 || f[6] > 1) return false;

            int pct = f[4];
            bool charging = f[6] == 1;
            r.LinkOnline = !linkOffline;
            r.Asleep = linkOffline && !charging;
            r.Percent = r.Asleep && pct == 0 ? -1 : pct;
            r.Power = charging
                ? (pct == 100 ? ProtoPower.Full : ProtoPower.Charging)
                : r.Asleep ? ProtoPower.Sleeping : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ProbeHpE1lv(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.InputLen != 8 || s.OutputLen != 8 || !s.CanRead) return false;

            var resp = new byte[8];
            var link = new byte[8];
            link[0] = 0xB5; link[1] = 0x01;
            if (!s.WriteInterruptOnly(link)) return false;

            bool linkOffline = false;
            bool linkKnown = false;
            for (int i = 0; i < 3; i++)
            {
                int n = s.ReadInput(resp, 80);
                if (n != 8) continue;
                if (resp[0] != 0xB5 || resp[1] != 0x01 || resp[2] != 0x01 || resp[3] != 0x38) continue;
                if (resp[4] != 0x00 && resp[4] != 0x1F) continue;
                linkOffline = resp[4] == 0x1F;
                linkKnown = true;
                break;
            }
            if (!linkKnown) return false;

            var regs = new byte[8];
            regs[0] = 0xB5; regs[1] = 0x05; regs[3] = 0x60;
            if (!s.WriteInterruptOnly(regs)) return false;

            // 96 字节的寄存器块会拆成最多 24 条 4 字节应答，只有 0x20 那条带电
            for (int i = 0; i < 24; i++)
            {
                int n = s.ReadInput(resp, 60);
                if (n <= 0) break;
                if (ParseHpE1lv(resp.AsSpan(0, n), linkOffline, ref r)) return true;
            }
            return false;
        }

        // ── Inphic M9 / BYKC（同一套 B5 寄存器，两种帧长）───────

        private static bool ParseInphicM9(ReadOnlySpan<byte> f, bool linkOffline, ref ProtoReading r)
        {
            if (f.Length != 8 || f[0] != 0xB5 || f[1] != 0x20 || f[2] != 0x04 || f[3] > 100) return false;

            int pct = f[3];
            r.LinkOnline = !linkOffline;
            r.Asleep = linkOffline;
            r.Percent = r.Asleep && pct == 0 ? -1 : pct;
            r.Power = r.Asleep ? ProtoPower.Sleeping : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ProbeInphicM9(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.InputLen != 8 || s.OutputLen != 8 || !s.CanRead) return false;

            s.Drain(32);
            var resp = new byte[8];

            bool linkOffline = false;
            var link = new byte[8];
            link[0] = 0xB5; link[1] = 0x01;
            if (!s.WriteInterruptOnly(link)) return false;
            for (int i = 0; i < 3; i++)
            {
                int n = s.ReadInput(resp, 80);
                if (n <= 0) break;
                if (n != 8 || resp[0] != 0xB5 || resp[1] != 0x01 || resp[3] != 0x38 || resp[2] > 1) continue;
                linkOffline = resp[2] == 0;
                break;
            }

            var status = new byte[8];
            status[0] = 0xB5; status[1] = 0x20;
            bool got = false;
            for (int attempt = 0; attempt < 2 && !got; attempt++)
            {
                if (!s.WriteInterruptOnly(status)) continue;
                for (int i = 0; i < 3; i++)
                {
                    int n = s.ReadInput(resp, 80);
                    if (n <= 0) break;
                    if (!ParseInphicM9(resp.AsSpan(0, n), linkOffline, ref r)) continue;
                    got = true;
                    break;
                }
            }
            if (!got) return false;

            // 充电态在地址 0x58，只有醒着才问；睡着时硬问会把电量刷成 0
            if (r.Asleep) return true;

            var charge = new byte[8];
            charge[0] = 0xB5; charge[1] = 0x05; charge[2] = 0x58; charge[3] = 0x04;
            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (!s.WriteInterruptOnly(charge)) continue;
                bool decided = false;
                for (int i = 0; i < 3; i++)
                {
                    int n = s.ReadInput(resp, 80);
                    if (n != 8) continue;
                    if (resp[0] != 0xB5 || resp[1] != 0x05 || resp[2] != 0x58 || resp[3] != 4) continue;
                    // 0x0F 与 0xF0 互为反码，其它值不表态
                    if (resp[4] != 0x0F && resp[4] != 0xF0) continue;
                    if (resp[4] == 0x0F)
                        r.Power = r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging;
                    decided = true;
                    break;
                }
                if (decided) break;
            }
            return true;
        }

        private static bool ParseInphicBykc(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 10 || f[0] != 0x0E || f[1] != 0x20) return false;

            int pct = f[8] & 0x7F;
            if (pct > 100) return false;

            bool online = (f[9] & 0x80) != 0;
            bool charging = (f[8] & 0x80) != 0;
            r.LinkOnline = online;
            r.Asleep = !online;
            r.Percent = pct;
            r.Power = !online ? ProtoPower.Sleeping
                    : charging ? (pct == 100 ? ProtoPower.Full : ProtoPower.Charging)
                    : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ProbeInphicBykc(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.InputLen < 32 || s.OutputLen < 16 || !s.CanRead) return false;

            s.Drain(8);
            var f = new byte[16];
            f[0] = 0x0E; f[1] = 0x20;
            if (!s.WriteControl(f) && !s.WriteInterruptOnly(f)) return false;

            var resp = NewResp(s);
            for (int i = 0; i < 4; i++)
            {
                int n = s.ReadInput(resp, 150);
                if (n <= 0) break;
                if (ParseInphicBykc(resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        // ── EWEADN S9（只有 Feature 通道，按页读）───────────────

        private static byte[] BuildEweadnS9(byte page)
        {
            var f = new byte[64];
            f[0] = 0x03;
            f[2] = 0x50;
            f[4] = (byte)(page != 0 ? 0x02 : 0x01);
            f[5] = (byte)(page != 0 ? 0x4F : 0x47);
            f[6] = page;
            f[1] = CrcSum(f, 2, 63);
            return f;
        }

        private static readonly string[] EweadnS9Models = ["EWEADN S9 Pro", "EWEADN S9 Ultra", "EWEADN S9 Max", "EWEADN S9 Ultra+"];

        /// <summary>读一页；<paramref name="page"/> 决定应答里该出现哪个命令字。</summary>
        private static bool EweadnS9Read(DeviceBattery.HidSession s, byte page, byte[] resp)
        {
            var f = BuildEweadnS9(page);
            if (!s.SetFeature(f)) return false;

            for (int i = 0; i < 5; i++)
            {
                Thread.Sleep(50);
                if (!s.GetFeature(0x03, resp)) continue;
                if (resp.Length != 64 || resp[0] != 0x03 || resp[2] != 0x00) continue;
                if (resp[4] != (page != 0 ? 0x02 : 0x01)) continue;

                bool isModel = resp[8] == 0x09 && resp[9] == 0 && resp[10] == 0 && resp[11] == 0 && resp[12] == 0;
                if (page == 0x80)
                {
                    // 型号页回复里才带这个前缀，靠它区分「型号页」和「电量页」
                    if (!isModel) continue;
                    if (EweadnS9ModelName(resp[13]) == null) continue;
                    return true;
                }
                if (page == 0x81)
                {
                    if (isModel || (resp[6] & 0x7F) > 100) continue;
                    return true;
                }
                if (resp[6] > 1) continue;
                return true;
            }
            return false;
        }

        private static string? EweadnS9ModelName(byte id) => id switch
        {
            0x0E => EweadnS9Models[0],
            0x10 => EweadnS9Models[1],
            0x2A => EweadnS9Models[2],
            0x4A => EweadnS9Models[3],
            _ => null
        };

        private static bool ProbeEweadnS9(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen != 64 || s.InputLen != 0 || s.OutputLen != 0) return false;

            bool wired = row.Has(ProtoFlags.Wired);
            var resp = new byte[64];

            if (!wired)
            {
                // page 0 是链路探针：值为 0 表示接收器在、设备没连上
                if (!EweadnS9Read(s, 0x00, resp)) return false;
                if (resp[6] == 0)
                {
                    r.Offline = true;
                    r.Power = ProtoPower.Offline;
                    return true;
                }
                Thread.Sleep(30);
            }

            // 型号只在 0x80 页里，读 0x81 之前就得记住，否则会被覆盖
            string? model = null;
            if (EweadnS9Read(s, 0x80, resp)) model = EweadnS9ModelName(resp[13]);
            else if (!wired) return false;

            Thread.Sleep(30);
            if (!EweadnS9Read(s, 0x81, resp)) return false;

            int raw = resp[6];
            int level = raw & 0x7F;
            if (level > 100) return false;

            if (model != null) r.Name = model;
            r.Percent = level;
            r.Power = (raw & 0x80) != 0
                ? (level >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.LinkOnline = true;
            r.Valid = true;
            return true;
        }

        // ── EWEADN YDX（靠 Feature 0x05 触发状态推送）───────────

        private static bool ProbeEweadnYdx(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.Iface.IsSystemExclusive || s.InputLen < 6 || !s.CanRead) return false;

            // 推送只在「读完 Feature 0x05」之后几十毫秒内落地；读句柄必须先开着
            s.Drain(8);
            bool triggered = false;
            if (s.FeatureLen >= 2)
            {
                var feat = new byte[Math.Min(s.FeatureLen, 160)];
                triggered = s.GetFeature(0x05, feat);
            }

            var resp = NewResp(s);
            long deadline = Environment.TickCount64 + (triggered ? 800 : 1200);
            while (Environment.TickCount64 < deadline)
            {
                int n = s.ReadInput(resp, 200);
                if (n <= 0) continue;
                if (Parse(row, resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        // ── Cherry MW5500（9 字节 Feature 触发，65 字节 input 应答）──

        private static bool ParseCherryMw5500(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length != 65 || f[0] != 0x00 || f[10] != 1) return false;

            int pct = f[9] & 0x7F;
            if (pct > 100) return false;

            r.Percent = pct;
            // 充电图标走另一条 unsolicited 报文，这一帧只说电量
            r.Power = ProtoPower.Unknown;
            r.LinkOnline = true;
            r.Valid = true;
            return true;
        }

        private static bool ProbeCherry(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (!s.CanRead || s.InputLen != 65 || s.OutputLen != 65 || s.FeatureLen != 9) return false;

            var f = new byte[9];
            f[1] = 0x82;
            if (!s.SetFeature(f)) return false;

            var resp = new byte[65];
            int n = s.ReadInput(resp, 200);
            if (n < 65) return false;
            return ParseCherryMw5500(resp.AsSpan(0, n), ref r);
        }

        // ── ROG Pelta（CC 12 cmd，定长 64）─────────────────────

        private static bool ParseRogPelta(ReadOnlySpan<byte> f, int command, ref ProtoReading r)
        {
            if (f.Length != 64 || f[0] != 0xCC) return false;

            bool echoed = f[1] == 0x12 && f[2] == command && f[3] == 0x00 && f[4] == 0x00;
            if (command == 0x07 &&
                ((f[1] == 0xFF && f[2] == 0xAA) || (echoed && f[5] == 0xFF && f[6] == 0xAA)))
            {
                r.Asleep = true;
                r.Power = ProtoPower.Sleeping;
                return true;
            }
            if (!echoed) return false;

            if (command == 0x07)
            {
                if (f[6] > 100 && f[6] != 0xFE) return false;
                r.Percent = f[6] == 0xFE ? -1 : f[6];
                r.Valid = true;
                return true;
            }
            if (command != 0x08 || f[5] > 1) return false;

            r.Power = f[5] == 0
                ? ProtoPower.Discharging
                : (r.Percent == 100 ? ProtoPower.Full : ProtoPower.Charging);
            return true;
        }

        private static bool ProbeRogPelta(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.InputLen != 64 || s.OutputLen != 64 || !s.CanRead) return false;

            var f = new byte[64];
            f[0] = 0xCC; f[1] = 0x12; f[2] = 0x07;
            if (!s.WriteInterruptOnly(f)) return false;

            var resp = NewResp(s);
            bool got = false;
            for (int i = 0; i < 5; i++)
            {
                int n = s.ReadInput(resp, 160);
                if (n < 64) continue;
                if (ParseRogPelta(resp.AsSpan(0, n), 0x07, ref r))
                {
                    got = r.Valid || r.Asleep;
                    break;
                }
            }
            if (!got) return false;

            // 08 号只补充充电标志；失败就当「不知道」，不影响已有电量
            if (r.Valid)
            {
                f[2] = 0x08;
                if (s.WriteInterruptOnly(f))
                {
                    for (int i = 0; i < 2; i++)
                    {
                        int n = s.ReadInput(resp, 120);
                        if (n < 64) continue;
                        if (ParseRogPelta(resp.AsSpan(0, n), 0x08, ref r)) break;
                    }
                }
            }
            return true;
        }

        // ── RAWM（分片 JSON 流）────────────────────────────────

        /// <summary>把一帧 RACE 分片接到累加缓冲后面；返回新的有效长度。</summary>
        private static int RawmAppend(ReadOnlySpan<byte> frame, bool wireless, byte[] accum, int len)
        {
            if (frame.Length < 3 || len >= accum.Length) return len;

            var p = frame;
            // 65 字节的无编号报文在 ReadFile 里会多一个 report id 0x00
            if (p.Length >= 65 && p[0] == 0x00) p = p[1..];

            byte header;
            int payloadOffset, avail;
            if (wireless)
            {
                if (p.Length < 3 || p[0] != 0xC0) return len;
                header = p[1];
                payloadOffset = 2;
                avail = p.Length - 2;
            }
            else
            {
                if (p.Length < 2 || p[0] == 0xC0) return len;
                header = p[0];
                payloadOffset = 1;
                avail = p.Length - 1;
            }
            if ((header & 0xC0) != 0x80) return len;

            int chunk = header & 0x3F;
            if (chunk == 0 || chunk > avail) return len;
            if (chunk > accum.Length - len) chunk = accum.Length - len;

            p.Slice(payloadOffset, chunk).CopyTo(accum.AsSpan(len));
            return len + chunk;
        }

        private static bool ParseRawm(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 16) return false;
            string text = Encoding.ASCII.GetString(f);

            int start = text.IndexOf('{');
            if (start < 0) return false;

            int depth = 0, end = -1;
            bool inStr = false, esc = false;
            for (int i = start; i < text.Length; i++)
            {
                char c = text[i];
                if (c == '\0') break;
                if (inStr)
                {
                    if (esc) esc = false;
                    else if (c == '\\') esc = true;
                    else if (c == '"') inStr = false;
                    continue;
                }
                if (c == '"') inStr = true;
                else if (c == '{') depth++;
                else if (c == '}')
                {
                    if (--depth == 0) { end = i + 1; break; }
                }
            }
            if (end <= start) return false;

            string doc = text[start..end];
            if (!TurtlebeachKv(doc, "\"battery\"", out int batt) || batt > 100) return false;

            int charge = 0;
            TurtlebeachKv(doc, "\"chr\"", out charge);

            // dn 只在不是接收器名的时候才有意义
            int dn = doc.IndexOf("\"dn\"", StringComparison.Ordinal);
            if (dn >= 0)
            {
                int q = doc.IndexOf('"', dn + 4);
                if (q >= 0)
                {
                    int q2 = doc.IndexOf('"', q + 1);
                    if (q2 > q)
                    {
                        string name = doc[(q + 1)..q2];
                        if (!name.Contains("Receiver", StringComparison.OrdinalIgnoreCase) && name.Length > 0)
                            r.Name = name;
                    }
                }
            }

            r.Percent = batt;
            r.Power = charge == 2 ? ProtoPower.Full
                    : charge != 0 ? ProtoPower.Charging
                    : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ProbeRawm(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || s.InputLen < 64 || !s.CanRead) return false;

            int olen = s.OutputLen <= 64 ? s.OutputLen : 65;
            bool wired = row.Has(ProtoFlags.Wired);
            int stages = wired ? 1 : 2;

            // 时间戳只是握手用的种子，设备不校验具体值
            ulong stamp = (ulong)DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var resp = NewResp(s);
            var accum = new byte[2048];

            for (int stage = 0; stage < stages; stage++)
            {
                int accumLen = 0;
                var f = new byte[olen];
                int o = olen >= 65 ? 1 : 0;
                if (stage == 1) f[o++] = 0xC0;
                f[o++] = 0x8D; f[o++] = 0x01; f[o++] = 0x0D; f[o++] = 0x03;
                f[o++] = 0x00; f[o++] = 0x00;
                for (int b = 0; b < 8; b++) f[o + b] = (byte)((stamp >> (b * 8)) & 0xFF);

                s.Drain(16);
                if (!s.WriteInterrupt(f)) continue;

                int maxPolls = stage == 0 && stages == 2 ? 8 : 30;
                for (int pi = 0; pi < maxPolls; pi++)
                {
                    var poll = new byte[olen];
                    int po = olen >= 65 ? 1 : 0;
                    if (stage == 1) poll[po++] = 0xC0;
                    poll[po++] = 0x84; poll[po++] = 0x0E; poll[po++] = 0x04;
                    if (!s.WriteInterrupt(poll)) break;

                    int n = s.ReadInput(resp, 45);
                    if (n <= 0) continue;

                    int next = RawmAppend(resp.AsSpan(0, n), stage == 1, accum, accumLen);
                    if (next <= accumLen) continue;

                    // 无线通道有持续心跳，别让轮询无限延长
                    if (stage == 1 && pi + 30 > maxPolls && maxPolls < 160) maxPolls = Math.Min(pi + 30, 160);
                    accumLen = next;
                    if (ParseRawm(accum.AsSpan(0, accumLen), ref r)) return true;
                }
            }
            return false;
        }
    }
}
