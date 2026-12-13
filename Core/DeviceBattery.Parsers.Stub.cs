using System;
using static NotchPeninsula.DeviceBattery;

namespace NotchPeninsula
{
    /// <summary>ASUS / Corsair 的纯解析分派，以及尚无表行的 HID++ / 标准电量用途占位。</summary>
    internal static partial class FamilyProbe
    {
        private static bool ProbeHidpp(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r) => false;
        private static bool ProbeStdUsage(ProtoRow row, HidIface iface, DeviceBattery.HidSession s, ref ProtoReading r) => false;

        private static bool ParseAsus(ProtoRow row, ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            return row.Variant switch
            {
                ProtoVariant.RogAvneraHs => ParseRogAvnera(f, 0, ref r),
                ProtoVariant.RogKbV1201 or ProtoVariant.RogOmniKb => ParseRogKb(f, 0, ref r),
                _ => ParseRog(f, ref r)
            };
        }

        private static bool ParseCorsair(ProtoRow row, ReadOnlySpan<byte> f, ref ProtoReading r)
        {
            switch (row.Variant)
            {
                case ProtoVariant.CorsairVoidElite:
                    return ParseCorsairVoidElite(f, ref r);
                case ProtoVariant.CorsairLegacyNxp:
                    return ParseCorsairLegacy(f, ref r);
                default:
                    if (!ParseCorsairBragi(f, out int raw) || raw is <= 0 or > 1000) return false;
                    r.Percent = ClampPercent(RoundDiv((uint)raw, 10));
                    r.Power = ProtoPower.Discharging;
                    r.Valid = true;
                    return true;
            }
        }

        private static bool ParseHidpp(ProtoRow row, ReadOnlySpan<byte> frame, ref ProtoReading reading) => false;
        private static bool ParseStdUsage(ProtoRow row, ReadOnlySpan<byte> frame, ref ProtoReading reading) => false;
    }
}
