using System;
using System.Text;
using static NotchPeninsula.DeviceBattery;

namespace NotchPeninsula
{
    /// <summary>
    /// 独立厂商族的纯解析（83 个变体）。
    ///
    /// <para>这一族的共同点：帧里没有统一的头，每家的「从第几个字节读电量」都不一样，
    /// 而且有大量互相冲突的启发式（同一段字节既可能是电量也可能是 DPI）。所以每个变体
    /// 一条规则，条件写全、写窄；宁可这一轮不报，也不要把 DPI 当电量显示到岛上。</para>
    /// </summary>
    internal static partial class FamilyProbe
    {
        private static bool ParseIndep(ProtoRow row, ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                // ── 内联在 switch 里的那些 ──
                case ProtoVariant.IndepVaxee:
                    if (f.Length < 6 || f[5] > 20) return false;
                    r.Percent = f[5] * 5;
                    r.Estimated = true;
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepNzxt:
                    if (f.Length < 23 || f[0] != 0x4E || f[1] != 0x02 || f[2] != 0x97) return false;
                    if (f[17] > 100) return false;
                    r.Percent = f[17];
                    r.VoltageMv = f[8] | f[9] << 8;
                    r.Power = (f[22] & 0x01) != 0
                        ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepAlienware:
                    if (f.Length < 4 || f[0] != 0x0E || f[1] != 0xA1 || f[2] > 100) return false;
                    r.Percent = f[2];
                    r.Power = f[3] == 0x04
                        ? (f[2] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepMchoseG7:
                {
                    int bas = f.Length >= 11 && f[0] == 0x00 && f[1] == 0xAA ? 1 : 0;
                    var d = f[bas..];
                    if (d.Length < 10 || d[0] != 0xAA || d[1] != 0x30) return false;
                    if (d[8] is 0 or > 100) return false;
                    r.Percent = d[8];
                    r.Power = d[9] != 0
                        ? (d[8] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    if (d[9] != 0) r.Conn = ProtoConn.Wired;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepAudeze:
                    if (f.Length < 7 || f[0] != 0x05 || f[1] != 0x5D || f[4] != 0xD6 || f[5] != 0x0C) return false;
                    if (f[6] > 100) return false;
                    r.Percent = f[6];
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepJblQ910:
                    if (f.Length < 2 || f[0] != 0x08 || f[1] > 100) return false;
                    r.Percent = f[1];
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepDualsense:
                    return ParseDualSense(f, ref r);

                case ProtoVariant.IndepDualshock4:
                    return ParseDualShock4(f, ref r);

                case ProtoVariant.IndepV8bitdo:
                    if (f.Length < 15 || f[0] is not (0x01 or 0x04)) return false;
                    if ((f[14] & 0x7F) > 100) return false;
                    r.Percent = f[14] & 0x7F;
                    r.Power = (f[14] & 0x80) != 0
                        ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepSwitchPro:
                {
                    if (f.Length < 3 || f[0] != 0x30) return false;
                    int hi = (f[2] >> 4) & 0x0F;
                    int step = (hi >> 1) & 0x07;
                    r.Percent = Math.Min(step * 25, 100);
                    r.Estimated = true;
                    r.Power = (hi & 0x01) != 0
                        ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepSteamV2025:
                    if (f.Length < 3 || f[0] != 0x43 || f[2] > 100) return false;
                    r.Percent = f[2];
                    r.Power = f[1] switch
                    {
                        4 => ProtoPower.Full,
                        2 => ProtoPower.Charging,
                        _ => ProtoPower.Discharging
                    };
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepNordicGen:
                    if (f.Length < 10 || f[9] > 100) return false;
                    if (f.Length >= 13 && (f[12] == 0 || f[9] == 0))
                    {
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }
                    r.Percent = f[9];
                    r.Power = f.Length >= 12 && f[11] != 0 ? ProtoPower.Full
                            : f.Length >= 11 && f[10] != 0 ? ProtoPower.Charging
                            : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepMchoseV9:
                {
                    int bas = -1;
                    if (f.Length >= 4 && f[0] == 0x55 && f[1] == 0x65) bas = 1;
                    else if (f.Length >= 5 && f[0] == 0x00 && f[1] == 0x55 && f[2] == 0x65) bas = 2;
                    else if (f.Length >= 3 && f[0] == 0x65) bas = 0;
                    if (bas < 0) return false;

                    var d = f[bas..];
                    int level = d[1];
                    if (level is 0 or > 100) return false;
                    int state = d[2];
                    if (state == 26)
                    {
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }
                    r.Percent = level;
                    r.Power = state switch
                    {
                        4 => ProtoPower.Full,
                        3 => level >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                        _ => ProtoPower.Discharging
                    };
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepMchoseAudioMc:
                {
                    int bas = -1;
                    if (f.Length >= 10 && f[0] == 0x55 && f[1] == 0xAA) bas = 1;
                    else if (f.Length >= 11 && f[0] == 0x00 && f[1] == 0x55 && f[2] == 0xAA) bas = 2;
                    else if (f[0] == 0xAA) bas = 0;
                    if (bas < 0 || f.Length < bas + 9) return false;

                    var d = f[bas..];
                    if (d[0] != 0xAA || d[1] != 0x01) return false;
                    if (d[5] is not (0x01 or 0x04) || d[6] is not (0x0B or 0x22)) return false;
                    int bodyLen = d[3];
                    if (bodyLen < 2 || bas + 7 + bodyLen > f.Length) return false;
                    if (d[7] == 0)
                    {
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }
                    int level = d[8] & 0x7F;
                    if (level is 0 or > 100) return false;
                    r.Percent = level;
                    r.Power = (d[8] & 0x80) != 0
                        ? (level >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepMchoseG7max:
                {
                    int bas = f.Length >= 9 && f[0] == 0x03 ? 1 : 0;
                    if (f.Length < bas + 7) return false;
                    int value = f[bas + 6];
                    int level = value & 0x7F;
                    if (level is 0 or > 100) return false;
                    r.Percent = level;
                    r.Power = (value & 0x80) != 0
                        ? (level >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepLogiAstro:
                    if (f.Length < 9 || f[0] != 0x02 || f[1] != 0x0C || f[4] != 0x06 || f[6] > 100) return false;
                    r.Percent = f[6];
                    r.Power = f[8] != 0
                        ? (f[6] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepAulaGen64:
                {
                    var d = f;
                    if (f.Length >= 6 && f[0] == 0x00 && (f[1] == 0x0D || f[5] <= 100)) d = f[1..];
                    if (d.Length < 5 || d[4] is < 1 or > 100) return false;
                    r.Percent = d[4];
                    r.Power = d[3] != 0
                        ? (d[4] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepV1stplayerNeo108:
                case ProtoVariant.IndepAulaKbdAa:
                {
                    var d = f;
                    if (f.Length >= 28 && f[0] == 0x00 && f[1] == 0x55) d = f[1..];
                    if (d.Length < 27 || d[0] != 0x55 || d[1] != 0x10) return false;
                    var p = d[8..];
                    if (p.Length < 19 || p[17] > 100) return false;
                    r.Percent = p[17];
                    r.Power = p[18] != 0
                        ? (p[17] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepAulaV24gRx:
                {
                    var d = f;
                    if (f[0] != 0x81 && f.Length >= 19 && f[1] == 0x81) d = f[1..];
                    if (d.Length < 18 || d[0] != 0x81) return false;
                    var p = d[3..];
                    if (p.Length < 15 || p[14] > 100) return false;
                    r.Percent = p[14];
                    r.Power = p[13] == 1
                        ? (p[14] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepDareuTg:
                {
                    var d = f;
                    if (f.Length == 65 || ((f[0] & 0x0F) != 2 && f.Length > 64)) d = f[1..];
                    if (d.Length < 10 || (d[0] & 0x0F) != 2) return false;

                    int current = d[7];
                    int max = d[8];
                    int pct;
                    if (max is >= 2 and <= 99 && current <= max) pct = (current * 100 + max / 2) / max;
                    else
                    {
                        if (current > 100) return false;
                        pct = current;
                    }
                    r.Percent = ClampPercent(pct);
                    r.Power = d[6] switch
                    {
                        2 => ProtoPower.Full,
                        1 => r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                        _ => ProtoPower.Discharging
                    };
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepIqunixTexthex:
                    return ParseIqunix(f, ref r);

                case ProtoVariant.IndepMachenikeIton:
                    return ParseMachenikeIton(f, ref r);

                case ProtoVariant.IndepIncottV09:
                    return ParseIncott(f, ref r);

                case ProtoVariant.IndepBekenPush:
                    return ParseBeken(f, ref r);

                case ProtoVariant.IndepBloodyV8k:
                    if (f.Length < 4 || f[0] != 0x06 || f[1] != 0x56) return false;
                    if (f[2] == 0xFF)
                    {
                        r.Offline = true;
                        r.Power = ProtoPower.Offline;
                        r.Valid = true;
                        return true;
                    }
                    if (f[2] > 100) return false;
                    r.Percent = f[2];
                    r.Power = f[3] == 1
                        ? (f[2] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    if (f[3] == 1) r.Conn = ProtoConn.Wired;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepLenovoVoip:
                    if (f.Length < 8 || f[0] != 0x27 || f[1] != 0x01) return false;
                    if (f[2] != 0)
                    {
                        r.Offline = true;
                        r.Power = ProtoPower.Offline;
                        r.Valid = true;
                        return true;
                    }
                    if (f[7] > 100) return false;
                    r.Percent = f[7];
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepLenovoM6x:
                    return ParseLenovoM6x(f, ref r);

                case ProtoVariant.IndepLenovoM6xPro:
                    if (f.Length < 22 || f[0] != 0x0C) return false;
                    if (f[21] == 0)
                    {
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }
                    return SetLevelState(f[18], f[19], ref r);

                case ProtoVariant.IndepLenovoM6xProV8k:
                    if (f.Length < 14 || f[0] != 0x04 || f[3] != 0x1A) return false;
                    if (f[7] >= 0xFE) return false;
                    if (f[8] == 0 && f[9] == 0) return false;
                    return SetLevelState(f[8], f[9], ref r);

                case ProtoVariant.IndepSonyInzoneBuds:
                    return ParseSonyInzone(f, ref r);

                case ProtoVariant.IndepSonyPulse3d:
                    if (f.Length < 5 || f[0] != 0xB0) return false;
                    if ((f[4] & 0x08) == 0)
                    {
                        r.Offline = true;
                        r.Power = ProtoPower.Offline;
                        r.Valid = true;
                        return true;
                    }
                    if (f[3] == 0x80)
                    {
                        r.Percent = 100;
                        r.Estimated = true;
                        r.Power = ProtoPower.Charging;
                        r.Valid = true;
                        return true;
                    }
                    if (f[3] > 100) return false;
                    r.Percent = f[3];
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepDarmosharkNordic:
                    return ParseDarmosharkNordic(f, ref r);

                case ProtoVariant.IndepDarmosharkTelink:
                {
                    var body = f;
                    if (f.Length >= 12 && f[0] == 0x51 && f[1] == 0x06) body = f[1..];
                    if (body.Length < 11 || body[0] != 0x06) return false;
                    if (body[1] != 0x01 && !(body[3] == 0x34 && body[4] == 0x34)) return false;
                    int level = body[10];
                    if (level is 0 or > 100) return false;
                    int state = body.Length >= 12 ? body[11] & 0x03 : 0;
                    r.Percent = level;
                    r.Power = state switch
                    {
                        2 => ProtoPower.Full,
                        1 => level >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                        _ => ProtoPower.Discharging
                    };
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepDarmosharkV2:
                    if (f.Length < 22 || f[0] != 0xB6 || f[1] != 0x05) return false;
                    if ((f[20] & 0x7F) > 100) return false;
                    r.Percent = f[20] & 0x7F;
                    r.Power = (f[20] & 0x80) != 0
                        ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepHecateHeadset:
                case ProtoVariant.IndepHecateTws:
                    return ParseHecate(row, f, ref r);

                case ProtoVariant.IndepHecateMouseV04:
                    if (f.Length < 10 || f[0] != 0x04 || f[3] != 0x1A) return false;
                    if (f[7] is 0xFF or 0xFE) return false;
                    if (f[8] is 0 or > 100 || f[9] > 2) return false;
                    return SetLevelState(f[8], f[9], ref r);

                case ProtoVariant.IndepEdifierEc:
                    return ParseEdifierEc(f, ref r);

                case ProtoVariant.IndepEdifierKbm:
                {
                    if (f.Length < 9 || f[0] != 0x2F || f[1] != 0xBB || f[2] != 0x01 || f[3] != 0x06) return false;
                    int len = f[4] << 8 | f[5];
                    if (len is < 2 or > 57 || 6 + len >= f.Length) return false;
                    if (CrcSum(f, 1, 5 + len) != f[6 + len]) return false;
                    if (f[7] > 100) return false;
                    r.Percent = f[7];
                    r.Power = f[6] switch
                    {
                        1 => f[7] >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                        _ => ProtoPower.Discharging
                    };
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepFlydigiV2:
                    return ParseFlydigi(f, ref r);

                case ProtoVariant.IndepBeitongKp40:
                    if (f.Length < 5 || f[0] != 0x02 || f[1] != 0x15 || f[2] > 100) return false;
                    if (f[4] is not (0x50 or 0x51)) return false;
                    r.Percent = f[2];
                    r.Power = f[4] == 0x51
                        ? (f[2] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepXiaomiM002:
                {
                    int marker = -1;
                    for (int i = 0; i <= 3 && i + 3 < f.Length; i++)
                        if (f[i] == 0x16) { marker = i; break; }
                    if (marker < 0) return false;
                    int charge = f[marker + 2];
                    int level = f[marker + 3];
                    if (charge > 3 || level > 100) return false;
                    r.Percent = level;
                    r.Power = charge == 0 ? ProtoPower.Discharging
                            : level >= 100 ? ProtoPower.Full
                            : ProtoPower.Charging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepSkullcandyRace:
                    return ParseSkullcandy(f, ref r);

                case ProtoVariant.IndepPolyBt600:
                {
                    if (f.Length < 14 || f[0] != 0x07 || f[1] != 0x01 || f[2] != 0x01 || f[3] != 0x10) return false;
                    if (f[5] != 0x02 || f[8] != 0x03 || f[9] != 0x0A || f[10] != 0x1A) return false;
                    int level = f[11];
                    int count = f[12];
                    if (count < 2 || level >= count) return false;
                    r.Percent = ClampPercent(level * 100 / (count - 1));
                    r.Estimated = true;
                    r.Power = f[13] != 0
                        ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepLuna:
                    if (f.Length < 2 || f[0] != 0x04 || f[1] == 0) return false;
                    r.Percent = ClampPercent(RoundDiv((uint)f[1] * 100, 255));
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepSinput:
                    if (f.Length < 3 || f[0] != 0x01) return false;
                    if (f[1] == 3)
                    {
                        r.Percent = 100;
                        r.Power = ProtoPower.Full;
                        r.Valid = true;
                        return true;
                    }
                    if (f[1] is not (2 or 4) || f[2] is < 1 or > 100) return false;
                    r.Percent = f[2];
                    r.Power = f[1] == 2 ? ProtoPower.Charging : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepValkyriePar:
                    if (f.Length < 7 || f[0] != 0x03 || f[2] != 0x00 || f[4] != 0x02) return false;
                    if ((f[6] & 0x7F) is 0 or > 100) return false;
                    r.Percent = f[6] & 0x7F;
                    r.Power = (f[6] & 0x80) != 0
                        ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepEweadnFreq:
                    return ParseEweadnFreq(f, ref r);

                case ProtoVariant.IndepVgnYjx:
                    return ParseVgnYjx(f, ref r);

                case ProtoVariant.IndepIkfV11ProV2:
                {
                    if (f.Length < 12 || f[0] != 0x03 || f[1] != 0x55 || f[2] != 0x80 || f[3] != 0x00) return false;
                    int len = f[4] | f[5] << 8;
                    if (len < 6 || len > f.Length - 6 || f[6] != 0xFF) return false;
                    if (len != f[8] + 4 || f[5 + len] != 0xAA) return false;

                    var cmd = f[9..];
                    int cmdLen = f[8];
                    if (cmdLen >= 3 && cmd[0] == 0xFA) { cmd = cmd[1..]; cmdLen--; }
                    if (cmdLen < 2 || cmd[0] != 0x0C || cmd[1] > 100) return false;

                    r.Percent = cmd[1];
                    r.Power = ProtoPower.Unknown;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepEweadnYdx:
                    if (f.Length < 6 || f[0] != 0x04) return false;
                    if (f[1] == 0)
                    {
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }
                    return SetLevelState(f[4], f[5], ref r);

                case ProtoVariant.IndepChaosM2:
                    if (f.Length >= 3 && f[0] == 0x02 && f[1] == 0x03 && f[2] is >= 1 and <= 100)
                    {
                        r.Percent = f[2];
                        r.Power = ProtoPower.Discharging;
                        r.Valid = true;
                        return true;
                    }
                    if (f.Length >= 4 && f[0] == 0x02 && f[1] == 0x02 && (f[2] | f[3]) != 0 && r.Conn == ProtoConn.Wired)
                    {
                        r.Percent = -1;
                        r.Power = ProtoPower.Charging;
                        r.Valid = true;
                        return true;
                    }
                    return false;

                case ProtoVariant.IndepLangtuV20:
                {
                    var d = f;
                    if (f.Length >= 5 && f[0] == 0x00 && f[1] == 0x20) d = f[1..];
                    if (d.Length < 4 || d[0] != 0x20 || d[1] != 0x01 || d[2] != 0x00 || d[3] == 0) return false;
                    bool lenient = row.Brand.Contains("Valkyrie", StringComparison.OrdinalIgnoreCase)
                                   || row.Brand.Contains("XINMENG", StringComparison.OrdinalIgnoreCase);
                    if (lenient && d[3] > 100) return false;
                    r.Percent = Math.Min((int)d[3], 100);
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepAulaG9:
                {
                    var d = f;
                    if (f.Length >= 10 && f[0] == 0x00 && f[1] == 0xAB) d = f[1..];
                    if (d.Length < 9 || d[0] != 0xAB || d[1] != 0x47 || d[2] != 0x4D) return false;
                    if (d[6] > 100 || d[8] is 0 or > 3) return false;
                    r.Percent = d[6];
                    r.Power = d[8] switch
                    {
                        3 => ProtoPower.Full,
                        1 => r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                        _ => ProtoPower.Discharging
                    };
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepAulaSc900:
                    if (f.Length < 3 || f[0] != 0x09) return false;
                    if ((f[2] >> 4) >= 6 || (f[2] & 0x0F) > 6) return false;
                    if ((f[1] & 0x7F) > 100) return false;
                    r.Percent = f[1] & 0x7F;
                    r.Power = (f[1] & 0x80) != 0
                        ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepRawmJson:
                    return ParseRawmJson(f, ref r);

                case ProtoVariant.IndepDeluxM618:
                {
                    if (f.Length < 10 || f[0] != 0x04) return false;
                    if (row.Vid == 0x320F && row.Pid == 0x2260 && f.Length == 64 &&
                        f[1] == 0 && f[2] == 0 && f[3] == 0x50 && f[4] == 0x06)
                    {
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }
                    if (f[3] != 0x1A) return false;
                    if (f[8] == 0)
                    {
                        r.Offline = true;
                        r.Power = ProtoPower.Offline;
                        r.Valid = true;
                        return true;
                    }
                    int level = Math.Min((int)f[8], 100);
                    r.Percent = level;
                    r.Power = f[9] != 0
                        ? (level >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepBycomboG5ms:
                    if (f.Length < 9 || f[0] != 0x09 || f[2] != 0x09) return false;
                    if (f[8] is < 1 or > 100) return false;
                    r.Percent = f[8];
                    r.Power = r.Conn == ProtoConn.Wired || row.Has(ProtoFlags.Wired)
                        ? (f[8] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepXiberiaK03s:
                    if (f.Length < 15 || f[0] != 0x55 || f[1] != 0x10 || f[2] != 0x01) return false;
                    if (f[4] > 2 || f[13] > 1 || f[14] > 0x10) return false;
                    if (f[4] == 0)
                    {
                        r.Offline = true;
                        r.Power = ProtoPower.Offline;
                        r.Valid = true;
                        return true;
                    }
                    if ((f[7] & 0x7F) > 100) return false;
                    r.Percent = f[7] & 0x7F;
                    r.Power = ProtoPower.Unknown;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepNuphyWh80:
                {
                    var d = f;
                    if (f.Length == 65 && f[0] == 0x00 && f[1] == 0xAA) d = f[1..];
                    if (d.Length != 64 || d[0] != 0xAA || d[1] != 0x05 || d[2] != 0x00) return false;
                    if (d[4] != 0x01 || d[5] != 0x20 || d[6] != 0x00 || d[7] != 0x00) return false;
                    if (CrcSum(d, 4, 63) != d[3]) return false;
                    if ((d[8] & 0x7F) > 100) return false;
                    r.Percent = d[8] & 0x7F;
                    r.Estimated = true;
                    r.Power = (d[8] & 0x80) != 0
                        ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepRoccatSyn:
                    return ParseRoccatSyn(f, ref r);

                case ProtoVariant.IndepIcarusV2:
                    if (f.Length < 14 || f[0] != 0x06 || f[1] != 0x05 || f[2] != 0x26) return false;
                    if (f[13] > 100) return false;
                    r.Percent = f[13];
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepAjazzNearlink:
                    if (f.Length < 8 || f[0] != 0x06 || f[1] != 0xFA || f[2] != 0x03 || f[5] != 0x03) return false;
                    if (f[6] > 100 || f[7] > 1) return false;
                    r.Percent = f[6];
                    r.Power = f[7] == 1
                        ? (f[6] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepAkgN9:
                {
                    if (f.Length < 12 || f[0] != 0x07) return false;
                    int end = Math.Min(3 + f[1], f.Length);
                    int level = -1;
                    for (int i = 3; i + 8 < end; i++)
                    {
                        if (f[i] != 0x05 || f[i + 1] != 0x5D || f[i + 2] != 0x05 || f[i + 3] != 0x00 ||
                            f[i + 4] != 0xD6 || f[i + 5] != 0x0C || f[i + 6] != 0x00) continue;
                        if (f[i + 8] <= 100) level = f[i + 8];
                    }
                    if (level < 0) return false;
                    r.Percent = level;
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepArbiterAkitsu:
                {
                    int status, charge, level;
                    if (f.Length >= 9 && f[4] == 0x02 && f[6] == 0x83)
                    {
                        status = f[1]; charge = f[7]; level = f[8];
                    }
                    else if (f.Length >= 8 && f[3] == 0x02 && f[5] == 0x83)
                    {
                        status = f[0]; charge = f[6]; level = f[7];
                    }
                    else return false;

                    if (status == 0xA0)
                    {
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }
                    if (status is not (0xA1 or 0xA2) || level > 100) return false;
                    r.Percent = level;
                    r.Power = charge == 0x01
                        ? (level >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.LinkOnline = true;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepXiberiaK03sBlk:
                    if (f.Length != 64 || f[0] != 0x55 || f[1] != 0x65 || f[2] > 100) return false;
                    if (f[3] == 0x02)
                    {
                        r.Percent = f[2];
                        r.Power = ProtoPower.Discharging;
                        r.Valid = true;
                        return true;
                    }
                    if (f[3] == 0x00 && f[2] > 1)
                    {
                        r.Percent = f[2];
                        r.Power = ProtoPower.Charging;
                        r.Asleep = true;
                        r.Valid = true;
                        return true;
                    }
                    return false;

                case ProtoVariant.IndepHyperxHasteOg:
                {
                    var d = f;
                    if (f.Length == 65 && f[0] == 0x00) d = f[1..];
                    else if (f.Length != 64) return false;
                    if (d.Length < 6 || d[0] != 0x51 || d[1] != 0x00) return false;
                    if (d[4] is < 1 or > 100 || d[5] > 2) return false;
                    r.Percent = d[4];
                    r.Power = d[5] switch
                    {
                        2 => ProtoPower.Full,
                        1 => ProtoPower.Charging,
                        _ => ProtoPower.Discharging
                    };
                    r.LinkOnline = true;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepMachenikeL7:
                {
                    if (f.Length != 21 || f[0] != 0x51 || f[1] != 0x06) return false;
                    if (f[4] != 0x8A || f[5] != 0x24 || f[6] != 0x4E || f[7] != 0xFF) return false;
                    bool cable = r.Conn == ProtoConn.Wired || row.Has(ProtoFlags.Wired);
                    if ((f[10] & 0x07) != (cable ? 0 : 1)) return false;
                    bool connected = cable || (f[10] & 0x08) != 0;
                    if (!connected)
                    {
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }
                    if (f[11] > 100 || f[12] > 1) return false;
                    r.Percent = f[11];
                    r.Power = f[12] == 1
                        ? (f[11] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.LinkOnline = true;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepV8bitdoRetro87:
                    if (f.Length < 11 || f[0] != 0x02 || f[1] != 0x04) return false;
                    if (f[2] == 0xC0)
                    {
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }
                    if (f[2] != 0x03 || f[3] != 0x0A || f[10] > 100) return false;
                    r.Percent = f[10];
                    r.Power = r.Conn == ProtoConn.Wired
                        ? (f[10] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.LinkOnline = true;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepV8bitdoRetro108:
                    if (f.Length < 33 || f[0] is not (0xB1 or 0x54) || f[1] != 0x06 || f[11] > 100) return false;
                    r.Percent = f[11];
                    r.Power = r.Conn == ProtoConn.Wired
                        ? (f[11] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.LinkOnline = true;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepMs4000:
                    if (f.Length < 32 || f[0] != 0x21 || f[5] != 0x26 || f[6] != 0x06) return false;
                    if (f[1] == 0x00)
                    {
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }
                    if (f[1] != 0x04 || f[2] > 100) return false;
                    r.Percent = f[2];
                    r.Power = ProtoPower.Discharging;
                    r.LinkOnline = true;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepAlienwareAw920h:
                {
                    if (f.Length < 14 || f[0] != 0x07 || f[1] != 0xC0 || f[2] != 0x0A || f[3] != 0x09) return false;
                    if (CrcXor(f, 3, 12) != f[13] || f[6] == 0) return false;
                    int level = f[8] == 1 ? f[11] : f[6];
                    if (level > 100) return false;
                    r.Percent = level;
                    r.Power = f[7] == 1
                        ? (level >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.LinkOnline = true;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepSprimePm1:
                {
                    if (f.Length < 13 || f[0] != 0x05 || f[1] != 0x15 || f[9] > 100) return false;
                    bool connected = r.Conn == ProtoConn.Wired || f[12] != 0;
                    if (!connected || f[9] == 0)
                    {
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }
                    bool full = f[11] != 0;
                    r.Percent = full ? 100 : f[9];
                    r.Power = full ? ProtoPower.Full
                            : f[10] != 0 ? ProtoPower.Charging
                            : ProtoPower.Discharging;
                    r.LinkOnline = true;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepAstroLegacy:
                    if (f.Length < 4 || f[0] != 0x02 || f[1] != 0x02) return false;
                    if ((f[3] & 0x7F) > 100) return false;
                    r.Percent = f[3] & 0x7F;
                    r.Power = (f[3] & 0x80) != 0
                        ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepMsiGm41:
                    if (f.Length < 7 || f[0] != 0xA0 || f[2] != 0x07) return false;
                    r.Percent = ClampPercent((f[1] * 51 + 1760 + 50) / 100);
                    r.Estimated = true;
                    if (r.Percent <= 0)
                    {
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepMchoseBlk:
                    if (f.Length != 64 || f[0] != 0x55 || f[1] != 0x65) return false;
                    if (f[3] == 0x1A)
                    {
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }
                    if (f[2] > 100 || f[3] is not (0x02 or 0x03 or 0x04)) return false;
                    r.Percent = f[2];
                    r.Power = f[3] switch
                    {
                        4 => ProtoPower.Full,
                        3 => f[2] >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                        _ => ProtoPower.Discharging
                    };
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepAulaA7pro:
                    if (f.Length != 64 || f[0] != 0x55 || f[1] != 0x65 || f[2] > 100) return false;
                    if (f[3] is not (0x00 or 0x02)) return false;
                    r.Percent = f[2];
                    r.Power = f[3] == 0x00
                        ? (f[2] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepNiceboyMw400:
                {
                    if (f.Length < 7 || f[0] != 0x05 || f[2] != 0xFA || f[3] != 0x48) return false;
                    if ((f[4] | f[5] | f[6]) == 0)
                    {
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }
                    int mv = (f[4] | f[5] << 8) * 990 / 240;
                    r.VoltageMv = mv;
                    r.Percent = mv >= 4200 ? 100 : mv >= 4100 ? 90 : mv >= 4000 ? 80
                              : mv >= 3900 ? 70 : mv >= 3800 ? 60 : mv >= 3700 ? 50
                              : mv >= 3500 ? 40 : mv >= 3400 ? 30 : mv >= 3200 ? 20 : 10;
                    r.Estimated = true;
                    r.Power = f[6] != 0
                        ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }

                case ProtoVariant.IndepFantechRaigor:
                    if (f.Length != 8 || f[0] != 0xB5) return false;
                    int fLevel = -1;
                    if (f[1] == 0x05 && f[2] == 0x94 && f[3] == 0x04) fLevel = f[6];
                    else if (f[1] == 0x67) fLevel = f[7];
                    if (fLevel is < 0 or > 100) return false;
                    r.Percent = fLevel;
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepV8bitdoUlt2:
                    if (f.Length < 19 || f[0] != 0x02 || f[1] != 0x04) return false;
                    if (f[2] == 0xC0)
                    {
                        r.Asleep = true;
                        r.Power = ProtoPower.Sleeping;
                        r.Valid = true;
                        return true;
                    }
                    if (f[4] != 0x21 || f[5] != 0x01) return false;
                    if ((f[18] & 0x7F) is 0 or > 100) return false;
                    r.Percent = f[18] & 0x7F;
                    r.Power = (f[18] & 0x80) != 0 && r.Percent < 100
                        ? ProtoPower.Charging
                        : ProtoPower.Discharging;
                    r.LinkOnline = true;
                    r.Valid = true;
                    return true;

                case ProtoVariant.IndepLeadjoyXeno:
                    return ParseLeadjoy(f, ref r);

                default:
                    return ParseIndepExtra(row, f, ref r);
            }
        }

        /// <summary>level + state（2=满，1=充，0=放）的通用三元组。</summary>
        private static bool SetLevelState(int level, int state, ref ProtoReading r)
        {
            if (level > 100 || state is < 0 or > 2) return false;
            r.Percent = level;
            r.Power = state switch
            {
                2 => ProtoPower.Full,
                1 => level >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                _ => ProtoPower.Discharging
            };
            r.Valid = true;
            return true;
        }

        private static bool ParseDualSense(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            int at;
            if (f.Length >= 54 && f[0] == 0x01) at = 53;
            else if (f.Length >= 55 && f[0] == 0x31) { at = 54; r.Conn = ProtoConn.Bt; }
            else return false;

            int b = f[at];
            int level = b & 0x0F;
            int state = (b >> 4) & 0x0F;
            if (state > 2) return false;

            r.Percent = state == 2 ? 100 : ClampPercent(level * 10 + 5);
            r.Estimated = true;
            r.Power = state switch
            {
                2 => ProtoPower.Full,
                1 => ProtoPower.Charging,
                _ => ProtoPower.Discharging
            };
            r.Valid = true;
            return true;
        }

        private static bool ParseDualShock4(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length >= 32 && f[0] == 0x01)
            {
                if (r.Conn == ProtoConn.Dongle24G && (f[31] & 0x04) != 0)
                {
                    r.Asleep = true;
                    r.Power = ProtoPower.Sleeping;
                    r.Valid = true;
                    return true;
                }
                return Ds4Value(f[30], wired: (f[30] & 0x10) != 0, ref r);
            }
            if (f.Length >= 34 && f[0] == 0x11)
            {
                r.Conn = ProtoConn.Bt;
                return Ds4Value(f[32], wired: false, ref r);
            }
            return false;
        }

        private static bool Ds4Value(int b, bool wired, ref ProtoReading r)
        {
            int level = b & 0x0F;
            r.Estimated = true;

            if (wired)
            {
                if (level is 11 or 12 or 13) { r.Percent = 100; r.Power = ProtoPower.Full; r.Valid = true; return true; }
                if (level == 10) { r.Percent = 100; r.Power = ProtoPower.Charging; r.Valid = true; return true; }
                if (level is 14 or 15) return false;
                r.Percent = level * 10 + 5;
                r.Power = ProtoPower.Charging;
                r.Valid = true;
                return true;
            }

            if (level > 10) return false;
            r.Percent = level < 10 ? level * 10 + 5 : 100;
            r.Power = ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseIqunix(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            Span<char> text = stackalloc char[Math.Min(f.Length, 256)];
            int n = 0;
            foreach (byte b in f)
            {
                if (n >= text.Length) break;
                text[n++] = b is 0 or 13 or 10 ? ' ' : (char)b;
            }

            var tokens = new System.Collections.Generic.List<string>(8);
            foreach (var part in new string(text[..n]).Split(' ', StringSplitOptions.RemoveEmptyEntries))
            {
                tokens.Add(part);
                if (tokens.Count >= 16) break;
            }
            if (tokens.Count < 3) return false;

            int at = -1;
            for (int i = 0; i + 2 < tokens.Count; i++)
            {
                if (tokens[i].Equals("55", StringComparison.OrdinalIgnoreCase) &&
                    tokens[i + 1].Equals("65", StringComparison.OrdinalIgnoreCase))
                {
                    at = i + 2;
                    break;
                }
            }
            if (at < 0) return false;

            string third = tokens[at];
            if (third.Equals("FE", StringComparison.OrdinalIgnoreCase))
            {
                r.Offline = true;
                r.Power = ProtoPower.Offline;
                r.Valid = true;
                return true;
            }
            if (third.Equals("FF", StringComparison.OrdinalIgnoreCase)) return false;

            if (!int.TryParse(third, System.Globalization.NumberStyles.HexNumber, null, out int pct)) return false;
            if (pct is < 0 or > 100) return false;

            string state = at + 2 < tokens.Count ? tokens[at + 2] : "";
            r.Percent = pct;
            r.Power = state.Equals("03", StringComparison.OrdinalIgnoreCase) ? ProtoPower.Charging
                    : state.Equals("04", StringComparison.OrdinalIgnoreCase) ? ProtoPower.Full
                    : ProtoPower.Discharging;
            if (r.Power == ProtoPower.Full) r.Percent = 100;
            r.Valid = true;
            return true;
        }

        private static bool ParseMachenikeIton(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            var p = f;
            if (f.Length >= 4 && f[0] == 0xA1) p = f[1..];

            if (p.Length >= 5 && p[0] == 0x50)
            {
                int ws = p[1];
                if (ws == 0)
                {
                    r.Offline = true;
                    r.Power = ProtoPower.Offline;
                    r.Valid = true;
                    return true;
                }
                if (ws == 2) { r.Conn = ProtoConn.Wired; r.Power = ProtoPower.Charging; }

                int bat = -1;
                if (p[2] == 0x03)
                {
                    int end = Math.Min(p.Length, 4 + p[3]);
                    if (end >= 8 && p[4] == 0x02 && p[5] == 0x04 && p[6] == 0x25) bat = p[7];
                    if (bat < 0)
                        for (int i = 4; i + 2 < end; i++)
                            if (p[i] == 0x02 && p[i + 1] == 0x25) { bat = p[i + 2]; break; }
                    if (bat < 0)
                        for (int i = 4; i + 1 < end; i++)
                            if (p[i] == 0x25 && (p[i + 1] == 0xBC || p[i + 1] is >= 1 and <= 100)) { bat = p[i + 1]; break; }
                }

                if (bat == 0xBC)
                {
                    r.Percent = 100;
                    r.Estimated = true;
                    r.Power = ProtoPower.Charging;
                    r.Valid = true;
                    return true;
                }
                if (bat is >= 1 and <= 100)
                {
                    r.Percent = bat;
                    r.Power = ws == 2
                        ? (bat >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                        : ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }
                if (ws == 2)
                {
                    r.Percent = 100;
                    r.Estimated = true;
                    r.Power = ProtoPower.Charging;
                    r.Valid = true;
                    return true;
                }
                return false;
            }

            if (p.Length >= 3 && p[0] == 0x02)
            {
                int bat = -1;
                if (p[1] == 0x25) bat = p[2];
                else
                    for (int i = 0; i + 2 < p.Length; i++)
                        if (p[i] == 0x02 && p[i + 1] == 0x25) { bat = p[i + 2]; break; }

                if (bat is >= 1 and <= 100)
                {
                    r.Percent = bat;
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }
                if (bat == 0xBC)
                {
                    r.Percent = 100;
                    r.Estimated = true;
                    r.Power = ProtoPower.Charging;
                    r.Valid = true;
                    return true;
                }
            }
            return false;
        }

        private static bool ParseIncott(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 3 || f[0] != 0x09) return false;

            if (f[1] == 0x89 && f.Length >= 9 && f[8] == 0x5A)
            {
                if ((f[2] & 0x7F) > 100) return false;
                r.Percent = f[2] & 0x7F;
                r.Power = (f[2] & 0x80) != 0
                    ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                    : ProtoPower.Discharging;
                if (f[3] == 2) r.Conn = ProtoConn.Wired;
                r.Valid = true;
                return true;
            }

            var d = f[1..];
            if (d.Length >= 7 && d[0] <= 1 && d[1] is >= 1 and <= 100 && d[2] <= 5 && d[3] <= 6 &&
                d[5] == 0 && d[6] == 0)
            {
                r.Percent = d[1];
                r.Power = d[0] == 1
                    ? (d[1] >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                    : ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }

            if ((d[0] & 0x7F) is 0 or > 100) return false;
            r.Percent = d[0] & 0x7F;
            r.Power = (d[0] & 0x80) != 0
                ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseBeken(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 5 || f[0] != 0x03 || f[2] is not (0x40 or 0x41)) return false;

            int device = f[1];
            int sub = f[3];
            int raw = f[4];

            int level;
            if (device == 0x10)
            {
                if (raw is < 1 or > 10) return false;
                level = raw * 10;
                r.Estimated = true;
            }
            else if (device == 0x85 && raw is >= 1 and <= 10)
            {
                level = raw * 10;
                r.Estimated = true;
            }
            else if (sub == 0x02 && device != 0x4E) level = 100;
            else if (raw is >= 1 and <= 100) level = raw;
            else return false;

            bool charging = sub is 0x02 or 0x03 or 0x80;
            bool full = sub == 0x02 && device != 0x4E;

            if (!charging && device != 0x10 && f.Length >= 8 && (f[5] | f[6] | f[7]) != 0) charging = true;

            r.Percent = level;
            r.Power = full ? ProtoPower.Full
                    : charging ? (level >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                    : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseLenovoM6x(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            var buf = f;
            if (f.Length >= 6 && f[0] == 0x00 &&
                ((f.Length >= 33 && f[1] is 0x10 or 0xC0) || (f.Length >= 7 && f[1] == 0xC0)))
                buf = f[1..];

            int online, level, charge;
            if (buf[1] == 0x00)
            {
                if (buf.Length < 32 || buf[14] > 1) return false;
                online = buf[14]; level = buf[13]; charge = buf[12];
            }
            else if (buf[1] == 0xC0)
            {
                if (buf.Length < 6) return false;
                online = buf[1]; level = buf[2]; charge = buf[3];
            }
            else return false;

            if (online == 0)
            {
                r.Asleep = true;
                r.Power = ProtoPower.Sleeping;
                r.Valid = false;
                return true;
            }
            if (level > 100 || (level == 0 && charge == 0) || charge > 2) return false;

            r.Percent = level;
            r.Power = charge switch
            {
                2 => ProtoPower.Full,
                1 => level >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                _ => ProtoPower.Discharging
            };
            r.Valid = true;
            return true;
        }

        private static bool ParseSonyInzone(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length >= 16 && f[0] == 0x02 && f[2] == 0x04)
            {
                if (f[3] == 0xFF && f[6] == 0x96 && f[7] == 0xC3 && f[8] == 0x14 &&
                    f[9] == 0x04 && f[10] is 0x10 or 0x20 && f[4] >= 11)
                {
                    int paramLen = f[4] - 9;
                    int checkIdx = 13 + paramLen;
                    if (checkIdx >= f.Length) return false;
                    if (CrcSum(f, 5, checkIdx - 1) != f[checkIdx]) return false;

                    if (paramLen >= 6)
                    {
                        int left = f[14], right = f[16];
                        bool la = left <= 100, ra = right <= 100;
                        if (!la && !ra)
                        {
                            if (left == 0xFF && right == 0xFF)
                            {
                                r.Offline = true;
                                r.Power = ProtoPower.Offline;
                                r.Valid = true;
                                return true;
                            }
                            return false;
                        }
                        r.Percent = la && ra ? Math.Min(left, right) : la ? left : right;
                        r.Power = ProtoPower.Discharging;
                        r.Valid = true;
                        return true;
                    }

                    if (f[14] == 0xFF)
                    {
                        r.Offline = true;
                        r.Power = ProtoPower.Offline;
                        r.Valid = true;
                        return true;
                    }
                    if (f[14] > 100) return false;
                    r.Percent = f[14];
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }
            }

            // 旧被动帧：sum 校验 buf[19]==buf[14]+buf[16]+117
            if (f.Length >= 20 && f[1] == 0x12)
            {
                if (f[19] != (byte)(f[14] + f[16] + 117)) return false;
                int left = f[16], right = f[14];
                if (left > 100 || right > 100) return false;
                r.Percent = Math.Min(left, right);
                r.Power = ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }
            return false;
        }

        private static bool ParseDarmosharkNordic(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            var d = f;
            if (f.Length >= 13 && f[0] == 0x00 && (f[1] & 0x3F) == 0x01 && f[4] == 0x01) d = f[1..];
            if (d.Length < 12 || (d[0] & 0x3F) != 0x01 || d[3] != 0x01) return false;

            bool v2 = (d[6], d[7]) switch
            {
                (0x15, 0x19) or (0x2D, 0x36) or (0xDA, 0x0B) or (0x8A, 0x24) or (0x34, 0x34) => true,
                _ => d[6] > 100 && d[11] <= 100 || (d[6] == 0 && d[10] <= 3 && d[11] is >= 1 and <= 100)
            };

            int level = v2 ? d[11] : d[6];
            if (level > 100) return false;
            if (level == 0 && (!v2 || d[10] == 0)) return false;

            int rawState = v2 ? d[10] : d[5];
            if (rawState == 3) rawState = 0;

            r.Percent = level;
            r.Power = rawState switch
            {
                2 => ProtoPower.Full,
                1 => level >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                _ => ProtoPower.Discharging
            };
            r.Valid = true;
            return true;
        }

        private static bool ParseHecate(ProtoRow row, ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (row.Variant == ProtoVariant.IndepHecateTws)
            {
                if (f.Length < 8 || f[0] != 0xD0 || f[1] != 0x35 || f[2] != 0xBB) return false;
                if (f[3] < 3 || f[4] > 1) return false;

                int mask = f[5];
                int a = (mask & 0x01) != 0 && (f[6] & 0x7F) <= 100 ? f[6] & 0x7F : -1;
                int b = (mask & 0x02) != 0 && (f[7] & 0x7F) <= 100 ? f[7] & 0x7F : -1;

                if ((mask & 0x03) == 0 || (a < 0 && b < 0))
                {
                    r.Offline = true;
                    r.Power = ProtoPower.Offline;
                    r.Valid = true;
                    return true;
                }

                bool charging = (f[6] & 0x80) != 0 || (f[7] & 0x80) != 0;
                r.Percent = a < 0 ? b : b < 0 ? a : Math.Min(a, b);
                r.Power = charging
                    ? (r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                    : ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }

            if (f.Length < 7 || f[0] is not (0xD0 or 0xE0) || f[1] != 0x35 || f[2] != 0xBB) return false;
            int payload = f[3];
            int cmd = f[4];

            if (cmd == 0x00 && payload >= 3)
            {
                if (f[0] == 0xD0 && f[5] != 0x01)
                {
                    r.Offline = true;
                    r.Power = ProtoPower.Offline;
                    r.Valid = true;
                    return true;
                }
                if (f[6] > 100) return false;
                int charge = payload >= 4 && f.Length >= 8 ? f[7] : 0;
                r.Percent = f[6];
                r.Power = charge switch
                {
                    2 => ProtoPower.Full,
                    1 => f[6] >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                    _ => ProtoPower.Discharging
                };
                if (f[0] == 0xE0) r.Conn = ProtoConn.Wired;
                r.Valid = true;
                return true;
            }

            if (cmd == 0x01 && payload >= 3)
            {
                if (f[5] > 100) return false;
                r.Percent = f[5];
                r.Power = f[6] switch
                {
                    2 => ProtoPower.Full,
                    1 => f[5] >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                    _ => ProtoPower.Discharging
                };
                if (f[0] == 0xE0) r.Conn = ProtoConn.Wired;
                r.Valid = true;
                return true;
            }
            return false;
        }

        private static bool ParseEdifierEc(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            // 有效载荷的加密方式由设备侧决定（0x10 异或 A5 / 0x30 取反 / 0x00 明文），
            // 三种都试一遍，谁能解出合法电量就用谁。
            return ParseEdifierEcMode(f, 0x10, ref r)
                || ParseEdifierEcMode(f, 0x00, ref r)
                || ParseEdifierEcMode(f, 0x30, ref r);
        }

        private static bool ParseEdifierEcMode(ReadOnlySpan<byte> f, int enc, ref ProtoReading r)
        {
            if (f.Length < 8 || f[0] != 0x2F || f[1] != 0xBB || f[2] != 0xEC) return false;
            int cmd = f[3];
            if (cmd is not (0xD0 or 0xF2)) return false;

            int len = f[4] << 8 | f[5];
            if (len is < 1 or > 57 || 6 + len >= f.Length) return false;
            if (CrcSum(f, 1, 5 + len) != f[6 + len]) return false;

            Span<byte> dec = stackalloc byte[Math.Min(len, 64)];
            for (int i = 0; i < dec.Length; i++)
            {
                byte b = f[6 + i];
                dec[i] = enc switch
                {
                    0x10 => (byte)(b ^ 0xA5),
                    0x30 => (byte)~b,
                    _ => b
                };
            }

            if (cmd == 0xD0)
            {
                if (dec[0] > 100) return false;
                r.Percent = dec[0];
                r.Power = ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }

            if (len < 5) return false;
            int level;
            if (dec[3] is >= 1 and <= 100) level = dec[3];
            else
            {
                int left = dec[1] <= 100 ? dec[1] : -1;
                int right = dec[2] <= 100 ? dec[2] : -1;
                if (left < 0 && right < 0) return false;
                level = left < 0 ? right : right < 0 ? left : Math.Min(left, right);
            }

            r.Percent = level;
            r.Power = dec[4] == 1
                ? (level >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseFlydigi(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            var p = f;
            if (f.Length == 0 || f[0] != 0x5A) p = f.Length > 1 ? f[1..] : f;
            if (p.Length < 17 || p[0] != 0x5A || p[1] != 0xA5 || p[2] != 0x01) return false;

            int idx = p[5] == 0 && p[4] != 0 ? 4 : 5;
            if (idx + 7 > p.Length) return false;
            int device = p[idx];
            if (device == 0) return false;

            int state = (p[idx + 6] >> 4) & 0x0F;
            int step = p[idx + 6] & 0x0F;
            bool apex6 = device is 149 or 150 or 152;
            if (state > 2 || step > (apex6 ? 10 : 5)) return false;

            r.Percent = state == 2 ? 100 : ClampPercent(step * (apex6 ? 10 : 20));
            r.Estimated = true;
            r.Power = state switch
            {
                2 => ProtoPower.Full,
                1 => r.Percent >= 100 ? ProtoPower.Full : ProtoPower.Charging,
                _ => ProtoPower.Discharging
            };
            r.Valid = true;
            return true;
        }

        private static bool ParseSkullcandy(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 9) return false;

            int start = f[0] == 0x07 ? 3 : 0;
            for (int i = start; i + 8 < f.Length; i++)
            {
                if (f[i] != 0x05) continue;
                int type = f[i + 1];
                int len = f[i + 2] | f[i + 3] << 8;
                int op = f[i + 4] | f[i + 5] << 8;
                if (type == 0x5D && op == 0x0CD6 && len >= 5 && f[i + 6] == 0x00 && f[i + 8] <= 100)
                {
                    r.Percent = f[i + 8];
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
                }
            }

            for (int i = 0; i + 8 < f.Length; i++)
            {
                if (f[i] != 0x05 || f[i + 1] != 0x5D || f[i + 2] != 0x05 || f[i + 3] != 0x00 ||
                    f[i + 4] != 0xD6 || f[i + 5] != 0x0C || f[i + 6] != 0x00) continue;
                if (f[i + 8] > 100) continue;
                r.Percent = f[i + 8];
                r.Power = ProtoPower.Discharging;
                r.Valid = true;
                return true;
            }
            return false;
        }

        private static bool ParseEweadnFreq(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            int level, charge;
            if (f.Length >= 11 && f[0] == 0x00 && f[1] is 0xAA or 0x55 or 0xF0 && f[2] == 0x30)
            {
                level = f[9]; charge = f[10];
            }
            else if (f.Length >= 12 && f[0] == 0x00 && f[2] is 0xAA or 0x55 or 0xF0 && f[3] == 0x30)
            {
                level = f[10]; charge = f[11];
            }
            else if (f.Length >= 10 && f[1] == 0x30)
            {
                level = f[8]; charge = f[9];
            }
            else if (f[0] == 0x30)
            {
                level = f[7]; charge = f[8];
            }
            else return false;

            if (level is 0 or > 100) return false;
            r.Percent = level;
            r.Power = charge is >= 1 and <= 2
                ? (level >= 100 ? ProtoPower.Full : ProtoPower.Charging)
                : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseVgnYjx(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            if (f.Length < 10 || f[0] != 0x00) return false;

            if (f[2] == 0xED)
            {
                bool linked = f[9] > 1;
                r.LinkOnline = linked;
                if (!linked)
                {
                    r.Asleep = true;
                    r.Power = ProtoPower.Sleeping;
                    r.Valid = true;
                }
                else r.Valid = true;
                return true;
            }

            if (f.Length >= 11 && f[2] == 0xFA && f[9] == 0xD0)
            {
                if (f[10] > 100) return false;
                r.Percent = f[10];
                r.LinkOnline = true;
                r.Valid = true;
                return true;
            }

            if (f[2] == 0x30)
            {
                if (f[10] == 1)
                {
                    r.Power = ProtoPower.Charging;
                    r.Asleep = true;
                    r.Valid = true;
                    return true;
                }
                if (f[9] > 100) return false;
                r.Percent = f[9];
                r.Power = ProtoPower.Discharging;
                r.LinkOnline = true;
                r.Valid = true;
                return true;
            }
            return false;
        }

        private static bool ParseRoccatSyn(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            var d = f;
            if (f.Length >= 12 && f[0] == 0x00 && f[1] == 0x8A) d = f[1..];
            if (d.Length < 11 || d[0] != 0x8A || d[1] != 0x83 || d[2] != 0x06) return false;

            int mv = d[6] | d[7] << 8;
            if (mv is < 3000 or > 4500) return false;

            r.VoltageMv = mv;
            r.LinkOnline = true;

            ReadOnlySpan<int> mvs = [4080, 4040, 4000, 3960, 3920, 3900, 3880, 3840, 3820, 3800,
                                     3780, 3760, 3740, 3720, 3700, 3680, 3660, 3640, 3600, 3500];
            ReadOnlySpan<int> pcts = [100, 97, 92, 86, 78, 74, 70, 66, 63, 60,
                                      53, 45, 34, 26, 20, 15, 11, 7, 3, 0];

            if (d[10] == 0x01)
            {
                r.Power = mv >= 4180 ? ProtoPower.Full : ProtoPower.Charging;
                r.Percent = MillivoltsToPercent(mv, ProtoCurve.None);
                r.Valid = false;   // 充电时端子电压不可信，只报状态
                return true;
            }

            r.Percent = Interpolate(mv, mvs, pcts);
            r.Estimated = true;
            r.Power = ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }

        private static bool ParseRawmJson(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            int start = f.IndexOf((byte)'{');
            if (start < 0) return false;

            int depth = 0, end = -1;
            bool inString = false, escape = false;
            for (int i = start; i < f.Length; i++)
            {
                byte b = f[i];
                if (b == 0) break;
                if (escape) { escape = false; continue; }
                if (b == '\\' && inString) { escape = true; continue; }
                if (b == '"') { inString = !inString; continue; }
                if (inString) continue;
                if (b == '{') depth++;
                else if (b == '}') { depth--; if (depth == 0) { end = i; break; } }
            }
            if (end < 0) return false;

            string json = Encoding.ASCII.GetString(f[start..(end + 1)]);

            int battery = ReadJsonInt(json, "\"battery\"");
            if (battery is < 0 or > 100) return false;

            int charge = ReadJsonInt(json, "\"chr\"");
            r.Percent = battery;
            r.Power = charge switch
            {
                2 => ProtoPower.Full,
                0 => ProtoPower.Discharging,
                _ => battery >= 100 ? ProtoPower.Full : ProtoPower.Charging
            };
            r.Valid = true;
            return true;
        }

        private static int ReadJsonInt(string json, string key)
        {
            int at = json.IndexOf(key, StringComparison.OrdinalIgnoreCase);
            if (at < 0) return -1;
            at = json.IndexOf(':', at);
            if (at < 0) return -1;
            at++;
            while (at < json.Length && (json[at] == ' ' || json[at] == '"')) at++;
            int begin = at;
            while (at < json.Length && (char.IsDigit(json[at]) || json[at] == '-')) at++;
            if (at == begin) return -1;
            return int.TryParse(json.AsSpan(begin, at - begin), out int value) ? value : -1;
        }

        private static bool ParseLeadjoy(ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            int s = f.Length >= 2 && f[0] == 0x00 && f[1] == 0xA5 ? 1 : 0;
            if (f.Length < s + 26) return false;
            if (f[s] != 0xA5 || f[s + 1] != 0x1A) return false;

            ReadOnlySpan<byte> magic = [0xCC, 0x83, 0xA1, 0x63, 0x0E, 0xA1, 0x65, 0x00, 0xA1, 0x72, 0x83];
            for (int i = 0; i < magic.Length; i++)
                if (f[s + 2 + i] != magic[i]) return false;

            int end = s + 26;
            if (CrcSum(f, s, end - 2) != f[end - 1]) return false;

            int level = f[s + 16];
            if (level > 100) return false;

            r.Percent = level;
            r.Power = level >= 100 ? ProtoPower.Full : ProtoPower.Discharging;
            r.Valid = true;
            return true;
        }
    }
}
