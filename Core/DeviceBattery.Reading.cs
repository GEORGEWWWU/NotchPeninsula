using System;

namespace NotchPeninsula
{
    internal enum ProtoPower : byte
    {
        Unknown,
        Discharging,
        Charging,
        Full,
        Sleeping,
        Offline
    }

    /// <summary>一台设备一次探测的结果。解析器只填这个结构，不碰任何 Win32。</summary>
    internal struct ProtoReading
    {
        public bool Valid;
        public bool Estimated;        // 由电压曲线 / 档位换算得来，不是设备直接给的百分比
        public bool Asleep;           // 休眠：设备在线但没报电量
        public bool Offline;          // 接收器在、设备不在
        public bool LinkOnline;       // 接收器确认链路在，但没有电量
        public int Percent;           // -1 = 未知
        public ProtoPower Power;
        public int VoltageMv;
        public ProtoConn Conn;
        public ProtoKind Kind;
        public string Name;
        public string Brand;

        public static ProtoReading Create(ProtoRow row, HidIface iface)
        {
            return new ProtoReading
            {
                Percent = -1,
                Power = ProtoPower.Unknown,
                Conn = row.Has(ProtoFlags.Wired) ? ProtoConn.Wired
                     : iface.IsBluetooth ? ProtoConn.Bt : row.Conn,
                Kind = row.Kind,
                Name = row.Name,
                Brand = row.Brand,
            };
        }

        public bool IsCharging => Power is ProtoPower.Charging or ProtoPower.Full;
    }

    internal static partial class DeviceBattery
    {
        // ── 校验和 ────────────────────────────────────────────────
        internal static byte CrcXor(ReadOnlySpan<byte> data, int start, int end)
        {
            byte crc = 0;
            int last = Math.Min(end, data.Length - 1);
            for (int i = Math.Max(0, start); i <= last; i++) crc ^= data[i];
            return crc;
        }

        internal static byte CrcSum(ReadOnlySpan<byte> data, int start, int end)
        {
            byte sum = 0;
            int last = Math.Min(end, data.Length - 1);
            for (int i = Math.Max(0, start); i <= last; i++) sum = unchecked((byte)(sum + data[i]));
            return sum;
        }

        /// <summary>Compx 帧校验：(0x55 - 前 16 字节之和) &amp; 0xFF。</summary>
        internal static byte CrcCompx(ReadOnlySpan<byte> frame)
        {
            int sum = 0;
            for (int i = 0; i < 16 && i < frame.Length; i++) sum += frame[i];
            return unchecked((byte)(0x55 - sum));
        }

        /// <summary>CRC16-CCITT-FALSE：poly 0x1021、init 0xFFFF（Jieli JL_RCSP 用）。</summary>
        internal static ushort Crc16CcittFalse(ReadOnlySpan<byte> data)
        {
            ushort crc = 0xFFFF;
            foreach (byte b in data)
            {
                crc ^= (ushort)(b << 8);
                for (int bit = 0; bit < 8; bit++)
                    crc = (crc & 0x8000) != 0 ? (ushort)((crc << 1) ^ 0x1021) : (ushort)(crc << 1);
            }
            return crc;
        }

        /// <summary>解析器共用：够长才读，越界一律当解析失败，绝不让异常冒到引擎线程。</summary>
        internal static bool Has(ReadOnlySpan<byte> buf, int index) => (uint)index < (uint)buf.Length;
    }
}
