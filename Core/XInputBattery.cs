using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace NotchPeninsula
{
    /// <summary>
    /// Xbox 手柄电量。
    ///
    /// <para>手柄的电池不走 HID 厂商协议（也不在协议表里），而是 XInput 自己的接口：
    /// <c>XInputGetBatteryInformation</c> 返回 0=空 / 1=低 / 2=中 / 3=满 四档，
    /// 没有百分比。这里按 5 / 30 / 65 / 100 映射，并标记为估算值。</para>
    /// </summary>
    internal static class XInputBattery
    {
        private enum BatteryLevel : byte
        {
            Empty = 0,
            Low = 1,
            Medium = 2,
            Full = 3
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XINPUT_BATTERY_INFORMATION
        {
            public byte BatteryType;    // 0 断开 / 1 有线 / 2 碱性 / 3 锂电 / 4 未知
            public byte BatteryLevel;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XINPUT_GAMEPAD
        {
            public ushort Buttons;
            public byte LeftTrigger;
            public byte RightTrigger;
            public short LeftThumbX;
            public short LeftThumbY;
            public short RightThumbX;
            public short RightThumbY;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct XINPUT_STATE
        {
            public uint PacketNumber;
            public XINPUT_GAMEPAD Gamepad;
        }

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetState")]
        private static extern uint XInputGetState14(uint index, out XINPUT_STATE state);

        [DllImport("xinput1_4.dll", EntryPoint = "XInputGetBatteryInformation")]
        private static extern uint XInputGetBatteryInfo14(uint index, byte deviceType, out XINPUT_BATTERY_INFORMATION info);

        // 老系统只有 1_3；找不到 1_4 时退回去
        [DllImport("xinput1_3.dll", EntryPoint = "XInputGetBatteryInformation")]
        private static extern uint XInputGetBatteryInfo13(uint index, byte deviceType, out XINPUT_BATTERY_INFORMATION info);

        private static bool _useLegacy;

        public static List<BatteryDevice> Collect()
        {
            var result = new List<BatteryDevice>(2);

            for (uint slot = 0; slot < 4; slot++)
            {
                XINPUT_BATTERY_INFORMATION info;
                try
                {
                    uint err = _useLegacy
                        ? XInputGetBatteryInfo13(slot, 0, out info)
                        : XInputGetBatteryInfo14(slot, 0, out info);

                    if (err != 0 && !_useLegacy)
                    {
                        // 没有 xinput1_4.dll（或导出缺失）：切到 1_3 再来一遍
                        _useLegacy = true;
                        err = XInputGetBatteryInfo13(slot, 0, out info);
                    }
                    if (err != 0) continue;
                }
                catch (DllNotFoundException) { return result; }
                catch (EntryPointNotFoundException) { _useLegacy = true; continue; }

                // 0 = 没插电池 / 没连；1 = 有线（永远满，不显示）
                if (info.BatteryType is 0 or 1) continue;

                int pct = info.BatteryLevel switch
                {
                    (byte)BatteryLevel.Full => 100,
                    (byte)BatteryLevel.Medium => 65,
                    (byte)BatteryLevel.Low => 30,
                    _ => 5
                };

                string name = $"Xbox 控制器 {slot + 1}";
                result.Add(new BatteryDevice($"xinput:{slot}", name, pct,
                    info.BatteryLevel == (byte)BatteryLevel.Full && info.BatteryType == 1,
                    BatteryTransport.Wireless24G));
            }

            return result;
        }
    }
}
