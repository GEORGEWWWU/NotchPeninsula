using System;
using System.Threading;
using static NotchPeninsula.DeviceBattery;

namespace NotchPeninsula
{
    /// <summary>
    /// 独立厂商族（INDEP）的主动请求。
    ///
    /// <para>这一族的 398 行协议里，绝大多数不是「问一句答一句」，而是每家一套自定义的
    /// 帧格式 + 校验 + 重试节奏。这里按厂商把共性抽成四个原语：</para>
    /// <list type="bullet">
    /// <item>控制写（HidD_SetOutputReport）——部分接收器只认这条；</item>
    /// <item>中断写（WriteFile）——多数 2.4G 接收器只认这条；</item>
    /// <item>只中断写——少数设备把控制写当复位信号，必须严格单通道；</item>
    /// <item>Feature 写读——雷蛇/华硕那类 HID 特性报文设备。</item>
    /// </list>
    ///
    /// <para>每条协议帧的字节布局、校验算法、握手步骤都按协议事实复现，注释里写清
    /// 「为什么这么发」，因为从帧上看不出来。</para>
    /// </summary>
    internal static partial class FamilyProbe
    {
        private const int TxControl = 0;        // HidD_SetOutputReport
        private const int TxFeature = 1;        // HidD_SetFeature + 读 input
        private const int TxIntrOrControl = 2;  // WriteFile 优先
        private const int TxIntrOnly = 3;       // 只 WriteFile

        /// <summary>需要递增序号的协议（Sony INZONE 等）共用；跨设备递增没有副作用。</summary>
        private static int s_indepSeq;

        private static bool ProbeIndep(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.IndepVaxee:
                    return IndepVaxee(row, s, ref r);
                case ProtoVariant.IndepNzxt:
                    return IndepNzxt(row, s, ref r);
                case ProtoVariant.IndepAlienware:
                    return IndepAlienware(row, s, ref r);
                case ProtoVariant.IndepMchoseG7:
                    return IndepMchoseG7(row, s, ref r);
                case ProtoVariant.IndepAudeze:
                    return IndepPlain(row, s, TxControl, [0x05, 0x5D, 0x04, 0x00, 0xD6, 0x0C], 3, 120, 1, ref r);
                case ProtoVariant.IndepNordicGen:
                    return IndepNordicGen(row, s, ref r);
                case ProtoVariant.IndepMchoseV9:
                    return IndepMchoseV9(row, iface, s, ref r);
                case ProtoVariant.IndepMchoseAudioMc:
                    return IndepPlain(row, s, TxIntrOrControl,
                        [0x55, 0xAA, 0x01, 0x00, 0x01, 0x00, 0x01, 0x0B, 0x00], 5, 260, 9, ref r);
                case ProtoVariant.IndepMchoseG7max:
                    return IndepMchoseG7Max(row, iface, s, ref r);
                case ProtoVariant.IndepLogiAstro:
                    return IndepPlain(row, s, TxControl, [0x02, 0x0C, 0x03, 0x00, 0x06, 0x0C], 6, 200, 1, ref r);
                case ProtoVariant.IndepAulaGen64:
                    return IndepAulaGen64(row, s, ref r);
                case ProtoVariant.IndepAulaKbdAa:
                case ProtoVariant.IndepV1stplayerNeo108:
                    return IndepAulaKeyboard(row, iface, s, ref r);
                case ProtoVariant.IndepAulaV24gRx:
                    return IndepPlain(row, s, TxIntrOrControl, [0x11, 0x81], 4, 180, 18, ref r);
                case ProtoVariant.IndepDareuTg:
                    return IndepDareuTg(row, s, ref r);
                case ProtoVariant.IndepIqunixTexthex:
                    return IndepIqunix(row, iface, s, ref r);
                case ProtoVariant.IndepMachenikeIton:
                    return IndepMachenikeIton(row, iface, s, ref r);
                case ProtoVariant.IndepIncottV09:
                    return IndepIncott(row, s, ref r);
                case ProtoVariant.IndepLenovoVoip:
                    return IndepLenovoVoip(row, s, ref r);
                case ProtoVariant.IndepLenovoM6x:
                    return IndepLenovoM6x(row, iface, s, ref r);
                case ProtoVariant.IndepLenovoM6xPro:
                    return IndepLenovoM6xPro(row, s, ref r);
                case ProtoVariant.IndepLenovoM6xProV8k:
                    return IndepPlain(row, s, TxIntrOnly, [0x04, 0x20, 0x00, 0x1A, 0x06], 4, 150, -14, ref r);
                case ProtoVariant.IndepSonyInzoneBuds:
                    return IndepSonyInzone(row, s, ref r);
                case ProtoVariant.IndepDarmosharkNordic:
                    return IndepDarmosharkNordic(row, s, ref r);
                case ProtoVariant.IndepDarmosharkTelink:
                    return IndepDarmosharkTelink(row, iface, s, ref r);
                case ProtoVariant.IndepDarmosharkV2:
                    return IndepPlain(row, s, TxIntrOrControl, [0xB5, 0x05], 2, 150, 22, ref r);
                case ProtoVariant.IndepHecateHeadset:
                case ProtoVariant.IndepHecateTws:
                    return IndepHecate(row, iface, s, ref r);
                case ProtoVariant.IndepHecateMouseV04:
                    return IndepPlain(row, s, TxIntrOrControl, [0x04, 0x20, 0x00, 0x1A, 0x06], 6, 200, 10, ref r);
                case ProtoVariant.IndepEdifierEc:
                    return IndepEdifierEc(row, iface, s, ref r);
                case ProtoVariant.IndepEdifierKbm:
                    return IndepEdifierKbm(row, s, ref r);
                case ProtoVariant.IndepFlydigiV2:
                    return IndepFlydigiV2(row, iface, s, ref r);
                case ProtoVariant.IndepBeitongKp40:
                    return IndepPlain(row, s, TxIntrOrControl, [0x02, 0x15], 16, 35, 5, ref r);
                case ProtoVariant.IndepXiaomiM002:
                    return IndepXiaomi(row, iface, s, ref r);
                case ProtoVariant.IndepSkullcandyRace:
                    return IndepSkullcandy(row, s, ref r);
                case ProtoVariant.IndepPolyBt600:
                    return IndepPoly(row, s, ref r);
                case ProtoVariant.IndepValkyriePar:
                    return IndepMchoseG7Max(row, iface, s, ref r);
                case ProtoVariant.IndepEweadnFreq:
                    return IndepEweadnFreq(row, iface, s, ref r);
                case ProtoVariant.IndepVgnYjx:
                    return IndepVgnYjx(row, s, ref r);
                case ProtoVariant.IndepIkfV11ProV2:
                    return IndepIkf(row, s, ref r);
                case ProtoVariant.IndepChaosM2:
                    return IndepChaos(row, iface, s, ref r);
                case ProtoVariant.IndepLangtuV20:
                    return IndepLangtu(row, iface, s, ref r);
                case ProtoVariant.IndepDeluxM618:
                    return IndepPlain(row, s, TxIntrOrControl, [0x04, 0x20, 0x00, 0x1A, 0x06], 5, 250, 10, ref r);
                case ProtoVariant.IndepBycomboG5ms:
                    return IndepBycombo(row, s, ref r);
                case ProtoVariant.IndepXiberiaK03s:
                    return IndepPlain(row, s, TxIntrOnly, [0x55, 0x10, 0x01], 3, 80, -15, ref r);
                case ProtoVariant.IndepNuphyWh80:
                    return IndepPlain(row, s, TxIntrOnly, [0x00, 0x55, 0x05, 0x00, 0x21, 0x01, 0x20], 3, 140, 9, ref r);
                case ProtoVariant.IndepRoccatSyn:
                    return IndepRoccat(row, s, ref r);
                case ProtoVariant.IndepIcarusV2:
                    return IndepPlain(row, s, TxIntrOnly, [0x06, 0x05], 2, 180, 14, ref r);
                case ProtoVariant.IndepAjazzNearlink:
                    return IndepPlain(row, s, TxIntrOnly, [0x06, 0x05], 8, 90, 8, ref r);
                case ProtoVariant.IndepAkgN9:
                    return IndepAkgN9(row, s, ref r);
                case ProtoVariant.IndepArbiterAkitsu:
                    return IndepArbiter(row, s, ref r);
                case ProtoVariant.IndepXiberiaK03sBlk:
                    return IndepXiberiaBlk(row, s, ref r);
                case ProtoVariant.IndepHyperxHasteOg:
                    return IndepPlain(row, s, TxIntrOnly, [0x00, 0x51], 4, 200, 64, ref r);
                case ProtoVariant.IndepMachenikeL7:
                    return IndepMachenikeL7(row, s, ref r);
                case ProtoVariant.IndepV8bitdoRetro87:
                    return Indep8BitdoRetro87(row, s, ref r);
                case ProtoVariant.IndepV8bitdoRetro108:
                    return Indep8BitdoRetro108(row, s, ref r);
                case ProtoVariant.IndepMs4000:
                    return IndepMs4000(row, s, ref r);
                case ProtoVariant.IndepAlienwareAw920h:
                    return IndepAw920h(row, s, ref r);
                case ProtoVariant.IndepSprimePm1:
                    return IndepPlain(row, s, TxFeature, [0x05, 0x15, 0x00, 0x00, 0x01], 4, 15, 13, ref r);
                case ProtoVariant.IndepAstroLegacy:
                    return IndepAstro(row, s, ref r);
                case ProtoVariant.IndepMchoseBlk:
                    return IndepPlain(row, s, TxIntrOnly, [0x55, 0x65, 0x01], 20, 50, 4, ref r);
                case ProtoVariant.IndepAulaA7pro:
                    return IndepPlain(row, s, TxIntrOnly, [0x55, 0x65, 0x01], 15, 50, 4, ref r);
                case ProtoVariant.IndepNiceboyMw400:
                    return IndepPlain(row, s, TxIntrOnly, [0x05, 0x24, 0xFA, 0x48], 6, 90, 7, ref r);
                case ProtoVariant.IndepFantechRaigor:
                    return IndepPlain(row, s, TxIntrOnly, [0xB5, 0x05], 8, 150, 8, ref r);
                case ProtoVariant.IndepV8bitdoUlt2:
                    return IndepPlain(row, s, TxIntrOnly, [0x81, 0x04, 0x21, 0x01, 0x00, 0x00, 0x06], 6, 60, 19, ref r);
                case ProtoVariant.IndepLeadjoyXeno:
                    return IndepLeadjoy(row, s, ref r);
                default:
                    return ProbeIndepExtra(row, iface, s, ref r);
            }
        }

        // ══ 原语 ═══════════════════════════════════════════════

        private static bool IndepTx(DeviceBattery.HidSession s, int mode, ReadOnlySpan<byte> frame) => mode switch
        {
            TxFeature => s.SetFeature(frame),
            TxIntrOrControl => s.WriteInterrupt(frame),
            TxIntrOnly => s.WriteInterruptOnly(frame),
            _ => s.WriteControl(frame)
        };

        /// <summary>发一帧，再按超时收应答。<paramref name="minLen"/> 为负表示「读到空就收手」。</summary>
        private static bool IndepQuery(ProtoRow row, DeviceBattery.HidSession s, int mode,
            ReadOnlySpan<byte> frame, int tries, int timeoutMs, int minLen, ref ProtoReading r)
        {
            if (!IndepTx(s, mode, frame)) return false;
            return IndepRead(row, s, tries, timeoutMs, minLen, ref r);
        }

        /// <summary>按固定小帧发一帧（长度取 output/feature 上限或帧本身）。</summary>
        private static bool IndepPlain(ProtoRow row, DeviceBattery.HidSession s, int mode,
            ReadOnlySpan<byte> payload, int tries, int timeoutMs, int minLen, ref ProtoReading r)
        {
            int cap = mode == TxFeature ? s.FeatureLen : s.OutputLen;
            if (cap <= 0) return false;

            var frame = new byte[Math.Max(cap, payload.Length)];
            payload.CopyTo(frame);
            return IndepQuery(row, s, mode, frame, tries, timeoutMs, minLen, ref r);
        }

        private static bool IndepRead(ProtoRow row, DeviceBattery.HidSession s, int tries, int timeoutMs,
            int minLen, ref ProtoReading r)
        {
            var resp = new byte[Math.Max(s.InputLen, 512)];
            int need = minLen < 0 ? -minLen : minLen;
            for (int i = 0; i < tries; i++)
            {
                int n = s.ReadInput(resp, timeoutMs);
                if (n <= 0)
                {
                    // 负的 minLen 表示「这条协议只会回一帧」，读到空就是没有
                    if (minLen < 0) break;
                    continue;
                }
                if (n >= need && Parse(row, resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        /// <summary>Feature 请求：SetFeature 之后按间隔重复 GetFeature。</summary>
        private static bool IndepFeature(ProtoRow row, DeviceBattery.HidSession s, byte[] frame, int flen,
            byte rid, int tries, int sleepMs, int minLen, ref ProtoReading r)
        {
            int len = Math.Min(flen, frame.Length);
            if (!s.SetFeature(frame.AsSpan(0, len))) return false;

            var resp = new byte[Math.Max(s.FeatureLen, 128)];
            for (int i = 0; i < tries; i++)
            {
                Thread.Sleep(sleepMs);
                if (!s.GetFeature(rid, resp)) continue;
                int n = Math.Min(resp.Length, Math.Max(s.FeatureLen, 1));
                if (n >= minLen && Parse(row, resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        // ══ 各家实现 ═══════════════════════════════════════════

        /// <summary>VAXEE：64 字节 Feature，[0]=0x0E 请求号，应答里第 5 字节是 5% 步进。</summary>
        private static bool IndepVaxee(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 64) return false;
            var f = new byte[s.FeatureLen];
            f[0] = 0x0E; f[1] = 0xA5; f[2] = 0x0B; f[3] = 0x01; f[4] = 0x01;
            return IndepFeature(row, s, f, s.FeatureLen, 0x0E, 1, 300, 6, ref r);
        }

        /// <summary>NZXT：控制写 4E 02 81 00 B0，应答 4E 02 97 …，电量在第 17 字节。</summary>
        private static bool IndepNzxt(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64) return false;
            int olen = Math.Min(s.OutputLen, 64);
            var f = new byte[olen];
            f[0] = 0x4E; f[1] = 0x02; f[2] = 0x81; f[4] = 0xB0;
            return IndepQuery(row, s, TxControl, f, 3, 120, 1, ref r);
        }

        /// <summary>Alienware：65 字节 Feature，00 0E A1，应答首字节 0x0E。</summary>
        private static bool IndepAlienware(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 65) return false;
            var f = new byte[Math.Min(s.FeatureLen, 65)];
            f[1] = 0x0E; f[2] = 0xA1;
            return IndepQuery(row, s, TxFeature, f, 4, 120, 1, ref r);
        }

        /// <summary>MCHOSE G7（含 G7 Pro）：00 55 30 A5 0B 2E 01 01 01，应答 AA 30 …。</summary>
        private static bool IndepMchoseG7(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || !s.CanRead) return false;
            int olen = s.OutputLen >= 65 ? 65 : 64;
            var f = new byte[olen];
            f[0] = 0x00; f[1] = 0x55; f[2] = 0x30; f[3] = 0xA5;
            f[4] = 0x0B; f[5] = 0x2E; f[6] = 0x01; f[7] = 0x01; f[8] = 0x01;
            return IndepQuery(row, s, TxIntrOrControl, f, 5, 220, 10, ref r);
        }

        /// <summary>Nordic 通用（如 Hunt 系列）：32 字节 Feature，05 15 00 00 01。</summary>
        private static bool IndepNordicGen(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 32) return false;
            var f = new byte[s.FeatureLen];
            f[0] = 0x05; f[1] = 0x15; f[4] = 0x01;
            return IndepFeature(row, s, f, 32, 0x05, 1, 80, 10, ref r);
        }

        /// <summary>
        /// MCHOSE V9：55 65 01；iKF V11 Pro 7.1 用同一接收器但要求先发 55 65 00 初始化，
        /// 而 MCHOSE 官方协议只定义了 55 65 01，所以只在非 MCHOSE 的 VID 上补这一步。
        /// </summary>
        private static bool IndepMchoseV9(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 64);
            int off = olen >= 65 ? 1 : 0;

            var f = new byte[olen];
            f[off] = 0x55; f[off + 1] = 0x65; f[off + 2] = 0x01;
            if (IndepQuery(row, s, TxIntrOrControl, f, 5, 260, 3, ref r)) return true;

            if (iface.Vid == 0x3837) return false;

            f[off + 2] = 0x00;
            if (!IndepTx(s, TxIntrOrControl, f)) return false;
            Thread.Sleep(60);
            f[off + 2] = 0x01;
            return IndepQuery(row, s, TxIntrOrControl, f, 5, 220, 3, ref r);
        }

        /// <summary>MCHOSE G7 MAX / Valkyrie PAR：64 字节 Feature，03 + 校验和 + 50 00 02 4F 81。</summary>
        private static bool IndepMchoseG7Max(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 63) return false;
            var f = new byte[Math.Min(s.FeatureLen, 64)];
            f[0] = 0x03; f[2] = 0x50; f[3] = 0x00; f[4] = 0x02; f[5] = 0x4F; f[6] = 0x81;
            f[1] = CrcSum(f, 2, 63);
            int tries = row.Variant == ProtoVariant.IndepValkyriePar ? 3 : 1;
            int sleep = row.Variant == ProtoVariant.IndepValkyriePar ? 25 : 50;
            return IndepFeature(row, s, f, f.Length, 0x03, tries, sleep, row.Variant == ProtoVariant.IndepValkyriePar ? 7 : 8, ref r);
        }

        /// <summary>AULA GEN64：0D 01，应答第 4 字节是电量。</summary>
        private static bool IndepAulaGen64(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || !s.CanRead) return false;
            int olen = s.OutputLen >= 65 ? 65 : 64;
            int off = olen >= 65 ? 1 : 0;
            var f = new byte[olen];
            f[off] = 0x0D; f[off + 1] = 0x01;
            return IndepQuery(row, s, TxIntrOrControl, f, 3, 180, 5, ref r);
        }

        /// <summary>
        /// AULA / 雷柏代工键盘的 AA 10 家族。
        /// 数据段长度随 collection 宽度变化（65/33 字节带 report id，64/32 不带），
        /// 请求里的 [2] 是「要多少字节」：宽集合要 0x30，窄集合要 0x18；
        /// [6]=1 表示最后一包，否则设备会把 33 字节会话一直挂着。
        /// </summary>
        private static bool IndepAulaKeyboard(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 32 || !s.CanRead) return false;

            bool isNeo = row.Variant == ProtoVariant.IndepV1stplayerNeo108;
            if (!isNeo && IndepAulaF87(row, iface, s, ref r)) return true;

            int olen = s.OutputLen >= 65 ? 65 : s.OutputLen == 64 ? 64 : s.OutputLen >= 33 ? 33 : 32;
            int off = olen == 65 || olen == 33 ? 1 : 0;

            var f = new byte[olen];
            f[off] = 0xAA; f[off + 1] = 0x10;
            f[off + 2] = (byte)(olen >= 64 ? 0x30 : 0x18);
            f[off + 6] = 0x01;
            if (IndepQuery(row, s, TxIntrOrControl, f, 4, 180, 27, ref r)) return true;

            // Aula Hub 2.9.3 对 64 字节接收器会再要一次 56 字节（0x38）信息块；
            // NEO108 V2 对这个长度只回灯效，所以它不参与第二次请求。
            if (olen >= 64 && !isNeo)
            {
                f[off + 2] = 0x38;
                return IndepQuery(row, s, TxIntrOrControl, f, 4, 180, 27, ref r);
            }
            return false;
        }

        /// <summary>AULA F87ProV2D：33 字节集合上分 24/24/8 三段读 56 字节信息块。</summary>
        private static bool IndepAulaF87(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (iface.Vid != 0x0C45 || iface.Pid != 0xFEFE) return false;
            if (iface.IsBluetooth || iface.IsSystemExclusive || iface.InterfaceNum != 3) return false;
            if (iface.UsagePage != 0xFF60 || iface.Usage != 0x0061) return false;
            if (s.InputLen != 33 || s.OutputLen != 33 || !s.CanRead) return false;
            if (!iface.HasName("AULA F87ProV2D")) return false;

            var req = new byte[33];
            var resp = new byte[33];
            var first = new byte[33];
            for (int block = 0; block < 3; block++)
            {
                Array.Clear(req, 0, req.Length);
                req[1] = 0xAA; req[2] = 0x10;
                req[3] = (byte)(block == 2 ? 8 : 24);
                req[4] = (byte)(block * 24);
                req[7] = (byte)(block == 2 ? 1 : 0);
                if (!s.WriteInterruptOnly(req)) return false;

                bool received = false;
                for (int i = 0; i < 3; i++)
                {
                    int n = s.ReadInput(resp, 500);
                    if (n <= 0) break;
                    if (n == 33 && resp[0] == 0x00 && resp[1] == 0x55 && resp[2] == 0x10)
                    {
                        if (block == 0) resp.CopyTo(first, 0);
                        received = true;
                        break;
                    }
                }
                if (!received) return false;
            }
            return Parse(row, first, ref r);
        }

        /// <summary>DAREU TG：519/520 字节 Feature，target/legacy 三套组合逐个试。</summary>
        private static bool IndepDareuTg(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 64) return false;
            int flen = Math.Min(s.FeatureLen, 65);
            int off = flen >= 65 ? 1 : 0;
            var f = new byte[flen];

            ReadOnlySpan<byte> rids = stackalloc byte[] { (byte)row.ReportId, 0x00, 0x07, 0x0A };
            (byte Target, byte Cmd)[] modes =
            [
                (0x10, 0x04),
                (0x00, 0x04),
                (0x00, 0x03)
            ];

            foreach (byte rid in rids)
            {
                if (rid == 0xFF) continue;
                foreach (var (target, cmd) in modes)
                {
                    // 前一轮可能已经把读数写进 r，重试前先复位
                    var attempt = ProtoReading.Create(row, s.Iface);
                    Array.Clear(f, 0, f.Length);
                    if (off > 0) f[0] = rid;
                    f[off] = target; f[off + 1] = cmd; f[off + 2] = 0x07; f[off + 3] = 0x80;
                    if (IndepFeature(row, s, f, flen, rid, 4, 25, 10, ref attempt))
                    {
                        r = attempt;
                        return true;
                    }
                }
            }
            return false;
        }

        /// <summary>IQUNIX 文本协议：65 02，应答是可读的十六进制串。</summary>
        private static bool IndepIqunix(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 32 || !s.CanRead) return false;
            if (!iface.HasName("IQUNIX")) return false;

            int olen = s.OutputLen >= 33 ? 33 : 32;
            int off = olen >= 33 ? 1 : 0;
            var f = new byte[olen];
            f[off] = 0x65; f[off + 1] = 0x02;
            return IndepQuery(row, s, TxIntrOrControl, f, 1, 260, 4, ref r);
        }

        /// <summary>机械师 ITON：A0 + 0x02/0x50 两种命令序（两款接收器命令相反）。</summary>
        private static bool IndepMachenikeIton(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 3 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 64);
            bool swapped = iface.Vid == 0x369B && iface.Pid is 0x0024 or 0x0023;

            var f = new byte[olen];
            f[0] = 0xA0;
            f[1] = (byte)(swapped ? 0x50 : 0x02);
            if (IndepQuery(row, s, TxIntrOrControl, f, 4, 180, 3, ref r)) return true;

            f[1] = (byte)(swapped ? 0x02 : 0x50);
            return IndepQuery(row, s, TxIntrOrControl, f, 4, 180, 3, ref r);
        }

        /// <summary>INCOTT：9 字节 Feature，[0]=0x09 报告号，[1]=0x89。</summary>
        private static bool IndepIncott(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 9) return false;
            var f = new byte[Math.Min(s.FeatureLen, 64)];
            f[0] = 0x09; f[1] = 0x89;
            return IndepFeature(row, s, f, f.Length, 0x09, 4, 40, 9, ref r);
        }

        /// <summary>联想 VoIP 耳机：61 字节 Feature，24 01。</summary>
        private static bool IndepLenovoVoip(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 61 || !s.CanRead) return false;
            var f = new byte[Math.Min(s.FeatureLen, 61)];
            f[0] = 0x24; f[1] = 0x01;
            return IndepQuery(row, s, TxFeature, f, 4, 200, 8, ref r);
        }

        /// <summary>拯救者 M6X：UP=1 的 32/33 字节集合，发 0x10 (GET_INFO)。</summary>
        private static bool IndepLenovoM6x(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (iface.UsagePage != 0x0001 || iface.Usage != 0x0000) return false;
            if (s.OutputLen is not (32 or 33) || s.InputLen is not (32 or 33)) return false;
            if (!s.CanRead) return false;

            int olen = s.OutputLen;
            var f = new byte[olen];
            f[olen == 33 ? 1 : 0] = 0x10;

            for (int attempt = 0; attempt < 2; attempt++)
            {
                if (attempt > 0) Thread.Sleep(40);
                if (IndepQuery(row, s, TxIntrOrControl, f, 6, 220, -1, ref r)) return true;
            }
            return false;
        }

        /// <summary>拯救者 M6X Pro：33 字节 Feature，0C 01 20。</summary>
        private static bool IndepLenovoM6xPro(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen != 33) return false;
            var f = new byte[33];
            f[0] = 0x0C; f[1] = 0x01; f[2] = 0x20;
            return IndepFeature(row, s, f, 33, 0x0C, 2, 100, 22, ref r);
        }

        /// <summary>Sony INZONE Hub：HCI-over-HID 的 GET Battery（EventId 0x04），序号逐次递增。</summary>
        private static bool IndepSonyInzone(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || s.InputLen < 64 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 64);

            for (int attempt = 0; attempt < 2; attempt++)
            {
                int seq = ++s_indepSeq;
                if ((byte)seq == 0) seq = ++s_indepSeq;

                var f = new byte[olen];
                f[0] = 0x02; f[1] = 0x0C; f[2] = 0x01; f[3] = 0x00; f[4] = 0xFC;
                f[5] = 0x08; f[6] = 0x96; f[7] = 0xC3; f[8] = 0x41; f[9] = 0x04;
                f[10] = 0x01; f[11] = (byte)seq; f[12] = 0x00;
                f[13] = (byte)(0x9B + 0x04 + (byte)seq);

                if (IndepQuery(row, s, TxIntrOrControl, f, 6, 180, 16, ref r)) return true;
            }
            return false;
        }

        /// <summary>
        /// 达尔优 / Darmoshark Nordic：首字节 0x01|0x40（0x40 = 无线），末字节是
        /// 0xA1 减前面 63 字节和的补码；先试无线模式再试有线。
        /// </summary>
        private static bool IndepDarmosharkNordic(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 64);
            int off = olen >= 65 ? 1 : 0;

            for (int mode = 1; mode >= 0; mode--)
            {
                var f = new byte[olen];
                f[off] = (byte)(0x01 | (mode == 1 ? 0x40 : 0x00));
                f[off + 2] = 0x81; f[off + 3] = 0x01;

                int sum = 0;
                for (int i = 0; i < 63; i++) sum += f[off + i];
                f[off + 63] = (byte)((0xA1 - (sum & 0xFF)) & 0xFF);

                if (IndepQuery(row, s, TxIntrOrControl, f, 5, 220, 12, ref r))
                {
                    if (mode == 0) r.Conn = ProtoConn.Wired;
                    return true;
                }
            }
            return false;
        }

        /// <summary>
        /// Darmoshark Telink：Keychron 1K 鼠标用 Output 0x51 [06, …] 问，
        /// 其余走 21 字节 Feature（先发 03 bond info 预热，再发 06 identity）。
        /// </summary>
        private static bool IndepDarmosharkTelink(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen >= 21 && s.CanRead && iface.Vid == 0x3434)
            {
                int olen = Math.Min(s.OutputLen, 21);
                var f = new byte[olen];
                f[0] = 0x51; f[1] = 0x06;
                if (IndepQuery(row, s, TxIntrOrControl, f, 5, 180, 11, ref r)) return true;
            }
            if (s.FeatureLen < 21) return false;

            var req = new byte[Math.Min(s.FeatureLen, 21)];
            req[0] = 0x51; req[1] = 0x03;
            if (s.SetFeature(req))
            {
                Thread.Sleep(15);
                s.GetFeature(0x51, new byte[Math.Max(s.FeatureLen, 21)]);
            }
            req[1] = 0x06;
            return IndepFeature(row, s, req, req.Length, 0x51, 5, 20, 12, ref r);
        }

        /// <summary>HECATE 耳机：D0（接收器）/E0（有线）+ 35 BB 01 + 命令 0x00/0x01。</summary>
        private static bool IndepHecate(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || s.InputLen < 64 || !s.CanRead) return false;

            bool g5MaxReceiver = iface.Vid == 0x35BB && iface.Pid == 0xA00B;
            int olen = Math.Min(s.OutputLen, 64);
            int cmds = g5MaxReceiver ? 1 : 2;

            for (int ci = 0; ci < cmds; ci++)
            {
                var f = new byte[olen];
                f[0] = (byte)row.ReportId;
                f[1] = 0x35; f[2] = 0xBB; f[3] = 0x01; f[4] = (byte)ci;

                bool sent = g5MaxReceiver
                    ? s.WriteInterruptOnly(f)
                    : s.WriteInterrupt(f);
                if (!sent) continue;

                if (IndepRead(row, s, 6, 220, 7, ref r)) return true;
            }
            return false;
        }

        /// <summary>漫步者 HECATE/花再：2E AA EC cmd + 和校验，应答是 2F BB EC。</summary>
        private static bool IndepEdifierEc(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || s.InputLen < 64 || !s.CanRead) return false;
            if (iface.Vid == 0x2D99 && iface.Pid is >= 0xA000 and <= 0xAFFF) return false;

            int olen = Math.Min(s.OutputLen, 64);

            if (IndepEdifierFrame(s, olen, 0xD0) && IndepRead(row, s, 4, 200, 8, ref r))
            {
                // 0xD0 只给电量，充电状态在 0xF2
                var st = ProtoReading.Create(row, s.Iface);
                if (IndepEdifierFrame(s, olen, 0xF2) && IndepRead(row, s, 2, 100, 12, ref st))
                    r.Power = st.Power;
                return true;
            }

            // 部分固件不支持 0xD0，直接退回 0xF2
            var fallback = ProtoReading.Create(row, s.Iface);
            if (IndepEdifierFrame(s, olen, 0xF2) && IndepRead(row, s, 4, 180, 12, ref fallback))
            {
                r = fallback;
                return true;
            }
            return false;
        }

        private static bool IndepEdifierFrame(DeviceBattery.HidSession s, int olen, byte cmd)
        {
            var f = new byte[olen];
            f[0] = 0x2E; f[1] = 0xAA; f[2] = 0xEC; f[3] = cmd;
            f[6] = CrcSum(f, 1, 6);
            return s.WriteInterrupt(f);
        }

        /// <summary>漫步者键鼠：2E AA 01 06 + 和校验。</summary>
        private static bool IndepEdifierKbm(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || s.InputLen < 9 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 64);

            var f = new byte[olen];
            f[0] = 0x2E; f[1] = 0xAA; f[2] = 0x01; f[3] = 0x06;
            f[6] = CrcSum(f, 1, 6);
            return IndepQuery(row, s, TxIntrOrControl, f, 4, 200, 9, ref r);
        }

        /// <summary>
        /// 飞智 V2（Apex 5 / Vader 5 Pro / Apex 6）：先问架构（5A A5 07 00 00）决定
        /// 有线/无线的字节含义，再问 GET_INFO（5A A5 01 02 00）。有线优先发编号 0x03。
        /// </summary>
        private static bool IndepFlydigiV2(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (iface.Pid is 0x6001 or 0x2503 or 0x2F05) return false;
            if ((iface.Pid & 0xFF00) == 0x2800) return false;
            if (s.OutputLen is < 32 or > 65 || s.InputLen < 32 || !s.CanRead) return false;

            int olen = s.OutputLen;
            byte[] rids = iface.Pid == 0x2501 ? [0x03, 0x00] : [0x00, 0x03];
            var resp = new byte[Math.Max(s.InputLen, 512)];

            foreach (byte rid in rids)
            {
                s.Drain(48, 16);

                var req = new byte[olen];
                req[0] = rid; req[1] = 0x5A; req[2] = 0xA5; req[3] = 0x07; req[4] = 0x00;
                if (!s.WriteInterrupt(req)) continue;

                for (int i = 0; i < 64; i++)
                {
                    int n = s.ReadInput(resp, 25);
                    if (n <= 0) break;
                    if (Parse(row, resp.AsSpan(0, n), ref r)) return true;
                }

                req[3] = 0x01; req[4] = 0x02;
                for (int attempt = 0; attempt < 2; attempt++)
                {
                    if (!s.WriteInterrupt(req)) break;
                    for (int i = 0; i < 128; i++)
                    {
                        int n = s.ReadInput(resp, 35);
                        if (n <= 0) break;
                        if (Parse(row, resp.AsSpan(0, n), ref r)) return true;
                    }
                }
            }
            return false;
        }

        /// <summary>小米鼠标：Feature 05 [prefix] 16，prefix 由 PID 的低位决定。</summary>
        private static bool IndepXiaomi(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 6) return false;
            int flen = Math.Min(s.FeatureLen, 64);

            var f = new byte[flen];
            f[0] = 0x05;
            f[1] = (byte)(iface.Pid == 0x5111 ? 1 : 0);
            f[2] = 0x16;
            if (!s.SetFeature(f)) return false;

            Thread.Sleep(80);
            var resp = new byte[Math.Max(s.FeatureLen, 128)];
            if (!s.GetFeature(0x05, resp)) return false;
            return Parse(row, resp.AsSpan(0, Math.Max(s.FeatureLen, 1)), ref r);
        }

        /// <summary>
        /// Skullcandy：控制写 10 字节 RACE 询问，应答只能通过 HidD_GetInputReport(0x07)
        /// 同步取；先取一份基线，避免把旧报文当成新读数。
        /// </summary>
        private static bool IndepSkullcandy(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 62 || s.InputLen < 9) return false;
            int olen = Math.Min(s.OutputLen, 62);
            int glen = Math.Min(s.InputLen, 62);

            var before = new byte[glen];
            bool haveBefore = s.GetInputReport(0x07, before) == glen;

            var f = new byte[olen];
            ReadOnlySpan<byte> ask = [0x06, 0x07, 0x80, 0x05, 0x5A, 0x03, 0x00, 0xD6, 0x0C, 0x00];
            ask.CopyTo(f);
            if (!s.WriteInterrupt(f)) return false;

            var resp = new byte[glen];
            for (int i = 0; i < 8; i++)
            {
                Thread.Sleep(50);
                int n = s.GetInputReport(0x07, resp);
                if (n < 9) continue;
                if (haveBefore && i < 7 && resp.AsSpan(0, glen).SequenceEqual(before)) continue;
                if (Parse(row, resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        /// <summary>Poly BT600：先 [06 01] 唤醒，再向 dongle(0x00) 与耳机(0x20) 各发一次 HELLO。</summary>
        private static bool IndepPoly(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 64);

            var f = new byte[olen];
            f[0] = 0x06; f[1] = 0x01;
            if (!s.WriteInterruptOnly(f.AsSpan(0, 2))) s.WriteInterruptOnly(f);

            var resp = new byte[Math.Max(s.InputLen, 512)];
            foreach (byte addr in new byte[] { 0x00, 0x20 })
            {
                Array.Clear(f, 0, f.Length);
                f[0] = 0x07; f[1] = 0x01; f[2] = 0x01; f[3] = 0x10; f[4] = 0x07;
                f[5] = addr; f[8] = 0x01; f[9] = 0x01; f[10] = 0x02;
                if (!s.WriteInterrupt(f)) break;

                for (int i = 0; i < 10; i++)
                {
                    int n = s.ReadInput(resp, 160);
                    if (n <= 0) break;
                    if (n >= 11 && resp[0] == 0x07 && resp[1] == 0x01 && resp[2] == 0x01 &&
                        resp[3] == 0x10 && resp[8] == 0x08 && resp[9] == 0x01 && resp[10] == 0x02)
                        break;
                }
            }

            Array.Clear(f, 0, f.Length);
            f[0] = 0x07; f[1] = 0x01; f[2] = 0x01; f[3] = 0x10; f[4] = 0x06;
            f[5] = 0x20; f[8] = 0x02; f[9] = 0x0A; f[10] = 0x1A;
            return IndepQuery(row, s, TxIntrOrControl, f, 12, 180, -1, ref r);
        }

        /// <summary>
        /// EWEADN / VGN 键盘的 55 30 家族：官网 WebHID、桌面客户端、X23SE 三种握手，
        /// 逐个试，谁能回合法电量就用谁。
        /// </summary>
        private static bool IndepEweadnFreq(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen is < 16 or > 512 || !s.CanRead) return false;

            int olen = s.OutputLen;
            int off = olen >= 65 || olen == 64 ? 1 : 0;

            // 顺序：桌面客户端 55 30 01 → 官网 55 30 A5 → X23SE 55 30 A5 2E → Yjx 55 30 00 → Yix F0 30
            for (int scheme = 0; scheme < 5; scheme++)
            {
                var f = new byte[olen];
                switch (scheme)
                {
                    case 0: f[1] = 0x55; f[2] = 0x30; f[3] = 0x01; f[4] = 0x0B; f[5] = 0x2E; f[6] = 0x01; f[7] = 0x01; f[8] = 0x01; break;
                    case 1: f[1] = 0xF0; f[2] = 0x30; f[3] = 0xA5; f[4] = 0x0B; f[5] = 0x2E; f[6] = 0x01; f[7] = 0x01; f[8] = 0x01; break;
                    case 2: f[1] = 0x55; f[2] = 0x30; f[3] = 0xA5; f[5] = 0x2E; f[4] = CrcSum(f, 5, 64); break;
                    case 3: f[1] = 0x55; f[2] = 0x30; break;
                    default: f[1] = 0xF0; f[2] = 0x30; f[3] = 0x02; f[5] = 0x02; break;
                }

                // 有的集合带 report id、有的不带，两种起点都发一次
                var a = scheme is 1 or 4 ? f.AsSpan(1) : f.AsSpan(off);
                var b = scheme is 1 or 4 ? f.AsSpan(0) : f.AsSpan(1 - off);

                if (s.WriteInterrupt(a) || s.WriteInterrupt(b))
                {
                    if (IndepRead(row, s, 6, 200, 1, ref r)) return true;
                }
            }
            return false;
        }

        /// <summary>VGN Yjx 鼠标：按 ED → 30 两种命令问，无线的 0xFA 主动帧也算数。</summary>
        private static bool IndepVgnYjx(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen != 65 || !s.CanRead) return false;

            var resp = new byte[Math.Max(s.InputLen, 512)];
            int start = row.Conn == ProtoConn.Wired || row.Has(ProtoFlags.Wired) ? 1 : 0;

            for (int i = start; i < 2; i++)
            {
                byte cmd = i == 0 ? (byte)0xED : (byte)0x30;
                var f = new byte[65];
                f[1] = 0x55; f[2] = cmd;
                if (!s.WriteInterruptOnly(f)) continue;

                for (int j = 0; j < 6; j++)
                {
                    int n = s.ReadInput(resp, 150);
                    if (n < 3) break;
                    if (resp[2] == 0xFA)
                    {
                        if (Parse(row, resp.AsSpan(0, n), ref r)) return true;
                    }
                    else if (resp[2] == cmd && Parse(row, resp.AsSpan(0, n), ref r))
                    {
                        if (r.Asleep) return true;
                        break;
                    }
                }
            }
            return r.Valid || r.LinkOnline;
        }

        /// <summary>iKF V11 Pro 2：12 字节 LinkCodec 帧走中断写，电量只能从 Feature 0x03 取。</summary>
        private static bool IndepIkf(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen is < 64 or > 512 || s.FeatureLen is < 12 or > 512) return false;

            var f = new byte[s.OutputLen];
            ReadOnlySpan<byte> req = [0x02, 0x55, 0x80, 0x00, 0x06, 0x00, 0xFF, 0x00, 0x02, 0xFA, 0x0C, 0xAA];
            req.CopyTo(f);
            if (!s.WriteInterruptOnly(f)) return false;

            var resp = new byte[Math.Max(s.FeatureLen, 128)];
            for (int i = 0; i < 4; i++)
            {
                Thread.Sleep(50);
                if (!s.GetFeature(0x03, resp)) continue;
                if (Parse(row, resp.AsSpan(0, Math.Max(s.FeatureLen, 1)), ref r)) return true;
            }
            return false;
        }

        /// <summary>混沌 M2：02 11 + 有线/无线标志。</summary>
        private static bool IndepChaos(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 33 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 33);
            var f = new byte[olen];
            f[0] = 0x02; f[1] = 0x11;
            f[2] = (byte)(row.Conn == ProtoConn.Wired || row.Has(ProtoFlags.Wired) ? 0x01 : 0x02);
            return IndepQuery(row, s, TxIntrOrControl, f, 6, 120, 3, ref r);
        }

        /// <summary>
        /// LANGTU / 高斯 / VK 的 20 01 家族：33 字节集合，[32]=0x21 是尾校验。
        /// T88 / XS75T / VK75 需要先跑一次 0x02 开设备握手，否则一律不应答。
        /// </summary>
        private static bool IndepLangtu(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 33 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 33);

            var f = new byte[olen];
            f[0] = 0x00; f[1] = 0x20; f[2] = 0x01; f[32] = 0x21;

            bool handshake = string.Equals(row.Name, "LANGTU T88", StringComparison.OrdinalIgnoreCase)
                || (row.Brand.Contains("GANSS", StringComparison.OrdinalIgnoreCase)
                    && row.Name.Contains("XS75T", StringComparison.OrdinalIgnoreCase))
                || iface.HasName("VK 75") || iface.HasName("VK99Pro") || iface.HasName("2.4G Dongle");

            if (handshake)
            {
                var hs = new byte[olen];
                hs[1] = 0x02; hs[32] = 0x02;
                if (!s.WriteInterruptOnly(hs))
                {
                    Thread.Sleep(10);
                    s.WriteInterruptOnly(hs);
                }
                Thread.Sleep(5);
                var scratch = new byte[Math.Max(s.InputLen, 512)];
                for (int i = 0; i < 6; i++)
                {
                    int n = s.ReadInput(scratch, 25);
                    if (n > 0 && (scratch[0] == 0x02 || (n >= 2 && scratch[0] == 0x00 && scratch[1] == 0x02)))
                        break;
                }

                if (!s.WriteInterruptOnly(f))
                {
                    Thread.Sleep(10);
                    s.WriteInterruptOnly(f);
                }
                Thread.Sleep(5);
                for (int i = 0; i < 20; i++)
                {
                    int n = s.ReadInput(scratch, 25);
                    if (n >= 4 && Parse(row, scratch.AsSpan(0, n), ref r)) return true;
                }
                return false;
            }

            return IndepQuery(row, s, TxIntrOrControl, f, 8, 80, 4, ref r);
        }

        /// <summary>Bycombo G5MS：519/520 字节 Feature；先探在线状态再取电量。</summary>
        private static bool IndepBycombo(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen is < 519 or > 520) return false;
            int flen = s.FeatureLen;

            bool wired = row.Has(ProtoFlags.Wired);
            var req = new byte[flen];
            var resp = new byte[Math.Max(s.FeatureLen, 520)];

            if (!wired)
            {
                IndepBycomboFrame(req, 0x07, 0x00);
                if (s.SetFeature(req))
                {
                    Thread.Sleep(20);
                    if (s.GetFeature(0x09, resp) && resp[0] == 0x09 && resp[2] == 0x07 && resp[8] == 0x00)
                        return false;   // 接收器在，但耳机没连上
                }
            }

            IndepBycomboFrame(req, 0x09, 0x01);
            if (!s.SetFeature(req)) return false;
            Thread.Sleep(20);
            return s.GetFeature(0x09, resp) && Parse(row, resp.AsSpan(0, Math.Max(s.FeatureLen, 1)), ref r);
        }

        private static void IndepBycomboFrame(byte[] f, byte cmd, byte sub)
        {
            Array.Clear(f, 0, f.Length);
            f[0] = 0x09; f[2] = cmd; f[3] = sub; f[4] = 0x01; f[6] = 0x01;
            f[1] = CrcSum(f, 2, f.Length);
        }

        /// <summary>ROCCAT Syn：8A 07 06 01，取不到读数时按「接收器在、耳机没开」处理。</summary>
        private static bool IndepRoccat(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 65 || !s.CanRead) return false;

            var f = new byte[65];
            f[1] = 0x8A; f[2] = 0x07; f[3] = 0x06; f[4] = 0x01;
            if (IndepQuery(row, s, TxIntrOnly, f, 4, 200, 11, ref r)) return true;

            // 接收器一直枚举着，但耳机没开：必须显式离屏，不能留着上一轮的电量
            r.Offline = true;
            r.Power = ProtoPower.Offline;
            r.Valid = true;
            return true;
        }

        /// <summary>AKG N9：62 字节 RACE 询问，应答走 HidD_GetInputReport(0x07)。</summary>
        private static bool IndepAkgN9(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 62 || !s.CanRead) return false;
            int glen = Math.Min(s.InputLen, 62);

            var f = new byte[62];
            ReadOnlySpan<byte> ask = [0x06, 0x07, 0x80, 0x05, 0x5A, 0x03, 0x00, 0xD6, 0x0C, 0x00];
            ask.CopyTo(f);
            if (!s.WriteInterrupt(f)) return false;

            var resp = new byte[glen];
            for (int i = 0; i < 12; i++)
            {
                Thread.Sleep(15);
                int n = s.GetInputReport(0x07, resp);
                if (n >= 12 && Parse(row, resp.AsSpan(0, n), ref r)) return true;
            }
            return false;
        }

        /// <summary>Arbiter Akitsu：65 字节 Feature，[3]=02 [4]=02 [6]=83。</summary>
        private static bool IndepArbiter(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen != 65) return false;
            var f = new byte[65];
            f[3] = 0x02; f[4] = 0x02; f[6] = 0x83;
            return IndepFeature(row, s, f, 65, 0x00, 4, 90, 8, ref r);
        }

        /// <summary>西伯利亚 K03S 黑：55 65 01，静默即视为耳机在睡。</summary>
        private static bool IndepXiberiaBlk(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen != 64 || s.InputLen != 64 || !s.CanRead) return false;

            var f = new byte[64];
            f[0] = 0x55; f[1] = 0x65; f[2] = 0x01;
            if (IndepQuery(row, s, TxIntrOnly, f, 24, 45, 4, ref r)) return true;

            r.Asleep = true;
            r.Power = ProtoPower.Sleeping;
            r.Valid = true;
            return true;
        }

        /// <summary>机械师 L7：21 字节 Feature，51 06。</summary>
        private static bool IndepMachenikeL7(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 21) return false;
            var f = new byte[21];
            f[0] = 0x51; f[1] = 0x06;
            return IndepFeature(row, s, f, 21, 0x51, 4, 10, 21, ref r);
        }

        /// <summary>8BitDo Retro 87：接收器要先问 0x0B 判断链路，再问 0x0A 取电量。</summary>
        private static bool Indep8BitdoRetro87(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || !s.CanRead) return false;

            bool dongle = row.Conn != ProtoConn.Wired && !row.Has(ProtoFlags.Wired);
            var f = new byte[64];
            if (dongle)
            {
                f[0] = 0x81; f[1] = 0x04; f[2] = 0x0B;
                if (!s.WriteInterrupt(f)) return false;
                // 链路检查的应答由解析层判定，这里不拦
                IndepRead(row, s, 4, 90, 3, ref r);
                if (r.Asleep) return true;
            }

            Array.Clear(f, 0, f.Length);
            f[0] = 0x81; f[1] = 0x04; f[2] = 0x0A;
            return IndepQuery(row, s, TxIntrOrControl, f, 4, 160, 11, ref r);
        }

        /// <summary>8BitDo Retro 108：33 字节集合，52 06。</summary>
        private static bool Indep8BitdoRetro108(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen != 33 || s.InputLen != 33 || !s.CanRead) return false;

            var f = new byte[33];
            f[0] = 0x52; f[1] = 0x06;
            s.Drain(8, 8);

            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (!s.WriteInterrupt(f)) continue;
                if (IndepRead(row, s, 4, 90, 33, ref r)) return true;
            }
            return false;
        }

        /// <summary>MS4000：32 字节 Feature，26 06；接收器忙时可能要多轮才回。</summary>
        private static bool IndepMs4000(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.FeatureLen < 32 || !s.CanRead) return false;

            var f = new byte[32];
            f[0] = 0x26; f[1] = 0x06;
            s.Drain(8, 8);

            var resp = new byte[Math.Max(s.InputLen, 512)];
            for (int burst = 0; burst < 6; burst++)
            {
                if (!s.SetFeature(f)) continue;
                for (int i = 0; i < 3; i++)
                {
                    int n = s.ReadInput(resp, 50);
                    if (n < 32) continue;
                    if (Parse(row, resp.AsSpan(0, n), ref r)) return true;
                }
            }
            return false;
        }

        /// <summary>Alienware AW920H：62 字节 06 C0 0A，应答只能同步取。</summary>
        private static bool IndepAw920h(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen != 62) return false;

            var f = new byte[62];
            f[0] = 0x06; f[1] = 0xC0; f[2] = 0x0A;

            var resp = new byte[Math.Max(s.InputLen, 128)];
            for (int attempt = 0; attempt < 3; attempt++)
            {
                if (!s.WriteControl(f) && !s.WriteInterrupt(f)) return false;
                for (int i = 0; i < 8; i++)
                {
                    Thread.Sleep(15);
                    int n = s.GetInputReport(0x07, resp);
                    if (n >= 14 && Parse(row, resp.AsSpan(0, n), ref r)) return true;
                }
            }
            return false;
        }

        /// <summary>
        /// ASTRO A50（老固件）：02 cmd 帧，报道只有 0x02 02 前缀才带电量。
        /// 两种 framing（带/不带 report id）都试一遍。
        /// </summary>
        private static bool IndepAstro(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen < 64 || !s.CanRead) return false;
            int olen = Math.Min(s.OutputLen, 64);

            var resp = new byte[Math.Max(s.InputLen, 512)];
            for (int framing = 0; framing < 2; framing++)
            {
                int off = framing == 0 ? 1 : 0;
                foreach (byte cmd in new byte[] { 0x54, 0x7C })
                {
                    var f = new byte[olen];
                    f[off] = 0x02; f[off + 1] = cmd;
                    if (!s.WriteInterrupt(f)) continue;

                    for (int i = 0; i < 6; i++)
                    {
                        int n = s.ReadInput(resp, 160);
                        if (n <= 0) break;
                        if (Parse(row, resp.AsSpan(0, n), ref r)) return true;
                    }
                }
            }
            return false;
        }

        /// <summary>Leadjoy Xeno：65 字节中断帧，A5 08 CC 81 A1 63 + 命令 + 和校验。</summary>
        private static bool IndepLeadjoy(ProtoRow row, DeviceBattery.HidSession s, ref ProtoReading r)
        {
            if (s.OutputLen != 65 || !s.CanRead) return false;

            var f = new byte[65];
            f[1] = 0xA5; f[2] = 0x08; f[3] = 0xCC; f[4] = 0x81;
            f[5] = 0xA1; f[6] = 0x63; f[7] = 0x01;
            f[8] = CrcSum(f, 1, 7);
            return IndepQuery(row, s, TxIntrOnly, f, 12, 35, 27, ref r);
        }

        /// <summary>
        /// 剩余变体（MCHOSE HID4D / M7、EPOS H3PRO、飞智 V1、Finalmouse ULX、Jabra GNP、
        /// Turtle Beach GSI、NVIDIA Shield、水月雨 GM01、GameSir C2/N2L/SN、MSI Versa、
        /// 酷冷 MM712、DELUX M800、ELECOM R3、Zebronics F6、Crociris X7、Darkrim Shadow、
        /// Ninjutso V3、Redragon M690、JBL、iKF LinkCodec、VGN Zhou/Siren V2/King/LDMS、
        /// AULA SC580/X5 Ultra、HP E1LV、Inphic M9/BYKC、EWEADN S9、Cherry MW5500、
        /// ROG Pelta、RAWM）的请求与解析都在 Parsers.Indep.Extra.cs 里。
        /// </summary>
        // ProbeIndepExtra / ParseIndepExtra 见 DeviceBattery.Parsers.Indep.Extra.cs
    }
}
