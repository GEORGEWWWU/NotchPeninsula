using System;
using System.Collections.Generic;

namespace NotchPeninsula
{
    /// <summary>
    /// 蓝牙设备电量。
    ///
    /// <para>不建 GATT 连接：Windows 已经把所有蓝牙设备的电量聚合进设备属性
    /// <c>DEVPKEY_Bluetooth_Battery</c>（{104EA319-6EE2-4701-BD47-8DDBF425BBE5}, 2），
    /// 与「设置 → 蓝牙和设备」显示的数字同源。经典蓝牙（A2DP/HFP）和 BLE 都是这条。</para>
    ///
    /// <para>两个必须做的过滤：
    /// ① <c>DEVPKEY_Device_IsConnected</c>（{83DA6326-...}, 15）为 0 —— 断开的设备属性里
    ///    还留着上次的电量，直接用会显示一台根本没连的设备；
    /// ② 同一个耳机同时挂着「Hands-Free」与「立体声」多个节点，名字归一后去重。</para>
    /// </summary>
    internal static unsafe partial class DeviceBattery
    {
        private static DEVPROPKEY KeyBtBattery = MakeKey(
            MakeGuid(0x104EA319, 0x6EE2, 0x4701, 0xBD, 0x47, 0x8D, 0xDB, 0xF4, 0x25, 0xBB, 0xE5), 2);

        private static DEVPROPKEY KeyDeviceConnected = MakeKey(
            MakeGuid(0x83DA6326, 0x97A6, 0x4088, 0x94, 0x53, 0xA1, 0x92, 0x3F, 0x57, 0x3B, 0x29), 15);

        private static DEVPROPKEY KeyFriendlyName = MakeKey(
            MakeGuid(0xA45C254E, 0xDF1C, 0x4EFD, 0x80, 0x20, 0x67, 0xD1, 0x46, 0xA8, 0x50, 0xE0), 14);

        private static DEVPROPKEY KeyDeviceDesc = MakeKey(
            MakeGuid(0xA45C254E, 0xDF1C, 0x4EFD, 0x80, 0x20, 0x67, 0xD1, 0x46, 0xA8, 0x50, 0xE0), 2);

        private static List<BatteryDevice> ProbeBluetoothBatteries()
        {
            var result = new List<BatteryDevice>(2);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            IntPtr set = SetupDiGetClassDevsW(IntPtr.Zero, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_ALLCLASSES);
            if (set == new IntPtr(-1) || set == IntPtr.Zero) return result;

            try
            {
                for (uint i = 0; ; i++)
                {
                    var data = new SP_DEVINFO_DATA { CbSize = (uint)sizeof(SP_DEVINFO_DATA) };
                    if (!SetupDiEnumDeviceInfo(set, i, ref data)) break;

                    var batt = ReadPropBytes(set, ref data, ref KeyBtBattery, 1);
                    if (batt == null || batt[0] > 100) continue;

                    var connected = ReadPropBytes(set, ref data, ref KeyDeviceConnected, 1);
                    if (connected != null && connected[0] == 0) continue;

                    string? raw = ReadPropString(set, ref data, ref KeyFriendlyName)
                                  ?? ReadPropString(set, ref data, ref KeyDeviceDesc);
                    string name = CleanName(raw ?? "", "蓝牙设备");
                    string key = "bt:" + NameKey(name);
                    if (!seen.Add(key)) continue;

                    result.Add(new BatteryDevice(key, name, batt[0], false, BatteryTransport.Bluetooth));
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"[外设电量] 蓝牙枚举失败：{ex.Message}");
            }
            finally { SetupDiDestroyDeviceInfoList(set); }

            return result;
        }
    }
}
