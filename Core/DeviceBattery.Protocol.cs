using System;

namespace NotchPeninsula
{
    /// <summary>枚举到的 HID 接口（一个 collection）。协议行按它来匹配。</summary>
    internal sealed class HidIface
    {
        public string Path = "";
        /// <summary>同一物理设备下的各 collection 共用的前缀（去掉末尾 &amp;ColNN）。</summary>
        public string GroupKey = "";
        public ushort Vid;
        public ushort Pid;
        public ushort Version;
        public ushort UsagePage;
        public ushort Usage;
        public int InterfaceNum = -1;
        public int InputLen;
        public int OutputLen;
        public int FeatureLen;
        public string Product = "";
        public string Manufacturer = "";
        public bool IsBluetooth;
        /// <summary>键盘 / 鼠标的顶层集合，独占打开会失败，只能 access=0 读 Feature。</summary>
        public bool IsSystemExclusive;

        public bool HasName(string fragment)
            => Product.Contains(fragment, StringComparison.OrdinalIgnoreCase);

        public override string ToString()
            => $"{Vid:X4}:{Pid:X4} mi={InterfaceNum} {UsagePage:X4}:{Usage:X4} " +
               $"in={InputLen} out={OutputLen} feat={FeatureLen}";
    }

    internal static class ProtoRowExtensions
    {
        public static bool Has(this ProtoRow row, ProtoFlags flag) => (row.Flags & flag) != 0;
    }

    /// <summary>
    /// 协议行 × 接口的匹配规则。
    ///
    /// <para>表里 772 行里绝大多数只靠 VID/PID/usage 就能定位；但共享 VID 的 ODM 接收器
    /// （3554 / 320F / 372E / 258A / 248A / 373B / 04F3 等）同一个 VID 下会枚举出键盘、
    /// 鼠标、消费控制、灯效等多个 collection，报文长度才是真正的判别依据。
    /// 所以这里对已知会「串台」的变体逐个加接口守卫，绝不给错误的 collection 发私有命令
    /// （发错轻则无应答，重则让键盘复位/闪灯）。</para>
    /// </summary>
    internal static class ProtocolMatcher
    {
        /// <summary>这些精确 VID:PID 的私有协议和通用探测不兼容，通配行必须绕开。</summary>
        public static bool SkipGeneric(ushort vid, ushort pid) => vid switch
        {
            0x24AE => pid is 0x1914 or 0x1460 or 0x4660 or 0x14A7 or 0x46A7 or 0x1462 or 0x4662,
            0x0B05 => pid == 0x1B84,
            0x5253 => pid == 0x1140,
            0x3837 => pid == 0x6008,          // MCHOSE V9 充电底座，发包会误判
            0x1532 => pid is 0x0587 or 0x0588,
            0x391D => pid is 0x1A16 or 0x1019,
            0x17EF => pid is 0x61B8 or 0x61E0,
            0x25A7 => pid == 0xFA70,
            0x38B1 => pid == 0x3419,
            0x4131 => pid is 0x830A or 0x8008,
            0x258A => pid is 0x0070 or 0x00B3 or 0x00C1 or 0x00D8
                             or 0x015D or 0x0167 or 0x0173
                             or 0x0195 or 0x01C8 or 0x027D
                             or 0x0199 or 0x01CE,
            _ => false
        };

        /// <summary>行是否命中这个接口。pid 0xFFFF 为通配，usage 0 为任意。</summary>
        public static bool Matches(ProtoRow row, HidIface iface, HidIface[] all)
        {
            if (row.Vid != 0xFFFF && row.Vid != iface.Vid) return false;
            if (row.Pid != 0xFFFF && row.Pid != iface.Pid) return false;
            if (row.Pid == 0xFFFF && !iface.IsBluetooth && SkipGeneric(iface.Vid, iface.Pid)) return false;
            if (row.UsagePage != 0 && row.UsagePage != iface.UsagePage) return false;
            if (row.Usage != 0 && row.Usage != iface.Usage) return false;

            if (!VariantGuard(row, iface, all)) return false;

            if (row.InterfaceNum >= 0 && row.InterfaceNum != iface.InterfaceNum) return false;
            return true;
        }

        private static bool VariantGuard(ProtoRow row, HidIface iface, HidIface[] all)
        {
            bool vendorLen = iface.UsagePage >= 0xFF00;

            switch (row.Variant)
            {
                // ── 通用：这些变体只能发到唯一的厂商 collection ──
                case ProtoVariant.HxFlight:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && vendorLen &&
                           iface.Usage == 0x0303 && iface.InputLen == 20 && iface.OutputLen == 20;

                case ProtoVariant.KbSemicoAa55:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.FeatureLen == 0 &&
                           iface.InputLen is 64 or 65 && iface.OutputLen is 64 or 65;

                case ProtoVariant.RazerBsv2V2020:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.FeatureLen == 64;

                case ProtoVariant.RazerBarracudaXRace:
                    return !iface.IsBluetooth && iface.Vid == 0x1532 && iface.Pid == 0x0552 &&
                           iface.HasName("Barracuda X 2.4") && !iface.IsSystemExclusive &&
                           iface.Usage == 0 && iface.InputLen == 64 && iface.OutputLen == 64 &&
                           iface.FeatureLen == 0;

                case ProtoVariant.RazerKittyV3:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           iface.InputLen == 64 && iface.OutputLen == 64 && iface.FeatureLen == 9;

                case ProtoVariant.CompxAOutput:
                    if (iface.IsBluetooth) return false;
                    if (iface.OutputLen == 0 && iface.FeatureLen == 17) return false;
                    if (row.Pid == 0xFFFF && iface.OutputLen != 0 && iface.OutputLen != 17) return false;
                    return true;

                case ProtoVariant.CompxBFeature:
                    return !iface.IsSystemExclusive && iface.FeatureLen == 17;

                case ProtoVariant.AtkPhantomV8k:
                    return iface.Vid == 0x373B && iface.Pid == 0x12F5 && iface.InterfaceNum == 3 &&
                           iface.UsagePage == 0xFF05 && iface.Usage == 1 && !iface.IsBluetooth &&
                           !iface.IsSystemExclusive && iface.InputLen == 64 && iface.OutputLen == 64 &&
                           iface.FeatureLen == 0;

                case ProtoVariant.AtkV54l15V64b:
                    return !IsPhantom8K(iface);

                case ProtoVariant.AtkV52840V17b:
                    return iface.Vid != 0x373B || iface.Pid is not (0x1241 or 0x1242 or 0x1243 or 0x1244
                                                                 or 0x1247 or 0x124B or 0x1254 or 0x1255);

                case ProtoVariant.IndepLenovoM6x:
                    return iface.Usage == 0;

                case ProtoVariant.IndepLenovoM6xPro:
                    if (iface.IsBluetooth || iface.IsSystemExclusive || iface.FeatureLen != 33) return false;
                    return iface.Pid != 0x61B7 || (iface.InputLen == 0 && iface.OutputLen == 0 &&
                                                   iface.HasName("Legion M6X Pro 2.4G"));

                case ProtoVariant.IndepLenovoM6xProV8k:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           iface.InputLen == 64 && iface.OutputLen == 64;

                case ProtoVariant.IndepNuphyWh80:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.InterfaceNum == 1 &&
                           iface.InputLen == 65 && iface.OutputLen == 65;

                case ProtoVariant.IndepV8bitdoRetro108:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.InterfaceNum == 1 &&
                           iface.InputLen == 33 && iface.OutputLen == 33 && iface.FeatureLen == 0;

                case ProtoVariant.IndepMs4000:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.InterfaceNum == 2 &&
                           iface.InputLen >= 32 && iface.FeatureLen >= 32;

                case ProtoVariant.IndepHyperxHasteOg:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.InterfaceNum == 2 &&
                           iface.InputLen == 65 && iface.OutputLen == 65 && iface.FeatureLen == 0;

                case ProtoVariant.IndepAulaA7pro:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.InterfaceNum == 0 &&
                           iface.InputLen == 64 && iface.OutputLen == 64 && iface.FeatureLen == 0 &&
                           iface.HasName("AULA-A7Pro");

                case ProtoVariant.IndepMachenikeL7:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           iface.InputLen == 33 && iface.OutputLen == 33 && iface.FeatureLen >= 21 &&
                           iface.HasName("L7 Mix");

                case ProtoVariant.IndepV8bitdoRetro87:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.InputLen >= 64 &&
                           iface.OutputLen >= 64 && iface.FeatureLen == 0 &&
                           (iface.HasName("Retro 87 Adapter X") || iface.HasName("Retro 87 Keyboard X"));

                case ProtoVariant.IndepLeadjoyXeno:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.InterfaceNum == 3 &&
                           iface.UsagePage == 0xFF80 && iface.Usage == 1 &&
                           iface.InputLen == 65 && iface.OutputLen == 65 && iface.FeatureLen == 0;

                case ProtoVariant.IndepHecateMouseV04:
                    if (iface.IsBluetooth || iface.IsSystemExclusive) return false;
                    if (row.Vid == 0x38EE && row.Pid == 0x000F)
                        return iface.InputLen == 64 && iface.OutputLen == 64 &&
                               iface.HasName("Akko 8K Receiver");
                    if (row.Vid == 0x38EE && row.Pid == 0x000C)
                        return iface.InputLen == 64 && iface.OutputLen == 64;
                    return vendorLen && iface.InputLen >= 64 && iface.OutputLen >= 64;

                case ProtoVariant.IndepAulaGen64:
                    return iface.UsagePage == 0xFFE7 || iface.HasName("AULA");

                case ProtoVariant.KbGanssGs3075t:
                    return iface.HasName("GS3075T");

                case ProtoVariant.KbEweadnS875:
                    return iface.Vid == 0x0C45 && vendorLen && !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           (iface.HasName("SMART875") || iface.HasName("SMART 875")) &&
                           (iface.Pid != 0xFEFE || (iface.InputLen >= 32 && iface.OutputLen >= 32)) &&
                           (iface.Pid != 0x8006 || iface.OutputLen >= 64);

                case ProtoVariant.KbRedsquare:
                    return iface.HasName("RSQ");

                case ProtoVariant.KbKeychronBeacon:
                    return iface.IsBluetooth && !iface.IsSystemExclusive && iface.InputLen >= 3;

                case ProtoVariant.IndepV1stplayerNeo108:
                    return iface.Vid == 0x0C45 && iface.Pid == 0xFEF9 && iface.UsagePage == 0xFF60 &&
                           iface.Usage == 0x61 && !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           iface.InputLen == 65 && iface.OutputLen == 65 && iface.FeatureLen == 0 &&
                           iface.HasName("2.4G Wireless Receiver");

                case ProtoVariant.IndepAulaKbdAa:
                    if (iface.UsagePage < 0xFF00) return false;
                    if (iface.Vid == 0x0C45 && iface.Pid == 0xFEFE)
                        return iface.UsagePage is 0xFF60 or 0xFF68 or 0xFF67 or 0xFF80;
                    if (iface.Vid == 0x38A6)
                        return iface.UsagePage is 0xFF68 or 0xFF67 or 0xFF60;
                    if (iface.Vid == 0x0C45 && iface.Pid == 0xFEF9) return iface.HasName("NUT75");
                    if (iface.Vid == 0x0C45 && iface.Pid == 0x8006) return iface.HasName("LT95");
                    if (iface.Vid == 0x05AC) return iface.HasName("3104");
                    return true;

                case ProtoVariant.IndepGamesirSn:
                    return !iface.IsSystemExclusive && vendorLen && iface.OutputLen >= 32 && iface.InputLen >= 32;

                case ProtoVariant.IndepMchoseV9:
                    if (iface.Vid == 0x3837 && iface.Pid == 0x6008) return false;
                    return row.UsagePage != 0 || (!iface.IsSystemExclusive &&
                                                  iface.OutputLen >= 64 && iface.InputLen >= 64);

                case ProtoVariant.IndepDareuTg:
                    return row.UsagePage != 0x000C ||
                           (!iface.IsSystemExclusive && iface.FeatureLen == 65);

                case ProtoVariant.RapooAescoBa:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.FeatureLen == 0 &&
                           iface.InputLen == 32 && iface.OutputLen == 32;

                case ProtoVariant.IndepXiberiaK03s:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           iface.InputLen == 64 && iface.OutputLen == 64 && iface.HasName("XIBERIA K03S");

                case ProtoVariant.IndepXiberiaK03sBlk:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.InterfaceNum == 0 &&
                           iface.InputLen == 64 && iface.OutputLen == 64 &&
                           iface.HasName("XIBERIA K03S Wireless 7.1");

                case ProtoVariant.IndepAkgN9:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.InterfaceNum == 3 &&
                           iface.InputLen >= 62 && iface.OutputLen >= 62;

                case ProtoVariant.IndepArbiterAkitsu:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.FeatureLen == 65;

                case ProtoVariant.IndepSprimePm1:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.FeatureLen >= 32;

                case ProtoVariant.IndepAlienwareAw920h:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.InterfaceNum == 5 &&
                           iface.InputLen == 62 && iface.OutputLen == 62;

                case ProtoVariant.IndepMsiGm41:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.InterfaceNum == 1 &&
                           iface.InputLen == 7 && iface.OutputLen == 0;

                case ProtoVariant.RogAvneraHs:
                    return vendorLen || iface.FeatureLen >= 64;

                case ProtoVariant.SsArctis7:
                case ProtoVariant.SsArctis9:
                case ProtoVariant.SsProWireless:
                    return vendorLen;

                case ProtoVariant.IndepEweadnYdx:
                    return iface.InputLen >= 6;

                case ProtoVariant.IndepXiaomiM002:
                    return iface.FeatureLen >= 6;

                case ProtoVariant.IndepIkfV11ProV2:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           iface.OutputLen is >= 64 and <= 128 && iface.FeatureLen is >= 12 and <= 128;

                case ProtoVariant.IndepVgnYjx:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           iface.InputLen is >= 11 and <= 65 && iface.OutputLen == 65;

                case ProtoVariant.IndepGamesirC2:
                    if (row.Vid != 0x3537 || row.Pid is not (0x10C8 or 0x6701)) return true;
                    return !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           iface.InputLen == 64 && iface.OutputLen == 64 && iface.FeatureLen == 0;

                case ProtoVariant.IndepAulaSc900:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.InputLen == 33 &&
                           (iface.HasName("SC900PRO") || iface.HasName("SC900 Pro"));

                case ProtoVariant.IndepIncottV09:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.InputLen == 33 &&
                           !iface.HasName("SC900PRO") && !iface.HasName("SC900 Pro");

                case ProtoVariant.IndepRawmJson:
                case ProtoVariant.IndepDeluxM618:
                    return !iface.IsSystemExclusive && iface.InputLen >= 64 && iface.OutputLen >= 64;

                case ProtoVariant.IndepBycomboG5ms:
                    return !iface.IsSystemExclusive && iface.FeatureLen is >= 519 and <= 520;

                case ProtoVariant.IndepAulaG9:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.Usage == 0 &&
                           iface.InputLen == 64;

                case ProtoVariant.IndepAulaX5Ultra:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           iface.InputLen == 64 && iface.OutputLen == 64 && iface.FeatureLen == 0;

                case ProtoVariant.KbTogarT9:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive && iface.FeatureLen == 520 &&
                           ((iface.UsagePage == 0xFF00 && iface.Usage == 1) ||
                            (iface.UsagePage == 0xFF02 && iface.Usage is 1 or 2));

                case ProtoVariant.KbRongyuanFb:
                    return !iface.IsBluetooth && iface.FeatureLen == 65;

                case ProtoVariant.KbRoyuanFb:
                    return iface.Vid == 0x25A7 && iface.Pid == 0x2420 && !iface.IsBluetooth &&
                           iface.FeatureLen == 65;

                case ProtoVariant.IndepDarmosharkV2:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           iface.InputLen == 64 && iface.OutputLen == 64;

                case ProtoVariant.IndepHpE1lv:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           iface.InputLen == 8 && iface.OutputLen == 8 && iface.FeatureLen == 0 &&
                           iface.HasName("HP Engineer 1 Mouse");

                case ProtoVariant.IndepInphicM9:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           iface.InputLen == 8 && iface.OutputLen == 8 && iface.FeatureLen == 0;

                case ProtoVariant.IndepInphicBykc:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           iface.InputLen >= 32 && iface.OutputLen >= 16 && iface.FeatureLen == 0;

                case ProtoVariant.IndepIcarusV2:
                case ProtoVariant.IndepAjazzNearlink:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           iface.InputLen == 64 && iface.OutputLen == 64;

                case ProtoVariant.IndepRoccatSyn:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           iface.InputLen >= 64 && iface.OutputLen >= 64;

                case ProtoVariant.IndepMchoseBlk:
                    return !iface.IsBluetooth && !iface.IsSystemExclusive &&
                           iface.InputLen >= 64 && iface.OutputLen >= 64;

                case ProtoVariant.IndepMchoseAudioMc:
                    return row.UsagePage != 0 || (!iface.IsSystemExclusive &&
                                                  iface.OutputLen >= 64 && iface.InputLen >= 10);

                case ProtoVariant.IndepMchoseG7max:
                    return !iface.IsSystemExclusive && iface.InputLen >= 10;

                case ProtoVariant.IndepAulaV24gRx:
                case ProtoVariant.IndepAulaSc580:
                case ProtoVariant.IndepValkyriePar:
                    return true;

                default:
                    return true;
            }
        }

        /// <summary>ATK 幻影 8K（373B:12F5 MI_03）不能吃 54L15 的通用行，反之亦然。</summary>
        private static bool IsPhantom8K(HidIface iface)
            => iface.Vid == 0x373B && iface.Pid == 0x12F5 && iface.InterfaceNum == 3 &&
               iface.UsagePage == 0xFF05 && iface.Usage == 1 && iface.InputLen == 64 &&
               iface.OutputLen == 64 && iface.FeatureLen == 0;
    }
}
