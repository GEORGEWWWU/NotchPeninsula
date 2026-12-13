using System;

namespace NotchPeninsula
{
    /// <summary>
    /// 各协议族的探测入口：按协议行分派到具体族的请求/解析实现。
    ///
    /// <para>每个族的实现都在自己的 partial 文件里（Parsers.Razer.cs / Parsers.Asus.cs …），
    /// 因为它们的请求帧形态差异极大：有的要 Feature 91 字节，有的要中断写 64 字节，
    /// 有的只能被动听。公共时序（先清积压、超时、重试）在这里统一做。</para>
    /// </summary>
    internal static partial class FamilyProbe
    {
        public static ProtoReading Read(ProtoRow row, HidIface iface, DeviceBattery.HidSession session, HidIface[] all)
        {
            var reading = ProtoReading.Create(row, iface);

            try
            {
                // 被动监听的行只收报文，不发任何东西（手柄周期状态帧、键盘的主动上报）
                if (row.Has(ProtoFlags.PassiveOnly) || row.Tx == ProtoTx.Listen)
                {
                    ReadPassive(row, session, ref reading);
                    return reading;
                }

                // 需要「发一帧再读一帧」的族，先清掉积压的输入报文，
                // 否则很容易把上一轮的应答当成这一轮的。
                if (row.Has(ProtoFlags.DrainFirst)) session.Drain();

                switch (row.Family)
                {
                    case ProtoFamily.Razer90: ProbeRazer(row, iface, session, ref reading); break;
                    case ProtoFamily.Sinowealth: ProbeSinowealth(row, iface, session, ref reading); break;
                    case ProtoFamily.Compx: ProbeCompx(row, iface, session, ref reading); break;
                    case ProtoFamily.AtkNordic: ProbeAtk(row, iface, session, ref reading); break;
                    case ProtoFamily.Asus: ProbeAsus(row, iface, session, ref reading); break;
                    case ProtoFamily.Corsair: ProbeCorsair(row, iface, session, ref reading); break;
                    case ProtoFamily.SteelSeries: ProbeSteelSeries(row, iface, session, ref reading); break;
                    case ProtoFamily.HyperX: ProbeHyperX(row, iface, session, ref reading); break;
                    case ProtoFamily.RapooPush: ProbeRapoo(row, iface, session, ref reading); break;
                    case ProtoFamily.Ajazz: ProbeAjazz(row, iface, session, ref reading); break;
                    case ProtoFamily.JieliTlv: ProbeJieli(row, iface, session, ref reading); break;
                    case ProtoFamily.Keyboard: ProbeKeyboard(row, iface, session, ref reading); break;
                    case ProtoFamily.Indep: ProbeIndep(row, iface, session, ref reading); break;
                    case ProtoFamily.Hidpp: ProbeHidpp(row, iface, session, ref reading); break;
                    case ProtoFamily.StdUsage: ProbeStdUsage(row, iface, session, ref reading); break;
                }

                if (row.Has(ProtoFlags.Retry2) && !reading.Valid)
                {
                    session.Drain();
                    switch (row.Family)
                    {
                        case ProtoFamily.Razer90: ProbeRazer(row, iface, session, ref reading); break;
                        case ProtoFamily.Sinowealth: ProbeSinowealth(row, iface, session, ref reading); break;
                        case ProtoFamily.Compx: ProbeCompx(row, iface, session, ref reading); break;
                        case ProtoFamily.AtkNordic: ProbeAtk(row, iface, session, ref reading); break;
                        case ProtoFamily.Asus: ProbeAsus(row, iface, session, ref reading); break;
                        case ProtoFamily.Corsair: ProbeCorsair(row, iface, session, ref reading); break;
                        case ProtoFamily.SteelSeries: ProbeSteelSeries(row, iface, session, ref reading); break;
                        case ProtoFamily.HyperX: ProbeHyperX(row, iface, session, ref reading); break;
                        case ProtoFamily.RapooPush: ProbeRapoo(row, iface, session, ref reading); break;
                        case ProtoFamily.Ajazz: ProbeAjazz(row, iface, session, ref reading); break;
                        case ProtoFamily.Keyboard: ProbeKeyboard(row, iface, session, ref reading); break;
                        case ProtoFamily.Indep: ProbeIndep(row, iface, session, ref reading); break;
                    }
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"[外设电量] {row.Name} 探测异常：{ex.Message}");
            }

            return reading;
        }

        private static void ReadPassive(ProtoRow row, DeviceBattery.HidSession session, ref ProtoReading reading)
        {
            var buf = new byte[Math.Max(session.InputLen, 512)];
            for (int i = 0; i < 4; i++)
            {
                int n = session.ReadInput(buf, 240);
                if (n <= 0) return;
                if (Parse(row, buf.AsSpan(0, n), ref reading)) return;
            }
        }

        /// <summary>纯函数解析层：只认字节，不碰任何句柄，便于单测与被动监听复用。</summary>
        internal static bool Parse(ProtoRow row, ReadOnlySpan<byte> frame, ref ProtoReading reading)
        {
            try
            {
                return row.Family switch
                {
                    ProtoFamily.Razer90 => ParseRazer(row, frame, ref reading),
                    ProtoFamily.Sinowealth => ParseSinowealth(row, frame, ref reading),
                    ProtoFamily.Compx => ParseCompx(row, frame, ref reading),
                    ProtoFamily.AtkNordic => ParseAtk(row, frame, ref reading),
                    ProtoFamily.Asus => ParseAsus(row, frame, ref reading),
                    ProtoFamily.Corsair => ParseCorsair(row, frame, ref reading),
                    ProtoFamily.SteelSeries => ParseSteelSeries(row, frame, ref reading),
                    ProtoFamily.HyperX => ParseHyperX(row, frame, ref reading),
                    ProtoFamily.RapooPush => ParseRapoo(row, frame, ref reading),
                    ProtoFamily.Ajazz => ParseAjazz(row, frame, ref reading),
                    ProtoFamily.JieliTlv => ParseJieli(row, frame, ref reading),
                    ProtoFamily.Keyboard => ParseKeyboard(row, frame, ref reading),
                    ProtoFamily.Indep => ParseIndep(row, frame, ref reading),
                    ProtoFamily.Hidpp => ParseHidpp(row, frame, ref reading),
                    ProtoFamily.StdUsage => ParseStdUsage(row, frame, ref reading),
                    _ => false
                };
            }
            catch { return false; }
        }
    }
}
