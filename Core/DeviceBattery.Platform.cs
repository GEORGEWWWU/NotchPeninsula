using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace NotchPeninsula
{
    /// <summary>
    /// 外设电量的 Win32 层：HID 接口枚举、报文收发、系统电池、设备属性。
    /// 只放平台调用与数据搬运，协议逻辑一行都不在这里。
    /// </summary>
    internal static unsafe partial class DeviceBattery
    {
        // ── 系统电池 ───────────────────────────────────────────────
        [StructLayout(LayoutKind.Sequential)]
        private struct SYSTEM_POWER_STATUS
        {
            public byte ACLineStatus;
            public byte BatteryFlag;
            public byte BatteryLifePercent;
            public byte SystemStatusFlag;
            public uint BatteryLifeTime;
            public uint BatteryFullLifeTime;
        }

        [DllImport("kernel32.dll")]
        private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);

        private static BatteryDevice? ProbeSystemBattery()
        {
            if (!GetSystemPowerStatus(out var s)) return null;
            // 128 = 无系统电池（台式机），255 = 未知
            if ((s.BatteryFlag & 128) != 0 || s.BatteryLifePercent == 255) return null;

            int pct = Math.Min(100, (int)s.BatteryLifePercent);
            bool charging = s.ACLineStatus == 1 || (s.BatteryFlag & 8) != 0;
            return new BatteryDevice("sys:laptop", "本机电池", pct, charging, BatteryTransport.System);
        }

        // ── SetupDi / 设备属性 ─────────────────────────────────────
        [StructLayout(LayoutKind.Sequential)]
        internal struct GUID
        {
            public uint Data1;
            public ushort Data2;
            public ushort Data3;
            public fixed byte Data4[8];
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct DEVPROPKEY
        {
            public GUID FmtId;
            public uint Pid;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct SP_DEVINFO_DATA
        {
            public uint CbSize;
            public GUID ClassGuid;
            public uint DevInst;
            public IntPtr Reserved;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct SP_DEVICE_INTERFACE_DATA
        {
            public uint CbSize;
            public GUID InterfaceClassGuid;
            public uint Flags;
            public IntPtr Reserved;
        }

        private const uint DIGCF_PRESENT = 0x02;
        private const uint DIGCF_ALLCLASSES = 0x04;
        private const uint DIGCF_DEVICEINTERFACE = 0x10;

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(IntPtr classGuid, string? enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr SetupDiGetClassDevsW(ref GUID classGuid, string? enumerator, IntPtr hwndParent, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInfo(IntPtr set, uint index, ref SP_DEVINFO_DATA data);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDevicePropertyW(IntPtr set, ref SP_DEVINFO_DATA data,
            ref DEVPROPKEY key, out uint type, byte* buffer, uint bufferSize, out uint required, uint flags);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiEnumDeviceInterfaces(IntPtr set, IntPtr devInfo,
            ref GUID interfaceClass, uint index, ref SP_DEVICE_INTERFACE_DATA data);

        [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr set, ref SP_DEVICE_INTERFACE_DATA data,
            byte* detail, uint detailSize, out uint required, IntPtr devInfo);

        [DllImport("setupapi.dll", SetLastError = true)]
        private static extern bool SetupDiDestroyDeviceInfoList(IntPtr set);

        internal static GUID MakeGuid(uint d1, ushort d2, ushort d3,
            byte a, byte b, byte c, byte d, byte e, byte f, byte g, byte h)
        {
            var guid = new GUID { Data1 = d1, Data2 = d2, Data3 = d3 };
            guid.Data4[0] = a; guid.Data4[1] = b; guid.Data4[2] = c; guid.Data4[3] = d;
            guid.Data4[4] = e; guid.Data4[5] = f; guid.Data4[6] = g; guid.Data4[7] = h;
            return guid;
        }

        internal static DEVPROPKEY MakeKey(GUID fmt, uint pid) => new() { FmtId = fmt, Pid = pid };

        internal static string? ReadPropString(IntPtr set, ref SP_DEVINFO_DATA data, ref DEVPROPKEY key)
        {
            byte* buf = stackalloc byte[512];
            if (!SetupDiGetDevicePropertyW(set, ref data, ref key, out _, buf, 512, out _, 0)) return null;
            string s = new string((char*)buf).Trim();
            return s.Length == 0 ? null : s;
        }

        internal static byte[]? ReadPropBytes(IntPtr set, ref SP_DEVINFO_DATA data, ref DEVPROPKEY key, int size)
        {
            byte* buf = stackalloc byte[64];
            if (!SetupDiGetDevicePropertyW(set, ref data, ref key, out _, buf, 64, out uint required, 0)) return null;
            if (required < size) return null;
            var result = new byte[size];
            for (int i = 0; i < size; i++) result[i] = buf[i];
            return result;
        }

        // ── HID 接口枚举 ───────────────────────────────────────────
        [StructLayout(LayoutKind.Sequential)]
        private struct HIDD_ATTRIBUTES
        {
            public uint Size;
            public ushort VendorID;
            public ushort ProductID;
            public ushort VersionNumber;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct HIDP_CAPS
        {
            public ushort Usage;
            public ushort UsagePage;
            public ushort InputReportByteLength;
            public ushort OutputReportByteLength;
            public ushort FeatureReportByteLength;
            public fixed ushort Reserved[17];
            public ushort NumberLinkCollectionNodes;
            public ushort NumberInputButtonCaps;
            public ushort NumberInputValueCaps;
            public ushort NumberInputDataIndices;
            public ushort NumberOutputButtonCaps;
            public ushort NumberOutputValueCaps;
            public ushort NumberOutputDataIndices;
            public ushort NumberFeatureButtonCaps;
            public ushort NumberFeatureValueCaps;
            public ushort NumberFeatureDataIndices;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct HIDP_VALUE_CAPS
        {
            public ushort UsagePage;
            public byte ReportId;
            public byte IsAlias;
            public ushort BitField;
            public ushort LinkCollection;
            public ushort LinkUsage;
            public ushort LinkUsagePage;
            public byte IsRange;
            public byte IsStringRange;
            public byte IsDesignatorRange;
            public byte IsAbsolute;
            public byte HasNull;
            public byte Reserved;
            public ushort BitSize;
            public ushort ReportCount;
            public fixed ushort Reserved2[5];
            public uint UnitsExp;
            public uint Units;
            public int LogicalMin;
            public int LogicalMax;
            public int PhysicalMin;
            public int PhysicalMax;
            public ushort UsageMin;
            public ushort UsageMax;
            public ushort StringMin;
            public ushort StringMax;
            public ushort DesignatorMin;
            public ushort DesignatorMax;
            public ushort DataIndexMin;
            public ushort DataIndexMax;
        }

        private const uint GENERIC_READ = 0x80000000;
        private const uint GENERIC_WRITE = 0x40000000;
        private const uint FILE_SHARE_READ = 0x01;
        private const uint FILE_SHARE_WRITE = 0x02;
        private const uint OPEN_EXISTING = 3;
        private const uint FILE_FLAG_OVERLAPPED = 0x40000000;
        private const int ERROR_IO_PENDING = 997;
        private const int HIDP_REPORT_INPUT = 0;
        private const int HIDP_REPORT_OUTPUT = 1;
        private const int HIDP_REPORT_FEATURE = 2;
        private const int HIDP_STATUS_SUCCESS = 0x00110000;
        private const int IoTimeoutMs = 90;

        [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out GUID guid);
        [DllImport("hid.dll")] private static extern bool HidD_GetAttributes(IntPtr dev, out HIDD_ATTRIBUTES attrs);
        [DllImport("hid.dll", CharSet = CharSet.Unicode)]
        private static extern bool HidD_GetProductString(IntPtr dev, byte* buf, uint len);
        [DllImport("hid.dll", CharSet = CharSet.Unicode)]
        private static extern bool HidD_GetManufacturerString(IntPtr dev, byte* buf, uint len);
        [DllImport("hid.dll")] private static extern bool HidD_GetPreparsedData(IntPtr dev, out IntPtr preparsed);
        [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr preparsed);
        [DllImport("hid.dll")] private static extern bool HidD_GetFeature(IntPtr dev, byte* buf, uint len);
        [DllImport("hid.dll")] private static extern bool HidD_SetFeature(IntPtr dev, byte* buf, uint len);
        [DllImport("hid.dll")] private static extern bool HidD_SetOutputReport(IntPtr dev, byte* buf, uint len);
        [DllImport("hid.dll")] private static extern bool HidD_GetInputReport(IntPtr dev, byte* buf, uint len);
        [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr preparsed, out HIDP_CAPS caps);
        [DllImport("hid.dll")] private static extern int HidP_GetValueCaps(int reportType, HIDP_VALUE_CAPS* caps, ref ushort len, IntPtr preparsed);
        [DllImport("hid.dll")] private static extern int HidP_GetUsageValue(int reportType, ushort usagePage, ushort linkCollection,
            ushort usage, out uint value, IntPtr preparsed, byte* report, uint reportLen);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sec, uint creation, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CloseHandle(IntPtr h);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ReadFile(IntPtr h, byte* buf, uint n, out uint read, NativeOverlapped* ov);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool WriteFile(IntPtr h, byte* buf, uint n, out uint written, NativeOverlapped* ov);
        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern IntPtr CreateEventW(IntPtr sec, bool manual, bool initial, string? name);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern uint WaitForSingleObject(IntPtr h, uint ms);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetOverlappedResult(IntPtr h, NativeOverlapped* ov, out uint transferred, bool wait);
        [DllImport("kernel32.dll", SetLastError = true)] private static extern bool CancelIoEx(IntPtr h, NativeOverlapped* ov);

        private static bool ReadOverlapped(IntPtr h, byte* buf, uint len, int timeoutMs, out uint read)
        {
            read = 0;
            IntPtr evt = CreateEventW(IntPtr.Zero, true, false, null);
            if (evt == IntPtr.Zero) return false;
            try
            {
                var ov = new NativeOverlapped { EventHandle = evt };
                if (ReadFile(h, buf, len, out uint r, &ov)) { read = r; return true; }
                if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING) return false;
                if (WaitForSingleObject(evt, (uint)timeoutMs) != 0) { CancelIoEx(h, &ov); return false; }
                if (!GetOverlappedResult(h, &ov, out r, false)) return false;
                read = r;
                return true;
            }
            finally { CloseHandle(evt); }
        }

        private static bool WriteOverlapped(IntPtr h, byte* buf, uint len, int timeoutMs)
        {
            IntPtr evt = CreateEventW(IntPtr.Zero, true, false, null);
            if (evt == IntPtr.Zero) return false;
            try
            {
                var ov = new NativeOverlapped { EventHandle = evt };
                if (WriteFile(h, buf, len, out _, &ov)) return true;
                if (Marshal.GetLastWin32Error() != ERROR_IO_PENDING) return false;
                if (WaitForSingleObject(evt, (uint)timeoutMs) != 0) { CancelIoEx(h, &ov); return false; }
                return GetOverlappedResult(h, &ov, out _, false);
            }
            finally { CloseHandle(evt); }
        }

        /// <summary>
        /// 枚举所有在架的 HID collection。这里只读描述符与字符串，不发任何报文，
        /// 所以不会打扰设备；真正的协议探测由引擎在拿到接口列表后按需做。
        /// </summary>
        private static HidIface[] EnumerateHidInterfaces()
        {
            HidD_GetHidGuid(out var hidGuid);
            IntPtr set = SetupDiGetClassDevsW(ref hidGuid, null, IntPtr.Zero, DIGCF_PRESENT | DIGCF_DEVICEINTERFACE);
            if (set == new IntPtr(-1) || set == IntPtr.Zero) return [];

            var list = new List<HidIface>(64);
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            try
            {
                for (uint i = 0; ; i++)
                {
                    var ifData = new SP_DEVICE_INTERFACE_DATA
                    {
                        CbSize = (uint)sizeof(SP_DEVICE_INTERFACE_DATA),
                        InterfaceClassGuid = hidGuid
                    };
                    if (!SetupDiEnumDeviceInterfaces(set, IntPtr.Zero, ref hidGuid, i, ref ifData)) break;

                    SetupDiGetDeviceInterfaceDetailW(set, ref ifData, null, 0, out uint required, IntPtr.Zero);
                    if (required < 8 || required > 4096) continue;

                    byte[] detail = new byte[required];
                    string path;
                    fixed (byte* pDetail = detail)
                    {
                        *(uint*)pDetail = (uint)(IntPtr.Size == 8 ? 8 : 6);
                        if (!SetupDiGetDeviceInterfaceDetailW(set, ref ifData, pDetail, required, out _, IntPtr.Zero))
                            continue;
                        path = new string((char*)(pDetail + 4));
                    }
                    if (path.Length == 0 || !seen.Add(path)) continue;

                    var iface = DescribeInterface(path);
                    if (iface != null) list.Add(iface);
                }
            }
            catch (Exception ex)
            {
                Logger.Debug($"[外设电量] HID 枚举失败：{ex.Message}");
            }
            finally { SetupDiDestroyDeviceInfoList(set); }

            return list.ToArray();
        }

        private static HidIface? DescribeInterface(string path)
        {
            // 只读打开足够拿描述符与字符串；能读写才有中断通道，但那要等探测时再开。
            IntPtr dev = CreateFileW(path, 0, FILE_SHARE_READ | FILE_SHARE_WRITE,
                IntPtr.Zero, OPEN_EXISTING, 0, IntPtr.Zero);
            if (dev == new IntPtr(-1)) dev = IntPtr.Zero;

            IntPtr preparsed = IntPtr.Zero;
            try
            {
                if (dev == IntPtr.Zero) return null;

                var attrs = new HIDD_ATTRIBUTES { Size = (uint)sizeof(HIDD_ATTRIBUTES) };
                if (!HidD_GetAttributes(dev, out attrs)) return null;
                if (!HidD_GetPreparsedData(dev, out preparsed) || preparsed == IntPtr.Zero) return null;
                if (HidP_GetCaps(preparsed, out var caps) != HIDP_STATUS_SUCCESS) return null;

                var iface = new HidIface
                {
                    Path = path,
                    GroupKey = GroupKeyOf(path),
                    Vid = attrs.VendorID,
                    Pid = attrs.ProductID,
                    Version = attrs.VersionNumber,
                    UsagePage = caps.UsagePage,
                    Usage = caps.Usage,
                    InputLen = caps.InputReportByteLength,
                    OutputLen = caps.OutputReportByteLength,
                    FeatureLen = caps.FeatureReportByteLength,
                    InterfaceNum = InterfaceNumOf(path),
                    IsBluetooth = IsBluetoothPath(path),
                };

                byte[] nameBuf = new byte[512];
                fixed (byte* pName = nameBuf)
                {
                    iface.Product = HidD_GetProductString(dev, pName, 512) ? new string((char*)pName).Trim() : "";
                    iface.Manufacturer = HidD_GetManufacturerString(dev, pName, 512) ? new string((char*)pName).Trim() : "";
                }

                iface.IsSystemExclusive = IsSystemExclusiveCollection(iface);
                return iface;
            }
            catch { return null; }
            finally
            {
                if (preparsed != IntPtr.Zero) HidD_FreePreparsedData(preparsed);
                if (dev != IntPtr.Zero) CloseHandle(dev);
            }
        }

        /// <summary>键鼠的顶层集合（以及笔/触控等系统用途）不能发私有命令，只能读 Feature。</summary>
        private static bool IsSystemExclusiveCollection(HidIface iface)
        {
            if (iface.UsagePage == 0x0001)
                return iface.Usage is 0x0001 or 0x0002 or 0x0004 or 0x0005 or 0x0006 or 0x0007;
            if (iface.UsagePage == 0x000D)
                return iface.Usage is 0x0001 or 0x0002 or 0x0004 or 0x0005;
            return false;
        }

        /// <summary>设备实例路径里 mi_02 → 2；没有 mi_ 段返回 -1。</summary>
        private static int InterfaceNumOf(string path)
        {
            int at = path.IndexOf("&mi_", StringComparison.OrdinalIgnoreCase);
            if (at < 0) return -1;
            int start = at + 4;
            if (start + 2 > path.Length) return -1;
            return int.TryParse(path.AsSpan(start, 2), System.Globalization.NumberStyles.HexNumber, null, out int mi)
                ? mi : -1;
        }

        /// <summary>\\?\hid#vid_xxxx&amp;pid_yyyy&amp;mi_02&amp;col01#7&amp;1234&amp;0&amp;0000#{guid} → vid_xxxx&amp;pid_yyyy&amp;mi_02。</summary>
        private static string GroupKeyOf(string path)
        {
            int first = path.IndexOf('#');
            if (first < 0) return path;
            int second = path.IndexOf('#', first + 1);
            if (second < 0) return path;

            string middle = path.Substring(first + 1, second - first - 1);
            int col = middle.IndexOf("&col", StringComparison.OrdinalIgnoreCase);
            return col > 0 ? middle[..col] : middle;
        }

        private static bool IsBluetoothPath(string path)
            => path.Contains("bth", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("{00001124", StringComparison.OrdinalIgnoreCase) ||
               path.Contains("{00001812", StringComparison.OrdinalIgnoreCase);

        // ── 电压 → 百分比 ──────────────────────────────────────────
        /// <summary>
        /// 单锂电电压曲线。三条曲线都是实测拟合出来的，不要换成「线性 3.3V~4.2V」那种，
        /// 中段会偏 10% 以上。
        /// </summary>
        internal static int MillivoltsToPercent(int mv, ProtoCurve curve)
        {
            if (mv <= 0) return -1;

            ReadOnlySpan<(int Mv, int Pct)> table = curve switch
            {
                ProtoCurve.Solaar13Pt =>
                [
                    (4186, 100), (4067, 90), (3989, 80), (3922, 70), (3853, 60), (3796, 50),
                    (3752, 40), (3711, 30), (3671, 20), (3610, 10), (3500, 5), (3400, 2), (3300, 0)
                ],
                ProtoCurve.LogiG535 =>
                [
                    (4200, 100), (4100, 95), (4000, 85), (3900, 70), (3800, 50),
                    (3700, 30), (3600, 15), (3500, 5), (3400, 0)
                ],
                ProtoCurve.AirohaBarracuda =>
                [
                    (4250, 100), (4150, 95), (4050, 85), (3950, 70), (3850, 50),
                    (3750, 30), (3650, 15), (3550, 5), (3450, 0)
                ],
                _ =>
                [
                    (4180, 100), (4060, 90), (3980, 80), (3920, 70), (3860, 60), (3810, 50),
                    (3770, 40), (3730, 30), (3680, 20), (3580, 10), (3350, 0)
                ]
            };

            if (mv >= table[0].Mv) return 100;
            for (int i = 1; i < table.Length; i++)
            {
                if (mv < table[i].Mv) continue;
                var (hiMv, hiPct) = table[i - 1];
                var (loMv, loPct) = table[i];
                float frac = (mv - loMv) / (float)Math.Max(1, hiMv - loMv);
                return (int)MathF.Round(loPct + frac * (hiPct - loPct));
            }
            return 0;
        }

        internal static int ClampPercent(int value) => Math.Clamp(value, 0, 100);
        internal static int RoundDiv(uint num, uint den) => den == 0 ? 0 : (int)((num + den / 2) / den);
    }
}
